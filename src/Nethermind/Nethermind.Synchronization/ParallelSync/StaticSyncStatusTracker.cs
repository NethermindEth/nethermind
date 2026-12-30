// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Synchronization.ParallelSync
{
    public class StaticSyncStatusTracker(SyncStatus syncStatus) : ISyncStatusTracker
    {
        public static StaticSyncStatusTracker Full { get; } = new(SyncStatus.Full);

        public static StaticSyncStatusTracker StateNodesWithFastBlocks { get; } = new(SyncStatus.StateNodes | SyncStatus.FastBlocks);

        public SyncStatus Current { get; } = syncStatus;

        public event EventHandler<SyncStatusChangedEventArgs> Changed
        {
            add { }
            remove { }
        }

        public void SetSyncStatus(SyncStatus mask, SyncStatus value) { }

        public Task WaitUntil(Func<SyncStatus, bool> predicate, CancellationToken cancellationToken) =>
            predicate(Current) ? Task.CompletedTask : Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
