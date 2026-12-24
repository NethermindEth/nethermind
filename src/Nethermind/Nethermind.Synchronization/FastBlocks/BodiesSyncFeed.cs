// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;
using Nethermind.Stats.SyncLimits;
using Nethermind.History;

namespace Nethermind.Synchronization.FastBlocks
{
    public class BodiesSyncFeed : BarrierSyncFeed<BodiesSyncBatch?>
    {
        protected override ulong? LowestInsertedNumber => _syncPointers.LowestInsertedBodyNumber;
        protected override int BarrierWhenStartedMetadataDbKey => MetadataDbKeys.BodiesBarrierWhenStarted;
        protected override ulong SyncConfigBarrierCalc => ComputeBarrier(_blockTree.SyncPivot.BlockNumber);

        private ulong ComputeBarrier(ulong pivotNumber)
        {
            ulong clamped = Math.Max(1UL, Math.Min(pivotNumber, _syncConfig.AncientBodiesBarrier));
            ulong? cutoffBlockNumber = _historyPruner.CutoffBlockNumber;
            return cutoffBlockNumber is null ? clamped : ulong.Max(clamped, cutoffBlockNumber.Value);
        }

        protected override Func<bool> HasPivot =>
            () => _syncPointers.LowestInsertedBodyNumber is not null && _syncPointers.LowestInsertedBodyNumber <= _blockTree.SyncPivot.BlockNumber;

        // Only sizes the next request, which is not built yet; its own allocation checks the exact range.
        private readonly FastBlocksRequestSizeStrategy _approximateAllocationStrategy;

        private const ulong DefaultFlushDbInterval = 100000; // About every 10GB on mainnet
        private readonly ulong _flushDbInterval; // About every 10GB on mainnet

        private readonly IBlockTree _blockTree;
        private readonly IBlockValidator _blockValidator;
        private readonly ISyncConfig _syncConfig;
        private readonly ISyncReport _syncReport;
        private readonly ISyncPeerPool _syncPeerPool;
        private readonly ISyncPointers _syncPointers;
        private readonly IDb _blocksDb;
        private readonly IHistoryPruner _historyPruner;
        private readonly BodiesDownloadStrategy _bodiesDownloadStrategy;

        private SyncStatusList _syncStatusList;

        private bool ShouldFinish => !_syncConfig.DownloadBodiesInFastSync || AllDownloaded;
        private bool AllDownloaded => (_syncPointers.LowestInsertedBodyNumber ?? ulong.MaxValue) <= _barrier;

        public override bool IsFinished => AllDownloaded;
        public override string FeedName => nameof(BodiesSyncFeed);

        public BodiesSyncFeed(
            ISpecProvider specProvider,
            IBlockTree blockTree,
            IBlockValidator blockValidator,
            ISyncPointers syncPointers,
            ISyncPeerPool syncPeerPool,
            ISyncConfig syncConfig,
            ISyncReport syncReport,
            IHistoryPruner historyPruner,
            [KeyFilter(DbNames.Blocks)] IDb blocksDb,
            [KeyFilter(DbNames.Metadata)] IDb metadataDb,
            ILogManager logManager,
            ulong flushDbInterval = DefaultFlushDbInterval)
            : base(metadataDb, specProvider, logManager.GetClassLogger<BodiesSyncFeed>())
        {
            _blockTree = blockTree;
            _blockValidator = blockValidator;
            _syncPointers = syncPointers;
            _syncPeerPool = syncPeerPool;
            _syncConfig = syncConfig;
            _syncReport = syncReport;
            _blocksDb = blocksDb;
            _historyPruner = historyPruner;
            _flushDbInterval = flushDbInterval;
            _bodiesDownloadStrategy = new(_blockTree, _syncReport, _historyPruner);

            if (!_syncConfig.FastSync)
            {
                throw new InvalidOperationException("Entered fast bodies mode without fast sync enabled in configuration.");
            }

            _pivotNumber = 0; // First reset in `InitializeFeed`.
            ResetSyncStatusList();
            _approximateAllocationStrategy = new(TransferSpeedType.Bodies, () => _syncStatusList.LowestInsertWithoutGaps);
        }

        public override void InitializeFeed()
        {
            ulong newPivotNumber = _blockTree.SyncPivot.BlockNumber;
            ulong newBarrier = ComputeBarrier(newPivotNumber);
            if (_pivotNumber != newPivotNumber || _barrier != newBarrier)
            {
                _pivotNumber = newPivotNumber;
                _barrier = newBarrier;
                if (_logger.IsInfo) _logger.Info($"Changed pivot in bodies sync. Now using pivot {_pivotNumber} and barrier {_barrier}");
                ResetSyncStatusList();
                InitializeMetadataDb();
            }
            base.InitializeFeed();
            PersistCompletionMarker();
            _syncReport.FastBlocksBodies.Reset(0, _pivotNumber - _barrier);
        }

