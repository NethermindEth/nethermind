// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT
// Vendored from NethermindEth/nethermind-pq; see PQ/README.md.

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincs;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsLanes;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>PK.seed and SK.seed as lanes (little-endian 64-bit words of their bytes).</summary>
internal struct KeySeeds
{
    internal ulong Pk0, Pk1, Sk0, Sk1, Sk2, Sk3;
}

/// <summary>
/// The hashing of leanSPHINCS on eight Keccak states at once, and on one state for the chains of dependent hashes
/// (<see cref="Compress"/>, <see cref="TreeFold"/>). Every method fills the lanes of the states directly; hash values
/// are kept as pairs of lanes. Generic over the permutation so that tests can pick the engine path or count
/// permutations at no cost to the public API.
/// </summary>
[SkipLocalsInit]
internal static partial class LeanSphincsEngine<TP> where TP : struct, ILeanSphincsPermuter
{
    private const int StateSize = 8 * KeccakLanes;
    private const int KeccakLanes = 25;

    /// <summary>The input of T_v in lanes: PK.seed, the address and 64 chain ends (1,072 bytes).</summary>
    internal const int TvWords = 6 + 2 * V;

    /// <summary>The input of T_k in lanes: PK.seed, the address and 24 FORS roots (432 bytes).</summary>
    internal const int TkWords = 6 + 2 * K;

    /// <summary>The first node of level z in a tree stored level by level from the leaves (2^(h+1) - 1 nodes).</summary>
    internal static int NodeOffset(int height, int z) => (1 << (height + 1)) - (1 << (height - z + 1));

    // ---------------------------------------------------------------- sponges

    /// <summary>
    /// Keccak-256 of a lane-aligned input of <paramref name="wordCount"/> lanes per state, the inputs kept lane by
    /// lane like the states (element 8 * word + k). The first output lanes are left in the states.
    /// </summary>
    internal static void Sponge(ref ulong s, ref ulong words, int wordCount, int used)
    {
        for (int lane = 0; lane < KeccakLanes; lane++) Broadcast(ref s, lane, 0);
        int w = 0;
        for (; wordCount - w >= RateLanes; w += RateLanes)
        {
            for (int j = 0; j < RateLanes; j++) XorLane(ref s, j, ref words, w + j);
            TP.Permute(ref s, used);
        }
        int rest = wordCount - w;
        for (int j = 0; j < rest; j++) XorLane(ref s, j, ref words, w + j);
        XorBroadcast(ref s, rest, 0x01);
        XorBroadcast(ref s, RateLanes - 1, Pad);
        TP.Permute(ref s, used);
    }

    /// <summary>
    /// T_l of one input: PK.seed, the address (lanes 2 to 5) and the hash values, a sponge on one state.
    /// </summary>
    internal static void Compress(ulong pk0, ulong pk1, ulong lane2, ulong lane3, ulong lane4, ReadOnlySpan<ulong> values, out ulong lo, out ulong hi)
    {
        Span<ulong> state = stackalloc ulong[KeccakLanes];
        Span<ulong> words = stackalloc ulong[TvWords];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        words[0] = pk0;
        words[1] = pk1;
        words[2] = lane2;
        words[3] = lane3;
        words[4] = lane4;
        words[5] = 0;
        values.CopyTo(words[6..]);
        int wordCount = 6 + values.Length, w = 0;
        state.Clear();
        for (; wordCount - w >= RateLanes; w += RateLanes)
        {
            for (int j = 0; j < RateLanes; j++) state[j] ^= words[w + j];
            TP.PermuteOne(ref s);
        }
        int rest = wordCount - w;
        for (int j = 0; j < rest; j++) state[j] ^= words[w + j];
        state[rest] ^= 0x01;
        state[RateLanes - 1] ^= Pad;
        TP.PermuteOne(ref s);
        lo = state[0];
        hi = state[1];
    }

