// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Nethermind.PQ.Primitives;

/// <summary>The parameters of HORS and FORS: k indices of a bits each (trees of 2^a leaves).</summary>
/// <remarks>
/// The digest that gives the indices has no randomizer, so a forger can try messages before any is signed.
/// FORS: a signature is also valid for every message with the same k a bits. Finding two such messages costs about
/// 2^(k a / 2) hashes, so k a has to be at least twice the security level in bits. The parameters of SLH-DSA are
/// smaller, because its digest has a randomizer that the signer chooses.
/// HORS: all k indices point into one set of 2^a values, so a signature is also valid for every message whose
/// indices are among the revealed ones. After r signatures of messages that the forger did not choose, about
/// k (a - log2(r k)) bits of security are left (Reyzin and Reyzin, "Better than BiBa"), and fewer when the forger
/// chooses them. A large k with a small a reveals most of the values with one signature.
/// </remarks>
public sealed class ForestParameters
{
    /// <summary>Creates parameters: a from 1 to 20 bits per index, k from 1 to 65535 indices (trees, for FORS).</summary>
    public ForestParameters(int a, int k)
    {
        if (a is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(a));
        if (k is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(k));
        A = a;
        K = k;
    }

    /// <summary>The bits per index: a tree has 2^a leaves, HORS has t = 2^a secret values.</summary>
    public int A { get; }

    /// <summary>The number of revealed secret values (and, for FORS, of trees).</summary>
    public int K { get; }

    /// <summary>The bytes of the digest that are used: k a bits, rounded up.</summary>
    public int DigestLength => (K * A + 7) / 8;
}

/// <summary>
/// HORS: a few-time signature with t = 2^a secret values of which a signature reveals k, in the form with a hash tree over the public values.
/// </summary>
/// <remarks>
/// Secret value i is <c>PRF(seed, T(SkHors, position i))</c>, leaf i of the tree is <c>Th(P, T(HorsLeaf, position i), sk_i)</c> and the
/// tree above them is hashed with <c>T(HorsNode, height, position)</c>; the public key is the root. This is the form of HORS with the
/// compressed public key (HORST of SPHINCS), the only one with a one-hash public key. The digest is the
/// <see cref="PrimitivesHash.MessageDigest"/> without randomizer; the k indices are its first k a bits in groups of a, top bit of byte 0 first.
/// A signature is, for each index in turn, the secret value followed by the a sibling nodes of its path to the root: k (a + 1) n bytes.
/// Each signature reveals up to k values, so the security falls with every signature made with the same key; a bound
/// on the number of signatures is up to the user. Verification checks that every path leads to the public key.
/// </remarks>
public static class Hors
{
    /// <summary>The length of a signature in bytes: k (a + 1) n.</summary>
    public static int SignatureLength(PrimitivesContext context, ForestParameters parameters) => parameters.K * (parameters.A + 1) * context.N;

    /// <summary>Derives the public key (n bytes) from the 32-byte seed.</summary>
    public static void GenerateKey(PrimitivesContext context, ForestParameters parameters, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address = default) =>
        Forest.GenerateKey(context, parameters, fors: false, seed, publicKey, address);

    /// <summary>Signs a message; the signature buffer must have <see cref="SignatureLength"/> bytes.</summary>
    public static void Sign(PrimitivesContext context, ForestParameters parameters, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address = default) =>
        Forest.Sign(context, parameters, fors: false, seed, message, signature, address);

    /// <summary>Checks a signature against a public key.</summary>
    public static bool Verify(PrimitivesContext context, ForestParameters parameters, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address = default) =>
        Forest.Verify(context, parameters, fors: false, publicKey, message, signature, address);

    /// <summary>The k indices of a digest (each below 2^a).</summary>
    public static void Indices(ForestParameters parameters, ReadOnlySpan<byte> digest, Span<int> indices) => Forest.Indices(parameters, digest, indices);
}

