// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.State.Proofs;

// The indexed tries from Yellow Paper section 4.4 have prefix-free RLP integer keys,
// ordered 1..127, 0, 128..N, so each subtree can be hashed before encoding its sibling.
internal static partial class IndexedTrieRoot
{
    internal const int LeafBatchSize = 16;
    private const int PrecomputedBranchLength = -Keccak.Size;
    private const int BranchPrefixLength = 3;
    private const int BranchChildCount = 16;
    private const int MaxBranchContentLength = BranchChildCount * Rlp.LengthOfKeccakRlp + 1;
    private const int MaxBranchLength = BranchPrefixLength + MaxBranchContentLength;
    private const int MaxEncodedPathLength = 6;
    private const int BranchNodeBufferLength = MaxBranchLength + MaxEncodedPathLength;
    internal const int MinItemsForParallelRootHash = 64;
    internal const int MinReceiptsForParallelRootHash = LeafBatchSize;

    private readonly struct PrecomputedBranches : IFlag
    {
        public static bool IsActive => true;
    }

    internal enum LeafBatching
    {
        None,
        Encoded,
        SmallValues,
        MultiBlock
    }

    internal interface IValueEncoder<T>
    {
        LeafBatching Batching { get; }
        void PreparePositions(ReadOnlySpan<T> items, int start, int end);
        ReadOnlySpan<byte> GetEncodedValue(T item);
        int GetLength(T item);
        void Encode(ref RlpWriter writer, T item);
    }

    /// <summary>Holds one encoded branch or extension node and its encoded path.</summary>
    [InlineArray(BranchNodeBufferLength)]
    private struct BranchNodeBuffer
    {
        private byte _element0;
    }

