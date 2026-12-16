// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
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

internal static partial class IndexedTrieRoot
{
    private const int MaxHashBatchSize = 8;
    private const int MinHashBatchSize = 2;
    private const int KeccakRate = 136;
    private const int MaxProofDepth = 12;
    private const int VectorByteLength = 32;
    private const int LeafBatchBufferLength = MaxHashBatchSize * (KeccakRate + Keccak.Size + 2 * sizeof(int)) + MaxEncodedPathLength;
    private const int MultiBlockLeafBufferLength = LeafBatchSize * (3 * sizeof(int) + MaxEncodedPathLength) + MaxHashBatchSize * (Keccak.Size + 2 * sizeof(int));
    private const int BranchBatchBufferLength = MaxHashBatchSize * (KeccakHash.Hash532InputLength + Keccak.Size + sizeof(int));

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

    internal readonly ref partial struct Calculator<T, TEncoder>(ReadOnlySpan<T> items, TEncoder encoder,
        ReadOnlySpan<NodeReference> leaves = default, Span<int> valueLengths = default, int valueLengthsStart = 0,
        int proofTarget = 0)
    {
        private const int MinimumBranchBatch = 2;
        private const int FullBranchLength = KeccakHash.Hash532InputLength;
        // A 136-byte Keccak rate block leaves 11 bytes for the longest RLP/path prefix and one for padding.
        private const int MaxSingleBlockValueLength = 124;
        private const int MaxMultiBlockValueLength = 16 * KeccakRate - 12;
        private readonly ReadOnlySpan<T> _items = items;
        private readonly TEncoder _encoder = encoder;
        private readonly ReadOnlySpan<NodeReference> _leaves = leaves;
        private readonly Span<int> _valueLengths = valueLengths;
        private readonly int _valueLengthsStart = valueLengthsStart;
        // One-based target position so a default-constructed Calculator (0) disables proof collection.
        private readonly int _proofTarget = proofTarget;

        private ReadOnlySpan<NodeReference> Leaves => _leaves;
        private int ProofPosition => _proofTarget - 1;

        public Hash256 Calculate(bool canBeParallel = true, int minItemsForParallel = MinItemsForParallelRootHash) =>
            CalculateCore<OffFlag>(ref Unsafe.NullRef<ProofState>(), canBeParallel, minItemsForParallel);

        public byte[][] CalculateProof(int index, out Hash256 root, bool canBeParallel = true, int minItemsForParallel = MinItemsForParallelRootHash)
        {
            Debug.Assert((uint)index < (uint)_items.Length);
            ProofState proof = default;
            int target = GetPosition(index, _items.Length) + 1;
            root = new Calculator<T, TEncoder>(_items, _encoder, _leaves, _valueLengths, _valueLengthsStart, target)
                .CalculateCore<OnFlag>(ref proof, canBeParallel, minItemsForParallel);
            return proof.ToArray();
        }

        private Hash256 CalculateCore<TProof>(ref ProofState proof, bool canBeParallel, int minItemsForParallel)
            where TProof : struct, IFlag
        {
            if (_items.IsEmpty) return Keccak.EmptyTreeHash;
            if (KeccakHash.MaxBatchWidth != 0 && _leaves.IsEmpty && _items.Length is >= MaxHashBatchSize and <= MinItemsForParallelRootHash
                && _encoder.Batching is LeafBatching.Encoded or LeafBatching.MultiBlock)
            {
                Span<int> lengths = stackalloc int[_items.Length];
                lengths.Fill(-1);
                bool canBatch = TryGetMultiBlockLengths(lengths);
                Calculator<T, TEncoder> calculator = new(_items, _encoder, valueLengths: lengths, proofTarget: _proofTarget);
                return canBatch ? calculator.CalculateMultiBlockSequential<TProof>(ref proof) : calculator.CalculateRegular<TProof>(ref proof, canBeParallel, minItemsForParallel);
            }
            return CalculateRegular<TProof>(ref proof, canBeParallel, minItemsForParallel);
        }

        private Hash256 CalculateRegular<TProof>(ref ProofState proof, bool canBeParallel, int minItemsForParallel)
            where TProof : struct, IFlag
        {
            // One batch is the floor: below it there is no fan-out, and a lone leaf gets the wrong depth.
            if (!canBeParallel || RuntimeInformation.IsSingleProcessor || _items.Length <= Math.Max(LeafBatchSize, minItemsForParallel))
                return CalculateSequential<TProof>(ref proof);
            return CalculateParallel<TProof>(ref proof);
        }

        internal bool TryGetMultiBlockLengths(Span<int> lengths)
        {
            int count = _items.Length;
            for (int position = 0; position < count; position++)
            {
                int length = _encoder.GetLength(_items[GetIndex(position, count)]);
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
            if (_encoder.Batching == LeafBatching.SmallValues) return _items.Length >= 8;
            if (_items.Length is < LeafBatchSize or > MinItemsForParallelRootHash)
                return false;
            foreach (T item in _items)
                if (_encoder.GetEncodedValue(item).Length is < Keccak.Size or > MaxSingleBlockValueLength)
                    return false;
            return true;
        }

        private Hash256 CalculateEncodedSequential<TProof>(ref ProofState proof)
            where TProof : struct, IFlag
        {
            using ArrayPoolList<NodeReference> references = new(_items.Length, _items.Length);
            CalculateEncodedLeafBatch(0, _items.Length, references.AsSpan());
            return new Calculator<T, TEncoder>(_items, _encoder, references.AsSpan(),
                _valueLengths, _valueLengthsStart, _proofTarget).CalculateSequential<TProof>(ref proof);
        }

        private Hash256 CalculateMultiBlockSequential<TProof>(ref ProofState proof)
            where TProof : struct, IFlag
        {
            _encoder.PreparePositions(_items, 0, _items.Length);
            using ArrayPoolListRef<NodeReference> references = new(_items.Length, _items.Length);
            for (int start = 0; start < _items.Length; start += LeafBatchSize)
                CalculateMultiBlockLeafBatch(start, Math.Min(start + LeafBatchSize, _items.Length), references.AsSpan());
            return new Calculator<T, TEncoder>(_items, _encoder, references.AsSpan(),
                _valueLengths, _valueLengthsStart, _proofTarget).CalculateSequential<TProof>(ref proof);
        }

        private Hash256 CalculateParallel<TProof>(ref ProofState proof)
            where TProof : struct, IFlag
        {
            Debug.Assert(_items.Length > 1);
            using ArrayPoolList<T> inputs = new(_items);
            // Workers populate the cache only within their disjoint leaf ranges.
            using ArrayPoolList<int>? valueLengths = _valueLengths.IsEmpty ? null : new(_valueLengths);
            using ArrayPoolList<NodeReference> references = new(_items.Length, _items.Length);
            TEncoder leafEncoder = _encoder;
            ParallelUnbalancedWork.For(0, (_items.Length - 1) / LeafBatchSize + 1, RuntimeInformation.ParallelOptionsLogicalCores,
                batch => CalculateLeafBatch(inputs.AsSpan(), leafEncoder, batch, references.AsSpan(),
                    valueLengths is null ? default : valueLengths.AsSpan()));
            return CalculateBranches<TProof>(references.AsSpan(), valueLengths is null ? default : valueLengths.AsSpan(), ref proof);
        }

        [SkipLocalsInit]
        internal static void CalculateLeafBatch(ReadOnlySpan<T> inputs, TEncoder leafEncoder, int batch,
            Span<NodeReference> references, Span<int> valueLengths = default)
        {
            int count = inputs.Length;
            int start = batch * LeafBatchSize;
            int end = start + Math.Min(LeafBatchSize, count - start);
            leafEncoder.PreparePositions(inputs, start, end);
            Span<int> batchLengths = stackalloc int[leafEncoder.Batching == LeafBatching.MultiBlock && valueLengths.IsEmpty ? LeafBatchSize : 0];
            batchLengths.Fill(-1);
            Calculator<T, TEncoder> calculator = new(inputs, leafEncoder,
                valueLengths: valueLengths.IsEmpty ? batchLengths : valueLengths,
                valueLengthsStart: valueLengths.IsEmpty ? start : 0);
            if (KeccakHash.MaxBatchWidth != 0 && leafEncoder.Batching == LeafBatching.MultiBlock
                && calculator.GetLength(start) is > MaxSingleBlockValueLength and <= MaxMultiBlockValueLength)
            {
                calculator.CalculateMultiBlockLeafBatch(start, end, references);
                return;
            }
            if (KeccakHash.MaxBatchWidth != 0 && leafEncoder.Batching == LeafBatching.Encoded)
            {
                for (int position = start; position < end; position++)
                {
                    if (leafEncoder.GetEncodedValue(inputs[GetIndex(position, count)]).Length is <= MaxSingleBlockValueLength or > MaxMultiBlockValueLength) continue;
                    calculator.CalculateMultiBlockLeafBatch(start, end, references);
                    return;
                }
                calculator.CalculateEncodedLeafBatch(start, end, references);
                return;
            }
            for (int position = start; position < end; position++)
            {
                Key key = GetKey(position, count);
                references[position] = calculator.Leaf(key, GetLeafDepth(key, position, count), position);
            }
        }

        internal Hash256 CalculateBranches(Span<NodeReference> references) =>
            CalculateBranches<OffFlag>(references, default, ref Unsafe.NullRef<ProofState>());

        private Hash256 CalculateBranches<TProof>(Span<NodeReference> references, Span<int> valueLengths, ref ProofState proof)
            where TProof : struct, IFlag
        {
            // Indices 0-15 never form a batchable branch, so this is the smallest root holding a batch.
            // Avoid scanning tiny-value tries when the first full branch is already ineligible.
            bool batchBranches = KeccakHash.MaxBatchWidth != 0 && _items.Length >= (MinimumBranchBatch + 1) * BranchChildCount
                && references[BranchChildCount - 1].Length == Keccak.Size;
            if (batchBranches) BatchTerminalBranches(references);
            return new Calculator<T, TEncoder>(_items, _encoder, references,
                valueLengths, 0, _proofTarget).CalculateSequential<TProof>(ref proof, batchBranches);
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
            int minValueLength = _encoder.Batching == LeafBatching.Encoded ? Keccak.Size : MaxSingleBlockValueLength + 1;
            int maxPaddedLength = 0;
            int itemCount = _items.Length;
            for (int position = start; position < end; position++)
            {
                int slot = position - start;
                Key key = GetKey(position, itemCount);
                int leafDepth = GetLeafDepth(key, position, itemCount);
                T item = _items[GetIndex(position, itemCount)];
                ReadOnlySpan<byte> value = _encoder.GetEncodedValue(item);
                int valueLength = value.IsEmpty ? GetLength(position) : value.Length;
                paddedLengths[slot] = 0;
                if (valueLength < minValueLength || valueLength > MaxMultiBlockValueLength)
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
                    ReadOnlySpan<byte> value = _encoder.GetEncodedValue(item);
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
                        _encoder.Encode(ref writer, item);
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
            Span<byte> path = storage.Slice(blocksLength + hashesLength + 2 * indicesLength, MaxEncodedPathLength);
            int pending = 0;
            int itemCount = _items.Length;
            for (int position = start; position < end; position++)
            {
                Key key = GetKey(position, itemCount);
                int leafDepth = GetLeafDepth(key, position, itemCount);
                T item = _items[GetIndex(position, itemCount)];
                ReadOnlySpan<byte> value = _encoder.GetEncodedValue(item);
                int valueLength = value.IsEmpty ? GetLength(position) : value.Length;
                if (valueLength < (_encoder.Batching == LeafBatching.SmallValues ? 2 : Keccak.Size) || valueLength > MaxSingleBlockValueLength)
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
                    _encoder.Encode(ref writer, item);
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

        private Hash256 CalculateSequential<TProof>(ref ProofState proof, bool hasPrecomputedBranches = false)
            where TProof : struct, IFlag
        {
            if (_leaves.IsEmpty)
            {
                _encoder.PreparePositions(_items, 0, _items.Length);
                if (_items.Length == 1)
                {
                    Key key = GetKey(0, 1);
                    NodeReference single = typeof(TProof) == typeof(OnFlag)
                        ? ProofLeaf(key, 0, 0, precomputed: false, ref proof)
                        : Leaf(key, 0, 0);
                    return ToRootHash(single);
                }
                if (KeccakHash.MaxBatchWidth != 0 && CanBatchLeavesSequentially())
                    return CalculateEncodedSequential<TProof>(ref proof);
                return ToRootHash(Build<OffFlag, TProof>(0, _items.Length, 0, ref proof));
            }

            if (typeof(TProof) == typeof(OnFlag))
            {
                int proofPosition = _proofTarget - 1;
                Key key = GetKey(proofPosition, _items.Length);
                int depth = _items.Length == 1 ? 0 : GetLeafDepth(key, proofPosition, _items.Length);
                _ = ProofLeaf(key, depth, proofPosition, precomputed: true, ref proof);
            }
            if (_items.Length == 1)
                return ToRootHash(_leaves[0]);
            NodeReference root = hasPrecomputedBranches
                ? Build<PrecomputedBranches, TProof>(0, _items.Length, 0, ref proof)
                : Build<OnFlag, TProof>(0, _items.Length, 0, ref proof);
            return ToRootHash(root);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private NodeReference ProofLeaf(Key key, int depth, int position, bool precomputed, ref ProofState proof) =>
            EncodeLeaf(key, depth, position, precomputed, collectProof: true, ref proof);

        private int GetLength(int position)
        {
            if (_valueLengths.IsEmpty) return _encoder.GetLength(_items[GetIndex(position, _items.Length)]);
            ref int length = ref _valueLengths[position - _valueLengthsStart];
            if (length < 0) length = _encoder.GetLength(_items[GetIndex(position, _items.Length)]);
            return length;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Key GetKeyFromZeroPosition(int position, int zeroPosition) => GetKeyCore(position, zeroPosition);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetPosition(int index, int count)
    {
        int zeroPosition = Math.Min(count - 1, 127);
        return index == 0 ? zeroPosition : index <= zeroPosition ? index - 1 : index;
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
}
