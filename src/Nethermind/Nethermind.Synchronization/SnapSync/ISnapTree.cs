// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.State.Snap;
using Nethermind.Trie;

namespace Nethermind.Synchronization.SnapSync;

/// <summary>
/// Base interface for snap sync tree operations used in FillBoundaryTree.
/// </summary>
public interface ISnapTree<in TEntry> : IDisposable where TEntry : ISnapEntry
{
    Hash256 RootHash { get; }

    /// <summary>Sets the root to the proof's <paramref name="nodes"/>, whose RLP is in <paramref name="proofs"/>.</summary>
    /// <param name="proofs">Read until the range is committed.</param>
    /// <param name="nodes">The root first, a parent before its children. Valid only during the call.</param>
    void SetRootFromProof(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes);
    bool IsPersisted(in TreePath path, in ValueHash256 keccak);
    void BulkSetAndUpdateRootHash(IReadOnlyList<TEntry> entries);

    /// <summary>
    /// Persists the entries up to <paramref name="upperBound"/>, and the nodes within [<paramref name="lowerBound"/>, <paramref name="upperBound"/>]
    /// whose children are all persisted, other than the proof's boundary nodes.
    /// </summary>
    /// <returns>Whether the proof's root is persisted; without a proof, whether the bounds cover the whole key space.</returns>
    bool Commit(ValueHash256 lowerBound, ValueHash256 upperBound);

    /// <summary>
    /// Sets the inclusive bounds [<paramref name="cleanupStart"/>, <paramref name="cleanupEnd"/>] within which the next
    /// <see cref="Commit"/> removes data that an earlier range left at paths the verified range shows to be empty.
    /// </summary>
    /// <remarks>
    /// After stitching, for each proof branch or extension the commit persists, even one the store already holds: the paths
    /// under the empty children of a branch, beside the key of a leaf child of a branch, and beside the key of an
    /// extension. Without a proof, the entries rebuild the complete trie, and every path in the bounds it does not cover.
    /// The default is a no-op, for a tree whose store keeps nothing a later range can leave stale.
    /// </remarks>
    void SetCleanupBounds(in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd) { }

    /// <summary>
    /// Converts entries to <see cref="PatriciaTree.BulkSetEntry"/>, tracks metrics,
    /// then calls <see cref="PatriciaTree.BulkSet"/> and <see cref="PatriciaTree.UpdateRootHash"/>.
    /// </summary>
    static void DoBulkSetAndUpdateRootHash<T>(PatriciaTree tree, IReadOnlyList<T> entries) where T : ISnapEntry
    {
        using ArrayPoolListRef<PatriciaTree.BulkSetEntry> bulkEntries = SnapProviderHelper.ToBulkSetEntries(entries);
        tree.BulkSet(bulkEntries, PatriciaTree.Flags.WasSorted);
        tree.UpdateRootHash(canBeParallel: true);
    }
}
