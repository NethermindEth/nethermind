// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Takes the gossip messages that pass the <see cref="IGossipRouter"/> checks, each with its pending verdict to give once the checks left to it finish.</summary>
/// <remarks>
/// A <c>TryQueue</c> method returning <see langword="false"/> refuses the message for local load: the router then gives the verdict
/// <see cref="Libp2p.Protocols.Pubsub.MessageValidity.Throttled"/>, so a later copy is checked again.
/// </remarks>
public interface IGossipConsumer
{
    /// <summary>Takes a block decoded as the SSZ shape of its topic's fork.</summary>
    bool TryQueueBeaconBlock(ForkedSignedBeaconBlock block, GossipVerdict verdict);
    bool TryQueueAggregateAndProof(SignedAggregateAndProof aggregate, GossipVerdict verdict);
    bool TryQueueGloasAggregateAndProof(SignedAggregateAndProofGloas aggregate, GossipVerdict verdict);
    bool TryQueueAttesterSlashing(AttesterSlashing slashing, GossipVerdict verdict);
    bool TryQueueGloasAttesterSlashing(AttesterSlashingGloas slashing, GossipVerdict verdict);
    bool TryQueueExecutionPayloadEnvelope(SignedExecutionPayloadEnvelope envelope, GossipVerdict verdict);
    bool TryQueuePayloadAttestationMessage(PayloadAttestationMessage vote, GossipVerdict verdict);

    /// <summary>Takes an attestation on a joined subnet that passed every gossip rule, already accepted, in the form fork choice takes.</summary>
    /// <remarks>Its verdict is given already, so one the consumer cannot take now is dropped.</remarks>
    void OnAcceptedAttestation(Attestation attestation);
}
