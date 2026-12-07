// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Crypto;
using G1 = Nethermind.Crypto.Bls.P1;
using G2 = Nethermind.Crypto.Bls.P2;

namespace Nethermind.Evm.Precompiles;

/// <summary>Converts BLS12-381 points from Jacobian to affine coordinates and writes them in the EIP-2537 encoding.</summary>
/// <remarks>
/// blst inverts Z in constant time, which costs about as much as the addition that made the point. Precompile inputs
/// are public, so the inverse here uses the variable-time divstep algorithm of Bernstein and Yang, as
/// <see cref="PrimeFieldInverse"/> does for 256-bit primes, on signed 62-bit limbs. One multiplication checks each
/// inverse, and a point whose check fails goes to blst. Field elements stay in blst's Montgomery form throughout.
/// </remarks>
[SkipLocalsInit]
internal static unsafe class Bls12381Affine
{
    private const int FpLimbs = 6;
    private const int Limbs = 7;
    private const int LimbBits = 62;
    private const long LimbMask = (1L << LimbBits) - 1;

    /// <summary>The most batches of 62 divsteps any input below 2^384 needs before g reaches 0.</summary>
    /// <remarks>
    /// Theorem 11.2 of Bernstein and Yang bounds the divsteps from delta = 1 by floor((49d + 57) / 17) for inputs below
    /// 2^d: 1110 for d = 384, so 18 batches. More batches mean a broken invariant, and blst converts the point.
    /// </remarks>
    internal const int MaxBatches = 18;

    private static readonly BigInteger P = new(
        Convert.FromHexString("1a0111ea397fe69a4b1ba7b6434bacd764774b84f38512bf6730d2a0f6b0f6241eabfffeb153ffffb9feffffffffaaab"),
        isUnsigned: true, isBigEndian: true);

    private static readonly long[] PSigned = ToSigned62(P);

    // p^-1 mod 2^62, by Newton's iteration: an odd m is its own inverse mod 8, and each step doubles the correct bits
    private static readonly long PInverse62 = InverseMod2Pow62(PSigned[0]);

    /// <summary>R = 2^384 mod p: 1 in Montgomery form.</summary>
    private static readonly Fp One = ToFp(BigInteger.ModPow(2, 384, P));

    /// <summary>R^3 mod p: the Montgomery product with it turns the plain inverse of a Montgomery value into the Montgomery inverse.</summary>
    private static readonly Fp RCubed = ToFp(BigInteger.ModPow(2, 3 * 384, P));

    private static readonly nint Blst = NativeLibrary.Load("blst", typeof(Bls).Assembly, null);
    private static readonly delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, Fp*, void> Mul =
        (delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, Fp*, void>)NativeLibrary.GetExport(Blst, "blst_fp_mul");
    private static readonly delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, void> Sqr =
        (delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, void>)NativeLibrary.GetExport(Blst, "blst_fp_sqr");
    private static readonly delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, Fp*, void> Add =
        (delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, Fp*, void>)NativeLibrary.GetExport(Blst, "blst_fp_add");
    private static readonly delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, byte, void> ConditionalNegate =
        (delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, byte, void>)NativeLibrary.GetExport(Blst, "blst_fp_cneg");
    private static readonly delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, Fp*, void> Mul2 =
        (delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, Fp*, void>)NativeLibrary.GetExport(Blst, "blst_fp2_mul");
    private static readonly delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, void> Sqr2 =
        (delegate* unmanaged[SuppressGCTransition]<Fp*, Fp*, void>)NativeLibrary.GetExport(Blst, "blst_fp2_sqr");
    private static readonly delegate* unmanaged[SuppressGCTransition]<byte*, Fp*, void> ToBigEndian =
        (delegate* unmanaged[SuppressGCTransition]<byte*, Fp*, void>)NativeLibrary.GetExport(Blst, "blst_bendian_from_fp");

    /// <summary>A base field element as blst holds it: six little-endian 64-bit limbs.</summary>
    [InlineArray(FpLimbs)]
    internal struct Fp
    {
        private ulong _limb;
    }

    /// <summary>1 in Montgomery form, as longs: the Z of a Jacobian point made from an affine one.</summary>
    internal static ReadOnlySpan<long> MontgomeryOne => MemoryMarshal.Cast<ulong, long>((ReadOnlySpan<ulong>)One);

    /// <summary>Writes a finite G1 point as x then y, each 16 zero bytes and 48 big-endian bytes.</summary>
    /// <returns><see langword="false"/> when the inverse of Z did not check, and nothing was written.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="output"/> is shorter than <see cref="Eip2537.LenG1"/>.</exception>
    public static bool TryEncode(G1 point, Span<byte> output)
    {
        output = output[..Eip2537.LenG1];
        fixed (long* coordinates = point.Point)
        fixed (byte* destination = output)
        {
            Fp* x = (Fp*)coordinates, y = x + 1, z = x + 2;
            Fp zInverse, square, affine;
            if (!TryInvert(z, &zInverse))
                return false;

            output.Clear();
            Sqr(&square, &zInverse);
            Mul(&affine, x, &square);
            ToBigEndian(destination + Eip2537.LenFpPad, &affine);
            Mul(&square, &square, &zInverse);
            Mul(&affine, y, &square);
            ToBigEndian(destination + Eip2537.LenFp + Eip2537.LenFpPad, &affine);
            return true;
        }
    }

