// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.Sync;

/// <summary>What the beacon sync worker offers to the components that join gossip topics of their own.</summary>
public interface IBeaconSyncOrchestrator
{
    /// <summary>Raised on the worker with each slot it ticks once gossip has started, after the topics of the fork digests in effect are joined.</summary>
    event Action<ulong>? GossipSlotStarted;

    /// <summary>Queues an attestation that passed the <c>beacon_attestation_{subnet_id}</c> gossip checks for fork choice on the worker, with the gossip votes.</summary>
    /// <returns><c>false</c> when the vote queue is full and the attestation is dropped.</returns>
    bool QueueGossipAttestation(Attestation attestation);
}
