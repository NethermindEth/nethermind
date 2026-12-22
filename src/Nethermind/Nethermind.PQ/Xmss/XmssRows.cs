// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Nethermind.PQ.Xmss;

/// <summary>
/// Operations on "rows" of sixteen lanes. The sixteen-wide SHA-256 keeps word number i of its sixteen blocks and
/// states as the elements 16 * i to 16 * i + 15, so combining two 32-byte values word by word (the XOR with the
/// bitmasks of XMSS) is eight vector operations. 512-bit vectors when the machine has them, else 256-bit ones.
/// </summary>
internal static class XmssRows
{
    /// <summary>The number of lanes.</summary>
    internal const int Lanes = 16;

    /// <summary>Row <paramref name="row"/> of a buffer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ref uint At(ref uint buffer, int row) => ref Unsafe.Add(ref buffer, row * Lanes);

    /// <summary>Copies 128 elements (eight rows): a whole state or value.</summary>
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

    /// <summary>Copies one row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Copy16(ref uint destination, ref uint source)
    {
        if (Vector512.IsHardwareAccelerated) Vector512.LoadUnsafe(ref source).StoreUnsafe(ref destination);
        else
        {
            Vector256.LoadUnsafe(ref source).StoreUnsafe(ref destination);
            Vector256.LoadUnsafe(ref source, 8).StoreUnsafe(ref destination, 8);
        }
    }

    /// <summary>destination = a xor b over 128 elements.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Xor128(ref uint destination, ref uint a, ref uint b)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            for (nuint i = 0; i < 128; i += 16) (Vector512.LoadUnsafe(ref a, i) ^ Vector512.LoadUnsafe(ref b, i)).StoreUnsafe(ref destination, i);
        }
        else
        {
            for (nuint i = 0; i < 128; i += 8) (Vector256.LoadUnsafe(ref a, i) ^ Vector256.LoadUnsafe(ref b, i)).StoreUnsafe(ref destination, i);
        }
    }

    /// <summary>Sets a row to one value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Broadcast(ref uint row, uint value)
    {
        if (Vector512.IsHardwareAccelerated) Vector512.Create(value).StoreUnsafe(ref row);
        else
        {
            Vector256<uint> v = Vector256.Create(value);
            v.StoreUnsafe(ref row);
            v.StoreUnsafe(ref row, 8);
        }
    }

    /// <summary>Sets a row to the values first, first + 1, ..., first + 15, each at most <paramref name="last"/>.</summary>
    internal static void Counting(ref uint row, uint first, uint last)
    {
        for (uint lane = 0; lane < Lanes; lane++) Unsafe.Add(ref row, (int)lane) = Math.Min(first + lane, last);
    }

    /// <summary>Adds one to every lane of a row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Increment(ref uint row)
    {
        if (Vector512.IsHardwareAccelerated) (Vector512.LoadUnsafe(ref row) + Vector512<uint>.One).StoreUnsafe(ref row);
        else
        {
            (Vector256.LoadUnsafe(ref row) + Vector256<uint>.One).StoreUnsafe(ref row);
            (Vector256.LoadUnsafe(ref row, 8) + Vector256<uint>.One).StoreUnsafe(ref row, 8);
        }
    }

    /// <summary>Counts down the remaining steps of every lane and returns the lanes that reached zero as a bit mask.</summary>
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

    /// <summary>The number of the lowest set bit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Lowest(uint mask) => System.Numerics.BitOperations.TrailingZeroCount(mask);
}
