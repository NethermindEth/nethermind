// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Synchronization.ParallelSync;

/// <summary>Holds the <see cref="SyncStatus"/> that the sync runners report.</summary>
public interface ISyncStatusTracker
{
    SyncStatus Current { get; }

    /// <summary>Replaces the flags in <paramref name="mask"/> with <paramref name="value"/> in one step.</summary>
    /// <param name="mask">The flags the caller owns. The others are kept, as the runners run in parallel.</param>
    /// <param name="value">The flags to set, all within <paramref name="mask"/>.</param>
    void SetSyncStatus(SyncStatus mask, SyncStatus value);
}