/// <summary>
/// FORS, the few-time signature of SLH-DSA: k binary trees of 2^a leaves, one revealed leaf per tree.
/// </summary>
/// <remarks>
/// Leaf j of tree i has the secret <c>PRF(seed, T(SkFors, chain i, position j))</c> and the value <c>Th(P, T(ForsLeaf, chain i, position j), sk)</c>; the node
/// at height h and position j of tree i is <c>Th(P, T(ForsNode, height h, chain i, position j), left || right)</c>; the public key is
/// <c>Th(P, T(ForsRoots), root_0 || ... || root_{k-1})</c>. The digest (<see cref="PrimitivesHash.MessageDigest"/> without randomizer) is cut into k indices of a bits, the
/// first from the top bits of byte 0; index i selects the leaf in tree i. A signature is, for each tree, the secret value and the a
/// sibling nodes of the path: k (a + 1) n bytes. The trees are built in groups so that memory stays bounded and all trees of a group are hashed
/// level by level in full batches.
/// </remarks>
public static class Fors
{
    /// <summary>The length of a signature in bytes: k (a + 1) n.</summary>
    public static int SignatureLength(PrimitivesContext context, ForestParameters parameters) => parameters.K * (parameters.A + 1) * context.N;

    /// <summary>Derives the public key (n bytes) from the 32-byte seed.</summary>
    public static void GenerateKey(PrimitivesContext context, ForestParameters parameters, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address = default) =>
        Forest.GenerateKey(context, parameters, fors: true, seed, publicKey, address);

    /// <summary>Signs a message; the signature buffer must have <see cref="SignatureLength"/> bytes.</summary>
    public static void Sign(PrimitivesContext context, ForestParameters parameters, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address = default) =>
        Forest.Sign(context, parameters, fors: true, seed, message, signature, address);

    /// <summary>Checks a signature against a public key.</summary>
    public static bool Verify(PrimitivesContext context, ForestParameters parameters, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address = default) =>
        Forest.Verify(context, parameters, fors: true, publicKey, message, signature, address);

    /// <summary>The k indices of a digest (each below 2^a).</summary>
    public static void Indices(ForestParameters parameters, ReadOnlySpan<byte> digest, Span<int> indices) => Forest.Indices(parameters, digest, indices);
}

/// <summary>The common engine of HORS (one tree, k indices) and FORS (k trees, one index each).</summary>
internal static class Forest
{
    private const long GroupBytes = 8 << 20;

    internal static void Indices(ForestParameters parameters, ReadOnlySpan<byte> digest, Span<int> indices)
    {
        if (digest.Length < parameters.DigestLength) throw new ArgumentException("The digest is too short.", nameof(digest));
        if (indices.Length != parameters.K) throw new ArgumentException("The index buffer must have k entries.", nameof(indices));
        PrimitivesHash.ExtractDigits(digest, parameters.A, indices);
    }

    private static byte SecretKind(bool fors) => fors ? Tweak.SkFors : Tweak.SkHors;

    private static byte LeafKind(bool fors) => fors ? Tweak.ForsLeaf : Tweak.HorsLeaf;

    private static byte NodeKind(bool fors) => fors ? Tweak.ForsNode : Tweak.HorsNode;

    /// <summary>Offset in nodes of level h in a buffer that holds g trees level by level.</summary>
    private static int LevelOffset(int g, int a, int h) => g * ((1 << (a + 1)) - (1 << (a - h + 1)));

    private static int GroupSize(PrimitivesContext context, int a, int trees)
    {
        long perTree = (2L << a) * context.N;
        return (int)Math.Clamp(GroupBytes / perTree, 1, trees);
    }

