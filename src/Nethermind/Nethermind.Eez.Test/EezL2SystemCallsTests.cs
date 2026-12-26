// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using Autofac;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezL2SystemCallsTests
{
    private static readonly Address[] ConsensusAccounts =
        [Eip4788Constants.BeaconRootsAddress, Eip7002Constants.WithdrawalRequestPredeployAddress, Eip7251Constants.ConsolidationRequestPredeployAddress];
    private static readonly byte[] Counter = [0x5f, 0x54, 0x60, 1, 0x01, 0x5f, 0x55, 0x5f, 0x5f, 0xf3];

    [TestCase("ethereum", false, 11, 11)]
    [TestCase("legacy", false, 11, 10, TestName = "Legacy_NeverReadsExecutionRequests_EvenWithPredeployCode")]
    [TestCase("l2", false, 10, 10)]
    [TestCase("l2", true, 10, 10)]
    public void Process_EmptyBlock_PreservesHistoryAndSelectedConsensusRules(string profile, bool missingProofs, int beaconRoots, int requests) =>
        Assert.That(Process(profile, missingProofs), Is.EqualTo(new UInt256[] { (uint)beaconRoots, (uint)requests, (uint)requests }),
            "actual predeploy code writes in the controls but is never read or executed in the selected L2 mode");

    [Test]
    public void Process_LegacyWithoutConsensusProofs_Rejects() =>
        Assert.That(() => Process("legacy", true), Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("unwitnessed consensus account"));

    private static IEnumerable<TestCaseData> EmptyRequestsCases()
    {
        yield return new TestCaseData(Cancun.Instance, 1UL, false).SetName("PrePragueBlock_LeavesRequestsUnchanged");
        yield return new TestCaseData(Osaka.Instance, 0UL, false).SetName("OsakaGenesis_LeavesRequestsUnchanged");
        yield return new TestCaseData(Osaka.Instance, 1UL, true).SetName("OsakaBlock_CommitsToNoRequests");
    }

    [TestCaseSource(nameof(EmptyRequestsCases))]
    public void EmptyExecutionRequestsProcessor_CommitsToNoRequestsOnlyWhenRequestsAreEnabled(IReleaseSpec spec, ulong number, bool commits)
    {
        byte[][] original = [[1]];
        Block block = Build.A.Block.WithNumber(number).TestObject;
        block.ExecutionRequests = original;
        EezEmptyExecutionRequestsProcessor.Instance.ProcessExecutionRequests(block, Substitute.For<IWorldState>(), [], spec);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(block.Header.RequestsHash, commits ? Is.EqualTo(ExecutionRequestExtensions.EmptyRequestsHash) : Is.Null);
        Assert.That(block.ExecutionRequests, commits ? Is.Empty : Is.SameAs(original));
    }

    [Test]
    public void Rules_CopyPreservesIdentityAndLeavesLegacyUnchanged()
    {
        using JsonDocument genesis = JsonDocument.Parse("{\"config\":{\"feeCollector\":\"0x0000000000000000000000000000000000000001\"}}");
        EezChainRules original = EezChainRules.FromGenesis(genesis.RootElement);
        EezChainRules selected = original.WithoutConsensusLayerCalls();
        Assert.That((selected.Eezl2Address, selected.FeeCollector, selected.Schedule, selected.CallsBeaconRootsContract, original.CallsBeaconRootsContract),
            Is.EqualTo((original.Eezl2Address, original.FeeCollector, original.Schedule, false, true)));
    }

    [Test]
    public void Rules_CopyPreservesRollupXSchedule()
    {
        RollupXSchedule schedule = new(2, 6, new RollupXL1Reference(1, 10, TestItem.KeccakA, 100, TestItem.KeccakB), 100);
        EezChainRules original = EezChainRules.NativeRollupX(schedule, Address.FromNumber(123));
        EezChainRules selected = original.WithoutConsensusLayerCalls();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(selected.Schedule, Is.SameAs(schedule));
        Assert.That((selected.Eezl2Address, selected.IsRollupX), Is.EqualTo((original.Eezl2Address, true)));
    }

    private static UInt256 ReadStorage(IWorldState state, Address address)
    {
        state.Get(new StorageCell(address, UInt256.Zero), out UInt256 value);
        return value;
    }

    private static UInt256[] Process(string profile, bool missingProofs)
    {
        IReleaseSpec spec = Osaka.Instance;
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable stateScope = state.BeginScope(IWorldState.PreGenesis);
        foreach (Address account in ConsensusAccounts)
        {
            state.CreateAccount(account, 0, 1);
            state.InsertCode(account, Counter, spec);
            state.Set(new StorageCell(account, UInt256.Zero), 10);
        }
        state.CreateAccount(Eip2935Constants.BlockHashHistoryAddress, 0, 1);
        state.InsertCode(Eip2935Constants.BlockHashHistoryAddress, Eip2935Constants.Code, spec);
        state.Commit(spec);
        state.CommitTree(0);
        ContainerBuilder builder = new ContainerBuilder().AddModule(new TestNethermindModule(spec));
        if (profile != "ethereum")
        {
            EezChainRules rules = profile == "l2" ? EezChainRules.Rollup0.WithoutConsensusLayerCalls() : EezChainRules.Rollup0;
            builder.AddModule(EezTestProfiles.CreateModule(new EezConfig(), rules));
        }
        builder.AddSingleton<IBlockValidator>(Always.Valid);
        using IContainer container = builder.Build();
        IWorldState executionState = missingProofs ? new MissingConsensusProofs(state) : state;
        using ILifetimeScope scope = container.BeginLifetimeScope(processing => processing
            .AddSingleton(executionState)
            .AddModule(container.Resolve<IBlockValidationModule[]>()));
        Block block = Build.A.Block.WithNumber(1).WithParentHash(TestItem.KeccakA).WithGasLimit(30_000_000).WithWithdrawals(0).TestObject;
        block.Header.ParentBeaconBlockRoot = Keccak.Zero;
        block.Header.RequestsHash = ExecutionRequestExtensions.EmptyRequestsHash;
        block.Header.IsPostMerge = true;
        (Block processed, TxReceipt[] receipts) = scope.Resolve<IBlockProcessor>().ProcessOne(block, ProcessingOptions.None, NullBlockTracer.Instance, spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((receipts.Length, processed.Header.RequestsHash), Is.EqualTo((0, ExecutionRequestExtensions.EmptyRequestsHash)));
            Assert.That(ReadStorage(state, Eip2935Constants.BlockHashHistoryAddress), Is.EqualTo(TestItem.KeccakA.ToUInt256()),
                "the EIP-2935 parent hash update remains active before transactions");
            if (profile == "l2")
            {
                Assert.That(scope.Resolve<IBeaconBlockRootHandler>(), Is.SameAs(NoBeaconRootsCall.Instance));
                Assert.That(scope.Resolve<IRewardCalculator>(), Is.SameAs(NoBlockRewards.Instance));
            }
        }
        return Array.ConvertAll(ConsensusAccounts, account => ReadStorage(state, account));
    }

    private sealed class MissingConsensusProofs(IWorldState state) : WorldStateDecorator(state)
    {
        public override bool AccountExists(Address address) => base.AccountExists(Witnessed(address));

        public override ref readonly ValueHash256 GetCodeHash(Address address) => ref base.GetCodeHash(Witnessed(address));

        private static Address Witnessed(Address address) =>
            Array.IndexOf(ConsensusAccounts, address) >= 0 ? throw new InvalidOperationException("unwitnessed consensus account") : address;
    }

    [Test]
    public void Process_OrdinaryProtocolDonationsAndSpending_ClearsAtBlockEnd()
    {
        EezChainRules rules = HistoryRules(ApplicationHistoryChain());
        WithProcessor(rules, (scope, state, _, header) =>
        {
            Address manager = rules.Eezl2Address;
            Address recipient = Address.FromNumber(9876);
            byte[] probe = Prepare.EvmCode.PushData(Address.SystemUser).Op(Instruction.BALANCE).PushData(0).Op(Instruction.SSTORE)
                .PushData(manager).Op(Instruction.BALANCE).PushData(1).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
            byte[] spender = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(5)
                .PushData(recipient).Op(Instruction.GAS).Op(Instruction.CALL).Op(Instruction.POP).Op(Instruction.STOP).Done;
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether);
            state.CreateAccount(manager, 5, 2);
            state.InsertCode(manager, spender, Osaka.Instance);
            state.Set(new StorageCell(manager, UInt256.One), 17);
            state.CreateAccount(TestItem.AddressB, 0, 1);
            state.InsertCode(TestItem.AddressB, probe, Osaka.Instance);
            state.Commit(Osaka.Instance);
            TxReceipt[] receipts = ExecuteHistory(scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>(), new Block(header,
                [UserTx(0, Address.SystemUser, 7, 200_000), UserTx(1, TestItem.AddressB, 0, 200_000), UserTx(2, manager, 0, 200_000)], []));
            state.Get(new StorageCell(manager, UInt256.One), out UInt256 preserved);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReadStorage(state, TestItem.AddressB), Is.EqualTo((UInt256)7), "ordinary donation remains visible within its block");
                state.Get(new StorageCell(TestItem.AddressB, UInt256.One), out UInt256 managerSeen);
                Assert.That(managerSeen, Is.EqualTo((UInt256)5));
                Assert.That(state.GetBalance(recipient), Is.EqualTo((UInt256)5),
                    "only block-end cleanup permits spending the existing protocol balance during the block");
                Assert.That((state.GetBalance(Address.SystemUser), state.GetBalance(manager), state.GetNonce(manager), state.GetCodeHash(manager), preserved, header.GasUsed),
                    Is.EqualTo((UInt256.Zero, UInt256.Zero, 2UL, ValueKeccak.Compute(spender), (UInt256)17, receipts[^1].GasUsedTotal)));
                Assert.That(state.GetBalance(rules.FeeCollector!), Is.GreaterThan(UInt256.Zero));
                Assert.That(receipts, Has.All.Property(nameof(TxReceipt.StatusCode)).EqualTo(StatusCode.Success).And.All.Property(nameof(TxReceipt.Logs)).Empty);
            }
        });
    }

    [Test]
    public void Process_EmptyNativeBlock_ClearsBalancesAfterGenesisOnly([Values(0UL, 1UL)] ulong number)
    {
        EezChainRules rules = HistoryRules(ApplicationHistoryChain());
        WithProcessor(rules, (scope, state, _, header) =>
        {
            state.CreateAccount(Address.SystemUser, 7);
            state.CreateAccount(rules.Eezl2Address, 5, 2);
            state.InsertCode(rules.Eezl2Address, new byte[] { 0x00 }, Osaka.Instance);
            state.CreateAccount(rules.FeeCollector!, 23);
            state.Commit(Osaka.Instance);
            header.Number = number;
            TxReceipt[] receipts = ExecuteHistory(scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>(), new Block(header, [], []));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(receipts, Is.Empty);
                Assert.That((header.GasUsed, state.GetBalance(Address.SystemUser), state.AccountExists(Address.SystemUser), state.GetBalance(rules.Eezl2Address),
                        state.GetNonce(rules.Eezl2Address), state.GetBalance(rules.FeeCollector!)),
                    Is.EqualTo((0UL, number == 0 ? (UInt256)7 : UInt256.Zero, number == 0, number == 0 ? (UInt256)5 : UInt256.Zero, 2UL, (UInt256)23)));
            }
        });
    }
}
