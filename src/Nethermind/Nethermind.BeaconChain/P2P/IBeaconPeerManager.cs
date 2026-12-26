// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.Discovery;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Dials beacon chain peers, maintains the connected ones and offers those usable for sync.</summary>
public interface IBeaconPeerManager
{
    /// <summary>The number of connected, status-exchanged peers.</summary>
    int PeerCount { get; }

    /// <summary>Every peer this implementer currently knows about.</summary>
    IReadOnlyList<PeerRecord> Peers { get; }

    /// <summary>Raised once a peer is admitted and its custody is known, so a waiter can ask it without waiting for its next poll.</summary>
    event Action<IBeaconSyncPeer>? PeerAdmitted;

    /// <summary>Maintains the connected peers until <paramref name="token"/> is cancelled.</summary>
    Task Run(CancellationToken token);

    /// <summary>Dials discovered candidates, at most <see cref="IBeaconChainConfig.MaxConcurrentOutboundDials"/> at once, while the pool has room; returns once every dial has ended.</summary>
    Task DialDiscoveredPeersAsync(IAsyncEnumerable<BeaconPeerCandidate> candidates, CancellationToken token);

    /// <summary>Returns peers advertising a head at or past <paramref name="minHeadSlot"/>, best head first, leaving out peers whose requests keep failing while any other peer is usable and listing peers that just failed a request after the others (see <see cref="IBeaconSyncPeer.ReportFailure"/>).</summary>
    IReadOnlyList<IBeaconSyncPeer> GetBestPeers(ulong minHeadSlot);

    /// <summary>Tells the pool the chain has reached at least <paramref name="slot"/>, so peers whose last <c>status</c> head is behind it are asked again.</summary>
    /// <remarks>A pool may then return from <see cref="GetBestPeers"/> a peer whose last status is behind the slot asked for, when that status could not be refreshed.</remarks>
    /// <param name="reason">Why the node believes the chain is past its peers, for the log.</param>
    void RefreshStatusesBehind(ulong slot, string reason);

    /// <summary>Asks again for the <c>status</c> of peers whose last head is behind <paramref name="slot"/>, without claiming the chain has reached it.</summary>
    /// <remarks>Unlike <see cref="RefreshStatusesBehind"/>, a peer whose status then cannot be refreshed is not offered past its last head: the slot may be empty.</remarks>
    /// <param name="reason">Why the statuses are asked for, for the log.</param>
    void RefreshStatusesBelow(ulong slot, string reason);

    /// <summary>Looks up one peer by its libp2p peer id. Returns <c>false</c> for an empty id or an
    /// id this implementer has no record of - never a record for an unresolved identity.</summary>
    bool TryGetPeer(string peerId, out PeerRecord peer);
}
