// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Init;

namespace Nethermind.Xdc;

/// <summary>Allows the trie node state sync on the flat backend, which <see cref="XdcFlatTreeSyncStore"/> stages on the patricia trie store.</summary>
public sealed class XdcFlatTreeSyncSupport : IFlatTreeSyncSupport
{
    public bool AllowsTreeSync => true;
}
