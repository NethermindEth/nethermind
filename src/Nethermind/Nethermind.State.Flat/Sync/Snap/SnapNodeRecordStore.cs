// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Snap;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>
/// The node records of one snap range's trie, the state trie when <paramref name="address"/> is null, otherwise that account's
/// storage trie, built by <see cref="NodeRecordBulkSet"/> in a temporary buffer and persisted from there.
/// </summary>
/// <remarks>
/// The buffer is rented, on the bulk set, from a pool for its number of entries, and returned on <see cref="Dispose"/>.
/// The proof's nodes are written to it first, from their RLP as received or re-encoded where the boundary walk trimmed them,
/// so the bulk set starts from them.
/// </remarks>
/// <param name="bucketSlots">The most slots of a storage node the persisted layout rebuilds from flat storage instead of storing; 0 for none.</param>
internal sealed class SnapNodeRecordStore(IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch writeBatch, Hash256? address, bool enableDoubleWriteCheck,
    int bucketSlots = 0)
    : INodeRecordStore, IDisposable
{
    private const int MaxPooledPerCategory = 16;

    // One for each SizeCategory.
    private static readonly ConcurrentQueue<PrivateNodeRecordBuffer>[] Pools = [new(), new(), new()];

    private PrivateNodeRecordBuffer? _buffer;
    private SizeCategory _sizeCategory;
    private IByteArrayList? _proofs;
    private IReadOnlyList<SnapProofNode>? _proofNodes;
    private ulong _proofRootPointer;
    private (ValueHash256 Hash, ulong Pointer) _root = (ValueKeccak.EmptyTreeHash, 0);
    private IBoundaryCleanup? _cleanup;
    private ValueHash256 _cleanupStart;
    private ValueHash256 _cleanupEnd;

    // Set while the commit persists a proof's nodes with a cleanup to run: the paths of the proof's nodes.
    private HashSet<TreePath>? _cleanedProofPaths;

    // The path and pointer of the proof node being cleaned, whose children's records LoadCommittedChild reads.
    private (TreePath Path, ulong Pointer) _cleanedNode;

    public Hash256 RootHash { get; private set; } = Keccak.EmptyTreeHash;

    /// <inheritdoc cref="ISnapTree{TEntry}.SetRootFromProof"/>
    public void SetRootFromProof(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes) => (_proofs, _proofNodes) = (proofs, nodes);

    /// <summary>Has <see cref="Commit"/> clean, through <paramref name="cleanup"/>, the inclusive bounds [<paramref name="cleanupStart"/>, <paramref name="cleanupEnd"/>].</summary>
    /// <remarks>See <see cref="ISnapTree{TEntry}.SetCleanupBounds"/>.</remarks>
    public void SetCleanupBounds(IBoundaryCleanup cleanup, in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd)
    {
        _cleanup = cleanup;
        _cleanupStart = cleanupStart;
        _cleanupEnd = cleanupEnd;
    }

    public bool IsPersisted(in TreePath path, in ValueHash256 keccak)
    {
        ValueHash256 computedHash = default;
        return TryLoad(path, keccak, static (rlp, result) => result[0] = ValueKeccak.Compute(rlp), new Span<ValueHash256>(ref computedHash))
            && computedHash == keccak;
    }

    /// <summary>Sets the entries over the proof's nodes and computes the root hash.</summary>
    /// <exception cref="MissingTrieNodeException">An entry reaches a node that is neither in the proof nor persisted.</exception>
    public void BulkSet<TEntry>(IReadOnlyList<TEntry> entries) where TEntry : ISnapEntry
    {
        _buffer = RentBuffer(entries.Count);
        if (_proofNodes is not null)
        {
            _root = WriteProofNodes(_proofs!, _proofNodes);
            _proofRootPointer = _root.Pointer;
        }

        using ArrayPoolListRef<PatriciaTree.BulkSetEntry> bulkSetEntries = SnapProviderHelper.ToBulkSetEntries(entries);
        _root = NodeRecordBulkSet.BulkSet(this, address, _root, bulkSetEntries, canParallelize: true);
        RootHash = new Hash256(_root.Hash);
    }

    /// <summary>
    /// Persists the trie's nodes as <see cref="SnapUpperBoundAdapter"/> commits a stitched trie: each within [<paramref name="lowerBound"/>,
    /// <paramref name="upperBound"/>] whose children are all persisted.
    /// </summary>
    /// <remarks>
    /// The nodes are reached from the root by their records' child pointers. A child without a pointer is not written by this range,
    /// so is checked in persistence. A storage node is bounded by its whole path, a state node by the keys under it.
    /// <para>
    /// With cleanup bounds set, each branch or extension of the proof that the commit persists, whether or not persistence
    /// already holds it, is cleaned of the data its empty children and its leaf and extension children's keys leave no room for;
    /// without a proof, the whole trie the entries rebuild is. The cleanup goes to the same batch as the nodes and entries,
    /// and never reaches their paths.
    /// </para>
    /// </remarks>
    /// <param name="skipRoot">Whether the root is left out. A root that would otherwise be persisted is still cleaned.</param>
    /// <returns>Whether the proof's root is persisted; without a proof, whether the bounds cover the whole key space.</returns>
    public bool Commit(in ValueHash256 lowerBound, in ValueHash256 upperBound, bool skipRoot)
    {
        bool clean = _root.Pointer != 0 && _cleanup is not null && _cleanupStart <= _cleanupEnd && _cleanup.MayDelete(_cleanupStart, _cleanupEnd);
        if (clean && _proofRootPointer == 0) CleanCompleteTree(_root.Pointer, TreePath.Empty);
        if (clean && _proofRootPointer != 0) _cleanedProofPaths = ProofPaths(_proofNodes!);

        bool isRootWritten;
        try
        {
            isRootWritten = _root.Pointer != 0 && Persist(_root.Pointer, TreePath.Empty, lowerBound, upperBound, skipRoot);
        }
        finally
        {
            _cleanedProofPaths = null;
        }

        if (_proofRootPointer == 0) return lowerBound == ValueKeccak.Zero && upperBound == ValueKeccak.MaxValue;
        if (isRootWritten) return true;

        // The range never writes a leaf root of the proof, which a range holding its key may have, as stitching checks.
        _buffer!.TryLocate(_proofRootPointer, out NodeRecord proofRoot);
        return proofRoot.Kind == NodeRecordKind.Leaf && IsPersisted(TreePath.Empty, proofRoot.Hash);
    }

    /// <summary>
    /// The RLP of the child at <paramref name="path"/> of the proof node being cleaned, from its record when this range
    /// builds it, as persistence holds it only once the batch is written.
    /// </summary>
    /// <returns>The child's RLP, or null when <paramref name="path"/> is not a child with a record of that node.</returns>
    public byte[]? LoadCommittedChild(in TreePath path)
    {
        (TreePath parentPath, ulong parentPointer) = _cleanedNode;
        if (parentPointer == 0 || path.Length != parentPath.Length + 1 || !path.StartsWith(parentPath)) return null;

        _buffer!.TryLocate(parentPointer, out NodeRecord parent);
        NodeRecordRef view = parent.View;
        int index = path[parentPath.Length];
        if (view.Kind is not (NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch) || (view.HashMask & (1 << index)) == 0) return null;

        ulong childPointer = view.Child(index).Pointer;
        if (childPointer == 0) return null;

        _buffer.TryLocate(childPointer, out NodeRecord child);
        return child.View.Rlp.ToArray();
    }

    public void Dispose()
    {
        if (_buffer is null) return;

        _buffer.Clear();
        ConcurrentQueue<PrivateNodeRecordBuffer> pool = Pools[(int)_sizeCategory];
        if (pool.Count < MaxPooledPerCategory) pool.Enqueue(_buffer);
        else _buffer.Dispose();
        _buffer = null;
    }

    public bool TryLocate(ulong pointer, out NodeRecord record) => _buffer!.TryLocate(pointer, out record);

    public INodeRecordWriteBatch StartWriteBatch(int alignedTotalLength) => _buffer!.StartWriteBatch(alignedTotalLength);

    public bool TryLoad<TArg>(in TreePath path, in ValueHash256 hash, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct =>
        address is null
            ? reader.TryLoadStateRlp(path, hash, ReadFlags.None, action, arg)
            : reader.TryLoadStorageRlp(address.ValueHash256, path, hash, ReadFlags.None, action, arg);

    /// <summary>Rents the buffer of a range of <paramref name="entryCount"/> entries from the pool of its <see cref="SizeCategory"/>.</summary>
    /// <remarks>
    /// A storage slot writes some 165 to 200 bytes of records, its leaf and a share of the branches above it, so the first generation of
    /// a category holds its largest range without a proof: 16 slots take at most some 3.4 KiB, 4096 some 810 KiB. A proof, up to some
    /// 16 KiB, or a larger range spills into more generations, which a returned buffer frees, so a pooled one keeps only its first.
    /// </remarks>
    private PrivateNodeRecordBuffer RentBuffer(int entryCount)
    {
        (_sizeCategory, int generationBytes) = entryCount switch
        {
            <= 16 => (SizeCategory.Tiny, 4 * 1024),
            <= 4096 => (SizeCategory.Medium, 1024 * 1024),
            _ => (SizeCategory.Large, 4 * 1024 * 1024),
        };
        return Pools[(int)_sizeCategory].TryDequeue(out PrivateNodeRecordBuffer? pooled) ? pooled : new PrivateNodeRecordBuffer(generationBytes);
    }

    /// <summary>Writes the records of the proof's <paramref name="nodes"/>, each after those of its children, which it references by pointer.</summary>
    /// <returns>The root's hash and pointer.</returns>
    private (ValueHash256 Hash, ulong Pointer) WriteProofNodes(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes)
    {
        using ArrayPoolListRef<(ValueHash256 Hash, ulong Pointer)> written = new(nodes.Count, nodes.Count);
        Span<(ValueHash256 Hash, ulong Pointer)> records = written.AsSpan();
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            records[i] = WriteProofNode(proofs, nodes, i, records);
        }

        return records[0];
    }

    /// <summary>Writes the record of proof node <paramref name="index"/>, less its cleared children and linked to the records of its proof children.</summary>
    /// <param name="written">The records of the nodes after <paramref name="index"/>, among them its children.</param>
    private (ValueHash256 Hash, ulong Pointer) WriteProofNode(IByteArrayList proofs, IReadOnlyList<SnapProofNode> nodes, int index, ReadOnlySpan<(ValueHash256 Hash, ulong Pointer)> written)
    {
        SnapProofNode node = nodes[index];
        ReadOnlySpan<byte> rlp = proofs[node.ProofIndex];
        NodeRecordCodec.Decode(rlp, out NodeRecordKind kind, out ushort hashMask);

        // When the boundary walk kept every child of the node as it is, each child is the hash of a subtree outside the range,
        // which this range neither builds nor writes, so the record is written from the RLP as received, without child pointers.
        // Otherwise the children are rebuilt below, for one of two reasons:
        // - a child the walk cleared (its bit in ClearedChildren) lies inside the range, so it is dropped for the entries to rebuild;
        // - a child the walk kept as a proof node needs the pointer of its record, so the bulk set reaches that record instead of
        //   loading the node from persistence, which does not hold it. Such children come after the node in the list, as parents
        //   come before their children.
        bool isTrimmed = node.ClearedChildren != 0;
        if (!isTrimmed)
        {
            for (int i = index + 1; i < nodes.Count; i++)
            {
                if (nodes[i].ParentIndex != index) continue;

                isTrimmed = true;
                break;
            }
        }

        if (!isTrimmed) return WriteToBuffer(rlp, kind, hashMask, []);

        Span<byte> original = stackalloc byte[NodeRecordCodec.Length(BitOperations.PopCount(hashMask), rlp.Length)];
        NodeRecordCodec.WriteFromRlp(rlp, kind, hashMask, default, 0, original);
        NodeRecordRef view = new(original);
        bool isBranch = kind is NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch;
        Span<ChildRef> children = stackalloc ChildRef[isBranch ? TrieNode.BranchesCount : 1];
        if (isBranch) view.CopyChildren(children);
        else children[0] = view.Child(0);

        // Clears each child the walk cleared, one set bit of ClearedChildren at a time: it lies inside the range, so it is left
        // empty for the bulk set to rebuild from the entries.
        for (int mask = node.ClearedChildren; mask != 0; mask &= mask - 1)
        {
            children[BitOperations.TrailingZeroCount(mask)] = default;
        }

        // Links each child the walk kept as a proof node to its record. It comes after this node in the list, so its record is
        // already written and written[i] holds its hash and pointer: the hash is the one the RLP already has, and the pointer
        // lets the bulk set reach the child's record instead of loading the node from persistence.
        for (int i = index + 1; i < nodes.Count; i++)
        {
            if (nodes[i].ParentIndex == index) children[nodes[i].ChildIndex] = ChildRef.ForHash(written[i].Hash, written[i].Pointer);
        }

        Span<byte> key = stackalloc byte[view.KeyLength(0)];
        view.CopyKey(0, key);
        Span<byte> trimmed = stackalloc byte[isBranch ? NodeRlp.BranchLength(children) : NodeRlp.ExtensionLength(key, children[0])];
        if (isBranch) NodeRlp.WriteBranch(children, trimmed);
        else NodeRlp.WriteExtension(key, children[0], trimmed);

        NodeRecordCodec.Decode(trimmed, out NodeRecordKind trimmedKind, out ushort trimmedHashMask);
        return WriteToBuffer(trimmed, trimmedKind, trimmedHashMask, children);
    }

    /// <summary>Writes the record of <paramref name="rlp"/> to the buffer, pointing to the records of the <paramref name="children"/> that have one.</summary>
    private (ValueHash256 Hash, ulong Pointer) WriteToBuffer(ReadOnlySpan<byte> rlp, NodeRecordKind kind, ushort hashMask, ReadOnlySpan<ChildRef> children)
    {
        ValueHash256 hash = ValueKeccak.Compute(rlp);
        using INodeRecordWriteBatch batch = _buffer!.StartWriteBatch(NodeRecordCodec.AlignedLength(NodeRecordCodec.Length(BitOperations.PopCount(hashMask), rlp.Length)));
        Span<byte> recordSpan = batch.Bytes;
        NodeRecordCodec.WriteFromRlp(rlp, kind, hashMask, hash, 0, recordSpan);
        for (int i = 0; i < children.Length; i++)
        {
            if (children[i].Kind != ChildRefKind.Hash || children[i].Pointer == 0) continue;

            int position = BitOperations.PopCount(hashMask & ((1u << i) - 1));
            BinaryPrimitives.WriteUInt64LittleEndian(recordSpan[(NodeRecordCodec.HeaderLength + NodeRecordCodec.PointerLength * position)..], children[i].Pointer);
        }

        return (hash, batch.BasePointer);
    }

    /// <summary>Persists the persistable nodes below the record at <paramref name="pointer"/>, then the record's node when it is persistable too.</summary>
    /// <returns>Whether the node is persisted.</returns>
    private bool Persist(ulong pointer, in TreePath path, in ValueHash256 lowerBound, in ValueHash256 upperBound, bool skip)
    {
        if (IsBucket(pointer, path, lowerBound, upperBound))
        {
            // The bucket is rebuilt from the flat slots under its path, so a stale slot the cleanup deletes there must go too.
            CleanProofNodesOfBucket(pointer, path);
            return true;
        }

        _buffer!.TryLocate(pointer, out NodeRecord record);
        NodeRecordRef view = record.View;
        bool isBranch = view.Kind is NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch;
        Span<byte> key = stackalloc byte[BulkSetWorkingState.MaxKeyNibbles];
        view.CopyKey(0, key);
        TreePath keyEnd = path.Append(key[..view.KeyLength(0)]);

        // A child with a record is new or from the proof, and persisted on its own terms, even when this node is not.
        bool childrenPersisted = true;
        for (int mask = view.HashMask; mask != 0; mask &= mask - 1)
        {
            int index = BitOperations.TrailingZeroCount(mask);
            ulong childPointer = view.Child(index).Pointer;
            if (childPointer != 0) childrenPersisted &= Persist(childPointer, isBranch ? keyEnd.Append(index) : keyEnd, lowerBound, upperBound, skip: false);
        }

        // A leaf root of the proof has its key outside the range, so the range holding it persists it. A leaf below it is the
        // one before a storage range continuing a run, which this range persists within its bounds as it does the entries.
        bool isProofLeaf = pointer == _proofRootPointer && view.Kind == NodeRecordKind.Leaf;
        TreePath upperBoundPath = address is null ? keyEnd : path;
        bool isInBounds = upperBoundPath.ToUpperBoundPath() <= upperBound && path.ToLowerBoundPath() >= lowerBound;
        if (isProofLeaf || !childrenPersisted || !isInBounds) return false;

        bool isCleaned = view.Kind != NodeRecordKind.Leaf && _cleanedProofPaths?.Contains(path) == true;
        if ((skip && !isCleaned) || !AreOtherChildrenPersisted(view, keyEnd, isBranch)) return false;

        // A node already stored with the same hash says nothing of flat data written under it at another root since.
        if (isCleaned) CleanProofNode(view, path, pointer);
        if (skip) return false;

        Write(path, view.Rlp);
        return true;
    }

    /// <summary>Whether the storage node at <paramref name="path"/> is one the layout rebuilds from flat storage, so neither it nor its subtree is written.</summary>
    /// <remarks>
    /// Its path lies within the range's bounds, so every slot under it is written to flat storage, by this range or by an earlier
    /// one of the same run at the same root, and its subtree is complete in the buffer, so it holds an exact count of them.
    /// A subtree reaching a child this range did not build, or a leaf flat cannot reproduce, is not counted; the node is
    /// persisted on the usual terms.
    /// </remarks>
    private bool IsBucket(ulong pointer, in TreePath path, in ValueHash256 lowerBound, in ValueHash256 upperBound) =>
        address is not null && bucketSlots > 0
        && path.ToLowerBoundPath() >= lowerBound && path.ToUpperBoundPath() <= upperBound
        && CountSlots(pointer, path, bucketSlots) <= bucketSlots;

    /// <summary>Counts the slots under the record at <paramref name="pointer"/>, stopping past <paramref name="limit"/>.</summary>
    /// <returns>The count, or more than <paramref name="limit"/> when the subtree has more slots, a child this range did not
    /// build, or a leaf flat cannot reproduce.</returns>
    private int CountSlots(ulong pointer, in TreePath path, int limit)
    {
        _buffer!.TryLocate(pointer, out NodeRecord record);
        RecordChildren children = new(this);
        return StorageTrieBuckets.CountSlots(record.View, path, limit, ref children);
    }

    /// <summary>Counts a child by hash from its record in the buffer; one the range did not build is not counted.</summary>
    private readonly struct RecordChildren(SnapNodeRecordStore store) : StorageTrieBuckets.IHashedChildSlots
    {
        public int Count(in TreePath childPath, in ChildRef child, int limit) =>
            child.Pointer != 0 ? store.CountSlots(child.Pointer, childPath, limit) : limit + 1;
    }

    /// <summary>Cleans each proof node to clean in the bucket at <paramref name="path"/>, as the commit does not walk a bucket.</summary>
    private void CleanProofNodesOfBucket(ulong pointer, in TreePath path)
    {
        if (_cleanedProofPaths is null) return;

        _buffer!.TryLocate(pointer, out NodeRecord record);
        NodeRecordRef view = record.View;
        if (view.Kind == NodeRecordKind.Leaf) return;
        if (_cleanedProofPaths.Contains(path)) CleanProofNode(view, path, pointer);

        bool isBranch = view.Kind is NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch;
        Span<byte> key = stackalloc byte[BulkSetWorkingState.MaxKeyNibbles];
        view.CopyKey(0, key);
        TreePath keyEnd = path.Append(key[..view.KeyLength(0)]);
        for (int mask = view.HashMask; mask != 0; mask &= mask - 1)
        {
            int index = BitOperations.TrailingZeroCount(mask);
            ulong childPointer = view.Child(index).Pointer;
            if (childPointer != 0) CleanProofNodesOfBucket(childPointer, isBranch ? keyEnd.Append(index) : keyEnd);
        }
    }

    /// <summary>The paths of the proof's <paramref name="nodes"/>, the nodes the boundary cleanup may clean.</summary>
    private static HashSet<TreePath> ProofPaths(IReadOnlyList<SnapProofNode> nodes)
    {
        HashSet<TreePath> paths = [with(nodes.Count)];
        for (int i = 0; i < nodes.Count; i++) paths.Add(nodes[i].Path);
        return paths;
    }

    /// <summary>Cleans the data beside the children of the proof node at <paramref name="path"/>, the record at <paramref name="pointer"/>.</summary>
    /// <remarks>A child that the range builds is read from its record, see <see cref="LoadCommittedChild"/>.</remarks>
    private void CleanProofNode(NodeRecordRef view, in TreePath path, ulong pointer)
    {
        _cleanedNode = (path, pointer);
        try
        {
            _cleanup!.DeleteOutsideChildren(path, ToTrieNode(view.Rlp, path), _cleanupStart, _cleanupEnd);
        }
        finally
        {
            _cleanedNode = default;
        }
    }

    /// <summary>
    /// Cleans, within the cleanup bounds, the paths the trie below the record at <paramref name="pointer"/> does not cover,
    /// that trie being the whole of it, as without a proof the entries rebuild every node.
    /// </summary>
    /// <remarks>
    /// The children with a record are walked here, the embedded ones by <see cref="IBoundaryCleanup.DeleteOutsideCompleteTree"/>,
    /// which stops at a child known by its hash alone.
    /// </remarks>
    private void CleanCompleteTree(ulong pointer, in TreePath path)
    {
        if (path.ToUpperBoundPath() < _cleanupStart || path.ToLowerBoundPath() > _cleanupEnd) return;

        _buffer!.TryLocate(pointer, out NodeRecord record);
        NodeRecordRef view = record.View;
        _cleanup!.DeleteOutsideCompleteTree(path, ToTrieNode(view.Rlp, path), _cleanupStart, _cleanupEnd);
        if (view.Kind == NodeRecordKind.Leaf) return;

        bool isBranch = view.Kind is NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch;
        Span<byte> key = stackalloc byte[BulkSetWorkingState.MaxKeyNibbles];
        view.CopyKey(0, key);
        TreePath keyEnd = path.Append(key[..view.KeyLength(0)]);
        for (int mask = view.HashMask; mask != 0; mask &= mask - 1)
        {
            int index = BitOperations.TrailingZeroCount(mask);
            ulong childPointer = view.Child(index).Pointer;
            if (childPointer != 0) CleanCompleteTree(childPointer, isBranch ? keyEnd.Append(index) : keyEnd);
        }
    }

    private static TrieNode ToTrieNode(ReadOnlySpan<byte> rlp, in TreePath path)
    {
        TrieNode node = new(NodeType.Unknown, rlp.ToArray());
        node.ResolveNode(NullTrieNodeResolver.Instance, path);
        return node;
    }

    /// <summary>Whether every child referenced by hash without a record, which this range does not write, is persisted.</summary>
    private bool AreOtherChildrenPersisted(NodeRecordRef view, in TreePath keyEnd, bool isBranch)
    {
        for (int mask = view.HashMask; mask != 0; mask &= mask - 1)
        {
            int index = BitOperations.TrailingZeroCount(mask);
            ChildRef child = view.Child(index);
            if (child.Pointer == 0 && !IsPersisted(isBranch ? keyEnd.Append(index) : keyEnd, child.Data)) return false;
        }

        return true;
    }

    private void Write(in TreePath path, ReadOnlySpan<byte> rlp)
    {
        if (address is null)
        {
            if (enableDoubleWriteCheck && reader.TryLoadStateRlp(path, ReadFlags.None, static (_, _) => { }, 0)) throw new InvalidOperationException($"Double state rlp write. {path}");

            writeBatch.SetStateTrieNode(path, rlp);
        }
        else
        {
            if (enableDoubleWriteCheck && reader.TryLoadStorageRlp(address, path, ReadFlags.None, static (_, _) => { }, 0)) throw new InvalidOperationException($"Double storage rlp write. {address} {path}");

            writeBatch.SetStorageTrieNode(address, path, rlp);
        }
    }

    /// <summary>Removes the data a commit's trie shows to be stale; see <see cref="ISnapTree{TEntry}.SetCleanupBounds"/>.</summary>
    internal interface IBoundaryCleanup
    {
        /// <summary>Whether cleanup within [<paramref name="cleanupStart"/>, <paramref name="cleanupEnd"/>] could delete anything.</summary>
        bool MayDelete(in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd);

        /// <inheritdoc cref="SnapBoundaryCleaner.DeleteOutsideChildren"/>
        void DeleteOutsideChildren(in TreePath path, TrieNode node, in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd);

        /// <inheritdoc cref="SnapBoundaryCleaner.DeleteOutsideCompleteTree"/>
        void DeleteOutsideCompleteTree(in TreePath path, TrieNode node, in ValueHash256 cleanupStart, in ValueHash256 cleanupEnd);
    }

    /// <summary>The size of a range's buffer, by the range's number of entries; each has a pool of its own.</summary>
    private enum SizeCategory
    {
        Tiny,
        Medium,
        Large,
    }
}
