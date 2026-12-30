// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization;

/// <summary>
/// Attributes wall-clock time to each active <see cref="SyncStatus"/> and publishes the running totals
/// into <see cref="Metrics.SyncTimeInModeSeconds"/> (Prometheus label <c>sync_mode</c>).
/// </summary>
/// <remarks>
/// The elapsed interval is flushed both when <see cref="ISyncStatusTracker.Changed"/> fires (precise
/// attribution at transitions) and on every metrics-update tick via <see cref="UpdateMetrics"/> (so a
/// long-running mode keeps updating between transitions rather than only when it ends). Because
/// <see cref="SyncStatus"/> is a flag set and several stages can run in parallel, an interval is added to
/// every active reportable flag, so the per-mode totals can sum to more than the wall-clock sync time.
/// </remarks>
public sealed class SyncTimeInModeTracker : IDisposable
{
    // SyncStatus.FastSync is left out, as it only spans the downloads reported here.
    private static readonly SyncStatus[] ReportableModes =
    [
        SyncStatus.WaitingForBlock,
        SyncStatus.Disconnected,
        SyncStatus.FastHeaders,
        SyncStatus.FastBodies,
        SyncStatus.FastReceipts,
        SyncStatus.FastBlockAccessLists,
        SyncStatus.StateNodes,
        SyncStatus.Full,
        SyncStatus.BeaconHeaders,
        SyncStatus.StateWaiting,
        SyncStatus.SnapRanges,
        SyncStatus.StateHealing,
        SyncStatus.StateVerifying,
    ];

    private readonly ISyncStatusTracker _syncStatusTracker;
    private readonly Func<long> _getTimestamp;
    private readonly Lock _lock = new();
    private readonly Dictionary<SyncStatus, double> _secondsByMode = [];

    private SyncStatus _currentMode;
    private long _lastTimestamp;

    public SyncTimeInModeTracker(ISyncStatusTracker syncStatusTracker)
        : this(syncStatusTracker, Stopwatch.GetTimestamp)
    {
    }

    internal SyncTimeInModeTracker(ISyncStatusTracker syncStatusTracker, Func<long> getTimestamp)
    {
        _syncStatusTracker = syncStatusTracker;
        _getTimestamp = getTimestamp;
        _currentMode = syncStatusTracker.Current;
        _lastTimestamp = _getTimestamp();

        foreach (SyncStatus mode in ReportableModes)
        {
            _secondsByMode[mode] = 0;
            Metrics.SyncTimeInModeSeconds.TryAdd(mode, 0);
        }

        _syncStatusTracker.Changed += OnSyncModeChanged;
    }

    /// <summary>
    /// Flushes the time elapsed since the last flush into the current mode's buckets. Intended to be
    /// registered as a periodic metrics-update action so in-progress modes update on every scrape.
    /// </summary>
    public void UpdateMetrics()
    {
        lock (_lock)
        {
            Flush();
        }
    }

    public void Dispose() => _syncStatusTracker.Changed -= OnSyncModeChanged;

    private void OnSyncModeChanged(object? sender, SyncStatusChangedEventArgs e)
    {
        lock (_lock)
        {
            Flush();
            _currentMode = e.Current;
        }
    }

    private void Flush()
    {
        long now = _getTimestamp();
        double elapsedSeconds = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
        _lastTimestamp = now;

        if (elapsedSeconds <= 0) return;

        foreach (SyncStatus mode in ReportableModes)
        {
            if ((_currentMode & mode) == mode)
            {
                double total = _secondsByMode[mode] + elapsedSeconds;
                _secondsByMode[mode] = total;
                Metrics.SyncTimeInModeSeconds[mode] = (long)total;
            }
        }
    }
}
