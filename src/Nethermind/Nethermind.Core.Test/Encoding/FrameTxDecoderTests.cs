// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>Round-trips of the EIP-8141 frame transaction and validation of its RLP fields.</summary>
[TestFixture]
public class FrameTxDecoderTests
{
    private const int BlobVersionedHashesDecodeCap = ShardBlobNetworkWrapperRlp.BlobCountLimit;
    private const int FrameDataDecodeCap = 30 * 1024 * 1024;
    // The largest RLP sequence prefix still carrying its content length inline (0xc0 + 55).
    private const int ShortSequencePrefixMax = 0xf7;

    private static readonly TxDecoder _txDecoder = TxDecoder.Instance;

    [TestCaseSource(nameof(RoundtripCases))]
    public void Roundtrip_FrameTxPayload_PreservesAllFields(Transaction tx)
    {
        Transaction decoded = EncodeDecode(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Type, Is.EqualTo(TxType.FrameTx));
            Assert.That(decoded.ChainId, Is.EqualTo(tx.ChainId));
            Assert.That(decoded.Nonce, Is.EqualTo(tx.Nonce));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NonceKeys, Is.EqualTo(tx.NonceKeys));
            // The sender is explicit in the payload — no envelope signature, no ECDSA recovery.
            Assert.That(decoded.SenderAddress, Is.EqualTo(tx.SenderAddress));
            Assert.That(decoded.GasPrice, Is.EqualTo(tx.GasPrice));
            Assert.That(decoded.DecodedMaxFeePerGas, Is.EqualTo(tx.DecodedMaxFeePerGas));
            Assert.That(decoded.MaxFee, Is.EqualTo(tx.MaxFee));
            Assert.That(decoded.MaxFeePerBlobGas, Is.Null);
            Assert.That(decoded.BlobVersionedHashes ?? [], Is.EqualTo(tx.BlobVersionedHashes ?? []));
        }

        AssertFramesEqual(decoded.Frames!, tx.Frames!, tx.SenderAddress);
    }

    [Test]
    public void Valid_payload_leaves_its_sibling_readable()
    {
        Transaction first = CreateFrameTx();
        Transaction second = CreateFrameTx();
        second.Nonce++;
        int secondLength = _txDecoder.GetLength(second, RlpBehaviors.None);
        byte[] bytes = new byte[_txDecoder.GetLength(first, RlpBehaviors.None) + secondLength];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, first);
        _txDecoder.Encode(ref writer, second);

        RlpReader reader = new(bytes);
        Transaction decodedFirst = _txDecoder.Decode(ref reader)!;
        Assert.That(reader.Remaining, Is.EqualTo(secondLength));
        Transaction decodedSecond = _txDecoder.Decode(ref reader)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decodedFirst.SenderAddress, Is.EqualTo(first.SenderAddress));
            Assert.That(decodedSecond.Nonce, Is.EqualTo(second.Nonce));
            Assert.That(decodedSecond.SenderAddress, Is.EqualTo(second.SenderAddress));
            Assert.That(reader.Remaining, Is.Zero);
        }
    }

    [Test]
    public void Decode_PayloadWithTrailingSignature_Throws()
    {
        // The payload is exactly 6 fields with no envelope signature, so an appended [v, r, s] triple must be
        // rejected: decoding it with a spurious signature is a divergence that also changes the transaction hash.
        byte[] payload = TypedPayload(FrameTxBody(trailing:
            [Rlp.Encode(27L), Rlp.Encode(new byte[32]), Rlp.Encode(new byte[32])]));

        void Decode()
        {
            RlpReader reader = new(payload);
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>().With.Message.Contains("trailing element"));
    }

    [Test]
    public void Decode_PayloadWithEmptySenderField_Throws()
    {
        byte[] payload = TypedPayload(FrameTxBody(sender: Rlp.Encode(Array.Empty<byte>()))); // the empty string 0x80

        void Decode()
        {
            RlpReader reader = new(payload);
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        // The generic fixed-width field message, not a frame-specific one: it is the
        // FrameExceptionFragments.Decode fragment EF fixture rejects match on.
        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>()
            .With.Message.Contains("Unexpected RLP prefix").And.Message.Contains("decoding Address"));
    }

    /// <summary>A mode or flag byte outside the defined set decodes verbatim and is refused by the stateless
    /// check, not by the decoder.</summary>
    /// <remarks><see cref="FrameMode"/> and <see cref="FrameFlags"/> buy call-site safety, not wire safety: a CLR
    /// enum holds any value of its underlying type, so a peer's out-of-range byte survives the decode and the
    /// range checks in <see cref="FrameTxValidation.IsWellFormed"/> remain the only thing rejecting it.</remarks>
    [TestCase((byte)7, (byte)0, FrameTxValidation.InvalidMode, TestName = "Decode_FrameModeAboveTheDefinedRange_DecodesAndFailsValidation")]
    [TestCase((byte)1, (byte)8, FrameTxValidation.InvalidFlags, TestName = "Decode_FrameFlagsWithAnUndefinedBit_DecodesAndFailsValidation")]
    [TestCase((byte)FrameMode.Verify, (byte)0x40, FrameTxValidation.InvalidFlags, TestName = "Decode_VerifyFrameWithReservedBitSix_DecodesAndFailsValidation")]
    [TestCase((byte)FrameMode.Proof, (byte)0x40, FrameTxValidation.InvalidFlags, TestName = "Decode_ProofFrameWithReservedBitSix_DecodesAndFailsValidation")]
    public void Decode_FrameCarryingAnUndefinedWireValue_DecodesButFailsValidation(byte mode, byte flags, string expectedError)
    {
        byte[] payload = TypedPayload(FrameTxBody(frames: RlpTestHelper.EncodeSequence(new[] { RawFrame(mode, flags) })));
        RlpReader reader = new(payload);

        Transaction decoded = _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((byte)decoded.Frames![0].Mode, Is.EqualTo(mode), "the decoder silently normalized the mode");
            Assert.That((byte)decoded.Frames[0].Flags, Is.EqualTo(flags), "the decoder silently normalized the flags");
            Assert.That(FrameTxValidation.IsWellFormed(decoded, assertEnabled: true, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    /// <summary>EIP-8141: every frame has six items, <c>limits</c> a two-item list and <c>data</c> a byte string.</summary>
    [TestCaseSource(nameof(MalformedFrameCases))]
    public void Decode_FrameOfAnotherShape_Throws(byte[] frame)
    {
        void Decode()
        {
            RlpReader reader = new(TypedPayload(FrameTxBody(frames: RlpTestHelper.EncodeSequence(new[] { frame }))));
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>());
    }

    private static IEnumerable<TestCaseData> MalformedFrameCases()
    {
        byte[] mode = Rlp.Encode((byte)FrameMode.Default);
        byte[] flags = Rlp.Encode((byte)FrameFlags.None);
        byte[] target = Rlp.Encode(TestItem.AddressB.Bytes);
        byte[] limits = RlpTestHelper.EncodeSequence(Rlp.Encode(1_000L), Rlp.Encode(0L));
        byte[] value = Rlp.Encode(0L);
        byte[] data = Rlp.Encode(new byte[] { 0x01, 0x02 });

        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, Rlp.Encode(Array.Empty<byte>()), limits, value, data]))
            .SetName("Decode_FrameWithEmptyTarget_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, target, limits, value]))
            .SetName("Decode_FrameWithFiveItems_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, target, limits, value, data, data]))
            .SetName("Decode_FrameWithSevenItems_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, target, RlpTestHelper.EncodeSequence(Rlp.Encode(1_000L)), value, data]))
            .SetName("Decode_FrameWithOneItemLimits_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, target, RlpTestHelper.EncodeSequence(Rlp.Encode(1_000L), Rlp.Encode(0L), Rlp.Encode(0L)), value, data]))
            .SetName("Decode_FrameWithThreeItemLimits_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, target, Rlp.Encode(1_000L), value, data]))
            .SetName("Decode_FrameWithScalarLimits_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence([mode, flags, target, limits, value, RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[] { 0x01 }), Rlp.Encode(4L))]))
            .SetName("Decode_FrameWithListData_Throws");
    }

    /// <summary>A frame tuple built from raw mode and flag bytes, bypassing <see cref="TxFrame"/>.</summary>
    private static byte[] RawFrame(byte mode, byte flags) =>
        RlpTestHelper.EncodeSequence([
            Rlp.Encode(mode),
            Rlp.Encode(flags),
            Rlp.Encode(TestItem.AddressB.Bytes),
            RlpTestHelper.EncodeSequence(Rlp.Encode(1_000L), Rlp.Encode(0L)), // limits
            Rlp.Encode(0L),                                 // value
            Rlp.Encode(mode == (byte)FrameMode.Proof ? FrameTxTestFrames.ProofData([1], [], []) : Array.Empty<byte>())]);

    [Test]
    public void Frame_with_implicit_target_encodes_and_hashes_as_the_sender()
    {
        Transaction implicitTarget = CreateFrameTx([Frame()]);
        Transaction explicitTarget = CreateFrameTx([Frame(target: implicitTarget.SenderAddress)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(EncodeConsensusPayload(implicitTarget), Is.EqualTo(EncodeConsensusPayload(explicitTarget)));
            Assert.That(implicitTarget.CalculateHash(), Is.EqualTo(explicitTarget.CalculateHash()));
            Assert.That(FrameTxHash.ComputeFullHash(implicitTarget), Is.EqualTo(FrameTxHash.ComputeFullHash(explicitTarget)));
        }
    }

    [Test]
    public void ComputeSigHash_ProofBytesChange_HashUnchanged([Values] bool zeroMsg)
    {
        byte msg = zeroMsg ? (byte)0x00 : (byte)0xab;
        Transaction first = CreateFrameTx(frames: [ProofFrame(msg, FilledBytes(65, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(msg, FilledBytes(65, 0x22)), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    /// <summary>The hash covers the claim, the proof's length and the flags.</summary>
    [TestCase(65, 0x01, FrameFlags.None, TestName = "ComputeSigHash_ProofLengthChange_HashChanges")]
    [TestCase(64, 0x02, FrameFlags.None, TestName = "ComputeSigHash_ClaimChange_HashChanges")]
    public void ComputeSigHash_ClaimOrProofLengthChange_HashChanges(int proofLength, byte key, FrameFlags flags)
    {
        Transaction first = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(64, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(proofLength, 0x11), flags, key), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    /// <summary>EIPs#12974: a transaction differing only in same-length proof bytes keeps its hash and changes its full hash.</summary>
    [Test]
    public void CalculateHash_ProofSwappedTwin_SharesHashAndDiffersInFullHash([Values] bool leadingProof)
    {
        TxFrame[] Frames(byte fill) => leadingProof
            ? [ProofFrame(0xab, FilledBytes(65, fill)), Frame()]
            : [Frame(), ProofFrame(0xab, FilledBytes(65, fill))];
        Transaction first = CreateFrameTx(frames: Frames(0x11));
        Transaction second = CreateFrameTx(frames: Frames(0x22));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.CalculateHash(), Is.EqualTo(first.CalculateHash()));
            Assert.That(FrameTxHash.ComputeFullHash(second), Is.Not.EqualTo(FrameTxHash.ComputeFullHash(first)));
        }
    }

    [Test]
    public void GetFullHash_NonFrameTransaction_IsTheHash()
    {
        Transaction legacy = Build.A.Transaction.WithType(TxType.Legacy).Signed().TestObject;

        Assert.That(FrameTxHash.GetFullHash(legacy), Is.EqualTo(legacy.Hash));
    }

    /// <summary>The hash is also computed before validation, so it must not throw past <c>MAX_FRAMES</c> proof frames.</summary>
    [Test]
    public void CalculateHash_MoreProofFramesThanMaxFrames_DoesNotThrow([Values(Eip8141Constants.MaxFrames, Eip8141Constants.MaxFrames + 1)] int proofCount)
    {
        TxFrame[] frames = new TxFrame[proofCount + 1];
        for (int i = 0; i < proofCount; i++) frames[i] = ProofFrame(0xab, FilledBytes(65, (byte)i));
        frames[proofCount] = Frame();

        Assert.DoesNotThrow(() => CreateFrameTx(frames).CalculateHash());
    }

    [Test]
    public void FrameSigHash_HashReset_Dropped([Values] bool viaCopy)
    {
        Transaction decoded = EncodeDecode(CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11)), Frame()]));
        Transaction tx = viaCopy ? new Transaction() : decoded;
        if (viaCopy) decoded.CopyTo(tx);
        else tx.Hash = null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.FrameSigHash, viaCopy ? Is.Not.Null : Is.Null);
            Assert.That(tx.FrameSigHash, Is.Null);
            Assert.That(FrameTxSigHash.GetValue(tx), Is.EqualTo(FrameTxSigHash.ComputeValue(decoded)));
        }
    }

    [Test]
    public void FrameSigHash_PreHashSet_Dropped([Values] bool memory)
    {
        Transaction tx = EncodeDecode(CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11)), Frame()]));
        byte[] encoding = EncodeConsensusPayload(tx);
        Assert.That(tx.FrameSigHash, Is.Not.Null);

        if (memory) tx.SetPreHashMemoryNoLock(encoding);
        else tx.SetPreHash(encoding);

        Assert.That(tx.FrameSigHash, Is.Null);
    }

    [Test]
    public void FrameSigHash_DecodedIntoReusedDestinationExcludingHashes_Dropped()
    {
        Transaction? tx = EncodeDecode(CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11)), Frame()]));
        Transaction other = CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x22)), Frame(gasLimit: 100_001)]);
        Assert.That(tx.FrameSigHash, Is.Not.Null);

        RlpReader reader = new(EncodeConsensusPayload(other));
        _txDecoder.Decode(ref reader, ref tx, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx!.FrameSigHash, Is.Null);
            Assert.That(FrameTxSigHash.GetValue(tx), Is.EqualTo(FrameTxSigHash.ComputeValue(other)));
        }
    }

    [Test]
    public void ComputeSigHash_FrameFieldChanges_HashChanges()
    {
        Transaction first = CreateFrameTx(frames: [Frame(gasLimit: 100_000)]);
        Transaction second = CreateFrameTx(frames: [Frame(gasLimit: 100_001)]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [TestCaseSource(nameof(TrailingListCases))]
    public void Decode_PayloadWithTrailingList_Throws(byte[] trailing)
    {
        void Decode()
        {
            RlpReader reader = new(TypedPayload(FrameTxBody(trailing: trailing)));
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>().With.Message.Contains("trailing element"));
    }

    private static IEnumerable<TestCaseData> TrailingListCases()
    {
        yield return new TestCaseData(RlpTestHelper.OfEmptyList).SetName("Decode_PayloadWithTrailingEmptyList_Throws");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence(new[]
        {
            RlpTestHelper.EncodeSequence(new[] { Rlp.Encode(TestItem.KeccakA.BytesToArray()), Rlp.Encode(7L), Rlp.Encode(TestItem.KeccakB.BytesToArray()) })
        })).SetName("Decode_PayloadWithTrailingRecentRootReferenceList_Throws");
    }

    /// <summary>
    /// Encodes the well-formed type-6 payload body that the hand-built payload tests start from.
    /// </summary>
    /// <param name="chainId">Replaces the chain_id field; defaults to <see cref="TestBlockchainIds.ChainId"/>.</param>
    /// <param name="nonce">Replaces the nonce field; defaults to zero.</param>
    /// <param name="sender">Replaces the sender field; defaults to <see cref="TestItem.AddressA"/>.</param>
    /// <param name="signatures">Replaces the signatures field; defaults to the empty list.</param>
    /// <param name="fees">Replaces the fees field; defaults to three zero per-gas fees.</param>
    /// <param name="trailing">Extra elements appended after <c>blob_versioned_hashes</c>.</param>
    private static byte[] FrameTxBody(byte[]? chainId = null, byte[]? nonce = null, byte[]? sender = null, byte[]? frames = null, byte[]? fees = null, params byte[][] trailing) =>
        RlpTestHelper.EncodeSequence([
            chainId ?? Rlp.Encode(TestBlockchainIds.ChainId),
            RlpTestHelper.EncodeSequence(),                 // nonce_keys
            nonce ?? Rlp.Encode(0L),                        // nonce
            sender ?? Rlp.Encode(TestItem.AddressA.Bytes),  // sender
            frames ?? RlpTestHelper.EncodeSequence(),       // frames
            fees ?? RlpTestHelper.EncodeSequence(Rlp.Encode(0L), Rlp.Encode(0L)),
            RlpTestHelper.EncodeSequence(),                 // blob_versioned_hashes
            .. trailing]);

    /// <summary>Prefixes <paramref name="rlp"/> with the frame transaction type byte.</summary>
    private static byte[] TypedPayload(byte[] rlp)
    {
        byte[] payload = new byte[1 + rlp.Length];
        payload[0] = (byte)TxType.FrameTx;
        rlp.CopyTo(payload, 1);
        return payload;
    }


    [Test]
    public void ComputeSigHash_BlobVersionedHashesChange_HashChanges()
    {
        Transaction first = CreateFrameTx();
        first.BlobVersionedHashes = [FilledBytes(32, 0x01)];
        Transaction second = CreateFrameTx();
        second.BlobVersionedHashes = [FilledBytes(32, 0x02)];

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    // Selecting different keys — or none at all, which is a different envelope rather than the key 0 —
    // must not reuse another transaction's signing hash.
    [Test]
    public void ComputeSigHash_NonceKeysChange_HashChanges()
    {
        Transaction legacy = CreateFrameTx();
        Transaction empty = CreateFrameTx();
        empty.NonceKeys = [];
        Transaction legacyKey = CreateFrameTx();
        legacyKey.NonceKeys = [UInt256.Zero];
        Transaction otherKey = CreateFrameTx();
        otherKey.NonceKeys = [1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(EncodeConsensusPayload(empty), Is.EqualTo(EncodeConsensusPayload(legacy)));
            Assert.That(FrameTxSigHash.ComputeValue(empty), Is.EqualTo(FrameTxSigHash.ComputeValue(legacy)));
            Assert.That(FrameTxSigHash.ComputeValue(legacyKey), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(legacy)));
            Assert.That(FrameTxSigHash.ComputeValue(otherKey), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(legacyKey)));
        }
    }

    private static IEnumerable<TestCaseData> RoundtripCases()
    {
        yield return new TestCaseData(CreateFrameTx()).SetName("Roundtrip_MinimalSingleFrame");

        yield return new TestCaseData(CreateFrameTx(frames:
        [
            Frame(),
            Frame(mode: FrameMode.Verify, flags: FrameFlags.ApproveExecutionAndPayment, data: [1, 2, 3]),
            Frame(mode: FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: TestItem.AddressB, value: 123456789, data: FilledBytes(100, 0x5a)),
            Frame(),
        ])).SetName("Roundtrip_AllModesFlagsTargetsAndData");

        yield return new TestCaseData(CreateFrameTx(frames:
        [
            Frame(gasLimit: 500_000, stateGasLimit: 183_600),
            Frame(mode: FrameMode.Verify, gasLimit: 90_000, stateGasLimit: 0),
            Frame(mode: FrameMode.Sender, gasLimit: ulong.MaxValue - 1, stateGasLimit: 1),
        ])).SetName("Roundtrip_TwoDimensionalGasLimits");

        yield return new TestCaseData(CreateFrameTx(frames:
        [
            ProofFrame(0x00, FilledBytes(Eip8141Constants.Secp256k1ProofLength, 0x11)),
            ProofFrame(0xab, FilledBytes(Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsSignatureSize, 0x22)),
            ProofFrame(0x00, []),
            Frame(),
        ])).SetName("Roundtrip_ProofFrames");

        Transaction largestNonce = CreateFrameTx();
        largestNonce.Nonce = ulong.MaxValue;
        yield return new TestCaseData(largestNonce).SetName("Roundtrip_LargestNonce");

        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [UInt256.Zero];
        yield return new TestCaseData(keyed).SetName("Roundtrip_KeyedNonceEnvelope_LegacyKeyOnly");

        Transaction multiKeyed = CreateFrameTx();
        multiKeyed.NonceKeys = [1, UInt256.MaxValue];
        yield return new TestCaseData(multiKeyed).SetName("Roundtrip_KeyedNonceEnvelope_MultipleKeys");

        Transaction blobCarrying = CreateFrameTx();
        blobCarrying.BlobVersionedHashes = [FilledBytes(32, 0x01), FilledBytes(32, 0x02)];
        yield return new TestCaseData(blobCarrying).SetName("Roundtrip_WithBlobFields");

        yield return new TestCaseData(WithMaxFee(CreateFrameTx(), FrameTxValidation.MaxAllowedFee)).SetName("Roundtrip_MaxFeeAtTheUInt128Maximum");
    }

    [Test]
    public void Roundtrip_MaxFeeAtTheUInt256Maximum()
    {
        Transaction tx = WithMaxFee(CreateFrameTx(), UInt256.MaxValue);
        RlpReader reader = new(EncodeConsensusPayload(tx));

        Transaction decoded = _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.MaxFee, Is.EqualTo(UInt256.MaxValue));
            Assert.That(decoded.DecodedMaxFeePerGas, Is.EqualTo(tx.DecodedMaxFeePerGas));
        }
    }

    [TestCase(true, TestName = "Hash_MaxFeeAtTwoToThe128_Throws")]
    [TestCase(false, TestName = "Hash_PriorityFeeAtTwoToThe128_Throws")]
    public void Hash_FeeAtTwoToThe128_ThrowsAndDecodeWithHashesFails(bool maxFee)
    {
        Transaction tx = CreateFrameTx();
        if (maxFee) tx.MaxFee = UInt256.One << 128;
        else tx.GasPrice = UInt256.One << 128;
        byte[] payload = EncodeConsensusPayload(tx);

        void Decode()
        {
            RlpReader reader = new(payload);
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => FrameTxHash.ComputeFullHash(tx), Throws.InstanceOf<RlpReaderException>().With.Message.EqualTo(FrameTxValidation.FeeTooHigh));
            Assert.That(() => FrameTxHash.Compute(tx), Throws.InstanceOf<RlpReaderException>().With.Message.EqualTo(FrameTxValidation.FeeTooHigh));
            Assert.That(Decode, Throws.InstanceOf<RlpReaderException>().With.Message.EqualTo(FrameTxValidation.FeeTooHigh));
        }
    }

    private static Transaction WithMaxFee(Transaction tx, UInt256 maxFee)
    {
        tx.MaxFee = maxFee;
        tx.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(maxFee, FrameTxValidation.TotalGasLimit(tx.Frames));
        return tx;
    }

    // EIP-8141 fees are [max_fee, max_priority_fee_per_gas].
    [Test]
    public void Decode_FeeList_ReadsMaxFeeThenPriorityFee()
    {
        RlpReader reader = new(TypedPayload(FrameTxBody(fees: RlpTestHelper.EncodeSequence(Rlp.Encode(11L), Rlp.Encode(22L)))));

        Transaction tx = _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.MaxFee, Is.EqualTo((UInt256)11));
            Assert.That(tx.GasPrice, Is.EqualTo((UInt256)22), "max_priority_fee_per_gas");
            Assert.That(tx.MaxFeePerBlobGas, Is.Null);
        }
    }

    // A three-item list is the earlier [max_priority_fee_per_gas, max_fee_per_gas, max_fee_per_blob_gas] shape.
    [TestCase(1, TestName = "Decode_OneItemFeeList_Throws")]
    [TestCase(3, TestName = "Decode_ThreeItemFeeList_Throws")]
    [TestCase(4, TestName = "Decode_FourItemFeeList_Throws")]
    public void Decode_FeeListOfAnotherLength_Throws(int feeCount)
    {
        byte[][] fees = [Rlp.Encode(11L), Rlp.Encode(22L), Rlp.Encode(33L), Rlp.Encode(44L)];
        byte[] payload = TypedPayload(FrameTxBody(fees: RlpTestHelper.EncodeSequence(fees[..feeCount])));

        Assert.That(() => { RlpReader reader = new(payload); _txDecoder.Decode(ref reader, RlpBehaviors.SkipTypedWrapping); },
            Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void Encode_FeeList_WritesMaxFeeThenPriorityFee()
    {
        Transaction tx = WithMaxFee(CreateFrameTx(frames: []), 11);
        tx.Nonce = 0;
        tx.GasPrice = 22;

        byte[] expected = TypedPayload(FrameTxBody(fees: RlpTestHelper.EncodeSequence(Rlp.Encode(11L), Rlp.Encode(22L))));

        Assert.That(EncodeConsensusPayload(tx), Is.EqualTo(expected));
    }

    [Test]
    public void ComputeSigHash_MaxFeeChanges_HashChanges()
    {
        Transaction first = WithMaxFee(CreateFrameTx(), 7);
        Transaction second = WithMaxFee(CreateFrameTx(), 8);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    // Decoding `c1 c0` as the set [0] would move the sequence into the sender's account nonce.
    [Test]
    public void Decode_NonceKeyEncodedAsAnEmptyList_Throws()
    {
        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [1];
        byte[] bytes = new byte[_txDecoder.GetLength(keyed, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, keyed);
        // The one-byte key `01` and the empty list `c0` occupy the same slot, so no length changes.
        int keyIndex = Array.IndexOf(bytes, (byte)0xc1) + 1;
        bytes[keyIndex] = 0xc0;

        Assert.That(() => { RlpReader reader = new(bytes); _txDecoder.Decode(ref reader); }, Throws.InstanceOf<RlpReaderException>());
    }

    // An under-declared nonce_keys header consumes the same bytes as the canonical one, so without a closing
    // checkpoint one signed transaction would have two wire forms and so two hashes.
    [TestCase(false, TestName = "Decode_CanonicalNonceKeysListHeader_IsAccepted")]
    [TestCase(true, TestName = "Decode_UnderDeclaredNonceKeysListHeader_Throws")]
    public void Decode_NonceKeysListHeaderMustMatchItsContent(bool underDeclare)
    {
        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [300];
        byte[] bytes = new byte[_txDecoder.GetLength(keyed, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, keyed);

        // `c3 82 01 2c` is the whole nonce_keys list; `c1` under-declares it without moving any other byte.
        ReadOnlySpan<byte> canonical = [0xc3, 0x82, 0x01, 0x2c];
        int headerIndex = bytes.AsSpan().IndexOf(canonical);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headerIndex, Is.GreaterThanOrEqualTo(0), "canonical nonce_keys encoding not found");
            // A second occurrence would let the patch corrupt an unrelated list and still throw, i.e. pass for the wrong reason.
            Assert.That(bytes.AsSpan(headerIndex + 1).IndexOf(canonical), Is.LessThan(0), "the nonce_keys encoding is not unique");
        }

        if (underDeclare)
        {
            bytes[headerIndex] = 0xc1;
            Assert.That(() => { RlpReader reader = new(bytes); _txDecoder.Decode(ref reader); }, Throws.InstanceOf<RlpReaderException>());
        }
        else
        {
            RlpReader reader = new(bytes);
            Assert.That(_txDecoder.Decode(ref reader)!.NonceKeys, Is.EqualTo(new UInt256[] { 300 }));
        }
    }

    // RlpLimitException, not the bare RlpReaderException an out-of-range read is wrapped in: the keys are read into
    // a fixed buffer, so without the decoder's own count guard the over-cap key overruns it and throws anyway.
    [TestCase(Eip8250Constants.MaxNonceKeys, false)]
    [TestCase(Eip8250Constants.MaxNonceKeys + 1, true)]
    public void Decode_BoundsTheNonceKeyCount(int keyCount, bool rejected)
    {
        Transaction keyed = CreateFrameTx();
        UInt256[] keys = new UInt256[keyCount];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = (UInt256)(i + 1);
        }

        keyed.NonceKeys = keys;

        if (rejected)
        {
            Assert.That(() => EncodeDecode(keyed), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(keyed).NonceKeys, Is.EqualTo(keys));
        }
    }

    // Public, and reachable with an unbounded key set from a transaction built field by field over RPC: a
    // dynamic stackalloc past the bound would be an uncatchable stack overflow rather than a rejection.
    [Test]
    public void MeasureNonceCalldata_PastTheCalldataBound_Throws()
    {
        Transaction keyed = CreateFrameTx();
        UInt256[] keys = new UInt256[Eip8250Constants.MaxNonceKeys + 1];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = UInt256.MaxValue - (UInt256)i;
        }

        keyed.NonceKeys = keys;

        Assert.That(() => FrameTxNonceCalldata.Measure(keyed), Throws.InstanceOf<ArgumentOutOfRangeException>());
    }

    [TestCase(true, 1UL, 3, TestName = "MeasureNonceCalldata_SequentialKeyedNonce_PricesTheSequence")]
    [TestCase(true, Eip8250Constants.MaxNonceSeq, 2, TestName = "MeasureNonceCalldata_SingleUseKeyedNonce_ExemptsTheSequence")]
    [TestCase(false, Eip8250Constants.MaxNonceSeq, 10, TestName = "MeasureNonceCalldata_PlainNonceAtMax_PricesTheSequence")]
    public void MeasureNonceCalldata_PricesTheSequenceUnlessSingleUse(bool keyed, ulong nonceSeq, int nonZeroBytes)
    {
        Transaction tx = CreateFrameTx();
        tx.Nonce = nonceSeq;
        tx.NonceKeys = keyed ? [(UInt256)7] : null;

        Assert.That(FrameTxNonceCalldata.Measure(tx), Is.EqualTo((0, nonZeroBytes)));
    }

    [TestCase(Eip8141Constants.MaxFrames, false)]
    [TestCase(Eip8141Constants.MaxFrames + 1, true)]
    public void Decode_BoundsTheFrameCount(int frameCount, bool rejected)
    {
        TxFrame[] frames = new TxFrame[frameCount];
        for (int i = 0; i < frames.Length; i++)
        {
            frames[i] = Frame();
        }

        Transaction tx = CreateFrameTx(frames: frames);

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames!.Length, Is.EqualTo(frameCount));
        }
    }

    // Mirrors the blob tx cap, so the two decoders reject an oversized hash list at the same count.
    [TestCase(BlobVersionedHashesDecodeCap, false)]
    [TestCase(BlobVersionedHashesDecodeCap + 1, true)]
    public void Decode_BoundsTheBlobVersionedHashCount(int hashCount, bool rejected)
    {
        Transaction tx = CreateFrameTx();
        byte[][] hashes = new byte[hashCount][];
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = FilledBytes(Hash256.Size, 0x01);
        }

        tx.BlobVersionedHashes = hashes;

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).BlobVersionedHashes!.Length, Is.EqualTo(hashCount));
        }
    }

    [Test]
    public void Decode_ChainIdAtTwoToThe64_ThrowsRatherThanTruncatingToU64()
    {
        byte[] payload = TypedPayload(FrameTxBody(chainId: Rlp.Encode((UInt256)ulong.MaxValue + 1)));

        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.Contains("Unexpected length of integer"));
    }

    // EIP-8141 requires nonce < 2^64. A wider nonce gets the NonceTooWide error the other transaction types report.
    [Test]
    public void Decode_NonceAtTwoToThe64_ThrowsNonceTooWide()
    {
        byte[] payload = TypedPayload(FrameTxBody(nonce: Rlp.Encode((UInt256)ulong.MaxValue + 1)));

        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.Contains("NonceTooWide"));
    }

    [TestCase(FrameDataDecodeCap, false)]
    [TestCase(FrameDataDecodeCap + 1, true)]
    public void Decode_BoundsTheFrameDataLength(int dataLength, bool rejected)
    {
        Transaction tx = CreateFrameTx(frames: [Frame(data: new byte[dataLength])]);

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLocalLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames![0].Data.Length, Is.EqualTo(dataLength));
        }
    }

    [Test]
    public void Decode_DeclaredLengthOverrunsTheBuffer_ThrowsRlpException([Range(1, 4)] int overrun)
    {
        byte[] payload = EncodeConsensusPayload(CreateFrameTx(frames: []));
        // Byte 0 is the transaction type, byte 1 the payload sequence prefix.
        Assert.That(payload[1] + overrun, Is.LessThanOrEqualTo(ShortSequencePrefixMax),
            "the overrun must keep the short-form prefix, or it declares a length of length instead");
        payload[1] += (byte)overrun;

        Assert.That(() => DecodeConsensusPayload(payload), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("payload is incomplete"));
    }

    [TestCaseSource(nameof(TruncatedPayloadCases))]
    public void Decode_InputEndingBeforeThePayloadDoes_ThrowsTruncated(byte[] payload) =>
        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.EqualTo("RLP data is truncated: frame transaction payload is incomplete."));

    /// <summary>Inputs that stop before the payload is complete, every header declaring only the bytes present.</summary>
    private static IEnumerable<TestCaseData> TruncatedPayloadCases()
    {
        byte[] chainId = Rlp.Encode(TestBlockchainIds.ChainId);
        byte[] nonceKeys = RlpTestHelper.EncodeSequence();
        byte[] nonce = Rlp.Encode(0L);
        byte[] sender = Rlp.Encode(TestItem.AddressA.Bytes);

        yield return new TestCaseData(new[] { (byte)TxType.FrameTx }).SetName("Decode_TypeByteAlone_ThrowsTruncated");
        yield return new TestCaseData(new[] { (byte)TxType.FrameTx, Rlp.EmptyListByte })
            .SetName("Decode_EmptyPayloadList_ThrowsTruncated");
        yield return new TestCaseData(TypedPayload(RlpTestHelper.EncodeSequence([
                chainId, nonceKeys, nonce, sender,
                RlpTestHelper.EncodeSequence(),                     // frames
                RlpTestHelper.EncodeSequence(Rlp.Encode(0L), Rlp.Encode(0L))]))) // fees; no blob_versioned_hashes
            .SetName("Decode_PayloadWithoutItsLastField_ThrowsTruncated");

        // The execution gas limit declares eight bytes and one follows it, so the input ends inside the frame.
        byte[] frameEndingInItsGasLimit = RlpTestHelper.EncodeSequence([
            Rlp.Encode((byte)FrameMode.Default),
            Rlp.Encode((byte)FrameFlags.None),
            Rlp.Encode(TestItem.AddressB.Bytes),
            RlpTestHelper.EncodeSequence([[0x88, 0x01]])]);  // limits
        yield return new TestCaseData(TypedPayload(RlpTestHelper.EncodeSequence([chainId, nonceKeys, nonce, sender, RlpTestHelper.EncodeSequence([frameEndingInItsGasLimit])])))
            .SetName("Decode_InputEndingInsideAFrame_ThrowsTruncated");
    }

    private static Transaction DecodeConsensusPayload(byte[] payload, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(payload);
        return _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping | rlpBehaviors);
    }

    internal static Transaction EncodeDecode(Transaction tx)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx);
        RlpReader reader = new(bytes);
        return _txDecoder.Decode(ref reader)!;
    }

    private static byte[] EncodeConsensusPayload(Transaction tx)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx, RlpBehaviors.SkipTypedWrapping);
        return bytes;
    }

    private static void AssertFramesEqual(TxFrame[] actual, TxFrame[] expected, Address? sender)
    {
        Assert.That(actual.Length, Is.EqualTo(expected.Length));
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(actual[i].Mode, Is.EqualTo(expected[i].Mode), $"frame {i} mode");
                Assert.That(actual[i].Flags, Is.EqualTo(expected[i].Flags), $"frame {i} flags");
                Assert.That(actual[i].Target, Is.EqualTo(expected[i].Target ?? sender), $"frame {i} target");
                Assert.That(actual[i].ExecutionGasLimit, Is.EqualTo(expected[i].ExecutionGasLimit), $"frame {i} execution gas limit");
                Assert.That(actual[i].StateGasLimit, Is.EqualTo(expected[i].StateGasLimit), $"frame {i} state gas limit");
                Assert.That(actual[i].Value, Is.EqualTo(expected[i].Value), $"frame {i} value");
                Assert.That(actual[i].Data, Is.SequenceEqualTo(expected[i].Data), $"frame {i} data");
            }
        }
    }

    internal static Transaction CreateFrameTx(TxFrame[]? frames = null) =>
        WithMaxFee(new Transaction
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 42,
            SenderAddress = TestItem.AddressA,
            Frames = frames ?? [Frame()],
            GasPrice = 1.GWei, // max_priority_fee_per_gas
        }, 3.GWei);

    private static TxFrame Frame(FrameMode mode = FrameMode.Default, FrameFlags flags = FrameFlags.None, Address? target = null, ulong gasLimit = 100_000, ulong stateGasLimit = 0, UInt256 value = default, byte[]? data = null) =>
        new(mode, flags, target, gasLimit, stateGasLimit, value, data ?? Array.Empty<byte>());

    /// <summary>A secp256k1-verifier proof frame keyed by <paramref name="key"/> over the one-byte <paramref name="msg"/>,
    /// zero standing for the canonical signature hash.</summary>
    private static TxFrame ProofFrame(byte msg, byte[] proof, FrameFlags flags = FrameFlags.None, byte key = 0x01)
    {
        byte[] data = new byte[TxFrame.MinClaimLength + proof.Length];
        data[0] = TxFrame.MinClaimFieldLength;
        data[1] = TxFrame.MinClaimFieldLength;
        data[TxFrame.ClaimHeaderLength + 31] = key;
        data[TxFrame.ClaimHeaderLength + 63] = msg;
        proof.CopyTo(data, TxFrame.MinClaimLength);
        return Frame(FrameMode.Proof, flags, Eip8141Constants.Secp256k1VerifierAddress, 3_100, data: data);
    }

    private static byte[] FilledBytes(int length, byte fill)
    {
        byte[] bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        return bytes;
    }
}
