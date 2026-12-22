// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Core;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The hashing of key generation and signing of <see cref="LeanSphincsN20"/>: the definitions of formal/Scheme/Spec.lean,
/// with independent hashes done eight at a time (<see cref="Keccak.Keccak256X8"/>, <see cref="Keccak.Shake256X8"/>).
/// </summary>
internal static class LeanSphincsN20Signer
{
    private const int SecretInput = Prefix + LeanSphincsN20.SeedSize;   // P ‖ ADRS ‖ S: 74 bytes
    private const int StepInput = Prefix + N;                            // a chain step or a leaf: 62 bytes
    private const int NodeInput = Prefix + 2 * N;                        // a node: 82 bytes
    private const int EncodingInput = Prefix + N + CounterSize;          // P ‖ ADRS ‖ M ‖ counter: 66 bytes
    private const ulong Attempts = 1UL << 32;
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
        Span<byte> outputs = stackalloc byte[8 * N];
        for (int k = 0; k < 8; k++)
        {
            Span<byte> input = inputs.Slice(k * SecretInput, SecretInput);
            p.CopyTo(input);
            WriteAddress(input[N..], layer, tree, WotsPrf, firstLeaf + (uint)k, 0, 0);
            seed.CopyTo(input[Prefix..]);
        }
        Keccak.Shake256X8(inputs, SecretInput, values, keyBytes);
        CryptographicOperations.ZeroMemory(inputs[..(8 * SecretInput)]);

