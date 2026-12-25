// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Db;
using Nethermind.Init;

namespace Nethermind.Xdc;

/// <summary>Allows the trie node state sync on the flat backend, which <see cref="XdcFlatTreeSyncStore"/> stages on the patricia trie store.</summary>
/// <remarks>
/// The staged trie is imported by hashed keys, which the preimage layouts cannot store. Flat history can start at the sync
/// pivot only on <see cref="FlatLayout.Flat"/>; on another layout its capture would stop once the state is synced.
/// </remarks>
public sealed class XdcFlatTreeSyncSupport(IFlatDbConfig flatDbConfig) : IFlatTreeSyncSupport
{
    public bool AllowsTreeSync => ConfigConflict is null;

    public string? ConfigConflict => flatDbConfig switch
    {
        { Layout: FlatLayout.PreimageFlat or FlatLayout.PreimageFlatV1 } =>
            $"The XDC state sync cannot fill FlatDb.{nameof(IFlatDbConfig.Layout)}={flatDbConfig.Layout}. Use {nameof(FlatLayout.Flat)} instead.",
        { HistoryEnabled: true, Layout: not FlatLayout.Flat } =>
            $"FlatDb.{nameof(IFlatDbConfig.HistoryEnabled)} cannot start at the XDC sync pivot on FlatDb.{nameof(IFlatDbConfig.Layout)}={flatDbConfig.Layout}. Use {nameof(FlatLayout.Flat)} instead.",
        _ => null,
    };
}
