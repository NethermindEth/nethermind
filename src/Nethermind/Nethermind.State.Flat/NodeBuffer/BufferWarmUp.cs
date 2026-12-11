// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat.NodeBuffer;

/// <summary>Loads the nodes on a trie path into a <see cref="WarmedNodeBuffer"/> ahead of a <see cref="NodeRecordBulkSet"/> that changes it.</summary>
internal static class BufferWarmUp
{
    private const int MaxKeyNibbles = BulkSetWorkingState.MaxKeyNibbles;
    private const int BranchChildCount = BulkSetWorkingState.BranchChildCount;
    // Fits a full-depth path of branches with sixteen hashed children, about 46 KiB.
    private const int RecordsLength = 64 * 1024;

    private static readonly ReadOnlySpanAction<byte, ArrayPoolList<byte>> CopyRlp = static (rlp, scratch) => scratch.AddRange(rlp);

    /// <summary>Reads a pre-block path, then publishes its newly fetched records in one write batch.</summary>
    /// <remarks>
    /// Descends while reading and publishes only once the path is read, so every published record links the records below it,
    /// and indexes their positions only once all are written. Stops silently where the path ends or <paramref name="reader"/>
    /// misses, retaining its verified prefix.
    /// Once <paramref name="warmed"/> <see cref="WarmedNodeBuffer.PublishesNodesAsRead"/>, it instead publishes the records read so
    /// far at each node, each unlinked to the records published after it, so the commit finds the levels a walk has read.
    /// </remarks>
    /// <param name="buffer">The buffer holding the pre-block trie. Transient pointers resolve in <paramref name="warmed"/> instead.</param>
    /// <param name="reader">Reads the nodes neither <paramref name="buffer"/> nor <paramref name="warmed"/> holds.</param>
    /// <param name="forDelete">Also loads the sibling a two-child branch collapses into when its matching leaf is deleted.</param>
    public static void WarmUp(INodeRecordBuffer buffer, WarmedNodeBuffer warmed, ReadOnlySnapshotBundle reader, Hash256? address,
        (ValueHash256 Hash, ulong Pointer) root, in ValueHash256 key, bool forDelete)
    {
        if (root.Hash == ValueKeccak.EmptyTreeHash) return;
        byte[]? records = null;
        try
        {
            WarmPath(buffer, warmed, reader, address, root, key, forDelete, ref records);
        }
        finally
        {
            if (records is not null) SafeArrayPool<byte>.Shared.Return(records);
        }
    }

    /// <summary>Reads and publishes the path, renting <paramref name="records"/> on the first node read from <paramref name="reader"/>.</summary>
    private static void WarmPath(INodeRecordBuffer buffer, WarmedNodeBuffer warmed, ReadOnlySnapshotBundle reader, Hash256? address,
        (ValueHash256 Hash, ulong Pointer) root, in ValueHash256 key, bool forDelete, ref byte[]? records)
    {
        TreePath keyPath = new(key, MaxKeyNibbles);
        Span<byte> nodeKey = stackalloc byte[MaxKeyNibbles];
        using ArrayPoolListRef<Frame> frames = new(MaxKeyNibbles + 1);
        using ArrayPoolList<byte> scratch = new(1024);
        int recordsLength = 0;
        // The scratch records before this offset are published already.
        int published = 0;

        TreePath path = TreePath.Empty;
        ChildRef child = ChildRef.ForHash(root.Hash, root.Pointer);
        // Whether the path ends at a leaf of the key, as only its deletion collapses the branch above it.
        bool reachedKey = false;
        while (child.Kind != ChildRefKind.Empty)
        {
            if (child.Kind == ChildRefKind.Inline)
            {
                // Below an embedded branch or extension, only theoretically possible (see NodeRecordCodec.IsInlineLeaf), every node is
                // embedded too, and deleting a leaf there collapses nothing above it, so there is nothing to load.
                if (NodeRecordCodec.IsInlineLeaf(child.InlineRlp))
                {
                    int length = Key(child.InlineRlp, nodeKey);
                    reachedKey = path.Length + length == MaxKeyNibbles && path.Append(nodeKey[..length]) == keyPath;
                }

                break;
            }

            if (!TryRead(buffer, warmed, reader, address, path, child, scratch, ref records, ref recordsLength, out Frame frame)) break;

            ReadOnlySpan<byte> rlp = frame.Record.Rlp;
            TreePath childPath = path;
            if (frame.Record.Kind is NodeRecordKind.Leaf or NodeRecordKind.Extension)
            {
                int length = Key(rlp, nodeKey);
                if (frame.Record.Kind == NodeRecordKind.Leaf) reachedKey = path.Length + length == MaxKeyNibbles && path.Append(nodeKey[..length]) == keyPath;
                else if (length <= MaxKeyNibbles - path.Length)
                {
                    childPath.AppendMut(nodeKey[..length]);
                    if (keyPath.StartsWith(childPath)) frame.ChildSlot = 0;
                }
            }
            else if (path.Length < MaxKeyNibbles)
            {
                frame.ChildSlot = keyPath[path.Length];
                childPath.AppendMut(frame.ChildSlot);
            }

            frames.Add(frame);
            // The commit may be walking this path too, so it gets the levels read so far before the next read.
            if (recordsLength > published && warmed.PublishesNodesAsRead)
            {
                Span<byte> reserved = warmed.Reserve(recordsLength - published, out ulong basePointer);
                Publish(warmed, address, frames.AsSpan(), records!, published, recordsLength, reserved, basePointer);
                published = recordsLength;
            }

            if (frame.ChildSlot < 0) break;
            child = frame.Record.View.Child(frame.ChildSlot);
            path = childPath;
        }

        // The parent of the matching leaf: the last frame for an embedded leaf, otherwise the one before it.
        int branchIndex = frames.Count > 0 && frames[^1].Record.Kind == NodeRecordKind.Leaf ? frames.Count - 2 : frames.Count - 1;
        if (forDelete && reachedKey && branchIndex >= 0) PrefetchSibling(buffer, warmed, reader, address, ref frames.GetRef(branchIndex), scratch, ref records, ref recordsLength);
        if (recordsLength == published) return;

        if (warmed.PublishesNodesAsRead)
        {
            Span<byte> reserved = warmed.Reserve(recordsLength - published, out ulong basePointer);
            Publish(warmed, address, frames.AsSpan(), records!, published, recordsLength, reserved, basePointer);
            return;
        }

        using INodeRecordWriteBatch batch = warmed.StartWriteBatch(recordsLength - published);
        Publish(warmed, address, frames.AsSpan(), records!, published, recordsLength, batch.Bytes, batch.BasePointer);
    }

