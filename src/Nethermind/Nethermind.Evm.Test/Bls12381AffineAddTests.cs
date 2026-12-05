// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Nethermind.Core;
using Nethermind.Evm.Precompiles;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using G1 = Nethermind.Crypto.Bls.P1;
using G2 = Nethermind.Crypto.Bls.P2;

namespace Nethermind.Evm.Test;

[Parallelizable(ParallelScope.All)]
public class Bls12381AffineAddTests
{
    private static readonly BigInteger Modulus = BigInteger.Parse(
        "01a0111ea397fe69a4b1ba7b6434bacd764774b84f38512bf6730d2a0f6b0f6241eabfffeb153ffffb9feffffffffaaab", NumberStyles.HexNumber);

    [Test]
    public void Inverse_matches_exponentiation([Values] bool fallback)
    {
        Random random = new(1);
        List<BigInteger> values = [1, 2, 3, Modulus - 1, Modulus - 2, Modulus >> 1, BigInteger.One << 380];
        for (int i = 0; i < 200; i++)
            values.Add(RandomFieldElement(random));

        byte[] raw = new byte[Eip2537.LenFp];
        foreach (BigInteger value in values)
        {
            Bls12381Fp.Read(EncodeFp(value), out Bls12381Fp a);
            // A batch limit of 0 makes the divsteps give up at once and takes the exponentiation fallback
            Bls12381Fp.Inverse(a, fallback ? 0 : Bls12381Fp.MaxBatches, out Bls12381Fp inverse);
            Bls12381Fp.Write(inverse, raw);

            Assert.That(DecodeFp(raw), Is.EqualTo(BigInteger.ModPow(value, Modulus - 2, Modulus)), value.ToString("x"));
        }
    }

    [Test]
    public void Sum_matches_projective_addition([Values] bool g2)
    {
        Random random = new(g2 ? 2 : 1);
        for (int i = 0; i < 64; i++)
        {
            byte[] p = RandomPoint(random, g2);
            byte[] q = RandomPoint(random, g2);
            byte[] negatedP = Negate(p);
            byte[] infinity = new byte[p.Length];

            (byte[], byte[])[] pairs = [(p, q), (q, p), (p, p), (p, negatedP), (negatedP, p), (p, infinity), (infinity, p), (infinity, infinity)];
            foreach ((byte[] a, byte[] b) in pairs)
            {
                Result<byte[]> result = Run(g2, [.. a, .. b]);

                byte[] expected = g2 ? ProjectiveSumG2(a, b) : ProjectiveSumG1(a, b);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.IsSuccess, Is.True, result.Error);
                    Assert.That(result.Data, Is.EqualTo(expected));
                }
            }
        }
    }

    [Test]
    public void Sum_of_point_and_negation_is_infinity([Values] bool g2)
    {
        byte[] p = RandomPoint(new Random(3), g2);

        Result<byte[]> result = Run(g2, [.. p, .. Negate(p)]);

        Assert.That(result.Data, Is.EqualTo(new byte[p.Length]));
    }

    [Test]
    public void Rejects_invalid_point([Values] bool g2, [Values] bool second, [Values] bool offCurve)
    {
        Random random = new(4);
        byte[] p = RandomPoint(random, g2);
        byte[] q = RandomPoint(random, g2);
        byte[] invalid = second ? q : p;
        if (offCurve)
            invalid[Eip2537.LenFp - 1] ^= 1;
        else
            EncodeFp(Modulus).CopyTo(invalid, 0);

        Result<byte[]> result = Run(g2, [.. p, .. q]);

        Assert.That(result.Error, Is.EqualTo(offCurve ? Errors.NotOnCurve : Errors.InvalidFieldElementEncoding));
    }

    private static Result<byte[]> Run(bool g2, byte[] input) => g2
        ? Bls12381G2AddPrecompile.Instance.Run(input, Prague.Instance)
        : Bls12381G1AddPrecompile.Instance.Run(input, Prague.Instance);

    /// <summary>
    /// Returns a multiple of the generator, or for G1 every other time a point outside the subgroup, which EIP-2537
    /// addition accepts.
    /// </summary>
    private static byte[] RandomPoint(Random random, bool g2)
    {
        BigInteger scalar = RandomFieldElement(random);
        if (g2)
            return G2.Generator().Mult(scalar).EncodeRaw();

        if (random.Next(2) == 0)
            return G1.Generator().Mult(scalar).EncodeRaw();

        // p ≡ 3 (mod 4), so a square root of a square r is r^((p + 1) / 4)
        while (true)
        {
            BigInteger x = RandomFieldElement(random);
            BigInteger right = (BigInteger.ModPow(x, 3, Modulus) + 4) % Modulus;
            BigInteger y = BigInteger.ModPow(right, (Modulus + 1) / 4, Modulus);
            if (y * y % Modulus == right)
                return [.. EncodeFp(x), .. EncodeFp(y)];
        }
    }

    private static byte[] Negate(byte[] point)
    {
        byte[] negated = (byte[])point.Clone();
        for (int offset = point.Length / 2; offset < point.Length; offset += Eip2537.LenFp)
        {
            BigInteger value = DecodeFp(point.AsSpan(offset, Eip2537.LenFp));
            EncodeFp(value.IsZero ? value : Modulus - value).CopyTo(negated, offset);
        }

        return negated;
    }

    private static byte[] ProjectiveSumG1(byte[] a, byte[] b)
    {
        G1 x = new();
        G1 y = new();
        Assert.That((bool)(x.TryDecodeRaw(a) && y.TryDecodeRaw(b)), Is.True);
        return x.IsInf() ? b : y.IsInf() ? a : x.Add(y).EncodeRaw();
    }

    private static byte[] ProjectiveSumG2(byte[] a, byte[] b)
    {
        G2 x = new();
        G2 y = new();
        Assert.That((bool)(x.TryDecodeRaw(a) && y.TryDecodeRaw(b)), Is.True);
        return x.IsInf() ? b : y.IsInf() ? a : x.Add(y).EncodeRaw();
    }

    private static BigInteger RandomFieldElement(Random random)
    {
        byte[] bytes = new byte[Eip2537.LenFpTrimmed];
        random.NextBytes(bytes);
        return new BigInteger(bytes, isUnsigned: true) % Modulus;
    }

    private static byte[] EncodeFp(BigInteger value)
    {
        byte[] raw = new byte[Eip2537.LenFp];
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        bytes.CopyTo(raw, Eip2537.LenFp - bytes.Length);
        return raw;
    }

    private static BigInteger DecodeFp(ReadOnlySpan<byte> raw) => new(raw, isUnsigned: true, isBigEndian: true);
}
