// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Snappier;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

public class ColumnGossipRouterReconstructionTests
{
    private const ulong CurrentSlot = 13_410_304;
    private const int Required = Eip7594DasConstants.RequiredColumnsForReconstruction;
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task A_full_store_queue_does_not_hold_the_reconstruction_lock()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        using ColumnStoreWriter writer = new(LimboLogs.Instance);
        DataColumnSidecarPool pool = BeaconTestServices.CreateDataColumnSidecarPool(store: new BeaconChainStore(db, Spec), storeWriter: writer);
        (ColumnGossipRouter router, _, _) = Create(DataColumnReconstruction.TryReconstruct, pool);
        Hash256 root = Seed(pool, CurrentSlot);
        pool.Add(root, CurrentSlot, DataColumnSidecarTestFixture.BuildValidSidecar(Required - 1, CurrentSlot));
        await writer.WhenWritten().WaitAsync(Timeout);
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        writer.Post(() => { entered.Set(); release.Wait(Timeout); });
        Assert.That(entered.Wait(Timeout), Is.True);
        for (int i = 0; i < ColumnStoreWriter.MaxQueued; i++) writer.Post(static () => { });
        Task reconstruction = Task.Run(() => typeof(ColumnGossipRouter).GetMethod("TrackHeldColumnAndMaybeReconstruct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(router, [root, CurrentSlot]));
        bool acquired = false;
        try
        {
            Assert.That(SpinWait.SpinUntil(() => pool.TryGet(root, Required, out _), Timeout), Is.True);
            Lock reconstructionLock = (Lock)typeof(ColumnGossipRouter).GetField("_reconstructionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!;
            acquired = reconstructionLock.TryEnter(TimeSpan.FromSeconds(1));
            if (acquired) reconstructionLock.Exit();
        }
        finally { release.Set(); }
        await reconstruction.WaitAsync(Timeout);
        await router.WhenReconstructed().WaitAsync(Timeout);
        await router.DisposeAsync();
        Assert.That(acquired, Is.True, "disk backpressure must not hold the cross-block reconstruction lock");
    }

    [TestCase(false, TestName = "Sidecars_of_another_root_are_not_blocked_while_one_root_recovers")]
    [TestCase(true, TestName = "A_root_is_never_recovered_twice_concurrently")]
    public async Task Concurrent_sidecars_do_not_wait_for_recovery_or_claim_a_recovering_root(bool sameRoot)
    {
        using GatedRecovery recovery = new(CurrentSlot);
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = new(db, Spec);
        DataColumnSidecarTestFixture.StoreAsImported(store, DataColumnSidecarTestFixture.BuildValidSidecar(0, CurrentSlot));
        (ColumnGossipRouter router, DataColumnSidecarPool pool, ConcurrentBag<DataColumnSidecar> received) = Create(recovery.Recover, store: store);
        Hash256 gatedRoot = Seed(pool, CurrentSlot);
        Hash256 otherRoot = sameRoot ? gatedRoot : Seed(pool, CurrentSlot - 1);

        Task<MessageValidity> gated = Task.Run(() => router.Handle(Required - 1, gloasTopic: false, Message(Required - 1, CurrentSlot)));
        bool entered = recovery.Entered.Wait(Timeout);
        Task<MessageValidity> other = Task.Run(() => router.Handle((ulong)(sameRoot ? Required : Required - 1), gloasTopic: false,
            Message((ulong)(sameRoot ? Required : Required - 1), sameRoot ? CurrentSlot : CurrentSlot - 1)));
        MessageValidity gatedVerdict;
        try
        {
            gatedVerdict = await gated.WaitAsync(Timeout);
            await other.WaitAsync(Timeout);
        }
        finally { recovery.Release.Set(); }
        int callsWhileGated = recovery.Calls;
        await router.WhenReconstructed().WaitAsync(Timeout);
        if (sameRoot)
        {
            typeof(ColumnGossipRouter).GetMethod("TrackHeldColumnAndMaybeReconstruct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(router, [gatedRoot, CurrentSlot]);
        }

        await router.DisposeAsync();
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(entered, Is.True, "fixture: the first root's recovery started");
        Assert.That(gatedVerdict, Is.EqualTo(MessageValidity.Accepted), "the triggering column can be forwarded before recovery is released");
        Assert.That(pool.TryGet(gatedRoot, Eip7594DasConstants.NumberOfColumns - 1, out _), Is.True);
        if (sameRoot)
        {
            Assert.That(callsWhileGated, Is.EqualTo(1), "the recovering root is not claimed again");
            Assert.That(recovery.Calls, Is.EqualTo(1), "a recovered root is never recovered again");
            Assert.That(received.Select(static s => s.Index), Is.Unique);
        }
        else
        {
            Assert.That(pool.TryGet(otherRoot, Eip7594DasConstants.NumberOfColumns - 1, out _), Is.True, "the other root was recovered too");
            Assert.That(received.Count, Is.EqualTo(2 * Eip7594DasConstants.NumberOfColumns - 2 * (Required - 1)), "every missing column of both roots was raised once");
        }
    }

    [Test]
    public async Task A_reconstructed_column_callback_can_wait_for_another_roots_sidecar()
    {
        (ColumnGossipRouter router, DataColumnSidecarPool pool, _) = Create(DataColumnReconstruction.TryReconstruct);
        Seed(pool, CurrentSlot);
        Seed(pool, CurrentSlot - 1);
        Task<MessageValidity>? other = null;
        bool finishedInCallback = false;
        router.DataColumnSidecarReceived += sidecar =>
        {
            if (sidecar.SignedBlockHeader!.Message!.Slot == CurrentSlot && sidecar.Index == Required)
            {
                other = Task.Run(() => router.Handle(Required - 1, gloasTopic: false, Message(Required - 1, CurrentSlot - 1)));
                finishedInCallback = other.Wait(Timeout);
            }
        };

        router.Handle(Required - 1, gloasTopic: false, Message(Required - 1, CurrentSlot));
        await router.WhenReconstructed().WaitAsync(Timeout);
        await router.DisposeAsync();
        Assert.That(other, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(other!.IsCompletedSuccessfully, Is.True);
            Assert.That(finishedInCallback, Is.True);
        }
    }

    [Test]
    public async Task A_recovery_that_fails_or_throws_releases_its_root_for_the_next_column([Values] bool throws)
    {
        int calls = 0;
        (ColumnGossipRouter router, DataColumnSidecarPool pool, _) = Create((IReadOnlyList<DataColumnSidecar> held, out DataColumnSidecar[] full) =>
        {
            full = [];
            if (Interlocked.Increment(ref calls) > 1)
            {
                return DataColumnReconstruction.TryReconstruct(held, out full);
            }

            return throws ? throw new InvalidOperationException("recovery failed") : false;
        });
        Hash256 root = Seed(pool, CurrentSlot);

        router.Handle(Required - 1, gloasTopic: false, Message(Required - 1, CurrentSlot));
        await router.WhenReconstructed().WaitAsync(Timeout);

        bool recoveredEarly = pool.TryGet(root, Eip7594DasConstants.NumberOfColumns - 1, out _);
        router.Handle(Required, gloasTopic: false, Message(Required, CurrentSlot));
        await router.WhenReconstructed().WaitAsync(Timeout);
        await router.DisposeAsync();

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(recoveredEarly, Is.False, "fixture: the first recovery produced nothing");
        Assert.That(calls, Is.EqualTo(2), "the next held column retries the root");
        Assert.That(pool.TryGet(root, Eip7594DasConstants.NumberOfColumns - 1, out _), Is.True);
    }

    [Test]
    public async Task Shutdown_discards_bounded_queued_recovery_and_joins_the_active_recovery()
    {
        using GatedRecovery recovery = new(CurrentSlot);
        (ColumnGossipRouter router, DataColumnSidecarPool pool, ConcurrentBag<DataColumnSidecar> received) = Create(recovery);
        Hash256 root = Seed(pool, CurrentSlot);
        router.Handle(Required - 1, gloasTopic: false, Message(Required - 1, CurrentSlot));
        Assert.That(recovery.Entered.Wait(Timeout), Is.True);
        Task stopped;
        try
        {
            for (int i = 1; i <= ColumnGossipRouter.MaxPendingReconstructions + 1; i++)
            {
                ulong slot = CurrentSlot - (ulong)i;
                Hash256 queuedRoot = Seed(pool, slot);
                pool.Add(queuedRoot, slot, DataColumnSidecarTestFixture.BuildValidSidecar(Required - 1, slot));
                typeof(ColumnGossipRouter).GetMethod("TrackHeldColumnAndMaybeReconstruct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(router, [queuedRoot, slot]);
            }
            System.Collections.ICollection pending = (System.Collections.ICollection)typeof(ColumnGossipRouter)
                .GetField("_pendingReconstructions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!;
            Assert.That(pending.Count, Is.EqualTo(ColumnGossipRouter.MaxPendingReconstructions));
            stopped = router.DisposeAsync().AsTask();
            Assert.That(stopped.IsCompleted, Is.False, "shutdown joins native recovery before dependencies can be disposed");
        }
        finally { recovery.Release.Set(); }
        await stopped.WaitAsync(Timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.TryGet(root, Eip7594DasConstants.NumberOfColumns - 1, out _), Is.False, "cancelled recovery is not exposed");
            Assert.That(recovery.Calls, Is.EqualTo(1));
            Assert.That(received, Has.Count.EqualTo(1), "cancelled recovery raises no reconstructed-column callbacks");
            Assert.That(router.DisposeAsync().IsCompletedSuccessfully, Is.True);
        }
    }

    private static (ColumnGossipRouter Router, DataColumnSidecarPool Pool, ConcurrentBag<DataColumnSidecar> Received) Create(ColumnGossipRouter.DataColumnReconstructor reconstruct, DataColumnSidecarPool? pool = null, BeaconChainStore? store = null)
    {
        pool ??= BeaconTestServices.CreateDataColumnSidecarPool();
        DateTime now = DateTime.UnixEpoch.AddSeconds(Spec.GenesisTime + CurrentSlot * Spec.SecondsPerSlot + 6);
        ManualTimestamper time = new(now);
        ColumnGossipRouter router = new(Spec, new SlotClock(Spec, time), LimboLogs.Instance, pool,
            store ?? BeaconTestServices.CreateBeaconChainStore(new MemColumnsDb<BeaconChainDbColumns>()), new BeaconChainStatusHolder(Spec, time),
            NoForkChoiceView.Instance, UncheckedProposerSignatures.Instance, NoExpectedProposerRule.Instance, new FailedBlockRoots())
        { Reconstruct = reconstruct };
        router.Start(_ => new GossipDigestWindowTests.SilentTopic(), ForkDigest.Compute(Spec, 419_072), [.. Enumerable.Range(0, Eip7594DasConstants.NumberOfColumns).Select(static i => (ulong)i)]);
        ConcurrentBag<DataColumnSidecar> received = [];
        router.DataColumnSidecarReceived += received.Add;
        return (router, pool, received);
    }

    private static (ColumnGossipRouter Router, DataColumnSidecarPool Pool, ConcurrentBag<DataColumnSidecar> Received) Create(GatedRecovery recovery) => Create(recovery.Recover);

    private static Hash256 Seed(DataColumnSidecarPool pool, ulong slot)
    {
        Hash256 root = SszRoots.HashTreeRoot(DataColumnSidecarTestFixture.BuildValidSidecar(0, slot).SignedBlockHeader!.Message!);
        for (ulong column = 0; column < Required - 1; column++)
        {
            pool.Add(root, slot, DataColumnSidecarTestFixture.BuildValidSidecar(column, slot));
        }

        return root;
    }

    private static byte[] Message(ulong column, ulong slot) => Snappy.CompressToArray(DataColumnSidecar.Encode(DataColumnSidecarTestFixture.BuildValidSidecar(column, slot)));

    private sealed class GatedRecovery(ulong gatedSlot) : IDisposable
    {
        private int _calls;

        public ManualResetEventSlim Entered { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(false);
        public int Calls => Volatile.Read(ref _calls);

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }

        public bool Recover(IReadOnlyList<DataColumnSidecar> held, out DataColumnSidecar[] fullMatrix)
        {
            Interlocked.Increment(ref _calls);
            if (held[0].SignedBlockHeader!.Message!.Slot == gatedSlot)
            {
                Entered.Set();
                if (!Release.Wait(TimeSpan.FromSeconds(60)))
                {
                    throw new TimeoutException("The gated recovery was never released");
                }
            }

            return DataColumnReconstruction.TryReconstruct(held, out fullMatrix);
        }
    }
}
