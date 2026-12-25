// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;
using Nethermind.Stats.SyncLimits;
using Nethermind.History;

[assembly: InternalsVisibleTo("Nethermind.Synchronization.Test")]

namespace Nethermind.Synchronization.FastBlocks
{
    public class ReceiptsSyncFeed : BarrierSyncFeed<ReceiptsSyncBatch?>
    {
        protected override ulong? LowestInsertedNumber => _syncPointers.LowestInsertedReceiptBlockNumber;
        protected override int BarrierWhenStartedMetadataDbKey => MetadataDbKeys.ReceiptsBarrierWhenStarted;
        protected override ulong SyncConfigBarrierCalc => ComputeBarrier(_blockTree.SyncPivot.BlockNumber);

        private ulong ComputeBarrier(ulong pivotNumber)
        {
            ulong requested = Math.Max(_syncConfig.AncientBodiesBarrier, _syncConfig.AncientReceiptsBarrier);
            ulong clamped = Math.Max(1UL, Math.Min(pivotNumber, requested));
            ulong? cutoffBlockNumber = _historyPruner.CutoffBlockNumber;
            return cutoffBlockNumber is null ? clamped : ulong.Max(clamped, cutoffBlockNumber.Value);
        }

        protected override Func<bool> HasPivot =>
            () => _blockTree.SyncPivot is (ulong pivotNumber, { } pivotHash) && _receiptStorage.HasBlock(pivotNumber, pivotHash);

        /// <summary>How many bodies of a batch are read at once. The reads mostly wait for the disk, so it does not depend on the cores.</summary>
        internal const int BodyReadConcurrency = 32;

        // Only sizes the next request, which is not built yet; its own allocation checks the exact range.
        private readonly FastBlocksRequestSizeStrategy _approximateAllocationStrategy;

        private readonly IBlockTree _blockTree;
        private readonly IBlockStore _blockStore;
        private readonly ISyncConfig _syncConfig;
        private readonly ISyncReport _syncReport;
        private readonly IReceiptStorage _receiptStorage;
        private readonly IReceiptsRootCalculator _receiptsRootCalculator;
        private readonly ISyncPointers _syncPointers;
        private readonly ISyncPeerPool _syncPeerPool;
        private readonly IHistoryPruner _historyPruner;
        private readonly ReceiptDownloadStrategy _receiptDownloadStrategy;
        private readonly ulong _flushDbInterval;
        private bool _receiptStorageTakesEncoded = true;

        private SyncStatusList _syncStatusList;

        private bool ShouldFinish => !_syncConfig.DownloadReceiptsInFastSync || AllDownloaded;
        private bool AllDownloaded => (_syncPointers.LowestInsertedReceiptBlockNumber ?? ulong.MaxValue) <= _barrier;

        public override bool IsFinished => AllDownloaded;
        public override string FeedName => nameof(ReceiptsSyncFeed);

        public ReceiptsSyncFeed(
            ISpecProvider specProvider,
            IBlockTree blockTree,
            IBlockStore blockStore,
            IReceiptStorage receiptStorage,
            IReceiptsRootCalculator receiptsRootCalculator,
            ISyncPointers syncPointers,
            ISyncPeerPool syncPeerPool,
            ISyncConfig syncConfig,
            ISyncReport syncReport,
            IHistoryPruner historyPruner,
            [KeyFilter(DbNames.Metadata)] IDb metadataDb,
            ILogManager logManager,
            ulong flushDbInterval = DefaultFlushDbInterval)
            : base(metadataDb, specProvider, logManager?.GetClassLogger<ReceiptsSyncFeed>() ?? default)
        {
            _receiptStorage = receiptStorage;
            _receiptsRootCalculator = receiptsRootCalculator;
            _syncPointers = syncPointers;
            _syncPeerPool = syncPeerPool;
            _syncConfig = syncConfig;
            _syncReport = syncReport;
            _blockTree = blockTree;
            _blockStore = blockStore;
            _historyPruner = historyPruner;
            _flushDbInterval = flushDbInterval;
            _receiptDownloadStrategy = new(_blockTree, _receiptStorage, _syncReport, _historyPruner);

            if (!_syncConfig.FastSync)
            {
                throw new InvalidOperationException("Entered fast blocks mode without fast blocks enabled in configuration.");
            }

            _pivotNumber = 0; // First reset in `InitializeFeed`.
            ResetSyncStatusList();
            _approximateAllocationStrategy = new(TransferSpeedType.Receipts, () => _syncStatusList.LowestInsertWithoutGaps);
        }

