// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
    [Ignore("The vector signs the signature hash from before EIP-8141 elided proofs with ELIDED_FLAG; regenerate it from the EIP once its mixed-signatures vector is updated.")]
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
            Assert.That(wide, Is.EqualTo(Bytes.FromHexString("0xbf3c8cc8003d0144cff5d40b99ad37b5246ffd5435d5149fa3a91cbb1c60a54aa41a5735bfa757e7")));
            Assert.That(tx.Frames!.Where(static frame => frame.IsProof).Select(static frame => frame.ProofDigest.ToString()),
                tampered ? Is.Not.EqualTo(MixedSignaturesProofDigests) : Is.EqualTo(MixedSignaturesProofDigests));
            Assert.That(Keccak.Compute(tx.Frames!.Where(static frame => frame.IsProof).SelectMany(static frame => frame.ProofDigest.Bytes.ToArray()).ToArray()),
                tampered ? Is.Not.EqualTo(MixedSignaturesWitnessHash) : Is.EqualTo(MixedSignaturesWitnessHash));
            Assert.That(tx.CalculateHash(), Is.EqualTo(MixedSignaturesTxHash));
            Assert.That(holds, Is.EqualTo(!tampered), error);
        }
    }

    private static readonly Hash256 MixedSignaturesTxHash = new("0xbf3c8cc8003d0144cff5d40b99ad37b5246ffd5435d5149fa3a91cbb1c60a54a");

    private static readonly Hash256 MixedSignaturesWitnessHash = new("0x4baf08e721ec1d152520c9647986e2c15a7e653ca6698b8b9a9d2777ccbf32d7");

    private static readonly string[] MixedSignaturesProofDigests = ["0xe31ede6303806452ddc40c8de292d7fad32ae121f21912836ccfe52110cfa238", "0xff1616d5700a8916a2d47abede45242758897b60885a9f6c8529ad7d9164808c"];

    private const string MixedSignaturesVector = "0x06f91be401c007941111111111111111111111111111111111111111f91bb9f8a203809400000000000000000000000000000000000081a1c4820c1c8080b88320200000000000000000000000007e5f4552091a69125d5dfcb7b8c2659029395bdf00000000000000000000000000000000000000000000000000000000000000000191b63a61b6053bec6210231d43a43633f2fe053586b9feb5052d2849e8bf9977172aeea6a564e96e35ae337e6d32cbe903d58e99dc7fc722a5c714f98c0f5b3df91ae603809400000000000000000000000000000000000081a3c4825c308080b91ac628287738fcd7f59fb18e3bbc9fd651c118d08f24fa60061fe4e5792cf79cf3fd4b17397b1206a7a180c2000000000000000000000000000000000000000000000000000000000000000000000000000000009fec92e5b49f585afc83055eef8508f00ddaef75ea9b1f0b644a91ad7228972d747d755d2e5e0020240a78fad9690d62cc1af68b7989a37142602166b79eaf193fd35184f5d4d72de4cd9279f5be035185e40e3169c96ed10332f6d70fc6acbb45c1ef1a540afb874463b38099f14f3900a46565292b061c5eefc1f08dc78560646645cc95d4e355fb5da0f55a6febf0d7d698259555d8eccf49d005def546c0c0224ab89d8dec87613ff339de7daa27d52a762547419baaa4d0fb2306ac00d8c4593a97fffcde8d15918c71d94df5297e7aa6a1b1187ec3c981789924b98fbc70da09688c310246676f626d2584b68e9238305fbad30c6364a0200bb989f9c56c6eae6e34817b5a21483377c1d618404e88562f529ea364f4fac6723a5821267d60b377fa032f3e27c52a90f9077193f86adb7fd50e371215479537b1a164371b722ea576b00c313af621fad343844fff46e0041fa6e45602985c78342106c5151ed504e7266e039b3939d425dd5b3d4eb365e5795ddbe6e4ad1759750e206ba80565ee62ce37a602036b24c022e2fd1f23bea4054ebd484bf95197c7b01981cd5c6f7d6eee0dbc27cf47a849ab1405860f212c9e2e3d0bc8f91c74ca216dcb0d422c25cab5c3eed7f96c19c577c1286f8128dbccf2ef47e0194dec4b2c33fa03f1314ebb758a4d975ba4a2d953135bf0fa67631a60a4183712d3347e667d21ecc54ff8919d1dfe7efaa2e1b9cc99e16dea63a53610d3213f8ff1d6c8fccaac12084defdb1bb60490bf72ca0db8bcb41353e7c8d663df7dbadf4ceec0c573952a04ea381a6eb9bccd2c3aa60940d90cf265e11a847ecfcfbe6c23e5e3e78622c878fad6623b46420194dcb96d59d255b21cf2a6eed0290255d70b6c2169f07f68a316dfc9db34b325029fd4bc9c3ff4fd4f732fa1760299a4f3627a5657b7ac082d761e9bd331febca85abc26876f2873eb274291b9f56c1e9b9a7af56544ff90e6e8963596957577c14394b4a5a2c5790a93d3e8a539584c07efcbe0507b5215e39e5ece9b7b6a8937e97cc0353fbab49f6f90559385a26b523ad51b7286586f996762a0b65490b73b4d04ef54943490711cd239bf1242e77f08f3a7e8388c5a61485bd648e6a3a052497ac6b7a060818989bcd4bb9a07331e2448798248cb370167c97b8d8f2aa01e1e32cf3f8054ae356d8a2c0e992b3b8b2422b07c8a36fa8e32a8e4ebd8eb5a94ccb53f5c0e173fdfb3f82848bfc99f7d8a5ba4269592c9cbfde68655d52821bf4cfbac56e26f58afc24dc2adb093c5a85dac585e03ba784bc06c4749712f24b2a1de08a1301470ba5728a22d0f882284f594c0a86c19cab197e0714781155184a8718955462aadef18548fb5647f08deb8b2e188359c65f25b896592adc9dc9bbf4b61e3d23b2a562c61bf8f0607e88f334509828f4b0e68ba5c843f510601a0cfe6f0d789f048b331d75d63effa6f952e1b8fbfa7726784537b24eaaa8709fa8af788902de5bc810cac9eba14e9de69e337bf7e6abf95fbfc09dc7152789b5659ff1c920f01b0e46117d22001c42b96819bbf61e5e0bedd71fc18fc194c03988583ca10fc61f008a2609799568ce22ee813e7fb2da4000cf5c2204369c02ed8ad36317876afeb504a4f49b38edcab596afe1ade5fad54f2f4c29e0ef2d84abfc6d11193727d4aa16aec373c467f9281e01a8d972532a55fb44665769ab9422808eeca242711db015af44afaa07675875593df7493571b2a2cb19127e2e1bff38f28bbca1faad4b487d181be71324ee28f37bdb841c3de5a2542a87636a21eb2f71356a5f8b136f2d9b450eefdfddb176fb51f4b409a75b14da1c7d2ec6158acde62802468fc170bdd163027893b9b793dd1cf86098a854cb15815dbfc144b9be02e2945ec861657268503b835514bd2e1709ee670584bdd313aaf2484ff8e5eee54320fe99599a921f4e5ba19cfbe6551f248014aadabb42518662559359cc7053ef8c0ff80b6309cc9656dc5152a43fa3ad729e4bbeead74b52157a3b0a9be31ebc066e684e0f195a06360c9f0353728aaa859663caed5f6991e12e7f7f6b4023239b1ac83cb0b77f1514a3ddb7b7d2472df23af953c80ea6d6a6f35a3ea7e9213b95e64f7b49f598d90712727c9c927db3e275bca46e5776df0763c679d8146f6e6b3f292d2b1e9e9cbb2e6a4a05ecdc03c6d62db82d329ff44c0f3a6183640ccff89071635042fea1ae2b2bc2716aefe77cab2831a52369bc7271fc94ceb858c40093a066dfbf28edad30eac2c29678ebe9146c120396b516f4467b9a89f371add698b0595a6c6eb0cb163d7f2ba2a9c411d4cdcf0bcdc7749976bea6c5db3c3d49206484cf304155ca93717eebd79260f6e96e763797d1c060587f1fb9a6fd0ab27f62278ed37826ff0d0b7d563e7f3e5c556dd82cbe22088471345ed9491ef35bf22d478346f015090c72f2bc8c6b9e9cfbc063b2f4cae1fa70ded68a69005fe7f61bf61963abb7d03e43d67f83b0d5157c4561cbc98ba3a24a709f6c245eb930cca3e21a34443b9305a0e3fbb130d98ced03790302ef9917eae11bcbf855e04c16d5d7c6a1ec0ece5162cce8030c04d56e0620909b614038cc29fb5ec9afa72072196f1d09fed3c6ef04b7556f20d0703ed48f08601169500bf8f0a741d380b0eff38d69e39f0069000bced9483275134dc1f72072b6cc89bcc56087b42d0793ee956dfa282e6e989a97a7a43e265b42a39a4715618e3150290d3987f3ec2d7f8afc1c69ba272ab8ff91c6c3d51aed6486e65b2a076af3b62d64768c7ebb75f8138b3d6be3ea9cf3e57e1ed61f0bc541d35b88af9ef8d52eba17ee88b05ac255b04c08972d833d9fe1b069cc3550afa633aa2c9c2111f65f0e608801a266f92b5d6c6f921c6d624e25f36ca534455094f0ce0ef041063c36b5b8447bcc7ff7adb7119d47d5b4829e616e9c72362064ca70bd5b692d29a7573a393d10f0aae7eb8b64915b01db115c53dbc78dd1ff373cf6c6b97d91894ee30c43db6df7e0c0e4a8ecd7c0089e06b848f0b649ffe5bc7b00f3fddd4ba7563c423e0fc10e535b673f5e6e5eee554d456fddcae65942b40f1d88a48ac8270411703d39ee84c8c16400f149aa5b8f7c17214a03239cd7a43104f36223ca374d89fdcca48bb991412d9b66f271354f83c4289d32bb09acbe52efd964cf6eeeb9d48b7e214469c694b9c7dba20355534cbca76e144310d4c093eb7b7b23d6c95a9e655234ab63f1eb0a724a8f252c2e0b2aa074b91a5316e396c811266d73ca3ddda87bd8074010e9f405c0b1a7d1d567516b0830f156e99bbfdb56e5b420e7bbeff0f90652eb3b5f85e3701edc775637961cc28387e61269c98525bb6e26fae594a4b70ba7350a2b971ab8516d861e67d920eeca1302fa70b6e524578c6e1445a6831ef26502cc00ddf2a62593322d6f981f62538bee39d5c405a4de79e41c2fc48ae7b91b5baa1540258db3099578e0d11370105f7da47129db2494d0221cf4ac164ea7f4a98b18a6023aa3b347f532e209322047e11654717acbbccd2bdddb1b2603fb34ff7fe42a7ee6be4b015b7fe5c289e37b23bb60a1d57d8f0f013c9420bb655e32eac65b9290ac78bb3d82391b34215a206c3dacabfa2d0062b4b840e86a413f2e962e8561c96394499ae1a13cfa8448e66c614ac784a54b5e4e0f3ff77714c914a5fb861b92af62e978b70ccc6a8c3523025a17c63b43d44f8491ab18b778398e2523c5110d4c2bbb6cc9f932d39392664a4ef14eb8f243be746170f0340a9fddf685447f77bef2cef5a04ed6f7b061734d8f3611870546492b47c36c4ad2074f31e852339067d4a9342cbe5cf58e3135a69265790552f0e2bf10df0209f9c83573b0932d3c77c8cf85e57a5f8c45e610597a9ec961c257c2b68116de3df4040a0d4677e1160325878fe3e6f6eca1a1f5f06af8d2180b881626442dabc55f7026c3da27fb42e68063a66659953aae89f4776f0949ea7920d63e88b12f6aaa2c879722164dadd0d4ffa3b37ce764ee7d50370fe3b4224bf2bb8e32c2afeba93053a223ff65db0989e578ec0b7916fdf4c42713f600a508c20d07633207ff3a0ac71fce82e91ad61b74ae5f0b2435b27a80abacfe0dd59653a63fa5efa732338bd35af1a3e7a41f6dd3cd085a6b161d89d5dc5ab2df277fcc7c4b2476d0a390affa4f131dd760c12564a3c8a4f2fc6fb738ba801dcebcf8d76beb35e7906c09925db610a10350a2530edf09fb404364530ed75771521dc3b62c81b771280a4a0a09ed8b1f4a8fd7548218e538ca1ab363cb078cc301bdd35e7c434ec7d293de32875decfa9d141f7b2275a5bfb1a057ef9840a6519612142495232f4aacbf823e4e3add75b1bdab1c4b504d8a0b48273ceed0bd4033d47174c4d1b41a436794af1e29d24c53bc543f4e65488a7fb258708cfffbdf4ba547202c4854dcd0cdf0f84eb83eab359208e6dee778a8309ee93b9a83afd81ef1a87f30f4dd7cddc7ac0a034452cbc502028b0134a7b2b97676ec5f80842855b028b2bb10ec5c8fab5949dc27bbc0500544f7b813eefbc08883f5b6e8300e22771cdd5a09c99be02d3a0aaef52ac891a643d6a6f9e9e83a41281e9d2f30d6dfa20dc36911c359e28194e0821e5f1fe9bd0575f4b186aa451ebaf53c5fa7b9fdcea11f1b366ec9534c13edcd2321d9a81bb53e27908497011a79e9efed4c746c3d05fb95fa37dcd2b42507c8fe4623872ccdadb52f270184219cf0c7944f657cb1cf4f15fb279f8ae74d3793cdddb43f83625c267313b05c2469bb35920d29f970aada47ce734ce3f1779777c341f124d674fb1f3f8b01228685eb46d308683169dce65b6a0742cda9515e5e912474e5595bc70302c475c27d77f24236ff5aca93c047e2a2b604b63e08903ae1eabb585abd49a221b94dcc075163ed8e02b66622d74b8126fb228cfd5f168a5ce519810f7ff97c0d577d6539649852664c6a941fa68dad4e819f65cbbc9fb70cd5610cf1378c2d170d34a9da0ddeebd70671fc8d9993a4bcde4a41812726c2bd938c4fd7e1fb49dde8a55b93140235a5610270f15aff59033befd9231e2e0f979745d5f0e6546ce8aa44583b5988d176df220cc4d4fd001f4b1b755030037a8b5fe72873bc3d48a8fdef08d3ddb9586dfb2ffca1f78e83bfe08b91faadcd4349c99ebf27075594f79736b6dc3b58d943026906e480ae8992d2ced5a67fcab7aca46586ed2a823322261c38b584f14c6994fbbb66557aa4b5457077d80b780a7b245b03ab01600000963ebab2040cd4b5473a3fe89ca758ffd495f70d5f11b3722f0e452a573aad8bb76165fced040e20d81fd6704bcbf43b713b25940b3ce32887fa14510600c05a384533c464478784d9b334f7effb9b9652a4a2cd5ca713faad18e225267811f12c91b03ec75af17dfd13e8953ebd48fdbfb9253da157d4db50b6ebcfc447c9e4dcd599a32d6c0f543f25dba27a21dbbabc3be7fccbafc443236f8c594472156c3b6c825c5a377be9bd7b0893e98bdabbd5642551183162a661e6fe050c74a5fc19b67fe724a5a1f1ad3cf65d0e59f26e50b45d2bfe2431fe58cc9436c28629e4dd0ef37421c260491682b1f9dc5070af3e5899a7abc0dd772339b3900b9a3d5ab29a7ea23c4dfb2491d2a4e99279675c9b967bc3932d394f25d28cd05ba0293fe5e96d6efc57d4a1240830fe0a087e30a6dc9e70bc2d0c43e1701e87b84e6b83af1dde93a189cd854858185a6e4c27e7eb587a04427acbf371c9a2f794b1d410182356fb555950d6d5a84f384ea0b2c2154ce4d9b6eb6991e481581e39383c67aa29ff7e89562a08ae438ef3245a9ae5aa611ceb1bd6e3bb0fc48900e97f2e1ec2848120156b2b46c6f5bd9f45ada303d44543350a002c2aab45fef03947a4ec18f46d8d7762a16a712719531c2b591987e2d2ba7ae8bbc718244b9a2d802a93967f588c781f58ad48c0fbfddb20047655824e10e35315fe24182f0592d11de2606da2e342a604275b9c5674acc773ce0e893a4068957fb7ee4b9afb4343ea139d251ef1a4dce1d97e966584ddf994c1d2ab7d419056c4ee68171c5f2091f5e042a3a4016ea41ad8c5c9097d3711126033d8890703cdc0e7219c6636b44e3574e8fe96eb6a18672004aced0a60342ca6146df617580b80095f8a2931734c9a311f237ca21e88452424f7ad77479a5b9afa2663ce4aec0e079ede81e5658280fac1aa236cb1cee215a99c76b10f176d569376f2414be4d4a61ff66ced95635eac0f1c8285c935f15ddb0739be1af45ca3cf1200009d84d1f126b9d7030a19739c8b2fa2709a473226da25125fa8bb673c6e5b69d468a0c8e8c07b1891e72cff3155cb23cd73c9871ad410c7129a9ae80b0985b0b2afdce164d7d23d3514175ca42156f821386b6aa9cedcd0af40d58fbc392116e8e60261d30813cc02c57f50111f26a9929b65aa17b809bb373429d7ef0854b3c4c640daab8509dabad56195bbef79a9f5fc67753db1a3b2cfe81705e2a3a76d30f041a5ce921acec1e4f406c32adb834a5ec00001357aa050edbfe9339be8bd7052f3de5b70273c383236a66b93cb29c6bc4c0328d109cfff4eb7e5b1e555e5eeb44153b848b21f5cc8278df9c495b40c4c377cf7d543b55a896515c4e27cc67dbdeda9fd078bfc897952de8e46a87b756faa5fb8497ff7d74a006589480f1d9eab378c5e38b5e98874b6a12e48d7c77d333a787b99a161dbcca5e17ee542e72f88dba446000a4a2ffef63dc28d0fab1ebc64f9d9207c9021ba0d8c339f4a61f23c1a8abee4a2f96af01885bf7395662d40b2ef8ce9c36455967060b17b781be5b2a37beb8a32c2157572e3d3f6a7509f021ecfe71e010245126495a1ee8c3ea17b4df6af0fd2361b7159d31864026d0db811659b37e6c3eafb59b2fef7eb232e2dc4722def676468ee0f50c2e21e0e40eec6fbf000a9aa3d2431a88e1c2a7faaa18b501a17837203fa25d9471b265411710a35a8232620cd5d16c95e7ed72f2519e582cf69bcdaead17fd2ca6d04a745d61ed7b10fe10f1de96baf90c6e0307648cb94f34f8753f643584125bf5fe754bc3771138ac125e7a2fbdc70c0b2fced1d4188a9b6514f566f6132343233fe653873d3ae14e3c5d15be6e20d6d41c632f176de75054580642ad44b53478b052b1e3f14f619b19f7d46d5ead9921b029cc758e0c7bf43ec61e02a4e91c327bba0e42f6a1a7ac9cb22c60486854c67e862dd4e8b990df1a1f7223f4b80d1215678633d3a1fa231065ea33e710a736c7de616d1ead6304e3605c826adc8ab40f8c6d5f046ffcafc63417997fd645cd667982544393d801d43678e909422e04086c7e7b1e23187ad7926a211d26f47ae2c6cac48c7868dfaf251f0827006fda0105c14854639ae11d7980fc1098ca7467872ae7faf2d26e357d526eff59d6647724116ca57f50581cf00ce5fcacc431fd5b601c19c1fba7fcf22915377edb38ccee6ba61d304641790da9a40a163c9d190721e01f35d3c1598bd4a5d63e299d611a17dfb8b44f293e176d49054f49ca5fdb3331fa664614a469197b2f116cd5ec09398ae41ebad115f64fa61ad9137d23d0f0783618e608fb6fe94393267488ef6c9556fb047863b292475e8f0a74a7cf2362cd064accb49016cfdca4edd430f9878e6019d35e6d2aab4ff460fd924e8fbb6d0fb3cb5da9cb4c7bc48b9f38649a21fa86f81f9d3923a9cede42ee5150b5cd53b40b076d83b3c1f1ff59197afb01c9c44bbee9d955f1505e963cf7b928e5b8c44b304bd0d7a2b813760d3a4c64e299b23bfd82f49d0967002f000006ff543f42dddfcec70c364fecd7274b29828b01d86ca0ff8e441d386135cebb01505bde87804897512378a59c6783e89e879ad431a6cdf1fc82ad7f4d0efa28bfb9f37c25f9eba8ad05fbf9aa473bddc2aa3031a82bfc46935f18f8e9d43f8d12b193a59a079b2b91e6af3ec7a2ca37b2e79db12521904f9b3699e2fc637fc81e85960d48892b2bc6cf66a3902fdda759f908d3dba48e5479f5753a4840f8c97bd1b5554f655ea47711b23018f8548f8f526a4fb228423a5300eea0791de984fcdeea00178f9738fdd6583777b645a2c819814d8a5cdff126c95ae9ae043de1b99ddbc369973f29eddb9f971eafd3e74ac02a6c89d38c2477b804a72a91fa1f721876ec00d8130383e6adf26dbf6e24338ab823fd97079ddb14decf515873ec55f509d306f53007f6e50e351b0258e5b5711ec72ed09e0b3cb51e0fdedb18f9cf68224721836e5fd53ae6bea9df8ccb9ebcad6c39450c8b824237a7fad3296897ccc9ce8fbe731f1bf681a1e67c0fb6f13247eafc852791bd2b349257688835b1828c7d05cd93ceb3e46d03315e40b26da23c4613a5c2cd4fc65f595f87606cb4ffc82972b8134235b5a28d1852b52e10720c46add9426404297a509fc73d4e09441c7b10ab2ef21b1f37f32d4cbeddcf3b3ad9963f879c94bf67b64d22f4b03f57b207d1b3c0aba8a39484015d22cd514e239a2b949e1d05d06ab7f5de43a22fa3fb75d91fefa172f90fd33cff822f4a0dda306b2991a5a5b0eb56158efb8356146c658c76d4b85e057ac10fb4f2f5c3aac7425201f1d91dbcac5abe09d31a853d1021b7fd1bb66c469a0b2e672bd318b08eead7690233a17412a83484dec800ebdf9592230e9dabc27b8db19026d4784a06defa264e61f5c34b6e19395259b4204139cec3e5214c56f9cd7098f9b80677b7f9745b3b0f2142a4214961cb13f23aaec8d7f9307a2b4b291568bf8ca78d7156195ab7469e14352b793a3ec3a5f2b047febb27b04e28ca9d2a3307e6f6d9d197cfbc46a5e281ee7d5ec6b97c0f186d488237b26accf734e2fa0e12b84ed4183b9e86e52d3f8592459dd4f2d2394e1f62f11ce93548f8c1905046ca920f19caec76617cc2552838c21c9d0ccef4b2857661fc166e632f9a68ba6444dd9daae94f4bba4b7b2fbbe886525218b1c6ad4ac84d5058fcc75f900e9d328c21b82567a1c6fcfdf9ce5cb6e0904b602dada3d5f82d03fc53a8afebf464c3170f7d6f7b3f09fa93b1b8d94eb375dd78d0eb9ffbe063875c0b8ac7774c737e7c47c168b6b70f2a25dafe6efc85cc6c5654d2039f49ad28972b1f7a52617abfe24afbc75c0caed7549932a8eef7a4724a8ae76e723d01e7e3f05e454cc2c58c718999e4add3e43d2efd16ac3c3a134807a5c8bc35b52d5f2e586241ca296ba161087a7fbc9ef020abc9d33c7400c51811e8c5f9faa82da4e04fa7cf0ae01996d8878a81913aa70a163b670544b500e928ba18f1a8e006634f451b9950fea65c97617a9f9105a855bf825b0fe31dfa9062bcda06ae19b1b3fd2df799c2ede3abdb7dd27d667c16c2d440315d88a729b6adc4959008596d84ba82aee16a5235a1a887af781141f905d94b1be4a549c9362fcb3e44da3ba6c53d1c00f47817e242ccc5acd0836ce8c6217d67234c627554b6b8d82c1e1b4eebdcb11affef88c9f57471370566ca010380c482ea60808080e00280943333333333333333333333333333333333333333c48275308080820102ce880de0b6b3a7640000843b9aca00c0";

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
        (Address Address, byte[] Code)[] Contracts);

    /// <summary>The header both runs build on, so a replay cannot silently diverge from production.</summary>
    private static BlockHeader ProductionHeader() =>
        Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithGasLimit(30_000_000).TestObject.Header;

    /// <summary>Offers <paramref name="candidates"/> to the real production executor over a pre-state
    /// carrying <paramref name="contracts"/>, and returns what the producer settled on.</summary>
    private static Produced Produce(Transaction[] candidates, params (Address Address, byte[] Code)[] contracts)
    {
        using Chain chain = new(contracts);

        BlockToProduce blockToProduce = new(ProductionHeader(), Array.ConvertAll(candidates, static tx => (MempoolTransaction)tx), []);

        BlockProcessor.BlockProductionTransactionsExecutor executor = new(
            new BuildUpTransactionProcessorAdapter(chain.Processor),
            chain.State,
            new BlockProcessor.BlockProductionTransactionPicker(chain.SpecProvider),
            LimboLogs.Instance,
            NullBlockAccessListManager.Instance,
            NullTxPool.Instance);

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(blockToProduce);
        executor.SetBlockExecutionContext(new BlockExecutionContext(blockToProduce.Header, chain.Spec));
        TxReceipt[] receipts = executor.ProcessTransactions(blockToProduce, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);
        ulong executionGas = receiptsTracer.CumulativeExecutionGasUsed;
        ulong stateGas = receiptsTracer.BlockStateGasUsed;
        receiptsTracer.EndBlockTrace();

        Block producedBlock = new(blockToProduce.Header, blockToProduce.Transactions.Select(static tx => tx.Transaction).ToArray(), []);
        return new Produced(producedBlock, receipts, executionGas, stateGas, contracts);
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
