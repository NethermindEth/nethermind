// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Core;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The hashing of key generation and signing of <see cref="LeanSphincsN20"/>: the definitions of formal/Scheme/Spec.lean,
/// with independent hashes done eight at a time (<see cref="TweakableHashX8"/>, <see cref="Keccak.Shake256X8"/>).
/// </summary>
internal static class LeanSphincsN20Signer
{
    private const int SecretInput = Prefix + LeanSphincsN20.SeedSize;   // P ‖ ADRS ‖ S: 74 bytes
    private const int EncodingInput = Prefix + N + CounterSize;          // P ‖ ADRS ‖ M ‖ counter: 66 bytes
    private const int Width = KeccakF1600.Width;
    private const ulong Attempts = 1UL << 32;
    internal const int ForsSecretBytes = N << A;                         // the secrets of one FORS tree
    private const int TagPadding = 8;                                    // TAG ‖ 0^8 ‖ b fills N bytes

    /// <summary>The first node of level z of a tree stored level by level from the leaves, 2^(h+1) - 1 nodes in all.</summary>
    internal static int NodeOffset(int height, int z) => (1 << (height + 1)) - (1 << (height - z + 1));

    /// <summary>P and SK.prf of a seed under a profile: SHAKE256(TAG ‖ 0^8 ‖ b ‖ adrs(0, 0, KEYS) ‖ S), 52 bytes.</summary>
    internal static void DeriveKeys(ReadOnlySpan<byte> seed, int b, Span<byte> p, Span<byte> prf)
    {
        Span<byte> input = stackalloc byte[Tag.Length + TagPadding + 1 + AddressSize + LeanSphincsN20.SeedSize];
        Span<byte> output = stackalloc byte[N + 32];
        input.Clear();
        Tag.CopyTo(input);
        input[Tag.Length + TagPadding] = (byte)b;
        WriteAddress(input[(Tag.Length + TagPadding + 1)..], 0, 0, Keys, 0, 0, 0);
        seed.CopyTo(input[(Tag.Length + TagPadding + 1 + AddressSize)..]);
        Keccak.Shake256(input, output);
        output[..N].CopyTo(p);
        output[N..].CopyTo(prf);
        CryptographicOperations.ZeroMemory(input);
        CryptographicOperations.ZeroMemory(output);
    }

    /// <summary><c>secrets</c>: <c>count</c> secrets of N bytes from SHAKE256(P ‖ ADRS ‖ S).</summary>
    internal static void Secrets(ReadOnlySpan<byte> p, ReadOnlySpan<byte> seed, int layer, ulong tree, int type, uint keyPair, uint word3, Span<byte> secrets)
    {
        Span<byte> input = stackalloc byte[SecretInput];
        p.CopyTo(input);
        WriteAddress(input[N..], layer, tree, type, keyPair, 0, word3);
        seed.CopyTo(input[Prefix..]);
        Keccak.Shake256(input, secrets);
        CryptographicOperations.ZeroMemory(input);
    }

    /// <summary><c>wotsPk</c> of the eight leaves <paramref name="firstLeaf"/> to firstLeaf + 7 of a tree, one after another.</summary>
    internal static void WotsLeavesX8(ReadOnlySpan<byte> p, ReadOnlySpan<byte> seed, int layer, ulong tree, uint firstLeaf, Span<byte> leaves)
    {
        const int keyBytes = V * N;
        Span<byte> inputs = stackalloc byte[8 * HashInputSize];
        Span<byte> values = stackalloc byte[8 * keyBytes];
        for (int k = 0; k < 8; k++)
        {
            Span<byte> input = inputs.Slice(k * SecretInput, SecretInput);
            p.CopyTo(input);
            WriteAddress(input[N..], layer, tree, WotsPrf, firstLeaf + (uint)k, 0, 0);
            seed.CopyTo(input[Prefix..]);
        }
        Keccak.Shake256X8(inputs, SecretInput, values, keyBytes);
        CryptographicOperations.ZeroMemory(inputs[..(8 * SecretInput)]);

        Span<byte> prefixes = stackalloc byte[8 * Prefix];
        Span<byte> from = stackalloc byte[8 * V];
        Span<byte> to = stackalloc byte[8 * V];
        for (int k = 0; k < 8; k++)
        {
            p.CopyTo(prefixes[(k * Prefix)..]);
            WriteAddress(prefixes[(k * Prefix + N)..], layer, tree, Chain, firstLeaf + (uint)k, 0, 0);
        }
        from.Clear();
        to.Fill(ChainEnd);
        TweakableHashX8.Walk(prefixes, V, values, keyBytes, from, to);

        for (int k = 0; k < 8; k++)
        {
            Span<byte> input = inputs.Slice(k * HashInputSize, HashInputSize);
            p.CopyTo(input);
            WriteAddress(input[N..], layer, tree, WotsPk, firstLeaf + (uint)k, 0, 0);
            values.Slice(k * keyBytes, keyBytes).CopyTo(input[Prefix..]);
        }
        Keccak.Keccak256X8(inputs, HashInputSize, leaves, N);
    }

