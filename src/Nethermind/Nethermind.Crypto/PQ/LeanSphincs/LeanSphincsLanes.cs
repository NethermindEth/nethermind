// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT
// Vendored from NethermindEth/nethermind-pq; see PQ/README.md.

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// Helpers for eight Keccak states kept lane by lane (element 8 * lane + k is lane "lane" of state k).
/// </summary>
/// <remarks>
/// Every tweakable hash of leanSPHINCS starts with PK.seed (lanes 0 and 1) and the 32-byte address (lanes 2 to 5).
/// The address is eight big-endian 32-bit words, so each little-endian lane holds two byte-swapped words:
/// lane 2 = layer, tree word 0; lane 3 = tree words 1 and 2; lane 4 = type, u1; lane 5 = u2, u3. A hash value
/// (16 bytes) is two lanes, read little-endian. The input ends at a lane boundary in every call of the scheme, so
/// the padding is the byte 0x01 at the start of a lane and 0x80 at the top of lane 16 (byte 135).
/// </remarks>
internal static class LeanSphincsLanes
{
    /// <summary>The last padding byte, 0x80 at byte 135 of the block, in lane 16.</summary>
    internal const ulong Pad = 0x80UL << 56;

    /// <summary>The rate of Keccak-256 in lanes.</summary>
    internal const int RateLanes = 17;

    /// <summary>Two big-endian 32-bit address words as one little-endian lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Words(uint first, uint second) =>
        BinaryPrimitives.ReverseEndianness(first) | ((ulong)BinaryPrimitives.ReverseEndianness(second) << 32);

    /// <summary>Lane 3 of an address: the low 64 bits of the 96-bit tree index, as two big-endian words.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong TreeLane(ulong tree) => Words((uint)(tree >> 32), (uint)tree);

