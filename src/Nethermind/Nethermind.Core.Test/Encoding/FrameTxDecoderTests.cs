// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

/// <summary>
/// Round-trips of the EIP-8141 frame transaction, whose EIP-2718 payload is the SSZ <c>Transaction</c> of EIPs#12845,
/// and the <c>compute_sig_hash</c> elision rule.
/// The generic transaction comparer does not cover frame fields, so they are asserted explicitly.
/// </summary>
[TestFixture]
public class FrameTxDecoderTests
{
    private const int BlobVersionedHashesDecodeCap = ShardBlobNetworkWrapperRlp.BlobCountLimit;
    private const int FrameDataDecodeCap = 30 * 1024 * 1024;
    private const int ProofsOffsetIndex = 1 + 4;
    private const int PayloadBodyIndex = 1 + 8 + 1;
    private const string Malformed = "Invalid FrameTx SSZ encoding";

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

        AssertFramesEqual(decoded.Frames!, tx.Frames!);
    }

    [Test]
    public void Decode_PayloadWithTrailingByte_Throws()
    {
        byte[] payload = [.. EncodeConsensusPayload(CreateFrameTx()), 0x00];

        Assert.That(() => DecodeConsensusPayload(payload), Throws.InstanceOf<RlpReaderException>().With.Message.Contains(Malformed));
    }

    /// <summary>A mode or flag byte outside the defined set decodes verbatim and is refused by the stateless
    /// check, not by the decoder.</summary>
    [TestCase((byte)7, (byte)0, FrameTxValidation.InvalidMode, TestName = "Decode_FrameModeAboveTheDefinedRange_DecodesAndFailsValidation")]
    [TestCase((byte)1, (byte)8, FrameTxValidation.InvalidFlags, TestName = "Decode_FrameFlagsWithAnUndefinedBit_DecodesAndFailsValidation")]
    public void Decode_FrameCarryingAnUndefinedWireValue_DecodesButFailsValidation(byte mode, byte flags, string expectedError)
    {
        Transaction decoded = EncodeDecode(CreateFrameTx(frames: [Frame((FrameMode)mode, (FrameFlags)flags, TestItem.AddressB, 1_000)]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That((byte)decoded.Frames![0].Mode, Is.EqualTo(mode), "the decoder silently normalized the mode");
            Assert.That((byte)decoded.Frames[0].Flags, Is.EqualTo(flags), "the decoder silently normalized the flags");
            Assert.That(FrameTxValidation.IsWellFormed(decoded, assertEnabled: true, out string? error), Is.False);
            Assert.That(error, Is.EqualTo(expectedError));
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
    [TestCase(64, 0x01, FrameFlags.ApprovePayment, TestName = "ComputeSigHash_FlagsChange_HashChanges")]
    public void ComputeSigHash_ElidedFieldChange_HashChanges(int proofLength, byte key, FrameFlags flags)
    {
        Transaction first = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(64, 0x11)), Frame()]);
        Transaction second = CreateFrameTx(frames: [ProofFrame(0xab, FilledBytes(proofLength, 0x11), flags, key), Frame()]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void ComputeSigHash_FrameFieldChanges_HashChanges()
    {
        Transaction first = CreateFrameTx(frames: [Frame(gasLimit: 100_000)]);
        Transaction second = CreateFrameTx(frames: [Frame(gasLimit: 100_001)]);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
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
            ProofFrame(0xab, FilledBytes(Eip8141Constants.P256ProofLength, 0x22)),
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

    [Test]
    public void Encode_FeeFields_WritesMaxFeeThenPriorityFee()
    {
        Transaction tx = WithMaxFee(CreateFrameTx(), 11);
        tx.GasPrice = 22;

        byte[] payload = EncodeConsensusPayload(tx);
        Transaction decoded = DecodeConsensusPayload(payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(new UInt256(payload.AsSpan(PayloadBodyIndex + 68, 32)), Is.EqualTo((UInt256)11), "max_fee");
            Assert.That(new UInt256(payload.AsSpan(PayloadBodyIndex + 100, 32)), Is.EqualTo((UInt256)22), "max_priority_fee_per_gas");
            Assert.That(decoded.MaxFee, Is.EqualTo((UInt256)11));
            Assert.That(decoded.GasPrice, Is.EqualTo((UInt256)22));
            Assert.That(decoded.MaxFeePerBlobGas, Is.Null);
        }
    }

    [Test]
    public void ComputeSigHash_MaxFeeChanges_HashChanges()
    {
        Transaction first = WithMaxFee(CreateFrameTx(), 7);
        Transaction second = WithMaxFee(CreateFrameTx(), 8);

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void Decode_NonceKeysOfAPartialWord_Throws()
    {
        Transaction keyed = CreateFrameTx();
        keyed.NonceKeys = [1];
        byte[] payload = EncodeConsensusPayload(keyed);
        Span<byte> framesOffset = payload.AsSpan(PayloadBodyIndex + 64, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(framesOffset, BinaryPrimitives.ReadUInt32LittleEndian(framesOffset) + 1);

        Assert.That(() => DecodeConsensusPayload(payload), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("nonce keys"));
    }

    // Public, and reachable with an unbounded key set from a transaction built field by field over RPC: a
    // dynamic stackalloc past the bound would be an uncatchable stack overflow rather than a rejection.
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
            Assert.That(() => EncodeDecode(keyed), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("exceed"));
        }
        else
        {
            Assert.That(EncodeDecode(keyed).NonceKeys, Is.EqualTo(keys));
        }
    }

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
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("exceed"));
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames!.Length, Is.EqualTo(frameCount));
        }
    }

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
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("exceed"));
        }
        else
        {
            Assert.That(EncodeDecode(tx).BlobVersionedHashes!.Length, Is.EqualTo(hashCount));
        }
    }

    [Test]
    public void Decode_ChainIdAtTwoToThe64_ThrowsRatherThanTruncatingToU64()
    {
        byte[] payload = EncodeConsensusPayload(CreateFrameTx());
        payload[PayloadBodyIndex + 8] = 0x01;

        Assert.That(() => DecodeConsensusPayload(payload),
            Throws.InstanceOf<RlpReaderException>().With.Message.Contains("chain id exceeds uint64"));
    }


    [TestCase(FrameDataDecodeCap, false)]
    [TestCase(FrameDataDecodeCap + 1, true)]
    public void Decode_BoundsTheFrameDataLength(int dataLength, bool rejected)
    {
        Transaction tx = CreateFrameTx(frames: [Frame(data: new byte[dataLength])]);

        if (rejected)
        {
            Assert.That(() => EncodeDecode(tx), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("exceed"));
        }
        else
        {
            Assert.That(EncodeDecode(tx).Frames![0].Data.Length, Is.EqualTo(dataLength));
        }
    }

    [Test]
    public void Decode_ProofsOffsetOverrunsTheBuffer_Throws([Range(1, 4)] int overrun)
    {
        byte[] payload = EncodeConsensusPayload(CreateFrameTx());
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(ProofsOffsetIndex), (uint)(payload.Length - 1 + overrun));

        Assert.That(() => DecodeConsensusPayload(payload), Throws.InstanceOf<RlpReaderException>().With.Message.Contains("proofs offset"));
    }

    [TestCaseSource(nameof(TruncatedPayloadCases))]
    public void Decode_InputEndingBeforeThePayloadDoes_ThrowsMalformed(byte[] payload) =>
        Assert.That(() => DecodeConsensusPayload(payload), Throws.InstanceOf<RlpReaderException>().With.Message.Contains(Malformed));

    private static IEnumerable<TestCaseData> TruncatedPayloadCases()
    {
        byte[] payload = EncodeConsensusPayload(CreateFrameTx());

        yield return new TestCaseData(new[] { (byte)TxType.FrameTx }).SetName("Decode_TypeByteAlone_ThrowsMalformed");
        yield return new TestCaseData(payload[..ProofsOffsetIndex]).SetName("Decode_InputEndingInsideTheOffsets_ThrowsMalformed");
        yield return new TestCaseData(payload[..(PayloadBodyIndex + 100)]).SetName("Decode_InputEndingInsideThePayload_ThrowsMalformed");
        yield return new TestCaseData(payload[..^1]).SetName("Decode_InputEndingInsideAFrame_ThrowsMalformed");
    }


    private static Transaction DecodeConsensusPayload(byte[] payload, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(payload);
        return _txDecoder.DecodeGuardNotNull(ref reader, RlpBehaviors.SkipTypedWrapping | rlpBehaviors);
    }

    private static Transaction EncodeDecode(Transaction tx)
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