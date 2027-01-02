// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;

namespace Nethermind.Consensus.Processing;

public sealed partial class BasicBlockRunnerModule
{
    static partial void RegisterRunner(ContainerBuilder builder) =>
        builder.Register(static ctx => BasicBlockRunner.ForBlockProcessing(ctx.ResolveOptional<IPrewarmerState>()?.IsPrewarmer == true))
            .As<FrameCodeRunner<EthereumGasPolicy>>()
            .ExternallyOwned()
            .InstancePerLifetimeScope()
            .PreserveExistingDefaults();
}
