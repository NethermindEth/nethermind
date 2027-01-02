// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Stats.SyncLimits;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;

[assembly: InternalsVisibleTo("Nethermind.Synchronization.Test")]

namespace Nethermind.Synchronization.FastBlocks;

public class BlockAccessListsSyncFeed : BarrierSyncFeed<BlockAccessListsSyncBatch>
{
    protected override ulong? LowestInsertedNumber => _syncPointers.LowestInsertedBlockAccessListBlockNumber;
    protected override int BarrierWhenStartedMetadataDbKey => MetadataDbKeys.BlockAccessListsBarrierWhenStarted;
    protected override ulong SyncConfigBarrierCalc =>
        ulong.Max(_syncConfig.AncientBlockAccessListsBarrierCalc, SkippedBelow);
    protected override Func<bool> HasPivot =>
        () =>
        {
            BlockHeader? pivotHeader = FindPivotHeader(out ulong pivotNumber);
            return pivotHeader is not null &&
                   (pivotHeader.BlockAccessListHash is null || _blockAccessListStore.Exists(pivotNumber, pivotHeader.Hash!));
        };

    /// <summary>How many different nodes must report an access list unavailable before the height is left as a gap.</summary>
    /// <remarks>
    /// Peers keep access lists only for their own retention window, which can be shorter than this node's, so an old
    /// height may be unavailable everywhere. Leaving it out keeps the feed from stalling; the store then reports it
    /// missing, as it would a pruned one. Heights inside the chain's minimum BAL retention window are never left out,
    /// since every peer must serve them.
    /// </remarks>
    internal const int MaxUnavailableResponses = 8;

    private readonly FastBlocksAllocationStrategy _approximateAllocationStrategy = new(TransferSpeedType.BlockAccessLists, 0, true);
    private readonly ConcurrentDictionary<ulong, HashSet<PublicKey>> _unavailable = new();

    private readonly IBlockTree _blockTree;
    private readonly ISyncConfig _syncConfig;
    private readonly ISyncReport _syncReport;
    private readonly IBlockAccessListStore _blockAccessListStore;
    private readonly ISyncPointers _syncPointers;
    private readonly ISyncPeerPool _syncPeerPool;
    private readonly IHistoryPruner _historyPruner;
    private readonly BlockAccessListDownloadStrategy _blockAccessListDownloadStrategy;
    private readonly BlockAccessListServingWindow _servingWindow;
    private readonly bool _blockAccessListsEverEnabled;
    private readonly ulong _flushDbInterval;

    private SyncStatusList _syncStatusList;
    private bool _feedInitialized;
    private bool _barrierFallbackLogged;
    private bool _delayNextRequest;
    private ulong _unavailableCutoff;

    protected override bool ShouldFinish => !_syncConfig.DownloadBlockAccessListsInFastSync || !_blockAccessListsEverEnabled || AllDownloaded;
    private bool AllDownloaded => (_syncPointers.LowestInsertedBlockAccessListBlockNumber ?? ulong.MaxValue) <= _barrier;
    private bool PivotHasNoBlockAccessLists => FindPivotHeader(out _) is { BlockAccessListHash: null };
    private ulong SkippedBelow => GetPruningCutoff(_historyPruner, _blockTree.SyncPivot.BlockNumber);

    private static ulong GetPruningCutoff(IHistoryPruner historyPruner, ulong pivot) =>
        ulong.Min(ulong.Max(historyPruner.BalCutoffBlockNumber ?? 0, historyPruner.CutoffBlockNumber ?? 0), pivot);

    internal int UnavailableHeightsCount => _unavailable.Count;

    public override bool IsFinished => !_syncConfig.DownloadBlockAccessListsInFastSync || !_blockAccessListsEverEnabled || AllDownloaded || PivotHasNoBlockAccessLists;

