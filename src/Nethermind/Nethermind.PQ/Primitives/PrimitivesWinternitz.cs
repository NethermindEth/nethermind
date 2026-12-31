// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;

namespace Nethermind.PQ.Primitives;

/// <summary>
/// The Winternitz one-time signature with a checksum, chain width w = 4, 16 or 256, with the plain iterated hash.
/// </summary>
/// <remarks>
/// The 32-byte message digest (<see cref="PrimitivesHash.MessageDigest"/>, no randomizer) is cut into len1 = 256 / log2(w) digits
/// of log2(w) bits, the first digit from the top bits of byte 0. The checksum C = sum(w - 1 - d_i) is written in len2 more
/// digits, most significant first, with len2 the smallest number such that w^len2 &gt; len1 (w - 1). There are L = len1 + len2 chains
/// (w = 4: 128 + 5, w = 16: 64 + 3, w = 256: 32 + 2). Chain i starts at the secret
/// <c>PRF(seed, T(SkWots, chain i))</c> and applies <c>x -> Th(P, T(WotsChain, tree, key), x)</c> w - 1 times: the same function at every step
/// of every chain of the key (classic Winternitz; compare <see cref="WotsPlus"/>). The public key is the root of the hash tree
/// over the L chain ends (kind WotsNode, odd node lifted, as the L-tree of XMSS). The signature is the L chain values at the
/// positions d_i. Raising a message digit lowers the checksum, which would need a chain walked backwards: that is what the
/// checksum is for. A key signs one message.
/// </remarks>
public static class Wots
{
    /// <summary>The length of a signature in bytes for chain width <paramref name="w"/>: L n.</summary>
    public static int SignatureLength(PrimitivesContext context, int w) => KindFor(w).SignatureLength(context);

    /// <summary>The number of chains L for chain width w.</summary>
    public static int ChainCount(int w) => KindFor(w).Chains;

    /// <summary>Derives the public key (n bytes) from the 32-byte seed.</summary>
    public static void GenerateKey(PrimitivesContext context, int w, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address = default) =>
        KindFor(w).GenerateKey(context, seed, publicKey, address);

    /// <summary>Signs a message; the signature buffer must have <see cref="SignatureLength"/> bytes. Use a key once.</summary>
    public static void Sign(PrimitivesContext context, int w, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address = default) =>
        KindFor(w).Sign(context, seed, message, signature, address, out _);

    /// <summary>Checks a signature against a public key.</summary>
    public static bool Verify(PrimitivesContext context, int w, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address = default) =>
        KindFor(w).Verify(context, publicKey, message, signature, address);

    /// <summary>The digits of a 32-byte digest followed by the checksum digits (L numbers below w): what the chains are walked to.</summary>
    public static void Encode(int w, ReadOnlySpan<byte> digest, Span<int> digits) => KindFor(w).Encode(digest, digits);

    internal static WinternitzKind KindFor(int w) => WinternitzKind.Get(w, plus: false);
}

/// <summary>
/// WOTS+ in the style of XMSS: Winternitz with chain width w = 4, 16 or 256 and a tweak that names every step.
/// </summary>
/// <remarks>
/// The digits, the checksum, the secrets and the signature are those of <see cref="Wots"/>. The difference is the chain step: step j
/// of chain i is <c>x -> Th(P, T(WotsPlusChain, chain i, position j, tree, key), x)</c>, so every step of every chain of every key is a
/// differently keyed hash. XMSS (RFC 8391) gets the same effect with a bitmask: <c>x_{j+1} = F(K, x_j xor r_j)</c> with a fresh
/// pseudorandom key K and mask r_j per step, because the security proof of WOTS+ needs every step to be an independent function
/// and needs the inputs masked so that one preimage of a target value does not serve for many steps and keys. Here the tweak is
/// part of the hashed string, so each step is its own random-oracle-like function and the bitmask is not needed (the same
/// reasoning as in SPHINCS+ with its "simple" tweakable hash, whose bitmasks are dropped, and in the hash of the
/// Ethereum proposals). The public key is the root of the hash tree over the chain ends (kind WotsPlusNode).
/// </remarks>
public static class WotsPlus
{
    /// <summary>The length of a signature in bytes for chain width <paramref name="w"/>: L n.</summary>
    public static int SignatureLength(PrimitivesContext context, int w) => KindFor(w).SignatureLength(context);

