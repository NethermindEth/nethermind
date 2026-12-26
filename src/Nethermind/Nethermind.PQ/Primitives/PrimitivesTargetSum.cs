// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nethermind.PQ.Primitives;

/// <summary>The parameters of a target-sum Winternitz scheme: v chains, digit base b and the target sum.</summary>
public sealed class TargetSumParameters
{
    /// <summary>The length of the randomizer in a signature.</summary>
    public const int RandomizerLength = 16;

    /// <summary>The instance of Ethereum's proposals with 58 chains of base 4 and target sum 106.</summary>
    public static TargetSumParameters V58 { get; } = new(58, 4, 106);

    /// <summary>The instance of Ethereum's proposals with 64 chains of base 4 and target sum 128.</summary>
    public static TargetSumParameters V64 { get; } = new(64, 4, 128);

    /// <summary>Creates parameters: 1 to 65535 chains, a base that is a power of two from 2 to 256, a target sum from 0 to v (base - 1).</summary>
    public TargetSumParameters(int dimension, int digitBase, int targetSum)
    {
        if (dimension is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(dimension));
        if (digitBase is < 2 or > 256 || !BitOperations.IsPow2(digitBase)) throw new ArgumentOutOfRangeException(nameof(digitBase), "The base must be a power of two from 2 to 256.");
        if (targetSum < 0 || targetSum > dimension * (digitBase - 1)) throw new ArgumentOutOfRangeException(nameof(targetSum));
        Dimension = dimension;
        Base = digitBase;
        TargetSum = targetSum;
        BitsPerDigit = BitOperations.Log2((uint)digitBase);
        Kind = new TargetSumKind(this);
    }

    /// <summary>The number of chains v.</summary>
    public int Dimension { get; }

    /// <summary>The digit base b.</summary>
    public int Base { get; }

    /// <summary>The sum that the digits of the message digest must have.</summary>
    public int TargetSum { get; }

    /// <summary>The bits of the digest that make up one digit.</summary>
    public int BitsPerDigit { get; }

    /// <summary>The bytes of the digest that are used: v log2(b) bits, rounded up.</summary>
    public int DigestLength => (Dimension * BitsPerDigit + 7) / 8;

    internal TargetSumKind Kind { get; }
}

/// <summary>
/// Target-sum Winternitz: v chains of base b without checksum chains; the signer retries randomizers until the digits of the
/// digest add up to a fixed target.
/// </summary>
/// <remarks>
/// The digest is <c>MessageDigest(P, T(Message, ..., block), randomizer, message)</c> as in <see cref="PrimitivesHash.MessageDigest"/> (as many 32-byte
/// blocks as v log2(b) bits need); the first v log2(b) bits, top bit of byte 0 first, are v digits d_i. A signature is valid only if
/// sum(d_i) = target. A forger who walks chains forward gets digits that are larger in some places and not smaller anywhere; their
/// sum then exceeds the target, so no checksum is needed. The chains are those of <see cref="WotsPlus"/> (step j of chain i is
/// <c>Th(P, T(TargetSumChain, chain i, position j, tree, key), x)</c>, b - 1 steps in all, secrets <c>PRF(seed, T(SkTargetSum, chain i))</c>); the public key is the
/// hash tree root over the v chain ends (kind TargetSumNode). Signing walks exactly target steps, verifying v (b - 1) - target steps.
/// The randomizer is 16 bytes: the first 8 are <c>Keccak-256(seed || T(SkRandom, tree, key) || message)</c> cut to 8 bytes, the last 8 the
/// attempt counter r = 0, 1, 2, ... (little-endian); the signer returns the first r for which the sum matches. The signature is the randomizer
/// followed by the v chain values. The signer tries eight counters per call of the permutation. A key signs one message.
/// </remarks>
public static class TargetSum
{
    /// <summary>The length of a signature in bytes: 16 + v n.</summary>
    public static int SignatureLength(PrimitivesContext context, TargetSumParameters parameters) => parameters.Kind.SignatureLength(context);

    /// <summary>The probability that the digits of a random digest add up to the target: the expected number of signing attempts is its inverse.</summary>
    public static double TargetProbability(TargetSumParameters parameters)
    {
        double[] distribution = new double[parameters.Dimension * (parameters.Base - 1) + 1];
        distribution[0] = 1;
        int top = 0;
        for (int i = 0; i < parameters.Dimension; i++)
        {
            top += parameters.Base - 1;
            for (int s = top; s >= 0; s--)
            {
                double sum = 0;
                for (int d = 0; d < parameters.Base && d <= s; d++) sum += distribution[s - d];
                distribution[s] = sum / parameters.Base;
            }
        }
        return distribution[parameters.TargetSum];
    }

