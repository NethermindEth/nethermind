// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>A block producer environment that builds a block again without EIP-8437 aggregated transactions when their
/// proof was not ready for it.</summary>
/// <remarks>leanVM proves each union of claims in a proving step of its own, so a build whose aggregated transactions need a
/// statement not yet proven has no dependency proof; <see cref="AggregatingBlockProcessor"/> marks it, and the rebuild
/// leaves them out while the statement is proven. Wrapping the environment rather than the producer leaves the producer's
/// own type, such as the merge producer, intact.</remarks>
public sealed class AggregatedTxBlockProducerEnv(IBlockProducerEnv inner, AggregatedTxProduction production, ILogManager logManager) : IBlockProducerEnv
{
    public IBlockTree BlockTree => inner.BlockTree;
    public IBlockchainProcessor ChainProcessor { get; } =
        new RebuildingProcessor(inner.ChainProcessor, production, logManager.GetClassLogger<AggregatedTxBlockProducerEnv>());
    public IWorldState ReadOnlyStateProvider => inner.ReadOnlyStateProvider;
    public ITxSource TxSource => inner.TxSource;

    private sealed class RebuildingProcessor(IBlockchainProcessor inner, AggregatedTxProduction production, ILogger logger) : IBlockchainProcessor
    {
        public Block? Process(Block block, ProcessingOptions options, IBlockTracer tracer, CancellationToken token = default)
        {
            Block? processed = inner.Process(block, options, tracer, token);
            if (processed is null || !production.NeedsRebuild(processed.Header)) return processed;

            if (logger.IsDebug) logger.Debug($"Rebuilding block {processed.Number} without aggregated transactions while their proof is prepared");
            return inner.Process(block, options, tracer, token);
        }

        // The container owns the decorated processor and disposes it.
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
