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
    ISyncModeSelector syncModeSelector,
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

        // All at once, as the node would look synced between the state sync and the downloads that follow it.
        // The mode of a failed download stays set, as its data is still missing.
        syncModeSelector.SetMode(SyncMode.FastBlocks, GetUnfinishedDownloads());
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

    private SyncMode GetUnfinishedDownloads()
    {
        SyncMode unfinished = SyncMode.None;
        if (!syncProgressResolver.IsFastBlocksHeadersFinished()) unfinished |= SyncMode.FastHeaders;
        if (!syncProgressResolver.IsFastBlocksBodiesFinished()) unfinished |= SyncMode.FastBodies;
        if (!syncProgressResolver.IsFastBlocksReceiptsFinished()) unfinished |= SyncMode.FastReceipts;
        if (!syncProgressResolver.IsFastBlockAccessListsFinished()) unfinished |= SyncMode.FastBlockAccessLists;
        return unfinished;
    }

    private async Task RunHeaders(CancellationToken token)
    {
        if (syncProgressResolver.IsFastBlocksHeadersFinished()) return;

        await headersSyncRunner.Run(token);
        token.ThrowIfCancellationRequested();
        syncModeSelector.SetMode(SyncMode.FastHeaders, SyncMode.None);
    }

    private async Task RunBodiesThenReceipts(CancellationToken token)
    {
        if (!syncProgressResolver.IsFastBlocksBodiesFinished())
            await RunTuned(bodiesFeed, bodiesDispatcher, blocksDb, syncConfig.BlocksDbTuneDbMode, token);
        syncModeSelector.SetMode(SyncMode.FastBodies, SyncMode.None);

        if (!syncProgressResolver.IsFastBlocksReceiptsFinished())
            await RunTuned(receiptsFeed, receiptsDispatcher, receiptsDb, syncConfig.TuneDbMode, token);
        syncModeSelector.SetMode(SyncMode.FastReceipts, SyncMode.None);
    }

    private async Task RunBlockAccessLists(CancellationToken token)
    {
        Task run = RunFeed(blockAccessListsFeed, blockAccessListsDispatcher, token);
        // The feed counts as finished while it waits for the pivot to reach the first block with an access list,
        // which can take until the next fork.
        while (!run.IsCompleted)
        {
            syncModeSelector.SetMode(SyncMode.FastBlockAccessLists, syncProgressResolver.IsFastBlockAccessListsFinished() ? SyncMode.None : SyncMode.FastBlockAccessLists);
            await Task.WhenAny(run, Task.Delay(_pollInterval, CancellationToken.None));
        }

        await run;
        syncModeSelector.SetMode(SyncMode.FastBlockAccessLists, SyncMode.None);
    }

    private static async Task RunTuned<T>(
        IBarrierSyncFeed<T> feed,
        SimpleDispatcher<T> dispatcher,
        ITunableDb db,
        ITunableDb.TuneType tuneType,
        CancellationToken token) where T : class
    {
        db.Tune(tuneType);
        try
        {
            await RunFeed(feed, dispatcher, token);
        }
        finally
        {
            // Skip on shutdown so we don't touch DBs that may already be disposed.
            if (!token.IsCancellationRequested) db.Tune(ITunableDb.TuneType.Default);
        }
    }

    private static async Task RunFeed<T>(IBarrierSyncFeed<T> feed, SimpleDispatcher<T> dispatcher, CancellationToken token) where T : class
    {
        feed.InitializeFeed();
        await dispatcher.Run(token);
        // The dispatcher may return normally when cancelled, which must not read as a finished download.
        token.ThrowIfCancellationRequested();
    }
}
