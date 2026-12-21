// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

/// <summary>Raises each message a router hands it as an event, then passes it to <see cref="Target"/>, if set.</summary>
public sealed class GossipConsumerStub : IGossipConsumer
{
    public event Action<ForkedSignedBeaconBlock, GossipVerdict>? BeaconBlockReceived;
    public event Action<SignedAggregateAndProof, GossipVerdict>? AggregateAndProofReceived;
    public event Action<SignedAggregateAndProofGloas, GossipVerdict>? GloasAggregateAndProofReceived;
    public event Action<AttesterSlashing, GossipVerdict>? AttesterSlashingReceived;
    public event Action<AttesterSlashingGloas, GossipVerdict>? GloasAttesterSlashingReceived;
    public event Action<SignedExecutionPayloadEnvelope, GossipVerdict>? ExecutionPayloadEnvelopeReceived;
    public event Action<PayloadAttestationMessage, GossipVerdict>? PayloadAttestationMessageReceived;
    public event Action<Attestation>? AttestationReceived;

    /// <summary>The consumer that takes or refuses each message after its event, such as the orchestrator; unset, a message is taken unless <see cref="Refuses"/>.</summary>
    public IGossipConsumer? Target { get; set; }

    /// <summary>Whether a message is refused for local load, read after its event is raised.</summary>
    public bool Refuses { get; set; }

    public bool TryQueueBeaconBlock(ForkedSignedBeaconBlock block, GossipVerdict verdict) =>
        Take(BeaconBlockReceived, block, verdict, static (target, message, pending) => target.TryQueueBeaconBlock(message, pending));

    public bool TryQueueAggregateAndProof(SignedAggregateAndProof aggregate, GossipVerdict verdict) =>
        Take(AggregateAndProofReceived, aggregate, verdict, static (target, message, pending) => target.TryQueueAggregateAndProof(message, pending));

    public bool TryQueueGloasAggregateAndProof(SignedAggregateAndProofGloas aggregate, GossipVerdict verdict) =>
        Take(GloasAggregateAndProofReceived, aggregate, verdict, static (target, message, pending) => target.TryQueueGloasAggregateAndProof(message, pending));

    public bool TryQueueAttesterSlashing(AttesterSlashing slashing, GossipVerdict verdict) =>
        Take(AttesterSlashingReceived, slashing, verdict, static (target, message, pending) => target.TryQueueAttesterSlashing(message, pending));

    public bool TryQueueGloasAttesterSlashing(AttesterSlashingGloas slashing, GossipVerdict verdict) =>
        Take(GloasAttesterSlashingReceived, slashing, verdict, static (target, message, pending) => target.TryQueueGloasAttesterSlashing(message, pending));

    public bool TryQueueExecutionPayloadEnvelope(SignedExecutionPayloadEnvelope envelope, GossipVerdict verdict) =>
        Take(ExecutionPayloadEnvelopeReceived, envelope, verdict, static (target, message, pending) => target.TryQueueExecutionPayloadEnvelope(message, pending));

    public bool TryQueuePayloadAttestationMessage(PayloadAttestationMessage vote, GossipVerdict verdict) =>
        Take(PayloadAttestationMessageReceived, vote, verdict, static (target, message, pending) => target.TryQueuePayloadAttestationMessage(message, pending));

    public void OnAcceptedAttestation(Attestation attestation)
    {
        AttestationReceived?.Invoke(attestation);
        Target?.OnAcceptedAttestation(attestation);
    }

    private bool Take<T>(Action<T, GossipVerdict>? received, T message, GossipVerdict verdict, Func<IGossipConsumer, T, GossipVerdict, bool> forward)
    {
        received?.Invoke(message, verdict);
        if (Target is { } target)
        {
            return forward(target, message, verdict);
        }

        return !Refuses;
    }
}
