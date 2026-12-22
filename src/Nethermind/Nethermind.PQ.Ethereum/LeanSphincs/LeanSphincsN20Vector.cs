// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.PQ.Hashing;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Core;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>Shares the eight Keccak lanes among the trees and chains of one or eight signatures.</summary>
internal static class LeanSphincsN20Vector
{
    internal const int RootBufferSize = 8 * 32;
    private const int Unary = Prefix + N;
    private const int Binary = Prefix + 2 * N;

    private struct PositionInfo
    {
        internal uint Index;
        internal ulong Tree;
        internal uint Leaf;
    }

    private static void PrefixInput(Span<byte> input, ReadOnlySpan<byte> key, int layer, ulong tree,
        int type, uint pair, uint word2, uint word3)
    {
        key[..N].CopyTo(input);
        WriteAddress(input[N..], layer, tree, type, pair, word2, word3);
    }

    private static void Hash(Span<byte> inputs, int length, Span<byte> nodes, int count)
    {
        if (count == 8) Keccak.Keccak256X8(inputs, length, nodes, N);
        else Th(inputs, length - Prefix, nodes);
    }

    // Only the path index and height change during the climb. Keep the rest of each prefix in place.
    private static void ClimbEight(Span<byte> inputs, Span<byte> nodes, ReadOnlySpan<uint> positions,
        ReadOnlySpan<byte> paths, int stride, int height)
    {
        for (int z = 0; z < height; z++)
        {
            for (int k = 0; k < 8; k++)
            {
                Span<byte> input = inputs.Slice(k * Binary, Binary);
                BinaryPrimitives.WriteUInt32BigEndian(input[(Prefix - 8)..], (uint)(z + 1));
                BinaryPrimitives.WriteUInt32BigEndian(input[(Prefix - 4)..], positions[k] >> (z + 1));
                int side = (int)(positions[k] >> z & 1) * N;
                nodes.Slice(k * N, N).CopyTo(input[(Prefix + side)..]);
                paths.Slice(k * stride + z * N, N).CopyTo(input[(Prefix + N - side)..]);
            }
            Keccak.Keccak256X8(inputs, Binary, nodes, N);
        }
    }

    private static void Fors(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> signatures, ReadOnlySpan<PositionInfo> info,
        ReadOnlySpan<int> indices, Span<byte> inputs, Span<byte> roots, Span<byte> nodes)
    {
        const int opening = (A + 1) * N;
        const int length = Prefix + K * N;
        int count = info.Length;
        Span<uint> positions = stackalloc uint[8];
        // In a batch, lane k follows tree c of signature k. Alone it follows tree c+k.
        for (int c = 0; c < K; c += 8 / count)
        {
            int lanes = Math.Min(8, (K - c) * count);
            int stride = count == 1 ? opening : SignatureSize;
            ReadOnlySpan<byte> parts = signatures[(N + c * opening)..];
            for (int k = 0; k < lanes; k++)
            {
                int s = count == 1 ? 0 : k, t = count == 1 ? c + k : c;
                positions[k] = ((uint)t << A) + (uint)indices[s * K + t];
                Span<byte> input = inputs.Slice(k * Unary, Unary);
                PrefixInput(input, keys[(s * 2 * N)..], 0, info[s].Tree, ForsTree, info[s].Leaf, 0, positions[k]);
                parts.Slice(k * stride, N).CopyTo(input[Prefix..]);
            }
            Hash(inputs, Unary, nodes, lanes);
            if (lanes == 1)
            {
                Climb(inputs, 0, info[0].Tree, ForsTree, info[0].Leaf, positions[0], parts[N..], A, nodes[..N]);
            }
            else
            {
                for (int k = 7; k >= 0; k--)
                    inputs.Slice(k * Unary, Prefix).CopyTo(inputs[(k * Binary)..]);
                ClimbEight(inputs, nodes, positions, parts[N..], stride, A);
            }
            for (int k = 0; k < lanes; k++)
                nodes.Slice(k * N, N).CopyTo(roots[((c + (count == 1 ? k : k * K)) * N)..]);
        }
        for (int k = 0; k < count; k++)
        {
            Span<byte> input = inputs.Slice(k * length, length);
            PrefixInput(input, keys[(k * 2 * N)..], 0, info[k].Tree, ForsRoots, info[k].Leaf, 0, 0);
            roots.Slice(k * K * N, K * N).CopyTo(input[Prefix..]);
        }
        Hash(inputs, length, nodes, count);
    }

    private static void FinishChains(ReadOnlySpan<byte> keys, ReadOnlySpan<PositionInfo> info, int layer,
        ReadOnlySpan<int> digits, Span<byte> inputs, Span<byte> ends, Span<byte> nodes)
    {
        Span<int> offsets = stackalloc int[8];
        for (int step = 0; step < ChainEnd; step++)
        {
            int lanes = 0;
            for (int k = 0; k < info.Length; k++)
            {
                for (int i = 0; i < V; i++)
                {
                    int chain = k * V + i;
                    if (digits[chain] > step) continue;
                    Span<byte> input = inputs.Slice(lanes * Unary, Unary);
                    PrefixInput(input, keys[(k * 2 * N)..], layer, info[k].Tree, Chain, info[k].Leaf, (uint)i, (uint)step);
                    offsets[lanes] = chain * N;
                    ends.Slice(chain * N, N).CopyTo(input[Prefix..]);
                    if (++lanes == 8)
                    {
                        HashChains(inputs, ends, nodes, offsets);
                        lanes = 0;
                    }
                }
            }
            if (lanes > 0) HashChains(inputs, ends, nodes, offsets[..lanes]);
        }
    }

