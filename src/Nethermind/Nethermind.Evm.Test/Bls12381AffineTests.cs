// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Numerics;
using Nethermind.Evm.Precompiles;
using NUnit.Framework;
using G1 = Nethermind.Crypto.Bls.P1;
using G2 = Nethermind.Crypto.Bls.P2;

namespace Nethermind.Evm.Test;

[Parallelizable(ParallelScope.All)]
public unsafe class Bls12381AffineTests
{
    private static readonly BigInteger P = BigInteger.Parse(
        "01a0111ea397fe69a4b1ba7b6434bacd764774b84f38512bf6730d2a0f6b0f6241eabfffeb153ffffb9feffffffffaaab",
        System.Globalization.NumberStyles.HexNumber);

    private static IEnumerable<BigInteger> EdgeValues()
    {
        BigInteger max = (BigInteger.One << 384) - 1;
        BigInteger[] values = [1, 2, 3, P - 1, P - 2, P + 1, 2 * P - 1, max, max - 1, P >> 1, (P >> 1) + 1];
        foreach (BigInteger value in values)
            yield return value;

        // 2^k and 2^k - 1 give long runs of zero and one bits, the extremes of the divstep batches
        for (int k = 1; k < 384; k++)
        {
            yield return BigInteger.One << k;
            yield return (BigInteger.One << k) - 1;
        }

        Random random = new(381);
        byte[] bytes = new byte[48];
        for (int i = 0; i < 2000; i++)
        {
            random.NextBytes(bytes);
            yield return new BigInteger(bytes, isUnsigned: true);
        }
    }

    [Test]
    public void Inverts_values_below_2_pow_384()
    {
        foreach (BigInteger value in EdgeValues())
        {
            if (value % P == 0)
                continue;

            Bls12381Affine.Fp input = ToFp(value), inverse;
            bool inverted = Bls12381Affine.TryInvertPlain(&input, &inverse, Bls12381Affine.MaxBatches);
            Assert.That((inverted, FromFp(inverse)), Is.EqualTo((true, BigInteger.ModPow(value, P - 2, P))), $"{value:x}");
        }
    }

    [Test]
    public void Gives_up_on_zero_and_past_the_batch_limit()
    {
        Bls12381Affine.Fp zero = default, value = ToFp(P - 2), inverse;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Bls12381Affine.TryInvertPlain(&zero, &inverse, Bls12381Affine.MaxBatches), Is.False);
            Assert.That(Bls12381Affine.TryInvertPlain(&value, &inverse, 1), Is.False);
        }
    }

    [Test]
    public void Encodes_g1_points_as_blst_serializes_them([Values(1, 2, 3, 1000, 123456789)] int multiple)
    {
        G1 point = G1.Generator(stackalloc long[G1.Sz]).Mult(BitConverter.GetBytes((ulong)multiple));

        byte[] fast = DirtyBuffer(Eip2537.LenG1);
        Assert.That(Bls12381Affine.TryEncode(point, fast), Is.True);
        byte[] serialized = point.Serialize();
        using (Assert.EnterMultipleScope())
        {
            AssertPaddingIsZero(fast);
            Assert.That(fast[Eip2537.LenFpPad..Eip2537.LenFp], Is.EqualTo(serialized[..Eip2537.LenFpTrimmed]));
            Assert.That(fast[(Eip2537.LenFp + Eip2537.LenFpPad)..], Is.EqualTo(serialized[Eip2537.LenFpTrimmed..]));
        }
    }

    [Test]
    public void Encodes_g2_points_as_blst_serializes_them([Values(1, 2, 3, 1000, 123456789)] int multiple)
    {
        G2 point = G2.Generator(stackalloc long[G2.Sz]).Mult(BitConverter.GetBytes((ulong)multiple));

        byte[] fast = DirtyBuffer(Eip2537.LenG2);
        Assert.That(Bls12381Affine.TryEncode(point, fast), Is.True);
        // blst writes c1 before c0, where EIP-2537 writes c0 first
        byte[] serialized = point.Serialize();
        const int fp = Eip2537.LenFpTrimmed;
        using (Assert.EnterMultipleScope())
        {
            AssertPaddingIsZero(fast);
            Assert.That(fast[Eip2537.LenFpPad..Eip2537.LenFp], Is.EqualTo(serialized[fp..(2 * fp)]));
            Assert.That(fast[(Eip2537.LenFp + Eip2537.LenFpPad)..(2 * Eip2537.LenFp)], Is.EqualTo(serialized[..fp]));
            Assert.That(fast[(2 * Eip2537.LenFp + Eip2537.LenFpPad)..(3 * Eip2537.LenFp)], Is.EqualTo(serialized[(3 * fp)..]));
            Assert.That(fast[(3 * Eip2537.LenFp + Eip2537.LenFpPad)..], Is.EqualTo(serialized[(2 * fp)..(3 * fp)]));
        }
    }

    [Test]
    public void Rejects_output_shorter_than_the_encoding()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Bls12381Affine.TryEncode(G1.Generator(new long[G1.Sz]), new byte[Eip2537.LenG1 - 1]), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => Bls12381Affine.TryEncode(G2.Generator(new long[G2.Sz]), new byte[Eip2537.LenG2 - 1]), Throws.InstanceOf<ArgumentOutOfRangeException>());
        }
    }

    private static byte[] DirtyBuffer(int length)
    {
        byte[] buffer = new byte[length];
        buffer.AsSpan().Fill(0xFF);
        return buffer;
    }

    private static void AssertPaddingIsZero(byte[] encoded)
    {
        for (int offset = 0; offset < encoded.Length; offset += Eip2537.LenFp)
            Assert.That(encoded[offset..(offset + Eip2537.LenFpPad)], Is.All.Zero, $"padding at {offset}");
    }

    private static Bls12381Affine.Fp ToFp(BigInteger value)
    {
        Bls12381Affine.Fp fp = default;
        for (int i = 0; i < 6; i++)
            fp[i] = (ulong)((value >> (64 * i)) & ulong.MaxValue);
        return fp;
    }

    private static BigInteger FromFp(Bls12381Affine.Fp fp)
    {
        BigInteger value = 0;
        for (int i = 5; i >= 0; i--)
            value = (value << 64) | fp[i];
        return value;
    }
}
