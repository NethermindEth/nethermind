// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The parameters, addresses, digests and verification of <see cref="LeanSphincsN20"/>, one Keccak-256 call at a time.
/// </summary>
/// <remarks>
/// Every method follows the definition of the same name in formal/Scheme/Spec.lean of ethereum/lean-sphincs (commit
/// d06a1ad). Verification is written over spans only, with one hash input buffer that holds P ‖ ADRS ‖ payload, so
/// that it can be extracted and proved; key generation and signing hash eight inputs at a time
/// (<see cref="LeanSphincsN20Signer"/>).
/// </remarks>
internal static class LeanSphincsN20Core
{
    internal const int N = 20;                 // bytes of a hash value
    internal const int K = 17;                 // FORS trees
    internal const int A = 10;                 // FORS tree height
    internal const int V = 40;                 // WOTS+C chains
    internal const int ChainEnd = 15;          // the last position of a chain, W - 1
    internal const int Target = 375;           // the sum of the digits a one-time key signs
    internal const int LowHeight = 5;          // the heights of layers 0 and 1
    internal const int TopHeight = 20;         // the height of layer 2
    internal const int Layers = 3;
    internal const int MessageSize = 40;

    internal const int AddressSize = 22;       // FIPS 205's compressed address, ADRSc
    internal const int Prefix = N + AddressSize; // P ‖ ADRS: 42 bytes
    internal const int CounterSize = 4;
    internal const int WotsBytes = CounterSize + V * N;     // 804: the counter, then the 40 chain values
    internal const int ForsBytes = K * (A + 1) * N;         // 3,740: per tree, the secret then a path of A values
    internal const int SignatureSize = N + ForsBytes + Layers * WotsBytes + (2 * LowHeight + TopHeight) * N;
    internal const int HashInputSize = Prefix + V * N;      // the longest P ‖ ADRS ‖ payload: 842 bytes
    internal const int ContextSize = 18;
    internal const int DigestInputSize = 3 * N + 2 + ContextSize + MessageSize;  // R ‖ P ‖ root ‖ FRAME ‖ m: 120 bytes

    // Address types: 0 to 6 are FIPS 205's.
    internal const int Chain = 0, WotsPk = 1, Tree = 2, ForsTree = 3, ForsRoots = 4, WotsPrf = 5, ForsPrf = 6;
    internal const int Encoding = 7, Surrogate = 8, Keys = 9;

    /// <summary>The 18-byte context, the parameter set; a message is framed as <c>0x00 ‖ 18 ‖ CONTEXT ‖ m</c>.</summary>
    internal static ReadOnlySpan<byte> Context => "leanSPHINCS:160-v1"u8;

    /// <summary>The tag of the key derivation.</summary>
    internal static ReadOnlySpan<byte> Tag => "leanSPHINCS"u8;

    internal static int Height(int layer) => layer == 2 ? TopHeight : LowHeight;

    /// <summary>The offset of a layer's part of a signature: its WOTS+C signature, then its path.</summary>
    internal static int LayerOffset(int layer) => N + ForsBytes + layer * (WotsBytes + LowHeight * N);

    /// <summary>Writes the low <paramref name="width"/> bytes of <paramref name="value"/>, big-endian (<c>be</c>).</summary>
    internal static void WriteBigEndian(Span<byte> target, ulong value, int width)
    {
        for (int i = 0; i < width; i++) target[i] = (byte)(value >> (8 * (width - 1 - i)));
    }

    /// <summary>The 22-byte address <c>adrs</c>: layer (1 byte), tree (8), type (1), key pair, word 2 and word 3 (4 each).</summary>
    internal static void WriteAddress(Span<byte> address, int layer, ulong tree, int type, uint keyPair, uint word2, uint word3)
    {
        address[0] = (byte)layer;
        WriteBigEndian(address[1..], tree, 8);
        address[9] = (byte)type;
        WriteBigEndian(address[10..], keyPair, 4);
        WriteBigEndian(address[14..], word2, 4);
        WriteBigEndian(address[18..], word3, 4);
    }

    /// <summary><c>th</c>: the first <see cref="N"/> bytes of Keccak-256 of the first <c>Prefix + payload</c> bytes of the buffer.</summary>
    internal static void Th(ReadOnlySpan<byte> buffer, int payload, Span<byte> output)
    {
        Span<byte> hash = stackalloc byte[32];
        Keccak.Keccak256(buffer[..(Prefix + payload)], hash);
        hash[..N].CopyTo(output);
    }

