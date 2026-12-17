// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.Synchronization.FastSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.State.Flat.Sync;

public class FlatTreeSyncStore(
    IPersistence persistence,
    IPersistenceManager persistenceManager,
    ILogManager logManager,
    IHistoryPivotSeeder? historyPivotSeeder,
    FlatTrieVerifier? trieVerifier,
    FlatSyncState syncState,
    StorageTrieBucketizer? bucketizer = null) : ITreeSyncStore
{
    // For flat, one cannot continue syncing after finalization as it will corrupt existing state.
    private bool _wasFinalized = false;

    private int _bucketized;

    // The state leaves that RemoveMismatchedNode took out, by path, which SaveNode compares a new node at the path with.
    // Without one, SaveNode deletes the whole range of the new node, which for a leaf reads all storage of its account.
    private readonly ConcurrentDictionary<TreePath, TrieNode> _removedLeaves = new();

    // The children of the state branches and extensions that RemoveMismatchedNode took out, by path, with the children
    // anything was saved under since: what SaveNode deletes the missing children of when it saves a branch at the path. An
    // extension has the first nibble of its key as its only child. Without one, SaveNode deletes every child range the new
    // branch lacks, which below the storage key prefix reads all storage of the accounts under the branch, as healing does
    // each round for the parent of a large contract. A full tracker deliberately falls back to that conservative deletion.
    internal const int MaxRemovedBranchCount = 1 << 10;
    private readonly ConcurrentDictionary<TreePath, ushort> _removedBranches = new(Environment.ProcessorCount, MaxRemovedBranchCount);
    private readonly Lock _removedBranchesLock = new();
    private int _removedBranchCount;
    private int _deepestRemovedBranch = -1;

    // Shallower, the ranges of the children a branch lacks hold the keys of no other account under it.
    private const int RemovedBranchMinLength = BasePersistence.StoragePrefixPortion * 2;

    internal readonly record struct DeletionRange(ValueHash256 From, ValueHash256 To);

    public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => NodeExists(address, in path, in hash, out _);

    public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode)
    {
        ValueHash256? storedHash = HashStoredNode(address, path);
        mayHaveMismatchedNode = storedHash is not null && storedHash != hash;
        return storedHash == hash;
    }

    /// <inheritdoc />
    public bool NodeExistsOrRemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
        ValueHash256? storedHash = HashStoredNode(reader, address, path);
        if (storedHash is null) return false;
        if (storedHash == hash) return true;

        // Keep the old removal invariant: a mismatch that still needs cleanup cannot be healed after finalization.
        if (_wasFinalized) throw new InvalidOperationException("Db was finalized");

        using IPersistence.IWriteBatch writeBatch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        RemoveMismatchedNode(reader, writeBatch, address, path);
        return false;
    }

    public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash)
    {
        if (_wasFinalized) throw new InvalidOperationException("Db was finalized");
        _ = NodeExistsOrRemoveMismatchedNode(address, in path, in hash);
    }

    /// <summary>Rehashes the node stored at the path, if any.</summary>
    private ValueHash256? HashStoredNode(Hash256? address, in TreePath path)
    {
        using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
        return HashStoredNode(reader, address, path);
    }

    private static ValueHash256? HashStoredNode(IPersistence.IPersistenceReader reader, Hash256? address, in TreePath path)
    {
        ValueHash256 computedHash = default;
        bool found = address is null
            ? reader.TryLoadStateRlp(path, ReadFlags.None, static (data, result) => result[0] = ValueKeccak.Compute(data), new Span<ValueHash256>(ref computedHash))
            : reader.TryLoadStorageRlp(address, path, ReadFlags.None, static (data, result) => result[0] = ValueKeccak.Compute(data), new Span<ValueHash256>(ref computedHash));
        return found ? computedHash : (ValueHash256?)null;
    }

    private void RemoveMismatchedNode(IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch writeBatch,
        Hash256? address, in TreePath path)
    {
        // A null span deletes the key.
        if (address is null)
        {
            TrieNode? removed = ReadExistingNode(reader, null, path);
            if (removed is { IsLeaf: true }) _removedLeaves[path] = removed;
            else if (removed is not null && path.Length >= RemovedBranchMinLength)
                RecordRemovedBranch(path, removed.IsBranch ? ChildMask(removed) : (ushort)(1 << removed.Key![0]));
            writeBatch.SetStateTrieNode(path, default);
        }
        else writeBatch.SetStorageTrieNode(address, path, default);
    }

    public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data)
    {
        if (_wasFinalized) throw new InvalidOperationException("Db was finalized");

        using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
        using IPersistence.IWriteBatch writeBatch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);

        TrieNode node = new(NodeType.Unknown, data.ToArray());
        node.ResolveNode(NullTrieNodeResolver.Instance, path);

        TrieNode? existingNode = ReadExistingNode(reader, address, path);

        if (address is null)
        {
            if (_removedLeaves.TryRemove(path, out TrieNode? removedLeaf)) existingNode ??= removedLeaf;
            bool branchRemoved = TryRemoveRemovedBranch(path, out ushort removedBranchChildren);
            // A leaf writes its account at its full path, which can be under a removed leaf below the node.
            TreePath written = node.IsLeaf ? path.Append(node.Key) : path;
            ForgetRemovedLeavesAbove(written, savedNodeLength: path.Length, writtenAccount: node.IsLeaf ? written.Path : null);
            AddToRemovedBranchesAbove(written);
            if (existingNode is null && branchRemoved && node.IsBranch)
                RequestStateDeletion(writeBatch, path, node, removedBranchChildren);
            else
                RequestStateDeletion(writeBatch, path, node, existingNode);

            writeBatch.SetStateTrieNode(path, data);
            FlatEntryWriter.WriteAccountFlatEntries(writeBatch, path, node);
        }
        else
        {
            TreePath account = new(address.ValueHash256, 64);
            ForgetRemovedLeavesAbove(account, savedNodeLength: 0, writtenAccount: address.ValueHash256);
            AddToRemovedBranchesAbove(account);
            RequestStorageDeletion(writeBatch, address, path, node, existingNode);

            writeBatch.SetStorageTrieNode(address, path, data);
            FlatEntryWriter.WriteStorageFlatEntries(writeBatch, address, path, node);
        }
    }

    /// <summary>
    /// Forgets the removed leaves above <paramref name="written"/> that a state node or another account is written
    /// under: a round that moved on to another root can save those there before the leaf is saved again, so the leaf no
    /// longer stands for all the path holds. The storage of the leaf account is saved before the leaf, and kept by it.
    /// </summary>
    /// <param name="written">The full path of the account for a leaf or a storage node, else the path of the node.</param>
    /// <param name="savedNodeLength">The length of the path of the state node saved, or 0 for a storage node.</param>
    /// <param name="writtenAccount">The account written, if any.</param>
    private void ForgetRemovedLeavesAbove(in TreePath written, int savedNodeLength, ValueHash256? writtenAccount)
    {
        if (_removedLeaves.IsEmpty) return;
        for (int length = 0; length < written.Length; length++)
        {
            TreePath ancestor = written.Truncate(length);
            if (_removedLeaves.TryGetValue(ancestor, out TrieNode? leaf)
                && (length < savedNodeLength || ancestor.Append(leaf.Key).ToLowerBoundPath() != writtenAccount))
                _removedLeaves.TryRemove(ancestor, out _);
        }
    }

    private void RecordRemovedBranch(in TreePath path, ushort children)
    {
        lock (_removedBranchesLock)
        {
            if (_removedBranches.TryGetValue(path, out ushort recorded))
            {
                _removedBranches[path] = (ushort)(recorded | children);
                return;
            }

            if (Volatile.Read(ref _removedBranchCount) >= MaxRemovedBranchCount) return;

            if (path.Length > _deepestRemovedBranch) Volatile.Write(ref _deepestRemovedBranch, path.Length);
            // Publish the hints before the mask: readers that observe the mask must not be able to observe an
            // undercount or too-shallow bound and skip tracking it.
            Interlocked.Increment(ref _removedBranchCount);
            _removedBranches[path] = children;
        }
    }

    private bool TryRemoveRemovedBranch(in TreePath path, out ushort children)
    {
        if (!_removedBranches.TryRemove(path, out children)) return false;
        Interlocked.Decrement(ref _removedBranchCount);
        return true;
    }

    /// <summary>
    /// Adds the child that <paramref name="written"/> is under to each removed branch above it: a round that moved on to
    /// another root can save nodes under a child the removed branch did not have, which a branch saved later at its path
    /// has to delete if it does not have the child either.
    /// </summary>
    private void AddToRemovedBranchesAbove(in TreePath written)
    {
        if (Volatile.Read(ref _removedBranchCount) == 0) return;
        int deepest = Math.Min(Volatile.Read(ref _deepestRemovedBranch), written.Length - 1);
        for (int length = RemovedBranchMinLength; length <= deepest; length++)
        {
            TreePath ancestor = written.Truncate(length);
            ushort child = (ushort)(1 << written[length]);
            while (_removedBranches.TryGetValue(ancestor, out ushort children) && (children & child) == 0
                   && !_removedBranches.TryUpdate(ancestor, (ushort)(children | child), children))
            {
            }
        }
    }

    private static ushort ChildMask(TrieNode branch)
    {
        ushort children = 0;
        for (int i = 0; i < 16; i++)
        {
            if (!branch.IsChildNull(i)) children |= (ushort)(1 << i);
        }

        return children;
    }

    private static TrieNode? ReadExistingNode(IPersistence.IPersistenceReader reader, Hash256? address, TreePath path)
    {
        byte[]? existingData = null;
        _ = address is null
            ? reader.TryLoadStateRlp(path, ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref existingData))
            : reader.TryLoadStorageRlp(address, path, ReadFlags.None, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref existingData));
        if (existingData is null) return null;

        TrieNode existingNode = new(NodeType.Unknown, existingData);
        existingNode.ResolveNode(NullTrieNodeResolver.Instance, path);
        return existingNode;
    }

    private static void RequestStateDeletion(IPersistence.IWriteBatch writeBatch, in TreePath path, TrieNode newNode, TrieNode? existingNode)
    {
        RefList16<DeletionRange> ranges = new();
        ComputeDeletionRanges(path, newNode, existingNode, ref ranges);
        RequestStateDeletion(writeBatch, path, newNode, ref ranges);
    }

    private static void RequestStateDeletion(IPersistence.IWriteBatch writeBatch, in TreePath path, TrieNode newBranch, ushort existingChildren)
    {
        RefList16<DeletionRange> ranges = new();
        ComputeToBranchDeletionRanges(path, newBranch, existingChildren, ref ranges);
        RequestStateDeletion(writeBatch, path, newBranch, ref ranges);
    }

    private static void RequestStateDeletion(IPersistence.IWriteBatch writeBatch, in TreePath path, TrieNode newNode, ref RefList16<DeletionRange> ranges)
    {
        if (ranges.Count == 0) return;

        ValueHash256? keptAccount = newNode.IsLeaf ? path.Append(newNode.Key).ToLowerBoundPath() : null;
        foreach (DeletionRange range in ranges.AsSpan())
        {
            writeBatch.SelfDestructRange(range.From, range.To, keptAccount);
            writeBatch.DeleteAccountRange(range.From, range.To);
            writeBatch.DeleteStateTrieNodeRange(range.From, range.To);
        }
    }

    private void RequestStorageDeletion(IPersistence.IWriteBatch writeBatch, Hash256 address, in TreePath path, TrieNode newNode, TrieNode? existingNode)
    {
        ValueHash256 addressHash = address.ValueHash256;
        RefList16<DeletionRange> ranges = new();
        ComputeDeletionRanges(path, newNode, existingNode, ref ranges);
        foreach (DeletionRange range in ranges.AsSpan())
        {
            writeBatch.DeleteStorageRange(addressHash, range.From, range.To);
            writeBatch.DeleteStorageTrieNodeRange(addressHash, range.From, range.To);
        }
    }

    /// <summary>
    /// Computes the deletion ranges when replacing an existing node with a new node.
    /// Only generates ranges for areas where existing had data but new doesn't.
    /// When existingNode is null, assumes full coverage and deletes everything outside new node's coverage.
    /// </summary>
    internal static void ComputeDeletionRanges(in TreePath path, TrieNode newNode, TrieNode? existingNode, ref RefList16<DeletionRange> ranges)
    {
        switch (newNode.NodeType)
        {
            case NodeType.Branch:
                ComputeToBranchDeletionRanges(path, newNode, existingNode, ref ranges);
                break;
            case NodeType.Leaf:
                ComputeToLeafDeletionRanges(path, newNode, existingNode, ref ranges);
                break;
            case NodeType.Extension:
                ComputeToExtensionDeletionRanges(path, newNode, existingNode, ref ranges);
                break;
        }
    }

    /// <summary>
    /// To Branch: If existing is also Branch, only delete where existing had a child but new doesn't.
    /// If existing is a Leaf or Extension, only delete under its first nibble where new has no hash reference.
    /// Otherwise delete all ranges where new has no hash reference.
    /// </summary>
    private static void ComputeToBranchDeletionRanges(in TreePath path, TrieNode newNode, TrieNode? existingNode, ref RefList16<DeletionRange> ranges)
    {
        ushort existingChildren = existingNode switch
        {
            null => ushort.MaxValue,
            { NodeType: NodeType.Branch } => ChildMask(existingNode),
            _ => (ushort)(1 << existingNode.Key![0]),
        };
        ComputeToBranchDeletionRanges(path, newNode, existingChildren, ref ranges);
    }

    /// <summary>
    /// Deletes the ranges of the children in <paramref name="existingChildren"/> that the new branch has no hash reference to.
    /// </summary>
    /// <remarks>
    /// An inline child has no hash, so its range is deleted too: the existing child may also be inline, and is then
    /// deleted instead of assumed empty.
    /// </remarks>
    internal static void ComputeToBranchDeletionRanges(in TreePath path, TrieNode newNode, ushort existingChildren, ref RefList16<DeletionRange> ranges)
    {
        int? nibbleRangeStart = null;
        for (int i = 0; i < 16; i++)
        {
            bool needsDelete = (existingChildren & (1 << i)) != 0 && !newNode.GetChildHashAsValueKeccak(i, out _);
            if (needsDelete)
            {
                nibbleRangeStart ??= i;
            }
            else if (nibbleRangeStart.HasValue)
            {
                ranges.Add(ComputeSubtreeRangeForNibble(path, nibbleRangeStart.Value, i - 1));
                nibbleRangeStart = null;
            }
        }

        if (nibbleRangeStart.HasValue)
        {
            ranges.Add(ComputeSubtreeRangeForNibble(path, nibbleRangeStart.Value, 15));
        }
    }

    /// <summary>
    /// To Leaf: If existing is also Leaf with same key, no deletion needed.
    /// Otherwise delete the whole subtree.
    /// </summary>
    private static void ComputeToLeafDeletionRanges(TreePath path, TrieNode newNode, TrieNode? existingNode, ref RefList16<DeletionRange> ranges)
    {
        if (existingNode is not { NodeType: NodeType.Leaf } || !newNode.Key.SequenceEqual(existingNode.Key))
            ranges.Add(ComputeSubtreeRange(path));
    }

    /// <summary>
    /// To Extension: If existing is also Extension with same key, no deletion needed.
    /// Otherwise delete gaps before and after the extension's subtree.
    /// </summary>
    private static void ComputeToExtensionDeletionRanges(TreePath path, TrieNode newNode, TrieNode? existingNode, ref RefList16<DeletionRange> ranges)
    {
        if (existingNode is { NodeType: NodeType.Extension } && newNode.Key.SequenceEqual(existingNode.Key))
            return;

        TreePath extendedPath = path.Append(newNode.Key);

        // Gap before the extension
        ValueHash256 subtreeStart = path.ToLowerBoundPath();
        ValueHash256 extensionStart = extendedPath.ToLowerBoundPath();
        if (extensionStart.CompareTo(subtreeStart) > 0)
            ranges.Add(new DeletionRange(subtreeStart, extensionStart.DecrementPath()));

        // Gap after the extension
        ValueHash256 extensionEnd = extendedPath.ToUpperBoundPath();
        ValueHash256 afterExtension = extensionEnd.IncrementPath();
        ValueHash256 subtreeEnd = path.ToUpperBoundPath();
        if (afterExtension.CompareTo(subtreeEnd) <= 0)
            ranges.Add(new DeletionRange(afterExtension, subtreeEnd));
    }

    /// <summary>
    /// Compute the range of full paths covered by a subtree rooted at childPath.
    /// </summary>
    private static DeletionRange ComputeSubtreeRange(in TreePath childPath) =>
        new(childPath.ToLowerBoundPath(), childPath.ToUpperBoundPath());

    /// <summary>
    /// Compute the merged range covering path.from.0000... to path.to.ffff... for a nibble range.
    /// </summary>
    private static DeletionRange ComputeSubtreeRangeForNibble(TreePath path, int from, int to) =>
        new(path.Append(from).ToLowerBoundPath(), path.Append(to).ToUpperBoundPath());

    public void EnsureStorageEmpty(in ValueHash256 address)
    {
        // The storage trie nodes go with the slots. Healing takes a node stored at a path with the hash it expects as
        // saved with all its subtree, so a node left here would make a later storage root that has it again skip that
        // subtree, and the slots under it, deleted here, would never be written back. Any node can come back, not only
        // the root, so all of them go.
        using IPersistence.IWriteBatch writeBatch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        writeBatch.DeleteStorageRange(address, ValueKeccak.Zero, ValueKeccak.MaxValue);
        writeBatch.DeleteStorageTrieNodeRange(address, ValueKeccak.Zero, ValueKeccak.MaxValue);
    }

    public bool HasStagedRoot(BlockHeader pivotHeader) =>
        pivotHeader.StateRoot == Keccak.EmptyTreeHash ||
        pivotHeader.StateRoot is { } stateRoot && NodeExists(null, TreePath.Empty, stateRoot);

    public void PublishVerifiedRoot(BlockHeader pivotHeader)
    {
        if (_wasFinalized) throw new InvalidOperationException("Db was finalized");
        if (!HasStagedRoot(pivotHeader)) throw new InvalidOperationException("The requested sync root is not staged.");
        syncState.Publish(new StateId(pivotHeader), persistence.CreateReader(ReaderFlags.Sync));
    }

    public void ReleaseVerifiedRoot() => syncState.Clear();

    public void FinalizeSync(BlockHeader pivotHeader)
    {
        if (Interlocked.CompareExchange(ref _wasFinalized, true, false)) throw new InvalidOperationException("Db was finalized");
        _removedLeaves.Clear();
        lock (_removedBranchesLock)
        {
            _removedBranches.Clear();
            Interlocked.Exchange(ref _removedBranchCount, 0);
        }

        BucketizeOnce();

        using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);
        StateId from = reader.CurrentState;
        StateId to = new(pivotHeader);

        // Snap/heal writes use DisableWAL and are only crash-durable once flushed. Flush before advancing the
        // WAL-durable pointer, so a crash can't leave CurrentState pointing past unflushed (holed) data. #11457
        persistence.Flush();

        // Before the state pointer advances: the reader must see exactly the pivot's state, no block processing
        // yet on top of it. A no-op when history capture or windowing is not configured.
        if (historyPivotSeeder is not null)
        {
            Hash256 pivotStateRoot = pivotHeader.StateRoot ?? throw new InvalidOperationException(
                $"Sync pivot header {pivotHeader.Number} has no state root; cannot seed the flat history floor at it.");
            historyPivotSeeder.SeedPivot(pivotHeader.Number, pivotStateRoot);
        }

        // Create and immediately dispose to increment state ID
        // This pattern is used by Importer - the from->to transition updates the current state pointer
        using (persistence.CreateWriteBatch(from, to))
        {
            // Empty batch - just incrementing state
        }
        persistenceManager.ResetPersistedStateId();
        persistence.Flush();
        syncState.Clear();
    }

    public bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken)
    {
        BucketizeOnce(cancellationToken);
        return trieVerifier?.VerifySyncedState(pivotHeader, cancellationToken) ?? false;
    }

    /// <summary>Drops the storage trie nodes sync stored for buckets, once the synced state is complete and before it is verified.</summary>
    /// <remarks>
    /// Healing after this stores what it saves again, so a later round only costs space. Rebuilt buckets carry the hash
    /// healing checks, so a node it finds complete is complete.
    /// </remarks>
    private void BucketizeOnce(CancellationToken cancellationToken = default)
    {
        if (bucketizer is null || Interlocked.Exchange(ref _bucketized, 1) != 0) return;
        persistence.Flush();
        bucketizer.Run(cancellationToken);
    }

    public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) =>
        new FlatVerificationContext(persistence, rootNodeData, logManager);

    private class FlatVerificationContext : ITreeSyncVerificationContext
    {
        private readonly StateTree _stateTree;
        private readonly IPersistence.IPersistenceReader _reader;
        private readonly AccountDecoder _accountDecoder = AccountDecoder.Instance;

        public FlatVerificationContext(IPersistence persistence, byte[] rootNodeData, ILogManager logManager)
        {
            _reader = persistence.CreateReader();
            _stateTree = new StateTree(new FlatSyncTrieStore(_reader), logManager)
            {
                RootRef = new TrieNode(NodeType.Unknown, rootNodeData)
            };
        }

        public Account? GetAccount(Hash256 addressHash)
        {
            ReadOnlySpan<byte> bytes = _stateTree.Get(addressHash.Bytes);
            if (bytes.IsEmpty)
            {
                return null;
            }

            RlpReader context = new(bytes);
            return _accountDecoder.Decode(ref context);
        }

        public void Dispose() => _reader.Dispose();
    }

    /// <summary>
    /// Minimal trie store for verification context using IPersistenceReader directly.
    /// </summary>
    private class FlatSyncTrieStore(IPersistence.IPersistenceReader reader) : AbstractMinimalTrieStore
    {
        public override TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) =>
            new(NodeType.Unknown, hash);

        public override byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
        {
            byte[]? rlp = null;
            reader.TryLoadStateRlp(path, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
            return rlp;
        }
    }
}
