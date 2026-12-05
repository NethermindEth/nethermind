// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Autofac;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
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
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public class RollupXExecutionTests
{
    private const ulong BlockGasLimit = 30_000_000;
    private static readonly byte[] InvalidCode = [(byte)Instruction.INVALID];
    private static readonly EezChainRules Rules = EezChainRules.NativeRollupX(new RollupXSchedule(1, 5,
        new RollupXL1Reference(10200, 1, TestItem.KeccakA, 0, TestItem.KeccakB), 0), Address.FromNumber(123));

    private ISpecProvider _specProvider = null!;
    private IWorldState _state = null!;
    private IDisposable _stateScope = null!;

    [SetUp]
    public void Setup()
    {
        _specProvider = new EezSpecProvider(new TestSpecProvider(Osaka.Instance), Rules);
        _state = TestWorldStateFactory.CreateForTest();
        _stateScope = _state.BeginScope(IWorldState.PreGenesis);
    }

    [TearDown]
    public void TearDown() => _stateScope.Dispose();

    [TestCase(0UL, 980_000_000UL, TestName = "EmptyParent")]
    [TestCase(BlockGasLimit, 1_020_000_000UL, TestName = "FullParent")]
    public void BaseFee_RollupXChain_MovesByOneFiftieth(ulong parentGasUsed, ulong expectedWei)
    {
        BlockHeader parent = Build.A.BlockHeader.WithGasLimit(BlockGasLimit).WithGasUsed(parentGasUsed).WithBaseFee(1.GWei).TestObject;
        IReleaseSpec spec = _specProvider.GetSpec(parent);

        UInt256 baseFee = BaseFeeCalculator.Calculate(parent, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.BaseFeeMaxChangeDenominator, Is.EqualTo((UInt256)50), "precondition: RollupX's denominator");
            Assert.That(baseFee, Is.EqualTo((UInt256)expectedWei), "the base fee moves by 1/50 of the gap to the 15M target");
        }
    }

    [Test]
    public void ProcessTransactions_BlockEnd_ZeroesTheManagerAndSystemBalancesLast()
    {
        IReleaseSpec spec = _specProvider.GetSpec(new ForkActivation(1));
        _state.CreateAccount(EezConstants.RollupXEezl2Address, 5);
        _state.InsertCode(EezConstants.RollupXEezl2Address, InvalidCode, spec);
        _state.CreateAccount(Rules.SystemAddress, 7);
        _state.CreateAccount(TestItem.AddressA, 9);
        _state.Commit(spec);
        IBlockProcessor.IBlockTransactionsExecutor inner = Substitute.For<IBlockProcessor.IBlockTransactionsExecutor>();
        UInt256? managerBalanceSeenByTransactions = null;
        inner.When(static i => i.ProcessTransactions(Arg.Any<Block>(), Arg.Any<ProcessingOptions>(), Arg.Any<BlockReceiptsTracer>(), Arg.Any<CancellationToken>()))
            .Do(_ => managerBalanceSeenByTransactions = _state.GetBalance(EezConstants.RollupXEezl2Address));

        new ProtocolBalanceCleanup(inner, _state, _specProvider, Rules)
            .ProcessTransactions(Build.A.Block.WithNumber(1).TestObject, ProcessingOptions.None, new BlockReceiptsTracer());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(managerBalanceSeenByTransactions, Is.EqualTo((UInt256)5), "the native burn runs after the last transaction");
            Assert.That(_state.GetBalance(EezConstants.RollupXEezl2Address), Is.EqualTo(UInt256.Zero), "the manager ends the block without ether");
            Assert.That(_state.AccountExists(EezConstants.RollupXEezl2Address), Is.True, "the manager keeps its code and only loses its ether");
            Assert.That(_state.AccountExists(Rules.SystemAddress), Is.False, "an emptied system account without a nonce is removed under EIP-161");
            Assert.That(_state.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)9), "no other balance is touched");
        }
    }

    [Test]
    public void Resolve_RollupXRules_WiresEveryRollupXExecutionRule()
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule())
            .AddScoped(static _ => Substitute.For<IBlockProcessor.IBlockTransactionsExecutor>())
            .AddSingleton(Substitute.For<IHeaderValidator>())
            .AddModule(EezTestProfiles.CreateModule(new EezConfig(), Rules))
            .Build();
        using ILifetimeScope scope = container.BeginLifetimeScope(processing => processing.AddSingleton(_state));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.Resolve<IBeaconBlockRootHandler>(), Is.SameAs(NoBeaconRootsCall.Instance), "RollupX never calls the beacon roots contract");
            Assert.That(scope.Resolve<IExecutionRequestsProcessor>(), Is.SameAs(EezEmptyExecutionRequestsProcessor.Instance), "RollupX blocks carry no requests");
            Assert.That(scope.Resolve<IBlockProcessor.IBlockTransactionsExecutor>(), Is.InstanceOf<ProtocolBalanceCleanup>(), "every block starts with the burn");
            Assert.That(scope.Resolve<ISpecProvider>().GetSpec(new ForkActivation(1)).BaseFeeMaxChangeDenominator, Is.EqualTo((UInt256)50));
            Assert.That(scope.Resolve<IHeaderValidator>(), Is.InstanceOf<RollupXHeaderValidator>(), "headers are held to RollupX's fixed profile");
        }
    }
}
