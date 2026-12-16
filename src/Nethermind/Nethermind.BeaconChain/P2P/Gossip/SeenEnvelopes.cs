// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <inheritdoc/>
public sealed class SeenEnvelopes : ISeenEnvelopes
{
    private const int Capacity = 1024;

    // Written by the import worker once an envelope verifies; read on the network thread.
    private readonly LruKeyCache<(Hash256 Root, ulong BuilderIndex)> _envelopes = new(Capacity, "beacon gossip envelopes");

    /// <inheritdoc/>
    public bool IsSeen(Hash256 blockRoot, ulong builderIndex) => _envelopes.Get((blockRoot, builderIndex));

    /// <inheritdoc/>
    public bool MarkSeen(Hash256 blockRoot, ulong builderIndex) => _envelopes.Set((blockRoot, builderIndex));
}
