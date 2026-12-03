// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Evm;

using Int256;

public static unsafe partial class EvmInstructions
{
    // Each routine keeps the software UInt256 path unless the ZisK guest switched ZiskFlag on, so
    // every other guest and every zkEVM test on the host runs it; only MULMOD on SP1 and OpenVM differs.
    // The operands are pinned rather than copied: DIV and MOD read them in place from stack slots, and a
    // pinned local is free on NativeAOT.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void AddMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        if (!ZiskFlag.IsActive)
        {
            if (!OpenVmModularFlag.IsActive || !TryOpenVmModular(in a, in b, in m, multiply: false, out result))
                UInt256.AddMod(in a, in b, in m, out result);
            return;
        }

        Unsafe.SkipInit(out result);
        fixed (UInt256* pa = &a, pb = &b, pm = &m, pr = &result)
            ZiskArithmetic.AddMod((ulong*)pa, (ulong*)pb, (ulong*)pm, (ulong*)pr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void MulMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        if (!ZiskFlag.IsActive)
        {
            // Only SP1's runtime exports zkvm_uint256_mulmod, and only OpenVM's the division hint and its check.
            if (OpenVmModularFlag.IsActive && TryOpenVmModular(in a, in b, in m, multiply: true, out result))
                return;

            if (AirbenderFlag.IsActive)
                AirbenderMulMod256(in a, in b, in m, out result);
            else if (Sp1Flag.IsActive)
                Sp1MulMod256(in a, in b, in m, out result);
            else if (!OpenVmFlag.IsActive || a >= m || b >= m || !TryMulModHint(in a, in b, in m, out result))
                UInt256.MultiplyMod(in a, in b, in m, out result);
            return;
        }

        Unsafe.SkipInit(out result);
        fixed (UInt256* pa = &a, pb = &b, pm = &m, pr = &result)
            ZiskArithmetic.MulMod((ulong*)pa, (ulong*)pb, (ulong*)pm, (ulong*)pr);
    }

