// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT
// Vendored from NethermindEth/nethermind-pq; see PQ/README.md.

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincs;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsLanes;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// A leanSPHINCS private key: the 32-byte SK.seed, the seeds derived from it and the top tree of the hypertree,
/// which is public data that the key keeps so that signing need not rebuild it. Dispose the key to clear the seeds.
/// </summary>
/// <remarks>
/// Signing is deterministic and stateless; a key may sign at most 2^30 messages. One key can be used from several
/// threads (signatures are made one at a time). With <c>maxDegreeOfParallelism</c> above one, key generation and
/// signing spread their independent trees and counter searches over that many threads; the result is the same.
/// </remarks>
[SkipLocalsInit]
internal sealed class LeanSphincsPrivateKey : IDisposable
{
    private const int TopNodes = (2 << H2) - 1;          // 2,047 nodes of the top tree
    private const int LowNodes = (2 << H0) - 1;          // 511 nodes of a tree of layer 0 or 1
    private const int LeafChunk = 16;                    // leaves per work item of tree building
    private const int GrindChunk = 512;                  // counters per work item of a parallel counter search

    private KeySeeds _seeds;
    private readonly byte[] _skPrf = new byte[32];
    private readonly byte[] _publicKey = new byte[PublicKeySize];
    private readonly ulong[] _topTree = new ulong[2 * TopNodes];
    private readonly Lock _sync = new();
    private bool _disposed;

    // Scratch of one signature, owned by the key (guarded by _sync).
    private readonly ulong[] _lowTrees = new ulong[2 * 2 * LowNodes];
    private readonly ulong[] _forsRoots = new ulong[2 * K];
    private readonly ulong[] _forsOpenings = new ulong[2 * K * (1 + A)];
    private readonly int[] _forsLeaves = new int[K];
    private readonly ulong[] _layerTree = new ulong[D];
    private readonly uint[] _layerLeaf = new uint[D];
    private readonly ulong[] _messages = new ulong[2 * D];
    private readonly long[] _counters = new long[D];
    private readonly ulong[] _encodings = new ulong[2 * D];
    private long _nextGrindItem;

    private LeanSphincsPrivateKey() { }

