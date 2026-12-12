// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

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
    NativeDerivedOrigin? derived = null,
    NativeMainProcessingHistory? mainProcessing = null) : IBlockProcessor.IBlockTransactionsExecutor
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
        NativeL1HeaderChain evidence = derived?.Evidence ?? captured
            ?? mainProcessing?.Read(block, NativeHistoryBlockExecutor.ReadState(state, rules), token) ?? history.Read();
        NativeHistoryBlockExecutor execution = new(inner, state, specs, rules, _schedule, evidence) { DeriveOrigin = derived?.DeriveOrigin == true };
        return execution.ProcessTransactions(block, options, tracer, token);
    }

    public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(in context);
    public void PublishTransactionProcessedEvents() => inner.PublishTransactionProcessedEvents();
    public void ClearTransactionProcessedEvents() => inner.ClearTransactionProcessedEvents();
}
