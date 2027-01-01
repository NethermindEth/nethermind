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
            Assert.That(wide, Is.EqualTo(Bytes.FromHexString("0x8a18ee4dfcee910eae3be858fb73061fe5f6e30baaf4f4376f310150465f8c06451a58cc6d9723b6")));
            Assert.That(FrameTxHash.ComputeFullHash(tx), tampered ? Is.Not.EqualTo(MixedSignaturesPayloadHash) : Is.EqualTo(MixedSignaturesPayloadHash));
            Assert.That(tx.CalculateHash(), Is.EqualTo(MixedSignaturesTxHash));
            Assert.That(holds, Is.EqualTo(!tampered), error);
        }
    }

    private static readonly Hash256 MixedSignaturesTxHash = new("0x8a18ee4dfcee910eae3be858fb73061fe5f6e30baaf4f4376f310150465f8c06");

    private static readonly Hash256 MixedSignaturesPayloadHash = new("0x69647256538db05f2a8ef60a73b60e0dd28fe4f315cbbc546ff1dfa723470c7e");

    private const string MixedSignaturesVector = "0x06f91bf801c007941111111111111111111111111111111111111111f91bcdf8a203809400000000000000000000000000000000000081a1c4820c1c8080b88320200000000000000000000000007e5f4552091a69125d5dfcb7b8c2659029395bdf000000000000000000000000000000000000000000000000000000000000000000333212e9db37702b2f8eb6685171d9866b2c5bde615343ca2c3e941bbb6efbcd453e4f602d338af30031e8d48980055934b97377d244607b1c856ebf1e708de6f91ae603809400000000000000000000000000000000000081a3c4825c308080b91ac628287738fcd7f59fb18e3bbc9fd651c118d08f24fa60061fe4e5792cf79cf3fd4b17397b1206a7a180c20000000000000000000000000000000000000000000000000000000000000000000000000000000045618dd7b10fd5cba4fbf461cbe8f9ebb8947096a31b35091ef7361d8d90fabf1e85ee8ce1f2b92216544c31059ac6febd9daf996199a9f641d3557e11f1c068e6c899f97498c7f62855cbbc5d4d787f4181bec2083a3c261912b80b80d82b94029c6b28633086acf8fe2617efcd9b8c8509ae806df1cee8beeb81e779301e24cb576f2a169a5d6e3bee8092b9e746b40b80fedec4d56ed1ef6f0d960622e9979c406a285e3ed80b4ba52c8834daf9ccf77a08a5e34e82b425004c7dcb674af94288849de2d8b2d6e06a4c370fd85a94cbad573b5bf305e6445b5cf4bd92fbcb1f8952509eaaf8061acb1d2c8d4df04e79b0a7869daf0624416e787a80ef43c2a424f94b8ea56336c8de4c7f4be6e5e12c3f14867e19ce5279cece3347097b57c45c62a9d42163c3e61032c7250703a891dd20e06b0774c3d8912ade1df87963e890f693c5da494a2861215b9375d2758e5959acbd5422afa546ac5abe41b671f4820eecf106e0c35b1cac947a2fdcceb069064dfe4b608f0a47b6961c177d793fa0adec54627890747ff2c7ced71b4615e9cd7f14a9925c301dbeade650602efff8980b40d75511ebc3a9ec4946bb02d1aa6a88d1cd178aa62065df0c002034bf088d3085784ba0d1749552c37ac00eabf51581783711ffccccdc671489e874ddbd4bf51dfd36a7d820abdc5a313b1f8ef7735343caaec09ca87946ff6ba520ea126814b3c5a6c0c8f60e0696d66aeca9fa6e2669bff7ca3183402c002ff4e90ff2add0125fdc5b8f6f43281c68d7237fafecce70e93a59b974211cc6b00cab7ecb8687dad1a9886ff5d3e157157ab84d43fee756e90ec154bf9d494660157f4446e85d1d272de29f7fd798e2d9c4bcc1df6541fa39860fc08d28dedb9b783f7059f6f309f1f04824792094ffcbef414f0490c46b9105e3d5d3eac4e211525341fd9f9dd242740f599eb438b1f232d43a717c187ebd1d8981e1a33ae7186277248c8a48f7bc9265bb371330cd0fdce74685d9ba2e20a4c00c845a4dee6845907069f34df4ad156d80173a8d7eee72d4c53c5bba1bcfc49ffc7078810c2143379d51e13b1f9d8ec2a3dade12f23676a843f297cf442441f96d5430fa54636db6cbb7086c6af40b1e578f55a3a4c25c2ee45ede725db4ac0948050cacf083343ad806bd205830ee01cd137206d638bf3c8c76eabe6c8a21a150e9fbd1d0ed70bf7d93037308b120b591296c146c72ea235f86488e17839528b2b3d7a077d1a561a4d54fc1a1096d8d35c9422e4b6bed83ba962a9cb9b9c68eb3bf15d287e0d0351c1ad668f17f5793d4aff284f327d15143e66ad8518f14e1033e14b322b119dafcaa12865a7fd6c717cf7dd8274b50a14ea5a00dc92b796c6b96b8d4a4d74cefc16a60db90952ebb41d9c734b2c4130e4e52f208df18a3c8c3a677d915adc774256b410d76809ffd7e9ccb5bc3763060de88f3775b883d1509b051204a698817e61ff78cd626b11a777425c54b60719f02be94942dd42d1e4e7be65bc95de5a3b2621521c4b85c060d4e7649e97f6898e84997449d3d4a7a2ac5514e6084d6065efc04d842d4b5ce5c1d6aa4cf7f121ecb5d517911942ecf8473e96f3e1c78f19762a7afaeb9afd79b9bc6474c0b1abed2854c2db6b95017f58c13daf7adf212a61ba33fd9bae79d617844b3cefffbb6e87b5cbbbb0962616f875e36253fa191d3534b96095e72aab11e6c87e4c3c69210e34c39a1c92b4f9a07bc7f341b27cb7e328dacc72028ca62ccd135646b332845eb7bd5696d3fdc28affc8d85f7cad29e269d7a0a88992731781702e5ab05b341a3345b695689f52d91f4eee9e68842596e63cb61a2b48c28c7b51a24e243a692100d8c31f61340e618397343ab7d34dbd3452d6d7ffeb472c64a10558990b7fa17036847ff090f9a49bb2800a48af801be913e93126e39509b4efe59e3e36f286e231d7398fad6f8ca09e6c1e0943c3b93cc87adccd12de950bd1f360ab073a0fb9c0255ce34285bd1a6c8cb894f250d409f3280b1de109d120401715986e73e10cfa4cde2d65597fd5cbdf3d7a9a95017c3a019038fbf712dc01bcf384437ba94a4b58d763a4a174b187f9b342be33f5b1670e5e765e1f48501d7a1da62c5436337c22b5e3745384ff398eb7d61f90df06aee2190f8096c375c9f5a728c070c0670767eef1efe4c47326797e49f7d07639a3654c23cf85fa6d2c4e6e845ed6ff72d918924cd60bd57f9c50ffbe2ba68c0a279271d810fe8d333f28fbd4690725e8fc31b3ef12a55e9b27d889fdb5914553ec089053c92dfe8fdc21b126bbc3d8c6aeeda50a6dfd31ecf47d4458107ab87f70df18be60a1f2f064108addd8762b482f9eeb51d7e55c1dc7ab43fd68ebfbed36c882ffddd297030865e122a4b97137d6edd9d67d427c8dc6f8ddcc63fd7b5634ee7dcdb14441f5296396ec7a0815d9a16da2a47091d76cc68c0e99cc68a7584bf6783f1305340684ceeda5afe8cf70c8e03a78fc52700b035ce6410b791ff67f3ede12e71826b6fd0ee6cb399bb0f23c815ff7be5a83b187aec27b8106d4f608990018816c1d38cf4a9538fc597be7ef7b5fb2478610ae5379f71892836b935c86de1fdbbd8a4f0721077c604988b9770d136a34e1f6919d945edc3f6634765fe2248a1313a84b1f20c57035672640425c5d36610c8b8eaf013afeef888183f6aaee8a0742bdc6556b34736f827397c0494887d4b3a71572b32b0681c9521af09b019a132e21a0767ab16e26b143df9250fdb0d02e6b6f784fde5ab421845d8d3d7d9d9d6dcd50fb2e65d07bfc199a6889db92aef3cd11895bbbb9e6bc671d0159746a137ee8caee3a7a820590381bbd7216a8a1cf58df169b962fcd41e1970e99a849911b8e88891e2da17bb87a2f2a13ffcc780bae3ced083d34c8ea4a51e822490027c7b5a94670c2417e8f1124857f9759740a16002fdf5216a2830e8439e98e55a4476c833adbef06051113789e96681d7acc195e8b23232684d7ca9ca0dac29c9859e47caec6cda30436a801281440a12d0a41a786b2dba6e9bde51341ac0a9c5d0629c6e7a08429de1f99f6ed930e68294de720f8b7aaae62141a685daa43e714d24f767ca74a79774d7f1acdcd3d6c2066c11c965d5ebf8e3a40e7f8fc43ac71d0aec27a150246cf36f5a0a2c388627e852315711cca5f627966bcfb3ce8133d7be5e34451f874a0a8735cefc6664b8072ab4bc405089fa2b0e1999a8aa43482d72724f7ed53f76383cb662b962fb648b78b8d6df9fb0c2e20d0fafad2abded5c1e726cbd5646fb1200fdecf9c1607214cbfd33de9a64189a4ea370b61d7c6dbc2512e3f610e494c7be62ad0a066af0b482290e945d18d6c5cdb8cbecd78cff620764e29a6cb168f25b60ba71d87e5a4199cc098d57880c94e6b328dadd1196719657e04ae52d5f9b66f47bf21880e4a8477bfad015c6010f959b6fa9a4699102ff0acb1e482ebddc63535d33b7665f79f4529c40721a8ed3834dd6731d74fac40ec47deb5a8641564364812ef3ddb493f51d79221c957633434222cecbfcdf5f9f152760fd8cebfa1529d53525ff7f49c942d04262400b9261c2c135ed638f503a3cc8d7dda00ef283eceb995792db7f437f33ecc33a7a4854accbe0a0f845536fdd6cc8685e15435208cc52499945d95b49e93788e8fb5e325e4d54474f58f21863a33228e0644de97c2cbdf5a9ee0b8fd8442b9d11218e4bf18e6b5ee139db311b3793b786c432b6162fe7e6877e974874c3c9f0026b0e766c77b0d8aea014a176b8a416c084a0f29471882580295d196d596a278625bbd7ef038cad38c9ea9e13626186722daa5478062e8b0fa4e62014c8fcf1b878c42ede9cb3ce8609fb8e68a3b4cb1f097e4adb2ff62d58a9172ab248c8cb25aa0e89b6ee917d71c0187a0939df15f05d505fc66abec69783228a5b4eb9883852a5100814dbb029648a2568a66f037890d6e78b77cc034d3408eb63363808b0f80d576aabe43dff791f1514669a932d0f6fa9b39420db75b536e669347e45950c0e4ae318b613a53a2128700b52f28552b2378d1d9d7fe935b1e7fdb9e48077b44c1b64a68587bd2217a67b670f9fa8c235f2498b361b7f0936d1f421b2d5ea91524d3a29a33437894e5fd6f50212fee7076ee39bf12900fa84fea906b9052d609b5ad64274d078a103e5057ec808366f1926fb40b344f638613a31a81a33253a7c79898b252c39e8f1cf980913f689790c86d8352a2a18153fe116e02c2dbd6fae0f1599d09adc5acba1689948f7feca390f99c5af02a5821672b71d0be9732bf14d3b2e52675871342a6ed82568470ff6ae77d0dd6bfa8d835d73a0433c08a1841ebc13ad2453221c71e2a56f8c2d91c23a08eb5aa3eba6d8735a3a703e427a90be924558d6539f575f4e322a200fa8e48c5de277faa59d8912407ec0356550299ff4b1515e9b3f3f52a91facb2042875179b1042f657971dcfc9415974b176c575e42459860586e146fdbb590b42d601ae3bcf41cb1d712b1456546292ee099045fec898b991d44deb1caeeea612da5cdac0bdf210e452aa71cb2fc84cbeee275d3ade7ac87ef43be52432d1be990403dafec061c002ec208ef59e98bfbfe0f21ec428108d544db7f8b5ccde2f10d8615c6b57f3fbde38ecc88fbe2c8fbc737e6d72668decbb3bc06fac8ec4d89a2c05d13912d1b52b870522be95b30a6544f6ce87d275dbe5d28ada93bead67b661036f06a20ba7658f14fbceef4917b35474fce65400904d502826ecb7c767dce6c442b1f35b521d8ebabd8be06b4ecf76157f06ca4b00e8d121a28b7c747f4c61418b65d546c25288930c4bda6dbbfd18cf5c973249103b9d080abd76893d6459b536bf9f83abdcc09db6b3ddc62d7c934be146219375cac1ea2084c16632ea3b0afff1a5709e95ed7f928dd761c7fe64d4c30ddb6b06076aa3d668a8244420266ef32b5cca798784908a47ac69c812df021789bb69a83e6aacec7bbb5e61b1b8f944a88bf22419bc169300a0019ae56da54c9eb71de7d3b04acb373ce7d76bf60ccbdbffcf681bc8d148f9a3dc0a06731d0ae306c14411028d0bba09a334497df2827d7174f24ee37e2a6de9730a69ae874c682fd4608cb43f67a34e6b6f17297a76d5fcd8eed090be8bf6f7a38dc738b804044a80b5c4004b87c1334240bcbad0f8b8f69af77c616d64058ec755cbe2d45c90d577eff994eb183d174ef8679ad2b5c33f1c4735ef566774c431ea919a5fa7cf7a84c92028c9eff7bd8e1577cde10000109279d008bd148b9b3d434105001dea16f47833d7a867d97eaa821462cd72cd614a67abcbe62f201192bb35d22427b3863bdfbe3cce585aa3cde578969f11ed411124dc234be4e23cabe85ab6043d32900826876f7a46c2cccd6d36fee9437ffc6fcf53593bee4994e22e56243f715b197dbfcf138fd91bd60b2549a106a6d346099bb585bc32bfa6982b1f891234178a5993f7f0c838e4f0133eb228d583b479e362280b609fb35f7ee3675a25fcd3e9814124bb95facd33be6772b68fb28f58b2df56612a050d738c2a7d5a58293b8ec7521a233144c38fec36d355dd452524d464ba141b678e3824f361bf860320b00f9a0c1a6470c1db0b0bbdc7ffdcd1a5b48d312e32d977931bfff4ff9996ca8ac38e6123e6029e276170da549c157941bb402b99331f2088d70a048893a334029a33f63105bbf275eb8d4271b887e1abb8637a53863d3f73b1f6b582b31d27c0eef66441c178c2ad9033ca7220d5d1cb063ef009278d4e3fadc616a4829b55a8c3d5aff9461108c9111f46d877d5eb134959a34f4542ae7e075c39cda7b35795ad51c74bc3a64a8c16e761dacbbec8653887cf3bfd8e62492097a8d4ebbda27a95f10e6519d0081e4350a76a6a8f2b0e1d3a6a7d943921c79f38f0fc8d0e2a4d289d4ebb65ef3bc5aadd8a77e38d5dd0541ccd0639d2564e2e7b84311c3c06026e0f13043a1ac1e839bcaa406af35098d30ca75d72fa6dc9cc88530cc24d22032d9fb26e63897cb9f273b46f78a6e6ecd978e6b1cc33c9eebca4efd181d4b683726140b63b2808af1607e9dda851268ced06dd14ec37fa6ff3e691c7620799d54f72d693eb9737a9254845f39acf2aa83cdd833237af39a664ba5f630933be2b44c3bc1ea65d61185392a8af76d67b4d415082c8e165285231f73de6a52b2e63186dcff9d5ad2260d5d3ca2234e03ee76b6104e1760d89d8937e83166521df0929b619f1ffe2aeedbc8e5a8cab84ff0beb0cd84d1362a86d71373e70a5401380fe984ee589b820d8aac7860c4e22bd35702e1532ddba8adea3754c8ddd6ba5cdfaa9b94182a9c96e1a5f0de8fe04be1f44cbfb0a2db42a2ae5b482324f231ec678eaf6a8af0df26ff6b9df59c5cb738ef3acb970ebb416ed74fe029d2613c2ffb9755def71c7b629a1be613f5f5f82d1aca173ad09c86446dcdfbb65dab5c1768a3c27fdeb4021d685102e9b621dc73100d916b1bdd21708461f8bf2f5605a16d41d79cde5092966579381e0ca386a67c8675631c70000008c1eddadd9de13e5a0d670d8b3bff6d679d22e228e4cf245e9080603a4707d22d78f25d5dc1cc5e580ce4a44550a375db371387bb09c2208b44fe77394c9b80455729c325da2300eabb77716fca0b820da439f500acc5b063a8154080e2a79e8bd3dcd7cd6c41eefb49c3869705c4d534fe9de2d605596e83a644cbf323870cf7e63bbd07a3a00fa0370f40696728ed5e8a4f0798e17e116e6a9a85b68563e4c6f81e81a66b73d27bd6957f055f6bbff296e18f7f8dbd1fe51bb96d3397b183bd96b332ae10839efba1094215414aa2b228281e502580d2ae5ee1a07f90d9f2ed4b6ad14df9d8d91ed2a270af24b6c475cd6429ab51e501692fb932ef5d485dc28c02feef9e86506bae94eb7a0871538dcc314a5be0a42a1e1c78c574954c952b06c28a2cc717aa438f293366858329222b1402ac91b205777933a5cc86122c4648f5bf7bdf41f15ed901c0e6aaaf5b8dc29977119dd1dda249b63558880a93efa343af60ec4b36d83da15f3a1df5edbbf9224beec2716f76ac3c27a8c4e4aed7b932a24a552515011d267eb2a5df63bb93e06e70c3d6516719ff08c6c0e54b38f9cc0b74b174d47c5ffd76fe5e897629b5719ff48626b9c8ecca364e303cc2a8db9ce956e0562e3408f80f83b0c961c22f93d46eb8359310d3b604eec2330381fb5d9899782d0641f99147b65c51a4391ba57dc6f1d62861075126332cca7eda6ceae953a9307dda757cb83765633cfd8ff4aa64b36ee64f19f383705142aa1980243112d8b6c63ebfa1fda0c634660869ec5ea9737a19532847d90a327a2ccb4482f1b6f083ed772644e0fd557159a5ce6e88d8222619bbe4e5063063a19f1996888f76b4dec6fd89d8c52062c175e24f53f7f02212fff2a3da8ae8b0980b066360b603f17c66121c47cd208d05769e113923e87765b5b8913d54ae4c9eecf570f7cfa78856ce918154632bee117de4b1c8d453bcc0cb62f92687d50c29cbb4c8cf428b066f11557b3a781adbbcce3048ae444caab6eaf710ac37e964cb4db50a898a9b1a3bf2b876686d8b0f561b762eec0102274f569b80c06fb80478a480895717387897bcdd3b834eeb93fa1830e4fe3f1dc798ed21e328f2eb06bf5c670c794c54737e4d67e58785bd46c928ca537274879ad7dc38824f63a27816c114b65c9772678ba1d4846e10ac2d67ab63780b1caf110f92d4ccef43b5878d37d27b768b80bf8df311ccd36a61dacb89639e580282be610a4422f41dd6d64ea419cfd5d14be000014430d36a511df854525a20b8b28be6a6d3084bbd02e027496f346d896fe5b365ad3cc13f4b7ac939d0ba97da9f5cbca54c4067bc67748cb5080f789e2971d44b8c053045f82626d724d2d27372aebdc50f3ed18e9c895eacaefb3995afd37fc9628f40dab6293bb1461d4f10ca27172ec130dd5fb85fb61ec80f92c035cd63b24a85f22834d122756b2038968e547527219db0d7bb8e047a5f3069ee26b48e15462fc3def5c5b2c7a3a202bce517902e20b5feea8145f80efc8cf5634940b56c3685e16641636963aa0380cb05948b4c9a0f2da965a50b09fb121d8dbc5f095e75f83536256538b03df9dc2a8395eff4c180998b56511b8a140863d63d89c55fde9c4af5176e75a0f5b48a1225401f2c5bb267468b004d7067e0b5690c428c85cefaef7be32390327a4c3e5422b91b1f09810ba56908116821357a0a459ca507696ac87790c4b325edc82d779546e47cfa98a24a3574f4bf1e90820f6d9a4c7b09761578c110a0372df3eef5870966c2c73cf41a44a61574b0c8fa7d08dfbaa1728c8edb436b27cad0c671d71b3b62ff03e4ea9b24ee079be1782678e310cdb2b7069e42f4340d2b1c922a43816c8b2b4a33e0f5cf954c51f8164022a09311cb800e8eb4df5f0f9e8f003f13d70ecccdb8dae73205e7ad14408c1b1dd21543aa3050bb33d3434186d131bbaef3b04790246725c01ae63df60b4ae8752929d4e272191dfc1bc2700ce1d1329ea11498535fc04bbb42c9767a3e94f2377ef080741cb194ceeb5826ad53eb49ac76b6a0101fa587486a24619bbf82116884a8f78df23bbdbea2b3425642c74c82375da74d044e808a7f086adfa74948a71865897139f6dccd9ea6116bc793f2e8131f5cf17212dd6ab00d22fe052d695270fc148b77667e6ae74a39f39b5747fe321bddb250cae686b845c821d226d5a97e85af7da337908bee339b8c90151c9bc15d58f2f7cbc48af7bc86c6b6b45f5ae3b6ecf39977ffa1c71a5887dd78f5a095029f7d8bd1f0dfda5122d9c79c7610a8ae13a85ada71f901c9716612fe98bcd0eda9901c901efca15b243f866cafe54cba78b493e174be8208ce5ced065f820fd7548e3aed8ce031614498d43d2e1fdc3cc172a7603dce4222f33fd5fb46cf0e7ea348ca04c79a85d3f4cef470729deac3b29ddd49179fe34f13d2d6169b7b3f2ec38ea7bb96e647bc16f66a8caaaee646d706bb693ae17caab04dc1e077c5c6c8eb6efeccdf1405a7e21e63c88e75ab2025366f1cc9598cb5d2fe7ffdf0ab00fa20654fabdd4c6c94d9c708a7a4e102b2b9e548f2e611f6d223c4f3ae8d6c138a63f05d06db7653ab46f0f5329e910cc78a8a1b73f72b8c80cca43e0202c4b90a4dff2b7a6607eeefd16ac3c3a134807a5c8bc35b52d5f2e586241ca296ba161087a7fbc9ef020abc9d33c7400c51811e8c5f9faa82da4e04fa7cf0ae01996d8878a81913aa70a163b670544b500e928ba18f1a8e006634f451b9950fea65c97617a9f9105a855bf825b0fe31dfa9062bcda06ae19b1b3fd2df799c2ede3abdb7dd27d667c16c2d440315d88a729b6adc4959008596d84ba82aee16a5235a1a887af781141f905d94b1be4a549c9362fcb3e44da3ba6c53d1c00f47817e242ccc5acd0836ce8c6217d67234c627554b6b8d82c1e1b4eebdcb11affef88c9f57471370566de0103941111111111111111111111111111111111111111c482ea60808080e00280943333333333333333333333333333333333333333c48275308080820102ce880de0b6b3a7640000843b9aca00c0";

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

    /// <summary>The transaction's pre-refund execution charge, including the calldata floor, plus its state gas.</summary>
    private static ulong GrossFrameGas(Transaction frameTx, TxReceipt receipt)
    {
        FrameTxValidation.TryCalculateGasBudget(frameTx, Eip8141Prototype.Instance, out ulong executionGas, out ulong floorGas, out _);
        ulong stateGas = 0;
        foreach (TxFrameReceipt frameReceipt in receipt.FrameReceipts!)
        {
            executionGas += frameReceipt.ExecutionGasUsed;
            stateGas += frameReceipt.StateGasUsed;
        }

        return Math.Max(executionGas, floorGas) + stateGas;
    }

    private static Hash256 ReceiptsRoot(TxReceipt[] receipts) =>
        ReceiptTrie.CalculateRoot(Eip8141Prototype.Instance, receipts, new ReceiptMessageDecoder());
}
