// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// Reports the main thread's per-transaction progress to the prewarmer so it can skip warming already-started txs,
/// and takes over a transaction's warm run when its footprint matches the state.
/// The <see cref="IPrewarmerState.IsPrewarmer"/> guard ensures only the main execution reports, not the prewarmer's own scope.
/// </summary>
/// <remarks>Registered for main block processing only, so footprints are never taken by block building or tracing.</remarks>
public class PrewarmerTxAdapter(
    ITransactionProcessorAdapter baseAdapter,
    BlockCachePreWarmer preWarmer,
    IPrewarmerState prewarmerState,
    IWorldState worldState,
    ICodeInfoRepository codeInfoRepository,
    ILogManager logManager) : ITransactionProcessorAdapter
{
    private readonly ILogger _logger = logManager.GetClassLogger<PrewarmerTxAdapter>();
    private BlockExecutionContext _blockExecutionContext;

    internal (int Replayed, int Rejected, int Missing) Tally { get; private set; }

    [SkipLocalsInit]
    public TransactionResult Execute(Transaction transaction, ITxTracer txTracer)
    {
        if (!prewarmerState.IsPrewarmer)
        {
            // The late trie warm-up hints this transaction makes, by how it is run.
            bool countsHints = TrieCommitMetrics.IsEnabled;
            long hintMark = countsHints ? TrieCommitMetrics.MarkTransactionStart() : 0;
            preWarmer.OnBeforeTxExecution();
            if (transaction.SenderAddress is null) preWarmer.HelpRecoverSender(transaction);
            TransactionFootprint? footprint = preWarmer.FindFootprint(transaction, _blockExecutionContext.Header, out bool eligible);
            if (eligible && TryReplay(footprint, transaction, txTracer, out TransactionResult result))
            {
                if (countsHints)
                {
                    TrieCommitMetrics.AddTransactionLateHints(hintMark, footprint!.FromMempool
                        ? TrieCommitMetrics.HintSource.ReplayedMempool : TrieCommitMetrics.HintSource.ReplayedBlock);
                }
                return result;
            }

            // What the transaction writes goes to the block's footprints, so those that read it are refreshed on those values.
            TransactionResult executed = prewarmerState.CommittedWrites is { } committed && preWarmer.TakesExecutedWrites
                ? ExecuteReportingWrites(transaction, txTracer, committed)
                : baseAdapter.Execute(transaction, txTracer);
            if (countsHints) TrieCommitMetrics.AddTransactionLateHints(hintMark, TrieCommitMetrics.HintSource.Executed);
            return executed;
        }

        return baseAdapter.Execute(transaction, txTracer);
    }

    // Apart, so the logging is no part of the frame of every replay.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Undo(Snapshot snapshot, Transaction tx, Exception ex)
    {
        worldState.Restore(snapshot);
        Blockchain.Metrics.PrewarmHandoffFailures++;
        if (_logger.IsDebug) _logger.Debug($"Executing transaction {tx.Hash}, its pre-warm footprint failed to apply: {ex}");
    }

    private TransactionResult ExecuteReportingWrites(Transaction transaction, ITxTracer txTracer, CommittedStorageWrites committed)
    {
        committed.Begin();
        try
        {
            return baseAdapter.Execute(transaction, txTracer);
        }
        finally
        {
            // Reported also when there are none: the writes its footprint predicted were not made.
            preWarmer.ReportExecutedWrites(committed.End());
        }
    }

    public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
    {
        _blockExecutionContext = blockExecutionContext;
        baseAdapter.SetBlockExecutionContext(in blockExecutionContext);
    }

    [SkipLocalsInit]
    private bool TryReplay(TransactionFootprint? footprint, Transaction tx, ITxTracer txTracer, out TransactionResult result)
    {
        result = default;
        if (footprint is null)
        {
            Tally = Tally with { Missing = Tally.Missing + 1 };
            Blockchain.Metrics.PrewarmHandoffsMissing++;
            return false;
        }

        // Any tracer beyond the receipt would miss the execution that does not happen.
        if (txTracer is not BlockReceiptsTracer { IsTracingOnlyReceipts: true }) return false;

        BlockHeader header = _blockExecutionContext.Header;
        IReleaseSpec spec = _blockExecutionContext.Spec;
        // The pre-execution checks a warm run skips: the gas left in the block, and a sender with code (EIP-3607).
        if (tx.GasLimit > header.GasLimit - header.GasUsed || worldState.IsInvalidContractSender(spec, tx.SenderAddress!, codeInfoRepository)) return false;

        // A mempool run is adopted by hash, so it may have run as another sender than the one the block's transaction recovers.
        if (footprint.Sender != tx.SenderAddress || !footprint.Matches(worldState))
        {
            Tally = Tally with { Rejected = Tally.Rejected + 1 };
            Blockchain.Metrics.PrewarmHandoffsRejected++;
            return false;
        }

        Snapshot snapshot = worldState.TakeSnapshot();
        try
        {
            footprint.Replay(worldState, spec);
        }
        catch (Exception ex)
        {
            Undo(snapshot, tx, ex);
            return false;
        }

        worldState.Commit(spec, NullStateTracer.Instance, commitRoots: !spec.IsEip658Enabled);

        ref readonly FootprintReceipt receipt = ref footprint.Receipt;
        GasConsumed gas = receipt.Gas;
        tx.SpentGas = gas.SpentGas;
        tx.BlockGasUsed = gas.EffectiveBlockGas;
        footprint.Counts.Flush();

        if (receipt.Success)
        {
            txTracer.MarkAsSuccess(receipt.Recipient, in gas, [], receipt.Logs);
        }
        else
        {
            txTracer.MarkAsFailed(receipt.Recipient, in gas, [], receipt.Error);
        }

        Tally = Tally with { Replayed = Tally.Replayed + 1 };
        Blockchain.Metrics.PrewarmHandoffs++;
        if (footprint.Refreshed) Blockchain.Metrics.PrewarmRefreshesTakenOver++;
        if (footprint.FromMempool) Blockchain.Metrics.PrewarmMempoolRunsTakenOver++;
        result = footprint.Result;
        return true;
    }
}
