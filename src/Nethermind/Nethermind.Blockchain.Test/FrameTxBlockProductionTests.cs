// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Autofac;
using Ethereum.PostQuantum;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

/// <summary>EIP-8141 frame transactions through the real block-production executor, and the produced
/// block back through the real validation executor.</summary>
/// <remarks>The per-transaction properties are pinned elsewhere; what these cover is that production
/// selects, executes and accounts for a frame transaction the same way validation later re-derives it.</remarks>
[TestFixture]
public class FrameTxBlockProductionTests
{
    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Observer = TestItem.AddressB;
    private static readonly Address SecondObserver = TestItem.AddressC;
    private static readonly Address NeverApproves = TestItem.AddressD;
    /// <summary>A funded account without code, so its VERIFY frames run the default code.</summary>
    private static readonly PrivateKey DefaultCodeSigner = TestItem.PrivateKeyE;

    private static readonly Hash256 FirstTopic = TestItem.KeccakA;
    private static readonly Hash256 SecondTopic = TestItem.KeccakB;
    private static readonly Hash256 UnusedTopic = TestItem.KeccakF;

    private static readonly byte[] EmitFirstTopic = LogCode(FirstTopic);
    private static readonly byte[] EmitSecondTopic = LogCode(SecondTopic);
    private static readonly byte[] WriteFreshSlot =
        Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
    // EIP-8038 refunds the write when a slot is restored to its original value, and credits the fresh
    // slot's state gas back in-frame, so this scenario refunds without moving the state dimension.
    private static readonly byte[] WriteThenRestoreSlot = Prepare.EvmCode
        .PushData(1).PushData(0).Op(Instruction.SSTORE)
        .PushData(0).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
    private static readonly byte[] Inert = Prepare.EvmCode.Op(Instruction.STOP).Done;
    // Burns the whole verify budget without ever reaching APPROVE, so the transaction can never pay.
    private static readonly byte[] SpinForever =
        Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done;

