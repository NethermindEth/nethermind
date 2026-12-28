// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#pragma warning disable IDE0005 // Nethermind.Evm also compiles this file, without implicit usings
using System;
#pragma warning restore IDE0005
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using X86Pclmulqdq = System.Runtime.Intrinsics.X86.Pclmulqdq;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// An element of leanVM's base field K = GF(2)[x]/(x^64 + x^4 + x^3 + x + 1), as its 64 coefficients
/// (<c>field.rs</c>; <c>formal/Spec/Field.lean</c>, <c>formal/Spec/Verifier/Multilinear.lean</c>).
/// </summary>
internal readonly struct K(ulong value) : IEquatable<K>
{
    public readonly ulong Value = value;

    public static K operator +(K a, K b) => new(a.Value ^ b.Value);

    public static K operator *(K a, K b) => new(Gf2.Reduce(Gf2.Clmul(a.Value, b.Value)));

    public static bool operator ==(K a, K b) => a.Value == b.Value;

    public static bool operator !=(K a, K b) => a.Value != b.Value;

    public K Square() => new(Gf2.Reduce(Gf2.Spread(Value)));

    /// <summary><c>self^(2^64 - 2)</c> by Itoh-Tsujii; zero maps to zero.</summary>
    public K Inverse()
    {
        K t1 = this;
        K t2 = Squarings(t1, 1) * t1;
        K t3 = Squarings(t2, 1) * t1;
        K t6 = Squarings(t3, 3) * t3;
        K t12 = Squarings(t6, 6) * t6;
        K t24 = Squarings(t12, 12) * t12;
        K t48 = Squarings(t24, 24) * t24;
        K t60 = Squarings(t48, 12) * t12;
        K t63 = Squarings(t60, 3) * t3;
        return Squarings(t63, 1);
    }

    private static K Squarings(K value, int count)
    {
        for (int i = 0; i < count; i++) value = value.Square();
        return value;
    }

    public bool Equals(K other) => Value == other.Value;

    public override bool Equals(object? obj) => obj is K other && Equals(other);

    public override int GetHashCode() => Value.GetHashCode();

    public override string ToString() => $"K({Value:x16})";
}

