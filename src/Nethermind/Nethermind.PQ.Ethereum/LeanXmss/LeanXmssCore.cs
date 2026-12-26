// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>leanXMSS as specified in ethereum/lean-xmss, formal/Scheme/Spec.lean at 3b90ffe0.</summary>
internal static class LeanXmssCore
{
    internal const int N = 20;
    internal const int Height = 32;
    internal const int Chains = 80;
    internal const int ChainBytes = Chains * N;
    internal const int PathOffset = 4 + N + ChainBytes;
    private const int Target = 160;
    private const int Prefix = N + 22;
    private const int ChainEnd = 3;
    private const int SecretInput = Prefix + LeanXmss.SeedSize;
    private const int LeafInput = Prefix + ChainBytes;
    private const int NodeInput = Prefix + 2 * N;
    private const int DigestInput = N + LeanXmss.PublicKeySize + 20 + LeanXmss.MessageSize + 4;
    private static ReadOnlySpan<byte> Frame => "\0\u0012leanXMSS:160-v1\0\0\0"u8;

    private const byte Chain = 0, WotsPk = 1, Tree = 2, WotsPrf = 5, Surrogate = 8, Keys = 9;

    // The compressed FIPS 205 address has zero layer and tree fields for every operation.
    private static void Address(Span<byte> input, byte type, uint keyPair, uint word2 = 0, uint word3 = 0)
    {
        input.Slice(N, 9).Clear();
        input[N + 9] = type;
        BinaryPrimitives.WriteUInt32BigEndian(input[(N + 10)..], keyPair);
        BinaryPrimitives.WriteUInt32BigEndian(input[(N + 14)..], word2);
        BinaryPrimitives.WriteUInt32BigEndian(input[(N + 18)..], word3);
    }

    internal static void Derive(ReadOnlySpan<byte> seed, uint last, Span<byte> parameter, Span<byte> prf)
    {
        Span<byte> input = stackalloc byte[Prefix + LeanXmss.SeedSize];
        Span<byte> output = stackalloc byte[N + LeanXmss.SeedSize];
        input[..N].Clear();
        "leanXMSS"u8.CopyTo(input);
        BinaryPrimitives.WriteUInt32BigEndian(input[16..], last);
        Address(input, Keys, 0);
        seed.CopyTo(input[Prefix..]);
        Keccak.Shake256(input, output);
        output[..N].CopyTo(parameter);
        output[N..].CopyTo(prf);
        CryptographicOperations.ZeroMemory(input);
        CryptographicOperations.ZeroMemory(output);
    }

    private static void Secrets(ReadOnlySpan<byte> parameter, ReadOnlySpan<byte> seed, byte type, uint index,
        uint height, uint node, Span<byte> output)
    {
        Span<byte> input = stackalloc byte[Prefix + LeanXmss.SeedSize];
        parameter.CopyTo(input);
        Address(input, type, index, height, node);
        seed.CopyTo(input[Prefix..]);
        Keccak.Shake256(input, output);
        CryptographicOperations.ZeroMemory(input);
    }

    internal static void MissingNode(ReadOnlySpan<byte> parameter, ReadOnlySpan<byte> seed, int height, Span<byte> output) =>
        Secrets(parameter, seed, Surrogate, 0, (uint)height, 1, output);

    private static void DigestSuffix(Span<byte> suffix, ReadOnlySpan<byte> message, uint index)
    {
        Frame.CopyTo(suffix);
        message.CopyTo(suffix[Frame.Length..]);
        BinaryPrimitives.WriteUInt32BigEndian(suffix[(Frame.Length + LeanXmss.MessageSize)..], index);
    }

    private static bool IsCodeword(ulong a, ulong b, uint c)
    {
        // Count the low and high bits of the 80 base-4 digits separately.
        const ulong low = 0x5555555555555555;
        return BitOperations.PopCount(a & low) + BitOperations.PopCount(b & low) + BitOperations.PopCount(c & low)
            + 2 * (BitOperations.PopCount(a & ~low) + BitOperations.PopCount(b & ~low) + BitOperations.PopCount(c & ~low)) == Target;
    }