    public BlockAccessListsSyncFeed(
        ISpecProvider specProvider,
        IBlockTree blockTree,
        IBlockAccessListStore blockAccessListStore,
        ISyncPointers syncPointers,
        ISyncPeerPool syncPeerPool,
        ISyncConfig syncConfig,
        ISyncReport syncReport,
        IHistoryPruner historyPruner,
        BlockAccessListServingWindow servingWindow,
        [KeyFilter(DbNames.Metadata)] IDb metadataDb,
        ILogManager logManager,
        ulong flushDbInterval = DefaultFlushDbInterval)
        : base(syncConfig, metadataDb, specProvider, logManager?.GetClassLogger<BlockAccessListsSyncFeed>() ?? default)
    {
        _blockAccessListStore = blockAccessListStore;
        _syncPointers = syncPointers;
        _syncPeerPool = syncPeerPool;
        _syncConfig = syncConfig;
        _syncReport = syncReport;
        _blockTree = blockTree;
        _historyPruner = historyPruner;
        _flushDbInterval = flushDbInterval;
        _blockAccessListDownloadStrategy = new(blockTree, syncReport, historyPruner);
        _servingWindow = servingWindow;
        _blockAccessListsEverEnabled = specProvider.GetFinalSpec().BlockLevelAccessListsEnabled;

        if (!_syncConfig.FastSync)
        {
            throw new InvalidOperationException("Entered fast blocks mode without fast blocks enabled in configuration.");
        }

        _pivotNumber = 0; // First reset in `InitializeFeed`.
        // Resolved before `InitializeFeed` so that `IsFinished` holds after a restart without reactivating the feed.
        _barrier = ResolveBarrier(logFallback: false);
        ResetSyncStatusList();
    }

    public override void InitializeFeed()
    {
        // Until the pivot has block access lists there is nothing to set up; `TryPrepareBatch` initializes the feed then.
        if (IsFinished) return;

        ulong barrier = ResolveBarrier(logFallback: true);
        if (!_feedInitialized || _pivotNumber != _blockTree.SyncPivot.BlockNumber || _barrier != barrier)
        {
            _feedInitialized = true;
            _pivotNumber = _blockTree.SyncPivot.BlockNumber;
            _barrier = barrier;
            if (_logger.IsInfo) _logger.Info($"Changed pivot in block access lists sync. Now using pivot {_pivotNumber} and barrier {_barrier}");
            ResetSyncStatusList();
            InitializeMetadataDb();
        }
        _syncReport.FastBlockAccessLists.Reset(0, _pivotNumber - _barrier);
    }

    /// <summary>
    /// Returns the configured barrier, raised to the block access list pruning cutoff or to the last block before
    /// EIP-7928 activation when either is higher.
    /// </summary>
    /// <remarks>
    /// No block below the activation has an access list, so the sync stops there instead of walking down to genesis.
    /// The activation is found by a binary search over canonical headers, which covers both block number and timestamp
    /// activations. When the pivot predates activation or a header in the search is missing, the configured barrier is kept.
    /// </remarks>
    private ulong ResolveBarrier(bool logFallback)
    {
        ulong barrier = SyncConfigBarrierCalc;
        BlockHeader? pivotHeader = FindPivotHeader(out ulong pivotNumber);
        if (pivotHeader is null || barrier >= pivotNumber || !_specProvider.GetSpec(pivotHeader).BlockLevelAccessListsEnabled)
        {
            return barrier;
        }

        if (!TryGetBlockAccessListsEnabled(barrier, out bool enabled))
            return KeepConfiguredBarrier(barrier, barrier, logFallback);
        if (enabled) return barrier;

        ulong lastBeforeActivation = barrier;
        ulong firstAfterActivation = pivotNumber;
        while (firstAfterActivation - lastBeforeActivation > 1)
        {
            ulong middle = lastBeforeActivation + (firstAfterActivation - lastBeforeActivation) / 2;
            if (!TryGetBlockAccessListsEnabled(middle, out enabled))
                return KeepConfiguredBarrier(barrier, middle, logFallback);
            if (enabled) firstAfterActivation = middle;
            else lastBeforeActivation = middle;
        }

        return lastBeforeActivation;
    }

    private ulong KeepConfiguredBarrier(ulong barrier, ulong missingHeaderNumber, bool logFallback)
    {
        if (logFallback && !_barrierFallbackLogged && _logger.IsInfo)
        {
            _logger.Info($"Block access lists sync cannot find the EIP-7928 activation because header {missingHeaderNumber} is missing; keeping barrier {barrier}");
            _barrierFallbackLogged = true;
        }
        return barrier;
    }

