// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;

namespace Nethermind.Synchronization.ParallelSync;

/// <inheritdoc cref="ISyncStatusTracker"/>
public sealed class SyncStatusTracker(ILogManager logManager) : ISyncStatusTracker
{
    private readonly ILogger _logger = logManager.GetClassLogger<SyncStatusTracker>();
    private readonly Lock _lock = new();
    private volatile SyncStatus _current = SyncStatus.Disconnected;

    public event EventHandler<SyncStatusChangedEventArgs>? Changed;

    public SyncStatus Current => _current;

    public void SetSyncStatus(SyncStatus mask, SyncStatus value)
    {
        lock (_lock)
        {
            SyncStatus previous = _current;
            _current = (previous & ~mask) | value;
            try
            {
                Changed?.Invoke(this, new SyncStatusChangedEventArgs(previous, _current));
            }
            catch (Exception e)
            {
                // A failing subscriber must not stop the download that reports its status.
                if (_logger.IsError) _logger.Error("Sync status subscriber failed", e);
            }
        }
    }

    public async Task WaitUntil(Func<SyncStatus, bool> predicate, CancellationToken cancellationToken)
    {
        TaskCompletionSource completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? _, SyncStatusChangedEventArgs args)
        {
            if (predicate(args.Current)) completionSource.TrySetResult();
        }

        Changed += OnChanged;
        try
        {
            if (predicate(Current)) return;
            await completionSource.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            Changed -= OnChanged;
        }
    }
}
