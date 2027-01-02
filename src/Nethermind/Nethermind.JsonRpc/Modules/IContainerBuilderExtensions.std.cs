// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.JsonRpc.Modules;

public static partial class IContainerBuilderExtensions
{
    static partial void RegisterCallRunner(ContainerBuilder builder, IJsonRpcConfig config)
    {
        if (config.EnableBasicBlockRunner)
            builder.AddSingleton<IReadOnlyQueryModule>(new CallRunnerModule(new BasicBlockRunner()));
    }

    private sealed class CallRunnerModule(FrameCodeRunner<EthereumGasPolicy> runner) : Module, IReadOnlyQueryModule
    {
        protected override void Load(ContainerBuilder builder) =>
            builder.RegisterInstance(runner).As<FrameCodeRunner<EthereumGasPolicy>>().ExternallyOwned().PreserveExistingDefaults();
    }
}