    /// <summary>The digits of a digest (v numbers below the base).</summary>
    public static void Encode(TargetSumParameters parameters, ReadOnlySpan<byte> digest, Span<int> digits)
    {
        if (digest.Length < parameters.DigestLength) throw new ArgumentException("The digest is too short.", nameof(digest));
        if (digits.Length != parameters.Dimension) throw new ArgumentException("The digit buffer must have v entries.", nameof(digits));
        PrimitivesHash.ExtractDigits(digest, parameters.BitsPerDigit, digits);
    }

    /// <summary>Derives the public key (n bytes) from the 32-byte seed.</summary>
    public static void GenerateKey(PrimitivesContext context, TargetSumParameters parameters, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address = default) =>
        parameters.Kind.GenerateKey(context, seed, publicKey, address);

    /// <summary>Signs a message; the signature buffer must have <see cref="SignatureLength"/> bytes. Use a key once.</summary>
    public static void Sign(PrimitivesContext context, TargetSumParameters parameters, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address = default) =>
        parameters.Kind.Sign(context, seed, message, signature, address, out _);

    /// <summary>Signs a message and reports how many randomizers were tried.</summary>
    public static void Sign(PrimitivesContext context, TargetSumParameters parameters, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, out int attempts, KeyAddress address = default) =>
        parameters.Kind.Sign(context, seed, message, signature, address, out attempts);

    /// <summary>Checks a signature against a public key.</summary>
    public static bool Verify(PrimitivesContext context, TargetSumParameters parameters, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address = default) =>
        parameters.Kind.Verify(context, publicKey, message, signature, address);
}

internal sealed class TargetSumKind(TargetSumParameters parameters) : OneTimeKind
{
    private const long MaximumAttempts = 1L << 28;

    internal override int SignatureLength(PrimitivesContext context) => TargetSumParameters.RandomizerLength + parameters.Dimension * context.N;

    internal override int KeyBatch => Math.Max(1, 2048 / parameters.Dimension);

    private static ulong ChainT0(int chain, uint tree) => Tweak.T0(Tweak.TargetSumChain, 0, (ushort)chain, tree);

