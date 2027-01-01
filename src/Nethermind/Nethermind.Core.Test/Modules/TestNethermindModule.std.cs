// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Core.Container;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Core.Test.Modules;

public partial class TestNethermindModule
{
    static partial void RegisterTestRunner(ContainerBuilder builder)
    {
        if (Environment.GetEnvironmentVariable("NETHERMIND_TEST_FORCE_BASIC_BLOCK_RUNNER") == "1")
            builder.AddSingleton<IMainProcessingModule, ImmediateBasicBlockRunnerModule>();
    }

    private sealed class ImmediateBasicBlockRunnerModule : Module, IMainProcessingModule
    {
#pragma warning disable NMEVM0001 // Exercise the built-in runner on short, single-use test contracts.
        protected override void Load(ContainerBuilder builder) =>
            builder.AddSingleton<FrameCodeRunner<EthereumGasPolicy>>(new BasicBlockRunner(0));
#pragma warning restore NMEVM0001
    }
}
