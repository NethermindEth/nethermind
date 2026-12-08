// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Durably stages validated memberships before main processing can commit chain state.</summary>
internal sealed class PackedHistoryBlockProcessor(
    IBlockProcessor inner, PackedHistoryBlockTracer collector, TraceAddressIndex index) : IBlockProcessor
{
    public event Action<Block>? TransactionsExecuted
    {
        add => inner.TransactionsExecuted += value;
        remove => inner.TransactionsExecuted -= value;
    }

    public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options,
        IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token = default)
    {
        (Block block, TxReceipt[] receipts) = inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        if (!options.ContainsFlag(ProcessingOptions.ReadOnlyChain) && !block.IsGenesis)
            index.StageProcessedBlock(block, collector.TakeCompleted(block), token);
        return (block, receipts);
    }
}
