// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static System.Runtime.CompilerServices.Unsafe;

namespace Nethermind.Evm;

using Int256;

// X86Base.X64.DivRem, the 128-by-64-bit hardware division, is [Experimental].
#pragma warning disable SYSLIB5004

/// <remarks>
/// MUL, DIV, SDIV, MOD and SMOD on operands whose magnitudes fit two limbs, computed in registers. Contract code
/// mostly multiplies and divides values far below 2^128 (fixed-point arithmetic, token amounts, prices); the
/// <see cref="UInt256"/> and <see cref="Int256"/> routines reach the same result through a call, operand copies and,
/// for the signed operations, negated temporaries. Here the limbs are read straight from the stack slots and the
/// result is stored back as one word. Everything else, and every target without the 128-by-64-bit division, goes to
/// the routine the opcode always called.
/// </remarks>
public static partial class EvmInstructions
{
    /// <summary>Whether <typeparamref name="TOpMath"/> has a path in <see cref="TryLimbArithmetic{TOpMath}"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsLimbArithmetic<TOpMath>()
        where TOpMath : struct, IOpMath2Param =>
        typeof(TOpMath) == typeof(OpMul) || typeof(TOpMath) == typeof(OpDiv) || typeof(TOpMath) == typeof(OpSDiv) ||
        typeof(TOpMath) == typeof(OpMod) || typeof(TOpMath) == typeof(OpSMod);

    /// <summary>
    /// Computes <typeparamref name="TOpMath"/> on <c>a</c> (the slot above <paramref name="slot"/>) and <c>b</c>
    /// (<paramref name="slot"/>) into <paramref name="slot"/> when both magnitudes fit two limbs.
    /// </summary>
    /// <returns>Whether the result was written; when not, neither slot has changed.</returns>
    /// <remarks>
    /// The magnitudes are unsigned for MUL, DIV and MOD and absolute values for SDIV and SMOD. MUL also takes the
    /// signed magnitudes, since the product modulo 2^256 of two words is the product of their magnitudes, negated
    /// when exactly one is negative. An absolute value never fits two limbs for -2^255, so SDIV's -2^255 / -1
    /// overflow and every SMOD by -2^255 stay with the opcode's routine.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryLimbArithmetic<TOpMath>(ref byte slot)
        where TOpMath : struct, IOpMath2Param
    {
        // Slots hold the UInt256 limb layout, least significant limb first; a sits one word above b. Scalar loads
        // forward from the whole-word store that wrote either slot.
        ref ulong b = ref As<byte, ulong>(ref slot);
        ref ulong a = ref Add(ref b, EvmStack.WordSize / sizeof(ulong));

        if (typeof(TOpMath) == typeof(OpMul))
            return TryMultiplyLimbs(ref a, ref b, ref slot);

        bool signed = typeof(TOpMath) == typeof(OpSDiv) || typeof(TOpMath) == typeof(OpSMod);
        bool remainder = typeof(TOpMath) == typeof(OpMod) || typeof(TOpMath) == typeof(OpSMod);

        ulong x0, x1, xHigh, y0, y1, yHigh, xSign = 0, ySign = 0;
        if (signed)
        {
            xSign = (ulong)((long)Add(ref a, 3) >> 63);
            ySign = (ulong)((long)Add(ref b, 3) >> 63);
            Magnitude(ref a, xSign, out x0, out x1, out xHigh);
            Magnitude(ref b, ySign, out y0, out y1, out yHigh);
        }
        else
        {
            x0 = a;
            x1 = Add(ref a, 1);
            xHigh = Add(ref a, 2) | Add(ref a, 3);
            y0 = b;
            y1 = Add(ref b, 1);
            yHigh = Add(ref b, 2) | Add(ref b, 3);
        }

        if ((xHigh | yHigh) != 0)
            return false;

        ulong r0, r1;
        if (y1 == 0)
        {
            if (y0 == 0)
            {
                // Division and remainder by zero are zero.
                r0 = 0;
                r1 = 0;
            }
            else if (x1 == 0)
            {
                r0 = remainder ? x0 % y0 : x0 / y0;
                r1 = 0;
            }
            else if (X86Base.X64.IsSupported)
            {
                // Long division by one limb: x1 / y0 first, then its remainder and x0 together, which keeps the
                // high half of the second dividend below the divisor.
                ulong high = 0;
                ulong carried = x1;
                if (x1 >= y0)
                    (high, carried) = X86Base.X64.DivRem(x1, 0, y0);

                (ulong low, ulong rest) = X86Base.X64.DivRem(x0, carried, y0);
                r0 = remainder ? rest : low;
                r1 = remainder ? 0 : high;
            }
            else
            {
                return false;
            }
        }
        else if (X86Base.X64.IsSupported)
        {
            ulong quotient = Divide128(x0, x1, y0, y1, out ulong rest0, out ulong rest1);
            r0 = remainder ? rest0 : quotient;
            r1 = remainder ? rest1 : 0;
        }
        else
        {
            return false;
        }

        if (signed)
        {
            // The quotient is negative when the signs differ, the remainder when the dividend is negative; a zero
            // result negates to zero.
            ulong sign = remainder ? xSign : xSign ^ ySign;
            ulong r2 = 0, r3 = 0;
            NegateIf(sign, ref r0, ref r1, ref r2, ref r3);
            WriteLimbsToSlot(ref slot, r0, r1, r2, r3);
        }
        else
        {
            WriteLimbsToSlot(ref slot, r0, r1);
        }

        return true;
    }

