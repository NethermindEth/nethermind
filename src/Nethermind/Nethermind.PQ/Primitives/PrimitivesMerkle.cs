// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nethermind.PQ.Primitives;

/// <summary>The kind of one-time signature under a Merkle tree.</summary>
public sealed class OneTimeScheme
{
    private OneTimeScheme(string name, OneTimeKind kind)
    {
        Name = name;
        Kind = kind;
    }

    internal OneTimeKind Kind { get; }

    /// <summary>A readable name such as "WOTS+ w=16".</summary>
    public string Name { get; }

    /// <summary>The length of one signature of this kind in bytes.</summary>
    public int SignatureLength(PrimitivesContext context) => Kind.SignatureLength(context);

    /// <summary>The Lamport signature, <see cref="Lamport"/>.</summary>
    public static OneTimeScheme ForLamport() => new("Lamport", Lamport.Kind);

    /// <summary>Winternitz with chain width w (4, 16 or 256), <see cref="Wots"/>.</summary>
    public static OneTimeScheme ForWots(int w) => new($"WOTS w={w}", Wots.KindFor(w));

    /// <summary>WOTS+ with chain width w (4, 16 or 256), <see cref="WotsPlus"/>.</summary>
    public static OneTimeScheme ForWotsPlus(int w) => new($"WOTS+ w={w}", WotsPlus.KindFor(w));

    /// <summary>Target-sum Winternitz, <see cref="TargetSum"/>.</summary>
    public static OneTimeScheme ForTargetSum(TargetSumParameters parameters) =>
        new($"target sum v={parameters.Dimension} b={parameters.Base} T={parameters.TargetSum}", parameters.Kind);
}

/// <summary>Verification of the plain Merkle signature scheme.</summary>
/// <remarks>
/// A signature is the index of the leaf (4 bytes, little-endian), the one-time signature of that leaf, and the h sibling nodes of the
/// path from the leaf to the root (n bytes each). The public key is the root.
/// </remarks>
public static class MerkleSignature
{
    /// <summary>The length of a signature for a tree of height <paramref name="height"/>: 4 + one-time signature + h n.</summary>
    public static int SignatureLength(PrimitivesContext context, OneTimeScheme scheme, int height) => 4 + scheme.SignatureLength(context) + height * context.N;

    /// <summary>Checks a signature against the root of the tree (<paramref name="tree"/> is the tree number in the tweaks).</summary>
    public static bool Verify(PrimitivesContext context, OneTimeScheme scheme, int height, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, uint tree = 0)
    {
        if (height is < 1 or > MerkleSignatureKey.MaximumHeight) throw new ArgumentOutOfRangeException(nameof(height));
        int n = context.NLanes, nBytes = context.N, oneTime = scheme.SignatureLength(context);
        if (publicKey.Length != nBytes || signature.Length != 4 + oneTime + height * nBytes) return false;
        uint index = BinaryPrimitives.ReadUInt32LittleEndian(signature);
        if (index >= 1u << height) return false;
        Span<ulong> pair = stackalloc ulong[8], t0 = stackalloc ulong[1], t1 = stackalloc ulong[1], node = stackalloc ulong[4];
        if (!scheme.Kind.Recover(context, message, signature.Slice(4, oneTime), new KeyAddress(tree, index), node[..n])) return false;
        ReadOnlySpan<byte> path = signature[(4 + oneTime)..];
        for (int level = 1; level <= height; level++)
        {
            bool right = (index >> (level - 1) & 1) != 0;
            node[..n].CopyTo(pair.Slice(right ? n : 0, n));
            Lanes.Load(path.Slice((level - 1) * nBytes, nBytes), pair.Slice(right ? 0 : n, n));
            t0[0] = Tweak.T0(Tweak.MerkleNode, (byte)level, 0, tree);
            t1[0] = Tweak.T1(0, index >> level);
            PrimitivesHash.HashX8(context.Prefix, t0, t1, ref pair[0], 0, 2 * n, ref node[0], 0, n, 1);
        }
        Span<byte> root = stackalloc byte[32];
        Lanes.Store(node[..n], root[..nBytes]);
        return CryptographicOperations.FixedTimeEquals(root[..nBytes], publicKey);
    }
}

/// <summary>
/// The private key of the plain Merkle signature scheme: a tree of 2^h one-time keys of one kind, held in memory, with the
/// number of the next unused key. A key is used once: the index is advanced before the signature is made and is never given
/// out twice.
/// </summary>
/// <remarks>
/// Leaf i is the public key of the one-time key at address (tree, i) derived from the seed; the node at level l (1 to h) and position j is
/// <c>Th(P, T(MerkleNode, height l, position j, tree), left || right)</c>; the public key is the root. The tree takes (2^(h+1) - 1) n bytes. To keep
/// the state after a restart, store <see cref="NextIndex"/> together with the seed and pass it to <see cref="CreateAtIndex"/>; losing it and reusing
/// an index breaks the scheme. The object is for use by one signer; <see cref="Sign"/> is locked.
/// </remarks>
public sealed class MerkleSignatureKey : IDisposable
{
    /// <summary>The largest height of the tree.</summary>
    public const int MaximumHeight = 20;

    private readonly PrimitivesContext _context;
    private readonly OneTimeScheme _scheme;
    private readonly ulong[] _seed;
    private readonly ulong[] _tree;
    private readonly uint _treeNumber;
    private readonly object _lock = new();
    private uint _next;
    private bool _disposed;

