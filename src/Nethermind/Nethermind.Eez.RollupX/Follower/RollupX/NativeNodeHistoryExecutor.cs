// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Evm;
using Nethermind.Evm.State;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class NativeDerivedOrigin
{
    internal bool DeriveOrigin { get; set; }
    internal NativeL1HeaderChain? Evidence { get; set; }
}

internal sealed class NativeNodeHistoryExecutor(
    IBlockProcessor.IBlockTransactionsExecutor inner,
    IWorldState state,
    ISpecProvider specs,
    EezChainRules rules,
    NativeCanonicalHistory history,
    NativeL1HeaderChain? captured = null,
    NativeDerivedOrigin? derived = null) : IBlockProcessor.IBlockTransactionsExecutor
{
    private readonly NativeHistorySchedule _schedule = new(rules.Schedule!.GenesisTimestamp, rules.Schedule.BlockIntervalSeconds,
        rules.Schedule.SyncIntervalBlocks, rules.NativeHistoryOffset);

    public TxReceipt[] ProcessTransactions(Block block, ProcessingOptions options, BlockReceiptsTracer tracer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (block.Number == 0)
        {
            if (block.Transactions.Length != 0) throw new InvalidBlockException(block, "Native genesis cannot contain transactions.");
            return inner.ProcessTransactions(block, options, tracer, token);
        }
        NativeHistoryBlockExecutor execution = new(inner, state, specs, rules, _schedule, derived?.Evidence ?? captured ?? CanonicalHistory(block, token))
        { DeriveOrigin = derived?.DeriveOrigin == true };
        return execution.ProcessTransactions(block, options, tracer, token);
    }

    /// <summary>
    /// A block the node takes from its peers, as after a snap sync, comes with no history the follower prepared, so the
    /// canonical L1 history it reads is prepared here, from its parent's endpoint through its last import.
    /// </summary>
    private NativeL1HeaderChain CanonicalHistory(Block block, CancellationToken token)
    {
        NativeHistoryState prior = NativeHistoryBlockExecutor.ReadState(state, rules);
        ulong last = prior.Endpoint;
        if (block.Transactions is [NativeHistoryTransaction import, ..])
            foreach (NativeHistoryBlock item in import.Envelope.Blocks) last = Math.Max(last, item.Number);
        if (history.TryRead() is { } ready && ready.FirstNumber <= prior.Endpoint && ready.Endpoint.Number >= last) return ready;
        return history.PrepareCanonical(prior.Endpoint, last, token).GetAwaiter().GetResult();
    }

    public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(in context);
    public void PublishTransactionProcessedEvents() => inner.PublishTransactionProcessedEvents();
    public void ClearTransactionProcessedEvents() => inner.ClearTransactionProcessedEvents();
}
