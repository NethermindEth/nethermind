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

/// <summary>Verification of eight signatures at once: state k works on signature k only.</summary>
internal static partial class LeanSphincsEngine<TP> where TP : struct, ILeanSphincsPermuter
{
    /// <summary>
    /// Verifies up to eight signatures; bit k of the result is set when signature k is valid. Public key k,
    /// message k (at <paramref name="messageStride"/> bytes apart; zero for one shared message) and signature k
    /// lie one after another in the spans. State k of the eight Keccak states hashes for signature k only, so
    /// different keys, FORS leaves, tree indices and chain lengths need no coordination, and a bad signature
    /// changes its own result only.
    /// </summary>
    /// <remarks>
    /// The states run in lockstep: H_msg (2 calls), FORS tree kappa of every signature together (24 x 11 calls),
    /// T_k (4), and per layer the encoding (1), the chains (64), T_v (8) and the tree path (8 or 10). The chains fit
    /// lockstep because a valid encoding always leaves exactly (2^w - 1) v - T = 64 chain steps: each state walks
    /// its own signature's steps in order. A state whose encoding is invalid drops out of the chains and fails.
    /// For eight valid signatures that is 515 calls with all eight states busy.
    /// </remarks>
    internal static int VerifyX8(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageStride, ReadOnlySpan<byte> signatures, int size)
    {
        Span<ulong> state = stackalloc ulong[StateSize];
        Span<ulong> words = stackalloc ulong[8 * TvWords];
        // Lane-major per-signature values (8 each): PK.seed, PK.root, address lanes, current message or node.
        Span<ulong> pk0 = stackalloc ulong[8], pk1 = stackalloc ulong[8], root0 = stackalloc ulong[8], root1 = stackalloc ulong[8];
        Span<ulong> lane3 = stackalloc ulong[8], lane4 = stackalloc ulong[8], m = stackalloc ulong[16], q = stackalloc ulong[16];
        Span<ulong> idx = stackalloc ulong[8];
        Span<uint> leaf = stackalloc uint[8];
        Span<int> forsLeaves = stackalloc int[8 * K];
        Span<byte> digests = stackalloc byte[8 * 64];
        Span<byte> stepChain = stackalloc byte[8 * 64];
        Span<byte> stepPosition = stackalloc byte[8 * 64];
        Span<sbyte> x = stackalloc sbyte[V];
        ref ulong s = ref MemoryMarshal.GetReference(state);
        ref ulong w = ref MemoryMarshal.GetReference(words);

        // Lanes past the batch size repeat the last signature; they count as failed and are not reported.
        int Pick(int k) => Math.Min(k, size - 1);
        uint alive = (1u << size) - 1;
        for (int k = 0; k < 8; k++)
        {
            ReadOnlySpan<byte> key = publicKeys.Slice(PublicKeySize * Pick(k), PublicKeySize);
            Read(key, out pk0[k], out pk1[k]);
            Read(key[N..], out root0[k], out root1[k]);
        }

        // 1. H_msg(R, PK.seed, PK.root, M): two calls, the counter 0 then 1 (84 bytes each).
        for (int counter = 0; counter < 2; counter++)
        {
            for (int k = 0; k < 8; k++)
            {
                int j = Pick(k);
                ReadOnlySpan<byte> signature = signatures.Slice(SignatureSize * j, SignatureSize);
                ReadOnlySpan<byte> message = messages.Slice(messageStride * j, MessageSize);
                Unsafe.Add(ref s, k) = BinaryPrimitives.ReadUInt64LittleEndian(signature);
                Unsafe.Add(ref s, 8 + k) = BinaryPrimitives.ReadUInt64LittleEndian(signature[8..]);
                Unsafe.Add(ref s, 16 + k) = pk0[k];
                Unsafe.Add(ref s, 24 + k) = pk1[k];
                Unsafe.Add(ref s, 32 + k) = root0[k];
                Unsafe.Add(ref s, 40 + k) = root1[k];
                for (int i = 0; i < 4; i++) Unsafe.Add(ref s, 8 * (6 + i) + k) = BinaryPrimitives.ReadUInt64LittleEndian(message[(8 * i)..]);
            }
            Broadcast(ref s, 10, BinaryPrimitives.ReverseEndianness((uint)counter) | (1UL << 32));
            Tail(ref s, 11);
            TP.Permute(ref s, size);
            for (int k = 0; k < 8; k++)
            {
                if (counter == 0)
                    for (int i = 0; i < 4; i++) BinaryPrimitives.WriteUInt64LittleEndian(digests[(64 * k + 8 * i)..], state[8 * i + k]);
                else BinaryPrimitives.WriteUInt64LittleEndian(digests[(64 * k + 32)..], state[k]);
            }
        }
        for (int k = 0; k < 8; k++)
        {
            idx[k] = SplitDigest(digests.Slice(64 * k, M), forsLeaves.Slice(K * k, K));
            (ulong tree, leaf[k]) = KeyAt(0, idx[k]);
            lane3[k] = TreeLane(tree);
            lane4[k] = Words(3, leaf[k]);
        }

        // 2. Fors.recover: tree kappa of all eight signatures together; the roots go into the input of T_k.
        const int treeBytes = (1 + A) * N;
        for (int kappa = 0; kappa < K; kappa++)
        {
            ForsHead(ref s, pk0, pk1, lane3, lane4);
            Broadcast(ref s, 8, 0x01);
            Tail(ref s, 9);
            for (int k = 0; k < 8; k++)
            {
                ReadOnlySpan<byte> secret = signatures.Slice(SignatureSize * Pick(k) + N + kappa * treeBytes, N);
                Unsafe.Add(ref s, 40 + k) = Words(0, ((uint)kappa << A) + (uint)forsLeaves[K * k + kappa]);
                Unsafe.Add(ref s, 48 + k) = BinaryPrimitives.ReadUInt64LittleEndian(secret);
                Unsafe.Add(ref s, 56 + k) = BinaryPrimitives.ReadUInt64LittleEndian(secret[8..]);
            }
            TP.Permute(ref s, size);
            for (int z = 0; z < A; z++)
            {
                state[..16].CopyTo(q);
                ForsHead(ref s, pk0, pk1, lane3, lane4);
                Broadcast(ref s, 10, 0x01);
                Tail(ref s, 11);
                for (int k = 0; k < 8; k++)
                {
                    int sk = forsLeaves[K * k + kappa];
                    ReadOnlySpan<byte> sibling = signatures.Slice(SignatureSize * Pick(k) + N + kappa * treeBytes + N + N * z, N);
                    ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(sibling), p1 = BinaryPrimitives.ReadUInt64LittleEndian(sibling[8..]);
                    ulong mask = 0UL - (ulong)((sk >> z) & 1); // all ones when the node is a right child
                    Unsafe.Add(ref s, 40 + k) = Words((uint)(z + 1), (((uint)kappa << A) + (uint)sk) >> (z + 1));
                    ulong swap0 = (p0 ^ q[k]) & mask, swap1 = (p1 ^ q[8 + k]) & mask;
                    Unsafe.Add(ref s, 48 + k) = q[k] ^ swap0;
                    Unsafe.Add(ref s, 56 + k) = q[8 + k] ^ swap1;
                    Unsafe.Add(ref s, 64 + k) = p0 ^ swap0;
                    Unsafe.Add(ref s, 72 + k) = p1 ^ swap1;
                }
                TP.Permute(ref s, size);
            }
            CopyLane(ref w, 6 + 2 * kappa, ref s, 0);
            CopyLane(ref w, 7 + 2 * kappa, ref s, 1);
        }
        CopyLane(ref w, 0, ref MemoryMarshal.GetReference(pk0), 0);
        CopyLane(ref w, 1, ref MemoryMarshal.GetReference(pk1), 0);
        Broadcast(ref w, 2, 0);
        CopyLane(ref w, 3, ref MemoryMarshal.GetReference(lane3), 0);
        for (int k = 0; k < 8; k++) words[32 + k] = Words(4, leaf[k]);
        Broadcast(ref w, 5, 0);
        Sponge(ref s, ref w, TkWords, size);
        state[..16].CopyTo(m);

        // 3. The layers.
        for (int layer = 0; layer < D; layer++)
        {
            ulong lane2 = Words((uint)layer, 0);
            int height = Height(layer), offset = LayerOffset(layer);
            for (int k = 0; k < 8; k++)
            {
                (ulong tree, leaf[k]) = KeyAt(layer, idx[k]);
                lane3[k] = TreeLane(tree);
            }

            // The encoding: D = Th(PK.seed, enc(l, tau, 7, e, 0, 0), M_l || BE32(c_l)).
            Head8(ref s, pk0, pk1, lane2, lane3);
            for (int k = 0; k < 8; k++)
            {
                uint counter = BinaryPrimitives.ReadUInt32BigEndian(signatures[(SignatureSize * Pick(k) + offset)..]);
                Unsafe.Add(ref s, 32 + k) = Words(7, leaf[k]);
                Unsafe.Add(ref s, 64 + k) = BinaryPrimitives.ReverseEndianness(counter) | (1UL << 32);
            }
            Broadcast(ref s, 5, 0);
            CopyLane(ref s, 6, ref MemoryMarshal.GetReference(m), 0);
            CopyLane(ref s, 7, ref MemoryMarshal.GetReference(m), 1);
            Tail(ref s, 9);
            TP.Permute(ref s, size);
            alive &= ValidEncodings(ref s, Target);

            // Each surviving state lists its own 64 chain steps (chain i from x_i to 3) and starts T_v's input with
            // the revealed chain values; a step reads the chain's current value there and writes the next one back.
            for (int k = 0; k < 8; k++)
            {
                ReadOnlySpan<byte> values = signatures.Slice(SignatureSize * Pick(k) + offset + 4, V * N);
                for (int i = 0; i < 2 * V; i++) words[8 * (6 + i) + k] = BinaryPrimitives.ReadUInt64LittleEndian(values[(8 * i)..]);
                lane4[k] = Words(0, leaf[k]);
                if ((alive >> k & 1) == 0) continue;
                Digits(state[k], state[8 + k], x);
                int t = 64 * k;
                for (int i = 0; i < V; i++)
                {
                    for (int mu = x[i]; mu < ChainEnd; mu++)
                    {
                        stepChain[t] = (byte)i;
                        stepPosition[t] = (byte)mu;
                        t++;
                    }
                }
            }
            int active = BitOperations.PopCount(alive);
            for (int step = 0; step < 64 && active > 0; step++)
            {
                Head8(ref s, pk0, pk1, lane2, lane3);
                CopyLane(ref s, 4, ref MemoryMarshal.GetReference(lane4), 0);
                Broadcast(ref s, 8, 0x01);
                Tail(ref s, 9);
                for (int k = 0; k < 8; k++)
                {
                    if ((alive >> k & 1) == 0) continue;
                    int i = stepChain[64 * k + step];
                    Unsafe.Add(ref s, 40 + k) = Words((uint)i, stepPosition[64 * k + step]);
                    Unsafe.Add(ref s, 48 + k) = words[8 * (6 + 2 * i) + k];
                    Unsafe.Add(ref s, 56 + k) = words[8 * (7 + 2 * i) + k];
                }
                TP.Permute(ref s, active);
                for (int k = 0; k < 8; k++)
                {
                    if ((alive >> k & 1) == 0) continue;
                    int i = stepChain[64 * k + step];
                    words[8 * (6 + 2 * i) + k] = state[k];
                    words[8 * (7 + 2 * i) + k] = state[8 + k];
                }
            }

            // T_v of the chain ends: the Merkle leaf.
            CopyLane(ref w, 0, ref MemoryMarshal.GetReference(pk0), 0);
            CopyLane(ref w, 1, ref MemoryMarshal.GetReference(pk1), 0);
            Broadcast(ref w, 2, lane2);
            CopyLane(ref w, 3, ref MemoryMarshal.GetReference(lane3), 0);
            for (int k = 0; k < 8; k++) words[32 + k] = Words(1, leaf[k]);
            Broadcast(ref w, 5, 0);
            Sponge(ref s, ref w, TvWords, size);

            // Tree.fold up the path to the root of the tree: M_{l+1}.
            ulong nodeType = Words(2, 0);
            for (int z = 0; z < height; z++)
            {
                state[..16].CopyTo(q);
                Head8(ref s, pk0, pk1, lane2, lane3);
                Broadcast(ref s, 4, nodeType);
                Broadcast(ref s, 10, 0x01);
                Tail(ref s, 11);
                for (int k = 0; k < 8; k++)
                {
                    ReadOnlySpan<byte> sibling = signatures.Slice(SignatureSize * Pick(k) + offset + 4 + V * N + N * z, N);
                    ulong p0 = BinaryPrimitives.ReadUInt64LittleEndian(sibling), p1 = BinaryPrimitives.ReadUInt64LittleEndian(sibling[8..]);
                    ulong mask = 0UL - (ulong)((leaf[k] >> z) & 1);
                    Unsafe.Add(ref s, 40 + k) = Words((uint)(z + 1), leaf[k] >> (z + 1));
                    ulong swap0 = (p0 ^ q[k]) & mask, swap1 = (p1 ^ q[8 + k]) & mask;
                    Unsafe.Add(ref s, 48 + k) = q[k] ^ swap0;
                    Unsafe.Add(ref s, 56 + k) = q[8 + k] ^ swap1;
                    Unsafe.Add(ref s, 64 + k) = p0 ^ swap0;
                    Unsafe.Add(ref s, 72 + k) = p1 ^ swap1;
                }
                TP.Permute(ref s, size);
            }
            state[..16].CopyTo(m);
        }

        // 4. Accept exactly when M_3 = PK.root.
        int result = 0;
        for (int k = 0; k < size; k++)
            if ((alive >> k & 1) != 0 && m[k] == root0[k] && m[8 + k] == root1[k]) result |= 1 << k;
        return result;
    }

    /// <summary>Lanes 0 to 3 from per-state PK.seed and tree lanes and a common layer lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Head8(ref ulong s, Span<ulong> pk0, Span<ulong> pk1, ulong lane2, Span<ulong> lane3)
    {
        CopyLane(ref s, 0, ref MemoryMarshal.GetReference(pk0), 0);
        CopyLane(ref s, 1, ref MemoryMarshal.GetReference(pk1), 0);
        Broadcast(ref s, 2, lane2);
        CopyLane(ref s, 3, ref MemoryMarshal.GetReference(lane3), 0);
    }

    /// <summary>Lanes 0 to 4 of a FORS_TREE hash: per-state PK.seed, layer 0, tree, type 3 with the key pair.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ForsHead(ref ulong s, Span<ulong> pk0, Span<ulong> pk1, Span<ulong> lane3, Span<ulong> lane4)
    {
        Head8(ref s, pk0, pk1, 0, lane3);
        CopyLane(ref s, 4, ref MemoryMarshal.GetReference(lane4), 0);
    }
}