    /// <summary>The number of chains L for chain width w.</summary>
    public static int ChainCount(int w) => KindFor(w).Chains;

    /// <summary>Derives the public key (n bytes) from the 32-byte seed.</summary>
    public static void GenerateKey(PrimitivesContext context, int w, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address = default) =>
        KindFor(w).GenerateKey(context, seed, publicKey, address);

    /// <summary>Signs a message; the signature buffer must have <see cref="SignatureLength"/> bytes. Use a key once.</summary>
    public static void Sign(PrimitivesContext context, int w, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address = default) =>
        KindFor(w).Sign(context, seed, message, signature, address, out _);

    /// <summary>Checks a signature against a public key.</summary>
    public static bool Verify(PrimitivesContext context, int w, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address = default) =>
        KindFor(w).Verify(context, publicKey, message, signature, address);

    internal static WinternitzKind KindFor(int w) => WinternitzKind.Get(w, plus: true);
}

/// <summary>Winternitz with checksum, plain (<see cref="Wots"/>) or with per-step tweaks (<see cref="WotsPlus"/>).</summary>
internal sealed class WinternitzKind : OneTimeKind
{
    private static readonly WinternitzKind[] Instances = [new(4, false), new(16, false), new(256, false), new(4, true), new(16, true), new(256, true)];

    private readonly int _w, _bits, _len1, _len2;
    private readonly bool _plus;

    private WinternitzKind(int w, bool plus)
    {
        _w = w;
        _plus = plus;
        _bits = w switch { 4 => 2, 16 => 4, _ => 8 };
        _len1 = 256 / _bits;
        long maximum = (long)_len1 * (w - 1);
        for (long power = w; power <= maximum; power *= w) _len2++;
        _len2++;
    }

    internal static WinternitzKind Get(int w, bool plus)
    {
        int index = w switch { 4 => 0, 16 => 1, 256 => 2, _ => throw new ArgumentOutOfRangeException(nameof(w), "The chain width must be 4, 16 or 256.") };
        return Instances[index + (plus ? 3 : 0)];
    }

    internal int Chains => _len1 + _len2;

    internal override int SignatureLength(PrimitivesContext context) => Chains * context.N;

    internal override int KeyBatch => 16;

    private byte ChainKind => _plus ? Tweak.WotsPlusChain : Tweak.WotsChain;

    private byte NodeKind => _plus ? Tweak.WotsPlusNode : Tweak.WotsNode;

    private ulong ChainT0(int chain, uint tree) => _plus ? Tweak.T0(ChainKind, 0, (ushort)chain, tree) : Tweak.T0(ChainKind, 0, 0, tree);

    private ulong PositionStep => _plus ? 1UL << 32 : 0;

    internal void Encode(ReadOnlySpan<byte> digest, Span<int> digits)
    {
        if (digest.Length != 32) throw new ArgumentException("The digest must have 32 bytes.", nameof(digest));
        if (digits.Length != Chains) throw new ArgumentException("The digit buffer must have L entries.", nameof(digits));
        PrimitivesHash.ExtractDigits(digest, _bits, digits[.._len1]);
        int checksum = 0;
        for (int i = 0; i < _len1; i++) checksum += _w - 1 - digits[i];
        for (int j = Chains - 1; j >= _len1; j--, checksum /= _w) digits[j] = checksum % _w;
    }

