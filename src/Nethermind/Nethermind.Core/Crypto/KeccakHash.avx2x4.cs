// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Nethermind.Core.Crypto;

public sealed partial class KeccakHash
{
    /// <summary>Hashes four padded 136-byte Keccak rate blocks into four consecutive 32-byte outputs.</summary>
    /// <remarks>The caller must ensure that AVX2 is supported and provide 544 input bytes with Keccak-256 padding already applied, and 128 output bytes.</remarks>
    internal static void ComputePaddedBlocks4Avx2(ref byte input, ref byte output)
        => ComputePaddedBlocks4Avx2<OffFlag>(ref input, ref output, HASH_DATA_AREA);

    /// <summary>Hashes four equally sized, padded messages into four consecutive 32-byte outputs.</summary>
    /// <remarks>The caller must ensure AVX2 support, a positive padded length divisible by 136, four complete padded inputs, and 128 output bytes.</remarks>
    internal static void ComputePaddedMultiBlocks4Avx2(ref byte input, int paddedLength, ref byte output)
        => ComputePaddedBlocks4Avx2<OnFlag>(ref input, ref output, paddedLength);

    [SkipLocalsInit]
    private static unsafe void ComputePaddedBlocks4Avx2<TMultipleBlocks>(ref byte input, ref byte output, int paddedLength)
        where TMultipleBlocks : struct, IFlag
    {
        Debug.Assert(Avx2.IsSupported);
        Debug.Assert(paddedLength > 0 && paddedLength % HASH_DATA_AREA == 0);
        ref ulong roundConstants = ref MemoryMarshal.GetReference(RoundConstantsSpan);
        int stride = TMultipleBlocks.IsActive ? paddedLength / sizeof(ulong) : HASH_DATA_AREA / sizeof(ulong);

        // The state lives in a 32-byte aligned buffer rather than in locals: 25 lanes do not fit in 16 registers,
        // and the JIT's spill slots are only 16-byte aligned, so half of them split a cache line in some frames.
        byte* buffer = stackalloc byte[2 * STATE_LANES * 32 + 32];
        Vector256<ulong>* state = (Vector256<ulong>*)(((nint)buffer + 31) & ~(nint)31);
        Vector256<ulong>* next = state + STATE_LANES;
        int byteStride = stride * sizeof(ulong);
        if (TMultipleBlocks.IsActive)
        {
            // Paired loads beat gathers once more than one block is absorbed; the single-block path keeps gathers.
            (state[0], state[1]) = LoadRateLanePair4(ref input, byteStride, 0);
            (state[2], state[3]) = LoadRateLanePair4(ref input, byteStride, 2);
            (state[4], state[5]) = LoadRateLanePair4(ref input, byteStride, 4);
            (state[6], state[7]) = LoadRateLanePair4(ref input, byteStride, 6);
            (state[8], state[9]) = LoadRateLanePair4(ref input, byteStride, 8);
            (state[10], state[11]) = LoadRateLanePair4(ref input, byteStride, 10);
            (state[12], state[13]) = LoadRateLanePair4(ref input, byteStride, 12);
            (state[14], state[15]) = LoadRateLanePair4(ref input, byteStride, 14);
            (_, state[16]) = LoadRateLanePair4(ref input, byteStride, 15);
        }
        else
        {
            // Each gather stays within the caller's four complete padded messages.
            Vector256<long> offsets = Vector256.Create(0L, (long)stride, 2L * stride, 3L * stride);
            fixed (byte* inputPtr = &input)
            {
                state[0] = GatherRateLane4(inputPtr, 0, offsets);
                state[1] = GatherRateLane4(inputPtr, 1, offsets);
                state[2] = GatherRateLane4(inputPtr, 2, offsets);
                state[3] = GatherRateLane4(inputPtr, 3, offsets);
                state[4] = GatherRateLane4(inputPtr, 4, offsets);
                state[5] = GatherRateLane4(inputPtr, 5, offsets);
                state[6] = GatherRateLane4(inputPtr, 6, offsets);
                state[7] = GatherRateLane4(inputPtr, 7, offsets);
                state[8] = GatherRateLane4(inputPtr, 8, offsets);
                state[9] = GatherRateLane4(inputPtr, 9, offsets);
                state[10] = GatherRateLane4(inputPtr, 10, offsets);
                state[11] = GatherRateLane4(inputPtr, 11, offsets);
                state[12] = GatherRateLane4(inputPtr, 12, offsets);
                state[13] = GatherRateLane4(inputPtr, 13, offsets);
                state[14] = GatherRateLane4(inputPtr, 14, offsets);
                state[15] = GatherRateLane4(inputPtr, 15, offsets);
                state[16] = GatherRateLane4(inputPtr, 16, offsets);
            }
        }
        state[17] = Vector256<ulong>.Zero;
        state[18] = Vector256<ulong>.Zero;
        state[19] = Vector256<ulong>.Zero;
        state[20] = Vector256<ulong>.Zero;
        state[21] = Vector256<ulong>.Zero;
        state[22] = Vector256<ulong>.Zero;
        state[23] = Vector256<ulong>.Zero;
        state[24] = Vector256<ulong>.Zero;

        int offset = 0;
        while (true)
        {
            for (int round = 0; round < ROUNDS; round++)
            {
                // Theta: column parities C[x] = A[x,0] ^ A[x,1] ^ A[x,2] ^ A[x,3] ^ A[x,4].
                Vector256<ulong> c0 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(state[0], state[5]), state[10]), state[15]), state[20]);
                Vector256<ulong> c1 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(state[1], state[6]), state[11]), state[16]), state[21]);
                Vector256<ulong> c2 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(state[2], state[7]), state[12]), state[17]), state[22]);
                Vector256<ulong> c3 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(state[3], state[8]), state[13]), state[18]), state[23]);
                Vector256<ulong> c4 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(state[4], state[9]), state[14]), state[19]), state[24]);

                Vector256<ulong> d0 = Avx2.Xor(c4, RotateLeft4(c1, 1));
                Vector256<ulong> d1 = Avx2.Xor(c0, RotateLeft4(c2, 1));
                Vector256<ulong> d2 = Avx2.Xor(c1, RotateLeft4(c3, 1));
                Vector256<ulong> d3 = Avx2.Xor(c2, RotateLeft4(c4, 1));
                Vector256<ulong> d4 = Avx2.Xor(c3, RotateLeft4(c0, 1));
                // Form one rho/pi row at a time to shorten temporary lifetimes before chi.
                Vector256<ulong> b0 = Avx2.Xor(state[0], d0);
                Vector256<ulong> b1 = RotateLeft4(Avx2.Xor(state[6], d1), 44);
                Vector256<ulong> b2 = RotateLeft4(Avx2.Xor(state[12], d2), 43);
                Vector256<ulong> b3 = RotateLeft4(Avx2.Xor(state[18], d3), 21);
                Vector256<ulong> b4 = RotateLeft4(Avx2.Xor(state[24], d4), 14);
                next[0] = Avx2.Xor(Avx2.Xor(b0, Avx2.AndNot(b1, b2)), Vector256.Create(Unsafe.Add(ref roundConstants, round)));
                next[1] = Avx2.Xor(b1, Avx2.AndNot(b2, b3));
                next[2] = Avx2.Xor(b2, Avx2.AndNot(b3, b4));
                next[3] = Avx2.Xor(b3, Avx2.AndNot(b4, b0));
                next[4] = Avx2.Xor(b4, Avx2.AndNot(b0, b1));
                Vector256<ulong> b5 = RotateLeft4(Avx2.Xor(state[3], d3), 28);
                Vector256<ulong> b6 = RotateLeft4(Avx2.Xor(state[9], d4), 20);
                Vector256<ulong> b7 = RotateLeft4(Avx2.Xor(state[10], d0), 3);
                Vector256<ulong> b8 = RotateLeft4(Avx2.Xor(state[16], d1), 45);
                Vector256<ulong> b9 = RotateLeft4(Avx2.Xor(state[22], d2), 61);
                next[5] = Avx2.Xor(b5, Avx2.AndNot(b6, b7));
                next[6] = Avx2.Xor(b6, Avx2.AndNot(b7, b8));
                next[7] = Avx2.Xor(b7, Avx2.AndNot(b8, b9));
                next[8] = Avx2.Xor(b8, Avx2.AndNot(b9, b5));
                next[9] = Avx2.Xor(b9, Avx2.AndNot(b5, b6));
                Vector256<ulong> b10 = RotateLeft4(Avx2.Xor(state[1], d1), 1);
                Vector256<ulong> b11 = RotateLeft4(Avx2.Xor(state[7], d2), 6);
                Vector256<ulong> b12 = RotateLeft4(Avx2.Xor(state[13], d3), 25);
                Vector256<ulong> b13 = RotateLeft4(Avx2.Xor(state[19], d4), 8);
                Vector256<ulong> b14 = RotateLeft4(Avx2.Xor(state[20], d0), 18);
                next[10] = Avx2.Xor(b10, Avx2.AndNot(b11, b12));
                next[11] = Avx2.Xor(b11, Avx2.AndNot(b12, b13));
                next[12] = Avx2.Xor(b12, Avx2.AndNot(b13, b14));
                next[13] = Avx2.Xor(b13, Avx2.AndNot(b14, b10));
                next[14] = Avx2.Xor(b14, Avx2.AndNot(b10, b11));
                Vector256<ulong> b15 = RotateLeft4(Avx2.Xor(state[4], d4), 27);
                Vector256<ulong> b16 = RotateLeft4(Avx2.Xor(state[5], d0), 36);
                Vector256<ulong> b17 = RotateLeft4(Avx2.Xor(state[11], d1), 10);
                Vector256<ulong> b18 = RotateLeft4(Avx2.Xor(state[17], d2), 15);
                Vector256<ulong> b19 = RotateLeft4(Avx2.Xor(state[23], d3), 56);
                next[15] = Avx2.Xor(b15, Avx2.AndNot(b16, b17));
                next[16] = Avx2.Xor(b16, Avx2.AndNot(b17, b18));
                next[17] = Avx2.Xor(b17, Avx2.AndNot(b18, b19));
                next[18] = Avx2.Xor(b18, Avx2.AndNot(b19, b15));
                next[19] = Avx2.Xor(b19, Avx2.AndNot(b15, b16));
                Vector256<ulong> b20 = RotateLeft4(Avx2.Xor(state[2], d2), 62);
                Vector256<ulong> b21 = RotateLeft4(Avx2.Xor(state[8], d3), 55);
                Vector256<ulong> b22 = RotateLeft4(Avx2.Xor(state[14], d4), 39);
                Vector256<ulong> b23 = RotateLeft4(Avx2.Xor(state[15], d0), 41);
                Vector256<ulong> b24 = RotateLeft4(Avx2.Xor(state[21], d1), 2);
                next[20] = Avx2.Xor(b20, Avx2.AndNot(b21, b22));
                next[21] = Avx2.Xor(b21, Avx2.AndNot(b22, b23));
                next[22] = Avx2.Xor(b22, Avx2.AndNot(b23, b24));
                next[23] = Avx2.Xor(b23, Avx2.AndNot(b24, b20));
                next[24] = Avx2.Xor(b24, Avx2.AndNot(b20, b21));
                Vector256<ulong>* previous = state;
                state = next;
                next = previous;
            }

            if (!TMultipleBlocks.IsActive) break;
            offset += HASH_DATA_AREA;
            if (offset == paddedLength) break;

            // Offset covers a complete rate block inside each padded message.
            ref byte block = ref Unsafe.Add(ref input, offset);
            (Vector256<ulong> low, Vector256<ulong> high) = LoadRateLanePair4(ref block, byteStride, 0);
            state[0] ^= low;
            state[1] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 2);
            state[2] ^= low;
            state[3] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 4);
            state[4] ^= low;
            state[5] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 6);
            state[6] ^= low;
            state[7] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 8);
            state[8] ^= low;
            state[9] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 10);
            state[10] ^= low;
            state[11] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 12);
            state[12] ^= low;
            state[13] ^= high;
            (low, high) = LoadRateLanePair4(ref block, byteStride, 14);
            state[14] ^= low;
            state[15] ^= high;
            (_, high) = LoadRateLanePair4(ref block, byteStride, 15);
            state[16] ^= high;
        }

        StoreHashes4(ref output, state[0], state[1], state[2], state[3]);
    }

    /// <summary>Hashes four transposed short pre-padded inputs into the first 8 bytes of each 32-byte digest.</summary>
    /// <remarks>The caller must ensure AVX2 support and provide five 8-lane <see cref="ulong"/> rows (first four elements populated) and four output <see cref="ulong"/> values.</remarks>
    [SkipLocalsInit]
    internal static void ComputeShortBlocks4Avx2(ref ulong lanes, ref ulong outputPrefixes)
    {
        Debug.Assert(Avx2.IsSupported);
        ref ulong roundConstants = ref MemoryMarshal.GetReference(RoundConstantsSpan);

        Vector256<ulong> a0 = Vector256.LoadUnsafe(ref lanes, 0 * ShortBatchLaneStride);
        Vector256<ulong> a1 = Vector256.LoadUnsafe(ref lanes, 1 * ShortBatchLaneStride);
        Vector256<ulong> a2 = Vector256.LoadUnsafe(ref lanes, 2 * ShortBatchLaneStride);
        Vector256<ulong> a3 = Vector256.LoadUnsafe(ref lanes, 3 * ShortBatchLaneStride);
        Vector256<ulong> a4 = Vector256.LoadUnsafe(ref lanes, 4 * ShortBatchLaneStride);
        Vector256<ulong> a5 = Vector256<ulong>.Zero;
        Vector256<ulong> a6 = Vector256<ulong>.Zero;
        Vector256<ulong> a7 = Vector256<ulong>.Zero;
        Vector256<ulong> a8 = Vector256<ulong>.Zero;
        Vector256<ulong> a9 = Vector256<ulong>.Zero;
        Vector256<ulong> a10 = Vector256<ulong>.Zero;
        Vector256<ulong> a11 = Vector256<ulong>.Zero;
        Vector256<ulong> a12 = Vector256<ulong>.Zero;
        Vector256<ulong> a13 = Vector256<ulong>.Zero;
        Vector256<ulong> a14 = Vector256<ulong>.Zero;
        Vector256<ulong> a15 = Vector256<ulong>.Zero;
        Vector256<ulong> a16 = Vector256.Create(0x8000000000000000UL);
        Vector256<ulong> a17 = Vector256<ulong>.Zero;
        Vector256<ulong> a18 = Vector256<ulong>.Zero;
        Vector256<ulong> a19 = Vector256<ulong>.Zero;
        Vector256<ulong> a20 = Vector256<ulong>.Zero;
        Vector256<ulong> a21 = Vector256<ulong>.Zero;
        Vector256<ulong> a22 = Vector256<ulong>.Zero;
        Vector256<ulong> a23 = Vector256<ulong>.Zero;
        Vector256<ulong> a24 = Vector256<ulong>.Zero;

        for (int round = 0; round < ROUNDS - 1; round++)
        {
            Vector256<ulong> c0 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a0, a5), a10), a15), a20);
            Vector256<ulong> c1 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a1, a6), a11), a16), a21);
            Vector256<ulong> c2 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a2, a7), a12), a17), a22);
            Vector256<ulong> c3 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a3, a8), a13), a18), a23);
            Vector256<ulong> c4 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a4, a9), a14), a19), a24);

            Vector256<ulong> d0 = Avx2.Xor(c4, RotateLeft4(c1, 1));
            Vector256<ulong> d1 = Avx2.Xor(c0, RotateLeft4(c2, 1));
            Vector256<ulong> d2 = Avx2.Xor(c1, RotateLeft4(c3, 1));
            Vector256<ulong> d3 = Avx2.Xor(c2, RotateLeft4(c4, 1));
            Vector256<ulong> d4 = Avx2.Xor(c3, RotateLeft4(c0, 1));
            Vector256<ulong> b0 = Avx2.Xor(a0, d0);
            Vector256<ulong> b1 = RotateLeft4(Avx2.Xor(a6, d1), 44);
            Vector256<ulong> b2 = RotateLeft4(Avx2.Xor(a12, d2), 43);
            Vector256<ulong> b3 = RotateLeft4(Avx2.Xor(a18, d3), 21);
            Vector256<ulong> b4 = RotateLeft4(Avx2.Xor(a24, d4), 14);
            Vector256<ulong> n0 = Avx2.Xor(b0, Avx2.AndNot(b1, b2));
            Vector256<ulong> n1 = Avx2.Xor(b1, Avx2.AndNot(b2, b3));
            Vector256<ulong> n2 = Avx2.Xor(b2, Avx2.AndNot(b3, b4));
            Vector256<ulong> n3 = Avx2.Xor(b3, Avx2.AndNot(b4, b0));
            Vector256<ulong> n4 = Avx2.Xor(b4, Avx2.AndNot(b0, b1));
            Vector256<ulong> b5 = RotateLeft4(Avx2.Xor(a3, d3), 28);
            Vector256<ulong> b6 = RotateLeft4(Avx2.Xor(a9, d4), 20);
            Vector256<ulong> b7 = RotateLeft4(Avx2.Xor(a10, d0), 3);
            Vector256<ulong> b8 = RotateLeft4(Avx2.Xor(a16, d1), 45);
            Vector256<ulong> b9 = RotateLeft4(Avx2.Xor(a22, d2), 61);
            Vector256<ulong> n5 = Avx2.Xor(b5, Avx2.AndNot(b6, b7));
            Vector256<ulong> n6 = Avx2.Xor(b6, Avx2.AndNot(b7, b8));
            Vector256<ulong> n7 = Avx2.Xor(b7, Avx2.AndNot(b8, b9));
            Vector256<ulong> n8 = Avx2.Xor(b8, Avx2.AndNot(b9, b5));
            Vector256<ulong> n9 = Avx2.Xor(b9, Avx2.AndNot(b5, b6));
            Vector256<ulong> b10 = RotateLeft4(Avx2.Xor(a1, d1), 1);
            Vector256<ulong> b11 = RotateLeft4(Avx2.Xor(a7, d2), 6);
            Vector256<ulong> b12 = RotateLeft4(Avx2.Xor(a13, d3), 25);
            Vector256<ulong> b13 = RotateLeft4(Avx2.Xor(a19, d4), 8);
            Vector256<ulong> b14 = RotateLeft4(Avx2.Xor(a20, d0), 18);
            Vector256<ulong> n10 = Avx2.Xor(b10, Avx2.AndNot(b11, b12));
            Vector256<ulong> n11 = Avx2.Xor(b11, Avx2.AndNot(b12, b13));
            Vector256<ulong> n12 = Avx2.Xor(b12, Avx2.AndNot(b13, b14));
            Vector256<ulong> n13 = Avx2.Xor(b13, Avx2.AndNot(b14, b10));
            Vector256<ulong> n14 = Avx2.Xor(b14, Avx2.AndNot(b10, b11));
            Vector256<ulong> b15 = RotateLeft4(Avx2.Xor(a4, d4), 27);
            Vector256<ulong> b16 = RotateLeft4(Avx2.Xor(a5, d0), 36);
            Vector256<ulong> b17 = RotateLeft4(Avx2.Xor(a11, d1), 10);
            Vector256<ulong> b18 = RotateLeft4(Avx2.Xor(a17, d2), 15);
            Vector256<ulong> b19 = RotateLeft4(Avx2.Xor(a23, d3), 56);
            Vector256<ulong> n15 = Avx2.Xor(b15, Avx2.AndNot(b16, b17));
            Vector256<ulong> n16 = Avx2.Xor(b16, Avx2.AndNot(b17, b18));
            Vector256<ulong> n17 = Avx2.Xor(b17, Avx2.AndNot(b18, b19));
            Vector256<ulong> n18 = Avx2.Xor(b18, Avx2.AndNot(b19, b15));
            Vector256<ulong> n19 = Avx2.Xor(b19, Avx2.AndNot(b15, b16));
            Vector256<ulong> b20 = RotateLeft4(Avx2.Xor(a2, d2), 62);
            Vector256<ulong> b21 = RotateLeft4(Avx2.Xor(a8, d3), 55);
            Vector256<ulong> b22 = RotateLeft4(Avx2.Xor(a14, d4), 39);
            Vector256<ulong> b23 = RotateLeft4(Avx2.Xor(a15, d0), 41);
            Vector256<ulong> b24 = RotateLeft4(Avx2.Xor(a21, d1), 2);
            Vector256<ulong> n20 = Avx2.Xor(b20, Avx2.AndNot(b21, b22));
            Vector256<ulong> n21 = Avx2.Xor(b21, Avx2.AndNot(b22, b23));
            Vector256<ulong> n22 = Avx2.Xor(b22, Avx2.AndNot(b23, b24));
            Vector256<ulong> n23 = Avx2.Xor(b23, Avx2.AndNot(b24, b20));
            Vector256<ulong> n24 = Avx2.Xor(b24, Avx2.AndNot(b20, b21));
            a0 = Avx2.Xor(n0, Vector256.Create(Unsafe.Add(ref roundConstants, round)));
            a1 = n1;
            a2 = n2;
            a3 = n3;
            a4 = n4;
            a5 = n5;
            a6 = n6;
            a7 = n7;
            a8 = n8;
            a9 = n9;
            a10 = n10;
            a11 = n11;
            a12 = n12;
            a13 = n13;
            a14 = n14;
            a15 = n15;
            a16 = n16;
            a17 = n17;
            a18 = n18;
            a19 = n19;
            a20 = n20;
            a21 = n21;
            a22 = n22;
            a23 = n23;
            a24 = n24;
        }

        // Peel the final round for lane 0 only: the remaining 24 output lanes are never read.
        Vector256<ulong> fc0 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a0, a5), a10), a15), a20);
        Vector256<ulong> fc1 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a1, a6), a11), a16), a21);
        Vector256<ulong> fc2 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a2, a7), a12), a17), a22);
        Vector256<ulong> fc3 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a3, a8), a13), a18), a23);
        Vector256<ulong> fc4 = Avx2.Xor(Avx2.Xor(Avx2.Xor(Avx2.Xor(a4, a9), a14), a19), a24);

        Vector256<ulong> fb0 = Avx2.Xor(a0, Avx2.Xor(fc4, RotateLeft4(fc1, 1)));
        Vector256<ulong> fb1 = RotateLeft4(Avx2.Xor(a6, Avx2.Xor(fc0, RotateLeft4(fc2, 1))), 44);
        Vector256<ulong> fb2 = RotateLeft4(Avx2.Xor(a12, Avx2.Xor(fc1, RotateLeft4(fc3, 1))), 43);
        Avx2.Xor(Avx2.Xor(fb0, Avx2.AndNot(fb1, fb2)), Vector256.Create(FinalRoundConstant)).StoreUnsafe(ref outputPrefixes);
    }

    /// <summary><see cref="PermuteInterleaved"/> with AVX2, four adjacent states per pass.</summary>
    /// <remarks>A single leftover state goes through <see cref="KeccakF"/>, which is cheaper than a four-state pass.</remarks>
    internal static void PermuteInterleavedQuadsAvx2(ref ulong states, int count)
    {
        for (int k = 0; k < count; k += 4)
        {
            ref ulong quad = ref Unsafe.Add(ref states, k);
            switch (count - k)
            {
                case >= 4: PermuteInterleavedQuadAvx2<OnFlag>(ref quad, 4); break;
                case 1: PermuteInterleavedEach(ref quad, 1); break;
                default: PermuteInterleavedQuadAvx2<OffFlag>(ref quad, count - k); break;
            }
        }
    }

    /// <summary>Permutes the four interleaved states at <paramref name="quad"/>; only the first <paramref name="used"/> are stored unless <typeparamref name="TAll"/> is on.</summary>
    /// <remarks>
    /// Sixteen vector registers cannot hold 25 lanes, so the lanes live in two 32-byte-aligned stack buffers and
    /// each round reads one and writes the other, carrying the next round's column parities in registers.
    /// </remarks>
    [SkipLocalsInit]
    private static unsafe void PermuteInterleavedQuadAvx2<TAll>(ref ulong quad, int used) where TAll : struct, IFlag
    {
        Debug.Assert(Avx2.IsSupported);
        ref ulong roundConstants = ref MemoryMarshal.GetReference(RoundConstantsSpan);
        // Both buffers lie inside the stackalloc: 4 spare elements cover rounding the start up to 32 bytes.
        ulong* raw = stackalloc ulong[2 * STATE_LANES * 4 + 4];
        ulong* a = (ulong*)(((nuint)raw + 31) & ~(nuint)31);
        ulong* e = a + STATE_LANES * 4;
        Vector256<ulong> c0, c1, c2, c3, c4, d0, d1, d2, d3, d4, b0, b1, b2, b3, b4, t;
        c0 = Vector256.LoadUnsafe(ref quad, 0 * InterleavedStates);
        c0.Store(a + 0);
        c1 = Vector256.LoadUnsafe(ref quad, 1 * InterleavedStates);
        c1.Store(a + 4);
        c2 = Vector256.LoadUnsafe(ref quad, 2 * InterleavedStates);
        c2.Store(a + 8);
        c3 = Vector256.LoadUnsafe(ref quad, 3 * InterleavedStates);
        c3.Store(a + 12);
        c4 = Vector256.LoadUnsafe(ref quad, 4 * InterleavedStates);
        c4.Store(a + 16);
        t = Vector256.LoadUnsafe(ref quad, 5 * InterleavedStates);
        t.Store(a + 20);
        c0 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 6 * InterleavedStates);
        t.Store(a + 24);
        c1 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 7 * InterleavedStates);
        t.Store(a + 28);
        c2 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 8 * InterleavedStates);
        t.Store(a + 32);
        c3 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 9 * InterleavedStates);
        t.Store(a + 36);
        c4 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 10 * InterleavedStates);
        t.Store(a + 40);
        c0 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 11 * InterleavedStates);
        t.Store(a + 44);
        c1 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 12 * InterleavedStates);
        t.Store(a + 48);
        c2 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 13 * InterleavedStates);
        t.Store(a + 52);
        c3 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 14 * InterleavedStates);
        t.Store(a + 56);
        c4 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 15 * InterleavedStates);
        t.Store(a + 60);
        c0 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 16 * InterleavedStates);
        t.Store(a + 64);
        c1 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 17 * InterleavedStates);
        t.Store(a + 68);
        c2 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 18 * InterleavedStates);
        t.Store(a + 72);
        c3 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 19 * InterleavedStates);
        t.Store(a + 76);
        c4 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 20 * InterleavedStates);
        t.Store(a + 80);
        c0 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 21 * InterleavedStates);
        t.Store(a + 84);
        c1 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 22 * InterleavedStates);
        t.Store(a + 88);
        c2 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 23 * InterleavedStates);
        t.Store(a + 92);
        c3 ^= t;
        t = Vector256.LoadUnsafe(ref quad, 24 * InterleavedStates);
        t.Store(a + 96);
        c4 ^= t;

        for (int round = 0; round < ROUNDS; round += 2)
        {
            d0 = c4 ^ RotateLeftAvx2(c1, 1);
            d1 = c0 ^ RotateLeftAvx2(c2, 1);
            d2 = c1 ^ RotateLeftAvx2(c3, 1);
            d3 = c2 ^ RotateLeftAvx2(c4, 1);
            d4 = c3 ^ RotateLeftAvx2(c0, 1);
            b0 = Vector256.Load(a + 0) ^ d0;
            b1 = RotateLeftAvx2(Vector256.Load(a + 24) ^ d1, 44);
            b2 = RotateLeftAvx2(Vector256.Load(a + 48) ^ d2, 43);
            b3 = RotateLeftAvx2(Vector256.Load(a + 72) ^ d3, 21);
            b4 = RotateLeftAvx2(Vector256.Load(a + 96) ^ d4, 14);
            c0 = b0 ^ Avx2.AndNot(b1, b2) ^ Vector256.Create(Unsafe.Add(ref roundConstants, round));
            c0.Store(e + 0);
            c1 = b1 ^ Avx2.AndNot(b2, b3);
            c1.Store(e + 4);
            c2 = b2 ^ Avx2.AndNot(b3, b4);
            c2.Store(e + 8);
            c3 = b3 ^ Avx2.AndNot(b4, b0);
            c3.Store(e + 12);
            c4 = b4 ^ Avx2.AndNot(b0, b1);
            c4.Store(e + 16);
            b0 = RotateLeftAvx2(Vector256.Load(a + 12) ^ d3, 28);
            b1 = RotateLeftAvx2(Vector256.Load(a + 36) ^ d4, 20);
            b2 = RotateLeftAvx2(Vector256.Load(a + 40) ^ d0, 3);
            b3 = RotateLeftAvx2(Vector256.Load(a + 64) ^ d1, 45);
            b4 = RotateLeftAvx2(Vector256.Load(a + 88) ^ d2, 61);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(e + 20);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(e + 24);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(e + 28);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(e + 32);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(e + 36);
            c4 ^= t;
            b0 = RotateLeftAvx2(Vector256.Load(a + 4) ^ d1, 1);
            b1 = RotateLeftAvx2(Vector256.Load(a + 28) ^ d2, 6);
            b2 = RotateLeftAvx2(Vector256.Load(a + 52) ^ d3, 25);
            b3 = RotateLeftAvx2(Vector256.Load(a + 76) ^ d4, 8);
            b4 = RotateLeftAvx2(Vector256.Load(a + 80) ^ d0, 18);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(e + 40);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(e + 44);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(e + 48);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(e + 52);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(e + 56);
            c4 ^= t;
            b0 = RotateLeftAvx2(Vector256.Load(a + 16) ^ d4, 27);
            b1 = RotateLeftAvx2(Vector256.Load(a + 20) ^ d0, 36);
            b2 = RotateLeftAvx2(Vector256.Load(a + 44) ^ d1, 10);
            b3 = RotateLeftAvx2(Vector256.Load(a + 68) ^ d2, 15);
            b4 = RotateLeftAvx2(Vector256.Load(a + 92) ^ d3, 56);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(e + 60);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(e + 64);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(e + 68);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(e + 72);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(e + 76);
            c4 ^= t;
            b0 = RotateLeftAvx2(Vector256.Load(a + 8) ^ d2, 62);
            b1 = RotateLeftAvx2(Vector256.Load(a + 32) ^ d3, 55);
            b2 = RotateLeftAvx2(Vector256.Load(a + 56) ^ d4, 39);
            b3 = RotateLeftAvx2(Vector256.Load(a + 60) ^ d0, 41);
            b4 = RotateLeftAvx2(Vector256.Load(a + 84) ^ d1, 2);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(e + 80);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(e + 84);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(e + 88);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(e + 92);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(e + 96);
            c4 ^= t;
            d0 = c4 ^ RotateLeftAvx2(c1, 1);
            d1 = c0 ^ RotateLeftAvx2(c2, 1);
            d2 = c1 ^ RotateLeftAvx2(c3, 1);
            d3 = c2 ^ RotateLeftAvx2(c4, 1);
            d4 = c3 ^ RotateLeftAvx2(c0, 1);
            b0 = Vector256.Load(e + 0) ^ d0;
            b1 = RotateLeftAvx2(Vector256.Load(e + 24) ^ d1, 44);
            b2 = RotateLeftAvx2(Vector256.Load(e + 48) ^ d2, 43);
            b3 = RotateLeftAvx2(Vector256.Load(e + 72) ^ d3, 21);
            b4 = RotateLeftAvx2(Vector256.Load(e + 96) ^ d4, 14);
            c0 = b0 ^ Avx2.AndNot(b1, b2) ^ Vector256.Create(Unsafe.Add(ref roundConstants, round + 1));
            c0.Store(a + 0);
            c1 = b1 ^ Avx2.AndNot(b2, b3);
            c1.Store(a + 4);
            c2 = b2 ^ Avx2.AndNot(b3, b4);
            c2.Store(a + 8);
            c3 = b3 ^ Avx2.AndNot(b4, b0);
            c3.Store(a + 12);
            c4 = b4 ^ Avx2.AndNot(b0, b1);
            c4.Store(a + 16);
            b0 = RotateLeftAvx2(Vector256.Load(e + 12) ^ d3, 28);
            b1 = RotateLeftAvx2(Vector256.Load(e + 36) ^ d4, 20);
            b2 = RotateLeftAvx2(Vector256.Load(e + 40) ^ d0, 3);
            b3 = RotateLeftAvx2(Vector256.Load(e + 64) ^ d1, 45);
            b4 = RotateLeftAvx2(Vector256.Load(e + 88) ^ d2, 61);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(a + 20);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(a + 24);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(a + 28);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(a + 32);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(a + 36);
            c4 ^= t;
            b0 = RotateLeftAvx2(Vector256.Load(e + 4) ^ d1, 1);
            b1 = RotateLeftAvx2(Vector256.Load(e + 28) ^ d2, 6);
            b2 = RotateLeftAvx2(Vector256.Load(e + 52) ^ d3, 25);
            b3 = RotateLeftAvx2(Vector256.Load(e + 76) ^ d4, 8);
            b4 = RotateLeftAvx2(Vector256.Load(e + 80) ^ d0, 18);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(a + 40);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(a + 44);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(a + 48);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(a + 52);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(a + 56);
            c4 ^= t;
            b0 = RotateLeftAvx2(Vector256.Load(e + 16) ^ d4, 27);
            b1 = RotateLeftAvx2(Vector256.Load(e + 20) ^ d0, 36);
            b2 = RotateLeftAvx2(Vector256.Load(e + 44) ^ d1, 10);
            b3 = RotateLeftAvx2(Vector256.Load(e + 68) ^ d2, 15);
            b4 = RotateLeftAvx2(Vector256.Load(e + 92) ^ d3, 56);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(a + 60);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(a + 64);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(a + 68);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(a + 72);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(a + 76);
            c4 ^= t;
            b0 = RotateLeftAvx2(Vector256.Load(e + 8) ^ d2, 62);
            b1 = RotateLeftAvx2(Vector256.Load(e + 32) ^ d3, 55);
            b2 = RotateLeftAvx2(Vector256.Load(e + 56) ^ d4, 39);
            b3 = RotateLeftAvx2(Vector256.Load(e + 60) ^ d0, 41);
            b4 = RotateLeftAvx2(Vector256.Load(e + 84) ^ d1, 2);
            t = b0 ^ Avx2.AndNot(b1, b2);
            t.Store(a + 80);
            c0 ^= t;
            t = b1 ^ Avx2.AndNot(b2, b3);
            t.Store(a + 84);
            c1 ^= t;
            t = b2 ^ Avx2.AndNot(b3, b4);
            t.Store(a + 88);
            c2 ^= t;
            t = b3 ^ Avx2.AndNot(b4, b0);
            t.Store(a + 92);
            c3 ^= t;
            t = b4 ^ Avx2.AndNot(b0, b1);
            t.Store(a + 96);
            c4 ^= t;
        }

        Vector256<ulong> permuted = Vector256.LessThan(Vector256<ulong>.Indices, Vector256.Create((ulong)used));
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 0), ref quad, 0 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 4), ref quad, 1 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 8), ref quad, 2 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 12), ref quad, 3 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 16), ref quad, 4 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 20), ref quad, 5 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 24), ref quad, 6 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 28), ref quad, 7 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 32), ref quad, 8 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 36), ref quad, 9 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 40), ref quad, 10 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 44), ref quad, 11 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 48), ref quad, 12 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 52), ref quad, 13 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 56), ref quad, 14 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 60), ref quad, 15 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 64), ref quad, 16 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 68), ref quad, 17 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 72), ref quad, 18 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 76), ref quad, 19 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 80), ref quad, 20 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 84), ref quad, 21 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 88), ref quad, 22 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 92), ref quad, 23 * InterleavedStates, permuted);
        StoreInterleavedQuad<TAll>(Vector256.Load(a + 96), ref quad, 24 * InterleavedStates, permuted);
    }

    /// <remarks>Rotations by whole bytes are one byte shuffle; the rest are a shift pair and an or.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> RotateLeftAvx2(Vector256<ulong> value, [ConstantExpected] byte count) => count switch
    {
        8 => Avx2.Shuffle(value.AsByte(), Vector256.Create(0x0605040302010007UL, 0x0E0D0C0B0A09080FUL, 0x0605040302010007UL, 0x0E0D0C0B0A09080FUL).AsByte()).AsUInt64(),
        56 => Avx2.Shuffle(value.AsByte(), Vector256.Create(0x0007060504030201UL, 0x080F0E0D0C0B0A09UL, 0x0007060504030201UL, 0x080F0E0D0C0B0A09UL).AsByte()).AsUInt64(),
        _ => (value << count) | (value >> (64 - count)),
    };

    /// <remarks>A blend with the old lanes rather than <c>vpmaskmovq</c>, whose store form is slow on AMD cores.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreInterleavedQuad<TAll>(Vector256<ulong> lane, ref ulong quad, nuint offset, Vector256<ulong> permuted) where TAll : struct, IFlag
    {
        if (TAll.IsActive) lane.StoreUnsafe(ref quad, offset);
        else Vector256.ConditionalSelect(permuted, lane, Vector256.LoadUnsafe(ref quad, offset)).StoreUnsafe(ref quad, offset);
    }

    /// <remarks>
    /// AVX-512 rotates a 64-bit lane in one instruction; without it the rotate costs a shift pair
    /// plus an or. The check folds at JIT time, so the unused arm is never emitted.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> RotateLeft4(Vector256<ulong> value, [ConstantExpected] byte count) =>
        Avx512F.VL.IsSupported
            ? Avx512F.VL.RotateLeft(value, count)
            : (value << count) | (value >> (64 - count));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    // Offsets select the same rate lane in each of the four padded messages.
    private static unsafe Vector256<ulong> GatherRateLane4(byte* input, int lane, Vector256<long> offsets) =>
        Avx2.GatherVector256((ulong*)(input + lane * sizeof(ulong)), offsets, 8);

    /// <summary>Loads rate lanes <paramref name="lane"/> and <paramref name="lane"/> + 1 of four messages <paramref name="stride"/> bytes apart.</summary>
    /// <remarks>
    /// Two 16-byte loads per message pair and an unpack transpose the lanes, avoiding <c>vpgatherqq</c>,
    /// which some cores (e.g. Zen 2) run as microcode.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector256<ulong> Low, Vector256<ulong> High) LoadRateLanePair4(ref byte input, int stride, int lane)
    {
        ref byte first = ref Unsafe.Add(ref input, lane * sizeof(ulong));
        Vector256<ulong> messages02 = Vector256.Create(
            Vector128.LoadUnsafe(ref first).AsUInt64(),
            Vector128.LoadUnsafe(ref Unsafe.Add(ref first, 2 * stride)).AsUInt64());
        Vector256<ulong> messages13 = Vector256.Create(
            Vector128.LoadUnsafe(ref Unsafe.Add(ref first, stride)).AsUInt64(),
            Vector128.LoadUnsafe(ref Unsafe.Add(ref first, 3 * stride)).AsUInt64());
        return (Avx2.UnpackLow(messages02, messages13), Avx2.UnpackHigh(messages02, messages13));
    }

    /// <summary>Transposes the first four state lanes so each message's 32-byte digest is stored with one vector write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreHashes4(ref byte output,
        Vector256<ulong> a0, Vector256<ulong> a1, Vector256<ulong> a2, Vector256<ulong> a3)
    {
        Vector256<ulong> even01 = Avx2.UnpackLow(a0, a1);
        Vector256<ulong> odd01 = Avx2.UnpackHigh(a0, a1);
        Vector256<ulong> even23 = Avx2.UnpackLow(a2, a3);
        Vector256<ulong> odd23 = Avx2.UnpackHigh(a2, a3);
        ref ulong destination = ref Unsafe.As<byte, ulong>(ref output);
        Avx2.Permute2x128(even01, even23, 0x20).StoreUnsafe(ref destination, 0);
        Avx2.Permute2x128(odd01, odd23, 0x20).StoreUnsafe(ref destination, 4);
        Avx2.Permute2x128(even01, even23, 0x31).StoreUnsafe(ref destination, 8);
        Avx2.Permute2x128(odd01, odd23, 0x31).StoreUnsafe(ref destination, 12);
    }
}
