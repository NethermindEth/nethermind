// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Nethermind.Core.Crypto;

/// <summary>Keccak-256 of many messages in one buffer, sharing the multi-lane kernels where the CPU has them.</summary>
/// <remarks>Messages are grouped by the number of rate blocks their padding rounds them up to, so the lanes of one
/// kernel call run the same number of permutations.</remarks>
internal static class KeccakBatch
{
    private const int MaxLanes = 8;
    private const int MinimumBatchCount = 2;
    private const int MaxPaddedClass = KeccakHash.MaxBatchablePaddedLength / KeccakHash.RateBlockLength;
    private const int VectorByteLength = 32;

    [InlineArray(MaxLanes * KeccakHash.MaxBatchablePaddedLength / VectorByteLength)]
    private struct Staging
    {
        private Vector256<byte> _element0;
    }

    /// <param name="buffer">Holds every message.</param>
    /// <param name="messages">Where each message lies in <paramref name="buffer"/>.</param>
    /// <param name="hashes">Receives the hash of each message, in the order of <paramref name="messages"/>.</param>
    public static void Hash(ReadOnlySpan<byte> buffer, ReadOnlySpan<(int Start, int Length)> messages, Span<ValueHash256> hashes)
        => Hash(new Messages(buffer, messages, default), hashes);

    internal static void Hash(ReadOnlySpan<byte[]> messages, Span<ValueHash256> hashes)
        => Hash(new Messages(default, default, messages), hashes);

    private readonly ref struct Messages(ReadOnlySpan<byte> buffer, ReadOnlySpan<(int Start, int Length)> ranges, ReadOnlySpan<byte[]> arrays)
    {
        private readonly ReadOnlySpan<byte> _buffer = buffer;
        private readonly ReadOnlySpan<(int Start, int Length)> _ranges = ranges;
        private readonly ReadOnlySpan<byte[]> _arrays = arrays;

        public int Length => _arrays.IsEmpty ? _ranges.Length : _arrays.Length;
        public ReadOnlySpan<byte> this[int i] => _arrays.IsEmpty ? _buffer.Slice(_ranges[i].Start, _ranges[i].Length) : _arrays[i];
    }

    private static void Hash(Messages messages, Span<ValueHash256> hashes)
    {
        if (KeccakHash.MaxBatchWidth == 0 || messages.Length < MinimumBatchCount)
        {
            for (int i = 0; i < messages.Length; i++) HashOne(messages, i, hashes);
            return;
        }

        HashBatched(messages, hashes);
    }

    [SkipLocalsInit]
    private static void HashBatched(Messages messages, Span<ValueHash256> hashes)
    {
        int kernelWidth = KeccakHash.MaxBatchWidth;
        Span<int> byClass = stackalloc int[MaxPaddedClass * MaxLanes];
        Span<int> classCount = stackalloc int[MaxPaddedClass];
        classCount.Clear();
        Unsafe.SkipInit(out Staging staging);
        Span<byte> inputs = MemoryMarshal.AsBytes((Span<Vector256<byte>>)staging);
        Span<ValueHash256> laneHashes = stackalloc ValueHash256[MaxLanes];

        for (int i = 0; i < messages.Length; i++)
        {
            if (messages[i].Length >= KeccakHash.MaxBatchablePaddedLength)
            {
                HashOne(messages, i, hashes);
                continue;
            }

            int classIndex = messages[i].Length / KeccakHash.RateBlockLength;
            Span<int> group = byClass.Slice(classIndex * MaxLanes, MaxLanes);
            group[classCount[classIndex]++] = i;
            if (classCount[classIndex] == kernelWidth)
            {
                HashGroup(messages, group[..kernelWidth], classIndex + 1, inputs, laneHashes, hashes);
                classCount[classIndex] = 0;
            }
        }

        for (int classIndex = 0; classIndex < MaxPaddedClass; classIndex++)
        {
            HashGroup(messages, byClass.Slice(classIndex * MaxLanes, classCount[classIndex]), classIndex + 1, inputs, laneHashes, hashes);
        }
    }

    private static void HashOne(Messages messages, int index, Span<ValueHash256> hashes)
        => hashes[index] = ValueKeccak.Compute(messages[index]);

    private static void HashGroup(Messages messages, ReadOnlySpan<int> group,
        int paddedClass, Span<byte> staging, Span<ValueHash256> laneHashes, Span<ValueHash256> hashes)
    {
        if (group.Length < MinimumBatchCount)
        {
            foreach (int index in group) HashOne(messages, index, hashes);
            return;
        }

        // The narrowest kernel that covers the group, so a small one does not permute eight lanes.
        int lanes = KeccakHash.GetBatchWidth(group.Length);
        int paddedLength = paddedClass * KeccakHash.RateBlockLength;
        Span<byte> inputs = staging[..(lanes * paddedLength)];
        // ARM pairs are always full. Wider kernels can have unused lanes and favor a single bulk clear.
        if (!KeccakHash.ArmSha3BatchSupported) inputs.Clear();
        for (int lane = 0; lane < group.Length; lane++)
        {
            ReadOnlySpan<byte> message = messages[group[lane]];
            int length = message.Length;
            Span<byte> input = inputs.Slice(lane * paddedLength, paddedLength);
            message.CopyTo(input);
            if (KeccakHash.ArmSha3BatchSupported) input[length..].Clear();
            // Both padding bytes land on the same byte when the message fills all but one byte of its blocks, so they merge.
            input[length] = 0x01;
            input[^1] |= 0x80;
        }

        KeccakHash.ComputePaddedBatch(ref inputs[0], paddedLength, lanes, ref MemoryMarshal.GetReference(MemoryMarshal.AsBytes(laneHashes)));

        for (int lane = 0; lane < group.Length; lane++)
        {
            hashes[group[lane]] = laneHashes[lane];
        }
    }
}
