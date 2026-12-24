// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.LightClient.Consensus;
using Nethermind.Int256;
using NSubstitute;
using Nethermind.LightClient.Rpc;
using static Nethermind.LightClient.Test.LightClientTestSigning;

namespace Nethermind.LightClient.Test;

[TestFixture]
public class ConsensusTests
{
    internal static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet with
    {
        ElectraForkEpoch = 0,
        FuluForkEpoch = 1,
        GloasForkEpoch = 1000,
        Forks = [new([0, 0, 0, 0], 0), new([1, 0, 0, 0], 1)],
    };

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_waits_past_two_minutes_then_authenticates_and_persists(CancellationToken token)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint);
        ConsensusJournal journal = fixture.OpenJournal();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource fetching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<LightClientBootstrap> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken requestToken = default;
        Hash256? requestedRoot = null;
        int requests = 0;
        async Task<LightClientBootstrap> Fetch(Hash256 root, Func<LightClientBootstrap, CancellationToken, Task> validate, CancellationToken cancellation)
        {
            requests++;
            requestedRoot = root;
            requestToken = cancellation;
            fetching.SetResult();
            LightClientBootstrap value = await release.Task.WaitAsync(cancellation);
            await validate(value, cancellation);
            return value;
        }
        Task<(LightClientStore Store, bool Resumed)> initializing = ConsensusSync.BootstrapAsync(
            Spec, checkpoint, journal, Fetch, fixture.Clock, stop.Token);
        try
        {
            await fetching.Task.WaitAsync(token);
            fixture.Clock.Advance(TimeSpan.FromSeconds(121));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requestToken.IsCancellationRequested, Is.False, "sparse bootstrap supply must not cancel application startup");
                Assert.That(initializing.IsCompleted, Is.False);
                Assert.That(requestedRoot, Is.EqualTo(checkpoint));
                Assert.That(requests, Is.EqualTo(1));
            }

            release.SetResult(bootstrap);
            (LightClientStore store, bool resumed) = await initializing.WaitAsync(token);
            Assert.That(resumed, Is.False);
            LightClientStore? persisted = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, token);
            Assert.That(persisted, Is.Not.Null, "the bootstrap must be durable before initialization returns");
            Assert.That(persisted!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));

            LightClientUpdate update = Update(2, 3, 4, 1);
            store.Process(update, fixture.CurrentSlot);
            await journal.AppendAsync(update, store, token);
            LightClientStore? replayed = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, token);
            Assert.That(replayed, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(replayed!.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
                Assert.That(replayed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
                Assert.That(replayed.FinalizedHeader.Execution!.StateRoot, Is.EqualTo(update.FinalizedHeader!.Execution!.StateRoot));
            }
        }
        finally
        {
            await stop.CancelAsync();
            release.TrySetCanceled(stop.Token);
            await ((Task)initializing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_application_cancellation_joins_the_fetch_without_persisting(
        [Values] bool alreadyCanceled, CancellationToken token)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        TaskCompletionSource fetching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource unwinding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        async Task<LightClientBootstrap> Fetch(Hash256 root, Func<LightClientBootstrap, CancellationToken, Task> validate, CancellationToken cancellation)
        {
            requests++;
            fetching.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
                await validate(bootstrap, cancellation);
                return bootstrap;
            }
            finally
            {
                unwinding.SetResult();
                await release.Task;
            }
        }
        if (alreadyCanceled) stop.Cancel();
        Task<(LightClientStore Store, bool Resumed)> initializing = ConsensusSync.BootstrapAsync(
            Spec, checkpoint, fixture.OpenJournal(), Fetch, fixture.Clock, stop.Token);
        try
        {
            if (!alreadyCanceled)
            {
                await fetching.Task.WaitAsync(token);
                await stop.CancelAsync();
                await unwinding.Task.WaitAsync(token);
                Assert.That(initializing.IsCompleted, Is.False, "initialization must await the fetch owner's cleanup");
                release.SetResult();
            }
            await Assert.CatchAsync<OperationCanceledException>(async () => await initializing);
            LightClientStore? persisted = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Is.EqualTo(alreadyCanceled ? 0 : 1));
                Assert.That(persisted, Is.Null);
            }
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            await ((Task)initializing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_replays_authenticated_state_without_fetching([Values(10UL, 8195UL)] ulong currentSlot, CancellationToken token)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint);
        ConsensusJournal journal = fixture.OpenJournal();
        LightClientStore store = new(Spec, checkpoint, bootstrap, fixture.CurrentSlot);
        await journal.InitializeAsync(bootstrap, store, token);
        LightClientUpdate update = Update(2, 3, 4, 1);
        store.Process(update, fixture.CurrentSlot);
        await journal.AppendAsync(update, store, token);
        fixture.Clock.Advance(TimeSpan.FromSeconds((currentSlot - 10) * Spec.SecondsPerSlot));
        int requests = 0;

        (LightClientStore replayed, bool resumed) = await ConsensusSync.BootstrapAsync(Spec, checkpoint, fixture.OpenJournal(),
            (_, _, _) =>
            {
                requests++;
                throw new InvalidOperationException("A persisted bootstrap must not be fetched again.");
            }, fixture.Clock, token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed, Is.True);
            Assert.That(requests, Is.Zero);
            Assert.That(replayed.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
            Assert.That(replayed.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
            Assert.That(replayed.FinalizedHeader.Execution!.StateRoot, Is.EqualTo(update.FinalizedHeader!.Execution!.StateRoot));
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_authenticates_before_local_clock_failures_escape_peer_retry(
        [Values("expired", "future", "current")] string anchor, [Values] bool cancelDuringValidation, CancellationToken token)
    {
        LightClientBootstrap bootstrap = Bootstrap(anchor == "future" ? 12UL : 1UL, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint, anchor == "expired" ? 8184UL : 1UL);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        IBeaconSyncPeer peer = Substitute.For<IBeaconSyncPeer>();
        peer.Id.Returns("trusted-checkpoint-peer");
        TaskCompletionSource searching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Hash256? requestedRoot = null;
        async Task<LightClientBootstrap> Fetch(Hash256 root, Func<LightClientBootstrap, CancellationToken, Task> validate, CancellationToken cancellation)
        {
            requestedRoot = root;
            searching.SetResult();
            await release.Task.WaitAsync(cancellation);
            if (cancelDuringValidation) fixture.Clock.BeforeUtcRead = stop.Cancel;
            return await BootstrapFromPeersAsync(fixture.Clock, [peer], (_, _) => Task.FromResult(bootstrap), validate, cancellation);
        }
        Task<(LightClientStore Store, bool Resumed)> initializing = ConsensusSync.BootstrapAsync(
            Spec, checkpoint, fixture.OpenJournal(), Fetch, fixture.Clock, stop.Token);
        try
        {
            await searching.Task.WaitAsync(token);
            if (anchor != "future") fixture.Clock.Advance(TimeSpan.FromSeconds(121));
            release.SetResult();
            if (cancelDuringValidation)
                await Assert.CatchAsync<OperationCanceledException>(async () => await initializing);
            else if (anchor == "current")
            {
                (LightClientStore store, bool resumed) = await initializing.WaitAsync(token);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(resumed, Is.False);
                    Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
                }
            }
            else
                Assert.That(async () => await initializing, Throws.TypeOf<InvalidOperationException>().With.InnerException.TypeOf<LightClientLocalStateException>());
            LightClientStore? persisted = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requestedRoot, Is.EqualTo(checkpoint));
                Assert.That(persisted is not null, Is.EqualTo(anchor == "current" && !cancelDuringValidation));
                peer.DidNotReceive().ReportFailure(Arg.Any<PeerFailureReason>(), Arg.Any<string?>());
            }
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            await ((Task)initializing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_invalid_proofs_cannot_turn_untrusted_data_into_a_terminal_clock_failure(
        [Values("wrong-root", "committee-proof", "missing-header")] string invalid, CancellationToken token)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint, 1);
        LightClientBootstrap bad = Bootstrap(invalid == "wrong-root" ? 12UL : 1UL, 1);
        if (invalid == "committee-proof") bad.CurrentSyncCommitteeBranch![0] = Hash(0x42);
        if (invalid == "missing-header") bad.Header = null;
        IBeaconSyncPeer first = Substitute.For<IBeaconSyncPeer>();
        IBeaconSyncPeer second = Substitute.For<IBeaconSyncPeer>();
        first.Id.Returns("invalid-bootstrap-peer");
        second.Id.Returns("valid-bootstrap-peer");
        List<string> requested = [];
        async Task<LightClientBootstrap> Fetch(Hash256 root, Func<LightClientBootstrap, CancellationToken, Task> validate, CancellationToken cancellation)
        {
            Assert.That(root, Is.EqualTo(checkpoint));
            return await BootstrapFromPeersAsync(fixture.Clock,
                [first, second], (peer, _) =>
                {
                    requested.Add(peer.Id);
                    return Task.FromResult(ReferenceEquals(peer, first) ? bad : bootstrap);
                }, validate, cancellation);
        }

        (LightClientStore store, bool resumed) = await ConsensusSync.BootstrapAsync(
            Spec, checkpoint, fixture.OpenJournal(), Fetch, fixture.Clock, token);
        LightClientStore? persisted = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, token);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(resumed, Is.False);
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        Assert.That(persisted?.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        Assert.That(requested, Is.EqualTo(new[] { first.Id, second.Id }));
        first.Received(1).ReportFailure(PeerFailureReason.ProtocolViolation, Arg.Any<string?>());
        second.DidNotReceive().ReportFailure(Arg.Any<PeerFailureReason>(), Arg.Any<string?>());
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Bootstrap_callback_cancellation_precedes_authentication_of_unproved_data(CancellationToken token)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint, 1);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        IBeaconSyncPeer peer = Substitute.For<IBeaconSyncPeer>();
        peer.Id.Returns("canceled-bootstrap-peer");
        bootstrap.Header = null;

        Task<(LightClientStore Store, bool Resumed)> initializing = ConsensusSync.BootstrapAsync(
            Spec, checkpoint, fixture.OpenJournal(), (_, validate, cancellation) =>
                BootstrapFromPeersAsync(fixture.Clock, [peer], (_, _) =>
                {
                    stop.Cancel();
                    return Task.FromResult(bootstrap);
                }, validate, cancellation), fixture.Clock, stop.Token);
        await Assert.CatchAsync<OperationCanceledException>(async () => await initializing);
        LightClientStore? persisted = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, token);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(persisted, Is.Null);
        peer.DidNotReceive().ReportFailure(Arg.Any<PeerFailureReason>(), Arg.Any<string?>());
    }

    [Test]
    public void Authenticates_finalized_execution_state_and_detaches_snapshots()
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        LightClientStore store = Store(bootstrap);
        LightClientUpdate update = Update(2, 3, 4, 1);
        store.Process(update, 4);
        Hash256 expectedRoot = update.FinalizedHeader!.Execution!.StateRoot!;
        update.FinalizedHeader.Execution.StateRoot = Hash256.Zero;
        LightClientHeader copy = store.FinalizedHeader;
        copy.Execution!.StateRoot = Hash256.Zero;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
        Assert.That(store.FinalizedHeader.Execution!.StateRoot, Is.EqualTo(expectedRoot));
        Assert.That(store.Period, Is.Zero);
    }

    [Test]
    public void Only_supermajority_advances_finalized_state([Values(341, 342, 343)] int participants)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(2, 3, 4, 1, participants: participants);

        store.Process(update, 4);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(participants == 341 ? 1 : 2));
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
    }

    [Test]
    public void Optimistic_update_never_changes_finalized_state([Values(0, 1, 256, 342)] int participants)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate signed = Update(2, 3, 4, 1, participants: participants);
        LightClientOptimisticUpdate update = new()
        {
            AttestedHeader = signed.AttestedHeader,
            SyncAggregate = signed.SyncAggregate,
            SignatureSlot = signed.SignatureSlot,
        };

        if (participants == 0)
            Assert.That(() => store.Process(update, 4), Throws.TypeOf<InvalidDataException>().With.Message.Contains("participants"));
        else store.Process(update, 4);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(participants == 0 ? 1 : 3));
    }

    [Test]
    public void New_finality_keeps_a_higher_optimistic_head_per_sync_protocol()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate signed = Update(2, 10, 11, 1);
        store.Process(new LightClientOptimisticUpdate
        {
            AttestedHeader = signed.AttestedHeader,
            SyncAggregate = signed.SyncAggregate,
            SignatureSlot = signed.SignatureSlot,
        }, 11);
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10));

        store.Process(Update(2, 3, 4, 1), 11);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(10));
    }

    [Test]
    public void Forced_timeout_progress_keeps_finalized_state_separate([Values(8192, 8193)] int elapsedSlots)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(2, 3, 4, 1, participants: 341), 4);

        bool advanced = store.ForceUpdate(1UL + (ulong)elapsedSlots);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(advanced, Is.EqualTo(elapsedSlots > 8192));
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
    }

    [Test]
    public void Forced_progress_restarts_the_update_timeout([Values(16292, 16293)] int currentSlot)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(8100, 8101, 8102, 1, participants: 341, nextKey: 2), 8102);
        Assert.That(store.ForceUpdate(8194), Is.True);
        store.Process(Update(8192, 8193, 8194, 2, participants: 1), 8194);

        bool advanced = store.ForceUpdate((ulong)currentSlot);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(advanced, Is.EqualTo(currentSlot > 8100 + 8192));
        Assert.That(store.Period, Is.EqualTo(advanced ? 1 : 0));
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
    }

    [Test]
    public void Forced_progress_never_moves_the_sync_header_backwards()
    {
        LightClientStore store = Store(Bootstrap(8190, 1));
        store.Process(Update(8100, 8150, 8191, 1, participants: 341, nextKey: 2), 8191);
        Assert.That(store.ForceUpdate(8190 + 8193), Is.True);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.NextSyncCommitteeKnown, Is.True);
        Assert.That(() => store.Process(Update(8100, 8170, 8191, 1, participants: 341), 8190 + 8193),
            Throws.TypeOf<IrrelevantLightClientUpdateException>());
    }

    [Test]
    public void Finality_older_than_forced_progress_only_advances_the_finalized_head()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(8100, 8101, 8102, 1, participants: 341, nextKey: 2), 8102);
        store.ForceUpdate(8194);
        store.Process(Update(8192, 8193, 8194, 2, participants: 1), 8194);
        Assert.That(store.ForceUpdate(16293), Is.True);

        store.Process(Update(8000, 8300, 8301, 2, nextKey: 3), 16293);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8000));
        Assert.That(store.Period, Is.EqualTo(1));
        Assert.That(store.NextSyncCommitteeKnown, Is.False);
        Assert.That(store.BestUpdate!.AttestedHeader!.Beacon!.Slot, Is.EqualTo(8300));
    }

    [Test]
    public void Recovery_candidate_is_detached_from_callers([Values("input", "read", "restored")] string owner)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate input = Update(2, 3, 4, 1, participants: 341, nextKey: 2);
        input.FinalityBranch![0] = new Hash256(input.FinalityBranch[0].Bytes);
        store.Process(input, 4);
        LightClientUpdate candidate = owner == "input" ? input : store.BestUpdate!;
        if (owner == "restored")
        {
            store.RestoreBestUpdate(null, 4);
            store.RestoreBestUpdate(candidate, 4);
        }
        Hash256 original = new(candidate.FinalityBranch![0].Bytes);
        Hash256 committeeRoot = SszRoots.HashTreeRoot(candidate.NextSyncCommittee!);
        candidate.FinalityBranch[0].Bytes[0] ^= 0xff;
        candidate.AttestedHeader!.Beacon!.Slot = 9000;
        candidate.NextSyncCommittee!.Pubkeys![0] = default;
        candidate.SyncAggregate!.SyncCommitteeBits!.SetAll(false);

        LightClientUpdate retained = store.BestUpdate!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(retained.FinalityBranch![0], Is.EqualTo(original));
        Assert.That(retained.AttestedHeader!.Beacon!.Slot, Is.EqualTo(3));
        Assert.That(SszRoots.HashTreeRoot(retained.NextSyncCommittee!), Is.EqualTo(committeeRoot));
        Assert.That(retained.SyncAggregate!.SyncCommitteeBits![0], Is.True);
    }

    [Test]
    public async Task Forced_recovery_runs_before_the_live_age_check_and_is_durable(
        [Values(8193UL, 8194UL)] ulong currentSlot, [Values] bool candidate, [Values] bool incoming)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        LightClientStore store = Store(bootstrap);
        using BootstrapFixture fixture = new(SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), initialSlot: 8101);
        ConsensusJournal journal = fixture.OpenJournal();
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        LightClientUpdate learning = Update(1, 1, 2, 1, nextKey: 2);
        store.Process(learning, fixture.CurrentSlot);
        await journal.AppendAsync(learning, store, CancellationToken.None);
        if (candidate)
        {
            LightClientUpdate weak = Update(8000, 8100, 8101, 1, participants: 1);
            store.Process(weak, fixture.CurrentSlot);
            await journal.AppendAsync(weak, store, CancellationToken.None);
        }
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
        fixture.Clock.Advance(TimeSpan.FromSeconds((currentSlot - fixture.CurrentSlot) * Spec.SecondsPerSlot));
        using SemaphoreSlim gate = new(1, 1);
        int published = 0;
        bool stopped = false;
        ConsensusSync.Processor processor = new(store, journal, Spec, fixture.Clock, gate,
            () => published++, () => stopped = true, NullLogger.Instance, CancellationToken.None);
        bool forceDue = currentSlot == 8194;
        LightClientUpdate signed = Update(8001, 8102, 8103, 1, participants: 1);
        LightClientOptimisticUpdate optimistic = new()
        {
            AttestedHeader = signed.AttestedHeader,
            SyncAggregate = signed.SyncAggregate,
            SignatureSlot = signed.SignatureSlot,
        };
        Task<bool> Process() => incoming ? processor.ProcessAsync(optimistic, CancellationToken.None)
            : processor.ForceUpdateAsync(CancellationToken.None);
        if (forceDue && !candidate)
            Assert.That(async () => await Process(), Throws.TypeOf<InvalidOperationException>());
        else
        {
            Assert.That(await Process(), Is.EqualTo(!incoming && forceDue));
            LightClientStore? replayed = await fixture.OpenJournal().LoadAsync(currentSlot, CancellationToken.None);
            Assert.That(replayed, Is.Not.Null);
            Assert.That(replayed!.HasSameAuthenticatedState(store), Is.True);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(forceDue && !candidate));
            Assert.That(published, Is.EqualTo(forceDue && !candidate ? 0 : (incoming ? 1 : 0) + (forceDue ? 1 : 0)));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(forceDue && candidate ? 8000 : 1));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(gate.CurrentCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Forced_recovery_checks_the_selected_head_at_the_actual_slot([Values(8194UL, 8195UL)] ulong slot)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        LightClientStore store = Store(bootstrap);
        using BootstrapFixture fixture = new(SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), initialSlot: 4);
        ConsensusJournal journal = fixture.OpenJournal();
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        foreach (LightClientUpdate update in new[] { Update(1, 1, 2, 1, nextKey: 2), Update(2, 3, 4, 1, participants: 1) })
        {
            store.Process(update, fixture.CurrentSlot);
            await journal.AppendAsync(update, store, CancellationToken.None);
        }
        fixture.Clock.Advance(TimeSpan.FromSeconds((slot - fixture.CurrentSlot) * Spec.SecondsPerSlot));
        using SemaphoreSlim gate = new(1, 1);
        int stops = 0, publications = 0;
        ConsensusSync.Processor processor = new(store, journal, Spec, fixture.Clock, gate,
            () => publications++, () => stops++, NullLogger.Instance, CancellationToken.None);

        bool expired = slot == 8195;
        if (expired)
        {
            Assert.That(async () => await processor.ForceUpdateAsync(CancellationToken.None),
                Throws.TypeOf<InvalidOperationException>().With.InnerException.TypeOf<LightClientLocalStateException>());
            Assert.That(async () => await fixture.OpenJournal().LoadAsync(slot, CancellationToken.None),
                Throws.TypeOf<LightClientLocalStateException>());
        }
        else
        {
            Assert.That(await processor.ForceUpdateAsync(CancellationToken.None), Is.True);
            LightClientStore? replayed = await fixture.OpenJournal().LoadAsync(slot, CancellationToken.None);
            Assert.That(replayed, Is.Not.Null);
            Assert.That(replayed!.HasSameAuthenticatedState(store), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stops, Is.EqualTo(expired ? 1 : 0));
            Assert.That(publications, Is.EqualTo(expired ? 0 : 1));
            Assert.That(store.HasBestUpdate, Is.EqualTo(expired));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(expired ? 1 : 2));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task A_clock_rollback_cannot_mutate_or_publish_forced_state()
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        LightClientStore store = Store(bootstrap);
        using BootstrapFixture fixture = new(SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), initialSlot: 8201);
        ConsensusJournal journal = fixture.OpenJournal();
        await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
        foreach (LightClientUpdate update in new[] { Update(1, 1, 2, 1, nextKey: 2), Update(1, 8200, 8201, 2) })
        {
            store.Process(update, fixture.CurrentSlot);
            await journal.AppendAsync(update, store, CancellationToken.None);
        }
        fixture.Clock.ShiftUtc(-TimeSpan.FromSeconds(7 * Spec.SecondsPerSlot));
        using SemaphoreSlim gate = new(1, 1);
        int callbacks = 0;
        ConsensusSync.Processor processor = new(store, journal, Spec, fixture.Clock, gate,
            () => callbacks++, () => callbacks++, NullLogger.Instance, CancellationToken.None);

        Assert.That(async () => await processor.ForceUpdateAsync(CancellationToken.None), Throws.TypeOf<LightClientClockException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Period, Is.Zero);
            Assert.That(store.HasBestUpdate, Is.True);
            Assert.That(store.NextSyncCommitteeKnown, Is.True);
            Assert.That(callbacks, Is.Zero);
            Assert.That(gate.CurrentCount, Is.EqualTo(1));
        }
        fixture.Clock.ShiftUtc(TimeSpan.FromSeconds(7 * Spec.SecondsPerSlot));
        Assert.That(await processor.ForceUpdateAsync(CancellationToken.None), Is.True);
        LightClientStore? replayed = await fixture.OpenJournal().LoadAsync(fixture.CurrentSlot, CancellationToken.None);
        Assert.That(replayed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callbacks, Is.EqualTo(1));
            Assert.That(replayed!.HasSameAuthenticatedState(store), Is.True);
        }
    }

    public enum InvalidUpdate
    {
        ExecutionProof,
        FinalityProof,
        Signature,
        FutureSignature,
        AttestationAtSignatureSlot,
        FinalityAfterAttestation,
        UnknownNextPeriod,
        WrongGenesisRoot,
        UnprovedCommittee,
        NextCommitteeProof,
        BranchLength,
        BitfieldLength,
    }

    [Test]
    public void Invalid_update_preserves_the_authenticated_snapshot([Values] InvalidUpdate invalid)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(2, 3, 4, 1);
        switch (invalid)
        {
            case InvalidUpdate.ExecutionProof: update.FinalizedHeader!.ExecutionBranch![0] = Hash(0x42); break;
            case InvalidUpdate.FinalityProof: update.FinalityBranch![0] = Hash(0x42); break;
            case InvalidUpdate.Signature: update.SyncAggregate!.SyncCommitteeSignature = default; break;
            case InvalidUpdate.FutureSignature: update.SignatureSlot = 5; break;
            case InvalidUpdate.AttestationAtSignatureSlot: update.SignatureSlot = 3; break;
            case InvalidUpdate.FinalityAfterAttestation: update.FinalizedHeader!.Beacon!.Slot = 4; break;
            case InvalidUpdate.UnknownNextPeriod: update.SignatureSlot = 8192; break;
            case InvalidUpdate.WrongGenesisRoot: Sign(update, 1, 342, Spec with { GenesisValidatorsRoot = Hash256.Zero }); break;
            case InvalidUpdate.UnprovedCommittee: update.NextSyncCommittee = Committee(2); break;
            case InvalidUpdate.NextCommitteeProof:
                update = Update(2, 3, 4, 1, nextKey: 2);
                update.NextSyncCommitteeBranch![0] = Hash(0x42);
                break;
            case InvalidUpdate.BranchLength: update.FinalityBranch = update.FinalityBranch![..6]; break;
            case InvalidUpdate.BitfieldLength: update.SyncAggregate!.SyncCommitteeBits = new BitArray(511); break;
        }

        if (invalid == InvalidUpdate.FutureSignature)
            Assert.That(() => store.Process(update, 4), Throws.TypeOf<LightClientFutureUpdateException>());
        else if (invalid == InvalidUpdate.UnknownNextPeriod)
            Assert.That(() => store.Process(update, 8192), Throws.TypeOf<LightClientLocalStateException>());
        else
            Assert.That(() => store.Process(update, 4), Throws.TypeOf<InvalidDataException>());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
        Assert.That(store.NextSyncCommitteeKnown, Is.False);
    }

    [Test]
    public void Signature_domain_uses_the_slot_before_the_signature_at_a_fork_boundary([Values] bool wrongDomain)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(30, 31, 32, 1);
        if (wrongDomain) Sign(update, 1, 342, Spec, domainSlot: 32);

        if (wrongDomain)
            Assert.That(() => store.Process(update, 32), Throws.TypeOf<InvalidDataException>().With.Message.Contains("signature"));
        else
        {
            store.Process(update, 32);
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(30));
        }
    }

    [Test]
    public void Learns_then_rotates_committees_and_rejects_the_previous_committee()
    {
        LightClientStore store = Store(Bootstrap(8190, 1));
        store.Process(Update(8190, 8190, 8191, 1, nextKey: 2), 8191);
        Assert.That(store.NextSyncCommitteeKnown, Is.True);
        store.Process(Update(8192, 8193, 8194, 2, nextKey: 3), 8194);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Period, Is.EqualTo(1));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8192));
            Assert.That(store.NextSyncCommitteeKnown, Is.True);
        }

        LightClientUpdate forged = Update(8194, 8195, 8196, 1);
        Assert.That(() => store.Process(forged, 8196), Throws.TypeOf<InvalidDataException>().With.Message.Contains("signature"));
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8192));
    }

    [Test]
    public async Task Catch_up_fetches_each_period_and_stops_before_publishing_invalid_data([Values] bool tamper)
    {
        LightClientStore store = Store(Bootstrap(8190, 1));
        List<ulong> requested = [];
        int publications = 0;
        Task CatchUp() => ConsensusSync.CatchUpAsync(store, Spec, async (period, validate, token) =>
        {
            requested.Add(period);
            LightClientUpdate update = period switch
            {
                0 => Update(8190, 8190, 8191, 1, nextKey: 2),
                1 => Update(8192, 8193, 8194, 2, nextKey: 3),
                2 => Update(16384, 16385, 16386, 3, nextKey: 4),
                _ => throw new AssertionException("Unexpected sync committee period."),
            };
            if (tamper && period == 1) update.SyncAggregate!.SyncCommitteeSignature = default;
            await validate(update, token);
            return update;
        }, () => 16390, (update, _) =>
        {
            store.Process(update, 16390);
            publications++;
            return Task.CompletedTask;
        }, CancellationToken.None);

        if (tamper)
            Assert.That(async () => await CatchUp(), Throws.TypeOf<InvalidDataException>());
        else
            await CatchUp();

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(requested, Is.EqualTo(tamper ? new ulong[] { 0, 1 } : [0, 1, 2]));
        Assert.That(store.Period, Is.EqualTo(tamper ? 0 : 2));
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(tamper ? 8190 : 16384));
        Assert.That(publications, Is.EqualTo(tamper ? 1 : 3));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Catch_up_timeout_returns_to_forced_recovery_without_hiding_caller_cancellation([Values] bool cancel, CancellationToken token)
    {
        LightClientStore store = Store(Bootstrap(8190, 1));
        store.Process(Update(8190, 8190, 8191, 1, nextKey: 2), 8191);
        LightClientUpdate candidate = Update(8190, 8192, 8193, 2);
        store.Process(new LightClientOptimisticUpdate
        {
            AttestedHeader = candidate.AttestedHeader,
            SyncAggregate = candidate.SyncAggregate,
            SignatureSlot = candidate.SignatureSlot,
        }, 8193);
        RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + 16384 * Spec.SecondsPerSlot)));
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        int attempts = 0;
        Task catchUp = ConsensusSync.CatchUpAsync(store, Spec, async (_, _, attempt) =>
        {
            attempts++;
            await Task.Delay(Timeout.InfiniteTimeSpan, attempt);
            throw new AssertionException("The silent supplier must be canceled.");
        }, () => 16384, static (_, _) => throw new AssertionException("No update should be processed."), stop.Token, clock);
        await clock.WaitForTimersAsync(1).WaitAsync(token);

        if (cancel)
        {
            await stop.CancelAsync();
            Assert.That(async () => await catchUp, Throws.InstanceOf<OperationCanceledException>());
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(14.999));
            Assert.That(catchUp.IsCompleted, Is.False);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await catchUp.WaitAsync(token);
            bool forced = store.ForceUpdate(16384);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(forced, Is.True);
                Assert.That(store.Period, Is.EqualTo(1));
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8190));
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public void Finality_only_update_keeps_the_known_next_committee()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(2, 3, 4, 1, nextKey: 2), 4);
        LightClientUpdate update = Update(4, 5, 6, 1);
        store.Process(new LightClientFinalityUpdate
        {
            AttestedHeader = update.AttestedHeader,
            FinalizedHeader = update.FinalizedHeader,
            FinalityBranch = update.FinalityBranch,
            SyncAggregate = update.SyncAggregate,
            SignatureSlot = update.SignatureSlot,
        }, 6);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(4));
        Assert.That(store.NextSyncCommitteeKnown, Is.True);
    }

    [Test]
    public void Refuses_a_malformed_or_infinity_participant_key([Values] bool infinity)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        byte[] encoding = new byte[48];
        if (infinity) encoding[0] = 0xc0;
        bootstrap.CurrentSyncCommittee!.Pubkeys![0] = new BlsPublicKey(encoding);
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [86] = SszRoots.HashTreeRoot(bootstrap.CurrentSyncCommittee) });
        bootstrap.Header!.Beacon!.StateRoot = tree[1];
        bootstrap.CurrentSyncCommitteeBranch = Branch(tree, 86);
        LightClientStore store = Store(bootstrap);

        Assert.That(() => store.Process(Update(2, 3, 4, 1), 4), Throws.TypeOf<InvalidDataException>().With.Message.Contains("public key"));
    }

    [Test]
    public void Prepared_committee_checks_each_updates_participation_and_signature([Values(1, 341, 342, 512)] int participants)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(2, 3, 4, 1), 4);
        LightClientUpdate update = Update(2, 5, 6, 1, participants);
        if (participants < 512)
        {
            update.SyncAggregate!.SyncCommitteeBits![0] = false;
            update.SyncAggregate.SyncCommitteeBits[511] = true;
        }
        store.Process(update, 6);
        store.Process(update, 6);
        Assert.That(store.CurrentMaxParticipants, Is.EqualTo(Math.Max(342, participants)));

        update.SyncAggregate!.SyncCommitteeSignature = default;
        Assert.That(() => store.Process(update, 6), Throws.TypeOf<InvalidDataException>().With.Message.Contains("signature"));
    }

    [Test]
    public void Prepared_committee_revalidates_changed_keys_and_recovers_after_rejection(
        [Values("malformed", "infinity", "torsion", "different")] string mutation, [Values] bool replaceArray)
    {
        SyncCommittee committee = Committee(1);
        LightClientStore.PreparedCommittee prepared = new(committee);
        _ = prepared.Get(0);
        BlsPublicKey original = committee.Pubkeys![0];
        if (replaceArray) committee.Pubkeys = (BlsPublicKey[])committee.Pubkeys.Clone();
        byte[] infinity = new byte[48];
        infinity[0] = 0xc0;
        committee.Pubkeys[0] = mutation switch
        {
            "infinity" => new BlsPublicKey(infinity),
            "torsion" => PublicKeyWithTorsion(),
            "different" => new BlsPublicKey(new Bls.P1(Key(2)).Compress()),
            _ => default,
        };
        if (mutation == "different")
            Assert.That(new BlsPublicKey(prepared.Get(0).Compress()), Is.EqualTo(committee.Pubkeys[0]));
        else
            Assert.That(() => { _ = prepared.Get(0); }, Throws.TypeOf<InvalidDataException>().With.Message.Contains("public key"));

        committee.Pubkeys[0] = original;
        Assert.That(new BlsPublicKey(prepared.Get(0).Compress()), Is.EqualTo(original));
    }

    [Test]
    public void Prepared_next_committee_remains_valid_after_rotation()
    {
        LightClientStore store = Store(Bootstrap(8188, 1));
        store.Process(Update(8188, 8189, 8190, 1, nextKey: 2), 8190);
        store.Process(Update(8188, 8191, 8192, 2), 8192);
        store.Process(Update(8192, 8193, 8194, 2, nextKey: 3), 8194);
        store.Process(Update(8192, 8195, 8196, 2), 8196);
        Assert.That(store.Period, Is.EqualTo(1));
        Assert.That(() => store.Process(Update(8192, 8197, 8198, 1), 8198),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("signature"));
        store.Process(Update(8192, 16383, 16384, 3), 16384);
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(16383));
    }

    [Test]
    public void Checkpoint_age_policy_accepts_its_boundary_and_refuses_the_next_slot([Values(8191, 8192, 8193)] int ageSlots)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        BeaconChainSpec spec = Spec with { GloasForkEpoch = ulong.MaxValue };

        if (ageSlots > 8192)
            Assert.That(() => new LightClientStore(spec, checkpoint, bootstrap, (ulong)ageSlots + 1), Throws.TypeOf<LightClientLocalStateException>().With.Message.Contains("256-epoch"));
        else
            Assert.That(new LightClientStore(spec, checkpoint, bootstrap, (ulong)ageSlots + 1).FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
    }

    [Test]
    public void Refuses_unknown_forks([Values] bool beforeElectra)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        BeaconChainSpec unsupported = beforeElectra ? Spec with { ElectraForkEpoch = 1 } : Spec with { GloasForkEpoch = 0 };
        if (beforeElectra)
            Assert.That(() => new LightClientStore(unsupported, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1), Throws.TypeOf<LightClientLocalStateException>());
        else
            Assert.That(() => new LightClientStore(unsupported, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 1), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Refuses_wrong_checkpoint_future_bootstrap_and_expired_checkpoint([Values(0, 1, 2)] int invalid)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = invalid == 0 ? Hash(0x42) : SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        ulong currentSlot = invalid == 1 ? 0 : invalid == 2 ? 8194UL : 1;
        if (invalid == 0)
            Assert.That(() => new LightClientStore(Spec with { GloasForkEpoch = ulong.MaxValue }, checkpoint, bootstrap, currentSlot), Throws.TypeOf<InvalidDataException>());
        else
            Assert.That(() => new LightClientStore(Spec with { GloasForkEpoch = ulong.MaxValue }, checkpoint, bootstrap, currentSlot), Throws.TypeOf<LightClientLocalStateException>());
    }

    [Test]
    public void Generated_ssz_containers_round_trip_authenticated_data()
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        LightClientBootstrap.Decode(LightClientBootstrap.Encode(bootstrap), out LightClientBootstrap decodedBootstrap);
        LightClientStore store = Store(decodedBootstrap);
        LightClientUpdate update = Update(2, 3, 4, 1, nextKey: 2);
        LightClientUpdate.Decode(LightClientUpdate.Encode(update), out LightClientUpdate decodedUpdate);
        store.Process(decodedUpdate, 4);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Execution!.StateRoot, Is.EqualTo(update.FinalizedHeader!.Execution!.StateRoot));
        Assert.That(store.NextSyncCommitteeKnown, Is.True);
    }

    [Test]
    public void Gloas_wire_data_authenticates_execution_hash_and_finality_across_fork(
        [Values(31UL, 32UL)] ulong finalizedSlot, [Values] bool tamper)
    {
        BeaconChainSpec spec = Spec with { GloasForkEpoch = 1 };
        LightClientBootstrap bootstrap = Bootstrap(finalizedSlot - 1, 1);
        LightClientBootstrap decodedBootstrap = LightClientWireCodec.DecodeBootstrap(LightClientWireCodec.EncodeBootstrap(bootstrap, spec), spec);
        LightClientStore store = new(spec, SszRoots.HashTreeRoot(decodedBootstrap.Header!.Beacon!), decodedBootstrap, 34);
        LightClientUpdate update = GloasUpdate(finalizedSlot, 33, 34, 1, spec);
        LightClientUpdate decoded = LightClientWireCodec.DecodeUpdate(LightClientWireCodec.EncodeUpdate(update, spec), spec);
        if (tamper) decoded.FinalizedHeader!.ExecutionBranch![0] = Hash(0x42);

        if (tamper)
            Assert.That(() => store.Process(decoded, 34), Throws.TypeOf<InvalidDataException>().With.Message.Contains("execution"));
        else store.Process(decoded, 34);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(tamper ? finalizedSlot - 1 : finalizedSlot));
        Assert.That(store.FinalizedHeader.ExecutionBlockHash, Is.EqualTo(tamper ? bootstrap.Header!.Execution!.BlockHash : update.FinalizedHeader!.ExecutionBlockHash));
        Assert.That(store.FinalizedHeader.IsGloas, Is.EqualTo(!tamper));
    }

    [Test]
    public async Task Gloas_committee_rollover_and_optimistic_progress_survive_wire_and_journal_replay([Values] bool restartBeforeRollover)
    {
        BeaconChainSpec spec = Spec with { GloasForkEpoch = 1 };
        LightClientBootstrap bootstrap = LightClientWireCodec.DecodeBootstrap(
            LightClientWireCodec.EncodeBootstrap(GloasBootstrap(8188, 1), spec), spec);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        LightClientStore store = new(spec, checkpoint, bootstrap, 8188);
        string directory = Path.Combine(OperatingSystem.IsWindows() ? "C:/Temp" : Path.GetTempPath(),
            "NethermindLightClientGloasRollover", Guid.NewGuid().ToString("N"));
        ConsensusJournal journal = new(directory, spec, "sepolia", checkpoint, NullLogger.Instance);
        try
        {
            await journal.InitializeAsync(bootstrap, store, CancellationToken.None);
            LightClientUpdate learning = LightClientWireCodec.DecodeUpdate(
                LightClientWireCodec.EncodeUpdate(GloasUpdate(8189, 8190, 8191, 1, spec, nextKey: 2), spec), spec);
            store.Process(learning, 8191);
            await journal.AppendAsync(learning, store, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(learning.NextSyncCommitteeBranch, Has.Length.EqualTo(11));
                Assert.That(learning.FinalityBranch, Has.Length.EqualTo(9));
                Assert.That(store.SyncProgress, Is.EqualTo((0UL, true)));
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8190));
            }

            if (restartBeforeRollover) await ResumeAsync(8191);
            LightClientOptimisticUpdate first = Optimistic(8192, 2);
            store.Process(first, 8193);
            await journal.AppendAsync(first, store, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.SyncProgress, Is.EqualTo((0UL, true)));
                Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8189));
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8192));
            }

            LightClientUpdate signedFinality = GloasUpdate(8192, 8194, 8195, 2, spec);
            LightClientFinalityUpdate finality = LightClientWireCodec.DecodeFinality(
                LightClientWireCodec.EncodeFinality(new LightClientFinalityUpdate
                {
                    AttestedHeader = signedFinality.AttestedHeader,
                    FinalizedHeader = signedFinality.FinalizedHeader,
                    FinalityBranch = signedFinality.FinalityBranch,
                    SyncAggregate = signedFinality.SyncAggregate,
                    SignatureSlot = signedFinality.SignatureSlot,
                }, spec), spec);
            store.Process(finality, 8195);
            await journal.AppendAsync(finality, store, CancellationToken.None);
            Assert.That(store.SyncProgress, Is.EqualTo((1UL, false)));

            LightClientUpdate next = LightClientWireCodec.DecodeUpdate(
                LightClientWireCodec.EncodeUpdate(GloasUpdate(8193, 8196, 8197, 2, spec, nextKey: 3), spec), spec);
            store.Process(next, 8197);
            await journal.AppendAsync(next, store, CancellationToken.None);
            await ResumeAsync(8197);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.SyncProgress, Is.EqualTo((1UL, true)));
                Assert.That(store.FinalizedHeader.IsGloas, Is.True);
                Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8193));
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8196));
                Assert.That(store.PreviousMaxParticipants, Is.EqualTo(342));
                Assert.That(store.CurrentMaxParticipants, Is.EqualTo(342));
            }

            Assert.That(() => store.Process(Optimistic(8198, 1), 8199),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("signature"));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8196));
            LightClientOptimisticUpdate latest = Optimistic(8198, 2);
            store.Process(latest, 8199);
            await journal.AppendAsync(latest, store, CancellationToken.None);
            await ResumeAsync(8199);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.SyncProgress, Is.EqualTo((1UL, true)));
                Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8193));
                Assert.That(store.OptimisticHeader.IsGloas, Is.True);
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8198));
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        async Task ResumeAsync(ulong currentSlot)
        {
            journal = new(directory, spec, "sepolia", checkpoint, NullLogger.Instance);
            LightClientStore? resumed = await journal.LoadAsync(currentSlot, CancellationToken.None);
            Assert.That(resumed, Is.Not.Null);
            store = resumed!;
        }

        LightClientOptimisticUpdate Optimistic(ulong attestedSlot, byte key)
        {
            LightClientUpdate signed = GloasUpdate(8189, attestedSlot, attestedSlot + 1, key, spec);
            return LightClientWireCodec.DecodeOptimistic(LightClientWireCodec.EncodeOptimistic(new LightClientOptimisticUpdate
            {
                AttestedHeader = signed.AttestedHeader,
                SyncAggregate = signed.SyncAggregate,
                SignatureSlot = signed.SignatureSlot,
            }, spec), spec);
        }
    }

    [Test]
    public void Gloas_bootstrap_and_noncanonical_wire_data_are_rejected()
    {
        BeaconChainSpec spec = Spec with { GloasForkEpoch = 1 };
        LightClientBootstrap bootstrap = GloasBootstrap(32, 1);
        byte[] wire = LightClientWireCodec.EncodeBootstrap(bootstrap, spec);
        LightClientBootstrap decoded = LightClientWireCodec.DecodeBootstrap(wire, spec);
        LightClientStore store = new(spec, SszRoots.HashTreeRoot(decoded.Header!.Beacon!), decoded, 32);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FinalizedHeader.IsGloas, Is.True);
            Assert.That(store.FinalizedHeader.ExecutionBlockHash, Is.EqualTo(bootstrap.Header!.ExecutionBlockHash));
        }
        Assert.That(() => LightClientWireCodec.DecodeBootstrap([.. wire, 0], spec), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Legacy_wire_offsets_cannot_be_mistaken_for_a_gloas_slot()
    {
        BeaconChainSpec spec = Spec with { GloasForkEpoch = 1 };
        LightClientBootstrap bootstrap = Bootstrap(31, 1);
        byte[] wire = LightClientWireCodec.EncodeBootstrap(bootstrap, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BitConverter.ToUInt64(wire), Is.Not.EqualTo(31UL));
            Assert.That(LightClientWireCodec.DecodeBootstrap(wire, spec).Header!.Beacon!.Slot, Is.EqualTo(31));
        }
        Assert.That(() => LightClientWireCodec.DecodeBootstrap(wire, spec with { GloasForkEpoch = 0 }),
            Throws.TypeOf<InvalidDataException>());
        byte[] invalidOffset = [.. wire];
        invalidOffset.AsSpan(0, sizeof(int)).Clear();
        Assert.That(() => LightClientWireCodec.DecodeBootstrap(invalidOffset, spec),
            Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public async Task Stale_or_future_consensus_retries_within_one_slot([Values(0UL, 21UL, ulong.MaxValue)] ulong optimisticSlot)
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        int repairs = 0;
        Task loop = ConsensusSync.RunRepairLoopAsync(_ => { repairs++; return Task.CompletedTask; },
            () => optimisticSlot, static () => 20, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            await clock.NextTimerAsync();
            Assert.That(repairs, Is.EqualTo(1));
            bool retryElapsed = clock.Advance(TimeSpan.FromSeconds(11));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retryElapsed, Is.False);
                Assert.That(repairs, Is.EqualTo(1), "an unavailable peer must not cause a retry spin");
            }
            bool slotElapsed = clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(slotElapsed, Is.True, "stale consensus must retry within one slot");
            await clock.NextTimerAsync();
            Assert.That(repairs, Is.EqualTo(2));
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        Assert.That(clock.ActiveTimers, Is.Zero);
    }

    [Test]
    public async Task Missing_gossip_exits_healthy_backoff_when_consensus_becomes_stale()
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        ulong optimisticSlot = 100;
        int repairs = 0;
        ulong CurrentSlot() => 100 + (ulong)clock.GetUtcNow().ToUnixTimeSeconds() / 12;
        Task loop = ConsensusSync.RunRepairLoopAsync(_ =>
        {
            repairs++;
            if (repairs > 1) optimisticSlot = CurrentSlot();
            return Task.CompletedTask;
        }, () => optimisticSlot, CurrentSlot, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            await clock.NextTimerAsync();
            for (int slot = 1; slot <= 3; slot++)
            {
                Assert.That(clock.Advance(TimeSpan.FromSeconds(12)), Is.True);
                await clock.NextTimerAsync();
                Assert.That(repairs, Is.EqualTo(slot <= 2 ? 1 : 2));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(optimisticSlot, Is.EqualTo(103));
                Assert.That(clock.GetTimestamp(), Is.EqualTo(TimeSpan.FromSeconds(36).Ticks));
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task Healthy_gossip_keeps_the_one_minute_repair_backoff([Values(0UL, 100UL, ulong.MaxValue - 10)] ulong initialSlot)
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        ulong slot = initialSlot;
        int repairs = 0;
        Task loop = ConsensusSync.RunRepairLoopAsync(_ => { repairs++; return Task.CompletedTask; },
            () => slot, () => slot, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            await clock.NextTimerAsync();
            for (int elapsed = 12; elapsed <= 60; elapsed += 12)
            {
                slot++;
                Assert.That(clock.Advance(TimeSpan.FromSeconds(12)), Is.True);
                await clock.NextTimerAsync();
                Assert.That(repairs, Is.EqualTo(elapsed < 60 ? 1 : 2));
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task A_stalled_repair_keeps_its_deadline_and_waits_one_slot_after_failure()
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        int repairs = 0;
        int expired = 0;
        Task loop = ConsensusSync.RunRepairLoopAsync(async token =>
        {
            repairs++;
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15), clock);
            using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, attempt.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { expired++; }
        }, static () => 0, static () => 100, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            await clock.NextTimerAsync();
            Assert.That(clock.Advance(TimeSpan.FromSeconds(14)), Is.False);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(repairs, Is.EqualTo(1));
                Assert.That(expired, Is.Zero);
            }
            Assert.That(clock.Advance(TimeSpan.FromSeconds(1)), Is.True);
            await clock.NextTimerAsync();
            Assert.That(expired, Is.EqualTo(1));
            bool retryElapsed = clock.Advance(TimeSpan.FromSeconds(11));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retryElapsed, Is.False);
                Assert.That(repairs, Is.EqualTo(1));
            }
            bool slotElapsed = clock.Advance(TimeSpan.FromSeconds(1));
            Assert.That(slotElapsed, Is.True);
            await clock.NextTimerAsync();
            Assert.That(repairs, Is.EqualTo(2));
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        Assert.That(clock.ActiveTimers, Is.Zero);
    }

    [Test]
    public async Task Repair_waits_for_peer_recovery_without_overlapping_or_catching_up_missed_ticks()
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        TaskCompletionSource peerAvailable = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int repairs = 0;
        ulong head = 0;
        Task loop = ConsensusSync.RunRepairLoopAsync(async token =>
        {
            repairs++;
            await peerAvailable.Task.WaitAsync(token);
            head = 100;
        }, () => head, static () => 100, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(90));
            Assert.That(repairs, Is.EqualTo(1), "a pending peer request remains the only repair owner");
            peerAvailable.SetResult();
            await clock.NextTimerAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(head, Is.EqualTo(100));
                Assert.That(repairs, Is.EqualTo(1));
            }
            Assert.That(clock.Advance(TimeSpan.FromSeconds(12)), Is.True);
            await clock.NextTimerAsync();
            Assert.That(repairs, Is.EqualTo(1), "healthy recovery restarts the backoff instead of replaying missed ticks");
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task Repair_loop_cancellation_joins_pending_work([Values] bool repairing)
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task loop = ConsensusSync.RunRepairLoopAsync(async token =>
        {
            if (!repairing) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { released.SetResult(); }
        }, static () => 0, static () => 10, TimeSpan.FromSeconds(12), clock, stop.Token);
        if (!repairing) await clock.NextTimerAsync();
        await StopRepairLoopAsync(loop, stop);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(released.Task.IsCompleted, Is.EqualTo(repairing));
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public void Already_canceled_repair_loop_does_not_request_data()
    {
        using CancellationTokenSource stop = new();
        stop.Cancel();
        int repairs = 0;
        Assert.That(async () => await ConsensusSync.RunRepairLoopAsync(_ => { repairs++; return Task.CompletedTask; },
            static () => 0, static () => 10, TimeSpan.FromSeconds(12), new RepairClock(), stop.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(repairs, Is.Zero);
    }

    [Test]
    public async Task A_stalled_committee_request_does_not_block_signed_optimistic_updates()
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate[] updates = [Update(2, 100, 101, 1), Update(2, 101, 102, 1)];
        int committeeRequests = 0;
        int optimisticRequests = 0;
        Task loop = ConsensusSync.RunRepairLoopsAsync(token => ConsensusSync.CatchUpAsync(store, Spec,
            async (_, _, requestToken) =>
            {
                committeeRequests++;
                await Task.Delay(Timeout.InfiniteTimeSpan, requestToken);
                return updates[0];
            }, static () => 120, static (_, _) => Task.CompletedTask, token),
            _ =>
            {
                LightClientUpdate update = updates[optimisticRequests++];
                store.Process(new LightClientOptimisticUpdate
                {
                    AttestedHeader = update.AttestedHeader,
                    SyncAggregate = update.SyncAggregate,
                    SignatureSlot = update.SignatureSlot,
                }, 120);
                return Task.CompletedTask;
            }, () => store.OptimisticHeader.Beacon!.Slot, static () => 120,
            TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            await clock.NextTimerAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(committeeRequests, Is.EqualTo(1));
                Assert.That(optimisticRequests, Is.EqualTo(1));
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(100));
                Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            }
            Assert.That(clock.Advance(TimeSpan.FromSeconds(12)), Is.True);
            await clock.NextTimerAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(committeeRequests, Is.EqualTo(1));
                Assert.That(optimisticRequests, Is.EqualTo(2));
                Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(101));
                Assert.That(store.SyncProgress, Is.EqualTo((0UL, false)));
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        Assert.That(clock.ActiveTimers, Is.Zero);
    }

    [Test]
    public async Task Independent_optimistic_recovery_keeps_one_pending_request_and_restarts_its_backoff()
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        TaskCompletionSource response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel<int> requests = Channel.CreateUnbounded<int>();
        int optimisticRequests = 0;
        int pending = 0;
        Task loop = ConsensusSync.RunRepairLoopsAsync(token => Task.Delay(Timeout.InfiniteTimeSpan, token),
            async token =>
            {
                Assert.That(Interlocked.Increment(ref pending), Is.EqualTo(1));
                requests.Writer.TryWrite(++optimisticRequests);
                try { await response.Task.WaitAsync(token); }
                finally { Interlocked.Decrement(ref pending); }
            }, static () => 0, static () => 120, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            Assert.That(await requests.Reader.ReadAsync(), Is.EqualTo(1));
            bool pendingElapsed = clock.Advance(TimeSpan.FromSeconds(90));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pendingElapsed, Is.False);
                Assert.That(optimisticRequests, Is.EqualTo(1));
            }
            response.SetResult();
            await clock.NextTimerAsync();
            Assert.That(optimisticRequests, Is.EqualTo(1));
            bool slotElapsed = clock.Advance(TimeSpan.FromSeconds(12));
            Assert.That(slotElapsed, Is.True);
            int nextRequest = await requests.Reader.ReadAsync();
            Assert.That(nextRequest, Is.EqualTo(2));
            await clock.NextTimerAsync();
            Assert.That(optimisticRequests, Is.EqualTo(2), "completed requests do not replay missed slots");
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending, Is.Zero);
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task Repair_failure_cancels_and_joins_the_other_request([Values] bool optimisticFails)
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        TaskCompletionSource fail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool drained = false;
        async Task FailAsync(CancellationToken token)
        {
            await fail.Task.WaitAsync(token);
            throw new IOException("Repair request failed.");
        }
        async Task PendingAsync(CancellationToken token)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                canceled.SetResult();
                await release.Task;
                drained = true;
            }
        }
        Task loop = ConsensusSync.RunRepairLoopsAsync(optimisticFails ? PendingAsync : FailAsync,
            optimisticFails ? FailAsync : PendingAsync, static () => 0, static () => 120,
            TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            fail.SetResult();
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(loop.IsCompleted, Is.False, "failure must await the other request's cancellation cleanup");
                Assert.That(drained, Is.False);
            }
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            Assert.That(async () => await loop, Throws.TypeOf<IOException>());
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(drained, Is.True);
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task Independent_repair_cancellation_joins_both_owners([Values] bool requesting)
    {
        RepairClock clock = new();
        using CancellationTokenSource stop = new();
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int canceling = 0;
        async Task PollAsync(CancellationToken token)
        {
            if (!requesting) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                if (Interlocked.Increment(ref canceling) == 2) canceled.SetResult();
                await release.Task;
            }
        }
        Task loop = ConsensusSync.RunRepairLoopsAsync(PollAsync, PollAsync,
            static () => 0, static () => 120, TimeSpan.FromSeconds(12), clock, stop.Token);
        try
        {
            if (!requesting)
            {
                await clock.NextTimerAsync();
                await clock.NextTimerAsync();
            }
            await stop.CancelAsync();
            if (requesting)
            {
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(loop.IsCompleted, Is.False, "shutdown must join both pending requests");
            }
        }
        finally
        {
            release.TrySetResult();
            await StopRepairLoopAsync(loop, stop);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(canceling, Is.EqualTo(requesting ? 2 : 0));
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public void Already_canceled_independent_repair_does_not_start_either_request()
    {
        using CancellationTokenSource stop = new();
        stop.Cancel();
        int requests = 0;
        Task RequestAsync(CancellationToken _) { requests++; return Task.CompletedTask; }
        Assert.That(async () => await ConsensusSync.RunRepairLoopsAsync(RequestAsync, RequestAsync,
            static () => 0, static () => 120, TimeSpan.FromSeconds(12), new RepairClock(), stop.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(requests, Is.Zero);
    }

    [Test]
    public async Task Held_finalized_resolution_does_not_delay_a_persisted_optimistic_slot_at_the_same_execution_hash()
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        harness.Finalized = PublicationHeader(100, 90);
        harness.Optimistic = PublicationHeader(198, 120);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolve = async (header, token) =>
        {
            Assert.That(header.ExecutionBlockHash, Is.EqualTo(harness.Finalized.ExecutionBlockHash),
                "the already resolved optimistic hash needs no execution request");
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("Canceled resolution cannot return a header.");
        };
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        try
        {
            await entered.Task;
            PublicationSource source = new();
            using RpcBackend rpc = new(source, () => harness.Publisher.Heads.Finalized!, 1,
                getLatestHead: () => harness.Publisher.Heads.Latest,
                isLatestHeadFresh: head => head.IsFresh(200, 10));
            object syncing = await rpc.InvokeAsync("eth_syncing", default, CancellationToken.None);
            object number = await rpc.InvokeAsync("eth_blockNumber", default, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Publisher.Heads.Finalized!.Slot, Is.EqualTo(80));
                Assert.That(harness.Publisher.Heads.Latest, Is.EqualTo(ResolvedPublicationHeader(harness.Optimistic).Head));
                Assert.That(syncing, Is.EqualTo(false));
                Assert.That(number, Is.EqualTo("0x78"));
                Assert.That(source.Requests, Is.Zero);
                Assert.That(harness.Observations.Select(snapshot => snapshot.Latest!.Slot), Is.EqualTo(new ulong[] { 198 }));
                Assert.That(harness.Advertised, Is.Empty);
                Assert.That(harness.Failures, Is.Empty);
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        Assert.That(harness.Clock.ActiveTimers, Is.Zero);
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Fresh_head_waiters_ignore_stale_publications_and_cancel_independently(CancellationToken token)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        Channel<bool> repairs = Channel.CreateUnbounded<bool>();
        using CancellationTokenSource canceledCaller = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<VerifiedHead> canceled = harness.Publisher.WaitForFreshLatestAsync(
            head => head.IsFresh(200, 10), () => repairs.Writer.TryWrite(true), canceledCaller.Token);
        Task<VerifiedHead> survivor = harness.Publisher.WaitForFreshLatestAsync(
            head => head.IsFresh(200, 10), () => repairs.Writer.TryWrite(true), token);
        await repairs.Reader.ReadAsync(token);
        await repairs.Reader.ReadAsync(token);
        await canceledCaller.CancelAsync();
        Assert.That(async () => await canceled, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(survivor.IsCompleted, Is.False);
        harness.Optimistic = PublicationHeader(188, 120);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task loop = harness.Start(stop.Token);
        try
        {
            await repairs.Reader.ReadAsync(token);
            Assert.That(survivor.IsCompleted, Is.False, "an authenticated publication still has to satisfy freshness");
            await harness.Clock.WaitForTimersAsync(4);
            harness.Optimistic = PublicationHeader(198, 120);
            Assert.That(harness.Clock.Advance(TimeSpan.FromSeconds(1)), Is.True);

            VerifiedHead recovered = await survivor.WaitAsync(token);

            Assert.That(recovered, Is.EqualTo(ResolvedPublicationHeader(harness.Optimistic).Head));
            Assert.That(recovered.Slot, Is.EqualTo(198));
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        Assert.That(harness.Clock.ActiveTimers, Is.Zero);
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Fresh_head_waiters_recheck_the_clock_without_repeated_repair_demand(CancellationToken token)
    {
        LightClientHeader header = PublicationHeader(180, 120);
        RepairClock clock = new(DateTimeOffset.FromUnixTimeMilliseconds((long)(Spec.GenesisTime + 180 * Spec.SecondsPerSlot) * 1000 - 1500));
        ConsensusPublisher publisher = new(() => header, () => header,
            static (value, _) => Task.FromResult(ResolvedPublicationHeader(value)), static (_, _) => { }, clock);
        await publisher.PublishFinalizedAsync(token);
        ConsensusPublisher.PublishedHeads published = publisher.Heads;
        int repairs = 0;
        Task<VerifiedHead> recovered = publisher.WaitForFreshLatestAsync(
            head => head.IsFresh(Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds()), 10),
            () => repairs++, token);
        await clock.WaitForTimersAsync(2);
        Assert.That(clock.Advance(TimeSpan.FromMilliseconds(500)), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.IsCompleted, Is.False, "the authenticated head is still ahead of the clock");
            Assert.That(repairs, Is.EqualTo(1), "periodic freshness checks must not flood consensus repair");
        }

        Assert.That(clock.Advance(TimeSpan.FromSeconds(1)), Is.True);

        VerifiedHead latest = await recovered.WaitAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(latest, Is.SameAs(published.Latest));
            Assert.That(publisher.Heads, Is.SameAs(published), "clock recovery does not need another publication");
            Assert.That(repairs, Is.EqualTo(1));
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Publication_during_repair_demand_does_not_lose_the_freshness_wakeup(CancellationToken token)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        harness.Finalized = PublicationHeader(198, 120);
        Task publication = Task.CompletedTask;

        Task<VerifiedHead> recovered = harness.Publisher.WaitForFreshLatestAsync(head => head.IsFresh(200, 10),
            () => publication = harness.Publisher.PublishFinalizedAsync(token), token);

        await publication.WaitAsync(token);
        VerifiedHead latest = await recovered.WaitAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(latest, Is.EqualTo(ResolvedPublicationHeader(harness.Finalized).Head));
            Assert.That(harness.Clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Optimistic_demand_wakes_before_the_next_slot_and_coalesces_while_busy(CancellationToken token)
    {
        RepairClock clock = new();
        Channel<bool> demand = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        Channel<int> requests = Channel.CreateUnbounded<int>();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        int active = 0;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task loop = ConsensusSync.RunRepairLoopsAsync(cancellation => Task.Delay(Timeout.InfiniteTimeSpan, cancellation),
            async cancellation =>
            {
                Assert.That(Interlocked.Increment(ref active), Is.EqualTo(1));
                int request = ++count;
                requests.Writer.TryWrite(request);
                try { if (request == 2) await release.Task.WaitAsync(cancellation); }
                finally { Interlocked.Decrement(ref active); }
            }, static () => 120, static () => 120, TimeSpan.FromSeconds(12), clock, stop.Token, demand.Reader);
        try
        {
            Assert.That(await requests.Reader.ReadAsync(token), Is.EqualTo(1));
            await clock.WaitForTimersAsync(1);
            demand.Writer.TryWrite(true);
            Assert.That(await requests.Reader.ReadAsync(token), Is.EqualTo(2));
            for (int i = 0; i < 10; i++) demand.Writer.TryWrite(true);
            Assert.That(count, Is.EqualTo(2), "demand must not start overlapping consensus requests");
            release.SetResult();
            int nextRequest = await requests.Reader.ReadAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nextRequest, Is.EqualTo(3));
                Assert.That(clock.GetTimestamp(), Is.Zero, "the request must not wait for the periodic repair timer");
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(active, Is.Zero);
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task Publication_commits_preserve_newer_optimistic_heads_and_the_finalized_floor(
        [Values] bool finalizedFirst, [Values("none", "slot", "number")] string floor)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        harness.Finalized = PublicationHeader(floor == "slot" ? 200UL : 190UL, floor == "number" ? (byte)150 : (byte)130);
        harness.Optimistic = PublicationHeader(198, 140);
        TaskCompletionSource<(VerifiedHead Head, ulong Timestamp)> finalized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<(VerifiedHead Head, ulong Timestamp)> optimistic = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolve = (header, token) => (header.ExecutionBlockHash == harness.Finalized.ExecutionBlockHash
            ? finalized.Task : optimistic.Task).WaitAsync(token);
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        try
        {
            if (finalizedFirst) finalized.SetResult(ResolvedPublicationHeader(harness.Finalized));
            else optimistic.SetResult(ResolvedPublicationHeader(harness.Optimistic));
            await harness.Clock.WaitForTimersAsync(2);
            Assert.That(harness.Publisher.Heads.Latest!.Slot,
                Is.EqualTo(finalizedFirst ? harness.Finalized.Beacon!.Slot : 198UL));
            if (finalizedFirst) optimistic.SetResult(ResolvedPublicationHeader(harness.Optimistic));
            else finalized.SetResult(ResolvedPublicationHeader(harness.Finalized));
            await harness.Clock.WaitForTimersAsync(3);

            VerifiedHead expectedFinalized = ResolvedPublicationHeader(harness.Finalized).Head;
            VerifiedHead expectedLatest = floor == "none" ? ResolvedPublicationHeader(harness.Optimistic).Head : expectedFinalized;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Publisher.Heads.Finalized, Is.EqualTo(expectedFinalized));
                Assert.That(harness.Publisher.Heads.Latest, Is.EqualTo(expectedLatest));
                Assert.That(harness.Publisher.Heads.Latest!.Slot, Is.GreaterThanOrEqualTo(expectedFinalized.Slot));
                Assert.That(harness.Publisher.Heads.Latest!.Number, Is.GreaterThanOrEqualTo(expectedFinalized.Number));
                Assert.That(harness.Advertised, Is.EqualTo(new[] { ResolvedPublicationHeader(harness.Finalized) }));
                Assert.That(harness.Failures, Is.Empty);
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task A_newer_optimistic_branch_can_lower_execution_height_above_finality()
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        harness.Optimistic = PublicationHeader(198, 110, branch: 1);
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        try
        {
            await harness.Clock.WaitForTimersAsync(3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Publisher.Heads.Latest, Is.EqualTo(ResolvedPublicationHeader(harness.Optimistic).Head));
                Assert.That(harness.Publisher.Heads.Latest!.Number, Is.LessThan(120));
                Assert.That(harness.Publisher.Heads.Latest!.Number, Is.GreaterThan(harness.Publisher.Heads.Finalized!.Number));
                Assert.That(harness.Advertised, Is.Empty);
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task Same_hash_publication_reuses_execution_metadata_at_a_higher_beacon_slot([Values] bool finalized)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        if (finalized) harness.Finalized = PublicationHeader(198, 80);
        else harness.Optimistic = PublicationHeader(198, 120);
        harness.Resolve = (_, _) => throw new InvalidOperationException("An unchanged execution hash must not be fetched again.");
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        try
        {
            await harness.Clock.WaitForTimersAsync(3);
            ConsensusPublisher.PublishedHeads snapshot = harness.Publisher.Heads;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot.Latest!.Slot, Is.EqualTo(198));
                Assert.That(snapshot.Latest.Number, Is.EqualTo(finalized ? 80 : 120));
                Assert.That(snapshot.Latest.IsFresh(200, 10), Is.True);
                Assert.That(snapshot.FinalizedTimestamp, Is.EqualTo(PublicationTimestamp));
                Assert.That(harness.Advertised.Count, Is.EqualTo(finalized ? 1 : 0));
                Assert.That(harness.Failures, Is.Empty);
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task Publication_failure_retains_heads_and_retries_after_one_virtual_second([Values] bool finalized)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        ConsensusPublisher.PublishedHeads before = harness.Publisher.Heads;
        if (finalized) harness.Finalized = PublicationHeader(190, 130);
        else harness.Optimistic = PublicationHeader(198, 140);
        IOException failure = new("Execution header is unavailable.");
        harness.Resolve = (_, _) => throw failure;
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        try
        {
            await harness.Clock.WaitForTimersAsync(3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(harness.Publisher.Heads, Is.EqualTo(before));
                Assert.That(harness.Failures, Is.EqualTo(new[] { (finalized, (Exception)failure) }));
                Assert.That(harness.Advertised, Is.Empty);
            }
            harness.Resolve = static (header, _) => Task.FromResult(ResolvedPublicationHeader(header));
            Assert.That(harness.Clock.Advance(TimeSpan.FromSeconds(1)), Is.True);
            await harness.Clock.WaitForTimersAsync(3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(finalized ? harness.Publisher.Heads.Finalized : harness.Publisher.Heads.Latest,
                    Is.EqualTo(ResolvedPublicationHeader(finalized ? harness.Finalized : harness.Optimistic).Head));
                Assert.That(harness.Advertised.Count, Is.EqualTo(finalized ? 1 : 0));
                Assert.That(harness.Failures.Count, Is.EqualTo(1));
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
    }

    [Test]
    public async Task Publication_shutdown_cancels_and_joins_inflight_resolution([Values] bool finalized)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        ConsensusPublisher.PublishedHeads before = harness.Publisher.Heads;
        if (finalized) harness.Finalized = PublicationHeader(190, 130);
        else harness.Optimistic = PublicationHeader(198, 140);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolve = async (header, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled.TrySetResult();
                await release.Task;
            }
            return ResolvedPublicationHeader(header);
        };
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        try
        {
            await entered.Task;
            await stop.CancelAsync();
            await canceled.Task;
            Assert.That(loop.IsCompleted, Is.False, "shutdown must join the resolver's cleanup");
        }
        finally
        {
            release.TrySetResult();
            await StopRepairLoopAsync(loop, stop);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Publisher.Heads, Is.EqualTo(before));
            Assert.That(harness.Advertised, Is.Empty);
            Assert.That(harness.Failures, Is.Empty);
            Assert.That(harness.Clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task An_observer_failure_cancels_and_joins_sibling_publication_before_propagating()
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        harness.Finalized = PublicationHeader(190, 130);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolve = async (header, token) =>
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally
            {
                canceled.TrySetResult();
                await release.Task;
            }
            return ResolvedPublicationHeader(header);
        };
        InvalidOperationException failure = new("Observer failed.");
        harness.Observe = _ => throw failure;
        using CancellationTokenSource stop = new();
        Task loop = harness.Start(stop.Token);
        Exception? propagated = null;
        try
        {
            await canceled.Task;
            Assert.That(loop.IsCompleted, Is.False);
        }
        finally
        {
            release.TrySetResult();
            try { await loop; }
            catch (Exception exception) { propagated = exception; }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(propagated, Is.SameAs(failure));
            Assert.That(stop.IsCancellationRequested, Is.False, "the publication owner cancels its own siblings");
            Assert.That(harness.Advertised, Is.Empty);
            Assert.That(harness.Clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task Already_canceled_publication_does_not_read_or_observe_candidates()
    {
        RepairClock clock = new();
        int callbacks = 0;
        ConsensusPublisher publisher = new(() => { callbacks++; return PublicationHeader(80, 80); },
            () => { callbacks++; return PublicationHeader(180, 120); },
            (header, _) => { callbacks++; return Task.FromResult(ResolvedPublicationHeader(header)); },
            (_, _) => callbacks++, clock);
        using CancellationTokenSource stop = new();
        await stop.CancelAsync();
        await publisher.RunAsync(_ => callbacks++, (_, _) => callbacks++, stop.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callbacks, Is.Zero);
            Assert.That(publisher.Heads.Finalized, Is.Null);
            Assert.That(publisher.Heads.Latest, Is.Null);
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    private const ulong PublicationTimestamp = 12345;

    [Test]
    [CancelAfter(15_000)]
    public async Task Persisted_heads_wake_publication_before_the_retry_tick([Values] bool finalized, CancellationToken token)
    {
        PublicationHarness harness = new();
        await harness.SeedAsync();
        TaskCompletionSource<VerifiedHead> published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        LightClientHeader next = PublicationHeader(198, 130);
        harness.Observe = snapshot =>
        {
            VerifiedHead? head = finalized ? snapshot.Finalized : snapshot.Latest;
            if (head is not null && head.BlockHash == next.ExecutionBlockHash) published.TrySetResult(head);
        };
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task loop = harness.Start(stop.Token);
        try
        {
            await harness.Clock.WaitForTimersAsync(3);
            if (finalized) harness.Finalized = next;
            else harness.Optimistic = next;
            harness.Publisher.NotifyPersistedHeadsChanged();

            VerifiedHead head = await published.Task.WaitAsync(token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(head, Is.EqualTo(ResolvedPublicationHeader(next).Head));
                Assert.That(harness.Clock.GetTimestamp(), Is.Zero);
            }
        }
        finally { await StopRepairLoopAsync(loop, stop); }
        Assert.That(harness.Clock.ActiveTimers, Is.Zero);
    }

    private static LightClientHeader PublicationHeader(ulong slot, byte number, byte branch = 0)
    {
        byte[] hash = new byte[32];
        hash[0] = number;
        hash[1] = branch;
        return new() { Beacon = new() { Slot = slot }, ExecutionBlockHash = new(hash) };
    }

    private static (VerifiedHead Head, ulong Timestamp) ResolvedPublicationHeader(LightClientHeader header) =>
        (new(header.Beacon!.Slot, header.ExecutionBlockHash!.Bytes[0], header.ExecutionBlockHash, Hash(0x21)), PublicationTimestamp);

    private sealed class PublicationSource : IExecutionStateSource
    {
        internal int Requests;
        public Task<Account> GetAccountAsync(VerifiedHead head, Address address, CancellationToken cancellationToken) => Unexpected<Account>();
        public Task<UInt256> GetStorageAsync(VerifiedHead head, Address address, Account account, UInt256 key, CancellationToken cancellationToken) => Unexpected<UInt256>();
        public Task<byte[]> GetCodeAsync(Account account, CancellationToken cancellationToken) => Unexpected<byte[]>();
        public Task<BlockHeader> GetHeaderAsync(VerifiedHead head, CancellationToken cancellationToken) => Unexpected<BlockHeader>();
        public Task<Hash256[]> GetAncestorHashesAsync(VerifiedHead head, ulong firstNumber, CancellationToken cancellationToken) => Unexpected<Hash256[]>();

        private Task<T> Unexpected<T>()
        {
            Interlocked.Increment(ref Requests);
            throw new InvalidOperationException("Head freshness RPC must not request execution data.");
        }
    }

    private sealed class PublicationHarness
    {
        private LightClientHeader _finalized = PublicationHeader(80, 80);
        private LightClientHeader _optimistic = PublicationHeader(180, 120);
        private Func<LightClientHeader, CancellationToken, Task<(VerifiedHead Head, ulong Timestamp)>> _resolve =
            static (header, _) => Task.FromResult(ResolvedPublicationHeader(header));

        internal RepairClock Clock { get; } = new();
        internal ConsensusPublisher Publisher { get; }
        internal ConcurrentQueue<ConsensusPublisher.PublishedHeads> Observations { get; } = new();
        internal ConcurrentQueue<(VerifiedHead Head, ulong Timestamp)> Advertised { get; } = new();
        internal ConcurrentQueue<(bool Finalized, Exception Failure)> Failures { get; } = new();
        internal Action<ConsensusPublisher.PublishedHeads>? Observe { get; set; }
        internal LightClientHeader Finalized { get => Volatile.Read(ref _finalized); set => Volatile.Write(ref _finalized, value); }
        internal LightClientHeader Optimistic { get => Volatile.Read(ref _optimistic); set => Volatile.Write(ref _optimistic, value); }
        internal Func<LightClientHeader, CancellationToken, Task<(VerifiedHead Head, ulong Timestamp)>> Resolve
        {
            set => Volatile.Write(ref _resolve, value);
        }

        internal PublicationHarness() => Publisher = new(() => Finalized, () => Optimistic,
            (header, token) => Volatile.Read(ref _resolve)(header, token),
            (head, timestamp) => Advertised.Enqueue((head, timestamp)), Clock);

        internal Task Start(CancellationToken token) => Publisher.RunAsync(snapshot =>
        {
            Observations.Enqueue(snapshot);
            Observe?.Invoke(snapshot);
        }, (finalized, exception) => Failures.Enqueue((finalized, exception)), token);

        internal async Task SeedAsync()
        {
            await Publisher.PublishFinalizedAsync(CancellationToken.None);
            using CancellationTokenSource stop = new();
            Task loop = Start(stop.Token);
            await StopRepairLoopAsync(loop, stop);
            Observations.Clear();
            Advertised.Clear();
            Failures.Clear();
        }
    }

    private static async Task StopRepairLoopAsync(Task loop, CancellationTokenSource stop)
    {
        await stop.CancelAsync();
        try { await loop; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task<LightClientBootstrap> BootstrapFromPeersAsync(TimeProvider clock, IReadOnlyList<IBeaconSyncPeer> peers,
        Func<IBeaconSyncPeer, CancellationToken, Task<LightClientBootstrap>> request,
        Func<LightClientBootstrap, CancellationToken, Task> validate, CancellationToken cancellationToken)
    {
        (LightClientBootstrap? response, _) = await new BeaconPeerTransport.PeerRequests(clock).RequestAsync<LightClientBootstrap>(
            peers, request, async (value, token) =>
            {
                await validate(value, token);
                return true;
            }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Assert.That(response, Is.Not.Null, "a terminal authenticated anchor failure must escape the actual peer retry classifier");
        return response!;
    }

    private sealed class BootstrapFixture(Hash256 checkpoint, ulong initialSlot = 10) : IDisposable
    {
        private readonly string _directory = Path.Combine(OperatingSystem.IsWindows() ? "C:/Temp" : Path.GetTempPath(),
            "NethermindLightClientBootstrapTests", Guid.NewGuid().ToString("N"));
        internal RepairClock Clock { get; } = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + initialSlot * Spec.SecondsPerSlot)));
        internal ulong CurrentSlot => Spec.GetSlotAtTime((ulong)Clock.GetUtcNow().ToUnixTimeSeconds());
        internal ConsensusJournal OpenJournal() => new(_directory, Spec, "mainnet", checkpoint, NullLogger.Instance);
        public void Dispose()
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }

    internal sealed class RepairClock(DateTimeOffset? utcOrigin = null) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<Timer> _timers = [];
        private readonly Channel<TimeSpan> _created = Channel.CreateUnbounded<TimeSpan>();
        private long _ticks;
        private long _utcAdjustment;
        internal Action? BeforeUtcRead;
        internal int ActiveTimers { get { lock (_gate) return _timers.Count; } }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref BeforeUtcRead, null)?.Invoke();
            return (utcOrigin ?? DateTimeOffset.UnixEpoch).AddTicks(GetTimestamp() + Interlocked.Read(ref _utcAdjustment));
        }
        internal void ShiftUtc(TimeSpan elapsed) => Interlocked.Add(ref _utcAdjustment, elapsed.Ticks);
        internal async Task NextTimerAsync() => await _created.Reader.ReadAsync();
        internal async Task WaitForTimersAsync(int count)
        {
            while (ActiveTimers < count) await NextTimerAsync();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timer timer = new(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        internal bool Advance(TimeSpan elapsed)
        {
            List<Timer> due;
            lock (_gate)
            {
                _ticks += elapsed.Ticks;
                due = _timers.Where(timer => timer.Due <= _ticks).ToList();
                foreach (Timer timer in due) _timers.Remove(timer);
            }
            foreach (Timer timer in due) timer.Fire();
            return due.Count > 0;
        }

        private sealed class Timer(RepairClock clock, TimerCallback callback, object? state) : ITimer
        {
            internal long Due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate)
                {
                    clock._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        Due = clock._ticks + dueTime.Ticks;
                        clock._timers.Add(this);
                        clock._created.Writer.TryWrite(dueTime);
                    }
                }
                return true;
            }
            internal void Fire() => callback(state);
            public void Dispose() { lock (clock._gate) clock._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    private static LightClientStore Store(LightClientBootstrap bootstrap) =>
        new(Spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, bootstrap.Header.Beacon!.Slot);

    [Test]
    public void Bootstrap_checkpoint_binding_precedes_unsupported_slot_classification([Values] bool matchesCheckpoint)
    {
        LightClientBootstrap bootstrap = Bootstrap(0, 1);
        Hash256 checkpoint = matchesCheckpoint ? SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!) : Hash(0x42);
        BeaconChainSpec spec = Spec with { ElectraForkEpoch = 1 };
        Assert.That(() => new LightClientStore(spec, checkpoint, bootstrap, 0),
            matchesCheckpoint ? Throws.TypeOf<LightClientLocalStateException>() : Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public async Task Fresh_head_wait_expires_without_publishing_or_substituting_an_old_head()
    {
        PublicationHarness harness = new();
        int requests = 0;
        Task<VerifiedHead> waiting = harness.Publisher.WaitForFreshLatestAsync(static _ => false,
            () => requests++, CancellationToken.None);
        await harness.Clock.WaitForTimersAsync(2);
        Assert.That(waiting.IsCompleted, Is.False);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.That(async () => await waiting, Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.Code)).EqualTo(-32001));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requests, Is.EqualTo(1));
            Assert.That(harness.Publisher.Heads.Latest, Is.Null);
            Assert.That(harness.Publisher.Heads.Finalized, Is.Null);
            Assert.That(harness.Clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task An_authenticated_bootstrap_at_an_unsupported_slot_is_a_terminal_local_failure()
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        Hash256 checkpoint = SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!);
        using BootstrapFixture fixture = new(checkpoint);
        IBeaconSyncPeer peer = Substitute.For<IBeaconSyncPeer>();
        peer.Id.Returns("authenticated-unsupported-checkpoint");
        BeaconChainSpec spec = Spec with { ElectraForkEpoch = 1 };

        Task Initialize() => ConsensusSync.BootstrapAsync(spec, checkpoint, fixture.OpenJournal(),
            (_, validate, token) => BootstrapFromPeersAsync(fixture.Clock, [peer], (_, _) => Task.FromResult(bootstrap), validate, token),
            fixture.Clock, CancellationToken.None);

        Assert.That(async () => await Initialize(),
            Throws.TypeOf<InvalidOperationException>().With.InnerException.TypeOf<LightClientLocalStateException>());
        peer.DidNotReceive().ReportFailure(Arg.Any<PeerFailureReason>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Live_processing_without_a_candidate_stops_on_the_same_recency_bound_as_replay([Values(0UL, 1UL, 8192UL, 8193UL, 8194UL)] ulong slot)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        LightClientStore store = Store(bootstrap);
        using BootstrapFixture fixture = new(SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), initialSlot: slot);
        using SemaphoreSlim gate = new(1, 1);
        bool stopped = false;
        ConsensusSync.Processor processor = new(store, fixture.OpenJournal(), Spec, fixture.Clock, gate,
            static () => throw new AssertionException("There is no candidate to publish."), () => stopped = true, NullLogger.Instance, CancellationToken.None);
        Task<bool> Check() => processor.ForceUpdateAsync(CancellationToken.None);

        if (slot == 0)
        {
            Assert.That(async () => await Check(), Throws.TypeOf<LightClientClockException>());
            fixture.Clock.Advance(TimeSpan.FromSeconds(Spec.SecondsPerSlot));
            Assert.That(await Check(), Is.False);
        }
        else if (slot <= 8193) Assert.That(await Check(), Is.False);
        else Assert.That(async () => await Check(), Throws.TypeOf<InvalidOperationException>().With.InnerException.TypeOf<LightClientLocalStateException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped, Is.EqualTo(slot > 8193));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
        }
    }

    [Test]
    public void Future_signature_periods_authenticate_clock_skew_before_classifying_it(
        [Values(8191UL, 8192UL)] ulong currentSlot, [Values(1UL, 2UL)] ulong ahead, [Values] bool valid)
    {
        LightClientStore store = Store(Bootstrap(8190, 1));
        store.Process(Update(8190, 8190, 8191, 1, nextKey: 2), 8191);
        LightClientUpdate update = Update(8190, currentSlot, currentSlot + ahead, 2);
        if (!valid) update.SyncAggregate!.SyncCommitteeSignature = new BlsSignature(new byte[96]);

        if (!valid)
            Assert.That(() => store.Process(update, currentSlot), Throws.TypeOf<InvalidDataException>());
        else if (ahead == 1)
        {
            LightClientFutureSlotException exception = Assert.Throws<LightClientFutureSlotException>(() => store.Process(update, currentSlot))!;
            Assert.That(exception.SignatureSlot, Is.EqualTo(currentSlot + 1));
        }
        else Assert.That(() => store.Process(update, currentSlot), Throws.TypeOf<LightClientFutureUpdateException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Period, Is.Zero);
            Assert.That(store.NextSyncCommitteeKnown, Is.True);
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(8190));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(8190));
            Assert.That(store.CurrentMaxParticipants, Is.EqualTo(342));
        }
    }

    [Test]
    public void Only_authenticated_current_attestations_can_wait_for_exactly_the_next_slot(
        [Values(9UL, 10UL)] ulong attestedSlot, [Values(11UL, 12UL)] ulong signatureSlot, [Values] bool valid)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(2, attestedSlot, signatureSlot, 1);
        if (!valid) update.SyncAggregate!.SyncCommitteeSignature = new BlsSignature(new byte[96]);

        if (!valid) Assert.That(() => store.Process(update, 10), Throws.TypeOf<InvalidDataException>());
        else if (attestedSlot == 10 && signatureSlot == 11)
        {
            LightClientFutureSlotException exception = Assert.Throws<LightClientFutureSlotException>(() => store.Process(update, 10))!;
            Assert.That(exception.SignatureSlot, Is.EqualTo(11));
        }
        else Assert.That(() => store.Process(update, 10), Throws.TypeOf<LightClientFutureUpdateException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
            Assert.That(store.CurrentMaxParticipants, Is.Zero);
            Assert.That(store.BestUpdate, Is.Null);
        }
    }

    [Test]
    public async Task An_authenticated_next_slot_update_waits_outside_the_gate_and_revalidates_before_persistence([Values] bool cancel)
    {
        RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + 3 * Spec.SecondsPerSlot + 6)));
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(2, 3, 4, 1);
        using SemaphoreSlim gate = new(1, 1);
        using CancellationTokenSource stop = new();
        int attempts = 0, persisted = 0;
        Task<bool> pending = ConsensusSync.ProcessWithTimeRetryAsync(Spec, clock, ProcessAsync, stop.Token);
        await clock.WaitForTimersAsync(1).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(await gate.WaitAsync(0), Is.True, "waiting for time must release the consensus gate");
        gate.Release();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.IsCompleted, Is.False);
            Assert.That(persisted, Is.Zero);
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
        }
        if (cancel)
        {
            await stop.CancelAsync();
            Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(5.999));
            Assert.That(pending.IsCompleted, Is.False);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(await pending.WaitAsync(TimeSpan.FromSeconds(2)), Is.True);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(cancel ? 1 : 2));
            Assert.That(persisted, Is.EqualTo(cancel ? 0 : 1));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(cancel ? 1 : 2));
            Assert.That(clock.ActiveTimers, Is.Zero);
        }

        async Task<bool> ProcessAsync()
        {
            await gate.WaitAsync(stop.Token);
            try
            {
                attempts++;
                store.Process(update, Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds()));
                persisted++;
                return true;
            }
            finally { gate.Release(); }
        }
    }

    [Test]
    public async Task A_near_future_peer_response_is_not_credited_or_penalized_before_revalidation()
    {
        RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + 3 * Spec.SecondsPerSlot + 6)));
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(2, 3, 4, 1);
        IBeaconSyncPeer peer = Substitute.For<IBeaconSyncPeer>();
        peer.Id.Returns("waiting-for-signature-slot");
        BeaconPeerTransport.PeerRequests requests = new(clock);
        Task<LightClientUpdate?> pending = requests.PollAsync(() => [peer], (_, _) => Task.FromResult(update),
            (value, token) => ConsensusSync.ProcessWithTimeRetryAsync(Spec, clock, () =>
            {
                store.Process(value, Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds()));
                return Task.FromResult(true);
            }, token), CancellationToken.None);
        await clock.WaitForTimersAsync(1).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(pending.IsCompleted, Is.False);
        peer.DidNotReceiveWithAnyArgs().ReportFailure(default, default!);
        clock.Advance(TimeSpan.FromSeconds(6));

        Assert.That(await pending.WaitAsync(TimeSpan.FromSeconds(2)), Is.SameAs(update));
        peer.DidNotReceiveWithAnyArgs().ReportFailure(default, default!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(3));
            Assert.That(clock.ActiveTimers, Is.Zero);
        }
    }

    [Test]
    public async Task A_clock_rollback_never_extends_the_wait_or_creates_a_retry_loop([Values] bool beforeWait)
    {
        RepairClock clock = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + 3 * Spec.SecondsPerSlot + 6)));
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(2, 3, 4, 1);
        int attempts = 0;
        Task<bool> pending = ConsensusSync.ProcessWithTimeRetryAsync(Spec, clock, ProcessAsync, CancellationToken.None);
        if (!beforeWait)
        {
            await clock.WaitForTimersAsync(1).WaitAsync(TimeSpan.FromSeconds(2));
            clock.ShiftUtc(TimeSpan.FromSeconds(-6));
            clock.Advance(TimeSpan.FromSeconds(6));
        }

        Assert.That(async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)), Throws.TypeOf<LightClientFutureSlotException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(attempts, Is.EqualTo(beforeWait ? 1 : 2));
            Assert.That(clock.ActiveTimers, Is.Zero);
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
        }

        Task<bool> ProcessAsync()
        {
            attempts++;
            ulong currentSlot = Spec.GetSlotAtTime((ulong)clock.GetUtcNow().ToUnixTimeSeconds());
            if (beforeWait) clock.BeforeUtcRead = () => clock.ShiftUtc(TimeSpan.FromSeconds(-13));
            store.Process(update, currentSlot);
            return Task.FromResult(true);
        }
    }

    public enum EmptyHeaderField { None, ProposerIndex, ParentRoot, StateRoot, BodyRoot, ExecutionHeader, ExecutionBlockHash, ExecutionBranch }

    [Test]
    public void Genesis_finality_authenticates_the_zero_root([Values] EmptyHeaderField changed, [Values] bool gloas)
    {
        bool malformed = changed != EmptyHeaderField.None;
        BeaconChainSpec spec = gloas ? Spec with { GloasForkEpoch = 1 } : Spec;
        LightClientBootstrap bootstrap = Bootstrap(0, 1);
        LightClientStore store = new(spec, SszRoots.HashTreeRoot(bootstrap.Header!.Beacon!), bootstrap, 0);
        ulong attestedSlot = gloas ? 33UL : 17UL;
        LightClientUpdate update = gloas ? GloasUpdate(0, attestedSlot, attestedSlot + 1, 1, spec, nextKey: 2)
            : Update(0, attestedSlot, attestedSlot + 1, 1, nextKey: 2);
        update.FinalizedHeader = new()
        {
            Beacon = new BeaconBlockHeader { ParentRoot = Hash256.Zero, StateRoot = Hash256.Zero, BodyRoot = Hash256.Zero },
            Execution = gloas ? null : new ExecutionPayloadHeader { ExtraData = [] },
            ExecutionBlockHash = gloas ? Hash256.Zero : null,
            ExecutionBranch = Enumerable.Repeat(Hash256.Zero, gloas ? 11 : 4).ToArray(),
            IsGloas = gloas,
        };
        switch (changed)
        {
            case EmptyHeaderField.ProposerIndex: update.FinalizedHeader.Beacon.ProposerIndex = 1; break;
            case EmptyHeaderField.ParentRoot: update.FinalizedHeader.Beacon.ParentRoot = Hash(0x42); break;
            case EmptyHeaderField.StateRoot: update.FinalizedHeader.Beacon.StateRoot = Hash(0x42); break;
            case EmptyHeaderField.BodyRoot: update.FinalizedHeader.Beacon.BodyRoot = Hash(0x42); break;
            case EmptyHeaderField.ExecutionHeader: update.FinalizedHeader.Execution = new ExecutionPayloadHeader { ExtraData = [], BlockNumber = 1 }; break;
            case EmptyHeaderField.ExecutionBlockHash: update.FinalizedHeader.ExecutionBlockHash = Hash(0x42); break;
            case EmptyHeaderField.ExecutionBranch: update.FinalizedHeader.ExecutionBranch![0] = Hash(0x42); break;
        }
        int finalityIndex = gloas ? 735 : 169, committeeIndex = gloas ? 2946 : 87;
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [finalityIndex] = Hash256.Zero, [committeeIndex] = SszRoots.HashTreeRoot(update.NextSyncCommittee!) });
        update.AttestedHeader!.Beacon!.StateRoot = tree[1];
        update.FinalityBranch = Branch(tree, finalityIndex);
        update.NextSyncCommitteeBranch = Branch(tree, committeeIndex);
        Sign(update, 1, 342, spec);

        if (malformed) Assert.That(() => store.Process(update, attestedSlot + 1), Throws.TypeOf<InvalidDataException>());
        else store.Process(update, attestedSlot + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.NextSyncCommitteeKnown, Is.EqualTo(!malformed));
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(malformed ? 0 : attestedSlot));
        }
    }

    [Test]
    public void A_proved_finalized_header_of_the_genesis_block_is_accepted()
    {
        LightClientStore store = Store(Bootstrap(0, 1));

        store.Process(Update(0, 17, 18, 1), 18);

        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(17));
    }

    [Test]
    public void Forced_progress_promotes_latest_below_the_participation_safety_threshold([Values(1, 170, 171)] int participants)
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(2, 3, 4, 1), 4);
        store.Process(Update(19, 20, 21, 1, participants), 21);

        Assert.That(store.ForceUpdate(8195), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(19));
            Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(2));
        }
    }

    [Test]
    public void Signed_finalized_header_after_attestation_is_rejected()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(4, 3, 5, 1);
        Assert.That(() => store.Process(update, 5), Throws.TypeOf<InvalidDataException>());
        Assert.That(store.FinalizedHeader.Beacon!.Slot, Is.EqualTo(1));
    }

    [Test]
    public void An_unproved_nonempty_finalized_header_is_rejected_even_at_slot_zero()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate update = Update(0, 2, 3, 1);
        update.FinalityBranch = Enumerable.Repeat(Hash256.Zero, 7).ToArray();
        Assert.That(() => store.Process(update, 3), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void An_authenticated_next_committee_cannot_be_replaced_by_another_valid_proof()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        store.Process(Update(1, 2, 3, 1, nextKey: 2), 3);
        LightClientUpdate conflict = Update(1, 3, 4, 1, nextKey: 3);
        Assert.That(() => store.Process(conflict, 4), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Public_keys_with_torsion_or_an_infinity_sum_are_rejected([Values] bool aggregateInfinity)
    {
        LightClientBootstrap bootstrap = Bootstrap(1, 1);
        if (aggregateInfinity)
        {
            byte[] negative = bootstrap.CurrentSyncCommittee!.Pubkeys![0].Bytes.ToArray();
            negative[0] ^= 0x20;
            bootstrap.CurrentSyncCommittee.Pubkeys[1] = new BlsPublicKey(negative);
        }
        else
        {
            bootstrap.CurrentSyncCommittee!.Pubkeys![0] = PublicKeyWithTorsion();
        }
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [86] = SszRoots.HashTreeRoot(bootstrap.CurrentSyncCommittee!) });
        bootstrap.Header!.Beacon!.StateRoot = tree[1];
        bootstrap.CurrentSyncCommitteeBranch = Branch(tree, 86);
        LightClientStore store = Store(bootstrap);
        LightClientUpdate update = Update(2, 3, 4, 1, participants: aggregateInfinity ? 2 : 1);
        if (aggregateInfinity)
        {
            byte[] infinity = new byte[96];
            infinity[0] = 0xc0;
            update.SyncAggregate!.SyncCommitteeSignature = new BlsSignature(infinity);
        }
        Assert.That(() => store.Process(update, 4), Throws.TypeOf<InvalidDataException>());
        Assert.That(store.OptimisticHeader.Beacon!.Slot, Is.EqualTo(1));
    }

    [Test]
    public void A_supermajority_ranks_above_an_update_with_committee_data()
    {
        LightClientStore store = Store(Bootstrap(1, 1));
        LightClientUpdate weak = Update(1, 2, 3, 1, participants: 341, nextKey: 2);
        weak.FinalizedHeader = null;
        weak.FinalityBranch = null;
        store.Process(weak, 4);
        LightClientUpdate strong = Update(1, 3, 4, 1);
        strong.FinalizedHeader = null;
        strong.FinalityBranch = null;
        store.Process(strong, 4);
        Assert.That(store.BestUpdate!.SignatureSlot, Is.EqualTo(4));
    }

    [Test]
    public void A_relevant_next_committee_ranks_before_the_older_slot_tie_break()
    {
        LightClientStore store = Store(Bootstrap(8188, 1));
        store.Process(Update(8188, 8188, 8189, 1, nextKey: 2), 8193);
        store.Process(Update(8188, 8191, 8192, 2, participants: 100, nextKey: 2), 8193);
        store.Process(Update(8188, 8192, 8193, 2, participants: 100, nextKey: 3), 8193);
        Assert.That(store.BestUpdate!.AttestedHeader!.Beacon!.Slot, Is.EqualTo(8192));
    }

    internal static LightClientBootstrap Bootstrap(ulong slot, byte key)
    {
        SyncCommittee committee = Committee(key);
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [86] = SszRoots.HashTreeRoot(committee) });
        LightClientHeader header = Header(slot);
        header.Beacon!.StateRoot = tree[1];
        return new() { Header = header, CurrentSyncCommittee = committee, CurrentSyncCommitteeBranch = Branch(tree, 86) };
    }

    internal static LightClientUpdate Update(ulong finalizedSlot, ulong attestedSlot, ulong signatureSlot, byte key, int participants = 342, byte? nextKey = null)
    {
        LightClientHeader finalized = Header(finalizedSlot);
        SyncCommittee next = nextKey.HasValue ? Committee(nextKey.Value) : new SyncCommittee { Pubkeys = new BlsPublicKey[512] };
        Dictionary<int, Hash256> leaves = new() { [169] = SszRoots.HashTreeRoot(finalized.Beacon!) };
        if (nextKey.HasValue) leaves[87] = SszRoots.HashTreeRoot(next);
        Hash256[] tree = Tree(leaves);
        LightClientHeader attested = Header(attestedSlot);
        attested.Beacon!.StateRoot = tree[1];
        LightClientUpdate update = new()
        {
            FinalizedHeader = finalized,
            AttestedHeader = attested,
            SignatureSlot = signatureSlot,
            FinalityBranch = Branch(tree, 169),
            NextSyncCommittee = next,
            NextSyncCommitteeBranch = nextKey.HasValue ? Branch(tree, 87) : Enumerable.Repeat(Hash256.Zero, 6).ToArray(),
        };
        Sign(update, key, participants, Spec);
        return update;
    }

    private static void Sign(LightClientUpdate update, byte key, int participants, BeaconChainSpec spec, ulong? domainSlot = null) =>
        update.SyncAggregate = SignHeader(update.AttestedHeader!.Beacon!, domainSlot ?? update.SignatureSlot - 1, key, participants, spec);

    private static SyncCommittee Committee(byte key) => new()
    {
        Pubkeys = Enumerable.Repeat(new BlsPublicKey(new Bls.P1(Key(key)).Compress()), 512).ToArray(),
    };

    private static BlsPublicKey PublicKeyWithTorsion()
    {
        byte[] x = new byte[48], y = new byte[48];
        y[^1] = 2;
        Bls.P1Affine torsion = new(new long[Bls.P1Affine.Sz]);
        torsion.Decode(x, y);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(torsion.OnCurve(), Is.True);
            Assert.That(torsion.InGroup(), Is.False);
        }
        Bls.P1 mixed = new(Key(1));
        mixed.Add(torsion);
        byte[] encoded = mixed.Compress();
        Bls.P1Affine decoded = new(new long[Bls.P1Affine.Sz]);
        Assert.That(decoded.TryDecode(encoded, out _), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.IsInf(), Is.False);
            Assert.That(decoded.InGroup(), Is.False);
        }
        return new BlsPublicKey(encoded);
    }

    private static LightClientHeader Header(ulong slot)
    {
        ExecutionPayloadHeader execution = new()
        {
            ParentHash = Hash256.Zero,
            FeeRecipient = Address.Zero,
            StateRoot = Hash(0x21),
            ReceiptsRoot = Hash256.Zero,
            LogsBloom = new Bloom(),
            PrevRandao = Hash256.Zero,
            ExtraData = [],
            BlockHash = Hash(0x22),
            TransactionsRoot = Hash256.Zero,
            WithdrawalsRoot = Hash256.Zero,
        };
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [25] = SszRoots.HashTreeRoot(execution) });
        return new LightClientHeader
        {
            Beacon = new BeaconBlockHeader { Slot = slot, ParentRoot = Hash256.Zero, StateRoot = Hash256.Zero, BodyRoot = tree[1] },
            Execution = execution,
            ExecutionBranch = Branch(tree, 25),
        };
    }

    private static LightClientBootstrap GloasBootstrap(ulong slot, byte key)
    {
        SyncCommittee committee = Committee(key);
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [2945] = SszRoots.HashTreeRoot(committee) });
        LightClientHeader header = GloasHeader(slot);
        header.Beacon!.StateRoot = tree[1];
        return new() { Header = header, CurrentSyncCommittee = committee, CurrentSyncCommitteeBranch = Branch(tree, 2945) };
    }

    private static LightClientUpdate GloasUpdate(ulong finalizedSlot, ulong attestedSlot, ulong signatureSlot,
        byte key, BeaconChainSpec spec, byte? nextKey = null)
    {
        LightClientHeader finalized = GloasHeader(finalizedSlot);
        SyncCommittee next = nextKey.HasValue ? Committee(nextKey.Value) : new SyncCommittee { Pubkeys = new BlsPublicKey[512] };
        Dictionary<int, Hash256> leaves = new() { [735] = SszRoots.HashTreeRoot(finalized.Beacon!) };
        if (nextKey.HasValue) leaves[2946] = SszRoots.HashTreeRoot(next);
        Hash256[] tree = Tree(leaves);
        LightClientHeader attested = GloasHeader(attestedSlot);
        attested.Beacon!.StateRoot = tree[1];
        LightClientUpdate update = new()
        {
            FinalizedHeader = finalized,
            AttestedHeader = attested,
            SignatureSlot = signatureSlot,
            FinalityBranch = Branch(tree, 735),
            NextSyncCommittee = next,
            NextSyncCommitteeBranch = nextKey.HasValue ? Branch(tree, 2946) : Enumerable.Repeat(Hash256.Zero, 11).ToArray(),
        };
        Sign(update, key, 342, spec);
        return update;
    }

    private static LightClientHeader GloasHeader(ulong slot)
    {
        Hash256 executionHash = Hash(0x22);
        int index = slot < 32 ? 812 : 2856;
        Hash256[] tree = Tree(new Dictionary<int, Hash256> { [index] = executionHash });
        Hash256[] branch = Branch(tree, index);
        if (branch.Length < 11) branch = [.. Enumerable.Repeat(Hash256.Zero, 11 - branch.Length), .. branch];
        return new()
        {
            Beacon = new BeaconBlockHeader { Slot = slot, ParentRoot = Hash256.Zero, StateRoot = Hash256.Zero, BodyRoot = tree[1] },
            ExecutionBlockHash = executionHash,
            ExecutionBranch = branch,
            IsGloas = true,
        };
    }

    private static Hash256 Hash(byte fill) => new(Enumerable.Repeat(fill, 32).ToArray());

    internal static Hash256[] Tree(Dictionary<int, Hash256> leaves)
    {
        int size = 1;
        while (size <= leaves.Keys.Max()) size <<= 1;
        Hash256[] tree = Enumerable.Repeat(Hash256.Zero, size).ToArray();
        foreach ((int index, Hash256 hash) in leaves) tree[index] = hash;
        byte[] pair = new byte[64];
        for (int i = size / 2 - 1; i > 0; i--)
        {
            if (leaves.ContainsKey(i)) continue;
            tree[i * 2].Bytes.CopyTo(pair);
            tree[i * 2 + 1].Bytes.CopyTo(pair.AsSpan(32));
            tree[i] = new Hash256(SHA256.HashData(pair));
        }
        return tree;
    }

    internal static Hash256[] Branch(Hash256[] tree, int index)
    {
        List<Hash256> branch = [];
        while (index > 1)
        {
            branch.Add(tree[index ^ 1]);
            index >>= 1;
        }
        return branch.ToArray();
    }
}
