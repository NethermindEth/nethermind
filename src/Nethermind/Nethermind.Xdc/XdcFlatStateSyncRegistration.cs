// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Init;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization.FastSync;

namespace Nethermind.Xdc;

internal static class XdcFlatStateSyncRegistration
{
    /// <summary>Registers how XDC state-syncs the flat backend.</summary>
    /// <remarks>
    /// The intermediate states the sync publishes are served to read-only processing, which reads the masternode contract
    /// at gap blocks. Without snap sync, the trie node sync runs through <see cref="XdcFlatTreeSyncStore"/>.
    /// </remarks>
    public static ContainerBuilder AddXdcFlatStateSync(this ContainerBuilder builder) => builder
        .AddDecorator<IFlatDbManager, SyncStateFlatDbManager>()
        .AddSingleton<IFlatTreeSyncSupport, XdcFlatTreeSyncSupport>()
        .AddSingleton<XdcFlatTreeSyncStore>()
        .AddSingleton<ITreeSyncStore, FlatStateActivationPolicy, ISyncConfig, Func<XdcFlatTreeSyncStore>, Func<FlatTreeSyncStore>, Func<PatriciaTreeSyncStore>>(
            (policy, syncConfig, xdcFlatFactory, flatFactory, patriciaFactory) =>
                !policy.ShouldTurnOnFlatDb() ? patriciaFactory()
                : syncConfig.SnapSync ? flatFactory()
                : xdcFlatFactory());
}