        [MemberNotNull(nameof(_syncStatusList))]
        private void ResetSyncStatusList() => _syncStatusList = new SyncStatusList(
                _blockTree,
                _pivotNumber,
                _syncPointers.LowestInsertedBodyNumber,
                _barrier);

        protected override SyncMode ActivationSyncModes { get; } = SyncMode.FastBodies & ~SyncMode.FastBlocks;

        public override bool IsMultiFeed => true;

        public override AllocationContexts Contexts => AllocationContexts.Bodies;

        private bool ShouldBuildANewBatch()
        {
            if (ShouldFinish)
            {
                ResetSyncStatusList();
                Finish();
                PostFinishCleanUp();

                return false;
            }
            return true;
        }

        private void PostFinishCleanUp()
        {
            _syncReport.FastBlocksBodies.Update(_pivotNumber - _barrier);
            _syncReport.FastBlocksBodies.MarkEnd();
            Flush();
        }

        public override async Task<BodiesSyncBatch?> PrepareRequest(CancellationToken token = default)
        {
            BodiesSyncBatch? batch = null;
            if (ShouldBuildANewBatch())
            {
                BlockInfo?[] infos;

                // Set the request size depending on the approximate allocation strategy.
                int requestSize =
                    (await _syncPeerPool.EstimateRequestLimit(RequestType.Bodies, _approximateAllocationStrategy, AllocationContexts.Bodies, token))
                    ?? GethSyncLimits.MaxBodyFetch;

                while (!_syncStatusList.TryGetInfosForBatch(requestSize, _bodiesDownloadStrategy, out infos))
                {
                    token.ThrowIfCancellationRequested();

                    // Otherwise, the progress does not update correctly
                    Flush();
                    UpdateSyncReport();
                }

                if (infos[0] is not null)
                {
                    batch = new BodiesSyncBatch(infos);
                    // Used for peer allocation. It pick peer which have the at least this number
                    batch.Prioritized = true;
                }
            }

            if (
                (_syncPointers.LowestInsertedBodyNumber ?? ulong.MaxValue) - _syncStatusList.LowestInsertWithoutGaps > _flushDbInterval ||
                _syncStatusList.LowestInsertWithoutGaps <= _barrier // Other state depends on LowestInsertedBodyNumber, so this need to flush or it wont finish
            )
            {
                Flush();
            }

            return batch;
        }

        private void Flush()
        {
            ulong lowestInsertedAtPoint = _syncStatusList.LowestInsertWithoutGaps;
            _blocksDb.FlushOrThrow();
            _syncPointers.LowestInsertedBodyNumber = lowestInsertedAtPoint;
            PersistCompletionMarker();
        }

        // Consumers that must not act on a mid-descent frontier (history pruning discovery) key off this
        // marker; it mirrors AllDownloaded both ways because a recomputed barrier can drop and reopen the descent.
        private void PersistCompletionMarker()
        {
            if (AllDownloaded)
            {
                _metadataDb.Set(MetadataDbKeys.AncientBodiesDownloadComplete, [1]);
            }
            else
            {
                _metadataDb.Delete(MetadataDbKeys.AncientBodiesDownloadComplete);
            }
        }

        public override SyncResponseHandlingResult HandleResponse(BodiesSyncBatch? batch, PeerInfo? peer = null)
        {
            batch?.MarkHandlingStart();
            try
            {
                if (batch is null)
                {
                    if (_logger.IsDebug) _logger.Debug("Received a NULL batch as a response");
                    return SyncResponseHandlingResult.InternalError;
                }

                int added = InsertBodies(batch);
                if (batch.RequestTimedOut) return SyncResponseHandlingResult.Emptish;
                if (added != 0) return SyncResponseHandlingResult.OK;
                if (batch.Response?.Bodies.Length == 0)
                {
                    if (FastBlocksBatch.IsBelowAvailableHistory(batch.Infos, batch.EarliestBlockNumberAtRequest))
                        return SyncResponseHandlingResult.Emptish;
                    PeerInfo? source = batch.ResponseSourcePeer ?? peer;
                    if (source?.RecordHistoryEmpty(AllocationContexts.Bodies, batch.Infos) == true)
                        return SyncResponseHandlingResult.Emptish;
                }
                return SyncResponseHandlingResult.NoProgress;
            }
            catch (Exception) when (batch is not null)
            {
                foreach (BlockInfo? batchInfo in batch.Infos)
                {
                    if (batchInfo is null) break;
                    _syncStatusList.MarkPending(batchInfo);
                }

                throw;
            }
            finally
            {
                batch?.Dispose();
                batch?.MarkHandlingEnd();
            }
        }