/// <summary>
/// An element of the challenge field E = K[y]/(y^3 + y + 1), <c>c0 + c1 y + c2 y^2</c> (<c>field.rs</c>;
/// <c>formal/Spec/Field.lean</c>).
/// </summary>
internal readonly struct E(ulong c0, ulong c1, ulong c2 = 0) : IEquatable<E>
{
    public readonly ulong C0 = c0;
    public readonly ulong C1 = c1;
    public readonly ulong C2 = c2;

    public static readonly E Zero = new(0, 0);
    public static readonly E One = new(1, 0);
    public static readonly E Gen = new(2, 0);

    public static implicit operator E(K value) => new(value.Value, 0);

    public bool IsZero => (C0 | C1 | C2) == 0;

    public static E operator +(E a, E b) => new(a.C0 ^ b.C0, a.C1 ^ b.C1, a.C2 ^ b.C2);

    /// <summary>Reduce the degree-four product using y^3 = y + 1.</summary>
    public static E operator *(E a, E b)
    {
        UInt128 p0 = Gf2.Clmul(a.C0, b.C0);
        UInt128 p1 = Gf2.Clmul(a.C1, b.C1);
        UInt128 p2 = Gf2.Clmul(a.C2, b.C2);
        UInt128 q1 = Gf2.Clmul(a.C0 ^ a.C1, b.C0 ^ b.C1) ^ p0 ^ p1;
        UInt128 q2 = Gf2.Clmul(a.C0 ^ a.C2, b.C0 ^ b.C2) ^ p0 ^ p1 ^ p2;
        UInt128 q3 = Gf2.Clmul(a.C1 ^ a.C2, b.C1 ^ b.C2) ^ p1 ^ p2;
        return new E(Gf2.Reduce(p0 ^ q3), Gf2.Reduce(q1 ^ q3 ^ p2), Gf2.Reduce(q2 ^ p2));
    }

    public static E operator *(E a, K b) => new(Gf2.Reduce(Gf2.Clmul(a.C0, b.Value)),
        Gf2.Reduce(Gf2.Clmul(a.C1, b.Value)), Gf2.Reduce(Gf2.Clmul(a.C2, b.Value)));

    public static bool operator ==(E a, E b) => a.C0 == b.C0 && a.C1 == b.C1 && a.C2 == b.C2;

    public static bool operator !=(E a, E b) => !(a == b);

    public E Square()
    {
        UInt128 s2 = Gf2.Spread(C2);
        return new E(Gf2.Reduce(Gf2.Spread(C0)), Gf2.Reduce(s2), Gf2.Reduce(Gf2.Spread(C1) ^ s2));
    }

    /// <summary>Raise to 2^64. This fixes K and maps y to y^2.</summary>
    public E Frobenius() => new(C0, C2, C1 ^ C2);

    public E Pow(ulong exponent)
    {
        E power = this;
        E result = One;
        while (exponent != 0)
        {
            if ((exponent & 1) == 1) result *= power;
            power = power.Square();
            exponent >>= 1;
        }
        return result;
    }

    /// <summary><c>self^(2^192 - 2)</c> through the norm to K; zero maps to zero.</summary>
    public E Inverse()
    {
        E conjugate = Frobenius();
        conjugate *= conjugate.Frobenius();
        E norm = this * conjugate;
        return conjugate * new K(norm.C0).Inverse();
    }

    public bool Equals(E other) => this == other;

    public override bool Equals(object? obj) => obj is E other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(C0, C1, C2);

    public override string ToString() => $"E({C0:x16}, {C1:x16}, {C2:x16})";

    /// <summary><c>[1, base, base^2, ...]</c>, <paramref name="count"/> terms.</summary>
    public static E[] Powers(E value, int count)
    {
        E[] result = new E[count];
        E power = One;
        for (int i = 0; i < count; i++)
        {
            result[i] = power;
            power *= value;
        }
        return result;
    }

    public static E Sum(ReadOnlySpan<E> values)
    {
        E sum = Zero;
        foreach (E value in values) sum += value;
        return sum;
    }
}

