// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Nethermind.Core.Crypto;

namespace Nethermind.Trie.NodeBuffer;

internal enum NodeRecordKind : byte
{
    Leaf,
    Extension,

    /// <summary>A branch whose every non-empty child is referenced by hash.</summary>
    HashedBranch,

    /// <summary>A branch with at least one embedded child.</summary>
    InlineBranch,

    /// <summary>A buffer-only record indexing a trie root; never a node.</summary>
    RootKey,
}

/// <summary>The byte layout of a trie node record, shared by the trie node buffer and warmed nodes.</summary>
/// <remarks>
/// All fields are little-endian:
/// <code>
/// 0   1   kind (<see cref="NodeRecordKind"/>)
/// 1   1   slot code of a storage node, see <see cref="SlotCodeOf"/>, else 0
/// 2   2   hash mask: bit i set when child i is referenced by hash (an extension's child is bit 0)
/// 4   4   RLP length
/// 8   32  keccak256 of the RLP
/// 40  8   node key hash, <see cref="NodeKeyHash"/>
/// 48  8 * popcount(mask)  buffer pointers of the hash children, ascending child index, 0 when unknown
/// ..  RLP length          the node's standard RLP, exactly the bytes that are hashed and persisted
/// </code>
/// A root key record is <see cref="RootKeyLength"/> bytes long instead.
/// </remarks>
internal static class NodeRecordCodec
{
    internal const int OffsetBits = 32;
    public const int HeaderLength = 48;
    public const int PointerLength = 8;
    public const int RootKeyLength = 88;
    public const int RecordAlignment = 8;

    public const int SlotCodeOffset = 1;
    public const int HashMaskOffset = 2;
    public const int RlpLengthOffset = 4;
    public const int HashOffset = 8;
    public const int NodeKeyHashOffset = 40;

    public const uint TransientGenerationMask = 1u << 31;
    public const ulong TransientPointerMask = (ulong)TransientGenerationMask << OffsetBits;

    /// <summary>The slot code of a subtree with no known slot count.</summary>
    public const byte UnknownSlots = 0;

    /// <summary>The slot code of a subtree with more slots than a code holds exactly, or with a leaf flat storage cannot reproduce.</summary>
    public const byte ManySlots = byte.MaxValue;

    /// <summary>The slot code of a subtree of <paramref name="count"/> slots: the count plus one, saturating at <see cref="ManySlots"/>.</summary>
    public static byte SlotCodeOf(int count) => count >= ManySlots - 1 ? ManySlots : (byte)(count + 1);

    /// <returns>Whether <paramref name="code"/> holds an exact slot count.</returns>
    public static bool TryGetSlots(byte code, out int count)
    {
        count = code - 1;
        return code is not UnknownSlots and not ManySlots;
    }

    /// <summary>The slot code of a subtree of <paramref name="code"/> once <paramref name="delta"/> slots are added or, when negative, removed.</summary>
    public static byte AddSlots(byte code, int delta) =>
        code is UnknownSlots or ManySlots ? code : code - 1 + delta is var count && count >= 0 ? SlotCodeOf(count) : UnknownSlots;

    /// <summary>Whether a storage leaf value, the RLP of the slot, is the minimal one flat storage reproduces.</summary>
    public static bool IsMinimalSlotValue(ReadOnlySpan<byte> value)
    {
        if (value.Length == 1) return value[0] is > 0 and < 0x80;
        int length = value.Length - 1;
        return length is >= 1 and <= 32 && value[0] == 0x80 + length && (length == 1 ? value[1] >= 0x80 : value[1] != 0);
    }

    public static bool IsTransient(ulong pointer) => (pointer & TransientPointerMask) != 0;

    public static ulong PersistentPointer(ulong pointer) => IsTransient(pointer) ? 0 : pointer;

    /// <summary>Whether <paramref name="node"/> is a record rather than a node's RLP.</summary>
    /// <remarks>A record starts with its <see cref="NodeRecordKind"/>, while node RLP is a list, whose prefix is at least 0xc0.</remarks>
    public static bool IsRecord(ReadOnlySpan<byte> node) => node[0] < 0xc0;

    private const int BranchChildCount = 16;

    /// <summary>Length of the record that starts with <paramref name="header"/>.</summary>
    public static int Length(ReadOnlySpan<byte> header) => (NodeRecordKind)header[0] == NodeRecordKind.RootKey
        ? RootKeyLength
        : Length(BitOperations.PopCount(BinaryPrimitives.ReadUInt16LittleEndian(header[HashMaskOffset..])),
            (int)BinaryPrimitives.ReadUInt32LittleEndian(header[RlpLengthOffset..]));

    public static int Length(int hashChildCount, int rlpLength) => HeaderLength + PointerLength * hashChildCount + rlpLength;

    public static int AlignedLength(int length) => (length + RecordAlignment - 1) & -RecordAlignment;