        for (int k = 0; k < 8; k++) p.CopyTo(inputs[(k * StepInput)..]);
        for (int i = 0; i < V; i++)
        {
            for (int j = 0; j < ChainEnd; j++)
            {
                for (int k = 0; k < 8; k++)
                {
                    Span<byte> input = inputs.Slice(k * StepInput, StepInput);
                    WriteAddress(input[N..], layer, tree, Chain, firstLeaf + (uint)k, (uint)i, (uint)j);
                    values.Slice(k * keyBytes + i * N, N).CopyTo(input[Prefix..]);
                }
                Keccak.Keccak256X8(inputs, StepInput, outputs, N);
                for (int k = 0; k < 8; k++) outputs.Slice(k * N, N).CopyTo(values[(k * keyBytes + i * N)..]);
            }
        }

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
        Span<byte> inputs = stackalloc byte[8 * NodeInput];
        for (int k = 0; k < 8; k++) p.CopyTo(inputs[(k * NodeInput)..]);
        int inOffset = 0;
        for (int z = 0; z < height; z++)
        {
            int parents = 1 << (height - z - 1);
            int outOffset = inOffset + 2 * parents;
            for (int j0 = 0; j0 < parents; j0 += 8)
            {
                int used = Math.Min(8, parents - j0);
                for (int k = 0; k < used; k++)
                {
                    int j = j0 + k;
                    Span<byte> input = inputs.Slice(k * NodeInput, NodeInput);
                    WriteAddress(input[N..], layer, tree, type, keyPair, (uint)(z + 1), (basePosition >> (z + 1)) + (uint)j);
                    nodes.Slice((inOffset + 2 * j) * N, 2 * N).CopyTo(input[Prefix..]);
                }
                if (used == 8)
                {
                    Keccak.Keccak256X8(inputs, NodeInput, nodes.Slice((outOffset + j0) * N, 8 * N), N);
                }
                else
                {
                    for (int k = 0; k < used; k++) Th(inputs.Slice(k * NodeInput, NodeInput), 2 * N, nodes.Slice((outOffset + j0 + k) * N, N));
                }
            }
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

    /// <summary>
    /// FORS tree <paramref name="c"/> of the instance at (tree, leaf) of the bottom layer: writes the opening of its
    /// leaf <paramref name="s"/> (the secret, then the path) and its root.
    /// </summary>
    internal static void ForsTreeSign(ReadOnlySpan<byte> p, ReadOnlySpan<byte> seed, ulong tree, uint leaf, int c, int s, Span<byte> opening, Span<byte> root)
    {
        uint basePosition = (uint)c << A;
        const int secretBytes = (1 << A) * N;
        const int nodeBytes = ((2 << A) - 1) * N;
        Span<byte> inputs = stackalloc byte[8 * StepInput];
        byte[] scratch = ArrayPool<byte>.Shared.Rent(secretBytes + nodeBytes);
        Span<byte> secrets = scratch.AsSpan(0, secretBytes);
        Span<byte> nodes = scratch.AsSpan(secretBytes, nodeBytes);
        try
        {
            Secrets(p, seed, 0, tree, ForsPrf, leaf, basePosition, secrets);
            for (int k = 0; k < 8; k++) p.CopyTo(inputs[(k * StepInput)..]);
            for (int j0 = 0; j0 < 1 << A; j0 += 8)
            {
                for (int k = 0; k < 8; k++)
                {
                    Span<byte> input = inputs.Slice(k * StepInput, StepInput);
                    WriteAddress(input[N..], 0, tree, ForsTree, leaf, 0, basePosition + (uint)(j0 + k));
                    secrets.Slice((j0 + k) * N, N).CopyTo(input[Prefix..]);
                }
                Keccak.Keccak256X8(inputs, StepInput, nodes.Slice(j0 * N, 8 * N), N);
            }
            TreeNodes(p, nodes, A, 0, tree, ForsTree, leaf, basePosition);
            secrets.Slice(s * N, N).CopyTo(opening);
            AuthPath(nodes, A, A, (uint)s, opening[N..]);
            nodes.Slice(NodeOffset(A, A) * N, N).CopyTo(root);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secrets);
            CryptographicOperations.ZeroMemory(inputs);
            ArrayPool<byte>.Shared.Return(scratch);
        }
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
        Span<byte> inputs = stackalloc byte[8 * EncodingInput];
        Span<byte> hashes = stackalloc byte[8 * 32];
        Span<int> digits = stackalloc int[V];
        for (int k = 0; k < 8; k++)
        {
            Span<byte> input = inputs.Slice(k * EncodingInput, EncodingInput);
            p.CopyTo(input);
            WriteAddress(input[N..], layer, tree, Encoding, leaf, 0, 0);
            m.CopyTo(input[Prefix..]);
        }
        long counter = -1;
        for (ulong c0 = 0; c0 < Attempts && counter < 0; c0 += 8)
        {
            for (int k = 0; k < 8; k++) WriteBigEndian(inputs[(k * EncodingInput + Prefix + N)..], c0 + (ulong)k, CounterSize);
            Keccak.Keccak256X8(inputs, EncodingInput, hashes, 32);
            for (int k = 0; k < 8; k++)
            {
                if (Digits(hashes.Slice(32 * k, 32), digits) == Target)
                {
                    counter = (long)c0 + k;
                    break;
                }
            }
        }
        if (counter < 0) return false;

        WriteBigEndian(signature, (ulong)counter, CounterSize);
        Span<byte> values = stackalloc byte[V * N];
        Span<byte> buffer = stackalloc byte[StepInput];
        try
        {
            Secrets(p, seed, layer, tree, WotsPrf, leaf, 0, values);
            p.CopyTo(buffer);
            for (int i = 0; i < V; i++)
            {
                Span<byte> value = values.Slice(i * N, N);
                for (int j = 0; j < digits[i]; j++)
                {
                    WriteAddress(buffer[N..], layer, tree, Chain, leaf, (uint)i, (uint)j);
                    value.CopyTo(buffer[Prefix..]);
                    Th(buffer, N, value);
                }
            }
            values.CopyTo(signature[CounterSize..]);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(values);
            CryptographicOperations.ZeroMemory(buffer);
        }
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
        Span<byte> hash = stackalloc byte[32];
        for (ulong attempt = 0; attempt < Attempts; attempt++)
        {
            WriteDigestInput(input, r, p, root, message);
            Keccak.Keccak256(input, hash);
            index = SplitDigest(hash, indices);
            Position(index, 2, out _, out uint leaf);
            if (leaf < 1u << b) return true;
            Increment(r);
        }
        index = 0;
        return false;
    }
}
