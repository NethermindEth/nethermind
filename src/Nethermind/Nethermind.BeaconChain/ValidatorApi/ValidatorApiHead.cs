// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.ValidatorApi;

/// <summary>The published head every validator API service reads, and the refusals they share for what that head cannot answer.</summary>
/// <remarks>
/// <para>
/// Every call reads one <see cref="HeadSnapshot"/>, whose post-state and fork-choice copy are never mutated after publication,
/// so no call waits for the import worker.
/// </para>
/// <para>
/// The worker captures head states only while <see cref="HeadSnapshotHolder.CaptureState"/> is set. The first call that needs
/// one sets it, so a node without a validator client pays nothing, and that call is refused as not ready.
/// </para>
/// </remarks>
public sealed class ValidatorApiHead(BeaconChainSpec spec, SlotClock slotClock, HeadSnapshotHolder headSnapshots, IEngineDriver engine, IBeaconP2P p2p)
{
    internal SyncingStatus Status(HeadSnapshot? head)
    {
        ulong headSlot = head?.Status.HeadSlot ?? 0;
        ulong distance = slotClock.SyncDistance(headSlot);
        return new SyncingStatus(headSlot, distance, head is null || slotClock.IsSyncing(distance), head is not { ExecutionInSync: true }, !engine.IsAvailable);
    }

    /// <summary>The published head and its post-state, frozen for one call.</summary>
    public (HeadSnapshot Head, ForkedBeaconState State) RequireHeadState()
    {
        HeadSnapshot head = headSnapshots.Current ?? throw NotReady("The node has no head yet.");
        return (head, head.State ?? throw StartCapturingHeadState());
    }

    /// <summary><see cref="RequireHeadState"/> for a call served only on a Fulu head.</summary>
    public (HeadSnapshot Head, ForkedBeaconState.OfFulu State) RequireFuluHeadState()
    {
        (HeadSnapshot head, ForkedBeaconState state) = RequireHeadState();
        return (head, state as ForkedBeaconState.OfFulu ?? throw NotSupported("The head is a Gloas block; this node serves this call up to Fulu."));
    }

    /// <summary><see cref="RequireHeadState"/> for the duties of <paramref name="epoch"/>, which must be the previous, current or next epoch of the head.</summary>
    public (HeadSnapshot Head, ForkedBeaconState State) RequireDutyHeadState(ulong epoch)
    {
        RequireDutyEpoch(epoch);
        (HeadSnapshot head, ForkedBeaconState state) = RequireHeadState();
        ulong headEpoch = state.GetCurrentEpoch();
        // MIN_SEED_LOOKAHEAD: a state knows the committees of its previous, current and next epochs.
        if (epoch > headEpoch + 1) throw NotReady($"The head at epoch {headEpoch} is too far behind to know the duties of epoch {epoch}.");
        if (epoch + 1 < headEpoch) throw InvalidRequest($"Epoch {epoch} is before the previous epoch of the head at epoch {headEpoch}.");
        return (head, state);
    }

    /// <summary><see cref="RequireDutyHeadState"/> for a duty that Gloas introduced, which only a Gloas head knows.</summary>
    public (HeadSnapshot Head, ForkedBeaconState.OfGloas State) RequireGloasDutyHeadState(ulong epoch)
    {
        if (epoch < spec.GloasForkEpoch) throw InvalidRequest($"Epoch {epoch} is before the Gloas fork.");
        (HeadSnapshot head, ForkedBeaconState state) = RequireDutyHeadState(epoch);
        return (head, state as ForkedBeaconState.OfGloas ?? throw NotReady($"The head is a block before Gloas, which does not know the duties of epoch {epoch}."));
    }

    /// <summary>Checks that a block of <paramref name="slot"/> can be built on the published head: synced, verified and before the slot.</summary>
    public void RequireHeadToBuildOn(ulong slot)
    {
        SyncingStatus status = Status(RequireHeadState().Head);
        if (status.IsSyncing || status.IsOptimistic) throw NotReady(status.IsSyncing ? $"The node is syncing: its head is {status.SyncDistance} slots behind." : "The head's execution payload is not yet verified.");
        if (slot <= status.HeadSlot) throw InvalidRequest($"Slot {slot} is not after the head at slot {status.HeadSlot}.");
    }

    internal void RequireDutyEpoch(ulong epoch)
    {
        if (epoch > slotClock.CurrentEpoch + 1) throw InvalidRequest($"Epoch {epoch} is more than one epoch after the current epoch {slotClock.CurrentEpoch}.");
    }

    internal void RefuseGloas(ulong epoch)
    {
        if (epoch >= spec.GloasForkEpoch) throw NotSupported($"Epoch {epoch} is a Gloas epoch; this node serves this duty up to Fulu.");
    }

    /// <returns>Why the message was not published, or <c>null</c>.</returns>
    internal string? Publish(string topic, byte[] message, string what)
    {
        try
        {
            p2p.Publish(topic, message);
            return null;
        }
        catch (InvalidOperationException e)
        {
            return $"The {what} was not published: {e.Message}";
        }
    }

    private BeaconNodeApiException StartCapturingHeadState()
    {
        headSnapshots.CaptureState = true;
        return NotReady("The head state is not captured yet; it is from the next head update on.");
    }

    /// <summary><c>get_block_root_at_slot(state, compute_start_slot_at_epoch(epoch - 1) - 1)</c> on the head's chain, or the genesis block root when that underflows.</summary>
    public static Hash256 DependentRoot(HeadSnapshot head, ForkedBeaconState state, ulong epoch) =>
        BlockRootAtSlot(head, state, epoch > 1 ? BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch - 1) - 1 : 0);

    /// <summary>The latest block at or before <paramref name="slot"/> on the head's chain, as the head state advanced to that slot names it.</summary>
    public static Hash256 BlockRootAtSlot(HeadSnapshot head, ForkedBeaconState state, ulong slot) =>
        slot >= state.Slot ? head.Status.HeadRoot! : state.GetBlockRootAtSlot(slot);

    internal static BeaconNodeApiException NotServed(string route) => NotSupported($"{route} is not served by this node yet.");
    internal static BeaconNodeApiException NotSupported(string message) => new(BeaconNodeApiError.NotSupported, message);
    internal static BeaconNodeApiException NotReady(string message) => new(BeaconNodeApiError.NotReady, message);
    internal static BeaconNodeApiException InvalidRequest(string message) => new(BeaconNodeApiError.InvalidRequest, message);
}
