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

    private static readonly ReadOnlySpanAction<byte, LoadTarget> Decode = static (rlp, target) =>
    {
        NodeRecordCodec.Decode(rlp, out NodeRecordKind kind, out ushort hashMask);
        int length = NodeRecordCodec.AlignedLength(NodeRecordCodec.Length(BitOperations.PopCount(hashMask), rlp.Length));
        if (length > RecordsLength - target.RecordsLength) return;

        target.Records ??= SafeArrayPool<byte>.Shared.Rent(RecordsLength);
        int offset = target.RecordsLength;
        NodeRecordCodec.WriteFromRlp(rlp, kind, hashMask, target.Hash, target.NodeKeyHash,
            target.Records.AsSpan(offset, RecordsLength - offset));
        target.Frame.Record = new NodeRecord(target.Records.AsMemory(0, RecordsLength), offset);
        target.Frame.RecordOffset = offset;
        target.RecordsLength += length;
    };

    /// <summary>Reads a pre-block path, then publishes its newly fetched records in one write batch.</summary>
    /// <remarks>
    /// Descends while reading and publishes only once the path is read, so every published record links the records below it,
    /// and indexes their positions only once all are written. Stops silently where the path ends or <paramref name="reader"/>
    /// misses, retaining its verified prefix.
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
        int recordsLength = 0;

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

            if (!TryRead(buffer, warmed, reader, address, path, child, ref records, ref recordsLength, out Frame frame)) break;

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
            if (frame.ChildSlot < 0) break;
            child = frame.Record.View.Child(frame.ChildSlot);
            path = childPath;
        }

        // The parent of the matching leaf: the last frame for an embedded leaf, otherwise the one before it.
        int branchIndex = frames.Count > 0 && frames[^1].Record.Kind == NodeRecordKind.Leaf ? frames.Count - 2 : frames.Count - 1;
        if (forDelete && reachedKey && branchIndex >= 0) PrefetchSibling(buffer, warmed, reader, address, ref frames.GetRef(branchIndex), ref records, ref recordsLength);
        if (recordsLength == 0) return;

        using (INodeRecordWriteBatch batch = warmed.StartWriteBatch(recordsLength))
        {
            Span<byte> written = batch.Bytes;
            records!.AsSpan(0, recordsLength).CopyTo(written);
            ulong childPointer = 0;
            for (int i = frames.Count - 1; i >= 0; i--)
            {
                ref Frame frame = ref frames.GetRef(i);
                if (frame.SiblingRecordOffset >= 0) frame.SiblingPointer = batch.BasePointer + (ulong)frame.SiblingRecordOffset;
                if (frame.RecordOffset >= 0)
                {
                    frame.Pointer = batch.BasePointer + (ulong)frame.RecordOffset;
                    Span<byte> record = written[frame.RecordOffset..];
                    if (frame.ChildSlot >= 0 && childPointer != 0) WritePointer(record, frame.ChildSlot, childPointer);
                    if (frame.SiblingSlot >= 0) WritePointer(record, frame.SiblingSlot, frame.SiblingPointer);
                }

                childPointer = frame.Pointer;
            }
        }

        foreach (Frame frame in frames)
        {
            if (frame.RecordOffset >= 0) warmed.Index(address, frame.Path, frame.Pointer);
            if (frame.SiblingRecordOffset >= 0) warmed.Index(address, frame.Path.Append(frame.SiblingSlot), frame.SiblingPointer);
        }
    }

    /// <summary>Reads the node <paramref name="child"/> refers to in place, or writes its record from <paramref name="reader"/> to <paramref name="records"/>.</summary>
    /// <remarks>Read RLP is trusted to be the node of the hash its parent holds: the pre-block path reaches the reader only below a subtree unchanged since persistence.</remarks>
    /// <param name="records">The scratch records, rented here on the first node read from <paramref name="reader"/>.</param>
    /// <param name="recordsLength">The bytes of <paramref name="records"/> in use, advanced past a written record and its alignment padding.</param>
    /// <returns>False when the reader misses, or its record does not fit <paramref name="records"/>.</returns>
    private static bool TryRead(INodeRecordBuffer buffer, WarmedNodeBuffer warmed, ReadOnlySnapshotBundle reader, Hash256? address,
        in TreePath path, in ChildRef child, ref byte[]? records, ref int recordsLength, out Frame frame)
    {
        frame = new Frame { Path = path, RecordOffset = -1, ChildSlot = -1, SiblingSlot = -1, SiblingRecordOffset = -1 };
        ulong pointer = child.Pointer;
        if (WarmedNodeRecordBuffer.TryLocate(buffer, warmed, pointer, out NodeRecord record) || warmed.TryGet(address, path, out record, out pointer))
        {
            frame.Record = record;
            frame.Pointer = pointer;
            return true;
        }

        if (!reader.TryLoadPersistedRlp(address, path, child.Data, ReadFlags.None,
                Decode, new LoadTarget(in child.Data, NodeRecordCodec.NodeKeyHash(address, path), ref frame, ref records, ref recordsLength))) return false;

        return frame.RecordOffset >= 0;
    }

    /// <summary>Loads the only other child of <paramref name="branch"/>, which it collapses into when the matching leaf is deleted.</summary>
    private static void PrefetchSibling(INodeRecordBuffer buffer, WarmedNodeBuffer warmed, ReadOnlySnapshotBundle reader, Hash256? address,
        ref Frame branch, ref byte[]? records, ref int recordsLength)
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
            || !TryRead(buffer, warmed, reader, address, branch.Path.Append(siblingSlot), sibling, ref records, ref recordsLength, out Frame loaded)) return;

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

    private readonly ref struct LoadTarget
    {
        public readonly ref readonly ValueHash256 Hash;
        public readonly ulong NodeKeyHash;
        public readonly ref Frame Frame;
        public readonly ref byte[]? Records;
        public readonly ref int RecordsLength;

        public LoadTarget(in ValueHash256 hash, ulong nodeKeyHash, ref Frame frame, ref byte[]? records, ref int recordsLength)
        {
            Hash = ref hash;
            NodeKeyHash = nodeKeyHash;
            Frame = ref frame;
            Records = ref records;
            RecordsLength = ref recordsLength;
        }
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
