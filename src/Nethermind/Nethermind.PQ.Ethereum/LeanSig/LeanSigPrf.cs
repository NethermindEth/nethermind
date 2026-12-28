// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// The SHAKE128 pseudorandom function of the specification (prf.py): chain starts and signing randomness, each
/// field element taken from 16 bytes of output read big-endian and reduced modulo p. Both inputs fit in one
/// SHAKE128 block (61 and 93 bytes, rate 168) and both outputs too (128 and 112 bytes), so one Keccak-f[1600]
/// per call; eight calls run at once on <see cref="KeccakF1600.PermuteX8"/>, lanes filled directly.
/// </summary>
internal static class LeanSigPrf
{
    public const int KeyLength = 32;
    private const int RateLanes = Keccak.Rate128 / 8;

    /// <summary>The 16-byte domain separator of every call, followed by the sub-domain byte.</summary>
    private static ReadOnlySpan<byte> DomainSeparator => [0xae, 0xae, 0x22, 0xff, 0x00, 0x01, 0xfa, 0xff, 0x21, 0xaf, 0x12, 0x00, 0x01, 0x11, 0xff, 0x00];

    /// <summary>2^64 mod p.</summary>
    private const ulong TwoTo64ModP = (1UL << 63) % LeanSigField.P * 2 % LeanSigField.P;

    /// <summary>Reduces the big-endian 128-bit number in output bytes [16 f, 16 f + 16) modulo p.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Element(ulong laneHigh, ulong laneLow)
    {
        ulong high = BinaryPrimitives.ReverseEndianness(laneHigh) % LeanSigField.P;
        ulong low = BinaryPrimitives.ReverseEndianness(laneLow) % LeanSigField.P;
        return (uint)((high * TwoTo64ModP + low) % LeanSigField.P);
    }

