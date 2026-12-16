// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Runs every <c>beacon_attestation_{subnet_id}</c> rule through <see cref="SingleAttestationValidator"/>, so an attestation is accepted or refused here and its vote raised already accepted.</summary>
public sealed class SingleAttestationRules(SingleAttestationValidator attestations) : IGossipMessageRules<SubnetAttestation>
{
    // Fixed-size SSZ: committee_index and attester_index (8 + 8), AttestationData (8 + 8 + 32 + 40 + 40) and the BLS signature (96).
    private const int SingleAttestationSize = 240;

    public int MaxSize => SingleAttestationSize;

    public SubnetAttestation Decode(string topicName, ReadOnlySpan<byte> payload)
    {
        if (!GossipTopics.TryParseBeaconAttestationTopicName(topicName, out ulong subnet))
        {
            throw new ArgumentException($"Not an attestation subnet topic: {topicName}", nameof(topicName));
        }

        SingleAttestation.Decode(payload, out SingleAttestation message);
        return new SubnetAttestation(message, subnet);
    }

    public Verdict? Validate(SubnetAttestation message)
    {
        AttestationCheck check = attestations.Check(message.Message, message.Subnet, verifySignature: true);
        message.Vote = check.Vote;
        return check.Validity switch
        {
            MessageValidity.Accepted => Verdict.Settle(MessageValidity.Accepted),
            MessageValidity.Rejected => Verdict.Reject(check.Reason),
            _ => Verdict.Ignore(check.Reason),
        };
    }

    public void ReleaseClaim(SubnetAttestation message) { }
}

/// <summary>An attestation received on a subnet topic.</summary>
public sealed class SubnetAttestation(SingleAttestation message, ulong subnet)
{
    public SingleAttestation Message { get; } = message;
    public ulong Subnet { get; } = subnet;

    /// <summary>The attestation in the form fork choice takes; <c>null</c> until it is accepted.</summary>
    public Attestation? Vote { get; set; }
}
