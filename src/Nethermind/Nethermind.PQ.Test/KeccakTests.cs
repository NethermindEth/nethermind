// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.Intrinsics.Arm;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Digests;

namespace Nethermind.PQ.Test;

/// <summary>
/// The Keccak engine against two other implementations: the one of the operating system that .NET calls, and the
/// managed one of BouncyCastle. Every path of the permutation that the machine can run is checked against the plain one.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class KeccakTests
{
    [Test]
    public void KnownAnswers()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Keccak256(""), Is.EqualTo(TestData.FromHex("c5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470")), "Keccak-256 of nothing");
            Assert.That(Keccak256("abc"), Is.EqualTo(TestData.FromHex("4e03657aea45a94fc7d47ba826c8d667c0d1e6e33a64a036ec44f58fa12d6c45")), "Keccak-256 of abc");
        }
    }

    [Test]
    public void Failures()
    {
        byte[] inputs = new byte[8 * 40], outputs = new byte[8 * 32];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Hash(8 * 40 - 1, 40, 8 * 32, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "inputs too short");
            Assert.That(() => Hash(8 * 40, 40, 8 * 32 - 1, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "outputs too short");
            Assert.That(() => Hash(8 * 40, -1, 8 * 32, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "negative input length");
            Assert.That(() => Hash(8 * 40, 40, 8 * 32, -1), Throws.InstanceOf<ArgumentOutOfRangeException>(), "negative output length");
            Assert.That(() => Hash(8 * 40, 1 << 29, 8 * 32, 32), Throws.InstanceOf<ArgumentOutOfRangeException>(), "input length that overflows");
            Assert.That(() => Hash(8 * 40, 40, 8 * 32, 1 << 29), Throws.InstanceOf<ArgumentOutOfRangeException>(), "output length that overflows");
        }

        void Hash(int inputsSize, int inputLength, int outputsSize, int outputLength) =>
            Keccak.HashX8(Keccak.Rate256, Keccak.KeccakSuffix, inputs.AsSpan(0, inputsSize), inputLength, outputs.AsSpan(0, outputsSize), outputLength);
    }

    [Test]
    public void OtherImplementations()
    {
        Random random = new(0x4b45);
        byte[] data = new byte[8 * 700];
        byte[] expected = new byte[300], actual = new byte[8 * 300];
        for (int length = 0; length <= 700; length += length < 300 ? 1 : 37)
        {
            random.NextBytes(data);
            ReadOnlySpan<byte> one = data.AsSpan(0, length);

            Keccak.Keccak256(one, actual);
            KeccakDigest keccak = new(256);
            keccak.BlockUpdate(one);
            keccak.DoFinal(expected.AsSpan(0, 32));
            Assert.That(actual.AsSpan(0, 32).ToArray(), Is.EqualTo(expected.AsSpan(0, 32).ToArray()), $"Keccak-256, {length} bytes");

            if (SHA3_256.IsSupported)
            {
                Keccak.Sha3_256(one, actual);
                Assert.That(actual.AsSpan(0, 32).ToArray(), Is.EqualTo(SHA3_256.HashData(one)), $"SHA3-256, {length} bytes");
            }
            if (Shake256.IsSupported)
            {
                int outputLength = 1 + random.Next(300);
                Keccak.Shake256(one, actual.AsSpan(0, outputLength));
                Assert.That(actual.AsSpan(0, outputLength).ToArray(), Is.EqualTo(Shake256.HashData(one, outputLength)), $"SHAKE256, {length} bytes");
                Keccak.Shake128(one, actual.AsSpan(0, outputLength));
                Assert.That(actual.AsSpan(0, outputLength).ToArray(), Is.EqualTo(Shake128.HashData(one, outputLength)), $"SHAKE128, {length} bytes");

                // The same message in pieces, and the output in pieces.
                KeccakSponge sponge = new(Keccak.Rate256, Keccak.ShakeSuffix);
                int cut = random.Next(length + 1);
                sponge.Absorb(one[..cut]);
                sponge.Absorb(one[cut..]);
                int first = random.Next(outputLength + 1);
                sponge.Squeeze(actual.AsSpan(0, first));
                sponge.Squeeze(actual.AsSpan(first, outputLength - first));
                Assert.That(actual.AsSpan(0, outputLength).ToArray(), Is.EqualTo(Shake256.HashData(one, outputLength)), $"SHAKE256 in pieces, {length} bytes");
            }

            // Eight messages at once against eight messages one by one.
            int size = 1 + random.Next(300);
            foreach ((int rate, byte suffix) in new[] { (Keccak.Rate256, Keccak.KeccakSuffix), (Keccak.Rate256, Keccak.ShakeSuffix), (Keccak.Rate128, Keccak.ShakeSuffix) })
            {
                Keccak.HashX8(rate, suffix, data, length, actual, size);
                for (int k = 0; k < 8; k++)
                {
                    Keccak.Hash(rate, suffix, data.AsSpan(k * length, length), expected.AsSpan(0, size));
                    Assert.That(actual.AsSpan(k * size, size).ToArray(), Is.EqualTo(expected.AsSpan(0, size).ToArray()), $"eight at once, message {k}, {length} bytes");
                }
            }
        }
    }

    /// <summary>
    /// Every rate that the sponge accepts. With a rate below 32 bytes even a short output takes several blocks, so the
    /// first permutation after the message must leave a complete state.
    /// </summary>
    [Test]
    public void Rates([Range(8, 192, 8)] int rate)
    {
        const int length = 45;
        byte[] data = TestData.Bytes("keccak rates", 8 * length);
        foreach (int size in new[] { 0, 1, 8, 9, 16, 17, 24, 25, 31, 32, 33, 200 })
        {
            byte[] expected = new byte[8 * size], cleared = new byte[8 * size], one = new byte[8 * size], eight = new byte[8 * size];
            for (int k = 0; k < 8; k++)
            {
                KeccakSponge sponge = new(rate, Keccak.ShakeSuffix);
                sponge.Absorb(data.AsSpan(k * length, length));
                sponge.Squeeze(expected.AsSpan(k * size, size));
                sponge.Clear();
                sponge.Absorb(data.AsSpan(k * length, length));
                sponge.Squeeze(cleared.AsSpan(k * size, size));
                Keccak.Hash(rate, Keccak.ShakeSuffix, data.AsSpan(k * length, length), one.AsSpan(k * size, size));
            }
            Keccak.HashX8(rate, Keccak.ShakeSuffix, data, length, eight, size);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cleared, Is.EqualTo(expected), $"a cleared sponge, {size} bytes of output");
                Assert.That(one, Is.EqualTo(expected), $"one message, {size} bytes of output");
                Assert.That(eight, Is.EqualTo(expected), $"eight messages, {size} bytes of output");
            }
        }
    }

    /// <summary>Every path of the permutation gives the same eight states.</summary>
    [Test]
    public void PermutationPaths()
    {
        if (!AdvSimd.Arm64.IsSupported) TestContext.Out.WriteLine("Arm64 not supported: the Neon paths are not tested");
        else if (!Sha3.IsSupported) TestContext.Out.WriteLine("Arm64 SHA3 not supported: its paths are not tested");

        Random random = new(0x4b46);
        ulong[] start = new ulong[200], scalar = new ulong[200], other = new ulong[200];
        for (int round = 0; round < 50; round++)
        {
            for (int i = 0; i < start.Length; i++) start[i] = (ulong)random.NextInt64() ^ ((ulong)random.NextInt64() << 1);
            start.CopyTo(scalar, 0);
            KeccakF1600.PermuteX8Scalar(ref scalar[0]);
            ulong[] single = new ulong[25];
            for (int k = 0; k < 8; k++)
            {
                for (int i = 0; i < 25; i++) single[i] = start[8 * i + k];
                KeccakF1600.Permute(ref single[0]);
                for (int i = 0; i < 25; i++) Assert.That(single[i], Is.EqualTo(scalar[8 * i + k]), "one state against eight states one by one");
            }
            if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            {
                start.CopyTo(other, 0);
                KeccakF1600.PermuteX8Avx2(ref other[0]);
                Assert.That(scalar.AsSpan().SequenceEqual(other), Is.True, "AVX2 permutation");
            }
            if (System.Runtime.Intrinsics.X86.Avx512F.IsSupported)
            {
                start.CopyTo(other, 0);
                KeccakF1600.PermuteX8Avx512(ref other[0]);
                Assert.That(scalar.AsSpan().SequenceEqual(other), Is.True, "AVX-512 permutation");
            }
            if (AdvSimd.Arm64.IsSupported)
            {
                start.CopyTo(other, 0);
                KeccakF1600.PermuteX8Neon(ref other[0]);
                Assert.That(scalar.AsSpan().SequenceEqual(other), Is.True, "Neon permutation");
                start.CopyTo(other, 0);
                KeccakF1600.PermuteX8NeonBase(ref other[0]);
                Assert.That(scalar.AsSpan().SequenceEqual(other), Is.True, "Neon permutation without SHA3");
            }
            // The variants that produce only the first four lanes: those lanes agree, the others are untouched.
            foreach (int path in new[] { 0, 1, 2, 3, 4, 5 })
            {
                if (path == 2 && !System.Runtime.Intrinsics.X86.Avx2.IsSupported) continue;
                if (path == 3 && !System.Runtime.Intrinsics.X86.Avx512F.IsSupported) continue;
                if (path >= 4 && !AdvSimd.Arm64.IsSupported) continue;
                start.CopyTo(other, 0);
                switch (path)
                {
                    case 0: KeccakF1600.PermuteX8First4(ref other[0]); break;
                    case 1: KeccakF1600.PermuteX8First4Scalar(ref other[0]); break;
                    case 2: KeccakF1600.PermuteX8First4Avx2(ref other[0]); break;
                    case 3: KeccakF1600.PermuteX8First4Avx512(ref other[0]); break;
                    case 4: KeccakF1600.PermuteX8First4Neon(ref other[0]); break;
                    default: KeccakF1600.PermuteX8First4NeonBase(ref other[0]); break;
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(scalar.AsSpan(0, 32).SequenceEqual(other.AsSpan(0, 32)), Is.True, $"first four lanes, path {path}");
                    Assert.That(start.AsSpan(32).SequenceEqual(other.AsSpan(32)), Is.True, $"other lanes untouched, path {path}");
                }
            }
            for (int i = 0; i < 25; i++) single[i] = start[8 * i];
            KeccakF1600.PermuteFirst4(ref single[0]);
            for (int i = 0; i < 25; i++) Assert.That(single[i], Is.EqualTo(i < 4 ? scalar[8 * i] : start[8 * i]), "first four lanes of one state");
            start.CopyTo(other, 0);
            KeccakF1600.PermuteX8(ref other[0]);
            Assert.That(scalar.AsSpan().SequenceEqual(other), Is.True, "chosen permutation");
        }
    }

    private static byte[] Keccak256(string text)
    {
        byte[] output = new byte[32];
        Keccak.Keccak256(System.Text.Encoding.ASCII.GetBytes(text), output);
        return output;
    }
}