    /// <summary>Builds g trees (numbers firstTree to firstTree + g - 1) level by level into <paramref name="buffer"/>.</summary>
    private static void Build(PrimitivesContext context, ReadOnlySpan<ulong> seed, ForestParameters p, bool fors, KeyAddress address, int firstTree, int g, Span<ulong> buffer)
    {
        int n = context.NLanes, a = p.A;
        PrimitivesHash.LeafLevel(context, seed, SecretKind(fors), LeafKind(fors), address.Tree, address.Index, (uint)firstTree, a, g << a, ref buffer[0]);
        for (int h = 1; h <= a; h++)
            PrimitivesHash.NodeLevel(context, NodeKind(fors), (byte)h, address.Tree, address.Index, (uint)firstTree, a - h, g << (a - h),
                ref buffer[LevelOffset(g, a, h - 1) * n], ref buffer[LevelOffset(g, a, h) * n]);
    }

    internal static void GenerateKey(PrimitivesContext context, ForestParameters p, bool fors, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address)
    {
        if (publicKey.Length != context.N) throw new ArgumentException("The public key buffer must have n bytes.", nameof(publicKey));
        int n = context.NLanes, a = p.A, trees = fors ? p.K : 1, g = GroupSize(context, a, trees);
        Span<ulong> seedLanes = stackalloc ulong[4];
        ulong[] buffer = Pool.Ulongs(g * (2 << a) * n), roots = Pool.Ulongs(trees * n);
        try
        {
            Lanes.LoadSeed(seed, seedLanes);
            for (int first = 0; first < trees; first += g)
            {
                int count = Math.Min(g, trees - first);
                Build(context, seedLanes, p, fors, address, first, count, buffer);
                for (int t = 0; t < count; t++) buffer.AsSpan((LevelOffset(count, a, a) + t) * n, n).CopyTo(roots.AsSpan((first + t) * n));
            }
            Span<ulong> pk = stackalloc ulong[4];
            if (fors)
            {
                Span<ulong> t0 = stackalloc ulong[1], t1 = stackalloc ulong[1];
                t0[0] = Tweak.T0(Tweak.ForsRoots, 0, 0, address.Tree);
                t1[0] = Tweak.T1(address.Index, 0);
                PrimitivesHash.HashX8(context.Prefix, t0, t1, ref roots[0], 0, trees * n, ref pk[0], 0, n, 1);
            }
            else roots.AsSpan(0, n).CopyTo(pk);
            Lanes.Store(pk[..n], publicKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(seedLanes));
            Pool.Return(buffer, secret: true);
            Pool.Return(roots);
        }
    }

