// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Why a gossip message was dropped before reaching the consumer.</summary>
public enum GossipDropReason
{
    Oversized,
    InvalidSnappy,
    InvalidSsz,
    FutureSlot,
    StaleSlot,
    Duplicate,

    /// <summary>A body operation, execution request, withdrawal or blob count over its limit.</summary>
    LimitExceeded,

    /// <summary>A field that breaks a gossip rule needing no beacon state.</summary>
    InvalidField,

    /// <summary>A topic that is not an eth2 gossip topic this node handles under a current digest.</summary>
    UnknownTopic,

    /// <summary>A slot at or below the finalized checkpoint's start slot.</summary>
    BeforeFinalized,

    /// <summary>A message whose stored block is not cached and would exceed the per-slot budget of store decodes.</summary>
    StoreDecodeBudgetSpent,

    /// <summary>A block whose slot is not higher than the slot of its held parent.</summary>
    NotAboveParentSlot,

    /// <summary>A Fulu block whose proposer is not the one the published proposer lookahead names for its slot on its branch.</summary>
    UnexpectedProposer,

    /// <summary>A Fulu block whose proposer signature does not verify.</summary>
    InvalidProposerSignature,

    /// <summary>A Fulu block whose finalized checkpoint is not an ancestor.</summary>
    NotFinalizedDescendant,

    /// <summary>A voted block that is neither stored nor known to have failed validation.</summary>
    UnknownBlock,

    /// <summary>A payload attestation from a peer that sent a vote for its slot that fork choice rejected.</summary>
    PayloadAttestationPeerRejected,

    /// <summary>A vote whose signature does not verify.</summary>
    InvalidSignature,

    /// <summary>A vote the published head cannot check, as before its state is captured or for an epoch outside its shuffling lookahead.</summary>
    Unverifiable,

    /// <summary>A message on a topic joined on demand that this node has not joined.</summary>
    UnjoinedSubnet,
}

