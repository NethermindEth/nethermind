// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using Autofac;
using Nethermind.Config;
using Nethermind.Consensus.Producers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Evm.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test;

public class ReadOnlyTxProcessingScopeTests
{
    [Test]
    public void Test_WhenDispose_ThenStateRootWillReset()
    {
        bool closed = false;
        IDisposable closer = new Reactive.AnonymousDisposable(() => closed = true);
        ReadOnlyTxProcessingScope env = new(
            Substitute.For<ITransactionProcessor>(),
            closer,
            Substitute.For<IWorldState>());

        env.Dispose();

        Assert.That(closed, Is.True);
    }

    [Test]
    public void Cancelling_the_payload_releases_its_retained_trie([Values] bool inFlight)
    {
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        parent.StorageRootsAreAuthoritative.Returns(true);
        parent.RootHash.Returns(Keccak.EmptyTreeHash);
        IWorldStateScopeProvider.IScope trie = Substitute.For<IWorldStateScopeProvider.IScope>();
        using ManualResetEventSlim released = new();
        trie.When(s => s.Dispose()).Do(_ => released.Set());
        int opened = 0;
        using PayloadFinalizationScopeProvider provider = new(() =>
        {
            IWorldStateScopeProvider.IScope next = ++opened == 1 ? parent : trie;
            IWorldStateScopeProvider backend = Substitute.For<IWorldStateScopeProvider>();
            backend.TryBeginScopeAtTarget(Arg.Any<BlockHeader>(), Arg.Any<LocalMetrics>(), out Arg.Any<IWorldStateScopeProvider.IScope>())
                .Returns(call => { call[2] = next; return true; });
            return backend;
        });
        using CancellationTokenSource round = new();
        BlockToProduce block = new(Build.A.BlockHeader.TestObject)
        {
            PayloadRound = new(round)
        };
        using (IWorldStateScopeProvider.IScope candidate = provider.BeginScopeAtTarget(block.Header, new LocalMetrics()))
        {
            provider.BeginFinalization(block);
            candidate.UpdateRootHash();
            if (inFlight)
            {
                round.Cancel();
                trie.DidNotReceive().Dispose();
            }
        }
        if (!inFlight) round.Cancel();
        Assert.That(released.Wait(TimeSpan.FromSeconds(5)), Is.True);
        trie.Received(1).Dispose();
    }

    [Test]
    public void Repeated_payload_finalization_matches_a_fresh_parent_scope([Values] bool flat)
    {
        ConfigProvider config = new();
        config.GetConfig<IFlatDbConfig>().Enabled = flat;
        TestStateHeaderProvider headers = new();
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(config))
            .AddSingleton<IStateHeaderProvider>(headers)
            .Build();
        IWorldStateManager manager = container.Resolve<IWorldStateManager>();
        IWorldState main = container.Resolve<IMainProcessingContext>().WorldState;
        StorageCell first = new(TestItem.AddressA, UInt256.One);
        StorageCell second = new(TestItem.AddressA, (UInt256)2);
        using (main.BeginScope(IWorldState.PreGenesis))
        {
            main.CreateAccount(TestItem.AddressA, 20, 1);
            main.CreateAccount(TestItem.AddressB, 30, 1);
            main.Set(first, (UInt256)101);
            main.Set(second, (UInt256)102);
            main.Commit(Cancun.Instance);
            main.CommitTree(0);
            headers.Parent = Build.A.BlockHeader.WithNumber(0).WithStateRoot(main.StateRoot).TestObject;
        }

        using CompositeDisposable backends = [];
        TestLogger incrementalWrites = new();
        TestLogger fullWrites = new();
        int providers = 0;
        using PayloadFinalizationScopeProvider provider = new(() =>
        {
            providers++;
            return TraceWrites(manager.CreateResettableWorldState(), incrementalWrites);
        });
        WorldState builder = new(provider, LimboLogs.Instance);
        using CancellationTokenSource round = new();
        BlockToProduce block = new(Build.A.BlockHeader.WithParent(headers.Parent).TestObject)
        {
            PayloadRound = new(round)
        };
        IWorldStateScopeProvider referenceProvider = manager.CreateResettableWorldState();
        WorldState reference = new(TraceWrites(referenceProvider, fullWrites), LimboLogs.Instance);

        WorldStateScopeOperationLogger TraceWrites(IWorldStateScopeProvider backend, TestLogger log)
        {
            if (backend is IDisposable disposable) backends.Add(disposable);
            return new(backend, new OneLoggerLogManager(new(log)));
        }

        for (int i = 0; i < 6; i++)
        {
            fullWrites.LogList.Clear();
            incrementalWrites.LogList.Clear();
            Hash256 expected = BuildCandidate(reference, i);
            Hash256 actual = BuildCandidate(builder, i);
            Assert.That(actual, Is.EqualTo(expected), $"candidate {i}");
            if (i == 2)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(providers, Is.EqualTo(2), "three candidates share one retained trie");
                    Assert.That(fullWrites.GetSnapshot().Count(l => l.Contains(", Set ")), Is.EqualTo(33), "storage writes from the parent");
                    Assert.That(incrementalWrites.GetSnapshot().Count(l => l.Contains(", Set ")), Is.Zero, "all 33 slots still have the previous candidate's values");
                    Assert.That(incrementalWrites.GetSnapshot().Count(l => l.Contains(": Set account ")), Is.EqualTo(1), "only the changed balance reaches the state trie");
                }
            }
        }

        Hash256 BuildCandidate(IWorldState state, int candidate)
        {
            using IDisposable scope = state.BeginScopeAtTarget(block.Header);
            if (candidate <= 2)
            {
                state.Set(first, (UInt256)201);
                for (ulong slot = 3; slot < 35; slot++)
                    state.Set(new StorageCell(TestItem.AddressA, slot), (UInt256)slot);
                state.AddToBalance(TestItem.AddressA, (UInt256)(candidate + 1), Cancun.Instance);
            }
            if (candidate == 0)
            {
                state.Set(second, (UInt256)202);
                state.AddToBalance(TestItem.AddressB, UInt256.One, Cancun.Instance);
                state.CreateAccount(TestItem.AddressC, UInt256.One);
            }
            if (candidate == 4)
            {
                state.ClearStorage(TestItem.AddressA);
                state.Set(second, (UInt256)45);
            }
            if (ReferenceEquals(state, builder)) provider.BeginFinalization(block);
            state.Commit(Cancun.Instance);
            state.RecalculateStateRoot();
            return state.StateRoot;
        }
    }
}
