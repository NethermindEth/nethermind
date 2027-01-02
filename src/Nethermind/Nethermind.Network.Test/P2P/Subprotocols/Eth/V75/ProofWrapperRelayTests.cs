// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.P2P.Subprotocols.Eth.V72;
using Nethermind.Network.P2P.Subprotocols.Eth.V75;
using Nethermind.Network.P2P.Subprotocols.Eth.V75.Messages;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Stats.Model;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V75;

/// <summary>EIP-8437 wrapper discovery, retrieval, validation, relay and mempool aggregation.</summary>
public class ProofWrapperRelayTests
{
    [Test]
    public async Task Fetch_ValidWrapper_AdmitsItsTransactions_AndRelaysIt()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer sender = context.Peer(wrapper);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(sender, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
            context.TxPool.Received(1).SubmitTx(Arg.Is<MempoolTransaction>(tx => FrameTxValidation.HasStrippedProof(tx.Transaction)), TxHandlingOptions.None);
            Assert.That(other.Announced, Has.Count.EqualTo(1));
            Assert.That(sender.Announced, Is.Empty, "the wrapper came from it");
            Assert.That(context.ProofCache.HasProvenAll(wrapper.Deps), Is.True, "the builder can cover its transactions");
        }
    }

    /// <summary>EIP-8437's relay policy: transactions already pending or newly admitted are eligible, and a wrapper is
    /// announced when one is and they are no fewer than the rejected ones, as the specification's examples give; a local
    /// budget refusal counts as neither.</summary>
    [TestCase(1, 0, 1, 0, true)]
    [TestCase(1, 0, 2, 0, false)]
    [TestCase(0, 0, 1, 0, false)]
    [TestCase(0, 3, 0, 0, true, TestName = "Relay_AllPending_FirstUsefulAggregateIsAnnounced")]
    [TestCase(0, 2, 2, 0, true)]
    [TestCase(1, 0, 1, 2, true, TestName = "Relay_LocalRefusalsCountAsNeither")]
    [TestCase(1, 0, 0, 0, false, 2, TestName = "Relay_KnownButNotPendingCountsAsRejected")]
    public async Task Relay_FollowsTheEligibleAndRejectedCounts(int admitted, int pending, int rejected, int deferred, bool announced,
        int knownNotPending = 0)
    {
        using Context context = new();
        List<Transaction> transactions = [];
        void Add(int count, AcceptTxResult result, bool isPending = false)
        {
            for (int i = 0; i < count; i++)
            {
                Transaction tx = Tx((ulong)transactions.Count, Keccak.Compute([(byte)transactions.Count]));
                context.TxPool.SubmitTx(Arg.Is<MempoolTransaction>(t => t.Hash == tx.Hash), Arg.Any<TxHandlingOptions>()).Returns(result);
                if (isPending) context.Holds(tx);
                transactions.Add(tx);
            }
        }

        Add(admitted, AcceptTxResult.Accepted);
        Add(pending, AcceptTxResult.AlreadyKnown, isPending: true);
        // The pool's hash cache answers AlreadyKnown for a hash it just rejected or saw included, too.
        Add(knownNotPending, AcceptTxResult.AlreadyKnown);
        Add(rejected, AcceptTxResult.FeeTooLow);
        Add(deferred, AcceptTxResult.FrameSimulationDeferred);
        ProofWrapper wrapper = context.Wrapper([.. transactions]);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        Assert.That(other.Announced.Select(static a => a.Hash), announced ? Contains.Item(wrapper.Hash.ValueHash256) : Is.Empty);
    }

    /// <summary>A wrapper on a proof verified before takes no verification budget, so one admitting nothing new is neither
    /// held nor relayed: otherwise one proof could carry unlimited wrappers, each a pending transaction plus junk.</summary>
    [Test]
    public async Task Relay_ReusedProofAdmittingNothing_IsNeitherHeldNorRelayed([Values] bool locallyRefused)
    {
        using Context context = new();
        Transaction pending = Tx(0, TestItem.KeccakA);
        Transaction junk = Tx(1, TestItem.KeccakB);
        context.Holds(pending);
        context.TxPool.SubmitTx(Arg.Is<MempoolTransaction>(t => t.Hash == pending.Hash), Arg.Any<TxHandlingOptions>()).Returns(AcceptTxResult.AlreadyKnown);
        context.TxPool.SubmitTx(Arg.Is<MempoolTransaction>(t => t.Hash == junk.Hash), Arg.Any<TxHandlingOptions>())
            .Returns(locallyRefused ? AcceptTxResult.FrameSimulationDeferred : AcceptTxResult.InsufficientFunds);
        ProofWrapper wrapper = context.Wrapper(pending, junk);
        context.ProofCache.VerifyAggregate(wrapper.Proof, wrapper.Deps);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);
        FakePeer again = context.Peer(wrapper);
        await context.Relay.OnAnnouncement(again, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
            Assert.That(other.Announced, Is.Empty);
            Assert.That(again.Requests, Is.EqualTo(locallyRefused ? 1 : 0), "refused on its merits, it is not fetched again");
        }
    }

    /// <summary>A blob-carrying copy an earlier wrapper sent to sampling, still awaiting its cells, counts as neither eligible
    /// nor rejected.</summary>
    [Test]
    public async Task Relay_BlobTransactionStillAwaitingCells_CountsAsNeither()
    {
        using Context context = new();
        ProofWrapper first = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0));
        Transaction rejected = Tx(1, TestItem.KeccakC);
        context.TxPool.SubmitTx(Arg.Is<MempoolTransaction>(t => t.Hash == rejected.Hash), Arg.Any<TxHandlingOptions>()).Returns(AcceptTxResult.FeeTooLow);
        ProofWrapper second = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0), rejected);
        await context.Relay.OnAnnouncement(context.Peer(first), [Announcement(first)]);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(second), [Announcement(second)]);

        Assert.That(other.Announced.Select(a => a.Hash), Does.Not.Contain(second.Hash.ValueHash256));
    }

    public enum Mismatch { Length, DepsHash, TxsHash, BlobsFlag }

    [TestCase(Mismatch.Length)]
    [TestCase(Mismatch.DepsHash)]
    [TestCase(Mismatch.TxsHash)]
    // EIP-8437: a false blob flag is a transport fault, even though the wrapper itself is valid.
    [TestCase(Mismatch.BlobsFlag)]
    public async Task Fetch_FalseHint_DisconnectsBeforeTheProofIsVerified(Mismatch mismatch)
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer sender = context.Peer(wrapper);
        WrapperAnnouncement announcement = Announcement(wrapper);
        announcement = mismatch switch
        {
            Mismatch.Length => announcement with { Length = announcement.Length + 1 },
            Mismatch.DepsHash => announcement with { DepsHash = TestItem.KeccakF.ValueHash256 },
            Mismatch.BlobsFlag => announcement with { Flags = ProofWrapperCodec.BlobsFlag },
            _ => announcement with { TxsHash = TestItem.KeccakF.ValueHash256 },
        };

        await context.Relay.OnAnnouncement(sender, [announcement]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sender.Disconnected, Is.True);
            Assert.That(context.Verifier.Verifications, Is.Zero);
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
        }
    }

    [Test]
    public async Task Fetch_InvalidProof_DiscardsWithoutPenalty_AndIsNotFetchedAgain()
    {
        using Context context = new();
        ProofWrapper wrapper = ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(Tx(0, TestItem.KeccakA))!], [Tx(0, TestItem.KeccakA)],
            Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(Tx(0, TestItem.KeccakA))), [1, 2, 3]);
        FakePeer sender = context.Peer(wrapper);

        await context.Relay.OnAnnouncement(sender, [Announcement(wrapper)]);
        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sender.Disconnected, Is.False);
            Assert.That(sender.Requests, Is.EqualTo(1));
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
            context.TxPool.DidNotReceiveWithAnyArgs().SubmitTx(default!, default);
        }
    }

    /// <summary>A peer serving an invalid wrapper under an honest hash cannot get that hash refused: it is the peer's fault,
    /// and the wrapper is fetched from another announcer.</summary>
    [Test]
    public async Task Fetch_InvalidWrapperUnderAnotherHash_BlamesThePeer_AndKeepsTheHashFetchable()
    {
        using Context context = new();
        ProofWrapper honest = context.Wrapper(Tx(0, TestItem.KeccakA));
        Transaction other = Tx(1, TestItem.KeccakB);
        ProofWrapper invalid = ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(other)!], [other],
            [new AggregatedDependency(TestItem.KeccakE.ValueHash256, [.. TestItem.KeccakF.Bytes, 0, 0, 0, 0])], [1]);
        FakePeer liar = context.Peer(honest);
        liar.Substitute = invalid.Encoded;
        FakePeer holder = context.Peer(honest);

        await context.Relay.OnAnnouncement(liar, [Announcement(honest)]);
        await context.Relay.OnAnnouncement(holder, [Announcement(honest)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(liar.Disconnected, Is.True);
            Assert.That(() => context.Relay.TryGetHeld(honest.Hash.ValueHash256, out _), Is.True.After(5000, 10));
        }
    }

    [Test]
    public async Task Fetch_NoTransactionPending_DoesNotHoldTheWrapper()
    {
        using Context context = new();
        context.TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.FeeTooLow);
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        Assert.That(context.Relay.HeldCount, Is.Zero);
    }

    /// <summary>EIP-8437 forbids penalizing a peer for proof failures but allows deprioritizing its fetches: after repeated
    /// failures its announcements are no longer fetched, and it stays connected.</summary>
    [Test]
    public async Task Fetch_RepeatedProofFailures_StopFetchingFromThePeer()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        for (int i = 0; i <= 8; i++)
        {
            Transaction tx = Tx((ulong)i, TestItem.KeccakA);
            ProofWrapper wrapper = ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(tx)!], [tx],
                Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx)), [1, 2, 3]);
            peer.Served = wrapper;
            await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Requests, Is.EqualTo(8));
            Assert.That(peer.Disconnected, Is.False);
        }
    }

    /// <summary>Failing over to another announcer does not bypass its limits: one that sent too many invalid proofs is dropped.</summary>
    [Test]
    public async Task Fetch_FailoverToAnAnnouncerOverItsLimit_SkipsIt()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer empty = context.Peer();
        FakePeer flooder = context.Peer();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        empty.Gate = release.Task;
        Task first = context.Relay.OnAnnouncement(empty, [Announcement(wrapper)]);
        // Joins as the alternate announcer while still within its limits.
        await context.Relay.OnAnnouncement(flooder, [Announcement(wrapper)]);
        for (int i = 0; i < 8; i++)
        {
            Transaction tx = Tx((ulong)(100 + i), TestItem.KeccakA);
            ProofWrapper invalid = ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(tx)!], [tx],
                Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx)), [1, 2, 3]);
            flooder.Served = invalid;
            await context.Relay.OnAnnouncement(flooder, [Announcement(invalid)]);
        }

        flooder.Served = wrapper;
        release.SetResult();
        await first;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flooder.Requests, Is.EqualTo(8), "the failover did not fetch from the flooder");
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
        }
    }

    /// <summary>A peer at its concurrency limit keeps the hashes it announced, which are fetched from it once a fetch ends.</summary>
    [Test]
    public async Task Fetch_ConcurrentFetchesFromOnePeer_AreCappedThenDeferred()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        peer.ServeAll = true;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Gate = release.Task;
        List<ProofWrapper> wrappers = [];
        for (int i = 0; i < 6; i++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)i, TestItem.KeccakA));
            wrappers.Add(wrapper);
            peer.Held.Add(wrapper);
            _ = context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        Assert.That(() => peer.Requests, Is.EqualTo(4).After(5000, 10));
        release.SetResult();

        Assert.That(() => wrappers.TrueForAll(w => context.Relay.TryGetHeld(w.Hash.ValueHash256, out _)), Is.True.After(5000, 10));
    }

    [Test]
    public async Task Fetch_BusyAnnouncer_FailsOverAtOnceToAnotherAnnouncer()
    {
        using Context context = new();
        FakePeer busy = context.Peer();
        busy.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        for (int i = 0; i < 4; i++) _ = context.Relay.OnAnnouncement(busy, [Announcement(context.Wrapper(Tx((ulong)(10 + i), TestItem.KeccakA)))]);
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer other = context.Peer(wrapper);

        _ = context.Relay.OnAnnouncement(busy, [Announcement(wrapper)]);
        await context.Relay.OnAnnouncement(other, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(busy.Requests, Is.EqualTo(4));
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
        }
    }

    /// <summary>A removed peer's fetches go to their next announcer, and those it alone announced are forgotten, so a later
    /// announcement fetches them.</summary>
    [Test]
    public async Task RemovePeer_ReassignsItsFetches_AndForgetsThoseWithoutAnnouncers()
    {
        using Context context = new();
        FakePeer leaving = context.Peer();
        leaving.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        ProofWrapper shared = context.Wrapper(Tx(0, TestItem.KeccakA));
        ProofWrapper sole = context.Wrapper(Tx(1, TestItem.KeccakA));
        FakePeer other = context.Peer(shared);
        _ = context.Relay.OnAnnouncement(leaving, [Announcement(shared)]);
        _ = context.Relay.OnAnnouncement(other, [Announcement(shared)]);
        for (int i = 0; i < 4; i++) _ = context.Relay.OnAnnouncement(leaving, [Announcement(context.Wrapper(Tx((ulong)(10 + i), TestItem.KeccakA)))]);
        _ = context.Relay.OnAnnouncement(leaving, [Announcement(sole)]);

        context.Relay.RemovePeer(leaving);

        Assert.That(() => context.Relay.TryGetHeld(shared.Hash.ValueHash256, out _), Is.True.After(5000, 10));
        Assert.That(context.Relay.FetchCount, Is.Zero);
        await context.Relay.OnAnnouncement(context.Peer(sole), [Announcement(sole)]);
        Assert.That(context.Relay.TryGetHeld(sole.Hash.ValueHash256, out _), Is.True);
    }

    [Test]
    public async Task Fetch_RepeatedTimeouts_StopFetchingFromThePeer()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        peer.TimesOut = true;
        for (int i = 0; i <= 8; i++) await context.Relay.OnAnnouncement(peer, [Announcement(context.Wrapper(Tx((ulong)i, TestItem.KeccakA)))]);

        Assert.That(peer.Requests, Is.EqualTo(8));
    }

    /// <summary>One unproven peer opens at most its part of the shared pool, so the pool leaves room for the others.</summary>
    [Test]
    public void Announcements_BeyondAPeersShare_AreNotRecorded_AndOthersStillAre()
    {
        using Context context = new();
        FakePeer flooder = context.Peer();
        flooder.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        FakePeer other = context.Peer();
        other.Gate = flooder.Gate;

        _ = context.Relay.OnAnnouncement(flooder, Announcements(0, 600));
        int flooded = context.Relay.FetchCount;
        _ = context.Relay.OnAnnouncement(other, Announcements(1000, 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flooded, Is.EqualTo(128));
            Assert.That(context.Relay.FetchCount, Is.EqualTo(138));
        }
    }

    /// <summary>Peers that announce without delivering cannot hold every wanted wrapper: a proven peer within its equal share
    /// of them displaces a waiting fetch of a proven peer over its share.</summary>
    [Test]
    public async Task Announcements_SilentPeersHoldingEveryFetch_LeaveRoomForAnotherPeer()
    {
        using Context context = new();
        Task silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        FakePeer[] silent = await ProvenPeers(context, 7, silence);
        FakePeer other = (await ProvenPeers(context, 1, silence, firstNonce: 200))[0];
        for (int i = 0; i < silent.Length; i++) _ = context.Relay.OnAnnouncement(silent[i], Announcements(i * 512, 512));

        int filled = context.Relay.FetchCount;
        _ = context.Relay.OnAnnouncement(other, Announcements(10_000, 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filled, Is.EqualTo(3584), "precondition: the silent peers hold every fetch outside the pool");
            Assert.That(context.Relay.FetchCount, Is.EqualTo(3584));
            Assert.That(() => other.Requests, Is.EqualTo(2).After(5000, 10), "the request that proved it and one displacing a fetch");
        }
    }

    /// <summary>Unproven peers, however many, draw from one shared pool of fetches: an attacker with free identities is
    /// bounded by it and cannot shrink a proven peer's share.</summary>
    [Test]
    public async Task Announcements_UnprovenPeers_ShareOnePool_AndCannotShrinkProvenShares()
    {
        using Context context = new();
        Task silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        FakePeer proven = (await ProvenPeers(context, 1, silence))[0];
        for (int i = 0; i < 32; i++)
        {
            FakePeer sybil = context.Peer();
            sybil.Gate = silence;
            _ = context.Relay.OnAnnouncement(sybil, Announcements(i * 512, 512));
        }

        int pooled = context.Relay.FetchCount;
        _ = context.Relay.OnAnnouncement(proven, Announcements(100_000, 600));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pooled, Is.EqualTo(512), "the sybils' fetches are bounded by the pool");
            Assert.That(context.Relay.FetchCount - pooled, Is.EqualTo(512), "the proven peer opens its full per-peer limit");
        }
    }

    /// <summary>Sybils filling the shared pool cannot lock out an honest unproven peer: one within its equal share of the pool
    /// displaces a waiting pooled fetch of one over its share.</summary>
    [Test]
    public void Announcements_SybilsFillingThePool_LeaveRoomForAnUnprovenPeer()
    {
        using Context context = new();
        Task silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        for (int i = 0; i < 8; i++)
        {
            FakePeer sybil = context.Peer();
            sybil.Gate = silence;
            _ = context.Relay.OnAnnouncement(sybil, Announcements(i * 512, 512));
        }

        int filled = context.Relay.FetchCount;
        FakePeer honest = context.Peer();
        honest.Gate = silence;
        _ = context.Relay.OnAnnouncement(honest, Announcements(10_000, 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filled, Is.EqualTo(512), "precondition: the sybils fill the pool");
            Assert.That(context.Relay.FetchCount, Is.EqualTo(512));
            Assert.That(() => honest.Requests, Is.EqualTo(1).After(5000, 10));
        }
    }

    /// <summary>A node that served several valid proofs stays proven through a window in which it served none, while a single
    /// success lapses with its window.</summary>
    [Test]
    public async Task Budget_ProvenRecord_OutlastsAnIdleWindow()
    {
        using Context context = new();
        TimeSpan window = TimeSpan.FromMilliseconds(300);
        context.Relay.VerificationWindow = window;
        Task silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        FakePeer peer = context.Peer();
        peer.ServeAll = true;
        for (ulong nonce = 300; nonce < 302; nonce++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx(nonce, Keccak.Compute(BitConverter.GetBytes(nonce))));
            peer.Held.Add(wrapper);
            await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        peer.Gate = silence;
        await Task.Delay(window + TimeSpan.FromMilliseconds(50));
        _ = context.Relay.OnAnnouncement(peer, Announcements(0, 200));

        Assert.That(context.Relay.FetchCount, Is.EqualTo(200), "opened outside the pool, beyond an unproven node's part of it");
    }

    /// <summary>A node's fetches count against the part they were opened from: those a node opened while proven do not shut it
    /// out of the pool once its record lapses.</summary>
    [Test]
    public async Task Announcements_LapsedNode_StillOpensFromThePool()
    {
        using Context context = new();
        TimeSpan window = TimeSpan.FromMilliseconds(300);
        context.Relay.VerificationWindow = window;
        Task silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        FakePeer peer = (await ProvenPeers(context, 1, silence))[0];
        _ = context.Relay.OnAnnouncement(peer, Announcements(0, 200));
        int opened = context.Relay.FetchCount;

        await Task.Delay(window + TimeSpan.FromMilliseconds(50));
        _ = context.Relay.OnAnnouncement(peer, Announcements(1000, 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opened, Is.EqualTo(200), "precondition: opened while proven");
            Assert.That(context.Relay.FetchCount, Is.EqualTo(210));
        }
    }

    public enum CoAnnouncer { Fresh, Proven, Lapsed }

    /// <summary>A waiting fetch a proven peer within its share also announced is not displaced, though its opener is over its
    /// share; a fresh co-announcer, which costs nothing to connect, or one proven only in a past window, does not protect it.</summary>
    [Test]
    public async Task Announcements_SilentPeersHoldingEveryFetch_KeepOneAProvenPeerAnnounced([Values] CoAnnouncer coAnnouncer)
    {
        using Context context = new();
        // A lapsed record is one from a window that has since passed, while the silent and displacing peers prove theirs in
        // the next one, within which the rest of the test runs.
        TimeSpan window = TimeSpan.FromSeconds(2);
        if (coAnnouncer == CoAnnouncer.Lapsed) context.Relay.VerificationWindow = window;
        Task silence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        ProofWrapper shared = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer honest = context.Peer();
        honest.ServeAll = true;
        honest.Held.Add(shared);
        if (coAnnouncer != CoAnnouncer.Fresh)
        {
            ProofWrapper served = context.Wrapper(Tx(20, TestItem.KeccakA));
            honest.Held.Add(served);
            await context.Relay.OnAnnouncement(honest, [Announcement(served)]);
        }

        if (coAnnouncer == CoAnnouncer.Lapsed) await Task.Delay(window + TimeSpan.FromMilliseconds(100));
        FakePeer[] silent = await ProvenPeers(context, 7, silence);
        FakePeer other = (await ProvenPeers(context, 1, silence, firstNonce: 200))[0];

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        honest.Gate = release.Task;
        List<ProofWrapper> busy = [];
        for (int i = 0; i < 4; i++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)(10 + i), TestItem.KeccakA));
            busy.Add(wrapper);
            honest.Held.Add(wrapper);
            _ = context.Relay.OnAnnouncement(honest, [Announcement(wrapper)]);
        }

        for (int i = 0; i < silent.Length; i++)
        {
            // The first silent peer's first waiting fetch, after the four requests of 32 it is sent, is the shared wrapper.
            _ = context.Relay.OnAnnouncement(silent[i], i == 0
                ? [.. Announcements(0, 128), Announcement(shared), .. Announcements(129, 383)]
                : Announcements(i * 512, 512));
        }

        _ = context.Relay.OnAnnouncement(honest, [Announcement(shared)]);
        _ = context.Relay.OnAnnouncement(other, Announcements(10_000, 1));
        release.SetResult();

        Assert.That(() => other.Requests, Is.EqualTo(2).After(5000, 10), "precondition: another fetch was displaced");
        Assert.That(() => busy.TrueForAll(w => context.Relay.TryGetHeld(w.Hash.ValueHash256, out _)), Is.True.After(5000, 10));
        Assert.That(() => context.Relay.TryGetHeld(shared.Hash.ValueHash256, out _), Is.EqualTo(coAnnouncer == CoAnnouncer.Proven).After(5000, 10));
    }

    /// <summary>With its announcers full, a wanted wrapper takes a new announcer in place of one that failed.</summary>
    [Test]
    public async Task Announcers_WhenFull_ReplaceAFailedOne()
    {
        using Context context = new();
        FakePeer first = context.Peer();
        first.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        _ = context.Relay.OnAnnouncement(first, [Announcement(wrapper)]);
        FakePeer failing = context.Peer();
        failing.TimesOut = true;
        await context.Relay.OnAnnouncement(failing, [Announcement(context.Wrapper(Tx(1, TestItem.KeccakA)))]);
        await context.Relay.OnAnnouncement(failing, [Announcement(wrapper)]);
        for (int i = 0; i < 14; i++) await context.Relay.OnAnnouncement(context.Peer(), [Announcement(wrapper)]);
        FakePeer holder = context.Peer(wrapper);

        await context.Relay.OnAnnouncement(holder, [Announcement(wrapper)]);
        context.Relay.RemovePeer(first);

        Assert.That(() => context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True.After(5000, 10));
    }

    /// <summary>A wrapper whose announcement the bounded record forgot cannot be checked against it, which is no fault of
    /// the peer: it is left to another announcer, without disconnection.</summary>
    [Test]
    public async Task Fetch_ForgottenAnnouncement_DoesNotBlameThePeer()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer peer = context.Peer(wrapper);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Gate = release.Task;
        Task fetch = context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        _ = context.Relay.OnAnnouncement(peer, Announcements(0, 4096));

        release.SetResult();
        await fetch;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Disconnected, Is.False);
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
        }
    }

    [Test]
    public async Task Manifest_ForgottenAnnouncement_DoesNotBlameThePeer()
    {
        using Context context = new();
        context.Relay.AddLocal(context.Wrapper(Tx(0, TestItem.KeccakA)));
        FakePeer peer = context.Peer();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Gate = release.Task;
        WrapperAnnouncement large = new(300_000, TestItem.KeccakF.ValueHash256, default, default);
        peer.Manifests.Add(new ServedManifest(large.Hash, [TestItem.KeccakA.ValueHash256]));
        Task fetch = context.Relay.OnAnnouncement(peer, [large]);
        _ = context.Relay.OnAnnouncement(peer, Announcements(0, 4096));

        release.SetResult();
        await fetch;

        Assert.That(peer.Disconnected, Is.False);
    }

    /// <summary>A node's failures outlive its connection, so reconnecting does not restore its fetches.</summary>
    [Test]
    public async Task Budget_SurvivesReconnection()
    {
        using Context context = new();
        PublicKey node = TestItem.PublicKeyB;
        FakePeer first = context.Peer(nodeId: node);
        first.TimesOut = true;
        for (int i = 0; i < 8; i++) await context.Relay.OnAnnouncement(first, [Announcement(context.Wrapper(Tx((ulong)i, TestItem.KeccakA)))]);
        context.Relay.RemovePeer(first);
        ProofWrapper wrapper = context.Wrapper(Tx(20, TestItem.KeccakA));
        FakePeer again = context.Peer(wrapper, node);

        await context.Relay.OnAnnouncement(again, [Announcement(wrapper)]);

        Assert.That(again.Requests, Is.Zero);
    }

    [Test]
    public void Requests_AreCappedAcrossAllPeers()
    {
        using Context context = new();
        Task gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        List<FakePeer> peers = [];
        for (int p = 0; p < 17; p++)
        {
            FakePeer peer = context.Peer();
            peer.Gate = gate;
            peers.Add(peer);
            for (int i = 0; i < 4; i++) _ = context.Relay.OnAnnouncement(peer, [Announcement(context.Wrapper(Tx((ulong)(p * 10 + i), TestItem.KeccakA)))]);
        }

        // Fresh nodes share only the unreserved three quarters of the cap.
        Assert.That(peers.Sum(peer => peer.Requests), Is.EqualTo(48));
    }

    /// <summary>Many fresh nodes cannot exceed the global cap nor take its reserved part from a node that served a valid proof.</summary>
    [Test]
    public async Task Requests_FreshNodes_CannotStarveAProvenNode()
    {
        using Context context = new();
        ProofWrapper first = context.Wrapper(Tx(600, TestItem.KeccakB));
        FakePeer proven = context.Peer(first);
        await context.Relay.OnAnnouncement(proven, [Announcement(first)]);
        Task gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        List<FakePeer> fresh = [];
        for (int p = 0; p < 30; p++)
        {
            FakePeer flooder = context.Peer();
            flooder.Gate = gate;
            fresh.Add(flooder);
            for (int i = 0; i < 4; i++) _ = context.Relay.OnAnnouncement(flooder, [Announcement(context.Wrapper(Tx((ulong)(p * 10 + i), TestItem.KeccakA)))]);
        }

        proven.Gate = gate;
        _ = context.Relay.OnAnnouncement(proven, [Announcement(context.Wrapper(Tx(500, TestItem.KeccakA)))]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(first.Hash.ValueHash256, out _), Is.True);
            Assert.That(fresh.Sum(peer => peer.Requests), Is.EqualTo(48));
            Assert.That(proven.Requests, Is.EqualTo(2), "its first fetch and one from the reserved part");
        }
    }

    /// <summary>Proofs not verified before take from the sender's verification budget; a proof verified before is free.</summary>
    [Test]
    public async Task Verification_IsRateLimitedPerNode_ExceptForKnownProofs()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        ProofWrapper known = context.Wrapper(Tx(100, TestItem.KeccakB));
        context.ProofCache.VerifyAggregate(known.Proof, known.Deps);
        int before = context.Verifier.Verifications;
        peer.Served = known;
        await context.Relay.OnAnnouncement(peer, [Announcement(known)]);
        for (int i = 0; i < 31; i++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)i, Keccak.Compute([(byte)i])));
            peer.Served = wrapper;
            await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Verifier.Verifications - before, Is.EqualTo(30));
            Assert.That(context.Relay.HeldCount, Is.EqualTo(31), "thirty within the budget and the known one");
            Assert.That(peer.Disconnected, Is.False);
        }
    }

    /// <summary>A node whose verification budget is spent is not fetched from, rather than fetched and dropped.</summary>
    [Test]
    public async Task Verification_SpentBudget_StopsFetching()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        for (int i = 0; i < 31; i++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)i, Keccak.Compute([(byte)i])));
            peer.Served = wrapper;
            await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        Assert.That(peer.Requests, Is.EqualTo(30));
    }

    /// <summary>A node out of verification budget is still fetched from for a wrapper whose dependencies have a proof here.</summary>
    [Test]
    public async Task Verification_SpentBudget_StillFetchesAProvenStatement()
    {
        using Context context = new();
        FakePeer peer = await SpentBudgetPeer(context);
        ProofWrapper proven = context.Wrapper(Tx(100, TestItem.KeccakB));
        context.ProofCache.Remember(proven.Deps, proven.StatementHash, proven.Proof);
        context.ProofCache.VerifyAggregate(proven.Proof, proven.Deps);
        peer.Served = proven;

        await context.Relay.OnAnnouncement(peer, [Announcement(proven)]);

        Assert.That(context.Relay.TryGetHeld(proven.Hash.ValueHash256, out _), Is.True);
    }

    /// <summary>A fetch that waited on a spent verification window is scheduled again once the window rolls.</summary>
    [Test]
    public async Task Verification_FetchWaitingOnTheWindow_IsScheduledWhenItRolls()
    {
        using Context context = new();
        FakePeer peer = await SpentBudgetPeer(context);
        Transaction tx = Tx(100, TestItem.KeccakB);
        ProofWrapper wrapper = context.Wrapper(tx);
        peer.Served = wrapper;
        await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        Assert.That(peer.Requests, Is.EqualTo(30), "the spent window holds the fetch back");

        context.Relay.VerificationWindow = TimeSpan.FromMilliseconds(1);
        await Task.Delay(10);
        context.Relay.Tick();

        Assert.That(() => context.TxPool.ReceivedCalls().Any(c => c.GetArguments()[0] is MempoolTransaction submitted && submitted.Hash == tx.Hash),
            Is.True.After(5000, 10));
    }

    /// <summary>An announcement that opens no fetch and adds no announcer schedules nothing, so repeating one costs no scan of
    /// the waiting fetches.</summary>
    [Test]
    public async Task Announcement_ChangingNoFetch_SchedulesNothing()
    {
        using Context context = new();
        FakePeer peer = await SpentBudgetPeer(context);
        ProofWrapper wrapper = context.Wrapper(Tx(100, TestItem.KeccakB));
        peer.Served = wrapper;
        await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        context.Relay.VerificationWindow = TimeSpan.FromMilliseconds(1);
        await Task.Delay(10);

        await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);

        Assert.That(peer.Requests, Is.EqualTo(30), "the waiting fetch is left to the next round");
    }

    /// <summary>With its announcers full, a wanted wrapper takes a new announcer in place of one out of verification budget.</summary>
    [Test]
    public async Task Announcers_WhenFull_ReplaceOneOutOfVerificationBudget()
    {
        using Context context = new();
        FakePeer spent = await SpentBudgetPeer(context);
        ProofWrapper wrapper = context.Wrapper(Tx(100, TestItem.KeccakB));
        FakePeer first = context.Peer();
        first.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        _ = context.Relay.OnAnnouncement(first, [Announcement(wrapper)]);
        await context.Relay.OnAnnouncement(spent, [Announcement(wrapper)]);
        for (int i = 0; i < 14; i++) await context.Relay.OnAnnouncement(context.Peer(), [Announcement(wrapper)]);
        FakePeer holder = context.Peer(wrapper);

        await context.Relay.OnAnnouncement(holder, [Announcement(wrapper)]);
        context.Relay.RemovePeer(first);

        Assert.That(() => context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True.After(5000, 10));
    }

    /// <summary>EIP-8437 counts a transaction awaiting cells as neither eligible nor rejected: its wrapper is held but not
    /// announced, and is reconsidered once sampling admits the transaction, against the ones it rejected.</summary>
    [TestCase(1, true)]
    [TestCase(2, false)]
    public async Task Relay_BlobTransactionAwaitingCells_IsAnnouncedOnceAdmitted(int rejected, bool announced)
    {
        using Context context = new();
        context.TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.FeeTooLow);
        Transaction[] refused = new Transaction[rejected];
        for (int i = 0; i < rejected; i++) refused[i] = Tx((ulong)(i + 1), Keccak.Compute([(byte)i]));
        MempoolTransaction blob = FrameTxTestFrames.LeanSphincsBlobTx(0);
        ProofWrapper wrapper = context.Wrapper([blob, .. refused]);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);
        context.Relay.Prune();
        bool announcedWhileAwaiting = other.Announced.Count != 0;
        context.TxPool.NewPending += Raise.Event<EventHandler<TxEventArgs>>(context.TxPool, new TxEventArgs(blob.Transaction));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
            Assert.That(announcedWhileAwaiting, Is.False);
            Assert.That(other.Announced.Select(static a => a.Hash), announced ? Contains.Item(wrapper.Hash.ValueHash256) : Is.Empty);
        }
    }

    /// <summary>A blob-carrying copy this node cannot sample counts as rejected, so it can stop the wrapper being relayed.</summary>
    [Test]
    public async Task Relay_BlobCopyThatCannotBeSampled_CountsAsRejected()
    {
        using Context context = new(samplesBlobs: false);
        Transaction refused = Tx(2, TestItem.KeccakD);
        context.TxPool.SubmitTx(Arg.Is<MempoolTransaction>(t => t.Hash == refused.Hash), Arg.Any<TxHandlingOptions>()).Returns(AcceptTxResult.FeeTooLow);
        ProofWrapper wrapper = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0), Tx(1, TestItem.KeccakC), refused);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
            Assert.That(other.Announced, Is.Empty);
        }
    }

    /// <summary>A blob-carrying transaction the pool already holds counts as known, so a wrapper of pending transactions is
    /// announced rather than counted against.</summary>
    [Test]
    public async Task Relay_BlobTransactionAlreadyPending_IsKnown()
    {
        using Context context = new();
        context.TxPool.ValidateTxForBlobSampling(default!).ReturnsForAnyArgs(AcceptTxResult.AlreadyKnown);
        context.TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.AlreadyKnown);
        context.TxPool.TryGetPendingTransaction(default, out _).ReturnsForAnyArgs(true);
        // Counted as rejected, the two blob copies would outnumber the one pending plain transaction and stop the relay.
        ProofWrapper wrapper = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0), FrameTxTestFrames.LeanSphincsBlobTx(1), Tx(2, TestItem.KeccakC));
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        Assert.That(other.Announced.Select(static a => a.Hash), Contains.Item(wrapper.Hash.ValueHash256));
    }

    /// <summary>A blob-carrying transaction an earlier wrapper already sent to sampling counts as known, so a second wrapper
    /// whose transactions are all pending is announced as a useful aggregate.</summary>
    [Test]
    public async Task Relay_BlobTransactionAlreadySampled_IsKnown()
    {
        using Context context = new();
        context.TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.AlreadyKnown);
        context.TxPool.TryGetPendingTransaction(default, out _).ReturnsForAnyArgs(true);
        ProofWrapper first = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0));
        ProofWrapper second = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0), Tx(1, TestItem.KeccakC));
        await context.Relay.OnAnnouncement(context.Peer(first), [Announcement(first)]);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(second), [Announcement(second)]);

        Assert.That(other.Announced.Select(a => a.Hash), Contains.Item(second.Hash.ValueHash256));
    }

    /// <summary>A node out of budget fetched from for a proven statement that serves another proof is charged a failure.</summary>
    [Test]
    public async Task Verification_ProvenStatementWithAnotherProof_CountsAgainstThePeer()
    {
        using Context context = new();
        FakePeer peer = await SpentBudgetPeer(context);
        for (int i = 0; i < 9; i++)
        {
            Transaction tx = Tx((ulong)(200 + i), Keccak.Compute([(byte)(100 + i)]));
            List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx));
            ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(deps);
            context.ProofCache.Remember(deps, depsHash, context.Verifier.Prove(depsHash));
            ProofWrapper other = ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(tx)!], [tx], deps, [7, 7, 7]);
            peer.Served = other;
            await context.Relay.OnAnnouncement(peer, [Announcement(other)]);
        }

        Assert.That(peer.Requests, Is.EqualTo(30 + 8), "dropped after its eighth failure");
    }

    /// <summary>A wrapper refused only because the global verification budget is spent waits for the window to roll.</summary>
    [Test]
    public async Task Verification_GlobalBudgetSpent_DefersTheFetch()
    {
        using Context context = new();
        for (int p = 0; p < 8; p++)
        {
            FakePeer flooder = context.Peer();
            for (int i = 0; i < 30; i++)
            {
                ProofWrapper wrapper = context.Wrapper(Tx((ulong)(p * 100 + i), Keccak.Compute([(byte)p, (byte)i])));
                flooder.Served = wrapper;
                await context.Relay.OnAnnouncement(flooder, [Announcement(wrapper)]);
            }
        }

        Transaction tx = Tx(5000, TestItem.KeccakB);
        ProofWrapper waiting = context.Wrapper(tx);
        FakePeer late = context.Peer(waiting);
        await context.Relay.OnAnnouncement(late, [Announcement(waiting)]);
        Assert.That(context.Relay.FetchCount, Is.EqualTo(1), "the fetch is kept");

        context.Relay.VerificationWindow = TimeSpan.FromMilliseconds(1);
        await Task.Delay(10);
        context.Relay.Tick();

        Assert.That(() => context.TxPool.ReceivedCalls().Any(c => c.GetArguments()[0] is MempoolTransaction submitted && submitted.Hash == tx.Hash),
            Is.True.After(5000, 10));
    }

    /// <summary>A fetch the spent global verification budget deferred is not downloaded again while a new window is spent too,
    /// and is fetched once the window has room.</summary>
    [Test]
    public async Task Verification_GlobalBudgetSpentAgain_KeepsTheDeferredFetchWaiting()
    {
        using Context context = new();
        context.Relay.VerificationWindow = TimeSpan.FromSeconds(2);
        System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        // The global window opens here, well before the fetch is deferred, so it rolls while the deferral still runs.
        ProofWrapper opener = context.Wrapper(Tx(9000, TestItem.KeccakC));
        await context.Relay.OnAnnouncement(context.Peer(opener), [Announcement(opener)]);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        await SpendGlobalBudget(context, 0);
        Transaction tx = Tx(5000, TestItem.KeccakB);
        ProofWrapper waiting = context.Wrapper(tx);
        FakePeer late = context.Peer(waiting);
        await context.Relay.OnAnnouncement(late, [Announcement(waiting)]);
        Assert.That(late.Requests, Is.EqualTo(1), "precondition: fetched once and deferred");

        await Task.Delay(Until(TimeSpan.FromSeconds(2.1), clock));
        await SpendGlobalBudget(context, 1);
        await Task.Delay(Until(TimeSpan.FromSeconds(3.5), clock));
        // A runner too slow to stay within the second global window cannot exercise the case.
        Assume.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
        context.Relay.Tick();
        Assert.That(late.Requests, Is.EqualTo(1), "not downloaded again while the new window is spent");

        context.Relay.VerificationWindow = TimeSpan.FromMilliseconds(1);
        await Task.Delay(10);
        context.Relay.Tick();
        Assert.That(() => context.TxPool.ReceivedCalls().Any(c => c.GetArguments() is [MempoolTransaction submitted, ..] && submitted.Hash == tx.Hash),
            Is.True.After(5000, 10));
    }

    private static TimeSpan Until(TimeSpan target, System.Diagnostics.Stopwatch clock) =>
        target > clock.Elapsed ? target - clock.Elapsed : TimeSpan.Zero;

    /// <summary>Has fresh nodes spend the unreserved part of the global verification window.</summary>
    private static async Task SpendGlobalBudget(Context context, int round)
    {
        for (int p = 0; p < 8; p++)
        {
            FakePeer flooder = context.Peer();
            for (int i = 0; i < 30; i++)
            {
                ProofWrapper wrapper = context.Wrapper(Tx((ulong)(round * 10_000 + p * 100 + i), Keccak.Compute([(byte)round, (byte)p, (byte)i])));
                flooder.Served = wrapper;
                await context.Relay.OnAnnouncement(flooder, [Announcement(wrapper)]);
            }
        }
    }

    /// <summary>A blob-carrying copy the sparse blobpool declines is neither pending nor rejected: the wrapper is not held, but
    /// left to the next announcer rather than discarded.</summary>
    [Test]
    public async Task Fetch_BlobCopyTheRegistryDeclines_LeavesTheWrapperToTheNextAnnouncer()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        using Context context = new(registry: registry);
        ProofWrapper wrapper = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0));
        FakePeer first = context.Peer(wrapper);
        FakePeer second = context.Peer(wrapper);

        await context.Relay.OnAnnouncement(first, [Announcement(wrapper)]);
        await context.Relay.OnAnnouncement(second, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.HeldCount, Is.Zero);
            Assert.That(second.Requests, Is.EqualTo(1), "not discarded, so fetched again");
            Assert.That(first.Disconnected || second.Disconnected, Is.False);
        }
    }

    /// <summary>An honest burst that outruns the verification budget is handed on, never charged as failures.</summary>
    [Test]
    public async Task Verification_BurstBeyondTheBudget_IsNotChargedAsFailures()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        peer.ServeAll = true;
        List<WrapperAnnouncement> burst = [];
        for (int i = 0; i < 38; i++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)i, Keccak.Compute([(byte)i])));
            peer.Held.Add(wrapper);
            burst.Add(Announcement(wrapper));
        }

        await context.Relay.OnAnnouncement(peer, burst);
        context.Relay.VerificationWindow = TimeSpan.FromMilliseconds(1);
        await Task.Delay(10);
        ProofWrapper next = context.Wrapper(Tx(100, TestItem.KeccakB));
        peer.Held.Add(next);
        await context.Relay.OnAnnouncement(peer, [Announcement(next)]);

        Assert.That(context.Relay.TryGetHeld(next.Hash.ValueHash256, out _), Is.True, "the peer was not dropped");
    }

    private static async Task<FakePeer> SpentBudgetPeer(Context context, int verifications = 30)
    {
        FakePeer peer = context.Peer();
        for (int i = 0; i < verifications; i++)
        {
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)i, Keccak.Compute([(byte)i])));
            peer.Served = wrapper;
            await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        return peer;
    }

    [Test]
    public async Task Fetch_ItemLongerThanAnnounced_Disconnects()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer peer = context.Peer(wrapper);
        peer.Substitute = [.. wrapper.Encoded, 0x80];

        await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Disconnected, Is.True);
            Assert.That(context.Verifier.Verifications, Is.Zero);
        }
    }

    /// <summary>A blob-carrying transaction of a verified wrapper goes to EIP-8070 cell sampling, not straight to the pool,
    /// and the wrapper's sender is not taken for a cell provider.</summary>
    [Test]
    public async Task Fetch_BlobCarryingWrapper_AwaitsCellsWithoutProviders()
    {
        using Context context = new();
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        ProofWrapper wrapper = context.Wrapper(tx);

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Registry.HasRecordedTransaction(tx.Hash!.ValueHash256), Is.True);
            Assert.That(context.Registry.GetFullProviderAnnouncementCount(tx.Hash!.ValueHash256), Is.Zero);
            context.TxPool.DidNotReceiveWithAnyArgs().SubmitTx(default!, default);
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
        }
    }

    [Test]
    public async Task Prune_releases_a_wrapper_when_sampling_ends_without_admission()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0));
        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        context.Relay.Prune();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
            Assert.That(context.Peer().Announced, Is.Empty);
        }

        context.Registry.Clear(wrapper.Manifest.Single().ValueHash256);
        context.Relay.Prune();
        Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
    }

    /// <summary>A blob-carrying transaction awaiting its cells is not admitted: the wrapper is held, but neither announced
    /// before sampling admits it nor credited to its sender.</summary>
    [Test]
    public async Task Fetch_BlobTransactionAwaitingCells_IsNotAdmitted()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0));
        FakePeer sender = context.Peer(wrapper);
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(sender, [Announcement(wrapper)]);
        Task gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        for (int p = 0; p < 30; p++)
        {
            FakePeer flooder = context.Peer();
            flooder.Gate = gate;
            for (int i = 0; i < 4; i++) _ = context.Relay.OnAnnouncement(flooder, [Announcement(context.Wrapper(Tx((ulong)(p * 10 + i), TestItem.KeccakA)))]);
        }

        sender.Gate = gate;
        _ = context.Relay.OnAnnouncement(sender, [Announcement(context.Wrapper(Tx(500, TestItem.KeccakA)))]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
            Assert.That(other.Announced.Select(a => a.Hash), Does.Not.Contain(wrapper.Hash.ValueHash256));
            Assert.That(sender.Requests, Is.EqualTo(1), "no reserved slot without an admitted transaction");
        }
    }

    /// <summary>A copy with other blob metadata cannot touch the copy still awaiting cells; it is recorded only once the
    /// registry no longer holds that one, after its validation failed or it expired.</summary>
    [TestCase(true, 1)]
    [TestCase(false, 2)]
    public async Task Fetch_BlobTransactionCopy_WithOtherMetadata_WaitsForTheRecordedOneToFail(bool stillRecorded, int records)
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        bool recorded = false;
        registry.When(r => r.RecordTransaction(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<MempoolTransaction>())).Do(_ => recorded = true);
        registry.HasRecordedTransaction(Arg.Any<ValueHash256>()).Returns(_ => recorded && stillRecorded);
        using Context context = new(registry: registry);
        ProofWrapper first = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0, proofFill: 1));
        ProofWrapper second = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0, proofFill: 2), Tx(1, TestItem.KeccakC));
        await context.Relay.OnAnnouncement(context.Peer(first), [Announcement(first)]);

        await context.Relay.OnAnnouncement(context.Peer(second), [Announcement(second)]);

        using (Assert.EnterMultipleScope())
        {
            registry.DidNotReceiveWithAnyArgs().Clear(default);
            registry.ReceivedWithAnyArgs(records).RecordTransaction(default!, default!);
        }
    }

    /// <summary>The differing copy is kept as the alternate and recorded once the recorded copy fails validation.</summary>
    [Test]
    public async Task Fetch_BlobTransactionAlternate_IsRecordedOnceTheRecordedCopyFails()
    {
        ISparseBlobPoolPeerRegistry registry = Substitute.For<ISparseBlobPoolPeerRegistry>();
        bool recorded = false;
        registry.When(r => r.RecordTransaction(Arg.Any<ISparseBlobPoolPeer>(), Arg.Any<MempoolTransaction>())).Do(_ => recorded = true);
        registry.HasRecordedTransaction(Arg.Any<ValueHash256>()).Returns(_ => recorded);
        using Context context = new(registry: registry);
        MempoolTransaction alternate = FrameTxTestFrames.LeanSphincsBlobTx(0, proofFill: 2);
        ProofWrapper first = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0, proofFill: 1));
        ProofWrapper second = context.Wrapper(alternate, Tx(1, TestItem.KeccakC));
        await context.Relay.OnAnnouncement(context.Peer(first), [Announcement(first)]);
        await context.Relay.OnAnnouncement(context.Peer(second), [Announcement(second)]);
        registry.ReceivedWithAnyArgs(1).RecordTransaction(default!, default!);

        recorded = false;
        context.Relay.Prune();

        using (Assert.EnterMultipleScope())
        {
            registry.ReceivedWithAnyArgs(2).RecordTransaction(default!, default!);
            registry.Received(1).RecordTransaction(Arg.Any<ISparseBlobPoolPeer>(),
                Arg.Is<MempoolTransaction>(tx => ((ShardBlobNetworkWrapper)tx.NetworkWrapper!).Proofs[0] == 2));
        }
    }

    /// <summary>Another wrapper covering the same blob-carrying transaction adds no provider and does not restart sampling.</summary>
    [Test]
    public async Task Fetch_SecondWrapperOfABlobTransaction_AddsNoProvider()
    {
        using Context context = new();
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        Transaction sibling = Tx(1, TestItem.KeccakC);
        ProofWrapper first = context.Wrapper(tx);
        ProofWrapper second = context.Wrapper(FrameTxTestFrames.LeanSphincsBlobTx(0), sibling);
        await context.Relay.OnAnnouncement(context.Peer(first), [Announcement(first)]);

        await context.Relay.OnAnnouncement(context.Peer(second), [Announcement(second)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Registry.HasRecordedTransaction(tx.Hash!.ValueHash256), Is.True);
            Assert.That(context.Registry.GetFullProviderAnnouncementCount(tx.Hash!.ValueHash256), Is.Zero);
        }
    }

    /// <summary>Cells are not sought for a blob-carrying transaction before its wrapper's proof verifies.</summary>
    [Test]
    public async Task Fetch_BlobCarryingWrapperWithAnInvalidProof_RecordsNothing()
    {
        using Context context = new();
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        ProofWrapper wrapper = ProofWrapperCodec.Create([ProofWrapperCodec.Normalize(tx)!], [tx],
            Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx.Transaction)), [1, 2, 3]);

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        Assert.That(context.Registry.HasRecordedTransaction(tx.Hash!.ValueHash256), Is.False);
    }

    /// <summary>A blob-carrying frame transaction whose blob data arrives elided, from a wrapper or from <c>eth/75</c> pooled
    /// exchange, is sampled; one with its blobs whole is admitted directly.</summary>
    [Test]
    public void Registry_SamplesAnElidedBlobFrameTransaction_AndAdmitsAWholeOne([Values] bool elided)
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        MempoolTransaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        if (elided) tx = tx with { NetworkWrapper = tx.NetworkWrapper! with { Blobs = [] } };

        context.Registry.RecordTransaction(peer, tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Registry.HasRecordedTransaction(tx.Hash!.ValueHash256), Is.EqualTo(elided));
            context.TxPool.ReceivedWithAnyArgs(elided ? 0 : 1).SubmitTx(default!, default);
        }
    }

    [Test]
    public async Task Announcement_FromARemovedPeer_RecordsNothing()
    {
        using Context context = new();
        FakePeer peer = context.Peer();
        context.Relay.RemovePeer(peer);

        await context.Relay.OnAnnouncement(peer, [Announcement(context.Wrapper(Tx(0, TestItem.KeccakA)))]);

        Assert.That(context.Relay.FetchCount, Is.Zero);
    }

    private static List<WrapperAnnouncement> Announcements(int start, int count)
    {
        List<WrapperAnnouncement> announcements = [];
        for (int i = start; i < start + count; i++) announcements.Add(new WrapperAnnouncement(100, Keccak.Compute(BitConverter.GetBytes(i)).ValueHash256, default, default));
        return announcements;
    }

    [Test]
    public void EncodingCache_IsBoundedByBytes()
    {
        ProofWrapperRelay.EncodingCache cache = new(100);
        for (int i = 0; i < 10; i++) cache.Set(Keccak.Compute([(byte)i]).ValueHash256, new byte[40]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.Bytes, Is.LessThanOrEqualTo(100));
            Assert.That(cache.TryGet(Keccak.Compute([9]).ValueHash256), Is.Not.Null);
            Assert.That(cache.TryGet(Keccak.Compute([0]).ValueHash256), Is.Null);
        }
    }

    /// <summary>A hash whose announcers are all exhausted is forgotten, so a later announcement fetches it again.</summary>
    [Test]
    public async Task Fetch_HashOutOfAnnouncers_IsFetchedOnALaterAnnouncement()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));

        await context.Relay.OnAnnouncement(context.Peer(), [Announcement(wrapper)]);
        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
    }

    /// <summary>EIP-8437 checks cheap retained protocol-verifier proofs before the aggregate: the placeholder secp256k1 proof fails,
    /// so the wrapper is discarded without its proof being verified or a transaction submitted, and its sender stays.</summary>
    [Test]
    public async Task Fetch_RetainedProofFails_DiscardsTheWrapperBeforeTheAggregate()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA, withSecp256k1Claim: true));
        FakePeer sender = context.Peer(wrapper);
        FakePeer other = context.Peer();
        int verifications = context.Verifier.Verifications;

        await context.Relay.OnAnnouncement(sender, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
            Assert.That(other.Announced, Is.Empty);
            Assert.That(context.Verifier.Verifications, Is.EqualTo(verifications), "the aggregate is not verified");
            context.TxPool.DidNotReceiveWithAnyArgs().SubmitTx(default!, default);
            Assert.That(sender.Disconnected, Is.False);
        }
    }

    /// <summary>Retained proof work beyond <c>MAX_VERIFY_GAS</c> is refused as a policy decision, before any proof runs, even
    /// when the limits would wrap a 64-bit sum: the wrapper is discarded without blame, as its contents alone decide it.</summary>
    [Test]
    public async Task Fetch_RetainedProofWorkBeyondTheBound_IsRefusedWithoutWrapping()
    {
        using Context context = new();
        TxFrame lean = FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakB.Bytes, publicKeyFill: 0x0a);
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, lean,
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA, ulong.MaxValue), FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA, 2), FrameTxTestFrames.SelfVerify());
        tx.ChainId = TestBlockchainIds.ChainId;
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        ProofWrapper wrapper = context.Wrapper(tx);
        int verifications = context.Verifier.Verifications;

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);
        FakePeer next = context.Peer(wrapper);
        await context.Relay.OnAnnouncement(next, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Verifier.Verifications, Is.EqualTo(verifications), "the aggregate is not verified");
            Assert.That(next.Requests, Is.Zero, "discarded, so not fetched again");
            Assert.That(next.Disconnected, Is.False);
            context.TxPool.DidNotReceiveWithAnyArgs().SubmitTx(default!, default);
        }
    }

    /// <summary>Retained proofs cost verification even under an aggregate verified before, so a node out of verification
    /// budget has them left to another announcer rather than checked.</summary>
    [Test]
    public async Task Fetch_RetainedProofsUnderAVerifiedAggregate_AreChargedToTheSender()
    {
        using Context context = new();
        FakePeer spent = await SpentBudgetPeer(context);
        Transaction tx = Tx(300, TestItem.KeccakE, withSecp256k1Claim: true);
        ProofWrapper wrapper = context.Wrapper(tx);
        context.ProofCache.Remember(wrapper.Deps, wrapper.StatementHash, wrapper.Proof);
        Assert.That(context.ProofCache.VerifyAggregate(wrapper.Proof, wrapper.Deps), Is.True, "precondition");
        spent.Served = wrapper;

        await context.Relay.OnAnnouncement(spent, [Announcement(wrapper)]);
        FakePeer next = context.Peer(wrapper);
        await context.Relay.OnAnnouncement(next, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(spent.Disconnected, Is.False);
            Assert.That(next.Requests, Is.EqualTo(1), "its placeholder proof was not checked on the spent budget, so it was not discarded");
        }
    }

    /// <summary>Retained proof verification yields to this node's block work, deferring the fetch without a verdict, and the
    /// fetch is retried about a second later rather than after a whole verification window.</summary>
    [Test]
    public async Task Fetch_RetainedProofsDuringBlockWork_AreDeferred()
    {
        using Context context = new();
        context.HeadInfo.IsProcessingBlock.Returns(true);
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakB.Bytes, publicKeyFill: 0x0a),
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.SelfVerify());
        tx.ChainId = TestBlockchainIds.ChainId;
        // Both retained proofs hold, so verification yields at the second and completes on the retry.
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA, proofIndex: 1);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA, proofIndex: 2);
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        ProofWrapper wrapper = context.Wrapper(tx);

        FakePeer peer = context.Peer(wrapper);
        await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
            Assert.That(context.Relay.FetchCount, Is.EqualTo(1), "kept, not discarded");
            context.TxPool.DidNotReceiveWithAnyArgs().SubmitTx(default!, default);
        }

        context.HeadInfo.IsProcessingBlock.Returns(false);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        context.Relay.Tick();

        // Admission shows the retry completed; the tick's pruning may release the wrapper again, as the pool here holds nothing.
        Assert.That(() => peer.Requests, Is.EqualTo(2).After(5000, 10));
        Assert.That(() => context.TxPool.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(ITxPool.SubmitTx)), Is.EqualTo(1).After(5000, 10));
    }

    /// <summary>A retained-proof check that yields to block work has verified a proof already, so its verification stays
    /// charged to the sender: a node with one slot left cannot have its wrappers checked again for free.</summary>
    [Test]
    public async Task Fetch_RetainedProofsYieldingToBlockWork_StayCharged()
    {
        using Context context = new();
        FakePeer peer = await SpentBudgetPeer(context, verifications: 29);
        context.HeadInfo.IsProcessingBlock.Returns(true);
        ProofWrapper yielding = context.Wrapper(TwiceSignedTx(400));
        peer.Served = yielding;
        await context.Relay.OnAnnouncement(peer, [Announcement(yielding)]);
        context.HeadInfo.IsProcessingBlock.Returns(false);

        ProofWrapper next = context.Wrapper(Tx(401, TestItem.KeccakF));
        peer.Served = next;
        await context.Relay.OnAnnouncement(peer, [Announcement(next)]);

        Assert.That(context.Relay.TryGetHeld(next.Hash.ValueHash256, out _), Is.False, "the yielded check spent the last slot");
    }

    /// <summary>A fetch whose retained proofs keep yielding to block work is retried soon only a bounded number of times.</summary>
    [Test]
    public async Task Fetch_RetainedProofsYieldingRepeatedly_AreRetriedSoonABoundedNumberOfTimes()
    {
        using Context context = new();
        context.HeadInfo.IsProcessingBlock.Returns(true);
        ProofWrapper wrapper = context.Wrapper(TwiceSignedTx(0));
        FakePeer peer = context.Peer(wrapper);
        await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);

        for (int i = 0; i < 6; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            context.Relay.Tick();
            await Task.Delay(50);
        }

        // Retried soon at least once, never beyond the cap, however slow the ticks.
        Assert.That(peer.Requests, Is.InRange(2, 1 + 3));
    }

    /// <summary>A transaction with two signed secp256k1 proof frames after a leanSPHINCS one, so a retained-proof check
    /// verifies one proof before it can yield.</summary>
    private static Transaction TwiceSignedTx(ulong nonce)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressA, FrameTxTestFrames.LeanSphincsProof(Keccak.Compute([(byte)nonce]).Bytes, publicKeyFill: 0x0a),
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA), FrameTxTestFrames.SelfVerify());
        tx.ChainId = TestBlockchainIds.ChainId;
        tx.Nonce = nonce;
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA, proofIndex: 1);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA, proofIndex: 2);
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        return tx;
    }

    /// <summary>A pool refusal of a retained proof after the aggregate verified still discards the wrapper.</summary>
    [Test]
    public async Task Fetch_RetainedProofRefusedByThePool_DiscardsTheWrapper()
    {
        using Context context = new();
        context.TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.FrameTxProofClaimDoesNotHold);
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer other = context.Peer();

        await context.Relay.OnAnnouncement(context.Peer(wrapper), [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.False);
            Assert.That(other.Announced, Is.Empty);
        }
    }

    public enum Refusal { ProofClaim, RetainedProofCheck, LocalBudget, ProofClaimAcrossHeads }

    /// <summary>EIP-8437 scores only repeated retained-proof failures from one node under one verification context, counted
    /// across wrapper hashes, whether the relay's own check or the pool finds them; a local refusal, or a failure under another
    /// head, does not count.</summary>
    [TestCase(Refusal.ProofClaim, true)]
    [TestCase(Refusal.RetainedProofCheck, true)]
    [TestCase(Refusal.LocalBudget, false)]
    [TestCase(Refusal.ProofClaimAcrossHeads, false)]
    public async Task Fetch_RepeatedRetainedProofFailures_DisconnectOnlyUnderOneContext(Refusal refusal, bool disconnected)
    {
        using Context context = new();
        context.TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(
            refusal == Refusal.LocalBudget ? AcceptTxResult.FrameTxVerifyGasTooHigh : AcceptTxResult.FrameTxProofClaimDoesNotHold);
        PublicKey node = TestItem.PublicKeyB;
        List<FakePeer> peers = [];
        for (ulong i = 0; i < 3; i++)
        {
            if (refusal == Refusal.ProofClaimAcrossHeads) context.BlockTree.HeadHash.Returns(Keccak.Compute([(byte)i]));
            ProofWrapper wrapper = context.Wrapper(Tx(i, Keccak.Compute([(byte)(10 + i)]), withSecp256k1Claim: refusal == Refusal.RetainedProofCheck));
            FakePeer peer = context.Peer(wrapper, node);
            peers.Add(peer);
            await context.Relay.OnAnnouncement(peer, [Announcement(wrapper)]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers[1].Disconnected, Is.False, "a single failure is only discarded");
            Assert.That(peers[^1].Disconnected, Is.EqualTo(disconnected));
        }
    }

    [Test]
    public async Task Fetch_CompactCacheMiss_RetriesInFull()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer sender = context.Peer(wrapper);
        sender.CompactReferencesEverything = true;

        await context.Relay.OnAnnouncement(sender, [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sender.CompactFlags, Is.EqualTo(new[] { true, false }));
            Assert.That(sender.Disconnected, Is.False);
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
        }
    }

    [Test]
    public async Task Fetch_EmptyResponse_TriesAnotherAnnouncer()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer empty = context.Peer();
        FakePeer holder = context.Peer(wrapper);
        TaskCompletionSource firstAnswered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        empty.Gate = firstAnswered.Task;

        Task first = context.Relay.OnAnnouncement(empty, [Announcement(wrapper)]);
        await context.Relay.OnAnnouncement(holder, [Announcement(wrapper)]);
        firstAnswered.SetResult();
        await first;

        Assert.That(() => context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True.After(5000, 10));
        Assert.That(holder.Requests, Is.EqualTo(1));
    }

    [Test]
    public async Task Announcement_EquivalentCoverage_SkipsTheFetch()
    {
        using Context context = new();
        Transaction tx = Tx(0, TestItem.KeccakA);
        ProofWrapper held = context.Wrapper(tx);
        context.Relay.AddLocal(held);
        FakePeer peer = context.Peer();

        // Different proof bytes, equal coverage.
        await context.Relay.OnAnnouncement(peer, [Announcement(held) with { Hash = TestItem.KeccakF.ValueHash256 }]);

        Assert.That(peer.Requests, Is.Zero);
    }

    [Test]
    public async Task Inactive_IgnoresAnnouncements()
    {
        using Context context = new(Eip8141Prototype.Instance);
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer sender = context.Peer(wrapper);

        await context.Relay.OnAnnouncement(sender, [Announcement(wrapper)]);

        Assert.That(sender.Requests, Is.Zero);
    }

    /// <summary>Serving is bounded across all peers: each requesting one draws an equal split of the node's budget, so more
    /// peers do not multiply it and a greedy one cannot spend another's share.</summary>
    [Test]
    public void Serve_IsBoundedAcrossPeers_AndSplitEqually()
    {
        using Context context = new();
        FakePeer[] peers = [.. Enumerable.Range(0, 8).Select(_ => context.Peer())];
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        context.Relay.AddLocal(wrapper);
        ValueHash256[] hashes = [.. Enumerable.Repeat(wrapper.Hash.ValueHash256, 4096)];
        long Serve(FakePeer peer) => context.Relay.ServeWrappers(peer, hashes, compact: false).Sum(static w => (long)w.Item.Length);
        foreach (FakePeer peer in peers[1..]) context.Relay.ServeWrappers(peer, [wrapper.Hash.ValueHash256], compact: false);

        long greedy = 0;
        for (int i = 0; i < 64; i++) greedy += Serve(peers[0]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(greedy, Is.LessThanOrEqualTo(2 * ProofWrapperRelay.MaxServedBytesPerSecond / peers.Length));
            Assert.That(Serve(peers[^1]), Is.Positive, "another peer still gets its share");
        }
    }

    /// <summary>The node-wide rate is a hard cap: fresh nodes cannot together be served more than it, beyond the item that
    /// takes the node's budget below zero, and one node reconnecting gets no fresh credit.</summary>
    [Test]
    public void Serve_FreshOrReconnectingPeers_AreBoundedByTheNodeWideCap([Values] bool reconnecting)
    {
        using Context context = new();
        long served = 0;
        long largest = 0;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < 64; i++)
        {
            FakePeer peer = context.Peer(nodeId: reconnecting ? TestItem.PublicKeyB : null);
            ProofWrapper wrapper = context.Wrapper(Tx((ulong)i, TestItem.KeccakA));
            context.Relay.AddLocal(wrapper);
            largest = Math.Max(largest, wrapper.Length);
            served += context.Relay.ServeWrappers(peer, [.. Enumerable.Repeat(wrapper.Hash.ValueHash256, 4096)], compact: false)
                .Sum(static w => (long)w.Item.Length);
            context.Relay.RemovePeer(peer);
        }

        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
        long cap = ProofWrapperRelay.MaxServedBytesPerSecond;
        long bound = reconnecting ? Eth75Protocol.SoftResponseLimit + largest + (long)(cap * elapsed) : cap + (long)(cap * elapsed) + largest;
        Assert.That(served, Is.InRange(1, bound));
    }

    /// <summary>Greedy peers cannot spend the node-wide budget a light peer needs: each draws at most its share, which leaves
    /// room for a newcomer, so the light peer is served in full during the flood.</summary>
    [Test]
    public async Task Serve_LightPeer_IsServedInFullDuringAFlood()
    {
        using Context context = new();
        FakePeer[] greedy = [.. Enumerable.Range(0, 8).Select(_ => context.Peer())];
        FakePeer light = context.Peer();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        context.Relay.AddLocal(wrapper);
        ValueHash256[] hashes = [.. Enumerable.Repeat(wrapper.Hash.ValueHash256, 16384)];

        long flooded = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetElapsedTime(flooded) < TimeSpan.FromSeconds(1.2))
        {
            foreach (FakePeer peer in greedy) context.Relay.ServeWrappers(peer, hashes, compact: false);
            await Task.Delay(5);
        }

        long served = context.Relay.ServeWrappers(light, hashes, compact: false).Sum(static w => (long)w.Item.Length);
        Assert.That(served, Is.GreaterThanOrEqualTo(Eth75Protocol.SoftResponseLimit));
    }

    /// <summary>Only peers requesting wrappers split the budget, so connections that ask for nothing do not shorten another's
    /// responses.</summary>
    [Test]
    public void Serve_IdlePeers_LeaveTheirShareToRequestingOnes()
    {
        using Context context = new();
        FakePeer[] peers = [.. Enumerable.Range(0, 32).Select(_ => context.Peer())];
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        context.Relay.AddLocal(wrapper);

        long served = context.Relay.ServeWrappers(peers[0], [.. Enumerable.Repeat(wrapper.Hash.ValueHash256, 16384)], compact: false)
            .Sum(static w => (long)w.Item.Length);

        Assert.That(served, Is.GreaterThanOrEqualTo(Eth75Protocol.SoftResponseLimit));
    }

    [Test]
    public void Serve_OnlyAnnouncedWrappers_AndReferencesEncodingsThePeerHolds()
    {
        using Context context = new();
        ProofWrapper wrapper = context.Wrapper(Tx(0, TestItem.KeccakA));
        FakePeer peer = context.Peer();
        FakePeer late = context.Peer();
        context.Relay.AddLocal(wrapper);
        context.Relay.RemovePeer(late);

        IReadOnlyList<ServedWrapper> full = context.Relay.ServeWrappers(peer, [wrapper.Hash.ValueHash256], compact: false);
        IReadOnlyList<ServedWrapper> compact = context.Relay.ServeWrappers(peer, [wrapper.Hash.ValueHash256], compact: true);
        IReadOnlyList<ServedManifest> manifests = context.Relay.ServeManifests(peer, [wrapper.Hash.ValueHash256, TestItem.KeccakF.ValueHash256]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Announced, Has.Count.EqualTo(1));
            Assert.That(full[0].Item, Is.EqualTo(wrapper.Encoded));
            Assert.That(compact[0].Item, Has.Length.LessThan(wrapper.Length), "the peer holds the encodings of a wrapper served to it");
            Assert.That(manifests, Has.Count.EqualTo(1));
            Assert.That(context.Relay.ServeWrappers(late, [wrapper.Hash.ValueHash256], compact: false), Is.Empty);
        }
    }

    [Test]
    public void Aggregate_PendingRawTransactions_ProducesAVerifyingWrapper()
    {
        using Context context = new();
        Transaction first = Tx(0, TestItem.KeccakA, withSecp256k1Claim: true);
        Transaction second = Tx(1, TestItem.KeccakB);
        context.Pending([first, second]);

        ProofWrapper wrapper = context.Relay.Aggregate()!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper.Transactions, Has.Length.EqualTo(2));
            Assert.That(ProofWrapperCodec.VerifyProof(wrapper, context.ProofCache), Is.True);
            Assert.That(ProofWrapperCodec.TryDecode(wrapper.Encoded, null, wrapper.Length, out ProofWrapper? decoded, out _),
                Is.EqualTo(ProofWrapperCodec.Verdict.Valid));
            Assert.That(decoded!.Hash, Is.EqualTo(wrapper.Hash));
        }
    }

    /// <summary>A blob-carrying frame transaction in the blob pool is aggregated in its elided form, and a peer receiving the
    /// wrapper sends it to cell sampling.</summary>
    [Test]
    public async Task Aggregate_PendingBlobTransaction_IsCoveredByARelayedWrapper()
    {
        using Context producer = new();
        MempoolTransaction blobTx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        Transaction light = new();
        blobTx.Transaction.CopyTo(light, copyHash: true);
        producer.TxPool.GetPendingLightBlobTransactionsBySender().Returns(new Dictionary<AddressAsKey, MempoolTransaction[]> { [blobTx.SenderAddress!] = [light] });
        producer.TxPool.TryGetPendingTransactionWithoutBlobs(blobTx.Hash!.ValueHash256, out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                call[1] = BlobTransactionPayload.Elide(blobTx);
                return true;
            });

        ProofWrapper wrapper = producer.Relay.Aggregate()!;
        using Context receiver = new();
        await receiver.Relay.OnAnnouncement(receiver.Peer(wrapper), [Announcement(wrapper)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper.Transactions.Select(static tx => tx.Hash), Is.EqualTo(new[] { blobTx.Hash }));
            Assert.That(wrapper.Transactions[0].NetworkWrapper, Is.TypeOf<ShardBlobNetworkWrapper>().With.Property(nameof(ShardBlobNetworkWrapper.Blobs)).Empty
                .And.Property(nameof(ShardBlobNetworkWrapper.Commitments)).Length.EqualTo(1), "the elided sidecar keeps the commitments");
            Assert.That(receiver.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), Is.True);
            Assert.That(receiver.Registry.HasRecordedTransaction(blobTx.Hash.ValueHash256), Is.True);
        }
    }

    /// <summary>A blob-carrying frame transaction competes with the others by fee, so one that outranks them is aggregated in the
    /// round that is full without it.</summary>
    [Test]
    public void Aggregate_BlobTransactionOutrankingTheOthers_IsCoveredInTheSameRound()
    {
        using Context context = new();
        Transaction[] plain = new Transaction[256];
        for (int i = 0; i < plain.Length; i++) plain[i] = WithFee(Tx((ulong)i, Keccak.Compute([(byte)(i >> 8), (byte)i])), 1);
        MempoolTransaction blobTx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        WithFee(blobTx.Transaction, 2);
        Transaction light = new();
        blobTx.Transaction.CopyTo(light, copyHash: true);
        context.Pending([.. plain]);
        context.TxPool.GetPendingLightBlobTransactionsBySender().Returns(new Dictionary<AddressAsKey, MempoolTransaction[]> { [blobTx.SenderAddress!] = [light] });
        context.TxPool.TryGetPendingTransactionWithoutBlobs(blobTx.Hash!.ValueHash256, out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                call[1] = BlobTransactionPayload.Elide(blobTx);
                return true;
            });

        ProofWrapper wrapper = context.Relay.Aggregate()!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper.Transactions, Has.Length.EqualTo(256), "precondition: the round is full");
            Assert.That(wrapper.Transactions.Select(static tx => tx.Hash), Contains.Item(blobTx.Hash));
        }
    }

    /// <summary>A transaction whose fee cap is below the head's base fee ranks after the payable ones, whatever its tip.</summary>
    [Test]
    public void Aggregate_TransactionBelowTheBaseFee_RanksAfterThePayableOnes()
    {
        using Context context = new();
        context.BlockTree.Head.Returns(Build.A.Block.WithBaseFeePerGas(5_000_000_000UL).TestObject);
        Transaction[] payable = new Transaction[256];
        for (int i = 0; i < payable.Length; i++) payable[i] = WithFee(Tx((ulong)i, Keccak.Compute([(byte)(i >> 8), (byte)i])), 6);
        Transaction unpayable = WithFee(Tx(1000, TestItem.KeccakE), tip: 100, maxFee: 4);
        context.Pending([unpayable, .. payable]);

        ProofWrapper wrapper = context.Relay.Aggregate()!;

        Assert.That(wrapper.Transactions.Select(static tx => tx.Hash), Does.Not.Contain(unpayable.Hash));
    }

    private static Transaction WithFee(Transaction tx, ulong gwei) => WithFee(tx, gwei, gwei);

    private static Transaction WithFee(Transaction tx, ulong tip, ulong maxFee)
    {
        tx.GasPrice = tip * 1_000_000_000UL;
        tx.DecodedMaxFeePerGas = maxFee * 1_000_000_000UL;
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        return tx;
    }

    /// <summary>A reorg returns a transaction with stripped proofs to the pool; the proof of the block it came from covers
    /// it, so it is re-aggregated into a wrapper peers can fetch.</summary>
    [Test]
    public void Aggregate_ReorgedAggregatedTransaction_IsReaggregatedFromItsBlocksProof()
    {
        using Context context = new();
        Transaction reorged = Eip8288Dependencies.Strip(Tx(0, TestItem.KeccakA, withSecp256k1Claim: true));
        Transaction sibling = Eip8288Dependencies.Strip(Tx(1, TestItem.KeccakB));
        Block block = Build.A.Block.WithTransactions(reorged, sibling).TestObject;
        List<AggregatedDependency> blockDeps = AggregatedDependencyProof.StrippedDependencies(block.Transactions);
        context.Relay.RememberBlockProof(block, context.Verifier.Prove(Eip8288Dependencies.ComputeDepsHash(blockDeps)));
        context.Pending([reorged]);

        ProofWrapper wrapper = context.Relay.Aggregate()!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrapper.Manifest, Is.EqualTo(new[] { reorged.Hash }));
            Assert.That(ProofWrapperCodec.VerifyProof(wrapper, context.ProofCache), Is.True);
            Assert.That(context.Verifier.LastInput!.RecursiveProofs, Has.Count.EqualTo(1), "extends the block's proof");
            Assert.That(context.Verifier.LastInput.Claims, Is.EqualTo(wrapper.Deps), "and proves exactly the wrapper's claims, the sibling's discarded");
        }
    }

    /// <summary>A transaction whose fee cap stays under the base fee after two blocks of the steepest decrease is not proven
    /// for: it cannot be included soon.</summary>
    [TestCase(49UL, true)]
    [TestCase(48UL, false)]
    public void Aggregate_LeavesOutATransactionTheBaseFeeExcludesForTwoBlocks(ulong maxFee, bool aggregated)
    {
        using Context context = new();
        context.BlockTree.Head.Returns(Build.A.Block.WithBaseFeePerGas(64).TestObject);
        Transaction tx = Tx(0, TestItem.KeccakA);
        tx.DecodedMaxFeePerGas = maxFee;
        context.Pending([tx]);

        Assert.That(context.Relay.Aggregate() is not null, Is.EqualTo(aggregated));
    }

    /// <summary>A transaction after a nonce gap, or after one the base fee excludes, cannot be included before them, so only
    /// those before it are proven for.</summary>
    [TestCase(2UL, 49UL, true, TestName = "Aggregate_TransactionAfterANonceGap_IsLeftOut")]
    [TestCase(1UL, 48UL, false, TestName = "Aggregate_TransactionAfterAnExcludedOne_IsLeftOut")]
    public void Aggregate_LeavesOutTransactionsNotExecutableInNonceOrder(ulong secondNonce, ulong firstMaxFee, bool firstAggregated)
    {
        using Context context = new();
        context.BlockTree.Head.Returns(Build.A.Block.WithBaseFeePerGas(64_000_000_000UL).TestObject);
        Transaction first = WithFee(Tx(0, TestItem.KeccakA), tip: 1, maxFee: firstMaxFee);
        Transaction second = WithFee(Tx(secondNonce, TestItem.KeccakB), tip: 1, maxFee: 64);
        context.Pending(first, second);
        context.TxPool.GetLatestPendingNonce(first.SenderAddress!).Returns(secondNonce == 1 ? 2UL : 1UL);

        Assert.That(context.Relay.Aggregate()?.Manifest, firstAggregated ? Is.EqualTo(new[] { first.Hash }) : Is.Null);
    }

    /// <summary>A blob-carrying transaction whose fee budget cannot cover its blob gas at the blob base fee after two blocks
    /// without blobs is not proven for.</summary>
    [TestCase(0, true)]
    [TestCase(1, false)]
    public void Aggregate_LeavesOutABlobTransactionTheBlobBaseFeeExcludesForTwoBlocks(int belowFloor, bool aggregated)
    {
        using Context context = new();
        IReleaseSpec spec = Eip8288Prototype.Instance;
        ulong floorExcess = 10 * spec.BlobBaseFeeUpdateFraction;
        BlobGasCalculator.TryCalculateFeePerBlobGas(floorExcess, spec.BlobBaseFeeUpdateFraction, out UInt256 floor);
        context.BlockTree.Head.Returns(Build.A.Block.WithExcessBlobGas(floorExcess + 2 * spec.GasCosts.TargetBlobGasPerBlock).TestObject);
        MempoolTransaction blobTx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        blobTx.MaxFee = (UInt256)blobTx.Transaction.GetBlobGas() * floor - (UInt256)belowFloor;
        blobTx.Hash = FrameTxId.Compute(blobTx.Transaction, stable: true);
        Transaction light = new();
        blobTx.Transaction.CopyTo(light, copyHash: true);
        context.TxPool.GetPendingLightBlobTransactionsBySender().Returns(new Dictionary<AddressAsKey, MempoolTransaction[]> { [blobTx.SenderAddress!] = [light] });
        context.TxPool.TryGetPendingTransactionWithoutBlobs(blobTx.Hash!.ValueHash256, out Arg.Any<MempoolTransaction?>())
            .Returns(call =>
            {
                call[1] = BlobTransactionPayload.Elide(blobTx);
                return true;
            });

        Assert.That(context.Relay.Aggregate() is not null, Is.EqualTo(aggregated));
    }

    [Test]
    public void Aggregate_AggregatedTransactionNoProofCovers_IsLeftOut()
    {
        using Context context = new();
        Transaction orphan = Eip8288Dependencies.Strip(Tx(0, TestItem.KeccakA));
        context.Pending([orphan]);

        Assert.That(context.Relay.Aggregate(), Is.Null);
    }

    private static Transaction Tx(ulong nonce, Hash256 message, bool withSecp256k1Claim = false) =>
        FrameTxTestFrames.LeanSphincsTx(nonce, withSecp256k1Claim, ((byte)0x0a, message));

    private static WrapperAnnouncement Announcement(ProofWrapper wrapper) =>
        new(wrapper.Length, wrapper.Hash.ValueHash256, wrapper.DepsHash, wrapper.TxsHash, wrapper.Flags);

    /// <summary>Peers that each served a valid wrapper, then wait on <paramref name="gate"/> for every later request.</summary>
    private static async Task<FakePeer[]> ProvenPeers(Context context, int count, Task gate, ulong firstNonce = 100)
    {
        FakePeer[] peers = new FakePeer[count];
        for (int i = 0; i < count; i++)
        {
            ulong nonce = firstNonce + (ulong)i;
            // A message of its own, so its proof is new and verifying it credits the peer.
            ProofWrapper wrapper = context.Wrapper(Tx(nonce, Keccak.Compute(BitConverter.GetBytes(nonce))));
            peers[i] = context.Peer(wrapper);
            await context.Relay.OnAnnouncement(peers[i], [Announcement(wrapper)]);
            Assert.That(context.Relay.TryGetHeld(wrapper.Hash.ValueHash256, out _), "precondition: the peer served a valid wrapper");
            peers[i].Gate = gate;
        }

        return peers;
    }

    private sealed class Context : IDisposable
    {
        public Context(IReleaseSpec? spec = null, ISparseBlobPoolPeerRegistry? registry = null, bool samplesBlobs = true)
        {
            TxPool.SubmitTx(default!, default).ReturnsForAnyArgs(AcceptTxResult.Accepted);
            TxPool.ValidateTxForBlobSampling(default!).ReturnsForAnyArgs(AcceptTxResult.Accepted);
            TxPool.GetPendingTransactionsBySender().Returns(new Dictionary<AddressAsKey, MempoolTransaction[]>());
            TxPool.GetLatestPendingNonce(default!).ReturnsForAnyArgs(ulong.MaxValue);
            TxPool.GetPendingLightBlobTransactionsBySender().Returns(new Dictionary<AddressAsKey, MempoolTransaction[]>());
            ProofCache = new DependencyProofCache(Verifier, LimboLogs.Instance);
            Registry = new SparseBlobPoolPeerRegistry(TxPool, new BlobCustodyTracker(), RunImmediatelyScheduler.Instance, LimboLogs.Instance);
            Relay = new ProofWrapperRelay(TxPool, ProofCache, new TestSingleReleaseSpecProvider(spec ?? Eip8288Prototype.Instance),
                BlockTree, Timestamper.Default, new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.Mempool },
                LimboLogs.Instance, samplesBlobs ? registry ?? Registry : null, HeadInfo);
        }

        public IChainHeadInfoProvider HeadInfo { get; } = Substitute.For<IChainHeadInfoProvider>();

        public SparseBlobPoolPeerRegistry Registry { get; }

        public IBlockTree BlockTree { get; } = Substitute.For<IBlockTree>();

        public ITxPool TxPool { get; } = Substitute.For<ITxPool>();
        public FakeVerifier Verifier { get; } = new();
        public DependencyProofCache ProofCache { get; }
        public ProofWrapperRelay Relay { get; }

        /// <summary>Has the pool find <paramref name="tx"/> among its pending transactions by hash.</summary>
        public void Holds(MempoolTransaction tx) =>
            TxPool.TryGetPendingTransaction(tx.Hash!.ValueHash256, out Arg.Any<MempoolTransaction?>()).Returns(call =>
            {
                call[1] = tx;
                return true;
            });

        /// <summary>Makes <paramref name="transactions"/> pending, by sender in nonce order.</summary>
        public void Pending(params MempoolTransaction[] transactions) =>
            TxPool.GetPendingTransactionsBySender().Returns(transactions.GroupBy(static tx => tx.SenderAddress!)
                .ToDictionary(static sender => new AddressAsKey(sender.Key), static sender => sender.OrderBy(static tx => tx.Nonce).ToArray()));

        public FakePeer Peer(ProofWrapper? served = null, PublicKey? nodeId = null)
        {
            FakePeer peer = new(served) { NodeId = nodeId ?? new PrivateKeyGenerator().Generate().PublicKey };
            Registry.AddPeer(peer);
            Relay.AddPeer(peer);
            return peer;
        }

        public ProofWrapper Wrapper(params MempoolTransaction[] transactions)
        {
            Array.Sort(transactions, static (left, right) => left.Hash!.CompareTo(right.Hash!));
            List<AggregatedDependency> deps = [];
            byte[][] encodings = new byte[transactions.Length][];
            for (int i = 0; i < transactions.Length; i++)
            {
                deps.AddRange(ProofWrapperCodec.AggregatedDependencies(transactions[i].Transaction));
                encodings[i] = ProofWrapperCodec.Normalize(transactions[i])!;
            }

            List<AggregatedDependency> canonical = Eip8288Dependencies.Canonicalize(deps);
            return ProofWrapperCodec.Create(encodings, transactions, canonical, Verifier.Prove(Eip8288Dependencies.ComputeDepsHash(canonical)));
        }

        public void Dispose()
        {
            Relay.Dispose();
            Registry.Dispose();
        }
    }

    /// <summary>A Lean backend whose proof of a statement is its dependency digest.</summary>
    private sealed class FakeVerifier : ILeanProofVerifier
    {
        private int _verifications;

        public int Verifications => Volatile.Read(ref _verifications);
        public AggregationInput? LastInput { get; private set; }

        public byte[] Prove(in ValueHash256 depsHash) => depsHash.ToByteArray();

        public void EnsureAvailable() { }

        public bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims)
        {
            Interlocked.Increment(ref _verifications);
            return proof.SequenceEqual(Eip8288Dependencies.ComputeDepsHash(claims).Bytes);
        }

        public byte[] ProveAggregate(AggregationInput input)
        {
            LastInput = input;
            return Prove(Eip8288Dependencies.ComputeDepsHash(input.Claims));
        }
    }

    /// <summary>An <c>eth/75</c> peer serving one wrapper.</summary>
    private sealed class FakePeer(ProofWrapper? served) : IProofWrapperPeer, ISparseBlobPoolPeer
    {
        PublicKey ISparseBlobPoolPeer.Id => NodeId;
        bool ISparseBlobPoolPeer.IsClosing => Disconnected;
        bool ISparseBlobPoolPeer.TrySendGetCells(in ValueHash256 hash, BlobCellMask requestMask) => true;
        bool ISparseBlobPoolPeer.TrySendPooledTransactionRequest(Hash256 hash) => true;
        void ISparseBlobPoolPeer.MaintainSparseBlobState(DateTimeOffset now) { }
        void ISparseBlobPoolPeer.DisconnectSparseBlobPeer(DisconnectReason reason, string details) => Disconnected = true;

        private int _requests;

        public ProofWrapper? Served { get; set; } = served;

        public PublicKey NodeId { get; init; } = TestItem.PublicKeyA;

        /// <summary>Serves every requested wrapper of <see cref="Held"/>.</summary>
        public bool ServeAll { get; set; }

        public List<ProofWrapper> Held { get; } = [];

        /// <summary>An item served in place of <see cref="Served"/>'s, under its hash.</summary>
        public byte[]? Substitute { get; set; }

        public List<WrapperAnnouncement> Announced { get; } = [];
        public List<bool> CompactFlags { get; } = [];
        public bool CompactReferencesEverything { get; set; }
        public bool TimesOut { get; set; }
        public bool Disconnected { get; set; }
        public Task Gate { get; set; } = Task.CompletedTask;
        public int Requests => Volatile.Read(ref _requests);

        public void Announce(IReadOnlyList<WrapperAnnouncement> announcements) => Announced.AddRange(announcements);

        public async Task<IReadOnlyList<ServedWrapper>> GetProofWrappers(IReadOnlyList<ValueHash256> hashes, bool compact, CancellationToken token)
        {
            Interlocked.Increment(ref _requests);
            CompactFlags.Add(compact);
            await Gate;
            if (TimesOut) throw new TimeoutException();
            if (ServeAll)
            {
                List<ServedWrapper> all = [];
                foreach (ValueHash256 hash in hashes)
                {
                    ProofWrapper? held = Held.Find(w => w.Hash.ValueHash256 == hash);
                    if (held is not null) all.Add(new ServedWrapper(hash, held.Encoded));
                }

                return all;
            }

            if (Served is not { } wrapper || !Enumerable.Contains(hashes, wrapper.Hash.ValueHash256)) return [];
            byte[] item = Substitute ?? (compact && CompactReferencesEverything
                ? ProofWrapperCodec.EncodeCompact(wrapper, static _ => true)
                : wrapper.Encoded);
            return [new ServedWrapper(wrapper.Hash.ValueHash256, item)];
        }

        public List<ServedManifest> Manifests { get; } = [];

        public async Task<IReadOnlyList<ServedManifest>> GetProofWrapperManifests(IReadOnlyList<ValueHash256> hashes, CancellationToken token)
        {
            await Gate;
            return Manifests.FindAll(m => Enumerable.Contains(hashes, m.Hash));
        }

        public void Disconnect(string reason) => Disconnected = true;
    }
}
