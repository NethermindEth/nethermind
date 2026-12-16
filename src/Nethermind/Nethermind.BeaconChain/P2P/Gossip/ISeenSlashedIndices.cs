// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The validator indices the attester slashings that passed every gossip check have in both their attestations.</summary>
public interface ISeenSlashedIndices
{
    /// <summary>Whether an index in both sets is not yet marked by <see cref="MarkSeen"/>.</summary>
    /// <param name="intersects">Whether the two sets share any index, seen or not.</param>
    bool HasUnseen(ulong[] indices1, ulong[] indices2, out bool intersects);

    /// <summary>Records the intersecting indices of an attester slashing that passed every gossip check, its signatures included.</summary>
    /// <remarks>
    /// The spec IGNOREs a later slashing only once each of its intersecting indices is in this set, so an unverified slashing
    /// must never mark them: a forged one would otherwise suppress the real slashing of the same validators.
    /// </remarks>
    void MarkSeen(IEnumerable<ulong> indices);
}
