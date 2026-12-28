// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Config;
using Nethermind.Core.Container;
#if !ZK_EVM
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
#endif

namespace Nethermind.Consensus.Processing;

/// <summary>Enables the built-in runner in the main processing and block production scopes.</summary>
public sealed class BasicBlockRunnerModule(IBlocksConfig blocksConfig) : Module, IMainProcessingModule
{
    protected override void Load(ContainerBuilder builder)
    {
        if (blocksConfig.EnableBasicBlockRunner)
        {
#if !ZK_EVM
            builder.Register(static ctx => BasicBlockRunner.ForBlockProcessing(ctx.ResolveOptional<IPrewarmerState>()?.IsPrewarmer == true))
                .As<FrameCodeRunner<EthereumGasPolicy>>()
                .ExternallyOwned()
                .InstancePerLifetimeScope()
                .PreserveExistingDefaults();
#endif
        }
    }
}