    /// <summary>
    /// Writes the scratch records from <paramref name="start"/> to <paramref name="end"/> to <paramref name="written"/>, linking each
    /// to the record below it on the path when that one is written here or was read in place, then indexes them.
    /// </summary>
    /// <remarks>Records published before stay as they are: a record is never written once indexed, as readers may hold it.</remarks>
    /// <param name="written">The reserved bytes, as long as the records.</param>
    /// <param name="basePointer">The transient pointer of <paramref name="written"/>.</param>
    private static void Publish(WarmedNodeBuffer warmed, Hash256? address, Span<Frame> frames, byte[] records, int start, int end,
        Span<byte> written, ulong basePointer)
    {
        records.AsSpan(start, end - start).CopyTo(written);
        ulong childPointer = 0;
        for (int i = frames.Length - 1; i >= 0; i--)
        {
            ref Frame frame = ref frames[i];
            if (frame.SiblingRecordOffset >= start) frame.SiblingPointer = basePointer + (ulong)(frame.SiblingRecordOffset - start);
            if (frame.RecordOffset >= start)
            {
                frame.Pointer = basePointer + (ulong)(frame.RecordOffset - start);
                Span<byte> record = written[(frame.RecordOffset - start)..];
                if (frame.ChildSlot >= 0 && childPointer != 0) WritePointer(record, frame.ChildSlot, childPointer);
                if (frame.SiblingSlot >= 0) WritePointer(record, frame.SiblingSlot, frame.SiblingPointer);
            }

            childPointer = frame.Pointer;
        }

        foreach (ref readonly Frame frame in frames)
        {
            if (frame.RecordOffset >= start) warmed.Index(address, frame.Path, frame.Pointer);
            if (frame.SiblingRecordOffset >= start) warmed.Index(address, frame.Path.Append(frame.SiblingSlot), frame.SiblingPointer);
        }
    }

