// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Caching;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <inheritdoc/>
public sealed class SeenSlashedIndices : ISeenSlashedIndices
{
    private const int Capacity = 8192;

    // Written once an attester slashing verifies; read on the network thread. An evicted index only makes a later slashing consumed again.
    private readonly LruKeyCache<ulong> _indices = new(Capacity, "beacon gossip slashed indices");

    /// <inheritdoc/>
    public bool HasUnseen(ulong[] indices1, ulong[] indices2, out bool intersects)
    {
        HashSet<ulong> second = [.. indices2];
        intersects = false;
        foreach (ulong index in indices1)
        {
            if (second.Contains(index))
            {
                intersects = true;
                if (!_indices.Get(index))
                    return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public void MarkSeen(IEnumerable<ulong> indices)
    {
        foreach (ulong index in indices)
        {
            _indices.Set(index);
        }
    }
}