    internal override void PublicKeys(PrimitivesContext context, ReadOnlySpan<ulong> seed, uint tree, uint firstKey, int count, Span<ulong> publicKeys)
    {
        int n = context.NLanes, chains = parameters.Dimension, jobs = count * chains;
        ulong[] values = Pool.Ulongs(jobs * n), t0 = Pool.Ulongs(jobs), t1 = Pool.Ulongs(jobs);
        int[] steps = Pool.Ints(jobs);
        try
        {
            for (int c = 0; c < count; c++)
                for (int i = 0; i < chains; i++)
                {
                    t0[c * chains + i] = Tweak.T0(Tweak.SkTargetSum, 0, (ushort)i, tree);
                    t1[c * chains + i] = Tweak.T1(firstKey + (uint)c, 0);
                }
            PrimitivesHash.HashMany(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref values[0], n, n, jobs);
            for (int c = 0; c < count; c++)
                for (int i = 0; i < chains; i++)
                {
                    t0[c * chains + i] = ChainT0(i, tree);
                    steps[c * chains + i] = parameters.Base - 1;
                }
            PrimitivesHash.RunChains(context, values, t0, t1, steps, jobs, 1UL << 32);
            for (int c = 0; c < count; c++)
            {
                Span<ulong> ends = values.AsSpan(c * chains * n, chains * n);
                PrimitivesHash.Reduce(context, Tweak.TargetSumNode, tree, firstKey + (uint)c, 0, ends, chains);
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
        int n = context.NLanes, nBytes = context.N, chains = parameters.Dimension, digestLength = parameters.DigestLength;
        const int RandomizerBytes = TargetSumParameters.RandomizerLength;

        // The first half of the randomizer: a pseudorandom function of the key and the message.
        Span<byte> seedBytes = stackalloc byte[32], tweak = stackalloc byte[16], baseBytes = stackalloc byte[32];
        Lanes.Store(seed, seedBytes);
        Tweak.Write(tweak, Tweak.SkRandom, 0, 0, address.Tree, address.Index, 0);
        PrimitivesHash.Keccak256Of(seedBytes, tweak, message, default, baseBytes);
        seedBytes.Clear();

        // Eight counters per round, the first one that gives the target sum wins.
        Span<byte> randomizers = stackalloc byte[8 * RandomizerBytes];
        byte[]? rented = null;
        Span<byte> digests = 8 * digestLength <= 1024 ? stackalloc byte[8 * digestLength] : (rented = ArrayPool<byte>.Shared.Rent(8 * digestLength)).AsSpan(0, 8 * digestLength);
        Span<int> digits = chains <= 512 ? stackalloc int[chains] : new int[chains];
        long found = -1;
        try
        {
            for (long first = 0; found < 0; first += 8)
            {
                if (first >= MaximumAttempts) throw new InvalidOperationException("No randomizer gave the target sum.");
                for (int k = 0; k < 8; k++)
                {
                    baseBytes[..8].CopyTo(randomizers.Slice(k * RandomizerBytes, 8));
                    BinaryPrimitives.WriteUInt64LittleEndian(randomizers.Slice(k * RandomizerBytes + 8, 8), (ulong)(first + k));
                }
                PrimitivesHash.MessageDigestX8(context, address, randomizers, RandomizerBytes, message, digestLength, digests);
                for (int k = 0; k < 8 && found < 0; k++)
                    if (PrimitivesHash.DigitSum(digests.Slice(k * digestLength, digestLength), parameters.BitsPerDigit, chains) == parameters.TargetSum)
                    {
                        found = first + k;
                        PrimitivesHash.ExtractDigits(digests.Slice(k * digestLength, digestLength), parameters.BitsPerDigit, digits);
                        randomizers.Slice(k * RandomizerBytes, RandomizerBytes).CopyTo(signature);
                    }
            }
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        }
        attempts = (int)Math.Min(found + 1, int.MaxValue);

        ulong[] values = Pool.Ulongs(chains * n), t0 = Pool.Ulongs(chains), t1 = Pool.Ulongs(chains);
        int[] steps = Pool.Ints(chains);
        try
        {
            for (int i = 0; i < chains; i++)
            {
                t0[i] = Tweak.T0(Tweak.SkTargetSum, 0, (ushort)i, address.Tree);
                t1[i] = Tweak.T1(address.Index, 0);
            }
            PrimitivesHash.HashMany(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref values[0], n, n, chains);
            for (int i = 0; i < chains; i++)
            {
                t0[i] = ChainT0(i, address.Tree);
                steps[i] = digits[i];
            }
            PrimitivesHash.RunChains(context, values, t0, t1, steps, chains, 1UL << 32);
            for (int i = 0; i < chains; i++) Lanes.Store(values.AsSpan(i * n, n), signature.Slice(RandomizerBytes + i * nBytes, nBytes));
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
        int n = context.NLanes, nBytes = context.N, chains = parameters.Dimension, digestLength = parameters.DigestLength;
        const int RandomizerBytes = TargetSumParameters.RandomizerLength;
        byte[]? rented = null;
        Span<byte> digest = digestLength <= 1024 ? stackalloc byte[digestLength] : (rented = ArrayPool<byte>.Shared.Rent(digestLength)).AsSpan(0, digestLength);
        Span<int> digits = chains <= 512 ? stackalloc int[chains] : new int[chains];
        ulong[]? values = null, t0 = null, t1 = null;
        int[]? steps = null;
        try
        {
            PrimitivesHash.MessageDigest(context, address, signature[..RandomizerBytes], message, digest);
            if (PrimitivesHash.DigitSum(digest, parameters.BitsPerDigit, chains) != parameters.TargetSum) return false;
            PrimitivesHash.ExtractDigits(digest, parameters.BitsPerDigit, digits);
            values = Pool.Ulongs(chains * n);
            t0 = Pool.Ulongs(chains);
            t1 = Pool.Ulongs(chains);
            steps = Pool.Ints(chains);
            for (int i = 0; i < chains; i++)
            {
                Lanes.Load(signature.Slice(RandomizerBytes + i * nBytes, nBytes), values.AsSpan(i * n, n));
                t0[i] = ChainT0(i, address.Tree);
                t1[i] = Tweak.T1(address.Index, (uint)digits[i]);
                steps[i] = parameters.Base - 1 - digits[i];
            }
            PrimitivesHash.RunChains(context, values, t0, t1, steps, chains, 1UL << 32);
            PrimitivesHash.Reduce(context, Tweak.TargetSumNode, address.Tree, address.Index, 0, values, chains);
            values.AsSpan(0, n).CopyTo(publicKey);
            return true;
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
            if (values is not null) Pool.Return(values);
            if (t0 is not null) Pool.Return(t0);
            if (t1 is not null) Pool.Return(t1);
            if (steps is not null) Pool.Return(steps);
        }
    }
}
