// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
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
            if ((a.u3 | b.u3) == 0 && a < m && b < m)
            {
                UInt256.Add(in a, in b, out UInt256 sum);
                if (sum >= m)
                    UInt256.Subtract(in sum, in m, out result);
                else
                    result = sum;
                return;
            }
            UInt256.AddMod(in a, in b, in m, out result);
            return;
        }

        // Round the high-limb average up. On a tie, smaller second limbs or reduced inputs prove a + b < 2m.
        ulong upper = (a.u3 | b.u3) - ((a.u3 ^ b.u3) >> 1);
        if (upper < m.u3 || (upper == m.u3 && (Math.Max(a.u2, b.u2) < m.u2 || (a < m && b < m))))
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
        ulong b123 = b.u1 | b.u2 | b.u3;
        if (b123 == 0)
        {
            ulong d = b.u0;
            if (!Avx2.IsSupported && (d & (d - 1UL)) == 0)
            {
                ShiftRight(a.u0, a.u1, a.u2, a.u3, BitOperations.TrailingZeroCount(d), signed: false, out result);
                return;
            }
            if (X86Base.X64.IsSupported)
            {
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
                if (Vector256.IsHardwareAccelerated)
                {
                    Unsafe.SkipInit(out result);
                    Vector256.Create(q0, q1, q2, q3).AsByte().StoreUnsafe(ref Unsafe.As<UInt256, byte>(ref result));
                }
                else
                {
                    result = new UInt256(q0, q1, q2, q3);
                }
                return;
            }
        }
        if (a < b)
        {
            result = default;
            return;
        }
        if (!Avx2.IsSupported && b123 != 0 && b.u0 == 0 && (b123 & (b123 - 1UL)) == 0 && ((b.u1 & b.u2) | ((b.u1 | b.u2) & b.u3)) == 0)
        {
            int limbIndex = b.u1 != 0 ? 1 : (b.u2 != 0 ? 2 : 3);
            ShiftRight(a.u0, a.u1, a.u2, a.u3, (limbIndex << 6) + BitOperations.TrailingZeroCount(b123), signed: false, out result);
            return;
        }
        UInt256.Divide(in a, in b, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Mod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Debug.Assert(!b.IsZero);
        ulong b123 = b.u1 | b.u2 | b.u3;
        if (b123 == 0)
        {
            ulong d = b.u0;
            if (!Avx2.IsSupported && (d & (d - 1UL)) == 0)
            {
                result = new UInt256(a.u0 & (d - 1UL));
                return;
            }
            if (X86Base.X64.IsSupported)
            {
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
                Unsafe.SkipInit(out result);
                EvmStack.WriteSmallWordToSlot(ref Unsafe.As<UInt256, byte>(ref result), r);
                return;
            }
        }
        if (a < b)
        {
            result = a;
            return;
        }
        if (!Avx2.IsSupported && b123 != 0 && b.u0 == 0 && (b123 & (b123 - 1UL)) == 0 && ((b.u1 & b.u2) | ((b.u1 | b.u2) & b.u3)) == 0)
        {
            int limbIndex = b.u1 != 0 ? 1 : (b.u2 != 0 ? 2 : 3);
            ulong lowMask = b123 - 1UL;
            ulong m1 = limbIndex > 1 ? ulong.MaxValue : lowMask;
            ulong m2 = limbIndex > 2 ? ulong.MaxValue : (limbIndex == 2 ? lowMask : 0UL);
            ulong m3 = limbIndex == 3 ? lowMask : 0UL;
            if (Vector128.IsHardwareAccelerated)
            {
                Unsafe.SkipInit(out result);
                ref byte dst = ref Unsafe.As<UInt256, byte>(ref result);
                Vector128.Create(a.u0, a.u1 & m1).AsByte().StoreUnsafe(ref dst);
                Vector128.Create(a.u2 & m2, a.u3 & m3).AsByte().StoreUnsafe(ref dst, 16);
            }
            else
            {
                result = new UInt256(a.u0, a.u1 & m1, a.u2 & m2, a.u3 & m3);
            }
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
        Debug.Assert(!b.IsZero);
        ulong signA = (ulong)((long)a.u3 >> 63);
        ulong signB = (ulong)((long)b.u3 >> 63);
        ulong aHi = (a.u1 ^ signA) | (a.u2 ^ signA) | (a.u3 ^ signA) | ((a.u0 ^ signA) >> 63);
        ulong bHi = (b.u1 ^ signB) | (b.u2 ^ signB) | (b.u3 ^ signB) | ((b.u0 ^ signB) >> 63);
        if ((aHi | bHi) == 0)
        {
            long lhs = (long)a.u0;
            long rhs = (long)b.u0;
            if (lhs == long.MinValue && rhs == -1L)
            {
                result = new UInt256(1UL << 63);
                return;
            }
            long quotient = lhs / rhs;
            ulong signQ = (ulong)(quotient >> 63);
            result = new UInt256((ulong)quotient, signQ, signQ, signQ);
            return;
        }

        SignedDivideWide(in a, in b, signA, signB, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Negate256(in UInt256 x, out UInt256 result)
    {
        ulong u0 = 0UL - x.u0;
        if (u0 != 0)
        {
            result = new UInt256(u0, ~x.u1, ~x.u2, ~x.u3);
            return;
        }
        ulong u1 = 0UL - x.u1;
        if (u1 != 0)
        {
            result = new UInt256(0UL, u1, ~x.u2, ~x.u3);
            return;
        }
        ulong u2 = 0UL - x.u2;
        result = new UInt256(0UL, 0UL, u2, u2 != 0 ? ~x.u3 : 0UL - x.u3);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SignedDivideWide(in UInt256 a, in UInt256 b, ulong signA, ulong signB, out UInt256 result)
    {
        Unsafe.SkipInit(out UInt256 absA);
        scoped ref readonly UInt256 lhs = ref a;
        if (signA != 0)
        {
            Negate256(in a, out absA);
            lhs = ref absA;
        }

        Unsafe.SkipInit(out UInt256 absB);
        scoped ref readonly UInt256 rhs = ref b;
        if (signB != 0)
        {
            Negate256(in b, out absB);
            rhs = ref absB;
        }

        Divide256(in lhs, in rhs, out result);
        if (signA != signB)
            Negate256(in result, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedMod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Debug.Assert(!b.IsZero);
        ulong signA = (ulong)((long)a.u3 >> 63);
        ulong signB = (ulong)((long)b.u3 >> 63);
        ulong aHi = (a.u1 ^ signA) | (a.u2 ^ signA) | (a.u3 ^ signA) | ((a.u0 ^ signA) >> 63);
        ulong bHi = (b.u1 ^ signB) | (b.u2 ^ signB) | (b.u3 ^ signB) | ((b.u0 ^ signB) >> 63);
        if ((aHi | bHi) == 0)
        {
            long rhs = (long)b.u0;
            if (rhs == -1L)
            {
                result = default;
                return;
            }
            long rem = (long)a.u0 % rhs;
            ulong signR = (ulong)(rem >> 63);
            result = new UInt256((ulong)rem, signR, signR, signR);
            return;
        }

        SignedModWide(in a, in b, signA, signB, out result);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SignedModWide(in UInt256 a, in UInt256 b, ulong signA, ulong signB, out UInt256 result)
    {
        Unsafe.SkipInit(out UInt256 absA);
        scoped ref readonly UInt256 lhs = ref a;
        if (signA != 0)
        {
            Negate256(in a, out absA);
            lhs = ref absA;
        }

        Unsafe.SkipInit(out UInt256 absB);
        scoped ref readonly UInt256 rhs = ref b;
        if (signB != 0)
        {
            Negate256(in b, out absB);
            rhs = ref absB;
        }

        if (rhs.IsOne)
        {
            result = default;
            return;
        }

        Mod256(in lhs, in rhs, out result);
        if (signA != 0)
            Negate256(in result, out result);
    }
}
