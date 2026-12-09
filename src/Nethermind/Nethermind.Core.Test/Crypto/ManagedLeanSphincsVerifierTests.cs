// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Security.Cryptography;
using Ethereum.PostQuantum;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.PQ.Ethereum.LeanSphincs;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

/// <summary>The managed verifier, and the zkEVM guest's one-state path, against leanVM's native one.</summary>
[Parallelizable(ParallelScope.All)]
public class ManagedLeanSphincsVerifierTests
{
    public enum Signer { LeanVm, NethermindPq }

    public enum Tamper
    {
        None, Randomizer, ForsOpening, Counter, Chain, AuthPath, LastByte,
        Message, PublicKeySeed, PublicKeyRoot, Truncated, Extended, Empty
    }

    [Test]
    public void Verify_AgreesWithTheNativeVerifier([Values] Signer signer, [Values] Tamper tamper)
    {
        (byte[] publicKey, byte[] signature) = Sign(signer, TestItem.KeccakA.BytesToArray(), TestItem.KeccakB.BytesToArray());
        byte[] message = TestItem.KeccakB.BytesToArray();
        switch (tamper)
        {
            case Tamper.Randomizer: signature[0] ^= 1; break;
            case Tamper.ForsOpening: signature[LeanSphincs.N + 100] ^= 1; break;
            case Tamper.Counter: signature[LeanSphincs.LayerOffset(0) + 3] ^= 1; break;
            case Tamper.Chain: signature[LeanSphincs.LayerOffset(1) + 4 + 10] ^= 1; break;
            case Tamper.AuthPath: signature[LeanSphincs.LayerOffset(2) + 4 + LeanSphincs.V * LeanSphincs.N] ^= 1; break;
            case Tamper.LastByte: signature[^1] ^= 0x80; break;
            case Tamper.Message: message[0] ^= 1; break;
            case Tamper.PublicKeySeed: publicKey[0] ^= 1; break;
            case Tamper.PublicKeyRoot: publicKey[^1] ^= 1; break;
            case Tamper.Truncated: signature = signature[..^1]; break;
            case Tamper.Extended: signature = [.. signature, 0]; break;
            case Tamper.Empty: signature = []; break;
        }

        AssertVerdict(publicKey, message, signature, tamper == Tamper.None);
    }

    [Test]
    public void Verify_AgreesWithTheNativeVerifier_OnRandomBitFlips([Values] Signer signer)
    {
        byte[] message = TestItem.KeccakD.BytesToArray();
        (byte[] publicKey, byte[] signature) = Sign(signer, TestItem.KeccakC.BytesToArray(), message);
        Random random = new(42);
        for (int i = 0; i < 64; i++)
        {
            byte[] changed = (byte[])signature.Clone();
            changed[random.Next(changed.Length)] ^= (byte)(1 << random.Next(8));
            AssertVerdict(publicKey, message, changed, false);
        }
    }