    /// <summary>Writes a finite G2 point as x.c0, x.c1, y.c0 then y.c1, each 16 zero bytes and 48 big-endian bytes.</summary>
    /// <returns><see langword="false"/> when the inverse of Z's norm did not check, and nothing was written.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="output"/> is shorter than <see cref="Eip2537.LenG2"/>.</exception>
    public static bool TryEncode(G2 point, Span<byte> output)
    {
        output = output[..Eip2537.LenG2];
        fixed (long* coordinates = point.Point)
        fixed (byte* destination = output)
        {
            Fp* x = (Fp*)coordinates, y = x + 2, z = x + 4;
            // 1 / (c0 + c1·u) = (c0 - c1·u) / (c0^2 + c1^2), as u^2 = -1
            Fp* zInverse = stackalloc Fp[2];
            Fp* square = stackalloc Fp[2];
            Fp* affine = stackalloc Fp[2];
            Fp norm, other, normInverse;
            Sqr(&norm, z);
            Sqr(&other, z + 1);
            Add(&norm, &norm, &other);
            if (!TryInvert(&norm, &normInverse))
                return false;

            output.Clear();
            Mul(zInverse, z, &normInverse);
            Mul(zInverse + 1, z + 1, &normInverse);
            ConditionalNegate(zInverse + 1, zInverse + 1, 1);

            Sqr2(square, zInverse);
            Mul2(affine, x, square);
            WriteFp2(destination, affine);
            Mul2(square, square, zInverse);
            Mul2(affine, y, square);
            WriteFp2(destination + 2 * Eip2537.LenFp, affine);
            return true;
        }
    }

    private static void WriteFp2(byte* destination, Fp* value)
    {
        ToBigEndian(destination + Eip2537.LenFpPad, value);
        ToBigEndian(destination + Eip2537.LenFp + Eip2537.LenFpPad, value + 1);
    }

    /// <summary>The Montgomery inverse of a nonzero Montgomery value, checked by multiplying it back.</summary>
    /// <returns><see langword="false"/> when the value is zero, or the divsteps did not end in a checked inverse.</returns>
    private static bool TryInvert(Fp* value, Fp* inverse)
    {
        if (!TryInvertPlain(value, inverse, MaxBatches))
            return false;

        // value = vR, so its plain inverse is v^-1·R^-1, and the product with R^3 (which divides by R) is v^-1·R
        Fp rCubed = RCubed;
        Mul(inverse, inverse, &rCubed);

        Fp product;
        Mul(&product, value, inverse);
        return ((ReadOnlySpan<ulong>)product).SequenceEqual((ReadOnlySpan<ulong>)One);
    }

    /// <summary>The inverse modulo p of a value below 2^384, as integers.</summary>
    // Tests lower maxBatches to reach the fallback that a broken invariant would take
    internal static bool TryInvertPlain(Fp* value, Fp* inverse, int maxBatches)
    {
        ulong* v = (ulong*)value;
        if ((v[0] | v[1] | v[2] | v[3] | v[4] | v[5]) == 0)
            return false;

        long* f = stackalloc long[Limbs];
        long* g = stackalloc long[Limbs];
        long* d = stackalloc long[Limbs];
        long* e = stackalloc long[Limbs];
        for (int i = 0; i < Limbs; i++)
        {
            f[i] = PSigned[i];
            d[i] = 0;
            e[i] = 0;
        }

        e[0] = 1;
        g[0] = (long)(v[0] & LimbMask);
        g[1] = (long)(((v[0] >> 62) | (v[1] << 2)) & LimbMask);
        g[2] = (long)(((v[1] >> 60) | (v[2] << 4)) & LimbMask);
        g[3] = (long)(((v[2] >> 58) | (v[3] << 6)) & LimbMask);
        g[4] = (long)(((v[3] >> 56) | (v[4] << 8)) & LimbMask);
        g[5] = (long)(((v[4] >> 54) | (v[5] << 10)) & LimbMask);
        g[6] = (long)(v[5] >> 52);

        int eta = -1;
        int length = Limbs;
        for (int batches = 0; ; batches++)
        {
            if (batches == maxBatches)
                return false;

            eta = PrimeFieldInverse.DivSteps(eta, f[0], g[0], out PrimeFieldInverse.Transition t);
            UpdateDe(d, e, t);
            UpdateFg(length, f, g, t);

            long rest = 0;
            for (int i = 0; i < length; i++)
                rest |= g[i];
            if (rest == 0)
                break;

            // The top limbs only extend the sign once both are 0 or -1: fold them into the limb below
            long fTop = f[length - 1], gTop = g[length - 1];
            if (length > 1 && (fTop ^ (fTop >> 63)) == 0 && (gTop ^ (gTop >> 63)) == 0)
            {
                f[length - 2] |= fTop << LimbBits;
                g[length - 2] |= gTop << LimbBits;
                length--;
            }
        }

        // f is ±1 here, and d·value ≡ f (mod p) with d in (-2p, p)
        if (d[Limbs - 1] < 0)
            AddP(d);
        if (f[length - 1] < 0)
            Negate(d);
        if (d[Limbs - 1] < 0)
            AddP(d);

        ulong* r = (ulong*)inverse;
        r[0] = (ulong)d[0] | ((ulong)d[1] << 62);
        r[1] = ((ulong)d[1] >> 2) | ((ulong)d[2] << 60);
        r[2] = ((ulong)d[2] >> 4) | ((ulong)d[3] << 58);
        r[3] = ((ulong)d[3] >> 6) | ((ulong)d[4] << 56);
        r[4] = ((ulong)d[4] >> 8) | ((ulong)d[5] << 54);
        r[5] = ((ulong)d[5] >> 10) | ((ulong)d[6] << 52);
        return true;
    }