        public override void InitializeFeed()
        {
            ulong newPivotNumber = _blockTree.SyncPivot.BlockNumber;
            ulong newBarrier = ComputeBarrier(newPivotNumber);
            if (_pivotNumber != newPivotNumber || _barrier != newBarrier)
            {
                _pivotNumber = newPivotNumber;
                _barrier = newBarrier;
                if (_logger.IsInfo) _logger.Info($"Changed pivot in receipts sync. Now using pivot {_pivotNumber} and barrier {_barrier}");
                ResetSyncStatusList();
                InitializeMetadataDb();
            }
            base.InitializeFeed();
            _syncReport.FastBlocksReceipts.Reset(0, _pivotNumber - _barrier);
        }

        [MemberNotNull(nameof(_syncStatusList))]
        private void ResetSyncStatusList() => _syncStatusList = new SyncStatusList(
                _blockTree,
                _pivotNumber,
                _syncPointers.LowestInsertedReceiptBlockNumber,
                _barrier);

        protected override SyncMode ActivationSyncModes { get; }
            = SyncMode.FastReceipts & ~SyncMode.FastBlocks;

        public override bool IsMultiFeed => true;

        public override AllocationContexts Contexts => AllocationContexts.Receipts;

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
            _syncReport.FastBlocksReceipts.Update(_pivotNumber - _barrier);
            _syncReport.FastBlocksReceipts.MarkEnd();
        }

