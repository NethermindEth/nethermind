// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Types;
using Nethermind.Libp2p.Core;

namespace Nethermind.BeaconChain.Test.P2P;

/// <summary>Serves every peer and ignores what they do, for a host with no peer manager.</summary>
public sealed class AdmitAllInboundPeers : IInboundPeerPolicy
{
    public static readonly Lazy<IInboundPeerPolicy> Instance = new(new AdmitAllInboundPeers());

    public bool IsAdmitted(PeerId peerId) => true;

    public void OnInboundStatus(PeerId peerId, StatusMessageV2 status) { }

    public void ReportInboundViolation(PeerId peerId, string detail) { }

    public void ReportRejectedGossip(PeerId peerId, string detail) { }
}
