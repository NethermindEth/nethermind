// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nethermind.Evm.Precompiles;

/// <summary>A BLS12-381 field that a curve y^2 = x^3 + B is defined over, with its EIP-2537 encoding.</summary>
internal interface IBls12381Field<T> where T : struct, IBls12381Field<T>
{
    /// <summary>The number of base field elements in one element of this field.</summary>
    static abstract int FpCount { get; }

    /// <summary>The curve constant B in Montgomery form.</summary>
    static abstract ref readonly T B { get; }

    /// <summary>Reads an element from its EIP-2537 encoding, which the caller has already checked is canonical.</summary>
    static abstract void Read(ReadOnlySpan<byte> raw, out T r);

    /// <summary>Writes an element as its EIP-2537 encoding to a zeroed buffer.</summary>
    static abstract void Write(in T a, Span<byte> raw);

    static abstract bool IsZero(in T a);
    static abstract bool AreEqual(in T a, in T b);
    static abstract void Add(in T a, in T b, out T r);
    static abstract void Sub(in T a, in T b, out T r);
    static abstract void Mul(in T a, in T b, out T r);
    static abstract void Square(in T a, out T r);

    /// <summary>Sets <paramref name="r"/> to the inverse of a nonzero <paramref name="a"/>.</summary>
    static abstract void Inverse(in T a, out T r);
}

/// <summary>An element of the BLS12-381 base field Fp in Montgomery form, as six little-endian 64-bit limbs.</summary>
/// <remarks>
/// The arithmetic is variable time, which is fine because all precompile inputs are public. Every operation returns
/// a value fully reduced below p, so equal elements have equal limbs.
/// </remarks>
[InlineArray(Limbs)]
[SkipLocalsInit]
internal struct Bls12381Fp : IBls12381Field<Bls12381Fp>
{
    private const int Limbs = 6;
    private const int SignedLimbs = 7;
    private const int LimbBits = 62;
    private const long LimbMask = (1L << LimbBits) - 1;
    // The limbs of p, least significant first
    private const ulong P0 = 0xb9feffffffffaaab;
    private const ulong P1 = 0x1eabfffeb153ffff;
    private const ulong P2 = 0x6730d2a0f6b0f624;
    private const ulong P3 = 0x64774b84f38512bf;
    private const ulong P4 = 0x4b1ba7b6434bacd7;
    private const ulong P5 = 0x1a0111ea397fe69a;

    /// <summary>The most batches of 62 divsteps a 381-bit input needs before g reaches 0.</summary>
    /// <remarks>
    /// Theorem 11.2 of Bernstein and Yang ("Fast constant-time gcd computation and modular inversion", 2019) bounds
    /// the divsteps for inputs below 2^d by floor((49d + 57) / 17), which is 1101 for d = 381, so ceil(1101 / 62) = 18.
    /// </remarks>
    internal const int MaxBatches = 18;

    private static readonly Bls12381Fp Modulus = FromLimbs(P0, P1, P2, P3, P4, P5);
    // -p^-1 mod 2^64
    private static readonly ulong MontgomeryInverse = 0 - Inverse64(P0);
    // R^2 mod p with R = 2^384: Montgomery multiplication by it converts into Montgomery form
    private static readonly Bls12381Fp R2 = FromBigInteger(BigInteger.ModPow(2, 2 * 64 * Limbs, ToBigInteger(Modulus)));
    private static readonly Bls12381Fp PlainOne = FromBigInteger(BigInteger.One);
    private static readonly Bls12381Fp One = ToMontgomery(PlainOne);
    private static readonly Bls12381Fp Four = ToMontgomery(FromBigInteger(4));
    private static readonly Signed62 Modulus62 = Signed62.From(Modulus);
    private static readonly long ModulusInverse62 = (long)Inverse64(P0) & LimbMask;
    // Starting the divsteps from e = R^2 mod p yields R^2 / (aR) = a^-1 R, the inverse already in Montgomery form
    private static readonly Signed62 R2Signed62 = Signed62.From(R2);