    /// <remarks>
    /// The precompile takes the multiplier and the modulus side by side and overwrites the multiplicand with the
    /// product, all 8-byte aligned, so the operands go through locals.
    /// </remarks>
    [SkipLocalsInit]
    private static void Sp1MulMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        UInt256 product = a;
        Sp1MulModOperands operands;
        operands.Multiplier = b;
        operands.Modulus = m;
        Accelerators.UInt256MulMod((ulong*)&product, (ulong*)&operands);
        result = product;
    }

    /// <summary>
    /// Computes ADDMOD or MULMOD on OpenVM's modular extension when <paramref name="m"/> is a modulus of the VM
    /// configuration and both operands are reduced; otherwise returns <see langword="false"/> and leaves the
    /// operation to the caller.
    /// </summary>
    /// <remarks>
    /// The extension takes 32-byte aligned operands, so they go through an aligned buffer. Its result is proven
    /// reduced before it is returned, since the extension alone does not constrain that.
    /// </remarks>
    [SkipLocalsInit]
    internal static bool TryOpenVmModular(in UInt256 a, in UInt256 b, in UInt256 m, bool multiply, out UInt256 result)
    {
        int index = OpenVmModular.IndexOf(m.u0, m.u1, m.u2, m.u3);
        if (index < 0 || a >= m || b >= m)
        {
            Unsafe.SkipInit(out result);
            return false;
        }

        byte* buffer = stackalloc byte[3 * 32 + 31];
        UInt256* words = (UInt256*)(((nuint)buffer + 31) & ~(nuint)31);
        words[0] = a;
        words[1] = b;
        if (multiply)
            OpenVmModular.Multiply(index, words + 2, words, words + 1);
        else
            OpenVmModular.Add(index, words + 2, words, words + 1);

        OpenVmModular.AssertReduced(index, words + 2);
        result = words[2];
        return true;
    }

    internal struct Sp1MulModOperands
    {
        public UInt256 Multiplier;
        public UInt256 Modulus;
    }

    /// <remarks>
    /// The delegation forms the 512-bit product from 32-byte aligned copies of the factors, which can come from
    /// unaligned locals, and <see cref="WordDivision"/> reduces it on 32-bit digits.
    /// </remarks>
    [SkipLocalsInit]
    private static void AirbenderMulMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        if (m.IsZero)
        {
            result = default;
            return;
        }

        if (AirbenderMontgomery.TryMultiply(in a, in b, in m, out result))
            return;

        byte* buffer = stackalloc byte[3 * 32 + 31];
        UInt256* words = (UInt256*)(((nuint)buffer + 31) & ~(nuint)31);
        words[0] = a;
        words[1] = a;
        words[2] = b;
        AirbenderArithmetic.MultiplyLow(words, words + 2);
        AirbenderArithmetic.MultiplyHigh(words + 1, words + 2);
        WordDivision.Remainder((uint*)words, in m, out result);
    }

    /// <summary>Divides <paramref name="a"/> by <paramref name="b"/> on Airbender's u256 delegation if the quotient is at most seven.</summary>
    /// <remarks>
    /// When the top limb of <paramref name="b"/> is nonzero and that of <paramref name="a"/> is below eight times it,
    /// <c>a &lt; 8 b</c>. Subtracting <paramref name="b"/> until the delegation borrows and adding it back once is then
    /// at most nine delegations, where <see cref="WordDivision"/> normalises and divides eight digits. SNARK verifiers
    /// reduce this way modulo a 254-bit prime.
    /// </remarks>
    [SkipLocalsInit]
    private static bool TryAirbenderSmallQuotient(in UInt256 a, in UInt256 b, out uint quotient, out UInt256 remainder)
    {
        if (b.u3 == 0 || a.u3 >> 3 >= b.u3)
        {
            Unsafe.SkipInit(out quotient);
            Unsafe.SkipInit(out remainder);
            return false;
        }

        byte* buffer = stackalloc byte[2 * 32 + 31];
        UInt256* words = (UInt256*)(((nuint)buffer + 31) & ~(nuint)31);
        words[0] = a;
        words[1] = b;
        uint count = 0;
        while (!AirbenderArithmetic.Subtract(words, words + 1))
            count++;

        AirbenderArithmetic.Add(words, words + 1);
        quotient = count;
        remainder = words[0];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static partial void Divide256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Debug.Assert(!b.IsZero);
        if (AirbenderFlag.IsActive)
        {
            if (TryAirbenderSmallQuotient(in a, in b, out uint quotient, out _))
                result = new UInt256(quotient);
            else
                WordDivision.DivRem(in a, in b, out result, out _);
            return;
        }

        if (!ZiskFlag.IsActive)
        {
            UInt256.Divide(in a, in b, out result);
            return;
        }

        Unsafe.SkipInit(out result);
        fixed (UInt256* pa = &a, pb = &b, pq = &result)
            Accelerators.Div256((ulong*)pa, (ulong*)pb, (ulong*)pq);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Mod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        if (AirbenderFlag.IsActive)
        {
            if (b.IsZero)
                result = default;
            else if (!TryAirbenderSmallQuotient(in a, in b, out _, out result))
                WordDivision.DivRem(in a, in b, out _, out result);
            return;
        }

        if (!ZiskFlag.IsActive)
        {
            UInt256.Mod(in a, in b, out result);
            return;
        }

        Unsafe.SkipInit(out result);
        fixed (UInt256* pa = &a, pb = &b, pr = &result)
            ZiskArithmetic.Mod((ulong*)pa, (ulong*)pb, (ulong*)pr);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Exp256(in UInt256 a, in UInt256 exponent, out UInt256 result)
    {
        if (!(ZiskFlag.IsActive || AirbenderFlag.IsActive || OpenVmFlag.IsActive) || IsSmallPower(in a, in exponent))
        {
            UInt256.Exp(in a, in exponent, out result);
            return;
        }

        Unsafe.SkipInit(out result);
        fixed (UInt256* pa = &a, pe = &exponent, pr = &result)
        {
            if (ZiskFlag.IsActive)
                ZiskArithmetic.Exp((ulong*)pa, (ulong*)pe, (ulong*)pr);
            else if (AirbenderFlag.IsActive)
                WordPower.Exp<AirbenderArithmetic.Product>((ulong*)pa, (ulong*)pe, (ulong*)pr);
            else
                WordPower.Exp<OpenVmProduct>((ulong*)pa, (ulong*)pe, (ulong*)pr);
        }
    }

    /// <summary>The multiplication of OpenVM's bigint extension as the product of <see cref="WordPower"/>.</summary>
    /// <remarks>The addend is added in limbs. The high half is not computed: <see cref="WordPower"/> reads none.</remarks>
    internal readonly struct OpenVmProduct : IWordProduct
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void MultiplyAdd(Accelerators.Arith256Parameters* block)
        {
            Accelerators.UInt256Mul(block->Low, block->A, block->B);
            Add(block->Low, block->C);
        }

        /// <summary>Adds <paramref name="addend"/> to <paramref name="low"/>, modulo 2^256.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Add(ulong* low, ulong* addend)
        {
            ulong sum = low[0] + addend[0];
            ulong carry = sum < addend[0] ? 1UL : 0UL;
            low[0] = sum;
            sum = low[1] + carry;
            carry = sum < carry ? 1UL : 0UL;
            sum += addend[1];
            carry += sum < addend[1] ? 1UL : 0UL;
            low[1] = sum;
            sum = low[2] + carry;
            carry = sum < carry ? 1UL : 0UL;
            sum += addend[2];
            carry += sum < addend[2] ? 1UL : 0UL;
            low[2] = sum;
            low[3] = low[3] + addend[3] + carry;
        }
    }

    /// <summary>Whether <see cref="UInt256.Exp"/> takes <paramref name="a"/> to <paramref name="exponent"/> without wide products.</summary>
    /// <remarks>
    /// A power that fits 64 bits is a few native multiplications, a power of ten a table entry and a power of two
    /// a shift, each below the cost of one 256-bit product on the zkVM.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSmallPower(in UInt256 a, in UInt256 exponent)
    {
        if (!a.IsUint64)
            return false;

        ulong value = a.u0;
        if ((value & (value - 1)) == 0)
            return true;

        return exponent.IsUint64 && exponent.u0 <= 77 &&
            (value == 10 || (ulong)(64 - BitOperations.LeadingZeroCount(value)) * exponent.u0 <= 64);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedDivide256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        if (ZiskFlag.IsActive)
        {
            Unsafe.SkipInit(out result);
            fixed (UInt256* pa = &a, pb = &b, pq = &result)
                Accelerators.SDiv256((ulong*)pa, (ulong*)pb, (ulong*)pq);
            return;
        }

        if (!AirbenderFlag.IsActive)
        {
            Unsafe.SkipInit(out result);
            Int256.Divide(
                in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in a)),
                in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in b)),
                out Unsafe.As<UInt256, Int256>(ref result));
            return;
        }

        // Truncating division of the magnitudes, negated when the signs differ.
        bool negativeDividend = (long)a.u3 < 0;
        bool negativeDivisor = (long)b.u3 < 0;
        UInt256 dividend = negativeDividend ? Negate(in a) : a;
        UInt256 divisor = negativeDivisor ? Negate(in b) : b;
        WordDivision.DivRem(in dividend, in divisor, out result, out _);
        if (negativeDividend != negativeDivisor)
            result = Negate(in result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedMod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Unsafe.SkipInit(out result);
        if (ZiskFlag.IsActive)
        {
            fixed (UInt256* pa = &a, pb = &b, pr = &result)
                Accelerators.SMod256((ulong*)pa, (ulong*)pb, (ulong*)pr);
            return;
        }

        Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in a)).Mod(
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in b)),
            out Unsafe.As<UInt256, Int256>(ref result));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static UInt256 Negate(in UInt256 value)
    {
        UInt256.Subtract(default, in value, out UInt256 negated);
        return negated;
    }

    /// <summary>Takes <c>(a * b) mod m</c> from the runner, for <paramref name="a"/> and <paramref name="b"/> below <paramref name="m"/>.</summary>
    /// <returns>Whether the runner's quotient and remainder passed the check; if not, the caller computes the result.</returns>
    /// <remarks>
    /// Both factors below <paramref name="m"/> keep the quotient of their 512-bit product below 2^256. The runner's
    /// pair is accepted only if <c>q * m + r</c> is the product exactly and <c>r &lt; m</c>, which pins both.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryMulModHint(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        ulong* product = stackalloc ulong[4 * LimbsPerWord];
        ulong* quotient = product + 2 * LimbsPerWord;
        ulong* remainder = quotient + LimbsPerWord;
        fixed (UInt256* pa = &a, pb = &b, pm = &m)
        {
            Accelerators.UInt256MulWide((ulong*)pa, (ulong*)pb, product);
            Accelerators.UInt512DivRemHint(product, (ulong*)pm, quotient);
            if (!Accelerators.UInt512IsDivRem(product, (ulong*)pm, quotient, remainder))
            {
                Unsafe.SkipInit(out result);
                return false;
            }
        }

        result = *(UInt256*)remainder;
        return true;
    }

    private const int LimbsPerWord = 4;
}
