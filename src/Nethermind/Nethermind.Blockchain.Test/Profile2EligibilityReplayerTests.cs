// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Trie;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

/// <summary>EIP-8369 Profile 2 eligibility replayed at an evaluation index over the node's own wiring.</summary>
/// <remarks>The sender approves only while the storage slot it reads is zero, so the access list decides the
/// verdict by writing that slot, or the sender's nonce or balance, at a chosen block access index.</remarks>
[TestFixture]
public class Profile2EligibilityReplayerTests
{
    private static readonly Address Sender = TestItem.AddressD;
    private static readonly IReleaseSpec Spec = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true };
    private static readonly IReleaseSpec Eip8298Spec = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true, IsEip8298Enabled = true };
    private const ulong BlockSlot = 10_000;

    public static IEnumerable<TestCaseData> Cases
    {
        get
        {
            // Block access index 0 is pre-execution; transaction i writes at index i + 1.
            static TestCaseData Case(string name, byte slot, ReadOnlyAccountChanges? changes, int index, bool eligible) =>
                new(slot, changes, index, eligible) { TestName = name };

            ReadOnlyAccountChanges slotWrittenByTx1 = Changes(storage: [new ReadOnlySlotChanges(0, [new StorageChange(2, 1)])]);
            yield return Case("Eligible before the transaction that invalidates it", 0, slotWrittenByTx1, 1, true);
            yield return Case("Ineligible after the transaction that invalidates it", 0, slotWrittenByTx1, 2, false);
            yield return Case("Pre-execution writes precede index zero", 0,
                Changes(storage: [new ReadOnlySlotChanges(0, [new StorageChange(0, 1)])]), 0, false);

            yield return Case("Later of two writes to one slot at one index is the value read", 0,
                Changes(storage: [new ReadOnlySlotChanges(0, [new StorageChange(1, 1), new StorageChange(1, 0)])]), 2, true);
            yield return Case("Earlier of two writes to one slot at one index is overwritten", 0,
                Changes(storage: [new ReadOnlySlotChanges(0, [new StorageChange(1, 0), new StorageChange(1, 1)])]), 2, false);

            ReadOnlyAccountChanges nonceBumpedByTx0 = Changes(nonces: [new NonceChange(1, 1)]);
            yield return Case("Nonce still matches before the transaction that bumps it", 0, nonceBumpedByTx0, 0, true);
            yield return Case("Nonce mismatch after the transaction that bumps it", 0, nonceBumpedByTx0, 1, false);

            yield return Case("Payer that cannot cover the maximum cost is ineligible", 0,
                Changes(balances: [new BalanceChange(1, UInt256.Zero)]), 1, false);

            yield return Case("Read of the last slot inside the surface is eligible", (byte)(Eip8369Constants.AaVopsSlotCount - 1), null, 0, true);
            yield return Case("Read of the first slot outside the surface is ineligible", (byte)Eip8369Constants.AaVopsSlotCount, null, 0, false);
        }
    }

    [TestCaseSource(nameof(Cases))]
    public async Task Replays_the_validation_prefix_at_the_evaluation_index(byte slot, ReadOnlyAccountChanges? changes, int index, bool eligible)
    {
        using BasicTestBlockchain chain = await CreateChain(slot);
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();
        Block block = ChildOfHead(chain, new ReadOnlyBlockAccessList([changes ?? Changes()], 1));

        Assert.That(IsEligible(replayer, block, FrameTx(), index), Is.EqualTo(eligible));
    }

    [TestCase(true, TestName = "Sponsored prefix whose pay frame target reads its own low slot and holds the escrow is eligible")]
    [TestCase(false, TestName = "Sponsored prefix whose pay frame target is unfunded is ineligible")]
    public async Task Sponsored_prefix_is_judged_on_the_pay_frames_target(bool funded)
    {
        Address sponsor = TestItem.AddressE;
        using BasicTestBlockchain chain = await CreateChain(Approve(FrameFlags.ApproveExecution), worldState =>
        {
            worldState.CreateAccount(sponsor, funded ? 10.Ether : UInt256.Zero);
            worldState.InsertCode(sponsor, ApproveWhileSlotIsZero(0, FrameFlags.ApprovePayment), Spec);
        });
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();
        Transaction tx = FrameTx();
        tx.Frames =
        [
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 100_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, gasLimit: 100_000, UInt256.Zero, default),
        ];

        Assert.That(IsEligible(replayer, ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1)), tx, 0), Is.EqualTo(funded));
    }

    /// <summary>EIP-7805 § Profile 2 predicates takes one successful <c>APPROVE(0x3)</c>, so a prefix reaching the same
    /// approval in two calls is ineligible, though EIP-8141 accepts it.</summary>
    [TestCase(FrameFlags.ApproveExecutionAndPayment, false, true, TestName = "Joint approval from a DELEGATECALL helper is eligible")]
    [TestCase(FrameFlags.ApproveExecution, true, false, TestName = "Execution approval from a DELEGATECALL helper then payment approval is ineligible")]
    public async Task Approval_must_be_joint(FrameFlags helperScope, bool approvePaymentAfter, bool eligible)
    {
        Address helper = TestItem.AddressE;
        byte[] senderCode =
        [
            (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0,
            (byte)Instruction.PUSH20, .. helper.Bytes,
            (byte)Instruction.GAS, (byte)Instruction.DELEGATECALL, (byte)Instruction.POP,
            .. approvePaymentAfter ? Approve(FrameFlags.ApprovePayment) : [(byte)Instruction.STOP],
        ];
        using BasicTestBlockchain chain = await CreateChain(senderCode, worldState =>
        {
            worldState.CreateAccount(helper, UInt256.Zero);
            worldState.InsertCode(helper, Approve(helperScope), Spec);
        });
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();

        Assert.That(IsEligible(replayer, ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1)), FrameTx(), 0), Is.EqualTo(eligible));
    }

    /// <summary>The payer is held to the <c>max_cost</c> execution escrows at the block's base fee, not to <c>max_fee</c>,
    /// so a candidate the block could have included at this index is never judged ineligible.</summary>
    [TestCase(0, true, TestName = "Payer holding exactly the escrow at the block's base fee is eligible")]
    [TestCase(-1, false, TestName = "Payer one wei short of the escrow at the block's base fee is ineligible")]
    public async Task Payer_is_bounded_by_the_escrow_at_the_blocks_base_fee(int offset, bool eligible)
    {
        using BasicTestBlockchain chain = await CreateChain(0);
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();
        Transaction tx = FrameTx();
        BlockHeader header = ChildOfHead(chain, null).Header;
        FrameTxValidation.TryCalculateGasBudget(tx, Spec, out _, out _, out ulong maxGas);
        FrameTxFeeBudget.TryCalculate(tx.MaxFee, tx.MaxPriorityFeePerGas, maxGas, header.BaseFeePerGas, UInt256.Zero, out _, out UInt256 escrow);
        UInt256 balance = offset < 0 ? escrow - 1 : escrow;
        Block block = ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes(balances: [new BalanceChange(1, balance)])], 1));

        Assume.That(escrow, Is.LessThan(tx.MaxFee));
        Assert.That(IsEligible(replayer, block, tx, 1), Is.EqualTo(eligible));
    }

    [Test]
    public async Task The_replay_is_bounded_by_the_forks_verify_gas_cap_whatever_the_local_cap()
    {
        using BasicTestBlockchain chain = await CreateChain(ApproveWhileSlotIsZero(0), localMaxVerifyGas: 1);
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();

        Assert.That(IsEligible(replayer, ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1)), FrameTx(), 0), Is.True);
    }

    [Test]
    public async Task Max_fee_below_the_required_max_fee_at_the_blocks_base_fee_is_ineligible()
    {
        using BasicTestBlockchain chain = await CreateChain(0);
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();
        Transaction tx = FrameTx();
        Block block = ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1));
        FrameTxValidation.TryCalculateGasBudget(tx, Spec, out _, out _, out ulong maxGas);
        block.Header.BaseFeePerGas = tx.MaxFee / maxGas + 1;

        Assert.That(IsEligible(replayer, block, tx, 0), Is.False);
    }

    /// <summary>EIP-8369 Profile 2 bounds the prefix by <c>MAX_VERIFY_GAS_PER_TX</c>, not EIP-8141's mempool
    /// <c>MAX_VERIFY_GAS</c>, so a prefix spending between the two is ineligible.</summary>
    /// <remarks>The frame declares 290,000, under <c>MAX_VERIFY_GAS</c>; the wide expansion alone runs past
    /// <c>MAX_VERIFY_GAS_PER_TX</c>, which a replayer under the mempool bound would let through.</remarks>
    [TestCase(64UL, true, TestName = "Prefix well under MAX_VERIFY_GAS_PER_TX is eligible")]
    [TestCase(11_000UL, false, TestName = "Prefix over MAX_VERIFY_GAS_PER_TX but under MAX_VERIFY_GAS is ineligible")]
    public async Task Prefix_is_bounded_by_the_profile_2_cap(ulong memoryWords, bool eligible)
    {
        using BasicTestBlockchain chain = await CreateChain(ExpandMemoryThenApprove(memoryWords));
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();

        Transaction tx = FrameTx(verifyGas: 290_000);
        Assert.That(IsEligible(replayer, ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1)), tx, 0), Is.EqualTo(eligible));
    }

    /// <summary>EIP-8369 § Attesters takes <c>current_slot</c> from the block itself, so the canonical
    /// <c>recent_root_verify</c> frame accepts a reference exactly <c>RECENT_ROOT_USABLE_WINDOW</c> slots back,
    /// and rejects one at the block's own slot.</summary>
    [TestCase(BlockSlot - Eip8272Constants.RecentRootUsableWindow, true, TestName = "Recent root at the oldest usable slot is eligible")]
    [TestCase(BlockSlot - 1, true, TestName = "Recent root one slot back is eligible")]
    [TestCase(BlockSlot, false, TestName = "Recent root at the block's own slot is ineligible")]
    public async Task Recent_roots_are_anchored_at_the_blocks_own_slot(ulong referenceSlot, bool eligible)
    {
        ValueHash256 sourceId = Keccak.Compute("source").ValueHash256;
        ValueHash256 root = Keccak.Compute("root").ValueHash256;
        using BasicTestBlockchain chain = await CreateChain(ApproveWhileSlotIsZero(0), worldState =>
        {
            worldState.CreateAccountIfNotExists(Eip8272Constants.RecentRootAddress, UInt256.Zero, 1);
            worldState.InsertCode(Eip8272Constants.RecentRootAddress, Eip8272Constants.RecentRootCode, Spec);
            worldState.Set(RecentRootStore.ReferenceCell(sourceId, referenceSlot), RecentRootStore.EntryHash(sourceId, referenceSlot, root).ToUInt256());
        });
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();

        Transaction tx = FrameTx();
        tx.Frames = [FrameTxTestFrames.RecentRootVerify(50_000, (sourceId, referenceSlot, root)), .. tx.Frames!];
        Assert.That(IsEligible(replayer, ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1)), tx, 0), Is.EqualTo(eligible));
    }

    public enum SetCodeFromTarget { HashRead, CalledPastIt, CalledIntoIt }

    /// <summary>EIP-8369 replay judges one fixed state, so a target whose code merely holds <c>SETCODEFROM</c> cannot excuse
    /// an omission; running <c>SETCODEFROM</c> in the prefix still makes the candidate ineligible.</summary>
    [TestCase(SetCodeFromTarget.HashRead, true, TestName = "EXTCODEHASH of an undelegated contract holding SETCODEFROM is eligible")]
    [TestCase(SetCodeFromTarget.CalledPastIt, true, TestName = "Call into a contract that stops before its SETCODEFROM is eligible")]
    [TestCase(SetCodeFromTarget.CalledIntoIt, false, TestName = "Call into a contract that runs SETCODEFROM is ineligible")]
    public async Task Code_holding_SETCODEFROM_does_not_excuse_an_omission_unless_it_runs(SetCodeFromTarget kind, bool eligible)
    {
        Address target = TestItem.AddressE;
        byte[] targetCode = kind == SetCodeFromTarget.CalledIntoIt
            ? Prepare.EvmCode.SETCODEFROM(TestItem.AddressF).STOP().Done
            : Prepare.EvmCode.STOP().SETCODEFROM(TestItem.AddressF).Done;
        Prepare touch = kind == SetCodeFromTarget.HashRead
            ? Prepare.EvmCode.PushData(target).Op(Instruction.EXTCODEHASH).Op(Instruction.POP)
            : Prepare.EvmCode.Call(target, 50_000).Op(Instruction.POP);
        byte[] approve = [(byte)Instruction.PUSH1, (byte)FrameFlags.ApproveExecutionAndPayment, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.APPROVE];
        using BasicTestBlockchain chain = await CreateChain([.. touch.Done, .. approve], worldState =>
        {
            worldState.CreateAccount(target, 0);
            worldState.InsertCode(target, targetCode, Eip8298Spec);
        }, spec: Eip8298Spec);
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();
        Block block = ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1));

        Assert.That(replayer.AreEligible(block, [(FrameTx(), 0)], Eip8298Spec)[0], Is.EqualTo(eligible));
    }

    public enum DeployFactory { Contract, Codeless, Delegated }

    /// <summary>EIP-7805 replay: the deploy frame's factory is a dependency of the deployment, so it must be a contract
    /// whose code no authority can change. A delegated factory CREATEs the same sender as the contract it delegates to,
    /// so only the factory rule tells them apart.</summary>
    [TestCase(DeployFactory.Contract, true, TestName = "Deploy frame through a contract factory is eligible")]
    [TestCase(DeployFactory.Codeless, false, TestName = "Deploy frame through a codeless factory is ineligible")]
    [TestCase(DeployFactory.Delegated, false, TestName = "Deploy frame through a delegated factory is ineligible")]
    public async Task Deploy_frame_factory_must_be_an_undelegated_contract(DeployFactory kind, bool eligible)
    {
        Address factory = TestItem.AddressE;
        Address delegate_ = TestItem.AddressF;
        Address deployed = ContractAddress.From(factory, 0);
        byte[] approve = [(byte)Instruction.PUSH1, (byte)FrameFlags.ApproveExecutionAndPayment, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.APPROVE];
        byte[] create = Prepare.EvmCode.Create(Prepare.EvmCode.ForInitOf(approve).Done, 0).Done;
        using BasicTestBlockchain chain = await CreateChain([], worldState =>
        {
            worldState.CreateAccount(deployed, 10.Ether);
            switch (kind)
            {
                case DeployFactory.Contract:
                    worldState.CreateAccount(factory, 0);
                    worldState.InsertCode(factory, create, Spec);
                    break;
                case DeployFactory.Delegated:
                    worldState.CreateAccount(delegate_, 0);
                    worldState.InsertCode(delegate_, create, Spec);
                    worldState.CreateAccount(factory, 0);
                    worldState.InsertCode(factory, (byte[])[.. Eip7702Constants.DelegationHeader, .. delegate_.Bytes], Spec);
                    break;
            }
        });
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();

        Transaction tx = FrameTx();
        tx.SenderAddress = deployed;
        tx.Frames = [new TxFrame(FrameMode.Default, FrameFlags.None, factory, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default), .. tx.Frames!];

        Assert.That(IsEligible(replayer, ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1)), tx, 0), Is.EqualTo(eligible));
    }

    /// <summary>With no access list there is no state to reconstruct, which neither excuses the omission nor decides it.</summary>
    [Test]
    public async Task A_block_without_an_access_list_leaves_the_candidate_undecided()
    {
        using BasicTestBlockchain chain = await CreateChain(slot: (byte)Eip8369Constants.AaVopsSlotCount);
        IProfile2EligibilityReplayer replayer = chain.Container.Resolve<IProfile2EligibilityReplayer>();

        Assert.That(IsEligible(replayer, ChildOfHead(chain, null), FrameTx(), 0), Is.Null);
    }

    /// <summary>Several candidates at several indices, in no particular order, reconstruct the block's state
    /// once and still see each index's own state.</summary>
    [Test]
    public async Task A_batch_reconstructs_the_state_once_and_judges_each_index_on_its_own_state()
    {
        using BasicTestBlockchain chain = await CreateChain(slot: 0);
        CountingEnvFactory envFactory = new(chain.Container.Resolve<IReadOnlyTxProcessingEnvFactory>());
        using Profile2EligibilityReplayer replayer = new(envFactory, chain.Container.Resolve<IEthereumEcdsa>(), LimboLogs.Instance);
        Block block = ChildOfHead(chain, new ReadOnlyBlockAccessList(
            [Changes(storage: [new ReadOnlySlotChanges(0, [new StorageChange(2, 1), new StorageChange(3, 0)])])], 1));

        bool?[] eligible = replayer.AreEligible(block,
            [(FrameTx(), 2), (FrameTx(), 0), (FrameTx(), 1), (FrameTx(), 0), (FrameTx(), 2), (FrameTx(), 1), (FrameTx(), 3)], Spec);

        using (Assert.EnterMultipleScope())
        {
            // Slot 0 is set by transaction 1 and cleared by transaction 2, so only index 2 sees it set.
            Assert.That(eligible, Is.EqualTo(new bool?[] { false, true, true, true, false, true, true }));
            Assert.That(envFactory.ScopesBuilt, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task A_state_fault_mid_batch_keeps_the_verdicts_reached_and_leaves_the_rest_undecided()
    {
        using BasicTestBlockchain chain = await CreateChain(slot: 0);
        FaultingOnSecondReplayEnvFactory envFactory = new(chain.Container.Resolve<IReadOnlyTxProcessingEnvFactory>());
        using Profile2EligibilityReplayer replayer = new(envFactory, chain.Container.Resolve<IEthereumEcdsa>(), LimboLogs.Instance);
        Block block = ChildOfHead(chain, new ReadOnlyBlockAccessList([Changes()], 1));

        bool?[] eligible = replayer.AreEligible(block, [(FrameTx(), 1), (FrameTx(), 0)], Spec);

        Assert.That(eligible, Is.EqualTo(new bool?[] { null, true }));
    }

    /// <summary>Fails the second replay of a batch with the fault a trie node pruned mid-batch raises.</summary>
    private sealed class FaultingOnSecondReplayEnvFactory(IReadOnlyTxProcessingEnvFactory inner) : IReadOnlyTxProcessingEnvFactory
    {
        public IReadOnlyTxProcessorSource Create() => new Source(inner.Create());

        private sealed class Source(IReadOnlyTxProcessorSource inner) : IReadOnlyTxProcessorSource
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                scope = inner.TryBuildAtTarget(targetBlock, out IReadOnlyTxProcessingScope? built) ? new Scope(built) : null;
                return scope is not null;
            }

            public void Dispose() => inner.Dispose();
        }

        private sealed class Scope(IReadOnlyTxProcessingScope inner) : IReadOnlyTxProcessingScope, ITransactionProcessor
        {
            private int _replays;

            public ITransactionProcessor TransactionProcessor => this;
            public IWorldState WorldState => inner.WorldState;

            public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options) =>
                ++_replays == 2 ? throw new TrieException("node pruned") : inner.TransactionProcessor.Process(transaction, txTracer, options);

            public void SetBlockExecutionContext(BlockHeader blockHeader) => inner.TransactionProcessor.SetBlockExecutionContext(blockHeader);
            public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) => inner.TransactionProcessor.SetBlockExecutionContext(in blockExecutionContext);
            public void Dispose() => inner.Dispose();
        }
    }

    /// <summary>Counts the parent-state scopes the replayer opens, each one a reconstruction of the block's state.</summary>
    private sealed class CountingEnvFactory(IReadOnlyTxProcessingEnvFactory inner) : IReadOnlyTxProcessingEnvFactory
    {
        public int ScopesBuilt { get; private set; }

        public IReadOnlyTxProcessorSource Create() => new CountingSource(inner.Create(), this);

        private sealed class CountingSource(IReadOnlyTxProcessorSource inner, CountingEnvFactory owner) : IReadOnlyTxProcessorSource
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                owner.ScopesBuilt++;
                return inner.TryBuildAtTarget(targetBlock, out scope);
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private static bool? IsEligible(IProfile2EligibilityReplayer replayer, Block block, Transaction tx, int index) =>
        replayer.AreEligible(block, [(tx, index)], Spec)[0];

    private static Task<BasicTestBlockchain> CreateChain(byte slot) => CreateChain(ApproveWhileSlotIsZero(slot));

    private static Task<BasicTestBlockchain> CreateChain(byte[] senderCode, Action<IWorldState>? genesis = null, ulong? localMaxVerifyGas = null, IReleaseSpec? spec = null) => BasicTestBlockchain.Create(builder =>
    {
        builder.AddSingleton<ISpecProvider>(new TestSpecProvider(spec ?? Spec));
        if (localMaxVerifyGas is { } cap) builder.AddSingleton<IBlocksConfig>(new BlocksConfig { FocilProfile2MaxVerifyGas = cap });
        builder.AddScoped<IGenesisPostProcessor, IWorldState, ISpecProvider>((worldState, specProvider) =>
            new FunctionalGenesisPostProcessor(_ =>
            {
                worldState.CreateAccount(Sender, 10.Ether);
                worldState.InsertCode(Sender, senderCode, specProvider.GenesisSpec);
                genesis?.Invoke(worldState);
                worldState.RecalculateStateRoot();
            }));
    });

    private static Block ChildOfHead(BasicTestBlockchain chain, ReadOnlyBlockAccessList? blockAccessList)
    {
        BlockHeader head = chain.BlockTree.Head!.Header;
        Block block = Build.A.Block
            .WithParent(head)
            .WithTimestamp(head.Timestamp + 12)
            .WithGasLimit(30_000_000)
            .WithSlotNumber(BlockSlot)
            .WithTransactions(Build.A.Transaction.TestObject, Build.A.Transaction.WithNonce(1).TestObject)
            .TestObject;
        block.BlockAccessList = blockAccessList;
        return block;
    }

    private static ReadOnlyAccountChanges Changes(
        ReadOnlySlotChanges[]? storage = null, NonceChange[]? nonces = null, BalanceChange[]? balances = null) =>
        new(Sender, storage ?? [], [], balances ?? [], nonces ?? [], []);

    // SLOAD(slot); nonzero jumps to a revert, zero approves execution and payment.
    private static byte[] ApproveWhileSlotIsZero(byte slot, FrameFlags scope = FrameFlags.ApproveExecutionAndPayment) =>
    [
        (byte)Instruction.PUSH1, slot, (byte)Instruction.SLOAD,
        (byte)Instruction.PUSH1, 0x0e, (byte)Instruction.JUMPI,
        (byte)Instruction.PUSH1, (byte)scope,
        (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.APPROVE,
        (byte)Instruction.STOP,
        (byte)Instruction.JUMPDEST, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.REVERT,
    ];

    private static byte[] Approve(FrameFlags scope) =>
        [(byte)Instruction.PUSH1, (byte)scope, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.APPROVE, (byte)Instruction.STOP];

    // Expands memory to the given number of words with one MLOAD, then approves execution and payment.
    private static byte[] ExpandMemoryThenApprove(ulong words)
    {
        ulong offset = (words - 1) * 32;
        return
        [
            (byte)Instruction.PUSH3, (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset,
            (byte)Instruction.MLOAD, (byte)Instruction.POP,
            (byte)Instruction.PUSH1, (byte)FrameFlags.ApproveExecutionAndPayment,
            (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.APPROVE,
            (byte)Instruction.STOP,
        ];
    }

    private static Transaction FrameTx(ulong verifyGas = 100_000) => new()
    {
        Type = TxType.FrameTx,
        ChainId = TestBlockchainIds.ChainId,
        Nonce = 0,
        SenderAddress = Sender,
        Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: verifyGas, UInt256.Zero, default)],
        FrameSignatures = [],
        GasPrice = 1.GWei,
        DecodedMaxFeePerGas = 1.GWei,
        MaxFee = 1.Ether,
    };
}