    /// <summary>A frame transaction whose validation prefix never approves is dropped by the producer
    /// rather than sealed, and the block produced alongside a payable one replays under validation.</summary>
    /// <remarks>Production skips a failing transaction where validation throws on it, so a producer that
    /// sealed the unpayable one would emit a block no node could accept.</remarks>
    [Test]
    public void A_frame_transaction_that_never_approves_is_dropped_and_the_produced_block_still_replays()
    {
        Transaction frameTx = FrameTx(Sender,
            SelfApprove(),
            new TxFrame(FrameMode.Sender, 0, Observer, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));
        Transaction unpayable = FrameTx(NeverApproves, SelfApprove());

        Produced produced = Produce([unpayable, frameTx], (Observer, EmitFirstTopic));

        Assert.That(produced.Block.Transactions.Length, Is.EqualTo(1), "the producer sealed the unpayable frame transaction");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.Block.Transactions[0].Hash, Is.EqualTo(frameTx.Hash));
            Assert.That(produced.Receipts, Has.Length.EqualTo(1));
        }
        TxReceipt producedReceipt = produced.Receipts[0];

        // Without these the comparison below could hold over two identically empty runs.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(producedReceipt.StatusCode, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(producedReceipt.Logs, Has.Length.EqualTo(1), "the SENDER frame's log must reach the produced receipt");
            Assert.That(producedReceipt.FrameReceipts, Has.Length.EqualTo(2));
        }

        (TxReceipt[] validated, BlockHeader replayedHeader) = Validate(produced);

        Assert.That(validated, Has.Length.EqualTo(1));
        TxReceipt validatedReceipt = validated[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(validatedReceipt.StatusCode, Is.EqualTo(producedReceipt.StatusCode));
            Assert.That(validatedReceipt.GasUsed, Is.EqualTo(producedReceipt.GasUsed));
            Assert.That(validatedReceipt.GasUsedTotal, Is.EqualTo(producedReceipt.GasUsedTotal));
            Assert.That(validatedReceipt.Payer, Is.EqualTo(producedReceipt.Payer));
            Assert.That(validatedReceipt.Logs!.Length, Is.EqualTo(producedReceipt.Logs!.Length));
            Assert.That(ReceiptsRoot(validated), Is.EqualTo(ReceiptsRoot(produced.Receipts)));
            // The header's two-dimensional total is production-specific, so a validating node must
            // re-derive the same figure from the sealed transactions alone.
            Assert.That(replayedHeader.GasUsed, Is.EqualTo(produced.Block.Header.GasUsed));
            // The header must commit to what survived selection, not to what was offered.
            Assert.That(produced.Block.Header.TxRoot, Is.EqualTo(TxTrie.CalculateRoot(produced.Block.Transactions)));
        }
    }

    [Test]
    public void Produced_state_and_receipts_match_validation_after_skipping_a_candidate()
    {
        Transaction first = FrameTx(SelfApprove(),
            new TxFrame(FrameMode.Sender, 0, Observer, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));
        Transaction skipped = FrameTx(NeverApproves, SelfApprove());
        Transaction last = WithNonce(FrameTx(SelfApprove()), 1);

        Produced produced = Produce([first, skipped, last], (Observer, WriteFreshSlot));
        (TxReceipt[] receipts, BlockHeader header) = Validate(produced);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.Block.Transactions.Select(static tx => tx.Hash), Is.EqualTo(new[] { first.Hash, last.Hash }));
            Assert.That(produced.AcceptedStateSnapshots, Is.EqualTo(new[] { Snapshot.EmptyPosition, Snapshot.EmptyPosition }));
            Assert.That(produced.Block.Header.StateRoot, Is.Not.Null);
            Assert.That(header.StateRoot, Is.EqualTo(produced.Block.Header.StateRoot));
            Assert.That(receipts, Has.Length.EqualTo(2));
            Assert.That(ReceiptsRoot(receipts), Is.EqualTo(ReceiptsRoot(produced.Receipts)));
        }
    }

    /// <summary>The <see href="https://eips.ethereum.org/EIPS/eip-8037">EIP-8037</see> block totals a
    /// producer carries must charge a frame transaction's state growth to the state dimension and
    /// nowhere else.</summary>
    /// <remarks>Per <see href="https://eips.ethereum.org/EIPS/eip-7778">EIP-7778</see> the block's
    /// execution dimension is accounted before the EIP-3529 refund, so the refund lowers the payer's
    /// charge and the post-refund receipt total without freeing block capacity; the refunding case pins
    /// that the block totals stay gross of the refund while the receipt nets it.</remarks>
    [TestCase(StateScenario.None, 0UL, false, TestName = "A frame transaction that grows no state moves no state total")]
    [TestCase(StateScenario.FreshSlot, (ulong)GasCostOf.SSetState, false, TestName = "A fresh slot's growth charge lands in the block state total")]
    [TestCase(StateScenario.RestoredSlot, 0UL, true, TestName = "A refunding frame transaction keeps the block totals pre-refund while the receipt nets the refund")]
    public void Produced_block_totals_carry_the_state_dimension_of_a_frame_transaction(
        StateScenario scenario, ulong expectedStateGas, bool expectsRefund)
    {
        Transaction frameTx = FrameTx(
            SelfApprove(),
            new TxFrame(FrameMode.Sender, 0, Observer, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));

        byte[] observerCode = scenario switch
        {
            StateScenario.FreshSlot => WriteFreshSlot,
            StateScenario.RestoredSlot => WriteThenRestoreSlot,
            _ => Inert,
        };
        Produced produced = Produce([frameTx], (Observer, observerCode));

        Assert.That(produced.Block.Transactions, Has.Length.EqualTo(1), "the producer skipped the frame transaction");
        TxReceipt receipt = produced.Receipts[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.StateGas, Is.EqualTo(expectedStateGas));
            // The payer owes what the frames burned, less the one refund the transaction nets; charging
            // the state dimension on top of the execution one instead would bill the block twice.
            ulong grossGas = GrossFrameGas(frameTx, receipt);
            Assert.That(receipt.GasUsedTotal, expectsRefund ? Is.LessThan(grossGas) : Is.EqualTo(grossGas));
            // EIP-7778: the block's execution dimension stays gross of the refund, so the two block
            // accumulators sum to the pre-refund gross, not the post-refund total the receipt settles on.
            Assert.That(produced.ExecutionGas + produced.StateGas, Is.EqualTo(grossGas));
            // Both dimensions share the block limit, so the header carries whichever bound is tighter.
            Assert.That(produced.Block.Header.GasUsed, Is.EqualTo(Math.Max(produced.ExecutionGas, produced.StateGas)));
        }
    }

    /// <summary>A produced frame transaction's receipt blooms over every frame's logs, not just one.</summary>
    [Test]
    public void Produced_frame_transaction_receipt_blooms_over_every_frames_logs()
    {
        Transaction frameTx = FrameTx(
            SelfApprove(),
            new TxFrame(FrameMode.Sender, 0, Observer, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Sender, 0, SecondObserver, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));

        Produced produced = Produce([frameTx], (Observer, EmitFirstTopic), (SecondObserver, EmitSecondTopic));

        Assert.That(produced.Block.Transactions, Has.Length.EqualTo(1), "the producer skipped the frame transaction");
        TxReceipt receipt = produced.Receipts[0];
        Assert.That(receipt.FrameReceipts, Has.Length.EqualTo(3));

        Bloom bloom = receipt.CalculateBloom();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.Logs, Has.Length.EqualTo(2), "the receipt logs must be the union across frames");
            Assert.That(receipt.Logs![0].Topics[0], Is.EqualTo(FirstTopic), "frame order must survive into the union");
            Assert.That(receipt.Logs[1].Topics[0], Is.EqualTo(SecondTopic));
            Assert.That(bloom.Matches(FirstTopic), Is.True);
            Assert.That(bloom.Matches(SecondTopic), Is.True, "a bloom over only the first frame would still pass the check above");
            Assert.That(bloom.Matches(UnusedTopic), Is.False, "a saturated bloom would match everything");
        }
    }

    /// <summary>An EIP-8272 root written through <c>RECENT_ROOT_ADDRESS</c> verifies in a later slot's block through a
    /// <c>recent_root_verify</c> frame, and a tuple naming another root makes the block invalid.</summary>
    [Test]
    public void A_recent_root_written_in_one_block_is_verified_by_a_verify_frame_in_the_next()
    {
        const ulong writeSlot = 7_000;
        ValueHash256 salt = TestItem.KeccakC.ValueHash256;
        ValueHash256 root = TestItem.KeccakD.ValueHash256;
        byte[] writeData = [.. salt.Bytes, .. root.Bytes];
        using Chain chain = new((Eip8272Constants.RecentRootAddress, Eip8272Constants.RecentRootCode.ToArray()));

        Transaction write = FrameTx(SelfApprove(),
            new TxFrame(FrameMode.Sender, 0, Eip8272Constants.RecentRootAddress, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, writeData));
        ProcessBlock(chain, writeSlot, write);

        ValueHash256 sourceId = RecentRootStore.SourceId(Sender, salt);
        Transaction verify = WithNonce(FrameTx(FrameTxTestFrames.RecentRootVerify(100_000, (sourceId, writeSlot, root)), SelfApprove()), 1);
        Transaction mismatched = WithNonce(FrameTx(FrameTxTestFrames.RecentRootVerify(100_000, (sourceId, writeSlot, salt)), SelfApprove()), 2);

        TxReceipt[] verified = ProcessBlock(chain, writeSlot + 1, verify);
        InvalidTransactionException invalid = Assert.Throws<InvalidTransactionException>(() => ProcessBlock(chain, writeSlot + 1, mismatched))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verified[0].StatusCode, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(invalid.Message, Does.Contain("VERIFY frame reverted"));
        }
    }

    /// <summary>A default-code frame transaction approved on a leading secp256k1 proof frame is sealed by the producer
    /// and replays under validation; one whose proof does not prove its claim is dropped, and a block carrying it is
    /// invalid.</summary>
    [Test]
    public void A_default_code_frame_transaction_proven_by_a_secp256k1_proof_frame_is_produced_and_replays([Values] bool tampered)
    {
        Address signer = DefaultCodeSigner.Address;
        Transaction frameTx = FrameTx(signer,
            FrameTxTestFrames.Secp256k1Proof(signer),
            FrameTxTestFrames.SelfVerify(),
            new TxFrame(FrameMode.Sender, 0, Observer, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));
        FrameTxTestFrames.SignSecp256k1(frameTx, DefaultCodeSigner);
        if (tampered)
        {
            TxFrame proof = frameTx.Frames![0];
            byte[] data = proof.Data.ToArray();
            data[^1] ^= 1;
            frameTx.Frames[0] = new TxFrame(proof.Mode, proof.Flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, data);
        }
        frameTx.Hash = frameTx.CalculateHash();

        Produced produced = Produce([frameTx], (Observer, EmitFirstTopic));

        if (tampered)
        {
            Assert.That(produced.Block.Transactions, Is.Empty, "the producer sealed a transaction whose proof does not hold");
            Produced offered = produced with { Block = new Block(ProductionHeader(), [frameTx], []) };
            Assert.That(() => Validate(offered), Throws.InstanceOf<InvalidTransactionException>()
                .With.Message.Contains(FrameTxValidation.ProofClaimDoesNotHold));
            return;
        }

        Assert.That(produced.Block.Transactions, Has.Length.EqualTo(1), "the producer skipped the proven frame transaction");
        (TxReceipt[] validated, _) = Validate(produced);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.Receipts[0].StatusCode, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(produced.Receipts[0].Payer, Is.EqualTo(signer));
            Assert.That(produced.Receipts[0].FrameReceipts, Has.Length.EqualTo(3));
            Assert.That(produced.Receipts[0].FrameReceipts!.All(static r => r.Status == TxFrameReceipt.StatusSuccess), Is.True);
            Assert.That(ReceiptsRoot(validated), Is.EqualTo(ReceiptsRoot(produced.Receipts)));
        }
    }

    /// <summary>The node's leanSPHINCS protocol verifier accepts a real witness and rejects a tampered one.</summary>
    [Test]
    public void LeanSphincs_claim_is_verified_by_the_native_verifier([Values] bool tampered)
    {
        using SphincsSecretKey key = SphincsSecretKey.FromSeed(TestItem.KeccakA.BytesToArray());
        byte[] message = [.. TestItem.KeccakB.Bytes, .. TestItem.KeccakC.Bytes[..8]];
        byte[] publicKey = key.GetPublicKey();
        byte[] signature = key.Sign(message);
        if (tampered) signature[^1] ^= 1;

        Result<byte[]> result = LeanSphincsProtocolVerifier.Instance.Run(
            FrameTxTestFrames.ProofData(publicKey, message, signature), Eip8141Prototype.Instance);

        Assert.That(result.IsError, Is.EqualTo(tampered), result.Error);
    }

    /// <summary>EIP-8141 § Test Cases <c>mixed-signatures</c>: a SECP256K1 claim and a leanSPHINCS claim over the 40-byte signature hash.</summary>
    [Test]
    public void Mixed_signatures_vector_claims_are_verified_by_the_native_verifiers([Values] bool tampered)
    {
        byte[] raw = Bytes.FromHexString(MixedSignaturesVector);
        if (tampered) raw[^200] ^= 1;
        Transaction tx = TxDecoder.Instance.Decode(raw, RlpBehaviors.SkipTypedWrapping)!;
        byte[] wide = new byte[FrameTxSigHash.WideLength];
        FrameTxSigHash.Compute(tx, wide);

        bool holds = FrameTxProofVerifier.VerifyProtocolVerifierClaims(tx, Eip8141Prototype.Instance, preempt: null, out _, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wide, Is.EqualTo(Bytes.FromHexString("0xfe7d6b7bc105a665ac56ee863ba03f4baebf95e1c7da10542800d2ea61914d272d57779211155b66")));
            Assert.That(FrameTxHash.ComputeFullHash(tx), tampered ? Is.Not.EqualTo(MixedSignaturesPayloadHash) : Is.EqualTo(MixedSignaturesPayloadHash));
            Assert.That(tx.CalculateHash(), Is.EqualTo(MixedSignaturesTxHash));
            Assert.That(holds, Is.EqualTo(!tampered), error);
        }
    }

    private static readonly Hash256 MixedSignaturesTxHash = new("0xfe7d6b7bc105a665ac56ee863ba03f4baebf95e1c7da10542800d2ea61914d27");

    private static readonly Hash256 MixedSignaturesPayloadHash = new("0x95df9b0d5f7ca95abaaf9881e40155d265aaddf852d2a9a5e29b1b3085405061");

    private const string MixedSignaturesVector = "0x06f91be401c007941111111111111111111111111111111111111111f91bb9f8a203809400000000000000000000000000000000000081a1c4820c1c8080b88320200000000000000000000000007e5f4552091a69125d5dfcb7b8c2659029395bdf0000000000000000000000000000000000000000000000000000000000000000002ab6665dadb45bbdb10f3c2ffde3d4f37795fea327a97268c2d48d05b0ab13e045c79b54bfa3ab0d968f50577ed936c254fe6440fadb3eebbce43879a19bb007f91ae603809400000000000000000000000000000000000081a3c4825c308080b91ac628287738fcd7f59fb18e3bbc9fd651c118d08f24fa60061fe4e5792cf79cf3fd4b17397b1206a7a180c2000000000000000000000000000000000000000000000000000000000000000000000000000000003d9a5725d3ce7fb6c527d642004101a8405d5f0a10f3fb4afe7ccb271e5e0ab78a4891134db8a64e6578ac2123afd21180c8d2330f054369d3c1646e78fe8162dc9d2cbbf34fd9b224d46a6b888914d45ad210739ac36eac430ef11a321d9658617cf20d59a35b4ac8a856bd5047d96a75dc1715be7de3ed3c36289762569a837d368fb6acb66904acf65f3a55c7bfcfc64b2257178ff1aaf35a80e72a6197d0321fe7d4d152068daaec92cdb2bff090d5aa87f3ecf848c289e9f7c26b36e3890259b2f1604175a4f42c700535bf80f3a8241db4a3633ccee40418bda0438a55656132cd5c15ef2626076e199de42c99356d2eeb26bde940592261ce5f83fb5e9161d6f63f2c700d209efe3aff0cb543ae9f461c34b9920adf4b190b1a37d1124864d8230e8a096e433dd0659d2ae7213aa6e1dba0a671fa7ab132b23cc09fd58922a2352ee5b2bd2ab146669ad3a5ad5c24bc2778ba2708849688fa4f168d1dac225fba05b5d64de0e77b9a5f9919c93f8ebb81e32932f8803b0298b8e2c563a8f053b4d3243ca42fe7f67afdf73461bf9f2d8dce295400846e49f853711baae37d7dd6c9f51ab4f12aff470d5ea541f106bb860d596a28df3a3f99cabf78defb0e341f8380a75db17a7a64fd785e2508e2dbb0cb9980b30c1db30a49dcaf99f9af88fc93ddfda8141ebdf55ddedada369a60738df2e19cf8a9d5219d70c0f1ab3f4a271ada84c1eedb7a5da7b7b30051442339e0c16138c9cec69939acbe5a0a6995cb79c036f61f8cb4fb973b9a9b83f402558fb1d324bde272b18efa283beb6065264416712b42babff936ae14f5f351c3187e486aaebf48bddeef631e33e8ce8c1fd23f8d31464b7cd4b15d34c6b80d478ccc6cf92dac3e332a404881dcb88cd5274e59e7c5924ca3584b2c0980c67e4b30fe364f211fbc1e10a8f2c68ef8bea50738b3dbf460db75ea0865281d717b533e9fdb3221a663040a4caa14bbcbbff71d0a5d157da33eb14bda4d4cc99058e2011e0213a6040003e473a8be05ef782664fe6587f46330dd7f4383b79e5d3bbdc842727b92fde8f12e038632a55cf2ef0661fa5d22e61cc6b691e6d6448cb9c740548ceaea6a477e8dcbf4e02cdad055d19d899f535512fe8840a51b8125c9015d0fe6b2a59f20986c0b164d6072110579851275d5cf3812b44c0bb39b19f118e1d0f8623d380cc5aab3fb765dd05375692ae0ae8037d1ed3e06e38a97b96168537597fcf2b991d852146b1f21cb3f21f08b4223a221c822126fa407b5cf0767c5f2fbd3b86e736e456d0c5e81652be0dd5b9975ecb7dbb799c46ae0dd0efe9d3b14ff3c538bc4f48cefb6a3904dbb9bcd5c77c41827f882daef7b0fae2dbb3b03524ece3d6e20a0abd22379068dfa909b89344a6952d854bdcb724b03e5c1312cbc858275d12d8a8bed48c85fa993987064bdcd682f4f6051a94fd746082ba1ca91d6aac83a8a0ef6aeb67731a50ff0236666239ddce6f831d358e536fc2b40375eb8a661fd745b7090b1b58abc1e253ffb6dac852284e4b8a073d4bc8d9b0d13e5d7541bcfbe01bde37bdc79e3bcbe684afb1db194e8620d90ad29c58c35b30e4d7a299c9643c9c64eb85b40e1865436a64c7fe315e7fe6437ad85485337fb456207a01336e07b3b806c9b7a9f6e41e9e4a315b959c8c148d42eb6b4f973b5f60972720049b5c11b2f01c4351d8e16fae6898327bfc731bb0ac3578dbf346b0a0784650ab047eb4d8e584b2adf92067369715e57b579b0441b5c96081ebf9ac361ee2e8abc97442909bac86361bd60de46eae83cffd56611048a84246835a80254affb3596d157c7eddb7de2e989c11c428c6a31e4259c0eb20200f18efcf98a386c32cdd26bdd0f550601e72c01f6dcb60e16149c8adef16eeae48cca2d4e83789773915c1ace023d45ca5d251340e2bfe5d841bdb721a1ec742288f4de1432d1a76e04f153886789c8ee90e39f9cb7d99ec3cace2be231f668dd2ba6c4e2f2491efd4d8d139dc576ad2d72497feb7540a8f0d106e58e9978011ba42e72bf7f482735f9dad3edf2a1636ac79703984ba80aaefcfb97f64187f8b6e2eb0ff7bc59009f31d85e303460a37dfff94b195fc1b69c62532e9e7dc906d02dd6191a1dc3ab34027e9d23f2a0b414698ade35236fe813792602474e2b2e8de04db21a21787212a18559693edce9724e23990e32f3975792bb2fa4968d48e9c94c4469671f226d64c3e800fe4ab4b2cf6d603883b8ab6f0529560d5ff9b01f693d717d36858b7feb25cc92dfa261c3f22b70010408a4c1cc9ed85e673b4614fab5fa4d42f479379c2f05c5ba7630359dbe02b2f9c614fc6ab84a642537ba57dd25d7bc8c6308d3aeae8f363c1d120166826853cf04c6ea12351721cf80a96c72c2ef9605a0e17a7eea119fa8675d8ab657715eeec2bf0b54aacd7941ed7dc11f4e98c9aa8949981957441d9249ee6139e6596adad819fe2cfb2faa051616ab3f6f94deff423bffb2e7bc0aac1fadf8093665e345558dd3e6ddb5b395bb2b06915887d6704003634d2369fa7d7509fd7ed23146f0ab040bb9a68e7044b5d18e6c3e9c16202f97311d2c33a17b81ae56761136432a861cafc3adb68a6b453b9ca3099f6ebc97f1d5b91a50024aae71b9969a32e5ac4fe744c4f712e4212c6c37a0235bc3aaa733d53544e70855a8a351613de2748e80a4a8bcd5ced6c627736e95fdacb387b97f6c12bdef1cae757b5f1ac1c469237539ea5300ba7a0f569ed95430d2e18a528cde1409792799c2b75057f4ad816ef459442670454821980c9a582cbf5038b31820078a30511c17d5b2ee8a91ff560c7b4d869727eae33ef94d9e19e5e056dbb3b7280aeb34377df48c33601b75ae40515e084e1e2b69aea07722642b8c89d40eb84a2d765aa50d7ce8e3ebfcfbc2c9e2d3fa350997e08d8397a59dfcf364768362e903424420077597e2bd0cc3ca5f3ec6bfa639a44e294fada301af6fc844631378a84db02eb9c32cff09161be9a2f6477ff516b03915adb821ae17fcb854e138664e9d9ae91eb2175fec83d250339a47fb86787fcfaa5f18f2d146144777f5d3bc1073a6aff64ca6ec70fe491f5c274bf036749c8fd2faca42dbd34211afc0de3ee6d38448caea0d84f22ff9764f231f88a27536b6f6e14301c3bcaa9725fca9b74af3962dabf968715a0f14d83a0ba4a0d966cc87afb541e378b85677f7082955e01fd5aaa096e1516faa6ad7cc0d7e32dcb12421ec6060afc417d1e9d7907ece1c7d1f0fb0ce3f222a0a864da1805d6c198434f8fae25a2cd2014e341f10efd18226610916002f51daddeca2d348ff81430fab611d59a07511e89d9cec15de872d2b6db888b432965b54fff59d81ba9c786477566c576ac9cd0e363feeea5b16d1e798a346454cec1c34281cfb6c4507691f303f9ecd71b10079099a7f22ed9070524dfed2c5f22642bcc53a2c2596d6bd58c7155bfa42679dd959f6f5d459a4f21950b7d769c739c10171ab2c4c02fcbb308c6530004db5355b0c4b2ca39a96ef99f2702824e4420b437de56026f3aae22fd2f772ed3d47cff6dc8a0f56f829713f7d4b1cac690f57654212328e1e6be4f9f895f41d61c549db3374a29ec502a019aae8d889fa7e993b35773771ba501871ea94be7563743639823300816d1ba0c1672efabe222ecc2c99a7b43e485ef02ed0a1a98c214d8d3e788a7a7f76793f5960c7286dccd2c04349734b0d6120968b6c8749f4139913f6dd318332ac12bbb0a887a838b7056973d64e596cba5d860e4b19282efad6cd3be338243d3f6fbd1336ca08ab87f106c00aa94169e03c75ab97161e01f1ed755853831ba47b8cab0bbd42139ca953411c347c600edcb03d538f72eda25ff278a2b3fd2d27e488aed8d481453b31a882a6bddaff7514b4d773eaf65d00314093880588cf4c33d7190218f74c6142e7c482d0f82cb010373a0f4a75102124c6b47500587ca5bccf0822248d2490f2011e58e37f399f1420d9399772e4b647b4be4f97bca9d1ad0d50cfbdb0d9f4944d2c624ec3b8a772c5f855b9b24de589de8d5dc89296f0ce76b28af6592e9e0837a8ce4fa3daaf48772186c203beab1a3beb20d2ed57c61bbb2c577fa7bdb32669ce0a13d10af38b994978156d24a42fe88d2a6cbeb4c766684a2ffd2ded1940ae24e5aa1a00c97f5939378ea7c22187239d844b8d3f758ac072d024275b3c376ed612b6fded488e44638cb94a4ca037fa3c71c5dd9495b877d28c987aad356a79847e06292943c1a8cf128be42ea51a51eacbab2a49bef48c7d5cc88dd0ccd73f691f630272ff7bed38e87593e48d8872f1a937faa2b2de6b00b0fce2d116b514fa5f43df94bdf82f4dcf9ac19e74e2bbd8273791ab0ef8fcf3411a57d2bb546d001111dd7b5d6b94bb72dc567fe693ab3b0da49d9bcae4353f2c005415741a2c9dd7abd012ab9b2d4a624fb047d00dbc52a94405506c841f7f81af0e96815bf30246087c4a80e8b4cef14c3961053a21249e11fd410b9fb30c7c7d7b6dd92e2065515b631d725a6c4bad4098532cc671343eb57d25b7312a75b1c6009e6fd6c5cd87ec69d1224bfdb2845edc0fe2cea6b6ffba1186d23854bdd6be58b6aadbc16d7580f037c9a5bc24e5bc808a00b5cdf452d76fd33c0165506b4d4a7a64d2116d57369d6a090b639f5e046a136b2063898e495c042be96b612e037569f793c96856993308bb598b9331932842654c0694f409ab9426fbfd522e4d18e5abde9de4c950d1376bf13410a8dfb933b59364fad77f02d182fbda370f318eeace2834b0cbf0a9b396b01a3d01257e5025ef3e2e9847a9513d0e9aecf0d5d548e6940483265af25903c4758042efbd93718ad14a7a77d1201373b3f2a16a8971e62fe370658d96f354035ea1a2e48661d2b384f7b883a467e55f1c9e093ef612de7da7cdc14293485fb76ef74ebda5cc09aca208a0598d25f05acab9be23bc8c28c794804b247e9d1d6ccb976303394fdd7ff781f8105125ac73dbe825496c67f00ef98ed5d8e49bf204c2919bc2e08379342024f527afee96a2d7374c54c2da0b932ee58e2202435b8012fbb3b02fbfba5dca4c0096761f5582a23c81e2aaa5c43f3579bdcd1070a4f0036be75beb102db3e45989f205a4e42c9f5be4ccecb3da71dbfdbdb9956b6a3364f2a4abdbef2fe68fdcd611267a51d79103012b5c26238771e48daa3ff11dec1322d88e3b65ac8df8720c6d7ab05ef671bd0307078451f387c59c89dc7959dc2a59857c7adc952a2900001149b694448ca0062707d9b0f3ff64325faa0ea08fbbd1282d221b11dcf9068dc9796239dcbecccc0b703c54e4e67b837a29aaa0cc178fcd252903dc94ea16ac315e8304e8de8b4d73a01a23ec66ed40b78ca223dc5adb22de9b3718140ccaedb2a5dff22d9c7de33479b378e98581b7e00bdb89fca619efe6a044158cc2847f41ff22d8eb7f81b80e5afdc7214afc912b25444e44361110cc582cb92c527e640fcfe244a14997d26054bcf1f71a6d58eeba5e07b47f7aca9a3df38b11059231bfc3a9ff0d70a9e7f849efcb8cf2cc1e7d41b83af36bc426e38a36e7a6099e74f3ccff9930f3d6046ac8761092f9b833fe8d45012ae8c73b8f41cc889d9dfc469357398f1cee1495542446e601f17e6ec2397831a588c381f9d7bec901a6fcc6452528f66a7bb82b8779a654d3a4b50b9aa870aec69c797b64870e486dc5ca0e9a9c2c30b2eb885269b65da8c5fbb475061972ab2fde3039e2e4ebb0510fb573a35e61a8f72365f0d1fecc640ec857030beb469c4979a31df8a0a6f8d234ae27df0d45f6cd73b646e83bfc7e82a66443b13cafbefe4154fdf4281d7beed4450dee749d71903595592968ce653cf4e5b314c3abe0a7c2e2566fee69876953f335688fd60acb60d2d3c228c676b99cc443af702e6afd8375905345c5f4ac8a5dc81dd7d7f2d022d476021e4ea415b25ebb0291d6435e189c3a5338d2f9ad7da40ed8688e1c9316dfb12d60567b8a4a64978474b2ca650a711f7244e55da5626941b6ec15392cfdd39ed076cb008784a05c7a42609ea8f35802b7c0969f4c494be40b475ce1f51ddc43f9d41278661b2a923eb50de54e7a9c40ff4bce4acdb6440e4ed5f0de79b6e36ea72a2e273eae0434cc41b5c082f8d404085a77f0ba960c4cfe96e3f1a78dcebf58eb4e09c3884913db82446c38c8b50019e9039875faf43e300fffd134097bde3cd2bae4133f787732ccefb514ba4e5fa05a62cced918d4de9c2e3362a29551b5c0a21358979c263ee9e6b5a47c1f81653d529e899ff91d20ed03ea188323dce2f8d6d97c3be43f55c6e0abed3d7c888bf372b57e16a9c05e776d39ff10d77a1be45d8ed9c0a88b5de9fc33af0f059a51d6718b180ffd676e18c01a513271ad53de0e34250bd06d46225a4fa6566fcb6d71dcef9c7aa2cc5804ce5d647077f884c0e1f0a08d6a6373ff6748b106212e701cb24ed49527183442db6d13f7af2dd4fd953c650014b22b12bff529d7fc67e38c5df9191699afe54a59b99a73700000adde7b5144c2472b06c4706ff5f99d28d5c5051f027268e2eb8fe96d76c114528c4ae998b914cb6ffb9a8453eb9f42dccf20f67c3414be66b3325fc91aea0f61e1e72e579372ad6dcd1976365ab8375c457fc0837dc5fde25bd50373748504cc47a96d3d12a52c0faec8cee265fd6774272ae1949e4d49f701f6ba1880ce0cf56fb8b162b863f6c5d232e8777bcab0710a548eab454826bd72e0c5f3b1adba1309e804d6d4dfae21abe3cda397885e6d8bb4bb09620e91421e625158926d5103b433c2f476c3269116fbb1406664454b98a8d42e2b7180a4b0b011900a926963652a6446961847508c0c59e155c00282fc3ce91397b8091f21330ce42f9ad139986a2258e110f4b19fbfba0e788d7a3f0e71b4a6d1051bb251f283f3f7d7d934e16c2271763f01fee8f1ed3c111178284d307527a0b8176acbe76a37eebf809eb749ddf821cfcc1553ef00d77f62dbe70fc352ee9c88677b565b4d4cc69451915395792c6ec9c4cc36c683ef8fcd08c537d0e63330d52496ca3629cb8cb6cdcca06b2741aa1d169a5daf7cbc5e92c46bcef71a122b8c01f3469c6106286598babfd9db0417fb7f85ca45622f56b40dc4b6cf928091eadfc323a3e0624fdf43bf39130dcfe2d3dbb3a7f354b478a49a9d12140ae7c49ffa0ea00b7bdf19b270b5d9e71030195617a58f445da9e533e02469dbfc70c1eb24b019feeb8c2bcc35d372d42abeaf84e53d4afdf17d989dd3c2d925f1bb845146d2215dd2ed6deac3ec84f470f02158669b8d6feba22c6e4ebd3424a127d4e355b0c8a5ddf4661387d1d631f90d54990db741a048ec4b44d3ef6b2d3f04e242e03b2e650376e08471e51f304feab0ff733ca55d7e7e0ac407e7f59024d414a76f16d4adf4bda1310ef56cb7137ab2f969a33e20693800a2da0cd5ad84d41a6161e112806168001df37b3d3088369083342d9063ba26dcfae741ab8e73214943f0df9865f68939ca6eca862417d36f0f164ec3e8ade23118ebb01f8a18bbab4e8598809ca898f3c038594e31f7ab9da87d1dc1a16f3d3594e98529111940948319aa0838f9857c9c3181f3b15b76e3adcfe631b9fe1a94f3fac1e3c253a603ebff32d576cb2e957135e73383524f83da2ffa49d9a076b34ff6313a28ee890ff06c67d39394b37cf62a0e5e66313b99c906841996e325654c9252c84d8931e0c7f9e4b8a18b4945664505d112ae6cab89db2836fdd360b29997b7d1a24f40eba7b6442d77dae297f5b761f8e0ad3e67b00000ada3b23e8266a1118cde4bdbb7b8fafb5a9073bd4312a970817559aa4cd9835ab99d51f9c83c5b662535b567329e91dd45c0e4e5bb3f92fd9f70dc405e125ba2044a91658056f37e4fdcd5a9f2b5e86715f0eb948d7732c0e0efe0a1d6dedc7f7b190305f5f705ef4190afdc5f755fbf9b40f0e15729bfee158590769c383624bd9eeed52ac0c229d0d2476e9dd1bd0d9efc72aa035852a5d68e14beb8ca2beac7af17956aad7486991691706d5ba907ff8a01b8c82726743438fb28b39f328a018b237c0891cf3f4a8a249a33853255b639b547943cf9164ccb2cd8142ffece4acb25b5cdec3773c0cc5da59290dc2a0742b16341989747c6863a9703635911bab353705172dec8c961fd6886a235f27f31d149f36bf6484a5cc09c046cbcbf2ddee0aed5edfdb2a0e77e7effc83d747dfdced2cac5518c61ce2e87851c3b506e227cdbf55d646fff851607ca7d14e7bbf67bd4525d35f15a7233af97e134afc6d5b293b16f1084a4662667d46b0cbcad16a5ca82f0506d3c839c150afa5c8ee244e56893c98dbe96edc62cd75367c9ff465fc72bcd8b857e2d74e4e6890224999553e58c46d3e89ae0c8c44cffcec805c25e11b84518300954478b61b464db673171e313b62ea18084006f0df840b77268b5b73f20e453c7413b1a2a6c19907e5ea25cacc22039b2405f258cdac5e021aa2442ccfc065acec3f2f2fcc11bf5dcd762e45be77d8aac9fe07dbc4202301a0afe7bce03c1cbf825e781cbdd438497e6a1fc8fa0ace925171876c59275289986306065b2cebbe01fc25b91f31b2ce74c00b4c3f015380d3551da1b5293725ab03aebc61b01dfdc7028d313ab1c7996f54d019f4de4d9a7c76929b30923d617a959a91cfaf3ff86d18e9cb1d004345bb9d2400d2569cf63896ec63f82e177b258963caacd6f4a12a43bb22a134a63186b09f53bccc0c00ebf410016459045ced838d8c7a2e4655cabd0be7ae73c68c096b54b3d150e30fc3ff88243c6e3c1316f35f696ecbc2d4a6794f1e42d1fb0f3213c32ec87cd152360c8aa02afcab2846146590594ed34c152243df81b04a2511aad3129a848894bd2c22ab1029b1f6536317103072a9b56b2ef5f852e49303f265c0dd87b0d09be38b2ccad37c16383afbc0c16d37ef37bb33e204f5b41a93338d6d691f343b7cfa92e1dc4a20e0ad154ab8d38f21141f4795c7dcd33c4bd5ad8be1c847f499664bd068e386a6b61caa90de8515dbf2e9b2b9ec7eb4ac907f4659dd3a891f8022db4f76887a052fc711feece6d74c2b275282144640f0cd059d31954da3fca8dc1939bee241ed366d1314a2671aedc23ee71770e14582e74ca9e56ccbb6f6f6b537fb2517f3f413ecea91df378292b6fd9b29368f065e723e4add0a1447d7747105296ba161087a7fbc9ef020abc9d33c7400c51811e8c5f9faa82da4e04fa7cf0ae01996d8878a81913aa70a163b670544b500e928ba18f1a8e006634f451b9950fea65c97617a9f9105a855bf825b0fe31dfa9062bcda06ae19b1b3fd2df799c2ede3abdb7dd27d667c16c2d440315d88a729b6adc4959008596d84ba82aee16a5235a1a887af781141f905d94b1be4a549c9362fcb3e44da3ba6c53d1c00f47817e242ccc5acd0836ce8c6217d67234c627554b6b8d82c1e1b4eebdcb11affef88c9f57471370566ca010380c482ea60808080e00280943333333333333333333333333333333333333333c48275308080820102ce880de0b6b3a7640000843b9aca00c0";

    private static TxReceipt[] ProcessBlock(Chain chain, ulong slot, params Transaction[] transactions)
    {
        IBlockProcessor.IBlockTransactionsExecutor executor = chain.ValidationExecutor;
        Block block = Build.A.Block.WithNumber(1).WithSlotNumber(slot).WithBaseFeePerGas(0).WithGasLimit(30_000_000)
            .WithTransactions(transactions).TestObject;

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(block);
        executor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, chain.Spec));
        TxReceipt[] receipts = executor.ProcessTransactions(block, ProcessingOptions.None, receiptsTracer, CancellationToken.None);
        receiptsTracer.EndBlockTrace();
        chain.State.Commit(chain.Spec);
        return receipts;
    }

    private static Transaction WithNonce(Transaction tx, ulong nonce)
    {
        tx.Nonce = nonce;
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    /// <summary>The state scenario a test's SENDER frame runs, which fixes both the state gas it moves
    /// and the execution refund it earns.</summary>
    public enum StateScenario { None, FreshSlot, RestoredSlot }

    /// <summary>What the producer settled on, carrying the pre-state <see cref="Validate"/> must replay over.</summary>
    private readonly record struct Produced(
        Block Block,
        TxReceipt[] Receipts,
        ulong ExecutionGas,
        ulong StateGas,
        IReadOnlyList<int> AcceptedStateSnapshots,
        (Address Address, byte[] Code)[] Contracts);

    private sealed class RecordingProductionExecutor(Chain chain)
        : BlockProcessor.BlockProductionTransactionsExecutor(new BuildUpTransactionProcessorAdapter(chain.Processor),
            chain.State, new BlockProcessor.BlockProductionTransactionPicker(chain.SpecProvider), LimboLogs.Instance,
            NullBlockAccessListManager.Instance, NullTxPool.Instance)
    {
        public List<int> AcceptedStateSnapshots { get; } = [];

        public void RecordAcceptedStateSnapshots() =>
            _transactionProcessed += (_, _) => AcceptedStateSnapshots.Add(chain.State.TakeSnapshot().StateSnapshot);
    }

    /// <summary>The header both runs build on, so a replay cannot silently diverge from production.</summary>
    private static BlockHeader ProductionHeader() =>
        Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithGasLimit(30_000_000).TestObject.Header;

    /// <summary>Offers <paramref name="candidates"/> to the real production executor over a pre-state
    /// carrying <paramref name="contracts"/>, and returns what the producer settled on.</summary>
    private static Produced Produce(Transaction[] candidates, params (Address Address, byte[] Code)[] contracts)
    {
        using Chain chain = new(contracts);

        BlockToProduce blockToProduce = new(ProductionHeader(), Array.ConvertAll(candidates, static tx => (MempoolTransaction)tx), []);

        RecordingProductionExecutor executor = new(chain);
        executor.RecordAcceptedStateSnapshots();

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(blockToProduce);
        executor.SetBlockExecutionContext(new BlockExecutionContext(blockToProduce.Header, chain.Spec));
        TxReceipt[] receipts = executor.ProcessTransactions(blockToProduce, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);
        ulong executionGas = receiptsTracer.CumulativeExecutionGasUsed;
        ulong stateGas = receiptsTracer.BlockStateGasUsed;
        receiptsTracer.EndBlockTrace();

        Block producedBlock = new(blockToProduce.Header, blockToProduce.Transactions.Select(static tx => tx.Transaction).ToArray(), []);
        chain.State.Commit(chain.Spec);
        chain.State.RecalculateStateRoot();
        producedBlock.Header.StateRoot = chain.State.StateRoot;
        return new Produced(producedBlock, receipts, executionGas, stateGas, executor.AcceptedStateSnapshots, contracts);
    }

    /// <summary>Replays <paramref name="produced"/> through the real validation executor over a
    /// freshly-built copy of the same pre-state, as a validating node would.</summary>
    /// <returns>The replayed receipts and the header the validation tracer re-derived the totals into.</returns>
    private static (TxReceipt[] Receipts, BlockHeader Header) Validate(Produced produced)
    {
        using Chain chain = new(produced.Contracts);

        BlockProcessor.BlockValidationTransactionsExecutor executor = new(
            new ExecuteTransactionProcessorAdapter(chain.Processor),
            chain.State);

        Block replayed = new(ProductionHeader(), produced.Block.Transactions, []);

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(replayed);
        executor.SetBlockExecutionContext(new BlockExecutionContext(replayed.Header, chain.Spec));
        TxReceipt[] receipts = executor.ProcessTransactions(replayed, ProcessingOptions.None, receiptsTracer, CancellationToken.None);
        receiptsTracer.EndBlockTrace();
        chain.State.Commit(chain.Spec);
        chain.State.RecalculateStateRoot();
        replayed.Header.StateRoot = chain.State.StateRoot;
        return (receipts, replayed.Header);
    }

    /// <summary>Pre-state shared by both runs: a funded sender whose own code approves, plus the
    /// contracts a test's SENDER frames target.</summary>
    private sealed class Chain : IDisposable
    {
        private readonly IContainer _container;
        private readonly ILifetimeScope _lifetime;
        private readonly IDisposable _scope;

        public Chain(params (Address Address, byte[] Code)[] contracts)
        {
            _container = new ContainerBuilder().AddModule(new TestNethermindModule(Eip8141Prototype.Instance)).Build();
            _lifetime = _container.BeginLifetimeScope(builder => builder
                .AddSingleton<IWorldStateScopeProvider>(_container.Resolve<IWorldStateManager>().GlobalWorldState)
                .AddModule(_container.Resolve<IBlockValidationModule[]>()));
            SpecProvider = _lifetime.Resolve<ISpecProvider>();
            State = _lifetime.Resolve<IWorldState>();
            _scope = State.BeginScope(IWorldState.PreGenesis);
            Processor = _lifetime.Resolve<ITransactionProcessor>();

            Deploy(Sender, Prepare.EvmCode
                .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done, 100.Ether);
            Deploy(NeverApproves, SpinForever, 100.Ether);
            State.CreateAccount(DefaultCodeSigner.Address, 100.Ether);
            foreach ((Address address, byte[] code) in contracts) Deploy(address, code);
            State.Commit(Spec);
            State.CommitTree(0);
        }

        public ISpecProvider SpecProvider { get; }
        public IWorldState State { get; }
        public ITransactionProcessor Processor { get; }
        public IReleaseSpec Spec => SpecProvider.GenesisSpec;
        public IBlockProcessor.IBlockTransactionsExecutor ValidationExecutor => _lifetime.Resolve<IBlockProcessor.IBlockTransactionsExecutor>();

        private void Deploy(Address address, byte[] code, UInt256 balance = default)
        {
            State.CreateAccount(address, balance);
            State.InsertCode(address, code, Spec);
        }

        public void Dispose()
        {
            _scope.Dispose();
            _lifetime.Dispose();
            _container.Dispose();
        }
    }

    private static TxFrame SelfApprove() =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default);

    private static Transaction FrameTx(params TxFrame[] frames) => FrameTx(Sender, frames);

    private static Transaction FrameTx(Address sender, params TxFrame[] frames)
    {
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = 0,
            SenderAddress = sender,
            Frames = frames,
            GasPrice = 1,
            DecodedMaxFeePerGas = 1,
        };
        // Only the decoder derives this, and the picker prices the candidate through it.
        tx.GasLimit = FrameTxValidation.TotalGasLimit(frames);
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    private static byte[] LogCode(Hash256 topic) =>
        Prepare.EvmCode.PushData(topic.Bytes.ToArray()).PushData(1).PushData(0).Op(Instruction.LOG1).Op(Instruction.STOP).Done;

    /// <summary>The gas <paramref name="frameTx"/> burned before its transaction-level refund: the
    /// intrinsic budget the processor prices it against, plus every frame receipt's two dimensions.</summary>
    private static ulong GrossFrameGas(Transaction frameTx, TxReceipt receipt)
    {
        FrameTxValidation.TryCalculateGasBudget(frameTx, Eip8141Prototype.Instance, out ulong grossGas, out _, out _);
        foreach (TxFrameReceipt frameReceipt in receipt.FrameReceipts!)
        {
            grossGas += frameReceipt.ExecutionGasUsed + frameReceipt.StateGasUsed;
        }

        return grossGas;
    }

    private static Hash256 ReceiptsRoot(TxReceipt[] receipts) =>
        ReceiptTrie.CalculateRoot(Eip8141Prototype.Instance, receipts, new ReceiptMessageDecoder());
}
