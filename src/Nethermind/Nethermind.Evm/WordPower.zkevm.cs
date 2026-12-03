// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Evm;

/// <summary>One 256-bit multiply-add, the step <see cref="WordPower"/> builds a power from.</summary>
internal unsafe interface IWordProduct
{
    /// <summary>Computes <c>A * B + C</c> of <paramref name="block"/> into its <c>Low</c> word, and its <c>High</c> word if it computes one.</summary>
    /// <remarks>
    /// A result word must not be an operand, as the zkVM may assume that they do not overlap. <see cref="WordPower"/>
    /// does not read <c>High</c>.
    /// </remarks>
    static abstract void MultiplyAdd(Accelerators.Arith256Parameters* block);
}

/// <summary>EXP as a short run of 256-bit products, for a guest whose zkVM computes a product in a few precompile calls.</summary>
internal static unsafe class WordPower
{
    /// <summary>Computes <c>power ^ exponent mod 2^256</c> into <paramref name="result"/>, which aliases neither operand.</summary>
    /// <param name="power">The base, above one.</param>
    /// <param name="exponent">The exponent, not zero.</param>
    /// <param name="result">The word to receive the power.</param>
    /// <remarks>
    /// Every product is one <typeparamref name="TProduct"/> step. A word that a product changes is a pair of words, and
    /// the product writes the spare one, so no result overlaps an operand. A short exponent takes square-and-multiply
    /// from its top bit. An even base gives zero when its low zero bits times the exponent are 256 or more. An odd base <c>b</c> with a long exponent is squared until <c>p = b^(2^s)</c> is
    /// <c>1 + x * 2^32</c>, at most 30 times, as each square of an odd number adds one low bit to its distance from
    /// one; the low <c>s</c> bits of the exponent take their products on the way. For <c>n</c>, the rest of the
    /// exponent, <c>p^n</c> is the binomial series, whose terms from <c>k = 8</c> on are multiples of 2^256:
    /// <c>sum over k below 8 of n(n-1)...(n-k+1) * x^k / k! * 2^(32k)</c>. If <c>x</c> is a multiple of <c>2^z</c>,
    /// the terms from <c>k * (32 + z) = 256</c> on are too, and are not taken. The running product is exact modulo 2^256,
    /// and <see cref="SeriesFactors"/> holds, for each <c>k</c>, the inverse of the odd part of <c>k!</c> times
    /// <c>2^(32k - v)</c>, with <c>2^v</c> the even part of <c>k!</c>: the product is a multiple of <c>2^v</c>, and
    /// <c>v</c> is below <c>32k</c>, so the factor divides it exactly.
    /// </remarks>
    [SkipLocalsInit]
    public static void Exp<TProduct>(ulong* power, ulong* exponent, ulong* result)
        where TProduct : struct, IWordProduct
    {
        Debug.Assert((exponent[0] | exponent[1] | exponent[2] | exponent[3]) != 0, "a zero exponent");
        const int Zero = 0, High = 4, Square = 8, Value = 16, Count = 24, Product = 28, Sum = 36, Factor = 44;
        // On a 32-byte boundary, as Airbender's delegation takes its operands.
        byte* unaligned = stackalloc byte[48 * sizeof(ulong) + 31];
        ulong* words = (ulong*)(((nuint)unaligned + 31) & ~(nuint)31);
        Accelerators.Arith256Parameters first, second;
        words[Zero] = 0;
        words[Zero + 1] = 0;
        words[Zero + 2] = 0;
        words[Zero + 3] = 0;

        ulong exponent0 = exponent[0];
        int top = exponent[3] != 0 ? 3 : exponent[2] != 0 ? 2 : exponent[1] != 0 ? 1 : 0;
        int bits = top * 64 + 64 - BitOperations.LeadingZeroCount(exponent[top]);
        bool odd = (power[0] & 1) != 0;
        if (!odd && (top != 0 || exponent0 >= 256 || (ulong)TrailingZeroCount(power) * exponent0 >= 256))
        {
            Unsafe.CopyBlock(result, words + Zero, 32);
            return;
        }

        if ((power[0] & power[1] & power[2] & power[3]) == ulong.MaxValue)
        {
            // Minus one: itself to an odd exponent, one to an even one.
            result[0] = (exponent0 & 1) != 0 ? ulong.MaxValue : 1;
            ulong high = 0UL - (exponent0 & 1);
            result[1] = high;
            result[2] = high;
            result[3] = high;
            return;
        }

        first.C = words + Zero;
        first.High = words + High;
        second.C = words + Zero;
        second.High = words + High;
        if (!odd || (top == 0 && bits + BitOperations.PopCount(exponent0) <= ShortExponentLimit))
        {
            ulong* current = result, spare = words + Square;
            Unsafe.CopyBlock(current, power, 32);
            second.B = power;
            for (int i = bits - 2; i >= 0; i--)
            {
                first.A = current;
                first.B = current;
                first.Low = spare;
                TProduct.MultiplyAdd(&first);
                Swap(ref current, ref spare);
                if ((exponent0 >> i & 1) != 0)
                {
                    second.A = current;
                    second.Low = spare;
                    TProduct.MultiplyAdd(&second);
                    Swap(ref current, ref spare);
                }
            }

            if (current != result)
                Unsafe.CopyBlock(result, current, 32);
            return;
        }

        ulong* square = words + Square, nextSquare = square + 4;
        ulong* value = words + Value, nextValue = value + 4;
        Unsafe.CopyBlock(square, power, 32);
        bool hasValue = false;
        int squares = 0;
        while ((uint)square[0] != 1)
        {
            if ((exponent0 >> squares & 1) != 0)
            {
                if (hasValue)
                {
                    second.A = value;
                    second.B = square;
                    second.Low = nextValue;
                    TProduct.MultiplyAdd(&second);
                    Swap(ref value, ref nextValue);
                }
                else
                {
                    Unsafe.CopyBlock(value, square, 32);
                    hasValue = true;
                }
            }

            first.A = square;
            first.B = square;
            first.Low = nextSquare;
            TProduct.MultiplyAdd(&first);
            Swap(ref square, ref nextSquare);
            squares++;
        }

        // The rest of the exponent, and x: the square less its low 32 bits, which hold the one.
        ulong* count = words + Count;
        int rest = 63 - squares;
        count[0] = (exponent0 >> squares) | ((exponent[1] << 1) << rest);
        count[1] = (exponent[1] >> squares) | ((exponent[2] << 1) << rest);
        count[2] = (exponent[2] >> squares) | ((exponent[3] << 1) << rest);
        count[3] = exponent[3] >> squares;
        ulong square1 = square[1], square2 = square[2], square3 = square[3];
        ulong x0 = (square[0] >> 32) | (square1 << 32);
        ulong x1 = (square1 >> 32) | (square2 << 32);
        ulong x2 = (square2 >> 32) | (square3 << 32);
        ulong x3 = square3 >> 32;
        square[0] = x0;
        square[1] = x1;
        square[2] = x2;
        square[3] = x3;
        // The last k whose term is not a multiple of 2^256: k times the low zero bits of p - 1 stays below 256.
        int low = 32 + (x0 != 0 ? BitOperations.TrailingZeroCount(x0)
            : x1 != 0 ? 64 + BitOperations.TrailingZeroCount(x1)
            : x2 != 0 ? 128 + BitOperations.TrailingZeroCount(x2)
            : x3 != 0 ? 192 + BitOperations.TrailingZeroCount(x3) : 224);
        int terms = 255 / low;

        ulong* product = words + Product, nextProduct = product + 4;
        ulong* sum = words + Sum, nextSum = sum + 4;
        sum[0] = 1;
        sum[1] = 0;
        sum[2] = 0;
        sum[3] = 0;
        // The first block multiplies the product by the count and the second by x; the third adds the term to the sum.
        Accelerators.Arith256Parameters term;
        first.B = count;
        second.B = square;
        term.High = words + High;
        fixed (ulong* factors = SeriesFactors)
        {
            Unsafe.CopyBlock(product, count, 32);
            for (int k = 0; k < terms; k++)
            {
                second.A = product;
                second.Low = nextProduct;
                TProduct.MultiplyAdd(&second);
                Swap(ref product, ref nextProduct);
                term.A = product;
                // Out of the read-only data: Airbender's delegation takes its operands from RAM.
                Unsafe.CopyBlock(words + Factor, factors + 4 * k, 32);
                term.B = words + Factor;
                term.C = sum;
                term.Low = nextSum;
                TProduct.MultiplyAdd(&term);
                Swap(ref sum, ref nextSum);
                if (k == terms - 1)
                    break;

                if (count[0]-- == 0 && count[1]-- == 0 && count[2]-- == 0)
                    count[3]--;
                first.A = product;
                first.Low = nextProduct;
                TProduct.MultiplyAdd(&first);
                Swap(ref product, ref nextProduct);
            }
        }

        if (hasValue)
        {
            second.A = value;
            second.B = sum;
            second.Low = result;
            TProduct.MultiplyAdd(&second);
        }
        else
        {
            Unsafe.CopyBlock(result, sum, 32);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Swap(ref ulong* word, ref ulong* spare)
    {
        ulong* swapped = word;
        word = spare;
        spare = swapped;
    }

    /// <summary>The low zero bits of a word that is not zero.</summary>
    private static int TrailingZeroCount(ulong* word) =>
        word[0] != 0 ? BitOperations.TrailingZeroCount(word[0])
        : word[1] != 0 ? 64 + BitOperations.TrailingZeroCount(word[1])
        : word[2] != 0 ? 128 + BitOperations.TrailingZeroCount(word[2])
        : 192 + BitOperations.TrailingZeroCount(word[3]);

    /// <summary>The most bits and set bits together of an exponent whose square-and-multiply costs no more than the series of <see cref="Exp{TProduct}"/>.</summary>
    private const int ShortExponentLimit = 62;

    /// <summary>For <c>k</c> from 1 to 7, the factor that turns the running product of <see cref="Exp{TProduct}"/> into the term of the series.</summary>
    private static ReadOnlySpan<ulong> SeriesFactors =>
    [
        0x0000000100000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL,
        0x8000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL,
        0x0000000000000000UL, 0x5555555580000000UL, 0x5555555555555555UL, 0x5555555555555555UL,
        0x0000000000000000UL, 0x6000000000000000UL, 0x5555555555555555UL, 0x5555555555555555UL,
        0x0000000000000000UL, 0x0000000000000000UL, 0xDDDDDDDDE0000000UL, 0xDDDDDDDDDDDDDDDDUL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x5000000000000000UL, 0xA4FA4FA4FA4FA4FAUL,
        0x0000000000000000UL, 0x0000000000000000UL, 0x0000000000000000UL, 0xFF2FF2FF30000000UL,
    ];
}