    internal static void Sign(PrimitivesContext context, ForestParameters p, bool fors, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address)
    {
        int n = context.NLanes, nBytes = context.N, a = p.A, k = p.K, trees = fors ? k : 1, g = GroupSize(context, a, trees), element = (a + 1) * nBytes;
        if (signature.Length != k * element) throw new ArgumentException("The signature buffer has the wrong length.", nameof(signature));
        Span<ulong> seedLanes = stackalloc ulong[4];
        Span<byte> digest = p.DigestLength <= 1024 ? stackalloc byte[p.DigestLength] : new byte[p.DigestLength];
        Span<int> indices = k <= 1024 ? stackalloc int[k] : new int[k];
        ulong[] buffer = Pool.Ulongs(g * (2 << a) * n), secrets = Pool.Ulongs(k * n), t0 = Pool.Ulongs(k), t1 = Pool.Ulongs(k);
        try
        {
            Lanes.LoadSeed(seed, seedLanes);
            PrimitivesHash.MessageDigest(context, address, default, message, digest);
            Indices(p, digest, indices);
            // The revealed secret values, all at once.
            for (int e = 0; e < k; e++)
            {
                t0[e] = Tweak.T0(SecretKind(fors), 0, (ushort)(fors ? e : 0), address.Tree);
                t1[e] = Tweak.T1(address.Index, (uint)indices[e]);
            }
            PrimitivesHash.HashMany(seedLanes, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref secrets[0], n, n, k);
            for (int e = 0; e < k; e++) Lanes.Store(secrets.AsSpan(e * n, n), signature.Slice(e * element, nBytes));
            // The paths, tree group by tree group.
            for (int first = 0; first < trees; first += g)
            {
                int count = Math.Min(g, trees - first);
                Build(context, seedLanes, p, fors, address, first, count, buffer);
                for (int e = 0; e < k; e++)
                {
                    int tree = fors ? e : 0;
                    if (tree < first || tree >= first + count) continue;
                    for (int h = 0; h < a; h++)
                    {
                        int node = (tree - first << (a - h)) + ((indices[e] >> h) ^ 1);
                        Lanes.Store(buffer.AsSpan((LevelOffset(count, a, h) + node) * n, n), signature.Slice(e * element + (1 + h) * nBytes, nBytes));
                    }
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(seedLanes));
            Pool.Return(buffer, secret: true);
            Pool.Return(secrets, secret: true);
            Pool.Return(t0);
            Pool.Return(t1);
        }
    }

    internal static bool Verify(PrimitivesContext context, ForestParameters p, bool fors, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address)
    {
        int n = context.NLanes, nBytes = context.N, a = p.A, k = p.K, element = (a + 1) * nBytes;
        if (publicKey.Length != nBytes || signature.Length != k * element) return false;
        Span<byte> digest = p.DigestLength <= 1024 ? stackalloc byte[p.DigestLength] : new byte[p.DigestLength];
        Span<int> indices = k <= 1024 ? stackalloc int[k] : new int[k];
        PrimitivesHash.MessageDigest(context, address, default, message, digest);
        Indices(p, digest, indices);
        ulong[] current = Pool.Ulongs(k * n), pairs = Pool.Ulongs(k * 2 * n), t0 = Pool.Ulongs(k), t1 = Pool.Ulongs(k);
        try
        {
            for (int e = 0; e < k; e++)
            {
                Lanes.Load(signature.Slice(e * element, nBytes), current.AsSpan(e * n, n));
                t0[e] = Tweak.T0(LeafKind(fors), 0, (ushort)(fors ? e : 0), address.Tree);
                t1[e] = Tweak.T1(address.Index, (uint)indices[e]);
            }
            PrimitivesHash.HashMany(context.Prefix, t0, t1, ref current[0], n, n, ref current[0], n, n, k);
            for (int h = 1; h <= a; h++)
            {
                for (int e = 0; e < k; e++)
                {
                    bool right = (indices[e] >> (h - 1) & 1) != 0;
                    Span<ulong> own = pairs.AsSpan(e * 2 * n + (right ? n : 0), n), sibling = pairs.AsSpan(e * 2 * n + (right ? 0 : n), n);
                    current.AsSpan(e * n, n).CopyTo(own);
                    Lanes.Load(signature.Slice(e * element + h * nBytes, nBytes), sibling);
                    t0[e] = Tweak.T0(NodeKind(fors), (byte)h, (ushort)(fors ? e : 0), address.Tree);
                    t1[e] = Tweak.T1(address.Index, (uint)(indices[e] >> h));
                }
                PrimitivesHash.HashMany(context.Prefix, t0, t1, ref pairs[0], 2 * n, 2 * n, ref current[0], n, n, k);
            }
            Span<ulong> pk = stackalloc ulong[4];
            Span<byte> got = stackalloc byte[32];
            if (fors)
            {
                t0[0] = Tweak.T0(Tweak.ForsRoots, 0, 0, address.Tree);
                t1[0] = Tweak.T1(address.Index, 0);
                PrimitivesHash.HashX8(context.Prefix, t0, t1, ref current[0], 0, k * n, ref pk[0], 0, n, 1);
                Lanes.Store(pk[..n], got[..nBytes]);
                return CryptographicOperations.FixedTimeEquals(got[..nBytes], publicKey);
            }
            bool all = true;
            for (int e = 0; e < k; e++)
            {
                Lanes.Store(current.AsSpan(e * n, n), got[..nBytes]);
                all &= CryptographicOperations.FixedTimeEquals(got[..nBytes], publicKey);
            }
            return all;
        }
        finally
        {
            Pool.Return(current);
            Pool.Return(pairs);
            Pool.Return(t0);
            Pool.Return(t1);
        }
    }
}