    internal override void PublicKeys(PrimitivesContext context, ReadOnlySpan<ulong> seed, uint tree, uint firstKey, int count, Span<ulong> publicKeys)
    {
        int n = context.NLanes, chains = Chains, jobs = count * chains;
        ulong[] values = Pool.Ulongs(jobs * n), t0 = Pool.Ulongs(jobs), t1 = Pool.Ulongs(jobs);
        int[] steps = Pool.Ints(jobs);
        try
        {
            for (int c = 0; c < count; c++)
                for (int i = 0; i < chains; i++)
                {
                    t0[c * chains + i] = Tweak.T0(Tweak.SkWots, 0, (ushort)i, tree);
                    t1[c * chains + i] = Tweak.T1(firstKey + (uint)c, 0);
                }
            PrimitivesHash.HashMany(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref values[0], n, n, jobs);
            for (int c = 0; c < count; c++)
                for (int i = 0; i < chains; i++)
                {
                    t0[c * chains + i] = ChainT0(i, tree);
                    steps[c * chains + i] = _w - 1;
                }
            PrimitivesHash.RunChains(context, values, t0, t1, steps, jobs, PositionStep);
            for (int c = 0; c < count; c++)
            {
                Span<ulong> ends = values.AsSpan(c * chains * n, chains * n);
                PrimitivesHash.Reduce(context, NodeKind, tree, firstKey + (uint)c, 0, ends, chains);
                ends[..n].CopyTo(publicKeys[(c * n)..]);
            }
        }
        finally
        {
            Pool.Return(values, secret: true);
            Pool.Return(t0);
            Pool.Return(t1);
            Pool.Return(steps);
        }
    }

    internal override void Sign(PrimitivesContext context, ReadOnlySpan<ulong> seed, ReadOnlySpan<byte> message, KeyAddress address, Span<byte> signature, out int attempts)
    {
        attempts = 1;
        int n = context.NLanes, nBytes = context.N, chains = Chains;
        Span<byte> digest = stackalloc byte[32];
        PrimitivesHash.MessageDigest(context, address, default, message, digest);
        Span<int> digits = stackalloc int[chains];
        Encode(digest, digits);
        ulong[] values = Pool.Ulongs(chains * n), t0 = Pool.Ulongs(chains), t1 = Pool.Ulongs(chains);
        int[] steps = Pool.Ints(chains);
        try
        {
            for (int i = 0; i < chains; i++)
            {
                t0[i] = Tweak.T0(Tweak.SkWots, 0, (ushort)i, address.Tree);
                t1[i] = Tweak.T1(address.Index, 0);
            }
            PrimitivesHash.HashMany(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref values[0], n, n, chains);
            for (int i = 0; i < chains; i++)
            {
                t0[i] = ChainT0(i, address.Tree);
                steps[i] = digits[i];
            }
            PrimitivesHash.RunChains(context, values, t0, t1, steps, chains, PositionStep);
            for (int i = 0; i < chains; i++) Lanes.Store(values.AsSpan(i * n, n), signature.Slice(i * nBytes, nBytes));
        }
        finally
        {
            Pool.Return(values, secret: true);
            Pool.Return(t0);
            Pool.Return(t1);
            Pool.Return(steps);
        }
    }

    internal override bool Recover(PrimitivesContext context, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address, Span<ulong> publicKey)
    {
        if (signature.Length != SignatureLength(context)) return false;
        int n = context.NLanes, nBytes = context.N, chains = Chains;
        Span<byte> digest = stackalloc byte[32];
        PrimitivesHash.MessageDigest(context, address, default, message, digest);
        Span<int> digits = stackalloc int[chains];
        Encode(digest, digits);
        ulong[] values = Pool.Ulongs(chains * n), t0 = Pool.Ulongs(chains), t1 = Pool.Ulongs(chains);
        int[] steps = Pool.Ints(chains);
        try
        {
            for (int i = 0; i < chains; i++)
            {
                Lanes.Load(signature.Slice(i * nBytes, nBytes), values.AsSpan(i * n, n));
                t0[i] = ChainT0(i, address.Tree);
                t1[i] = Tweak.T1(address.Index, _plus ? (uint)digits[i] : 0);
                steps[i] = _w - 1 - digits[i];
            }
            PrimitivesHash.RunChains(context, values, t0, t1, steps, chains, PositionStep);
            PrimitivesHash.Reduce(context, NodeKind, address.Tree, address.Index, 0, values, chains);
            values.AsSpan(0, n).CopyTo(publicKey);
            return true;
        }
        finally
        {
            Pool.Return(values);
            Pool.Return(t0);
            Pool.Return(t1);
            Pool.Return(steps);
        }
    }
}
