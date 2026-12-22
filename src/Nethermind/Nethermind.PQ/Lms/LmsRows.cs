// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Nethermind.PQ.Lms;

/// <summary>
/// Operations on "rows" of sixteen lanes: the buffers of the sixteen-wide SHA-256 hold word number i of the sixteen
/// blocks as the sixteen elements 16 * i to 16 * i + 15, so the shifts that move 32-byte values to the byte offsets of
/// the LMS messages are one vector operation per word. 512-bit vectors when the machine has them, else two of 256 bits
/// (which the runtime emulates, correctly and slowly, without AVX2).
/// </summary>
internal static class LmsRows
{
    /// <summary>The number of lanes.</summary>
    internal const int Lanes = 16;

    /// <summary>Row <paramref name="row"/> of a buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref uint At(ref uint buffer, int row) => ref Unsafe.Add(ref buffer, row * Lanes);

    /// <summary>Copies 128 elements (eight rows): a whole state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Copy128(ref uint destination, ref uint source)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            for (nuint i = 0; i < 128; i += 16) Vector512.LoadUnsafe(ref source, i).StoreUnsafe(ref destination, i);
        }
        else
        {
            for (nuint i = 0; i < 128; i += 8) Vector256.LoadUnsafe(ref source, i).StoreUnsafe(ref destination, i);
        }
    }

    /// <summary>destination row = (high row shifted left by <paramref name="shift"/>) or (low row shifted right by 32 - shift).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Funnel(ref uint destination, ref uint high, ref uint low, int shift)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<uint> h = Vector512.LoadUnsafe(ref high), l = Vector512.LoadUnsafe(ref low);
            (Vector512.ShiftLeft(h, shift) | Vector512.ShiftRightLogical(l, 32 - shift)).StoreUnsafe(ref destination);
        }
        else
        {
            for (nuint i = 0; i < 16; i += 8)
            {
                Vector256<uint> h = Vector256.LoadUnsafe(ref high, i), l = Vector256.LoadUnsafe(ref low, i);
                (Vector256.ShiftLeft(h, shift) | Vector256.ShiftRightLogical(l, 32 - shift)).StoreUnsafe(ref destination, i);
            }
        }
    }

    /// <summary>Sets a row to one value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Broadcast(ref uint destination, uint value)
    {
        if (Vector512.IsHardwareAccelerated) Vector512.Create(value).StoreUnsafe(ref destination);
        else
        {
            Vector256<uint> v = Vector256.Create(value);
            v.StoreUnsafe(ref destination);
            v.StoreUnsafe(ref destination, 8);
        }
    }

    /// <summary>
    /// The next block of a chain from the state that the last step produced: the eight (or six) output words move
    /// to bytes 23 and on of the block, which is one byte into word 5 (the block is I, q, i, j, then the value, then
    /// the padding bit). Also advances the step byte j of every lane.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void NextBlocks(ref uint blocks, ref uint states, ref uint chainIndex, ref uint step, int words)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<uint> j = (Vector512.LoadUnsafe(ref step) + Vector512<uint>.One) & Vector512.Create(0xFFu);
            j.StoreUnsafe(ref step);
            Vector512<uint> previous = Vector512.LoadUnsafe(ref states);
            (Vector512.LoadUnsafe(ref chainIndex) | Vector512.ShiftLeft(j, 8) | Vector512.ShiftRightLogical(previous, 24)).StoreUnsafe(ref At(ref blocks, 5));
            for (int t = 1; t < words; t++)
            {
                Vector512<uint> current = Vector512.LoadUnsafe(ref At(ref states, t));
                (Vector512.ShiftLeft(previous, 8) | Vector512.ShiftRightLogical(current, 24)).StoreUnsafe(ref At(ref blocks, 5 + t));
                previous = current;
            }
            (Vector512.ShiftLeft(previous, 8) | Vector512.Create(0x80u)).StoreUnsafe(ref At(ref blocks, 5 + words));
        }
        else
        {
            for (nuint half = 0; half < 16; half += 8)
            {
                Vector256<uint> j = (Vector256.LoadUnsafe(ref step, half) + Vector256<uint>.One) & Vector256.Create(0xFFu);
                j.StoreUnsafe(ref step, half);
                Vector256<uint> previous = Vector256.LoadUnsafe(ref states, half);
                (Vector256.LoadUnsafe(ref chainIndex, half) | Vector256.ShiftLeft(j, 8) | Vector256.ShiftRightLogical(previous, 24)).StoreUnsafe(ref At(ref blocks, 5), half);
                for (int t = 1; t < words; t++)
                {
                    Vector256<uint> current = Vector256.LoadUnsafe(ref At(ref states, t), half);
                    (Vector256.ShiftLeft(previous, 8) | Vector256.ShiftRightLogical(current, 24)).StoreUnsafe(ref At(ref blocks, 5 + t), half);
                    previous = current;
                }
                (Vector256.ShiftLeft(previous, 8) | Vector256.Create(0x80u)).StoreUnsafe(ref At(ref blocks, 5 + words), half);
            }
        }
    }

    /// <summary>
    /// Counts down the remaining steps of every lane and returns the lanes that reached zero as a bit mask.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint CountDown(ref int remaining)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<int> v = Vector512.LoadUnsafe(ref remaining) - Vector512<int>.One;
            v.StoreUnsafe(ref remaining);
            return (uint)Vector512.ExtractMostSignificantBits(Vector512.Equals(v, Vector512<int>.Zero));
        }
        uint mask = 0;
        for (nuint half = 0; half < 16; half += 8)
        {
            Vector256<int> v = Vector256.LoadUnsafe(ref remaining, half) - Vector256<int>.One;
            v.StoreUnsafe(ref remaining, half);
            mask |= (uint)Vector256.ExtractMostSignificantBits(Vector256.Equals(v, Vector256<int>.Zero)) << (int)half;
        }
        return mask;
    }

    /// <summary>Sorts the indices of <paramref name="keys"/> (values 0 to 256) by key, largest first, into <paramref name="order"/>.</summary>
    internal static void OrderDescending(ReadOnlySpan<int> keys, Span<int> order)
    {
        Span<int> start = stackalloc int[258];
        start.Clear();
        foreach (int key in keys) start[256 - key + 1]++;
        for (int i = 1; i < start.Length; i++) start[i] += start[i - 1];
        for (int i = 0; i < keys.Length; i++) order[start[256 - keys[i]]++] = i;
    }

    /// <summary>The big-endian reading of four bytes; the caller has checked the length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ReadBe(ref byte source, int offset)
    {
        uint value = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, offset));
        return BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value;
    }

    /// <summary>Writes words as big-endian bytes; the caller has checked the length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteBe(ref byte target, int offset, uint value) =>
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref target, offset), BitConverter.IsLittleEndian ? BinaryPrimitives.ReverseEndianness(value) : value);

    /// <summary>The number of the lowest set bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Lowest(uint mask) => BitOperations.TrailingZeroCount(mask);
}
