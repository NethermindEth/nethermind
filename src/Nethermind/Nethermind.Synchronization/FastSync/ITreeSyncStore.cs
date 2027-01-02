// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Trie;

namespace Nethermind.Synchronization.FastSync;

/// <summary>
/// High-level storage interface for TreeSync that abstracts both storage operations
/// and verification operations. Allows different backends (Patricia, Flat) to provide
/// completely different implementations.
/// </summary>
public interface ITreeSyncStore
{
    /// <summary>
    /// Check if a trie node exists in storage.
    /// </summary>
    bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash);

    /// <summary>
    /// Check if a trie node exists in storage and whether a different node may be stored at the same path.
    /// </summary>
    /// <remarks>
    /// The default is conservative for stores that only implement the original lookup: a missing node may be a node
    /// from an earlier root that needs cleanup.
    /// </remarks>
    bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode)
    {
        bool exists = NodeExists(address, in path, in hash);
        mayHaveMismatchedNode = !exists;
        return exists;
    }

    /// <summary>
    /// Recheck a possible mismatch and remove it when it is still present under a different hash.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the expected node is present; otherwise, removes a mismatched node if present and
    /// returns <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// The caller is responsible for serializing this operation with node writes. The default keeps compatibility with
    /// stores that only implement the original operations. Such stores cannot distinguish an absent node from a mismatched
    /// one and therefore retain their conservative cleanup behavior.
    /// </remarks>
    bool NodeExistsOrRemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash)
    {
        if (NodeExists(address, in path, in hash)) return true;

        RemoveMismatchedNode(address, in path, in hash);
        return false;
    }

    /// <summary>
    /// Remove the trie node stored at the path when it is not the node with the hash, leaving its subtree in place.
    /// </summary>
    /// <remarks>
    /// For a store keyed by path only, which keeps the node of an earlier root at the path until another is saved there.
    /// </remarks>
    void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash);

    /// <summary>
    /// Save a trie node to storage.
    /// </summary>
    /// <param name="address">Storage address for storage tries, null for state trie.</param>
    /// <param name="path">The path to this node in the trie.</param>
    /// <param name="hash">The hash of the node data.</param>
    /// <param name="data">The RLP-encoded node data.</param>
    void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data);

    /// <summary>
    /// Called when a node is received that is saved only after its children. A store that keys nodes by path drops the
    /// older node it holds at <paramref name="path"/>, so that the node cannot vouch for a subtree that an interrupted
    /// round rewrote in part.
    /// </summary>
    /// <param name="address">Storage address for storage tries, null for state trie.</param>
    /// <param name="path">The path to the received node in the trie.</param>
    /// <param name="hash">The hash of the received node.</param>
    /// <param name="node">The resolved trie node received for this path.</param>
    void InvalidateNode(Hash256? address, in TreePath path, in ValueHash256 hash, TrieNode node) { }

    /// <summary>
    /// Whether <see cref="InvalidateNode"/> can change the store. When false, callers skip it and the write lock it needs.
    /// </summary>
    bool InvalidatesNodes => true;

    /// <summary>
    /// Ensure all storage entries for the given address are deleted.
    /// Called when an account's storage root is EmptyTreeHash (e.g. after self-destruct).
    /// </summary>
    /// <remarks>
    /// A store keyed by path also deletes the account's storage trie nodes: a later root can bring any of them back,
    /// and healing would then take that subtree as already saved.
    /// </remarks>
    void EnsureStorageEmpty(in ValueHash256 address);

    /// <summary>
    /// Called when sync is complete and state should be finalized and flushed.
    /// </summary>
    /// <param name="pivotHeader">The block header containing the synced state root.</param>
    void FinalizeSync(BlockHeader pivotHeader);

    /// <inheritdoc cref="FinalizeSync(BlockHeader)"/>
    /// <param name="pivotHeader">The block header containing the synced state root.</param>
    /// <param name="cancellationToken">Cancelled when the state sync stops, for a store whose finalization runs long.</param>
    void FinalizeSync(BlockHeader pivotHeader, CancellationToken cancellationToken) => FinalizeSync(pivotHeader);

    /// <summary>Checks whether sync staged the exact state root for a pivot without publishing it.</summary>
    /// <param name="pivotHeader">The pivot whose state root is being checked.</param>
    /// <returns><see langword="true"/> when the exact root is staged and available for verification.</returns>
    bool HasStagedRoot(BlockHeader pivotHeader) => false;

    /// <summary>Publishes a state root that was verified after sync without finalizing the state boundary.</summary>
    /// <param name="pivotHeader">The pivot whose verified state root is being published.</param>
    /// <exception cref="InvalidOperationException">The store does not support this operation.</exception>
    void PublishVerifiedRoot(BlockHeader pivotHeader) =>
        throw new InvalidOperationException("This tree sync store does not support publishing a verified root.");

    /// <summary>Releases transient resources retained for a published intermediate state.</summary>
    void ReleaseVerifiedRoot() { }

    /// <summary>Verifies the state staged by sync against the pivot before it is finalized.</summary>
    /// <remarks>The default is a fail-closed unsupported operation for backends without a verifier.</remarks>
    /// <returns>Whether the staged state is complete and consistent.</returns>
    bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken) => false;

    /// <summary>
    /// Create a verification context for checking storage roots during sync.
    /// The context is created with root node data that hasn't been persisted yet.
    /// </summary>
    ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData);
}

/// <summary>
/// Context for verifying storage roots during sync.
/// Allows querying accounts from in-flight (not yet persisted) trie data.
/// </summary>
public interface ITreeSyncVerificationContext : IDisposable
{
    /// <summary>
    /// Get an account by its address hash for verification purposes.
    /// </summary>
    Account? GetAccount(Hash256 addressHash);
}
