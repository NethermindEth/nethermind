// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.BeaconChain.Spec;
using Nethermind.Core;

namespace Nethermind.BeaconChain.Sync;

/// <summary>Wall-clock slot source derived from the spec genesis time and slot duration.</summary>
/// <remarks>Times before genesis map to slot 0; all values are computed on demand from <see cref="ITimestamper"/>.</remarks>
public class SlotClock(BeaconChainSpec spec, ITimestamper timestamper)
{
    private readonly long _genesisMilliseconds = (long)spec.GenesisTime * 1000;
    private readonly long _slotMilliseconds = (long)spec.SecondsPerSlot * 1000;

    /// <summary>The current unix time in milliseconds.</summary>
    public long UnixMilliseconds => timestamper.UtcNowOffset.ToUnixTimeMilliseconds();

    public ulong CurrentSlot
    {
        get
        {
            long sinceGenesis = UnixMilliseconds - _genesisMilliseconds;
            return sinceGenesis <= 0 ? 0 : (ulong)(sinceGenesis / _slotMilliseconds);
        }
    }

    public ulong CurrentEpoch => spec.GetEpoch(CurrentSlot);

    /// <summary>Time elapsed since the start of the current slot; zero before genesis.</summary>
    public TimeSpan TimeIntoSlot
    {
        get
        {
            long sinceGenesis = UnixMilliseconds - _genesisMilliseconds;
            return sinceGenesis <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(sinceGenesis % _slotMilliseconds);
        }
    }

    /// <summary>Milliseconds until the next slot starts (until genesis when before genesis); always positive.</summary>
    public long MillisecondsToNextSlot
    {
        get
        {
            long sinceGenesis = UnixMilliseconds - _genesisMilliseconds;
            return sinceGenesis < 0 ? -sinceGenesis : _slotMilliseconds - sinceGenesis % _slotMilliseconds;
        }
    }

    /// <summary>Slots <paramref name="headSlot"/> lags the wall clock by; zero when it is not behind.</summary>
    internal ulong SyncDistance(ulong headSlot) => CurrentSlot is var wallSlot && wallSlot > headSlot ? wallSlot - headSlot : 0;

    /// <summary>Whether a head <paramref name="distance"/> slots behind the wall clock counts as syncing.</summary>
    /// <remarks>A head within one epoch counts as caught up, as in Lighthouse, so a few missed proposals do not stop validator duties.</remarks>
    internal bool IsSyncing(ulong distance) => distance > spec.SlotsPerEpoch;

    /// <summary>The unix time in milliseconds at which <paramref name="slot"/> starts.</summary>
    public long SlotStartMilliseconds(ulong slot) => _genesisMilliseconds + (long)slot * _slotMilliseconds;

    /// <summary>Yields the current slot at the start of every slot.</summary>
    /// <param name="lastSlot">The slot the caller last ticked; a current slot past it is yielded at once, before the next boundary.</param>
    /// <remarks>
    /// The first value is the current slot when it is past <paramref name="lastSlot"/>, else the next slot boundary observed after
    /// enumeration starts (slot 0 when starting before genesis). Slots whose boundary passes while the consumer is still processing
    /// the previous tick are skipped, so the yielded value is always the slot in progress.
    /// </remarks>
    public async IAsyncEnumerable<ulong> SlotTicks(ulong lastSlot, [EnumeratorCancellation] CancellationToken token)
    {
        long now = UnixMilliseconds;
        if (now >= _genesisMilliseconds && CurrentSlot > lastSlot) yield return CurrentSlot;
        while (true)
        {
            now = UnixMilliseconds;
            long nextSlotStart = now < _genesisMilliseconds ? _genesisMilliseconds : SlotStartMilliseconds(CurrentSlot + 1);
            // Loop because timers can fire marginally before the requested due time.
            while (now < nextSlotStart)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(nextSlotStart - now), token);
                now = UnixMilliseconds;
            }

            yield return CurrentSlot;
        }
    }
}
