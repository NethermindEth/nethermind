// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>
/// The eth2 gossip topics other than the data column ones: checks each message, raises those that pass as typed events, and is told
/// what the import pipeline found, so it ignores later copies.
/// </summary>
public interface IGossipRouter
{
    /// <summary>Raised with the block decoded as the SSZ shape of its topic's fork.</summary>
    event Action<ForkedSignedBeaconBlock, GossipVerdict>? BeaconBlockReceived;
    event Action<SignedAggregateAndProof, GossipVerdict>? AggregateAndProofReceived;
    event Action<SignedAggregateAndProofGloas, GossipVerdict>? GloasAggregateAndProofReceived;
    event Action<AttesterSlashing, GossipVerdict>? AttesterSlashingReceived;
    event Action<AttesterSlashingGloas, GossipVerdict>? GloasAttesterSlashingReceived;
    event Action<SignedExecutionPayloadEnvelope, GossipVerdict>? ExecutionPayloadEnvelopeReceived;
    event Action<PayloadAttestationMessage, GossipVerdict>? PayloadAttestationMessageReceived;

    /// <summary>Raised with an attestation on a joined subnet that passed every gossip rule, already accepted, in the form fork choice takes.</summary>
    event Action<Attestation>? AttestationReceived;

    /// <summary>Subscribes all gossip topics for <paramref name="forkDigest"/>, the Gloas-only ones too when it is a Gloas digest; does nothing when they are already subscribed.</summary>
    /// <remarks>Several digests are subscribed at once around a fork digest change (see <see cref="GossipTopics.DigestsAround"/>).</remarks>
    /// <exception cref="InvalidOperationException">The P2P host is not started.</exception>
    void SubscribeDigest(ForkDigest forkDigest);

    /// <summary>Unsubscribes the gossip topics of <paramref name="forkDigest"/>; does nothing when none are subscribed.</summary>
    void UnsubscribeDigest(ForkDigest forkDigest);

    /// <summary>Joins the topic <paramref name="name"/> on every subscribed pre-Gloas digest; does nothing where it is already joined.</summary>
    /// <remarks>Digests subscribed later join it too.</remarks>
    void JoinTopic(string name);

    /// <summary>As <see cref="JoinTopic(string)"/>, with <paramref name="handler"/> given the messages of the topic until it is left.</summary>
    void JoinTopic<T>(string name, IGossipTopicHandler<T> handler) where T : class;

    /// <summary>Leaves the topic <paramref name="name"/> on every digest; does nothing when it is not joined.</summary>
    void LeaveTopic(string name);

    /// <summary>Validates a raw message on the topic <paramref name="name"/> of a Fulu or Gloas digest and, when it passes, raises its typed event.</summary>
    /// <param name="verdict">The message's pending verdict, handed off with a raised event or a message held for the next slot.</param>
    /// <param name="source">The authenticated delivering peer; direct local calls share the null-source budget.</param>
    /// <returns>
    /// <see cref="MessageValidity.Rejected"/> or <see cref="MessageValidity.Ignored"/>. A message whose event is raised is
    /// <see cref="MessageValidity.Ignored"/> too: its signature and state checks run later, and its verdict is the event subscriber's to give.
    /// </returns>
    MessageValidity Handle(string name, bool gloasTopic, ReadOnlySpan<byte> message, GossipVerdict verdict, PeerId? source);

    /// <summary>Counts a message on the topic <paramref name="name"/> dropped before it reached a typed event.</summary>
    void Drop(string name, GossipDropReason reason);

    /// <summary>Raises the held next-slot messages whose slot has started.</summary>
    /// <remarks>Runs before every handled message and on each slot tick, so a held message does not wait for later traffic.</remarks>
    void ReleaseDueMessages();

    /// <summary>Whether a block with a valid proposer signature has been seen for <paramref name="slot"/> and <paramref name="proposerIndex"/>.</summary>
    bool IsProposalSeen(ulong slot, ulong proposerIndex);