    private bool TryGetBlockAccessListsEnabled(ulong blockNumber, out bool enabled)
    {
        enabled = false;
        if (_blockTree.FindCanonicalBlockInfo(blockNumber) is not { } blockInfo ||
            _blockTree.FindHeader(blockInfo.BlockHash, blockNumber: blockNumber) is not { } header)
            return false;
        enabled = _specProvider.GetSpec(header).BlockLevelAccessListsEnabled;
        return true;
    }

    [MemberNotNull(nameof(_syncStatusList))]
    private void ResetSyncStatusList() =>
        _syncStatusList = new SyncStatusList(
            _blockTree,
            _pivotNumber,
            _syncPointers.LowestInsertedBlockAccessListBlockNumber,
            _barrier);

    protected override void OnFinished()
    {
        if (!_feedInitialized) return;

        ResetSyncStatusList();
        _syncReport.FastBlockAccessLists.Update(_pivotNumber - _barrier);
        _syncReport.FastBlockAccessLists.MarkEnd();
    }

    private BlockHeader? FindPivotHeader(out ulong pivotNumber)
    {
        (pivotNumber, Hash256? pivotHash) = _blockTree.SyncPivot;
        return pivotHash is null ? null : _blockTree.FindHeader(pivotHash, blockNumber: pivotNumber);
    }

    protected override async Task<BlockAccessListsSyncBatch?> TryPrepareBatch(CancellationToken token)
    {
        // There is nothing to download until the sync pivot passes the EIP-7928 activation, which can be long after state sync.
        while (PivotHasNoBlockAccessLists) await Task.Delay(_syncConfig.MultiSyncModeSelectorLoopTimerMs, token);
        if (!_feedInitialized) InitializeFeed();
        // The peer is not put to sleep for a header missing locally, so the delay is what slows down the retries.
        if (Interlocked.Exchange(ref _delayNextRequest, false)) await Task.Delay(_syncConfig.MultiSyncModeSelectorLoopTimerMs, token);

        BlockAccessListsSyncBatch? batch = null;
        int requestSize =
            (await _syncPeerPool.EstimateRequestLimit(RequestType.BlockAccessLists, _approximateAllocationStrategy, AllocationContexts.BlockAccessLists, token))
            ?? GethSyncLimits.MaxBodyFetch;

        BlockInfo?[] infos;
        while (!_syncStatusList.TryGetInfosForBatch(requestSize, _blockAccessListDownloadStrategy, out infos))
        {
            token.ThrowIfCancellationRequested();
            if (ShouldFlush(_syncStatusList.LowestInsertWithoutGaps, _flushDbInterval)) Flush();
            UpdateSyncReport();
        }

        if (infos[0] is not null)
        {
            batch = new BlockAccessListsSyncBatch(infos)
            {
                Prioritized = true
            };
        }

        if (ShouldFlush(_syncStatusList.LowestInsertWithoutGaps, _flushDbInterval))
        {
            Flush();
        }

        return batch;
    }

    private void Flush()
    {
        ulong lowestInsertedAtPoint = _syncStatusList.LowestInsertWithoutGaps;
        _blockAccessListStore.Flush();
        _syncPointers.LowestInsertedBlockAccessListBlockNumber = lowestInsertedAtPoint;
    }

