// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.Ssz;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>The gossip rules several topics share: slot timing, the finalized checkpoint and the blocks votes name.</summary>
/// <param name="store">Where the blocks gossip messages name are read from.</param>
/// <param name="status">Where the finalized checkpoint is read from.</param>
/// <param name="failedBlocks">Roots known to have failed block validation.</param>
public sealed class GossipRules(SlotClock slotClock, ILogManager logManager, BeaconChainStore store, IBeaconChainStatusSource status, FailedBlockRoots failedBlocks)
{
    private readonly StoredBlockSlots _storedBlockSlots = new(store, slotClock, logManager.GetClassLogger<GossipRules>(), "beacon gossip stored block slots");

    /// <summary>Decodes an SSZ message.</summary>
    public static T Decode<T>(ReadOnlySpan<byte> payload) where T : ISszCodec<T>
    {
        T.Decode(payload, out T value);
        return value;
    }

    /// <summary>The first slot of the finalized epoch.</summary>
    public ulong FinalizedStartSlot => BeaconStateAccessors.ComputeStartSlotAtEpoch(status.CurrentStatus.FinalizedEpoch);

    /// <summary>Whether a message for <paramref name="slot"/> is from the future: <c>null</c> once the slot has started, a deferral for an early next-slot message.</summary>
    // Null once the slot has started, within MAXIMUM_GOSSIP_CLOCK_DISPARITY. An early next-slot message is deferred rather
    // than dropped, because the pubsub library never redelivers a message id it was told to ignore.
    public GossipCheck? CheckNotFromFuture(ulong slot)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        if (slot <= currentSlot)
        {
            return null;
        }

        if (slot != currentSlot + 1)
        {
            return GossipCheck.Ignore(GossipDropReason.FutureSlot);
        }

        return slotClock.MillisecondsToNextSlot <= GossipRouter.MaximumGossipClockDisparityMs ? null : GossipCheck.DeferTo(slot);
    }

    /// <summary>
    /// Why <paramref name="slot"/> fails altair p2p <c>is_current_slot</c>, start(slot) - MAXIMUM_GOSSIP_CLOCK_DISPARITY &lt;= now &lt;=
    /// start(slot + 1) + MAXIMUM_GOSSIP_CLOCK_DISPARITY: <see cref="GossipDropReason.FutureSlot"/> or <see cref="GossipDropReason.StaleSlot"/>;
    /// <c>null</c> when it is current.
    /// </summary>
    public static GossipDropReason? CurrentSlotRefusal(SlotClock slotClock, ulong slot)
    {
        long now = slotClock.UnixMilliseconds;
        // Checked before any slot-start time, which a wire slot near ulong.MaxValue would overflow.
        if (slot > slotClock.CurrentSlot + 1 || now + GossipRouter.MaximumGossipClockDisparityMs < slotClock.SlotStartMilliseconds(slot))
        {
            return GossipDropReason.FutureSlot;
        }

        return now > slotClock.SlotStartMilliseconds(slot + 1) + GossipRouter.MaximumGossipClockDisparityMs ? GossipDropReason.StaleSlot : null;
    }

    /// <summary>Whether the block a vote names is held: <c>null</c> when it is, an IGNORE when it is unknown and a REJECT when it failed validation.</summary>
    // ethereum/consensus-specs electra and gloas/p2p-interface.md: failed blocks have been seen even though import never stores them.
    public GossipCheck? CheckVotedBlock(Hash256 blockRoot)
    {
        bool failed = failedBlocks.Contains(blockRoot);
        if (!failed && !store.HasBlock(blockRoot))
            return GossipCheck.Ignore(GossipDropReason.UnknownBlock);

        return failed ? GossipCheck.Reject(GossipDropReason.InvalidField) : null;
    }

    /// <inheritdoc cref="StoredBlockSlots.TryRead"/>
    public bool TryReadBlockSlot(Hash256 root, PerSlotBudget budget, out ulong slot) => _storedBlockSlots.TryRead(root, budget, out slot);
}
