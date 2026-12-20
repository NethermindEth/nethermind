// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Numerics;
using Nethermind.Int256;
using Nethermind.Zkvm.Abstractions;
using NUnit.Framework;

namespace Nethermind.Evm.ZkEvm.Test;

/// <summary>
/// <see cref="WordPower"/> against a <see cref="BigInteger"/> oracle, with its product step in software: a zkVM guest
/// runs the same steps on its own product step, which calls precompiles the host does not have.
/// </summary>
public unsafe class WordPowerTests
{
    private static readonly BigInteger Modulus = BigInteger.One << 256;
    private static readonly UInt256 Max = UInt256.MaxValue;

    [ThreadStatic]
    private static int _products;

    private static IEnumerable<TestCaseData> Cases()
    {
        UInt256 high = UInt256.One << 255;
        // A short exponent: square-and-multiply.
        yield return new TestCaseData((UInt256)3, (UInt256)5).SetName("3 ^ 5");
        yield return new TestCaseData((UInt256)3, UInt256.One).SetName("3 ^ 1");
        yield return new TestCaseData(Max - 2, (UInt256)0xffff).SetName("a wide base to a short exponent");
        yield return new TestCaseData((UInt256)7, (UInt256)(1UL << 40)).SetName("7 ^ 2^40");
        // An even base: zero from an exponent of 256 on.
        yield return new TestCaseData((UInt256)2, (UInt256)255).SetName("2 ^ 255");
        yield return new TestCaseData((UInt256)2, (UInt256)256).SetName("2 ^ 256");
        yield return new TestCaseData((UInt256)6, (UInt256)255).SetName("6 ^ 255");
        yield return new TestCaseData(high, (UInt256)2).SetName("2^255 squared");
        yield return new TestCaseData((UInt256)6, Max).SetName("an even base to the largest exponent");
        yield return new TestCaseData((UInt256.One << 200) + (UInt256.One << 100), (UInt256)3).SetName("2^200 + 2^100 cubed");
        yield return new TestCaseData((UInt256.One << 64) + (UInt256.One << 63), (UInt256)4).SetName("2^64 + 2^63 to the fourth");
        // Minus one.
        yield return new TestCaseData(Max, Max).SetName("-1 to an odd exponent");
        yield return new TestCaseData(Max, Max - 1).SetName("-1 to an even exponent");
        // An odd base and a long exponent: the squares and then the series.
        yield return new TestCaseData((UInt256)3, Max).SetName("3 to the largest exponent");
        yield return new TestCaseData((UInt256)7, UInt256.One << 64).SetName("7 ^ 2^64");
        // Base 3 squares 30 times, which leaves a count of 2^64: its first decrement borrows from the second limb.
        yield return new TestCaseData((UInt256)3, UInt256.One << 94).SetName("3 ^ 2^94");
        yield return new TestCaseData(Max - 2, Max - 4).SetName("-3 ^ -5");
        yield return new TestCaseData(high + 1, high + 12345).SetName("2^255 + 1 to a long exponent");
        // A base near one or minus one: few squares, and a series with few terms.
        yield return new TestCaseData((UInt256.One << 32) + 1, (UInt256.One << 200) + 3).SetName("1 + 2^32 to a long exponent");
        // 1 - 2^64 + 2^128 - 2^192: the sum of the series carries and borrows through every limb.
        yield return new TestCaseData((UInt256.One << 64) + 1, Max).SetName("1 + 2^64 to the largest exponent");
        yield return new TestCaseData((UInt256.One << 128) + 1, Max - 4).SetName("1 + 2^128 to a long exponent");
        yield return new TestCaseData((UInt256.One << 224) + 1, Max - 6).SetName("1 + 2^224 to a long exponent");
        yield return new TestCaseData(Max - (UInt256.One << 200) + 2, Max - 8).SetName("1 - 2^200 to a long exponent");
        yield return new TestCaseData((UInt256.One << 64) - 1, (UInt256.One << 100) + 1).SetName("2^64 - 1 to a long exponent");
        yield return new TestCaseData((UInt256.One << 160) - 1, (UInt256.One << 250) + 77).SetName("2^160 - 1 to a long exponent");
    }

    [TestCaseSource(nameof(Cases))]
    public void Exp_matches_the_oracle(UInt256 power, UInt256 exponent) =>
        Assert.That(Exp(power, exponent), Is.EqualTo(Expected(power, exponent)));

    [TestCaseSource(nameof(Cases))]
    public void Exp_with_the_OpenVM_addition_matches_the_oracle(UInt256 power, UInt256 exponent) =>
        Assert.That(Exp<OpenVmAddition>(power, exponent), Is.EqualTo(Expected(power, exponent)));

    [Test]
    public void The_OpenVM_addition_carries_through_every_limb()
    {
        ulong[] limbs = [0, 1, 1UL << 63, ulong.MaxValue - 1, ulong.MaxValue];
        UInt256 sum, addend;
        ulong* sumLimbs = (ulong*)&sum, addendLimbs = (ulong*)&addend;
        for (int i = 0; i < 390_625; i++)
        {
            for (int limb = 0, digits = i; limb < 8; limb++, digits /= 5)
                (limb < 4 ? sumLimbs : addendLimbs)[limb & 3] = limbs[digits % 5];

            UInt256 expected = sum + addend;
            EvmInstructions.OpenVmProduct.Add(sumLimbs, addendLimbs);
            if (sum != expected)
                Assert.Fail($"{expected - addend} + {addend} gave {sum}");
        }
    }