    private ulong _limb;

    public static int FpCount => 1;

    public static ref readonly Bls12381Fp B => ref Four;

    public static void Read(ReadOnlySpan<byte> raw, out Bls12381Fp r)
    {
        Bls12381Fp a = default;
        ReadOnlySpan<byte> value = raw[Eip2537.LenFpPad..Eip2537.LenFp];
        for (int i = 0; i < Limbs; i++)
            a[i] = BinaryPrimitives.ReadUInt64BigEndian(value[((Limbs - 1 - i) * sizeof(ulong))..]);

        r = ToMontgomery(a);
    }

    public static void Write(in Bls12381Fp a, Span<byte> raw)
    {
        Mul(a, PlainOne, out Bls12381Fp value);
        Span<byte> output = raw[Eip2537.LenFpPad..Eip2537.LenFp];
        for (int i = 0; i < Limbs; i++)
            BinaryPrimitives.WriteUInt64BigEndian(output[((Limbs - 1 - i) * sizeof(ulong))..], value[i]);
    }

    public static bool IsZero(in Bls12381Fp a)
    {
        ulong bits = 0;
        for (int i = 0; i < Limbs; i++)
            bits |= a[i];
        return bits == 0;
    }

    public static bool AreEqual(in Bls12381Fp a, in Bls12381Fp b)
    {
        for (int i = 0; i < Limbs; i++)
        {
            if (a[i] != b[i])
                return false;
        }

        return true;
    }

    public static void Add(in Bls12381Fp a, in Bls12381Fp b, out Bls12381Fp r)
    {
        // p < 2^381, so the sum of two reduced elements does not overflow the top limb
        Bls12381Fp sum = default;
        ulong carry = 0;
        for (int i = 0; i < Limbs; i++)
            sum[i] = AddWithCarry(a[i], b[i], ref carry);

        SubtractModulusIfNotBelow(ref sum);
        r = sum;
    }

    public static void Sub(in Bls12381Fp a, in Bls12381Fp b, out Bls12381Fp r)
    {
        Bls12381Fp difference = default;
        ulong borrow = 0;
        for (int i = 0; i < Limbs; i++)
            difference[i] = SubtractWithBorrow(a[i], b[i], ref borrow);

        if (borrow != 0)
        {
            ulong carry = 0;
            for (int i = 0; i < Limbs; i++)
                difference[i] = AddWithCarry(difference[i], Modulus[i], ref carry);
        }

        r = difference;
    }

    /// <summary>Sets <paramref name="r"/> to a·b / 2^384 mod p.</summary>
    /// <remarks>
    /// Coarsely integrated operand scanning. The top limb of p is below 2^63 - 1, so the running total needs no
    /// seventh limb.
    /// </remarks>
    public static void Mul(in Bls12381Fp a, in Bls12381Fp b, out Bls12381Fp r)
    {
        ulong a0 = a[0], a1 = a[1], a2 = a[2], a3 = a[3], a4 = a[4], a5 = a[5];
        ulong t0 = 0, t1 = 0, t2 = 0, t3 = 0, t4 = 0, t5 = 0;
        for (int i = 0; i < Limbs; i++)
        {
            ulong bi = b[i];
            ulong carry = 0;
            t0 = MulAdd(a0, bi, t0, ref carry);
            t1 = MulAdd(a1, bi, t1, ref carry);
            t2 = MulAdd(a2, bi, t2, ref carry);
            t3 = MulAdd(a3, bi, t3, ref carry);
            t4 = MulAdd(a4, bi, t4, ref carry);
            t5 = MulAdd(a5, bi, t5, ref carry);

            ulong m = t0 * MontgomeryInverse;
            ulong reductionCarry = 0;
            MulAdd(m, P0, t0, ref reductionCarry);
            t0 = MulAdd(m, P1, t1, ref reductionCarry);
            t1 = MulAdd(m, P2, t2, ref reductionCarry);
            t2 = MulAdd(m, P3, t3, ref reductionCarry);
            t3 = MulAdd(m, P4, t4, ref reductionCarry);
            t4 = MulAdd(m, P5, t5, ref reductionCarry);
            t5 = carry + reductionCarry;
        }

        Bls12381Fp t = FromLimbs(t0, t1, t2, t3, t4, t5);
        SubtractModulusIfNotBelow(ref t);
        r = t;
    }