    /// <summary>Sets one lane of all eight states.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Broadcast(ref ulong s, int lane, ulong value)
    {
        ref ulong p = ref Unsafe.Add(ref s, 8 * lane);
        if (Vector512.IsHardwareAccelerated) Vector512.Create(value).StoreUnsafe(ref p);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> v = Vector256.Create(value);
            v.StoreUnsafe(ref p);
            v.StoreUnsafe(ref p, 4);
        }
        else
        {
            for (int k = 0; k < 8; k++) Unsafe.Add(ref p, k) = value;
        }
    }

    /// <summary>XORs a value into one lane of all eight states.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void XorBroadcast(ref ulong s, int lane, ulong value)
    {
        ref ulong p = ref Unsafe.Add(ref s, 8 * lane);
        for (int k = 0; k < 8; k++) Unsafe.Add(ref p, k) ^= value;
    }

    /// <summary>Copies eight elements: lane <paramref name="srcLane"/> of <paramref name="src"/> to lane <paramref name="dstLane"/> of <paramref name="dst"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CopyLane(ref ulong dst, int dstLane, ref ulong src, int srcLane)
    {
        ref ulong d = ref Unsafe.Add(ref dst, 8 * dstLane);
        ref ulong r = ref Unsafe.Add(ref src, 8 * srcLane);
        if (Vector512.IsHardwareAccelerated) Vector512.LoadUnsafe(ref r).StoreUnsafe(ref d);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256.LoadUnsafe(ref r).StoreUnsafe(ref d);
            Vector256.LoadUnsafe(ref r, 4).StoreUnsafe(ref d, 4);
        }
        else
        {
            for (int k = 0; k < 8; k++) Unsafe.Add(ref d, k) = Unsafe.Add(ref r, k);
        }
    }

    /// <summary>XORs eight elements of <paramref name="src"/> into lane <paramref name="dstLane"/> of the states.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void XorLane(ref ulong dst, int dstLane, ref ulong src, int srcLane)
    {
        ref ulong d = ref Unsafe.Add(ref dst, 8 * dstLane);
        ref ulong r = ref Unsafe.Add(ref src, 8 * srcLane);
        if (Vector512.IsHardwareAccelerated) (Vector512.LoadUnsafe(ref d) ^ Vector512.LoadUnsafe(ref r)).StoreUnsafe(ref d);
        else if (Vector256.IsHardwareAccelerated)
        {
            (Vector256.LoadUnsafe(ref d) ^ Vector256.LoadUnsafe(ref r)).StoreUnsafe(ref d);
            (Vector256.LoadUnsafe(ref d, 4) ^ Vector256.LoadUnsafe(ref r, 4)).StoreUnsafe(ref d, 4);
        }
        else
        {
            for (int k = 0; k < 8; k++) Unsafe.Add(ref d, k) ^= Unsafe.Add(ref r, k);
        }
    }

    /// <summary>Lanes 0 to 3 of all states: PK.seed and the first half of the address.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Head(ref ulong s, ulong pk0, ulong pk1, ulong lane2, ulong lane3)
    {
        Broadcast(ref s, 0, pk0);
        Broadcast(ref s, 1, pk1);
        Broadcast(ref s, 2, lane2);
        Broadcast(ref s, 3, lane3);
    }

    /// <summary>Lanes <paramref name="first"/> to 24 of all states: zero, with the final padding bit in lane 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Tail(ref ulong s, int first)
    {
        for (int lane = first; lane < 16; lane++) Broadcast(ref s, lane, 0);
        Broadcast(ref s, 16, Pad);
        for (int lane = 17; lane < 25; lane++) Broadcast(ref s, lane, 0);
    }

    /// <summary>
    /// Which of the eight states hold a valid WOTS+C encoding: the 64 two-bit digits of the first 16 output bytes
    /// (lanes 0 and 1) sum to <paramref name="target"/>. Bit k of the result is set for a valid state k.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ValidEncodings(ref ulong s, ulong target)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<ulong> sum = DigitSums(Vector512.LoadUnsafe(ref s), Vector512.LoadUnsafe(ref s, 8));
            return (uint)Vector512.Equals(sum, Vector512.Create(target)).ExtractMostSignificantBits();
        }
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> low = DigitSums(Vector256.LoadUnsafe(ref s), Vector256.LoadUnsafe(ref s, 8));
            Vector256<ulong> high = DigitSums(Vector256.LoadUnsafe(ref s, 4), Vector256.LoadUnsafe(ref s, 12));
            Vector256<ulong> t = Vector256.Create(target);
            return Vector256.Equals(low, t).ExtractMostSignificantBits() | (Vector256.Equals(high, t).ExtractMostSignificantBits() << 4);
        }
        return ValidEncodingsScalar(ref s, target);
    }

    /// <summary>The same as <see cref="ValidEncodings"/> without vectors.</summary>
    internal static uint ValidEncodingsScalar(ref ulong s, ulong target)
    {
        uint mask = 0;
        for (int k = 0; k < 8; k++)
        {
            ulong x0 = Unsafe.Add(ref s, k), x1 = Unsafe.Add(ref s, 8 + k);
            const ulong high = 0xAAAAAAAAAAAAAAAAUL, low = 0x5555555555555555UL;
            int sum = 2 * (BitOperations.PopCount(x0 & high) + BitOperations.PopCount(x1 & high)) +
                      BitOperations.PopCount(x0 & low) + BitOperations.PopCount(x1 & low);
            if ((ulong)sum == target) mask |= 1u << k;
        }
        return mask;
    }

    // The sum of the 2-bit digits of x0 and x1 per 64-bit element: digits to nibbles to bytes, both words added
    // (at most 24 per byte), then the bytes of each element added (at most 192, so no byte overflows).
    private static Vector512<ulong> DigitSums(Vector512<ulong> x0, Vector512<ulong> x1)
    {
        Vector512<ulong> m2 = Vector512.Create(0x3333333333333333UL), m4 = Vector512.Create(0x0F0F0F0F0F0F0F0FUL);
        Vector512<ulong> n0 = (x0 & m2) + ((x0 >>> 2) & m2), n1 = (x1 & m2) + ((x1 >>> 2) & m2);
        Vector512<ulong> b = (n0 & m4) + ((n0 >>> 4) & m4) + (n1 & m4) + ((n1 >>> 4) & m4);
        b += b >>> 8;
        b += b >>> 16;
        b += b >>> 32;
        return b & Vector512.Create(0xFFUL);
    }

    private static Vector256<ulong> DigitSums(Vector256<ulong> x0, Vector256<ulong> x1)
    {
        Vector256<ulong> m2 = Vector256.Create(0x3333333333333333UL), m4 = Vector256.Create(0x0F0F0F0F0F0F0F0FUL);
        Vector256<ulong> n0 = (x0 & m2) + ((x0 >>> 2) & m2), n1 = (x1 & m2) + ((x1 >>> 2) & m2);
        Vector256<ulong> b = (n0 & m4) + ((n0 >>> 4) & m4) + (n1 & m4) + ((n1 >>> 4) & m4);
        b += b >>> 8;
        b += b >>> 16;
        b += b >>> 32;
        return b & Vector256.Create(0xFFUL);
    }

    /// <summary>Reads a 16-byte hash value as two little-endian lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Read(ReadOnlySpan<byte> bytes, out ulong lo, out ulong hi)
    {
        lo = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        hi = BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
    }

    /// <summary>Writes a 16-byte hash value from two little-endian lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write(Span<byte> bytes, ulong lo, ulong hi)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, lo);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[8..], hi);
    }

    /// <summary>Copies hash values held as lane pairs into bytes.</summary>
    internal static void WriteValues(Span<byte> bytes, ReadOnlySpan<ulong> values)
    {
        if (BitConverter.IsLittleEndian) MemoryMarshal.AsBytes(values).CopyTo(bytes);
        else for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes[(8 * i)..], values[i]);
    }

    /// <summary>Reads hash values from bytes into lane pairs.</summary>
    internal static void ReadValues(ReadOnlySpan<byte> bytes, Span<ulong> values)
    {
        if (BitConverter.IsLittleEndian) bytes[..(8 * values.Length)].CopyTo(MemoryMarshal.AsBytes(values));
        else for (int i = 0; i < values.Length; i++) values[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(8 * i)..]);
    }
}
