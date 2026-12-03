// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Registers EIP-8288 proof verification, builder aggregation, and the block building of EIP-8437 aggregated transactions.</summary>
public sealed class Eip8288Module : Module
{
    protected override void Load(ContainerBuilder builder) => builder
        .AddSingleton(NativeLeanProofVerifier.Instance)
        .AddSingleton<DependencyProofCache, NativeLeanProofVerifier, ILogManager>(static (native, logManager) => new DependencyProofCache(native, logManager))
        .Bind<ILeanProofVerifier, DependencyProofCache>()
        .AddSingleton<IDependencyProofHandler, AggregatedDependencyProofHandler>()
        .AddSingleton<IAggregatedProofCoverage, MempoolAggregateCoverage>()
        .AddDecorator<IBlockProcessor, AggregatingBlockProcessor>()
        .AddDecorator<IBlockImprovementContextFactory, AggregatingBlockImprovementContextFactory>()
        .AddSingleton<AggregatedTxProduction>()
        // Only a mempool-aggregated transaction can leave a build without its proof.
        .AddDecorator<IBlockProducerEnv>(static (ctx, inner) => ctx.Resolve<IBlocksConfig>().DependencyProofAggregation == DependencyProofAggregation.Mempool
            ? new AggregatedTxBlockProducerEnv(inner, ctx.Resolve<AggregatedTxProduction>(), ctx.Resolve<ILogManager>())
            : inner)
        .AddDecorator<BlockProcessor.IBlockProductionTransactionPicker, AggregatedTxPicker>()
        .AddLast<ITxGossipPolicy, AggregatedTxGossipPolicy>();
}
