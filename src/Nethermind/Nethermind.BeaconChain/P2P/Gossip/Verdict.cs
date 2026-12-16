// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>What the checks of a gossip message found; unlike <see cref="GossipVerdict"/>, it is not yet given to the pubsub router.</summary>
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

    /// <summary>The verdict on a message for <paramref name="slot"/> that came too early, or <c>null</c> once the slot has started, within <see cref="GossipRouter.MaximumGossipClockDisparityMs"/>.</summary>
    /// <remarks>An early next-slot message is deferred rather than dropped, because the pubsub library never redelivers a message id it was told to ignore.</remarks>
    public static Verdict? CheckNotFromFuture(SlotClock slotClock, ulong slot)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        if (slot <= currentSlot)
        {
            return null;
        }

        if (slot != currentSlot + 1)
        {
            return Ignore(GossipDropReason.FutureSlot);
        }

        return slotClock.MillisecondsToNextSlot <= GossipRouter.MaximumGossipClockDisparityMs ? null : DeferTo(slot);
    }
}