    private static void FindCodeword(ReadOnlySpan<byte> key, ReadOnlySpan<byte> prf, uint index, ReadOnlySpan<byte> message,
        Span<byte> randomizer, Span<byte> digest)
    {
        Span<byte> initial = stackalloc byte[LeanXmss.SeedSize + N + 20 + LeanXmss.MessageSize + 4];
        prf.CopyTo(initial);
        key[..N].CopyTo(initial[LeanXmss.SeedSize..]);
        DigestSuffix(initial[(LeanXmss.SeedSize + N)..], message, index);
        Span<byte> block = stackalloc byte[Keccak.Rate256];
        Span<byte> current = block[..N];
        Keccak.Hash(Keccak.Rate256, Keccak.KeccakSuffix, initial, current);
        CryptographicOperations.ZeroMemory(initial);

        // One Keccak block. PermuteX8First4 leaves lanes 4 through 24 untouched, so the fixed
        // suffix and padding need transposing only once. Lane 2 straddles the randomizer and key.
        key.CopyTo(block[N..]);
        DigestSuffix(block[(N + LeanXmss.PublicKeySize)..], message, index);
        block[DigestInput..].Clear();
        block[DigestInput] = Keccak.KeccakSuffix;
        block[^1] = 0x80;
        Span<ulong> state = stackalloc ulong[8 * KeccakF1600.Lanes];
        state.Clear();
        for (int lane = 4; lane < Keccak.Rate256 / sizeof(ulong); lane++)
            state.Slice(8 * lane, 8).Fill(BinaryPrimitives.ReadUInt64LittleEndian(block[(8 * lane)..]));
        ulong fourth = BinaryPrimitives.ReadUInt64LittleEndian(block[24..]);
        Span<byte> candidates = stackalloc byte[8 * N];

        // Scan in order, even within a batch. A retry of one message must open exactly the same chains.
        for (long trial = 0; trial < 1L << 32; trial += 8)
        {
            for (int k = 0; k < 8; k++)
            {
                current.CopyTo(candidates[(k * N)..]);
                state[k] = BinaryPrimitives.ReadUInt64LittleEndian(block);
                state[8 + k] = BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);
                state[16 + k] = BinaryPrimitives.ReadUInt64LittleEndian(block[16..]);
                for (int i = N - 1; i >= 0; i--)
                    if (++current[i] != 0) break;
            }
            state.Slice(24, 8).Fill(fourth);
            KeccakF1600.PermuteX8First4(ref state[0]);
            for (int k = 0; k < 8; k++)
            {
                if (!IsCodeword(state[k], state[8 + k], (uint)state[16 + k])) continue;
                BinaryPrimitives.WriteUInt64LittleEndian(digest, state[k]);
                BinaryPrimitives.WriteUInt64LittleEndian(digest[8..], state[8 + k]);
                BinaryPrimitives.WriteUInt32LittleEndian(digest[16..], (uint)state[16 + k]);
                candidates.Slice(k * N, N).CopyTo(randomizer);
                return;
            }
        }
        throw new CryptographicException("No randomizer in 2^32 attempts gave a codeword.");
    }

    private static void Digits(ReadOnlySpan<byte> digest, Span<byte> digits)
    {
        for (int i = 0; i < Chains; i++) digits[i] = (byte)(digest[i / 4] >> (6 - 2 * (i % 4)) & ChainEnd);
    }

    internal static void Sign(ReadOnlySpan<byte> key, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> prf,
        uint index, ReadOnlySpan<byte> message, Span<byte> signature)
    {
        Span<byte> digest = stackalloc byte[N];
        Span<byte> values = stackalloc byte[ChainBytes];
        BinaryPrimitives.WriteUInt32BigEndian(signature, index);
        FindCodeword(key, prf, index, message, signature.Slice(4, N), digest);
        ReadOnlySpan<byte> parameter = key[..N];
        Secrets(parameter, seed, WotsPrf, index, 0, 0, values);
        Span<byte> prefix = stackalloc byte[Prefix];
        Span<byte> from = stackalloc byte[Chains];
        Span<byte> digits = stackalloc byte[Chains];
        parameter.CopyTo(prefix);
        Address(prefix, Chain, index);
        from.Clear();
        Digits(digest, digits);
        TweakableHashX8.Walk(prefix, Chains, values, 0, from, digits);
        values.CopyTo(signature[(4 + N)..]);
        CryptographicOperations.ZeroMemory(values);
    }

    /// <summary>Up to eight leaves in a row from leaf <paramref name="first"/>, <see cref="N"/> bytes each.</summary>
    internal static void Leaves(ReadOnlySpan<byte> parameter, ReadOnlySpan<byte> seed, uint first, Span<byte> leaves)
    {
        int count = leaves.Length / N;
        Span<byte> inputs = stackalloc byte[8 * LeafInput];
        Span<byte> values = stackalloc byte[8 * ChainBytes];
        Span<byte> hashes = stackalloc byte[8 * N];
        Span<byte> prefixes = stackalloc byte[count * Prefix];
        Span<byte> from = stackalloc byte[count * Chains];
        Span<byte> to = stackalloc byte[count * Chains];
        inputs.Clear();
        for (int k = 0; k < count; k++)
        {
            Span<byte> input = inputs.Slice(k * SecretInput, SecretInput), prefix = prefixes.Slice(k * Prefix, Prefix);
            parameter.CopyTo(input);
            Address(input, WotsPrf, first + (uint)k);
            seed.CopyTo(input[Prefix..]);
            parameter.CopyTo(prefix);
            Address(prefix, Chain, first + (uint)k);
        }
        Keccak.Shake256X8(inputs, SecretInput, values, ChainBytes);
        CryptographicOperations.ZeroMemory(inputs[..(8 * SecretInput)]);

        from.Clear();
        to.Fill(ChainEnd);
        TweakableHashX8.Walk(prefixes, Chains, values, ChainBytes, from, to);

        for (int k = 0; k < count; k++)
        {
            Span<byte> input = inputs.Slice(k * LeafInput, LeafInput);
            parameter.CopyTo(input);
            Address(input, WotsPk, first + (uint)k);
            values.Slice(k * ChainBytes, ChainBytes).CopyTo(input[Prefix..]);
        }
        Keccak.Keccak256X8(inputs, LeafInput, hashes, N);
        hashes[..leaves.Length].CopyTo(leaves);
    }

    /// <summary>Consecutive nodes at a height from node <paramref name="first"/>, from the pairs of their children.</summary>
    internal static void Nodes(ReadOnlySpan<byte> parameter, int height, uint first, ReadOnlySpan<byte> pairs, Span<byte> parents)
    {
        Span<byte> prefix = stackalloc byte[Prefix];
        parameter.CopyTo(prefix);
        Address(prefix, Tree, 0);
        TweakableHashX8.Hash(prefix, (uint)height, first, pairs, 2 * N, parents);
    }

    private static void Node(ReadOnlySpan<byte> parameter, int height, uint node, ReadOnlySpan<byte> pair, Span<byte> parent)
    {
        Span<byte> input = stackalloc byte[NodeInput];
        parameter.CopyTo(input);
        Address(input, Tree, 0, (uint)height, node);
        pair.CopyTo(input[Prefix..]);
        Keccak.Hash(Keccak.Rate256, Keccak.KeccakSuffix, input, parent);
    }

    private static bool RecoverLeaf(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature,
        uint index, Span<byte> leafInput)
    {
        Span<byte> input = stackalloc byte[DigestInput];
        Span<byte> digest = stackalloc byte[N];
        signature.Slice(4, N).CopyTo(input);
        key.CopyTo(input[N..]);
        DigestSuffix(input[(N + LeanXmss.PublicKeySize)..], message, index);
        Keccak.Hash(Keccak.Rate256, Keccak.KeccakSuffix, input, digest);
        if (!IsCodeword(BinaryPrimitives.ReadUInt64LittleEndian(digest), BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(digest[16..]))) return false;

        key[..N].CopyTo(leafInput);
        Address(leafInput, WotsPk, index);
        signature.Slice(4 + N, ChainBytes).CopyTo(leafInput[Prefix..]);

        Span<byte> prefix = stackalloc byte[Prefix];
        Span<byte> digits = stackalloc byte[Chains];
        Span<byte> to = stackalloc byte[Chains];
        key[..N].CopyTo(prefix);
        Address(prefix, Chain, index);
        Digits(digest, digits);
        to.Fill(ChainEnd);
        TweakableHashX8.Walk(prefix, Chains, leafInput[Prefix..], 0, digits, to);
        return true;
    }

    internal static bool Verify(ReadOnlySpan<byte> key, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        uint index = BinaryPrimitives.ReadUInt32BigEndian(signature);
        Span<byte> leaf = stackalloc byte[LeafInput];
        if (!RecoverLeaf(key, message, signature, index, leaf)) return false;
        Span<byte> value = stackalloc byte[N];
        Keccak.Hash(Keccak.Rate256, Keccak.KeccakSuffix, leaf, value);
        Span<byte> pair = stackalloc byte[2 * N];
        for (int height = 1; height <= Height; height++)
        {
            int offset = (int)(index & 1) * N;
            value.CopyTo(pair[offset..]);
            signature.Slice(PathOffset + (height - 1) * N, N).CopyTo(pair[(N - offset)..]);
            index >>= 1;
            Node(key[..N], height, index, pair, value);
        }
        return value.SequenceEqual(key[N..]);
    }

    internal static int VerifyX8(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> messages, int stride,
        ReadOnlySpan<byte> signatures, int count)
    {
        if (count == 1) return Verify(keys[..LeanXmss.PublicKeySize], messages[..LeanXmss.MessageSize],
            signatures[..LeanXmss.SignatureSize]) ? 1 : 0;

        Span<byte> inputs = stackalloc byte[8 * LeafInput];
        Span<byte> values = stackalloc byte[8 * N];
        Span<uint> indices = stackalloc uint[8];
        int valid = 0;
        for (int k = 0; k < count; k++)
        {
            ReadOnlySpan<byte> signature = signatures.Slice(k * LeanXmss.SignatureSize, LeanXmss.SignatureSize);
            indices[k] = BinaryPrimitives.ReadUInt32BigEndian(signature);
            if (RecoverLeaf(keys.Slice(k * LeanXmss.PublicKeySize, LeanXmss.PublicKeySize),
                messages.Slice(k * stride, LeanXmss.MessageSize), signature, indices[k], inputs.Slice(k * LeafInput, LeafInput)))
                valid |= 1 << k;
        }
        if (valid == 0) return 0;
        Keccak.Keccak256X8(inputs, LeafInput, values, N);
        for (int k = 0; k < count; k++) keys.Slice(k * LeanXmss.PublicKeySize, N).CopyTo(inputs[(k * NodeInput)..]);
        for (int height = 1; height <= Height; height++)
        {
            for (int k = 0; k < count; k++)
            {
                Span<byte> input = inputs.Slice(k * NodeInput, NodeInput);
                int offset = (int)(indices[k] & 1) * N;
                indices[k] >>= 1;
                Address(input, Tree, 0, (uint)height, indices[k]);
                values.Slice(k * N, N).CopyTo(input[(Prefix + offset)..]);
                signatures.Slice(k * LeanXmss.SignatureSize + PathOffset + (height - 1) * N, N).CopyTo(input[(Prefix + N - offset)..]);
            }
            Keccak.Keccak256X8(inputs, NodeInput, values, N);
        }
        for (int k = 0; k < count; k++)
            if (!values.Slice(k * N, N).SequenceEqual(keys.Slice(k * LeanXmss.PublicKeySize + N, N))) valid &= ~(1 << k);
        return valid;
    }
}