    private static void HashChains(Span<byte> inputs, Span<byte> ends, Span<byte> nodes, ReadOnlySpan<int> offsets)
    {
        Hash(inputs, Unary, nodes, offsets.Length == 1 ? 1 : 8);
        for (int k = 0; k < offsets.Length; k++)
            nodes.Slice(k * N, N).CopyTo(ends[offsets[k]..]);
    }

    internal static int Verify(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> messages, int stride,
        ReadOnlySpan<byte> signatures, int count)
    {
        Span<byte> nodes = stackalloc byte[RootBufferSize];
        int valid = RecoverRoots(keys, messages, stride, signatures, count, nodes);
        if (valid == 0) return 0;
        for (int k = 0; k < count; k++)
            if (!nodes.Slice(k * N, N).SequenceEqual(keys.Slice((k * 2 + 1) * N, N))) valid &= ~(1 << k);
        return valid;
    }

    /// <summary>Returns the lanes that meet the digit target at all three layers. Only those lanes can contribute to the final verdict.</summary>
    /// <remarks>The buffer holds eight 32-byte digests, then the packed 20-byte roots.</remarks>
    internal static int RecoverRoots(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> messages, int stride,
        ReadOnlySpan<byte> signatures, int count, Span<byte> nodes)
    {
        Span<PositionInfo> info = stackalloc PositionInfo[count];
        Span<byte> inputs = stackalloc byte[8 * HashInputSize];
        Span<int> digits = stackalloc int[count * V];
        Span<byte> values = stackalloc byte[count * V * N];
        Span<uint> leaves = stackalloc uint[8];
        for (int k = 0; k < count; k++)
        {
            ReadOnlySpan<byte> key = keys.Slice(k * 2 * N, 2 * N);
            WriteDigestInput(inputs.Slice(k * DigestInputSize, DigestInputSize), signatures.Slice(k * SignatureSize, N),
                key[..N], key[N..], messages.Slice(k * stride, MessageSize));
        }
        if (count == 1) Keccak.Keccak256(inputs[..DigestInputSize], nodes[..32]);
        else Keccak.Keccak256X8(inputs, DigestInputSize, nodes);
        for (int k = 0; k < count; k++)
        {
            ref PositionInfo p = ref info[k];
            p.Index = SplitDigest(nodes[(k * 32)..], digits[(k * K)..]);
            Position(p.Index, 0, out p.Tree, out p.Leaf);
        }
        Fors(keys, signatures, info, digits, inputs, values, nodes);

        int valid = (1 << count) - 1;
        for (int layer = 0; layer < Layers; layer++)
        {
            const int length = Unary + CounterSize;
            ReadOnlySpan<byte> parts = signatures[LayerOffset(layer)..];
            for (int k = 0; k < count; k++)
            {
                ref PositionInfo p = ref info[k];
                Position(p.Index, layer, out p.Tree, out p.Leaf);
                Span<byte> input = inputs.Slice(k * length, length);
                PrefixInput(input, keys[(k * 2 * N)..], layer, p.Tree, Encoding, p.Leaf, 0, 0);
                nodes.Slice(k * N, N).CopyTo(input[Prefix..]);
                parts.Slice(k * SignatureSize, CounterSize).CopyTo(input[Unary..]);
            }
            Hash(inputs, length, nodes, count);
            for (int k = 0; k < count; k++)
            {
                Span<int> row = digits.Slice(k * V, V);
                if ((valid & (1 << k)) == 0 || Digits(nodes[(k * N)..], row) != Target)
                {
                    valid &= ~(1 << k);
                    row.Fill(ChainEnd);
                }
                parts.Slice(k * SignatureSize + CounterSize, V * N).CopyTo(values[(k * V * N)..]);
            }
            if (valid == 0) return 0;
            FinishChains(keys, info, layer, digits, inputs, values, nodes);
            for (int k = 0; k < count; k++)
            {
                Span<byte> input = inputs.Slice(k * HashInputSize, HashInputSize);
                PrefixInput(input, keys[(k * 2 * N)..], layer, info[k].Tree, WotsPk, info[k].Leaf, 0, 0);
                values.Slice(k * V * N, V * N).CopyTo(input[Prefix..]);
            }
            Hash(inputs, HashInputSize, nodes, count);
            if (count == 1)
                Climb(inputs, layer, info[0].Tree, Tree, 0, info[0].Leaf, parts[WotsBytes..], Height(layer), nodes[..N]);
            else
            {
                for (int k = 0; k < 8; k++)
                {
                    leaves[k] = info[k].Leaf;
                    PrefixInput(inputs[(k * Binary)..], keys[(k * 2 * N)..], layer, info[k].Tree, Tree, 0, 0, 0);
                }
                ClimbEight(inputs, nodes, leaves, parts[WotsBytes..], SignatureSize, Height(layer));
            }
        }
        return valid;
    }
}
