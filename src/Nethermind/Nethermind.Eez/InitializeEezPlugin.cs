// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Init.Steps;
using Nethermind.KeyStore.Config;

namespace Nethermind.Eez;

/// <summary>Rejects an EEZ configuration the node cannot run, before it registers transaction types or starts the network.</summary>
/// <remarks>Registered once, however many EEZ plugins are enabled.</remarks>
[RunnerStepDependencies(dependencies: [], dependents: [typeof(InitTxTypesAndRlp)])]
public sealed class InitializeEezPlugin(IEnumerable<INethermindPlugin> plugins, IKeyStoreConfig keyStoreConfig, ISyncConfig syncConfig) : IStep
{
    public Task Execute(CancellationToken cancellationToken)
    {
        EezPlugin.EnsureSingleProfile(plugins).EnsureConfig(keyStoreConfig, syncConfig);
        return Task.CompletedTask;
    }
}