        private int InsertBodies(BodiesSyncBatch batch)
        {
            int validResponsesCount = 0;
            OwnedBlockBodies? responses = batch.Response;
            int responseCount = responses?.Count ?? 0;
            int responseIndex = 0;
            int decodedIndex = -1;
            // Its transactions keep only their encoding: the body is stored as received, so they are never decoded.
            BlockBody? body = null;
            BlockBodyValidationCache bodyCache = default;
            bool rejectedBody = false;
            bool invalidEncoding = false;

            try
            {
                for (int i = 0; i < batch.Infos.Length; i++)
                {
                    BlockInfo? blockInfo = batch.Infos[i];

                    // last batch
                    if (blockInfo is null)
                    {
                        break;
                    }

                    if (decodedIndex != responseIndex && responseIndex < responseCount)
                    {
                        BlockBodyDecoder.ReturnTransactions(body);
                        body = null;
                        bodyCache = default;
                        rejectedBody = false;
                        decodedIndex = responseIndex;
                        try
                        {
                            body = responses!.DecodeWithEncodedTransactions(responseIndex);
                        }
                        // Any decode failure comes from the bytes the peer sent, so it is the peer's fault.
                        catch (Exception e)
                        {
                            if (_logger.IsDebug) _logger.Debug($"{batch} - body {responseIndex} is not a valid body: {e.Message}");
                            responseCount = responseIndex;
                            invalidEncoding = true;
                        }
                    }

                    if (responseIndex >= responseCount)
                    {
                        _syncStatusList.MarkPending(blockInfo);
                        continue;
                    }

                    if (body is null)
                    {
                        responseIndex++;
                        _syncStatusList.MarkPending(blockInfo);
                        continue;
                    }

                    BlockHeader header = _blockTree.FindHeader(blockInfo.BlockHash, blockNumber: blockInfo.BlockNumber)
                        ?? throw new InvalidOperationException($"Missing header of block {blockInfo} requested by the bodies sync");
                    if ((!rejectedBody || bodyCache.GetTxRoot(body) == header.TxRoot)
                        && _blockValidator.ValidateBodyAgainstHeader(header, body, ref bodyCache, out _))
                    {
                        _blockTree.Insert(header, responses!.GetEncoded(responseIndex).Span, BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks, bodiesWriteFlags: WriteFlags.DisableWAL);
                        _syncStatusList.MarkInserted(blockInfo.BlockNumber);
                        batch.ResponseSourcePeer?.RecordHistoryData(AllocationContexts.Bodies, header.Number);
                        responseIndex++;
                        validResponsesCount++;
                    }
                    else
                    {
                        rejectedBody = true;
                        _syncStatusList.MarkPending(blockInfo);
                    }
                }
            }
            finally
            {
                BlockBodyDecoder.ReturnTransactions(body);
            }

            if (responseIndex < (responses?.Count ?? 0))
            {
                if (_logger.IsDebug) _logger.Debug($"{batch} - reporting INVALID - {(invalidEncoding ? "block bodies" : "tx or uncles")}");

                if (batch.ResponseSourcePeer is not null)
                {
                    if (invalidEncoding)
                    {
                        _syncPeerPool.ReportBreachOfProtocol(batch.ResponseSourcePeer, DisconnectReason.BreachOfProtocol, "invalid block bodies received");
                    }
                    else
                    {
                        _syncPeerPool.ReportBreachOfProtocol(batch.ResponseSourcePeer, DisconnectReason.InvalidTxOrUncle, "invalid tx or uncles root");
                    }
                }
            }

            UpdateSyncReport();
            LogPostProcessingBatchInfo(batch, validResponsesCount);

            return validResponsesCount;
        }

        private void LogPostProcessingBatchInfo(BodiesSyncBatch batch, int validResponsesCount)
        {
            if (_logger.IsDebug)
                _logger.Debug(
                    $"{nameof(BodiesSyncBatch)} back from {batch.ResponseSourcePeer} with {validResponsesCount}/{batch.Infos.Length}");
        }

        private void UpdateSyncReport()
        {
            _syncReport.FastBlocksBodies.Update(_pivotNumber - _syncStatusList.LowestInsertWithoutGaps);
            _syncReport.FastBlocksBodies.CurrentQueued = _syncStatusList.QueueSize;
        }

        private class BodiesDownloadStrategy(IBlockTree blockTree, ISyncReport syncReport, IHistoryPruner? historyPruner) : IBlockDownloadStrategy
        {
            public bool ShouldDownloadBlock(BlockInfo info)
            {
                bool hasBlock = blockTree.HasBlock(info.BlockNumber, info.BlockHash);
                ulong? cutoff = historyPruner?.CutoffBlockNumber;
                cutoff = cutoff is null ? null : ulong.Min(cutoff!.Value, blockTree.SyncPivot.BlockNumber);
                bool shouldDownload = !hasBlock && (cutoff is null || info.BlockNumber >= cutoff);
                if (!shouldDownload) syncReport.FastBlocksBodies.IncrementSkipped();
                return shouldDownload;
            }
        }
    }
}
