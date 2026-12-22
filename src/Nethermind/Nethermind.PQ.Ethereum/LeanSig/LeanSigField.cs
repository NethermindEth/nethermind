// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// Scalar arithmetic in the KoalaBear field, p = 2^31 - 2^24 + 1, with elements in Montgomery form (x R mod p,
/// R = 2^32) held in a <see cref="uint"/> in [0, p).
/// </summary>
/// <remarks>
/// The reduction is the one of Plonky3's MontyField31: with mu = p^-1 mod 2^32, q = (x mod 2^32) mu mod 2^32,
/// the difference x - q p is divisible by 2^32 and its upper half lies in (-p, p); one minimum folds it into
/// [0, p). Products of two elements below p, and sums of two such products, are valid inputs.
/// </remarks>
internal static class LeanSigField
{
    /// <summary>The prime.</summary>
    public const uint P = 0x7F000001;

    /// <summary>p^-1 mod 2^32.</summary>
    public const uint Mu = 0x81000001;

    /// <summary>R^2 mod p: multiplying a canonical value by it in Montgomery form gives its Montgomery form.</summary>
    public static readonly uint RSquared = (uint)(((UInt128)1 << 64) % P);

    // Branch-free: the intermediate lies in (-p, p) as a signed value, and its sign selects whether p is added.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Add(uint a, uint b)
    {
        int t = (int)(a + b - P);
        return (uint)(t + (int)(P & (uint)(t >> 31)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Sub(uint a, uint b)
    {
        int t = (int)(a - b);
        return (uint)(t + (int)(P & (uint)(t >> 31)));
    }

    /// <summary>Montgomery reduction of x &lt; p 2^32: returns x / 2^32 mod p in [0, p).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Reduce(ulong x)
    {
        uint q = (uint)x * Mu;
        ulong qp = (ulong)q * P;
        int t = (int)((long)(x - qp) >> 32);
        return (uint)(t + (int)(P & (uint)(t >> 31)));
    }

    /// <summary>The representative of a in (-p/2, p/2].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Center(uint a) => (int)a - (int)(P & (uint)((int)(P / 2 - a) >> 31));

    /// <summary>
    /// Signed Montgomery reduction of |x| &lt; p 2^31 (up to four products of centred values): with q = x mu mod 2^32
    /// taken as a signed value, |x - q p| &lt; p 2^32, so the upper half lies in (-p, p) and one fold gives [0, p).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReduceSigned(long x)
    {
        int q = (int)((uint)x * Mu);
        int t = (int)((x - (long)q * P) >> 32);
        return (uint)(t + (int)(P & (uint)(t >> 31)));
    }

    /// <summary>Montgomery product a b / 2^32 mod p.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Mul(uint a, uint b) => Reduce((ulong)a * b);

    /// <summary>The Montgomery form of a canonical value below p.</summary>
    public static uint ToMonty(uint canonical) => Mul(canonical, RSquared);

    /// <summary>The canonical value of a Montgomery form.</summary>
    public static uint FromMonty(uint monty) => Reduce(monty);

    /// <summary>Plain modular product of canonical values (slow; for set-up only).</summary>
    public static uint MulPlain(uint a, uint b) => (uint)((ulong)a * b % P);

    /// <summary>Plain modular power (slow; for set-up only).</summary>
    public static uint PowPlain(uint a, ulong e)
    {
        ulong result = 1, b = a % P;
        for (; e != 0; e >>= 1, b = b * b % P)
            if ((e & 1) != 0) result = result * b % P;
        return (uint)result;
    }

    /// <summary>Plain modular inverse (slow; for set-up only).</summary>
    public static uint InversePlain(uint a) => a == 0 ? throw new DivideByZeroException() : PowPlain(a, P - 2);
}
