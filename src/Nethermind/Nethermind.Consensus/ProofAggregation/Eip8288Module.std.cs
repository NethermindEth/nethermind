// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Logging;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Registers EIP-8288 proof verification and builder aggregation.</summary>
public sealed class Eip8288Module : Module
{
    protected override void Load(ContainerBuilder builder) => builder
        .AddSingleton(NativeLeanProofVerifier.Instance)
        .AddSingleton<DependencyProofCache, NativeLeanProofVerifier, ILogManager>(static (native, logManager) => new DependencyProofCache(native, logManager))
        .Bind<ILeanProofVerifier, DependencyProofCache>()
        .AddSingleton<IDependencyProofHandler, AggregatedDependencyProofHandler>()
        .AddDecorator<IBlockProcessor, AggregatingBlockProcessor>()
        .AddDecorator<IBlockImprovementContextFactory, AggregatingBlockImprovementContextFactory>();
}