        public override async Task<ReceiptsSyncBatch?> PrepareRequest(CancellationToken token = default)
        {
            ReceiptsSyncBatch? batch = null;
            if (ShouldBuildANewBatch())
            {
                // Set the request size depending on the approximate allocation strategy.
                int requestSize =
                    (await _syncPeerPool.EstimateRequestLimit(RequestType.Receipts, _approximateAllocationStrategy, AllocationContexts.Receipts, token))
                    ?? GethSyncLimits.MaxReceiptFetch;

                BlockInfo?[] infos;
                while (!_syncStatusList.TryGetInfosForBatch(requestSize, _receiptDownloadStrategy, out infos))
                {
                    token.ThrowIfCancellationRequested();
                    Flush();
                    UpdateSyncReport();
                }

                if (infos[0] is not null)
                {
                    try
                    {
                        // The dispatch loop builds one batch at a time, so on a cold disk these reads limit the whole feed.
                        int firstEmpty = Array.IndexOf(infos, null);
                        int[] counts = new int[firstEmpty < 0 ? infos.Length : firstEmpty];
                        ParallelUnbalancedWork.For(0, counts.Length,
                            new ParallelOptions { MaxDegreeOfParallelism = BodyReadConcurrency, CancellationToken = token },
                            i => counts[i] = GetExpectedReceiptCount(infos[i]!));
                        batch = new ReceiptsSyncBatch(infos)
                        {
                            ExpectedReceiptCounts = counts,
                            Prioritized = true
                        };
                    }
                    catch (OperationCanceledException)
                    {
                        RestorePending(infos);
                        throw;
                    }
                    catch (Exception exception)
                    {
                        RestorePending(infos);
                        if (_logger.IsDebug) _logger.Debug($"Could not read the bodies of a receipts batch, retrying later: {exception.Message}");
                    }
                }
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
            _receiptStorage.Flush();
            _syncPointers.LowestInsertedReceiptBlockNumber = lowestInsertedAtPoint;
        }

        public override SyncResponseHandlingResult HandleResponse(ReceiptsSyncBatch? batch, PeerInfo? peer = null)
        {
            batch?.MarkHandlingStart();
            try
            {
                if (batch is null)
                {
                    if (_logger.IsDebug) _logger.Debug("Received a NULL batch as a response");
                    return SyncResponseHandlingResult.InternalError;
                }

                int added = InsertReceipts(batch);
                if (batch.RequestTimedOut) return SyncResponseHandlingResult.Emptish;
                if (added != 0) return SyncResponseHandlingResult.OK;
                if (batch.Response?.Count == 0)
                {
                    if (FastBlocksBatch.IsBelowAvailableHistory(batch.Infos, batch.EarliestBlockNumberAtRequest))
                        return SyncResponseHandlingResult.Emptish;
                    PeerInfo? source = batch.ResponseSourcePeer ?? peer;
                    if (source?.RecordHistoryEmpty(AllocationContexts.Receipts, batch.Infos) == true)
                        return SyncResponseHandlingResult.Emptish;
                }
                return SyncResponseHandlingResult.NoProgress;
            }
            catch (Exception) when (batch is not null)
            {
                RestorePending(batch.Infos);
                throw;
            }
            finally
            {
                batch?.Dispose();
                batch?.MarkHandlingEnd();
            }
        }

        private int GetExpectedReceiptCount(BlockInfo info)
        {
            using MemoryManager<byte>? blockRlp = _blockStore.GetOwnedRlp(info.BlockNumber, info.BlockHash);
            if (blockRlp is not null)
            {
                RlpReader block = new RlpReader(blockRlp.Memory.Span).EnterSequence(out _);
                block.SkipItem(); // Header
                return block.EnterSequence(out _).CountItems();
            }

            Block? cached = _blockTree.FindBlock(info.BlockHash,
                BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.ExcludeTxHashes, blockNumber: info.BlockNumber);
            return cached?.Transactions.Length ?? -1;
        }

        private void RestorePending(BlockInfo?[] infos)
        {
            foreach (BlockInfo? info in infos)
            {
                if (info is not null) _syncStatusList.MarkPending(info);
            }
        }

        private enum ReceiptPreparationOutcome
        {
            Invalid,
            MissingHeader,
            Encoded,
            Decoded
        }

        private readonly record struct PreparedReceipts(
            ReceiptPreparationOutcome Outcome,
            BlockHeader? Header = null,
            IReleaseSpec? Spec = null,
            TxReceipt[]? Receipts = null);

        private enum BatchItemOutcome : byte
        {
            Invalid,
            MissingHeader,
            MissingBlock,
            InvalidData,
            PreparedStorage,
            ReadyEncoded,
            ReadyDecoded
        }

        private struct BatchItemResult
        {
            public BatchItemOutcome Outcome;
            public BlockHeader? Header;
            public IReleaseSpec? Spec;
            public TxReceipt[]? Receipts;
            public PreparedReceiptsInsert? StorageWrite;
        }

        private PreparedReceipts PrepareReceipts(BlockInfo blockInfo, IOwnedReadOnlyList<TxReceipt[]?> response, int index)
        {
            BlockHeader? header = _blockTree.FindHeader(blockInfo.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber: blockInfo.BlockNumber);
            if (header is null)
            {
                if (_logger.IsDebug) _logger.Debug($"Could not find header {blockInfo.BlockNumber} ({blockInfo.BlockHash})");
                return new(ReceiptPreparationOutcome.MissingHeader);
            }

            // The header carries the timestamp that timestamp-activated receipt rules (EIP-7668) need.
            IReleaseSpec releaseSpec = _specProvider.GetSpec(header);
            if (response is NetworkBlockReceipts network && IsReceiptsRoot(network, index, releaseSpec, header.ReceiptsRoot))
            {
                return new(ReceiptPreparationOutcome.Encoded, header, releaseSpec);
            }

            TxReceipt[] receipts;
            try
            {
                receipts = response[index] ?? [];
            }
            catch (RlpReaderException e)
            {
                // Receipts kept encoded are decoded on first read, so a malformed response fails here.
                if (_logger.IsDebug) _logger.Debug($"Receipts of {blockInfo.BlockNumber} ({blockInfo.BlockHash}) do not decode: {e.Message}");
                return new(ReceiptPreparationOutcome.Invalid);
            }

            if (header.ReceiptsRoot == Keccak.EmptyTreeHash)
            {
                return receipts.Length == 0
                    ? new(ReceiptPreparationOutcome.Decoded, header, releaseSpec, receipts)
                    : new(ReceiptPreparationOutcome.Invalid);
            }

            // EIP-7668 roots ignore receipt blooms, so there is nothing to normalize.
            if (!releaseSpec.IsEip7668Enabled) NormalizeZeroBlooms(receipts);
            return _receiptsRootCalculator.GetReceiptsRoot(receipts, releaseSpec, header.ReceiptsRoot) == header.ReceiptsRoot
                ? new(ReceiptPreparationOutcome.Decoded, header, releaseSpec, receipts)
                : new(ReceiptPreparationOutcome.Invalid);
        }

        /// <returns><see langword="false"/> when the receipt store does not take encoded receipts.</returns>
        /// <exception cref="InvalidDataException">The receipts do not fit the block.</exception>
        private bool TryInsertKeptEncoded(IReceiptsInsertBatch insertBatch, BlockHeader header, MemoryManager<byte> blockRlp, NetworkBlockReceipts receipts, int index)
        {
            Transaction[] transactions = BlockBodyDecoder.DecodeEncodedTransactionsOfBlock(blockRlp.Memory);
            try
            {
                return _receiptStorageTakesEncoded = insertBatch.TryInsertNetworkReceipts(
                    new Block(header, new BlockBody(transactions, [])), receipts.GetEncoded(index), receipts.WithBloom);
            }
            finally
            {
                foreach (Transaction transaction in transactions) TxDecoder.TxObjectPool.Return(transaction);
            }
        }

        private static TxReceipt[] DecodeKeptEncoded(IReceiptSpec spec, NetworkBlockReceipts receipts, int index)
        {
            TxReceipt[] decoded = receipts[index];
            // The encoded root check takes the bloom of the logs for an all-zero one, so the decoded receipts need it too.
            if (!spec.IsEip7668Enabled) NormalizeZeroBlooms(decoded);
            return decoded;
        }

        /// <remarks>A root that differs is checked again on the decoded receipts, which the root calculator may normalize.</remarks>
        private bool IsReceiptsRoot(NetworkBlockReceipts receipts, int index, IReceiptSpec spec, Hash256? receiptsRoot)
        {
            ReadOnlyMemory<byte> encoded = receipts.GetEncoded(index);
            if (receiptsRoot == Keccak.EmptyTreeHash)
            {
                return encoded.Length == 1;
            }

            Hash256? root = _receiptsRootCalculator.GetReceiptsRoot(encoded, receipts.WithBloom, spec);
            return root is not null && root == receiptsRoot;
        }

        /// <summary>
        /// Recomputes a receipt's bloom from its logs when a peer ships an all-zero bloom for a
        /// receipt that has logs. A non-zero but wrong bloom is left alone and caught later by the
        /// receipts-root comparison.
        /// </summary>
        public static void NormalizeZeroBlooms(TxReceipt[] receipts)
        {
            for (int i = 0; i < receipts.Length; i++)
            {
                TxReceipt receipt = receipts[i];
                if ((receipt.Logs?.Length ?? 0) > 0 && receipt.Bloom == Bloom.Empty)
                {
                    receipt.Bloom = receipt.CalculateBloom();
                }
            }
        }

        private Block? FindBlock(BlockInfo blockInfo) =>
            _blockTree.FindBlock(blockInfo.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber: blockInfo.BlockNumber);

        private int InsertReceipts(ReceiptsSyncBatch batch)
        {
            using ArrayPoolList<ulong> insertedBlocks = new(batch.Infos.Length);
            IReceiptsInsertBatch insertBatch = _receiptStorage.StartInsertBatch();
            int validResponsesCount;
            try
            {
                validResponsesCount = AddReceipts(batch, insertBatch, insertedBlocks);
            }
            catch (Exception)
            {
                if (TryStore(insertBatch)) MarkInserted(insertedBlocks);
                throw;
            }

            insertBatch.Dispose();
            MarkInserted(insertedBlocks);
            UpdateSyncReport();
            LogPostProcessingBatchInfo(batch, validResponsesCount);
            return validResponsesCount;
        }

        private bool TryStore(IReceiptsInsertBatch insertBatch)
        {
            try
            {
                insertBatch.Dispose();
                return true;
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("Could not store the receipts inserted before the failure.", e);
                return false;
            }
        }

        private void MarkInserted(ArrayPoolList<ulong> insertedBlocks)
        {
            foreach (ulong blockNumber in insertedBlocks)
            {
                _syncStatusList.MarkInserted(blockNumber);
            }
        }

        private int AddReceipts(ReceiptsSyncBatch batch, IReceiptsInsertBatch insertBatch, ArrayPoolList<ulong> insertedBlocks)
        {
            bool hasBreachedProtocol = false;
            int validResponsesCount = 0;
            MissedBlocks missingHeaders = new();
            MissedBlocks missingBlocks = new();

            BlockInfo?[] blockInfos = batch.Infos;
            IOwnedReadOnlyList<TxReceipt[]?>? response = batch.Response;
            int responseCount = response?.Count ?? 0;
            int workLimit = Math.Min(blockInfos.Length, responseCount);
            int workCount = 0;
            while (workCount < workLimit && blockInfos[workCount] is not null)
            {
                workCount++;
            }

            bool stoppedAtNullInfo = workCount < workLimit;
            if (workCount > 0)
            {
                IPreparedReceiptsInsertBatch? preparedBatch = insertBatch as IPreparedReceiptsInsertBatch;
                BatchItemResult[] items = ArrayPool<BatchItemResult>.Shared.Rent(workCount);
                items.AsSpan(0, workCount).Clear();
                try
                {
                    int firstInvalidIndex = int.MaxValue;
                    if (workCount == 1)
                    {
                        PrepareBatchItem(blockInfos[0]!, response!, 0, preparedBatch, ref firstInvalidIndex, ref items[0]);
                    }
                    else
                    {
                        int processorCount = Environment.ProcessorCount;
                        using ParallelUnbalancedWork.WorkerScope? workerScope = processorCount > 1
                            ? ParallelUnbalancedWork.BeginWorkerScope(processorCount)
                            : null;
                        ParallelUnbalancedWork.For(0, workCount, i =>
                            PrepareBatchItem(blockInfos[i]!, response!, i, preparedBatch, ref firstInvalidIndex, ref items[i]));
                    }

                    for (int i = 0; i < workCount; i++)
                    {
                        BlockInfo blockInfo = blockInfos[i]!;
                        ref BatchItemResult item = ref items[i];
                        if (hasBreachedProtocol)
                        {
                            item.StorageWrite?.Dispose();
                            _syncStatusList.MarkPending(blockInfo);
                            continue;
                        }

                        switch (item.Outcome)
                        {
                            case BatchItemOutcome.PreparedStorage:
                                try
                                {
                                    preparedBatch!.InsertPrepared(item.StorageWrite!);
                                    insertedBlocks.Add(blockInfo.BlockNumber);
                                    validResponsesCount++;
                                    batch.ResponseSourcePeer?.RecordHistoryData(AllocationContexts.Receipts, blockInfo.BlockNumber);
                                }
                                catch (InvalidDataException)
                                {
                                    _syncStatusList.MarkPending(blockInfo);
                                }

                                break;

                            case BatchItemOutcome.ReadyEncoded:
                            case BatchItemOutcome.ReadyDecoded:
                                {
                                    bool keptEncoded = item.Outcome == BatchItemOutcome.ReadyEncoded;
                                    // Receipts kept encoded need the block's transaction hashes only; the decoded ones go through
                                    // receipt recovery, which reads the transactions' recipients.
                                    using MemoryManager<byte>? blockRlp = keptEncoded && _receiptStorageTakesEncoded
                                        ? _blockStore.GetOwnedRlp(blockInfo.BlockNumber, blockInfo.BlockHash)
                                        : null;
                                    Block? block = blockRlp is null ? FindBlock(blockInfo) : null;
                                    if (blockRlp is null && block is null)
                                    {
                                        RecordMissingBlock(blockInfo, ref missingBlocks);
                                    }
                                    else
                                    {
                                        try
                                        {
                                            if (blockRlp is null || !TryInsertKeptEncoded(insertBatch, item.Header!, blockRlp, (NetworkBlockReceipts)response!, i))
                                            {
                                                block ??= FindBlock(blockInfo) ?? throw new InvalidDataException($"Block {blockInfo.BlockNumber} ({blockInfo.BlockHash}) is not stored.");
                                                TxReceipt[] receipts = keptEncoded
                                                    ? DecodeKeptEncoded(item.Spec!, (NetworkBlockReceipts)response!, i)
                                                    : item.Receipts!;
                                                insertBatch.Insert(block, receipts);
                                            }

                                            insertedBlocks.Add(blockInfo.BlockNumber);
                                            validResponsesCount++;
                                            // Receipts inserted still encoded never load the block.
                                            batch.ResponseSourcePeer?.RecordHistoryData(AllocationContexts.Receipts, blockInfo.BlockNumber);
                                        }
                                        catch (InvalidDataException)
                                        {
                                            _syncStatusList.MarkPending(blockInfo);
                                        }
                                    }

                                    break;
                                }

                            case BatchItemOutcome.MissingBlock:
                                RecordMissingBlock(blockInfo, ref missingBlocks);
                                break;

                            case BatchItemOutcome.InvalidData:
                                _syncStatusList.MarkPending(blockInfo);
                                break;

                            case BatchItemOutcome.MissingHeader:
                                missingHeaders.Add(blockInfo.BlockNumber);
                                _syncStatusList.MarkPending(blockInfo);
                                break;

                            default:
                                hasBreachedProtocol = true;
                                if (_logger.IsDebug) _logger.Debug($"{batch} - reporting INVALID - tx or uncles");

                                if (batch.ResponseSourcePeer is not null)
                                {
                                    _syncPeerPool.ReportBreachOfProtocol(batch.ResponseSourcePeer, DisconnectReason.InvalidReceiptRoot, "invalid tx or uncles root");
                                }

                                _syncStatusList.MarkPending(blockInfo);
                                break;
                        }
                    }
                }
                finally
                {
                    for (int i = 0; i < workCount; i++)
                    {
                        items[i].StorageWrite?.Dispose();
                    }

                    ArrayPool<BatchItemResult>.Shared.Return(items, clearArray: true);
                }
            }

            if (!stoppedAtNullInfo)
            {
                for (int i = workCount; i < blockInfos.Length; i++)
                {
                    BlockInfo? blockInfo = blockInfos[i];
                    if (blockInfo is not null)
                    {
                        _syncStatusList.MarkPending(blockInfo);
                    }
                }
            }

            // The batch is re-pended and retried, so warn once per batch rather than once per block.
            if (_logger.IsWarn)
            {
                if (missingHeaders.Count > 0) _logger.Warn($"Could not find headers of {missingHeaders}");
                if (missingBlocks.Count > 0) _logger.Warn($"Could not find {missingBlocks}");
            }

            return validResponsesCount;
        }

        private void PrepareBatchItem(
            BlockInfo blockInfo,
            IOwnedReadOnlyList<TxReceipt[]?> response,
            int index,
            IPreparedReceiptsInsertBatch? preparedBatch,
            ref int firstInvalidIndex,
            ref BatchItemResult result)
        {
            if (index > Volatile.Read(ref firstInvalidIndex))
            {
                return;
            }

            PreparedReceipts prepared = PrepareReceipts(blockInfo, response, index);
            if (prepared.Outcome == ReceiptPreparationOutcome.Invalid)
            {
                InterlockedEx.Min(ref firstInvalidIndex, index);
                result.Outcome = BatchItemOutcome.Invalid;
                return;
            }

            if (prepared.Outcome == ReceiptPreparationOutcome.MissingHeader)
            {
                result.Outcome = BatchItemOutcome.MissingHeader;
                return;
            }

            if (preparedBatch is null)
            {
                result.Outcome = prepared.Outcome == ReceiptPreparationOutcome.Encoded
                    ? BatchItemOutcome.ReadyEncoded
                    : BatchItemOutcome.ReadyDecoded;
                result.Header = prepared.Header;
                result.Spec = prepared.Spec;
                result.Receipts = prepared.Receipts;
                return;
            }

            if (index > Volatile.Read(ref firstInvalidIndex))
            {
                return;
            }

            try
            {
                if (prepared.Outcome == ReceiptPreparationOutcome.Encoded && Volatile.Read(ref _receiptStorageTakesEncoded))
                {
                    NetworkBlockReceipts network = (NetworkBlockReceipts)response!;
                    using MemoryManager<byte>? blockRlp = _blockStore.GetOwnedRlp(blockInfo.BlockNumber, blockInfo.BlockHash);
                    if (blockRlp is not null)
                    {
                        if (preparedBatch.TryPrepareNetworkReceipts(
                            prepared.Header!, blockRlp.Memory, network.GetEncoded(index), network.WithBloom, prepared.Spec!, out result.StorageWrite))
                        {
                            result.Outcome = BatchItemOutcome.PreparedStorage;
                            return;
                        }

                        Volatile.Write(ref _receiptStorageTakesEncoded, false);
                    }
                }

                Block? block = FindBlock(blockInfo);
                if (block is null)
                {
                    result.Outcome = BatchItemOutcome.MissingBlock;
                    return;
                }

                TxReceipt[] receipts = prepared.Outcome == ReceiptPreparationOutcome.Encoded
                    ? DecodeKeptEncoded(prepared.Spec!, (NetworkBlockReceipts)response!, index)
                    : prepared.Receipts!;
                if (preparedBatch.TryPrepare(block, receipts, prepared.Spec!, out result.StorageWrite))
                {
                    result.Outcome = BatchItemOutcome.PreparedStorage;
                    return;
                }

                result.Outcome = BatchItemOutcome.ReadyDecoded;
                result.Header = prepared.Header;
                result.Spec = prepared.Spec;
                result.Receipts = receipts;
            }
            catch (InvalidDataException)
            {
                result.Outcome = BatchItemOutcome.InvalidData;
            }
        }

        private void RecordMissingBlock(BlockInfo blockInfo, ref MissedBlocks missingBlocks)
        {
            if (blockInfo.BlockNumber >= _barrier)
            {
                missingBlocks.Add(blockInfo.BlockNumber);
                if (_logger.IsDebug) _logger.Debug($"Could not find block {blockInfo.BlockNumber} ({blockInfo.BlockHash})");
            }

            _syncStatusList.MarkPending(blockInfo);
        }

        /// <summary>Counts the blocks of a batch that were missing locally and names the range they span.</summary>
        private struct MissedBlocks
        {
            private ulong _lowest;
            private ulong _highest;

            public int Count { get; private set; }

            public void Add(ulong blockNumber)
            {
                _lowest = Count == 0 ? blockNumber : Math.Min(_lowest, blockNumber);
                _highest = Math.Max(_highest, blockNumber);
                Count++;
            }

            public override readonly string ToString() =>
                Count == 1 ? $"block {_lowest}" : $"{Count} blocks in range {_lowest}-{_highest}";
        }

        private void LogPostProcessingBatchInfo(ReceiptsSyncBatch batch, int validResponsesCount)
        {
            if (_logger.IsDebug)
                _logger.Debug(
                    $"{nameof(ReceiptsSyncBatch)} back from {batch.ResponseSourcePeer} with {validResponsesCount}/{batch.Infos.Length}");
        }

        private void UpdateSyncReport()
        {
            _syncReport.FastBlocksReceipts.Update(_pivotNumber - _syncStatusList.LowestInsertWithoutGaps);
            _syncReport.FastBlocksReceipts.CurrentQueued = _syncStatusList.QueueSize;
        }

        private class ReceiptDownloadStrategy(IBlockTree blockTree, IReceiptStorage receiptStorage, ISyncReport syncReport, IHistoryPruner historyPruner) : IBlockDownloadStrategy
        {
            public bool ShouldDownloadBlock(BlockInfo info)
            {
                bool hasReceipt = receiptStorage.HasBlock(info.BlockNumber, info.BlockHash);
                ulong? cutoff = historyPruner?.CutoffBlockNumber;
                cutoff = cutoff is null ? null : ulong.Min(cutoff!.Value, blockTree.SyncPivot.BlockNumber);
                bool shouldDownload = !hasReceipt && (cutoff is null || info.BlockNumber >= cutoff);
                if (!shouldDownload) syncReport.FastBlocksReceipts.IncrementSkipped();
                return shouldDownload;
            }
        }
    }
}
