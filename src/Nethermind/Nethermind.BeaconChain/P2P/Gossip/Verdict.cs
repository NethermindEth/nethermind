// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>What the <see cref="IGossipMessageRules{T}"/> of a gossip message decided.</summary>
/// <param name="Settled">Whether the message is raised with <paramref name="Validity"/> given at once, rather than dropped or left to the consumer.</param>
/// <param name="Release">Undoes the claims the checks made, for a settled message its consumer refuses for local load.</param>
/// <param name="UnseenBlock">Whether the settled message waits for a block not seen yet, so it is charged to <see cref="GossipRouter.UnseenBlockEnvelopeBytes"/>.</param>
public readonly record struct Verdict(GossipDropReason Reason, MessageValidity Validity, ulong? DeferToSlot = null, bool Settled = false, Action? Release = null,
    bool UnseenBlock = false)
{
    public static Verdict Settle(MessageValidity validity, Action? release = null) => new(default, validity, Settled: true, Release: release);
    public static Verdict Reject(GossipDropReason reason) => new(reason, MessageValidity.Rejected);
    public static Verdict Ignore(GossipDropReason reason) => new(reason, MessageValidity.Ignored);
    public static Verdict Throttle(GossipDropReason reason) => new(reason, MessageValidity.Throttled);
    public static Verdict DeferTo(ulong slot) => new(GossipDropReason.FutureSlot, MessageValidity.Ignored, slot);
}
