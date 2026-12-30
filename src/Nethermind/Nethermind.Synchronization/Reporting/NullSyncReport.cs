// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.Reporting
{
    public class NullSyncReport : ISyncReport
    {
        public void Dispose()
        {
        }

        public static NullSyncReport Instance = new();

        public ProgressLogger FullSyncBlocksDownloaded { get; } = new("", LimboLogs.Instance);
        public long FullSyncBlocksKnown { get; set; }
        public ProgressLogger FastBlocksHeaders { get; } = new("", LimboLogs.Instance);
        public ProgressLogger FastBlocksBodies { get; } = new("", LimboLogs.Instance);
        public ProgressLogger FastBlocksReceipts { get; } = new("", LimboLogs.Instance);
        public ProgressLogger FastBlockAccessLists { get; } = new("", LimboLogs.Instance);
        public ProgressLogger BeaconHeaders { get; } = new("", LimboLogs.Instance);

        /// <remarks>Never changes: <see cref="SetSyncStatus"/> does nothing.</remarks>
        public SyncStatus SyncStatus { get; init; }

        public event EventHandler<SyncStatusChangedEventArgs> SyncStatusChanged
        {
            add { }
            remove { }
        }

        public void SetSyncStatus(SyncStatus mask, SyncStatus value) { }

        public Task WaitUntilSyncStatus(Func<SyncStatus, bool> predicate, CancellationToken cancellationToken) =>
            predicate(SyncStatus) ? Task.CompletedTask : Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