    [Test]
    public void Signers_ProduceTheSameKeysAndSignatures([Values(0, 1, 2)] int seedIndex)
    {
        byte[] seed = Keccak.Compute([(byte)seedIndex]).BytesToArray();
        byte[] message = Keccak.Compute(seed).BytesToArray();

        (byte[] leanVmKey, byte[] leanVmSignature) = Sign(Signer.LeanVm, seed, message);
        (byte[] pqKey, byte[] pqSignature) = Sign(Signer.NethermindPq, seed, message);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pqKey, Is.EqualTo(leanVmKey));
            Assert.That(pqSignature, Is.EqualTo(leanVmSignature));
        }
    }

    /// <summary>Keys and signatures of leanVM's Rust crate <c>lean_sphincs</c> at 324c10bd, from nethermind-pq's test data.</summary>
    [TestCase("aab45a0b8df5925b8a5e4f8a0b1be2ffbf2f3bf8ff21db39396c511b7df44caa", "75099a0ee91ed1003e5d1cd0f09fb8c9bcfda225748971133570c998b1197b81",
        "26612b7056e9dba33cb5fde499b2af6a46bc1bd0deb104ae0b1b2f49958ccbe1", "3571960fd023b38cd6aa1fc870f097981eeb3b7934ad7123cb51a6aca4092be8")]
    [TestCase("1e72d541a026601d7e0857ef3131fc08f19de42ce6febec1b1eeaedfa9620464", "fe8dcb81ae6dbb827efc8089389a18c5575711e18cc1ee14d5f87230f299b13c",
        "df75899d745c7ea1f20b4b9c7835ca1ac39bf7c18837188349c4d6ecd16c24bb", "7d296ea861b687924a1d992da1be2dac60b48e144f49e82eabf91d227a37ff53")]
    [TestCase("513667bb0e9ae7fe9b20f2fff9ac9d2fbc8c569921b5508a0a8426c855e2e5ad", "d376910d887e1ae5121048b46fd86f94541613994c76685a967343efa7f31b1b",
        "270bfb9df21511789d2603d802de9801f9a7ca7cf39e31af419d3747c34d8d56", "85772cc6fbeb28c61841f219bf5132d77ee6dd4c49b43357e85be028265e7dca")]
    public void Vectors_OfLeanVm_SignAndVerifyAlike(string seed, string message, string publicKey, string signatureSha256)
    {
        byte[] messageBytes = Bytes.FromHexString(message);
        foreach (Signer signer in Enum.GetValues<Signer>())
        {
            (byte[] key, byte[] signature) = Sign(signer, Bytes.FromHexString(seed), messageBytes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(key.ToHexString(), Is.EqualTo(publicKey), signer.ToString());
                Assert.That(SHA256.HashData(signature).ToHexString(), Is.EqualTo(signatureSha256), signer.ToString());
            }

            AssertVerdict(key, messageBytes, signature, true);
        }
    }

    /// <remarks>The default verifier takes the widest permutation the CPU has; the narrower paths must agree with it.</remarks>
    [Test]
    public void Verify_OnEveryPermutationPath_AcceptsAValidSignature()
    {
        byte[] message = TestItem.KeccakF.BytesToArray();
        (byte[] publicKey, byte[] signature) = Sign(Signer.LeanVm, TestItem.KeccakE.BytesToArray(), message);
        byte[] tampered = (byte[])signature.Clone();
        tampered[^1] ^= 1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(LeanSphincsEngine<ScalarPermuter>.Verify(publicKey, message, signature), Is.True);
            Assert.That(LeanSphincsEngine<ScalarPermuter>.Verify(publicKey, message, tampered), Is.False);
            if (Avx2Permuter.IsSupported)
            {
                Assert.That(LeanSphincsEngine<Avx2Permuter>.Verify(publicKey, message, signature), Is.True);
                Assert.That(LeanSphincsEngine<Avx2Permuter>.Verify(publicKey, message, tampered), Is.False);
            }

            if (Avx512Permuter.IsSupported)
            {
                Assert.That(LeanSphincsEngine<Avx512Permuter>.Verify(publicKey, message, signature), Is.True);
                Assert.That(LeanSphincsEngine<Avx512Permuter>.Verify(publicKey, message, tampered), Is.False);
            }

            if (NeonPermuter.IsSupported)
            {
                Assert.That(LeanSphincsEngine<NeonPermuter>.Verify(publicKey, message, signature), Is.True);
                Assert.That(LeanSphincsEngine<NeonPermuter>.Verify(publicKey, message, tampered), Is.False);
            }
        }
    }

    private static (byte[] PublicKey, byte[] Signature) Sign(Signer signer, byte[] seed, byte[] message)
    {
        if (signer == Signer.LeanVm)
        {
            using SphincsSecretKey leanVmKey = SphincsSecretKey.FromSeed(seed);
            return (leanVmKey.GetPublicKey(), leanVmKey.Sign(message));
        }

        using LeanSphincsPrivateKey key = LeanSphincsPrivateKey.FromSeed(seed);
        byte[] signature = new byte[LeanSphincs.SignatureSize];
        key.Sign(message, signature);
        return (key.PublicKey.ToArray(), signature);
    }

    private static void AssertVerdict(byte[] publicKey, byte[] message, byte[] signature, bool expected)
    {
        ValueHash256 key = new(publicKey);
        ValueHash256 text = new(message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ManagedLeanSphincsVerifier.Instance.Verify(in key, in text, signature), Is.EqualTo(expected), "managed");
            Assert.That(LeanSphincsOneStateVerifier<DefaultPermuter>.Verify(publicKey, message, signature), Is.EqualTo(expected), "one state");
            Assert.That(NativeLeanSphincsVerifier.Instance.Verify(in key, in text, signature), Is.EqualTo(expected), "native");
        }
    }
}
