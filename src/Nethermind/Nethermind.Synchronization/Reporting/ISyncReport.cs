// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.Reporting
{
    public interface ISyncReport : IDisposable
    {
        ProgressLogger FullSyncBlocksDownloaded { get; }

        ProgressLogger FastBlocksHeaders { get; }

        ProgressLogger FastBlocksBodies { get; }

        ProgressLogger FastBlocksReceipts { get; }

        ProgressLogger FastBlockAccessLists { get; }

        ProgressLogger BeaconHeaders { get; }

        SyncStatus SyncStatus { get; }

        /// <summary>Raised in order on every <see cref="SetSyncStatus"/>, even when the status stays the same.</summary>
        event EventHandler<SyncStatusChangedEventArgs> SyncStatusChanged;

        /// <summary>Replaces the flags in <paramref name="mask"/> with <paramref name="value"/> in one step.</summary>
        /// <param name="mask">The flags the caller owns. The others are kept, as the runners run in parallel.</param>
        /// <param name="value">The flags to set, all within <paramref name="mask"/>.</param>
        void SetSyncStatus(SyncStatus mask, SyncStatus value);

        /// <summary>Completes once the sync status satisfies <paramref name="predicate"/>.</summary>
        Task WaitUntilSyncStatus(Func<SyncStatus, bool> predicate, CancellationToken cancellationToken);
    }
}
