// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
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

    /// <summary>Queues <paramref name="work"/> to run on the worker with the gossip votes, once fork choice reached every slot ticked before it.</summary>
    /// <remarks>The worker updates the head after <paramref name="work"/> when that made it stale.</remarks>
    /// <param name="work">Must not keep the state it is given, which is only safe to use on the worker.</param>
    /// <returns><c>false</c> when the vote queue is full and <paramref name="work"/> is dropped.</returns>
    bool QueueWork(Action<IForkChoiceState> work);
}
