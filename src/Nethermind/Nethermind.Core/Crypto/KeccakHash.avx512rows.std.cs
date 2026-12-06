// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Nethermind.Core.Crypto;

// Keccak-f[1600] with the 25 lanes in five 512-bit registers, five lanes per register; lanes 5-7 of every
// register are ignored, since no instruction moves them into lanes 0-4.
//
// A[x, y] is state lane x + 5y. Each round starts from a layout in which register r, lane x holds A[x, y] for the
// y with y + d * x = k * r (mod 5). Every register then holds one lane of each column x, so theta is lane-wise:
// C is the XOR of the five registers and D two lane rotations of C. Rho is one vprolvq per register. Pi moves
// A[x, y] to A[y, 2x + 3y]; what chi needs next depends on where pi leaves the lanes, giving three round kinds:
//  - B (d = 0, the rows of the state in memory order): after pi each register holds one column, so chi combines
//    registers lane-wise; a three-level vpermt2q network then builds the layout of the next round.
//  - A: after an in-register vpermq to lane = y', the x + 1 and x + 2 neighbours of every lane sit at the same
//    lane of one other register, so chi is one vpternlogq per register; a second vpermq returns to lane = x.
//  - C: after pi each register holds one row, and chi rotates each row by one and two lanes.
// The (d, k) pairs repeat every five rounds as B A A A C and end back at rows. The constants below were derived
// by tracking every lane through these layouts; the permutation is checked against the scalar one in tests.
// Iota is deferred into the next round's theta: A[0, 0] sits at register 0, lane 0 in every layout, so its
// round constant is XORed into lane 0 of C and of the D applied to register 0, and after the last round directly.
//
// Against KeccakF1600Avx512VL (one lane per xmm register, port-bound) this is latency-bound on the 3-cycle
// lane permutes; measured 11% faster per permutation on a Xeon 8581C and 3% on an EPYC 9B45.
public sealed partial class KeccakHash
{
    /// <summary>Whether the permutation uses <see cref="KeccakF1600Avx512Rows"/>: on 512-bit hardware the runtime
    /// does not report as throttling, except AMD before family 1Ah (Zen 5), where 512-bit lane permutes are split
    /// in two and the row layout was not measured.</summary>
    internal static readonly bool UsesAvx512Rows =
        Vector512.IsHardwareAccelerated && Avx512F.IsSupported && AmdCpuFamily() is 0 or >= AmdZen5Family;

    /// <summary>Keccak-f[1600] permutation with five lanes per 512-bit register.</summary>
    /// <param name="state">Lane 0 of a 25-lane state; all 25 lanes are read and written.</param>
    [SkipLocalsInit]
    internal static unsafe void KeccakF1600Avx512Rows(ref ulong state)
    {
        Debug.Assert(UsesAvx512Rows);

        Vector512<ulong> row = Lanes(~0UL, ~0UL, ~0UL, ~0UL, ~0UL);
        // Pinning keeps the pointer valid when the state lives on the heap. The full loads of rows 0-3 read lanes
        // 0-22, all inside the 25-lane state; row 4 and every store are masked to lanes 20-24 and 0-24, and masked-off
        // elements are neither read nor written.
        fixed (ulong* lanes = &state)
        {
            Vector512<ulong> s0 = Vector512.Load(lanes);
            Vector512<ulong> s1 = Vector512.Load(lanes + 5);
            Vector512<ulong> s2 = Vector512.Load(lanes + 10);
            Vector512<ulong> s3 = Vector512.Load(lanes + 15);
            Vector512<ulong> s4 = Avx512F.MaskLoad(lanes + 20, row, Vector512<ulong>.Zero);

            PermuteRows(ref s0, ref s1, ref s2, ref s3, ref s4);

            Avx512F.MaskStore(lanes, row, s0);
            Avx512F.MaskStore(lanes + 5, row, s1);
            Avx512F.MaskStore(lanes + 10, row, s2);
            Avx512F.MaskStore(lanes + 15, row, s3);
            Avx512F.MaskStore(lanes + 20, row, s4);
        }
    }

