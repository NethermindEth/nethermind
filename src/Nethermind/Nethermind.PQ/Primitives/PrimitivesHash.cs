// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Primitives;

/// <summary>
/// The batched hashing of the module. Everything is Keccak-256 over a prefix, a 16-byte tweak and a message that
/// consists of whole lanes, so that the eight states of <see cref="KeccakF1600.PermuteX8"/> are filled directly,
/// lane by lane, from arrays of <c>ulong</c> without going through byte buffers.
/// </summary>
internal static class PrimitivesHash
{
    private const int RateLanes = Keccak.Rate256 / 8;

    /// <summary>
    /// Hashes up to eight messages <c>prefix || T || message</c> (Keccak-256, the result cut to <paramref name="outputLanes"/>
    /// lanes). Item k has the tweak (t0[k], t1[k]) and the message at <c>message + k * stride</c>; the result goes to
    /// <c>output + k * outputStride</c>. Output may overlap the messages (the results are written after all input is read).
    /// </summary>
    [SkipLocalsInit]
    internal static void HashX8(ReadOnlySpan<ulong> prefix, ReadOnlySpan<ulong> t0, ReadOnlySpan<ulong> t1,
        ref ulong message, int stride, int messageLanes, ref ulong output, int outputStride, int outputLanes, int count)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        state.Clear();
        ref ulong s = ref MemoryMarshal.GetReference(state);
        Span<int> slot = stackalloc int[8];
        for (int k = 0; k < 8; k++) slot[k] = Math.Min(k, count - 1);
        int prefixLanes = prefix.Length, total = prefixLanes + 2 + messageLanes, q = 0, pos = 0;
        for (; ; )
        {
            for (; q < total && pos < RateLanes; q++, pos++)
            {
                ref ulong lane = ref Unsafe.Add(ref s, 8 * pos);
                if (q < prefixLanes)
                {
                    ulong v = prefix[q];
                    for (int k = 0; k < 8; k++) Unsafe.Add(ref lane, k) ^= v;
                }
                else if (q == prefixLanes)
                {
                    for (int k = 0; k < 8; k++) Unsafe.Add(ref lane, k) ^= t0[slot[k]];
                }
                else if (q == prefixLanes + 1)
                {
                    for (int k = 0; k < 8; k++) Unsafe.Add(ref lane, k) ^= t1[slot[k]];
                }
                else
                {
                    int m = q - prefixLanes - 2;
                    for (int k = 0; k < 8; k++) Unsafe.Add(ref lane, k) ^= Unsafe.Add(ref message, slot[k] * stride + m);
                }
            }
            if (pos == RateLanes)
            {
                KeccakF1600.PermuteX8(ref s);
                pos = 0;
            }
            if (q == total) break;
        }
        // Padding: the suffix byte 0x01 is a whole lane because the input is whole lanes, the closing bit is in the last lane of the rate.
        for (int k = 0; k < 8; k++)
        {
            Unsafe.Add(ref s, 8 * pos + k) ^= 1UL;
            Unsafe.Add(ref s, 8 * (RateLanes - 1) + k) ^= 1UL << 63;
        }
        KeccakF1600.PermuteX8(ref s);
        for (int k = 0; k < count; k++)
            for (int j = 0; j < outputLanes; j++)
                Unsafe.Add(ref output, k * outputStride + j) = Unsafe.Add(ref s, 8 * j + k);
    }

    /// <summary>Hashes any number of messages, eight at a time; see <see cref="HashX8"/>. Item i has tweak (t0[i], t1[i]).</summary>
    internal static void HashMany(ReadOnlySpan<ulong> prefix, ReadOnlySpan<ulong> t0, ReadOnlySpan<ulong> t1,
        ref ulong message, int stride, int messageLanes, ref ulong output, int outputStride, int outputLanes, int count)
    {
        for (int i = 0; i < count; i += 8)
            HashX8(prefix, t0[i..], t1[i..], ref Unsafe.Add(ref message, i * stride), stride, messageLanes,
                ref Unsafe.Add(ref output, i * outputStride), outputStride, outputLanes, Math.Min(8, count - i));
    }

    /// <summary>
    /// Walks hash chains. Job j starts at <c>values[j * n]</c> (n lanes), has the tweak (t0[j], t1[j]) and takes steps[j]
    /// steps; after each step t1[j] grows by <paramref name="positionStep"/> (1 &lt;&lt; 32 raises the position in the tweak,
    /// 0 keeps the tweak, the plain iterated hash). The scheduler keeps eight jobs in the eight slots of the permutation and
    /// gives a slot the next job as soon as its job is done, so chains of different lengths still fill the slots.
    /// The results replace the starting values.
    /// </summary>
    [SkipLocalsInit]
    internal static void RunChains(PrimitivesContext context, Span<ulong> values, Span<ulong> t0, Span<ulong> t1, Span<int> steps, int count, ulong positionStep)
    {
        int n = context.NLanes, prefixLanes = context.Prefix.Length, messageStart = prefixLanes + 2, padLane = messageStart + n;
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes], template = stackalloc ulong[8 * KeccakF1600.Lanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        // The part of the input that is the same in every round: the public parameter, the padding, zeros elsewhere.
        template.Clear();
        for (int i = 0; i < prefixLanes; i++)
            for (int k = 0; k < 8; k++) template[8 * i + k] = context.Prefix[i];
        for (int k = 0; k < 8; k++)
        {
            template[8 * padLane + k] = 1UL;
            template[8 * (RateLanes - 1) + k] = 1UL << 63;
        }
        ref ulong v = ref MemoryMarshal.GetReference(values);
        ref ulong t0r = ref MemoryMarshal.GetReference(t0), t1r = ref MemoryMarshal.GetReference(t1);
        ref int stepsRef = ref MemoryMarshal.GetReference(steps);
        if (values.Length < count * n || t0.Length < count || t1.Length < count || steps.Length < count) throw new ArgumentException("The job arrays are too short.");
        Span<int> job = stackalloc int[8];
        int next = 0, active = 0;
        for (int k = 0; k < 8; k++)
        {
            while (next < count && steps[next] <= 0) next++;
            job[k] = next < count ? next++ : -1;
            if (job[k] >= 0) active++;
        }
        while (active > 0)
        {
            template.CopyTo(state);
            for (int k = 0; k < 8; k++)
            {
                int j = job[k];
                if (j < 0) continue;
                Unsafe.Add(ref s, 8 * prefixLanes + k) = Unsafe.Add(ref t0r, j);
                Unsafe.Add(ref s, 8 * (prefixLanes + 1) + k) = Unsafe.Add(ref t1r, j);
                for (int m = 0; m < n; m++) Unsafe.Add(ref s, 8 * (messageStart + m) + k) = Unsafe.Add(ref v, j * n + m);
            }
            KeccakF1600.PermuteX8(ref s);
            for (int k = 0; k < 8; k++)
            {
                int j = job[k];
                if (j < 0) continue;
                for (int m = 0; m < n; m++) Unsafe.Add(ref v, j * n + m) = Unsafe.Add(ref s, 8 * m + k);
                Unsafe.Add(ref t1r, j) += positionStep;
                if (--Unsafe.Add(ref stepsRef, j) > 0) continue;
                while (next < count && Unsafe.Add(ref stepsRef, next) <= 0) next++;
                if (next < count) job[k] = next++;
                else { job[k] = -1; active--; }
            }
        }
    }

    /// <summary>
    /// Reduces <paramref name="count"/> nodes (n lanes each, in place) to one with a binary tree of hashes; an odd node at the end of
    /// a level moves up unchanged (the L-tree of XMSS). The node at level l and position m is
    /// <c>Th(P, T(kind, l, chain, tree, key, m), left || right)</c>. The root is left in the first n lanes.
    /// </summary>
    internal static void Reduce(PrimitivesContext context, byte kind, uint tree, uint key, ushort chain, Span<ulong> nodes, int count)
    {
        int n = context.NLanes;
        Span<ulong> t0 = stackalloc ulong[8], t1 = stackalloc ulong[8];
        for (byte level = 1; count > 1; level++)
        {
            int pairs = count >> 1;
            for (int m = 0; m < pairs; m += 8)
            {
                int c = Math.Min(8, pairs - m);
                for (int k = 0; k < c; k++)
                {
                    t0[k] = Tweak.T0(kind, level, chain, tree);
                    t1[k] = Tweak.T1(key, (uint)(m + k));
                }
                HashX8(context.Prefix, t0, t1, ref nodes[2 * m * n], 2 * n, 2 * n, ref nodes[m * n], n, n, c);
            }
            if ((count & 1) != 0) nodes.Slice((count - 1) * n, n).CopyTo(nodes[(pairs * n)..]);
            count = pairs + (count & 1);
        }
    }

    /// <summary>
    /// One level of a forest of binary trees stored level by level: <paramref name="total"/> = trees * 2^shift parents are the
    /// hashes of the pairs in <paramref name="source"/>. Parent f belongs to tree <c>firstTree + (f &gt;&gt; shift)</c> and has
    /// position <c>f &amp; (2^shift - 1)</c> in its level.
    /// </summary>
    internal static void NodeLevel(PrimitivesContext context, byte kind, byte level, uint tree, uint key, uint firstTree, int shift, int total,
        ref ulong source, ref ulong destination)
    {
        int n = context.NLanes, mask = (1 << shift) - 1;
        Span<ulong> t0 = stackalloc ulong[8], t1 = stackalloc ulong[8];
        for (int i = 0; i < total; i += 8)
        {
            int c = Math.Min(8, total - i);
            for (int k = 0; k < c; k++)
            {
                int f = i + k;
                t0[k] = Tweak.T0(kind, level, (ushort)(firstTree + (uint)(f >> shift)), tree);
                t1[k] = Tweak.T1(key, (uint)(f & mask));
            }
            HashX8(context.Prefix, t0, t1, ref Unsafe.Add(ref source, 2 * i * n), 2 * n, 2 * n, ref Unsafe.Add(ref destination, i * n), n, n, c);
        }
    }

    /// <summary>
    /// The leaves of a forest: leaf f of the level is <c>Th(P, T(leafKind, 0, tree number, ..., position), PRF(seed, T(secretKind, ...)))</c>.
    /// With <paramref name="secrets"/> set the leaves are the secret values themselves (the PRF output only).
    /// </summary>
    internal static void LeafLevel(PrimitivesContext context, ReadOnlySpan<ulong> seed, byte secretKind, byte leafKind, uint tree, uint key, uint firstTree,
        int shift, int total, ref ulong destination, bool secrets = false)
    {
        int n = context.NLanes, mask = (1 << shift) - 1;
        Span<ulong> t0 = stackalloc ulong[8], t1 = stackalloc ulong[8];
        for (int i = 0; i < total; i += 8)
        {
            int c = Math.Min(8, total - i);
            for (int k = 0; k < c; k++)
            {
                int f = i + k;
                t0[k] = Tweak.T0(secretKind, 0, (ushort)(firstTree + (uint)(f >> shift)), tree);
                t1[k] = Tweak.T1(key, (uint)(f & mask));
            }
            ref ulong target = ref Unsafe.Add(ref destination, i * n);
            HashX8(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref target, n, n, c);
            if (secrets) continue;
            for (int k = 0; k < c; k++) t0[k] = Tweak.T0(leafKind, 0, (ushort)(firstTree + (uint)((i + k) >> shift)), tree);
            HashX8(context.Prefix, t0, t1, ref target, n, n, ref target, n, n, c);
        }
    }

    /// <summary>
    /// The digest of a message for the key at <paramref name="address"/>: block b of 32 bytes is
    /// <c>Keccak-256(P || T(Message, ..., position b) || randomizer || message)</c>; as many blocks as the digest needs.
    /// </summary>
    internal static void MessageDigest(PrimitivesContext context, KeyAddress address, ReadOnlySpan<byte> randomizer, ReadOnlySpan<byte> message, Span<byte> digest)
    {
        Span<byte> tweak = stackalloc byte[16], block = stackalloc byte[32];
        for (int b = 0, offset = 0; offset < digest.Length; b++, offset += 32)
        {
            Tweak.Write(tweak, Tweak.Message, 0, 0, address.Tree, address.Index, (uint)b);
            Keccak256Of(context.PublicParameter, tweak, randomizer, message, block);
            block[..Math.Min(32, digest.Length - offset)].CopyTo(digest[offset..]);
        }
    }

    /// <summary>Keccak-256 of the concatenation of four pieces; the 32-byte result goes to <paramref name="output"/>.</summary>
    /// <remarks>The pieces are absorbed one after another: their lengths are never added, so they can add up to more than an array holds.</remarks>
    internal static void Keccak256Of(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third, ReadOnlySpan<byte> fourth, Span<byte> output)
    {
        KeccakSponge sponge = new(Keccak.Rate256, Keccak.KeccakSuffix);
        sponge.Absorb(first);
        sponge.Absorb(second);
        sponge.Absorb(third);
        sponge.Absorb(fourth);
        sponge.Squeeze(output[..32]);
        sponge.Clear();
    }

    /// <summary>
    /// The digests of one message under eight randomizers (16 bytes each, one after another in <paramref name="randomizers"/>);
    /// digest k of <paramref name="digestLength"/> bytes goes to <c>digests[k * digestLength]</c>.
    /// </summary>
    /// <remarks>
    /// The eight inputs differ in the randomizer only, and what stands before the message is whole lanes. So a lane of
    /// the message has the same place in all eight states and is read once for them: the message is not copied, and
    /// its length has no limit.
    /// </remarks>
    /// <param name="randomizerLength">The length of one randomizer, a multiple of 8, so that the message starts at a lane.</param>
    [SkipLocalsInit]
    internal static void MessageDigestX8(PrimitivesContext context, KeyAddress address, ReadOnlySpan<byte> randomizers, int randomizerLength,
        ReadOnlySpan<byte> message, int digestLength, Span<byte> digests)
    {
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        Span<byte> block = stackalloc byte[32];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ulong t0 = Tweak.T0(Tweak.Message, 0, 0, address.Tree);
        for (int b = 0, offset = 0; offset < digestLength; b++, offset += 32)
        {
            state.Clear();
            int pos = 0;
            foreach (ulong lane in context.Prefix) AbsorbLaneX8(ref s, ref pos, lane);
            AbsorbLaneX8(ref s, ref pos, t0);
            AbsorbLaneX8(ref s, ref pos, Tweak.T1(address.Index, (uint)b));
            for (int i = 0; i < randomizerLength; i += 8)
            {
                for (int k = 0; k < 8; k++) Unsafe.Add(ref s, 8 * pos + k) ^= BinaryPrimitives.ReadUInt64LittleEndian(randomizers[(k * randomizerLength + i)..]);
                NextLaneX8(ref s, ref pos);
            }
            ReadOnlySpan<byte> rest = message;
            for (; rest.Length >= 8; rest = rest[8..]) AbsorbLaneX8(ref s, ref pos, BinaryPrimitives.ReadUInt64LittleEndian(rest));
            // Padding: the suffix byte follows the last bytes of the message in their lane, the closing bit is in the last lane of the rate.
            ulong last = Keccak.KeccakSuffix;
            for (int j = rest.Length - 1; j >= 0; j--) last = last << 8 | rest[j];
            XorLaneX8(ref Unsafe.Add(ref s, 8 * pos), last);
            XorLaneX8(ref Unsafe.Add(ref s, 8 * (RateLanes - 1)), 1UL << 63);
            KeccakF1600.PermuteX8First4(ref s);
            int take = Math.Min(32, digestLength - offset);
            for (int k = 0; k < 8; k++)
            {
                for (int j = 0; j < 4; j++) BinaryPrimitives.WriteUInt64LittleEndian(block[(8 * j)..], Unsafe.Add(ref s, 8 * j + k));
                block[..take].CopyTo(digests.Slice(k * digestLength + offset, take));
            }
        }
    }

    /// <summary>Adds one lane to all eight states at lane <paramref name="pos"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AbsorbLaneX8(ref ulong s, ref int pos, ulong lane)
    {
        XorLaneX8(ref Unsafe.Add(ref s, 8 * pos), lane);
        NextLaneX8(ref s, ref pos);
    }

    /// <summary>Adds one lane to a lane of all eight states; <paramref name="target"/> is that lane of the first state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void XorLaneX8(ref ulong target, ulong lane)
    {
        if (Vector512.IsHardwareAccelerated) (Vector512.LoadUnsafe(ref target) ^ Vector512.Create(lane)).StoreUnsafe(ref target);
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> v = Vector256.Create(lane);
            (Vector256.LoadUnsafe(ref target) ^ v).StoreUnsafe(ref target);
            (Vector256.LoadUnsafe(ref target, 4) ^ v).StoreUnsafe(ref target, 4);
        }
        else for (int k = 0; k < 8; k++) Unsafe.Add(ref target, k) ^= lane;
    }

    /// <summary>Moves to the next lane of the eight states, after a permutation when the rate is full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NextLaneX8(ref ulong s, ref int pos)
    {
        if (++pos < RateLanes) return;
        KeccakF1600.PermuteX8(ref s);
        pos = 0;
    }

    /// <summary>Reads <paramref name="width"/> bits (at most 24) starting at bit <paramref name="bit"/> of the bytes, most significant bit first.</summary>
    internal static int ReadBits(ReadOnlySpan<byte> bytes, int bit, int width)
    {
        int value = 0;
        if (width == 8 && (bit & 7) == 0) return bytes[bit >> 3];
        for (int i = 0; i < width; i++, bit++) value = value << 1 | bytes[bit >> 3] >> (7 - (bit & 7)) & 1;
        return value;
    }

    /// <summary>Cuts the digest into <paramref name="digits"/>.Length digits of <paramref name="bits"/> bits, the first digit from the top bits of byte 0.</summary>
    internal static void ExtractDigits(ReadOnlySpan<byte> digest, int bits, Span<int> digits)
    {
        for (int i = 0; i < digits.Length; i++) digits[i] = ReadBits(digest, i * bits, bits);
    }

    private static readonly byte[][] ByteSums = BuildByteSums();

    private static byte[][] BuildByteSums()
    {
        byte[][] tables = new byte[9][];
        foreach (int bits in new[] { 1, 2, 4, 8 })
        {
            byte[] table = new byte[256];
            for (int b = 0; b < 256; b++)
                for (int shift = 0; shift < 8; shift += bits) table[b] += (byte)(b >> shift & (1 << bits) - 1);
            tables[bits] = table;
        }
        return tables;
    }

    /// <summary>The sum of the first <paramref name="count"/> digits of <paramref name="bits"/> bits of the digest.</summary>
    internal static int DigitSum(ReadOnlySpan<byte> digest, int bits, int count)
    {
        int sum = 0, done = 0;
        if (ByteSums[bits] is { } table)
        {
            int bytes = count * bits >> 3;
            for (int i = 0; i < bytes; i++) sum += table[digest[i]];
            done = bytes * 8 / bits;
        }
        for (; done < count; done++) sum += ReadBits(digest, done * bits, bits);
        return sum;
    }
}