    /// <summary>Records that a block for <paramref name="slot"/> by <paramref name="proposerIndex"/> passed its proposer signature check.</summary>
    /// <remarks>The spec IGNOREs later blocks for the pair only once one with a valid signature is seen, so a forged block must never mark it.</remarks>
    void MarkProposalSeen(ulong slot, ulong proposerIndex);

    /// <summary>Records that an envelope for <paramref name="blockRoot"/> from <paramref name="builderIndex"/> passed every gossip check, its signature included.</summary>
    /// <remarks>The spec IGNOREs later envelopes for the pair only once a valid one is seen, so an unverified envelope must never mark it.</remarks>
    /// <returns>Whether the pair was not marked yet, so this envelope is the first valid one for it.</returns>
    bool MarkEnvelopeSeen(Hash256 blockRoot, ulong builderIndex);

    /// <summary>Whether p2p-interface.md Seen covers this aggregate by its epoch/aggregator or its data, committee and bits.</summary>
    bool IsAggregateSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex);

    /// <summary>Records an aggregate that passed every gossip check, its selection proof and aggregator signature included.</summary>
    /// <remarks>The spec IGNOREs later aggregates by these sets only once a valid one is seen, so an unverified aggregate must never mark them.</remarks>
    void MarkAggregateSeen(AttestationData data, BitArray committeeBits, BitArray aggregationBits, ulong aggregatorIndex);

    /// <summary>Whether an index in both sets is not yet marked by <see cref="MarkSlashedIndicesSeen"/>.</summary>
    /// <param name="intersects">Whether the two sets share any index, seen or not.</param>
    bool HasUnseenSlashingIndex(ulong[] indices1, ulong[] indices2, out bool intersects);

    /// <summary>Records the intersecting indices of an attester slashing that passed every gossip check, its signatures included.</summary>
    /// <remarks>
    /// The spec IGNOREs a later slashing only once each of its intersecting indices is in this set, so an unverified slashing
    /// must never mark them: a forged one would otherwise suppress the real slashing of the same validators.
    /// </remarks>
    void MarkSlashedIndicesSeen(IEnumerable<ulong> indices);

    /// <summary>Whether a payload attestation must come from a member of its slot's PTC, as told by <see cref="SetPtc"/>; unset, every validator index is tracked.</summary>
    bool RequiresPtc { set; }

    /// <summary>Tells the router the members of the PTC for <paramref name="slot"/> read from the head state, or <see langword="null"/> when the head state cannot tell.</summary>
    /// <remarks>Each call replaces the slot's members, so a head that changes its committee is followed. Only a member's pair is ever tracked once <see cref="RequiresPtc"/> is set.</remarks>
    void SetPtc(ulong slot, ulong[]? members);

    /// <summary>The verdict of a raised payload attestation fork choice need not verify, or <c>null</c> when it must verify it.</summary>
    /// <returns>
    /// <see cref="MessageValidity.Ignored"/> when a vote for its (slot, validator) pair verified; <see cref="MessageValidity.Throttled"/> when its peer
    /// sent a vote for the slot that was rejected, as that depends only on the peer, so another peer's copy is still checked.
    /// </returns>
    MessageValidity? GetSettledPayloadAttestationValidity(PayloadAttestationMessage vote);

    /// <summary>Records that a payload attestation passed its signature check in fork choice, so later votes for its (slot, validator) pair are ignored.</summary>
    /// <remarks>The spec IGNOREs later votes for the pair only once a valid one is seen, so an unverified vote must never mark it.</remarks>
    void MarkPayloadAttestationVerified(PayloadAttestationMessage vote);

    /// <summary>Records that fork choice rejected a payload attestation, so the peer that sent it has no more of its votes for the slot verified.</summary>
    /// <remarks>A vote with no peer, such as one handed to the router directly, stops nothing.</remarks>
    void MarkPayloadAttestationRejected(PayloadAttestationMessage vote);
}
