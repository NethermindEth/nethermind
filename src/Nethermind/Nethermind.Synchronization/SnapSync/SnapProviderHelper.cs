// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.State.Snap;
using Nethermind.Trie;

namespace Nethermind.Synchronization.SnapSync
{
    public static class SnapProviderHelper
    {
        private const int ExtensionRlpChildIndex = 1;

        public static (AddRangeResult result, bool moreChildrenToRight, List<PathWithAccount>? storageRoots, List<ValueHash256>? codeHashes, Hash256 actualRootHash) AddAccountRange(
            ISnapTrieFactory factory,
            ulong blockNumber,
            in ValueHash256 expectedRootHash,
            in ValueHash256 startingHash,
            in ValueHash256 limitHash,
            IReadOnlyList<PathWithAccount> accounts,
            IByteArrayList? proofs = null
        )
        {
            using ISnapTree<PathWithAccount> tree = factory.CreateStateTree();

            (AddRangeResult result, bool moreChildrenToRight, _) = CommitRange(
                tree, accounts, startingHash, runStart: null, limitHash, expectedRootHash, proofs);
            if (result != AddRangeResult.OK)
                return (result, true, null, null, tree.RootHash);

            List<PathWithAccount>? accountsWithStorage = null;
            List<ValueHash256>? codeHashes = null;
            for (int index = 0; index < accounts.Count; index++)
            {
                PathWithAccount account = accounts[index];

                if (account.Account.HasStorage && account.Path <= limitHash)
                    (accountsWithStorage ??= []).Add(account);

                if (account.Account.HasCode)
                    (codeHashes ??= []).Add(account.Account.CodeHash);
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
            IByteArrayList? proofs) where TEntry : ISnapEntry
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
            IByteArrayList? proofs) where TEntry : ISnapEntry
        {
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
            }
            catch (Exception)
            {
                return (AddRangeResult.InvalidProof, false);
            }

            if (result != AddRangeResult.OK)
                return (result, false);

            try
            {
                tree.BulkSetAndUpdateRootHash(entries);
            }
            catch (MissingTrieNodeException)
            {
                // The tree holds only the proof nodes, so the bulk set loads a node only when an entry reaches a child
                // the proof keeps as a hash, such as a leaf beside the range: the entries do not fit the proof.
                return (AddRangeResult.InvalidProof, false);
            }

            if (tree.RootHash.ValueHash256 != expectedRootHash)
                return (AddRangeResult.DifferentRootHash, false);

            return (AddRangeResult.OK, moreChildrenToRight && !isProofOfAbsence);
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
            List<SnapProofNode> sortedBoundaryList = [];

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
            while (proofNodesToProcess.Count > 0)
            {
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
