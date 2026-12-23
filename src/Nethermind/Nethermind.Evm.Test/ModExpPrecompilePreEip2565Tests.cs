// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Extensions;
using Nethermind.Evm.Precompiles;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

#pragma warning disable CS0618 // ModExpPrecompilePreEip2565 is Obsolete
public class ModExpPrecompilePreEip2565Tests : PrecompileTests<ModExpPrecompilePreEip2565, ModExpPrecompilePreEip2565Tests>, IPrecompileTests
{
    static IEnumerable<string> IPrecompileTests.TestFiles()
    {
        yield return "modexp.json";
    }

    [Test]
    public void Gas_cost_treats_missing_exponent_bytes_as_zero([Values] bool hasExponentByte)
    {
        byte[] input = new byte[hasExponentByte ? 99 : 98];
        input[31] = 2;
        input[63] = 32;
        input[95] = 2;
        if (hasExponentByte) input[98] = 1;

        ulong gas = ModExpPrecompilePreEip2565.Instance.DataGasCost(input, Byzantium.Instance);

        Assert.That(gas, Is.EqualTo(hasExponentByte ? 49UL : 0UL));
    }

    [Test]
    public void Operand_complexity_accepts_lengths_through_uint64_max()
    {
        UInt256 limit = ulong.MaxValue;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModExpPrecompilePreEip2565.TryGetOperandComplexity(limit, out _), Is.True);
            Assert.That(ModExpPrecompilePreEip2565.TryGetOperandComplexity(limit + UInt256.One, out _), Is.False);
        }
    }

    [Test]
    public void Gas_cost_saturates_when_an_operand_length_exceeds_uint64()
    {
        byte[] input = new byte[96];
        UInt256 operandLength = (UInt256)ulong.MaxValue + UInt256.One;
        operandLength.ToBigEndian(input.AsSpan(0, 32));

        Assert.That(ModExpPrecompilePreEip2565.Instance.DataGasCost(input, Byzantium.Instance), Is.EqualTo(ulong.MaxValue));
    }

    [Test]
    public void Gas_cost_saturates_when_the_cost_product_overflows()
    {
        byte[] input = new byte[96];
        input[31] = 64;
        UInt256.MaxValue.ToBigEndian(input.AsSpan(32, 32));

        Assert.That(ModExpPrecompilePreEip2565.Instance.DataGasCost(input, Byzantium.Instance), Is.EqualTo(ulong.MaxValue));
    }

    // modulusLength = 2^128 exceeds ulong; the old wrapping UInt256 arithmetic charged 0 gas for it.
    [Test]
    public void Gas_cost_is_max_when_operand_length_exceeds_ulong()
    {
        byte[] input = InputWithAdjustedExponentLength2Pow255();
        input[79] = 0x01;

        ulong gas = ModExpPrecompilePreEip2565.Instance.DataGasCost(input, Byzantium.Instance);

        Assert.That(gas, Is.EqualTo(ulong.MaxValue));
    }

    // modulusLength = 2^63 passes the operand guard, but complexity * 2^255 overflows UInt256 and used to wrap to 0.
    [Test]
    public void Gas_cost_is_max_when_gas_multiplication_overflows()
    {
        byte[] input = InputWithAdjustedExponentLength2Pow255();
        input[88] = 0x80;

        ulong gas = ModExpPrecompilePreEip2565.Instance.DataGasCost(input, Byzantium.Instance);

        Assert.That(gas, Is.EqualTo(ulong.MaxValue));
    }

    // baseLength = 0, expLength = 2^252 + 32 with no exponent bytes, so the adjusted exponent length is 2^255.
    private static byte[] InputWithAdjustedExponentLength2Pow255()
    {
        byte[] input = new byte[96];
        input[32] = 0x10;
        input[63] = 0x20;
        return input;
    }

    [TestCase(
        "00000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000002003fffffffffffffffffffffffffffffffffffffffffffffffffffffffefffffc2efffffffffffffffffffffffffffffffffffffffffffffffffffffffefffffc2f",
        "11",
        TestName = "pre2565: 32-byte modulus result, one trailing byte"
    )]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000000000004000000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000040e09ad9675465c53a109fac66a445c91b292d2bb2c5268addb30cd82f80fcb0033ff97c80a5fc6f39193ae969c6ede6710a6b7ac27078a06d90ef1c72e5c85fb502fc9e1f6beb81516545975218075ec2af118cd8798df6e08a147c60fd6095ac2bb02c2908cf4dd7c81f11c289e4bce98f3553768f392a80ce22bf5c4f4a248c6b",
        "deadbeef",
        TestName = "pre2565: 64-byte modulus result, four trailing bytes"
    )]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000",
        "cafebabe",
        TestName = "pre2565: baseLength=0 modulusLength=0, exp ignored"
    )]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000800000000000000000000000000000000000000000000000000000000000000000000001",
        "11223344",
        TestName = "pre2565: expLength>int.MaxValue overflow-safe SafeSlice"
    )]
    [TestCase(
        "0100000000000000000000000000000000000000000000000000000000000000"
        + "0000000000000000000000000000000000000000000000000000000000000001"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        "aabbcc",
        TestName = "pre2565: baseLen byte[0] non-zero saturates ReadCappedLength"
    )]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000001"
        + "0100000000000000000000000000000000000000000000000000000000000000"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        "aabbcc",
        TestName = "pre2565: expLen byte[0] non-zero saturates ReadCappedLength"
    )]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000007fffffff"
        + "0000000000000000000000000000000000000000000000000000000000000001"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        "aabbcc",
        TestName = "pre2565: baseLen=0x7FFFFFFF exact int.MaxValue boundary"
    )]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000001"
        + "000000000000000000000000000000000000000000000000000000007fffffff"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        "aabbcc",
        TestName = "pre2565: expLen=0x7FFFFFFF exact int.MaxValue boundary"
    )]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000080000000"
        + "0000000000000000000000000000000000000000000000000000000000000001"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        "aabbcc",
        TestName = "pre2565: baseLen=0x80000000 uint high bit set saturates ReadCappedLength"
    )]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000001"
        + "00000000000000000000000000000000000000000000000000000001ffffffff"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        "aabbcc",
        TestName = "pre2565: expLen byte[27] non-zero saturates ReadCappedLength (last upper byte)"
    )]
    public void NormalizedInput_SameOutput(string input, string trailing) =>
        RunEffectiveInputTest(ModExpPrecompilePreEip2565.Instance, input, trailing, Byzantium.Instance);

    // Inputs are baseLength = 0 and the given expLength and modulusLength, with no further data.
    [TestCase(
        "0008000000000000000000000000000000000000000000000000000000000020",
        "0000000000000100000000000000000000000000000000000000000000000000",
        ulong.MaxValue,
        TestName = "pre2565: square and product overflow saturate (unchecked price wrapped to 0)")]
    [TestCase(
        "0800000000000000000000000000000000000000000000000000000000000020",
        "0000000000000000000000000000000000000000000000000000000000000002",
        ulong.MaxValue,
        TestName = "pre2565: product-only overflow saturates (unchecked price wrapped to 0)")]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000000",
        "10000000000000000000000000000000000000000000000000000000000001a0",
        ulong.MaxValue,
        TestName = "pre2565: square-only overflow saturates (unchecked price wrapped to 540)")]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000000",
        "0000000000000000000000000000000000000000000000000000000000000401",
        17899UL,
        TestName = "pre2565: modulusLength 1025 takes the above-1024 complexity branch")]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000000",
        "0000000000000000000000000000000000000000000000000000000040000000",
        3602905471690188UL,
        TestName = "pre2565: modulusLength 2^30 takes the above-1024 complexity branch")]
    public void DataGasCost_MatchesEip198OrSaturates(string expLength, string modulusLength, ulong expected)
    {
        byte[] input = Bytes.FromHexString("0000000000000000000000000000000000000000000000000000000000000000" + expLength + modulusLength);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModExpPrecompilePreEip2565.Instance.DataGasCost(input, Byzantium.Instance), Is.EqualTo(expected));
            Assert.That(ModExpPrecompile.Instance.DataGasCost(input, Byzantium.Instance), Is.EqualTo(expected));
        }
    }

    [TestCase(
        "000000000000000000000000000000000000000000000000000000007fffffff"
        + "0000000000000000000000000000000000000000000000000000000000000001",
        14411570333761358UL,
        TestName = "pre2565: exponent offset past int.MaxValue in a short input")]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000007fffffe1"
        + "0000000000000000000000000000000000000000000000000000000000000020",
        14411569931107457UL,
        TestName = "pre2565: exponent offset just past int.MaxValue in a short input")]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000007fffffa0"
        + "0000000000000000000000000000000000000000000000000000000000000020",
        14411569058690691UL,
        TestName = "pre2565: exponent offset at int.MaxValue, the last that slices")]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000007fffffa1"
        + "0000000000000000000000000000000000000000000000000000000000000020",
        14411569072112487UL,
        TestName = "pre2565: exponent offset one past int.MaxValue, the first read as zero")]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000007fffffff00",
        14411570333761358UL,
        TestName = "pre2565: exponent offset past int.MaxValue with the exponent length truncated")]
    public void DataGasCost_ExponentPastIntMaxValue_MatchesEip198(string input, ulong expected)
    {
        byte[] data = Bytes.FromHexString(input);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModExpPrecompilePreEip2565.Instance.DataGasCost(data, Byzantium.Instance), Is.EqualTo(expected));
            Assert.That(ModExpPrecompile.Instance.DataGasCost(data, Byzantium.Instance), Is.EqualTo(expected));
        }
    }

    [TestCaseSource(typeof(ModExpPrecompileTests), nameof(ModExpPrecompileTests.OversizedLengths))]
    public void TestOversizedLengths(string input, string expectedOutput, bool status) =>
        RunTest(input, expectedOutput, status, Byzantium.Instance);
}
