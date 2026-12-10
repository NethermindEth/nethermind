// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Security.Cryptography;
using Ethereum.PostQuantum;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.PQ.Ethereum.LeanSphincs;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

/// <summary>The managed verifier against the vectors of ethereum/lean-sphincs and changed signatures.</summary>
[Parallelizable(ParallelScope.All)]
public class ManagedLeanSphincsVerifierTests
{
    public enum Tamper
    {
        None, Randomizer, ForsOpening, Counter, Chain, AuthPath, LastByte,
        Message, PublicKeySeed, PublicKeyRoot, Truncated, Extended, Empty
    }

    /// <summary>The standard-profile vector of <c>formal/Tests/Spec.lean</c> (seed 80…9f, message a0…c3) and a vector of
    /// <c>evm/sphincs.py</c> (seed 0^32, message 00…23), both at lean-sphincs 164608f: the signer makes them, and the
    /// verifier and leanVM's native one accept them.</summary>
    [TestCase(0x80, 0xa0, "44912ee3d24337b15f6a4a72f5a7660a52498f47d487be44cb276ae40de787f98b48a2d3",
        "c4695ca32e892dea01f77d1535bed0482204c3f65590545935a49e7d98fbca85")]
    [TestCase(-1, 0x00, "bfa620a555fbb192a36d609f2004d659b720b63e4d20df2634c6115701c4ffffa4897b29",
        "a61a5f1fdda4fc69f35813d147cda0ea1932b590c9fdbb6f4351c53e0d4da87b")]
    public void Vectors_OfLeanSphincs_SignAndVerify(int seedStart, int messageStart, string publicKey, string signatureSha256)
    {
        byte[] seed = seedStart < 0 ? new byte[32] : Ramp(32, seedStart);
        byte[] message = Ramp(36, messageStart);
        (byte[] key, byte[] signature) = LeanSphincsTestSigner.Sign(seed, message);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(key.ToHexString(), Is.EqualTo(publicKey));
            Assert.That(SHA256.HashData(signature).ToHexString(), Is.EqualTo(signatureSha256));
            Assert.That(ManagedLeanSphincsVerifier.Instance.Verify(key, message, signature), Is.True);
            Assert.That(LeanPq.SphincsVerify(key, message, signature), Is.True);
        }
    }

    [Test]
    public void Verify_RejectsAChangedInput([Values] Tamper tamper)
    {
        (byte[] publicKey, byte[] message, byte[] signature) = Signed(TestItem.KeccakA.BytesToArray(), TestItem.KeccakB.BytesToArray());
        switch (tamper)
        {
            case Tamper.Randomizer: signature[0] ^= 1; break;
            case Tamper.ForsOpening: signature[LeanSphincsN18Core.N + 100] ^= 1; break;
            case Tamper.Counter: signature[LeanSphincsN18Core.LayerOffset(0) + 3] ^= 1; break;
            case Tamper.Chain: signature[LeanSphincsN18Core.LayerOffset(1) + 4 + 10] ^= 1; break;
            case Tamper.AuthPath: signature[LeanSphincsN18Core.LayerOffset(2) + LeanSphincsN18Core.WotsBytes] ^= 1; break;
            case Tamper.LastByte: signature[^1] ^= 0x80; break;
            case Tamper.Message: message[0] ^= 1; break;
            case Tamper.PublicKeySeed: publicKey[0] ^= 1; break;
            case Tamper.PublicKeyRoot: publicKey[^1] ^= 1; break;
            case Tamper.Truncated: signature = signature[..^1]; break;
            case Tamper.Extended: signature = [.. signature, 0]; break;
            case Tamper.Empty: signature = []; break;
        }

        Assert.That(ManagedLeanSphincsVerifier.Instance.Verify(publicKey, message, signature), Is.EqualTo(tamper == Tamper.None));
    }

    [Test]
    public void Verify_RejectsRandomBitFlips()
    {
        (byte[] publicKey, byte[] message, byte[] signature) = Signed(TestItem.KeccakC.BytesToArray(), TestItem.KeccakD.BytesToArray());
        Random random = new(42);
        for (int i = 0; i < 64; i++)
        {
            byte[] changed = (byte[])signature.Clone();
            changed[random.Next(changed.Length)] ^= (byte)(1 << random.Next(8));
            Assert.That(ManagedLeanSphincsVerifier.Instance.Verify(publicKey, message, changed), Is.False);
        }
    }

    private static byte[] Ramp(int length, int first) => Enumerable.Range(first, length).Select(static i => (byte)i).ToArray();

    private static (byte[] PublicKey, byte[] Message, byte[] Signature) Signed(byte[] seed, byte[] message32)
    {
        byte[] message = [.. message32, 0, 0, 0, 0];
        (byte[] publicKey, byte[] signature) = LeanSphincsTestSigner.Sign(seed, message);
        return (publicKey, message, signature);
    }
}