    public static void Square(in Bls12381Fp a, out Bls12381Fp r) => Mul(a, a, out r);

    public static void Inverse(in Bls12381Fp a, out Bls12381Fp r) => Inverse(a, MaxBatches, out r);

    /// <remarks>
    /// Runs the variable-time divstep inversion, then checks a·r = 1 with one multiplication. If the divsteps do not
    /// finish within <paramref name="maxBatches"/> or the check fails, which a correct implementation never does,
    /// falls back to a^(p - 2) by Fermat's little theorem. Tests lower <paramref name="maxBatches"/> to reach the fallback.
    /// </remarks>
    internal static void Inverse(in Bls12381Fp a, int maxBatches, out Bls12381Fp r)
    {
        // r may alias a
        Bls12381Fp value = a;
        if (TryInverseDivSteps(value, maxBatches, out r))
        {
            Mul(value, r, out Bls12381Fp product);
            if (AreEqual(product, One))
                return;
        }

        r = One;
        for (int i = Limbs - 1; i >= 0; i--)
        {
            // p - 2 differs from p only in the lowest limb, which ends in 0xab, so no borrow crosses limbs
            ulong exponent = i == 0 ? P0 - 2 : Modulus[i];
            for (int bit = 63; bit >= 0; bit--)
            {
                Square(r, out r);
                if (((exponent >> bit) & 1) != 0)
                    Mul(r, value, out r);
            }
        }
    }

    private static bool TryInverseDivSteps(in Bls12381Fp a, int maxBatches, out Bls12381Fp r)
    {
        Signed62 d = default;
        Signed62 e = R2Signed62;
        Signed62 f = Modulus62;
        Signed62 g = Signed62.From(a);
        int eta = -1;

        for (int batches = 0; !g.IsZero; batches++)
        {
            if (batches == maxBatches)
            {
                r = default;
                return false;
            }

            eta = PrimeFieldInverse.DivSteps(eta, f[0], g[0], out PrimeFieldInverse.Transition t);
            UpdateFg(ref f, ref g, t);
            UpdateDe(ref d, ref e, t);
        }

        // f is ±1 here and d·a ≡ f·R^2 (mod p) with d in (-2p, p)
        if (d.IsNegative)
            d.Add(Modulus62);
        if (f.IsNegative)
            d.Negate();
        if (d.IsNegative)
            d.Add(Modulus62);

        r = d.ToField();
        return true;
    }

    /// <summary>Sets (f, g) to t·(f, g) / 2^62, which is exact.</summary>
    /// <remarks>A seven-limb copy of <c>PrimeFieldInverse.Prime.UpdateFg</c>; keep the two in step.</remarks>
    private static void UpdateFg(ref Signed62 f, ref Signed62 g, in PrimeFieldInverse.Transition t)
    {
        Int128 cf = Math.BigMul(t.U, f[0]) + Math.BigMul(t.V, g[0]);
        Int128 cg = Math.BigMul(t.Q, f[0]) + Math.BigMul(t.R, g[0]);
        cf >>= LimbBits;
        cg >>= LimbBits;

        for (int i = 1; i < SignedLimbs; i++)
        {
            cf += Math.BigMul(t.U, f[i]) + Math.BigMul(t.V, g[i]);
            cg += Math.BigMul(t.Q, f[i]) + Math.BigMul(t.R, g[i]);
            f[i - 1] = Low(cf) & LimbMask;
            g[i - 1] = Low(cg) & LimbMask;
            cf >>= LimbBits;
            cg >>= LimbBits;
        }

        f[SignedLimbs - 1] = Low(cf);
        g[SignedLimbs - 1] = Low(cg);
    }