    private MerkleSignatureKey(PrimitivesContext context, OneTimeScheme scheme, int height, ulong[] seed, ulong[] tree, uint treeNumber, uint next)
    {
        _context = context;
        _scheme = scheme;
        Height = height;
        _seed = seed;
        _tree = tree;
        _treeNumber = treeNumber;
        _next = next;
    }

    /// <summary>The height h of the tree.</summary>
    public int Height { get; }

    /// <summary>The number of leaves, 2^h.</summary>
    public long LeafCount => 1L << Height;

    /// <summary>The index of the key that the next signature will use (equal to <see cref="LeafCount"/> when the key is used up).</summary>
    public long NextIndex => _next;

    /// <summary>How many signatures are left.</summary>
    public long Remaining => LeafCount - _next;

    /// <summary>The length of a signature.</summary>
    public int SignatureLength => MerkleSignature.SignatureLength(_context, _scheme, Height);

    private static int LevelOffset(int height, int level) => (1 << (height + 1)) - (1 << (height - level + 1));

    /// <summary>The public key: the root of the tree, n bytes.</summary>
    public byte[] PublicKey
    {
        get
        {
            byte[] root = new byte[_context.N];
            Lanes.Store(_tree.AsSpan(LevelOffset(Height, Height) * _context.NLanes, _context.NLanes), root);
            return root;
        }
    }

    /// <summary>Builds the tree of a new key from the seed; its first signature uses the one-time key 0.</summary>
    /// <remarks>
    /// The method takes no index: a key that has signed is built again by <see cref="CreateAtIndex"/>, which also
    /// takes the number of threads.
    /// </remarks>
    public static MerkleSignatureKey Create(PrimitivesContext context, OneTimeScheme scheme, int height, ReadOnlySpan<byte> seed, uint tree = 0) =>
        CreateAtIndex(context, scheme, height, seed, tree, 0);

    /// <summary>
    /// Builds the tree from the seed for a key whose next signature uses the one-time key <paramref name="nextIndex"/>,
    /// for a caller that stores the seed and the index.
    /// </summary>
    /// <param name="tree">The tree number in the addresses of the key: with one seed, each number is a key of its own.</param>
    /// <param name="nextIndex">The index of the first one-time key that no released signature has used.</param>
    /// <param name="maxDegreeOfParallelism">
    /// The number of threads for the leaves; zero or less means all processors. The result does not depend on it.
    /// </param>
    public static MerkleSignatureKey CreateAtIndex(PrimitivesContext context, OneTimeScheme scheme, int height, ReadOnlySpan<byte> seed, uint tree, long nextIndex, int maxDegreeOfParallelism = 1)
    {
        if (height is < 1 or > MaximumHeight) throw new ArgumentOutOfRangeException(nameof(height));
        if (nextIndex < 0 || nextIndex > 1L << height) throw new ArgumentOutOfRangeException(nameof(nextIndex));
        int n = context.NLanes;
        ulong[] seedLanes = new ulong[4], nodes = new ulong[((1 << (height + 1)) - 1) * n];
        Lanes.LoadSeed(seed, seedLanes);
        int batch = scheme.Kind.KeyBatch, leaves = 1 << height, chunks = (leaves + batch - 1) / batch;
        void Chunk(int chunk)
        {
            int first = chunk * batch, count = Math.Min(batch, leaves - first);
            scheme.Kind.PublicKeys(context, seedLanes, tree, (uint)first, count, nodes.AsSpan(first * n, count * n));
        }
        int threads = maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
        if (threads > 1 && chunks > 1)
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = threads }, Chunk);
        else
            for (int chunk = 0; chunk < chunks; chunk++) Chunk(chunk);
        for (int level = 1; level <= height; level++)
            PrimitivesHash.NodeLevel(context, Tweak.MerkleNode, (byte)level, tree, 0, 0, height - level, 1 << (height - level),
                ref nodes[LevelOffset(height, level - 1) * n], ref nodes[LevelOffset(height, level) * n]);
        return new MerkleSignatureKey(context, scheme, height, seedLanes, nodes, tree, (uint)nextIndex);
    }

    /// <summary>
    /// Signs a message with the next unused one-time key and advances the index. Throws <see cref="InvalidOperationException"/> when every key has been used.
    /// </summary>
    /// <exception cref="ArgumentException">The signature buffer has the wrong length or overlaps the message.</exception>
    public void Sign(ReadOnlySpan<byte> message, Span<byte> signature)
    {
        if (signature.Length != SignatureLength) throw new ArgumentException("The signature buffer has the wrong length.", nameof(signature));
        if (message.Overlaps(signature)) throw new ArgumentException("The signature buffer must be separate from the message.", nameof(signature));
        int n = _context.NLanes, nBytes = _context.N, oneTime = _scheme.SignatureLength(_context);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_next >= LeafCount) throw new InvalidOperationException("Every one-time key of this tree has been used.");
            uint index = _next++;
            BinaryPrimitives.WriteUInt32LittleEndian(signature, index);
            _scheme.Kind.Sign(_context, _seed, message, new KeyAddress(_treeNumber, index), signature.Slice(4, oneTime), out _);
            for (int level = 1; level <= Height; level++)
            {
                long sibling = (index >> (level - 1)) ^ 1;
                Lanes.Store(_tree.AsSpan((int)(LevelOffset(Height, level - 1) + sibling) * n, n), signature.Slice(4 + oneTime + (level - 1) * nBytes, nBytes));
            }
        }
    }

    /// <summary>Wipes the seed.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Array.Clear(_seed);
        }
    }
}