    /// <summary>Reads the node <paramref name="child"/> refers to in place, or writes its record from <paramref name="reader"/> to <paramref name="records"/>.</summary>
    /// <remarks>Read RLP is trusted to be the node of the hash its parent holds: the pre-block path reaches the reader only below a subtree unchanged since persistence.</remarks>
    /// <param name="records">The scratch records, rented here on the first node read from <paramref name="reader"/>.</param>
    /// <param name="recordsLength">The bytes of <paramref name="records"/> in use, advanced past a written record and its alignment padding.</param>
    /// <returns>False when the reader misses, or its record does not fit <paramref name="records"/>.</returns>
    private static bool TryRead(INodeRecordBuffer buffer, WarmedNodeBuffer warmed, ReadOnlySnapshotBundle reader, Hash256? address,
        in TreePath path, in ChildRef child, ArrayPoolList<byte> scratch, ref byte[]? records, ref int recordsLength, out Frame frame)
    {
        frame = new Frame { Path = path, RecordOffset = -1, ChildSlot = -1, SiblingSlot = -1, SiblingRecordOffset = -1 };
        ulong pointer = child.Pointer;
        if (WarmedNodeRecordBuffer.TryLocate(buffer, warmed, pointer, out NodeRecord record) || warmed.TryGet(address, path, out record, out pointer))
        {
            frame.Record = record;
            frame.Pointer = pointer;
            return true;
        }

        scratch.Clear();
        if (!reader.TryLoadPersistedRlp(address, path, child.Data, ReadFlags.None, CopyRlp, scratch)) return false;

        NodeRecordCodec.Decode(scratch.AsSpan(), out NodeRecordKind kind, out ushort hashMask);
        int length = NodeRecordCodec.AlignedLength(NodeRecordCodec.Length(BitOperations.PopCount(hashMask), scratch.Count));
        if (length > RecordsLength - recordsLength) return false;
        records ??= SafeArrayPool<byte>.Shared.Rent(RecordsLength);
        NodeRecordCodec.WriteFromRlp(scratch.AsSpan(), kind, hashMask, child.Data, NodeRecordCodec.NodeKeyHash(address, path), records.AsSpan(recordsLength, RecordsLength - recordsLength));
        frame.Record = new NodeRecord(records.AsMemory(0, RecordsLength), recordsLength);
        frame.RecordOffset = recordsLength;
        recordsLength += length;
        return true;
    }

    /// <summary>Loads the only other child of <paramref name="branch"/>, which it collapses into when the matching leaf is deleted.</summary>
    private static void PrefetchSibling(INodeRecordBuffer buffer, WarmedNodeBuffer warmed, ReadOnlySnapshotBundle reader, Hash256? address,
        ref Frame branch, ArrayPoolList<byte> scratch, ref byte[]? records, ref int recordsLength)
    {
        if (branch.Record.Kind is not (NodeRecordKind.HashedBranch or NodeRecordKind.InlineBranch)) return;

        int siblingSlot = -1;
        ChildRef sibling = default;
        for (int slot = 0; slot < BranchChildCount; slot++)
        {
            if (slot == branch.ChildSlot) continue;
            ChildRef candidate = branch.Record.View.Child(slot);
            if (candidate.Kind == ChildRefKind.Empty) continue;
            if (siblingSlot >= 0) return;
            siblingSlot = slot;
            sibling = candidate;
        }

        if (sibling.Kind != ChildRefKind.Hash
            || !TryRead(buffer, warmed, reader, address, branch.Path.Append(siblingSlot), sibling, scratch, ref records, ref recordsLength, out Frame loaded)) return;

        branch.SiblingSlot = siblingSlot;
        branch.SiblingPointer = loaded.Pointer;
        branch.SiblingRecordOffset = loaded.RecordOffset;
    }

    /// <summary>Writes the pointer of the hash child at <paramref name="slot"/> into <paramref name="record"/>.</summary>
    private static void WritePointer(Span<byte> record, int slot, ulong pointer)
    {
        ushort hashMask = BinaryPrimitives.ReadUInt16LittleEndian(record[NodeRecordCodec.HashMaskOffset..]);
        int position = BitOperations.PopCount(hashMask & ((1u << slot) - 1));
        BinaryPrimitives.WriteUInt64LittleEndian(record[(NodeRecordCodec.HeaderLength + NodeRecordCodec.PointerLength * position)..], pointer);
    }

    /// <summary>Copies the key nibbles of the leaf or extension <paramref name="rlp"/> to <paramref name="key"/>.</summary>
    /// <returns>The number of nibbles copied.</returns>
    private static int Key(ReadOnlySpan<byte> rlp, Span<byte> key)
    {
        RlpReader reader = new RlpReader(rlp).EnterSequence<OffFlag>(out _);
        ReadOnlySpan<byte> prefix = reader.ReadBytes<OffFlag>();
        NodeRlp.ReadHexPrefix(prefix, 0, key);
        return NodeRlp.HexPrefixNibbleCount(prefix);
    }

    /// <summary>A node on the warmed path: a record read in place, or one written to the scratch records, to be published.</summary>
    private struct Frame
    {
        public TreePath Path;
        public NodeRecord Record;
        // The pointer of the record, 0 for a scratch record until it is published.
        public ulong Pointer;
        // The offset of a scratch record in the scratch records, or -1 for a record read in place.
        public int RecordOffset;
        // The slot of the child on the path, or -1 where the path ends.
        public int ChildSlot;
        // The slot, pointer and scratch record offset of the sibling a delete collapses into, as for this node, or -1 when none is loaded.
        public int SiblingSlot;
        public ulong SiblingPointer;
        public int SiblingRecordOffset;
    }
}