    /// <summary>The 40 digits of an encoding hash, four bits each, most significant first; returns their sum.</summary>
    internal static int Digits(ReadOnlySpan<byte> hash, Span<int> digits)
    {
        int sum = 0;
        for (int i = 0; i < V; i++)
        {
            int digit = (hash[i >> 1] >> (4 - 4 * (i & 1))) & 15;
            digits[i] = digit;
            sum += digit;
        }
        return sum;
    }

    /// <summary>Writes <c>R ‖ P ‖ root ‖ FRAME ‖ m</c>, the input of <c>digest</c>.</summary>
    internal static void WriteDigestInput(Span<byte> input, ReadOnlySpan<byte> r, ReadOnlySpan<byte> p, ReadOnlySpan<byte> root, ReadOnlySpan<byte> message)
    {
        r.CopyTo(input);
        p.CopyTo(input[N..]);
        root.CopyTo(input[(2 * N)..]);
        input[3 * N] = 0x00;
        input[3 * N + 1] = (byte)Context.Length;
        Context.CopyTo(input[(3 * N + 2)..]);
        message.CopyTo(input[(3 * N + 2 + ContextSize)..]);
    }

    /// <summary>
    /// Splits the hash of <c>digest</c>: the K FORS indices from its first 176 bits, A bits each, most significant first;
    /// returns the 30-bit index of the hypertree leaf, from bytes 22 to 26.
    /// </summary>
    internal static uint SplitDigest(ReadOnlySpan<byte> hash, Span<int> indices)
    {
        // Index t starts at bit 10t, at most 6 bits into its first byte, so two bytes hold it.
        for (int t = 0; t < K; t++)
            indices[t] = ((hash[A * t >> 3] << 8 | hash[(A * t >> 3) + 1]) >> (6 - (A * t & 7))) & ((1 << A) - 1);
        uint high = ((uint)hash[22] << 24 | (uint)hash[23] << 16 | (uint)hash[24] << 8 | hash[25]) & ((1u << 25) - 1);
        return high << 5 | (uint)(hash[26] & 31);
    }

    /// <summary><c>position</c>: the tree and the leaf of the index at a layer.</summary>
    internal static void Position(uint index, int layer, out ulong tree, out uint leaf)
    {
        tree = PositionTree(index, layer);
        leaf = PositionLeaf(index, layer);
    }

    /// <summary>The tree of <c>position</c>.</summary>
    internal static ulong PositionTree(uint index, int layer) => (index >> (LowHeight * layer)) >> Height(layer);

    /// <summary>The leaf of <c>position</c>.</summary>
    internal static uint PositionLeaf(uint index, int layer) =>
        (index >> (LowHeight * layer)) & ((1u << Height(layer)) - 1);

    /// <summary>
    /// <c>climb</c>: folds <paramref name="node"/> up a path of <paramref name="height"/> siblings. The node at height
    /// z + 1 has the address (layer, tree, type, keyPair, z + 1, position >> (z + 1)), and the node below it is its
    /// right child when bit z of <paramref name="position"/> is set.
    /// </summary>
    /// <remarks>
    /// For a hypertree tree, the position is the leaf. For FORS tree c with leaf s, it is c 2^A + s, which gives the
    /// address c 2^(A - z) + (s >> z) of <c>forsNode</c> at height z.
    /// </remarks>
    internal static void Climb(Span<byte> buffer, int layer, ulong tree, int type, uint keyPair, uint position, ReadOnlySpan<byte> path, int height, Span<byte> node)
    {
        for (int z = 0; z < height; z++)
        {
            WriteAddress(buffer[N..], layer, tree, type, keyPair, (uint)(z + 1), position >> (z + 1));
            ReadOnlySpan<byte> sibling = path.Slice(z * N, N);
            if (((position >> z) & 1) == 0)
            {
                node.CopyTo(buffer[Prefix..]);
                sibling.CopyTo(buffer[(Prefix + N)..]);
            }
            else
            {
                sibling.CopyTo(buffer[Prefix..]);
                node.CopyTo(buffer[(Prefix + N)..]);
            }
            Th(buffer, 2 * N, node);
        }
    }

