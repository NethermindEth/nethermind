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
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.FastBlocks;

/// <inheritdoc cref="IOldBlocksSyncRunner"/>
/// <remarks>Receipts need the bodies, so they follow them. Block access lists only need the headers and run alongside.</remarks>
public class OldBlocksSyncRunner(
    ISyncProgressResolver syncProgressResolver,
    IBarrierSyncFeed<BodiesSyncBatch> bodiesFeed,
    SimpleDispatcher<BodiesSyncBatch> bodiesDispatcher,
    IBarrierSyncFeed<ReceiptsSyncBatch> receiptsFeed,
    SimpleDispatcher<ReceiptsSyncBatch> receiptsDispatcher,
    IBarrierSyncFeed<BlockAccessListsSyncBatch> blockAccessListsFeed,
    SimpleDispatcher<BlockAccessListsSyncBatch> blockAccessListsDispatcher,
    ISyncConfig syncConfig,
    [KeyFilter(DbNames.Blocks)] ITunableDb blocksDb,
    [KeyFilter(DbNames.Receipts)] ITunableDb receiptsDb,
    ILogManager logManager) : IOldBlocksSyncRunner
{
    private readonly ILogger _logger = logManager.GetClassLogger<OldBlocksSyncRunner>();
    private readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(syncConfig.MultiSyncModeSelectorLoopTimerMs);

    public async Task Run(CancellationToken token)
    {
        while (!syncProgressResolver.IsFastBlocksHeadersFinished()
               || syncProgressResolver.FindBestFullState() < syncProgressResolver.SyncPivot.BlockNumber)
        {
            await Task.Delay(_pollInterval, token);
        }

        await Task.WhenAll(
            RunAndLog("Old bodies and receipts", RunBodiesThenReceipts, token),
            RunAndLog("Old block access lists", RunBlockAccessLists, token));
    }

    // Logs here because one download may wait for long after the other has failed.
    private async Task RunAndLog(string name, Func<CancellationToken, Task> run, CancellationToken token)
    {
        try
        {
            await run(token);
            if (_logger.IsInfo) _logger.Info($"{name} sync task completed.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"{name} sync failed", e);
        }
    }

    private async Task RunBodiesThenReceipts(CancellationToken token)
    {
        if (!syncProgressResolver.IsFastBlocksBodiesFinished())
            await RunTuned(bodiesFeed, bodiesDispatcher, blocksDb, syncConfig.BlocksDbTuneDbMode, token);

        if (!syncProgressResolver.IsFastBlocksReceiptsFinished())
            await RunTuned(receiptsFeed, receiptsDispatcher, receiptsDb, syncConfig.TuneDbMode, token);
    }

    private async Task RunBlockAccessLists(CancellationToken token)
    {
        if (blockAccessListsFeed is NoopBarrierSyncFeed<BlockAccessListsSyncBatch>) return;

        // There is nothing to download until the sync pivot passes the EIP-7928 activation, which can be long after state sync.
        while (syncProgressResolver.IsFastBlockAccessListsFinished())
        {
            await Task.Delay(_pollInterval, token);
        }

        await RunFeed(blockAccessListsFeed, blockAccessListsDispatcher, token);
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
