// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.Synchronization.SnapSync;

/// <summary>
/// A wrapper to trie store that prevent committing boundary proof node and nodes whose subtree extend beyond
/// UpperBound or before LowerBound. This is to prevent double writes on partitioned snap ranges.
/// </summary>
/// <param name="baseTrieStore"></param>
/// <param name="boundWholePath">
/// Whether a leaf or an extension is bounded by its whole path, as a branch is, rather than by its keys. A node stands
/// for every key under its path, so one reaching past the ranges downloaded at its root would hide the entries another
/// root leaves there from healing.
/// </param>
public class SnapUpperBoundAdapter(IScopedTrieStore baseTrieStore, bool boundWholePath) : IScopedTrieStore
{
    public ValueHash256 LowerBound = ValueKeccak.Zero;
    public ValueHash256 UpperBound = ValueKeccak.MaxValue;

    public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);

    public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
        ThrowMissingProofNode(path, hash);

    [DoesNotReturn, StackTraceHidden]
    private static byte[] ThrowMissingProofNode(in TreePath path, Hash256 hash) =>
        throw new MissingTrieNodeException("Node missing from range proof", null, path, hash);

    public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => null;

    public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) => throw new NotSupportedException("Get storage trie node resolver not supported");

    public INodeStorage.KeyScheme Scheme => baseTrieStore.Scheme;

    public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => new BoundedSnapCommitter(baseTrieStore.BeginCommit(root, writeFlags), boundWholePath, LowerBound, UpperBound);

    /// <summary>
    /// Whether <paramref name="node"/> at <paramref name="path"/> lies within [<paramref name="lowerBound"/>, <paramref name="upperBound"/>]
    /// as the commit bounds it: a branch, or any node when <paramref name="boundWholePath"/>, by its whole path, a leaf or an
    /// extension otherwise by the keys under it.
    /// </summary>
    internal static bool IsWithinBounds(TrieNode node, in TreePath path, bool boundWholePath, in ValueHash256 lowerBound, in ValueHash256 upperBound) =>
        (node.IsBranch || boundWholePath ? path : path.Append(node.Key)).ToUpperBoundPath() <= upperBound
        && path.ToLowerBoundPath() >= lowerBound;

    private sealed class BoundedSnapCommitter(ICommitter baseCommitter, bool boundWholePath, ValueHash256 subtreeLowerLimit, ValueHash256 subtreeLimit) : ICommitter
    {
        public void Dispose() => baseCommitter.Dispose();

        public TrieNode CommitNode(ref TreePath path, TrieNode node)
        {
            if (node.IsBoundaryProofNode || !IsWithinBounds(node, path, boundWholePath, subtreeLowerLimit, subtreeLimit)) return node;

            node = baseCommitter.CommitNode(ref path, node);
            node.IsPersisted = true;
            return node;
        }
    }
}
