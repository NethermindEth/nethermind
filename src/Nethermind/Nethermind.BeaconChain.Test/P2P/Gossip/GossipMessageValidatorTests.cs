// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Google.Protobuf;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Libp2p.Protocols.Pubsub.Dto;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.SszRest;
using Snappier;
using static Nethermind.BeaconChain.Test.Types.SignedBeaconBlockBuilders;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

public class GossipMessageValidatorTests
{
    private static readonly ulong WallSlot = FirstGloasSlot + 1;
    private static readonly ulong FuluSlot = FirstGloasSlot - 1;
    private static readonly ulong FinalizedEpoch = Sepolia.GloasForkEpoch - 2;
    private static readonly ForkDigest GloasDigest = ForkDigest.Compute(Sepolia, Sepolia.GloasForkEpoch);
    private const long MaximumGossipClockDisparityMs = GossipRouter.MaximumGossipClockDisparityMs;
    private static readonly ForkDigest FuluDigest = ForkDigest.Compute(Sepolia, Sepolia.GloasForkEpoch - 1);

    private static IEnumerable<TestCaseData> Cases()
    {
        byte[] validBlock = Encode(GloasBlock());

        yield return Case("unparseable topic", "/eth2/beacon_block", validBlock, MessageValidity.Rejected, null, GossipDropReason.UnknownTopic);
        yield return Case("topic whose prefix and suffix overlap", "/eth2/ssz_snappy", validBlock, MessageValidity.Rejected, null, GossipDropReason.UnknownTopic);
        yield return Case("unknown eth2 topic name", Topic(GloasDigest, "beacon_blocks"), validBlock, MessageValidity.Rejected, null, GossipDropReason.UnknownTopic);
        yield return Case("eth2 topic this node does not subscribe", Topic(GloasDigest, GossipTopics.VoluntaryExit),
            Compress(SignedVoluntaryExit.Encode(new SignedVoluntaryExit { Message = new VoluntaryExit { Epoch = 1, ValidatorIndex = 2 } })), MessageValidity.Ignored, null, GossipDropReason.UnknownTopic);
        yield return Case("digest outside the transition window", Topic(ForkDigest.Compute(Sepolia, 0), GossipTopics.BeaconBlock), validBlock, MessageValidity.Ignored, null, GossipDropReason.UnknownTopic);
        yield return Case("Gloas-only topic on a Fulu digest", Topic(FuluDigest, GossipTopics.ExecutionPayload), Encode(Envelope()), MessageValidity.Ignored, null, GossipDropReason.UnknownTopic);
        yield return Case("invalid snappy", Topic(GloasDigest, GossipTopics.BeaconBlock), [0xff, 0xff, 0xff, 0xff], MessageValidity.Rejected, null, GossipDropReason.InvalidSnappy);
        yield return Case("Gloas aggregate one byte over its size bound", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Compress(new byte[16830]), MessageValidity.Rejected, null, GossipDropReason.Oversized);
        yield return Case("Gloas aggregate at its size bound reaches decoding", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Compress(new byte[16829]), MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);
        yield return Case("Gloas attester slashing one byte over its size bound", Topic(GloasDigest, GossipTopics.AttesterSlashing), Compress(new byte[2097617]), MessageValidity.Rejected, null, GossipDropReason.Oversized);
        yield return Case("Fulu block on a Gloas topic is the wrong type", Topic(GloasDigest, GossipTopics.BeaconBlock), Compress(SignedBeaconBlock.Encode(CreateMinimalBlock(FuluSlot))), MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);

        yield return Case("Gloas block is consumed", Topic(GloasDigest, GossipTopics.BeaconBlock), validBlock, MessageValidity.Ignored, typeof(ForkedSignedBeaconBlock.OfGloas), null);
        yield return Case("Gloas block over a body operation limit", Topic(GloasDigest, GossipTopics.BeaconBlock),
            Encode(GloasBlock(mutate: static b => b.Message!.Body!.VoluntaryExits = [.. Enumerable.Range(0, Presets.MaxVoluntaryExits + 1).Select(static i => Exit((ulong)i))])),
            MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);
        yield return Case("Gloas block over a parent execution request limit", Topic(GloasDigest, GossipTopics.BeaconBlock),
            Encode(GloasBlock(mutate: static b => b.Message!.Body!.ParentExecutionRequests = RequestsOverLimit())),
            MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);
        yield return Case("Gloas block two slots ahead", Topic(GloasDigest, GossipTopics.BeaconBlock), Encode(GloasBlock(WallSlot + 2)), MessageValidity.Ignored, null, GossipDropReason.FutureSlot);
        yield return Case("block over a limit fails to decode before the future slot IGNORE", Topic(GloasDigest, GossipTopics.BeaconBlock),
            Encode(GloasBlock(WallSlot + 2, static b => b.Message!.Body!.ParentExecutionRequests = RequestsOverLimit())),
            MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);
        yield return Case("block at the finalized start slot", Topic(FuluDigest, GossipTopics.BeaconBlock),
            Compress(SignedBeaconBlock.Encode(CreateMinimalBlock(FinalizedEpoch * Sepolia.SlotsPerEpoch))), MessageValidity.Ignored, null, GossipDropReason.BeforeFinalized);
        yield return Case("Gloas blob count over the limit", Topic(GloasDigest, GossipTopics.BeaconBlock),
            Encode(GloasBlock(mutate: static b => b.Message!.Body!.SignedExecutionPayloadBid!.Message!.BlobKzgCommitments = Commitments(100))),
            MessageValidity.Ignored, typeof(ForkedSignedBeaconBlock.OfGloas), null);
        yield return Case("bid parent root mismatch waits for parent validation", Topic(GloasDigest, GossipTopics.BeaconBlock),
            Encode(GloasBlock(mutate: static b => b.Message!.Body!.SignedExecutionPayloadBid!.Message!.ParentBlockRoot = Keccak.OfAnEmptyString)),
            MessageValidity.Ignored, typeof(ForkedSignedBeaconBlock.OfGloas), null);
        yield return Case("Gloas-shaped block at a Fulu slot only drops", Topic(GloasDigest, GossipTopics.BeaconBlock), Encode(GloasBlock(FuluSlot)), MessageValidity.Ignored, null, GossipDropReason.InvalidField);
        yield return Case("Fulu block is consumed", Topic(FuluDigest, GossipTopics.BeaconBlock), Encode(FuluBlock(blobs: 0)), MessageValidity.Ignored, typeof(ForkedSignedBeaconBlock.OfFulu), null);
        yield return Case("Fulu blob count over the limit", Topic(FuluDigest, GossipTopics.BeaconBlock), Encode(FuluBlock(blobs: 100)), MessageValidity.Ignored, typeof(ForkedSignedBeaconBlock.OfFulu), null);

        yield return Case("Gloas aggregate is consumed", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate()), MessageValidity.Ignored, typeof(SignedAggregateAndProofGloas), null);
        yield return Case("Gloas aggregate voting payload present is consumed", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(index: 1)), MessageValidity.Ignored, typeof(SignedAggregateAndProofGloas), null);
        yield return Case("Gloas aggregate with data index 2", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(index: 2)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("Gloas aggregate naming two committees", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(committees: 2)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("Gloas aggregate naming no committee", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(committees: 0)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("aggregate from two epochs ago", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(slot: FirstGloasSlot - 2 * Sepolia.SlotsPerEpoch)), MessageValidity.Ignored, null, GossipDropReason.StaleSlot);
        yield return Case("aggregate target epoch mismatch", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(targetEpoch: 1)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("aggregate without participants", Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(participants: 0)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("Fulu aggregate is consumed", Topic(FuluDigest, GossipTopics.BeaconAggregateAndProof), Encode(FuluAggregate(index: 0)), MessageValidity.Ignored, typeof(SignedAggregateAndProof), null);
        yield return Case("Fulu aggregate with data index 1", Topic(FuluDigest, GossipTopics.BeaconAggregateAndProof), Encode(FuluAggregate(index: 1)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);

        yield return Case("Gloas attester slashing is ignored under EIP-8560", Topic(GloasDigest, GossipTopics.AttesterSlashing), Encode(GloasSlashing([1, 2], [2, 3], secondSource: 2, secondTarget: 3)), MessageValidity.Ignored, null, GossipDropReason.AttesterSlashingsDisabled);
        yield return Case("Fulu attester slashing is ignored under EIP-8560", Topic(FuluDigest, GossipTopics.AttesterSlashing), Encode(FuluSlashing([1, 2], [2, 3], secondSource: 2, secondTarget: 3)), MessageValidity.Ignored, null, GossipDropReason.AttesterSlashingsDisabled);
        yield return Case("EIP-8560 IGNORE precedes the non-slashable data REJECT", Topic(GloasDigest, GossipTopics.AttesterSlashing), Encode(GloasSlashing([1, 2], [2, 3], secondSource: 5, secondTarget: 6)), MessageValidity.Ignored, null, GossipDropReason.AttesterSlashingsDisabled);

        yield return Case("execution payload envelope is consumed", Topic(GloasDigest, GossipTopics.ExecutionPayload), Encode(Envelope()), MessageValidity.Ignored, typeof(SignedExecutionPayloadEnvelope), null);
        yield return Case("envelope over an execution request limit", Topic(GloasDigest, GossipTopics.ExecutionPayload), Encode(Envelope(requests: RequestsOverLimit())), MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);
        yield return Case("envelope for a pre-Gloas slot only drops", Topic(GloasDigest, GossipTopics.ExecutionPayload), Encode(Envelope(slot: FuluSlot)), MessageValidity.Ignored, null, GossipDropReason.InvalidField);
        yield return Case("envelope over the withdrawal limit", Topic(GloasDigest, GossipTopics.ExecutionPayload),
            Encode(Envelope(withdrawals: Presets.MaxWithdrawalsPerPayload + 1)), MessageValidity.Rejected, null, GossipDropReason.InvalidSsz);

        yield return Case("payload attestation message is consumed", Topic(GloasDigest, GossipTopics.PayloadAttestationMessage), Encode(PtcVote(WallSlot)), MessageValidity.Ignored, typeof(PayloadAttestationMessage), null);
        yield return Case("payload attestation message on a Fulu digest", Topic(FuluDigest, GossipTopics.PayloadAttestationMessage), Encode(PtcVote(FuluSlot)), MessageValidity.Ignored, null, GossipDropReason.UnknownTopic);
        yield return Case("payload attestation message for a pre-Gloas slot", Topic(GloasDigest, GossipTopics.PayloadAttestationMessage), Encode(PtcVote(FuluSlot)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);

        yield return Case("attestation subnet past the last one", Topic(FuluDigest, "beacon_attestation_64"), validBlock, MessageValidity.Rejected, null, GossipDropReason.UnknownTopic);
        yield return Case("attestation on a subnet this node has not joined", Topic(FuluDigest, GossipTopics.BeaconAttestationTopicNames[3]), validBlock, MessageValidity.Ignored, null, GossipDropReason.UnjoinedSubnet);
        yield return Case("attestation on a Gloas digest", Topic(GloasDigest, GossipTopics.BeaconAttestationTopicNames[3]), validBlock, MessageValidity.Ignored, null, GossipDropReason.UnjoinedSubnet);

        yield return Case("sync committee subnet past the last one", Topic(FuluDigest, "sync_committee_4"), validBlock, MessageValidity.Rejected, null, GossipDropReason.UnknownTopic);
        yield return Case("sync committee message on a subnet this node has not joined", Topic(FuluDigest, GossipTopics.SyncCommitteeTopicNames[1]), validBlock, MessageValidity.Ignored, null, GossipDropReason.UnjoinedSubnet);
        yield return Case("contribution while no sync committee subnet is joined", Topic(FuluDigest, GossipTopics.SyncCommitteeContributionAndProof), validBlock, MessageValidity.Ignored, null, GossipDropReason.UnjoinedSubnet);
        yield return Case("contribution on a Gloas digest", Topic(GloasDigest, GossipTopics.SyncCommitteeContributionAndProof), validBlock, MessageValidity.Ignored, null, GossipDropReason.UnjoinedSubnet);
    }

    private static IEnumerable<TestCaseData> EnabledAttesterSlashingCases()
    {
        yield return Case("Gloas attester slashing is consumed", Topic(GloasDigest, GossipTopics.AttesterSlashing), Encode(GloasSlashing([1, 2], [2, 3], secondSource: 2, secondTarget: 3)), MessageValidity.Ignored, typeof(AttesterSlashingGloas), null);
        yield return Case("attester slashing of non-slashable data", Topic(GloasDigest, GossipTopics.AttesterSlashing), Encode(GloasSlashing([1, 2], [2, 3], secondSource: 5, secondTarget: 6)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("attester slashing with no common index", Topic(GloasDigest, GossipTopics.AttesterSlashing), Encode(GloasSlashing([1, 2], [3, 4], secondSource: 2, secondTarget: 3)), MessageValidity.Ignored, null, GossipDropReason.InvalidField);
        yield return Case("no common index is dropped whatever the attestation data", Topic(GloasDigest, GossipTopics.AttesterSlashing), Encode(GloasSlashing([1, 2], [3, 4], secondSource: 5, secondTarget: 6)), MessageValidity.Ignored, null, GossipDropReason.InvalidField);
        yield return Case("Fulu attester slashing is consumed", Topic(FuluDigest, GossipTopics.AttesterSlashing), Encode(FuluSlashing([1, 2], [2, 3], secondSource: 2, secondTarget: 3)), MessageValidity.Ignored, typeof(AttesterSlashing), null);
        yield return Case("Fulu attester slashing of non-slashable data", Topic(FuluDigest, GossipTopics.AttesterSlashing), Encode(FuluSlashing([1, 2], [2, 3], secondSource: 5, secondTarget: 6)), MessageValidity.Rejected, null, GossipDropReason.InvalidField);
        yield return Case("Fulu attester slashing with no common index", Topic(FuluDigest, GossipTopics.AttesterSlashing), Encode(FuluSlashing([1, 2], [3, 4], secondSource: 5, secondTarget: 6)), MessageValidity.Ignored, null, GossipDropReason.InvalidField);
    }

    [TestCaseSource(nameof(EnabledAttesterSlashingCases))]
    public void Attester_slashing_follows_the_phase0_rules_when_EIP_8560_is_not_enforced(string topic, byte[] data, MessageValidity expected, Type? consumedAs, GossipDropReason? reason) =>
        AssertVerdict(Create(spec: Sepolia with { EnforceEip8560 = false }), topic, data, expected, consumedAs, reason);

    // gloas p2p attester_slashing: [IGNORE] once !is_future_epoch(GLOAS_FORK_EPOCH), which allows MAXIMUM_GOSSIP_CLOCK_DISPARITY.
    [TestCase(MaximumGossipClockDisparityMs + 1, true)]
    [TestCase(MaximumGossipClockDisparityMs, false)]
    [TestCase(0, false)]
    public void Fulu_attester_slashing_is_consumed_until_the_clock_disparity_before_the_Gloas_fork(long msBeforeFork, bool consumed) =>
        AssertVerdict(Create(new ManualTimestamper(SlotStart(FirstGloasSlot).AddMilliseconds(-msBeforeFork))), Topic(FuluDigest, GossipTopics.AttesterSlashing),
            Encode(FuluSlashing([1, 2], [2, 3], secondSource: 2, secondTarget: 3)), MessageValidity.Ignored,
            consumed ? typeof(AttesterSlashing) : null, consumed ? null : GossipDropReason.AttesterSlashingsDisabled);

    // The last Fulu slot starts between the handler's two clock reads: at both instants the latest slot is a Fulu slot, so the slashing passes.
    [Test]
    public void Fulu_attester_slashing_is_not_ignored_when_the_last_Fulu_slot_starts_between_clock_reads()
    {
        DateTime lastFuluSlotStart = SlotStart(FirstGloasSlot - 1);
        SlotClock clock = new(Sepolia, new SteppingTimestamper(lastFuluSlotStart.AddMilliseconds(-1), lastFuluSlotStart));
        IGossipMessageHandler<AttesterSlashing> handler = new AttesterSlashingGossipHandler(Sepolia, clock,
            new GossipSeen(new SlotClock(Sepolia, new ManualTimestamper(lastFuluSlotStart))), new Lazy<IGossipConsumer>(static () => null!));

        Assert.That(handler.Check(FuluSlashing([1, 2], [2, 3], secondSource: 2, secondTarget: 3), null), Is.Null);
    }

    /// <summary>Returns each given time for one read, then keeps the last.</summary>
    private sealed class SteppingTimestamper(params DateTime[] times) : ITimestamper
    {
        private int _reads;

        public DateTime UtcNow => times[Math.Min(_reads++, times.Length - 1)];
    }

    /// <summary>
    /// gloas/p2p-interface.md execution_payload: [IGNORE] an envelope whose block has not been seen, which MAY be queued; it still reaches
    /// the import pipeline, but its block-dependent rules did not run, so its verdict is given at once and never becomes an accept.
    /// </summary>
    [Test]
    public void Envelope_for_a_block_not_held_is_ignored_at_once_and_still_consumed()
    {
        (GossipMessageValidator validator, _, List<object> raised) = Create();
        List<MessageValidity> given = [];
        GossipVerdict verdict = new(validity => { given.Add(validity); return true; }, null);

        MessageValidity validity = validator.Validate(Message(Topic(GloasDigest, GossipTopics.ExecutionPayload), Encode(Envelope())), verdict);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((validity, given.SingleOrDefault()), Is.EqualTo((MessageValidity.Ignored, MessageValidity.Ignored)));
        Assert.That(raised, Has.Count.EqualTo(1), "the envelope still reaches the import pipeline");
    }

    [Test]
    public void Metrics_concurrent_gossip_drops_preserve_every_increment()
    {
        (_, GossipRouter router, _) = Create();
        ulong before = Metrics.BeaconChainGossipDropped;
        Parallel.For(0, 100_000, _ => router.Drop("unhandled", GossipDropReason.UnknownTopic));
        Assert.That(Metrics.BeaconChainGossipDropped, Is.EqualTo(before + 100_000));
    }

    [TestCaseSource(nameof(Cases))]
    public void Metrics_verdict_and_consumption_follow_the_gossip_rules(string topic, byte[] data, MessageValidity expected, Type? consumedAs, GossipDropReason? reason)
    {
        string label = GossipTopics.TryParse(topic, out _, out string? name)
            && (Array.IndexOf(GossipTopics.SubscribedTopicNames, name) >= 0 || Array.IndexOf(GossipTopics.GloasTopicNames, name) >= 0 || Array.IndexOf(GossipTopics.BeaconAttestationTopicNames, name) >= 0
                || Array.IndexOf(GossipTopics.SyncCommitteeTopicNames, name) >= 0 || name == GossipTopics.SyncCommitteeContributionAndProof)
            ? name! : "unhandled";
        StringLabel key = new(label);
        long before = Metrics.BeaconChainGossipReceivedByTopic.GetValueOrDefault(key);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        AssertVerdict(Create(), topic, data, expected, consumedAs, reason);
        Assert.That(Metrics.BeaconChainGossipReceivedByTopic.GetValueOrDefault(key), Is.EqualTo(before + 1));
    }

    private static void AssertVerdict((GossipMessageValidator Validator, GossipRouter Router, List<object> Raised) services, string topic, byte[] data,
        MessageValidity expected, Type? consumedAs, GossipDropReason? reason)
    {
        (GossipMessageValidator validator, GossipRouter router, List<object> raised) = services;
        MessageValidity validity = validator.Validate(Message(topic, data), GossipVerdict.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(expected), "validity");
        Assert.That(raised.Select(static e => e.GetType()), consumedAs is null ? Is.Empty : Is.EqualTo(new[] { consumedAs }), "typed event");
        Assert.That(Enum.GetValues<GossipDropReason>().Select(router.GetDropCount).Sum(), Is.EqualTo(reason is null ? 0 : 1), "one drop at most");
        if (reason is { } expectedReason)
        {
            Assert.That(router.GetDropCount(expectedReason), Is.EqualTo(1), "drop reason");
        }
    }

    [Test]
    public void Metrics_subnet_topic_labels_use_the_canonical_subnet([Values("beacon_attestation_5", "beacon_attestation_63", "sync_committee_3")] string canonicalName, [Values("0", "000000")] string zeros, [Values] bool digestInEffect)
    {
        (GossipMessageValidator validator, _, _) = Create();
        string name = canonicalName.Insert(canonicalName.LastIndexOf('_') + 1, zeros);
        StringLabel canonical = new(canonicalName);
        StringLabel supplied = new(name);
        GossipRejectKey canonicalDrop = new(canonicalName, GossipDropReason.UnknownTopic);
        GossipRejectKey suppliedDrop = new(name, GossipDropReason.UnknownTopic);
        long before = Metrics.BeaconChainGossipReceivedByTopic.GetValueOrDefault(canonical);
        long suppliedBefore = Metrics.BeaconChainGossipReceivedByTopic.GetValueOrDefault(supplied);
        long dropsBefore = Metrics.BeaconChainGossipRejectedByTopic.GetValueOrDefault(canonicalDrop);
        long suppliedDropsBefore = Metrics.BeaconChainGossipRejectedByTopic.GetValueOrDefault(suppliedDrop);

        // A digest outside the transition window is dropped by the validator itself, under the label it counted the message with.
        validator.Validate(Message(Topic(digestInEffect ? FuluDigest : ForkDigest.Compute(Sepolia, 0), name), []), GossipVerdict.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(Metrics.BeaconChainGossipReceivedByTopic.GetValueOrDefault(canonical), Is.EqualTo(before + 1));
        Assert.That(Metrics.BeaconChainGossipReceivedByTopic.GetValueOrDefault(supplied), Is.EqualTo(suppliedBefore));
        Assert.That(Metrics.BeaconChainGossipRejectedByTopic.GetValueOrDefault(canonicalDrop), Is.EqualTo(dropsBefore + (digestInEffect ? 0 : 1)));
        Assert.That(Metrics.BeaconChainGossipRejectedByTopic.GetValueOrDefault(suppliedDrop), Is.EqualTo(suppliedDropsBefore));
    }

    // altair p2p "Transitioning the gossip": a digest is handled from one epoch before it takes effect until two epochs after its last epoch.
    [TestCase(-1, true, MessageValidity.Rejected, GossipDropReason.InvalidSnappy, TestName = "next-fork digest one epoch before it takes effect")]
    [TestCase(-2, true, MessageValidity.Ignored, GossipDropReason.UnknownTopic, TestName = "next-fork digest two epochs before it takes effect")]
    [TestCase(1, false, MessageValidity.Rejected, GossipDropReason.InvalidSnappy, TestName = "previous-fork digest two epochs after its last epoch")]
    [TestCase(2, false, MessageValidity.Ignored, GossipDropReason.UnknownTopic, TestName = "previous-fork digest three epochs after its last epoch")]
    public void Digest_is_handled_only_inside_the_fork_transition_window(int wallEpochFromGloas, bool gloasDigest, MessageValidity expected, GossipDropReason reason)
    {
        ulong wallEpoch = (ulong)((long)Sepolia.GloasForkEpoch + wallEpochFromGloas);
        (GossipMessageValidator validator, GossipRouter router, List<object> _) = Create(new ManualTimestamper(SlotStart(wallEpoch * Sepolia.SlotsPerEpoch).AddSeconds(6)));

        MessageValidity validity = validator.Validate(Message(Topic(gloasDigest ? GloasDigest : FuluDigest, GossipTopics.BeaconBlock), [0xff, 0xff, 0xff, 0xff]), GossipVerdict.None);

        Assert.That((validity, router.GetDropCount(reason)), Is.EqualTo((expected, 1L)), "an invalid snappy payload is Rejected only on a handled digest");
    }

    // deneb p2p is_current_or_previous_epoch: an aggregate two epochs old stays in range until the disparity past the epoch start.
    [TestCase(0, true)]
    [TestCase(MaximumGossipClockDisparityMs, true)]
    [TestCase(MaximumGossipClockDisparityMs + 1, false)]
    public void Aggregate_two_epochs_old_is_handled_within_the_clock_disparity_of_the_epoch_start(long msIntoEpoch, bool consumed)
    {
        ulong wallEpoch = Sepolia.GloasForkEpoch + 2;
        (GossipMessageValidator validator, GossipRouter router, List<object> raised) = Create(new ManualTimestamper(SlotStart(wallEpoch * Sepolia.SlotsPerEpoch).AddMilliseconds(msIntoEpoch)));

        validator.Validate(Message(Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(GloasAggregate(slot: FirstGloasSlot + 3))), GossipVerdict.None);

        Assert.That((raised.Count, router.GetDropCount(GossipDropReason.StaleSlot)), Is.EqualTo(consumed ? (1, 0L) : (0, 1L)));
    }

    [Test]
    public void Block_is_ignored_once_its_slot_and_proposer_have_a_block_with_a_valid_signature()
    {
        (GossipMessageValidator validator, GossipRouter router, List<object> raised) = Create();
        router.Seen().MarkProposalSeen(WallSlot, GloasBlock().Message!.ProposerIndex);

        MessageValidity validity = validator.Validate(Message(Topic(GloasDigest, GossipTopics.BeaconBlock), Encode(GloasBlock())), GossipVerdict.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(raised, Is.Empty, "the block is dropped, not consumed");
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(1));
    }

    public enum SeenAggregateCase
    {
        NothingSeen,
        SameBits,
        SubsetOfSeenBits,
        StrictSupersetOfSeenBits,
        IncomparableBits,
        OtherCommittee,
        SameAggregatorOtherData,
    }

    // p2p-interface.md beacon_aggregate_and_proof: IGNORE bits a valid aggregate for the same data and committee
    // already covers, and a second aggregate from one aggregator for its target epoch.
    [TestCase(SeenAggregateCase.NothingSeen, false)]
    [TestCase(SeenAggregateCase.SameBits, true)]
    [TestCase(SeenAggregateCase.SubsetOfSeenBits, true)]
    [TestCase(SeenAggregateCase.StrictSupersetOfSeenBits, false)]
    [TestCase(SeenAggregateCase.IncomparableBits, false)]
    [TestCase(SeenAggregateCase.OtherCommittee, false)]
    [TestCase(SeenAggregateCase.SameAggregatorOtherData, true)]
    public void Aggregate_covered_by_a_valid_one_is_ignored(SeenAggregateCase seenCase, bool ignored)
    {
        (GossipMessageValidator validator, GossipRouter router, List<object> raised) = Create();
        AttestationGloas seen = GloasAggregate(participants: 2).Message!.Aggregate!;
        if (seenCase != SeenAggregateCase.NothingSeen)
        {
            router.Seen().MarkAggregateSeen(seen.Data!, seen.CommitteeBits!, seen.AggregationBits!, aggregatorIndex: 7);
        }

        SignedAggregateAndProofGloas candidate = GloasAggregate(participants: seenCase switch
        {
            SeenAggregateCase.SameBits => 2,
            SeenAggregateCase.StrictSupersetOfSeenBits or SeenAggregateCase.SameAggregatorOtherData => 3,
            _ => 1,
        });
        AttestationGloas aggregate = candidate.Message!.Aggregate!;
        candidate.Message.AggregatorIndex = seenCase == SeenAggregateCase.SameAggregatorOtherData ? 7UL : 8UL;
        switch (seenCase)
        {
            case SeenAggregateCase.IncomparableBits:
                aggregate.AggregationBits = new BitArray(8) { [2] = true };
                break;
            case SeenAggregateCase.OtherCommittee:
                aggregate.CommitteeBits = new BitArray(64) { [1] = true };
                break;
            case SeenAggregateCase.SameAggregatorOtherData:
                aggregate.Data!.BeaconBlockRoot = Keccak.Compute("another head vote");
                break;
        }

        MessageValidity validity = validator.Validate(Message(Topic(GloasDigest, GossipTopics.BeaconAggregateAndProof), Encode(candidate)), GossipVerdict.None);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(validity, Is.EqualTo(MessageValidity.Ignored));
        Assert.That(raised, Has.Count.EqualTo(ignored ? 0 : 1));
        Assert.That(router.GetDropCount(GossipDropReason.Duplicate), Is.EqualTo(ignored ? 1 : 0));
    }

    private static (GossipMessageValidator Validator, GossipRouter Router, List<object> Raised) Create(ManualTimestamper? timestamper = null, BeaconChainSpec? spec = null)
    {
        spec ??= Sepolia;
        timestamper ??= new ManualTimestamper(SlotStart(WallSlot).AddSeconds(6));
        SlotClock clock = new(spec, timestamper);
        BeaconChainStatusHolder status = new(spec, timestamper)
        {
            CurrentStatus = new StatusMessageV2 { ForkDigest = GloasDigest.ToArray(), FinalizedRoot = Hash256.Zero, FinalizedEpoch = FinalizedEpoch, HeadRoot = Hash256.Zero },
        };
        GossipRouter router = BeaconTestServices.CreateGossipRouter(spec, clock, BeaconTestServices.CreateStoreHolding(spec, Hash256.Zero, WallSlot), status);
        List<object> raised = [];
        router.Consumer().BeaconBlockReceived += (message, _) => raised.Add(message);
        router.Consumer().AggregateAndProofReceived += (message, _) => raised.Add(message);
        router.Consumer().GloasAggregateAndProofReceived += (message, _) => raised.Add(message);
        router.Consumer().AttesterSlashingReceived += (message, _) => raised.Add(message);
        router.Consumer().GloasAttesterSlashingReceived += (message, _) => raised.Add(message);
        router.Consumer().ExecutionPayloadEnvelopeReceived += (message, _) => raised.Add(message);
        router.Consumer().PayloadAttestationMessageReceived += (message, _) => raised.Add(message);
        return (new GossipMessageValidator(router, new ColumnGossipRouter(Sepolia, clock, LimboLogs.Instance), Sepolia, clock), router, raised);
    }

    private static DateTime SlotStart(ulong slot) => DateTime.UnixEpoch.AddSeconds(Sepolia.GenesisTime + slot * Sepolia.SecondsPerSlot);

    private static TestCaseData Case(string name, string topic, byte[] data, MessageValidity expected, Type? consumedAs, GossipDropReason? reason) =>
        new TestCaseData(topic, data, expected, consumedAs, reason).SetName(name);

    private static Message Message(string topic, byte[] data) => new() { Topic = topic, Data = ByteString.CopyFrom(data) };
    private static string Topic(ForkDigest digest, string name) => GossipTopics.Topic(digest, name);
    private static byte[] Compress(byte[] ssz) => Snappy.CompressToArray(ssz);
    private static byte[] Encode(SignedBeaconBlockGloas block) => Compress(SignedBeaconBlockGloas.Encode(block));
    internal static byte[] Encode(SignedAggregateAndProofGloas aggregate) => Compress(SignedAggregateAndProofGloas.Encode(aggregate));
    private static byte[] Encode(SignedAggregateAndProof aggregate) => Compress(SignedAggregateAndProof.Encode(aggregate));
    internal static byte[] Encode(AttesterSlashingGloas slashing) => Compress(AttesterSlashingGloas.Encode(slashing));
    internal static byte[] Encode(AttesterSlashing slashing) => Compress(AttesterSlashing.Encode(slashing));
    private static byte[] Encode(SignedBeaconBlock block) => Compress(SignedBeaconBlock.Encode(block));
    private static byte[] Encode(SignedExecutionPayloadEnvelope envelope) => Compress(SignedExecutionPayloadEnvelope.Encode(envelope));
    private static byte[] Encode(PayloadAttestationMessage message) => Compress(PayloadAttestationMessage.Encode(message));

    private static PayloadAttestationMessage PtcVote(ulong slot) =>
        new() { ValidatorIndex = 1, Data = new PayloadAttestationData { BeaconBlockRoot = Hash256.Zero, Slot = slot }, Signature = default };

    private static SignedBeaconBlockGloas GloasBlock(ulong? slot = null, Action<SignedBeaconBlockGloas>? mutate = null)
    {
        SignedBeaconBlockGloas block = CreateMinimalGloasBlock(slot ?? WallSlot);
        mutate?.Invoke(block);
        return block;
    }

    private static SignedBeaconBlock FuluBlock(int blobs)
    {
        SignedBeaconBlock block = CreateMinimalBlock(FuluSlot);
        block.Message!.Body!.ExecutionPayload!.Timestamp = Sepolia.GenesisTime + FuluSlot * Sepolia.SecondsPerSlot;
        block.Message.Body.BlobKzgCommitments = Commitments(blobs);
        return block;
    }

    private static SignedVoluntaryExit Exit(ulong validatorIndex) => new() { Message = new VoluntaryExit { Epoch = 1, ValidatorIndex = validatorIndex } };

    private static ExecutionRequestsGloas RequestsOverLimit() => new()
    {
        BuilderExits = [.. Enumerable.Range(0, Presets.MaxBuilderExitRequestsPerPayload + 1).Select(static _ => new BuilderExitRequest { SourceAddress = Address.Zero, Pubkey = new BlsPublicKey(new byte[BlsPublicKey.Length]) })],
    };

    private static SszKzgCommitment[] Commitments(int count) => [.. Enumerable.Range(0, count).Select(static _ => SszKzgCommitment.FromSpan(new byte[SszKzgCommitment.KzgCommitmentLength]))];

    private static AttestationData AttestationData(ulong slot, ulong index, ulong? targetEpoch = null) => new()
    {
        Slot = slot,
        Index = index,
        BeaconBlockRoot = Hash256.Zero,
        Source = new Checkpoint { Epoch = 1, Root = Hash256.Zero },
        Target = new Checkpoint { Epoch = targetEpoch ?? Sepolia.GetEpoch(slot), Root = Hash256.Zero },
    };

    private static BitArray Bits(int length, int set)
    {
        BitArray bits = new(length);
        for (int i = 0; i < set; i++)
        {
            bits[i] = true;
        }

        return bits;
    }

    internal static SignedAggregateAndProofGloas GloasAggregate(ulong? slot = null, ulong index = 0, int committees = 1, int participants = 1, ulong? targetEpoch = null) => new()
    {
        Message = new AggregateAndProofGloas
        {
            AggregatorIndex = 7,
            Aggregate = new AttestationGloas
            {
                AggregationBits = Bits(8, participants),
                Data = AttestationData(slot ?? WallSlot, index, targetEpoch),
                CommitteeBits = Bits(64, committees),
            },
        },
    };

    private static SignedAggregateAndProof FuluAggregate(ulong index) => new()
    {
        Message = new AggregateAndProof
        {
            AggregatorIndex = 7,
            Aggregate = new Attestation
            {
                AggregationBits = Bits(8, 1),
                Data = AttestationData(FuluSlot, index),
                CommitteeBits = Bits(64, 1),
            },
        },
    };

    internal static AttesterSlashingGloas GloasSlashing(ulong[] indices1, ulong[] indices2, ulong secondSource, ulong secondTarget) => new()
    {
        Attestation1 = new IndexedAttestationGloas { AttestingIndices = indices1, Data = Vote(1, 4) },
        Attestation2 = new IndexedAttestationGloas { AttestingIndices = indices2, Data = Vote(secondSource, secondTarget) },
    };

    internal static AttesterSlashing FuluSlashing(ulong[] indices1, ulong[] indices2, ulong secondSource, ulong secondTarget) => new()
    {
        Attestation1 = new IndexedAttestation { AttestingIndices = indices1, Data = Vote(1, 4) },
        Attestation2 = new IndexedAttestation { AttestingIndices = indices2, Data = Vote(secondSource, secondTarget) },
    };

    private static AttestationData Vote(ulong source, ulong target) => new()
    {
        Slot = WallSlot,
        Index = 0,
        BeaconBlockRoot = Hash256.Zero,
        Source = new Checkpoint { Epoch = source, Root = Hash256.Zero },
        Target = new Checkpoint { Epoch = target, Root = Hash256.Zero },
    };

    private static SignedExecutionPayloadEnvelope Envelope(ulong? slot = null, ExecutionRequestsGloas? requests = null, int withdrawals = 0) => new()
    {
        Message = new ExecutionPayloadEnvelope
        {
            Payload = new ExecutionPayloadGloas
            {
                SlotNumber = slot ?? WallSlot,
                Withdrawals = [.. Enumerable.Range(0, withdrawals).Select(static i => new Nethermind.Merge.Plugin.SszRest.SszWithdrawal { Index = (ulong)i, Address = Address.Zero })],
            },
            ExecutionRequests = requests ?? new ExecutionRequestsGloas(),
            BeaconBlockRoot = Keccak.OfAnEmptyString,
            ParentBeaconBlockRoot = Hash256.Zero,
        },
    };
}