    /// <summary>
    /// The inner nodes of a tree whose 2^height leaves are level 0 of <paramref name="nodes"/> (N bytes a node, stored
    /// level by level). Node i at height z has the address (layer, tree, type, keyPair, z, (basePosition >> z) + i):
    /// basePosition is 0 for a hypertree tree and c 2^A for FORS tree c (<c>treeNode</c>, <c>forsNode</c>).
    /// </summary>
    internal static void TreeNodes(ReadOnlySpan<byte> p, Span<byte> nodes, int height, int layer, ulong tree, int type, uint keyPair, uint basePosition)
    {
        Span<byte> prefix = stackalloc byte[Prefix];
        p.CopyTo(prefix);
        WriteAddress(prefix[N..], layer, tree, type, keyPair, 0, 0);
        int inOffset = 0;
        for (int z = 1; z <= height; z++)
        {
            int parents = 1 << (height - z);
            int outOffset = inOffset + 2 * parents;
            TweakableHashX8.Hash(prefix, (uint)z, basePosition >> z, nodes.Slice(inOffset * N, 2 * parents * N), 2 * N, nodes.Slice(outOffset * N, parents * N));
            inOffset = outOffset;
        }
    }

    /// <summary>Writes the path of a leaf, from the leaf up, from a tree stored by <see cref="TreeNodes"/>.</summary>
    internal static void AuthPath(ReadOnlySpan<byte> nodes, int height, int levels, uint leaf, Span<byte> path)
    {
        for (int z = 0; z < levels; z++)
        {
            int node = NodeOffset(height, z) + (int)((leaf >> z) ^ 1);
            nodes.Slice(node * N, N).CopyTo(path[(z * N)..]);
        }
    }

    /// <summary>The secrets of the leaves of consecutive FORS trees, at most eight, from tree <paramref name="first"/>.</summary>
    internal static void ForsSecrets(ReadOnlySpan<byte> p, ReadOnlySpan<byte> seed, ulong tree, uint leaf, int first, Span<byte> secrets)
    {
        int count = secrets.Length / ForsSecretBytes;
        if (count < 8)
        {
            for (int c = 0; c < count; c++)
                Secrets(p, seed, 0, tree, ForsPrf, leaf, (uint)(first + c) << A, secrets.Slice(c * ForsSecretBytes, ForsSecretBytes));
            return;
        }
        Span<byte> inputs = stackalloc byte[8 * SecretInput];
        for (int k = 0; k < 8; k++)
        {
            Span<byte> input = inputs.Slice(k * SecretInput, SecretInput);
            p.CopyTo(input);
            WriteAddress(input[N..], 0, tree, ForsPrf, leaf, 0, (uint)(first + k) << A);
            seed.CopyTo(input[Prefix..]);
        }
        Keccak.Shake256X8(inputs, SecretInput, secrets, ForsSecretBytes);
        CryptographicOperations.ZeroMemory(inputs);
    }

