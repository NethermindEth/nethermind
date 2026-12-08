// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Security.Cryptography;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>The EIP-8141 <c>validate_signature</c> matrix: every protocol-validated signature must
/// verify before any frame executes; ARBITRARY entries are left to frame code.</summary>
[TestFixture]
public class FrameTxSignatureValidatorTests
{
    private readonly IEthereumEcdsa _ethereumEcdsa = new EthereumEcdsa(TestBlockchainIds.ChainId);
    private readonly Ecdsa _ecdsa = new();
    private readonly IReleaseSpec _spec = Substitute.For<IReleaseSpec>();

    [Test]
    public void Validate_NoSignatures_ReturnsTrue()
    {
        Transaction tx = CreateFrameTx();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void Validate_Secp256k1SignsCanonicalHashWithExplicitSigner_ReturnsTrue()
    {
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void Validate_Secp256k1BlobCarryingTx_ReturnsTrueAndResolvesSigner()
    {
        Transaction tx = CreateFrameTx();
        tx.BlobVersionedHashes = [BlobVersionedHash(0x01), BlobVersionedHash(0x02)];
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void Validate_BlobFieldTamperedAfterSigning_ReturnsFalse()
    {
        // Mutating a blob field after signing must invalidate the signature, proving the preimage covers it.
        Transaction tx = CreateFrameTx();
        tx.BlobVersionedHashes = [BlobVersionedHash(0x01)];
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address)];

        tx.BlobVersionedHashes = [BlobVersionedHash(0x02)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSecp256k1Signer));
        }
    }

    [Test]
    public void Validate_Secp256k1WithAbsentSigner_ResolvesToTxSender()
    {
        // "If absent, tx.sender is used" — the sender key must have produced the signature.
        Transaction tx = CreateFrameTx(sender: TestItem.PrivateKeyA.Address);
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyA, signer: null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void Validate_Secp256k1SignedByDifferentKey_ReturnsFalse()
    {
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyC.Address)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSecp256k1Signer));
        }
    }

    [Test]
    public void Validate_Secp256k1WrongLength_ReturnsFalse()
    {
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.AddressB, default, new byte[64])];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSignatureLength));
        }
    }

    [Test]
    public void Validate_Secp256k1WithLegacy27RecoveryId_RejectedAsNonCanonical()
    {
        // EIP-8141 pins v as a 0/1 recovery id, so the legacy 27/28 form is rejected.
        Transaction tx = CreateFrameTx();
        TxFrameSignature canonical = Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address);
        byte[] legacyIdBytes = canonical.Signature.ToArray();
        legacyIdBytes[0] += 27;
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.PrivateKeyB.Address, default, legacyIdBytes)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.NonCanonicalSignature));
        }
    }

    [Test]
    public void Validate_Secp256k1WithHighS_RejectedAsNonCanonical()
    {
        // The flipped (v ^ 1, r, N - s) form recovers the same address but is non-canonical.
        Transaction tx = CreateFrameTx();
        TxFrameSignature canonical = Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address);
        byte[] highSBytes = canonical.Signature.ToArray();
        highSBytes[0] ^= 1;
        UInt256 s = new(highSBytes.AsSpan(33, 32), isBigEndian: true);
        UInt256 highS = SecP256k1Curve.N - s;
        highS.ToBigEndian(highSBytes.AsSpan(33, 32));
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.PrivateKeyB.Address, default, highSBytes)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.NonCanonicalSignature));
        }
    }

    [Test]
    public void Validate_Secp256k1SignsExplicitDigest_ReturnsTrue()
    {
        Transaction tx = CreateFrameTx();
        ValueHash256 digest = Keccak.Compute("external message");
        Signature signature = _ecdsa.Sign(TestItem.PrivateKeyB, in digest);
        tx.FrameSignatures =
        [
            new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.PrivateKeyB.Address, digest.ToByteArray(), ToVrs(signature)),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void Validate_Secp256k1DigestSignatureCheckedAgainstDifferentDigest_ReturnsFalse()
    {
        Transaction tx = CreateFrameTx();
        ValueHash256 signedDigest = Keccak.Compute("signed message");
        ValueHash256 claimedDigest = Keccak.Compute("different message");
        Signature signature = _ecdsa.Sign(TestItem.PrivateKeyB, in signedDigest);
        tx.FrameSignatures =
        [
            new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.PrivateKeyB.Address, claimedDigest.ToByteArray(), ToVrs(signature)),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSecp256k1Signer));
        }
    }

    [Test]
    public void Validate_NonEmptyMsgShorterThanDigest_RejectedInsteadOfOverReading()
    {
        // eth_call reaches the validator unvalidated, and ValueHash256(span) reads 32 bytes unchecked,
        // so a short non-empty Msg would over-read.
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures =
        [
            new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.AddressB, new byte[5], new byte[TxFrameSignature.Secp256k1SignatureLength]),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidMsgLength));
        }
    }

    [Test]
    public void Validate_ArbitraryEntry_PassesPreFlight()
    {
        // ARBITRARY witnesses are verified by frame code, not by the protocol pre-flight.
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeArbitrary, null, default, new byte[] { 0xde, 0xad })];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void Validate_SignerMismatchAndFailedVerification_ReportedDistinctly()
    {
        // A signer that does not match and a signature that does not verify are different rejections,
        // and the EIP-8141 fixtures name them differently, so neither may borrow the other's message.
        Transaction mismatched = CreateFrameTx();
        mismatched.FrameSignatures = [Secp256k1Entry(mismatched, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyC.Address)];

        // Both arms are SECP256K1 so the pair guards the scheme the split changed. r = 5 clears the
        // canonicality gate but is not a curve x-coordinate, so recovery is impossible and there is no
        // recovered address to compare a signer against.
        Transaction unverifiable = CreateFrameTx();
        byte[] raw = new byte[TxFrameSignature.Secp256k1SignatureLength];
        raw[32] = 5; // r = 5
        raw[64] = 1; // s = 1
        unverifiable.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.AddressB, default, raw)];

