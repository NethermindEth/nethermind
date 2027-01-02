// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Google.Protobuf;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;
using Nethermind.Logging;
using Snappier;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;

namespace Nethermind.BeaconChain.Test.Sync;

public partial class BeaconSyncOrchestratorTests
{
    [Test]
    public async Task Attester_slashing_indices_are_marked_seen_only_after_fork_choice_accepts_the_slashing([Values] bool accepted, [Values] bool gloas)
    {
        Harness harness = CreateHarness();
        harness.Importer.AcceptsGossipOperations = accepted;
        harness.Router.Seen().RequiresPtc = true;

        MessageValidity first = Slashing(harness, [1, 2], [2, 3], secondSource: 2);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        int consumedBefore = harness.Importer.GossipOperations.Count;
        MessageValidity sameIndex = Slashing(harness, [2, 4], [2, 5], secondSource: 3);
        MessageValidity otherIndex = Slashing(harness, [1, 4], [1, 5], secondSource: 3);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((first, sameIndex, otherIndex), Is.EqualTo((MessageValidity.Ignored, MessageValidity.Ignored, MessageValidity.Ignored)));
            Assert.That(consumedBefore, Is.EqualTo(1), "fixture: the first slashing reached the importer");
            Assert.That(harness.Router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(accepted ? 1 : 0), "only an accepted slashing marks its intersecting index");
            Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(accepted ? 2 : 3), "a slashing over an index outside the intersection is still new");
        }

        MessageValidity Slashing(Harness h, ulong[] indices1, ulong[] indices2, ulong secondSource) =>
            h.Router.Handle(GossipTopics.AttesterSlashing, gloas, gloas
                ? GossipMessageValidatorTests.Encode(GossipMessageValidatorTests.GloasSlashing(indices1, indices2, secondSource, secondTarget: 4))
                : GossipMessageValidatorTests.Encode(GossipMessageValidatorTests.FuluSlashing(indices1, indices2, secondSource, secondTarget: 4)));
    }

    [Test]
    public async Task Queued_gossip_attestation_is_fed_to_fork_choice_on_the_worker([Values(0UL, WallSlot - 1)] ulong slot)
    {
        // The slot before the start-up slot needs no tick of its own: Initialize ticked fork choice to the start-up slot.
        Harness harness = CreateHarness();
        Attestation attestation = new() { Data = new AttestationData { Slot = slot } };

        bool queued = harness.Orchestrator.QueueGossipAttestation(attestation);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(queued, Is.True);
        Assert.That(harness.Importer.GossipOperations, Is.EqualTo(new object[] { attestation }));
    }

    [Test]
    public async Task Payload_attestation_pair_is_verified_at_most_the_attempt_limit_of_times_whatever_the_signature()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Importer.AcceptsGossipOperations = false;
        harness.Router.Seen().RequiresPtc = true;

        const int forgeries = 3 * BeaconSyncOrchestrator.VotesPerPass;
        MessageValidity[] repeats = new MessageValidity[forgeries];
        MessageValidity first = PtcVote(router, slot, validatorIndex: 7, signatureSeed: 0);
        for (int i = 0; i < forgeries; i++)
        {
            repeats[i] = PtcVote(router, slot, validatorIndex: 7, signatureSeed: (byte)(i + 1));
        }

        MessageValidity otherValidator = PtcVote(router, slot, validatorIndex: 8, signatureSeed: 0);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(repeats.Prepend(first).Append(otherValidator).Count(static validity => validity == MessageValidity.Ignored), Is.EqualTo(GossipSeen.PayloadAttestationVerifyAttempts + 1),
            "consumed by the router, never forwarded");
        Assert.That(repeats.Skip(GossipSeen.PayloadAttestationVerifyAttempts - 1), Is.All.EqualTo(MessageValidity.Throttled),
            "a repeat past the peer's limit is throttled, so another peer's copy is still checked");
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(forgeries + 1 - GossipSeen.PayloadAttestationVerifyAttempts), "each repeat past the limit is dropped before it is queued");
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(GossipSeen.PayloadAttestationVerifyAttempts + 1), "the limit for the pair and one for the other validator");
        Assert.That(harness.Importer.GossipOperations, Is.All.TypeOf<PayloadAttestationMessage>());
    }

    [Test]
    public async Task Peers_whose_forged_payload_attestation_is_rejected_get_no_more_votes_verified_in_the_slot_and_honest_votes_still_are()
    {
        const int ptcSize = (int)Nethermind.BeaconChain.Spec.Presets.PtcSize;
        const byte honestSeed = 100;
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Importer.GossipOperationVerdict = static operation => ((PayloadAttestationMessage)operation).Signature!.Bytes[0] == honestSeed;
        harness.Router.Seen().RequiresPtc = true;
        PeerId[] forgers = [NewPeer(), NewPeer()];

        for (byte attempt = 1; attempt <= GossipSeen.PayloadAttestationVerifyAttempts; attempt++)
        {
            for (int forger = 0; forger < forgers.Length; forger++)
            {
                for (ulong member = 0; member < ptcSize; member++)
                    PtcVote(router, slot, member, signatureSeed: (byte)(forger * GossipSeen.PayloadAttestationVerifyAttempts + attempt), source: forgers[forger]);
                await DrainVotes(harness);
            }
        }

        MessageValidity[] honest = [.. Enumerable.Range(0, ptcSize).Select(member => PtcVote(router, slot, (ulong)member, signatureSeed: honestSeed, source: NewPeer()))];
        await DrainVotes(harness);

        PayloadAttestationMessage[] verified = [.. harness.Importer.GossipOperations.Cast<PayloadAttestationMessage>()];
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(honest, Is.All.EqualTo(MessageValidity.Ignored));
        Assert.That(verified.Where(static vote => vote.Signature!.Bytes[0] == honestSeed).Select(static vote => vote.ValidatorIndex), Is.EquivalentTo(Enumerable.Range(0, ptcSize).Select(static member => (ulong)member)),
            "every PTC member's honest vote is verified after the floods");
        Assert.That(verified.Count(static vote => vote.Signature!.Bytes[0] != honestSeed), Is.EqualTo(forgers.Length),
            "a forger's first rejected vote stops the verification of its other votes for the slot");
        Assert.That(router.GetDropCount(GossipDropReason.PayloadAttestationPeerRejected), Is.EqualTo((long)forgers.Length * ptcSize * (GossipSeen.PayloadAttestationVerifyAttempts - 1)),
            "a forger's votes after the rejection are not raised");

        static async Task DrainVotes(Harness harness)
        {
            for (int pass = 0; pass <= BeaconSyncOrchestrator.VoteQueueCapacity / BeaconSyncOrchestrator.VotesPerPass; pass++)
                await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }
    }

    /// <summary>gloas/p2p-interface.md has no per-peer IGNORE: a rejected peer relaying a genuine vote first must not hide another peer's copy of it.</summary>
    [Test]
    public async Task Genuine_payload_attestation_relayed_first_by_a_rejected_peer_still_reaches_fork_choice_from_another_peer([Values] bool queuedBeforeRejection)
    {
        const byte honestSeed = 100;
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Importer.GossipOperationVerdict = static operation => ((PayloadAttestationMessage)operation).Signature!.Bytes[0] == honestSeed;
        harness.Router.Seen().RequiresPtc = true;
        PeerId forger = NewPeer();

        PtcVote(router, slot, validatorIndex: 1, signatureSeed: 1, source: forger);
        if (!queuedBeforeRejection)
            await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        MessageValidity relayedByForger = PtcVote(router, slot, validatorIndex: 2, signatureSeed: honestSeed, source: forger);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        PtcVote(router, slot, validatorIndex: 2, signatureSeed: honestSeed, source: NewPeer());
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(relayedByForger, Is.EqualTo(queuedBeforeRejection ? MessageValidity.Ignored : MessageValidity.Throttled),
            "a vote dropped only for its peer's history is throttled, so pubsub caches no id for it");
        Assert.That(harness.Importer.GossipOperations.Cast<PayloadAttestationMessage>().Count(static vote => vote.ValidatorIndex == 2), Is.EqualTo(1),
            "the other peer's identical copy is verified");
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.Zero);
    }

    [Test]
    public async Task Payload_attestation_genuine_vote_after_a_refused_forgery_is_verified_and_closes_the_pair()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;

        harness.Importer.AcceptsGossipOperations = false;
        PtcVote(router, slot, validatorIndex: 7, signatureSeed: 1);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        harness.Importer.AcceptsGossipOperations = true;
        PtcVote(router, slot, validatorIndex: 7, signatureSeed: 2);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        int verifiedBeforeRepeat = harness.Importer.GossipOperations.Count;
        PtcVote(router, slot, validatorIndex: 7, signatureSeed: 3);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(verifiedBeforeRepeat, Is.EqualTo(2), "the genuine vote reached fork choice behind the forgery");
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(2), "a vote after the accepted one is not verified");
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(1));
    }

    [Test]
    public async Task Payload_attestation_votes_queued_before_the_first_verifies_are_applied_once()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;

        PtcVote(router, slot, validatorIndex: 7, payloadPresent: true, signatureSeed: 1);
        PtcVote(router, slot, validatorIndex: 7, payloadPresent: false, signatureSeed: 2);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Payload_attestation_refused_by_a_full_vote_channel_can_still_be_verified_later([Values] bool identicalCopy)
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        const ulong member = BeaconSyncOrchestrator.VoteQueueCapacity;
        for (ulong validator = 0; validator < BeaconSyncOrchestrator.VoteQueueCapacity; validator++)
        {
            PtcVote(router, slot, validator);
        }

        ulong droppedBefore = Metrics.BeaconChainGossipDropped;
        const int refusedCopies = GossipSeen.PayloadAttestationVerifyAttempts + 1;
        for (byte seed = 1; seed <= refusedCopies; seed++)
        {
            PtcVote(router, slot, member, signatureSeed: seed);
        }

        ulong dropped = Metrics.BeaconChainGossipDropped - droppedBefore;
        for (int pass = 0; pass < BeaconSyncOrchestrator.VoteQueueCapacity / BeaconSyncOrchestrator.VotesPerPass + 1; pass++)
        {
            await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        int verifiedBefore = harness.Importer.GossipOperations.Count;
        PtcVote(router, slot, member, signatureSeed: identicalCopy ? (byte)1 : (byte)200);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(dropped, Is.EqualTo((ulong)refusedCopies), "fixture: every copy reached the full channel and was refused");
        Assert.That(verifiedBefore, Is.EqualTo(BeaconSyncOrchestrator.VoteQueueCapacity), "fixture: the refused copies were never queued");
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(BeaconSyncOrchestrator.VoteQueueCapacity + 1), "the later copy is verified");
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.Zero);
    }

    public enum FloodKind
    {
        PayloadAttestation,
        AttesterSlashing,
        Aggregate,
    }

    [Test]
    public async Task Gossip_vote_flood_does_not_drop_or_starve_a_gossip_block([Values] FloodKind kind)
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Importer.AcceptsGossipOperations = false;
        harness.Router.Seen().RequiresPtc = true;
        (SignedBeaconBlock _, Hash256 anchorRoot, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(AnchorSlot, AnchorSlot + 1);
        harness.Importer.Known.Add(anchorRoot);

        const int flood = BeaconSyncOrchestrator.WorkQueueCapacity + 1;
        for (ulong validator = 0; validator < flood; validator++)
        {
            MessageValidity validity = kind switch
            {
                FloodKind.AttesterSlashing => router.Handle(GossipTopics.AttesterSlashing, gloasTopic: false,
                    GossipMessageValidatorTests.Encode(GossipMessageValidatorTests.FuluSlashing([validator], [validator], secondSource: 2, secondTarget: 4))),
                FloodKind.Aggregate => router.Handle(GossipTopics.BeaconAggregateAndProof, gloasTopic: true, GossipMessageValidatorTests.Encode(Aggregate(validator))),
                _ => PtcVote(router, slot, validator, payloadPresent: true),
            };
            Assert.That(validity, Is.EqualTo(MessageValidity.Ignored), "fixture: each vote is raised");
        }

        bool blockQueued = harness.Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.GossipBlockItem(new ForkedSignedBeaconBlock.OfFulu(chain[0])));
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        int votesInFirstPass = harness.Importer.GossipOperations.Count;
        bool importedInFirstPass = harness.Importer.Imports.Exists(static i => i.Slot == AnchorSlot + 1);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task worker = harness.Orchestrator.RunWorkerAsync(cts.Token);
        while (harness.Importer.GossipOperations.Count < flood && !cts.IsCancellationRequested)
        {
            await Task.Delay(10);
        }

        int votesVerified = harness.Importer.GossipOperations.Count;
        await cts.CancelAsync();
        Assert.That(async () => await worker, Throws.InstanceOf<OperationCanceledException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockQueued, Is.True, "the votes must not fill the queue gossip blocks wait in");
            Assert.That(importedInFirstPass, Is.True, "the block is imported in the first pass");
            Assert.That(votesInFirstPass, Is.EqualTo(BeaconSyncOrchestrator.VotesPerPass), "one pass verifies one batch of votes");
            Assert.That(votesVerified, Is.EqualTo(flood), "the worker wakes for the remaining votes with no other work queued");
        }

        SignedAggregateAndProofGloas Aggregate(ulong aggregator)
        {
            SignedAggregateAndProofGloas aggregate = GossipMessageValidatorTests.GloasAggregate(slot);
            aggregate.Message!.AggregatorIndex = aggregator;
            return aggregate;
        }
    }

    [Test]
    public async Task Votes_and_head_updates_progress_while_work_keeps_arriving()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        BeaconSyncOrchestrator sync = harness.Orchestrator;
        harness.Router.Seen().RequiresPtc = true;
        (_, Hash256 anchor, SignedBeaconBlock[] chain) = TestChain.BuildLinkedChain(AnchorSlot, 101, 102, 103);
        harness.Importer.Known.Add(anchor);
        List<int> votesBeforeImport = [];
        List<ulong> publishedHeadSlots = [];
        harness.Importer.OnImported = (block, root) =>
        {
            votesBeforeImport.Add(harness.Importer.GossipOperations.Count);
            publishedHeadSlots.Add(harness.StatusHolder.CurrentStatus.HeadSlot);
            harness.Importer.Head = CreateHead(root, block.Slot, Spec.GetEpoch(AnchorSlot));
            int imported = votesBeforeImport.Count;
            if (imported == chain.Length) return;

            PtcVote(router, slot, validatorIndex: (ulong)imported);
            BeaconSyncOrchestrator.PrepareSlotItem work = new(AnchorSlot);
            for (int i = 0; i < BeaconSyncOrchestrator.WorkQueueCapacity / 2; i++)
                sync.WorkWriter.TryWrite(work);
            sync.WorkWriter.TryWrite(new BeaconSyncOrchestrator.RangeBlockItem(new ForkedSignedBeaconBlock.OfFulu(chain[imported])));
        };

        sync.WorkWriter.TryWrite(new BeaconSyncOrchestrator.RangeBlockItem(new ForkedSignedBeaconBlock.OfFulu(chain[0])));
        await sync.ProcessQueuedAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sync.QueuedWorkCount, Is.Positive);
            Assert.That(harness.StatusHolder.CurrentStatus.HeadSlot, Is.EqualTo(101UL));
        }
        await DrainQueuedWorkAsync(sync, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(votesBeforeImport, Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(publishedHeadSlots.Skip(1), Is.EqualTo(new ulong[] { 101, 102 }));
        }
    }

    // p2p-interface.md beacon_aggregate_and_proof: only accepted aggregates mark seen sets and suppress queued copies.
    [Test]
    public async Task Gossip_aggregate_marks_the_seen_sets_only_once_fork_choice_accepts_it([Values] bool accepted)
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Importer.AcceptsGossipOperations = accepted;
        harness.Router.Seen().RequiresPtc = true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Handle(Aggregate(participants: 2, aggregator: 7)), Is.EqualTo(MessageValidity.Ignored), "fixture: the aggregate is raised");
            Assert.That(Handle(Aggregate(participants: 1, aggregator: 8)), Is.EqualTo(MessageValidity.Ignored), "fixture: the covered copy is raised before the first verifies");
        }

        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        long duplicatesBefore = router.GetDropCount(GossipDropReason.Duplicate);
        Handle(Aggregate(participants: 1, aggregator: 9));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(accepted ? 1 : 2), "a queued copy the accepted aggregate covers is not verified");
            Assert.That(router.GetDropCount(GossipDropReason.Duplicate) - duplicatesBefore, Is.EqualTo(accepted ? 1 : 0), "only an accepted aggregate covers later copies");
        }

        MessageValidity Handle(SignedAggregateAndProofGloas aggregate) =>
            router.Handle(GossipTopics.BeaconAggregateAndProof, gloasTopic: true, GossipMessageValidatorTests.Encode(aggregate));

        SignedAggregateAndProofGloas Aggregate(int participants, ulong aggregator)
        {
            SignedAggregateAndProofGloas aggregate = GossipMessageValidatorTests.GloasAggregate(slot, participants: participants);
            aggregate.Message!.AggregatorIndex = aggregator;
            return aggregate;
        }
    }

    // A peer's vote admitted before one of its votes is rejected may be a real one it relayed ahead of the mesh, whose other copies the router
    // dropped while it waited: it is checked as any other, so it is not lost.
    [Test]
    public async Task Aggregate_queued_before_its_peers_rejected_vote_still_reaches_fork_choice()
    {
        Harness harness = CreateHarness();
        harness.Router.Seen().RequiresPtc = true;
        List<PeerId> rejected = [];
        using PubsubRouter pubsub = new(new PeerStore(), new PubsubSettings());
        DeferredGossipValidation validation = CreateVoteValidation(pubsub, harness, rejected);
        PeerId peer = new Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;

        Task queued = SendVote(validation, peer, AggregatePayload(aggregatorIndex: 1));
        await SendVote(validation, peer, [1]);
        int rejectedBeforeCheck = rejected.Count;
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await queued;

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(rejectedBeforeCheck, Is.EqualTo(1), "fixture: the malformed vote is rejected while the valid one waits in the queue");
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(1), "the queued aggregate is checked");
        Assert.That(rejected, Is.EqualTo(new[] { peer }), "only the malformed vote counts against the peer");
    }

    // The router dispatches a peer's next message without waiting for the verdicts of its earlier ones, so a malformed vote can be rejected
    // while the import worker checks the peer's valid aggregate; that aggregate's acceptance lifts the refusal of the peer's votes.
    [Test]
    public async Task Peer_whose_aggregate_is_accepted_after_its_later_vote_was_rejected_is_admitted_again_and_charged_once()
    {
        Harness harness = CreateHarness();
        harness.Router.Seen().RequiresPtc = true;
        List<PeerId> rejected = [];
        using PubsubRouter pubsub = new(new PeerStore(), new PubsubSettings());
        DeferredGossipValidation validation = CreateVoteValidation(pubsub, harness, rejected);
        PeerId peer = new Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;
        int rejectedDuringCheck = -1;
        harness.Importer.GossipOperationVerdict = _ =>
        {
            if (rejectedDuringCheck < 0)
            {
                _ = SendVote(validation, peer, [1]);
                rejectedDuringCheck = rejected.Count;
            }

            return true;
        };

        Task first = SendVote(validation, peer, AggregatePayload(aggregatorIndex: 1));
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await first;
        Task next = SendVote(validation, peer, AggregatePayload(aggregatorIndex: 2));
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await next;

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(rejectedDuringCheck, Is.EqualTo(1), "fixture: the malformed vote is rejected while the valid one is being checked");
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(2), "both valid aggregates reach fork choice");
        Assert.That(rejected, Is.EqualTo(new[] { peer }), "only the malformed vote counts against the peer");
    }

    private static DeferredGossipValidation CreateVoteValidation(PubsubRouter pubsub, Harness harness, List<PeerId> rejected)
    {
        SlotClock clock = new(Spec, harness.Timestamper);
        return new DeferredGossipValidation(pubsub,
            new GossipMessageValidator(harness.Router, new ColumnGossipRouter(Spec, clock, LimboLogs.Instance), Spec, clock),
            maxPending: 16, maxPendingBytes: 1 << 20, maxPendingVotes: 1024, TimeSpan.FromSeconds(30), LimboLogs.Instance.GetClassLogger<BeaconSyncOrchestratorTests>(), CancellationToken.None)
        {
            ReportRejectedMessage = (peer, _) => rejected.Add(peer),
        };
    }

    private static Task SendVote(DeferredGossipValidation validation, PeerId peer, byte[] data)
    {
        Message message = new() { Topic = GossipTopics.Topic(ForkDigest.Compute(Spec, Spec.GetEpoch(WallSlot)), GossipTopics.BeaconAggregateAndProof), Data = ByteString.CopyFrom(data) };
        Assert.That(validation.Verify(peer, message), Is.EqualTo(MessageValidity.Deferred), "fixture: the vote is reserved");
        return validation.ValidateAsync(peer, message);
    }

    private static byte[] AggregatePayload(ulong aggregatorIndex)
    {
        SignedAggregateAndProof aggregate = GossipRouterTests.CreateAggregate(WallSlot);
        aggregate.Message!.AggregatorIndex = aggregatorIndex;
        // Another participant each, so an accepted aggregate does not cover the next one's bits.
        aggregate.Message.Aggregate!.AggregationBits![(int)aggregatorIndex] = true;
        return Snappy.CompressToArray(SignedAggregateAndProof.Encode(aggregate));
    }

    [Test]
    public async Task Early_local_attestations_wait_for_their_slot_without_delaying_current_votes([Values] bool tickAlreadyQueued, [Values] bool skippedTick)
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        await harness.Orchestrator.EnqueueSlotTickAsync(slot, CancellationToken.None);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        int ticksBefore = harness.Importer.Ticks.Count;
        ulong appliedSlot = slot;
        List<(Attestation Attestation, ulong Slot)> accepted = [];
        harness.Importer.OnTick = tick => appliedSlot = tick;
        harness.Importer.GossipOperationVerdict = operation =>
        {
            if (operation is not Attestation attestation) return true;
            if (attestation.Data!.Slot > appliedSlot) return null;
            accepted.Add((attestation, appliedSlot));
            return true;
        };
        Attestation future = new() { Data = new AttestationData { Slot = slot + 1 } };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.True);
            Assert.That(PtcVote(router, slot, validatorIndex: 1), Is.EqualTo(MessageValidity.Ignored));
        }
        if (tickAlreadyQueued)
        {
            await harness.Orchestrator.EnqueueSlotTickAsync(slot + 1, CancellationToken.None);
            if (skippedTick) await harness.Orchestrator.EnqueueSlotTickAsync(slot + 2, CancellationToken.None);
        }

        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        if (!tickAlreadyQueued)
        {
            Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(1), "only the current vote reaches fork choice before the tick");
            await harness.Orchestrator.EnqueueSlotTickAsync(slot + 1, CancellationToken.None);
            if (skippedTick) await harness.Orchestrator.EnqueueSlotTickAsync(slot + 2, CancellationToken.None);
        }
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(accepted, Is.EqualTo(new[] { (future, slot + 1) }), "fork choice accepts the local attestation at its slot");
        Assert.That(harness.Importer.TicksAtGossipOperations, Is.EqualTo(new[] { ticksBefore, ticksBefore + 1 }), "the current vote precedes the tick and the early vote follows it");
    }

    // phase0 p2p-interface.md beacon_aggregate_and_proof: a future-slot aggregate is IGNOREd and MAY be queued, so one the router holds waits for its slot.
    // One the router did not hold, such as a nonzero-committee aggregate left to fork choice, is validated at once; neither holds back an attestation due earlier.
    [Test]
    public async Task Early_gossip_aggregate_waits_for_its_slot_tick_only_when_the_router_holds_it()
    {
        (ulong slot, _, Harness harness) = CreatePayloadVoteHarness();
        await harness.Orchestrator.EnqueueSlotTickAsync(slot, CancellationToken.None);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        SignedAggregateAndProof notHeld = GossipRouterTests.CreateAggregate(slot + 5);
        notHeld.Message!.AggregatorIndex = 8;
        bool queued = harness.Orchestrator.TryQueueAggregateAndProof(notHeld, new GossipVerdict(static _ => true, null))
            & harness.Orchestrator.TryQueueAggregateAndProof(GossipRouterTests.CreateAggregate(slot + 2), GossipVerdict.HeldUntil(slot + 2))
            & harness.Orchestrator.QueueGossipAttestation(new Attestation { Data = new AttestationData { Slot = slot + 1 } });
        List<int> processedAtTicks = [];
        for (ulong tick = slot; tick <= slot + 2; tick++)
        {
            if (tick > slot) await harness.Orchestrator.EnqueueSlotTickAsync(tick, CancellationToken.None);
            await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
            processedAtTicks.Add(harness.Importer.GossipOperations.Count);
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(queued, Is.True);
        Assert.That(processedAtTicks, Is.EqualTo(new[] { 1, 2, 3 }), "the unheld aggregate at once, the attestation at its tick, the held aggregate at its own");
    }

    [Test]
    public async Task Early_local_attestations_remain_bounded_until_their_tick_and_release_the_allowance_afterwards()
    {
        Harness harness = CreateHarness();
        await harness.Orchestrator.EnqueueSlotTickAsync(WallSlot, CancellationToken.None);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        Attestation future = new() { Data = new AttestationData { Slot = WallSlot + 1 } };
        for (int i = 0; i < BeaconSyncOrchestrator.MaxVotesAheadOfTick; i++)
            Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.True);
        Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.False);

        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.False, "processing without a tick cannot free the pending allowance");
        await harness.Orchestrator.EnqueueSlotTickAsync(WallSlot + 1, CancellationToken.None);
        Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.False, "pending votes and votes behind a queued tick share the allowance");
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(BeaconSyncOrchestrator.MaxVotesAheadOfTick));

        future = new Attestation { Data = new AttestationData { Slot = WallSlot + 2 } };
        for (int i = 0; i < BeaconSyncOrchestrator.MaxVotesAheadOfTick; i++)
            Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.True);
        Assert.That(harness.Orchestrator.QueueGossipAttestation(future), Is.False);
    }

    [Test]
    public async Task Payload_attestations_reach_fork_choice_in_order_with_a_slot_tick(
        [Values(1, BeaconSyncOrchestrator.VotesPerPass, BeaconSyncOrchestrator.VotesPerPass + 3)] int votesBeforeTick)
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        int ticksBefore = harness.Importer.Ticks.Count;
        const int votesAfterTick = 2;
        for (ulong validator = 0; validator < (ulong)(votesBeforeTick + votesAfterTick); validator++)
        {
            if (validator == (ulong)votesBeforeTick)
            {
                await harness.Orchestrator.EnqueueSlotTickAsync(slot + 1, CancellationToken.None);
            }

            Assert.That(PtcVote(router, slot, validator), Is.EqualTo(MessageValidity.Ignored), "fixture: the vote is raised");
        }

        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(harness.Importer.Ticks, Has.Count.EqualTo(ticksBefore + 1), "fixture: the tick was processed");
        Assert.That(harness.Importer.TicksAtGossipOperations,
            Is.EqualTo(Enumerable.Repeat(ticksBefore, votesBeforeTick).Concat(Enumerable.Repeat(ticksBefore + 1, votesAfterTick))));
    }

    [Test]
    public async Task Payload_attestation_queued_after_a_skipped_tick_reaches_fork_choice_at_that_tick()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        int ticksBefore = harness.Importer.Ticks.Count;
        await harness.Orchestrator.EnqueueSlotTickAsync(slot + 1, CancellationToken.None);
        Assert.That(PtcVote(router, slot, validatorIndex: 1), Is.EqualTo(MessageValidity.Ignored), "fixture: the vote is raised");
        await harness.Orchestrator.EnqueueSlotTickAsync(slot + 2, CancellationToken.None);

        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(harness.Importer.Ticks.Skip(ticksBefore), Is.EqualTo((ulong[])[slot + 1, slot + 2]), "the skipped tick is applied for its vote, then the newest");
        Assert.That(harness.Importer.TicksAtGossipOperations, Is.EqualTo((int[])[ticksBefore + 1]), "the vote is verified after the skipped tick and before the newest");
    }

    [Test]
    public async Task Votes_stamped_with_a_tick_waiting_on_a_full_work_channel_are_bounded()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        const int earlyVotes = 3;
        for (ulong validator = 0; validator < earlyVotes; validator++)
        {
            PtcVote(router, slot, validator);
        }

        while (harness.Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.SlotTickItem(1)))
        {
        }

        Task pendingTick = harness.Orchestrator.EnqueueSlotTickAsync(slot + 1, CancellationToken.None).AsTask();
        Assert.That(pendingTick.IsCompleted, Is.False, "fixture: the tick waits on the full work channel");

        ulong droppedBefore = Metrics.BeaconChainGossipDropped;
        for (ulong validator = earlyVotes; validator < earlyVotes + BeaconSyncOrchestrator.VoteQueueCapacity; validator++)
        {
            PtcVote(router, slot, validator);
        }

        ulong dropped = Metrics.BeaconChainGossipDropped - droppedBefore;
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await pendingTick.WaitAsync(TimeSpan.FromSeconds(10));
        await DrainQueuedWorkAsync(harness.Orchestrator, CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(dropped, Is.EqualTo((ulong)(BeaconSyncOrchestrator.VoteQueueCapacity - BeaconSyncOrchestrator.MaxVotesAheadOfTick)), "votes past the bound are dropped");
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(earlyVotes + BeaconSyncOrchestrator.MaxVotesAheadOfTick), "the votes queued before the tick and the bounded ones are verified");
    }

    [Test]
    public async Task Payload_attestation_read_in_a_later_pass_still_reaches_fork_choice_at_the_skipped_tick()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        int ticksBefore = harness.Importer.Ticks.Count;
        await harness.Orchestrator.EnqueueSlotTickAsync(slot + 1, CancellationToken.None);
        Assert.That(PtcVote(router, slot, validatorIndex: 1), Is.EqualTo(MessageValidity.Ignored), "fixture: the vote is raised");
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await harness.Orchestrator.EnqueueSlotTickAsync(slot + 2, cancelled.Token), "fixture: the newer tick is stamped but never queued");

        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(harness.Importer.Ticks.Skip(ticksBefore), Is.EqualTo((ulong[])[slot + 1]), "the skipped tick is applied for its vote");
        Assert.That(harness.Importer.TicksAtGossipOperations, Is.EqualTo((int[])[ticksBefore + 1]), "the vote is verified after that tick");
    }

    [Test]
    public async Task Votes_stamped_with_a_tick_do_not_use_up_the_bound_once_read_or_refused()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        ulong validator = 0;
        ulong nextTick = WallSlot + 1;

        async Task DrainAsync()
        {
            for (int pass = 0; pass < 2 + BeaconSyncOrchestrator.VoteQueueCapacity / BeaconSyncOrchestrator.VotesPerPass; pass++)
            {
                await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
            }
        }

        await harness.Orchestrator.EnqueueSlotTickAsync(nextTick++, CancellationToken.None);
        for (int i = 0; i < 5; i++)
        {
            PtcVote(router, slot, validator++);
        }

        await DrainAsync();

        for (int i = 0; i < BeaconSyncOrchestrator.VoteQueueCapacity; i++)
        {
            PtcVote(router, slot, validator++);
        }

        await harness.Orchestrator.EnqueueSlotTickAsync(nextTick++, CancellationToken.None);
        for (int i = 0; i < 10; i++)
        {
            PtcVote(router, slot, validator++);
        }

        await DrainAsync();

        await harness.Orchestrator.EnqueueSlotTickAsync(nextTick++, CancellationToken.None);
        ulong droppedBefore = Metrics.BeaconChainGossipDropped;
        for (int i = 0; i < BeaconSyncOrchestrator.MaxVotesAheadOfTick; i++)
        {
            PtcVote(router, slot, validator++);
        }

        Assert.That(Metrics.BeaconChainGossipDropped - droppedBefore, Is.Zero, "a full allowance of votes still fits behind a queued tick");
    }

    [Test]
    public async Task Payload_attestation_arriving_during_a_pass_wakes_the_worker()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Router.Seen().RequiresPtc = true;
        harness.Importer.OnTick = _ => PtcVote(router, slot, validatorIndex: 7, payloadPresent: true);

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task worker = harness.Orchestrator.RunWorkerAsync(cts.Token);
        await harness.Orchestrator.EnqueueSlotTickAsync(WallSlot + 1, CancellationToken.None);
        while (harness.Importer.GossipOperations.Count == 0 && !cts.IsCancellationRequested)
        {
            await Task.Delay(10);
        }

        int votesVerified = harness.Importer.GossipOperations.Count;
        await cts.CancelAsync();
        Assert.That(async () => await worker, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(votesVerified, Is.EqualTo(1), "the vote queued during the pass is verified without other traffic");
    }

    [Test]
    public async Task Gossip_votes_past_the_vote_channel_capacity_are_counted_as_dropped()
    {
        (ulong slot, GossipRouter router, Harness harness) = CreatePayloadVoteHarness();
        harness.Importer.AcceptsGossipOperations = false;
        harness.Router.Seen().RequiresPtc = true;
        const int overflow = 10;

        ulong droppedBefore = Metrics.BeaconChainGossipDropped;
        for (ulong validator = 0; validator < BeaconSyncOrchestrator.VoteQueueCapacity + overflow; validator++)
        {
            PtcVote(router, slot, validator);
        }

        ulong dropped = Metrics.BeaconChainGossipDropped - droppedBefore;
        for (int pass = 0; pass < BeaconSyncOrchestrator.VoteQueueCapacity / BeaconSyncOrchestrator.VotesPerPass + 2; pass++)
        {
            await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(dropped, Is.EqualTo((ulong)overflow));
        Assert.That(harness.Importer.GossipOperations, Has.Count.EqualTo(BeaconSyncOrchestrator.VoteQueueCapacity));
    }

    // These tests are about queueing, so every validator index is a member of the slot's PTC; membership is covered with the router.
    private static readonly ulong[] EveryValidator = [.. Enumerable.Range(0, 1 << 16).Select(static i => (ulong)i)];
    private static readonly ConditionalWeakTable<GossipRouter, HashSet<ulong>> SlotsWithPtc = [];

    private static MessageValidity PtcVote(GossipRouter router, ulong slot, ulong validatorIndex, bool payloadPresent = true, byte signatureSeed = 0, PeerId? source = null)
    {
        HashSet<ulong> slots = SlotsWithPtc.GetOrCreateValue(router);
        lock (slots)
        {
            if (slots.Add(slot))
            {
                router.Seen().SetPtc(slot, EveryValidator);
            }
        }

        return router.Handle(GossipTopics.PayloadAttestationMessage, gloasTopic: true, Snappy.CompressToArray(PayloadAttestationMessage.Encode(new PayloadAttestationMessage
        {
            ValidatorIndex = validatorIndex,
            Data = new PayloadAttestationData { BeaconBlockRoot = Hash256.Zero, Slot = slot, PayloadPresent = payloadPresent },
            Signature = new BlsSignature([.. Enumerable.Repeat(signatureSeed, BlsSignature.Length)]),
        })), GossipVerdict.None, source);
    }

    [Test]
    public async Task Head_step_tells_the_router_the_ptc_so_only_members_reach_fork_choice()
    {
        ulong slot = FirstGloasSlot + 1;
        GossipRouter router = BeaconTestServices.CreateGossipRouter(Sepolia, new SlotClock(Sepolia, new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(Sepolia.GenesisTime + slot * Sepolia.SecondsPerSlot + 9))),
            BeaconTestServices.CreateStoreHolding(Sepolia, Hash256.Zero, slot));
        Harness harness = CreateHarness(wallSlot: slot, router: router);
        harness.Importer.Ptc = _ => [7];
        harness.Router.Seen().RequiresPtc = true;
        MessageValidity beforeHeadStep = PtcVoteWithoutPtc(router, slot, validatorIndex: 7);

        await harness.Orchestrator.RunHeadStepAsync(CancellationToken.None);
        MessageValidity member = PtcVoteWithoutPtc(router, slot, validatorIndex: 7, signatureSeed: 1);
        MessageValidity nonMember = PtcVoteWithoutPtc(router, slot, validatorIndex: 8, signatureSeed: 1);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((beforeHeadStep, member, nonMember), Is.EqualTo((MessageValidity.Ignored, MessageValidity.Ignored, MessageValidity.Rejected)));
        Assert.That(harness.Importer.GossipOperations.Cast<PayloadAttestationMessage>().Select(static vote => vote.ValidatorIndex), Is.EqualTo(new ulong[] { 7 }), "only the member, after the head step");
    }

    [TestCase(-1, 100L, TestName = "head step tells the router the previous slot's committee")]
    [TestCase(0, 6000L, TestName = "head step tells the router the wall slot's committee")]
    [TestCase(1, 11700L, TestName = "head step tells the router the next slot's committee")]
    public async Task Head_step_tells_the_router_the_committee_of_the_slots_a_vote_can_name(int slotOffset, long millisecondsIntoWallSlot)
    {
        ulong wallSlot = FirstGloasSlot + 2;
        ulong slot = (ulong)((long)wallSlot + slotOffset);
        GossipRouter router = BeaconTestServices.CreateGossipRouter(Sepolia, new SlotClock(Sepolia, new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(Sepolia.GenesisTime + wallSlot * Sepolia.SecondsPerSlot).AddMilliseconds(millisecondsIntoWallSlot))),
            BeaconTestServices.CreateStoreHolding(Sepolia, Hash256.Zero, slot));
        Harness harness = CreateHarness(wallSlot: wallSlot, router: router);
        harness.Importer.Ptc = committeeSlot => [committeeSlot];
        harness.Router.Seen().RequiresPtc = true;

        await harness.Orchestrator.RunHeadStepAsync(CancellationToken.None);
        MessageValidity member = PtcVoteWithoutPtc(router, slot, validatorIndex: slot);
        MessageValidity nonMember = PtcVoteWithoutPtc(router, slot, validatorIndex: slot + 1);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((member, nonMember), Is.EqualTo((MessageValidity.Ignored, MessageValidity.Rejected)), "a known committee separates the member from the rest");
        Assert.That(harness.Importer.GossipOperations.Cast<PayloadAttestationMessage>().Select(static vote => vote.ValidatorIndex), Is.EqualTo(new[] { slot }));
    }

    [Test]
    public async Task Head_step_that_cannot_read_the_committee_leaves_the_votes_ignored()
    {
        ulong slot = FirstGloasSlot + 1;
        GossipRouter router = BeaconTestServices.CreateGossipRouter(Sepolia, new SlotClock(Sepolia, new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(Sepolia.GenesisTime + slot * Sepolia.SecondsPerSlot + 9))),
            BeaconTestServices.CreateStoreHolding(Sepolia, Hash256.Zero, slot));
        Harness harness = CreateHarness(wallSlot: slot, router: router);
        harness.Importer.Ptc = _ => null;
        harness.Router.Seen().RequiresPtc = true;

        await harness.Orchestrator.RunHeadStepAsync(CancellationToken.None);
        MessageValidity vote = PtcVoteWithoutPtc(router, slot, validatorIndex: 7);
        await harness.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        Assert.That((vote, harness.Importer.GossipOperations.Count), Is.EqualTo((MessageValidity.Ignored, 0)));
    }

    private static PeerId NewPeer() => new Identity(privateKey: null, Nethermind.Libp2p.Core.Dto.KeyType.Secp256K1).PeerId;

    private static (ulong Slot, GossipRouter Router, Harness Harness) CreatePayloadVoteHarness()
    {
        ulong slot = FirstGloasSlot + 1;
        // Attester slashings are one of the kinds of vote queued.
        BeaconChainSpec spec = Sepolia with { EnforceEip8560 = false };
        GossipRouter router = BeaconTestServices.CreateGossipRouter(spec, new SlotClock(spec, new ManualTimestamper(DateTime.UnixEpoch.AddSeconds(spec.GenesisTime + slot * spec.SecondsPerSlot + 9))),
            BeaconTestServices.CreateStoreHolding(spec, Hash256.Zero, slot));
        return (slot, router, CreateHarness(wallSlot: slot, router: router));
    }

    private static MessageValidity PtcVoteWithoutPtc(GossipRouter router, ulong slot, ulong validatorIndex, byte signatureSeed = 0) =>
        router.Handle(GossipTopics.PayloadAttestationMessage, gloasTopic: true, Snappy.CompressToArray(PayloadAttestationMessage.Encode(new PayloadAttestationMessage
        {
            ValidatorIndex = validatorIndex,
            Data = new PayloadAttestationData { BeaconBlockRoot = Hash256.Zero, Slot = slot, PayloadPresent = true },
            Signature = new BlsSignature([.. Enumerable.Repeat(signatureSeed, BlsSignature.Length)]),
        })));
}