    /// <summary>
    /// FORS tree <paramref name="c"/> of the instance at (tree, leaf) of the bottom layer, from the secrets of its
    /// leaves: writes the opening of its leaf <paramref name="s"/> (the secret, then the path) and its root.
    /// </summary>
    internal static void ForsTreeSign(ReadOnlySpan<byte> p, ReadOnlySpan<byte> secrets, ulong tree, uint leaf, int c, int s, Span<byte> opening, Span<byte> root)
    {
        uint basePosition = (uint)c << A;
        Span<byte> nodes = stackalloc byte[((2 << A) - 1) * N];
        Span<byte> prefix = stackalloc byte[Prefix];
        p.CopyTo(prefix);
        WriteAddress(prefix[N..], 0, tree, ForsTree, leaf, 0, 0);
        TweakableHashX8.Hash(prefix, 0, basePosition, secrets, N, nodes[..(N << A)]);
        TreeNodes(p, nodes, A, 0, tree, ForsTree, leaf, basePosition);
        secrets.Slice(s * N, N).CopyTo(opening);
        AuthPath(nodes, A, A, (uint)s, opening[N..]);
        nodes.Slice(NodeOffset(A, A) * N, N).CopyTo(root);
    }

    /// <summary>The FORS key from its K roots, <c>th(P, adrs(0, tree, FORS_ROOTS, leaf), roots)</c>.</summary>
    internal static void ForsKey(ReadOnlySpan<byte> p, ulong tree, uint leaf, ReadOnlySpan<byte> roots, Span<byte> key)
    {
        Span<byte> input = stackalloc byte[Prefix + K * N];
        p.CopyTo(input);
        WriteAddress(input[N..], 0, tree, ForsRoots, leaf, 0, 0);
        roots.CopyTo(input[Prefix..]);
        Th(input, K * N, key);
    }

    /// <summary>
    /// <c>wotsSign</c>: the least counter below 2^32 whose digits sum to the target, then the chain values at those
    /// digits. Returns false when no counter is found.
    /// </summary>
    internal static bool WotsSign(ReadOnlySpan<byte> p, ReadOnlySpan<byte> seed, int layer, ulong tree, uint leaf, ReadOnlySpan<byte> m, Span<byte> signature)
    {
        Span<byte> input = stackalloc byte[EncodingInput];
        input.Clear();
        p.CopyTo(input);
        WriteAddress(input[N..], layer, tree, Encoding, leaf, 0, 0);
        m.CopyTo(input[Prefix..]);
        Span<byte> digits = stackalloc byte[V];
        long counter = FindCounter(input, digits);
        if (counter < 0) return false;

        WriteBigEndian(signature, (ulong)counter, CounterSize);
        Span<byte> values = stackalloc byte[V * N];
        Span<byte> from = stackalloc byte[V];
        from.Clear();
        Secrets(p, seed, layer, tree, WotsPrf, leaf, 0, values);
        WriteAddress(input[N..], layer, tree, Chain, leaf, 0, 0);
        TweakableHashX8.Walk(input[..Prefix], V, values, 0, from, digits);
        values.CopyTo(signature[CounterSize..]);
        CryptographicOperations.ZeroMemory(values);
        return true;
    }

    /// <summary>The least counter that ends <paramref name="input"/> with digits of the target sum, and those digits; -1 when there is none.</summary>
    private static long FindCounter(ReadOnlySpan<byte> input, Span<byte> digits)
    {
        // The counter is bytes 62 to 65 of the input, two bytes in each of lanes 7 and 8.
        Span<ulong> states = stackalloc ulong[Width * KeccakF1600.Lanes];
        Span<ulong> start = stackalloc ulong[4 * Width];
        TweakableHashX8.Fill(states, input);
        states[..start.Length].CopyTo(start);
        ulong seventh = states[7 * Width], eighth = states[8 * Width];
        for (ulong first = 0; first < Attempts; first += Width)
        {
            start.CopyTo(states);
            for (int k = 0; k < Width; k++)
            {
                uint counter = BinaryPrimitives.ReverseEndianness((uint)first + (uint)k);
                states[7 * Width + k] = seventh | (ulong)counter << 48;
                states[8 * Width + k] = eighth | counter >> 16;
            }
            KeccakF1600.PermuteX8First4(ref MemoryMarshal.GetReference(states));
            ulong matches = DigitSums(states);
            if (matches == 0) continue;

            int lane = BitOperations.TrailingZeroCount(matches);
            for (int i = 0; i < V; i++)
                digits[i] = (byte)(states[(i >> 4) * Width + lane] >> (4 * ((i & 15) ^ 1)) & 15);
            return (long)first + lane;
        }
        return -1;
    }