    /// <summary>The MUL part of <see cref="TryLimbArithmetic{TOpMath}"/>.</summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryMultiplyLimbs(ref ulong a, ref ulong b, ref byte slot)
    {
        ulong a0 = a, a1 = Add(ref a, 1), b0 = b, b1 = Add(ref b, 1);
        ulong p0, p1, p2, p3;
        if ((Add(ref a, 2) | Add(ref a, 3) | Add(ref b, 2) | Add(ref b, 3)) == 0)
        {
            if ((a1 | b1) == 0)
            {
                p1 = Math.BigMul(a0, b0, out p0);
                WriteLimbsToSlot(ref slot, p0, p1);
                return true;
            }

            MultiplyMagnitudes(a0, a1, b0, b1, out p0, out p1, out p2, out p3);
            WriteLimbsToSlot(ref slot, p0, p1, p2, p3);
            return true;
        }

        ulong xSign = (ulong)((long)Add(ref a, 3) >> 63);
        ulong ySign = (ulong)((long)Add(ref b, 3) >> 63);
        Magnitude(ref a, xSign, out ulong x0, out ulong x1, out ulong xHigh);
        Magnitude(ref b, ySign, out ulong y0, out ulong y1, out ulong yHigh);
        if ((xHigh | yHigh) != 0)
            return false;

        MultiplyMagnitudes(x0, x1, y0, y1, out p0, out p1, out p2, out p3);
        NegateIf(xSign ^ ySign, ref p0, ref p1, ref p2, ref p3);
        WriteLimbsToSlot(ref slot, p0, p1, p2, p3);
        return true;
    }

    /// <summary>The full product of <c>(x1, x0)</c> and <c>(y1, y0)</c>, least significant limb first.</summary>
    /// <remarks>Two limbs by one take two multiplications rather than four.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MultiplyMagnitudes(ulong x0, ulong x1, ulong y0, ulong y1, out ulong p0, out ulong p1, out ulong p2, out ulong p3)
    {
        if (x1 != 0 && y1 != 0)
        {
            Multiply128(x0, x1, y0, y1, out p0, out p1, out p2, out p3);
            return;
        }

        bool xWide = x1 != 0;
        ulong wide0 = xWide ? x0 : y0;
        ulong wide1 = xWide ? x1 : y1;
        ulong narrow = xWide ? y0 : x0;
        ulong high = Math.BigMul(wide0, narrow, out p0);
        ulong top = Math.BigMul(wide1, narrow, out ulong low);
        p1 = high + low;
        p2 = top + (p1 < high ? 1UL : 0UL);
        p3 = 0;
    }

    /// <summary>The product of <see cref="MultiplyMagnitudes"/> for two limbs by two: four multiplications, schoolbook.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Multiply128(ulong x0, ulong x1, ulong y0, ulong y1, out ulong p0, out ulong p1, out ulong p2, out ulong p3)
    {
        ulong h00 = Math.BigMul(x0, y0, out p0);
        ulong h01 = Math.BigMul(x0, y1, out ulong l01);
        ulong h10 = Math.BigMul(x1, y0, out ulong l10);
        ulong h11 = Math.BigMul(x1, y1, out ulong l11);

        p1 = h00 + l01;
        ulong carry = p1 < l01 ? 1UL : 0UL;
        p1 += l10;
        carry += p1 < l10 ? 1UL : 0UL;

        p2 = h01 + h10;
        ulong carry2 = p2 < h10 ? 1UL : 0UL;
        p2 += l11;
        carry2 += p2 < l11 ? 1UL : 0UL;
        p2 += carry;
        carry2 += p2 < carry ? 1UL : 0UL;

        // The product is below 2^256, so the top limb takes the carries without wrapping.
        p3 = h11 + carry2;
    }

