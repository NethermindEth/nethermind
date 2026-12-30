// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.FastSync;

/// <inheritdoc cref="IFastSyncRunner"/>
/// <remarks>
/// The state and the headers download together, and the rest follows both. Receipts need the bodies, so they follow them.
/// Block access lists only need the headers and run alongside.
/// </remarks>
public class FastSyncRunner(
    ISyncProgressResolver syncProgressResolver,
    IStateSyncRunner stateSyncRunner,
    [KeyFilter(nameof(HeadersSyncRunner))] IHeadersSyncRunner headersSyncRunner,
    IBarrierSyncFeed<BodiesSyncBatch> bodiesFeed,
    SimpleDispatcher<BodiesSyncBatch> bodiesDispatcher,
    IBarrierSyncFeed<ReceiptsSyncBatch> receiptsFeed,
    SimpleDispatcher<ReceiptsSyncBatch> receiptsDispatcher,
    IBarrierSyncFeed<BlockAccessListsSyncBatch> blockAccessListsFeed,
    SimpleDispatcher<BlockAccessListsSyncBatch> blockAccessListsDispatcher,
    ISyncConfig syncConfig,
    [KeyFilter(DbNames.Blocks)] ITunableDb blocksDb,
    [KeyFilter(DbNames.Receipts)] ITunableDb receiptsDb,
    ISyncStatusTracker syncStatusTracker,
    ILogManager logManager) : IFastSyncRunner
{
    private readonly ILogger _logger = logManager.GetClassLogger<FastSyncRunner>();
    private readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(syncConfig.MultiSyncModeSelectorLoopTimerMs);

    public async Task Run(CancellationToken token)
    {
        // A node without a pivot syncs fully from genesis, and has nothing to download here until its pivot moves.
        while (syncProgressResolver.SyncPivot.BlockNumber == 0)
        {
            await Task.Delay(_pollInterval, token);
        }

        bool[] succeeded = await Task.WhenAll(
            RunAndLog("State", stateSyncRunner.Run, token),
            RunAndLog("Old headers", RunHeaders, token));
        // No wait for the state to reach the pivot: state sync downloads above it, and a node that already has state only
        // moves its pivot up to its persisted state.
        if (!Array.TrueForAll(succeeded, static success => success)) return;

        await Task.WhenAll(
            RunAndLog("Old bodies and receipts", RunBodiesThenReceipts, token),
            RunAndLog("Old block access lists", RunBlockAccessLists, token));
    }

    // Logs here because one download may wait for long after the other has failed.
    private async Task<bool> RunAndLog(string name, Func<CancellationToken, Task> run, CancellationToken token)
    {
        try
        {
            await run(token);
            // The state and headers runners may return normally when cancelled, which must not read as a finished download.
            token.ThrowIfCancellationRequested();
            if (_logger.IsInfo) _logger.Info($"{name} sync task completed.");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"{name} sync failed", e);
        }

        return false;
    }

    private async Task RunHeaders(CancellationToken token)
    {
        if (!syncProgressResolver.IsFastBlocksHeadersFinished())
            await RunWithStatus(SyncStatus.OldHeaders, headersSyncRunner.Run, token);
    }

    private async Task RunBodiesThenReceipts(CancellationToken token)
    {
        if (!syncProgressResolver.IsFastBlocksBodiesFinished())
            await RunTuned(SyncStatus.OldBodies, bodiesFeed, bodiesDispatcher, blocksDb, syncConfig.BlocksDbTuneDbMode, token);

        if (!syncProgressResolver.IsFastBlocksReceiptsFinished())
            await RunTuned(SyncStatus.OldReceipts, receiptsFeed, receiptsDispatcher, receiptsDb, syncConfig.TuneDbMode, token);
    }

    private Task RunBlockAccessLists(CancellationToken token) => RunFeed(SyncStatus.OldBlockAccessLists, blockAccessListsFeed, blockAccessListsDispatcher, token);

    private async Task RunTuned<T>(
        SyncStatus status,
        IBarrierSyncFeed<T> feed,
        SimpleDispatcher<T> dispatcher,
        ITunableDb db,
        ITunableDb.TuneType tuneType,
        CancellationToken token) where T : class
    {
        db.Tune(tuneType);
        try
        {
            await RunFeed(status, feed, dispatcher, token);
        }
        finally
        {
            // Skip on shutdown so we don't touch DBs that may already be disposed.
            if (!token.IsCancellationRequested) db.Tune(ITunableDb.TuneType.Default);
        }
    }

    private async Task RunFeed<T>(SyncStatus status, IBarrierSyncFeed<T> feed, SimpleDispatcher<T> dispatcher, CancellationToken token) where T : class
    {
        feed.InitializeFeed();
        await RunWithStatus(status, dispatcher.Run, token);
        // The dispatcher may return normally when cancelled, which must not read as a finished download.
        token.ThrowIfCancellationRequested();
    }

    private async Task RunWithStatus(SyncStatus status, Func<CancellationToken, Task> run, CancellationToken token)
    {
        syncStatusTracker.SetSyncStatus(status, status);
        try
        {
            await run(token);
        }
        finally
        {
            syncStatusTracker.SetSyncStatus(status, SyncStatus.None);
        }
    }
}
