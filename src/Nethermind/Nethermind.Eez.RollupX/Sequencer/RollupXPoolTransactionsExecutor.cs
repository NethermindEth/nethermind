// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Eez.Sequencer;

/// <summary>Which pool transactions an ordinary block takes, decided while it executes.</summary>
/// <param name="First">The index of the first pool transaction; the transactions before it are mandatory.</param>
/// <param name="Limit">The block's DA budget in bytes.</param>
/// <param name="Used">The bytes the block takes before its first pool transaction.</param>
internal sealed class RollupXPoolSelection(int first, int limit, int used)
{
    private readonly HashSet<int> _skipped = [];
    private int _used = used;
    private int _taken;

    public int First => first;

    /// <summary>Whether the pool transaction at <paramref name="index"/> of <paramref name="bytes"/> DA bytes fits what the block has left.</summary>
    public bool Fits(int bytes) => _taken < OperationsPayload.MaxTransactionsPerBlock && _used + bytes <= limit;

    public void Take(int bytes) => (_used, _taken) = (_used + bytes, _taken + 1);

    public void Skip(int index) => _skipped.Add(index);

    /// <returns>The pool transactions the block took, in order.</returns>
    public byte[][] Taken(byte[][] candidates)
    {
        List<byte[]> taken = [with(candidates.Length - _skipped.Count)];
        for (int i = 0; i < candidates.Length; i++)
        {
            if (!_skipped.Contains(first + i)) taken.Add(candidates[i]);
        }

        return [.. taken];
    }
}

/// <summary>
/// Executes an ordinary block's pool transactions as the upstream payload builder picks them: one that does not fit the
/// DA budget, does not fit the gas the block has left, or is invalid on the state is left out and costs nothing.
/// </summary>
/// <remarks>rX:crates/eez-node-common/src/payload_builder.rs:171, rX:crates/eez-node-common/src/payload.rs:323.</remarks>
internal sealed class RollupXPoolTransactionsExecutor(ITransactionProcessorAdapter processor, IWorldState state, RollupXPoolSelection pool)
    : BlockProcessor.BlockValidationTransactionsExecutor(processor, state), IBlockProcessor.IBlockTransactionsExecutor
{
    protected override void ProcessTransaction(Block block, Transaction transaction, int index, BlockReceiptsTracer tracer, ProcessingOptions options)
    {
        if (index < pool.First)
        {
            base.ProcessTransaction(block, transaction, index, tracer, options);
            return;
        }

        int bytes = RollupXSequencingDa.TransactionBytes(transaction);
        if (!pool.Fits(bytes) || transaction.GasLimit > block.Header.GasLimit - block.Header.GasUsed)
        {
            pool.Skip(index);
            return;
        }

        try
        {
            base.ProcessTransaction(block, transaction, index, tracer, options);
            pool.Take(bytes);
        }
        catch (InvalidTransactionException)
        {
            pool.Skip(index);
        }
    }
}
