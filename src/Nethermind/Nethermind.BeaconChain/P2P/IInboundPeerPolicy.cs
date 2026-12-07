// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Decides which remote peers <see cref="BeaconP2P"/> serves data requests to, and receives what they did on inbound requests and gossip.</summary>
public interface IInboundPeerPolicy
{
    /// <summary>Whether <paramref name="peerId"/> may make data requests; Status, Ping, MetaData and Goodbye stay open to every session, as admission needs them.</summary>
    bool IsAdmitted(PeerId peerId);

    /// <summary>Records the status <paramref name="peerId"/> sent in its own status request, which this node answered.</summary>
    void OnInboundStatus(PeerId peerId, StatusMessageV2 status);

    /// <summary>Records a protocol violation by an inbound requester.</summary>
    void ReportInboundViolation(PeerId peerId, string detail);

    /// <summary>Records gossip from <paramref name="peerId"/> that failed validation.</summary>
    void ReportRejectedGossip(PeerId peerId, string detail);
}
