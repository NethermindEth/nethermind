// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

using MemoryMarshal = System.Runtime.InteropServices.MemoryMarshal;

namespace Nethermind.State.Proofs;

// The indexed tries from Yellow Paper section 4.4 have prefix-free RLP integer keys,
// ordered 1..127, 0, 128..N, so each subtree can be hashed before encoding its sibling.
internal static class IndexedTrieRoot
{
    internal const int LeafBatchSize = 16;
    private const int PrecomputedBranchLength = -Keccak.Size;
    private const int BranchPrefixLength = 3;
    private const int BranchChildCount = 16;
    private const int MaxBranchContentLength = BranchChildCount * Rlp.LengthOfKeccakRlp + 1;
    private const int MaxBranchLength = BranchPrefixLength + MaxBranchContentLength;
    private const int MaxHashBatchSize = 8;
    private const int MinHashBatchSize = 2;
    private const int KeccakRate = 136;
    private const int MaxEncodedPathLength = 6;
    private const int MaxProofDepth = 12;
    private const int VectorByteLength = 32;
    private const int LeafBatchBufferLength = MaxHashBatchSize * (KeccakRate + Keccak.Size + 2 * sizeof(int)) + MaxEncodedPathLength;
    private const int MultiBlockLeafBufferLength = LeafBatchSize * (3 * sizeof(int) + MaxEncodedPathLength) + MaxHashBatchSize * (Keccak.Size + 2 * sizeof(int));
    private const int BranchBatchBufferLength = MaxHashBatchSize * (KeccakHash.Hash532InputLength + Keccak.Size + sizeof(int));
    private const int BranchNodeBufferLength = MaxBranchLength + MaxEncodedPathLength;
    internal const int MinItemsForParallelRootHash = 64;
    internal const int MinReceiptsForParallelRootHash = LeafBatchSize;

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
        ReadOnlySpan<byte> GetEncodedValue(T item);
        int GetLength(T item);
        void Encode(ref RlpWriter writer, T item);
    }

    /// <summary>Holds eight padded rate blocks, hashes, indices, lengths, and an encoded path.</summary>
    [InlineArray((LeafBatchBufferLength + VectorByteLength - 1) / VectorByteLength)]
    private struct LeafBatchBuffer
    {
        private Vector256<byte> _element0;
    }

    /// <summary>Holds sixteen leaf descriptors and eight output hashes, positions, and lengths.</summary>
    [InlineArray((MultiBlockLeafBufferLength + VectorByteLength - 1) / VectorByteLength)]
    private struct MultiBlockLeafBuffer
    {
        private Vector256<byte> _element0;
    }

    /// <summary>Holds eight full branch inputs, output hashes, and positions.</summary>
    [InlineArray((BranchBatchBufferLength + VectorByteLength - 1) / VectorByteLength)]
    private struct BranchBatchBuffer
    {
        private Vector256<byte> _element0;
    }

    /// <summary>Holds one encoded branch or extension node and its encoded path.</summary>
    [InlineArray((BranchNodeBufferLength + VectorByteLength - 1) / VectorByteLength)]
    private struct BranchNodeBuffer
    {
        private Vector256<byte> _element0;
    }

    [InlineArray(MinItemsForParallelRootHash)]
    private struct SequentialLeafBuffer
    {
        private NodeReference _element0;
    }

    [InlineArray(MaxProofDepth)]
    private struct ProofNodes
    {
        private byte[] _element0;
    }

    private struct ProofState
    {
        public ProofNodes Nodes;
        public int Count;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Record(ReadOnlySpan<byte> encoded) => Nodes[Count++] = encoded.ToArray();

        public readonly byte[][] ToArray()
        {
            int count = Count;
            byte[][] result = new byte[count][];
            ref byte[] dst = ref MemoryMarshal.GetArrayDataReference(result);
            for (int i = 0; i < count; i++)
            {
                Unsafe.Add(ref dst, i) = Nodes[count - 1 - i];
            }
            return result;
        }
    }

    internal readonly ref struct Calculator<T, TEncoder>(ReadOnlySpan<T> items, TEncoder encoder,
        ReadOnlySpan<NodeReference> leaves = default, Span<int> valueLengths = default, int valueLengthsStart = 0,
        int proofTarget = 0) where TEncoder : struct, IValueEncoder<T>
    {
        private const int MinimumBranchBatch = 2;
        private const int FullBranchLength = KeccakHash.Hash532InputLength;
        // A 136-byte Keccak rate block leaves 11 bytes for the longest RLP/path prefix and one for padding.
        private const int MaxSingleBlockValueLength = 124;
        private const int MaxMultiBlockValueLength = 16 * KeccakRate - 12;
        private readonly ReadOnlySpan<T> _items = items;
        private readonly ReadOnlySpan<NodeReference> _leaves = leaves;
        private readonly Span<int> _valueLengths = valueLengths;
        // One-based target position so a default-constructed Calculator (0) disables proof collection.
        private readonly int _proofTarget = proofTarget;

        public Hash256 Calculate(bool canBeParallel = true, int minItemsForParallel = MinItemsForParallelRootHash) =>
            CalculateCore(ref Unsafe.NullRef<ProofState>(), canBeParallel, minItemsForParallel);

        public byte[][] CalculateProof(int index, out Hash256 root, bool canBeParallel = true, int minItemsForParallel = MinItemsForParallelRootHash)
        {
            Debug.Assert((uint)index < (uint)_items.Length);
            ProofState proof = default;
            int target = GetPosition(index, _items.Length) + 1;
            root = new Calculator<T, TEncoder>(_items, encoder, _leaves, _valueLengths, valueLengthsStart, target)
                .CalculateCore(ref proof, canBeParallel, minItemsForParallel);
            return proof.ToArray();
        }

        private Hash256 CalculateCore(ref ProofState proof, bool canBeParallel, int minItemsForParallel)
        {
            if (_items.IsEmpty) return Keccak.EmptyTreeHash;
            if (KeccakHash.MaxBatchWidth != 0 && _leaves.IsEmpty && _items.Length is >= MaxHashBatchSize and <= MinItemsForParallelRootHash
                && encoder.Batching is LeafBatching.Encoded or LeafBatching.MultiBlock)
            {
                Span<int> lengths = stackalloc int[_items.Length];
                lengths.Fill(-1);
                bool canBatch = TryGetMultiBlockLengths(lengths);
                Calculator<T, TEncoder> calculator = new(_items, encoder, valueLengths: lengths, proofTarget: _proofTarget);
                return canBatch ? calculator.CalculateMultiBlockSequential(ref proof) : calculator.CalculateRegular(ref proof, canBeParallel, minItemsForParallel);
            }
            return CalculateRegular(ref proof, canBeParallel, minItemsForParallel);
        }

        private Hash256 CalculateRegular(ref ProofState proof, bool canBeParallel, int minItemsForParallel)
        {
            // One batch is the floor: below it there is no fan-out, and a lone leaf gets the wrong depth.
            if (!canBeParallel || RuntimeInformation.IsSingleProcessor || _items.Length <= Math.Max(LeafBatchSize, minItemsForParallel))
                return CalculateSequential(ref proof);
            return CalculateParallel(ref proof);
        }

        internal bool TryGetMultiBlockLengths(Span<int> lengths)
        {
            int count = _items.Length;
            for (int position = 0; position < count; position++)
            {
                int length = encoder.GetLength(_items[GetIndex(position, count)]);
                lengths[position] = length;
                if (length is <= MaxSingleBlockValueLength or > MaxMultiBlockValueLength) return false;
            }
            return true;
        }

        [SkipLocalsInit]
        internal void BatchTerminalBranches(Span<NodeReference> references)
        {
            Unsafe.SkipInit(out BranchBatchBuffer scratch);
            Span<byte> memory = MemoryMarshal.AsBytes((Span<Vector256<byte>>)scratch);
            int inputLength = Avx512F.IsSupported ? FullBranchLength : KeccakHash.Hash532PaddedLength;
            int batchSize = KeccakHash.MaxBatchWidth;
            Span<byte> blocks = memory[..(batchSize * inputLength)];
            Span<byte> hashes = memory.Slice(blocks.Length, batchSize * Keccak.Size);
            Span<int> positions = MemoryMarshal.Cast<byte, int>(memory.Slice(blocks.Length + hashes.Length, batchSize * sizeof(int)));
            int pending = 0;
            int itemCount = _items.Length;
            int proofPosition = _proofTarget - 1;
            for (int start = 0; start <= references.Length - BranchChildCount; start++)
            {
                // Sixteen aligned consecutive indices share every RLP key nibble except the last.
                int index = GetIndex(start, itemCount);
                if ((index & 15) != 0 || GetIndex(start + BranchChildCount - 1, itemCount) != index + BranchChildCount - 1) continue;
                if ((uint)(proofPosition - start) < BranchChildCount) continue;
                bool allHashed = true;
                for (int j = 0; j < BranchChildCount; j++)
                {
                    if (references[start + j].Length != Keccak.Size)
                    {
                        allHashed = false;
                        break;
                    }
                }
                if (!allHashed) continue;
                Span<byte> block = blocks.Slice(pending * inputLength, inputLength);
                Rlp.StartSequence(block, 0, MaxBranchContentLength);
                for (int j = 0; j < BranchChildCount; j++)
                {
                    int offset = BranchPrefixLength + j * Rlp.LengthOfKeccakRlp;
                    block[offset] = 0xa0;
                    references[start + j].Value.Bytes.CopyTo(block.Slice(offset + 1, Keccak.Size));
                }
                block[FullBranchLength - 1] = Rlp.EmptyByteArrayByte;
                if (!Avx512F.IsSupported)
                {
                    block[FullBranchLength..].Clear();
                    block[FullBranchLength] = 0x01;
                    block[^1] = 0x80;
                }
                positions[pending++] = start;
                start += BranchChildCount - 1;
                if (pending != batchSize) continue;
                HashTerminalBranches(blocks, hashes, positions[..pending], references, inputLength);
                pending = 0;
            }
            // HashTerminalBranches already dispatches per hardware, and a cleared lane costs the same
            // as a full one, so an AVX2-only remainder of two or three is still worth one batched call.
            if (pending >= MinimumBranchBatch)
            {
                blocks[(pending * inputLength)..].Clear();
                HashTerminalBranches(blocks, hashes, positions[..pending], references, inputLength);
            }
        }

        private bool CanBatchLeavesSequentially()
        {
            if (encoder.Batching == LeafBatching.SmallValues) return _items.Length >= 8;
            if (_items.Length is < LeafBatchSize or > MinItemsForParallelRootHash)
                return false;
            foreach (T item in _items)
                if (encoder.GetEncodedValue(item).Length is < Keccak.Size or > MaxSingleBlockValueLength)
                    return false;
            return true;
        }

        private Hash256 CalculateEncodedSequential(ref ProofState proof)
        {
            using ArrayPoolList<NodeReference> references = new(_items.Length, _items.Length);
            CalculateEncodedLeafBatch(0, _items.Length, references.AsSpan());
            return new Calculator<T, TEncoder>(_items, encoder, references.AsSpan(),
                _valueLengths, valueLengthsStart, _proofTarget).CalculateSequential(ref proof);
        }

        private Hash256 CalculateMultiBlockSequential(ref ProofState proof)
        {
            using ArrayPoolListRef<NodeReference> references = new(_items.Length, _items.Length);
            for (int start = 0; start < _items.Length; start += LeafBatchSize)
                CalculateMultiBlockLeafBatch(start, Math.Min(start + LeafBatchSize, _items.Length), references.AsSpan());
            return new Calculator<T, TEncoder>(_items, encoder, references.AsSpan(),
                _valueLengths, valueLengthsStart, _proofTarget).CalculateSequential(ref proof);
        }

        private Hash256 CalculateParallel(ref ProofState proof)
        {
            Debug.Assert(_items.Length > 1);
            using ArrayPoolList<T> inputs = new(_items);
            // Workers populate the cache only within their disjoint leaf ranges.
            using ArrayPoolList<int>? valueLengths = _valueLengths.IsEmpty ? null : new(_valueLengths);
            using ArrayPoolList<NodeReference> references = new(_items.Length, _items.Length);
            TEncoder leafEncoder = encoder;
            ParallelUnbalancedWork.For(0, (_items.Length - 1) / LeafBatchSize + 1, RuntimeInformation.ParallelOptionsLogicalCores, batch =>
            {
                int count = inputs.Count;
                int start = batch * LeafBatchSize;
                int end = start + Math.Min(LeafBatchSize, count - start);
                Span<int> batchLengths = stackalloc int[leafEncoder.Batching == LeafBatching.MultiBlock && valueLengths is null ? LeafBatchSize : 0];
                batchLengths.Fill(-1);
                Calculator<T, TEncoder> calculator = new(inputs.AsSpan(), leafEncoder,
                    valueLengths: valueLengths is null ? batchLengths : valueLengths.AsSpan(),
                    valueLengthsStart: valueLengths is null ? start : 0);
                if (KeccakHash.MaxBatchWidth != 0 && leafEncoder.Batching == LeafBatching.MultiBlock
                    && calculator.GetLength(start) is > MaxSingleBlockValueLength and <= MaxMultiBlockValueLength)
                {
                    calculator.CalculateMultiBlockLeafBatch(start, end, references.AsSpan());
                    return;
                }
                if (KeccakHash.MaxBatchWidth != 0 && leafEncoder.Batching == LeafBatching.Encoded)
                {
                    int valueLength = leafEncoder.GetEncodedValue(inputs[GetIndex(start, count)]).Length;
                    if (valueLength is >= Keccak.Size and <= MaxSingleBlockValueLength)
                    {
                        calculator.CalculateEncodedLeafBatch(start, end, references.AsSpan());
                        return;
                    }
                    if (valueLength is > MaxSingleBlockValueLength and <= MaxMultiBlockValueLength)
                    {
                        calculator.CalculateMultiBlockLeafBatch(start, end, references.AsSpan());
                        return;
                    }
                }
                for (int position = start; position < end; position++)
                {
                    Key key = GetKey(position, count);
                    references[position] = calculator.Leaf(key, GetLeafDepth(key, position, count), position);
                }
            });
            // Indices 0-15 never form a batchable branch, so this is the smallest root holding a batch.
            // Avoid scanning tiny-value tries when the first full branch is already ineligible.
            bool batchBranches = KeccakHash.MaxBatchWidth != 0 && _items.Length >= (MinimumBranchBatch + 1) * BranchChildCount
                && references[BranchChildCount - 1].Length == Keccak.Size;
            if (batchBranches) BatchTerminalBranches(references.AsSpan());
            return new Calculator<T, TEncoder>(_items, encoder, references.AsSpan(),
                valueLengths is null ? default : valueLengths.AsSpan(), 0, _proofTarget).CalculateSequential(ref proof, batchBranches);
        }

        [SkipLocalsInit]
        private void CalculateMultiBlockLeafBatch(int start, int end, Span<NodeReference> references)
        {
            int batchSize = KeccakHash.MaxBatchWidth;
            const int metadataLength = LeafBatchSize * sizeof(int);
            const int pathsLength = LeafBatchSize * MaxEncodedPathLength;
            const int hashesOffset = 3 * metadataLength + pathsLength;
            const int positionsOffset = hashesOffset + MaxHashBatchSize * Keccak.Size;
            const int indicesLength = MaxHashBatchSize * sizeof(int);
            Debug.Assert(end - start <= LeafBatchSize);
            Unsafe.SkipInit(out MultiBlockLeafBuffer scratch);
            Span<byte> storage = MemoryMarshal.AsBytes((Span<Vector256<byte>>)scratch);
            Span<int> paddedLengths = MemoryMarshal.Cast<byte, int>(storage[..metadataLength]);
            Span<int> valueLengths = MemoryMarshal.Cast<byte, int>(storage.Slice(metadataLength, metadataLength));
            Span<int> pathLengths = MemoryMarshal.Cast<byte, int>(storage.Slice(2 * metadataLength, metadataLength));
            Span<byte> paths = storage.Slice(3 * metadataLength, pathsLength);
            int maxPaddedLength = 0;
            int itemCount = _items.Length;
            for (int position = start; position < end; position++)
            {
                int slot = position - start;
                Key key = GetKey(position, itemCount);
                int leafDepth = GetLeafDepth(key, position, itemCount);
                T item = _items[GetIndex(position, itemCount)];
                ReadOnlySpan<byte> value = encoder.GetEncodedValue(item);
                int valueLength = value.IsEmpty ? GetLength(position) : value.Length;
                paddedLengths[slot] = 0;
                if (valueLength <= MaxSingleBlockValueLength || valueLength > MaxMultiBlockValueLength)
                {
                    references[position] = Leaf(key, leafDepth, position);
                    continue;
                }
                Span<byte> path = paths.Slice(slot * MaxEncodedPathLength, MaxEncodedPathLength);
                int pathLength = EncodePath(key, leafDepth, key.Length - leafDepth, isLeaf: true, path);
                int contentLength = Rlp.LengthOf(path[..pathLength]) + Rlp.LengthOfByteString(valueLength, 128);
                int paddedLength = (Rlp.LengthOfSequence(contentLength) / KeccakRate + 1) * KeccakRate;
                paddedLengths[slot] = paddedLength;
                valueLengths[slot] = valueLength;
                pathLengths[slot] = pathLength;
                maxPaddedLength = Math.Max(maxPaddedLength, paddedLength);
            }
            if (maxPaddedLength == 0) return;
            using ArrayPoolDisposableReturn rental = ArrayPoolDisposableReturn.Rent(batchSize * maxPaddedLength, out byte[] buffer);
            Span<byte> hashes = storage.Slice(hashesOffset, MaxHashBatchSize * Keccak.Size);
            Span<int> positions = MemoryMarshal.Cast<byte, int>(storage.Slice(positionsOffset, indicesLength));
            Span<int> lengths = MemoryMarshal.Cast<byte, int>(storage.Slice(positionsOffset + indicesLength, indicesLength));
            for (int first = 0; first < end - start; first++)
            {
                int paddedLength = paddedLengths[first];
                if (paddedLength == 0) continue;
                int pending = 0;
                for (int slot = first; slot < end - start; slot++)
                {
                    if (paddedLengths[slot] != paddedLength) continue;
                    paddedLengths[slot] = 0;
                    int position = start + slot;
                    T item = _items[GetIndex(position, itemCount)];
                    ReadOnlySpan<byte> value = encoder.GetEncodedValue(item);
                    ReadOnlySpan<byte> path = paths.Slice(slot * MaxEncodedPathLength, pathLengths[slot]);
                    int valueLength = valueLengths[slot];
                    int contentLength = Rlp.LengthOf(path) + Rlp.LengthOfByteString(valueLength, 128);
                    Span<byte> block = buffer.AsSpan(pending * paddedLength, paddedLength);
                    RlpWriter writer = RlpWriter.ContentWriter(block);
                    RlpSequence sequence = writer.StartSequence(contentLength);
                    writer.Encode(path);
                    if (value.IsEmpty)
                    {
                        writer.StartByteArray(valueLength, false);
                        encoder.Encode(ref writer, item);
                    }
                    else writer.Encode(value);
                    writer.EndSequence(sequence);
                    int totalLength = writer.Length;
                    Debug.Assert(totalLength == Rlp.LengthOfSequence(contentLength));
                    Debug.Assert(paddedLength == (totalLength / KeccakRate + 1) * KeccakRate);
                    block[totalLength..].Clear();
                    block[totalLength] = 0x01;
                    block[^1] |= 0x80;
                    positions[pending] = position;
                    lengths[pending++] = totalLength;
                    if (pending == batchSize)
                    {
                        HashMultiBlockLeaves(buffer, paddedLength, hashes, positions[..pending], lengths, references);
                        pending = 0;
                    }
                }
                if (pending != 0)
                    HashMultiBlockLeaves(buffer, paddedLength, hashes, positions[..pending], lengths, references);
            }
        }

        [SkipLocalsInit]
        private void CalculateEncodedLeafBatch(int start, int end, Span<NodeReference> references)
        {
            int batchSize = KeccakHash.MaxBatchWidth;
            const int rate = KeccakRate;
            const int blocksLength = MaxHashBatchSize * rate;
            const int hashesLength = MaxHashBatchSize * Keccak.Size;
            const int indicesLength = MaxHashBatchSize * sizeof(int);
            Unsafe.SkipInit(out LeafBatchBuffer buffer);
            Span<byte> storage = MemoryMarshal.AsBytes((Span<Vector256<byte>>)buffer);
            Span<byte> blocks = storage[..blocksLength];
            Span<int> positions = MemoryMarshal.Cast<byte, int>(storage.Slice(blocksLength + hashesLength, indicesLength));
            Span<int> lengths = MemoryMarshal.Cast<byte, int>(storage.Slice(blocksLength + hashesLength + indicesLength, indicesLength));
            Span<byte> path = storage.Slice(blocksLength + hashesLength + 2 * indicesLength, 6);
            int pending = 0;
            int itemCount = _items.Length;
            for (int position = start; position < end; position++)
            {
                Key key = GetKey(position, itemCount);
                int leafDepth = GetLeafDepth(key, position, itemCount);
                T item = _items[GetIndex(position, itemCount)];
                ReadOnlySpan<byte> value = encoder.GetEncodedValue(item);
                int valueLength = value.IsEmpty ? GetLength(position) : value.Length;
                if (valueLength < (encoder.Batching == LeafBatching.SmallValues ? 2 : Keccak.Size) || valueLength > MaxSingleBlockValueLength)
                {
                    references[position] = Leaf(key, leafDepth, position);
                    continue;
                }
                int pathLength = EncodePath(key, leafDepth, key.Length - leafDepth, isLeaf: true, path);
                Span<byte> block = blocks.Slice(pending * rate, rate);
                block.Clear();
                RlpWriter writer = RlpWriter.ContentWriter(block);
                RlpSequence sequence = writer.StartSequence(Rlp.LengthOf(path[..pathLength]) + Rlp.LengthOfByteString(valueLength, 128));
                writer.Encode(path[..pathLength]);
                if (value.IsEmpty)
                {
                    writer.StartByteArray(valueLength, false);
                    encoder.Encode(ref writer, item);
                }
                else writer.Encode(value);
                writer.EndSequence(sequence);
                Debug.Assert(writer.Length == Rlp.LengthOfSequence(Rlp.LengthOf(path[..pathLength]) + Rlp.LengthOfByteString(valueLength, 128)));
                if (writer.Length < Keccak.Size)
                {
                    references[position] = NodeReference.FromRlp(block[..writer.Length]);
                    continue;
                }
                block[writer.Length] = 0x01;
                block[rate - 1] |= 0x80;
                lengths[pending] = writer.Length;
                positions[pending++] = position;
                if (pending == batchSize)
                {
                    HashLeafBatch(ref buffer, references, batchSize);
                    pending = 0;
                }
            }
            if (pending >= MinHashBatchSize)
            {
                blocks[(pending * rate)..(batchSize * rate)].Clear();
                HashLeafBatch(ref buffer, references, pending);
                return;
            }
            for (int i = 0; i < pending; i++)
            {
                references[positions[i]] = NodeReference.FromRlp(blocks.Slice(i * rate, lengths[i]));
            }
        }

        private Hash256 CalculateSequential(ref ProofState proof, bool hasPrecomputedBranches = false)
        {
            if (_leaves.IsEmpty)
                return CalculateUnbatchedSequential(ref proof);
            if (_proofTarget != 0)
            {
                int proofPosition = _proofTarget - 1;
                Key key = GetKey(proofPosition, _items.Length);
                int depth = _items.Length == 1 ? 0 : GetLeafDepth(key, proofPosition, _items.Length);
                _ = ProofLeaf(key, depth, proofPosition, precomputed: true, ref proof);
            }
            return BuildRoot(_leaves, hasPrecomputedBranches, _proofTarget, ref proof);
        }

        [SkipLocalsInit]
        private Hash256 CalculateUnbatchedSequential(ref ProofState proof)
        {
            if (_items.Length == 1)
            {
                Key key = GetKey(0, 1);
                NodeReference single = _proofTarget == 0
                    ? Leaf(key, 0, 0)
                    : ProofLeaf(key, 0, 0, precomputed: false, ref proof);
                return ToRootHash(single);
            }

            if (KeccakHash.MaxBatchWidth != 0 && CanBatchLeavesSequentially())
                return CalculateEncodedSequential(ref proof);

            int count = _items.Length;
            Unsafe.SkipInit(out SequentialLeafBuffer stackLeaves);
            using ArrayPoolListRef<NodeReference> pooledLeaves = count > MinItemsForParallelRootHash ? new(count, count) : default;
            Span<NodeReference> leaves = count <= MinItemsForParallelRootHash
                ? ((Span<NodeReference>)stackLeaves)[..count]
                : pooledLeaves.AsSpan();
            int proofPosition = _proofTarget - 1;
            for (int position = 0; position < count; position++)
            {
                Key key = GetKey(position, count);
                int depth = GetLeafDepth(key, position, count);
                leaves[position] = position == proofPosition
                    ? ProofLeaf(key, depth, position, precomputed: false, ref proof)
                    : Leaf(key, depth, position);
            }
            return BuildRoot(leaves, hasPrecomputedBranches: false, _proofTarget, ref proof);
        }

        [SkipLocalsInit]
        private NodeReference Leaf(Key key, int depth, int position) =>
            EncodeLeaf(key, depth, position, precomputed: false, collectProof: false, ref Unsafe.NullRef<ProofState>());

        [MethodImpl(MethodImplOptions.NoInlining)]
        private NodeReference ProofLeaf(Key key, int depth, int position, bool precomputed, ref ProofState proof) =>
            EncodeLeaf(key, depth, position, precomputed, collectProof: true, ref proof);

        [SkipLocalsInit]
        private NodeReference EncodeLeaf(Key key, int depth, int position, bool precomputed, bool collectProof, ref ProofState proof)
        {
            T item = _items[GetIndex(position, _items.Length)];
            Span<byte> path = stackalloc byte[6];
            int pathLength = EncodePath(key, depth, key.Length - depth, isLeaf: true, path);
            ReadOnlySpan<byte> encodedValue = encoder.GetEncodedValue(item);
            int valueLength = encodedValue.IsEmpty ? GetLength(position) : encodedValue.Length;
            Debug.Assert(valueLength > 0, "Empty encodings require trie deletion semantics.");
            Span<byte> shortValue = stackalloc byte[1];
            if (valueLength == 1)
            {
                RlpWriter shortWriter = RlpWriter.ContentWriter(shortValue);
                if (encodedValue.IsEmpty) encoder.Encode(ref shortWriter, item);
                else shortValue[0] = encodedValue[0];
            }

            bool unprefixedByte = valueLength == 1 && shortValue[0] < 128;
            int encodedValueLength = Rlp.LengthOfByteString(valueLength, unprefixedByte ? (byte)0 : (byte)128);
            int contentLength = Rlp.LengthOf(path[..pathLength]) + encodedValueLength;
            int totalLength = Rlp.LengthOfSequence(contentLength);
            byte[]? rented = null;
            Span<byte> buffer = totalLength <= StackLeafLength
                ? stackalloc byte[StackLeafLength]
                : rented = SafeArrayPool<byte>.Shared.Rent(totalLength);
            RlpWriter writer = RlpWriter.ContentWriter(buffer[..totalLength]);
            RlpSequence sequence = writer.StartSequence(contentLength);
            writer.Encode(path[..pathLength]);
            if (valueLength <= 1)
            {
                writer.Encode(shortValue[..valueLength]);
            }
            else
            {
                if (encodedValue.IsEmpty)
                {
                    writer.StartByteArray(valueLength, false);
                    encoder.Encode(ref writer, item);
                }
                else writer.Encode(encodedValue);
            }
            writer.EndSequence(sequence);
            Debug.Assert(writer.Length == totalLength);
            if (collectProof && (depth == 0 || writer.Length >= Keccak.Size))
                proof.Record(buffer[..writer.Length]);
            NodeReference reference = precomputed ? _leaves[position] : NodeReference.FromRlp(buffer[..writer.Length]);
            Debug.Assert(!precomputed || reference == NodeReference.FromRlp(buffer[..writer.Length]));

            if (rented is not null) SafeArrayPool<byte>.Shared.Return(rented);

            return reference;
        }

        // Most transaction and receipt leaves fit, sparing them a pool round trip.
        private const int StackLeafLength = 1024;

        private int GetLength(int position)
        {
            if (_valueLengths.IsEmpty) return encoder.GetLength(_items[GetIndex(position, _items.Length)]);
            ref int length = ref _valueLengths[position - valueLengthsStart];
            if (length < 0) length = encoder.GetLength(_items[GetIndex(position, _items.Length)]);
            return length;
        }
    }

    private static Hash256 ToRootHash(in NodeReference root) =>
        root.Length == Keccak.Size ? new Hash256(root.Value) : Keccak.Compute(root.Value.Bytes[..root.Length]);

    private static Hash256 BuildRoot(ReadOnlySpan<NodeReference> leaves, bool hasPrecomputedBranches, int proofTarget, ref ProofState proof)
    {
        if (leaves.Length == 1)
            return ToRootHash(leaves[0]);
        int proofPosition = proofTarget - 1;
        NodeReference root = proofTarget == 0
            ? (hasPrecomputedBranches
                ? Build<OnFlag, OffFlag>(leaves, 0, leaves.Length, 0, -1, ref proof)
                : Build<OffFlag, OffFlag>(leaves, 0, leaves.Length, 0, -1, ref proof))
            : (hasPrecomputedBranches
                ? Build<OnFlag, OnFlag>(leaves, 0, leaves.Length, 0, proofPosition, ref proof)
                : Build<OffFlag, OnFlag>(leaves, 0, leaves.Length, 0, proofPosition, ref proof));
        return ToRootHash(root);
    }

    [SkipLocalsInit]
    private static NodeReference Build<THasBranches, TProof>(
        ReadOnlySpan<NodeReference> leaves, int start, int end, int depth, int proofPosition, ref ProofState proof)
        where THasBranches : struct, IFlag
        where TProof : struct, IFlag
    {
        Debug.Assert(end - start > 1);
        int zeroPosition = Math.Min(leaves.Length - 1, 127);
        Key first = GetKeyFromZeroPosition(start, zeroPosition);
        Key last = GetKeyFromZeroPosition(end - 1, zeroPosition);
        int commonDepth = CommonPrefix(first, last);

        Unsafe.SkipInit(out BranchNodeBuffer buffer);
        Span<byte> encoded = MemoryMarshal.AsBytes((Span<Vector256<byte>>)buffer);
        if (commonDepth != depth)
        {
            int pathLength = EncodePath(first, depth, commonDepth - depth, isLeaf: false, encoded[MaxBranchLength..]);
            ReadOnlySpan<byte> path = encoded.Slice(MaxBranchLength, pathLength);
            NodeReference child = Build<THasBranches, TProof>(leaves, start, end, commonDepth, proofPosition, ref proof);
            int contentLength = Rlp.LengthOf(path) + child.EncodedLength;
            int position = Rlp.StartSequence(encoded, 0, contentLength);
            position = Rlp.Encode(encoded, position, path);
            position += child.WriteTo(encoded[position..]);
            if (TProof.IsActive && (uint)(proofPosition - start) < (uint)(end - start) && (depth == 0 || position >= Keccak.Size))
                proof.Record(encoded[..position]);
            return NodeReference.FromRlp(encoded[..position]);
        }

        // A completed terminal branch replaces its first leaf; extension paths above it still apply.
        if (THasBranches.IsActive && end - start == BranchChildCount && leaves[start].Length == PrecomputedBranchLength)
        {
            Debug.Assert(!TProof.IsActive || (uint)(proofPosition - start) >= BranchChildCount);
            return new NodeReference(leaves[start].Value, Keccak.Size);
        }

        int offset = BranchPrefixLength;
        if (first.Length == depth + 1 && last.Length == first.Length)
        {
            // Within a fixed-length RLP prefix, indexed keys have consecutive final nibbles.
            int firstNibble = first.Nibble(depth);
            Debug.Assert(end - start == last.Nibble(depth) - firstNibble + 1);
            encoded.Slice(offset, firstNibble).Fill(Rlp.EmptyByteArrayByte);
            offset += firstNibble;
            foreach (NodeReference child in leaves.Slice(start, end - start))
                offset += child.WriteTo(encoded[offset..]);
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
                    ? leaves[cursor]
                    : Build<THasBranches, TProof>(leaves, cursor, next, depth + 1, proofPosition, ref proof);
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
        if (TProof.IsActive && (uint)(proofPosition - start) < (uint)(end - start) && (depth == 0 || totalBranchLength >= Keccak.Size))
            proof.Record(encoded[..totalBranchLength]);
        return NodeReference.FromRlp(encoded[..totalBranchLength]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIndex(int position, int count) =>
        GetIndexFromZeroPosition(position, Math.Min(count - 1, 127));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetIndexFromZeroPosition(int position, int zeroPosition) =>
        position < zeroPosition ? position + 1 : position == zeroPosition ? 0 : position;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetPosition(int index, int count)
    {
        int zeroPosition = Math.Min(count - 1, 127);
        return index == 0 ? zeroPosition : index <= zeroPosition ? index - 1 : index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Key GetKey(int position, int count) =>
        GetKeyFromZeroPosition(position, Math.Min(count - 1, 127));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Key GetKeyFromZeroPosition(int position, int zeroPosition)
    {
        uint index = (uint)GetIndexFromZeroPosition(position, zeroPosition);
        return index < 128 ? new(((index == 0 ? 128UL : index) << 56) | 2) : GetMultiByteKey(index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Key GetMultiByteKey(uint index)
    {
        int byteCount = (int)((uint)(39 - BitOperations.LeadingZeroCount(index)) >> 3);
        return new(((ulong)(128 + byteCount) << 56) | ((ulong)index << (56 - byteCount * 8)) | (uint)((byteCount + 1) * 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetLeafDepth(Key key, int position, int count)
    {
        int zeroPosition = Math.Min(count - 1, 127);
        int depth = position == 0 ? 0 : CommonPrefix(key, GetKeyFromZeroPosition(position - 1, zeroPosition));
        if (position + 1 < count)
            depth = Math.Max(depth, CommonPrefix(key, GetKeyFromZeroPosition(position + 1, zeroPosition)));
        return depth + 1;
    }

    private static void HashMultiBlockLeaves(byte[] buffer, int paddedLength, Span<byte> hashes,
        ReadOnlySpan<int> positions, ReadOnlySpan<int> lengths, Span<NodeReference> references)
    {
        int batchSize = KeccakHash.MaxBatchWidth;
        if (positions.Length < MinHashBatchSize)
        {
            for (int i = 0; i < positions.Length; i++)
                references[positions[i]] = NodeReference.FromRlp(buffer.AsSpan(i * paddedLength, lengths[i]));
            return;
        }
        buffer.AsSpan(positions.Length * paddedLength, (batchSize - positions.Length) * paddedLength).Clear();
        KeccakHash.ComputePaddedBatch(ref buffer[0], paddedLength, batchSize, ref hashes[0]);
        ReadOnlySpan<ValueHash256> values = MemoryMarshal.Cast<byte, ValueHash256>(hashes);
        for (int i = 0; i < positions.Length; i++)
        {
            ValueHash256 hash = values[i];
            references[positions[i]] = new NodeReference(hash, Keccak.Size);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void HashLeafBatch(ref LeafBatchBuffer buffer, Span<NodeReference> references, int count)
    {
        const int blocksLength = MaxHashBatchSize * KeccakRate;
        const int hashesLength = MaxHashBatchSize * Keccak.Size;
        Span<byte> storage = MemoryMarshal.AsBytes((Span<Vector256<byte>>)buffer);
        ReadOnlySpan<ValueHash256> hashes = MemoryMarshal.Cast<byte, ValueHash256>(storage.Slice(blocksLength, hashesLength))[..count];
        ReadOnlySpan<int> positions = MemoryMarshal.Cast<byte, int>(storage.Slice(blocksLength + hashesLength, MaxHashBatchSize * sizeof(int)))[..count];
        KeccakHash.ComputePaddedBatch(ref storage[0], KeccakRate, KeccakHash.MaxBatchWidth, ref storage[blocksLength]);
        for (int i = 0; i < hashes.Length; i++)
            references[positions[i]] = new NodeReference(hashes[i], Keccak.Size);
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

    private static void HashTerminalBranches(Span<byte> blocks, Span<byte> hashes, ReadOnlySpan<int> positions,
        Span<NodeReference> references, int inputLength)
    {
        if (Avx512F.IsSupported)
            KeccakHash.ComputeHash532Bytes8Avx512(ref MemoryMarshal.GetReference(blocks), ref MemoryMarshal.GetReference(hashes));
        else
            KeccakHash.ComputePaddedBatch(ref MemoryMarshal.GetReference(blocks), inputLength, KeccakHash.MaxBatchWidth, ref MemoryMarshal.GetReference(hashes));
        for (int j = 0; j < positions.Length; j++)
        {
            ValueHash256 hash = default;
            hashes.Slice(j * Keccak.Size, Keccak.Size).CopyTo(hash.BytesAsSpan);
            references[positions[j]] = new NodeReference(hash, PrecomputedBranchLength);
        }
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
