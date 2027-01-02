// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.State.Snap;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.Synchronization.SnapSync
{
    public static class SnapProviderHelper
    {
        private const int ExtensionRlpChildIndex = 1;

        /// <remarks>
        /// SNAP GetStorageRanges requires a proof of the origin even when no slot exists in a partial range.
        /// See https://github.com/ethereum/devp2p/blob/master/caps/snap.md#getstorageranges-0x02.
        /// </remarks>
        internal static AddRangeResult VerifyEmptyStorageRange(StorageRange request, IByteArrayList proofs) =>
            request.Accounts.Count == 0
                ? AddRangeResult.InvalidProof
                : VerifyEmptyStorageRange(request.Accounts[0].Account.StorageRoot, request.StartingHash, request.LimitHash, proofs);

        /// <inheritdoc cref="VerifyEmptyStorageRange(StorageRange, IByteArrayList)"/>
        internal static AddRangeResult VerifyEmptyStorageRange(in ValueHash256 storageRoot, ValueHash256? startingHash, ValueHash256? limitHash, IByteArrayList proofs)
        {
            TreePath start = TreePath.FromPath((startingHash ?? ValueKeccak.Zero).Bytes);
            TreePath limit = TreePath.FromPath((limitHash ?? ValueKeccak.MaxValue).Bytes);
            if (start.CompareTo(limit) > 0) return AddRangeResult.InvalidProof;

            try
            {
                Dictionary<ValueHash256, TrieNode> nodes = CreateProofNodeDict(proofs);
                if (ValidateProofGraph(nodes) is not { } edges) return AddRangeResult.InvalidProof;
                ValueHash256 rootHash = storageRoot;
                bool alternate = false;
                if (!nodes.TryGetValue(storageRoot, out TrieNode? root))
                {
                    alternate = true;
                    if (!TryFindConnectedRoot(edges, out rootHash)) return AddRangeResult.InvalidProof;
                    root = nodes[rootHash];
                }

                if (!ValidateRootedProofDepths(nodes, edges, rootHash)) return AddRangeResult.InvalidProof;

                Stack<(TrieNode Node, TreePath Path)> pending = new();
                pending.Push((root, TreePath.Empty));
                // A proof node can appear at several paths, but the 64-nibble boundary bounds useful expansion.
                long remainingVisits = 65L * (nodes.Count + 1);
                while (pending.TryPop(out (TrieNode Node, TreePath Path) entry))
                {
                    if (--remainingVisits < 0) return AddRangeResult.InvalidProof;
                    (TrieNode node, TreePath path) = entry;
                    if (!IsCanonicalProofNode(node, nodes)) return AddRangeResult.InvalidProof;
                    if (node.IsLeaf)
                    {
                        if (path.Length + node.Key!.Length != 64) return AddRangeResult.InvalidProof;
                        TreePath leaf = path.Append(node.Key);
                        if (Intersects(leaf)) return AddRangeResult.InvalidProof;
                    }
                    else if (node.IsExtension)
                    {
                        if (node.Key is not { Length: > 0 } || path.Length + node.Key.Length >= 64)
                            return AddRangeResult.InvalidProof;
                        if (!VisitChild(node, ExtensionRlpChildIndex, path.Append(node.Key))) return AddRangeResult.InvalidProof;
                    }
                    else if (node.IsBranch && path.Length < 64)
                    {
                        for (int i = 0; i < 16; i++)
                            if (!VisitChild(node, i, path.Append(i))) return AddRangeResult.InvalidProof;
                    }
                    else return AddRangeResult.InvalidProof;
                }
                return alternate ? AddRangeResult.MissingRootHashInProofs : AddRangeResult.OK;

                bool Intersects(TreePath path) => start.CompareToTruncated(path, path.Length) <= 0
                    && limit.CompareToTruncated(path, path.Length) >= 0;

                bool VisitChild(TrieNode node, int index, TreePath path)
                {
                    if (!Intersects(path)) return true;
                    TrieNode? child;
                    if (node.GetChildHashAsValueKeccak(index, out ValueHash256 hash))
                    {
                        if (!nodes.TryGetValue(hash, out child)) return false;
                    }
                    else if (node.GetInlineNodeRlp(index) is { } rlp)
                    {
                        child = new TrieNode(NodeType.Unknown, rlp);
                        child.ResolveNode(NullTrieNodeResolver.Instance, path);
                    }
                    else return !node.IsExtension;

                    pending.Push((child, path));
                    return true;
                }
            }
            catch (Exception exception) when (IsInvalidProofException(exception))
            {
                return AddRangeResult.InvalidProof;
            }
        }

        /// <summary>
        /// Finds the only node of the proof that no other node references, and checks that every node is reachable from it.
        /// </summary>
        /// <param name="edges">The graph <see cref="ValidateProofGraph"/> returned; it holds every node, inline ones included.</param>
        private static bool TryFindConnectedRoot(Dictionary<ValueHash256, List<ValueHash256>> edges, out ValueHash256 root)
        {
            root = default;
            HashSet<ValueHash256> referenced = [];
            foreach (List<ValueHash256> children in edges.Values)
                foreach (ValueHash256 child in children) referenced.Add(child);
            bool found = false;
            foreach (ValueHash256 candidate in edges.Keys)
            {
                if (referenced.Contains(candidate)) continue;
                if (found) return false;
                root = candidate;
                found = true;
            }
            if (!found) return false;

            HashSet<ValueHash256> connected = [];
            Stack<ValueHash256> pending = new();
            pending.Push(root);
            while (pending.TryPop(out ValueHash256 hash))
            {
                if (!connected.Add(hash)) continue;
                foreach (ValueHash256 child in edges[hash]) pending.Push(child);
            }
            return connected.Count == edges.Count;
        }

        /// <summary>
        /// Checks that every proof node is canonical and that no chain of nodes is deeper than a key, and adds the
        /// inline children to <paramref name="nodes"/>.
        /// </summary>
        /// <returns>The children of each node that the proof holds, or <c>null</c> when the proof is invalid.</returns>
        private static Dictionary<ValueHash256, List<ValueHash256>>? ValidateProofGraph(Dictionary<ValueHash256, TrieNode> nodes)
        {
            // Each hash is queued once: the keys are unique, and an inline child is queued only when first added.
            Queue<ValueHash256> discovered = new(nodes.Keys);
            while (discovered.TryDequeue(out ValueHash256 hash))
            {
                TrieNode node = nodes[hash];
                if (!IsCanonicalProofNode(node, nodes)) return null;
                int count = node.IsBranch ? 16 : node.IsExtension ? 2 : 0;
                for (int i = node.IsExtension ? ExtensionRlpChildIndex : 0; i < count; i++)
                {
                    if (node.GetChildHashAsValueKeccak(i, out _)) continue;
                    if (node.GetInlineNodeRlp(i) is not { } rlp) continue;
                    ValueHash256 childHash = ValueKeccak.Compute(rlp);
                    if (nodes.ContainsKey(childHash)) continue;
                    TrieNode child = new(NodeType.Unknown, rlp, isDirty: false);
                    child.ResolveNode(NullTrieNodeResolver.Instance, TreePath.Empty);
                    nodes.Add(childHash, child);
                    discovered.Enqueue(childHash);
                }
            }

            Dictionary<ValueHash256, List<ValueHash256>> edges = [];
            foreach (KeyValuePair<ValueHash256, TrieNode> entry in nodes)
            {
                TrieNode node = entry.Value;
                if (!IsCanonicalProofNode(node, nodes)) return null;
                List<ValueHash256> children = [];
                edges.Add(entry.Key, children);
                int count = node.IsBranch ? 16 : node.IsExtension ? 2 : 0;
                for (int i = node.IsExtension ? ExtensionRlpChildIndex : 0; i < count; i++)
                {
                    if (node.GetChildHashAsValueKeccak(i, out ValueHash256 childHash))
                    {
                        if (nodes.ContainsKey(childHash)) children.Add(childHash);
                    }
                    else if (node.GetInlineNodeRlp(i) is { } rlp) children.Add(ValueKeccak.Compute(rlp));
                }
            }

            Dictionary<ValueHash256, int> depths = [];
            Queue<(ValueHash256 Hash, int Depth)> pending = new();
            foreach (ValueHash256 hash in nodes.Keys)
            {
                depths.Add(hash, 0);
                pending.Enqueue((hash, 0));
            }
            // Detached nodes may begin deeper; known edges establish a lower bound without assuming a root.
            long remainingVisits = 65L * nodes.Count;
            while (pending.TryDequeue(out (ValueHash256 Hash, int Depth) entry))
            {
                if (--remainingVisits < 0) return null;
                if (depths[entry.Hash] != entry.Depth) continue;
                TrieNode node = nodes[entry.Hash];
                int end = entry.Depth + (node.IsBranch ? 1 : node.Key!.Length);
                if (node.IsLeaf && end > 64 || node.IsExtension && end >= 64 || node.IsBranch && entry.Depth >= 64) return null;
                foreach (ValueHash256 childHash in edges[entry.Hash])
                {
                    if (end <= depths[childHash]) continue;
                    depths[childHash] = end;
                    pending.Enqueue((childHash, end));
                }
            }
            return edges;
        }

        /// <summary>
        /// Checks that every leaf reached from <paramref name="root"/> ends at a full key; passes when the proof does
        /// not hold <paramref name="root"/>.
        /// </summary>
        /// <param name="edges">The graph <see cref="ValidateProofGraph"/> returned for <paramref name="nodes"/>.</param>
        private static bool ValidateRootedProofDepths(Dictionary<ValueHash256, TrieNode> nodes,
            Dictionary<ValueHash256, List<ValueHash256>> edges, in ValueHash256 root)
        {
            if (!nodes.ContainsKey(root)) return true;
            HashSet<(ValueHash256 Hash, int Depth)> visited = [];
            Queue<(ValueHash256 Hash, int Depth)> pending = new();
            pending.Enqueue((root, 0));
            long remainingVisits = 65L * nodes.Count;
            while (pending.TryDequeue(out (ValueHash256 Hash, int Depth) entry))
            {
                if (!visited.Add(entry)) continue;
                if (--remainingVisits < 0) return false;
                TrieNode node = nodes[entry.Hash];
                int end = entry.Depth + (node.IsBranch ? 1 : node.Key!.Length);
                if (node.IsLeaf && end != 64 || node.IsExtension && end >= 64 || node.IsBranch && entry.Depth >= 64) return false;
                foreach (ValueHash256 childHash in edges[entry.Hash]) pending.Enqueue((childHash, end));
            }
            return true;
        }

        private static bool IsCanonicalProofNode(TrieNode node, Dictionary<ValueHash256, TrieNode> nodes)
        {
            RlpReader encoded = new(node.FullRlp.AsSpan());
            RlpReader reader = encoded.EnterSequence(out int itemLength);
            if (itemLength != encoded.Remaining) return false;
            if (node.IsBranch)
            {
                int children = 0;
                for (int i = 0; i < 16; i++)
                {
                    if (!ReadCanonicalChild(ref reader, nodes, out _, out bool empty)) return false;
                    if (!empty) children++;
                }
                if (children < 2 || !reader.ReadBytes().IsEmpty) return false;
            }
            else
            {
                ReadOnlySpan<byte> key = reader.ReadBytes();
                if (key.IsEmpty || key[0] >> 4 > 3 || (key[0] & 0x10) == 0 && (key[0] & 0x0f) != 0) return false;
                int pathLength = (key.Length - 1) * 2 + ((key[0] & 0x10) != 0 ? 1 : 0);
                if (node.IsLeaf)
                {
                    if (pathLength > 64 || (key[0] & 0x20) == 0 || reader.ReadBytes().IsEmpty) return false;
                }
                else if (node.IsExtension)
                {
                    if ((key[0] & 0x20) != 0 || pathLength is 0 or >= 64 ||
                        !ReadCanonicalChild(ref reader, nodes, out TrieNode? child, out bool empty) || empty ||
                        child is not null && !child.IsBranch) return false;
                }
                else return false;
            }
            return !reader.HasNext;
        }

        private static bool ReadCanonicalChild(ref RlpReader reader, Dictionary<ValueHash256, TrieNode> nodes,
            out TrieNode? child, out bool empty)
        {
            child = null;
            empty = false;
            if (reader.IsNextSequence)
            {
                ReadOnlySpan<byte> encoded = reader.ReadEncodedItem();
                if (encoded.Length >= 32) return false;
                new NodeRlpReader(encoded).ValidateNode();
                child = new TrieNode(NodeType.Unknown, encoded.ToArray());
                child.ResolveNode(NullTrieNodeResolver.Instance, TreePath.Empty);
                return IsCanonicalProofNode(child, nodes);
            }
            ReadOnlySpan<byte> value = reader.ReadBytes();
            if (value.IsEmpty)
            {
                empty = true;
                return true;
            }
            if (value.Length != 32) return false;
            if (nodes.TryGetValue(new ValueHash256(value), out child) && child.FullRlp.Length < 32) return false;
            return true;
        }

        internal static AddRangeResult VerifyStorageRange(ISnapTrieFactory factory, PathWithAccount account,
            IReadOnlyList<PathWithStorageSlot> slots, ValueHash256? startingHash, ValueHash256? limitHash, IByteArrayList? proofs)
        {
            using ISnapTree<PathWithStorageSlot> tree = factory.CreateStorageTree(account.Path);
            return BuildAndVerifyRoot(tree, slots, startingHash ?? ValueKeccak.Zero,
                limitHash ?? ValueKeccak.MaxValue, account.Account.StorageRoot, keepLeftLeaf: false, proofs).result;
        }

        internal static AddRangeResult VerifyAlternateStorageRange(ISnapTrieFactory factory, ValueHash256 accountPath,
            IReadOnlyList<PathWithStorageSlot> slots, ValueHash256? startingHash, ValueHash256? limitHash, IByteArrayList? proofs)
        {
            if (proofs is not { Count: > 0 }) return AddRangeResult.InvalidProof;
            try
            {
                Dictionary<ValueHash256, TrieNode> nodes = CreateProofNodeDict(proofs);
                if (ValidateProofGraph(nodes) is not { } edges
                    || !TryFindConnectedRoot(edges, out ValueHash256 candidateRoot)
                    || !ValidateRootedProofDepths(nodes, edges, candidateRoot))
                    return AddRangeResult.InvalidProof;
                using ISnapTree<PathWithStorageSlot> tree = factory.CreateStorageTree(accountPath);
                return BuildAndVerifyRoot(tree, slots, startingHash ?? ValueKeccak.Zero,
                    limitHash ?? ValueKeccak.MaxValue, candidateRoot, keepLeftLeaf: false, proofs, proofValidated: true).result;
            }
            catch (Exception exception) when (IsInvalidProofException(exception))
            {
                return AddRangeResult.InvalidProof;
            }
        }

        public static (AddRangeResult result, bool moreChildrenToRight, ArrayPoolList<PathWithAccount>? storageRoots, ArrayPoolList<ValueHash256>? codeHashes, Hash256 actualRootHash) AddAccountRange(
            ISnapTrieFactory factory,
            ulong blockNumber,
            in ValueHash256 expectedRootHash,
            in ValueHash256 startingHash,
            in ValueHash256 limitHash,
            IReadOnlyList<PathWithAccount> accounts,
            IByteArrayList? proofs = null
        ) => AddAccountRange(factory, blockNumber, expectedRootHash, startingHash, limitHash, accounts, proofs, partitionStart: null);

        /// <param name="partitionStart">
        /// The start of the account partition the range belongs to, which bounds what the range may clean up; the start
        /// of the key space when <c>null</c>.
        /// </param>
        public static (AddRangeResult result, bool moreChildrenToRight, ArrayPoolList<PathWithAccount>? storageRoots, ArrayPoolList<ValueHash256>? codeHashes, Hash256 actualRootHash) AddAccountRange(
            ISnapTrieFactory factory,
            ulong blockNumber,
            in ValueHash256 expectedRootHash,
            in ValueHash256 startingHash,
            in ValueHash256 limitHash,
            IReadOnlyList<PathWithAccount> accounts,
            IByteArrayList? proofs,
            ValueHash256? partitionStart
        )
        {
            using ISnapTree<PathWithAccount> tree = factory.CreateStateTree();

            (AddRangeResult result, bool moreChildrenToRight, _) = CommitRange(
                tree, accounts, startingHash, runStart: null, limitHash, expectedRootHash, proofs, partitionStart ?? ValueKeccak.Zero);
            if (result != AddRangeResult.OK)
                return (result, true, null, null, tree.RootHash);

            ArrayPoolList<PathWithAccount>? accountsWithStorage = null;
            ArrayPoolList<ValueHash256>? codeHashes = null;
            for (int index = 0; index < accounts.Count; index++)
            {
                PathWithAccount account = accounts[index];

                if (account.Account.HasStorage && account.Path <= limitHash)
                    (accountsWithStorage ??= new(0)).Add(account);

                if (account.Account.HasCode)
                    (codeHashes ??= new(0)).Add(account.Account.CodeHash);
            }

            return (AddRangeResult.OK, moreChildrenToRight, accountsWithStorage, codeHashes, tree.RootHash);
        }

        /// <param name="runStart">
        /// Where the consecutive ranges of this storage downloaded at its root, this one included, begin; no node
        /// reaching below it is persisted.
        /// </param>
        public static (AddRangeResult result, bool moreChildrenToRight, Hash256 actualRootHash, bool isRootPersisted) AddStorageRange(
            ISnapTrieFactory factory,
            PathWithAccount account,
            IReadOnlyList<PathWithStorageSlot> slots,
            in ValueHash256? startingHash,
            in ValueHash256 runStart,
            in ValueHash256? limitHash,
            IByteArrayList? proofs = null
        )
        {
            if (ContainsEmptyValue(slots))
                return (AddRangeResult.InvalidProof, true, Keccak.EmptyTreeHash, false);

            using ISnapTree<PathWithStorageSlot> tree = factory.CreateStorageTree(account.Path);

            ValueHash256 effectiveLimitHash = limitHash ?? Keccak.MaxValue;
            ValueHash256 effectiveStartingHash = startingHash ?? ValueKeccak.Zero;

            (AddRangeResult result, bool moreChildrenToRight, bool isRootPersisted) = CommitRange(
                tree, slots, effectiveStartingHash, runStart, effectiveLimitHash, account.Account.StorageRoot, proofs);
            if (result != AddRangeResult.OK)
                return (result, true, tree.RootHash, false);
            return (AddRangeResult.OK, moreChildrenToRight, tree.RootHash, isRootPersisted);
        }

        /// <summary>
        /// Verifies that <paramref name="accounts"/> and <paramref name="proofs"/> reconstruct
        /// <paramref name="expectedRootHash"/> for the range starting at <paramref name="startingHash"/>, without
        /// committing anything. Intended for single-account refresh against an isolated, empty-backed factory:
        /// the boundary nodes and the returned accounts are assembled in memory only to recompute the root, so an
        /// incomplete proof fails verification rather than being completed from (or racing) the live state DB.
        /// </summary>
        public static AddRangeResult VerifyAccountRange(
            ISnapTrieFactory factory,
            in ValueHash256 expectedRootHash,
            in ValueHash256 startingHash,
            in ValueHash256 limitHash,
            IReadOnlyList<PathWithAccount> accounts,
            IByteArrayList? proofs)
        {
            using ISnapTree<PathWithAccount> tree = factory.CreateStateTree();
            return BuildAndVerifyRoot(tree, accounts, startingHash, limitHash, expectedRootHash, keepLeftLeaf: false, proofs).result;
        }

        /// <summary>
        /// Verifies a storage range and writes its reconstructed nodes to a scratch trie store for proof export.
        /// </summary>
        /// <remarks>
        /// The factory must use an isolated store. Nodes needed for a proof can span paths outside the downloaded range.
        /// </remarks>
        public static AddRangeResult ReconstructStorageProofNodes(
            ISnapTrieFactory factory,
            PathWithAccount account,
            IReadOnlyList<PathWithStorageSlot> slots,
            in ValueHash256 startingHash,
            in ValueHash256 limitHash,
            IByteArrayList proofs)
        {
            if (ContainsEmptyValue(slots))
                return AddRangeResult.InvalidProof;

            using ISnapTree<PathWithStorageSlot> tree = factory.CreateStorageTree(account.Path);
            AddRangeResult result = BuildAndVerifyRoot(
                tree, slots, startingHash, limitHash, account.Account.StorageRoot, keepLeftLeaf: false, proofs).result;
            if (result == AddRangeResult.OK) tree.Commit(ValueKeccak.Zero, ValueKeccak.MaxValue);
            return result;
        }

        /// <summary>
        /// Whether any slot carries an empty value, which a storage range must not contain.
        /// </summary>
        /// <remarks>
        /// An empty value is a deletion, not a slot: the trie drops it, so the root still verifies, while the flat
        /// layout would store it.
        /// </remarks>
        private static bool ContainsEmptyValue(IReadOnlyList<PathWithStorageSlot> slots)
        {
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i].SlotRlpValue is not { Length: > 0 })
                    return true;
            }

            return false;
        }

        /// <summary>Converts entries to <see cref="PatriciaTree.BulkSetEntry"/>, tracking metrics.</summary>
        public static ArrayPoolListRef<PatriciaTree.BulkSetEntry> ToBulkSetEntries<T>(IReadOnlyList<T> entries) where T : ISnapEntry
        {
            ArrayPoolListRef<PatriciaTree.BulkSetEntry> bulkEntries = new(entries.Count);
            long totalBytes = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                T entry = entries[i];
                byte[] rlpValue = entry.ToRlpValue();
                bulkEntries.Add(new PatriciaTree.BulkSetEntry(entry.Path, rlpValue));
                totalBytes += rlpValue.Length;
            }
            Interlocked.Add(ref Metrics.SnapStateSynced, totalBytes);
            return bulkEntries;
        }

        /// <param name="runStart">
        /// Where the consecutive ranges of a storage trie downloaded at <paramref name="expectedRootHash"/> begin, or
        /// <c>null</c> for the account trie, whose leaves are persisted whatever their path reaches, as flat keeps no full
        /// account hash to rebuild a missing one from.
        /// </param>
        private static (AddRangeResult result, bool moreChildrenToRight, bool isRootPersisted) CommitRange<TEntry>(
            ISnapTree<TEntry> tree,
            IReadOnlyList<TEntry> entries,
            in ValueHash256 startingHash,
            in ValueHash256? runStart,
            in ValueHash256 limitHash,
            in ValueHash256 expectedRootHash,
            IByteArrayList? proofs,
            ValueHash256? accountPartitionStart = null) where TEntry : ISnapEntry
        {
            (AddRangeResult result, bool moreChildrenToRight) =
                BuildAndVerifyRoot(tree, entries, startingHash, limitHash, expectedRootHash, keepLeftLeaf: runStart is not null, proofs);

            if (result != AddRangeResult.OK)
                return (result, true, false);

            // The upper bound is used to prevent proof nodes that covers next range from being persisted, except if
            // this is the last range. This prevent double node writes per path which break flat. It also prevent leaf o
            // that is after the range from being persisted, which prevent double write again.
            ValueHash256 lastPath = entries.Count == 0 ? limitHash : entries[entries.Count - 1].Path;
            ValueHash256 upperBound = lastPath;
            if (upperBound > limitHash)
            {
                upperBound = limitHash;
            }
            else
            {
                if (!moreChildrenToRight) upperBound = ValueKeccak.MaxValue;
            }

            // A storage node is persisted only when its whole path lies within [runStart, upperBound]: one reaching
            // further stands for slots another range writes, maybe at another root, and would hide them from healing.
            // The range continuing this one at the same root persists what reaches past it.
            if (runStart is not null) upperBound = moreChildrenToRight && lastPath < limitHash ? lastPath : limitHash;

            ValueHash256 cleanupEnd = accountPartitionStart is not null && limitHash < upperBound ? limitHash : upperBound;
            ValueHash256 cleanupStart = accountPartitionStart ?? runStart ?? ValueKeccak.Zero;
            tree.SetCleanupBounds(cleanupStart, cleanupEnd);

            bool isRootPersisted = tree.Commit(runStart ?? ValueKeccak.Zero, upperBound);
            return (AddRangeResult.OK, moreChildrenToRight, isRootPersisted);
        }

        /// <summary>
        /// Fills the boundary proof nodes and bulk-sets the range entries into <paramref name="tree"/> in memory,
        /// then checks that the recomputed root equals <paramref name="expectedRootHash"/>. Nothing is committed.
        /// </summary>
        private static (AddRangeResult result, bool moreChildrenToRight) BuildAndVerifyRoot<TEntry>(
            ISnapTree<TEntry> tree,
            IReadOnlyList<TEntry> entries,
            in ValueHash256 startingHash,
            in ValueHash256 limitHash,
            in ValueHash256 expectedRootHash,
            bool keepLeftLeaf,
            IByteArrayList? proofs,
            bool proofValidated = false) where TEntry : ISnapEntry
        {
            if (!proofValidated && typeof(TEntry) == typeof(PathWithStorageSlot) && proofs is { Count: > 0 })
            {
                try
                {
                    Dictionary<ValueHash256, TrieNode> originalNodes = CreateProofNodeDict(proofs);
                    if (ValidateProofGraph(originalNodes) is not { } edges || !ValidateRootedProofDepths(originalNodes, edges, expectedRootHash))
                        return (AddRangeResult.InvalidProof, false);
                }
                catch (Exception exception) when (IsInvalidProofException(exception))
                {
                    return (AddRangeResult.InvalidProof, false);
                }
            }

            // Without entries a proof is a proof of absence: on its own it has to rebuild the root with all of
            // [startingHash, limitHash] cleared, which leaves nothing more to fetch in the range.
            bool isProofOfAbsence = entries.Count == 0;
            if (isProofOfAbsence && proofs is not { Count: > 0 })
                return (AddRangeResult.EmptyRange, false);

            // Validate sorting order
            for (int i = 1; i < entries.Count; i++)
            {
                if (entries[i - 1].Path.CompareTo(entries[i].Path) >= 0)
                    return (AddRangeResult.InvalidOrder, false);
            }

            if (!isProofOfAbsence && entries[0].Path < startingHash)
                return (AddRangeResult.InvalidOrder, false);

            ValueHash256 lastPath = isProofOfAbsence ? limitHash : entries[entries.Count - 1].Path;

            AddRangeResult result;
            bool moreChildrenToRight;
            try
            {
                (result, moreChildrenToRight) =
                    FillBoundaryTree(tree, startingHash, lastPath, limitHash, expectedRootHash, keepLeftLeaf, isProofOfAbsence ? (ValueHash256?)null : entries[0].Path, proofs);
                // The tree holds only the proof nodes, so the bulk set loads a node only when an entry reaches a child
                // the proof keeps as a hash, such as a leaf beside the range: the entries do not fit the proof.
                if (result == AddRangeResult.OK) tree.BulkSetAndUpdateRootHash(entries);
            }
            catch (Exception exception) when (IsInvalidProofException(exception))
            {
                return (AddRangeResult.InvalidProof, false);
            }

            if (result != AddRangeResult.OK)
                return (result, false);

            if (tree.RootHash.ValueHash256 != expectedRootHash)
                return (AddRangeResult.DifferentRootHash, false);

            return (AddRangeResult.OK, moreChildrenToRight && !isProofOfAbsence);
        }

        private static bool IsInvalidProofException(Exception exception)
        {
            if (exception is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    if (!IsInvalidProofException(inner)) return false;
                return true;
            }
            return exception is TrieException or RlpReaderException;
        }

        [SkipLocalsInit]
        private static (AddRangeResult result, bool moreChildrenToRight) FillBoundaryTree<TEntry>(
            ISnapTree<TEntry> tree,
            in ValueHash256? startingHash,
            in ValueHash256 endHash,
            in ValueHash256 limitHash,
            in ValueHash256 expectedRootHash,
            bool keepLeftLeaf,
            in ValueHash256? firstEntryPath,
            IByteArrayList? proofs = null
        ) where TEntry : ISnapEntry
        {
            if (proofs is null || proofs.Count == 0)
            {
                return (AddRangeResult.OK, false);
            }

            ArgumentNullException.ThrowIfNull(tree);

            ValueHash256 effectiveStartingHash = startingHash ?? ValueKeccak.Zero;
            using ArrayPoolList<SnapProofNode> sortedBoundaryList = new(0);

            Dictionary<ValueHash256, int> dict = CreateProofDict(proofs);

            if (!dict.TryGetValue(expectedRootHash, out int rootIndex))
            {
                return (AddRangeResult.MissingRootHashInProofs, true);
            }

            NodeRlpReader root = new(proofs[rootIndex]);
            if (firstEntryPath is null && root.IsLeaf)
            {
                // A root leaf is the trie's only key, and the walk below clears nothing under it: a proof of absence
                // holds only if that key is outside the range.
                ValueHash256 leafPath = TreePath.FromNibble(root.Key).Path;
                if (leafPath >= effectiveStartingHash && leafPath <= endHash)
                {
                    return (AddRangeResult.InvalidProof, true);
                }
            }

            if (dict.Count == 1 && root.IsLeaf)
            {
                // Special case with some server sending proof where the root is the same as the only path.
                // Without this the proof's IsBoundaryNode flag will cause the key to not get saved.
                TreePath rootPath = TreePath.FromNibble(root.Key);
                if (rootPath.Length == 64 && rootPath.Path.Equals(endHash))
                {
                    return (AddRangeResult.OK, false);
                }
            }

            TreePath leftBoundaryPath = TreePath.FromPath(effectiveStartingHash.Bytes);
            TreePath rightBoundaryPath = TreePath.FromPath(endHash.Bytes);

            // For when in very-very unlikely case where the last remaining address is Keccak.MaxValue, (who knows why,
            // the chain have special handling for it maybe) and it is not included the returned account range, (again,
            // very-very unlikely), we want `moreChildrenToRight` to return true.
            bool noLimit = limitHash == ValueKeccak.MaxValue;

            // Connect the proof nodes starting from state root.
            // It also remove child path which is within the start/end range. If key are missing, the resolved
            // hash will not match.
            Stack<int> proofNodesToProcess = new();

            proofNodesToProcess.Push(sortedBoundaryList.Count);
            sortedBoundaryList.Add(new SnapProofNode(rootIndex, TreePath.Empty, -1, 0, 0));

            bool moreChildrenToRight = false;
            long remainingVisits = 65L * (dict.Count + 1);
            while (proofNodesToProcess.Count > 0)
            {
                if (--remainingVisits < 0) return (AddRangeResult.InvalidProof, true);
                int nodeIndex = proofNodesToProcess.Pop();
                TreePath path = sortedBoundaryList[nodeIndex].Path;
                NodeRlpReader node = new(proofs[sortedBoundaryList[nodeIndex].ProofIndex]);

                if (node.IsExtension)
                {
                    if (node.Key is not { Length: > 0 })
                    {
                        return (AddRangeResult.InvalidProofNode, true);
                    }

                    if (node.GetChildHashAsValueKeccak(ExtensionRlpChildIndex, out ValueHash256 childKeccak))
                    {
                        TreePath childPath = path.Append(node.Key);

                        moreChildrenToRight |= childPath.Path > limitHash;

                        if (childPath.CompareTo(leftBoundaryPath.Truncate(childPath.Length)) >= 0)
                        {
                            if (dict.TryGetValue(childKeccak, out int child))
                            {
                                proofNodesToProcess.Push(sortedBoundaryList.Count);
                                sortedBoundaryList.Add(new SnapProofNode(child, childPath, nodeIndex, 0, 0));
                            }
                            else if (childPath.CompareTo(rightBoundaryPath.Truncate(childPath.Length)) <= 0)
                            {
                                // The child's keys overlap [start, end]: the path of the start or of the end runs through
                                // this extension, or it is a root extension inside the range. Kept as a hash, the child
                                // would stand for every key of the range under it: the entries could leave them out and
                                // the root would still match.
                                return (AddRangeResult.InvalidProof, true);
                            }
                        }
                    }
                }
                else if (node.IsBranch)
                {
                    int left = leftBoundaryPath.CompareToTruncated(path, path.Length) == 0 ? leftBoundaryPath[path.Length] : 0;
                    int right = rightBoundaryPath.CompareToTruncated(path, path.Length) == 0 ? rightBoundaryPath[path.Length] : 15;

                    int maxIndex = moreChildrenToRight ? right : 15;

                    ushort clearedChildren = 0;
                    for (int ci = left; ci <= maxIndex; ci++)
                    {
                        bool hasKeccak = node.GetChildHashAsValueKeccak(ci, out ValueHash256 childKeccak);
                        int childProofIndex = -1;
                        if (hasKeccak && dict.TryGetValue(childKeccak, out int proofIndex))
                        {
                            childProofIndex = proofIndex;
                        }

                        NodeRlpReader child = default;
                        bool hasChild = childProofIndex >= 0;
                        if (hasChild)
                        {
                            child = new NodeRlpReader(proofs[childProofIndex]);
                        }
                        else
                        {
                            // Note: be careful with inline node. Inline node is not set in the proof dictionary
                            ReadOnlySpan<byte> inlineRlp = node.GetInlineNodeRlp(ci);
                            if (!inlineRlp.IsEmpty)
                            {
                                child = new NodeRlpReader(inlineRlp);
                                hasChild = true;
                            }
                        }

                        // The limit may have lower nibble that is less than the path's current nibble, even if upper
                        // nibble is higher. So need to check whole path
                        TreePath childPath = path.Append(ci);
                        moreChildrenToRight |= (hasKeccak || hasChild) && (ci > right && (childPath.Path <= limitHash || noLimit));

                        if (ci >= left && ci <= right)
                        {
                            // Clear child within boundary
                            clearedChildren |= (ushort)(1 << ci);
                        }

                        if (hasChild && !hasKeccak && (ci == left || ci == right))
                        {
                            // Inline node at boundary. Need to be set back or keccak will be incorrect.
                            // but must not be set as part of boundary list or break stitching.
                            TreePath wholePath = childPath.Append(child.Key);
                            if (leftBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) > 0 || rightBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) < 0)
                            {
                                clearedChildren &= (ushort)~(1 << ci);
                            }
                        }

                        if (hasKeccak && (ci == left || ci == right) && hasChild)
                        {
                            if (child.IsBranch)
                            {
                                clearedChildren &= (ushort)~(1 << ci);

                                proofNodesToProcess.Push(sortedBoundaryList.Count);
                                sortedBoundaryList.Add(new SnapProofNode(childProofIndex, childPath, nodeIndex, ci, 0));
                            }
                            else if (child.IsExtension)
                            {
                                // If its an extension, its path + key must be outside or equal to the boundary.
                                TreePath wholePath = childPath.Append(child.Key);
                                if (leftBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) >= 0 || rightBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) <= 0)
                                {
                                    clearedChildren &= (ushort)~(1 << ci);
                                    proofNodesToProcess.Push(sortedBoundaryList.Count);
                                    sortedBoundaryList.Add(new SnapProofNode(childProofIndex, childPath, nodeIndex, ci, 0));
                                }
                            }
                            else
                            {
                                // If its a leaf, its path + key must be outside the boundary.
                                TreePath wholePath = childPath.Append(child.Key);
                                if (keepLeftLeaf && leftBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) > 0)
                                {
                                    // The leaf before the range: its path reaches into this range, so the range it
                                    // belongs to does not persist it. Kept as a node, it is persisted here when this
                                    // range continues that one at the same root, and refused by the lower bound
                                    // otherwise. The entries start past it, so one under its path does not fit the proof.
                                    if (firstEntryPath is { } firstEntry && TreePath.FromPath(firstEntry.Bytes).CompareToTruncated(childPath, childPath.Length) == 0)
                                        return (AddRangeResult.InvalidProof, true);

                                    clearedChildren &= (ushort)~(1 << ci);
                                    sortedBoundaryList.Add(new SnapProofNode(childProofIndex, childPath, nodeIndex, ci, 0));
                                }
                                else if (leftBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) > 0 || rightBoundaryPath.CompareToTruncated(wholePath, wholePath.Length) < 0)
                                {
                                    // Leaf are range proof, proof that the range covers the requested path.
                                    // But we dont persist them as it should be persisted by the range itself through
                                    // other range.
                                    clearedChildren &= (ushort)~(1 << ci);
                                }
                            }
                        }
                    }

                    sortedBoundaryList[nodeIndex] = sortedBoundaryList[nodeIndex] with { ClearedChildren = clearedChildren };
                }
            }

            tree.SetRootFromProof(proofs, sortedBoundaryList);
            return (AddRangeResult.OK, moreChildrenToRight);
        }

        /// <summary>The proof's nodes by hash, keeping the encoding they were received in, for validating the proof's shape.</summary>
        private static Dictionary<ValueHash256, TrieNode> CreateProofNodeDict(IByteArrayList proofs)
        {
            Dictionary<ValueHash256, TrieNode> dict = [];

            for (int i = 0; i < proofs.Count; i++)
            {
                new NodeRlpReader(proofs[i]).ValidateNode();
                TrieNode node = new(NodeType.Unknown, proofs[i].ToArray(), isDirty: false);
                node.IsBoundaryProofNode = true;

                TreePath emptyPath = TreePath.Empty;
                node.ResolveNode(UnknownNodeResolver.Instance, emptyPath);
                node.ResolveKey(UnknownNodeResolver.Instance, ref emptyPath);

                dict[node.Keccak] = node;
            }

            return dict;
        }

        private static Dictionary<ValueHash256, int> CreateProofDict(IByteArrayList proofs)
        {
            Dictionary<ValueHash256, int> dict = [];

            for (int i = 0; i < proofs.Count; i++)
            {
                ReadOnlySpan<byte> proof = proofs[i];

                // Rejects a malformed proof even when no path reaches it.
                new NodeRlpReader(proof).ValidateNode();

                dict[ValueKeccak.Compute(proof)] = i;
            }

            return dict;
        }
    }
}
