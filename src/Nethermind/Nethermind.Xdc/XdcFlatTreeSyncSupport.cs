// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Db;
using Nethermind.Init;

namespace Nethermind.Xdc;

/// <summary>Allows the trie node state sync on the flat backend, which <see cref="XdcFlatTreeSyncStore"/> stages on the patricia trie store.</summary>
/// <remarks>The staged trie is imported by hashed keys, which the preimage layouts cannot store.</remarks>
public sealed class XdcFlatTreeSyncSupport(IFlatDbConfig flatDbConfig) : IFlatTreeSyncSupport
{
    public bool AllowsTreeSync => ConfigConflict is null;

    public string? ConfigConflict => flatDbConfig.Layout is FlatLayout.PreimageFlat or FlatLayout.PreimageFlatV1
        ? $"The XDC state sync cannot fill FlatDb.{nameof(IFlatDbConfig.Layout)}={flatDbConfig.Layout}. Use {nameof(FlatLayout.Flat)} or {nameof(FlatLayout.FlatInTrie)} instead."
        : null;
}
