// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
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
        TestStateHeaderProvider headers = new();
        using IContainer container = CreateContainer(flat, headers);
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

    [Test]
    public void Multi_contract_payload_finalization_matches_a_fresh_parent_scope([Values] bool flat) =>
        RunMultiContractFinalization(flat, contractCount: 8, warmups: 0, samples: 1);

    [Test]
    public void Multi_contract_finalization_disposes_open_writers_on_failure([Values] bool failOpening)
    {
        IWorldStateScopeProvider.IScope target = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IWorldStateWriteBatch batch = Substitute.For<IWorldStateScopeProvider.IWorldStateWriteBatch>();
        target.StartWriteBatch(0).Returns(batch);
        IWorldStateScopeProvider.IStorageWriteBatch[] writers = [.. Enumerable.Range(0, 5).Select(_ => Substitute.For<IWorldStateScopeProvider.IStorageWriteBatch>())];
        InvalidOperationException failure = new("Failed to open or finalize storage");
        int opened = 0;
        batch.CreateStorageWriteBatch(Arg.Any<Address>(), Arg.Any<int>()).Returns(_ =>
            failOpening && opened == 2 ? throw failure : writers[opened++]);
        if (!failOpening) writers[2].When(w => w.Dispose()).Do(_ => throw failure);

        PayloadStateChanges changes = new();
        for (int i = 0; i < writers.Length; i++)
        {
            using IWorldStateScopeProvider.IStorageWriteBatch storage = changes.CreateStorageWriteBatch(Address.FromNumber((ulong)i), 1);
            storage.Set(UInt256.Zero, UInt256.One);
        }

        InvalidOperationException thrown = Assert.Throws<InvalidOperationException>(() => changes.Apply(target, target, null));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(opened, Is.EqualTo(failOpening ? 2 : writers.Length));
        }
        for (int i = 0; i < opened; i++) writers[i].Received(1).Dispose();
        batch.Received(1).Dispose();
    }

    [Test, NonParallelizable, Explicit("Measures first and repeated state finalization across independent storage tries")]
    public void Measure_multi_contract_payload_finalization([Values] bool flat) =>
        RunMultiContractFinalization(flat, contractCount: 128, warmups: 5, samples: 20);

    private static void RunMultiContractFinalization(bool flat, int contractCount, int warmups, int samples)
    {
        TestStateHeaderProvider headers = new();
        using IContainer container = CreateContainer(flat, headers);
        IWorldStateManager manager = container.Resolve<IWorldStateManager>();
        IWorldState main = container.Resolve<IMainProcessingContext>().WorldState;
        Address[] contracts = [.. Enumerable.Range(0, contractCount).Select(i => Address.FromNumber((ulong)(1000 + i)))];
        using (main.BeginScope(IWorldState.PreGenesis))
        {
            foreach (Address address in contracts)
            {
                main.CreateAccount(address, UInt256.One);
                main.Set(new StorageCell(address, UInt256.Zero), (UInt256)101);
            }
            main.Commit(Cancun.Instance);
            main.CommitTree(0);
            headers.Parent = Build.A.BlockHeader.WithNumber(0).WithStateRoot(main.StateRoot).TestObject;
        }

        IWorldStateScopeProvider referenceProvider = manager.CreateResettableWorldState();
        using IDisposable referenceLifetime = referenceProvider as IDisposable;
        WorldState reference = new(referenceProvider, LimboLogs.Instance);
        double[][] timings = [new double[samples], new double[samples], new double[samples], new double[samples]];
        for (int trial = -warmups; trial < samples; trial++)
        {
            using CancellationTokenSource round = new();
            using PayloadFinalizationScopeProvider provider = new(manager.CreateResettableWorldState);
            WorldState builder = new(provider, LimboLogs.Instance);
            BlockToProduce block = new(Build.A.BlockHeader.WithParent(headers.Parent).TestObject) { PayloadRound = new(round) };
            for (int phase = 0; phase < 2; phase++)
            {
                Hash256 firstRoot = null;
                for (int pass = 0; pass < 2; pass++)
                {
                    bool retained = ((pass + trial) & 1) != 0;
                    IWorldState state = retained ? builder : reference;
                    using IDisposable scope = state.BeginScopeAtTarget(block.Header);
                    for (int i = 0; i < contracts.Length; i++)
                    {
                        // The second candidate drops a quarter of the contracts, changes a quarter (restoring slot zero),
                        // leaves a quarter unchanged, and introduces the final quarter.
                        int group = i % 4;
                        if ((phase == 0 && group == 3) || (phase == 1 && group == 0)) continue;
                        bool replace = phase == 1 && group == 1;
                        int slots = 8 + 8 * (i / 4 % 4);
                        for (int slot = replace ? 1 : 0; slot < slots; slot++)
                            state.Set(new StorageCell(contracts[i], (ulong)slot), (UInt256)(200 + i + slot + (replace ? 1 : 0)));
                    }

                    long start = Stopwatch.GetTimestamp();
                    if (retained) provider.BeginFinalization(block);
                    state.Commit(Cancun.Instance);
                    state.RecalculateStateRoot();
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (trial >= 0) timings[phase * 2 + (retained ? 1 : 0)][trial] = elapsed;
                    if (pass == 0) firstRoot = state.StateRoot;
                    else Assert.That(state.StateRoot, Is.EqualTo(firstRoot), $"candidate {phase}, trial {trial}");
                }
            }
        }

        if (samples == 1) return;
        string[] phases = ["First full", "First retained", "Rebuild full", "Rebuild retained"];
        for (int phase = 0; phase < phases.Length; phase++)
        {
            double[] times = timings[phase];
            Array.Sort(times);
            double median = (times[(samples - 1) / 2] + times[samples / 2]) / 2;
            TestContext.Out.WriteLine($"{(flat ? "FlatDB" : "Patricia")}, {phases[phase]} median {median:F3} ms");
        }
    }

    private static IContainer CreateContainer(bool flat, TestStateHeaderProvider headers)
    {
        ConfigProvider config = new();
        config.GetConfig<IFlatDbConfig>().Enabled = flat;
        return new ContainerBuilder()
            .AddModule(new TestNethermindModule(config))
            .AddSingleton<IStateHeaderProvider>(headers)
            .Build();
    }
}
