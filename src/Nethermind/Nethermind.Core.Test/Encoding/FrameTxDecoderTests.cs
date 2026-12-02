// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using CkzgLib;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>
/// Round-trips of the EIP-8141 frame transaction payload
/// <c>[chain_id, nonce, sender, frames, signatures, fees, blob_versioned_hashes]</c>, where
/// <c>fees = [max_priority_fee_per_gas, max_fee_per_gas, max_fee_per_blob_gas]</c>, and the
/// <c>compute_sig_hash</c> elision rule.
/// The generic transaction comparer does not cover frame fields, so they are asserted explicitly.
/// </summary>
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

        // The plain form is the block form, which carries the segregated proofs elided.
        AssertFramesEqual(decoded.Frames!, Array.ConvertAll(tx.Frames!, static frame => frame.IsProofSegregated ? frame.Strip() : frame));
    }

    [Test]
    public void Roundtrip_NetworkWrapperForm_PreservesWrapperAndConsensusHash([Values] ProofVersion version)
    {
        Transaction tx = CreateBlobCarryingFrameTx(version, blobCount: 2);

        Transaction decoded = EncodeDecode(tx, RlpBehaviors.InMempoolForm);

        ShardBlobNetworkWrapper expected = (ShardBlobNetworkWrapper)tx.NetworkWrapper!;
        ShardBlobNetworkWrapper actual = (ShardBlobNetworkWrapper)decoded.NetworkWrapper!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.Version, Is.EqualTo(expected.Version));
            Assert.That(actual.Blobs, Is.EqualTo(expected.Blobs));
            Assert.That(actual.Commitments, Is.EqualTo(expected.Commitments));
            Assert.That(actual.Proofs, Is.EqualTo(expected.Proofs));
            Assert.That(decoded.BlobVersionedHashes ?? [], Is.EqualTo(tx.BlobVersionedHashes ?? []));
            Assert.That(decoded.Hash, Is.EqualTo(ConsensusHash(tx)));
        }
    }

    [Test]
    public void NetworkWrapper_DoesNotChangeConsensusEncodingOrSigHash([Values] ProofVersion version)
    {
        Transaction withWrapper = CreateBlobCarryingFrameTx(version, blobCount: 2);

        Transaction withoutWrapper = EncodeDecode(withWrapper, RlpBehaviors.None);
        withoutWrapper.NetworkWrapper = null;

        byte[] consensusWithWrapper = _txDecoder.EncodeTx(withWrapper);
        byte[] consensusWithoutWrapper = _txDecoder.EncodeTx(withoutWrapper);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(consensusWithWrapper, Is.EqualTo(consensusWithoutWrapper));
            Assert.That(FrameTxSigHash.ComputeValue(withWrapper), Is.EqualTo(FrameTxSigHash.ComputeValue(withoutWrapper)));
        }
    }

    [Test]
    public void Roundtrip_BloblessFrameTx_InMempoolForm_HasNoWrapper()
    {
        Transaction tx = CreateFrameTx();

        Transaction decoded = EncodeDecode(tx, RlpBehaviors.InMempoolForm);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.NetworkWrapper, Is.Null);
            Assert.That(decoded.Hash, Is.EqualTo(ConsensusHash(tx)));
        }
    }

    // Such a transaction would reach the blob pool with no sidecar to serve.
    [Test]
    public void Decode_BlobCarryingFrameTxWithoutWrapper_InMempoolForm_ThrowsRlpException()
    {
        Transaction tx = CreateBlobCarryingFrameTx(ProofVersion.V1, blobCount: 1);
        tx.NetworkWrapper = null;

        // The plain form is byte-identical to the consensus form.
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx, RlpBehaviors.SkipTypedWrapping);

        Assert.That(() =>
        {
            RlpReader reader = new(bytes);
            _txDecoder.Decode(ref reader, RlpBehaviors.InMempoolForm | RlpBehaviors.SkipTypedWrapping);
        }, Throws.InstanceOf<RlpReaderException>());

        // The same bytes stay a valid consensus form: only the mempool form requires the sidecar.
        RlpReader consensusReader = new(bytes);
        Transaction decoded = _txDecoder.Decode(ref consensusReader, RlpBehaviors.SkipTypedWrapping)!;
        Assert.That(decoded.BlobVersionedHashes, Is.EqualTo(tx.BlobVersionedHashes));
    }

    [Test]
    public void Decode_NetworkWrapperWithoutSidecar_ThrowsRlpException()
    {
        // A wrapper holding only the body leaves the reader at the end of the buffer, where the peek reads out of bounds.
        byte[] payload = TypedPayload(RlpTestHelper.EncodeSequence(new[] { FrameTxBody() }));

        void Decode()
        {
            RlpReader reader = new(payload);
            _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.InMempoolForm);
        }

        Assert.That(Decode, Throws.InstanceOf<RlpReaderException>());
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
        // The sender is mandatory: a frame transaction names its payer outright rather than recovering
        // it from an envelope signature, so — unlike `to` or a frame target — an empty field has no
        // "absent" meaning and must not decode to a null sender.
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

    /// <summary>A frame tuple built from raw mode and flag bytes, bypassing <see cref="TxFrame"/>.</summary>
    private static byte[] RawFrame(byte mode, byte flags) =>
        RlpTestHelper.EncodeSequence([
            Rlp.Encode(mode),
            Rlp.Encode(flags),
            Rlp.Encode(TestItem.AddressB.Bytes),
            RlpTestHelper.EncodeSequence(Rlp.Encode(1_000L), Rlp.Encode(0L)), // limits
            Rlp.Encode(0L),                                 // value
            Rlp.Encode(Array.Empty<byte>())]);              // data

    [Test]
    public void ComputeSigHash_UncommittedProofBytesChange_HashUnchanged([Values] bool zeroMsg)
    {
        byte msg = zeroMsg ? (byte)0x00 : (byte)0xab;
        Transaction first = CreateFrameTx(frames: [ProofFrame(msg, FilledBytes(65, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(msg, FilledBytes(65, 0x22)), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void ComputeSigHash_CommittedProofBytesChange_HashChanges()
    {
        Transaction first = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(65, 0x11), FrameFlags.ProofCommit), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(65, 0x22), FrameFlags.ProofCommit), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    /// <summary>The hash covers the claim and the proof's length, and the flags unchanged: <c>PROOF_READ_FLAG</c>
    /// alone does not commit to the proof bytes.</summary>
    [TestCase(65, 0x01, FrameFlags.None, TestName = "ComputeSigHash_ProofLengthChange_HashChanges")]
    [TestCase(64, 0x02, FrameFlags.None, TestName = "ComputeSigHash_ClaimChange_HashChanges")]
    [TestCase(64, 0x01, FrameFlags.ProofRead, TestName = "ComputeSigHash_FlagsChange_HashChanges")]
    public void ComputeSigHash_ElidedFieldChange_HashChanges(int proofLength, byte key, FrameFlags flags)
    {
        Transaction first = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(64, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(proofLength, 0x11), flags, key), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void ComputeSigHash_ReadableProofBytesChange_HashUnchanged()
    {
        Transaction first = CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x11), FrameFlags.ProofRead), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(0x00, FilledBytes(65, 0x22), FrameFlags.ProofRead), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    /// <summary>EIP-8141 § Signature Hash: a proof frame's <c>data</c> is hashed as the RLP list
    /// <c>[claim, len(proof)]</c>, or <c>[claim, len(proof), keccak(proof)]</c> for a committed proof.</summary>
    [TestCase(0, false)]
    [TestCase(65, false)]
    [TestCase(128, false)]
    [TestCase(65, true)]
    public void ElidedProofFrame_EncodesClaimLengthAndCommittedDigest(int proofLength, bool committed)
    {
        byte[] proof = FilledBytes(proofLength, 0x33);
        TxFrame frame = ProofFrame(0xab, proof, committed ? FrameFlags.ProofCommit : FrameFlags.None);
        TxFrame expectedFrame = Frame(FrameMode.Proof, frame.Flags, frame.Target, frame.ExecutionGasLimit);
        byte[] claim = frame.Data[..TxFrame.ClaimLength].ToArray();
        byte[][] elided = committed
            ? [Rlp.Encode(claim), Rlp.Encode((ulong)proofLength), Rlp.Encode(Keccak.Compute(proof).BytesToArray())]
            : [Rlp.Encode(claim), Rlp.Encode((ulong)proofLength)];
        byte[] expected = RlpTestHelper.EncodeSequence([
            Rlp.Encode((byte)FrameMode.Proof),
            Rlp.Encode((byte)frame.Flags),
            Rlp.Encode(frame.Target!.Bytes),
            RlpTestHelper.EncodeSequence(Rlp.Encode((long)expectedFrame.ExecutionGasLimit), Rlp.Encode(0L)),
            Rlp.Encode(0L),
            RlpTestHelper.EncodeSequence(elided)]);

        byte[] buffer = new byte[expected.Length];
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        TxFrameDecoder.Instance.Encode(ref writer, frame, FrameProofForm.Elided);

        Assert.That(buffer.AsSpan(0, writer.Length).ToArray(), Is.EqualTo(expected));
    }

    /// <summary>A block carries each proof frame without <c>PROOF_READ_FLAG</c> elided, keeping the claim, the proof's
    /// length and, for a committed proof, its digest; a readable proof stays inline.</summary>
    [Test]
    public void Decode_BlockForm_ElidesOnlyUnreadableProofs()
    {
        byte[] committedProof = FilledBytes(65, 0x33);
        Transaction tx = CreateSegregatedFrameTx(committedProof);

        Transaction decoded = EncodeDecode(tx);

        TxFrame[] frames = decoded.Frames!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames[0].IsProofStripped, Is.True);
            Assert.That(frames[0].ProofLength, Is.EqualTo(65));
            Assert.That(frames[0].DataLength, Is.EqualTo(tx.Frames![0].Data.Length));
            Assert.That(frames[0].Data, Is.SequenceEqualTo(tx.Frames![0].Data[..TxFrame.ClaimLength]));
            Assert.That(frames[0].StrippedProofDigest, Is.Null);
            Assert.That(frames[1].IsProofStripped, Is.False);
            Assert.That(frames[1].Data, Is.SequenceEqualTo(tx.Frames![1].Data));
            Assert.That(frames[2].IsProofStripped, Is.True);
            Assert.That(frames[2].StrippedProofDigest, Is.EqualTo(ValueKeccak.Compute(committedProof)));
            Assert.That(frames[3].IsProofStripped, Is.False);
        }
    }

    /// <summary>The transaction id is the hash of the block form, so it holds whether or not the proofs travel with
    /// the transaction, while the inline hash tells apart copies carrying different proofs.</summary>
    [Test]
    public void TransactionId_IsStableWhenProofsAreStripped_InlineHashIsNot()
    {
        Transaction tx = CreateSegregatedFrameTx(FilledBytes(65, 0x33));
        Transaction otherProof = CreateSegregatedFrameTx(FilledBytes(65, 0x33));
        otherProof.Frames![0] = ProofFrame(0x00, FilledBytes(65, 0x55));

        Transaction stripped = EncodeDecode(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stripped.Hash, Is.EqualTo(tx.CalculateHash()));
            Assert.That(otherProof.CalculateHash(), Is.EqualTo(tx.CalculateHash()));
            Assert.That(FrameTxSigHash.ComputeInlineHash(otherProof), Is.Not.EqualTo(FrameTxSigHash.ComputeInlineHash(tx)));
            Assert.That(FrameTxSigHash.ComputeInlineHash(tx), Is.Not.EqualTo(tx.CalculateHash().ValueHash256));
            Assert.That(() => FrameTxSigHash.ComputeInlineHash(stripped), Throws.InvalidOperationException);
        }
    }

    [Test]
    public void ElidedProof_KeepsTheIntrinsicGasOfTheFullTransaction()
    {
        Transaction tx = CreateSegregatedFrameTx(FilledBytes(65, 0x33));
        Transaction stripped = EncodeDecode(tx);

        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        bool computed = FrameTxValidation.TryCalculateGasBudget(tx, spec, out ulong intrinsic, out ulong floor, out ulong maxGas);
        bool strippedComputed = FrameTxValidation.TryCalculateGasBudget(stripped, spec, out ulong strippedIntrinsic, out ulong strippedFloor, out ulong strippedMaxGas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(computed && strippedComputed, Is.True);
            Assert.That((strippedIntrinsic, strippedFloor, strippedMaxGas), Is.EqualTo((intrinsic, floor, maxGas)));
        }
    }

    /// <summary>The pooled wrapper <c>[tx_payload, wrapper_version, proofs, blob_sidecar...]</c> carries the segregated
    /// proofs, which the decoder re-joins to their frames.</summary>
    [Test]
    public void Roundtrip_PooledWrapper_RejoinsTheSegregatedProofs([Values] bool withBlobs)
    {
        Transaction tx = CreateSegregatedFrameTx(FilledBytes(65, 0x33));
        if (withBlobs)
        {
            Transaction blobCarrying = CreateBlobCarryingFrameTx(ProofVersion.V1, blobCount: 1);
            tx.BlobVersionedHashes = blobCarrying.BlobVersionedHashes;
            tx.NetworkWrapper = blobCarrying.NetworkWrapper;
        }

        Transaction decoded = EncodeDecode(tx, RlpBehaviors.InMempoolForm);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxValidation.HasStrippedProof(decoded), Is.False);
            Assert.That(decoded.Hash, Is.EqualTo(tx.CalculateHash()));
            Assert.That((decoded.NetworkWrapper as ShardBlobNetworkWrapper)?.Blobs, Is.EqualTo((tx.NetworkWrapper as ShardBlobNetworkWrapper)?.Blobs));
            Assert.That((decoded.NetworkWrapper as ShardBlobNetworkWrapper)?.Proofs, Is.EqualTo((tx.NetworkWrapper as ShardBlobNetworkWrapper)?.Proofs));
            Assert.That(_txDecoder.GetLength(decoded, RlpBehaviors.InMempoolForm), Is.EqualTo(_txDecoder.GetLength(tx, RlpBehaviors.InMempoolForm)));
        }

        AssertFramesEqual(decoded.Frames!, tx.Frames!);
    }

    /// <summary>A transaction whose proofs were elided, as one read back from a block, has no proofs to wrap and keeps
    /// its plain form, which the mempool form refuses.</summary>
    [Test]
    public void Decode_InMempoolForm_PlainFormWithSegregatedProof_Throws()
    {
        Transaction stripped = EncodeDecode(CreateSegregatedFrameTx(FilledBytes(65, 0x33)));
        byte[] bytes = new byte[_txDecoder.GetLength(stripped, RlpBehaviors.InMempoolForm)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, stripped, RlpBehaviors.InMempoolForm);

        Assert.That(bytes, Is.EqualTo(_txDecoder.EncodeTx(stripped)));
        Assert.That(() =>
        {
            RlpReader reader = new(bytes);
            _txDecoder.Decode(ref reader, RlpBehaviors.InMempoolForm);
        }, Throws.InstanceOf<RlpReaderException>());
    }

    [TestCase(0, TestName = "Decode_PooledWrapper_MissingProof_Throws")]
    [TestCase(1, TestName = "Decode_PooledWrapper_ShortProof_Throws")]
    [TestCase(2, TestName = "Decode_PooledWrapper_ProofNotMatchingItsDigest_Throws")]
    [TestCase(3, TestName = "Decode_PooledWrapper_SurplusProof_Throws")]
    [TestCase(4, TestName = "Decode_PooledWrapper_UnknownVersion_Throws")]
    public void Decode_PooledWrapper_NotMatchingTheElidedFrames_Throws(int tamper)
    {
        byte[] committedProof = FilledBytes(65, 0x33);
        Transaction tx = CreateSegregatedFrameTx(committedProof);
        byte[] firstProof = tx.Frames![0].Proof.ToArray();
        byte[][] proofs = tamper switch
        {
            0 => [Rlp.Encode(firstProof)],
            1 => [Rlp.Encode(firstProof[..64]), Rlp.Encode(committedProof)],
            2 => [Rlp.Encode(firstProof), Rlp.Encode(FilledBytes(65, 0x34))],
            3 => [Rlp.Encode(firstProof), Rlp.Encode(committedProof), Rlp.Encode(firstProof)],
            _ => [Rlp.Encode(firstProof), Rlp.Encode(committedProof)],
        };
        byte[] payload = EncodeConsensusPayload(tx)[1..];
        byte[] wrapper = TypedPayload(RlpTestHelper.EncodeSequence(payload, Rlp.Encode(tamper == 4 ? 1 : 0), RlpTestHelper.EncodeSequence(proofs)));

        Assert.That(() =>
        {
            RlpReader reader = new(wrapper);
            _txDecoder.Decode(ref reader, RlpBehaviors.InMempoolForm | RlpBehaviors.SkipTypedWrapping);
        }, Throws.InstanceOf<RlpReaderException>());
    }

    /// <summary>The block form has one encoding per transaction, so its hash, the transaction id, is unique.</summary>
    [TestCase(FrameFlags.None, false, TestName = "Decode_BlockForm_UnreadableProofInline_Throws")]
    [TestCase(FrameFlags.ProofRead, true, TestName = "Decode_BlockForm_ReadableProofElided_Throws")]
    public void Decode_BlockForm_ProofNotInItsSegregatedForm_Throws(FrameFlags flags, bool elide)
    {
        TxFrame frame = ProofFrame(0x00, FilledBytes(65, 0x33), flags);
        Transaction tx = CreateFrameTx(frames: [frame, Frame()]);
        byte[] encodedFrame = EncodeFrame(frame, elide ? FrameProofForm.Elided : FrameProofForm.Inline);
        byte[] encodedFrames = RlpTestHelper.EncodeSequence(encodedFrame, EncodeFrame(tx.Frames![1], FrameProofForm.Inline));
        byte[] body = TypedPayload(FrameTxBody(nonce: Rlp.Encode(tx.Nonce), frames: encodedFrames));

        Assert.That(() =>
        {
            RlpReader reader = new(body);
            _txDecoder.Decode(ref reader, RlpBehaviors.SkipTypedWrapping);
        }, Throws.InstanceOf<RlpReaderException>());
    }

    [TestCase(FrameMode.Default, FrameFlags.None, false, TestName = "Decode_ElidedDataOnANonProofFrame_Throws")]
    [TestCase(FrameMode.Proof, FrameFlags.ProofCommit, false, TestName = "Decode_ElidedCommittedProofWithoutDigest_Throws")]
    [TestCase(FrameMode.Proof, FrameFlags.None, true, TestName = "Decode_ElidedUncommittedProofWithDigest_Throws")]
    public void Decode_MalformedElidedData_Throws(FrameMode mode, FrameFlags flags, bool withDigest)
    {
        byte[][] elided = withDigest
            ? [Rlp.Encode(new byte[TxFrame.ClaimLength]), Rlp.Encode(65UL), Rlp.Encode(new byte[32])]
            : [Rlp.Encode(new byte[TxFrame.ClaimLength]), Rlp.Encode(65UL)];
        byte[] frame = RlpTestHelper.EncodeSequence(
            Rlp.Encode((byte)mode),
            Rlp.Encode((byte)flags),
            Rlp.Encode(Eip8141Constants.Secp256k1VerifierAddress.Bytes),
            RlpTestHelper.EncodeSequence(Rlp.Encode(3_100L), Rlp.Encode(0L)),
            Rlp.Encode(0L),
            RlpTestHelper.EncodeSequence(elided));

        Assert.That(() => TxFrameDecoder.Instance.Decode(frame), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void Encode_ElidedProofInline_Throws()
    {
        TxFrame elided = ProofFrame(0x00, FilledBytes(65, 0x33)).Strip();

        Assert.That(() => EncodeFrame(elided, FrameProofForm.Inline), Throws.InvalidOperationException);
    }

    [Test]
    public void WithProof_ChecksTheElidedLengthAndDigest()
    {
        byte[] proof = FilledBytes(65, 0x33);
        TxFrame full = ProofFrame(0xab, proof, FrameFlags.ProofCommit);
        TxFrame elided = full.Strip();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(elided.WithProof(proof)!.Data, Is.SequenceEqualTo(full.Data));
            Assert.That(elided.WithProof(proof.AsSpan(1)), Is.Null);
            Assert.That(elided.WithProof(FilledBytes(65, 0x34)), Is.Null);
        }
    }

    private static byte[] EncodeFrame(TxFrame frame, FrameProofForm form)
    {
        byte[] buffer = new byte[1024];
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        TxFrameDecoder.Instance.Encode(ref writer, frame, form);
        return buffer[..writer.Length];
    }

    /// <summary>An uncommitted and a committed segregated proof frame around a readable one, then a default frame.</summary>
    private static Transaction CreateSegregatedFrameTx(byte[] committedProof) =>
        CreateFrameTx(frames:
        [
            ProofFrame(0x00, FilledBytes(65, 0x11)),
            ProofFrame(0x00, FilledBytes(40, 0x22), FrameFlags.ProofRead, key: 0x02),
            ProofFrame(0xab, committedProof, FrameFlags.ProofCommit, key: 0x03),
            Frame(),
        ]);

    /// <summary>The canonical signature hash is <c>keccak(0x06 || rlp(tx))</c> over the elided frame list.</summary>
    [Test]
    public void ComputeSigHash_IsTheHashOfTheElidedPayload()
    {
        byte[] proof = FilledBytes(65, 0x44);
        Transaction tx = CreateFrameTx(frames: [ProofFrame(0x00, proof), Frame()]);
        Transaction elided = CreateFrameTx(frames: [ProofFrame(0x00, []), Frame()]);
        FrameTxDecoder decoder = new();
        byte[] elidedEncoded = new byte[decoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping, forSigning: true)];
        RlpWriter writer = RlpWriter.ContentWriter(elidedEncoded);
        decoder.Encode(tx, ref writer, RlpBehaviors.SkipTypedWrapping, forSigning: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSigHash.ComputeValue(tx), Is.EqualTo(ValueKeccak.Compute(elidedEncoded)));
            Assert.That(FrameTxSigHash.ComputeValue(tx), Is.Not.EqualTo(FrameTxSigHash.ComputeInlineHash(tx)));
            Assert.That(FrameTxSigHash.ComputeValue(tx), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(elided)), "the proof length is committed");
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
        Transaction legacyKey = CreateFrameTx();
        legacyKey.NonceKeys = [UInt256.Zero];
        Transaction otherKey = CreateFrameTx();
        otherKey.NonceKeys = [1];

        using (Assert.EnterMultipleScope())
        {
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
            ProofFrame(0xab, FilledBytes(Eip8141Constants.P256ProofLength, 0x22), FrameFlags.ProofCommit | FrameFlags.ProofRead),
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

        yield return new TestCaseData(WithMaxFee(CreateFrameTx(), UInt256.MaxValue)).SetName("Roundtrip_MaxFeeAtTheUInt256Maximum");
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
    [TestCase(false, Eip8250Constants.MaxNonceSeq, 9, TestName = "MeasureNonceCalldata_PlainNonceAtMax_PricesTheSequence")]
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
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpLimitException>());
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames![0].Data.Length, Is.EqualTo(dataLength));
        }
    }

    [Test]
    public void Decode_DeclaredLengthOverrunsTheBuffer_ThrowsRlpException([Range(1, 4)] int overrun)
    {
        byte[] payload = EncodeConsensusPayload(CreateFrameTx());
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
        byte[] nonce = Rlp.Encode(0L);
        byte[] sender = Rlp.Encode(TestItem.AddressA.Bytes);

        yield return new TestCaseData(new[] { (byte)TxType.FrameTx }).SetName("Decode_TypeByteAlone_ThrowsTruncated");
        yield return new TestCaseData(new[] { (byte)TxType.FrameTx, Rlp.EmptyListByte })
            .SetName("Decode_EmptyPayloadList_ThrowsTruncated");
        yield return new TestCaseData(TypedPayload(RlpTestHelper.EncodeSequence([
                chainId, nonce, sender,
                RlpTestHelper.EncodeSequence(),                     // frames
                RlpTestHelper.EncodeSequence(Rlp.Encode(0L), Rlp.Encode(0L))]))) // fees; no blob_versioned_hashes
            .SetName("Decode_PayloadWithoutItsLastField_ThrowsTruncated");

        // The execution gas limit declares eight bytes and one follows it, so the input ends inside the frame.
        byte[] frameEndingInItsGasLimit = RlpTestHelper.EncodeSequence([
            Rlp.Encode((byte)FrameMode.Default),
            Rlp.Encode((byte)FrameFlags.None),
            Rlp.Encode(TestItem.AddressB.Bytes),
            RlpTestHelper.EncodeSequence([[0x88, 0x01]])]);  // limits
        yield return new TestCaseData(TypedPayload(RlpTestHelper.EncodeSequence([chainId, nonce, sender, RlpTestHelper.EncodeSequence([frameEndingInItsGasLimit])])))
            .SetName("Decode_InputEndingInsideAFrame_ThrowsTruncated");
    }

    private static Transaction DecodeConsensusPayload(byte[] payload, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(payload);
        return _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping | rlpBehaviors);
    }

    private static Transaction EncodeDecode(Transaction tx, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, rlpBehaviors)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx, rlpBehaviors);
        RlpReader reader = new(bytes);
        return _txDecoder.Decode(ref reader, rlpBehaviors)!;
    }

    // The consensus form ignores any network wrapper: keccak(type || rlp(tx_payload_body)).
    private static Hash256 ConsensusHash(Transaction tx) => Keccak.Compute(EncodeConsensusPayload(tx));

    private static byte[] EncodeConsensusPayload(Transaction tx)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx, RlpBehaviors.SkipTypedWrapping);
        return bytes;
    }

    private static Transaction CreateBlobCarryingFrameTx(ProofVersion version, int blobCount)
    {
        if (!KzgPolynomialCommitments.IsInitialized)
        {
            KzgPolynomialCommitments.InitializeAsync().Wait();
        }

        IBlobProofsManager proofsManager = IBlobProofsManager.For(version);
        byte[][] blobs = new byte[blobCount][];
        for (int i = 0; i < blobs.Length; i++)
        {
            blobs[i] = new byte[Ckzg.BytesPerBlob];
            blobs[i][0] = (byte)((i + 1) % 256);
        }

        ShardBlobNetworkWrapper wrapper = proofsManager.AllocateWrapper(blobs);
        proofsManager.ComputeProofsAndCommitments(wrapper);

        Transaction tx = CreateFrameTx();
        tx.BlobVersionedHashes = proofsManager.ComputeHashes(wrapper);
        tx.NetworkWrapper = wrapper;
        return tx;
    }

    private static void AssertFramesEqual(TxFrame[] actual, TxFrame[] expected)
    {
        Assert.That(actual.Length, Is.EqualTo(expected.Length));
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(actual[i].Mode, Is.EqualTo(expected[i].Mode), $"frame {i} mode");
                Assert.That(actual[i].Flags, Is.EqualTo(expected[i].Flags), $"frame {i} flags");
                Assert.That(actual[i].Target, Is.EqualTo(expected[i].Target), $"frame {i} target");
                Assert.That(actual[i].ExecutionGasLimit, Is.EqualTo(expected[i].ExecutionGasLimit), $"frame {i} execution gas limit");
                Assert.That(actual[i].StateGasLimit, Is.EqualTo(expected[i].StateGasLimit), $"frame {i} state gas limit");
                Assert.That(actual[i].Value, Is.EqualTo(expected[i].Value), $"frame {i} value");
                Assert.That(actual[i].Data, Is.SequenceEqualTo(expected[i].Data), $"frame {i} data");
                Assert.That(actual[i].IsProofStripped, Is.EqualTo(expected[i].IsProofStripped), $"frame {i} elision");
                Assert.That(actual[i].ProofLength, Is.EqualTo(expected[i].ProofLength), $"frame {i} proof length");
                Assert.That(actual[i].StrippedProofDigest, Is.EqualTo(expected[i].StrippedProofDigest), $"frame {i} proof digest");
            }
        }
    }

    private static Transaction CreateFrameTx(TxFrame[]? frames = null) =>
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
        byte[] data = new byte[TxFrame.ClaimLength + proof.Length];
        data[31] = key;
        data[63] = msg;
        proof.CopyTo(data, TxFrame.ClaimLength);
        return Frame(FrameMode.Proof, flags, Eip8141Constants.Secp256k1VerifierAddress, 3_100, data: data);
    }

    private static byte[] FilledBytes(int length, byte fill)
    {
        byte[] bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        return bytes;
    }
}
