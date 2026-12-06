// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Evm.Precompiles;
using Nethermind.MclBindings;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using static Nethermind.MclBindings.Mcl;

namespace Nethermind.Evm.Test;

/// <remarks>
/// The precompile forwarders (<see cref="BN254AddPrecompile"/>, <see cref="BN254MulPrecompile"/>) always
/// normalise call data to the exact length before invoking <see cref="BN254"/>, so these length guards are
/// unreachable through the public surface. They are exercised directly here because a violated length would
/// otherwise read or write past the backing buffer through the raw pointers inside <c>BN254</c>.
/// </remarks>
public class BN254Tests
{
    // 128-byte input / 64-byte output vector from BN254AddPrecompileTests.
    private const string ValidAddInput =
        "089142debb13c461f61523586a60732d8b69c5b38a3380a74da7b2961d867dbf2d5fc7bbc013c16d7945f190b232eacc25da675c0eb093fe6b9f1b4b4e107b3625f8c89ea3437f44f8fc8b6bfbb6312074dc6f983809a5e809ff4e1d076dd5850b38c7ced6e4daef9c4347f370d6d8b58f4b1d8dc61a3c59d651a0644a2a27cf";

    // 96-byte input / 64-byte output vector from BN254MulPrecompileTests.
    private const string ValidMulInput =
        "089142debb13c461f61523586a60732d8b69c5b38a3380a74da7b2961d867dbf2d5fc7bbc013c16d7945f190b232eacc25da675c0eb093fe6b9f1b4b4e107b36ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";

    [Test]
    public void Add_rejects_wrong_input_length([Values(0, 64, 96, 127, 129, 192)] int inputLength) =>
        Assert.That(BN254.Add(new byte[64], new byte[inputLength]), Is.Not.Null);

    [Test]
    public void Add_rejects_short_output([Values(0, 63)] int outputLength) =>
        Assert.That(BN254.Add(new byte[outputLength], new byte[128]), Is.Not.Null);

    [Test]
    public void Add_accepts_exact_or_oversized_output([Values(64, 128)] int outputLength) =>
        Assert.That(BN254.Add(new byte[outputLength], Bytes.FromHexString(ValidAddInput)), Is.Null);

    [Test]
    public void Mul_rejects_wrong_input_length([Values(0, 64, 95, 97, 128)] int inputLength) =>
        Assert.That(BN254.Mul(new byte[64], new byte[inputLength]), Is.Not.Null);

    [Test]
    public void Mul_rejects_short_output([Values(0, 63)] int outputLength) =>
        Assert.That(BN254.Mul(new byte[outputLength], new byte[96]), Is.Not.Null);

    [Test]
    public void Mul_accepts_exact_or_oversized_output([Values(64, 128)] int outputLength) =>
        Assert.That(BN254.Mul(new byte[outputLength], Bytes.FromHexString(ValidMulInput)), Is.Null);