    /// <summary>A well-mixed 64-bit hash of a node position, which identifies the records of one trie path.</summary>
    /// <param name="address">The storage trie's address hash, or null for the state trie.</param>
    public static ulong NodeKeyHash(Hash256? address, in TreePath path)
    {
        ulong addressWord = address is null ? 0 : MemoryMarshal.Read<ulong>(address.Bytes);
        ReadOnlySpan<ulong> pathWords = MemoryMarshal.Cast<byte, ulong>(path.Path.Bytes);
        ulong key = addressWord * 0x9E3779B97F4A7C15
            ^ pathWords[0]
            ^ BitOperations.RotateLeft(pathWords[1], 17)
            ^ BitOperations.RotateLeft(pathWords[2], 31)
            ^ BitOperations.RotateLeft(pathWords[3], 47)
            ^ (ulong)path.Length * 0xC2B2AE3D27D4EB4F;

        // The MurmurHash3 64-bit finalizer.
        key ^= key >> 33;
        key *= 0xff51afd7ed558ccd;
        key ^= key >> 33;
        key *= 0xc4ceb9fe1a85ec53;
        return key ^ key >> 33;
    }

    /// <summary>Decodes the record kind and hash mask of a node's RLP for <see cref="WriteFromRlp"/>.</summary>
    /// <remarks>The RLP is trusted to be a node of a keccak-keyed trie, whose branches have no value, so it is not checked.</remarks>
    public static void Decode(ReadOnlySpan<byte> rlp, out NodeRecordKind kind, out ushort hashMask)
    {
        NodeRlpReader reader = new(rlp);
        int position = 0;
        reader.ReadSequenceLength(ref position, out _);
        int itemsStart = position;
        reader.SkipItems(ref position, 2);
        if (position == rlp.Length)
        {
            reader.DecodeByteArraySpan(ref itemsStart, out ReadOnlySpan<byte> hexPrefix);
            bool isLeaf = NodeRlp.IsLeafHexPrefix(hexPrefix);
            kind = isLeaf ? NodeRecordKind.Leaf : NodeRecordKind.Extension;
            hashMask = (ushort)(!isLeaf && rlp[itemsStart] == NodeRlpReader.KeccakRlpPrefix ? 1 : 0);
            return;
        }

        kind = NodeRecordKind.HashedBranch;
        hashMask = 0;
        position = itemsStart;
        for (int i = 0; i < BranchChildCount; i++)
        {
            if (rlp[position] == NodeRlpReader.KeccakRlpPrefix) hashMask |= (ushort)(1 << i);
            else if (reader.IsSequenceNext(position)) kind = NodeRecordKind.InlineBranch;
            reader.SkipItem(ref position);
        }
    }

    /// <summary>Writes the record of <paramref name="rlp"/>, with every child pointer 0.</summary>
    /// <param name="kind">From <see cref="Decode"/>.</param>
    /// <param name="hashMask">From <see cref="Decode"/>.</param>
    /// <param name="destination">At least <see cref="Length(int, int)"/> bytes.</param>
    public static void WriteFromRlp(ReadOnlySpan<byte> rlp, NodeRecordKind kind, ushort hashMask, in ValueHash256 hash, ulong nodeKeyHash, Span<byte> destination)
    {
        int pointersLength = PointerLength * BitOperations.PopCount(hashMask);
        destination[..HashOffset].Clear();
        destination[0] = (byte)kind;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[HashMaskOffset..], hashMask);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[RlpLengthOffset..], (uint)rlp.Length);
        hash.Bytes.CopyTo(destination[HashOffset..]);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[NodeKeyHashOffset..], nodeKeyHash);
        destination.Slice(HeaderLength, pointersLength).Clear();
        rlp.CopyTo(destination[(HeaderLength + pointersLength)..]);
    }

    /// <summary>Whether the embedded node <paramref name="rlp"/> is a leaf, which readers parse in place.</summary>
    /// <remarks>
    /// Readers decode any other embedded node into a record, a slow path for a case that is only theoretically possible: an embedded
    /// branch is under 32 bytes, so it holds only embedded leaves with at most seven key nibbles left, which needs two keys sharing at
    /// least 224 bits, and an embedded extension sits above such a branch. Keccak keys sharing that many bits are infeasible to find.
    /// </remarks>
    internal static bool IsInlineLeaf(ReadOnlySpan<byte> rlp)
    {
        NodeRlpReader reader = new(rlp);
        int position = 0;
        reader.ReadSequenceLength(ref position, out _);
        // A branch starts with a child, an empty string or an embedded node, while a leaf or an extension starts with its key, which is never empty.
        if (reader.IsSequenceNext(position)) return false;
        reader.DecodeByteArraySpan(ref position, out ReadOnlySpan<byte> key);
        return !key.IsEmpty && NodeRlp.IsLeafHexPrefix(key);
    }
}