    internal readonly ref partial struct Calculator<T, TEncoder> where TEncoder : struct, IValueEncoder<T>
    {
        // Most transaction and receipt leaves fit, sparing them a pool round trip.
        private const int StackLeafLength = 1024;

        [SkipLocalsInit]
        private NodeReference Build<TPrecomputed, TProof>(int start, int end, int depth, ref ProofState proof)
            where TPrecomputed : struct, IFlag
            where TProof : struct, IFlag
        {
            Debug.Assert(end - start > 1);
            int zeroPosition = Math.Min(_items.Length - 1, 127);
            int proofPosition = typeof(TProof) == typeof(OnFlag) ? ProofPosition : -1;
            Key first = GetKeyFromZeroPosition(start, zeroPosition);
            Key last = GetKeyFromZeroPosition(end - 1, zeroPosition);
            int commonDepth = CommonPrefix(first, last);

            Unsafe.SkipInit(out BranchNodeBuffer buffer);
            Span<byte> encoded = buffer;
            if (commonDepth != depth)
            {
                int pathLength = EncodePath(first, depth, commonDepth - depth, isLeaf: false, encoded[MaxBranchLength..]);
                ReadOnlySpan<byte> path = encoded.Slice(MaxBranchLength, pathLength);
                NodeReference child = Build<TPrecomputed, TProof>(start, end, commonDepth, ref proof);
                int contentLength = Rlp.LengthOf(path) + child.EncodedLength;
                int position = Rlp.StartSequence(encoded, 0, contentLength);
                position = Rlp.Encode(encoded, position, path);
                position += child.WriteTo(encoded[position..]);
                if (typeof(TProof) == typeof(OnFlag) && (uint)(proofPosition - start) < (uint)(end - start) && (depth == 0 || position >= Keccak.Size))
                    proof.Record(encoded[..position]);
                return NodeReference.FromRlp(encoded[..position]);
            }

            // A completed terminal branch replaces its first leaf; extension paths above it still apply.
            if (typeof(TPrecomputed) == typeof(PrecomputedBranches) && end - start == BranchChildCount && Leaves[start].Length == PrecomputedBranchLength)
            {
                Debug.Assert(typeof(TProof) != typeof(OnFlag) || (uint)(proofPosition - start) >= BranchChildCount);
                return new NodeReference(Leaves[start].Value, Keccak.Size);
            }

            int offset = BranchPrefixLength;
            if (first.Length == depth + 1 && last.Length == first.Length)
            {
                // Within a fixed-length RLP prefix, indexed keys have consecutive final nibbles.
                int firstNibble = first.Nibble(depth);
                Debug.Assert(end - start == last.Nibble(depth) - firstNibble + 1);
                encoded.Slice(offset, firstNibble).Fill(Rlp.EmptyByteArrayByte);
                offset += firstNibble;
                if (typeof(TPrecomputed) != typeof(OffFlag))
                {
                    foreach (NodeReference child in Leaves.Slice(start, end - start))
                        offset += child.WriteTo(encoded[offset..]);
                }
                else
                {
                    for (int pos = start; pos < end; pos++)
                    {
                        // The branch consumed the last nibble, so every child has the same empty leaf path.
                        Debug.Assert(GetKeyFromZeroPosition(pos, zeroPosition).Length == depth + 1);
                        NodeReference child = EncodeLeaf([0x20], isRoot: false, pos, precomputed: false,
                            collectProof: typeof(TProof) == typeof(OnFlag) && pos == proofPosition, ref proof);
                        offset += child.WriteTo(encoded[offset..]);
                    }
                }
                int emptyChildren = 16 - firstNibble - (end - start);
                encoded.Slice(offset, emptyChildren).Fill(Rlp.EmptyByteArrayByte);
                offset += emptyChildren;
            }
            else
            {
                int cursor = start;
                for (int nibble = 0; nibble < 16; nibble++)
                {
                    if (cursor == end || GetKeyFromZeroPosition(cursor, zeroPosition).Nibble(depth) != nibble)
                    {
                        encoded[offset++] = Rlp.EmptyByteArrayByte;
                        continue;
                    }

                    int next = cursor + 1;
                    if (end - cursor >= 32)
                    {
                        int upper = end;
                        while (next < upper)
                        {
                            int middle = next + ((upper - next) >> 1);
                            if (GetKeyFromZeroPosition(middle, zeroPosition).Nibble(depth) == nibble) next = middle + 1;
                            else upper = middle;
                        }
                    }
                    else
                    {
                        while (next < end && GetKeyFromZeroPosition(next, zeroPosition).Nibble(depth) == nibble) next++;
                    }
                    NodeReference child = next - cursor == 1
                        ? SingleChild<TPrecomputed, TProof>(cursor, zeroPosition, depth + 1, proofPosition, ref proof)
                        : Build<TPrecomputed, TProof>(cursor, next, depth + 1, ref proof);
                    offset += child.WriteTo(encoded[offset..]);
                    cursor = next;
                }
            }
            encoded[offset++] = Rlp.EmptyByteArrayByte;
            int branchLength = offset - BranchPrefixLength;
            int prefixLength = Rlp.StartSequence(encoded, 0, branchLength);
            Debug.Assert(branchLength <= MaxBranchContentLength);
            Debug.Assert(prefixLength <= BranchPrefixLength);
            encoded.Slice(BranchPrefixLength, branchLength).CopyTo(encoded[prefixLength..]);
            int totalBranchLength = prefixLength + branchLength;
            if (typeof(TProof) == typeof(OnFlag) && (uint)(proofPosition - start) < (uint)(end - start) && (depth == 0 || totalBranchLength >= Keccak.Size))
                proof.Record(encoded[..totalBranchLength]);
            return NodeReference.FromRlp(encoded[..totalBranchLength]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NodeReference SingleChild<TPrecomputed, TProof>(int position, int zeroPosition, int depth, int proofPosition, ref ProofState proof)
            where TPrecomputed : struct, IFlag
            where TProof : struct, IFlag
        {
            if (typeof(TPrecomputed) != typeof(OffFlag))
                return Leaves[position];
            Key key = GetKeyFromZeroPosition(position, zeroPosition);
            return typeof(TProof) == typeof(OnFlag) && position == proofPosition
                ? ProofLeaf(key, depth, position, precomputed: false, ref proof)
                : Leaf(key, depth, position);
        }

        [SkipLocalsInit]
        private NodeReference Leaf(Key key, int depth, int position) =>
            EncodeLeaf(key, depth, position, precomputed: false, collectProof: false, ref Unsafe.NullRef<ProofState>());

        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private NodeReference EncodeLeaf(Key key, int depth, int position, bool precomputed, bool collectProof, ref ProofState proof)
        {
            Span<byte> path = stackalloc byte[MaxEncodedPathLength];
            int pathLength = EncodePath(key, depth, key.Length - depth, isLeaf: true, path);
            return EncodeLeaf(path[..pathLength], depth == 0, position, precomputed, collectProof, ref proof);
        }

        [SkipLocalsInit]
        private NodeReference EncodeLeaf(scoped ReadOnlySpan<byte> path, bool isRoot, int position, bool precomputed, bool collectProof, ref ProofState proof)
        {
            T item = _items[GetIndex(position, _items.Length)];
            ReadOnlySpan<byte> encodedValue = _encoder.GetEncodedValue(item);
            int valueLength = encodedValue.IsEmpty ? GetLength(position) : encodedValue.Length;
            Debug.Assert(valueLength > 0, "Empty encodings require trie deletion semantics.");
            Span<byte> shortValue = stackalloc byte[1];
            if (valueLength == 1)
            {
                RlpWriter shortWriter = RlpWriter.ContentWriter(shortValue);
                if (encodedValue.IsEmpty) _encoder.Encode(ref shortWriter, item);
                else shortValue[0] = encodedValue[0];
            }

            bool unprefixedByte = valueLength == 1 && shortValue[0] < 128;
            int encodedValueLength = Rlp.LengthOfByteString(valueLength, unprefixedByte ? (byte)0 : (byte)128);
            int contentLength = Rlp.LengthOf(path) + encodedValueLength;
            int totalLength = Rlp.LengthOfSequence(contentLength);
            byte[]? rented = null;
            Span<byte> buffer = totalLength <= StackLeafLength
                ? stackalloc byte[StackLeafLength]
                : rented = SafeArrayPool<byte>.Shared.Rent(totalLength);
            RlpWriter writer = RlpWriter.ContentWriter(buffer[..totalLength]);
            RlpSequence sequence = writer.StartSequence(contentLength);
            writer.Encode(path);
            if (valueLength <= 1)
            {
                writer.Encode(shortValue[..valueLength]);
            }
            else
            {
                if (encodedValue.IsEmpty)
                {
                    writer.StartByteArray(valueLength, false);
                    _encoder.Encode(ref writer, item);
                }
                else writer.Encode(encodedValue);
            }
            writer.EndSequence(sequence);
            Debug.Assert(writer.Length == totalLength);
            if (collectProof && (isRoot || writer.Length >= Keccak.Size))
                proof.Record(buffer[..writer.Length]);
            NodeReference reference = precomputed ? Leaves[position] : NodeReference.FromRlp(buffer[..writer.Length]);
            Debug.Assert(!precomputed || reference == NodeReference.FromRlp(buffer[..writer.Length]));

            if (rented is not null) SafeArrayPool<byte>.Shared.Return(rented);

            return reference;
        }
    }

    private static Hash256 ToRootHash(in NodeReference root) =>
        root.Length == Keccak.Size ? new Hash256(root.Value) : Keccak.Compute(root.Value.Bytes[..root.Length]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetIndex(int position, int count) =>
        GetIndexFromZeroPosition(position, Math.Min(count - 1, 127));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIndexFromZeroPosition(int position, int zeroPosition) =>
        position < zeroPosition ? position + 1 : position == zeroPosition ? 0 : position;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Key GetKey(int position, int count) =>
        GetKeyFromZeroPosition(position, Math.Min(count - 1, 127));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Key GetKeyCore(int position, int zeroPosition)
    {
        uint index = (uint)GetIndexFromZeroPosition(position, zeroPosition);
        if (index < 128)
            return new(((index == 0 ? 128UL : index) << 56) | 2);
        int byteCount = (int)((uint)(39 - BitOperations.LeadingZeroCount(index)) >> 3);
        return new(((ulong)(128 + byteCount) << 56) | ((ulong)index << (56 - byteCount * 8)) | (uint)((byteCount + 1) * 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CommonPrefix(Key first, Key last)
    {
        Debug.Assert(first != last);
        return BitOperations.LeadingZeroCount(first.Packed ^ last.Packed) >> 2;
    }

    private static int EncodePath(Key key, int depth, int length, bool isLeaf, Span<byte> output)
    {
        int end = depth + length;
        byte flags = isLeaf ? (byte)32 : (byte)0;
        output[0] = (length & 1) != 0 ? (byte)(flags | 16 | key.Nibble(depth++)) : flags;
        int position = 1;
        while (depth < end)
        {
            output[position++] = (byte)((key.Nibble(depth) << 4) | key.Nibble(depth + 1));
            depth += 2;
        }
        return position;
    }

    private readonly record struct Key(ulong Packed)
    {
        public int Length => (int)(byte)Packed;
        public int Nibble(int depth) => (int)((Packed << (depth << 2)) >> 60);
    }

    internal readonly record struct NodeReference(ValueHash256 Value, int Length)
    {
        public int EncodedLength => Length == 32 ? 33 : Length;

        public int WriteTo(Span<byte> output)
        {
            if (Length == 32)
            {
                output[0] = 160;
                Value.Bytes.CopyTo(output[1..]);
                return 33;
            }
            Value.Bytes[..Length].CopyTo(output);
            return Length;
        }

        public static NodeReference FromRlp(ReadOnlySpan<byte> encoded)
        {
            ValueHash256 value = default;
            if (encoded.Length < 32)
            {
                encoded.CopyTo(value.BytesAsSpan);
                return new(value, encoded.Length);
            }
            return new(ValueKeccak.Compute(encoded), 32);
        }
    }
}
