// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <inheritdoc/>
public sealed class SlotTimer(SlotClock slotClock) : ISlotTimer
{
    /// <inheritdoc/>
    public async Task WaitUntil(long unixMilliseconds, CancellationToken cancellationToken)
    {
        // Timers can fire marginally early, and a duty must not be performed before its deadline.
        for (long remaining = unixMilliseconds - slotClock.UnixMilliseconds; remaining > 0; remaining = unixMilliseconds - slotClock.UnixMilliseconds)
            await Task.Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
    }
}
