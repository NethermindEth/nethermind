// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Consensus.Tracing;

internal sealed class CallBatchPreparation
{
    public bool CanReuse { get; set; }
    public bool Prepared { get; set; }
}

/// <summary>Marks completion of a requested transaction without changing the block presented to tracers.</summary>
public sealed class TransactionTraceBoundary : IBlockTracer
{
    private const int SerialLookupLength = 64;

    private readonly IBlockTracer _inner;
    private readonly Hash256? _transactionHash;
    private readonly IPrefixStateSeedSource? _seeds;

    private TransactionTraceBoundary(IBlockTracer inner, Hash256? transactionHash, IPrefixStateSeedSource? seeds)
    {
        _inner = inner;
        _transactionHash = transactionHash;
        _seeds = seeds;
    }

    private bool _isTarget;
    private Transaction? _targetTransaction;
    private bool _suppressed;
    internal bool IsComplete { get; private set; }
    internal IBlockTracer Inner => _inner;
    internal CallBatchPreparation? CallBatch { get; set; }

    internal IPrefixStateSeedSource? Seeds => _seeds;
    internal Block? SeedBlock { get; private init; }
    internal bool IsExecutionRequired { get; set; }
    internal bool HasExecuted { get; set; }
    private bool CompletesBeforeTransactions { get; init; }
    private int KnownIndex { get; init; } = -1;

    /// <summary>No transaction is traced: a seed can replace the whole block, or a refused seed can replay it
    /// silently before tracing rewards.</summary>
    internal bool SkipsTransactions => _transactionHash is null;

    /// <summary>Wraps a transaction tracer for early completion in a supported read-only replay environment.</summary>
    /// <param name="tracer">The tracer to forward callbacks to; reward tracing retains full replay.</param>
    /// <param name="transactionHash">The transaction to stop after, or null for unrestricted replay.</param>
    /// <param name="seeds">Where the state before the target may come from instead of replaying the prefix.</param>
    /// <returns>The original tracer for a null hash or reward tracing; otherwise a completion boundary.</returns>
    public static IBlockTracer Wrap(IBlockTracer tracer, Hash256? transactionHash, IPrefixStateSeedSource? seeds = null) =>
        transactionHash is null || tracer.IsTracingRewards ? tracer : new TransactionTraceBoundary(tracer, transactionHash, seeds);

    /// <summary><see cref="Wrap"/> for a target whose position in the block the caller already knows.</summary>
    /// <param name="tracer">The tracer to forward callbacks to; reward tracing retains full replay.</param>
    /// <param name="transactionHash">The transaction to stop after, or null for unrestricted replay.</param>
    /// <param name="index">The target's index in the block. An index that does not hold the target falls back to the
    /// lookup by hash.</param>
    /// <param name="seeds">Where the state before the target may come from instead of replaying the prefix.</param>
    /// <param name="seedBlock">The original block when the replay replaces its body with a synthetic call.</param>
    /// <returns>The original tracer for a null hash or reward tracing; otherwise a completion boundary.</returns>
    internal static IBlockTracer WrapAt(IBlockTracer tracer, Hash256? transactionHash, int index, IPrefixStateSeedSource? seeds = null, Block? seedBlock = null) =>
        transactionHash is null || tracer.IsTracingRewards ? tracer : new TransactionTraceBoundary(tracer, transactionHash, seeds) { KnownIndex = index, SeedBlock = seedBlock };

    /// <summary>The index of the target for <see cref="WrapAt"/> from the stored receipts of <paramref name="block"/>,
    /// when <paramref name="seeds"/> may skip the prefix of that block that would otherwise be hashed to find it.</summary>
    /// <param name="receipts">The finder of the stored receipts of <paramref name="block"/>.</param>
    /// <param name="seeds">The seed source the trace is given, or null when it replays the prefix.</param>
    /// <param name="block">The block containing the transaction.</param>
    /// <param name="transactionHash">The hash of the transaction.</param>
    /// <returns>The index, or -1 to find the target by hash: a replayed prefix hashes its transactions anyway.</returns>
    internal static int FindIndex(IReceiptFinder receipts, IPrefixStateSeedSource? seeds, Block block, Hash256 transactionHash) =>
        seeds is not null && seeds.MayCover(block) ? receipts.FindTransactionIndex(block, transactionHash) : -1;

    internal static IBlockTracer WrapAtStoredIndex(IBlockTracer tracer, IReceiptFinder receipts, IPrefixStateSeedSource? seeds, Block block, Hash256? transactionHash) =>
        transactionHash is null || tracer.IsTracingRewards ? tracer : WrapAt(tracer, transactionHash, FindIndex(receipts, seeds, block, transactionHash), seeds);