    /// <summary><c>forsPkFromSig</c>: the FORS key that the opening reaches for the given indices.</summary>
    internal static void ForsPublicKey(Span<byte> buffer, ulong tree, uint leaf, ReadOnlySpan<int> indices, ReadOnlySpan<byte> opening, Span<byte> key)
    {
        Span<byte> roots = stackalloc byte[K * N];
        for (int c = 0; c < K; c++)
        {
            uint position = ((uint)c << A) + (uint)indices[c];
            ReadOnlySpan<byte> part = opening.Slice(c * (A + 1) * N, (A + 1) * N);
            Span<byte> root = roots.Slice(c * N, N);
            WriteAddress(buffer[N..], 0, tree, ForsTree, leaf, 0, position);
            part[..N].CopyTo(buffer[Prefix..]);
            Th(buffer, N, root);
            Climb(buffer, 0, tree, ForsTree, leaf, position, part[N..], A, root);
        }
        WriteAddress(buffer[N..], 0, tree, ForsRoots, leaf, 0, 0);
        roots.CopyTo(buffer[Prefix..]);
        Th(buffer, K * N, key);
    }

    /// <summary>
    /// <c>wotsPkFromSig</c>: the one-time public key that a WOTS+C signature (the counter, then 40 chain values) reaches
    /// for the message <paramref name="m"/>, or false when the digits of the counter do not sum to the target.
    /// <paramref name="key"/> may be <paramref name="m"/>.
    /// </summary>
    internal static bool WotsPublicKey(Span<byte> buffer, int layer, ulong tree, uint leaf, ReadOnlySpan<byte> m, ReadOnlySpan<byte> signature, Span<byte> key)
    {
        Span<byte> hash = stackalloc byte[32];
        Span<int> digits = stackalloc int[V];
        WriteAddress(buffer[N..], layer, tree, Encoding, leaf, 0, 0);
        m.CopyTo(buffer[Prefix..]);
        signature[..CounterSize].CopyTo(buffer[(Prefix + N)..]);
        Keccak.Keccak256(buffer[..(Prefix + N + CounterSize)], hash);
        if (Digits(hash, digits) != Target) return false;

        Span<byte> ends = stackalloc byte[V * N];
        for (int i = 0; i < V; i++)
        {
            Span<byte> value = ends.Slice(i * N, N);
            signature.Slice(CounterSize + i * N, N).CopyTo(value);
            for (int j = digits[i]; j < ChainEnd; j++)
            {
                WriteAddress(buffer[N..], layer, tree, Chain, leaf, (uint)i, (uint)j);
                value.CopyTo(buffer[Prefix..]);
                Th(buffer, N, value);
            }
        }
        WriteAddress(buffer[N..], layer, tree, WotsPk, leaf, 0, 0);
        ends.CopyTo(buffer[Prefix..]);
        Th(buffer, V * N, key);
        return true;
    }

    /// <summary><c>verify</c>.</summary>
    internal static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 2 * N || message.Length != MessageSize || signature.Length != SignatureSize) return false;
        ReadOnlySpan<byte> p = publicKey[..N];

        Span<byte> digestInput = stackalloc byte[DigestInputSize];
        Span<byte> hash = stackalloc byte[32];
        Span<int> indices = stackalloc int[K];
        WriteDigestInput(digestInput, signature[..N], p, publicKey[N..], message);
        Keccak.Keccak256(digestInput, hash);
        uint index = SplitDigest(hash, indices);

        Span<byte> buffer = stackalloc byte[HashInputSize];
        Span<byte> node = stackalloc byte[N];
        p.CopyTo(buffer);
        ulong tree = PositionTree(index, 0);
        uint leaf = PositionLeaf(index, 0);
        ForsPublicKey(buffer, tree, leaf, indices, signature.Slice(N, ForsBytes), node);

        for (int layer = 0; layer < Layers; layer++)
        {
            tree = PositionTree(index, layer);
            leaf = PositionLeaf(index, layer);
            int height = Height(layer);
            ReadOnlySpan<byte> part = signature.Slice(LayerOffset(layer), WotsBytes + height * N);
            if (!WotsPublicKey(buffer, layer, tree, leaf, node, part[..WotsBytes], node)) return false;
            Climb(buffer, layer, tree, Tree, 0, leaf, part[WotsBytes..], height, node);
        }
        return node.SequenceEqual(publicKey[N..]);
    }
}
