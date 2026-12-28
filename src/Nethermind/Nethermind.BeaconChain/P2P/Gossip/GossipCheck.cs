// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The outcome of a <see cref="IGossipMessageHandler{T}"/> check that did not simply pass.</summary>
/// <param name="Settled">Whether the message is raised with <paramref name="Validity"/> given at once, rather than dropped or left to the consumer.</param>
/// <param name="Release">Undoes the claims the checks made, for a settled message its consumer refuses for local load.</param>
/// <param name="UnseenBlock">Whether the settled message waits for a block not seen yet, so it is charged to <see cref="GossipRouter.UnseenBlockEnvelopeBytes"/>.</param>
public readonly record struct GossipCheck(GossipDropReason Reason, MessageValidity Validity, ulong? DeferToSlot = null, bool Settled = false, Action? Release = null,
    bool UnseenBlock = false)
{
    public static GossipCheck Settle(MessageValidity validity, Action? release = null) => new(default, validity, Settled: true, Release: release);
    public static GossipCheck Reject(GossipDropReason reason) => new(reason, MessageValidity.Rejected);
    public static GossipCheck Ignore(GossipDropReason reason) => new(reason, MessageValidity.Ignored);
    public static GossipCheck Throttle(GossipDropReason reason) => new(reason, MessageValidity.Throttled);
    public static GossipCheck DeferTo(ulong slot) => new(GossipDropReason.FutureSlot, MessageValidity.Ignored, slot);
}
