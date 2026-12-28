// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ConcurrentCollections;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;
using Nethermind.State.Repositories;
using Nethermind.Stats.SyncLimits;

namespace Nethermind.Synchronization.FastBlocks
{
    /// <summary>
    /// Downloads the headers from the sync pivot down to <see cref="HeadersDestinationNumber"/>, inserting them in
    /// descending order.
    /// </summary>
    /// <remarks>
    /// A response that does not connect to the lowest inserted header yet is kept as a dependency until it does.
    /// <see cref="InitializeFeed"/> must be called before each <see cref="SimpleDispatcher{T}.Run"/> and
    /// <see cref="ClearQueues"/> after it, never during one.
    /// </remarks>
    public class HeadersSyncFeed(
        IBlockTree blockTree,
        ISyncPeerPool syncPeerPool,
        ISyncConfig syncConfig,
        ISyncReport syncReport,
        IPoSSwitcher poSSwitcher,
        ILogManager logManager,
        IChainLevelInfoRepository chainLevelInfoRepository,
        IHeaderStore headerStore,
        ITotalDifficultyStrategy? totalDifficultyStrategy = null) : ISimpleSyncFeed<HeadersSyncBatch>, IDisposable
    {
        private readonly ILogger _logger = logManager.GetClassLogger<HeadersSyncFeed>();
        private readonly ISyncPeerPool _syncPeerPool = syncPeerPool;
        protected readonly ISyncReport _syncReport = syncReport;
        protected readonly IBlockTree _blockTree = blockTree;
        protected readonly ISyncConfig _syncConfig = syncConfig;
        private readonly IPoSSwitcher _poSSwitcher = poSSwitcher;
        private readonly ITotalDifficultyStrategy _totalDifficultyStrategy = totalDifficultyStrategy ?? new CumulativeTotalDifficultyStrategy();
        private readonly IChainLevelInfoRepository _chainLevelInfoRepository = chainLevelInfoRepository;
        private readonly IHeaderStore _headerStore = headerStore;
        private FastBlocksAllocationStrategy _approximateAllocationStrategy = new(TransferSpeedType.Headers, 0, false);

        private readonly Lock _handlerLock = new();

        private readonly ulong _fastHeadersMemoryBudget = syncConfig.FastHeadersMemoryBudget;
        private readonly int _emptyRequestDelayMs = syncConfig.SyncDispatcherEmptyRequestDelayMs;
        protected ulong _lowestRequestedHeaderNumber;
        protected ulong _pivotNumber;

        protected record NextHeader(Hash256? Hash256, UInt256? TotalDifficulty);
        protected NextHeader _expectedNextHeader = new(null, null); // First set in `ResetPivot`.

        /// <summary>
        /// Requests awaiting to be sent - these are results of partial or invalid responses being queued again
        /// </summary>
        protected readonly ConcurrentQueue<HeadersSyncBatch> _pending = new();

        /// <summary>
        /// Requests sent to peers for which responses have not been received yet
        /// </summary>
        protected readonly ConcurrentHashSet<HeadersSyncBatch> _sent = [];

        /// <summary>
        /// Responses received from peers but waiting in a queue for some other requests to be handled first, keyed by
        /// the number of their highest header. Also holds a response the block tree could not accept yet.
        /// </summary>
        private readonly NonBlocking.ConcurrentDictionary<ulong, HeadersSyncBatch> _dependencies = new();
        // Stop gap method to reduce allocations from non-struct enumerator
        // https://github.com/dotnet/runtime/pull/38296

        private ulong _memoryEstimate;
        private long _headersEstimate;

        protected virtual BlockHeader? LowestInsertedBlockHeader
        {
            get => _blockTree.LowestInsertedHeader;
            set => _blockTree.LowestInsertedHeader = value;
        }

        protected virtual ProgressLogger HeadersSyncProgressLoggerReport => _syncReport.FastBlocksHeaders;

        protected virtual ulong HeadersDestinationNumber => 0;
        protected virtual bool AllHeadersDownloaded => (LowestInsertedBlockHeader?.Number ?? ulong.MaxValue) <= 1UL;

        public bool IsFinished => AllHeadersDownloaded;

        protected virtual ulong TotalBlocks => _blockTree.SyncPivot.BlockNumber;

        private long HeadersInQueue
        {
            get
            {
                long headersEstimate = Volatile.Read(ref _headersEstimate);
                if (headersEstimate < 0)
                {
                    headersEstimate = CalculateHeadersInQueue();
                    Volatile.Write(ref _headersEstimate, headersEstimate);
                }

                return headersEstimate;
            }
        }

        private long CalculateHeadersInQueue()
        {
            // Reuse the enumerator
            using IEnumerator<KeyValuePair<ulong, HeadersSyncBatch>> enumerator = _dependencies.GetEnumerator();

            long count = 0;
            while (enumerator.MoveNext())
            {
                count += enumerator.Current.Value.Response?.Count ?? 0;
            }

            return count;
        }

        private ulong MemoryInQueue
        {
            get
            {
                ulong memoryEstimate = Volatile.Read(ref _memoryEstimate);
                if (memoryEstimate == ulong.MaxValue)
                {
                    memoryEstimate = CalculateMemoryInQueue();
                    Volatile.Write(ref _memoryEstimate, memoryEstimate);
                }

                return memoryEstimate;
            }
        }

        private ulong CalculateMemoryInQueue()
        {
            // Reuse the enumerator
            using IEnumerator<KeyValuePair<ulong, HeadersSyncBatch>> enumerator = _dependencies.GetEnumerator();

            ulong amount = 0;
            while (enumerator.MoveNext())
            {
                amount += (ulong)enumerator.Current.Value.ResponseSizeEstimate;
            }

            return amount;
        }

        /// <summary>Starts the download over from the sync pivot, or from below the lowest inserted header.</summary>
        public virtual void InitializeFeed()
        {
            ResetPivot();

            // null lowest header means nothing inserted yet — without this guard the bar would briefly read 100%.
            ulong currentValue = LowestInsertedBlockHeader is null ? 0UL : (_pivotNumber - LowestInsertedBlockHeader.Number + 1);
            HeadersSyncProgressLoggerReport.Reset(currentValue, TotalBlocks);
        }

        protected virtual void ResetPivot()
        {
            (ulong pivotNumberUlong, Hash256? nextHeaderHash) = _blockTree.SyncPivot;
            _pivotNumber = pivotNumberUlong;
            _lowestRequestedHeaderNumber = _pivotNumber + 1; // Because we want the pivot to be requested
            _expectedNextHeader = new NextHeader(nextHeaderHash, TryGetPivotTotalDifficulty(nextHeaderHash));

            // Resume logic
            BlockHeader? lowestInserted = _blockTree.LowestInsertedHeader;
            if (lowestInserted is not null && lowestInserted.Number == _pivotNumber && lowestInserted.Hash != nextHeaderHash)
            {
                // A lowest inserted header at the pivot height that is not the pivot does not belong to this sync,
                // so start from the pivot again.
                _blockTree.LowestInsertedHeader = null;
                lowestInserted = null;
            }

            // `<=`: when only the pivot is inserted, resume from its parent rather than requesting the pivot again.
            if (lowestInserted is not null && lowestInserted.Number <= _pivotNumber)
            {
                ulong lowestInsertedNumber = lowestInserted.Number;
                lowestInserted = _blockTree.FindHeader(lowestInsertedNumber, BlockTreeLookupOptions.RequireCanonical);
                UInt256? lowestInsertedTotalDifficulty = lowestInserted is null ? null : _blockTree.GetTotalDifficulty(lowestInserted);

                // In case of some strange corruption (including a missing chain level, in which case the header
                // is not found at all), we will have to reset the whole sync.
                if (lowestInsertedTotalDifficulty is null)
                {
                    if (_logger.IsWarn) _logger.Warn($"Missing canonical header or total difficulty on lowest inserted header: {lowestInserted?.ToString(BlockHeader.Format.Short) ?? $"block {lowestInsertedNumber}"}. Resetting header sync.");
                    _blockTree.LowestInsertedHeader = null;
                }
                else
                {
                    SetExpectedNextHeaderToParent(lowestInserted!, lowestInsertedTotalDifficulty);
                    _lowestRequestedHeaderNumber = lowestInsertedNumber;
                }
            }
        }

        private UInt256 TryGetPivotTotalDifficulty(Hash256? headerHash)
        {
            if (_pivotNumber == _syncConfig.PivotNumber)
                return _syncConfig.PivotTotalDifficultyParsed; // Pivot is the same as in config

            BlockHeader? pivotHeader = headerHash is null ? null : _blockTree.FindHeader(headerHash, BlockTreeLookupOptions.RequireCanonical | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
            if (pivotHeader is not null && _blockTree.GetTotalDifficulty(pivotHeader) is { } pivotTotalDifficulty) return pivotTotalDifficulty;

            // Probably PoS
            if (_poSSwitcher.FinalTotalDifficulty is not null) return _poSSwitcher.FinalTotalDifficulty.Value;

            throw new InvalidOperationException(
                $"Unable to determine final total difficulty of pivot ({_pivotNumber}, {headerHash})");
        }

        private bool ShouldBuildANewBatch()
        {
            // `<=` because `HeadersDestinationNumber` (beacon: `PivotDestinationNumber`) can advance
            // above `_lowestRequestedHeaderNumber` mid-sync; `==` would let `BuildNewBatch` produce a negative `RequestSize`.
            bool destinationHeaderRequested = _lowestRequestedHeaderNumber <= HeadersDestinationNumber;

            return !AllHeadersDownloaded
                   && !destinationHeaderRequested
                   && MemoryInQueue < _fastHeadersMemoryBudget;
        }

        protected void ClearDependencies()
        {
            foreach (KeyValuePair<ulong, HeadersSyncBatch> kvp in _dependencies)
            {
                kvp.Value.Dispose();
            }
            _dependencies.Clear();
            MarkDirty();
        }

        public void ReportFinished()
        {
            HeadersSyncProgressLoggerReport.Update(TotalBlocks);
            HeadersSyncProgressLoggerReport.CurrentQueued = 0;
            HeadersSyncProgressLoggerReport.MarkEnd();
        }

        /// <summary>Drops every batch left over from a run, such as dependencies from wrong branches.</summary>
        public void ClearQueues()
        {
            ClearDependencies();
            ClearPending();
            _sent.DisposeItems();
            _sent.Clear();
        }

        private void HandleDependentBatches(CancellationToken cancellationToken)
        {
            long processedBatchCount = 0;
            long maxBatchToProcess = (MemoryInQueue < _fastHeadersMemoryBudget / 2) ? 2 : 4; // Try to keep queue large
            while (processedBatchCount < maxBatchToProcess && NextHeaderNumber is { } nextHeaderNumber && _dependencies.TryRemove(nextHeaderNumber, out HeadersSyncBatch? dependentBatch))
            {
                using (dependentBatch)
                {
                    MarkDirty();
                    try
                    {
                        InsertHeaders(dependentBatch);
                    }
                    catch (OperationCanceledException)
                    {
                        RequeueAsNewBatch(dependentBatch);
                        throw;
                    }
                    catch (BlockTreeNotReadyException)
                    {
                        if (_logger.IsDebug) _logger.Debug($"Deferring dependent batch {dependentBatch} while the block tree cannot accept headers.");
                        RetainResponse(dependentBatch);
                        return;
                    }
                    catch (Exception e)
                    {
                        // Propagating would end the dispatch loop and finish the feed, disposing the
                        // queue. The range is only recoverable while the feed runs, so stop draining here.
                        RequeueAsNewBatch(dependentBatch);
                        if (_logger.IsError) _logger.Error($"Failed to insert dependent batch {dependentBatch}", e);
                        return;
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    processedBatchCount++;
                }
            }
        }

        /// <summary>The number of the header to insert next, or <see langword="null"/> once genesis is inserted.</summary>
        private ulong? NextHeaderNumber
        {
            get
            {
                ulong numberAbove = LowestInsertedBlockHeader?.Number ?? _pivotNumber + 1;
                return numberAbove == 0 ? null : numberAbove - 1;
            }
        }

        private bool HasDependencyToProcess => NextHeaderNumber is { } nextHeaderNumber && _dependencies.ContainsKey(nextHeaderNumber);

        /// <returns>The next batch to download, or <see langword="null"/> once every header is inserted.</returns>
        public async Task<HeadersSyncBatch?> PrepareRequest(CancellationToken cancellationToken = default)
        {
            while (true)
            {
                HeadersSyncBatch? batch = PrepareRequest(null, cancellationToken, out bool needsRequestSize);
                if (needsRequestSize)
                {
                    int requestSize = await _syncPeerPool.EstimateRequestLimit(RequestType.Headers, _approximateAllocationStrategy,
                        AllocationContexts.Headers, cancellationToken) ?? GethSyncLimits.MaxHeaderFetch;
                    batch = PrepareRequest(requestSize, cancellationToken, out _);
                }

                if (batch is not null || AllHeadersDownloaded) return batch;

                await Task.Delay(_emptyRequestDelayMs, cancellationToken);
            }
        }

        /// <returns>The next batch to download, or <see langword="null"/> when there is none to download now.</returns>
        protected virtual HeadersSyncBatch? PrepareRequest(int? requestSize, CancellationToken cancellationToken, out bool needsRequestSize)
        {
            needsRequestSize = false;
            lock (_handlerLock)
            {
                if (!_blockTree.CanAcceptNewBlocks) return null;
                if (requestSize is null)
                {
                    do
                    {
                        ulong? lowestBefore = LowestInsertedBlockHeader?.Number;
                        HandleDependentBatches(cancellationToken);
                        // A stalled dependency must not keep the handler lock busy.
                        if (LowestInsertedBlockHeader?.Number == lowestBefore) break;
                    } while (_pending.IsEmpty && !ShouldBuildANewBatch() && HasDependencyToProcess);
                }

                bool retryPending = _pending.TryDequeue(out HeadersSyncBatch? batch);
                if (retryPending && _logger.IsTrace) _logger.Trace($"Dequeue batch {batch}");
                if (batch is null && ShouldBuildANewBatch())
                {
                    if (requestSize is null)
                    {
                        needsRequestSize = true;
                        return null;
                    }

                    batch = ProcessPersistedHeadersOrBuildNewBatch(requestSize.Value, cancellationToken, out retryPending);
                    if (_logger.IsTrace) _logger.Trace($"New batch {batch}");
                }

                if (batch is not null)
                {
                    if (!_blockTree.CanAcceptNewBlocks)
                    {
                        _pending.Enqueue(batch);
                        return null;
                    }
                    if (retryPending)
                    {
                        batch.MarkRetry();
                    }
                    _sent.Add(batch);
                    ulong lowestNumber = LowestInsertedBlockHeader?.Number ?? 0UL;
                    if (batch.StartNumber >= lowestNumber.SaturatingSub(FastBlocksPriorities.ForHeaders))
                    {
                        batch.Prioritized = true;
                    }

                    if (_logger.IsDebug) _logger.Debug($"FastHeader LogStateOnPrepare: LOWEST_INSERTED {LowestInsertedBlockHeader?.Number}, LOWEST_REQUESTED {_lowestRequestedHeaderNumber}, DEPENDENCIES {_dependencies.Count}, SENT: {_sent.Count}, PENDING: {_pending.Count}");
                }

                return batch;
            }
        }

        private HeadersSyncBatch? ProcessPersistedHeadersOrBuildNewBatch(int requestSize, CancellationToken cancellationToken, out bool retryPending)
        {
            retryPending = false;
            HeadersSyncBatch? batch;
            do
            {
                batch = ProcessPersistedPortion(BuildNewBatch(requestSize));

                if (batch is null)
                {
                    // Return new pending batch first
                    if (_pending.TryDequeue(out batch))
                    {
                        retryPending = true;
                        return batch;
                    }

                    // If it can process new batch, do it otherwise, this loop will keep filling up the memory
                    // and a lot of the CPU cycle is spent on calculating memory.
                    if (HasDependencyToProcess) HandleDependentBatches(cancellationToken);
                }

            } while (batch is null && ShouldBuildANewBatch() && !cancellationToken.IsCancellationRequested);
            return batch;
        }

        private HeadersSyncBatch BuildNewBatch(int requestSize)
        {
            HeadersSyncBatch batch = new();
            ulong requestSizeU = (ulong)requestSize;
            batch.StartNumber = Math.Max(HeadersDestinationNumber, _lowestRequestedHeaderNumber.SaturatingSub(requestSizeU));
            batch.RequestSize = (int)Math.Min(_lowestRequestedHeaderNumber - HeadersDestinationNumber, requestSizeU);
            _lowestRequestedHeaderNumber = batch.StartNumber;
            return batch;
        }

        public virtual SyncResponseHandlingResult HandleResponse(HeadersSyncBatch batch, PeerInfo? peer = null)
        {
            batch.InsertedHeadersCount = 0;
            try
            {
                if (!_sent.TryRemove(batch))
                {
                    if (_logger.IsDebug) _logger.Debug("Ignoring batch not in sent record");
                    return SyncResponseHandlingResult.Ignored;
                }

                try
                {
                    if ((batch.Response?.Count ?? 0) == 0)
                    {
                        batch.MarkHandlingStart();
                        if (_logger.IsTrace) _logger.Trace($"{batch} - came back EMPTY");
                        RequeueAsNewBatch(batch, skipPersisted: false);
                        return batch.RequestTimedOut ? SyncResponseHandlingResult.Emptish
                            : batch.ResponseSourcePeer is null ? SyncResponseHandlingResult.NotAssigned : SyncResponseHandlingResult.NoProgress;
                    }

                    if (batch.RequestSize == 0)
                    {
                        return SyncResponseHandlingResult.Emptish;
                    }

                    lock (_handlerLock)
                    {
                        batch.MarkHandlingStart();
                        int added = InsertHeaders(batch);
                        return batch.InsertedHeadersCount > 0 ? SyncResponseHandlingResult.OK
                            : added > 0 ? SyncResponseHandlingResult.Emptish : SyncResponseHandlingResult.NoProgress;
                    }
                }
                catch (BlockTreeNotReadyException)
                {
                    if (_logger.IsDebug) _logger.Debug($"Deferring batch {batch} while the block tree cannot accept headers.");
                    RetainResponse(batch);
                    return SyncResponseHandlingResult.Ignored;
                }
                catch
                {
                    RequeueAsNewBatch(batch);
                    throw;
                }
                finally
                {
                    batch.MarkHandlingEnd();
                }
            }
            finally
            {
                batch.Dispose();
            }
        }

        private static HeadersSyncBatch BuildRightFiller(HeadersSyncBatch batch, int rightFillerSize)
        {
            HeadersSyncBatch rightFiller = new();
            rightFiller.StartNumber = batch.EndNumber.SaturatingSub((ulong)(rightFillerSize - 1));
            rightFiller.RequestSize = rightFillerSize;
            return rightFiller;
        }

        private static HeadersSyncBatch BuildLeftFiller(HeadersSyncBatch batch, int leftFillerSize)
        {
            HeadersSyncBatch leftFiller = new();
            leftFiller.StartNumber = batch.StartNumber;
            leftFiller.RequestSize = leftFillerSize;
            return leftFiller;
        }

        /// <summary>
        /// Builds the batch to add to <c>_dependencies</c>, covering the response up to <paramref name="lastIndex"/>.
        /// It must end there: that header's number becomes the key.
        /// </summary>
        /// <param name="lastIndex">The highest non-null position in the response.</param>
        private static HeadersSyncBatch BuildDependentBatch(HeadersSyncBatch batch, int lastIndex)
        {
            ReadOnlySpan<BlockHeader?> response = batch.Response!.AsSpan();
            int firstIndex = lastIndex;
            for (int i = 0; i < lastIndex; i++)
            {
                if (response[i] is null) continue;

                firstIndex = i;
                break;
            }

            int count = lastIndex - firstIndex + 1;
            return new()
            {
                StartNumber = batch.StartNumber + (ulong)firstIndex,
                RequestSize = count,
                Response = response.Slice(firstIndex, count).ToPooledList(),
                ResponseSourcePeer = batch.ResponseSourcePeer
            };
        }

        /// <summary>
        /// Queues <paramref name="batch"/>'s range for download again.
        /// </summary>
        /// <remarks>
        /// The original batch remains owned by its handler and is disposed on completion, so the retry
        /// needs independent ownership. A range already queued as a filler may be requested twice;
        /// the duplicate is dropped as already inserted.
        /// By default, <see cref="ProcessPersistedPortion"/> is skipped: it inserts headers too, so it can fail
        /// the same way. The range may therefore include headers already on disk.
        /// </remarks>
        private void RequeueAsNewBatch(HeadersSyncBatch batch, bool skipPersisted = true) => EnqueueBatch(new HeadersSyncBatch
        {
            StartNumber = batch.StartNumber,
            RequestSize = batch.RequestSize
        }, skipPersisted);

        /// <summary>
        /// Keeps the response of <paramref name="batch"/>, whose highest header is the one to insert next, as a
        /// dependency to insert once the block tree accepts headers again.
        /// </summary>
        private void RetainResponse(HeadersSyncBatch batch)
        {
            HeadersSyncBatch retained = new()
            {
                StartNumber = batch.StartNumber,
                RequestSize = batch.RequestSize,
                Response = batch.Response
            };
            batch.Response = null;
            if (NextHeaderNumber is { } nextHeaderNumber && _dependencies.TryAdd(nextHeaderNumber, retained))
            {
                MarkDirty();
                return;
            }

            // Another response is already waiting there, so download the range again rather than lose it.
            RequeueAsNewBatch(retained);
            retained.Dispose();
        }

        private void ClearPending()
        {
            while (_pending.TryDequeue(out HeadersSyncBatch? batch)) batch.Dispose();
        }

        private void EnqueueBatch(HeadersSyncBatch batch, bool skipPersisted = false)
        {
            HeadersSyncBatch? left = skipPersisted ? batch : ProcessPersistedPortion(batch);
            if (left is not null)
            {
                _pending.Enqueue(left);
            }
        }

        /// <summary>
        /// Check for portion of header that is already persisted and process them, returning a null batch
        /// if the whole portion is already persisted and does not require download.
        /// If only portion of the batch is persisted, then return a new batch that need to be downloaded.
        /// </summary>
        /// <param name="batch"></param>
        /// <returns></returns>
        private HeadersSyncBatch? ProcessPersistedPortion(HeadersSyncBatch batch)
        {
            ChainLevelInfo? level = _chainLevelInfoRepository.LoadLevel(batch.EndNumber);
            // Don't worry about fork — `InsertHeaders` will check for fork and retry if not on the right fork.
            Hash256? seedHash = level?.BlockInfos is { Length: > 0 } infos ? infos[0].BlockHash : null;
            if (seedHash is null) return batch;

            IOwnedReadOnlyList<BlockHeader> headers =
                _headerStore.FindReversedHeaders(batch.EndNumber, seedHash, batch.RequestSize);

            if (headers.Count == 0)
            {
                headers.Dispose();
                return batch;
            }

            int newRequestSize = batch.RequestSize - headers.Count;
            ReadOnlySpan<BlockHeader> headersSpan = headers.AsSpan();
            using HeadersSyncBatch newBatchToProcess = new();
            newBatchToProcess.StartNumber = headersSpan[0].Number;
            newBatchToProcess.RequestSize = headersSpan.Length;
            newBatchToProcess.Response = headers!;
            if (_logger.IsDebug) _logger.Debug($"Handling header portion {newBatchToProcess.StartNumber} to {newBatchToProcess.EndNumber} with persisted headers.");
            try
            {
                InsertHeaders(newBatchToProcess);
            }
            catch (BlockTreeNotReadyException)
            {
                if (_logger.IsDebug) _logger.Debug($"Deferring persisted batch {newBatchToProcess} while the block tree cannot accept headers.");
                RetainResponse(newBatchToProcess);
                if (newRequestSize == 0) return null;
                batch.RequestSize = newRequestSize;
                return batch;
            }
            MarkDirty();
            HeadersSyncProgressLoggerReport.CurrentQueued = HeadersInQueue;
            HeadersSyncProgressLoggerReport.IncrementSkipped(newBatchToProcess.RequestSize);

            if (newRequestSize == 0) return null;

            batch.RequestSize = newRequestSize;
            return batch;
        }

        protected virtual int InsertHeaders(HeadersSyncBatch batch)
        {
            if (batch.Response is null)
            {
                return 0;
            }

            ReadOnlySpan<BlockHeader?> response = batch.Response.AsSpan();
            if (response.Length > batch.RequestSize)
            {
                if (_logger.IsDebug)
                    _logger.Debug($"Peer sent too long response ({response.Length}) to {batch}");
                if (batch.ResponseSourcePeer is not null)
                {
                    _syncPeerPool.ReportBreachOfProtocol(
                        batch.ResponseSourcePeer,
                        DisconnectReason.HeaderResponseTooLong,
                        $"response too long ({response.Length})");
                }

                RequeueAsNewBatch(batch);
                return 0;
            }

            using ArrayPoolList<BlockHeader> headersToAdd = new(response.Length);
            (Hash256? nextHeaderHash, UInt256? nextHeaderTotalDifficulty) = _expectedNextHeader;

            ulong addedLast = batch.StartNumber == 0 ? 0UL : batch.StartNumber - 1UL;
            ulong addedEarliest = batch.EndNumber + 1UL;
            BlockHeader? storedBoundary = LowestInsertedBlockHeader;
            if (storedBoundary is not null && storedBoundary.Number >= batch.StartNumber)
            {
                ulong boundaryIndex = storedBoundary.Number - batch.StartNumber;
                // The total difficulty of the stored boundary may be unknown, so the parent's may not be derivable from it.
                if (boundaryIndex < (ulong)response.Length && response[(int)boundaryIndex] is { } boundary &&
                    boundary.Number == storedBoundary.Number && boundary.Hash == storedBoundary.Hash &&
                    _blockTree.GetTotalDifficulty(storedBoundary) is var storedBoundaryTotalDifficulty &&
                    CanDetermineParentTotalDifficulty(storedBoundaryTotalDifficulty))
                {
                    addedEarliest = storedBoundary.Number;
                    addedLast = batch.EndNumber;
                    nextHeaderHash = storedBoundary.ParentHash!;
                    nextHeaderTotalDifficulty = DetermineParentTotalDifficulty(storedBoundary, storedBoundaryTotalDifficulty);
                    response = response[..(int)boundaryIndex];
                }
            }
            BlockHeader? lowestInsertedHeader = null;
            UInt256? lowestInsertedTotalDifficulty = null;
            int skippedAtTheEnd = 0;
            for (int i = response.Length - 1; i >= 0; i--)
            {
                BlockHeader? header = response[i];
                if (header is null)
                {
                    skippedAtTheEnd++;
                    continue;
                }

                if (header.Number != batch.StartNumber + (ulong)i)
                {
                    if (batch.ResponseSourcePeer is not null)
                    {
                        _syncPeerPool.ReportBreachOfProtocol(
                            batch.ResponseSourcePeer,
                            DisconnectReason.InconsistentHeaderBatch,
                            "inconsistent headers batch");
                    }

                    break;
                }

                bool isFirst = i == response.Length - 1 - skippedAtTheEnd;
                if (isFirst)
                {
                    if (!ValidateFirstHeader(header, i, out bool isStored)) break;
                    if (isStored)
                    {
                        // The next header is then validated as the first one.
                        skippedAtTheEnd++;
                        continue;
                    }
                }
                else
                {
                    if (header.Hash != response[i + 1]?.ParentHash)
                    {
                        if (batch.ResponseSourcePeer is not null)
                        {
                            if (_logger.IsDebug) _logger.Debug($"{batch} - reporting INVALID inconsistent");
                            _syncPeerPool.ReportBreachOfProtocol(batch.ResponseSourcePeer, DisconnectReason.UnexpectedParentHeader, "headers - response not matching request");
                        }

                        break;
                    }
                }

                headersToAdd.Add(header);

                if (header.Number < addedEarliest) addedEarliest = header.Number;
                if (header.Number > addedLast) addedLast = header.Number;
            }

            using ArrayPoolList<UInt256?> totalDifficulties = new(headersToAdd.Count);
            UInt256? totalDifficulty = nextHeaderTotalDifficulty;
            foreach (BlockHeader blockHeader in headersToAdd.AsSpan())
            {
                totalDifficulties.Add(totalDifficulty);
                totalDifficulty = DetermineParentTotalDifficulty(blockHeader, totalDifficulty);
            }

            // Remember, the above loop is in revers order, so this need to be reversed again.
            headersToAdd.AsSpan().Reverse();
            totalDifficulties.AsSpan().Reverse();
            if (headersToAdd.Count > 0)
            {
                InsertHeaders(headersToAdd, totalDifficulties.AsSpan());
                batch.InsertedHeadersCount += headersToAdd.Count - (headersToAdd[0].IsGenesis ? 1 : 0);
                lowestInsertedHeader = headersToAdd[0];
                lowestInsertedTotalDifficulty = totalDifficulties[0];
            }

            int added;
            int leftFillerSize;
            int rightFillerSize;
            if (addedLast >= addedEarliest)
            {
                added = (int)(addedLast - addedEarliest + 1);
                leftFillerSize = addedEarliest > batch.StartNumber ? (int)(addedEarliest - batch.StartNumber) : 0;
                rightFillerSize = batch.EndNumber > addedLast ? (int)(batch.EndNumber - addedLast) : 0;
            }
            else
            {
                added = 0;
                leftFillerSize = batch.RequestSize;
                rightFillerSize = 0;
            }
            if (added + leftFillerSize + rightFillerSize != batch.RequestSize)
            {
                throw new Exception($"Added {added} + left {leftFillerSize} + right {rightFillerSize} != request size {batch.RequestSize} in {batch}");
            }

            if (lowestInsertedHeader is not null && lowestInsertedHeader.Number < (LowestInsertedBlockHeader?.Number ?? ulong.MaxValue))
            {
                LowestInsertedBlockHeader = lowestInsertedHeader;
                SetExpectedNextHeaderToParent(lowestInsertedHeader, lowestInsertedTotalDifficulty);
            }

            added = Math.Max(0, added);

            if (added < batch.RequestSize)
            {
                if (added <= 0)
                {
                    RequeueAsNewBatch(batch);
                }
                else
                {
                    if (leftFillerSize > 0)
                    {
                        HeadersSyncBatch leftFiller = BuildLeftFiller(batch, leftFillerSize);
                        EnqueueBatch(leftFiller);
                        if (_logger.IsDebug) _logger.Debug($"{batch} -> FILLER {leftFiller}");
                    }

                    if (rightFillerSize > 0)
                    {
                        HeadersSyncBatch rightFiller = BuildRightFiller(batch, rightFillerSize);
                        EnqueueBatch(rightFiller);
                        if (_logger.IsDebug) _logger.Debug($"{batch} -> FILLER {rightFiller}");
                    }
                }
            }

            if (LowestInsertedBlockHeader is not null)
            {
                HeadersSyncProgressLoggerReport.Update(_pivotNumber - LowestInsertedBlockHeader.Number + 1);
            }

            if (_logger.IsDebug) _logger.Debug($"LOWEST_INSERTED {LowestInsertedBlockHeader?.Number} | HANDLED {batch}");

            HeadersSyncProgressLoggerReport.CurrentQueued = HeadersInQueue;
            return added;

            // Well, its the last in the batch, but first processed.
            bool ValidateFirstHeader(BlockHeader header, int headerIndex, out bool isStored)
            {
                isStored = false;
                BlockHeader? lowestInserted = LowestInsertedBlockHeader;
                // response does not carry expected data
                if (header.Number == lowestInserted?.Number && header.Hash != lowestInserted?.Hash)
                {
                    if (batch.ResponseSourcePeer is not null)
                    {
                        if (_logger.IsDebug) _logger.Debug($"{batch} - reporting INVALID hash");
                        _syncPeerPool.ReportBreachOfProtocol(
                            batch.ResponseSourcePeer,
                            DisconnectReason.UnexpectedHeaderHash,
                            "first hash inconsistent with request");
                    }

                    // Nothing from this response is inserted; the range is requested again.
                    return false;
                }

                // response needs to be cached until predecessors arrive
                if (header.Hash != nextHeaderHash)
                {
                    // If the header is at the exact block number, but the hash does not match, then its a different branch.
                    // However, if the header hash does match the parent of the LowestInsertedBlockHeader, then its just
                    // `_nextHeaderHash` not updated as the `BlockTree.Insert` has not returned yet.
                    // We just let it go to the dependency graph.
                    // Expected previous number: default to (_pivotNumber+1) when no header inserted yet.
                    ulong expectedPrevNumber = LowestInsertedBlockHeader?.Number ?? (_pivotNumber + 1);
                    if (header.Number == expectedPrevNumber - 1UL && header.Hash != LowestInsertedBlockHeader?.ParentHash)
                    {
                        if (_logger.IsDebug) _logger.Debug($"{batch} - ended up IGNORED - different branch - number {header.Number} was {header.Hash} while expected {nextHeaderHash}");
                        if (batch.ResponseSourcePeer is not null)
                        {
                            _syncPeerPool.ReportBreachOfProtocol(
                                batch.ResponseSourcePeer,
                                DisconnectReason.HeaderBatchOnDifferentBranch,
                                "headers - different branch");
                        }

                        return false;
                    }

                    // The lowest inserted header itself, as a different hash is rejected above. It is already stored, so count
                    // it and validate the rest of the response from its parent. This must stay after the expected hash check:
                    // a header that is expected next is inserted as usual.
                    if (header.Number == lowestInserted?.Number)
                    {
                        if (_logger.IsDebug) _logger.Debug($"{batch} - ends at the lowest inserted header {header.Number}, already stored");
                        addedEarliest = addedLast = header.Number;
                        isStored = true;
                        return true;
                    }

                    // `_dependencies` is only ever read at `lowest - 1`, so an entry above the lowest inserted header is dead.
                    // Those headers are already inserted, so account for them and let the filler ask for the rest.
                    if (lowestInserted is not null && header.Number > lowestInserted.Number)
                    {
                        if (_logger.IsDebug) _logger.Debug($"{batch} - already inserted above {lowestInserted.Number} - no dependency");
                        addedEarliest = Math.Max(batch.StartNumber, lowestInserted.Number);
                        addedLast = batch.EndNumber;
                        return false;
                    }

                    if (_dependencies.ContainsKey(header.Number))
                    {
                        // Returning false with nothing added re-queues the whole batch already.
                        if (_logger.IsDebug) _logger.Debug($"{batch} - Only one header dependency expected");
                        _syncPeerPool.ReportBreachOfProtocol(
                            batch.ResponseSourcePeer,
                            DisconnectReason.MultipleHeaderDependencies,
                            "headers - only one header dependency expected");

                        return false;
                    }
                    HeadersSyncBatch dependentBatch = BuildDependentBatch(batch, headerIndex);
                    addedEarliest = dependentBatch.StartNumber;
                    addedLast = dependentBatch.EndNumber;
                    _dependencies[header.Number] = dependentBatch;
                    MarkDirty();
                    if (_logger.IsDebug) _logger.Debug($"{batch} -> DEPENDENCY {dependentBatch}");
                    // but we cannot do anything with it yet
                    return false;
                }

                return true;
            }
        }

        private void MarkDirty()
        {
            Volatile.Write(ref _headersEstimate, -1);
            Volatile.Write(ref _memoryEstimate, ulong.MaxValue);
        }

        protected virtual void InsertHeaders(IReadOnlyList<BlockHeader> headersToAdd, ReadOnlySpan<UInt256?> totalDifficulties)
        {
            if (headersToAdd.Count == 0) return;
            if (headersToAdd[0].IsGenesis)
            {
                headersToAdd = headersToAdd.Slice(1);
                totalDifficulties = totalDifficulties[1..];
            }
            // Genesis is already stored, so a batch holding only it must not be deferred while the tree is busy.
            if (headersToAdd.Count == 0) return;

            _blockTree.BulkInsertHeader(headersToAdd, totalDifficulties);
        }

        protected void SetExpectedNextHeaderToParent(BlockHeader header, UInt256? totalDifficulty) => _expectedNextHeader = new NextHeader(header.ParentHash, DetermineParentTotalDifficulty(header, totalDifficulty));

        protected virtual UInt256? DetermineParentTotalDifficulty(BlockHeader header, UInt256? totalDifficulty) => _totalDifficultyStrategy.ParentTotalDifficulty(header, totalDifficulty ?? UInt256.Zero);

        /// <summary>
        /// Whether <see cref="DetermineParentTotalDifficulty"/> can derive the parent's total difficulty from a header whose
        /// own total difficulty is <paramref name="totalDifficulty"/>: the cumulative strategy needs it, so an unknown one cannot provide it.
        /// </summary>
        protected virtual bool CanDetermineParentTotalDifficulty(UInt256? totalDifficulty) => totalDifficulty is not null;

        public void Dispose() => ClearQueues();
    }
}
