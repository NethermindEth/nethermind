// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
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

    /// <summary>EIP-8141 verifies dependencies against the block's pre-state, so a producer must not seal a claim on
    /// a verifier deployed earlier in the same block, however the claim verifies when its transaction runs.</summary>
    [TestCase(true, TestName = "A claim on a verifier deployed earlier in the block is left out of the produced block")]
    [TestCase(false, TestName = "A claim on a verifier in the pre-state is produced")]
    public void Produced_block_verifies_custom_claims_against_the_pre_state(bool deployedInBlock)
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(Inert).Done;
        Address verifier = deployedInBlock ? ContractAddress.From(Observer, new byte[32], initCode) : SecondObserver;
        Transaction deploy = FrameTx(Sender,
            SelfApprove(),
            new TxFrame(FrameMode.Sender, 0, Observer, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));
        Transaction claimant = FrameTx(Sender, SelfApprove());
        claimant.FrameClaims = [new TxFrameClaim(verifier, default, Keccak.OfAnEmptyString.BytesToArray(), gasLimit: 50_000, witnessLength: 0)];
        claimant.ClaimWitnesses = [[]];
        claimant = WithNonce(claimant, 1);

        Produced produced = Produce([deploy, claimant], generateAccessList: true,
            [(Observer, Prepare.EvmCode.ForCreate2Of(initCode).Op(Instruction.STOP).Done), (SecondObserver, Inert)]);

        Assert.That(produced.Block.Transactions.Select(static tx => tx.Hash),
            Is.EqualTo(deployedInBlock ? new[] { deploy.Hash } : [deploy.Hash, claimant.Hash]));
        Assert.That(() => Validate(produced), Throws.Nothing);
    }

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

    /// <summary>The processor a block with an access list executes on, built per worker rather than resolved, verifies a
    /// leanSPHINCS claim with the node's verifier as the resolved processor does.</summary>
    [Test]
    public void LeanSphincs_claim_is_verified_with_the_registered_verifier([Values] bool accessListProcessor)
    {
        CountingLeanSphincsVerifier leanSphincs = new();
        using Chain chain = new(leanSphincs);
        Transaction tx = FrameTx(SelfApprove());
        tx.FrameClaims = [new TxFrameClaim(Eip8141Constants.LeanSphincsVerifierAddress, TestItem.KeccakA.BytesToArray(), default, 0, 0)];
        tx.ClaimWitnesses = [new byte[Eip8141Constants.LeanSphincsSignatureSize]];
        tx.Hash = tx.CalculateHash();
        (ITransactionProcessor processor, _, IDisposable virtualMachine) = accessListProcessor
            ? chain.BalTxProcessorFactory.Create(chain.State, parallel: false)
            : (chain.Processor, null!, null!);

        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(ProductionHeader(), chain.Spec), NullTxTracer.Instance);
        virtualMachine?.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(leanSphincs.Calls, Is.EqualTo(1));
        }
    }

    /// <summary>The native leanSPHINCS verifier is registered on every platform: where its library is missing it reaches
    /// no verdict, where an unavailable verifier would reject a valid claim.</summary>
    [Test]
    public void LeanSphincs_verifier_is_the_native_one()
    {
        using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule(Eip8141Prototype.Instance)).Build();

        Assert.That(container.Resolve<ILeanSphincsVerifier>(), Is.SameAs(NativeLeanSphincsVerifier.Instance));
    }

    /// <summary>A block whose leanSPHINCS claim the verifier cannot check, as without the native library, reaches no
    /// verdict, so the node never caches a valid block as bad; a claim the verifier rejects invalidates the block.</summary>
    [Test]
    public async Task LeanSphincs_claim_the_verifier_cannot_check_leaves_the_block_without_a_verdict([Values] bool backendFault)
    {
        Address claimant = TestItem.AddressD;
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Eip8141Prototype.Instance) { AllowTestChainOverride = false })
            .AddSingleton<ILeanSphincsVerifier>(new FaultingLeanSphincsVerifier(backendFault))
            .WithGenesisPostProcessor((_, state, specProvider) =>
            {
                state.CreateAccount(claimant, 100.Ether);
                state.InsertCode(claimant, Prepare.EvmCode
                    .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done, specProvider.GenesisSpec);
            }));
        // A produced empty child of the head, never suggested, supplies the header the block extends.
        chain.Timestamper.Add(TimeSpan.FromSeconds(12));
        Block template = (await chain.BlockProducer.BuildBlock(chain.BlockTree.Head!.Header))!;

        Transaction tx = FrameTx(claimant, SelfApprove());
        tx.FrameClaims = [new TxFrameClaim(Eip8141Constants.LeanSphincsVerifierAddress, TestItem.KeccakA.BytesToArray(), TestItem.KeccakB.BytesToArray(), 0, 0)];
        tx.ClaimWitnesses = [new byte[Eip8141Constants.LeanSphincsSignatureSize]];
        tx.Hash = tx.CalculateHash();
        BlockHeader header = template.Header.Clone();
        header.TxRoot = TxTrie.CalculateRoot([tx]);
        Block block = new(header, new BlockBody([tx], [], template.Withdrawals));
        FrameTxDependencyProof.Build(block);
        header.Hash = header.CalculateHash();

        TaskCompletionSource<BlockRemovedEventArgs> removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.BlockRemoved += (_, e) => { if (e.BlockHash == block.Hash) removed.TrySetResult(e); };
        Assert.That(chain.BlockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
        BlockRemovedEventArgs result = await removed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        IEnumerable<Block> badBlocks = chain.Container.Resolve<IBadBlockStore>().GetAll();
        using (Assert.EnterMultipleScope())
        {
            if (backendFault)
            {
                Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Exception));
                Assert.That(result.Exception, Is.TypeOf<NativeLeanBackendException>());
                Assert.That(badBlocks, Is.Empty);
            }
            else
            {
                Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.ProcessingError), "positive control: a rejected claim invalidates the block");
                Assert.That(badBlocks.Select(static b => b.Hash), Does.Contain(block.Hash));
            }
        }
    }

    private sealed class FaultingLeanSphincsVerifier(bool backendFault) : ILeanSphincsVerifier
    {
        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
            backendFault ? throw new NativeLeanBackendException("native Lean backend unavailable") : false;
    }

    /// <summary>The node's registered leanSPHINCS verifier accepts a real witness and rejects a tampered one, through the
    /// validation executor DI builds.</summary>
    [Test]
    [Platform("Linux", Reason = "Nethermind.Crypto.Lean ships its native library and vectors for Linux only")]
    public void LeanSphincs_claim_is_verified_by_the_native_verifier([Values] bool tampered)
    {
        string vectors = Path.Combine(AppContext.BaseDirectory, "lean-vectors");
        byte[] publicKey = File.ReadAllBytes(Path.Combine(vectors, "sphincs-key.bin"));
        byte[] message = File.ReadAllBytes(Path.Combine(vectors, "sphincs-message.bin"));
        // The vector is a native witness: the public key ahead of the signature.
        byte[] signature = File.ReadAllBytes(Path.Combine(vectors, "sphincs-signature.bin"))[publicKey.Length..];
        if (tampered) signature[^1] ^= 1;
        using Chain chain = new();
        Transaction tx = FrameTx(SelfApprove());
        tx.FrameClaims = [new TxFrameClaim(Eip8141Constants.LeanSphincsVerifierAddress, publicKey, message, 0, 0)];
        tx.ClaimWitnesses = [signature];
        tx.Hash = tx.CalculateHash();

        if (tampered)
        {
            Assert.That(() => ProcessBlock(chain, 1, tx), Throws.InstanceOf<InvalidTransactionException>()
                .With.Message.Contains(FrameTxClaimVerifier.InvalidClaim));
        }
        else
        {
            Assert.That(ProcessBlock(chain, 1, tx).Single().StatusCode, Is.EqualTo(TxFrameReceipt.StatusSuccess));
        }
    }

    private sealed class CountingLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public int Calls { get; private set; }

        public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature)
        {
            Calls++;
            return true;
        }
    }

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
    private static Produced Produce(Transaction[] candidates, params (Address Address, byte[] Code)[] contracts) =>
        Produce(candidates, generateAccessList: false, contracts);

    /// <param name="generateAccessList">Builds the block access list as a producer on an EIP-7928 chain does.</param>
    private static Produced Produce(Transaction[] candidates, bool generateAccessList, (Address Address, byte[] Code)[] contracts)
    {
        using Chain chain = new(contracts);

        BlockToProduce blockToProduce = new(ProductionHeader(), candidates, []);
        IBlockAccessListManager balManager = NullBlockAccessListManager.Instance;
        if (generateAccessList)
        {
            balManager = chain.AccessListManager;
            balManager.PrepareForProcessing(blockToProduce, chain.Spec, ProcessingOptions.ProducingBlock);
        }

        BlockProcessor.BlockProductionTransactionsExecutor executor = new(
            new BuildUpTransactionProcessorAdapter(chain.Processor),
            chain.State,
            new BlockProcessor.BlockProductionTransactionPicker(chain.SpecProvider),
            LimboLogs.Instance,
            balManager,
            NullTxPool.Instance);

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(blockToProduce);
        executor.SetBlockExecutionContext(new BlockExecutionContext(blockToProduce.Header, chain.Spec));
        if (generateAccessList) balManager.Setup(blockToProduce);
        TxReceipt[] receipts = executor.ProcessTransactions(blockToProduce, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);
        ulong executionGas = receiptsTracer.CumulativeExecutionGasUsed;
        ulong stateGas = receiptsTracer.BlockStateGasUsed;
        receiptsTracer.EndBlockTrace();

        Block producedBlock = new(blockToProduce.Header, blockToProduce.Transactions.ToArray(), []);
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
        FrameTxDependencyProof.CheckVerifiersDeployed(replayed, chain.State, chain.Spec);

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

        public Chain(params (Address Address, byte[] Code)[] contracts) : this(leanSphincsVerifier: null, contracts)
        {
        }

        public Chain(ILeanSphincsVerifier? leanSphincsVerifier, params (Address Address, byte[] Code)[] contracts)
        {
            ContainerBuilder builder = new ContainerBuilder().AddModule(new TestNethermindModule(Eip8141Prototype.Instance));
            if (leanSphincsVerifier is not null) builder.AddSingleton(leanSphincsVerifier);
            _container = builder.Build();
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
            foreach ((Address address, byte[] code) in contracts) Deploy(address, code);
            State.Commit(Spec);
            State.CommitTree(0);
        }

        public ISpecProvider SpecProvider { get; }
        public IWorldState State { get; }
        public ITransactionProcessor Processor { get; }
        public IReleaseSpec Spec => SpecProvider.GenesisSpec;
        public IBlockProcessor.IBlockTransactionsExecutor ValidationExecutor => _lifetime.Resolve<IBlockProcessor.IBlockTransactionsExecutor>();
        public IBlockAccessListManager AccessListManager => _lifetime.Resolve<IBlockAccessListManager>();
        public BalTxProcessorFactory BalTxProcessorFactory => _lifetime.Resolve<BalTxProcessorFactory>();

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
            FrameClaims = [],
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
