// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.ValidatorClient;

namespace Nethermind.BeaconChain.Test.ValidatorClient;

/// <summary>Waits by calling <paramref name="delay"/>, which advances the manual clock of <paramref name="slotClock"/> instead of sleeping.</summary>
public sealed class ManualSlotTimer(SlotClock slotClock, Func<TimeSpan, CancellationToken, Task> delay) : ISlotTimer
{
    public Task WaitUntil(long unixMilliseconds, CancellationToken cancellationToken)
    {
        long remaining = unixMilliseconds - slotClock.UnixMilliseconds;
        return remaining > 0 ? delay(TimeSpan.FromMilliseconds(remaining), cancellationToken) : Task.CompletedTask;
    }
}