    /// <summary>Computes Keccak-256 for a one-block input of a common EVM length with <see cref="PermuteRows"/>.</summary>
    [SkipLocalsInit]
    private static void ComputeHash256Avx512Rows(ref byte input, int inputLength, ref byte output)
    {
        Debug.Assert(UsesAvx512Rows);
        Debug.Assert(inputLength is Address.Size or 32 or 64);

        // Multi-rate padding (FIPS 202 sec. 5.1): 0x01 goes right after the message, and 0x80 at byte 135, the last
        // byte of the 136-byte rate, is the top bit of lane 16, row 3 lane 1.
        Vector512<ulong> s0;
        Vector512<ulong> s1 = Vector512<ulong>.Zero;
        switch (inputLength)
        {
            case Address.Size:
                // Lane 2 holds the final 4 address bytes with the 0x01 pad in the byte above them (input offset 20).
                s0 = Vector256.Create(
                    Vector128.LoadUnsafe(ref input).AsUInt64(),
                    Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref input, 16)) | (1UL << 32))).ToVector512();
                break;
            case 32:
                s0 = Vector512.Create(Vector256.LoadUnsafe(ref input).AsUInt64(), Vector256.CreateScalar(1UL));
                break;
            default:
                // Lanes 5-7 of row 0 are ignored; row 1 takes them with the 0x01 pad at input offset 64.
                s0 = Vector512.LoadUnsafe(ref input).AsUInt64();
                s1 = Avx512F.PermuteVar8x64x2(s0, Lanes(5, 6, 7, 8, 9), Vector512.CreateScalar(1UL));
                break;
        }

        Vector512<ulong> s2 = Vector512<ulong>.Zero;
        Vector512<ulong> s3 = Lanes(0, 0x8000000000000000UL, 0, 0, 0);
        Vector512<ulong> s4 = Vector512<ulong>.Zero;
        PermuteRows(ref s0, ref s1, ref s2, ref s3, ref s4);

        s0.GetLower().StoreUnsafe(ref Unsafe.As<byte, ulong>(ref output));
    }

    /// <summary>Computes Keccak-256 for an input of any length with <see cref="PermuteRows"/>, XORing every rate block
    /// and the padded tail straight from the input into the rows, so the state never leaves the registers.</summary>
    [SkipLocalsInit]
    internal static unsafe void ComputeHash256Avx512RowsBlocks(ref byte input, int inputLength, ref byte output)
    {
        Debug.Assert(UsesAvx512Rows && Avx512BW.IsSupported);
        Debug.Assert(inputLength >= 0);

        Vector512<ulong> fiveLanes = Lanes(~0UL, ~0UL, ~0UL, ~0UL, ~0UL);
        Vector512<ulong> twoLanes = Lanes(~0UL, ~0UL, 0, 0, 0);
        Vector512<ulong> s0 = Vector512<ulong>.Zero, s1 = Vector512<ulong>.Zero, s2 = Vector512<ulong>.Zero;
        Vector512<ulong> s3 = Vector512<ulong>.Zero, s4 = Vector512<ulong>.Zero;

        // Pinning keeps the pointer valid when the input lives on the heap. Every load stays inside the input: a rate
        // block is 136 bytes, rows 0 and 1 read bytes 0-63 and 40-103 of it in full, and rows 2 and 3 are masked to
        // lanes 10-14 (bytes 80-119) and 15-16 (bytes 120-135). The tail loads are masked to its own bytes; masked-off
        // elements are never read and cannot fault. Lanes 5-7 of a row are ignored, so rows 0-2 may carry the next
        // row's bytes there.
        fixed (byte* start = &input)
        {
            byte* block = start;
            int remaining = inputLength;
            // One permutation site for every block and the padded tail keeps the unrolled rounds in the code once.
            for (; ; )
            {
                bool last = remaining < HASH_DATA_AREA;
                if (!last)
                {
                    s0 = Avx512F.Xor(s0, Vector512.Load((ulong*)block));
                    s1 = Avx512F.Xor(s1, Vector512.Load((ulong*)(block + 40)));
                    s2 = Avx512F.Xor(s2, Avx512F.MaskLoad((ulong*)(block + 80), fiveLanes, Vector512<ulong>.Zero));
                    s3 = Avx512F.Xor(s3, Avx512F.MaskLoad((ulong*)(block + 120), twoLanes, Vector512<ulong>.Zero));
                }
                else
                {
                    // Multi-rate padding (FIPS 202 sec. 5.1): 0x01 right after the tail's last byte, and 0x80 at byte
                    // 135, the top bit of lane 16, row 3 lane 1. A tail of 135 bytes puts both in byte 135.
                    s0 = Avx512F.Xor(s0, TailRow(block, remaining));
                    s1 = Avx512F.Xor(s1, TailRow(block + 40, remaining - 40));
                    s2 = Avx512F.Xor(s2, TailRow(block + 80, remaining - 80));
                    s3 = Avx512F.Xor(s3, Avx512F.Xor(TailRow(block + 120, remaining - 120), Lanes(0, 0x8000000000000000UL, 0, 0, 0)));
                }

                PermuteRows(ref s0, ref s1, ref s2, ref s3, ref s4);
                if (last) break;

                block += HASH_DATA_AREA;
                remaining -= HASH_DATA_AREA;
            }
        }

        s0.GetLower().StoreUnsafe(ref Unsafe.As<byte, ulong>(ref output));
    }

    /// <summary>Loads the tail bytes a row covers, with the 0x01 pad after the last one.</summary>
    /// <param name="row">The tail's byte at the row's lane 0.</param>
    /// <param name="length">The tail bytes from <paramref name="row"/> on: from -120, the row lies past the tail, to 135.</param>
    /// <returns>Bytes <c>0..length - 1</c> of <paramref name="row"/>, at most 64; 0x01 at byte <paramref name="length"/>
    /// when that is below 64; zero elsewhere. Only bytes 0-39 reach the state; the rest fall in lanes 5-7.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector512<ulong> TailRow(byte* row, int length)
    {
        // The load takes bytes below the length clamped to 0-64. The pad goes at the length itself, compared as a byte:
        // a negative length wraps to 136-255 and one of 64-135 stays there, above every index, so no byte matches.
        Vector512<byte> count = Vector512.Create((byte)Math.Clamp(length, 0, 64));
        Vector512<byte> bytes = Avx512BW.MaskLoad(row, Vector512.LessThan(Vector512<byte>.Indices, count), Vector512<byte>.Zero);
        Vector512<byte> pad = Vector512.Equals(Vector512<byte>.Indices, Vector512.Create((byte)length)) & Vector512<byte>.One;
        return (bytes | pad).AsUInt64();
    }

    /// <summary>Applies the 24 rounds to the five rows of a state, row y in lanes 0-4 of <paramref name="row0"/> to
    /// <paramref name="row4"/>; lanes 5-7 are ignored on entry and undefined on return.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PermuteRows(
        ref Vector512<ulong> row0, ref Vector512<ulong> row1, ref Vector512<ulong> row2, ref Vector512<ulong> row3, ref Vector512<ulong> row4)
    {
        Vector512<ulong> s0 = row0, s1 = row1, s2 = row2, s3 = row3, s4 = row4;
        ref ulong roundConstants = ref MemoryMarshal.GetArrayDataReference(RoundConstants);
        Vector512<ulong> pendingRc = Vector512<ulong>.Zero;
        for (int round = 0; ; round += 5)
        {
            // Round 5n (B): d = 0, k = 1; chi on columns, then a three-level vpermt2q network to the next round's layout.
            {
                Vector512<ulong> c = Avx512F.Xor(Avx512F.TernaryLogic(s0, s1, s2, Xor3), Avx512F.TernaryLogic(s3, s4, pendingRc, Xor3));
                Vector512<ulong> cm = Avx512F.PermuteVar8x64(c, Lanes(4, 0, 1, 2, 3));
                Vector512<ulong> cp = Avx512F.RotateLeft(Avx512F.PermuteVar8x64(c, Lanes(1, 2, 3, 4, 0)), 1);
                Vector512<ulong> cm0 = Avx512F.Xor(cm, pendingRc);
                Vector512<ulong> b0 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s0, cm0, cp, Xor3), Lanes(0, 1, 62, 28, 27));
                Vector512<ulong> b1 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s1, cm, cp, Xor3), Lanes(36, 44, 6, 55, 20));
                Vector512<ulong> b2 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s2, cm, cp, Xor3), Lanes(3, 10, 43, 25, 39));
                Vector512<ulong> b3 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s3, cm, cp, Xor3), Lanes(41, 45, 15, 21, 8));
                Vector512<ulong> b4 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s4, cm, cp, Xor3), Lanes(18, 2, 61, 56, 14));
                b0 = Avx512F.PermuteVar8x64(b0, Lanes(0, 3, 1, 4, 2));
                b1 = Avx512F.PermuteVar8x64(b1, Lanes(1, 4, 2, 0, 3));
                b2 = Avx512F.PermuteVar8x64(b2, Lanes(2, 0, 3, 1, 4));
                b3 = Avx512F.PermuteVar8x64(b3, Lanes(3, 1, 4, 2, 0));
                b4 = Avx512F.PermuteVar8x64(b4, Lanes(4, 2, 0, 3, 1));
                Vector512<ulong> k0 = Avx512F.TernaryLogic(b0, b1, b2, Chi);
                Vector512<ulong> k1 = Avx512F.TernaryLogic(b1, b2, b3, Chi);
                Vector512<ulong> k2 = Avx512F.TernaryLogic(b2, b3, b4, Chi);
                Vector512<ulong> k3 = Avx512F.TernaryLogic(b3, b4, b0, Chi);
                Vector512<ulong> k4 = Avx512F.TernaryLogic(b4, b0, b1, Chi);
                Vector512<ulong> u0 = Avx512F.PermuteVar8x64x2(k0, Vector512.Create(0UL, 11UL, 1UL, 12UL, 2UL, 8UL, 3UL, 9UL), k1);
                Vector512<ulong> u1 = Avx512F.PermuteVar8x64x2(k0, Lanes(4, 10, 0, 0, 0), k1);
                Vector512<ulong> v0 = Avx512F.PermuteVar8x64x2(k2, Vector512.Create(1UL, 12UL, 2UL, 8UL, 3UL, 9UL, 4UL, 10UL), k3);
                Vector512<ulong> v1 = Avx512F.PermuteVar8x64x2(k2, Lanes(0, 11, 0, 0, 0), k3);
                Vector512<ulong> w01 = Avx512F.PermuteVar8x64x2(u0, Vector512.Create(0UL, 1UL, 8UL, 9UL, 2UL, 3UL, 10UL, 11UL), v0);
                Vector512<ulong> w23 = Avx512F.PermuteVar8x64x2(u0, Vector512.Create(4UL, 5UL, 12UL, 13UL, 6UL, 7UL, 14UL, 15UL), v0);
                Vector512<ulong> w4 = Avx512F.PermuteVar8x64x2(u1, Lanes(0, 1, 8, 9, 0), v1);
                s0 = Avx512F.PermuteVar8x64x2(w01, Lanes(0, 1, 2, 3, 10), k4);
                s1 = Avx512F.PermuteVar8x64x2(w01, Lanes(4, 5, 6, 7, 11), k4);
                s2 = Avx512F.PermuteVar8x64x2(w23, Lanes(0, 1, 2, 3, 12), k4);
                s3 = Avx512F.PermuteVar8x64x2(w23, Lanes(4, 5, 6, 7, 8), k4);
                s4 = Avx512F.PermuteVar8x64x2(w4, Lanes(0, 1, 2, 3, 9), k4);
                pendingRc = Vector512.CreateScalar(Unsafe.Add(ref roundConstants, round));
            }

            // Round 5n + 1 (A): d = 2, k = 1; chi lane-wise across registers, then each register back to lane = x.
            {
                Vector512<ulong> c = Avx512F.Xor(Avx512F.TernaryLogic(s0, s1, s2, Xor3), Avx512F.TernaryLogic(s3, s4, pendingRc, Xor3));
                Vector512<ulong> cm = Avx512F.PermuteVar8x64(c, Lanes(4, 0, 1, 2, 3));
                Vector512<ulong> cp = Avx512F.RotateLeft(Avx512F.PermuteVar8x64(c, Lanes(1, 2, 3, 4, 0)), 1);
                Vector512<ulong> cm0 = Avx512F.Xor(cm, pendingRc);
                Vector512<ulong> b0 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s0, cm0, cp, Xor3), Lanes(0, 45, 6, 56, 39));
                Vector512<ulong> b1 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s1, cm, cp, Xor3), Lanes(36, 2, 43, 28, 8));
                Vector512<ulong> b2 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s2, cm, cp, Xor3), Lanes(3, 1, 15, 55, 14));
                Vector512<ulong> b3 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s3, cm, cp, Xor3), Lanes(41, 44, 61, 25, 27));
                Vector512<ulong> b4 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s4, cm, cp, Xor3), Lanes(18, 10, 62, 21, 20));
                b1 = Avx512F.PermuteVar8x64(b1, Lanes(2, 3, 4, 0, 1));
                b2 = Avx512F.PermuteVar8x64(b2, Lanes(4, 0, 1, 2, 3));
                b3 = Avx512F.PermuteVar8x64(b3, Lanes(1, 2, 3, 4, 0));
                b4 = Avx512F.PermuteVar8x64(b4, Lanes(3, 4, 0, 1, 2));
                Vector512<ulong> k0 = Avx512F.TernaryLogic(b0, b3, b1, Chi);
                Vector512<ulong> k1 = Avx512F.TernaryLogic(b1, b4, b2, Chi);
                Vector512<ulong> k2 = Avx512F.TernaryLogic(b2, b0, b3, Chi);
                Vector512<ulong> k3 = Avx512F.TernaryLogic(b3, b1, b4, Chi);
                Vector512<ulong> k4 = Avx512F.TernaryLogic(b4, b2, b0, Chi);
                s0 = Avx512F.PermuteVar8x64(k0, Lanes(0, 2, 4, 1, 3));
                s1 = Avx512F.PermuteVar8x64(k1, Lanes(1, 3, 0, 2, 4));
                s2 = Avx512F.PermuteVar8x64(k2, Lanes(2, 4, 1, 3, 0));
                s3 = Avx512F.PermuteVar8x64(k3, Lanes(3, 0, 2, 4, 1));
                s4 = Avx512F.PermuteVar8x64(k4, Lanes(4, 1, 3, 0, 2));
                pendingRc = Vector512.CreateScalar(Unsafe.Add(ref roundConstants, round + 1));
            }

            // Round 5n + 2 (A): d = 3, k = 1; chi lane-wise across registers, then each register back to lane = x.
            {
                Vector512<ulong> c = Avx512F.Xor(Avx512F.TernaryLogic(s0, s1, s2, Xor3), Avx512F.TernaryLogic(s3, s4, pendingRc, Xor3));
                Vector512<ulong> cm = Avx512F.PermuteVar8x64(c, Lanes(4, 0, 1, 2, 3));
                Vector512<ulong> cp = Avx512F.RotateLeft(Avx512F.PermuteVar8x64(c, Lanes(1, 2, 3, 4, 0)), 1);
                Vector512<ulong> cm0 = Avx512F.Xor(cm, pendingRc);
                Vector512<ulong> b0 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s0, cm0, cp, Xor3), Lanes(0, 10, 61, 55, 8));
                Vector512<ulong> b1 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s1, cm, cp, Xor3), Lanes(36, 45, 62, 25, 14));
                Vector512<ulong> b2 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s2, cm, cp, Xor3), Lanes(3, 2, 6, 21, 27));
                Vector512<ulong> b3 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s3, cm, cp, Xor3), Lanes(41, 1, 43, 56, 20));
                Vector512<ulong> b4 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s4, cm, cp, Xor3), Lanes(18, 44, 15, 28, 39));
                b0 = Avx512F.PermuteVar8x64(b0, Lanes(0, 2, 4, 1, 3));
                b1 = Avx512F.PermuteVar8x64(b1, Lanes(4, 1, 3, 0, 2));
                b2 = Avx512F.PermuteVar8x64(b2, Lanes(3, 0, 2, 4, 1));
                b3 = Avx512F.PermuteVar8x64(b3, Lanes(2, 4, 1, 3, 0));
                b4 = Avx512F.PermuteVar8x64(b4, Lanes(1, 3, 0, 2, 4));
                Vector512<ulong> k0 = Avx512F.TernaryLogic(b0, b4, b3, Chi);
                Vector512<ulong> k1 = Avx512F.TernaryLogic(b1, b0, b4, Chi);
                Vector512<ulong> k2 = Avx512F.TernaryLogic(b2, b1, b0, Chi);
                Vector512<ulong> k3 = Avx512F.TernaryLogic(b3, b2, b1, Chi);
                Vector512<ulong> k4 = Avx512F.TernaryLogic(b4, b3, b2, Chi);
                s0 = Avx512F.PermuteVar8x64(k0, Lanes(0, 4, 3, 2, 1));
                s1 = Avx512F.PermuteVar8x64(k1, Lanes(4, 3, 2, 1, 0));
                s2 = Avx512F.PermuteVar8x64(k2, Lanes(3, 2, 1, 0, 4));
                s3 = Avx512F.PermuteVar8x64(k3, Lanes(2, 1, 0, 4, 3));
                s4 = Avx512F.PermuteVar8x64(k4, Lanes(1, 0, 4, 3, 2));
                pendingRc = Vector512.CreateScalar(Unsafe.Add(ref roundConstants, round + 2));
            }

            // Round 5n + 3 (A): d = 1, k = 4; chi lane-wise across registers, then each register back to lane = x.
            {
                Vector512<ulong> c = Avx512F.Xor(Avx512F.TernaryLogic(s0, s1, s2, Xor3), Avx512F.TernaryLogic(s3, s4, pendingRc, Xor3));
                Vector512<ulong> cm = Avx512F.PermuteVar8x64(c, Lanes(4, 0, 1, 2, 3));
                Vector512<ulong> cp = Avx512F.RotateLeft(Avx512F.PermuteVar8x64(c, Lanes(1, 2, 3, 4, 0)), 1);
                Vector512<ulong> cm0 = Avx512F.Xor(cm, pendingRc);
                Vector512<ulong> b0 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s0, cm0, cp, Xor3), Lanes(0, 2, 15, 25, 20));
                Vector512<ulong> b1 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s1, cm, cp, Xor3), Lanes(18, 45, 43, 55, 27));
                Vector512<ulong> b2 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s2, cm, cp, Xor3), Lanes(41, 10, 6, 28, 14));
                Vector512<ulong> b3 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s3, cm, cp, Xor3), Lanes(3, 44, 62, 56, 8));
                Vector512<ulong> b4 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s4, cm, cp, Xor3), Lanes(36, 1, 61, 21, 39));
                b0 = Avx512F.PermuteVar8x64(b0, Lanes(0, 4, 3, 2, 1));
                b1 = Avx512F.PermuteVar8x64(b1, Lanes(2, 1, 0, 4, 3));
                b2 = Avx512F.PermuteVar8x64(b2, Lanes(4, 3, 2, 1, 0));
                b3 = Avx512F.PermuteVar8x64(b3, Lanes(1, 0, 4, 3, 2));
                b4 = Avx512F.PermuteVar8x64(b4, Lanes(3, 2, 1, 0, 4));
                Vector512<ulong> k0 = Avx512F.TernaryLogic(b0, b3, b1, Chi);
                Vector512<ulong> k1 = Avx512F.TernaryLogic(b1, b4, b2, Chi);
                Vector512<ulong> k2 = Avx512F.TernaryLogic(b2, b0, b3, Chi);
                Vector512<ulong> k3 = Avx512F.TernaryLogic(b3, b1, b4, Chi);
                Vector512<ulong> k4 = Avx512F.TernaryLogic(b4, b2, b0, Chi);
                s0 = k0;
                s1 = Avx512F.PermuteVar8x64(k1, Lanes(3, 4, 0, 1, 2));
                s2 = Avx512F.PermuteVar8x64(k2, Lanes(1, 2, 3, 4, 0));
                s3 = Avx512F.PermuteVar8x64(k3, Lanes(4, 0, 1, 2, 3));
                s4 = Avx512F.PermuteVar8x64(k4, Lanes(2, 3, 4, 0, 1));
                pendingRc = Vector512.CreateScalar(Unsafe.Add(ref roundConstants, round + 3));
            }

            if (round + 4 == ROUNDS) break;

            // Round 5n + 4 (C): d = 4, k = 3; pi to rows, chi by rotating each row; the next round starts from rows again.
            {
                Vector512<ulong> c = Avx512F.Xor(Avx512F.TernaryLogic(s0, s1, s2, Xor3), Avx512F.TernaryLogic(s3, s4, pendingRc, Xor3));
                Vector512<ulong> cm = Avx512F.PermuteVar8x64(c, Lanes(4, 0, 1, 2, 3));
                Vector512<ulong> cp = Avx512F.RotateLeft(Avx512F.PermuteVar8x64(c, Lanes(1, 2, 3, 4, 0)), 1);
                Vector512<ulong> cm0 = Avx512F.Xor(cm, pendingRc);
                Vector512<ulong> b0 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s0, cm0, cp, Xor3), Lanes(0, 44, 43, 21, 14));
                Vector512<ulong> b1 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s1, cm, cp, Xor3), Lanes(41, 2, 62, 55, 39));
                Vector512<ulong> b2 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s2, cm, cp, Xor3), Lanes(36, 10, 15, 56, 27));
                Vector512<ulong> b3 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s3, cm, cp, Xor3), Lanes(18, 1, 6, 25, 8));
                Vector512<ulong> b4 = Avx512F.RotateLeftVariable(Avx512F.TernaryLogic(s4, cm, cp, Xor3), Lanes(3, 45, 61, 28, 20));
                b1 = Avx512F.PermuteVar8x64(b1, Lanes(2, 3, 4, 0, 1));
                b2 = Avx512F.PermuteVar8x64(b2, Lanes(4, 0, 1, 2, 3));
                b3 = Avx512F.PermuteVar8x64(b3, Lanes(1, 2, 3, 4, 0));
                b4 = Avx512F.PermuteVar8x64(b4, Lanes(3, 4, 0, 1, 2));
                s0 = Avx512F.TernaryLogic(b0, Avx512F.PermuteVar8x64(b0, Lanes(1, 2, 3, 4, 0)), Avx512F.PermuteVar8x64(b0, Lanes(2, 3, 4, 0, 1)), Chi);
                s4 = Avx512F.TernaryLogic(b1, Avx512F.PermuteVar8x64(b1, Lanes(1, 2, 3, 4, 0)), Avx512F.PermuteVar8x64(b1, Lanes(2, 3, 4, 0, 1)), Chi);
                s3 = Avx512F.TernaryLogic(b2, Avx512F.PermuteVar8x64(b2, Lanes(1, 2, 3, 4, 0)), Avx512F.PermuteVar8x64(b2, Lanes(2, 3, 4, 0, 1)), Chi);
                s2 = Avx512F.TernaryLogic(b3, Avx512F.PermuteVar8x64(b3, Lanes(1, 2, 3, 4, 0)), Avx512F.PermuteVar8x64(b3, Lanes(2, 3, 4, 0, 1)), Chi);
                s1 = Avx512F.TernaryLogic(b4, Avx512F.PermuteVar8x64(b4, Lanes(1, 2, 3, 4, 0)), Avx512F.PermuteVar8x64(b4, Lanes(2, 3, 4, 0, 1)), Chi);
                pendingRc = Vector512.CreateScalar(Unsafe.Add(ref roundConstants, round + 4));
            }
        }

        s0 = Avx512F.Xor(s0, pendingRc);

        // The last round leaves the layout of round 5n + 4; gather the rows back.
        Vector512<ulong> lane1 = Lanes(0, ~0UL, 0, 0, 0);
        Vector512<ulong> lane2 = Lanes(0, 0, ~0UL, 0, 0);
        Vector512<ulong> lane3 = Lanes(0, 0, 0, ~0UL, 0);
        Vector512<ulong> lane4 = Lanes(0, 0, 0, 0, ~0UL);
        row0 = Vector512.ConditionalSelect(lane4, s2, Vector512.ConditionalSelect(lane3, s4, Vector512.ConditionalSelect(lane2, s1, Vector512.ConditionalSelect(lane1, s3, s0))));
        row1 = Vector512.ConditionalSelect(lane4, s4, Vector512.ConditionalSelect(lane3, s1, Vector512.ConditionalSelect(lane2, s3, Vector512.ConditionalSelect(lane1, s0, s2))));
        row2 = Vector512.ConditionalSelect(lane4, s1, Vector512.ConditionalSelect(lane3, s3, Vector512.ConditionalSelect(lane2, s0, Vector512.ConditionalSelect(lane1, s2, s4))));
        row3 = Vector512.ConditionalSelect(lane4, s3, Vector512.ConditionalSelect(lane3, s0, Vector512.ConditionalSelect(lane2, s2, Vector512.ConditionalSelect(lane1, s4, s1))));
        row4 = Vector512.ConditionalSelect(lane4, s0, Vector512.ConditionalSelect(lane3, s2, Vector512.ConditionalSelect(lane2, s4, Vector512.ConditionalSelect(lane1, s1, s3))));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Lanes(ulong lane0, ulong lane1, ulong lane2, ulong lane3, ulong lane4) =>
        Vector512.Create(lane0, lane1, lane2, lane3, lane4, 0, 0, 0);
}