    /// <summary>
    /// The chain starts of eight (epoch, chain) pairs: 8 field elements each, canonical, written to
    /// output[8 k + i] for pair k.
    /// </summary>
    [SkipLocalsInit]
    public static void ChainStartsX8(ReadOnlySpan<byte> key, ReadOnlySpan<uint> epochs, ReadOnlySpan<int> chains, Span<uint> output)
    {
        // Input: separator (16) || 0x00 || key (32) || epoch (4, big-endian) || chain (8, big-endian) = 61 bytes.
        Span<byte> block = stackalloc byte[Keccak.Rate128];
        Span<ulong> state = stackalloc ulong[KeccakF1600.Lanes * 8];
        state.Clear();
        for (int k = 0; k < 8; k++)
        {
            block.Clear();
            DomainSeparator.CopyTo(block);
            block[16] = 0x00;
            key.CopyTo(block[17..]);
            BinaryPrimitives.WriteUInt32BigEndian(block[49..], epochs[k]);
            BinaryPrimitives.WriteUInt64BigEndian(block[53..], (ulong)chains[k]);
            block[61] = Keccak.ShakeSuffix;
            block[Keccak.Rate128 - 1] |= 0x80;
            for (int lane = 0; lane < RateLanes; lane++) state[8 * lane + k] = BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * lane)..]);
        }
        KeccakF1600.PermuteX8(ref state[0]);
        Elements(state, 8, output, 8);
        block.Clear();
        state.Clear();
    }

    /// <summary>
    /// The signing randomness of eight attempt counters for one epoch and message: <paramref name="length"/>
    /// field elements each, canonical, written to output[length k + i].
    /// </summary>
    [SkipLocalsInit]
    public static void RandomnessX8(ReadOnlySpan<byte> key, uint epoch, ReadOnlySpan<byte> message, ulong firstCounter, int length, Span<uint> output)
    {
        // Input: separator (16) || 0x01 || key (32) || epoch (4) || message (32) || counter (8) = 93 bytes.
        Span<byte> block = stackalloc byte[Keccak.Rate128];
        Span<ulong> state = stackalloc ulong[KeccakF1600.Lanes * 8];
        state.Clear();
        block.Clear();
        DomainSeparator.CopyTo(block);
        block[16] = 0x01;
        key.CopyTo(block[17..]);
        BinaryPrimitives.WriteUInt32BigEndian(block[49..], epoch);
        message[..32].CopyTo(block[53..]);
        block[93] = Keccak.ShakeSuffix;
        block[Keccak.Rate128 - 1] = 0x80;
        // The eight inputs differ only in the counter (bytes 85..92, in lanes 10 and 11): fill the shared lanes once.
        for (int lane = 0; lane < RateLanes; lane++)
            state.Slice(8 * lane, 8).Fill(BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * lane)..]));
        for (int k = 0; k < 8; k++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(block[85..], firstCounter + (ulong)k);
            state[8 * 10 + k] = BinaryPrimitives.ReadUInt64LittleEndian(block[80..]);
            state[8 * 11 + k] = BinaryPrimitives.ReadUInt64LittleEndian(block[88..]);
        }
        KeccakF1600.PermuteX8(ref state[0]);
        Elements(state, length, output, length);
        block.Clear();
        state.Clear();
    }

    /// <summary>2^(32 (i + 1)) mod p: Montgomery-multiplying a word by it gives the word times 2^(32 i).</summary>
    private static readonly uint C0 = LeanSigField.PowPlain(2, 32), C1 = LeanSigField.PowPlain(2, 64), C2 = LeanSigField.PowPlain(2, 96), C3 = LeanSigField.PowPlain(2, 128);

    /// <summary>
    /// Field elements 0..count-1 of the eight outputs of a PermuteX8 state, element i of output k to
    /// output[stride k + i]. On AVX-512 the eight outputs go at once: the 128-bit big-endian number is split into
    /// four 32-bit words, each brought below p, and the words are weighted by 2^(32 i) with two Montgomery products.
    /// </summary>
    [SkipLocalsInit]
    private static void Elements(ReadOnlySpan<ulong> state, int count, Span<uint> output, int stride)
    {
        int i = 0;
        if (Avx512BW.IsSupported)
        {
            Vector512<byte> reverse = Vector512.Create((byte)7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8,
                7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8,
                7, 6, 5, 4, 3, 2, 1, 0, 15, 14, 13, 12, 11, 10, 9, 8);
            Vector512<uint> p = Vector512.Create(LeanSigField.P), mu = Vector512.Create(LeanSigField.Mu);
            Vector512<uint> c0 = Vector512.Create(C0), c1 = Vector512.Create(C1), c2 = Vector512.Create(C2), c3 = Vector512.Create(C3);
            Span<uint> values = stackalloc uint[8];
            ref ulong s = ref MemoryMarshal.GetReference(state);
            for (; i < count; i++)
            {
                Vector512<uint> high = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref s, (nuint)(16 * i)).AsByte(), reverse).AsUInt32();
                Vector512<uint> low = Avx512BW.Shuffle(Vector512.LoadUnsafe(ref s, (nuint)(16 * i + 8)).AsByte(), reverse).AsUInt32();
                high = Avx512F.Min(high, high - p);   // words below 2^32 < 3p: two folds bring them below p
                high = Avx512F.Min(high, high - p);
                low = Avx512F.Min(low, low - p);
                low = Avx512F.Min(low, low - p);
                // Per 64-bit lane: even word = bits 0..31 of the half, odd word = bits 32..63.
                Vector512<ulong> a = Avx512F.Multiply(high, c2) + Avx512F.Multiply(Avx512F.ShiftRightLogical(high.AsUInt64(), 32).AsUInt32(), c3);
                Vector512<ulong> b = Avx512F.Multiply(low, c0) + Avx512F.Multiply(Avx512F.ShiftRightLogical(low.AsUInt64(), 32).AsUInt32(), c1);
                Vector512<uint> ta = Avx512F.ShiftRightLogical(a - Avx512F.Multiply(Avx512F.Multiply(a.AsUInt32(), mu).AsUInt32(), p), 32).AsUInt32();
                Vector512<uint> tb = Avx512F.ShiftRightLogical(b - Avx512F.Multiply(Avx512F.Multiply(b.AsUInt32(), mu).AsUInt32(), p), 32).AsUInt32();
                ta = Avx512F.Min(ta, ta + p);   // upper halves are zero and stay zero
                tb = Avx512F.Min(tb, tb + p);
                Vector512<uint> sum = ta + tb;
                sum = Avx512F.Min(sum, sum - p);
                Avx512F.ConvertToVector256UInt32(sum.AsUInt64()).CopyTo(values);
                for (int k = 0; k < 8; k++) output[stride * k + i] = values[k];
            }
        }
        for (; i < count; i++)
            for (int k = 0; k < 8; k++)
                output[stride * k + i] = Element(state[8 * (2 * i) + k], state[8 * (2 * i + 1) + k]);
    }
}