    // Pairs drawn from valid points, the point at infinity, the other point's negation and the point itself, encodings
    // that are not canonical, not on the curve or have one zero coordinate, and random bytes, at random lengths through the
    // precompile, which pads or truncates to 128 bytes: the output or the error matches adding through MCL directly.
    [Test]
    public void Add_matches_mcl_on_random_points([Range(0, 3)] int seed)
    {
        RuntimeHelpers.RunClassConstructor(typeof(BN254).TypeHandle);
        Random random = new(seed);

        for (int i = 0; i < 1000; i++)
        {
            byte[] first = RandomG1Encoding(random);
            byte[] second = random.Next(6) switch
            {
                0 => first,
                1 => Negate(first),
                _ => RandomG1Encoding(random),
            };
            int length = random.Next(5) == 0 ? random.Next(0, 200) : 128;
            byte[] callData = new byte[length];
            random.NextBytes(callData);
            byte[] points = [.. first, .. second];
            points.AsSpan(0, Math.Min(length, 128)).CopyTo(callData);
            byte[] padded = new byte[128];
            callData.AsSpan(0, Math.Min(length, 128)).CopyTo(padded);

            string? expectedError = ReferenceAdd(padded, out byte[] expected);
            Result<byte[]> actual = BN254AddPrecompile.Instance.Run(callData, Prague.Instance);

            string input = Convert.ToHexString(callData);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual.Error, Is.EqualTo(expectedError), input);
                if (expectedError is null)
                    Assert.That(actual.Data, Is.EqualTo(expected), input);
            }
        }
    }

    private static readonly BigInteger FieldModulus =
        BigInteger.Parse("21888242871839275222246405745257275088696311157297823662689037894645226208583");

    private static unsafe byte[] RandomG1Encoding(Random random)
    {
        int kind = random.Next(8);
        if (kind == 0) return new byte[64];
        if (kind == 1)
        {
            byte[] bytes = new byte[64];
            random.NextBytes(bytes);
            return bytes;
        }

        long seed = random.NextInt64();
        mclBnG1 point = default;
        mclBnG1_hashAndMapTo(ref point, &seed, sizeof(long));
        mclBnG1_normalize(ref point, point);
        BigInteger x = ToInteger(point.x);
        BigInteger y = ToInteger(point.y);
        switch (kind)
        {
            // x or y plus a multiple of the modulus that still fits 256 bits
            case 2:
                if (random.Next(2) == 0) x += FieldModulus * random.Next(1, 5);
                else y += FieldModulus * random.Next(1, 5);
                break;
            // off the curve
            case 3:
                y = (y + 1) % FieldModulus;
                break;
            // one coordinate zero or the modulus
            case 4:
                if (random.Next(2) == 0) x = random.Next(2) == 0 ? BigInteger.Zero : FieldModulus;
                else y = random.Next(2) == 0 ? BigInteger.Zero : FieldModulus;
                break;
        }

        return [.. ToBigEndian(x), .. ToBigEndian(y)];
    }

    private static byte[] Negate(byte[] encoding)
    {
        BigInteger y = new(encoding.AsSpan(32), isUnsigned: true, isBigEndian: true);
        return [.. encoding.AsSpan(0, 32), .. ToBigEndian((FieldModulus - y % FieldModulus) % FieldModulus)];
    }

    private static unsafe BigInteger ToInteger(in mclBnFp value)
    {
        byte[] littleEndian = new byte[32];
        fixed (byte* ptr = littleEndian)
            Assert.That(mclBnFp_getLittleEndian(ptr, 32, value), Is.Not.Zero);
        return new BigInteger(littleEndian, isUnsigned: true);
    }

    private static byte[] ToBigEndian(BigInteger value)
    {
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        byte[] word = new byte[32];
        bytes.CopyTo(word, 32 - bytes.Length);
        return word;
    }

    /// <summary>Adds two encoded points the way the precompile did before it took any shortcut: both through MCL.</summary>
    private static unsafe string? ReferenceAdd(byte[] input, out byte[] output)
    {
        output = new byte[64];
        string? error = ReferenceG1(input.AsSpan(0, 64), out mclBnG1 a);
        if (error is not null) return error;
        error = ReferenceG1(input.AsSpan(64, 64), out mclBnG1 b);
        if (error is not null) return error;

        mclBnG1_add(ref a, a, b);
        mclBnG1_normalize(ref a, a);
        fixed (byte* ptr = output)
            Assert.That(mclBnFp_getLittleEndian(ptr, 32, a.x) * mclBnFp_getLittleEndian(ptr + 32, 32, a.y), Is.Not.Zero);

        output.AsSpan(0, 32).Reverse();
        output.AsSpan(32, 32).Reverse();
        return null;
    }

    private static unsafe string? ReferenceG1(ReadOnlySpan<byte> encoding, out mclBnG1 point)
    {
        point = default;
        if (!encoding.ContainsAnyExcept((byte)0)) return null;

        byte[] x = encoding[..32].ToArray();
        byte[] y = encoding[32..].ToArray();
        Array.Reverse(x);
        Array.Reverse(y);
        fixed (byte* px = x)
        fixed (byte* py = y)
        {
            if (mclBnFp_deserialize(ref point.x, px, 32) == 0 || mclBnFp_deserialize(ref point.y, py, 32) == 0)
                return Errors.InvalidFieldElementEncoding;
        }

        mclBnFp_setInt32(ref point.z, 1);
        return mclBnG1_isValid(point) == 1 ? null : Errors.Bn254NotOnCurve;
    }

    [Test]
    public unsafe void IsInG2_agrees_with_the_generic_order_check(
        [Range(0, 15)] int seed,
        [Values(BN254PairingCheckPrecompileTests.G2NotInSubgroup, BN254PairingCheckPrecompileTests.G2OfOrder10069)] string offset)
    {
        RuntimeHelpers.RunClassConstructor(typeof(BN254).TypeHandle);

        // hashAndMapTo clears the cofactor and leaves the point in Jacobian coordinates
        mclBnG2 point = default;
        mclBnG2_hashAndMapTo(ref point, (byte*)&seed, sizeof(int));
        mclBnG2 shifted = default;
        mclBnG2_add(ref shifted, point, ParseG2(offset));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mclBnG2_isValidOrder(point), Is.EqualTo(1));
            Assert.That(BN254.IsInG2(point), Is.True);
            Assert.That(mclBnG2_isValidOrder(shifted), Is.Zero);
            Assert.That(BN254.IsInG2(shifted), Is.False);
        }
    }

    [Test]
    public void IsInG2_kernel_meets_the_twist_only_in_G2()
    {
        BigInteger x = BN254.Seed;
        BigInteger p = 36 * BigInteger.Pow(x, 4) + 36 * BigInteger.Pow(x, 3) + 24 * x * x + 6 * x + 1;
        BigInteger r = 36 * BigInteger.Pow(x, 4) + 36 * BigInteger.Pow(x, 3) + 18 * x * x + 6 * x + 1;
        BigInteger t = 6 * x * x + 1;

        // (x + 1) + xψ + xψ² - 2xψ³ reduced to a + bψ with ψ² = tψ - p, so ψ³ = (t² - p)ψ - tp
        BigInteger a = x + 1 - x * p + 2 * x * t * p;
        BigInteger b = x + x * t - 2 * x * (t * t - p);
        BigInteger degree = a * a + a * b * t + b * b * p;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(p, Is.EqualTo(BigInteger.Parse("21888242871839275222246405745257275088696311157297823662689037894645226208583")));
            Assert.That(r, Is.EqualTo(BigInteger.Parse("21888242871839275222246405745257275088548364400416034343698204186575808495617")));
            Assert.That(degree % r, Is.EqualTo(BigInteger.Zero));
            Assert.That(BigInteger.GreatestCommonDivisor(degree, 2 * p - r), Is.EqualTo(BigInteger.One));
        }
    }

    /// <summary>Parses the EIP-197 encoding x.im, x.re, y.im, y.re (each 32 bytes, big-endian) into an affine point.</summary>
    private static unsafe mclBnG2 ParseG2(string hex)
    {
        const int fieldHexLength = 64;

        mclBnG2 point = default;
        SetFp(ref point.x.d1, hex.AsSpan(0, fieldHexLength));
        SetFp(ref point.x.d0, hex.AsSpan(fieldHexLength, fieldHexLength));
        SetFp(ref point.y.d1, hex.AsSpan(2 * fieldHexLength, fieldHexLength));
        SetFp(ref point.y.d0, hex.AsSpan(3 * fieldHexLength, fieldHexLength));
        mclBnFp_setInt32(ref point.z.d0, 1);
        return point;

        static void SetFp(ref mclBnFp fp, ReadOnlySpan<char> value)
        {
            byte[] ascii = Encoding.ASCII.GetBytes(value.ToArray());
            fixed (byte* ptr = ascii)
                Assert.That(mclBnFp_setStr(ref fp, ptr, (nuint)ascii.Length, 16), Is.Zero);
        }
    }
}
