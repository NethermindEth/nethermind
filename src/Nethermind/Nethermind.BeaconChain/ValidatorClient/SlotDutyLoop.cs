// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.ValidatorClient;

/// <summary>Performs the duties of one slot after another in the background, for a duty runner that owns it.</summary>
/// <param name="name">The duties, as the start of a log line.</param>
public sealed class SlotDutyLoop(string name, SlotClock slotClock, ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private CancellationTokenRegistration _driverStopped;
    private Task _run = Task.CompletedTask;

    /// <summary>Calls <paramref name="performSlot"/> for each slot from the current one on, until <see cref="StopAsync"/> is called or <paramref name="driverStopping"/> is cancelled.</summary>
    /// <remarks>Slots that pass while an earlier one is still performed are skipped.</remarks>
    /// <returns>The background run, which ends without faulting once stopped.</returns>
    public Task Start(Func<ulong, CancellationToken, Task> performSlot, CancellationToken driverStopping)
    {
        CancellationToken cancellationToken = _stopping.Token;
        _driverStopped = driverStopping.Register(static state => _ = ((CancellationTokenSource)state!).CancelAsync(), _stopping);
        return _run = Task.Run(() => RunAsync(performSlot, cancellationToken), CancellationToken.None);
    }

    /// <summary>Stops the loop and waits until the slot being performed has ended.</summary>
    public async Task StopAsync()
    {
        await _stopping.CancelAsync();
        await _run;
    }

    public void Dispose()
    {
        _driverStopped.Dispose();
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private async Task RunAsync(Func<ulong, CancellationToken, Task> performSlot, CancellationToken cancellationToken)
    {
        try
        {
            for (ulong slot = slotClock.CurrentSlot; ; slot = Math.Max(slot + 1, slotClock.CurrentSlot))
                await performSlot(slot, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }

        if (logger.IsInfo) logger.Info($"{name} stopped");
    }
}