#pragma warning disable NUnit2045 // Later checks and actions require these output variables in the enclosing scope.
        Assert.That(Validate(mismatched, out string? mismatchError), Is.False);
#pragma warning restore NUnit2045
        Assert.That(Validate(unverifiable, out string? verifyError), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatchError, Is.EqualTo(FrameTxSignatureValidator.InvalidSecp256k1Signer));
            Assert.That(verifyError, Is.EqualTo(FrameTxSignatureValidator.InvalidSignature));
        }
    }

    [Test]
    public void Validate_P256SignerMismatchesPublicKey_ReturnsFalse([Values] bool unsetSender, [Values] bool preemptible)
    {
        // The signer must be keccak256(qx || qy)[12:], and an unset SenderAddress with no entry signer
        // must still report InvalidP256Signer rather than dereferencing null; r/s are low-s so the signer check is reached.
        Transaction tx = CreateFrameTx();
        if (unsetSender) tx.SenderAddress = null;
        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        raw[31] = 1; // r = 1
        raw[63] = 1; // s = 1
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, unsetSender ? null : TestItem.AddressB, default, raw)];

        bool preempted = false;
        bool valid = preemptible
            ? FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec, static () => false, out preempted, out string? error)
            : Validate(tx, out error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(preempted, Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidP256Signer));
        }
    }

    [Test]
    public void Validate_P256MatchingSignerBadSignature_RejectedAsInvalid()
    {
        Transaction tx = CreateFrameTx();
        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        raw[31] = 1; // r = 1 (canonical low-s range)
        raw[63] = 1; // s = 1
        raw.AsSpan(64).Fill(0x42); // qx || qy — a matching signer over non-verifying signature bytes
        Address derivedSigner = new(Keccak.Compute(raw.AsSpan(64)).Bytes[12..]);
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, derivedSigner, default, raw)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSignature));
        }
    }

    [Test]
    public void Validate_P256ValidSignature_ReturnsTrue()
    {
        Transaction tx = CreateFrameTx();
        SignP256(tx);

        Assert.That(Validate(tx, out string? error), Is.True, error);
    }

    [Test]
    public void Validate_P256WithHighS_RejectedAsNonCanonical()
    {
        // P256VERIFY accepts both s and N - s, so the low-s gate must reject the high-s encoding.
        Transaction tx = CreateFrameTx();
        byte[] raw = SignP256(tx);

        // Flip the (now low) s to its high-s counterpart N - s, leaving the rest of the entry alone.
        UInt256 lowS = new(raw.AsSpan(32, 32), isBigEndian: true);
        (SecP256r1Curve.N - lowS).ToBigEndian(raw.AsSpan(32, 32));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.NonCanonicalP256Signature));
        }
    }

    /// <summary>Signs <paramref name="tx"/> with a fresh P-256 key and installs the low-s entry it produces,
    /// returning the entry's signature bytes so a caller can corrupt them in place.</summary>
    private static byte[] SignP256(Transaction tx)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters pub = key.ExportParameters(includePrivateParameters: false);
        byte[] qx = Pad32(pub.Q.X!);
        byte[] qy = Pad32(pub.Q.Y!);
        Address signer = new(Keccak.Compute([.. qx, .. qy]).Bytes[12..]);

        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, signer, default, new byte[TxFrameSignature.P256SignatureLength])];
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(tx);

        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        key.SignHash(sigHash.Bytes).CopyTo(raw.AsSpan(0)); // IEEE P1363: r || s
        qx.CopyTo(raw.AsSpan(64));
        qy.CopyTo(raw.AsSpan(96));
        // .NET does not guarantee low-s; the spec requires it, so normalize before validating.
        NormalizeP256LowS(raw);
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, signer, default, raw)];
        return raw;
    }

    private static void NormalizeP256LowS(byte[] raw)
    {
        UInt256 s = new(raw.AsSpan(32, 32), isBigEndian: true);
        if (s > SecP256r1Curve.HalfN)
        {
            (SecP256r1Curve.N - s).ToBigEndian(raw.AsSpan(32, 32));
        }
    }

    [Test]
    public void Validate_P256WithoutPrecompile_RejectedAsNotSupported()
    {
        Transaction tx = CreateFrameTx();
        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        raw[31] = 1; // r = 1 (canonical low-s range, so the missing-precompile path is reached)
        raw[63] = 1; // s = 1
        raw.AsSpan(64).Fill(0x42);
        Address derivedSigner = new(Keccak.Compute(raw.AsSpan(64)).Bytes[12..]);
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, derivedSigner, default, raw)];

        bool ok = FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, p256Precompile: null, _spec, out string? error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.P256NotSupported));
        }
    }

    [Test]
    public void Validate_P256PlaceholderWithoutPrecompile_RejectedAsNotSupported([Values] bool skipVerification)
    {
        Transaction tx = CreateFrameTx();
        byte[] signature = skipVerification ? new byte[TxFrameSignature.P256SignatureLength] : [];
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, null, default, signature)];

        ValueHash256? sigHash = null;
        bool ok = FrameTxSignatureValidator.Validate(tx, ref sigHash, _ethereumEcdsa, p256Precompile: null, _spec, out string? error, allowEmptySignatures: true, skipVerification, cacheP256: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.P256NotSupported));
        }
    }

    [Test]
    public void Validate_SecondEntryInvalid_WholeValidationFails()
    {
        Transaction tx = CreateFrameTx();
        TxFrameSignature invalid = new(TxFrameSignature.SchemeSecp256k1, TestItem.AddressC, default, new byte[65]);
        tx.FrameSignatures =
        [
            new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.PrivateKeyB.Address, default, new byte[TxFrameSignature.Secp256k1SignatureLength]),
            invalid,
        ];
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(tx);
        Signature signature = _ecdsa.Sign(TestItem.PrivateKeyB, in sigHash);
        tx.FrameSignatures =
        [
            new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.PrivateKeyB.Address, default, ToVrs(signature)),
            invalid,
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.Not.Null);
        }
    }

    [Test]
    public void RecoverSigners_Secp256k1_LetsValidationSkipRecovery()
    {
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address)];
        Assert.That(FrameTxSignatureValidator.SignersRecovered(tx, checkP256: false), Is.False);

        FrameTxSignatureValidator.RecoverSigners(tx, _ethereumEcdsa, p256Precompile: null, _spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSignatureValidator.SignersRecovered(tx, checkP256: false), Is.True);
            Assert.That(FrameTxSignatureValidator.Validate(tx, Substitute.For<IEthereumEcdsa>(), SecP256r1Precompile.Instance, _spec, out string? error), Is.True);
            Assert.That(error, Is.Null);
        }
    }

    [Test]
    public void RecoverSigners_Secp256k1_TxChangedAfterRecovery_StaleSignerRejected()
    {
        Transaction tx = CreateFrameTx();
        tx.BlobVersionedHashes = [BlobVersionedHash(0x01)];
        tx.FrameSignatures = [Secp256k1Entry(tx, TestItem.PrivateKeyB, signer: TestItem.PrivateKeyB.Address)];
        FrameTxSignatureValidator.RecoverSigners(tx, _ethereumEcdsa, p256Precompile: null, _spec);

        tx.BlobVersionedHashes = [BlobVersionedHash(0x02)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSecp256k1Signer));
        }
    }

    [Test]
    public void RecoverSigners_Secp256k1_HighS_LeftUnrecovered()
    {
        Transaction tx = CreateFrameTx();
        byte[] highS = new byte[TxFrameSignature.Secp256k1SignatureLength];
        highS[1] = 1;
        highS.AsSpan(33).Fill(0xFF);
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.AddressB, default, highS)];

        FrameTxSignatureValidator.RecoverSigners(tx, _ethereumEcdsa, p256Precompile: null, _spec);

        Assert.That(tx.FrameSignatures[0].Recovered, Is.Null);
    }

    [Test]
    public void Validate_Preempted_StopsBeforeTheSecondVerifyingEntryWithoutAVerdict()
    {
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures =
        [
            new TxFrameSignature(TxFrameSignature.SchemeArbitrary, null, default, new byte[] { 0xde, 0xad }),
            FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyA, 1),
            FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyB, 2),
            FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyC, 3),
        ];
        int polls = 0;

        bool valid = FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec,
            () => ++polls > 0, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(preempted, Is.True);
            Assert.That(error, Is.Null, "a preempted validation reached no verdict");
            Assert.That(polls, Is.EqualTo(1), "neither the ARBITRARY entry nor the first verifying one is polled");
            Assert.That(tx.FrameSignatures[1].Recovered, Is.Not.Null, "the first verifying entry always runs");
            Assert.That(tx.FrameSignatures[2].Recovered, Is.Null, "no recovery may run once preempted");
        }
    }

    [TestCase(1, true, TestName = "Validate_SingleSignature_IsNeverPreempted")]
    [TestCase(3, false, TestName = "Validate_NotPreempted_PollsBeforeEachLaterVerifyingEntry")]
    public void Validate_NotPreempted_PollsBeforeEachLaterVerifyingEntry(int signatureCount, bool requestPreemption)
    {
        Transaction tx = CreateFrameTx();
        TxFrameSignature[] signatures = [FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyA, 1), FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyB, 2), FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyC, 3)];
        tx.FrameSignatures = signatures[..signatureCount];
        int polls = 0;

        bool valid = FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec,
            () =>
            {
                polls++;
                return requestPreemption;
            }, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.True, error);
            Assert.That(preempted, Is.False);
            Assert.That(polls, Is.EqualTo(signatureCount - 1));
        }
    }

    [Test]
    public void Validate_PreemptibleCallWithAMalformedLaterEntry_RejectsItWithoutVerifying()
    {
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures =
        [
            FrameTxTestFrames.DigestSignature(TestItem.PrivateKeyA, 1),
            new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, TestItem.AddressB, default, new byte[64]),
        ];
        int polls = 0;

        bool valid = FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec,
            () => ++polls > 0, out bool preempted, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.False);
            Assert.That(preempted, Is.False, "a malformed entry is a verdict, not a yield");
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSignatureLength));
            Assert.That(tx.FrameSignatures[0].Recovered, Is.Null, "the cheap checks run before any recovery");
        }
    }

    [Test]
    public void Validate_Secp256k1_HitsProcessWideSenderCacheAcrossTransactions()
    {
        PrivateKey key = Build.A.PrivateKey.TestObject;
        Transaction first = CreateFrameTx();
        TxFrameSignature signed = Secp256k1Entry(first, key, signer: key.Address);
        first.FrameSignatures = [signed];

        Assert.That(Validate(first, out string? firstError), Is.True, firstError);

        // Fresh transaction and TxFrameSignature with Recovered == null, as decoded on block arrival.
        Transaction second = CreateFrameTx();
        second.FrameSignatures = [new TxFrameSignature(signed.Scheme, signed.Signer, signed.Msg, signed.Signature)];
        Assert.That(second.FrameSignatures[0].Recovered, Is.Null);

        bool valid = FrameTxSignatureValidator.Validate(second, Substitute.For<IEthereumEcdsa>(), SecP256r1Precompile.Instance, _spec, out string? secondError);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.True, secondError);
            Assert.That(secondError, Is.Null);
            Assert.That(second.FrameSignatures[0].Recovered?.Signer, Is.EqualTo(key.Address));
        }
    }

    [Test]
    public void Validate_P256_CachesPositiveResultAndStillRunsShapeAndForkChecksFirst()
    {
        Transaction first = CreateFrameTx();
        byte[] raw = SignP256(first);
        TxFrameSignature original = first.FrameSignatures![0];
        CountingPrecompile precompile = new(SecP256r1Precompile.Instance);

        bool firstValid = FrameTxSignatureValidator.Validate(first, _ethereumEcdsa, precompile, _spec, out string? firstError);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstValid, Is.True, firstError);
            Assert.That(precompile.Calls, Is.EqualTo(1));
        }

        // Fresh TxFrameSignature (Recovered == null) hits the process-wide P256 cache without calling the precompile.
        Transaction fresh = CreateFrameTx();
        fresh.FrameSignatures = [new TxFrameSignature(original.Scheme, original.Signer, original.Msg, original.Signature)];
        bool cachedValid = FrameTxSignatureValidator.Validate(fresh, _ethereumEcdsa, precompile, _spec, out string? cachedError);

        // Fork check must still reject even though (msg || r || s || qx || qy) is cached.
        Transaction noPrecompile = CreateFrameTx();
        noPrecompile.FrameSignatures = [new TxFrameSignature(original.Scheme, original.Signer, original.Msg, original.Signature)];
        bool unsupported = FrameTxSignatureValidator.Validate(noPrecompile, _ethereumEcdsa, p256Precompile: null, _spec, out string? unsupportedError);

        // Signer mismatch must still reject even though (msg || r || s || qx || qy) is cached.
        Transaction wrongSigner = CreateFrameTx();
        wrongSigner.FrameSignatures = [new TxFrameSignature(original.Scheme, TestItem.AddressC, original.Msg, original.Signature)];
        bool mismatched = FrameTxSignatureValidator.Validate(wrongSigner, _ethereumEcdsa, precompile, _spec, out string? mismatchError);

        // High-s canonicality check must still reject.
        byte[] highS = [.. raw];
        UInt256 lowS = new(highS.AsSpan(32, 32), isBigEndian: true);
        (SecP256r1Curve.N - lowS).ToBigEndian(highS.AsSpan(32, 32));
        Transaction nonCanonical = CreateFrameTx();
        nonCanonical.FrameSignatures = [new TxFrameSignature(original.Scheme, original.Signer, original.Msg, highS)];
        bool highSValid = FrameTxSignatureValidator.Validate(nonCanonical, _ethereumEcdsa, precompile, _spec, out string? highSError);

        long recoveredHitAllocated = MeasureMinAllocatedBytes(() => FrameTxSignatureValidator.Validate(first, _ethereumEcdsa, precompile, _spec, out _));
        long mismatchAllocated = MeasureMinAllocatedBytes(() => FrameTxSignatureValidator.Validate(wrongSigner, _ethereumEcdsa, precompile, _spec, out _));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cachedValid, Is.True, cachedError);
            Assert.That(precompile.Calls, Is.EqualTo(1), "cache hit must not re-invoke the precompile");
            Assert.That(fresh.FrameSignatures[0].Recovered?.Signer, Is.EqualTo(original.Signer));
            Assert.That(unsupported, Is.False);
            Assert.That(unsupportedError, Is.EqualTo(FrameTxSignatureValidator.P256NotSupported));
            Assert.That(mismatched, Is.False);
            Assert.That(mismatchError, Is.EqualTo(FrameTxSignatureValidator.InvalidP256Signer));
            Assert.That(highSValid, Is.False);
            Assert.That(highSError, Is.EqualTo(FrameTxSignatureValidator.NonCanonicalP256Signature));
            Assert.That(recoveredHitAllocated, Is.Zero, "recovered P256 validation must not allocate");
            Assert.That(mismatchAllocated, Is.Zero, "P256 signer shape check must not allocate");
        }
    }

    private static long MeasureMinAllocatedBytes(Action action)
    {
        action();
        long allocated = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return allocated;
    }

    [Test]
    public void Validate_P256_DoesNotCacheInvalidSignatures()
    {
        Transaction tx = CreateFrameTx();
        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        raw[31] = 1;
        raw[63] = 1;
        raw.AsSpan(64).Fill(0x55);
        Address derivedSigner = new(Keccak.Compute(raw.AsSpan(64)).Bytes[12..]);
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeP256, derivedSigner, default, raw)];
        CountingPrecompile precompile = new(SecP256r1Precompile.Instance);

        bool first = FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, precompile, _spec, out string? firstError);
        bool second = FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, precompile, _spec, out string? secondError);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.False);
            Assert.That(second, Is.False);
            Assert.That(firstError, Is.EqualTo(FrameTxSignatureValidator.InvalidSignature));
            Assert.That(secondError, Is.EqualTo(FrameTxSignatureValidator.InvalidSignature));
            Assert.That(precompile.Calls, Is.EqualTo(2));
            Assert.That(tx.FrameSignatures[0].Recovered, Is.Null);
        }
    }

    [Test]
    public void Validate_P256WithCachingDisabled_NeitherReadsNorRecordsResults()
    {
        TxFrameSignature signed = FrameTxTestFrames.FreshP256DigestSignature();
        Transaction tx = CreateFrameTx();
        tx.FrameSignatures = [signed];
        CountingPrecompile selected = new(SecP256r1Precompile.Instance);

        // Each validation with caching disabled asks its own verifier and leaves no record.
        bool first = ValidateWithoutP256Caching(tx, selected, out string? firstError);
        bool second = ValidateWithoutP256Caching(tx, selected, out string? secondError);
        int uncachedCalls = selected.Calls;
        TxFrameSignature.SignerRecovery? uncachedRecord = signed.Recovered;

        // So the protocol's verifier still runs on the same bytes in a new entry, and records its result.
        CountingPrecompile protocol = new(SecP256r1Precompile.Instance);
        Transaction fresh = CreateFrameTx();
        fresh.FrameSignatures = FrameTxTestFrames.Fresh([signed]);
        bool trusted = FrameTxSignatureValidator.Validate(fresh, _ethereumEcdsa, protocol, _spec, out string? trustedError);
        TxFrameSignature.SignerRecovery? record = fresh.FrameSignatures[0].Recovered;

        // Neither that record nor the process-wide result answers for the verifier when caching is disabled.
        bool recorded = ValidateWithoutP256Caching(fresh, selected, out string? recordedError);
        bool cached = ValidateWithoutP256Caching(tx, selected, out string? cachedError);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.True, firstError);
            Assert.That(second, Is.True, secondError);
            Assert.That(uncachedCalls, Is.EqualTo(2));
            Assert.That(uncachedRecord, Is.Null);
            Assert.That(trusted, Is.True, trustedError);
            Assert.That(protocol.Calls, Is.EqualTo(1), "no result was cached while caching was disabled");
            Assert.That(record, Is.Not.Null);
            Assert.That(recorded, Is.True, recordedError);
            Assert.That(cached, Is.True, cachedError);
            Assert.That(selected.Calls, Is.EqualTo(4), "neither the entry's record nor the process-wide cache is read");
            Assert.That(fresh.FrameSignatures[0].Recovered, Is.SameAs(record));
            Assert.That(signed.Recovered, Is.Null);
        }
    }

    private bool ValidateWithoutP256Caching(Transaction tx, IPrecompile p256Precompile, out string? error)
    {
        ValueHash256? sigHash = null;
        return FrameTxSignatureValidator.Validate(tx, ref sigHash, _ethereumEcdsa, p256Precompile, _spec, out error, allowEmptySignatures: false, skipVerification: false, cacheP256: false);
    }

    [Test]
    public void RecoverSigners_PreVerifiesSecp256k1AndP256_SerialAndParallel([Values(2, 6)] int signatureCount)
    {
        Transaction tx = CreateFrameTx();
        TxFrameSignature[] placeholders = new TxFrameSignature[signatureCount];
        PrivateKey[] secpKeys = new PrivateKey[signatureCount];
        ECDsa?[] p256Keys = new ECDsa?[signatureCount];
        Address[] signers = new Address[signatureCount];

        try
        {
            for (int i = 0; i < signatureCount; i++)
            {
                if (i % 2 == 0)
                {
                    secpKeys[i] = Build.A.PrivateKey.TestObject;
                    signers[i] = secpKeys[i].Address;
                    placeholders[i] = new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signers[i], default, new byte[TxFrameSignature.Secp256k1SignatureLength]);
                }
                else
                {
                    ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    p256Keys[i] = key;
                    ECParameters pub = key.ExportParameters(includePrivateParameters: false);
                    signers[i] = new Address(Keccak.Compute([.. Pad32(pub.Q.X!), .. Pad32(pub.Q.Y!)]).Bytes[12..]);
                    placeholders[i] = new TxFrameSignature(TxFrameSignature.SchemeP256, signers[i], default, new byte[TxFrameSignature.P256SignatureLength]);
                }
            }

            tx.FrameSignatures = placeholders;
            ValueHash256 sigHash = FrameTxSigHash.ComputeValue(tx);
            TxFrameSignature[] signed = new TxFrameSignature[signatureCount];
            for (int i = 0; i < signatureCount; i++)
            {
                if (i % 2 == 0)
                {
                    Signature sig = _ecdsa.Sign(secpKeys[i], in sigHash);
                    signed[i] = new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signers[i], default, ToVrs(sig));
                }
                else
                {
                    signed[i] = SignP256Digest(p256Keys[i]!, signers[i], in sigHash, explicitMsg: false);
                }
            }

            tx.FrameSignatures = signed;
            Assert.That(FrameTxSignatureValidator.SignersRecovered(tx, checkP256: true), Is.False);

            FrameTxSignatureValidator.RecoverSigners(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec);

            CountingPrecompile nonInvokedPrecompile = new(SecP256r1Precompile.Instance);
            bool valid = FrameTxSignatureValidator.Validate(tx, Substitute.For<IEthereumEcdsa>(), nonInvokedPrecompile, _spec, out string? error);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(FrameTxSignatureValidator.SignersRecovered(tx, checkP256: true), Is.True);
                Assert.That(valid, Is.True, error);
                Assert.That(error, Is.Null);
                Assert.That(nonInvokedPrecompile.Calls, Is.EqualTo(0));
            }
        }
        finally
        {
            foreach (ECDsa? key in p256Keys) key?.Dispose();
        }
    }

    [Test]
    public void RecoverSigners_P256_TxChangedAfterPreVerification_StaleResultRejected()
    {
        Transaction tx = CreateFrameTx();
        tx.BlobVersionedHashes = [BlobVersionedHash(0x01)];
        SignP256(tx);
        FrameTxSignatureValidator.RecoverSigners(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec);

        tx.BlobVersionedHashes = [BlobVersionedHash(0x02)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Validate(tx, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(FrameTxSignatureValidator.InvalidSignature));
        }
    }

    [Test]
    public void RecoverSigners_P256WithoutPrecompile_LeftUnrecovered()
    {
        Transaction tx = CreateFrameTx();
        SignP256(tx);

        FrameTxSignatureValidator.RecoverSigners(tx, _ethereumEcdsa, p256Precompile: null, _spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.FrameSignatures![0].Recovered, Is.Null);
            Assert.That(FrameTxSignatureValidator.SignersRecovered(tx, checkP256: false), Is.True);
            Assert.That(FrameTxSignatureValidator.SignersRecovered(tx, checkP256: true), Is.False);
        }
    }

    private static TxFrameSignature SignP256Digest(ECDsa key, Address signer, in ValueHash256 digest, bool explicitMsg)
    {
        ECParameters pub = key.ExportParameters(includePrivateParameters: false);
        byte[] raw = new byte[TxFrameSignature.P256SignatureLength];
        key.SignHash(digest.Bytes).CopyTo(raw.AsSpan(0));
        Pad32(pub.Q.X!).CopyTo(raw.AsSpan(64));
        Pad32(pub.Q.Y!).CopyTo(raw.AsSpan(96));
        NormalizeP256LowS(raw);
        return new TxFrameSignature(TxFrameSignature.SchemeP256, signer, explicitMsg ? digest.ToByteArray() : default, raw);
    }

    internal sealed class CountingPrecompile(IPrecompile inner) : IPrecompile
    {
        public int Calls;
        public string Name => inner.Name;
        public ulong BaseGasCost(IReleaseSpec releaseSpec) => inner.BaseGasCost(releaseSpec);
        public ulong DataGasCost(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec) => inner.DataGasCost(inputData, releaseSpec);

        public Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
        {
            System.Threading.Interlocked.Increment(ref Calls);
            return inner.Run(inputData, releaseSpec);
        }
    }

    private bool Validate(Transaction tx, out string? error) =>
        FrameTxSignatureValidator.Validate(tx, _ethereumEcdsa, SecP256r1Precompile.Instance, _spec, out error);

    private TxFrameSignature Secp256k1Entry(Transaction tx, PrivateKey key, Address? signer)
    {
        tx.FrameSignatures = [new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signer, default, new byte[TxFrameSignature.Secp256k1SignatureLength])];
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(tx);
        Signature signature = _ecdsa.Sign(key, in sigHash);
        return new TxFrameSignature(TxFrameSignature.SchemeSecp256k1, signer, default, ToVrs(signature));
    }

    private static byte[] ToVrs(Signature signature)
    {
        byte[] bytes = new byte[TxFrameSignature.Secp256k1SignatureLength];
        bytes[0] = signature.RecoveryId; // strict yParity encoding (0/1)
        signature.Bytes.CopyTo(bytes.AsSpan(1));
        return bytes;
    }

    private static byte[] BlobVersionedHash(byte fill)
    {
        byte[] hash = new byte[Hash256.Size];
        hash.AsSpan().Fill(fill);
        return hash;
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length == 32) return value;
        byte[] padded = new byte[32];
        value.CopyTo(padded.AsSpan(32 - value.Length));
        return padded;
    }

    private static Transaction CreateFrameTx(Address? sender = null) =>
        new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 0,
            SenderAddress = sender ?? TestItem.AddressA,
            Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 100_000, default, default)],
            FrameSignatures = [],
            GasPrice = 1,
            MaxFee = 100,
        };
}
