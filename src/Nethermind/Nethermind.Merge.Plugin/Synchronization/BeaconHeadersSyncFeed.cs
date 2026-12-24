// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.State.Repositories;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Merge.Plugin.Synchronization;

public sealed class BeaconHeadersSyncFeed(
    IPoSSwitcher poSSwitcher,
    IBlockTree blockTree,
    ISyncPeerPool syncPeerPool,
    ISyncConfig syncConfig,
    ISyncReport syncReport,
    IPivot pivot,
    IInvalidChainTracker invalidChainTracker,
    ILogManager logManager,
    IChainLevelInfoRepository chainLevelInfoRepository,
    IHeaderStore headerStore) : HeadersSyncFeed(blockTree, syncPeerPool, syncConfig, syncReport, poSSwitcher, logManager, chainLevelInfoRepository, headerStore)
{
    private readonly IPoSSwitcher _poSSwitcher = poSSwitcher;
    private readonly IInvalidChainTracker _invalidChainTracker = invalidChainTracker;
    private readonly IPivot _pivot = pivot;
    private readonly IBeaconPivot? _beaconPivot = pivot as IBeaconPivot;
    private readonly Lock _pivotLock = (pivot as IBeaconPivot)?.HeaderSyncLock ?? new();
    private readonly ILogger _logger = logManager.GetClassLogger<BeaconHeadersSyncFeed>();
    private bool _chainMerged;
    private Hash256? _pivotStartHash;
    private int _headerSyncStarts;

    protected override ulong HeadersDestinationNumber => _pivot.PivotDestinationNumber;

    protected override bool AllHeadersDownloaded => (_blockTree.LowestInsertedBeaconHeader?.Number ?? ulong.MaxValue) <=
                                                    _pivot.PivotDestinationNumber || _chainMerged;

    protected override BlockHeader? LowestInsertedBlockHeader
    {
        get => _blockTree.LowestInsertedBeaconHeader;
        set
        {
            // LowestInsertedBeaconHeader is set in blocktree when BeaconHeaderInsert is set, once per batch after the levels are stored.
        }
    }

    protected override ulong TotalBlocks => _pivotNumber - HeadersDestinationNumber + 1;

    protected override ProgressLogger HeadersSyncProgressLoggerReport => _syncReport.BeaconHeaders;

    /// <summary>Whether the beacon pivot changed, or a new sync was forced for it, since <see cref="HeadersSyncFeed.InitializeFeed"/>.</summary>
    /// <remarks>
    /// A forced new sync for the same pivot moves the lowest inserted header back to the pivot, so the sync must start
    /// again, else a batch parked below the old lowest header is never drained.
    /// </remarks>
    public bool PivotChanged => _pivotNumber != ExpectedPivotNumber || _pivotStartHash != ExpectedPivotHash || _headerSyncStarts != (_beaconPivot?.HeaderSyncStarts ?? 0);

    private ulong ExpectedPivotNumber =>
        _pivot.PivotParentHash is not null ? _pivot.PivotNumber - 1 : _pivot.PivotNumber;

    private Hash256 ExpectedPivotHash => _pivot.PivotParentHash ?? _pivot.PivotHash ?? Keccak.Zero;

    protected override void ResetPivot()
    {
        _chainMerged = false;
        _headerSyncStarts = _beaconPivot?.HeaderSyncStarts ?? 0;

        // First, we assume pivot
        _pivotNumber = ExpectedPivotNumber;
        _pivotStartHash = ExpectedPivotHash;
        _expectedNextHeader = new NextHeader(_pivotStartHash, _poSSwitcher.FinalTotalDifficulty);

        ulong startNumber = _pivotNumber;

        // In case we already have beacon sync happened before
        BlockHeader? lowestInserted = LowestInsertedBlockHeader;
        if (lowestInserted is not null && lowestInserted.Number <= _pivotNumber)
        {
            startNumber = lowestInserted.Number - 1;
            SetExpectedNextHeaderToParent(lowestInserted, _blockTree.GetTotalDifficulty(lowestInserted));
        }

        // the base class with starts with _lowestRequestedHeaderNumber - 1, so we offset it here.
        _lowestRequestedHeaderNumber = startNumber + 1;

        if (_logger.IsDebug)
            _logger.Debug($"Initialized beacon headers sync. lowestRequestedHeaderNumber: {_lowestRequestedHeaderNumber}," +
                          $"lowestInsertedBlockHeader: {lowestInserted?.ToString(BlockHeader.Format.FullHashAndNumber)}, pivotNumber: {_pivotNumber}, pivotDestination: {_pivot.PivotDestinationNumber}");
    }

    /// <remarks>Prepares nothing once the pivot changed, as the sync is then restarted.</remarks>
    protected override HeadersSyncBatch? PrepareRequest(int? requestSize, CancellationToken cancellationToken, out bool needsRequestSize)
    {
        lock (_pivotLock)
        {
            needsRequestSize = false;
            return PivotChanged ? null : base.PrepareRequest(requestSize, cancellationToken, out needsRequestSize);
        }
    }

    /// <remarks>Ignores the response once the pivot changed, as the new pivot sets the lowest inserted header itself.</remarks>
    public override SyncResponseHandlingResult HandleResponse(HeadersSyncBatch batch, PeerInfo? peer = null)
    {
        lock (_pivotLock)
        {
            if (!PivotChanged) return base.HandleResponse(batch, peer);

            batch.Dispose();
            return SyncResponseHandlingResult.Ignored;
        }
    }

    public override void InitializeFeed()
    {
        lock (_pivotLock)
        {
            base.InitializeFeed();
        }
    }

    private void ConnectHeaderChainInInvalidChainTracker(IReadOnlyList<BlockHeader?> batchResponse, bool onlyPersisted = false)
    {
        for (int i = 0; i < batchResponse.Count; i++)
        {
            BlockHeader? header = batchResponse[i];
            if (header?.Hash is not null)
            {
                if (onlyPersisted && _blockTree.FindHeader(header.Hash,
                    BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing,
                    header.Number) is null) continue;
                _invalidChainTracker.SetChildParent(header.Hash, header.ParentHash!);
            }
        }
    }

    protected override void InsertHeaders(IReadOnlyList<BlockHeader> headersToAdd, ReadOnlySpan<UInt256?> totalDifficulties)
    {
        if (_chainMerged)
        {
            if (_logger.IsTrace)
                _logger.Trace(
                    "Chain already merged, skipping header insert");
            return;
        }

        bool mergeWhenInserted = false;
        int lowestIndex = headersToAdd.Count;
        for (int i = headersToAdd.Count - 1; i >= 0; i--)
        {
            BlockHeader header = headersToAdd[i];

            // Found existing block in the block tree. The header must be readable too: after a crash a chain level
            // can outlive a lost deferred header write, and joining there would leave forward sync without the header.
            if (!_syncConfig.StrictMode
                && _blockTree.IsKnownBlock(header.Number, header.GetOrCalculateHash())
                && _blockTree.FindHeader(header.GetOrCalculateHash(), BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing, header.Number) is not null)
            {
                mergeWhenInserted = true;
                if (_logger.IsTrace)
                    _logger.Trace(
                        $"Found header to join dangling beacon chain {header.ToString(BlockHeader.Format.FullHashAndNumber)}");
                break;
            }

            lowestIndex = i;
        }

        BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.BeaconHeaderInsert;
        if (_expectedNextHeader.TotalDifficulty is null)
        {
            headerOptions |= BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded;
        }

        headersToAdd = headersToAdd.Slice(lowestIndex);
        totalDifficulties = totalDifficulties[lowestIndex..];

        // Empty when the highest header of the batch is already known: nothing to insert, only the merge to record.
        if (_logger.IsTrace)
            _logger.Trace(headersToAdd.Count == 0
                ? "No new header to add in beacon headers sync, the highest header of the batch is already known"
                : $"Adding {headersToAdd.Count} new header in beacon headers sync starting from {headersToAdd[0].ToString(BlockHeader.Format.FullHashAndNumber)}");

        AddBlockResult insertOutcome = AddBlockResult.Added;
        try
        {
            try
            {
                _blockTree.BulkInsertHeader(headersToAdd, totalDifficulties, headerOptions);
            }
            catch
            {
                try
                {
                    ConnectHeaderChainInInvalidChainTracker(headersToAdd, onlyPersisted: true);
                }
                catch (Exception exception)
                {
                    if (_logger.IsError) _logger.Error("Failed to connect partially inserted beacon headers", exception);
                }
                throw;
            }
            // Connecting only inserted headers bounds unaccepted peer data, at the cost of latestValidHash
            // propagation through headers that were validated but never inserted.
            ConnectHeaderChainInInvalidChainTracker(headersToAdd);
        }
        finally
        {
            // Beacon header need to set this manually because fast header sync feed skips setting this when LowestInsertedHeader
            // is already the lowest header which is the case with beacon header because it is set in blocktree.
            if (LowestInsertedBlockHeader is not null)
            {
                SetExpectedNextHeaderToParent(LowestInsertedBlockHeader, _blockTree.GetTotalDifficulty(LowestInsertedBlockHeader));
            }
        }

        if (_logger.IsTrace && headersToAdd.Count > 0)
            _logger.Trace(
                $"New header starting from {headersToAdd[0].ToString(BlockHeader.Format.FullHashAndNumber)} in beacon headers sync. InsertOutcome: {insertOutcome}");

        if (mergeWhenInserted) _chainMerged = true;
    }

    protected override UInt256? DetermineParentTotalDifficulty(BlockHeader header, UInt256? totalDifficulty) =>
        // Beacon header don't seem to care about TD.
        totalDifficulty is not null && totalDifficulty >= header.Difficulty
            ? totalDifficulty - header.Difficulty
            : null;

    // Without a total difficulty, the parent's is left unknown rather than derived.
    protected override bool CanDetermineParentTotalDifficulty(UInt256? totalDifficulty) => true;
}
