// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.ParallelSync;

[Parallelizable(ParallelScope.All)]
public class SyncStatusTrackerTests
{
    [Test]
    public void Replaces_only_the_masked_flags_and_always_raises_the_change()
    {
        SyncStatusTracker tracker = new(LimboLogs.Instance);
        List<(SyncStatus Previous, SyncStatus Current)> changes = [];
        tracker.Changed += (_, args) => changes.Add((args.Previous, args.Current));
        tracker.Changed += static (_, _) => throw new InvalidOperationException("subscriber failed");

        tracker.SetSyncStatus(SyncStatus.FastBodies, SyncStatus.FastBodies);
        tracker.SetSyncStatus(SyncStatus.Selected, SyncStatus.Full);
        tracker.SetSyncStatus(SyncStatus.Selected, SyncStatus.Full);

        const SyncStatus fullWithBodies = SyncStatus.Full | SyncStatus.FastBodies;
        Assert.That(changes, Is.EqualTo(new[]
        {
            (SyncStatus.Disconnected, SyncStatus.Disconnected | SyncStatus.FastBodies),
            (SyncStatus.Disconnected | SyncStatus.FastBodies, fullWithBodies),
            (fullWithBodies, fullWithBodies)
        }));
    }

    [Test, CancelAfter(10_000)]
    public async Task Waits_until_the_status_matches(CancellationToken token)
    {
        SyncStatusTracker tracker = new(LimboLogs.Instance);
        await tracker.WaitUntil(static status => status == SyncStatus.Disconnected, token);

        Task wait = tracker.WaitUntil(static status => status.NotSyncing(), token);
        Assert.That(wait.IsCompleted, Is.True);

        tracker.SetSyncStatus(SyncStatus.Selected | SyncStatus.FastReceipts, SyncStatus.WaitingForBlock | SyncStatus.FastReceipts);
        wait = tracker.WaitUntil(static status => status.NotSyncing(), token);
        Assert.That(wait.IsCompleted, Is.False);

        tracker.SetSyncStatus(SyncStatus.FastReceipts, SyncStatus.None);
        await wait.WaitAsync(token);

        Assert.That(async () => await tracker.WaitUntil(static _ => false, new CancellationToken(true)), Throws.InstanceOf<OperationCanceledException>());
    }
}
