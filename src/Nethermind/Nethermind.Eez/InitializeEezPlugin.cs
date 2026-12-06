// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Init.Steps;
using Nethermind.KeyStore.Config;

namespace Nethermind.Eez;

/// <summary>Rejects an EEZ configuration the node cannot run, before it registers transaction types or starts the network.</summary>
/// <typeparam name="TPlugin">The EEZ plugin that registered the step; each installed one runs the same check.</typeparam>
[RunnerStepDependencies(dependencies: [], dependents: [typeof(InitTxTypesAndRlp)])]
public sealed class InitializeEezPlugin<TPlugin>(IEnumerable<INethermindPlugin> plugins, IKeyStoreConfig keyStoreConfig) : IStep
    where TPlugin : EezPlugin
{
    public Task Execute(CancellationToken cancellationToken)
    {
        if (EezPlugin.EnsureSingleProfile(plugins) is TPlugin profile) profile.EnsureConfig(keyStoreConfig);
        return Task.CompletedTask;
    }
}
