// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;

namespace Nethermind.BeaconChain.StateTransition;

public static partial class SlotProcessing
{
    /// <summary>Advances the state to <paramref name="targetSlot"/>, running epoch processing at epoch boundaries.</summary>
    /// <exception cref="BeaconStateException">The state is already at or past <paramref name="targetSlot"/>.</exception>
    public static partial void ProcessSlots(ForkState state, ulong targetSlot, EpochCache cache)
    {
        if (state.Slot >= targetSlot)
            throw new BeaconStateException($"Cannot advance state at slot {state.Slot} to non-future slot {targetSlot}");

        bool onlySlotChanges = false;
        while (state.Slot < targetSlot)
        {
            ProcessSlot(state, cache.Hasher, onlySlotChanges);
            // Process the epoch on the start slot of the next epoch.
            onlySlotChanges = (state.Slot + 1) % Presets.SlotsPerEpoch != 0;
            if (!onlySlotChanges)
            {
                long epochStarted = Stopwatch.GetTimestamp();
                ForkEpochProcessing.ProcessEpoch(state, cache);
                Metrics.ObserveMicros(Metrics.BeaconChainEpochProcessingMicros, epochStarted);
            }
            state.Slot++;
        }
    }
}