/// <summary>Carry-less arithmetic on 64-bit words: the products under <see cref="K"/> and <see cref="E"/>.</summary>
/// <remarks>
/// The plain path uses integer multiplication only (<c>field.rs</c>'s <c>clmul_low</c>), so it runs on any processor
/// and in a guest without vector instructions. Where the processor has a carry-less multiply (PCLMULQDQ on x64, PMULL
/// on Arm64) <see cref="Clmul"/> takes it; the two give the same product.
/// </remarks>
internal static class Gf2
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static UInt128 Clmul(ulong a, ulong b)
    {
        if (X86Pclmulqdq.IsSupported)
        {
            Vector128<ulong> product = X86Pclmulqdq.CarrylessMultiply(Vector128.CreateScalarUnsafe(a), Vector128.CreateScalarUnsafe(b), 0);
            return new UInt128(product.GetElement(1), product.GetElement(0));
        }
        if (ArmAes.IsSupported)
        {
            Vector128<ulong> product = ArmAes.PolynomialMultiplyWideningLower(Vector64.CreateScalar(a), Vector64.CreateScalar(b));
            return new UInt128(product.GetElement(1), product.GetElement(0));
        }
        return ClmulPlain(a, b);
    }

    /// <summary>The 64x64 carry-less product without vector instructions: the high half is the low half of the
    /// bit-reversed operands' product, reversed back.</summary>
    public static UInt128 ClmulPlain(ulong a, ulong b)
    {
        ulong low = ClmulLow(a, b);
        ulong high = ReverseBits(ClmulLow(ReverseBits(a), ReverseBits(b))) >> 1;
        return new UInt128(high, low);
    }

    /// <summary>
    /// The low 64 bits of a 64x64 carry-less product, by integer multiplication: with both operands split into the four
    /// classes of their bit positions mod 4, a coefficient below bit 60 sums at most 15 bits, so its carries stay below
    /// the next bit of its class. One at bit 60 or above may sum 16, whose carry lands past bit 63. Masking each class
    /// product to its own bits then leaves the parities.
    /// </summary>
    private static ulong ClmulLow(ulong a, ulong b)
    {
        const ulong M0 = 0x1111_1111_1111_1111;
        const ulong M1 = M0 << 1;
        const ulong M2 = M0 << 2;
        const ulong M3 = M0 << 3;
        ulong x0 = a & M0, x1 = a & M1, x2 = a & M2, x3 = a & M3;
        ulong y0 = b & M0, y1 = b & M1, y2 = b & M2, y3 = b & M3;
        ulong z0 = (x0 * y0) ^ (x1 * y3) ^ (x2 * y2) ^ (x3 * y1);
        ulong z1 = (x0 * y1) ^ (x1 * y0) ^ (x2 * y3) ^ (x3 * y2);
        ulong z2 = (x0 * y2) ^ (x1 * y1) ^ (x2 * y0) ^ (x3 * y3);
        ulong z3 = (x0 * y3) ^ (x1 * y2) ^ (x2 * y1) ^ (x3 * y0);
        return (z0 & M0) | (z1 & M1) | (z2 & M2) | (z3 & M3);
    }

    private static ulong ReverseBits(ulong x)
    {
        x = ((x >> 1) & 0x5555_5555_5555_5555) | ((x & 0x5555_5555_5555_5555) << 1);
        x = ((x >> 2) & 0x3333_3333_3333_3333) | ((x & 0x3333_3333_3333_3333) << 2);
        x = ((x >> 4) & 0x0F0F_0F0F_0F0F_0F0F) | ((x & 0x0F0F_0F0F_0F0F_0F0F) << 4);
        return System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(x);
    }

    /// <summary>The carry-less square: the bits of <paramref name="a"/> spread to the even positions.</summary>
    public static UInt128 Spread(ulong a)
    {
        UInt128 x = a;
        x = (x | (x << 32)) & new UInt128(0x0000_0000_FFFF_FFFF, 0x0000_0000_FFFF_FFFF);
        x = (x | (x << 16)) & new UInt128(0x0000_FFFF_0000_FFFF, 0x0000_FFFF_0000_FFFF);
        x = (x | (x << 8)) & new UInt128(0x00FF_00FF_00FF_00FF, 0x00FF_00FF_00FF_00FF);
        x = (x | (x << 4)) & new UInt128(0x0F0F_0F0F_0F0F_0F0F, 0x0F0F_0F0F_0F0F_0F0F);
        x = (x | (x << 2)) & new UInt128(0x3333_3333_3333_3333, 0x3333_3333_3333_3333);
        return (x | (x << 1)) & new UInt128(0x5555_5555_5555_5555, 0x5555_5555_5555_5555);
    }

    /// <summary>Reduces a 128-bit carry-less product modulo x^64 + x^4 + x^3 + x + 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Reduce(UInt128 p)
    {
        ulong lo = (ulong)p;
        ulong hi = (ulong)(p >> 64);
        // The bits of hi * 0x1B shifted past x^63 wrap around once more, and that second fold is final.
        ulong spill = (hi >> 63) ^ (hi >> 61) ^ (hi >> 60);
        ulong v = hi ^ spill;
        return lo ^ v ^ (v << 1) ^ (v << 3) ^ (v << 4);
    }

    /// <summary><c>x * value</c> in K.</summary>
    public static ulong TimesX(ulong value) => (value << 1) ^ ((0 - (value >> 63)) & 0x1B);
}
