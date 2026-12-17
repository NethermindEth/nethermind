// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The participant bitfields already seen for one piece of signed data, at most <paramref name="capacity"/> of them.</summary>
/// <remarks>Not thread-safe.</remarks>
internal sealed class SeenParticipants(int capacity)
{
    private readonly List<BitArray> _seen = [];

    /// <summary>Whether a seen bitfield is a non-strict superset of <paramref name="participants"/> (p2p-interface.md <c>is_non_strict_superset</c>).</summary>
    public bool Covers(BitArray participants)
    {
        foreach (BitArray prior in _seen)
        {
            if (IsNonStrictSuperset(prior, participants))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Remembers a copy of <paramref name="participants"/>, in place of the oldest bitfield when full.</summary>
    public void Add(BitArray participants)
    {
        // p2p-interface.md is_non_strict_superset: a set the new one covers answers no additional lookup.
        _seen.RemoveAll(prior => IsNonStrictSuperset(participants, prior));
        if (_seen.Count == capacity)
        {
            _seen.RemoveAt(0);
        }

        _seen.Add(new BitArray(participants));
    }

    // is_non_strict_superset (p2p-interface.md) compares bits of one committee; bits of another length cover nothing.
    private static bool IsNonStrictSuperset(BitArray prior, BitArray bits)
    {
        if (prior.Length != bits.Length)
        {
            return false;
        }

        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] && !prior[i])
            {
                return false;
            }
        }

        return true;
    }
}
