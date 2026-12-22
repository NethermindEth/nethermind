// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.PQ.Ethereum.LeanSig;
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.PQ.Ethereum.LeanVm;
using Nethermind.PQ.Ethereum.LeanXmss;
using Nethermind.PQ.Lms;
using Nethermind.PQ.Primitives;
using Nethermind.PQ.SlhDsa;
using Nethermind.PQ.Xmss;
using NUnit.Framework;
using Slh = Nethermind.PQ.SlhDsa.SlhDsa;

namespace Nethermind.PQ.Test;

/// <summary>The examples of the two READMEs, so that they keep compiling and keep being true.</summary>
[Parallelizable(ParallelScope.All)]
public class ReadmeTests
{
    private static readonly byte[] Message = TestData.Bytes("readme message", 32);

    [Test]
    public void LeanXmssExample()
    {
        byte[] message = Message;
        using LeanXmssPrivateKey key = LeanXmssPrivateKey.GeneratePruned(b: 10, maxDegreeOfParallelism: 0);
        byte[] xmssMessage = new byte[LeanXmss.MessageSize];
        message.CopyTo(xmssMessage, 0);
        byte[] signature = new byte[LeanXmss.SignatureSize];
        key.Sign(index: 7, xmssMessage, signature);
        bool valid = LeanXmss.Verify(key.PublicKey, xmssMessage, signature);
        Assert.That(valid, Is.True, "leanXMSS example");

        // Many signatures of one message (an attestation): eight are verified together.
        byte[] publicKeys = new byte[3 * LeanXmss.PublicKeySize], signatures = new byte[3 * LeanXmss.SignatureSize];
        for (int i = 0; i < 3; i++)
        {
            key.PublicKey.CopyTo(publicKeys.AsSpan(i * LeanXmss.PublicKeySize));
            signature.CopyTo(signatures.AsSpan(i * LeanXmss.SignatureSize));
        }
        signatures[LeanXmss.SignatureSize + 100] ^= 1;
        bool[] results = new bool[3];
        LeanXmss.VerifyBatch(publicKeys, xmssMessage, signatures, results);
        Assert.That(results[0] && !results[1] && results[2], Is.True, "leanXMSS batch example");
    }

    [Test]
    public void LeanSphincsExample()
    {
        // leanSPHINCS of ethereum/lean-sphincs: 40-byte messages; the profile is part of the key.
        using LeanSphincsN20PrivateKey key20 = LeanSphincsN20PrivateKey.Generate(LeanSphincsN20Profile.Standard, maxDegreeOfParallelism: 0);
        byte[] message20 = new byte[LeanSphincsN20.MessageSize];
        byte[] signature20 = new byte[LeanSphincsN20.SignatureSize];    // 6,772 bytes
        key20.Sign(message20, signature20);
        bool valid20 = LeanSphincsN20.Verify(key20.PublicKey, message20, signature20);
        Assert.That(valid20, Is.True, "leanSPHINCS n20 example");
    }

    [Test]
    public void SlhDsaExample()
    {
        byte[] message = Message;
        // SLH-DSA of FIPS 205: any of the twelve sets, any message length, an optional context.
        SlhDsaParameters set = SlhDsaParameters.Sha2_128f;
        using SlhDsaPrivateKey key = SlhDsaPrivateKey.Generate(set);
        byte[] signature = new byte[set.SignatureSize];
        key.Sign(message, context: [], signature);
        bool valid = Slh.Verify(set, key.PublicKey, message, context: [], signature);
        Assert.That(valid, Is.True, "SLH-DSA example");
    }

    [Test]
    public void StatefulExamples()
    {
        byte[] message = Message;
        // LMS of RFC 8554 and XMSS of RFC 8391: stateful; the key counts its signatures itself.
        using LmsPrivateKey lms = LmsPrivateKey.Generate(LmsParameters.Sha256M32H5, LmotsParameters.Sha256N32W4);
        byte[] signature = new byte[lms.SignatureLength];
        lms.Sign(message, signature);
        Assert.That(LmsVerifier.Verify(lms.PublicKey, message, signature), Is.True, "LMS example");
        byte[] state = lms.ExportState();                               // store this before the signature leaves
        Assert.That(state.Length > 0, Is.True, "LMS state");

        using XmssPrivateKey xmss = XmssPrivateKey.Generate(XmssParameters.Sha2_10_256, maxDegreeOfParallelism: 0);
        signature = new byte[xmss.SignatureLength];
        xmss.Sign(message, signature);
        Assert.That(XmssVerifier.Verify(xmss.PublicKey, message, signature), Is.True, "XMSS example");
    }

    [Test]
    public void BuildingBlocks()
    {
        byte[] message = Message;
        // The building blocks as schemes of their own: here WOTS+ with chains of 16 positions.
        PrimitivesContext context = PrimitivesContext.Default;
        byte[] seed = new byte[PrimitivesContext.SeedLength], publicKey = new byte[context.N];
        byte[] signature = new byte[WotsPlus.SignatureLength(context, w: 16)];
        WotsPlus.GenerateKey(context, 16, seed, publicKey);
        WotsPlus.Sign(context, 16, seed, message, signature);
        Assert.That(WotsPlus.Verify(context, 16, publicKey, message, signature), Is.True, "WOTS+ example");
    }

    [Test]
    public void LeanVmExample()
    {
        byte[] message = Message;
        byte[] proof = File.ReadAllBytes(TestData.DataFile("LeanVmRoot.proof"));
        (byte[] leanXmssClaims, byte[] leanSphincsClaims) = LeanVmTests.ReadClaims(File.ReadAllBytes(TestData.DataFile("LeanVmRoot.claims")));

        // A leanVM aggregate: one proof for many claims, each a 40-byte public key then the 40-byte message it signed.
        LeanVmAggregate.Prepare();                                      // optional: loads the aggregation program now
        bool valid = LeanVmAggregate.Verify(proof, leanXmssClaims, leanSphincsClaims);
        Assert.That(valid, Is.True, "leanVM example");
    }

    [Test]
    public void LeanSigExample()
    {
        byte[] message = Message;
        // leanSig: the signature of the lean consensus specification, on Poseidon1 over KoalaBear.
        LeanSigParameters parameters = LeanSigParameters.Prod;
        (LeanSigPublicKey publicKey, LeanSigSecretKey secretKey) =
            LeanSig.GenerateKey(parameters, activationEpoch: 0, activeEpochs: 1 << 17, maxDegreeOfParallelism: 0);
        using (secretKey)
        {
            LeanSigSignature signature = LeanSig.Sign(secretKey, epoch: 5, message);
            bool valid = LeanSig.Verify(publicKey, epoch: 5, message, signature);
            byte[] wire = signature.ToBytes();                          // 2,536 bytes
            using (Assert.EnterMultipleScope())
            {
                Assert.That(valid && wire.Length == 2536, Is.True, "leanSig example");
                Assert.That(LeanSig.Verify(parameters, publicKey.ToBytes(), 5, message, wire), Is.True, "leanSig example from bytes");
            }
        }
    }
}
