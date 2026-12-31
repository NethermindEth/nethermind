// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;

namespace Nethermind.Evm;

using Int256;

public static partial class EvmInstructions
{
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void AddMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        if (m.u3 == 0)
        {
            UInt256.AddMod(in a, in b, in m, out result);
            return;
        }

        // Round the high-limb average up. On a tie, smaller second limbs still prove a + b < 2m.
        ulong upper = (a.u3 | b.u3) - ((a.u3 ^ b.u3) >> 1);
        if (upper < m.u3 || (upper == m.u3 && Math.Max(a.u2, b.u2) < m.u2))
        {
            bool carry = UInt256.AddOverflow(in a, in b, out UInt256 sum);
            if (carry || sum >= m)
                UInt256.Subtract(in sum, in m, out result);
            else
                result = sum;
            return;
        }

        if (m.u3 < 1UL << 34)
        {
            UInt256.AddMod(in a, in b, in m, out result);
            return;
        }

        ReduceWide(in a, in b, in m, upper, out result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReduceWide(in UInt256 a, in UInt256 b, in UInt256 m, ulong upper, out UInt256 result)
    {
        // With B = 2^193 and d = m.u3 >> 1, (upper - 1)B < a + b < (upper + 1)B and dB <= m < (d + 1)B.
        // Write upper = q*d + r. Since 2 <= q < 2^31 < d, the difference D = a + b - q*m satisfies
        // -m < -(q + 1)B < D < (r + 1)B <= m. A single addition corrects a negative difference.
        long q = (long)(upper / (m.u3 >> 1));
        unchecked
        {
            long carry = 0;
            ulong u0 = Limb(a.u0, b.u0, m.u0, q, ref carry);
            ulong u1 = Limb(a.u1, b.u1, m.u1, q, ref carry);
            ulong u2 = Limb(a.u2, b.u2, m.u2, q, ref carry);
            ulong top = a.u3 + b.u3 - m.u3 * (ulong)q + (ulong)carry;

            // -2^224 < D < (a + b) / (q + 1) <= (a + b) / 3, so only negative D wraps into the top quarter.
            if (top >> 62 == 3)
            {
                UInt128 t = (UInt128)u0 + m.u0;
                u0 = (ulong)t;
                t = (UInt128)u1 + m.u1 + (t >> 64);
                u1 = (ulong)t;
                t = (UInt128)u2 + m.u2 + (t >> 64);
                u2 = (ulong)t;
                top += m.u3 + (ulong)(t >> 64);
            }
            result = new UInt256(u0, u1, u2, top);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static ulong Limb(ulong a, ulong b, ulong m, long q, ref long carry)
        {
            unchecked
            {
                // The carry stays in [-q, 1], so each signed digit sum fits in [-q * 2^32, 2^33).
                long low = (long)(uint)a + (uint)b - (uint)m * q + carry;
                long high = (long)(a >> 32) + (long)(b >> 32) - (long)(m >> 32) * q + (low >> 32);
                carry = high >> 32;
                return (uint)low | (ulong)high << 32;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void MulMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
        => UInt256.MultiplyMod(in a, in b, in m, out result);

#pragma warning disable SYSLIB5004
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (ulong Quotient, ulong Remainder) X64DivRem(ulong lower, ulong upper, ulong divisor) =>
        X86Base.X64.DivRem(lower, upper, divisor);
#pragma warning restore SYSLIB5004

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static partial void Divide256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Debug.Assert(!b.IsZero);
        if (X86Base.X64.IsSupported && (b.u1 | b.u2 | b.u3) == 0)
        {
            ulong d = b.u0;
            ulong q3 = 0, q2 = 0, r = a.u3;
            if (r != 0)
            {
                if (r >= d) (q3, r) = Math.DivRem(r, d);
                (q2, r) = X64DivRem(a.u2, r, d);
            }
            else if (a.u2 >= d)
            {
                (q2, r) = Math.DivRem(a.u2, d);
            }
            else
            {
                r = a.u2;
            }
            (ulong q1, r) = X64DivRem(a.u1, r, d);
            (ulong q0, _) = X64DivRem(a.u0, r, d);
            result = new UInt256(q0, q1, q2, q3);
            return;
        }
        if (a < b)
        {
            result = default;
            return;
        }
        UInt256.Divide(in a, in b, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Mod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Debug.Assert(!b.IsZero);
        if (X86Base.X64.IsSupported && (b.u1 | b.u2 | b.u3) == 0)
        {
            ulong d = b.u0;
            ulong r = a.u3;
            if (r != 0)
            {
                if (r >= d) r %= d;
                (_, r) = X64DivRem(a.u2, r, d);
            }
            else
            {
                r = a.u2 >= d ? a.u2 % d : a.u2;
            }
            (_, r) = X64DivRem(a.u1, r, d);
            (_, r) = X64DivRem(a.u0, r, d);
            result = new UInt256(r);
            return;
        }
        if (a < b)
        {
            result = a;
            return;
        }
        UInt256.Mod(in a, in b, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Exp256(in UInt256 a, in UInt256 exponent, out UInt256 result)
        => UInt256.Exp(in a, in exponent, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedDivide256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Unsafe.SkipInit(out result);
        Int256.Divide(
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in a)),
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in b)),
            out Unsafe.As<UInt256, Int256>(ref result));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedMod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Unsafe.SkipInit(out result);
        Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in a)).Mod(
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in b)),
            out Unsafe.As<UInt256, Int256>(ref result));
    }
}