    public override SyncResponseHandlingResult HandleResponse(BlockAccessListsSyncBatch? batch, PeerInfo? peer = null)
    {
        batch?.MarkHandlingStart();
        try
        {
            if (batch is null)
            {
                if (_logger.IsDebug) _logger.Debug("Received a NULL batch as a response");
                return SyncResponseHandlingResult.InternalError;
            }

            int added = InsertBlockAccessLists(batch, out bool onlyHeadersMissing);
            if (added != 0) return SyncResponseHandlingResult.OK;
            if (!onlyHeadersMissing) return SyncResponseHandlingResult.NoProgress;

            Volatile.Write(ref _delayNextRequest, true);
            return SyncResponseHandlingResult.Emptish;
        }
        catch (Exception ex) when (batch is not null && ex is not OperationCanceledException)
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

    private int InsertBlockAccessLists(BlockAccessListsSyncBatch batch, out bool onlyHeadersMissing)
    {
        bool hasBreachedProtocol = false;
        bool reportedUnavailable = false;
        int validResponsesCount = 0;
        int gaps = 0;
        ulong lowestGap = ulong.MaxValue;
        ulong highestGap = 0;
        int missingHeaders = 0;
        ulong lowestMissingHeader = ulong.MaxValue;
        ulong highestMissingHeader = 0;
        RemoveSkippedUnavailable();

        BlockInfo?[] blockInfos = batch.Infos;
        for (int i = 0; i < blockInfos.Length; i++)
        {
            BlockInfo? blockInfo = blockInfos[i];
            if (blockInfo is not null && blockInfo.BlockNumber < SkippedBelow)
            {
                MarkSkipped(blockInfo.BlockNumber);
                continue;
            }

            bool hasAccessListResponse = (batch.Response?.Count ?? 0) > i;
            byte[]? accessListRlp = hasAccessListResponse
                ? batch.Response![i]
                : null;

            if (accessListRlp is not null)
            {
                // last batch
                if (blockInfo is null)
                {
                    break;
                }

                BlockHeader? header = _blockTree.FindHeader(blockInfo.BlockHash, blockNumber: blockInfo.BlockNumber);
                if (header is null)
                {
                    // The list cannot be checked without the header, which is a local gap and not the peer's fault.
                    missingHeaders++;
                    lowestMissingHeader = ulong.Min(lowestMissingHeader, blockInfo.BlockNumber);
                    highestMissingHeader = ulong.Max(highestMissingHeader, blockInfo.BlockNumber);
                    _syncStatusList.MarkPending(blockInfo);
                    continue;
                }

                string? errorMessage = null;
                bool isValid = !hasBreachedProtocol && BlockAccessListHashValidator.Validate(header, accessListRlp, out errorMessage);
                if (isValid)
                {
                    // Share the store's range-deletion lock so deletion cannot pass between the cutoff check and write.
                    lock (_blockAccessListStore.WriteLock)
                    {
                        if (blockInfo.BlockNumber < SkippedBelow)
                        {
                            MarkSkipped(blockInfo.BlockNumber);
                            continue;
                        }

                        _blockAccessListStore.Insert(blockInfo.BlockNumber, blockInfo.BlockHash, accessListRlp);
                    }
                    MarkInserted(blockInfo.BlockNumber);
                    validResponsesCount++;
                }
                else
                {
                    if (!hasBreachedProtocol)
                    {
                        hasBreachedProtocol = true;
                        if (_logger.IsDebug) _logger.Debug($"{batch} - reporting INVALID - {errorMessage}");

                        if (batch.ResponseSourcePeer is not null)
                        {
                            _syncPeerPool.ReportBreachOfProtocol(
                                batch.ResponseSourcePeer,
                                DisconnectReason.InvalidTxOrUncle,
                                $"invalid block access list: {errorMessage}");
                        }
                    }

                    _syncStatusList.MarkPending(blockInfo);
                }
            }
            else if (blockInfo is not null)
            {
                // A reply cut short does not count, since only an explicit null says that the peer lacks the list.
                reportedUnavailable |= hasAccessListResponse;
                if (hasAccessListResponse && IsUnavailableEverywhere(blockInfo.BlockNumber, batch.ResponseSourcePeer?.SyncPeer))
                {
                    MarkInserted(blockInfo.BlockNumber);
                    gaps++;
                    lowestGap = ulong.Min(lowestGap, blockInfo.BlockNumber);
                    highestGap = ulong.Max(highestGap, blockInfo.BlockNumber);
                }
                else
                {
                    _syncStatusList.MarkPending(blockInfo);
                }
            }
        }

        if (gaps > 0 && _logger.IsWarn)
            _logger.Warn($"Leaving out {gaps} block access lists between {lowestGap} and {highestGap}: unavailable from {MaxUnavailableResponses} peers.");

        if (missingHeaders > 0 && _logger.IsWarn)
            _logger.Warn($"Could not find headers of {missingHeaders} blocks between {lowestMissingHeader} and {highestMissingHeader} to check their block access lists.");

        UpdateSyncReport();
        LogPostProcessingBatchInfo(batch, validResponsesCount);
        onlyHeadersMissing = missingHeaders > 0 && validResponsesCount == 0 && !hasBreachedProtocol && !reportedUnavailable;
        return validResponsesCount;
    }

    /// <summary>Records which node reported the height unavailable and reports when enough different nodes have.</summary>
    /// <remarks>Keyed on the node ID, not the session, so a node that reconnects counts once.</remarks>
    private bool IsUnavailableEverywhere(ulong blockNumber, ISyncPeer? peer)
    {
        if (peer?.Node?.Id is not { } nodeId || _servingWindow.Contains(blockNumber)) return false;

        lock (_unavailable)
        {
            if (blockNumber < SkippedBelow || _syncStatusList.IsInserted(blockNumber)) return false;

            HashSet<PublicKey> peers = _unavailable.GetOrAdd(blockNumber, static _ => []);
            peers.Add(nodeId);
            if (peers.Count < MaxUnavailableResponses) return false;

            _unavailable.TryRemove(blockNumber, out _);
            return true;
        }
    }

    /// <summary>Drops tracking for heights the feed no longer requests because the pruning cutoff has passed them.</summary>
    private void RemoveSkippedUnavailable()
    {
        ulong skippedBelow = SkippedBelow;
        if (skippedBelow == Volatile.Read(ref _unavailableCutoff)) return;

        lock (_unavailable)
        {
            skippedBelow = SkippedBelow;
            if (skippedBelow > _unavailableCutoff)
            {
                foreach (KeyValuePair<ulong, HashSet<PublicKey>> entry in _unavailable)
                {
                    if (entry.Key < skippedBelow) _unavailable.TryRemove(entry.Key, out _);
                }
            }

            Volatile.Write(ref _unavailableCutoff, skippedBelow);
        }
    }

    private void MarkSkipped(ulong blockNumber)
    {
        MarkInserted(blockNumber);
        _syncReport.FastBlockAccessLists.IncrementSkipped();
    }

    private void MarkInserted(ulong blockNumber)
    {
        lock (_unavailable)
        {
            _syncStatusList.MarkInserted(blockNumber);
            _unavailable.TryRemove(blockNumber, out _);
        }
    }

    private void LogPostProcessingBatchInfo(BlockAccessListsSyncBatch batch, int validResponsesCount)
    {
        if (_logger.IsDebug)
            _logger.Debug(
                $"{nameof(BlockAccessListsSyncBatch)} back from {batch.ResponseSourcePeer} with {validResponsesCount}/{batch.Infos.Length}");
    }
    private void UpdateSyncReport()
    {
        _syncReport.FastBlockAccessLists.Update(_pivotNumber - _syncStatusList.LowestInsertWithoutGaps);
        _syncReport.FastBlockAccessLists.CurrentQueued = _syncStatusList.QueueSize;
    }

    private class BlockAccessListDownloadStrategy(IBlockTree blockTree, ISyncReport syncReport, IHistoryPruner historyPruner) : IBlockDownloadStrategy
    {
        private ulong _lowestQueriedBlockWithAccessLists = ulong.MaxValue;

        public bool ShouldDownloadBlock(BlockInfo info)
        {
            // The pruner has moved past these heights already, so an access list stored here would never be deleted.
            if (info.BlockNumber < GetPruningCutoff(historyPruner, blockTree.SyncPivot.BlockNumber))
            {
                syncReport.FastBlockAccessLists.IncrementSkipped();
                return false;
            }

            if (info.BlockNumber > Interlocked.Read(ref _lowestQueriedBlockWithAccessLists))
            {
                return true;
            }

            BlockHeader? header = blockTree.FindHeader(info.BlockHash, blockNumber: info.BlockNumber);
            if (header is null)
            {
                return true;
            }

            if (header.BlockAccessListHash is not null)
            {
                ulong currentLowest = Interlocked.Read(ref _lowestQueriedBlockWithAccessLists);
                while (info.BlockNumber < currentLowest)
                {
                    ulong previousLowest = Interlocked.CompareExchange(ref _lowestQueriedBlockWithAccessLists, info.BlockNumber, currentLowest);
                    if (previousLowest == currentLowest)
                    {
                        break;
                    }

                    currentLowest = previousLowest;
                }

                return true;
            }

            syncReport.FastBlockAccessLists.IncrementSkipped();
            return false;
        }
    }
}
