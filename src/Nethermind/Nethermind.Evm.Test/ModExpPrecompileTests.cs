// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Numerics;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class ModExpPrecompileTests : PrecompileTests<ModExpPrecompile, ModExpPrecompileTests>, IPrecompileTests
{
    [TestCase(
        "00000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000020000000000000000000000000000000000000000000000000000000000000002003fffffffffffffffffffffffffffffffffffffffffffffffffffffffefffffc2efffffffffffffffffffffffffffffffffffffffffffffffffffffffefffffc2f",
        "11",
        TestName = "32-byte modulus result, one trailing byte"
    )]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000000000004000000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000040e09ad9675465c53a109fac66a445c91b292d2bb2c5268addb30cd82f80fcb0033ff97c80a5fc6f39193ae969c6ede6710a6b7ac27078a06d90ef1c72e5c85fb502fc9e1f6beb81516545975218075ec2af118cd8798df6e08a147c60fd6095ac2bb02c2908cf4dd7c81f11c289e4bce98f3553768f392a80ce22bf5c4f4a248c6b",
        "deadbeef",
        TestName = "64-byte modulus result, four trailing bytes"
    )]
    [TestCase(
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000000",
        "cafebabe",
        TestName = "baseLength=0 modulusLength=0, exp ignored"
    )]
    [TestCase(
        "00000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000000ffffffff0000000000000000000000000000000000000000000000000000000000000001",
        "11223344",
        TestName = "modulusLength uint32 overflow path"
    )]
    [TestCase(
        "0000000000000000000000000000000000000000000000000000000000000000ffffffff000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000",
        "11223344",
        TestName = "expLength uint32 overflow path"
    )]
    [TestCase(
        "ffffffff000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000001",
        "11223344",
        TestName = "baseLength uint32 overflow path"
    )]
    public void NormalizedInput_SameOutput(string input, string trailing)
    {
        RunEffectiveInputTest(input, trailing, Prague.Instance);
        RunEffectiveInputTest(input, trailing, Osaka.Instance);
    }

    [TestCaseSource(nameof(OversizedLengths))]
    public void TestOversizedLengths(string input, string expectedOutput, bool status) =>
        RunTest(input, expectedOutput, status, Prague.Instance);

    [Test]
    public void Reused_thread_scratch_gives_same_results_after_large_and_empty_operands()
    {
        // Operands above 128 bytes skip the per-thread scratch; empty operands must not see values left by earlier calls
        (int BaseLength, int ExpLength, int ModulusLength)[] shapes =
        [
            (32, 32, 32),
            (300, 3, 300),
            (32, 32, 32),
            (0, 32, 64),
            (64, 0, 64),
            (128, 2, 128),
            (129, 2, 129),
            (16, 200, 16),
            (0, 0, 0),
            (16, 16, 16),
        ];
        Random random = new(42);

        foreach ((int baseLength, int expLength, int modulusLength) in shapes)
        {
            byte[] baseBytes = RandomBytes(random, baseLength);
            byte[] expBytes = RandomBytes(random, expLength);
            byte[] modulusBytes = RandomBytes(random, modulusLength);
            if (modulusLength > 0)
                modulusBytes[^1] |= 1;

            byte[] input = Bytes.Concat(
                new BigInteger(baseLength).ToBigEndianByteArray(32),
                new BigInteger(expLength).ToBigEndianByteArray(32),
                new BigInteger(modulusLength).ToBigEndianByteArray(32),
                baseBytes, expBytes, modulusBytes);

            BigInteger modulus = ToBigInteger(modulusBytes);
            byte[] expected = modulus.IsZero
                ? new byte[modulusLength]
                : BigInteger.ModPow(ToBigInteger(baseBytes), ToBigInteger(expBytes), modulus).ToBigEndianByteArray(modulusLength);

            Assert.That(Instance.Run(input, Prague.Instance).Data, Is.EqualTo(expected), $"shape {baseLength}/{expLength}/{modulusLength}");
        }

        static byte[] RandomBytes(Random random, int length)
        {
            byte[] bytes = new byte[length];
            random.NextBytes(bytes);
            return bytes;
        }

        static BigInteger ToBigInteger(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
    }

    [Test]
    public void Zero_modulus_does_not_copy_truncated_base([Values(100, 1000)] int baseLength)
    {
        // The input ends inside the base, so the exponent and the modulus are missing and the modulus reads as zero
        byte[] input = Bytes.Concat(
            new BigInteger(baseLength).ToBigEndianByteArray(32),
            new BigInteger(1).ToBigEndianByteArray(32),
            new BigInteger(1).ToBigEndianByteArray(32),
            new byte[] { 1, 2, 3 });

        Instance.Run(input, Prague.Instance);
        long before = GC.GetAllocatedBytesForCurrentThread();
        byte[]? output = Instance.Run(input, Prague.Instance).Data;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output, Is.EqualTo(new byte[1]));
            Assert.That(allocated, Is.LessThan(baseLength));
        }
    }

    static IEnumerable<(string file, IReleaseSpec? spec)> IPrecompileTests.TestFilesWithSpec()
    {
        yield return ("modexp_eip2565.json", Prague.Instance);
        yield return ("modexp_eip7883.json", Osaka.Instance);
    }

    public static IEnumerable<TestCaseData<string, string, bool>> OversizedLengths
    {
        get
        {
            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000ffffffff000000000000000000000000000000000000000000000000000000000000000102",
                "00",
                true
            )
            { TestName = "expLen=uint32.MaxValue (0xffffffff): huge expLength wraps modulus offset to base, must return zero (pre-EIP-7823)" };

            yield return new(
                "00000000000000000000000000000000000000000000000000000000ffffffbb00000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001",
                "00",
                true
            )
            { TestName = "baseLen=uint32.MaxValue-68 (0xffffffbb): huge baseLength wraps exponent offset to header, must return zero (pre-EIP-7823)" };
        }
    }

    [TestCase("80000000", "00000000", TestName = "Base length above int range with no modulus bytes returns zero")]
    [TestCase("00000001", "80000000", TestName = "Exponent length above int range with no modulus bytes returns zero")]
    public void Lengths_above_int_range_leave_no_modulus_bytes(string baseLength, string expLength) =>
        RunTest(baseLength.PadLeft(64, '0') + expLength.PadLeft(64, '0') + "1".PadLeft(64, '0') + "02", "00", true, Prague.Instance);

    [Test]
    public void Fails_when_modulus_length_exceeds_array_limit([Values("7fffffd0", "80000000")] string modulusLength) =>
        RunTest(new string('0', 128) + modulusLength.PadLeft(64, '0') + "01", "", false, Prague.Instance);

    [TestCaseSource(nameof(ReducibleBases))]
    public void TestReducibleBase(string input, string expectedOutput, bool status)
    {
        RunTest(input, expectedOutput, status, Prague.Instance);
        RunTest(input, expectedOutput, status, Osaka.Instance);
    }

    /// <summary>Bases that reduce to 0 or 1 modulo the modulus, which skip the exponentiation ladder.</summary>
    public static IEnumerable<TestCaseData<string, string, bool>> ReducibleBases
    {
        get
        {
            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001070507",
                "00",
                true
            )
            { TestName = "base equal to the modulus reduces to 0" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001080507",
                "01",
                true
            )
            { TestName = "base one above the modulus reduces to 1" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001080007",
                "01",
                true
            )
            { TestName = "a zero exponent is 1 even when the base reduces to 1" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001070007",
                "01",
                true
            )
            { TestName = "0^0 is 1 when the base reduces to 0" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001080501",
                "00",
                true
            )
            { TestName = "a modulus of 1 always yields 0" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000100000000000000000000000000000000000000000000000000000000000000010000000000000000000000000000000000000000000000000000000000000001000001",
                "00",
                true
            )
            { TestName = "0^0 modulo 1 is 0" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000002000000000000000000000000000000000000000000000000000000000000000200000000000000000000000000000000000000000000000000000000000000020fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffe",
                "0000000000000000000000000000000000000000000000000000000000000001",
                true
            )
            { TestName = "zkevm worst case: 2^256-1 modulo 2^256-2 reduces to 1" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000000800000000000000000000000000000000000000000000000000000000000000400000000000000000000000000000000000000000000000000000000000000008ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
                "0000000000000000",
                true
            )
            { TestName = "exp_heavy: base equal to the modulus reduces to 0" };

            yield return new(
                "000000000000000000000000000000000000000000000000000000000000002000000000000000000000000000000000000000000000000000000000000000180000000000000000000000000000000000000000000000000000000000000020ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
                "0000000000000000000000000000000000000000000000000000000000000000",
                true
            )
            { TestName = "exp_heavy: a 32-byte base equal to the modulus reduces to 0" };
        }
    }
}