    /// <summary>Wraps a tracer that wants only what comes after the transactions: the seed for the end of the block
    /// stays armed through the rewards and withdrawals, so they are applied and traced on the state the last
    /// transaction left, as in the replay. A refused seed replays transactions without forwarding their traces.</summary>
    public static TransactionTraceBoundary AfterTransactions(IBlockTracer tracer, IPrefixStateSeedSource seeds) => new(tracer, null, seeds) { IsExecutionRequired = true };

    /// <summary>Wraps a tracer that does not trace rewards so that the replay completes just before transaction
    /// <paramref name="index"/>; for index 0 that is after the pre-execution system calls.</summary>
    internal static TransactionTraceBoundary BeforeTransaction(IBlockTracer tracer, Block block, int index) =>
        index == 0
            ? new(tracer, null, null) { CompletesBeforeTransactions = true }
            : new(tracer, block.Transactions[index - 1].Hash, null);

    internal int IndexOf(Block block)
    {
        Transaction[] transactions = block.Transactions;
        if (_transactionHash is null) return transactions.Length;
        int known = KnownIndex;
        return (uint)known < (uint)transactions.Length && transactions[known].Hash == _transactionHash
            ? known
            : IndexOf(transactions, _transactionHash);
    }

    /// <summary>The index of the transaction with <paramref name="hash"/>, or -1.</summary>
    /// <remarks>
    /// Senders are recovered after this lookup, so the transactions are not hashed yet. The first
    /// <see cref="SerialLookupLength"/> are hashed on this thread; each window after that is twice as long and is
    /// hashed in parallel first, so a late target in a large block does not hash its prefix on one thread.
    /// </remarks>
    internal static int IndexOf(Transaction[] transactions, Hash256 hash)
    {
        int start = 0;
        int end = Math.Min(transactions.Length, SerialLookupLength);
        while (start < end)
        {
            if (start > 0) HashInParallel(transactions, start, end);
            for (int i = start; i < end; i++)
            {
                if (transactions[i].Hash == hash) return i;
            }

            start = end;
            end = Math.Min(transactions.Length, end * 2);
        }

        return -1;
    }

    private static void HashInParallel(Transaction[] transactions, int start, int end) =>
        ParallelUnbalancedWork.For(start, end, transactions, static (i, txs) =>
        {
            _ = txs[i].Hash;
            return txs;
        });

    internal static TransactionTraceBoundary? Get(IBlockTracer tracer, ProcessingOptions options) =>
        IsUnpersistedReplay(options) ? tracer as TransactionTraceBoundary : null;

    /// <summary>A read-only, unvalidated replay whose receipts are not stored: nothing reads what it finalizes.</summary>
    internal static bool IsUnpersistedReplay(ProcessingOptions options) =>
        options.ContainsFlag(ProcessingOptions.ReadOnlyChain | ProcessingOptions.NoValidation)
        && !options.ContainsFlag(ProcessingOptions.StoreReceipts);

    public bool IsTracingRewards => _inner.IsTracingRewards;

    public void ReportReward(Address author, string rewardType, UInt256 rewardValue) =>
        _inner.ReportReward(author, rewardType, rewardValue);

    public void StartNewBlockTrace(Block block)
    {
        IsComplete = CompletesBeforeTransactions;
        HasExecuted = false;
        _isTarget = false;
        _suppressed = false;
        _targetTransaction = (uint)KnownIndex < (uint)block.Transactions.Length && block.Transactions[KnownIndex].Hash == _transactionHash
            ? block.Transactions[KnownIndex] : null;
        _inner.StartNewBlockTrace(block);
    }

    public ITxTracer StartNewTxTrace(Transaction? tx)
    {
        // Reward placeholders have no transaction and must reach the inner tracer even during a reward-only pass.
        _suppressed = SkipsTransactions && tx is not null;
        if (_suppressed) return NullTxTracer.Instance;
        _isTarget = _targetTransaction is not null
            ? ReferenceEquals(tx, _targetTransaction)
            : _transactionHash is not null && tx?.Hash == _transactionHash;
        return _inner.StartNewTxTrace(tx);
    }

    public void EndTxTrace()
    {
        if (_suppressed)
        {
            _suppressed = false;
            return;
        }
        _inner.EndTxTrace();
        IsComplete |= _isTarget && !_inner.IsTracingRewards;
        _isTarget = false;
    }

    public void EndBlockTrace() => _inner.EndBlockTrace();
}
