// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;

namespace Nethermind.BeaconChain.Test;

/// <summary>Offers the peers a test gives it and never dials; its loops wait for cancellation, as the real ones do.</summary>
internal abstract class StubPeerManager : IBeaconPeerManager
{
    public int PeerCount => 0;
    public IReadOnlyList<PeerRecord> Peers => [];
    public virtual event Action<IBeaconSyncPeer>? PeerAdmitted { add { } remove { } }
    public Task Run(CancellationToken token) => Task.Delay(Timeout.Infinite, token);
    public Task DialDiscoveredPeersAsync(IAsyncEnumerable<BeaconPeerCandidate> candidates, CancellationToken token) => Task.Delay(Timeout.Infinite, token);
    public abstract IReadOnlyList<IBeaconSyncPeer> GetBestPeers(ulong minHeadSlot);
    public virtual void RefreshStatusesBehind(ulong slot, string reason) { }
    public virtual void RefreshStatusesBelow(ulong slot, string reason) { }

    public bool TryGetPeer(string peerId, out PeerRecord peer)
    {
        peer = default;
        return false;
    }
}