    /// <summary>The 32-byte public key: PK.seed then PK.root. It stays readable after the key is disposed.</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>Creates a key from a fresh random seed.</summary>
    /// <param name="maxDegreeOfParallelism">The number of threads that build the top tree; zero or less means all processors.</param>
    public static LeanSphincsPrivateKey Generate(int maxDegreeOfParallelism = 1)
    {
        Span<byte> seed = stackalloc byte[SeedSize];
        RandomNumberGenerator.Fill(seed);
        try { return FromSeed(seed, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Creates the key of a 32-byte SK.seed: derives PK.seed and SK.prf and builds the top tree.</summary>
    /// <param name="seed">SK.seed, 32 bytes.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads that build the top tree; zero or less means all processors.</param>
    public static LeanSphincsPrivateKey FromSeed(ReadOnlySpan<byte> seed, int maxDegreeOfParallelism = 1) =>
        FromSeed<DefaultPermuter>(seed, maxDegreeOfParallelism);

    internal static LeanSphincsPrivateKey FromSeed<TP>(ReadOnlySpan<byte> seed, int maxDegreeOfParallelism) where TP : struct, ILeanSphincsPermuter
    {
        if (seed.Length != SeedSize) throw new ArgumentException($"The seed must be {SeedSize} bytes.", nameof(seed));
        if (maxDegreeOfParallelism <= 0) maxDegreeOfParallelism = Environment.ProcessorCount;
        LeanSphincsPrivateKey key = new();
        LeanSphincsEngine<TP>.DeriveKeys(seed, key._publicKey.AsSpan(0, N), key._skPrf);
        Read(key._publicKey, out key._seeds.Pk0, out key._seeds.Pk1);
        key._seeds.Sk0 = BinaryPrimitives.ReadUInt64LittleEndian(seed);
        key._seeds.Sk1 = BinaryPrimitives.ReadUInt64LittleEndian(seed[8..]);
        key._seeds.Sk2 = BinaryPrimitives.ReadUInt64LittleEndian(seed[16..]);
        key._seeds.Sk3 = BinaryPrimitives.ReadUInt64LittleEndian(seed[24..]);

        // The top tree: 1,024 leaves in work items of 16, then its nodes.
        const int items = (1 << H2) / LeafChunk;
        if (maxDegreeOfParallelism == 1)
        {
            for (int item = 0; item < items; item++) key.TopLeaves<TP>(item);
        }
        else
        {
            Parallel.For(0, items, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, key.TopLeaves<TP>);
        }
        LeanSphincsEngine<TP>.TreeNodes(key._topTree, H2, key._seeds.Pk0, key._seeds.Pk1, Words(D - 1, 0), 0, Words(2, 0), 0);
        int root = LeanSphincsEngine<TP>.NodeOffset(H2, H2);
        Write(key._publicKey.AsSpan(N), key._topTree[2 * root], key._topTree[2 * root + 1]);
        return key;
    }

    private void TopLeaves<TP>(int item) where TP : struct, ILeanSphincsPermuter
    {
        for (int e0 = item * LeafChunk; e0 < (item + 1) * LeafChunk; e0 += 8)
            LeanSphincsEngine<TP>.WotsLeavesX8(_seeds, D - 1, 0, (uint)e0, _topTree.AsSpan(2 * e0, 16));
    }

    /// <summary>Signs a 32-byte message; the signature is deterministic.</summary>
    /// <param name="message">The message, 32 bytes.</param>
    /// <param name="signature">Room for the signature: at least <see cref="LeanSphincs.SignatureSize"/> bytes.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors. The signature does not depend on it.</param>
    public void Sign(ReadOnlySpan<byte> message, Span<byte> signature, int maxDegreeOfParallelism = 1) =>
        Sign<DefaultPermuter>(message, signature, maxDegreeOfParallelism);

    internal void Sign<TP>(ReadOnlySpan<byte> message, Span<byte> signature, int maxDegreeOfParallelism) where TP : struct, ILeanSphincsPermuter
    {
        if (message.Length != MessageSize) throw new ArgumentException($"The message must be {MessageSize} bytes.", nameof(message));
        if (signature.Length < SignatureSize) throw new ArgumentException($"The signature needs {SignatureSize} bytes.", nameof(signature));
        if (maxDegreeOfParallelism <= 0) maxDegreeOfParallelism = Environment.ProcessorCount;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            signature = signature[..SignatureSize];

            // 2. R = PRF_msg(SK.prf, PK.seed, M'), then idx and s from H_msg(R, PK.seed, PK.root, M).
            Span<byte> digest = stackalloc byte[M];
            LeanSphincsEngine<TP>.Randomizer(_skPrf, _publicKey.AsSpan(0, N), message, signature[..N]);
            LeanSphincsEngine<TP>.Digest(signature[..N], _publicKey, message, digest);
            ulong idx = LeanSphincsEngine<TP>.SplitDigest(digest, _forsLeaves);
            for (int layer = 0; layer < D; layer++) (_layerTree[layer], _layerLeaf[layer]) = LeanSphincsEngine<TP>.KeyAt(layer, idx);

            // 3 and 4, the trees: FORS and the trees of layers 0 and 1 (the top tree is kept by the key).
            const int leafItems = 2 * (1 << H0) / LeafChunk, items = leafItems + K;
            if (maxDegreeOfParallelism == 1)
            {
                for (int item = 0; item < items; item++) SignItem<TP>(item);
            }
            else
            {
                Parallel.For(0, items, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, SignItem<TP>);
            }
            for (int layer = 0; layer < 2; layer++)
            {
                Span<ulong> tree = _lowTrees.AsSpan(2 * LowNodes * layer, 2 * LowNodes);
                LeanSphincsEngine<TP>.TreeNodes(tree, H0, _seeds.Pk0, _seeds.Pk1, Words((uint)layer, 0), TreeLane(_layerTree[layer]), Words(2, 0), 0);
                int root = LeanSphincsEngine<TP>.NodeOffset(H0, H0);
                _messages[2 * (layer + 1)] = tree[2 * root];
                _messages[2 * (layer + 1) + 1] = tree[2 * root + 1];
            }
            LeanSphincsEngine<TP>.Compress(_seeds.Pk0, _seeds.Pk1, 0, TreeLane(_layerTree[0]), Words(4, _layerLeaf[0]), _forsRoots,
                out _messages[0], out _messages[1]);

            // 4, the one-time signatures: the least valid counter of each layer, then the chains up to the positions.
            if (maxDegreeOfParallelism == 1)
            {
                for (int layer = 0; layer < D; layer++)
                {
                    _counters[layer] = LeanSphincsEngine<TP>.Grind(_seeds.Pk0, _seeds.Pk1, Words((uint)layer, 0), TreeLane(_layerTree[layer]),
                        _layerLeaf[layer], _messages[2 * layer], _messages[2 * layer + 1], 0, CounterLimit,
                        out _encodings[2 * layer], out _encodings[2 * layer + 1]);
                }
            }
            else
            {
                _counters.AsSpan().Fill(long.MaxValue);
                _nextGrindItem = 0;
                Parallel.For(0, maxDegreeOfParallelism, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, _ => GrindWorker<TP>());
            }

            // 5. R, the FORS opening, then (c_l, sigma_l, P_l) for each layer.
            LeanSphincsLanes.WriteValues(signature.Slice(N, ForsBytes), _forsOpenings);
            Span<sbyte> from = stackalloc sbyte[V];
            Span<sbyte> to = stackalloc sbyte[V];
            Span<ulong> values = stackalloc ulong[2 * V];
            Span<ulong> path = stackalloc ulong[2 * H2];
            from.Fill(-1);
            for (int layer = 0; layer < D; layer++)
            {
                long counter = _counters[layer];
                if (counter < 0 || counter >= (long)CounterLimit) throw new InvalidOperationException("Every counter of a one-time signature failed.");
                Span<byte> part = signature.Slice(LayerOffset(layer), 4 + V * N + Height(layer) * N);
                BinaryPrimitives.WriteUInt32BigEndian(part, (uint)counter);
                LeanSphincsEngine<TP>.Digits(_encodings[2 * layer], _encodings[2 * layer + 1], to);
                LeanSphincsEngine<TP>.Chains(_seeds, Words((uint)layer, 0), TreeLane(_layerTree[layer]), _layerLeaf[layer], from, to, values);
                LeanSphincsLanes.WriteValues(part.Slice(4, V * N), values);
                ReadOnlySpan<ulong> tree = layer == 2 ? _topTree : _lowTrees.AsSpan(2 * LowNodes * layer, 2 * LowNodes);
                LeanSphincsEngine<TP>.AuthPath(tree, Height(layer), _layerLeaf[layer], path);
                LeanSphincsLanes.WriteValues(part.Slice(4 + V * N), path[..(2 * Height(layer))]);
            }
        }
    }

    /// <summary>One work item of signing: 16 leaves of the tree of layer 0 or 1, or one FORS tree.</summary>
    private void SignItem<TP>(int item) where TP : struct, ILeanSphincsPermuter
    {
        const int perLayer = (1 << H0) / LeafChunk;
        if (item < 2 * perLayer)
        {
            int layer = item / perLayer, first = item % perLayer * LeafChunk;
            Span<ulong> tree = _lowTrees.AsSpan(2 * LowNodes * layer, 2 * LowNodes);
            for (int e0 = first; e0 < first + LeafChunk; e0 += 8)
                LeanSphincsEngine<TP>.WotsLeavesX8(_seeds, layer, _layerTree[layer], (uint)e0, tree.Slice(2 * e0, 16));
        }
        else
        {
            int kappa = item - 2 * perLayer;
            Span<ulong> nodes = stackalloc ulong[2 * ((2 << A) - 1)];
            LeanSphincsEngine<TP>.ForsTree(_seeds, _layerTree[0], _layerLeaf[0], kappa, _forsLeaves[kappa], nodes,
                _forsOpenings.AsSpan(2 * (1 + A) * kappa, 2 * (1 + A)), _forsRoots.AsSpan(2 * kappa, 2));
        }
    }

    /// <summary>
    /// A worker of the parallel counter search of the three layers. Work items (a layer and 512 counters) are taken
    /// in increasing order of their counters, and an item is skipped only when a valid counter below it is already
    /// known, so every counter below the least valid one is tested and the least one is found exactly.
    /// </summary>
    private void GrindWorker<TP>() where TP : struct, ILeanSphincsPermuter
    {
        while (true)
        {
            long item = Interlocked.Increment(ref _nextGrindItem) - 1;
            int layer = (int)(item % D);
            long start = item / D * GrindChunk;
            if (start >= (long)CounterLimit) return;
            if (Volatile.Read(ref _counters[0]) < start && Volatile.Read(ref _counters[1]) < start && Volatile.Read(ref _counters[2]) < start) return;
            if (Volatile.Read(ref _counters[layer]) < start) continue;
            long found = LeanSphincsEngine<TP>.Grind(_seeds.Pk0, _seeds.Pk1, Words((uint)layer, 0), TreeLane(_layerTree[layer]), _layerLeaf[layer],
                _messages[2 * layer], _messages[2 * layer + 1], (ulong)start, (ulong)(start + GrindChunk), out ulong d0, out ulong d1);
            if (found < 0) continue;
            lock (_encodings)
            {
                if (found < _counters[layer])
                {
                    _encodings[2 * layer] = d0;
                    _encodings[2 * layer + 1] = d1;
                    Volatile.Write(ref _counters[layer], found);
                }
            }
        }
    }

    /// <summary>Clears the secret seeds. The key cannot sign afterwards.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _seeds = default;
            CryptographicOperations.ZeroMemory(_skPrf);
            Array.Clear(_topTree);
            Array.Clear(_lowTrees);
            Array.Clear(_forsOpenings);
        }
    }
}
