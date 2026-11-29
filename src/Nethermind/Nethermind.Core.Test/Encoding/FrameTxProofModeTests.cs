// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Core.Test.Encoding;

[TestFixture]
public class FrameTxProofModeTests
{
    private static readonly TxDecoder _txDecoder = TxDecoder.Instance;

    [Test]
    public void Roundtrip_ProofWireFormat_HasNoSignatureListAndKeepsProofFrames()
    {
        Transaction tx = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x11)));

        Transaction decoded = EncodeDecode(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.FrameSignatures, Is.Null);
            Assert.That(decoded.Frames!.Length, Is.EqualTo(tx.Frames!.Length));
            Assert.That(decoded.Frames[0].Mode, Is.EqualTo(FrameMode.Proof));
            Assert.That(decoded.Frames[0].Target, Is.EqualTo(PrecompiledAddresses.Secp256k1Verifier));
            Assert.That(decoded.Frames[0].Data.ToArray(), Is.EqualTo(tx.Frames[0].Data.ToArray()));
            Assert.That(decoded.Frames[1].Mode, Is.EqualTo(FrameMode.Verify));
            Assert.That(decoded.SenderAddress, Is.EqualTo(tx.SenderAddress));
        }
    }

    [Test]
    public void Roundtrip_LegacySignatureList_StillDecodesWithEmptyList()
    {
        Transaction tx = CreateProofTx(ProofData(Key(0xaa), new byte[32], []));
        tx.Frames = [tx.Frames![1]];
        tx.FrameSignatures = [];

        Transaction decoded = EncodeDecode(tx);

        Assert.That(decoded.FrameSignatures, Is.Not.Null.And.Empty);
    }

    [Test]
    public void ComputeSigHash_ProofBytesChange_HashUnchanged()
    {
        Transaction first = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x11)));
        Transaction second = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x22)));

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void ComputeSigHash_ProofLengthChange_HashChanges()
    {
        Transaction first = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x11)));
        Transaction second = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(66, 0x11)));

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void ComputeSigHash_ProofKeyChange_HashChanges()
    {
        Transaction first = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x11)));
        Transaction second = CreateProofTx(ProofData(Key(0xbb), new byte[32], FilledBytes(65, 0x11)));

        Assert.That(FrameTxSigHash.ComputeValue(second), Is.Not.EqualTo(FrameTxSigHash.ComputeValue(first)));
    }

    [Test]
    public void IntrinsicGas_ProofBytes_PricedAsNonZeroWhateverTheirValue()
    {
        Transaction zeros = CreateProofTx(ProofData(Key(0xaa), new byte[32], new byte[65]));
        Transaction nonZeros = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x11)));
        Transaction longer = CreateProofTx(ProofData(Key(0xaa), new byte[32], new byte[66]));

        FrameTxValidation.TryCalculateGasBudget(zeros, Eip8141ProofPrototype.Instance, out ulong zerosGas, out _, out _);
        FrameTxValidation.TryCalculateGasBudget(nonZeros, Eip8141ProofPrototype.Instance, out ulong nonZerosGas, out _, out _);
        FrameTxValidation.TryCalculateGasBudget(longer, Eip8141ProofPrototype.Instance, out ulong longerGas, out _, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(zerosGas, Is.EqualTo(nonZerosGas));
            Assert.That(longerGas - zerosGas, Is.EqualTo(16UL));
        }
    }

    [Test]
    public void IntrinsicGas_ClaimBytes_KeepCalldataPricing()
    {
        Transaction zeroMsg = CreateProofTx(ProofData(Key(0xaa), new byte[32], []));
        Transaction nonZeroMsg = CreateProofTx(ProofData(Key(0xaa), FilledBytes(32, 0x11), []));

        FrameTxValidation.TryCalculateGasBudget(zeroMsg, Eip8141ProofPrototype.Instance, out ulong zeroMsgGas, out _, out _);
        FrameTxValidation.TryCalculateGasBudget(nonZeroMsg, Eip8141ProofPrototype.Instance, out ulong nonZeroMsgGas, out _, out _);

        Assert.That(nonZeroMsgGas - zeroMsgGas, Is.EqualTo(32UL * 12));
    }

    [TestCaseSource(nameof(WellFormedCases))]
    public void IsWellFormed_ProofModeRules_ReturnsExpectedError(Action<Transaction> mutate, bool proofEnabled, string? expectedError)
    {
        Transaction tx = CreateProofTx(ProofData(Key(0xaa), new byte[32], FilledBytes(65, 0x11)));
        mutate(tx);

        bool wellFormed = FrameTxValidation.IsWellFormed(tx, assertEnabled: true, proofEnabled, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wellFormed, Is.EqualTo(expectedError is null));
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    private static IEnumerable<TestCaseData> WellFormedCases()
    {
        static TestCaseData Case(string name, Action<Transaction> mutate, bool proofEnabled, string? expected) =>
            new TestCaseData(mutate, proofEnabled, expected).SetName($"IsWellFormed_Proof_{name}");

        yield return Case("ValidLeadingProofFrame", static _ => { }, true, null);
        yield return Case("ProofFrameBeforeFork_NotEnabled", static tx => tx.FrameSignatures = [], false, FrameTxValidation.ProofFrameNotEnabled);
        yield return Case("ProofFormatBeforeFork_NoProofFrames_Rejected",
            static tx => tx.Frames = [tx.Frames![1]], false, FrameTxValidation.MissingSignaturesBeforeProofMode);
        yield return Case("EmptySignatureListBeforeFork_NoProofFrames_Valid",
            static tx => { tx.Frames = [tx.Frames![1]]; tx.FrameSignatures = []; }, false, null);
        yield return Case("SignatureListAfterFork_Rejected", static tx => tx.FrameSignatures = [], true, FrameTxValidation.SignaturesWithProofMode);
        yield return Case("ProofFrameAfterVerify_NotLeading",
            static tx => tx.Frames = [tx.Frames![1], tx.Frames[0]], true, FrameTxValidation.ProofFrameNotLeading);
        yield return Case("TwoLeadingProofFrames_Valid",
            static tx => tx.Frames = [tx.Frames![0], tx.Frames[0], tx.Frames[1]], true, null);
        yield return Case("NonZeroFlags_Invalid",
            static tx => tx.Frames![0] = ProofFrame(tx.Frames[0].Data.ToArray(), flags: FrameFlags.ApproveExecution), true, FrameTxValidation.InvalidProofFrame);
        yield return Case("NonZeroStateGas_Invalid",
            static tx => tx.Frames![0] = ProofFrame(tx.Frames[0].Data.ToArray(), stateGasLimit: 1), true, FrameTxValidation.InvalidProofFrame);
        yield return Case("DataShorterThanClaim_TooShort",
            static tx => tx.Frames![0] = ProofFrame(new byte[63]), true, FrameTxValidation.ProofFrameDataTooShort);
        yield return Case("ZeroKey_Rejected",
            static tx => tx.Frames![0] = ProofFrame(new byte[64]), true, FrameTxValidation.ZeroProofKey);
        yield return Case("NonZeroValue_Invalid",
            static tx => tx.Frames![0] = new TxFrame(FrameMode.Proof, FrameFlags.None, PrecompiledAddresses.Secp256k1Verifier, 10_000, 0, UInt256.One, tx.Frames[0].Data.ToArray()),
            true, FrameTxValidation.ValueOutsideSenderMode);
        yield return Case("CommitFlagWithExplicitMsg_Valid",
            static tx => tx.Frames![0] = ProofFrame(ProofData(Key(0xaa), FilledBytes(32, 0x11), []), FrameFlags.ProofCommit), true, null);
        yield return Case("ReadFlagWithZeroMsg_Valid",
            static tx => tx.Frames![0] = ProofFrame(tx.Frames[0].Data.ToArray(), FrameFlags.ProofRead), true, null);
        yield return Case("CommitAndReadFlags_Valid",
            static tx => tx.Frames![0] = ProofFrame(ProofData(Key(0xaa), FilledBytes(32, 0x11), []), FrameFlags.ProofCommit | FrameFlags.ProofRead), true, null);
        yield return Case("CommitFlagWithZeroMsg_Rejected",
            static tx => tx.Frames![0] = ProofFrame(tx.Frames[0].Data.ToArray(), FrameFlags.ProofCommit), true, FrameTxValidation.CommittedProofWithZeroMsg);
        yield return Case("ReservedFlagBit_Invalid",
            static tx => tx.Frames![0] = ProofFrame(tx.Frames[0].Data.ToArray(), (FrameFlags)0x20), true, FrameTxValidation.InvalidProofFrame);
        yield return Case("AtomicBatchFlag_Invalid",
            static tx => tx.Frames![0] = ProofFrame(tx.Frames[0].Data.ToArray(), FrameFlags.AtomicBatch), true, FrameTxValidation.InvalidProofFrame);
        yield return Case("CommitFlagOnVerifyFrame_Invalid",
            static tx => tx.Frames![1] = new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment | FrameFlags.ProofCommit, null, 100_000, 0, UInt256.Zero, Array.Empty<byte>()), true, FrameTxValidation.InvalidFlags);
        yield return Case("ReadFlagOnSenderFrame_Invalid",
            static tx => tx.Frames![1] = new TxFrame(FrameMode.Sender, FrameFlags.ProofRead, null, 100_000, 0, UInt256.Zero, Array.Empty<byte>()), true, FrameTxValidation.InvalidFlags);
        yield return Case("ExactClaimWithEmptyProof_Valid",
            static tx => tx.Frames![0] = ProofFrame(ProofData(Key(0xaa), new byte[32], [])), true, null);
    }

    private static Transaction CreateProofTx(byte[] proofData)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 7,
            SenderAddress = TestItem.AddressA,
            Frames =
            [
                ProofFrame(proofData),
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, null, 100_000, 0, UInt256.Zero, Array.Empty<byte>()),
            ],
            FrameSignatures = null,
            GasPrice = 1.GWei,
        };
        tx.MaxFee = 3.GWei;
        tx.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(tx.MaxFee, FrameTxValidation.TotalGasLimit(tx.Frames));
        return tx;
    }

    private static TxFrame ProofFrame(byte[] data, FrameFlags flags = FrameFlags.None, ulong stateGasLimit = 0) =>
        new(FrameMode.Proof, flags, PrecompiledAddresses.Secp256k1Verifier, 10_000, stateGasLimit, UInt256.Zero, data);

    private static byte[] ProofData(byte[] key, byte[] msg, byte[] proof) => Bytes.Concat(key, msg, proof);

    private static byte[] Key(byte fill)
    {
        byte[] key = new byte[32];
        key[31] = fill;
        return key;
    }

    private static byte[] FilledBytes(int length, byte fill)
    {
        byte[] bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        return bytes;
    }

    private static Transaction EncodeDecode(Transaction tx)
    {
        byte[] bytes = new byte[_txDecoder.GetLength(tx, RlpBehaviors.None)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        _txDecoder.Encode(ref writer, tx, RlpBehaviors.None);
        RlpReader reader = new(bytes);
        return _txDecoder.Decode(ref reader, RlpBehaviors.None)!;
    }
}
