// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Config;
using Nethermind.Core.Container;

namespace Nethermind.Consensus.Processing;

/// <summary>Enables the built-in runner in the main processing and block production scopes.</summary>
public sealed partial class BasicBlockRunnerModule(IBlocksConfig blocksConfig) : Module, IMainProcessingModule
{
    protected override void Load(ContainerBuilder builder)
    {
        if (blocksConfig.EnableBasicBlockRunner)
            RegisterRunner(builder);
    }

    static partial void RegisterRunner(ContainerBuilder builder);
}