    /// <summary>Sets (f, g) to t·(f, g) / 2^62 on their low <paramref name="length"/> limbs, which is exact.</summary>
    private static void UpdateFg(int length, long* f, long* g, in PrimeFieldInverse.Transition t)
    {
        Int128 cf = Math.BigMul(t.U, f[0]) + Math.BigMul(t.V, g[0]);
        Int128 cg = Math.BigMul(t.Q, f[0]) + Math.BigMul(t.R, g[0]);
        cf >>= LimbBits;
        cg >>= LimbBits;
        for (int i = 1; i < length; i++)
        {
            long fi = f[i], gi = g[i];
            cf += Math.BigMul(t.U, fi) + Math.BigMul(t.V, gi);
            cg += Math.BigMul(t.Q, fi) + Math.BigMul(t.R, gi);
            f[i - 1] = Low(cf) & LimbMask;
            g[i - 1] = Low(cg) & LimbMask;
            cf >>= LimbBits;
            cg >>= LimbBits;
        }

        f[length - 1] = Low(cf);
        g[length - 1] = Low(cg);
    }

    /// <summary>
    /// Sets (d, e) to t·(d, e) / 2^62 modulo p, adding the multiple of p that makes the division exact and keeps both
    /// in (-2p, p).
    /// </summary>
    private static void UpdateDe(long* d, long* e, in PrimeFieldInverse.Transition t)
    {
        long sd = d[Limbs - 1] >> 63;
        long se = e[Limbs - 1] >> 63;
        long md = (t.U & sd) + (t.V & se);
        long me = (t.Q & sd) + (t.R & se);

        Int128 cd = Math.BigMul(t.U, d[0]) + Math.BigMul(t.V, e[0]);
        Int128 ce = Math.BigMul(t.Q, d[0]) + Math.BigMul(t.R, e[0]);

        md -= (PInverse62 * Low(cd) + md) & LimbMask;
        me -= (PInverse62 * Low(ce) + me) & LimbMask;

        long[] p = PSigned;
        cd += Math.BigMul(md, p[0]);
        ce += Math.BigMul(me, p[0]);
        cd >>= LimbBits;
        ce >>= LimbBits;
        for (int i = 1; i < Limbs; i++)
        {
            long di = d[i], ei = e[i], pi = p[i];
            cd += Math.BigMul(t.U, di) + Math.BigMul(t.V, ei) + Math.BigMul(md, pi);
            ce += Math.BigMul(t.Q, di) + Math.BigMul(t.R, ei) + Math.BigMul(me, pi);
            d[i - 1] = Low(cd) & LimbMask;
            e[i - 1] = Low(ce) & LimbMask;
            cd >>= LimbBits;
            ce >>= LimbBits;
        }

        d[Limbs - 1] = Low(cd);
        e[Limbs - 1] = Low(ce);
    }

    private static void AddP(long* d)
    {
        for (int i = 0; i < Limbs; i++)
            d[i] += PSigned[i];
        Carry(d);
    }

    private static void Negate(long* d)
    {
        for (int i = 0; i < Limbs; i++)
            d[i] = -d[i];
        Carry(d);
    }

    /// <summary>Moves the bits above 62 of the lower limbs up, leaving them in [0, 2^62) and the sign in the top limb.</summary>
    private static void Carry(long* d)
    {
        for (int i = 0; i < Limbs - 1; i++)
        {
            d[i + 1] += d[i] >> LimbBits;
            d[i] &= LimbMask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Low(Int128 value) => long.CreateTruncating(value);

    private static long[] ToSigned62(BigInteger value)
    {
        long[] limbs = new long[Limbs];
        for (int i = 0; i < Limbs; i++)
            limbs[i] = (long)(ulong)((value >> (LimbBits * i)) & LimbMask);
        return limbs;
    }

    private static long InverseMod2Pow62(long odd)
    {
        long inverse = odd;
        for (int i = 0; i < 5; i++)
            inverse *= 2 - odd * inverse;
        return inverse & LimbMask;
    }

    private static Fp ToFp(BigInteger value)
    {
        Fp fp = default;
        for (int i = 0; i < FpLimbs; i++)
            fp[i] = (ulong)((value >> (64 * i)) & ulong.MaxValue);
        return fp;
    }
}
