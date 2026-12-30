// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using ConcurrentCollections;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Sync;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.SnapSync;
using NSubstitute;
using NUnit.Framework;

using Nethermind.Core.Test.Threading;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Synchronization.Test.FastSync;

[TestFixture]
public class StateSyncRunnerTests : StateSyncFeedTestsBase
{
    private IBalHealing _healing = null!;
    private ISnapSyncRunner _snapSyncRunner = null!;
    private ISnapTrieFactory _snapTrieFactory = null!;
    private IStateSyncPivot _pivot = null!;

    // On chains with second-long blocks the header download keeps the header just over
    // `StateMinDistanceFromHead` behind the target, so a round must start anywhere in the union of the header and
    // sticky StateNodes windows, and only wait once the header falls out of both.
    [TestCase(32UL, 0UL, true)]
    [TestCase(33UL, 0UL, true)]
    [TestCase(63UL, 0UL, true)]
    [TestCase(64UL, 0UL, false)]
    [TestCase(48UL, 16UL, true)]
    [TestCase(63UL, 16UL, true)]
    [TestCase(64UL, 16UL, false)]
    [TestCase(80UL, 48UL, true)]
    [TestCase(81UL, 48UL, false)]
    public async Task Starts_a_state_sync_round_only_within_the_union_of_state_nodes_windows(
        ulong distanceFromTarget,
        ulong headerStateDistance,
        bool starts)
    {
        const ulong header = 100;
        await using IContainer container = PrepareDownloader(new RemoteDbContext(_logManager), configureBuilder: builder => builder
            .AddDecorator<ISyncConfig>((_, cfg) =>
            {
                cfg.HeaderStateDistance = headerStateDistance;
                return cfg;
            })
            .AddSingleton<ISyncProgressResolver>(_ =>
            {
                ISyncProgressResolver resolver = Substitute.For<ISyncProgressResolver>();
                resolver.FindBestHeader().Returns(header);
                return resolver;
            })
            .AddSingleton<IBeaconSyncStrategy>(_ =>
            {
                IBeaconSyncStrategy strategy = Substitute.For<IBeaconSyncStrategy>();
                strategy.GetTargetBlockHeight().Returns((ulong?)(header + distanceFromTarget));
                return strategy;
            }));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();

        using CancellationTokenSource cts = new();
        Task round = runner.RunStateSyncRounds(cts.Token);
        try
        {
            if (starts)
            {
                await round.WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength));
            }
            else
            {
                bool completed = await Task.WhenAny(round, Task.Delay(TimeSpan.FromMilliseconds(2500))) == round;
                if (completed)
                {
                    await round;
                    Assert.Fail("State sync started outside the expected window.");
                }
            }
        }
        finally
        {
            await CancelAndDrain(cts, round);
        }
    }

    [Test]
    public async Task Handles_state_nodes_mode_drop_while_polling_the_pivot([Values] bool staticPivot)
    {
        int waitCount = 0;
        TaskCompletionSource secondWaitEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task WaitForSecondModeWait(CancellationToken cancellationToken)
        {
            secondWaitEntered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        using IContainer container = BuildRunnerContainer(builder => builder
            .AddDecorator<ISyncConfig>((_, config) =>
            {
                config.StaticSnapPivot = staticPivot;
                return config;
            })
            .AddSingleton<ISyncModeSelector>(_ =>
            {
                ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
                selector.Current.Returns(_ => Volatile.Read(ref waitCount) <= 1 ? SyncMode.Full : SyncMode.StateNodes);
                selector.WaitUntilMode(Arg.Any<Func<SyncMode, bool>>(), Arg.Any<CancellationToken>())
                    .Returns(call => Interlocked.Increment(ref waitCount) == 1
                        ? Task.CompletedTask
                        : WaitForSecondModeWait(call.Arg<CancellationToken>()));
                return selector;
            }));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        TreeSync treeSync = container.Resolve<TreeSync>();

        _pivot.GetPivotHeader().Returns(blockTree.FindHeader(10));

        using CancellationTokenSource cts = new();
        Task round = runner.RunStateSyncRounds(cts.Token);
        try
        {
            if (staticPivot)
            {
                await round.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(container.Resolve<ISyncModeSelector>().Current, Is.EqualTo(SyncMode.Full));
            }
            else
            {
                await secondWaitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(treeSync.GetDetailedProgress().RequestedNodesCount, Is.Zero);
            }
        }
        finally
        {
            await CancelAndDrain(cts, round);
        }
    }

    [Test]
    public async Task Handles_state_nodes_mode_drop_after_lag_poll([Values] bool staticPivot)
    {
        int waitCount = 0;
        TaskCompletionSource secondWaitEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task WaitForSecondModeWait(CancellationToken cancellationToken)
        {
            secondWaitEntered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        using IContainer container = BuildRunnerContainer(builder => builder
            .AddDecorator<ISyncConfig>((_, config) =>
            {
                config.StaticSnapPivot = staticPivot;
                return config;
            })
            .AddSingleton<ISyncModeSelector>(_ =>
            {
                ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
                selector.Current.Returns(_ => Volatile.Read(ref waitCount) <= 1 ? SyncMode.Full : SyncMode.StateNodes);
                selector.WaitUntilMode(Arg.Any<Func<SyncMode, bool>>(), Arg.Any<CancellationToken>())
                    .Returns(call => Interlocked.Increment(ref waitCount) == 1
                        ? Task.CompletedTask
                        : WaitForSecondModeWait(call.Arg<CancellationToken>()));
                return selector;
            }));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        BlockHeader pivot = container.Resolve<IBlockTree>().FindHeader(10)!;
        _snapSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(call =>
        {
            secondWaitEntered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
        });

        using CancellationTokenSource cts = new();
        Task snap = runner.RunSnapSyncWithBalHealing(pivot, cts.Token);
        try
        {
            await secondWaitEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (staticPivot)
            {
                Assert.That(container.Resolve<ISyncModeSelector>().Current, Is.EqualTo(SyncMode.Full));
            }
        }
        finally
        {
            await CancelAndDrain(cts, snap);
        }

        _ = _snapSyncRunner.Received(staticPivot ? 1 : 0).Run(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Snap_sync_waits_for_the_headers_again_after_a_state_nodes_mode_drop()
    {
        const ulong header = 100;
        int waitCount = 0;
        ulong lagAfterReconnect = 300;
        TaskCompletionSource lagRechecked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource snapStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using IContainer container = BuildRunnerContainer(builder => builder
            .AddSingleton<ISyncModeSelector>(_ =>
            {
                ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
                selector.Current.Returns(_ => Volatile.Read(ref waitCount) <= 1 ? SyncMode.Disconnected : SyncMode.Full | SyncMode.StateNodes);
                selector.WaitUntilMode(Arg.Any<Func<SyncMode, bool>>(), Arg.Any<CancellationToken>())
                    .Returns(_ =>
                    {
                        Interlocked.Increment(ref waitCount);
                        return Task.CompletedTask;
                    });
                return selector;
            })
            .AddSingleton<ISyncProgressResolver>(_ =>
            {
                ISyncProgressResolver resolver = Substitute.For<ISyncProgressResolver>();
                resolver.FindBestHeader().Returns(header);
                return resolver;
            })
            .AddSingleton<IBeaconSyncStrategy>(_ =>
            {
                IBeaconSyncStrategy strategy = Substitute.For<IBeaconSyncStrategy>();
                strategy.GetTargetBlockHeight().Returns(_ =>
                {
                    if (Volatile.Read(ref waitCount) <= 1) return (ulong?)header;
                    lagRechecked.TrySetResult();
                    return header + Volatile.Read(ref lagAfterReconnect);
                });
                return strategy;
            }));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        BlockHeader pivot = container.Resolve<IBlockTree>().FindHeader(10)!;
        _snapSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(call =>
        {
            snapStarted.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
        });

        using CancellationTokenSource cts = new();
        Task snap = runner.RunSnapSyncWithBalHealing(pivot, cts.Token);
        try
        {
            Task first = await Task.WhenAny(lagRechecked.Task, snapStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(first, Is.SameAs(lagRechecked.Task), "snap sync must not start while the headers are far behind");

            Volatile.Write(ref lagAfterReconnect, 0);
            await snapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await CancelAndDrain(cts, snap);
        }
    }

    private static async Task CancelAndDrain(CancellationTokenSource cancellation, Task task)
    {
        await cancellation.CancelAsync();
        try
        {
            await task;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
    }

    [Test]
    public async Task Precursor_wait_ignores_unserved_claims_and_preserves_beacon_target(
        [Values(null, 100UL, 100000UL)] ulong? beaconTarget, [Values(0UL, 100000UL)] ulong servedHeight)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        container.Resolve<ISyncProgressResolver>().FindBestHeader().Returns(100UL);
        container.Resolve<IBeaconSyncStrategy>().GetTargetBlockHeight().Returns(beaconTarget);
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Node.Returns(new Node(TestItem.PublicKeyF, "127.0.0.1", 30303));
        peer.IsInitialized.Returns(true);
        BlockHeader response = Build.A.BlockHeader.WithNumber(100000).TestObject;
        if (servedHeight != 0) container.Resolve<IBlockTree>().Insert(response, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        peer.HeadHash = response.Hash!;
        peer.HeadNumber.Returns(ulong.MaxValue);
        peer.GetHeadBlockHeader(Arg.Any<Hash256?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<BlockHeader?>(response));
        ISyncPeerPool pool = container.Resolve<ISyncPeerPool>();
        pool.AddPeer(peer);
        container.Resolve<IPeerDifficultyRefreshPool>().UpdateSyncPeerHeadIfHeaderIsBetter(peer, (await peer.GetHeadBlockHeader(response.Hash!, default))!, Keccak.Zero);
        using CancellationTokenSource cancellation = new();

        Task wait = (Task)typeof(StateSyncRunner).GetMethod("StateSyncPrecursorWait", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, [cancellation.Token])!;
        bool completed = wait.IsCompletedSuccessfully;
        await cancellation.CancelAsync();
        try { await wait; }
        catch (OperationCanceledException) { }

        Assert.That(completed, Is.EqualTo((beaconTarget ?? servedHeight) != 100000UL));
    }

    [Test]
    public async Task Heals_round_by_round_and_finalizes_at_the_last_pivot()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader secondPivot = blockTree.FindHeader(11)!;
        BlockHeader lastPivot = blockTree.FindHeader(12)!;
        SeedBals(container, secondPivot, lastPivot);

        _pivot.GetPivotHeader().Returns(secondPivot, lastPivot, lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        // Each round must be applied on the root the previous one produced, so the second stub only matches
        // when the runner threads TestItem.KeccakB through.
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, secondPivot, Arg.Any<CancellationToken>()).Returns((false, TestItem.KeccakB));
        _healing.ApplyRange(TestItem.KeccakB, secondPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, lastPivot.StateRoot));

        await runner.RunBalHealing(firstPivot, default);

        _healing.Received(1).FinalizeSync(lastPivot);
    }

    [Test]
    public async Task Keeps_retrying_while_no_peer_serves_the_bals()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader roundPivot = blockTree.FindHeader(11)!;

        // Nothing seeded into the BAL store, and the test peers only speak snap/1, so the window can never
        // be fetched. Healing must keep asking rather than fail - cancellation is the only way out.
        // The timer is only a guard against a regression that never comes back for a second round; the
        // cancellation this test relies on is the deterministic one below.
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
        int rounds = 0;
        _pivot.GetPivotHeader().Returns(_ =>
        {
            if (++rounds == 2) cts.Cancel();
            return roundPivot;
        });
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);

        await Assert.ThrowsAsync<OperationCanceledException>(() => runner.RunBalHealing(firstPivot, cts.Token));

        // Reaching the second round is the retry: the first fetch failure was swallowed, not surfaced.
        Assert.That(rounds, Is.EqualTo(2));
        _healing.DidNotReceive().ApplyRange(Arg.Any<Hash256>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>());
        _healing.DidNotReceive().FinalizeSync(Arg.Any<BlockHeader>());
    }

    [Test]
    public async Task Retries_the_round_when_a_collected_bal_goes_missing()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);

        _pivot.GetPivotHeader().Returns(lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        // Nothing was written when a BAL goes missing while collecting, so the same range must be applied again
        // rather than ending state sync.
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>())
            .Returns((true, null), (false, lastPivot.StateRoot));

        await runner.RunBalHealing(firstPivot, default);

        _healing.Received(2).ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>());
        _healing.Received(1).FinalizeSync(lastPivot);
    }

    [Test]
    public async Task Finalizes_only_once_missing_code_is_recovered()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);

        _pivot.GetPivotHeader().Returns(lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, lastPivot.StateRoot));
        // No peer serves the missing bytecode on the first attempt, so finalizing must wait for the second.
        _healing.TryRecoverMissingCode(Arg.Any<CancellationToken>()).Returns(false, true);

        await runner.RunBalHealing(firstPivot, default);

        Received.InOrder(() =>
        {
            _healing.TryRecoverMissingCode(Arg.Any<CancellationToken>());
            _healing.TryRecoverMissingCode(Arg.Any<CancellationToken>());
            _healing.FinalizeSync(lastPivot);
        });
    }

    [TestCase(false, TestName = "Does_not_finalize_when_the_healed_root_does_not_match_the_pivot")]
    [TestCase(true, TestName = "Does_not_finalize_when_the_range_is_lost")]
    public async Task Does_not_finalize_when_healing_cannot_reach_the_pivot(bool rangeLost)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);

        _pivot.GetPivotHeader().Returns(lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        Hash256? healedRoot = rangeLost ? null : TestItem.KeccakF;
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, healedRoot));

        await Assert.CatchAsync<InvalidOperationException>(() => runner.RunBalHealing(firstPivot, default));

        _healing.DidNotReceive().FinalizeSync(Arg.Any<BlockHeader>());
    }

    [Test]
    public async Task Syncs_the_state_again_when_the_pivot_is_reorged_out()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader canonical = blockTree.FindHeader(10)!;
        // Same height, different hash: the block tree does not have it on the main chain.
        BlockHeader orphaned = Build.A.BlockHeader.WithNumber(10).TestObject;

        _pivot.GetPivotHeader().Returns(canonical);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(canonical.StateRoot);
        _snapTrieFactory.LoadCheckpoint().Returns(CreateCheckpoint(orphaned));

        await runner.RunSnapSyncWithBalHealing(orphaned, default);

        // The first attempt healed onto an orphaned pivot, so it must be thrown away and synced again.
        await _snapSyncRunner.Received(2).Run(Arg.Any<CancellationToken>());
        _healing.Received(1).FinalizeSync(canonical);
        _snapTrieFactory.Received(2).SaveCheckpoint(null);
        _snapTrieFactory.DidNotReceive().SaveCheckpoint(Arg.Is<SnapCheckpoint?>(static c => c != null));
    }

    // Healing writes are not durable until flushed, so the checkpoint of the finished ranges has to be gone before the
    // first of them: a crash during healing must start the sync over.
    [Test]
    public async Task Deletes_the_checkpoint_before_healing_writes()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        BlockHeader pivot = container.Resolve<IBlockTree>().FindHeader(10)!;

        _pivot.GetPivotHeader().Returns(pivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(pivot.StateRoot);
        _snapTrieFactory.LoadCheckpoint().Returns(CreateCheckpoint(pivot));

        await runner.RunSnapSyncWithBalHealing(pivot, default);

        Received.InOrder(() =>
        {
            _snapSyncRunner.Run(Arg.Any<CancellationToken>());
            _snapTrieFactory.SaveCheckpoint(null);
            _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>());
            _healing.FinalizeSync(pivot);
        });
        _snapTrieFactory.DidNotReceive().SaveCheckpoint(Arg.Is<SnapCheckpoint?>(static c => c != null));
    }

    // Trie-node healing skips a node already present by hash, so a crash during it must not resume ranges whose nodes
    // may be on disk without their flat entries.
    [Test]
    public async Task Deletes_the_checkpoint_before_trie_node_healing([Values] bool snapResume)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        ISyncConfig syncConfig = container.Resolve<ISyncConfig>();
        syncConfig.SnapSync = true;
        syncConfig.BalHealing = false;
        syncConfig.SnapResume = snapResume;
        BlockHeader pivot = container.Resolve<IBlockTree>().FindHeader(10)!;

        _pivot.GetPivotHeader().Returns(pivot);
        _snapTrieFactory.LoadCheckpoint().Returns(null, CreateCheckpoint(pivot));

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await runner.Run(timeout.Token);

        Assert.That(timeout.IsCancellationRequested, Is.False, "state sync finished");
        if (snapResume)
        {
            Received.InOrder(() =>
            {
                _snapSyncRunner.Run(Arg.Any<CancellationToken>());
                _snapTrieFactory.SaveCheckpoint(null);
                _pivot.UpdateHeaderForcefully();
            });
        }
        else
        {
            _snapTrieFactory.DidNotReceiveWithAnyArgs().SaveCheckpoint(default);
        }
    }

    [Test]
    public async Task Reports_each_phase_and_clears_it_at_the_end([Values] bool verified)
    {
        List<SyncStatus> phases = [];
        ISyncReport tracker = Substitute.For<ISyncReport>();
        tracker.When(static t => t.SetSyncStatus(SyncStatus.StateSync, Arg.Any<SyncStatus>())).Do(call =>
        {
            SyncStatus phase = call.ArgAt<SyncStatus>(1);
            if (phases.Count == 0 || phases[^1] != phase) phases.Add(phase);
        });
        using IContainer container = BuildRunnerContainer(builder => builder
            .AddSingleton(tracker)
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (_, _) => verified)));
        ISyncConfig syncConfig = container.Resolve<ISyncConfig>();
        syncConfig.SnapSync = true;
        syncConfig.BalHealing = false;
        syncConfig.VerifyTrieOnStateSyncFinished = true;
        _pivot.GetPivotHeader().Returns(container.Resolve<IBlockTree>().FindHeader(10)!);

        Task run = container.Resolve<IStateSyncRunner>().Run(default).WaitAsync(TimeSpan.FromSeconds(30));
        if (verified) await run;
        else await Assert.ThatAsync(() => run, Throws.InvalidOperationException);

        Assert.That(phases, Is.EqualTo(new[]
        {
            SyncStatus.StateWaiting, SyncStatus.SnapRanges, SyncStatus.StateWaiting, SyncStatus.StateHealing, SyncStatus.StateVerifying, SyncStatus.None
        }));
    }

    // The snap sync runner can return normally on a shutdown during the state ranges, having saved the checkpoint of
    // the partial ranges, which must then stay as it is.
    [Test]
    public async Task Leaves_the_checkpoint_untouched_at_a_graceful_stop_during_the_ranges()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        BlockHeader pivot = container.Resolve<IBlockTree>().FindHeader(10)!;

        using CancellationTokenSource shutdown = new();
        _snapSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            shutdown.Cancel();
            return Task.CompletedTask;
        });
        _snapTrieFactory.LoadCheckpoint().Returns(null, CreateCheckpoint(pivot));
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(static c =>
        {
            c.Arg<CancellationToken>().ThrowIfCancellationRequested();
            return TestItem.KeccakA;
        });

        await Assert.ThatAsync(() => runner.RunSnapSyncWithBalHealing(pivot, shutdown.Token), Throws.InstanceOf<OperationCanceledException>());

        _snapTrieFactory.DidNotReceiveWithAnyArgs().SaveCheckpoint(default);
    }

    public enum HealingStop { DuringReassembly, DuringApply, AfterRound, AwaitingFinalPivot }

    // A graceful shutdown lands between the chunks healing writes, so once they are flushed the checkpoint of the
    // finished ranges is good to resume from again. With resuming off, nothing is checkpointed.
    [Test]
    public async Task Saves_the_checkpoint_again_at_a_graceful_stop_during_healing([Values] HealingStop stop, [Values] bool snapResume)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        container.Resolve<ISyncConfig>().SnapResume = snapResume;

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);
        SnapCheckpoint checkpoint = CreateCheckpoint(firstPivot);
        _snapTrieFactory.LoadCheckpoint().Returns(checkpoint);
        _pivot.GetPivotHeader().Returns(lastPivot);

        using CancellationTokenSource shutdown = new();
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            StopAt(HealingStop.DuringReassembly, throws: true);
            return TestItem.KeccakA;
        });
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            StopAt(HealingStop.DuringApply, throws: true);
            // A stop during the last chunk of a round returns its root, as the chunk is written whole.
            StopAt(HealingStop.AfterRound, throws: false);
            return (false, lastPivot.StateRoot);
        });
        _pivot.CanFinalize(lastPivot).Returns(_ =>
        {
            StopAt(HealingStop.AwaitingFinalPivot, throws: false);
            return stop != HealingStop.AwaitingFinalPivot;
        });

        await Assert.ThatAsync(() => runner.RunSnapSyncWithBalHealing(firstPivot, shutdown.Token), Throws.InstanceOf<OperationCanceledException>());

        _healing.DidNotReceive().FinalizeSync(Arg.Any<BlockHeader>());
        if (snapResume)
        {
            Received.InOrder(() =>
            {
                _snapTrieFactory.SaveCheckpoint(null);
                _snapTrieFactory.SaveCheckpoint(checkpoint);
            });
        }
        else
        {
            _snapTrieFactory.DidNotReceiveWithAnyArgs().SaveCheckpoint(default);
        }

        void StopAt(HealingStop at, bool throws)
        {
            if (stop != at) return;
            shutdown.Cancel();
            if (throws) shutdown.Token.ThrowIfCancellationRequested();
        }
    }

    [Test]
    public async Task Does_not_finalize_when_the_pivot_is_reorged_out_during_verification()
    {
        IBlockTree? blockTree = null;
        List<BlockHeader> verified = [];
        using IContainer container = BuildRunnerContainer(builder => builder
            .AddDecorator<ISyncConfig>((_, cfg) =>
            {
                cfg.VerifyTrieOnStateSyncFinished = true;
                return cfg;
            })
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (pivot, _) =>
            {
                verified.Add(pivot);
                blockTree!.DeleteChainSlice(pivot.Number, force: true);
                return true;
            })));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);

        _pivot.GetPivotHeader().Returns(lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, lastPivot.StateRoot));
        // The pivot leaves the main chain while its (internally consistent) state is being verified.
        Exception? reorged = await Assert.CatchAsync(() => runner.RunBalHealing(firstPivot, default));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reorged?.Message, Does.Contain("reorged out"));
            Assert.That(verified, Has.Count.EqualTo(1));
            Assert.That(verified[0], Is.EqualTo(lastPivot));
        }
        _healing.DidNotReceive().FinalizeSync(Arg.Any<BlockHeader>());
    }

    [Test]
    public async Task Does_not_finalize_when_the_active_beacon_branch_changes_during_verification()
    {
        IBlockTree? blockTree = null;
        Hash256? alternateHash = null;
        using IContainer container = BuildRunnerContainer(builder => builder
            .AddDecorator<ISyncConfig>((_, cfg) =>
            {
                cfg.VerifyTrieOnStateSyncFinished = true;
                return cfg;
            })
            .AddSingleton<IBeaconSyncStrategy>(_ =>
            {
                IBeaconSyncStrategy strategy = Substitute.For<IBeaconSyncStrategy>();
                strategy.GetTargetBlockHeight().Returns((ulong?)0UL);
                strategy.GetHeadBlockHash().Returns(_ => alternateHash);
                return strategy;
            })
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (pivot, _) =>
            {
                BlockInfo replacement = new(alternateHash!, UInt256.Zero, BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain)
                {
                    BlockNumber = pivot.Number,
                };
                blockTree!.UpdateBeaconMainChain([replacement], pivot.Number);
                return true;
            })));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        BlockHeader alternate = Build.A.BlockHeader
            .WithNumber(lastPivot.Number)
            .WithParentHash(lastPivot.ParentHash!)
            .WithStateRoot(lastPivot.StateRoot!)
            .WithExtraData([1])
            .TestObject;
        blockTree.Insert(alternate, BlockTreeInsertHeaderOptions.BeaconBlockInsert);
        alternateHash = alternate.Hash;

        BlockInfo pivotInfo = blockTree.GetInfo(lastPivot.Number, lastPivot.Hash!).Info!;
        pivotInfo.Metadata = BlockMetadata.BeaconHeader | BlockMetadata.BeaconMainChain;
        pivotInfo.BlockNumber = lastPivot.Number;
        blockTree.UpdateBeaconMainChain([pivotInfo], lastPivot.Number);
        SeedBals(container, lastPivot);

        _pivot.GetPivotHeader().Returns(lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, lastPivot.StateRoot));

        Exception? reorged = await Assert.CatchAsync(() => runner.RunBalHealing(firstPivot, default));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reorged?.Message, Does.Contain("reorged out"));
            Assert.That(blockTree.IsMainChain(lastPivot), Is.True, "the execution chain is still canonical");
        }
        _healing.DidNotReceive().FinalizeSync(Arg.Any<BlockHeader>());
    }

    [Test]
    public async Task Syncs_to_a_new_pivot_when_the_tree_sync_pivot_is_reorged_out_during_verification([Values] bool intermediate)
    {
        RemoteDbContext remote = new(_logManager);
        remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
        remote.StateTree.Commit();

        // Finalizing the patricia store records the pivot as the oldest state block.
        IStateBoundaryWriter stateBoundary = Substitute.For<IStateBoundaryWriter>();
        IBlockTree? blockTree = null;
        List<BlockHeader> verified = [];
        List<BlockHeader> consumed = [];
        await using IContainer container = PrepareDownloader(remote, configureBuilder: builder => builder
            .AddDecorator<IStateSyncPivot>((_, inner) => intermediate ? new IntermediateStateSyncPivot(inner, consumed.Add) : inner)
            .AddDecorator<ISyncConfig>((_, cfg) =>
            {
                cfg.VerifyTrieOnStateSyncFinished = true;
                return cfg;
            })
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (pivot, _) =>
            {
                verified.Add(pivot);
                if (verified.Count == 1) blockTree!.DeleteChainSlice(pivot.Number, force: true);
                return true;
            }))
            .AddSingleton<IStateBoundaryWriter>(stateBoundary));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        blockTree = container.Resolve<IBlockTree>();

        await runner.RunStateSyncRounds(default).WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength));

        Assert.That(verified, Has.Count.EqualTo(intermediate ? 3 : 2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verified[1].Hash, Is.Not.EqualTo(verified[0].Hash));
            Assert.That(blockTree.IsMainChain(verified[1]), Is.True);
            Assert.That(consumed, Is.EqualTo(intermediate ? new[] { verified[1] } : []));
        }

        stateBoundary.Received(1).OldestStateBlock = verified[1].Number;
    }

    [TestCase(true, TestName = "Does_not_publish_an_unverified_intermediate_flat_state_when_final_verification_is_disabled")]
    [TestCase(false, TestName = "Releases_intermediate_flat_state_when_the_consumer_throws")]
    public async Task Failed_intermediate_flat_state_does_not_leave_published_state(bool failVerification)
    {
        RemoteDbContext remote = new(_logManager);
        remote.StateTree.Set(TestItem.AddressA, Build.An.Account.WithBalance(1).TestObject);
        remote.StateTree.Commit();

        List<BlockHeader> verified = [];
        List<BlockHeader> consumed = [];
        bool stateWasAvailableToConsumer = false;
        await using IContainer container = PrepareDownloader(remote, configureBuilder: builder => builder
            .AddDecorator<IStateSyncPivot>((context, inner) =>
            {
                FlatSyncState syncState = context.Resolve<FlatSyncState>();
                return new IntermediateStateSyncPivot(inner, pivot =>
                {
                    consumed.Add(pivot);
                    stateWasAvailableToConsumer = syncState.HasState(new StateId(pivot));
                    throw new InvalidOperationException("Gap snapshot consumer failed.");
                });
            })
            .AddDecorator<ISyncConfig>((_, config) =>
            {
                config.VerifyTrieOnStateSyncFinished = false;
                return config;
            })
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (pivot, _) =>
            {
                verified.Add(pivot);
                return !failVerification;
            })), useFlatDb: true);
        IStateSyncRunner runner = container.Resolve<IStateSyncRunner>();

        InvalidOperationException? failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.Run(default).WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength)));

        Assert.That(verified, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure?.Message, Does.Contain(failVerification ? "did not pass verification" : "Gap snapshot consumer failed"));
            Assert.That(consumed, Has.Count.EqualTo(failVerification ? 0 : 1));
            Assert.That(stateWasAvailableToConsumer, Is.EqualTo(!failVerification));
            Assert.That(container.Resolve<FlatSyncState>().HasState(new StateId(verified[0])), Is.False);
            Assert.That(container.Resolve<IStateBoundary>().OldestStateBlock, Is.Null);
        }
    }

    private sealed class IntermediateStateSyncPivot(IStateSyncPivot inner, Action<BlockHeader> consume) : IStateSyncPivot
    {
        private bool _completed;
        public BlockHeader? GetPivotHeader() => inner.GetPivotHeader();
        public void UpdateHeaderForcefully() => inner.UpdateHeaderForcefully();
        public ConcurrentHashSet<Hash256> UpdatedStorages => inner.UpdatedStorages;
        public ulong Diff => inner.Diff;
        public bool CanFinalize(BlockHeader pivot) => _completed;
        public void OnStateSynced(BlockHeader pivot)
        {
            consume(pivot);
            _completed = true;
        }
    }

    // On a slow chain or a large state, verification outlasts the 128 blocks the full state finder looks back by default.
    [Test]
    public async Task Switches_to_full_sync_when_verification_outlasts_the_state_lookback()
    {
        const int blocksDuringVerification = 200;
        RemoteDbContext remote = new(_logManager);
        remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
        remote.StateTree.Commit();

        // Headers only, as during a fast sync: the head is still at genesis, so the state has to be found behind the best
        // suggested header.
        IBlockTree blockTree = Build.A.BlockTree().OfChainLength(1).TestObject;
        void InsertHeaders(int count, Hash256 stateRoot)
        {
            for (int i = 0; i < count; i++)
            {
                BlockHeader header = Build.A.BlockHeader
                    .WithParent(blockTree.BestSuggestedHeader!)
                    .WithStateRoot(stateRoot)
                    .TestObject;
                blockTree.Insert(header);
            }
        }

        InsertHeaders(99, remote.StateTree.RootHash);
        List<BlockHeader> verified = [];
        await using IContainer container = PrepareDownloader(remote, configureBuilder: builder => builder
            .AddDecorator<ISyncConfig>((_, cfg) =>
            {
                cfg.VerifyTrieOnStateSyncFinished = true;
                return cfg;
            })
            .AddSingleton<IBlockTree>(blockTree)
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (pivot, _) =>
            {
                verified.Add(pivot);
                InsertHeaders(blocksDuringVerification, TestItem.KeccakB);
                return true;
            })));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();

        await runner.RunStateSyncRounds(default).WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength));

        Assert.That(verified, Has.Count.EqualTo(1));
        BlockHeader bestHeader = blockTree.BestSuggestedHeader!;
        Assert.That(bestHeader.Number, Is.EqualTo(verified[0].Number + blocksDuringVerification));

        // The mode selector reads the state through the finder state sync told about the synced pivot.
        IFullStateFinder fullStateFinder = container.Resolve<IFullStateFinder>();
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(_ => fullStateFinder.FindBestFullState());
        progress.FindBestHeader().Returns(bestHeader.Number);
        progress.IsFastBlocksHeadersFinished().Returns(true);
        progress.IsFastBlocksBodiesFinished().Returns(true);
        progress.IsFastBlocksReceiptsFinished().Returns(true);
        progress.IsFastBlockAccessListsFinished().Returns(true);
        progress.SyncPivot.Returns((verified[0].Number, verified[0].Hash!));

        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.HeadHash.Returns(bestHeader.Hash);
        peer.HeadNumber.Returns(bestHeader.Number);
        peer.TotalDifficulty.Returns(blockTree.GetTotalDifficulty(bestHeader)!.Value);
        peer.IsInitialized.Returns(true);
        ISyncPeerPool peerPool = Substitute.For<ISyncPeerPool>();
        peerPool.InitializedPeers.Returns(_ => [new PeerInfo(peer)]);
        peerPool.AllPeers.Returns(_ => [new PeerInfo(peer)]);

        MultiSyncModeSelector selector = new(progress, peerPool, container.Resolve<ISyncConfig>(), No.BeaconSync,
            new TotalDifficultyBetterPeerStrategy(_logManager), Substitute.For<ISyncReport>(), _logManager);
        await selector.StopAsync();
        selector.Update();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(progress.FindBestFullState(), Is.EqualTo(verified[0].Number));
            Assert.That(selector.Current & (SyncMode.Full | SyncMode.StateNodes), Is.EqualTo(SyncMode.Full));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Saves_the_checkpoint_again_at_shutdown_during_verification(bool snapResume)
    {
        using CancellationTokenSource shutdown = new();
        using IContainer container = BuildRunnerContainer(builder => builder
            .AddDecorator<ISyncConfig>((_, cfg) =>
            {
                cfg.SnapResume = snapResume;
                cfg.VerifyTrieOnStateSyncFinished = true;
                return cfg;
            })
            .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (_, _) =>
            {
                shutdown.Cancel();
                return true;
            })));
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);
        SnapCheckpoint checkpoint = CreateCheckpoint(firstPivot);
        _snapTrieFactory.LoadCheckpoint().Returns(checkpoint);
        _pivot.GetPivotHeader().Returns(lastPivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA);
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, lastPivot.StateRoot));

        await Assert.ThatAsync(() => runner.RunSnapSyncWithBalHealing(firstPivot, shutdown.Token), Throws.InstanceOf<OperationCanceledException>());

        _healing.DidNotReceive().FinalizeSync(Arg.Any<BlockHeader>());
        if (snapResume)
        {
            _snapTrieFactory.Received(1).SaveCheckpoint(null);
            _snapTrieFactory.Received(1).SaveCheckpoint(checkpoint);
        }
        else
        {
            _snapTrieFactory.DidNotReceiveWithAnyArgs().SaveCheckpoint(default);
        }
    }

    [Test]
    public async Task Finalization_failure_does_not_restart_the_download()
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        BlockHeader pivot = container.Resolve<IBlockTree>().FindHeader(11)!;
        _pivot.GetPivotHeader().Returns(pivot);
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(pivot.StateRoot);
        InvalidOperationException failure = new("finalization failed");
        _healing.When(h => h.FinalizeSync(pivot)).Do(_ => throw failure);

        await Assert.ThatAsync(() => runner.RunSnapSyncWithBalHealing(pivot, default), Throws.Exception.SameAs(failure));
        await _snapSyncRunner.Received(1).Run(Arg.Any<CancellationToken>());
    }

    // A failure to heal, of a fresh or a resumed sync, falls back to syncing again from scratch, once: a sync started
    // over that fails again throws.
    [Test]
    public async Task Starts_over_once_when_healing_fails([Values] bool resumed, [Values] bool failsAgain, [Values] bool rangeLost)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();

        BlockHeader firstPivot = blockTree.FindHeader(10)!;
        BlockHeader lastPivot = blockTree.FindHeader(11)!;
        SeedBals(container, lastPivot);
        SnapCheckpoint checkpoint = CreateCheckpoint(firstPivot);
        // A fresh sync has no checkpoint until its ranges are done; every run of the ranges saves one at its end.
        SnapCheckpoint? saved = resumed ? checkpoint : null;
        _snapTrieFactory.LoadCheckpoint().Returns(_ => saved);
        _snapTrieFactory.When(static f => f.SaveCheckpoint(Arg.Any<SnapCheckpoint?>())).Do(c => saved = c.Arg<SnapCheckpoint?>());
        List<SnapCheckpoint?> savedAtRunStart = [];
        _snapSyncRunner.Run(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            savedAtRunStart.Add(saved);
            saved = checkpoint;
            return Task.CompletedTask;
        });

        _pivot.GetPivotHeader().Returns(lastPivot);
        // The sync started over is at the last pivot already, so its reassembled root is final, unless it is wrong again.
        Hash256 restartedRoot = failsAgain ? TestItem.KeccakA : lastPivot.StateRoot!;
        _healing.Reassemble(Arg.Any<IReadOnlyCollection<Hash256>>(), Arg.Any<CancellationToken>()).Returns(TestItem.KeccakA, restartedRoot);
        _healing.ApplyRange(TestItem.KeccakA, firstPivot, lastPivot, Arg.Any<CancellationToken>()).Returns((false, rangeLost ? null : TestItem.KeccakF));

        // Only a regression that keeps starting over runs into the timeout.
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        if (failsAgain) await Assert.CatchAsync<InvalidOperationException>(() => runner.RunSnapSyncWithBalHealing(firstPivot, timeout.Token));
        else await runner.RunSnapSyncWithBalHealing(firstPivot, timeout.Token);

        // The sync started over must not resume the ranges of the state that failed to heal.
        Assert.That(savedAtRunStart, Is.EqualTo(new[] { resumed ? checkpoint : null, null }));
        _healing.Received(failsAgain ? 0 : 1).FinalizeSync(lastPivot);
        _snapTrieFactory.DidNotReceive().SaveCheckpoint(Arg.Is<SnapCheckpoint?>(static c => c != null));
    }

    // Healing with block access lists replays from the first pivot, so a resumed sync has to keep the one its downloaded
    // ranges started from - unless that block left the canonical chain, which leaves nothing to resume, or the node was
    // offline for so long that healing the kept ranges would cost more than downloading them again. A static pivot
    // never moves, so its anchor is resumed however old it is.
    [TestCase(true, 24, false, true, TestName = "Resumes_from_the_checkpoint_anchor")]
    [TestCase(false, 0, false, false, TestName = "Starts_over_when_the_checkpoint_anchor_is_not_canonical")]
    [TestCase(true, 25, false, false, TestName = "Starts_over_when_the_checkpoint_anchor_is_too_old")]
    [TestCase(true, 240, true, true, TestName = "Resumes_from_an_old_checkpoint_anchor_at_a_static_pivot")]
    public void Takes_the_first_pivot_from_the_checkpoint_anchor(bool canonical, int anchorAgeHours, bool staticPivot, bool resumes)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        BlockHeader anchor = canonical
            ? blockTree.FindHeader(10)!
            : Build.A.BlockHeader.WithNumber(10).TestObject;
        if (staticPivot)
        {
            container.Resolve<ISyncConfig>().StaticSnapPivot = true;
            blockTree.SyncPivot = (anchor.Number, anchor.Hash!);
        }

        ((ManualTimestamper)container.Resolve<ITimestamper>()).Set(DateTimeOffset.FromUnixTimeSeconds((long)anchor.Timestamp).UtcDateTime.AddHours(anchorAgeHours));
        _snapTrieFactory.LoadCheckpoint().Returns(CreateCheckpoint(anchor));

        Assert.That(runner.GetResumedAnchor()?.Hash, Is.EqualTo(resumes ? anchor.Hash : null));
        _snapTrieFactory.Received(resumes ? 0 : 1).SaveCheckpoint(null);
    }

    [Test]
    public void Resumes_from_a_checkpoint_at_the_sync_pivot_only_if_the_pivot_policy_selects_it([Values] bool selected)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        BlockHeader anchor = blockTree.FindHeader(10)!;
        blockTree.SyncPivot = (anchor.Number, anchor.Hash!);
        _pivot.CanResumeAtSyncPivot(Arg.Is<BlockHeader>(header => header.Hash == anchor.Hash)).Returns(selected);
        ((ManualTimestamper)container.Resolve<ITimestamper>()).Set(DateTimeOffset.FromUnixTimeSeconds((long)anchor.Timestamp).UtcDateTime);
        _snapTrieFactory.LoadCheckpoint().Returns(CreateCheckpoint(anchor));

        Assert.That(runner.GetResumedAnchor()?.Hash, Is.EqualTo(selected ? anchor.Hash : null));
        _snapTrieFactory.Received(selected ? 0 : 1).SaveCheckpoint(null);
    }

    [Test]
    public void Resumes_from_a_checkpoint_only_if_later_range_pivots_are_canonical([Values] bool canonical)
    {
        using IContainer container = BuildRunnerContainer();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        BlockHeader anchor = blockTree.FindHeader(10)!;
        Hash256 laterHash = canonical ? blockTree.FindHeader(11)!.Hash! : TestItem.KeccakF;
        ((ManualTimestamper)container.Resolve<ITimestamper>()).Set(DateTimeOffset.FromUnixTimeSeconds((long)anchor.Timestamp).UtcDateTime);
        SnapCheckpoint checkpoint = CreateCheckpoint(anchor, [(11, laterHash)]);
        _snapTrieFactory.LoadCheckpoint().Returns(SnapCheckpoint.Decode(checkpoint.Encode()));

        Assert.That(runner.GetResumedAnchor()?.Hash, Is.EqualTo(canonical ? anchor.Hash : null));
        _snapTrieFactory.Received(canonical ? 0 : 1).SaveCheckpoint(null);
    }

    private IContainer BuildRunnerContainer(Action<ContainerBuilder>? configure = null)
    {
        _healing = Substitute.For<IBalHealing>();
        _healing.TryRecoverMissingCode(Arg.Any<CancellationToken>()).Returns(true);
        _snapSyncRunner = Substitute.For<ISnapSyncRunner>();
        _snapTrieFactory = Substitute.For<ISnapTrieFactory>();

        _pivot = Substitute.For<IStateSyncPivot>();
        _pivot.UpdatedStorages.Returns([]);
        _pivot.CanFinalize(Arg.Any<BlockHeader>()).Returns(true);

        // No peer here can serve BALs, so waiting on allocation only slows the retry test down.
        return PrepareDownloader(new RemoteDbContext(_logManager), syncDispatcherAllocateTimeoutMs: 0, configureBuilder: builder =>
        {
            builder
                .AddSingleton<IBalHealing>(_healing)
                .AddSingleton<ISnapSyncRunner>(_snapSyncRunner)
                .AddSingleton<ISnapTrieFactory>(_snapTrieFactory)
                .AddSingleton<IStateSyncPivot>(_pivot);
            configure?.Invoke(builder);
        });
    }

    private static SnapCheckpoint CreateCheckpoint(BlockHeader anchor, (ulong Number, Hash256 Hash)[]? rangePivots = null) => new()
    {
        AnchorNumber = anchor.Number,
        AnchorHash = anchor.Hash!,
        RangePivots = rangePivots ?? [],
        Partitions = [],
        StoragesToRetrieve = [],
        StorageRanges = [],
        AccountsToRefresh = [],
        CodesToRetrieve = [],
        UpdatedStorages = [],
    };

    private static void SeedBals(IContainer container, params BlockHeader[] headers)
    {
        IBlockAccessListStore balStore = container.Resolve<IBlockAccessListStore>();
        foreach (BlockHeader header in headers)
            balStore.Insert(header.Number, header.Hash!, new byte[] { 0xc0 });
    }

    [Test]
    public async Task No_consensus_target_waits_for_headers_to_reach_served_height_minus_lag()
    {
        using IContainer container = PrepareDownloader(new RemoteDbContext(_logManager));
        ISyncConfig config = container.Resolve<ISyncConfig>();
        config.StateMinDistanceFromHead = 32;
        config.HeaderStateDistance = 8;
        container.Resolve<IBeaconSyncStrategy>().GetTargetBlockHeight().Returns((ulong?)null);
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Node.Returns(new Node(TestItem.PublicKeyF, "127.0.0.1", 30303));
        peer.IsInitialized.Returns(true);
        BlockHeader served = Build.A.BlockHeader.WithNumber(100000).TestObject;
        container.Resolve<IBlockTree>().Insert(served, BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
        peer.HeadHash = served.Hash!;
        peer.HeadNumber.Returns(100000UL);
        peer.GetHeadBlockHeader(Arg.Any<Hash256?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<BlockHeader?>(served));
        ISyncPeerPool pool = container.Resolve<ISyncPeerPool>();
        pool.AddPeer(peer);
        container.Resolve<IPeerDifficultyRefreshPool>().UpdateSyncPeerHeadIfHeaderIsBetter(peer, (await peer.GetHeadBlockHeader(served.Hash!, default))!, Keccak.Zero);
        int header = 99936;
        container.Resolve<ISyncProgressResolver>().FindBestHeader().Returns(_ => (ulong)Volatile.Read(ref header));
        ManualTimeProvider clock = new();
        StateSyncRunner runner = (StateSyncRunner)container.Resolve<IStateSyncRunner>();
        runner.PrecursorTimeProvider = clock;
        using CancellationTokenSource cancellation = new(TimeSpan.FromSeconds(10));
        Task wait = (Task)typeof(StateSyncRunner).GetMethod("StateSyncPrecursorWait", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(runner, [cancellation.Token])!;
        try
        {
            await clock.TimerCreated.WaitAsync(cancellation.Token);
            Assert.That(wait.IsCompleted, Is.False, "a served head 64 blocks ahead is outside the 40-block header window and the 64-block sticky window");
            Volatile.Write(ref header, 99937);
            clock.AdvanceAndFireTimer(TimeSpan.FromSeconds(1));
            await wait.WaitAsync(cancellation.Token);
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await wait; }
            catch (OperationCanceledException) { }
        }
    }
}