    /// <summary>
    /// Keccak-256 of up to eight messages of the same length, shorter than one block, in one permutation; the
    /// 32-byte results one after another.
    /// </summary>
    internal static void HashBlocks(ReadOnlySpan<byte> inputs, int length, int count, Span<byte> outputs)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        Span<byte> block = stackalloc byte[8 * RateLanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        for (int k = 0; k < count; k++)
        {
            block.Clear();
            inputs.Slice(k * length, length).CopyTo(block);
            block[length] ^= 0x01;
            block[^1] ^= 0x80;
            for (int lane = 0; lane < RateLanes; lane++) state[8 * lane + k] = BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * lane)..]);
        }
        for (int lane = RateLanes; lane < KeccakLanes; lane++) Broadcast(ref s, lane, 0);
        TP.Permute(ref s, count);
        for (int k = 0; k < count; k++)
            for (int j = 0; j < 4; j++) BinaryPrimitives.WriteUInt64LittleEndian(outputs[(32 * k + 8 * j)..], state[8 * j + k]);
    }

    // ---------------------------------------------------------------- keys, randomizer, digest

    private static ReadOnlySpan<byte> Name => "leanSPHINCS"u8;

    /// <summary>PK.seed (16 bytes) and SK.prf (32 bytes) from SK.seed (Section 2, Keys).</summary>
    internal static void DeriveKeys(ReadOnlySpan<byte> skSeed, Span<byte> pkSeed, Span<byte> skPrf)
    {
        const int length = 11 + 32 + 1;
        Span<byte> inputs = stackalloc byte[2 * length];
        Span<byte> outputs = stackalloc byte[64];
        for (int b = 0; b < 2; b++)
        {
            Span<byte> input = inputs.Slice(b * length, length);
            Name.CopyTo(input);
            skSeed.CopyTo(input[11..]);
            input[43] = (byte)b;
        }
        HashBlocks(inputs, length, 2, outputs);
        outputs[..N].CopyTo(pkSeed);
        outputs[32..64].CopyTo(skPrf);
        CryptographicClear(inputs);
        CryptographicClear(outputs);
    }

    /// <summary>R = PRF_msg(SK.prf, PK.seed, M'), with M' the message framed as pure SLH-DSA under the context "leanSPHINCS".</summary>
    internal static void Randomizer(ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> pkSeed, ReadOnlySpan<byte> message, Span<byte> r)
    {
        const int length = 32 + N + 2 + 11 + 32;
        Span<byte> input = stackalloc byte[length];
        Span<byte> output = stackalloc byte[32];
        skPrf.CopyTo(input);
        pkSeed.CopyTo(input[32..]);
        input[48] = 0;
        input[49] = 11;
        Name.CopyTo(input[50..]);
        message.CopyTo(input[61..]);
        HashBlocks(input, length, 1, output);
        output[..N].CopyTo(r);
        CryptographicClear(input);
    }

    /// <summary>H_msg(R, PK.seed, PK.root, M): MGF1 on Keccak-256, two calls, the first 34 bytes.</summary>
    internal static void Digest(ReadOnlySpan<byte> r, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, Span<byte> digest)
    {
        const int length = 3 * N + 32 + 4;
        Span<byte> inputs = stackalloc byte[2 * length];
        Span<byte> outputs = stackalloc byte[64];
        for (int i = 0; i < 2; i++)
        {
            Span<byte> input = inputs.Slice(i * length, length);
            r.CopyTo(input);
            publicKey.CopyTo(input[N..]);
            message.CopyTo(input[(3 * N)..]);
            BinaryPrimitives.WriteUInt32BigEndian(input[(3 * N + 32)..], (uint)i);
        }
        HashBlocks(inputs, length, 2, outputs);
        outputs[..M].CopyTo(digest);
    }

    /// <summary>Splits the digest (FIPS 205 Algorithm 19): the FORS leaves s, then the index.</summary>
    internal static ulong SplitDigest(ReadOnlySpan<byte> g, Span<int> s)
    {
        // 30 bytes of md are six groups of 40 bits, four 10-bit values each, most significant first.
        for (int group = 0; group < 6; group++)
        {
            ulong bits = 0;
            for (int j = 0; j < 5; j++) bits = (bits << 8) | g[5 * group + j];
            for (int t = 0; t < 4; t++) s[4 * group + t] = (int)(bits >> (30 - 10 * t)) & ((1 << A) - 1);
        }
        ulong tree = (((ulong)g[30] << 16) | ((ulong)g[31] << 8) | g[32]) & ((1UL << (H - H0)) - 1);
        return (tree << H0) | g[33];
    }

    /// <summary>The key of layer l named by an index: its tree and its leaf.</summary>
    internal static (ulong Tree, uint Leaf) KeyAt(int layer, ulong idx)
    {
        int below = layer == 0 ? 0 : layer == 1 ? H0 : H0 + H1;
        return (idx >> (below + Height(layer)), (uint)(idx >> below) & ((1u << Height(layer)) - 1));
    }

    // ---------------------------------------------------------------- WOTS+C leaves and trees

    /// <summary>
    /// The Merkle leaves (WOTS+C public keys) of the keys <paramref name="e0"/> to e0 + 7 of tree
    /// <paramref name="tau"/> on layer <paramref name="layer"/>: 16 lanes, leaf k in lanes 2k and 2k + 1.
    /// The eight states run chain i of eight keys in lockstep, then T_v absorbs the eight inputs together.
    /// </summary>
    internal static void WotsLeavesX8(in KeySeeds sd, int layer, ulong tau, uint e0, Span<ulong> leaves)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        Span<ulong> words = stackalloc ulong[8 * TvWords];
        Span<ulong> keyPrf = stackalloc ulong[8];
        Span<ulong> keyChain = stackalloc ulong[8];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref ulong w = ref MemoryMarshal.GetReference(words);
        ulong a2 = Words((uint)layer, 0), a3 = TreeLane(tau);
        for (int k = 0; k < 8; k++)
        {
            keyPrf[k] = Words(5, e0 + (uint)k);             // WOTS_PRF, key pair e
            keyChain[k] = Words(0, e0 + (uint)k);           // WOTS_HASH, key pair e
            words[8 * 4 + k] = Words(1, e0 + (uint)k);      // WOTS_PK, key pair e
        }
        for (int i = 0; i < V; i++)
        {
            // C_{i,0} = PRF(PK.seed, SK.seed, enc(l, tau, 5, e, i, 0)): 80 bytes.
            Head(ref s, sd.Pk0, sd.Pk1, a2, a3);
            CopyLane(ref s, 4, ref MemoryMarshal.GetReference(keyPrf), 0);
            Broadcast(ref s, 5, Words((uint)i, 0));
            Broadcast(ref s, 6, sd.Sk0);
            Broadcast(ref s, 7, sd.Sk1);
            Broadcast(ref s, 8, sd.Sk2);
            Broadcast(ref s, 9, sd.Sk3);
            Broadcast(ref s, 10, 0x01);
            Tail(ref s, 11);
            TP.Permute(ref s, 8);
            for (uint mu = 0; mu < ChainEnd; mu++)
            {
                // C_{i,mu+1} = F(PK.seed, enc(l, tau, 0, e, i, mu), C_{i,mu}): 64 bytes.
                CopyLane(ref s, 6, ref s, 0);
                CopyLane(ref s, 7, ref s, 1);
                Head(ref s, sd.Pk0, sd.Pk1, a2, a3);
                CopyLane(ref s, 4, ref MemoryMarshal.GetReference(keyChain), 0);
                Broadcast(ref s, 5, Words((uint)i, mu));
                Broadcast(ref s, 8, 0x01);
                Tail(ref s, 9);
                TP.Permute(ref s, 8);
            }
            CopyLane(ref w, 6 + 2 * i, ref s, 0);
            CopyLane(ref w, 7 + 2 * i, ref s, 1);
        }
        Broadcast(ref w, 0, sd.Pk0);
        Broadcast(ref w, 1, sd.Pk1);
        Broadcast(ref w, 2, a2);
        Broadcast(ref w, 3, a3);
        Broadcast(ref w, 5, 0);
        Sponge(ref s, ref w, TvWords, 8);
        for (int k = 0; k < 8; k++)
        {
            leaves[2 * k] = state[k];
            leaves[2 * k + 1] = state[8 + k];
        }
    }

    /// <summary>
    /// The inner nodes of a tree whose leaves are in level 0 of <paramref name="nodes"/> (stored level by level,
    /// two lanes per node), eight nodes of a level at once. The address of node j at height z is lanes 2 to 4 as
    /// given and lane 5 = (z, (base0 >> z) + j): base0 = 0 for a hypertree tree, kappa 2^a for FORS tree kappa.
    /// </summary>
    internal static void TreeNodes(Span<ulong> nodes, int height, ulong pk0, ulong pk1, ulong lane2, ulong lane3, ulong lane4, uint base0)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref ulong n = ref MemoryMarshal.GetReference(nodes);
        int inOffset = 0;
        for (int z = 0; z < height; z++)
        {
            int parents = 1 << (height - z - 1);
            int outOffset = inOffset + 2 * parents;
            uint baseIndex = base0 >> (z + 1);
            for (int j0 = 0; j0 < parents; j0 += 8)
            {
                int used = Math.Min(8, parents - j0);
                Head(ref s, pk0, pk1, lane2, lane3);
                Broadcast(ref s, 4, lane4);
                Broadcast(ref s, 10, 0x01);
                Tail(ref s, 11);
                for (int k = 0; k < used; k++)
                {
                    int j = j0 + k;
                    ref ulong child = ref Unsafe.Add(ref n, 2 * (inOffset + 2 * j));
                    Unsafe.Add(ref s, 40 + k) = Words((uint)(z + 1), baseIndex + (uint)j);
                    Unsafe.Add(ref s, 48 + k) = child;
                    Unsafe.Add(ref s, 56 + k) = Unsafe.Add(ref child, 1);
                    Unsafe.Add(ref s, 64 + k) = Unsafe.Add(ref child, 2);
                    Unsafe.Add(ref s, 72 + k) = Unsafe.Add(ref child, 3);
                }
                TP.Permute(ref s, used);
                for (int k = 0; k < used; k++)
                {
                    ref ulong parent = ref Unsafe.Add(ref n, 2 * (outOffset + j0 + k));
                    parent = Unsafe.Add(ref s, k);
                    Unsafe.Add(ref parent, 1) = Unsafe.Add(ref s, 8 + k);
                }
            }
            inOffset = outOffset;
        }
    }

    /// <summary>Writes the authentication path of leaf e (h values, from the leaf up) from a stored tree.</summary>
    internal static void AuthPath(ReadOnlySpan<ulong> nodes, int height, uint e, Span<ulong> path)
    {
        for (int z = 0; z < height; z++)
        {
            int node = NodeOffset(height, z) + (int)((e >> z) ^ 1);
            path[2 * z] = nodes[2 * node];
            path[2 * z + 1] = nodes[2 * node + 1];
        }
    }

    /// <summary>
    /// FORS tree <paramref name="kappa"/> of the instance at bottom key (tau, e): all its nodes, its root and the
    /// opening of leaf <paramref name="leaf"/> (the secret, then the path from the leaf up: 22 lanes).
    /// </summary>
    internal static void ForsTree(in KeySeeds sd, ulong tau, uint e, int kappa, int leaf, Span<ulong> nodes, Span<ulong> opening, Span<ulong> root)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        Span<ulong> index = stackalloc ulong[8];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref ulong ix = ref MemoryMarshal.GetReference(index);
        ulong a3 = TreeLane(tau), prfType = Words(6, e), treeType = Words(3, e);
        uint base0 = (uint)kappa << A;
        int leafBatch = leaf & ~7, leafSlot = leaf & 7;
        for (int s0 = 0; s0 < 1 << A; s0 += 8)
        {
            for (int k = 0; k < 8; k++) index[k] = Words(0, base0 + (uint)(s0 + k));
            // sk = PRF(PK.seed, SK.seed, enc(0, tau, 6, e, 0, kappa 2^a + s)).
            Head(ref s, sd.Pk0, sd.Pk1, 0, a3);
            Broadcast(ref s, 4, prfType);
            CopyLane(ref s, 5, ref ix, 0);
            Broadcast(ref s, 6, sd.Sk0);
            Broadcast(ref s, 7, sd.Sk1);
            Broadcast(ref s, 8, sd.Sk2);
            Broadcast(ref s, 9, sd.Sk3);
            Broadcast(ref s, 10, 0x01);
            Tail(ref s, 11);
            TP.Permute(ref s, 8);
            if (s0 == leafBatch)
            {
                opening[0] = state[leafSlot];
                opening[1] = state[8 + leafSlot];
            }
            // Y_{0,s} = F(PK.seed, enc(0, tau, 3, e, 0, kappa 2^a + s), sk).
            CopyLane(ref s, 6, ref s, 0);
            CopyLane(ref s, 7, ref s, 1);
            Head(ref s, sd.Pk0, sd.Pk1, 0, a3);
            Broadcast(ref s, 4, treeType);
            CopyLane(ref s, 5, ref ix, 0);
            Broadcast(ref s, 8, 0x01);
            Tail(ref s, 9);
            TP.Permute(ref s, 8);
            for (int k = 0; k < 8; k++)
            {
                nodes[2 * (s0 + k)] = state[k];
                nodes[2 * (s0 + k) + 1] = state[8 + k];
            }
        }
        TreeNodes(nodes, A, sd.Pk0, sd.Pk1, 0, a3, treeType, base0);
        AuthPath(nodes, A, (uint)leaf, opening[2..]);
        int top = NodeOffset(A, A);
        root[0] = nodes[2 * top];
        root[1] = nodes[2 * top + 1];
    }

    // ---------------------------------------------------------------- WOTS+C encoding and chains

    /// <summary>
    /// The least counter c in [start, end) whose encoding Enc(K, M, c) is valid, eight counters per call, or -1.
    /// D, the hash of the valid encoding, is returned as two lanes. The key is (lane2, lane3, e).
    /// </summary>
    internal static long Grind(ulong pk0, ulong pk1, ulong lane2, ulong lane3, uint e, ulong m0, ulong m1, ulong start, ulong end, out ulong d0, out ulong d1)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ulong encType = Words(7, e);
        for (ulong c0 = start; c0 < end; c0 += 8)
        {
            // D = Th(PK.seed, enc(l, tau, 7, e, 0, 0), M || BE32(c)): 68 bytes, then the padding byte 0x01.
            Head(ref s, pk0, pk1, lane2, lane3);
            Broadcast(ref s, 4, encType);
            Broadcast(ref s, 5, 0);
            Broadcast(ref s, 6, m0);
            Broadcast(ref s, 7, m1);
            for (int k = 0; k < 8; k++) Unsafe.Add(ref s, 64 + k) = BinaryPrimitives.ReverseEndianness((uint)(c0 + (ulong)k)) | (1UL << 32);
            Tail(ref s, 9);
            TP.Permute(ref s, 0);
            uint mask = ValidEncodings(ref s, Target);
            ulong left = end - c0;
            if (left < 8) mask &= (1u << (int)left) - 1;
            if (mask != 0)
            {
                int k = BitOperations.TrailingZeroCount(mask);
                d0 = state[k];
                d1 = state[8 + k];
                TP.CountUseful((long)(c0 - start) + k + 1);
                return (long)(c0 + (ulong)k);
            }
        }
        TP.CountUseful((long)(end - start));
        d0 = d1 = 0;
        return -1;
    }

    /// <summary>The positions x_i = base_2b(D, 2, 64), most significant bits first.</summary>
    internal static void Digits(ulong d0, ulong d1, Span<sbyte> x)
    {
        for (int i = 0; i < V; i++)
        {
            int byteIndex = i >> 2;
            ulong b = (byteIndex < 8 ? d0 >> (8 * byteIndex) : d1 >> (8 * (byteIndex - 8))) & 0xFF;
            x[i] = (sbyte)((b >> (6 - 2 * (i & 3))) & 3);
        }
    }

    /// <summary>
    /// Advances the 64 chains of one key (lane2, lane3, e): chain i from position from[i] (-1: from the secret,
    /// starting with PRF) to position to[i]. Chains of different lengths share the eight states: a state takes
    /// the next chain as soon as its own is done, longest chains first. Values (two lanes per chain) are read at
    /// the start position and hold the end position afterwards.
    /// </summary>
    internal static void Chains(in KeySeeds sd, ulong lane2, ulong lane3, uint e, ReadOnlySpan<sbyte> from, ReadOnlySpan<sbyte> to, Span<ulong> values)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        Span<byte> order = stackalloc byte[V];
        Span<int> slotChain = stackalloc int[8];
        Span<int> slotPosition = stackalloc int[8];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        int jobs = 0;
        for (int length = ChainEnd + 1; length >= 1; length--)
            for (int i = 0; i < V; i++)
                if (to[i] - from[i] == length) order[jobs++] = (byte)i;
        ulong prfType = Words(5, e), hashType = Words(0, e);
        slotChain.Fill(-1);
        int next = 0;
        while (true)
        {
            int active = 0;
            for (int k = 0; k < 8; k++)
            {
                if (slotChain[k] < 0 && next < jobs)
                {
                    slotChain[k] = order[next++];
                    slotPosition[k] = from[slotChain[k]];
                }
                if (slotChain[k] >= 0) active++;
            }
            if (active == 0) break;
            Head(ref s, sd.Pk0, sd.Pk1, lane2, lane3);
            Tail(ref s, 11);
            for (int k = 0; k < 8; k++)
            {
                int i = slotChain[k];
                if (i < 0) continue;
                int mu = slotPosition[k];
                if (mu < 0)
                {
                    Unsafe.Add(ref s, 32 + k) = prfType;
                    Unsafe.Add(ref s, 40 + k) = Words((uint)i, 0);
                    Unsafe.Add(ref s, 48 + k) = sd.Sk0;
                    Unsafe.Add(ref s, 56 + k) = sd.Sk1;
                    Unsafe.Add(ref s, 64 + k) = sd.Sk2;
                    Unsafe.Add(ref s, 72 + k) = sd.Sk3;
                    Unsafe.Add(ref s, 80 + k) = 0x01;
                }
                else
                {
                    Unsafe.Add(ref s, 32 + k) = hashType;
                    Unsafe.Add(ref s, 40 + k) = Words((uint)i, (uint)mu);
                    Unsafe.Add(ref s, 48 + k) = values[2 * i];
                    Unsafe.Add(ref s, 56 + k) = values[2 * i + 1];
                    Unsafe.Add(ref s, 64 + k) = 0x01;
                    Unsafe.Add(ref s, 72 + k) = 0;
                    Unsafe.Add(ref s, 80 + k) = 0;
                }
            }
            TP.Permute(ref s, active);
            for (int k = 0; k < 8; k++)
            {
                int i = slotChain[k];
                if (i < 0) continue;
                values[2 * i] = state[k];
                values[2 * i + 1] = state[8 + k];
                if (++slotPosition[k] == to[i]) slotChain[k] = -1;
            }
        }
    }

    /// <summary>Tree.fold: the root of a hypertree tree from a leaf value and its path (bytes, from the leaf up).</summary>
    internal static void TreeFold(ulong pk0, ulong pk1, ulong lane2, ulong lane3, uint e, int height, ReadOnlySpan<byte> path, ref ulong q0, ref ulong q1)
    {
        Span<ulong> state = stackalloc ulong[KeccakLanes];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ulong nodeType = Words(2, 0);
        for (int z = 0; z < height; z++)
        {
            Read(path[(N * z)..], out ulong p0, out ulong p1);
            bool right = ((e >> z) & 1) != 0;
            state.Clear();
            state[0] = pk0;
            state[1] = pk1;
            state[2] = lane2;
            state[3] = lane3;
            state[4] = nodeType;
            state[5] = Words((uint)(z + 1), e >> (z + 1));
            state[6] = right ? p0 : q0;
            state[7] = right ? p1 : q1;
            state[8] = right ? q0 : p0;
            state[9] = right ? q1 : p1;
            state[10] = 0x01;
            state[RateLanes - 1] = Pad;
            TP.PermuteOne(ref s);
            q0 = state[0];
            q1 = state[1];
        }
    }

    // ---------------------------------------------------------------- verification

    /// <summary>
    /// Fors.recover for trees kappa0 to kappa0 + 7: each state hashes one tree's secret to its leaf and folds it to
    /// the root (11 permutations for eight trees). Writes the eight roots.
    /// </summary>
    private static void ForsRecoverX8(ulong pk0, ulong pk1, ulong tau, uint e, int kappa0, ReadOnlySpan<int> leaves, ReadOnlySpan<byte> opening, Span<ulong> roots)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        Span<ulong> q = stackalloc ulong[16];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ulong a3 = TreeLane(tau), treeType = Words(3, e);
        const int treeBytes = (1 + A) * N;
        Head(ref s, pk0, pk1, 0, a3);
        Broadcast(ref s, 4, treeType);
        Broadcast(ref s, 8, 0x01);
        Tail(ref s, 9);
        for (int k = 0; k < 8; k++)
        {
            int kappa = kappa0 + k;
            ReadOnlySpan<byte> secret = opening[(kappa * treeBytes)..];
            Unsafe.Add(ref s, 40 + k) = Words(0, ((uint)kappa << A) + (uint)leaves[kappa]);
            Unsafe.Add(ref s, 48 + k) = BinaryPrimitives.ReadUInt64LittleEndian(secret);
            Unsafe.Add(ref s, 56 + k) = BinaryPrimitives.ReadUInt64LittleEndian(secret[8..]);
        }
        TP.Permute(ref s, 8);
        for (int z = 0; z < A; z++)
        {
            state[..16].CopyTo(q);
            Head(ref s, pk0, pk1, 0, a3);
            Broadcast(ref s, 4, treeType);
            Broadcast(ref s, 10, 0x01);
            Tail(ref s, 11);
            for (int k = 0; k < 8; k++)
            {
                int kappa = kappa0 + k;
                uint position = ((uint)kappa << A) + (uint)leaves[kappa];
                ReadOnlySpan<byte> sibling = opening[(kappa * treeBytes + N + N * z)..];
                ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(sibling), p1 = BinaryPrimitives.ReadUInt64LittleEndian(sibling[8..]);
                ulong mask = 0UL - (ulong)((leaves[kappa] >> z) & 1); // all ones when the node is a right child
                Unsafe.Add(ref s, 40 + k) = Words((uint)(z + 1), position >> (z + 1));
                ulong swap0 = (p0 ^ q[k]) & mask, swap1 = (p1 ^ q[8 + k]) & mask;
                Unsafe.Add(ref s, 48 + k) = q[k] ^ swap0;
                Unsafe.Add(ref s, 56 + k) = q[8 + k] ^ swap1;
                Unsafe.Add(ref s, 64 + k) = p0 ^ swap0;
                Unsafe.Add(ref s, 72 + k) = p1 ^ swap1;
            }
            TP.Permute(ref s, 8);
        }
        for (int k = 0; k < 8; k++)
        {
            roots[2 * (kappa0 + k)] = state[k];
            roots[2 * (kappa0 + k) + 1] = state[8 + k];
        }
    }

    /// <summary>Ver(PK, M, sigma) of Section 6.3.</summary>
    internal static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || message.Length != MessageSize || signature.Length != SignatureSize) return false;
        KeySeeds sd = default;
        Read(publicKey, out sd.Pk0, out sd.Pk1);
        Read(publicKey[N..], out ulong root0, out ulong root1);

        // 1. idx and s from H_msg(R, PK.seed, PK.root, M).
        Span<byte> digest = stackalloc byte[M];
        Span<int> leaves = stackalloc int[K];
        Digest(signature[..N], publicKey, message, digest);
        ulong idx = SplitDigest(digest, leaves);

        // 2. M_0 = Fors.recover(idx, s, opening).
        (ulong tau0, uint e0) = KeyAt(0, idx);
        Span<ulong> roots = stackalloc ulong[2 * K];
        ReadOnlySpan<byte> opening = signature.Slice(N, ForsBytes);
        for (int kappa0 = 0; kappa0 < K; kappa0 += 8) ForsRecoverX8(sd.Pk0, sd.Pk1, tau0, e0, kappa0, leaves, opening, roots);
        Compress(sd.Pk0, sd.Pk1, 0, TreeLane(tau0), Words(4, e0), roots, out ulong m0, out ulong m1);

        // 3. Each layer: the WOTS+C leaf, then the root of its tree.
        Span<sbyte> from = stackalloc sbyte[V];
        Span<sbyte> to = stackalloc sbyte[V];
        Span<ulong> values = stackalloc ulong[2 * V];
        to.Fill(ChainEnd);
        for (int layer = 0; layer < D; layer++)
        {
            (ulong tau, uint e) = KeyAt(layer, idx);
            ulong a2 = Words((uint)layer, 0), a3 = TreeLane(tau);
            ReadOnlySpan<byte> part = signature[LayerOffset(layer)..];
            uint counter = BinaryPrimitives.ReadUInt32BigEndian(part);
            if (Grind(sd.Pk0, sd.Pk1, a2, a3, e, m0, m1, counter, counter + 1UL, out ulong d0, out ulong d1) < 0) return false;
            Digits(d0, d1, from);
            ReadValues(part.Slice(4, V * N), values);
            Chains(sd, a2, a3, e, from, to, values);
            Compress(sd.Pk0, sd.Pk1, a2, a3, Words(1, e), values, out m0, out m1);
            TreeFold(sd.Pk0, sd.Pk1, a2, a3, e, Height(layer), part.Slice(4 + V * N, Height(layer) * N), ref m0, ref m1);
        }

        // 4.
        return m0 == root0 && m1 == root1;
    }

    private static void CryptographicClear(Span<byte> bytes) => System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
}
