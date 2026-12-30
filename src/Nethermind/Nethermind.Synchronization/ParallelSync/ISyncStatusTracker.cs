// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Synchronization.ParallelSync;

/// <summary>Holds the <see cref="SyncStatus"/> that the sync mode selector and the sync runners set.</summary>
public interface ISyncStatusTracker
{
    SyncStatus Current { get; }

    /// <summary>Raised in order on every <see cref="SetSyncStatus"/>, even when the status stays the same.</summary>
    event EventHandler<SyncStatusChangedEventArgs> Changed;

    /// <summary>Replaces the flags in <paramref name="mask"/> with <paramref name="value"/> in one step.</summary>
    /// <param name="mask">The flags the caller owns. The others are kept, as the runners run in parallel.</param>
    /// <param name="value">The flags to set, all within <paramref name="mask"/>.</param>
    void SetSyncStatus(SyncStatus mask, SyncStatus value);

    /// <summary>Completes once the status satisfies <paramref name="predicate"/>.</summary>
    Task WaitUntil(Func<SyncStatus, bool> predicate, CancellationToken cancellationToken);
}
