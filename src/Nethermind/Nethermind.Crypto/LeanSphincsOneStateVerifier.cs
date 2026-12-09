// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.PQ.Ethereum.LeanSphincs;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincs;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsLanes;

namespace Nethermind.Crypto;

/// <summary>leanSPHINCS verification on one Keccak state, one permutation per hash.</summary>
/// <remarks>
/// It reaches the verdict of <see cref="LeanSphincsEngine{TP}.Verify"/>, which runs the same hashes eight states at a
/// time: a zkVM proves each Keccak-f, so there the eight-state layout only adds the idle states' permutations. Each
/// tweakable hash is one <see cref="ILeanSphincsPermuter.PermuteOne"/> (513 per signature); H_msg is two more, in
/// <see cref="Nethermind.Core.Crypto.KeccakHash"/>.
/// </remarks>
[SkipLocalsInit]
internal static class LeanSphincsOneStateVerifier<TP> where TP : struct, ILeanSphincsPermuter
{
    private const int KeccakLanes = 25;

    /// <inheritdoc cref="LeanSphincs.Verify"/>
    internal static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || message.Length != MessageSize || signature.Length != SignatureSize) return false;
        Read(publicKey, out ulong pk0, out ulong pk1);
        Read(publicKey[N..], out ulong root0, out ulong root1);
        Span<ulong> state = stackalloc ulong[KeccakLanes];

        Span<byte> digest = stackalloc byte[M];
        Span<int> leaves = stackalloc int[K];
        LeanSphincsEngine<TP>.Digest(signature[..N], publicKey, message, digest);
        ulong idx = LeanSphincsEngine<TP>.SplitDigest(digest, leaves);

        (ulong tau0, uint e0) = LeanSphincsEngine<TP>.KeyAt(0, idx);
        Span<ulong> roots = stackalloc ulong[2 * K];
        ForsRecover(state, pk0, pk1, tau0, e0, leaves, signature.Slice(N, ForsBytes), roots);
        LeanSphincsEngine<TP>.Compress(pk0, pk1, 0, TreeLane(tau0), Words(4, e0), roots, out ulong m0, out ulong m1);

        Span<ulong> values = stackalloc ulong[2 * V];
        for (int layer = 0; layer < D; layer++)
        {
            (ulong tau, uint e) = LeanSphincsEngine<TP>.KeyAt(layer, idx);
            ulong a2 = Words((uint)layer, 0), a3 = TreeLane(tau);
            ReadOnlySpan<byte> part = signature[LayerOffset(layer)..];
            if (!Encode(state, pk0, pk1, a2, a3, e, m0, m1, BinaryPrimitives.ReadUInt32BigEndian(part), out ulong d0, out ulong d1)) return false;
            ReadValues(part.Slice(4, V * N), values);
            Chains(state, pk0, pk1, a2, a3, e, d0, d1, values);
            LeanSphincsEngine<TP>.Compress(pk0, pk1, a2, a3, Words(1, e), values, out m0, out m1);
            LeanSphincsEngine<TP>.TreeFold(pk0, pk1, a2, a3, e, Height(layer), part.Slice(4 + V * N, Height(layer) * N), ref m0, ref m1);
        }

        return m0 == root0 && m1 == root1;
    }

    /// <summary>Fors.recover: each tree's secret hashed to its leaf and folded to the root.</summary>
    private static void ForsRecover(Span<ulong> state, ulong pk0, ulong pk1, ulong tau, uint e, ReadOnlySpan<int> leaves, ReadOnlySpan<byte> opening, Span<ulong> roots)
    {
        ulong a3 = TreeLane(tau), treeType = Words(3, e);
        const int treeBytes = (1 + A) * N;
        for (int kappa = 0; kappa < K; kappa++)
        {
            ReadOnlySpan<byte> tree = opening.Slice(kappa * treeBytes, treeBytes);
            uint position = ((uint)kappa << A) + (uint)leaves[kappa];
            Read(tree, out ulong q0, out ulong q1);
            Head(state, pk0, pk1, 0, a3, treeType, Words(0, position));
            state[6] = q0;
            state[7] = q1;
            Permute(state, 8, out q0, out q1);
            for (int z = 0; z < A; z++)
            {
                Read(tree[(N + N * z)..], out ulong p0, out ulong p1);
                bool right = ((leaves[kappa] >> z) & 1) != 0;
                Head(state, pk0, pk1, 0, a3, treeType, Words((uint)(z + 1), position >> (z + 1)));
                state[6] = right ? p0 : q0;
                state[7] = right ? p1 : q1;
                state[8] = right ? q0 : p0;
                state[9] = right ? q1 : p1;
                Permute(state, 10, out q0, out q1);
            }

            roots[2 * kappa] = q0;
            roots[2 * kappa + 1] = q1;
        }
    }

    /// <summary>Enc(K, M, c) for the signed counter: false unless its digits sum to the target; D as two lanes.</summary>
    private static bool Encode(Span<ulong> state, ulong pk0, ulong pk1, ulong lane2, ulong lane3, uint e, ulong m0, ulong m1, uint counter, out ulong d0, out ulong d1)
    {
        Head(state, pk0, pk1, lane2, lane3, Words(7, e), 0);
        state[6] = m0;
        state[7] = m1;
        // BE32(c), then the padding byte 0x01: the input is 68 bytes.
        state[8] = BinaryPrimitives.ReverseEndianness(counter) | (1UL << 32);
        state[RateLanes - 1] = Pad;
        TP.PermuteOne(ref MemoryMarshal.GetReference(state));
        d0 = state[0];
        d1 = state[1];
        const ulong high = 0xAAAAAAAAAAAAAAAAUL, low = 0x5555555555555555UL;
        int sum = 2 * (BitOperations.PopCount(d0 & high) + BitOperations.PopCount(d1 & high)) +
                  BitOperations.PopCount(d0 & low) + BitOperations.PopCount(d1 & low);
        return sum == Target;
    }

    /// <summary>Advances chain i of the key (lane2, lane3, e) from its signed position, digit i of D, to the end.</summary>
    private static void Chains(Span<ulong> state, ulong pk0, ulong pk1, ulong lane2, ulong lane3, uint e, ulong d0, ulong d1, Span<ulong> values)
    {
        Span<sbyte> from = stackalloc sbyte[V];
        LeanSphincsEngine<TP>.Digits(d0, d1, from);
        ulong hashType = Words(0, e);
        for (int i = 0; i < V; i++)
        {
            ulong v0 = values[2 * i], v1 = values[2 * i + 1];
            for (int mu = from[i]; mu < ChainEnd; mu++)
            {
                Head(state, pk0, pk1, lane2, lane3, hashType, Words((uint)i, (uint)mu));
                state[6] = v0;
                state[7] = v1;
                Permute(state, 8, out v0, out v1);
            }

            values[2 * i] = v0;
            values[2 * i + 1] = v1;
        }
    }

    /// <summary>Clears the state and sets PK.seed and the address, lanes 0 to 5.</summary>
    private static void Head(Span<ulong> state, ulong pk0, ulong pk1, ulong lane2, ulong lane3, ulong lane4, ulong lane5)
    {
        state.Clear();
        state[0] = pk0;
        state[1] = pk1;
        state[2] = lane2;
        state[3] = lane3;
        state[4] = lane4;
        state[5] = lane5;
    }

    /// <summary>Pads an input that ends at lane <paramref name="end"/>, permutes, and returns the 16-byte hash value.</summary>
    private static void Permute(Span<ulong> state, int end, out ulong lo, out ulong hi)
    {
        state[end] = 0x01;
        state[RateLanes - 1] = Pad;
        TP.PermuteOne(ref MemoryMarshal.GetReference(state));
        lo = state[0];
        hi = state[1];
    }
}