    [Test]
    public void Exp_matches_the_oracle_on_random_operands()
    {
        Random random = new(8128);
        Span<byte> bytes = stackalloc byte[32];
        int[] widths = [1, 8, 16, 32];
        for (int i = 0; i < 2000; i++)
        {
            UInt256 power = Next(random, bytes, widths[i % 4]);
            UInt256 exponent = Next(random, bytes, widths[(i / 4) % 4]);
            if (power <= UInt256.One || exponent.IsZero) continue;

            Assert.That(Exp(power, exponent), Is.EqualTo(Expected(power, exponent)), $"{power} ^ {exponent}");
        }
    }

    [Test]
    public void A_long_exponent_takes_a_bounded_number_of_products()
    {
        Exp(3, Max);
        // At most 30 squares, a product for each of the exponent's low bits, three for a term and one at the end.
        Assert.That(_products, Is.LessThanOrEqualTo(30 + 30 + 3 * 7 + 1));
    }

    [Test]
    public void An_even_base_whose_power_is_zero_takes_no_product(
        [Values(2, 63, 100, 200)] int zeros)
    {
        UInt256 power = (UInt256.One << zeros) * 3;
        UInt256 exponent = (UInt256)((255 + zeros) / zeros);
        UInt256 result = Exp(power, exponent);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(UInt256.Zero));
            Assert.That(_products, Is.Zero);
        }
    }

    [Test]
    public void A_base_near_one_takes_only_the_terms_it_needs()
    {
        UInt256 power = (UInt256.One << 128) + 1;
        UInt256 result = Exp(power, Max);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(Expected(power, Max)));
            // No square, and one term: from k = 2 on, each term is a multiple of 2^256.
            Assert.That(_products, Is.EqualTo(2));
        }
    }

    private static UInt256 Next(Random random, Span<byte> bytes, int width)
    {
        bytes.Clear();
        random.NextBytes(bytes[..width]);
        return new UInt256(bytes, isBigEndian: false);
    }

    private static UInt256 Exp(UInt256 power, UInt256 exponent) => Exp<SoftwareProduct>(power, exponent);

    private static UInt256 Exp<TProduct>(UInt256 power, UInt256 exponent) where TProduct : struct, IWordProduct
    {
        _products = 0;
        // The caller's words on a 32-byte boundary, so every word that reaches a product must be one.
        byte* buffer = stackalloc byte[3 * 32 + 31];
        UInt256* words = (UInt256*)(((nuint)buffer + 31) & ~(nuint)31);
        words[0] = power;
        words[1] = exponent;
        WordPower.Exp<TProduct>((ulong*)words, (ulong*)(words + 1), (ulong*)(words + 2));
        return words[2];
    }

    private static UInt256 Expected(UInt256 power, UInt256 exponent) =>
        (UInt256)BigInteger.ModPow((BigInteger)power, (BigInteger)exponent, Modulus);

    /// <summary>Counts a product and fails one whose words a zkVM product step cannot take.</summary>
    private static void CheckWords(Accelerators.Arith256Parameters* block)
    {
        _products++;
        // Airbender's delegation takes 32-byte aligned operands from RAM: the stack, not the read-only data.
        byte local;
        nint stack = (nint)(&local);
        foreach (nint word in (ReadOnlySpan<nint>)[(nint)block->A, (nint)block->B, (nint)block->C, (nint)block->Low])
        {
            if ((word & 31) != 0 || Math.Abs((long)word - stack) >= 1 << 20)
                Assert.Fail("a word is not 32-byte aligned on the stack");
        }

        Assert.That(new[] { (nint)block->Low, (nint)block->High }, Has.None.AnyOf((nint)block->A, (nint)block->B, (nint)block->C),
            "a result word overlaps an operand");
    }

    private readonly struct SoftwareProduct : IWordProduct
    {
        public static void MultiplyAdd(Accelerators.Arith256Parameters* block)
        {
            CheckWords(block);
            BigInteger value = (BigInteger)(*(UInt256*)block->A) * (BigInteger)(*(UInt256*)block->B) + (BigInteger)(*(UInt256*)block->C);
            *(UInt256*)block->Low = (UInt256)(value % Modulus);
            *(UInt256*)block->High = (UInt256)(value >> 256);
        }
    }

    /// <summary>OpenVM's product step with its multiplication in software, which the host does not have.</summary>
    private readonly struct OpenVmAddition : IWordProduct
    {
        public static void MultiplyAdd(Accelerators.Arith256Parameters* block)
        {
            CheckWords(block);
            *(UInt256*)block->Low = (UInt256)((BigInteger)(*(UInt256*)block->A) * (BigInteger)(*(UInt256*)block->B) % Modulus);
            EvmInstructions.OpenVmProduct.Add(block->Low, block->C);
        }
    }
}
