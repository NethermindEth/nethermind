// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using System.Threading;

namespace Nethermind.Synchronization.ParallelSync;

/// <inheritdoc cref="ISyncStatusTracker"/>
public sealed class SyncStatusTracker : ISyncStatusTracker
{
    private static readonly SyncStatus[] SingleFlags = Array.FindAll(Enum.GetValues<SyncStatus>(), static status => BitOperations.IsPow2((int)status));

    private readonly Lock _lock = new();
    private volatile SyncStatus _current;

    public SyncStatus Current => _current;

    public void SetSyncStatus(SyncStatus mask, SyncStatus value)
    {
        lock (_lock)
        {
            SyncStatus updated = (_current & ~mask) | value;
            _current = updated;
            foreach (SyncStatus flag in SingleFlags)
            {
                Metrics.ActiveSyncStatus[flag] = (updated & flag) != 0 ? 1 : 0;
            }
        }
    }
}
