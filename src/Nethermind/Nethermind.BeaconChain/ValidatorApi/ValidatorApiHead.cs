// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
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
/// <para>A Gloas epoch is refused as not supported. On a Gloas head only the validator registry and the duties of earlier epochs are served.</para>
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
    internal (HeadSnapshot Head, ForkedBeaconState State) RequireHeadState()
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

    internal void RequireDutyEpoch(ulong epoch)
    {
        if (epoch > slotClock.CurrentEpoch + 1) throw InvalidRequest($"Epoch {epoch} is more than one epoch after the current epoch {slotClock.CurrentEpoch}.");
        RefuseGloas(epoch);
    }

    internal void RefuseGloas(ulong epoch)
    {
        if (epoch >= spec.GloasForkEpoch) throw NotSupported($"Epoch {epoch} is a Gloas epoch; this node serves validator duties up to Fulu.");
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
    internal static Hash256 DependentRoot(HeadSnapshot head, ForkedBeaconState state, ulong epoch) =>
        BlockRootAtSlot(head, state, epoch > 1 ? BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch - 1) - 1 : 0);

    /// <summary>The latest block at or before <paramref name="slot"/> on the head's chain, as the head state advanced to that slot names it.</summary>
    internal static Hash256 BlockRootAtSlot(HeadSnapshot head, ForkedBeaconState state, ulong slot) =>
        slot >= state.Slot ? head.Status.HeadRoot! : state.GetBlockRootAtSlot(slot);

    internal static BeaconNodeApiException NotServed(string route) => NotSupported($"{route} is not served by this node yet.");
    internal static BeaconNodeApiException NotSupported(string message) => new(BeaconNodeApiError.NotSupported, message);
    internal static BeaconNodeApiException NotReady(string message) => new(BeaconNodeApiError.NotReady, message);
    internal static BeaconNodeApiException InvalidRequest(string message) => new(BeaconNodeApiError.InvalidRequest, message);
}