    /// <summary>
    /// Sets (d, e) to t·(d, e) / 2^62 modulo p, adding the multiple of p that makes the division exact and keeps
    /// both in (-2p, p).
    /// </summary>
    /// <remarks>A seven-limb copy of <c>PrimeFieldInverse.Prime.UpdateDe</c>; keep the two in step.</remarks>
    private static void UpdateDe(ref Signed62 d, ref Signed62 e, in PrimeFieldInverse.Transition t)
    {
        // Adding p to a negative d or e first is what proves the (-2p, p) bound for every transition; without it
        // the bound widens by p per batch.
        long sd = d[SignedLimbs - 1] >> 63;
        long se = e[SignedLimbs - 1] >> 63;
        long md = (t.U & sd) + (t.V & se);
        long me = (t.Q & sd) + (t.R & se);

        Int128 cd = Math.BigMul(t.U, d[0]) + Math.BigMul(t.V, e[0]);
        Int128 ce = Math.BigMul(t.Q, d[0]) + Math.BigMul(t.R, e[0]);

        md -= (ModulusInverse62 * Low(cd) + md) & LimbMask;
        me -= (ModulusInverse62 * Low(ce) + me) & LimbMask;

        cd += Math.BigMul(md, Modulus62[0]);
        ce += Math.BigMul(me, Modulus62[0]);
        cd >>= LimbBits;
        ce >>= LimbBits;

        for (int i = 1; i < SignedLimbs; i++)
        {
            cd += Math.BigMul(t.U, d[i]) + Math.BigMul(t.V, e[i]) + Math.BigMul(md, Modulus62[i]);
            ce += Math.BigMul(t.Q, d[i]) + Math.BigMul(t.R, e[i]) + Math.BigMul(me, Modulus62[i]);
            d[i - 1] = Low(cd) & LimbMask;
            e[i - 1] = Low(ce) & LimbMask;
            cd >>= LimbBits;
            ce >>= LimbBits;
        }

        d[SignedLimbs - 1] = Low(cd);
        e[SignedLimbs - 1] = Low(ce);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Low(Int128 value) => long.CreateTruncating(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MulAdd(ulong a, ulong b, ulong c, ref ulong carry)
    {
        ulong high = Math.BigMul(a, b, out ulong low);
        low += c;
        high += low < c ? 1UL : 0;
        low += carry;
        high += low < carry ? 1UL : 0;
        carry = high;
        return low;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong AddWithCarry(ulong a, ulong b, ref ulong carry)
    {
        UInt128 sum = (UInt128)a + b + carry;
        carry = (ulong)(sum >> 64);
        return (ulong)sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SubtractWithBorrow(ulong a, ulong b, ref ulong borrow)
    {
        ulong difference = a - b - borrow;
        borrow = ((~a & b) | (~(a ^ b) & difference)) >> 63;
        return difference;
    }

    private static void SubtractModulusIfNotBelow(ref Bls12381Fp a)
    {
        Bls12381Fp difference = default;
        ulong borrow = 0;
        for (int i = 0; i < Limbs; i++)
            difference[i] = SubtractWithBorrow(a[i], Modulus[i], ref borrow);

        if (borrow == 0)
            a = difference;
    }

    private static Bls12381Fp ToMontgomery(in Bls12381Fp a)
    {
        Mul(a, R2, out Bls12381Fp r);
        return r;
    }

    // Newton's iteration doubles the correct low bits each step; an odd m is its own inverse mod 8
    private static ulong Inverse64(ulong m)
    {
        ulong inverse = m;
        for (int i = 0; i < 5; i++)
            inverse *= 2 - m * inverse;
        return inverse;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Bls12381Fp FromLimbs(ulong l0, ulong l1, ulong l2, ulong l3, ulong l4, ulong l5)
    {
        Bls12381Fp r = default;
        r[0] = l0;
        r[1] = l1;
        r[2] = l2;
        r[3] = l3;
        r[4] = l4;
        r[5] = l5;
        return r;
    }

    private static Bls12381Fp FromBigInteger(BigInteger value)
    {
        Bls12381Fp r = default;
        for (int i = 0; i < Limbs; i++)
        {
            r[i] = (ulong)(value & ulong.MaxValue);
            value >>= 64;
        }

        return r;
    }

    private static BigInteger ToBigInteger(in Bls12381Fp a)
    {
        BigInteger value = BigInteger.Zero;
        for (int i = Limbs - 1; i >= 0; i--)
            value = (value << 64) | a[i];
        return value;
    }

    /// <summary>A signed integer as the sum of limb[i]·2^(62i), with the sign in the top limb.</summary>
    [InlineArray(SignedLimbs)]
    private struct Signed62
    {
        private long _limb;

        public readonly bool IsZero
        {
            get
            {
                long bits = 0;
                for (int i = 0; i < SignedLimbs; i++)
                    bits |= this[i];
                return bits == 0;
            }
        }

        public readonly bool IsNegative => this[SignedLimbs - 1] < 0;

        public static Signed62 From(in Bls12381Fp a)
        {
            Signed62 r = default;
            for (int i = 0; i < SignedLimbs; i++)
            {
                int bit = i * LimbBits;
                int word = bit / 64;
                int shift = bit % 64;
                ulong value = a[word] >> shift;
                // Fewer than 62 bits remain in this word, so the rest come from the next one
                if (shift > 64 - LimbBits && word + 1 < Limbs)
                    value |= a[word + 1] << (64 - shift);
                r[i] = (long)(value & LimbMask);
            }

            return r;
        }

        /// <summary>Converts a value in [0, p) back to six 64-bit limbs.</summary>
        public readonly Bls12381Fp ToField()
        {
            Bls12381Fp r = default;
            for (int i = 0; i < Limbs; i++)
            {
                int bit = i * 64;
                int limb = bit / LimbBits;
                int shift = bit % LimbBits;
                // shift is at most 10 here, so limbs limb and limb + 1 cover all 64 bits
                r[i] = ((ulong)this[limb] >> shift) | ((ulong)this[limb + 1] << (LimbBits - shift));
            }

            return r;
        }

        /// <summary>Moves the bits above 62 of the lower limbs up, leaving them in [0, 2^62) and the sign in the top limb.</summary>
        private void Carry()
        {
            for (int i = 0; i < SignedLimbs - 1; i++)
            {
                this[i + 1] += this[i] >> LimbBits;
                this[i] &= LimbMask;
            }
        }

        public void Add(in Signed62 other)
        {
            for (int i = 0; i < SignedLimbs; i++)
                this[i] += other[i];
            Carry();
        }

        public void Negate()
        {
            for (int i = 0; i < SignedLimbs; i++)
                this[i] = -this[i];
            Carry();
        }
    }
}

/// <summary>An element c0 + c1·u of Fp2 = Fp[u] / (u^2 + 1), the field the BLS12-381 G2 curve is defined over.</summary>
[SkipLocalsInit]
internal struct Bls12381Fp2 : IBls12381Field<Bls12381Fp2>
{
    // 4·(1 + u)
    private static readonly Bls12381Fp2 Four = new() { C0 = Bls12381Fp.B, C1 = Bls12381Fp.B };

    public Bls12381Fp C0;
    public Bls12381Fp C1;

    public static int FpCount => 2;

    public static ref readonly Bls12381Fp2 B => ref Four;

    public static void Read(ReadOnlySpan<byte> raw, out Bls12381Fp2 r)
    {
        Bls12381Fp.Read(raw[..Eip2537.LenFp], out r.C0);
        Bls12381Fp.Read(raw[Eip2537.LenFp..], out r.C1);
    }

    public static void Write(in Bls12381Fp2 a, Span<byte> raw)
    {
        Bls12381Fp.Write(a.C0, raw[..Eip2537.LenFp]);
        Bls12381Fp.Write(a.C1, raw[Eip2537.LenFp..]);
    }

    public static bool IsZero(in Bls12381Fp2 a) => Bls12381Fp.IsZero(a.C0) && Bls12381Fp.IsZero(a.C1);

    public static bool AreEqual(in Bls12381Fp2 a, in Bls12381Fp2 b) =>
        Bls12381Fp.AreEqual(a.C0, b.C0) && Bls12381Fp.AreEqual(a.C1, b.C1);

    public static void Add(in Bls12381Fp2 a, in Bls12381Fp2 b, out Bls12381Fp2 r)
    {
        Bls12381Fp.Add(a.C0, b.C0, out Bls12381Fp c0);
        Bls12381Fp.Add(a.C1, b.C1, out r.C1);
        r.C0 = c0;
    }

    public static void Sub(in Bls12381Fp2 a, in Bls12381Fp2 b, out Bls12381Fp2 r)
    {
        Bls12381Fp.Sub(a.C0, b.C0, out Bls12381Fp c0);
        Bls12381Fp.Sub(a.C1, b.C1, out r.C1);
        r.C0 = c0;
    }

    /// <remarks>Karatsuba: three base field multiplications instead of four.</remarks>
    public static void Mul(in Bls12381Fp2 a, in Bls12381Fp2 b, out Bls12381Fp2 r)
    {
        Bls12381Fp.Mul(a.C0, b.C0, out Bls12381Fp v0);
        Bls12381Fp.Mul(a.C1, b.C1, out Bls12381Fp v1);
        Bls12381Fp.Add(a.C0, a.C1, out Bls12381Fp sa);
        Bls12381Fp.Add(b.C0, b.C1, out Bls12381Fp sb);
        Bls12381Fp.Mul(sa, sb, out Bls12381Fp c1);
        Bls12381Fp.Sub(c1, v0, out c1);
        Bls12381Fp.Sub(c1, v1, out r.C1);
        Bls12381Fp.Sub(v0, v1, out r.C0);
    }

    /// <remarks>(c0 + c1·u)^2 = (c0 + c1)(c0 - c1) + 2·c0·c1·u, two base field multiplications.</remarks>
    public static void Square(in Bls12381Fp2 a, out Bls12381Fp2 r)
    {
        Bls12381Fp.Add(a.C0, a.C1, out Bls12381Fp sum);
        Bls12381Fp.Sub(a.C0, a.C1, out Bls12381Fp difference);
        Bls12381Fp.Mul(a.C0, a.C1, out Bls12381Fp product);
        Bls12381Fp.Mul(sum, difference, out r.C0);
        Bls12381Fp.Add(product, product, out r.C1);
    }

    /// <remarks>1 / (c0 + c1·u) = (c0 - c1·u) / (c0^2 + c1^2), one base field inversion.</remarks>
    public static void Inverse(in Bls12381Fp2 a, out Bls12381Fp2 r)
    {
        Bls12381Fp.Square(a.C0, out Bls12381Fp norm);
        Bls12381Fp.Square(a.C1, out Bls12381Fp c1Squared);
        Bls12381Fp.Add(norm, c1Squared, out norm);
        Bls12381Fp.Inverse(norm, out Bls12381Fp normInverse);
        Bls12381Fp.Mul(a.C1, normInverse, out Bls12381Fp c1);
        Bls12381Fp.Mul(a.C0, normInverse, out r.C0);
        Bls12381Fp.Sub(default, c1, out r.C1);
    }
}