    /// <summary>
    /// The absolute value of the word at <paramref name="word"/> as its two low limbs and the OR of its two high
    /// ones, given its <paramref name="sign"/> mask (all ones when negative).
    /// </summary>
    /// <remarks>Negates as <c>(word ^ sign) + (sign &amp; 1)</c>, so a non-negative word comes out as it is.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Magnitude(ref ulong word, ulong sign, out ulong m0, out ulong m1, out ulong high)
    {
        ulong carry = sign & 1;
        m0 = (word ^ sign) + carry;
        carry = m0 < carry ? 1UL : 0UL;
        m1 = (Add(ref word, 1) ^ sign) + carry;
        carry = m1 < carry ? 1UL : 0UL;
        ulong m2 = (Add(ref word, 2) ^ sign) + carry;
        carry = m2 < carry ? 1UL : 0UL;
        ulong m3 = (Add(ref word, 3) ^ sign) + carry;
        high = m2 | m3;
    }

    /// <summary>Negates <c>(r0, r1, r2, r3)</c> modulo 2^256 when <paramref name="sign"/> is all ones.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NegateIf(ulong sign, ref ulong r0, ref ulong r1, ref ulong r2, ref ulong r3)
    {
        ulong carry = sign & 1;
        r0 = (r0 ^ sign) + carry;
        carry = r0 < carry ? 1UL : 0UL;
        r1 = (r1 ^ sign) + carry;
        carry = r1 < carry ? 1UL : 0UL;
        r2 = (r2 ^ sign) + carry;
        carry = r2 < carry ? 1UL : 0UL;
        r3 = (r3 ^ sign) + carry;
    }

    /// <summary>
    /// Divides <c>(x1, x0)</c> by <c>(y1, y0)</c> for a non-zero <paramref name="y1"/>, so the quotient fits one limb.
    /// </summary>
    /// <remarks>
    /// Doubleword division from one long division (Hacker's Delight, 2nd ed., 9-5): the divisor is normalized so its
    /// top limb has the high bit set, and the dividend halved so its high limb stays below that limb and the hardware
    /// division cannot overflow. The estimate this gives, shifted back, is the quotient or one above it; less one, it
    /// is the quotient or one below, and the remainder settles which. Every product here is at most <c>x</c>, so
    /// nothing overflows two limbs.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Divide128(ulong x0, ulong x1, ulong y0, ulong y1, out ulong rest0, out ulong rest1)
    {
        int shift = BitOperations.LeadingZeroCount(y1);
        // y >> (64 - shift), with the shift split in two so that a zero shift gives zero rather than y0.
        ulong top = (y1 << shift) | ((y0 >> 1) >> (63 - shift));
        ulong estimate = X86Base.X64.DivRem((x0 >> 1) | (x1 << 63), x1 >> 1, top).Quotient;
        ulong quotient = estimate >> (63 - shift);
        if (quotient != 0)
            quotient--;

        ulong productHigh = Math.BigMul(quotient, y0, out ulong productLow) + quotient * y1;
        rest0 = x0 - productLow;
        rest1 = x1 - productHigh - (x0 < productLow ? 1UL : 0UL);
        if (rest1 > y1 || (rest1 == y1 && rest0 >= y0))
        {
            quotient++;
            ulong borrow = rest0 < y0 ? 1UL : 0UL;
            rest0 -= y0;
            rest1 = rest1 - y1 - borrow;
        }

        return quotient;
    }

    /// <summary>Stores a value below 2^128 into a stack slot as one word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteLimbsToSlot(ref byte slot, ulong r0, ulong r1)
    {
        // The next opcode usually reads the slot back with a full-width vector load, which the CPU can forward only
        // from a single store covering it.
        if (Vector256.IsHardwareAccelerated)
        {
            Vector128.Create(r0, r1).ToVector256().AsByte().StoreUnsafe(ref slot);
        }
        else
        {
            WriteLimbsToSlot(ref slot, r0, r1, 0, 0);
        }
    }

    /// <summary>Stores four limbs into a stack slot as one word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteLimbsToSlot(ref byte slot, ulong r0, ulong r1, ulong r2, ulong r3)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256.Create(r0, r1, r2, r3).AsByte().StoreUnsafe(ref slot);
        }
        else
        {
            ref ulong parts = ref As<byte, ulong>(ref slot);
            parts = r0;
            Add(ref parts, 1) = r1;
            Add(ref parts, 2) = r2;
            Add(ref parts, 3) = r3;
        }
    }

    /// <summary>Computes <typeparamref name="TOpMath"/> on the operands at <paramref name="slot"/> with its own routine.</summary>
    /// <remarks>Out of line, so the opcode's handler keeps the wide routine out of its frame.</remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Math2ParamInSlot<TOpMath>(ref byte slot)
        where TOpMath : struct, IOpMath2Param
    {
        // The result goes to a local because the Int256 routines are not guaranteed alias-safe.
        ref UInt256 b = ref As<byte, UInt256>(ref slot);
        TOpMath.Operation(in Add(ref b, 1), in b, out UInt256 result);
        EvmStack.WriteUInt256ToSlot(ref slot, in result);
    }
}
