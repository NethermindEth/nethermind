// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>A <c>beacon_attestation_{subnet_id}</c> message with its subnet, and the vote its check produces.</summary>
/// <param name="Message">The attestation as sent.</param>
/// <param name="Subnet">The subnet whose topic it arrived on.</param>
public sealed record GossipAttestation(SingleAttestation Message, ulong Subnet)
{
    /// <summary>The attestation in the form fork choice takes, set by <see cref="AttestationGossipHandler"/> once it is accepted.</summary>
    public Attestation? Vote { get; set; }
}

/// <summary>
/// Decodes and checks <c>beacon_attestation_{subnet_id}</c> messages. Every rule runs in <see cref="SingleAttestationValidator"/> against
/// the published head, so an attestation is accepted or refused here, and its vote handed on already accepted.
/// </summary>
public sealed class AttestationGossipHandler(SingleAttestationValidator attestations, Lazy<IGossipConsumer> consumer) : IGossipMessageHandler<GossipAttestation>
{
    // Fixed-size SSZ: committee_index and attester_index (8 + 8), AttestationData (8 + 8 + 32 + 40 + 40) and the BLS signature (96).
    private const int SingleAttestationSize = 240;

    /// <inheritdoc/>
    public int MaxSize => SingleAttestationSize;

    /// <inheritdoc/>
    public GossipAttestation Decode(ReadOnlySpan<byte> payload, string topic)
    {
        if (!GossipTopics.TryParseBeaconAttestationTopicName(topic, out ulong subnet))
            throw new ArgumentException($"Not an attestation subnet topic: {topic}", nameof(topic));

        return new GossipAttestation(GossipRules.Decode<SingleAttestation>(payload), subnet);
    }

    /// <inheritdoc/>
    public GossipCheck? Check(GossipAttestation attestation, PeerId? source)
    {
        AttestationCheck check = attestations.Check(attestation.Message, attestation.Subnet, verifySignature: true);
        attestation.Vote = check.Vote;
        return check.Validity switch
        {
            MessageValidity.Accepted => GossipCheck.Settle(MessageValidity.Accepted),
            MessageValidity.Rejected => GossipCheck.Reject(check.Reason),
            _ => GossipCheck.Ignore(check.Reason),
        };
    }

    /// <inheritdoc/>
    /// <remarks>Its verdict is given already, so the consumer always takes it.</remarks>
    public bool Handle(GossipAttestation attestation, GossipVerdict verdict)
    {
        consumer.Value.OnAcceptedAttestation(attestation.Vote!);
        return true;
    }
}
