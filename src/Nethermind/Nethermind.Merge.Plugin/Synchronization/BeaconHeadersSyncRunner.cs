// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Merge.Plugin.Synchronization;

/// <summary>Downloads the headers below the beacon pivot each time the sync enters <see cref="SyncMode.BeaconHeaders"/>.</summary>
/// <remarks>
/// A pass stops when the mode leaves or the pivot changes, and the next one starts over from the lowest inserted
/// beacon header.
/// </remarks>
public sealed class BeaconHeadersSyncRunner(
    BeaconHeadersSyncFeed feed,
    SimpleDispatcher<HeadersSyncBatch> dispatcher,
    ISyncModeSelector syncModeSelector,
    ILogManager logManager) : IHeadersSyncRunner
{
    private static readonly TimeSpan RestartPollInterval = TimeSpan.FromMilliseconds(100);

    private readonly ILogger _logger = logManager.GetClassLogger<BeaconHeadersSyncRunner>();

    public async Task Run(CancellationToken token)
    {
        while (true)
        {
            await syncModeSelector.WaitUntilMode(static mode => (mode & SyncMode.BeaconHeaders) != SyncMode.None, token);
            feed.InitializeFeed();

            using (CancellationTokenSource passCancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Task restartWatch = CancelOnRestart(passCancellation);
                try
                {
                    await dispatcher.Run(passCancellation.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    if (_logger.IsDebug) _logger.Debug("Beacon headers sync stopped, as the mode left or the pivot changed.");
                }
                finally
                {
                    await passCancellation.CancelAsync();
                    await restartWatch;
                    if (feed.IsFinished) feed.ReportFinished();
                    feed.ClearQueues();
                }
            }

            // An unfinished pass was stopped by a restart condition that may have reverted while it drained.
            if (feed.IsFinished) await WaitForRestart(token);
        }
    }

    private bool ShouldRestart() => (syncModeSelector.Current & SyncMode.BeaconHeaders) == SyncMode.None || feed.PivotChanged;

    private async Task WaitForRestart(CancellationToken token)
    {
        while (!ShouldRestart()) await Task.Delay(RestartPollInterval, token);
    }

    private async Task CancelOnRestart(CancellationTokenSource passCancellation)
    {
        try
        {
            await WaitForRestart(passCancellation.Token);
            await passCancellation.CancelAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