/// <summary>
/// Subscribes the eth2 gossip topics for a fork digest and hands the <see cref="IGossipConsumer"/> the messages that
/// pass the gossip checks needing no beacon state.
/// </summary>
/// <remarks>
/// Each message is bounded and snappy-decompressed within its type's size, suppressed as a duplicate by its message id, then decoded
/// and checked by its topic's <see cref="IGossipMessageHandler{T}"/>. A block or aggregate for the next slot that arrives early is ignored at once and raised for the consumer to hold until its slot starts.
/// An attestation on a joined <c>beacon_attestation_{subnet_id}</c> subnet is the exception: <see cref="AttestationGossipHandler"/>
/// checks every rule against the published head here, so it is accepted or refused before <see cref="IGossipConsumer.OnAcceptedAttestation"/>. So is a
/// message on a topic joined with its own <see cref="IGossipMessageHandler{T}"/>, which consumes it.
/// </remarks>
/// <param name="attestations">Checks every <c>beacon_attestation_{subnet_id}</c> rule of an attestation on a joined subnet, so it is accepted or refused here.</param>
/// <param name="seen">The messages the import pipeline verified, which later copies are ignored against.</param>
public sealed class GossipRouter(BeaconChainSpec spec, ILogManager logManager,
    IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu> fuluBlocks, IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas> gloasBlocks,
    IGossipMessageHandler<SignedAggregateAndProof> fuluAggregates, IGossipMessageHandler<SignedAggregateAndProofGloas> gloasAggregates,
    IGossipMessageHandler<AttesterSlashing> fuluSlashings, IGossipMessageHandler<AttesterSlashingGloas> gloasSlashings,
    IGossipMessageHandler<SignedExecutionPayloadEnvelope> envelopes, IGossipMessageHandler<PayloadAttestationMessage> payloadAttestations,
    IGossipMessageHandler<GossipAttestation> attestations,
    // Lazy because the P2P host is built from this router.
    GossipSeen seen, Lazy<IBeaconP2P> p2p) : IGossipRouter
{
    /// <summary>The spec <c>MAXIMUM_GOSSIP_CLOCK_DISPARITY</c>.</summary>
    public const long MaximumGossipClockDisparityMs = 500;

    internal const int SeenCacheSize = 2048;

    /// <summary>The most decoded bytes of envelopes for unseen blocks raised to the import pipeline and not yet taken from its queue or refused by it.</summary>
    /// <remarks>
    /// The pubsub verdict of such an envelope is given at once, so no pending-validation bound holds it while it waits in the import queue.
    /// The pipeline ends the charge when it takes the envelope from its queue.
    /// </remarks>
    internal const long UnseenBlockEnvelopeBytes = 64 * 1024 * 1024;

    /// <summary>The most envelopes for unseen blocks raised to the import pipeline and not yet taken from its queue or refused by it.</summary>
    /// <remarks>Each one holds a slot of the import queue that gossip blocks share, so a flood of small envelopes must not take the room of a block.</remarks>
    internal const int UnseenBlockEnvelopeCount = 128;

    // Early messages get no pending verdict to bound them, and share the consumer's queues with current-slot messages.
    private const int MaxEarlyMessages = 64;
    private const long MaxEarlyBytes = 32 * 1024 * 1024;

    private readonly ILogger _logger = logManager.GetClassLogger<GossipRouter>();
    private readonly LruKeyCache<ValueHash256> _seenMessages = new(SeenCacheSize, "beacon gossip seen messages");

    // Apart from _seenMessages, so a flood of cheap distinct votes cannot evict the message ids of the other topics.
    private readonly LruKeyCache<ValueHash256> _seenPayloadAttestationMessages = new(SeenCacheSize, "beacon gossip seen payload attestation messages");
    private readonly LruKeyCache<ValueHash256> _seenAttestationMessages = new(SeenCacheSize, "beacon gossip seen attestation messages");
    private readonly LruKeyCache<ValueHash256> _seenHandledMessages = new(SeenCacheSize, "beacon gossip seen messages of topics with a handler");
    private readonly long[] _dropCounts = new long[Enum.GetValues<GossipDropReason>().Length];
    private readonly Lock _subscriptionLock = new();
    private readonly Dictionary<ForkDigest, List<ITopic>> _subscriptions = [];

    // The topics joined on demand on each subscribed pre-Gloas digest, by name.
    private readonly Dictionary<ForkDigest, Dictionary<string, ITopic>> _joinedTopics = [];

    // The names of the topics to join on demand; written under _subscriptionLock, read on the network thread.
    private readonly ConcurrentDictionary<string, byte> _joinedNames = new();

    // What handles each topic joined with a handler, by name; written under _subscriptionLock, read on the network thread.
    private readonly ConcurrentDictionary<string, TopicHandler> _topicHandlers = new();

    private delegate MessageValidity TopicHandler(ReadOnlySpan<byte> message, GossipVerdict verdict, PeerId? source);

    private readonly ByteBudget _unseenBlockEnvelopes = new(UnseenBlockEnvelopeBytes, UnseenBlockEnvelopeCount);
    private readonly ByteBudget _earlyMessages = new(MaxEarlyBytes, MaxEarlyMessages);

    public long GetDropCount(GossipDropReason reason) => Interlocked.Read(ref _dropCounts[(int)reason]);
    /// <inheritdoc/>
    public void SubscribeDigest(ForkDigest forkDigest)
    {
        lock (_subscriptionLock)
        {
            if (_subscriptions.ContainsKey(forkDigest))
            {
                // Completes the joins of an earlier call that threw.
                JoinKnownTopics(forkDigest);
                return;
            }

            // The pubsub validator consumes every message (GossipMessageValidator); a topic handler would process an Accepted one twice.
            List<ITopic> subscriptions = [];
            BeaconFork fork = DigestFork(forkDigest);
            foreach (string name in fork.GossipTopicNames)
            {
                ITopic topic = p2p.Value.GetTopic(GossipTopics.Topic(forkDigest, name));
                topic.Subscribe();
                subscriptions.Add(topic);
            }

            _subscriptions[forkDigest] = subscriptions;
            if (fork != BeaconFork.Gloas)
            {
                _joinedTopics[forkDigest] = [];
                JoinKnownTopics(forkDigest);
            }

            if (_logger.IsInfo) _logger.Info($"Subscribed beacon gossip topics for fork digest 0x{forkDigest}");
        }
    }

    /// <inheritdoc/>
    public void UnsubscribeDigest(ForkDigest forkDigest)
    {
        lock (_subscriptionLock)
        {
            if (!_subscriptions.Remove(forkDigest, out List<ITopic>? subscriptions))
            {
                return;
            }

            foreach (ITopic topic in subscriptions)
            {
                topic.Unsubscribe();
            }

            if (_joinedTopics.Remove(forkDigest, out Dictionary<string, ITopic>? joinedTopics))
            {
                foreach (ITopic topic in joinedTopics.Values)
                {
                    topic.Unsubscribe();
                }
            }

            if (_logger.IsInfo) _logger.Info($"Unsubscribed beacon gossip topics for fork digest 0x{forkDigest}");
        }
    }

    /// <summary>Whether the topic <paramref name="name"/> was joined by <see cref="JoinTopic"/> and not left since.</summary>
    internal bool IsTopicJoined(string name) => _joinedNames.ContainsKey(name);

    /// <inheritdoc/>
    public void JoinTopic(string name)
    {
        lock (_subscriptionLock)
        {
            _joinedNames.TryAdd(name, 0);
            foreach ((ForkDigest digest, Dictionary<string, ITopic> topics) in _joinedTopics)
            {
                JoinTopic(digest, topics, name);
            }
        }
    }

    /// <inheritdoc/>
    public void JoinTopic<T>(string name, IGossipMessageHandler<T> handler) where T : class
    {
        lock (_subscriptionLock)
        {
            // Before the topic is subscribed, so its first message finds the handler.
            _topicHandlers[name] = (message, verdict, source) => Handle(name, message, verdict, handler, source, _seenHandledMessages);
            JoinTopic(name);
        }
    }

    /// <inheritdoc/>
    public void LeaveTopic(string name)
    {
        lock (_subscriptionLock)
        {
            _topicHandlers.TryRemove(name, out _);
            _joinedNames.TryRemove(name, out _);
            foreach (Dictionary<string, ITopic> topics in _joinedTopics.Values)
            {
                if (!topics.TryGetValue(name, out ITopic? topic)) continue;
                topic.Unsubscribe();
                // After the unsubscribe, so the next call tries again when it threw.
                topics.Remove(name);
            }
        }
    }

    // Callers hold _subscriptionLock.
    private void JoinKnownTopics(ForkDigest forkDigest)
    {
        if (!_joinedTopics.TryGetValue(forkDigest, out Dictionary<string, ITopic>? topics)) return;
        foreach ((string name, _) in _joinedNames)
        {
            JoinTopic(forkDigest, topics, name);
        }
    }

    // Callers hold _subscriptionLock.
    private void JoinTopic(ForkDigest forkDigest, Dictionary<string, ITopic> topics, string name)
    {
        if (topics.ContainsKey(name)) return;
        ITopic topic = p2p.Value.GetTopic(GossipTopics.Topic(forkDigest, name));
        topic.Subscribe();
        topics[name] = topic;
    }

    /// <summary>Validates a raw message on the topic <paramref name="name"/> of a Fulu or Gloas digest and, when it passes, hands it to the <see cref="IGossipConsumer"/>.</summary>
    /// <returns>
    /// <see cref="MessageValidity.Rejected"/> or <see cref="MessageValidity.Ignored"/>. A message given to the consumer is
    /// <see cref="MessageValidity.Ignored"/> too: its signature and state checks run later, and its verdict is the consumer's to give.
    /// </returns>
    internal MessageValidity Handle(string name, bool gloasTopic, ReadOnlySpan<byte> message) => Handle(name, gloasTopic, message, GossipVerdict.None);

    /// <inheritdoc/>
    public MessageValidity Handle(string name, bool gloasTopic, ReadOnlySpan<byte> message, GossipVerdict verdict, PeerId? source = null) => name switch
    {
        // phase0 p2p: MUST reject messages containing an incorrect type, so the topic's fork fixes the decoded shape.
        GossipTopics.BeaconBlock => gloasTopic
            ? Handle(name, message, verdict, gloasBlocks, source)
            : Handle(name, message, verdict, fuluBlocks, source),
        GossipTopics.BeaconAggregateAndProof => gloasTopic
            ? Handle(name, message, verdict, gloasAggregates, source)
            : Handle(name, message, verdict, fuluAggregates, source),
        GossipTopics.AttesterSlashing => gloasTopic
            ? Handle(name, message, verdict, gloasSlashings, source)
            : Handle(name, message, verdict, fuluSlashings, source),
        GossipTopics.ExecutionPayload => Handle(name, message, verdict, envelopes, source),
        GossipTopics.PayloadAttestationMessage => HandlePayloadAttestationMessage(message, verdict, source),
        _ when GossipTopics.TryParseBeaconAttestationTopicName(name, out ulong subnet) && subnet < GossipTopics.AttestationSubnetCount => HandleAttestation(subnet, gloasTopic, message, verdict),
        _ when !gloasTopic && _topicHandlers.TryGetValue(name, out TopicHandler? handler) => handler(message, verdict, source),
        _ => Drop(name, GossipDropReason.UnjoinedSubnet, MessageValidity.Ignored),
    };

    /// <inheritdoc cref="ExecutionPayloadEnvelopeGossipHandler"/>
    public MessageValidity HandleExecutionPayloadEnvelope(ReadOnlySpan<byte> message) =>
        Handle(GossipTopics.ExecutionPayload, message, GossipVerdict.None, envelopes, null);

    // A vote the consumer refuses gives back the verify attempt its check claimed.
    private MessageValidity HandlePayloadAttestationMessage(ReadOnlySpan<byte> message, GossipVerdict verdict, PeerId? source)
    {
        // Direct callers still need throttle callbacks to return their verification budget when the vote queue is full.
        if (ReferenceEquals(verdict, GossipVerdict.None))
            verdict = new GossipVerdict(static _ => true, null);

        return Handle(GossipTopics.PayloadAttestationMessage, message, verdict, payloadAttestations, source,
            _seenPayloadAttestationMessages,
            vote => seen.ReleasePayloadAttestationAttempt(vote, source));
    }

    private MessageValidity HandleAttestation(ulong subnet, bool gloasTopic, ReadOnlySpan<byte> message, GossipVerdict verdict)
    {
        string name = GossipTopics.BeaconAttestationTopicNames[subnet];
        if (gloasTopic || !IsTopicJoined(name))
        {
            return Drop(name, GossipDropReason.UnjoinedSubnet, MessageValidity.Ignored);
        }

        return Handle(name, message, verdict, attestations, source: null, _seenAttestationMessages);
    }

    private MessageValidity Handle<T>(string name, ReadOnlySpan<byte> message, GossipVerdict pendingVerdict, IGossipMessageHandler<T> handler, PeerId? source,
        LruKeyCache<ValueHash256>? seenMessages = null, Action<T>? releaseClaim = null) where T : class
    {
        seenMessages ??= _seenMessages;

        // phase0 p2p "Gossipsub size limits": the compressed payload is bounded by max_compressed_len(MAX_PAYLOAD_SIZE); the type bound caps only the uncompressed size.
        if (message.Length > Eth2MessageId.MaxCompressedGossipSize)
        {
            return Drop(name, GossipDropReason.Oversized, MessageValidity.Rejected);
        }

        SnappyDecodeResult snappy = Eth2MessageId.TryDecompress(message, handler.MaxSize, out byte[]? payload);
        if (snappy != SnappyDecodeResult.Decoded)
        {
            return Drop(name, snappy == SnappyDecodeResult.Oversized ? GossipDropReason.Oversized : GossipDropReason.InvalidSnappy, MessageValidity.Rejected);
        }

        ValueHash256 seenKey = SeenKey(name, payload!);
        if (seenMessages.Get(seenKey))
        {
            return Drop(name, GossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        T value;
        try
        {
            value = handler.Decode(payload!, name);
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Malformed {name} gossip message: {e.Message}");
            return Drop(name, GossipDropReason.InvalidSsz, MessageValidity.Rejected);
        }

        // A fault while validating is local, never the sender's: it reaches the caller, which throttles the message without a penalty.
        GossipCheck? verdict = handler.Check(value, source);
        if (verdict is { DeferToSlot: null, Settled: false } drop)
        {
            return Drop(name, drop.Reason, drop.Validity);
        }

        // Messages are only marked as seen once they pass, so a dropped message can still be delivered
        // by a later copy under another message id. Set returns false when a concurrent handler raced us.
        if (!seenMessages.Set(seenKey))
        {
            releaseClaim?.Invoke(value);
            return Drop(name, GossipDropReason.Duplicate, MessageValidity.Ignored);
        }

        // A consumer that refuses the message for local load leaves no id in the pubsub router, so a later copy is checked again.
        Action releaseSeen = () => seenMessages.Delete(seenKey);
        ByteBudget? budget = verdict switch
        {
            { UnseenBlock: true } => _unseenBlockEnvelopes,
            { DeferToSlot: not null } => _earlyMessages,
            _ => null,
        };
        ByteBudget.Charge? charge = null;
        if (budget is not null && (charge = budget.TryCharge(payload!.Length)) is null)
        {
            releaseSeen();
            releaseClaim?.Invoke(value);
            Interlocked.Increment(ref Metrics.GossipThrottledCount);
            return MessageValidity.Throttled;
        }

        if (verdict is { DeferToSlot: ulong deferToSlot })
        {
            // phase0 p2p: [IGNORE] a future slot, which MAY be queued; the message is ignored now, so no verdict waits for its slot.
            // The consumer holds it until its slot starts.
            GossipVerdict held = GossipVerdict.HeldUntil(deferToSlot);
            held.ReleaseOnThrottle(releaseSeen);
            if (charge is not null)
            {
                held.ReleaseOnEnd(charge.Release);
            }

            held.HandOff();
            // No pending verdict covers the held one, so a consumer that refuses or throws must end it here to free its charge and seen id.
            bool queued = false;
            try
            {
                queued = handler.Handle(value, held);
            }
            finally
            {
                if (!queued)
                {
                    held.Complete(MessageValidity.Throttled);
                    releaseClaim?.Invoke(value);
                }
            }

            if (queued)
            {
                Interlocked.Increment(ref Metrics.GossipAcceptedCount);
                return MessageValidity.Ignored;
            }

            Interlocked.Increment(ref Metrics.GossipThrottledCount);
            return MessageValidity.Throttled;
        }

        pendingVerdict.ReleaseOnThrottle(releaseSeen);
        if (releaseClaim is not null)
            pendingVerdict.ReleaseOnThrottle(() => releaseClaim(value));
        Interlocked.Increment(ref Metrics.GossipAcceptedCount);
        if (verdict is { Settled: true } settled)
        {
            // Every gossip rule ran here, so the consumer gets a verdict no router waits on. A message it refuses for local load is throttled,
            // and its claims released, so a later copy is checked and imported; otherwise the router forwards it now.
            GossipVerdict consumed = GossipVerdict.Local();
            if (charge is not null)
            {
                consumed.ReleaseOnEnd(charge.Release);
            }

            consumed.HandOff();
            bool queued = handler.Handle(value, consumed);
            if (!queued)
            {
                consumed.Complete(MessageValidity.Throttled);
                settled.Release?.Invoke();
            }

            pendingVerdict.Complete(queued ? settled.Validity : MessageValidity.Throttled);
            return MessageValidity.Ignored;
        }

        // A message the consumer refuses for local load is throttled: no penalty, and a later copy is checked again.
        pendingVerdict.HandOff();
        if (!handler.Handle(value, pendingVerdict))
        {
            pendingVerdict.Complete(MessageValidity.Throttled);
        }

        return MessageValidity.Ignored;
    }

    /// <summary>Gloas when <paramref name="digest"/> is one of the digests in effect from the Gloas fork onward, otherwise Fulu.</summary>
    private BeaconFork DigestFork(ForkDigest digest)
    {
        foreach (ulong epoch in GossipTopics.DigestRotationEpochs(spec, spec.GloasForkEpoch))
        {
            if (ForkDigest.Compute(spec, epoch) == digest)
            {
                return BeaconFork.Gloas;
            }
        }

        return BeaconFork.Fulu;
    }

    /// <summary>
    /// Why <paramref name="slot"/> fails altair p2p <c>is_current_slot</c>, start(slot) - MAXIMUM_GOSSIP_CLOCK_DISPARITY &lt;= now &lt;=
    /// start(slot + 1) + MAXIMUM_GOSSIP_CLOCK_DISPARITY: <see cref="GossipDropReason.FutureSlot"/> or <see cref="GossipDropReason.StaleSlot"/>;
    /// <c>null</c> when it is current.
    /// </summary>
    public static GossipDropReason? CurrentSlotRefusal(SlotClock slotClock, ulong slot)
    {
        long now = slotClock.UnixMilliseconds;
        // Checked before any slot-start time, which a wire slot near ulong.MaxValue would overflow.
        if (slot > slotClock.CurrentSlot + 1 || now + MaximumGossipClockDisparityMs < slotClock.SlotStartMilliseconds(slot))
        {
            return GossipDropReason.FutureSlot;
        }

        return now > slotClock.SlotStartMilliseconds(slot + 1) + MaximumGossipClockDisparityMs ? GossipDropReason.StaleSlot : null;
    }

    private MessageValidity Drop(string name, GossipDropReason reason, MessageValidity validity)
    {
        Drop(name, reason);
        return validity;
    }

    /// <inheritdoc/>
    public void Drop(string name, GossipDropReason reason)
    {
        Interlocked.Increment(ref Metrics.GossipDroppedCount);
        Metrics.BeaconChainGossipRejectedByTopic.Increment(new GossipRejectKey(name, reason));
        Interlocked.Increment(ref _dropCounts[(int)reason]);
        if (_logger.IsTrace) _logger.Trace($"Dropped {name} gossip message: {reason}");
    }

    private static ValueHash256 SeenKey(string name, byte[] payload)
    {
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(Encoding.UTF8.GetBytes(name));
        sha.AppendData(payload);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        sha.GetHashAndReset(hash);
        return new ValueHash256(hash);
    }


}
