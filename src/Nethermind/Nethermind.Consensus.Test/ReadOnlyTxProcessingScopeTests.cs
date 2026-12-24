// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
        using ManualResetEventSlim released = new();
        parent.When(s => s.Dispose()).Do(_ => released.Set());
        using PayloadFinalizationScopeProvider provider = CreateProvider(parent);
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
                parent.DidNotReceive().Dispose();
            }
        }
        if (!inFlight) round.Cancel();
        Assert.That(released.Wait(TimeSpan.FromSeconds(5)), Is.True);
        parent.Received(1).Dispose();
    }

    [Test]
    public void Failed_cleanup_of_a_cancelled_round_is_reported_once_and_the_next_build_succeeds()
    {
        IWorldStateScopeProvider.IScope retained = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IScope active = Substitute.For<IWorldStateScopeProvider.IScope>();
        retained.StorageRootsAreAuthoritative.Returns(true);
        active.StorageRootsAreAuthoritative.Returns(true);
        retained.RootHash.Returns(Keccak.EmptyTreeHash);
        active.RootHash.Returns(Keccak.EmptyTreeHash);
        InvalidOperationException failure = new();
        retained.When(s => s.Dispose()).Do(_ => throw failure);
        int opened = 0;
        using PayloadFinalizationScopeProvider provider = new(() => CreateBackend(opened++ == 0 ? retained : active));
        using CancellationTokenSource firstRound = new();
        using CancellationTokenSource nextRound = new();
        BlockToProduce first = new(Build.A.BlockHeader.TestObject) { PayloadRound = new(firstRound) };
        BlockToProduce next = new(first.Header) { PayloadRound = new(nextRound) };

        BuildCandidate(first);
        firstRound.Cancel();
        Assert.That(Assert.Throws<InvalidOperationException>(() => BuildCandidate(next)), Is.SameAs(failure));
        BuildCandidate(next);
        retained.Received(1).Dispose();
        active.Received(1).UpdateRootHash();

        void BuildCandidate(BlockToProduce block)
        {
            using IWorldStateScopeProvider.IScope candidate = provider.BeginScopeAtTarget(block.Header, new LocalMetrics());
            provider.BeginFinalization(block);
            candidate.UpdateRootHash();
        }
    }

    [Test]
    public void Fresh_trie_retention_depends_on_previous_storage([Values] bool clear, [Values] bool hadStorage)
    {
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        parent.StorageRootsAreAuthoritative.Returns(true);
        parent.RootHash.Returns(Keccak.EmptyTreeHash);
        parent.Get(TestItem.AddressA).Returns(hadStorage ? Account.TotallyEmpty.WithChangedStorageRoot(TestItem.KeccakA) : Account.TotallyEmpty);
        parent.When(s => s.UpdateRootHash()).Do(_ => parent.RootHash.Returns(TestItem.KeccakB));
        using PayloadFinalizationScopeProvider provider = CreateProvider(parent);
        using CancellationTokenSource round = new();
        BlockToProduce block = new(Build.A.BlockHeader.TestObject) { PayloadRound = new(round) };
        using (IWorldStateScopeProvider.IScope candidate = provider.BeginScopeAtTarget(block.Header, new LocalMetrics()))
        {
            provider.BeginFinalization(block);
            using (IWorldStateScopeProvider.IWorldStateWriteBatch batch = candidate.StartWriteBatch(1))
            {
                if (clear)
                {
                    using IWorldStateScopeProvider.IStorageWriteBatch storage = batch.CreateStorageWriteBatch(TestItem.AddressA, 0);
                    storage.Clear();
                }
                else batch.Set(TestItem.AddressA, Account.TotallyEmpty);
            }
            candidate.UpdateRootHash();
            Assert.That(candidate.RootHash, Is.EqualTo(TestItem.KeccakB));
        }
        parent.Received(hadStorage ? 1 : 0).Dispose();
    }

    [Test]
    public void Storage_only_finalization_uses_the_journal_to_detect_parent_storage_clears([Values] bool clear, [Values] bool hadStorage)
    {
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        parent.StorageRootsAreAuthoritative.Returns(true);
        parent.RootHash.Returns(Keccak.EmptyTreeHash);
        Hash256 storageRoot = hadStorage ? TestItem.KeccakA : Keccak.EmptyTreeHash;
        parent.Get(TestItem.AddressA).Returns(Account.TotallyEmpty.WithChangedBalance(UInt256.One).WithChangedStorageRoot(storageRoot));
        parent.CreateStorageTree(TestItem.AddressA).RootHash.Returns(storageRoot);
        using PayloadFinalizationScopeProvider provider = CreateProvider(parent);
        WorldState state = new(provider, LimboLogs.Instance);
        using CancellationTokenSource round = new();
        BlockToProduce block = new(Build.A.BlockHeader.TestObject) { PayloadRound = new(round) };

        using (state.BeginScopeAtTarget(block.Header))
        {
            if (clear) state.ClearStorage(TestItem.AddressA);
            state.Set(new StorageCell(TestItem.AddressA, 1), UInt256.One);
            state.Commit(Cancun.Instance, commitRoots: false);
            parent.ClearReceivedCalls();

            provider.BeginFinalization(block, state);
            state.Commit(Cancun.Instance);
            state.RecalculateStateRoot();
            parent.DidNotReceive().Get(TestItem.AddressA);
        }
        parent.Received(clear && hadStorage ? 1 : 0).Dispose();
    }

    [Test]
    public void Finalization_captures_prefetch_keys_only_when_the_prewarmer_can_use_them([Values] bool prefetchEnabled, [Values] bool hasBlockAccessList)
    {
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        parent.StorageRootsAreAuthoritative.Returns(true);
        parent.SupportsPrefetch.Returns(true);
        parent.RootHash.Returns(Keccak.EmptyTreeHash);
        using PayloadFinalizationScopeProvider provider = new(() => CreateBackend(parent), prefetchEnabled: prefetchEnabled);
        using CancellationTokenSource round = new();
        BlockToProduce block = new(Build.A.BlockHeader.TestObject) { PayloadRound = new(round), CommittedTransactions = new([]) };
        using IWorldStateScopeProvider.IScope candidate = provider.BeginScopeAtTarget(block.Header, new LocalMetrics());
        provider.BeginFinalization(block, hasBlockAccessList: hasBlockAccessList);
        using (IWorldStateScopeProvider.IWorldStateWriteBatch batch = candidate.StartWriteBatch(1))
            batch.Set(TestItem.AddressA, Account.TotallyEmpty);
        candidate.UpdateRootHash();

        if (prefetchEnabled && !hasBlockAccessList)
            Assert.That(block.CommittedTransactions.StatePrefetch?.Accounts, Is.EqualTo(new[] { TestItem.AddressA }));
        else
            Assert.That(block.CommittedTransactions.StatePrefetch, Is.Null);
    }

    private static PayloadFinalizationScopeProvider CreateProvider(IWorldStateScopeProvider.IScope parent) => new(() => CreateBackend(parent));

    private static IWorldStateScopeProvider CreateBackend(IWorldStateScopeProvider.IScope parent)
    {
        IWorldStateScopeProvider backend = Substitute.For<IWorldStateScopeProvider, IDisposable>();
        backend.TryBeginScopeAtTarget(Arg.Any<BlockHeader>(), Arg.Any<LocalMetrics>(), out Arg.Any<IWorldStateScopeProvider.IScope?>())
            .Returns(call => { call[2] = parent; return true; });
        return backend;
    }

    [Test]
    public void Execution_provider_is_released_when_the_owner_closed_or_scope_disposal_fails([Values] bool closeOwner)
    {
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider backend = CreateBackend(parent);
        using PayloadFinalizationScopeProvider provider = new(() => backend);
        IWorldStateScopeProvider.IScope candidate = provider.BeginScopeAtTarget(Build.A.BlockHeader.TestObject, new LocalMetrics());
        if (closeOwner)
        {
            provider.Dispose();
            candidate.Dispose();
        }
        else
        {
            parent.When(s => s.Dispose()).Do(_ => throw new InvalidOperationException());
            Assert.Throws<InvalidOperationException>(candidate.Dispose);
        }
        ((IDisposable)backend).Received(1).Dispose();
    }

    [Test]
    public void Discard_failure_releases_the_retained_and_active_scopes_once([Values] bool discardDuringFlush)
    {
        IWorldStateScopeProvider.IScope retained = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IScope active = Substitute.For<IWorldStateScopeProvider.IScope>();
        retained.StorageRootsAreAuthoritative.Returns(true);
        active.StorageRootsAreAuthoritative.Returns(true);
        retained.RootHash.Returns(Keccak.EmptyTreeHash);
        active.RootHash.Returns(Keccak.EmptyTreeHash);
        active.Get(TestItem.AddressB).Returns(Account.TotallyEmpty.WithChangedBalance(UInt256.One).WithChangedStorageRoot(TestItem.KeccakA));
        active.CreateStorageTree(TestItem.AddressB).RootHash.Returns(TestItem.KeccakA);
        IWorldStateScopeProvider retainedBackend = CreateBackend(retained);
        IWorldStateScopeProvider activeBackend = CreateBackend(active);
        int opened = 0;
        using PayloadFinalizationScopeProvider provider = new(() => opened++ == 0 ? retainedBackend : activeBackend);
        using CancellationTokenSource round = new();
        BlockToProduce block = new(Build.A.BlockHeader.TestObject) { PayloadRound = new(round) };
        using (IWorldStateScopeProvider.IScope first = provider.BeginScopeAtTarget(block.Header, new LocalMetrics()))
        {
            provider.BeginFinalization(block);
            using (IWorldStateScopeProvider.IWorldStateWriteBatch batch = first.StartWriteBatch(0))
            using (IWorldStateScopeProvider.IStorageWriteBatch storage = batch.CreateStorageWriteBatch(TestItem.AddressA, 1))
                storage.Set(1, 1);
            first.UpdateRootHash();
        }
        InvalidOperationException failure = new();
        retained.When(scope => scope.Dispose()).Do(_ => throw failure);
        WorldState state = new(provider, LimboLogs.Instance);
        using (state.BeginScopeAtTarget(block.Header))
        {
            state.ClearStorage(TestItem.AddressB);
            state.Set(new StorageCell(TestItem.AddressB, 1), UInt256.One);
            state.Commit(Cancun.Instance, commitRoots: false);
            provider.BeginFinalization(block, discardDuringFlush ? state : null);
            if (discardDuringFlush)
                Assert.That(Assert.Throws<InvalidOperationException>(() => state.Commit(Cancun.Instance)), Is.SameAs(failure));
            else
            {
                state.Commit(Cancun.Instance);
                Assert.That(Assert.Throws<InvalidOperationException>(state.RecalculateStateRoot), Is.SameAs(failure));
            }
        }
        provider.Dispose();
        using (Assert.EnterMultipleScope())
        {
            retained.Received(1).Dispose();
            active.Received(1).Dispose();
            ((IDisposable)retainedBackend).Received(1).Dispose();
            ((IDisposable)activeBackend).Received(1).Dispose();
        }
    }

    [Test]
    public void Fresh_batch_observes_previous_scope_disposal_failure_before_returning()
    {
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IWorldStateWriteBatch backend = Substitute.For<IWorldStateScopeProvider.IWorldStateWriteBatch>();
        parent.StartWriteBatch(0).Returns(backend);
        InvalidOperationException failure = new("Previous scope disposal failed");
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.When(batch => batch.Dispose()).Do(_ => release.SetException(failure));
        using PayloadStateChanges changes = new();
        IWorldStateScopeProvider.IWorldStateWriteBatch batch = changes.WriteThrough(parent, 0, release: release.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.That(Assert.Throws<InvalidOperationException>(batch.Dispose), Is.SameAs(failure));
        backend.Received(1).Dispose();
    }

    [Test]
    public void Reordered_and_truncated_contract_checkpoints_match_a_fresh_scope([Values] bool flat)
    {
        TestStateHeaderProvider headers = new();
        using IContainer container = CreateContainer(flat, headers);
        IWorldStateManager manager = container.Resolve<IWorldStateManager>();
        IWorldState main = container.Resolve<IMainProcessingContext>().WorldState;
        Address[] addresses = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD, TestItem.AddressE];
        using (main.BeginScope(IWorldState.PreGenesis))
        {
            for (int i = 0; i < addresses.Length; i++)
            {
                main.CreateAccount(addresses[i], UInt256.One);
                main.Set(new StorageCell(addresses[i], UInt256.Zero), (UInt256)(i + 1));
            }
            main.Commit(Cancun.Instance);
            main.CommitTree(0);
            headers.Parent = Build.A.BlockHeader.WithNumber(0).WithStateRoot(main.StateRoot).TestObject;
        }

        using CompositeDisposable resources = [];
        using IWorldStateScopeProvider.IScope parent = OpenScope();
        using IWorldStateScopeProvider.IScope retained = OpenScope();
        PayloadStateChanges? previous = null;
        int[][] orders = [[0, 1, 2, 3], [0, 2, 1, 4], [0, 2], [0, 2, 4]];
        for (int phase = 0; phase < orders.Length; phase++)
        {
            int[] order = orders[phase];
            PayloadStateChanges current = new(uniqueStorageWrites: true);
            resources.Add(current);
            foreach (int index in order)
            {
                using IWorldStateScopeProvider.IStorageWriteBatch writer = current.CreateStorageWriteBatch(addresses[index], 2);
                writer.Set(UInt256.Zero, (UInt256)(100 + index + (index == 0 ? phase : 0)));
                writer.Set(UInt256.One, (UInt256)(10 + index));
            }

            using IWorldStateScopeProvider.IScope full = OpenScope();
            current.Apply(full, parent, null);
            full.UpdateRootHash();
            current.Apply(retained, parent, previous);
            retained.UpdateRootHash();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retained.RootHash, Is.EqualTo(full.RootHash), $"candidate {phase}");
                for (int index = 0; index < addresses.Length; index++)
                {
                    retained.CreateStorageTree(addresses[index]).Get(UInt256.One, out UInt256 slot);
                    Assert.That(slot, Is.EqualTo((UInt256)(order.Contains(index) ? 10 + index : 0)), $"candidate {phase}, contract {index}");
                }
            }
            previous = current;
        }

        IWorldStateScopeProvider.IScope OpenScope()
        {
            IWorldStateScopeProvider backend = manager.CreateResettableWorldState();
            if (backend is IDisposable disposable) resources.Add(disposable);
            return backend.BeginScope(headers.Parent, new LocalMetrics());
        }
    }

    [Test]
    public void Custom_flush_rejects_a_second_storage_writer_for_the_same_address()
    {
        using PayloadStateChanges changes = new();
        using IWorldStateScopeProvider.IStorageWriteBatch first = changes.CreateStorageWriteBatch(TestItem.AddressA, 1);
        Assert.Throws<ArgumentException>(() => changes.CreateStorageWriteBatch(TestItem.AddressA, 1));
    }

    [TestCase(5, 4, 0, 0, ExpectedResult = false)]
    [TestCase(2, 2, 0, 0, ExpectedResult = false)]
    [TestCase(2, 1, 0, 0, ExpectedResult = true)]
    [TestCase(3, 3, 1, 0, ExpectedResult = false)]
    [TestCase(3, 3, 2, 0, ExpectedResult = true)]
    [TestCase(3, 3, 2, 2, ExpectedResult = false)]
    public bool Prefers_a_fresh_trie_when_rollback_cost_exceeds_reuse(int currentWrites, int matchingWrites, int droppedSlots, int accountWrites)
    {
        WorldState state = (WorldState)TestWorldStateFactory.CreateForTest();
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        state.CreateAccount(TestItem.AddressA, UInt256.One);
        using PayloadStateChanges previous = new();
        using (IWorldStateScopeProvider.IStorageWriteBatch storage = previous.CreateStorageWriteBatch(TestItem.AddressA, 4))
        {
            for (uint i = 0; i < 4; i++) storage.Set(i, UInt256.One);
        }
        if (droppedSlots != 0)
        {
            using IWorldStateScopeProvider.IStorageWriteBatch dropped = previous.CreateStorageWriteBatch(TestItem.AddressB, droppedSlots);
            for (uint i = 0; i < droppedSlots; i++) dropped.Set(i, UInt256.One);
        }
        for (int i = 0; i < accountWrites; i++) previous.Set(TestItem.Addresses[i], Account.TotallyEmpty);
        for (uint i = 0; i < currentWrites; i++)
            state.Set(new StorageCell(TestItem.AddressA, i), i < matchingWrites ? UInt256.One : (UInt256)2);
        state.Commit(Cancun.Instance, commitRoots: false);
        return previous.PrefersFreshTrie(state);
    }

    [Test]
    public void Discarded_storage_buffers_fit_the_new_contract_and_drop_previous_writes([Values(2, 8)] int oldCapacity)
    {
        using PayloadStateChanges discarded = new(uniqueStorageWrites: true);
        IWorldStateScopeProvider.IStorageWriteBatch old = discarded.CreateStorageWriteBatch(TestItem.AddressA, oldCapacity);
        using (old)
        {
            old.Clear();
            old.Set(1, 11);
        }
        IWorldStateScopeProvider.IScope parent = Substitute.For<IWorldStateScopeProvider.IScope>();
        parent.Get(TestItem.AddressB).Returns(Account.TotallyEmpty.WithChangedStorageRoot(TestItem.KeccakA));
        IWorldStateScopeProvider.IWorldStateWriteBatch destination = parent.StartWriteBatch(0);
        using PayloadStateChanges current = new(uniqueStorageWrites: true);
        using (IWorldStateScopeProvider.IWorldStateWriteBatch batch = current.WriteThrough(parent, 0, discarded))
        using (IWorldStateScopeProvider.IStorageWriteBatch storage = batch.CreateStorageWriteBatch(TestItem.AddressB, 2))
        {
            Assert.That(ReferenceEquals(storage, old), Is.EqualTo(oldCapacity == 2));
            storage.Set(2, 22);
        }

        destination.CreateStorageWriteBatch(TestItem.AddressB, 2).Received(1).Set(2, 22);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(current.CanRetainFreshTrie, Is.True);
            Assert.That(current.GetPrefetchKeys(Keccak.EmptyTreeHash)!.Slots, Is.EqualTo(new[] { new StorageCell(TestItem.AddressB, 2) }));
        }
    }

    [Test]
    public void Storage_checkpoint_compares_reordered_writes_and_keeps_the_last_value_for_repeated_keys()
    {
        using PayloadStateChanges previous = new(uniqueStorageWrites: true);
        using (IWorldStateScopeProvider.IStorageWriteBatch slots = previous.CreateStorageWriteBatch(TestItem.AddressA, 2))
        {
            slots.Set(1, 11);
            slots.Set(2, 22);
        }
        using PayloadStateChanges current = new();
        using (IWorldStateScopeProvider.IStorageWriteBatch slots = current.CreateStorageWriteBatch(TestItem.AddressA, 1))
        {
            slots.Set(3, 33);
            slots.Clear();
            slots.Set(2, 20);
            slots.Set(1, 11);
            slots.Set(2, 23);
        }

        IWorldStateScopeProvider.IScope target = Substitute.For<IWorldStateScopeProvider.IScope>();
        IWorldStateScopeProvider.IStorageWriteBatch writer = target.StartWriteBatch(0).CreateStorageWriteBatch(TestItem.AddressA, 1);
        current.Apply(target, target, previous);

        writer.Received(1).Set(2, 23);
        writer.DidNotReceive().Set(1, 11);
        Assert.That(current.GetPrefetchKeys(Keccak.EmptyTreeHash)!.Slots.Select(cell => cell.Index),
            Is.EquivalentTo(new UInt256[] { 1, 2 }));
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
            if (i == 0)
            {
                using IWorldStateScopeProvider.IScope read = provider.BeginScope(headers.Parent, new LocalMetrics());
                read.CreateStorageTree(first.Address).Get(first.Index, out UInt256 value);
                Assert.That(value, Is.EqualTo((UInt256)101), "an auxiliary read sees parent storage while the candidate trie is retained");
            }
            if (i == 2)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(providers, Is.EqualTo(3), "one retained trie, one reusable execution provider and one auxiliary reader");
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
                if (candidate == 1) state.Get(new StorageCell(TestItem.AddressA, 35), out _);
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
            if (ReferenceEquals(state, builder)) provider.BeginFinalization(block, builder);
            state.Commit(Cancun.Instance);
            state.RecalculateStateRoot();
            return state.StateRoot;
        }
    }

    [Test]
    public void Multi_contract_payload_finalization_matches_a_fresh_parent_scope([Values] bool flat) =>
        RunMultiContractFinalization(flat, contractCount: 8, warmups: 0, orderBlocks: 1);

    [Test]
    public void Multi_contract_finalization_disposes_open_writers_on_failure([Values] bool failOpening, [Values] bool firstBuild)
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
        void FinalizeCandidate()
        {
            using (IWorldStateScopeProvider.IWorldStateWriteBatch recording = firstBuild ? changes.WriteThrough(target, 0) : changes)
            {
                IWorldStateScopeProvider.IStorageWriteBatch[] pending = new IWorldStateScopeProvider.IStorageWriteBatch[writers.Length];
                for (int i = 0; i < pending.Length; i++)
                    pending[i] = recording.CreateStorageWriteBatch(Address.FromNumber((ulong)i), 1);
                foreach (IWorldStateScopeProvider.IStorageWriteBatch storage in pending)
                {
                    storage.Set(UInt256.Zero, UInt256.One);
                    storage.Dispose();
                }
            }
            if (!firstBuild) changes.Apply(target, target, null);
        }

        InvalidOperationException thrown = Assert.Throws<InvalidOperationException>(FinalizeCandidate)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(opened, Is.EqualTo(failOpening ? 2 : writers.Length));
        }
        for (int i = 0; i < opened; i++) writers[i].Received(1).Dispose();
        batch.Received(1).Dispose();
    }

    [Test, NonParallelizable, Explicit("Measures first and repeated state finalization across independent storage tries")]
    public void Measure_multi_contract_payload_finalization([Values] bool flat, [Values] bool appendOnly) =>
        RunMultiContractFinalization(flat, contractCount: 128, warmups: 30, orderBlocks: 20, appendOnly);

    private static void RunMultiContractFinalization(bool flat, int contractCount, int warmups, int orderBlocks, bool appendOnly = false)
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

        ILogManager logs = container.Resolve<ILogManager>();
        int samples = 2 * orderBlocks;
        double[][] timings = [new double[samples], new double[samples], new double[samples], new double[samples]];
        double[] gapsThroughDisposal = new double[samples];
        for (int trial = -warmups; trial < samples; trial++)
        {
            if (trial == 0 && warmups > 0) Thread.Sleep(TimeSpan.FromSeconds(1));
            IWorldStateScopeProvider referenceProvider = manager.CreateResettableWorldState();
            using Reactive.AnonymousDisposable referenceLifetime = new(() => (referenceProvider as IDisposable)?.Dispose());
            WorldState reference = new(referenceProvider, logs);
            using CancellationTokenSource round = new();
            using PayloadFinalizationScopeProvider provider = new(manager.CreateResettableWorldState);
            WorldState builder = new(provider, logs);
            BlockToProduce block = new(Build.A.BlockHeader.WithParent(headers.Parent).TestObject) { PayloadRound = new(round) };
            for (int phase = 0; phase < 2; phase++)
            {
                Hash256? firstRoot = null;
                for (int pass = 0; pass < 2; pass++)
                {
                    // Reverse the starting order in successive two-trial blocks to counterbalance drift.
                    bool retainedFirst = (trial & 3) is 1 or 2;
                    bool retained = retainedFirst == (pass == 0);
                    IWorldState state = retained ? builder : reference;
                    using IDisposable scope = state.BeginScopeAtTarget(block.Header);
                    for (int i = 0; i < contracts.Length; i++)
                    {
                        // A replacement drops, edits, preserves and introduces one quarter of the contracts each.
                        // An append keeps the first candidate's writes and introduces one contract.
                        int group = i % 4;
                        bool replacement = phase == 1 && !appendOnly;
                        bool append = phase == 1 && appendOnly && i == contracts.Length - 1;
                        if (replacement ? group == 0 : group == 3 && !append) continue;
                        bool replace = replacement && group == 1;
                        int slots = 8 + 8 * (i / 4 % 4);
                        for (int slot = replace ? 1 : 0; slot < slots; slot++)
                            state.Set(new StorageCell(contracts[i], (ulong)slot), (UInt256)(200 + i + slot + (replace ? 1 : 0)));
                    }

                    long start = Stopwatch.GetTimestamp();
                    if (retained) provider.BeginFinalization(block, builder);
                    state.Commit(Cancun.Instance);
                    state.RecalculateStateRoot();
                    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (trial >= 0) timings[phase * 2 + (retained ? 1 : 0)][trial] = elapsed;
                    Hash256 root = state.StateRoot;
                    if (phase == 1)
                    {
                        // End the round so this measurement includes releasing its last retained trie.
                        scope.Dispose();
                        if (retained) provider.Dispose();
                        else referenceLifetime.Dispose();
                        double throughDisposal = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        if (trial >= 0) gapsThroughDisposal[trial] += retained ? throughDisposal : -throughDisposal;
                    }
                    if (pass == 0) firstRoot = root;
                    else Assert.That(root, Is.EqualTo(firstRoot), $"candidate {phase}, trial {trial}");
                }
            }
        }

        if (orderBlocks == 1 && warmups == 0) return;
        double[] rebuildGaps = new double[samples];
        for (int i = 0; i < samples; i++) rebuildGaps[i] = timings[3][i] - timings[2][i];
        WriteMedian("First full", timings[0]);
        WriteMedian("First retained", timings[1]);
        WriteMedian("Rebuild full", timings[2]);
        WriteMedian("Rebuild retained", timings[3]);
        WritePairedMedians("Rebuild paired gap", rebuildGaps);
        WritePairedMedians("Rebuild paired gap through disposal", gapsThroughDisposal);

        void WritePairedMedians(string phase, double[] gaps)
        {
            double[] fullFirst = new double[orderBlocks], retainedFirst = new double[orderBlocks], balanced = new double[orderBlocks];
            for (int block = 0; block < orderBlocks; block++)
            {
                int first = 2 * block;
                int fullFirstIndex = first + (block & 1);
                fullFirst[block] = gaps[fullFirstIndex];
                retainedFirst[block] = gaps[fullFirstIndex ^ 1];
                balanced[block] = (gaps[first] + gaps[first + 1]) / 2;
            }
            WriteMedian(phase, gaps);
            WriteMedian($"{phase} (full first)", fullFirst);
            WriteMedian($"{phase} (retained first)", retainedFirst);
            WriteMedian($"{phase} (order adjusted)", balanced);
        }

        void WriteMedian(string phase, double[] times)
        {
            Array.Sort(times);
            double median = (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2;
            TestContext.Out.WriteLine($"{(flat ? "FlatDB" : "Patricia")}, {(appendOnly ? "append" : "replacement")}, {phase} median {median:F3} ms");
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
