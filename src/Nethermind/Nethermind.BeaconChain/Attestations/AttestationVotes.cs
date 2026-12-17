// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Collections;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>Has fork choice apply the unaggregated attestations that passed <see cref="SingleAttestationValidator"/>, received on a subnet or submitted locally.</summary>
public sealed class AttestationVotes(IBeaconSyncOrchestrator orchestrator, ILogManager logManager)
{
    private static readonly StringLabel GossipAttestationRejected = new("gossip_attestation");

    private readonly ILogger _logger = logManager.GetClassLogger<AttestationVotes>();

    /// <summary>Queues <paramref name="attestation"/> until fork choice reached its slot; one fork choice then refuses is counted and dropped.</summary>
    /// <returns><c>false</c> when the vote queue is full and the attestation is dropped.</returns>
    public bool Queue(Attestation attestation) => orchestrator.QueueWork(state => Apply(state, attestation), attestation.Data!.Slot);

    private void Apply(IForkChoiceState state, Attestation attestation)
    {
        try
        {
            state.OnAttestation(attestation, isFromBlock: false, verifySignature: true);
        }
        catch (Exception e)
        {
            Metrics.BeaconChainForkChoiceRejections.Increment(GossipAttestationRejected);
            if (_logger.IsTrace) _logger.Trace($"Rejected gossip attestation: {e.Message}");
        }
    }
}