    /// <summary>The lanes whose 40 digits, the four-bit halves of the first 20 bytes, have the target sum: bit k for lane k.</summary>
    private static ulong DigitSums(ReadOnlySpan<ulong> states)
    {
        ref ulong s = ref MemoryMarshal.GetReference(states);
        Vector512<ulong> low = Vector512.Create(0x0F0F_0F0F_0F0F_0F0FUL), bytes = Vector512.Create(0x00FF_00FF_00FF_00FFUL);
        Vector512<ulong> a = Vector512.LoadUnsafe(ref s, 0), b = Vector512.LoadUnsafe(ref s, Width), c = Vector512.LoadUnsafe(ref s, 2 * Width) << 32;
        Vector512<ulong> sum = (a & low) + (a >>> 4 & low) + (b & low) + (b >>> 4 & low) + (c & low) + (c >>> 4 & low);
        sum = (sum & bytes) + (sum >>> 8 & bytes);
        sum += sum >>> 32;
        sum += sum >>> 16;
        return Vector512.Equals(sum & Vector512.Create(0xFFFFUL), Vector512.Create((ulong)Target)).ExtractMostSignificantBits();
    }

    /// <summary>Adds one to a big-endian number, modulo 2^(8 length).</summary>
    internal static void Increment(Span<byte> number)
    {
        for (int i = number.Length - 1; i >= 0; i--)
        {
            if (++number[i] != 0) return;
        }
    }

    /// <summary>
    /// <c>randomizer</c>: from R0, the first R (modulo 2^(8N)) whose index lands in the first 2^b leaves of the top
    /// tree, within 2^32 attempts; R is written in place. Returns the index and the FORS indices, or false.
    /// </summary>
    internal static bool Randomizer(Span<byte> r, ReadOnlySpan<byte> p, ReadOnlySpan<byte> root, ReadOnlySpan<byte> message, int b, Span<int> indices, out uint index)
    {
        Span<byte> input = stackalloc byte[DigestInputSize];
        Span<ulong> states = stackalloc ulong[Width * KeccakF1600.Lanes];
        WriteDigestInput(input, r, p, root, message);
        TweakableHashX8.Fill(states, input);
        ulong second = states[2 * Width] >> 32 << 32, third = states[3 * Width];
        Span<byte> candidates = stackalloc byte[Width * N];
        Span<byte> hash = stackalloc byte[32];
        for (ulong attempt = 0; attempt < Attempts; attempt += Width)
        {
            for (int k = 0; k < Width; k++)
            {
                r.CopyTo(candidates[(k * N)..]);
                states[k] = BinaryPrimitives.ReadUInt64LittleEndian(r);
                states[Width + k] = BinaryPrimitives.ReadUInt64LittleEndian(r[8..]);
                states[2 * Width + k] = second | BinaryPrimitives.ReadUInt32LittleEndian(r[16..]);
                states[3 * Width + k] = third;
                Increment(r);
            }
            KeccakF1600.PermuteX8First4(ref MemoryMarshal.GetReference(states));
            for (int k = 0; k < Width; k++)
            {
                // Bytes 22 to 25 of the hash end with the 25 high bits of the index, the leaf of the top tree first.
                uint high = BinaryPrimitives.ReverseEndianness((uint)(states[2 * Width + k] >> 48) | (uint)states[3 * Width + k] << 16);
                if (PositionLeaf((high & ((1u << 25) - 1)) << 5, 2) >= 1u << b) continue;

                for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt64LittleEndian(hash[(8 * i)..], states[i * Width + k]);
                index = SplitDigest(hash, indices);
                candidates.Slice(k * N, N).CopyTo(r);
                return true;
            }
        }
        index = 0;
        return false;
    }
}
