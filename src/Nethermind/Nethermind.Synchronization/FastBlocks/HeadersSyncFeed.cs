// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ConcurrentCollections;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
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
    public class HeadersSyncFeed : ActivatedSyncFeed<HeadersSyncBatch?>
    {

        private readonly ILogger _logger;
        private readonly ISyncPeerPool _syncPeerPool;
        protected readonly ISyncReport _syncReport;
        protected readonly IBlockTree _blockTree;
        protected readonly ISyncConfig _syncConfig;
        private readonly IPoSSwitcher _poSSwitcher;
        private readonly ITotalDifficultyStrategy _totalDifficultyStrategy;
        private readonly IChainLevelInfoRepository _chainLevelInfoRepository;
        private readonly IHeaderStore _headerStore;
        private FastBlocksAllocationStrategy _approximateAllocationStrategy = new(TransferSpeedType.Headers, 0, false);

        private readonly Lock _handlerLock = new();

        private readonly ulong _fastHeadersMemoryBudget;
        protected ulong _lowestRequestedHeaderNumber;
        protected ulong _pivotNumber;

        protected record NextHeader(Hash256 Hash256, UInt256? TotalDifficulty);
        protected NextHeader _expectedNextHeader;

        /// <summary>
        /// Requests awaiting to be sent - these are results of partial or invalid responses being queued again
        /// </summary>
        protected readonly ConcurrentQueue<HeadersSyncBatch> _pending = new();
        private readonly ConcurrentQueue<HeadersSyncBatch> _retainedPending = new();

        /// <summary>
        /// Requests sent to peers for which responses have not been received yet
        /// </summary>
        protected readonly ConcurrentHashSet<HeadersSyncBatch> _sent = [];

        /// <summary>
        /// Responses received from peers but waiting in a queue for some other requests to be handled first
        /// </summary>
        private readonly NonBlocking.ConcurrentDictionary<ulong, HeadersSyncBatch> _dependencies = new();
        // Stop gap method to reduce allocations from non-struct enumerator
        // https://github.com/dotnet/runtime/pull/38296

        /// <summary>
        /// Its a lock to block every processing if needed in order to reset the whole state.
        /// </summary>
        private readonly ReaderWriterLockSlim _resetLock = new();

        private ulong _memoryEstimate;
        private long _headersEstimate;
        private int _retainedResponseCount;

        protected virtual BlockHeader? LowestInsertedBlockHeader
        {
            get => _blockTree.LowestInsertedHeader;
            set => _blockTree.LowestInsertedHeader = value;
        }

        protected virtual ProgressLogger HeadersSyncProgressLoggerReport => _syncReport.FastBlocksHeaders;

        protected virtual ulong HeadersDestinationNumber => 0;
        protected virtual bool AllHeadersDownloaded => (LowestInsertedBlockHeader?.Number ?? ulong.MaxValue) <= 1UL;

        protected virtual ulong TotalBlocks => _blockTree.SyncPivot.BlockNumber;

        public override bool IsFinished => AllHeadersDownloaded;
        public override string FeedName => nameof(HeadersSyncFeed);
        private bool AnyHeaderDownloaded => LowestInsertedBlockHeader is not null;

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
            if (Volatile.Read(ref _retainedResponseCount) != 0)
                foreach (HeadersSyncBatch batch in _retainedPending) count += batch.Response?.Count ?? 0;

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
                amount += (ulong)enumerator.Current.Value?.ResponseSizeEstimate;
            }
            if (Volatile.Read(ref _retainedResponseCount) != 0)
                foreach (HeadersSyncBatch batch in _retainedPending) amount += (ulong)batch.ResponseSizeEstimate;

            return amount;
        }

        public HeadersSyncFeed(
            IBlockTree? blockTree,
            ISyncPeerPool? syncPeerPool,
            ISyncConfig? syncConfig,
            ISyncReport? syncReport,
            IPoSSwitcher? poSSwitcher,
            ILogManager? logManager,
            IChainLevelInfoRepository? chainLevelInfoRepository,
            IHeaderStore? headerStore,
            ITotalDifficultyStrategy? totalDifficultyStrategy = null,
            bool alwaysStartHeaderSync = false)
        {
            _syncPeerPool = syncPeerPool ?? throw new ArgumentNullException(nameof(syncPeerPool));
            _syncReport = syncReport ?? throw new ArgumentNullException(nameof(syncReport));
            _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            _syncConfig = syncConfig ?? throw new ArgumentNullException(nameof(syncConfig));
            _logger = logManager?.GetClassLogger<HeadersSyncFeed>() ?? throw new ArgumentNullException(nameof(logManager));
            _poSSwitcher = poSSwitcher ?? throw new ArgumentNullException(nameof(poSSwitcher));
            _chainLevelInfoRepository = chainLevelInfoRepository ?? throw new ArgumentNullException(nameof(chainLevelInfoRepository));
            _headerStore = headerStore ?? throw new ArgumentNullException(nameof(headerStore));
            _totalDifficultyStrategy = totalDifficultyStrategy ?? new CumulativeTotalDifficultyStrategy();
            _fastHeadersMemoryBudget = syncConfig.FastHeadersMemoryBudget;

            if (!_syncConfig.FastSync && !alwaysStartHeaderSync)
            {
                throw new InvalidOperationException("Entered fast headers mode without fast sync enabled in configuration.");
            }
        }

        public override void InitializeFeed()
        {
            _resetLock.EnterWriteLock();
            try
            {
                PostFinishCleanUp();
                ResetPivot();
            }
            finally
            {
                _resetLock.ExitWriteLock();
            }

            base.InitializeFeed();
            // null lowest header means nothing inserted yet — without this guard the bar would briefly read 100%.
            ulong currentValue = LowestInsertedBlockHeader is null ? 0UL : (_pivotNumber - LowestInsertedBlockHeader.Number + 1);
            HeadersSyncProgressLoggerReport.Reset(currentValue, TotalBlocks);
        }

        protected virtual void ResetPivot()
        {
            (ulong pivotNumberUlong, Hash256 nextHeaderHash) = _blockTree.SyncPivot;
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

        private UInt256 TryGetPivotTotalDifficulty(Hash256 headerHash)
        {
            if (_pivotNumber == _syncConfig.PivotNumber)
                return _syncConfig.PivotTotalDifficultyParsed; // Pivot is the same as in config

            BlockHeader? pivotHeader = _blockTree.FindHeader(headerHash, BlockTreeLookupOptions.RequireCanonical | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
            if (pivotHeader is not null && _blockTree.GetTotalDifficulty(pivotHeader) is { } pivotTotalDifficulty) return pivotTotalDifficulty;

            // Probably PoS
            if (_poSSwitcher.FinalTotalDifficulty is not null) return _poSSwitcher.FinalTotalDifficulty.Value;

            throw new InvalidOperationException(
                $"Unable to determine final total difficulty of pivot ({_pivotNumber}, {headerHash})");
        }

        protected override SyncMode ActivationSyncModes { get; }
            = SyncMode.FastHeaders & ~SyncMode.FastBlocks;

        public override bool IsMultiFeed => true;
        public override AllocationContexts Contexts => AllocationContexts.Headers;

        private bool ShouldBuildANewBatch()
        {
            // `<=` because `HeadersDestinationNumber` (beacon: `PivotDestinationNumber`) can advance
            // above `_lowestRequestedHeaderNumber` mid-sync; `==` would let `BuildNewBatch` produce a negative `RequestSize`.
            bool destinationHeaderRequested = _lowestRequestedHeaderNumber <= HeadersDestinationNumber;

            bool isImmediateSync = !_syncConfig.DownloadHeadersInFastSync;

            bool noBatchesLeft = AllHeadersDownloaded
                                 || destinationHeaderRequested
                                 || MemoryInQueue >= _fastHeadersMemoryBudget
                                 || isImmediateSync && AnyHeaderDownloaded;

            if (noBatchesLeft)
            {
                if ((AllHeadersDownloaded || (isImmediateSync && AnyHeaderDownloaded)) && CurrentState != SyncFeedState.Finished)
                {
                    FinishAndCleanUp();
                }

                return false;
            }

            return true;
        }

        protected virtual void FinishAndCleanUp()
        {
            Finish();
            PostFinishCleanUp();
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

        protected virtual void PostFinishCleanUp()
        {
            HeadersSyncProgressLoggerReport.Update(TotalBlocks);
            HeadersSyncProgressLoggerReport.CurrentQueued = 0;
            HeadersSyncProgressLoggerReport.MarkEnd();
            ClearDependencies(); // there may be some dependencies from wrong branches
            ClearPending();
            _sent.DisposeItems();
            _sent.Clear(); // we my still be waiting for some bad branches
        }

        private bool CanHandleDependentBatch()
        {
            ulong? lowest = LowestInsertedBlockHeader?.Number;
            return lowest.HasValue && lowest.Value > 0 && _dependencies.ContainsKey(lowest.Value - 1);
        }

        private void HandleDependentBatches(CancellationToken cancellationToken)
        {
            ulong? lowest = LowestInsertedBlockHeader?.Number;
            long processedBatchCount = 0;
            long maxBatchToProcess = (MemoryInQueue < _fastHeadersMemoryBudget / 2) ? 2 : 4; // Try to keep queue large
            while (lowest.HasValue && lowest.Value > 0 && processedBatchCount < maxBatchToProcess && _dependencies.TryRemove(lowest.Value - 1, out HeadersSyncBatch dependentBatch))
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

                    lowest = LowestInsertedBlockHeader?.Number;
                    cancellationToken.ThrowIfCancellationRequested();

                    processedBatchCount++;
                }
            }
        }

        private bool HasDependencyToProcess
        {
            get
            {
                ulong? lowest = LowestInsertedBlockHeader?.Number;
                return lowest is not null && lowest.Value > 0 && _dependencies.ContainsKey(lowest.Value - 1);
            }
        }

        public override async Task<HeadersSyncBatch?> PrepareRequest(CancellationToken cancellationToken = default)
        {
            HeadersSyncBatch? batch = PrepareRequest(null, cancellationToken, out bool needsRequestSize);
            if (!needsRequestSize) return batch;

            int requestSize = await _syncPeerPool.EstimateRequestLimit(RequestType.Headers, _approximateAllocationStrategy,
                AllocationContexts.Headers, cancellationToken) ?? GethSyncLimits.MaxHeaderFetch;
            return PrepareRequest(requestSize, cancellationToken, out _);
        }

        protected virtual HeadersSyncBatch? PrepareRequest(int? requestSize, CancellationToken cancellationToken, out bool needsRequestSize)
        {
            needsRequestSize = false;
            _resetLock.EnterReadLock();
            try
            {
                if (!_blockTree.CanAcceptNewBlocks) return null;
                if (requestSize is null)
                {
                    do
                    {
                        ulong? lowestBefore = LowestInsertedBlockHeader?.Number;
                        HandleDependentBatches(cancellationToken);
                        // A stalled dependency must not keep the reset read lock busy.
                        if (LowestInsertedBlockHeader?.Number == lowestBefore) break;
                    } while (PendingIsEmpty && !ShouldBuildANewBatch() && HasDependencyToProcess);
                }

                HeadersSyncBatch? batch;
                bool retryPending;
                int retainedBatchesProcessed = 0;
                int maxRetainedBatchesToProcess = MemoryInQueue < _fastHeadersMemoryBudget / 2 ? 2 : 4;
                while (TryDequeuePending(out batch, out retryPending))
                {
                    if (_logger.IsTrace) _logger.Trace($"Dequeue batch {batch}");
                    if (batch.Response is null)
                    {
                        break;
                    }
                    if (cancellationToken.IsCancellationRequested)
                    {
                        EnqueuePending(batch);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    using (batch)
                    {
                        batch.MarkHandlingStart();
                        try
                        {
                            lock (_handlerLock) InsertHeaders(batch);
                        }
                        catch (BlockTreeNotReadyException)
                        {
                            RetainResponse(batch);
                            return null;
                        }
                        catch (OperationCanceledException)
                        {
                            RequeueAsNewBatch(batch);
                            throw;
                        }
                        catch (Exception e)
                        {
                            RequeueAsNewBatch(batch);
                            if (_logger.IsError) _logger.Error($"Failed to insert retained batch {batch}", e);
                            return null;
                        }
                        finally
                        {
                            batch.MarkHandlingEnd();
                        }
                    }
                    if (++retainedBatchesProcessed >= maxRetainedBatchesToProcess)
                        return null;
                }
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
                    if (!_blockTree.CanAcceptNewBlocks || batch.Response is not null)
                    {
                        EnqueuePending(batch);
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

                    LogStateOnPrepare();
                }

                return batch;
            }
            finally
            {
                _resetLock.ExitReadLock();
            }
        }

        private HeadersSyncBatch? ProcessPersistedHeadersOrBuildNewBatch(int requestSize, CancellationToken cancellationToken, out bool retryPending)
        {
            retryPending = false;
            HeadersSyncBatch? batch = null;
            do
            {
                batch = BuildNewBatch(requestSize);
                batch = ProcessPersistedPortion(batch);

                if (batch is null)
                {
                    // Return new pending batch first
                    if (TryDequeuePending(out batch, out retryPending)) return batch;

                    // If it can process new batch, do it otherwise, this loop will keep filling up the memory
                    // and a lot of the CPU cycle is spent on calculating memory.
                    if (CanHandleDependentBatch()) HandleDependentBatches(cancellationToken);
                }

            } while (batch is null && ShouldBuildANewBatch() && !cancellationToken.IsCancellationRequested);
            return batch;
        }

        private HeadersSyncBatch? BuildNewBatch(int requestSize)
        {
            HeadersSyncBatch batch = new();
            ulong requestSizeU = (ulong)requestSize;
            batch.StartNumber = Math.Max(HeadersDestinationNumber, _lowestRequestedHeaderNumber.SaturatingSub(requestSizeU));
            batch.RequestSize = (int)Math.Min(_lowestRequestedHeaderNumber - HeadersDestinationNumber, requestSizeU);
            _lowestRequestedHeaderNumber = batch.StartNumber;
            return batch;
        }

        private void LogStateOnPrepare()
        {
            if (_logger.IsDebug) _logger.Debug($"FastHeader LogStateOnPrepare: LOWEST_INSERTED {LowestInsertedBlockHeader?.Number}, LOWEST_REQUESTED {_lowestRequestedHeaderNumber}, DEPENDENCIES {_dependencies.Count}, SENT: {_sent.Count}, PENDING: {PendingCount}");
            if (_logger.IsTrace)
            {
                lock (_handlerLock)
                {
                    Dictionary<ulong, string> all = [];
                    StringBuilder builder = new();
                    builder.AppendLine($"SENT {_sent.Count} PENDING {PendingCount} DEPENDENCIES {_dependencies.Count}");
                    foreach (KeyValuePair<ulong, HeadersSyncBatch> headerDependency in _dependencies)
                    {
                        all.TryAdd(headerDependency.Value.EndNumber, $"  DEPENDENCY {headerDependency.Value}");
                    }

                    foreach (HeadersSyncBatch pendingBatch in _pending)
                    {
                        all.TryAdd(pendingBatch.EndNumber, $"  PENDING    {pendingBatch}");
                    }

                    foreach (HeadersSyncBatch pendingBatch in _retainedPending)
                    {
                        all.TryAdd(pendingBatch.EndNumber, $"  PENDING    {pendingBatch}");
                    }

                    foreach (HeadersSyncBatch sentBatch in _sent)
                    {
                        all.TryAdd(sentBatch.EndNumber, $"  SENT       {sentBatch}");
                    }

                    foreach (KeyValuePair<ulong, string> keyValuePair in all
                        .OrderByDescending(static kvp => kvp.Key))
                    {
                        builder.AppendLine(keyValuePair.Value);
                    }

                    _logger.Trace($"{builder}");
                }
            }
        }

        public override SyncResponseHandlingResult HandleResponse(HeadersSyncBatch? batch, PeerInfo peer = null)
        {
            if (batch is null)
            {
                if (_logger.IsDebug) _logger.Debug("Received a NULL batch as a response");
                return SyncResponseHandlingResult.InternalError;
            }

            _resetLock.EnterReadLock();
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
                        return batch.ResponseSourcePeer is null ? SyncResponseHandlingResult.NotAssigned : SyncResponseHandlingResult.NoProgress;
                    }

                    if (batch.RequestSize == 0)
                    {
                        return SyncResponseHandlingResult.OK; // 1
                    }

                    lock (_handlerLock)
                    {
                        batch.MarkHandlingStart();
                        int added = InsertHeaders(batch);
                        return added == 0 ? SyncResponseHandlingResult.NoProgress : SyncResponseHandlingResult.OK;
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
                _resetLock.ExitReadLock();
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

        private void RetainResponse(HeadersSyncBatch batch)
        {
            HeadersSyncBatch retained = new()
            {
                StartNumber = batch.StartNumber,
                RequestSize = batch.RequestSize,
                Response = batch.Response
            };
            batch.Response = null;
            EnqueuePending(retained);
        }

        private void EnqueuePending(HeadersSyncBatch batch)
        {
            lock (_handlerLock)
            {
                if (CurrentState == SyncFeedState.Finished)
                {
                    batch.Dispose();
                    return;
                }

                bool hasResponse = batch.Response is not null;
                // Publish the count before the response so queue accounting cannot skip a retained buffer.
                if (hasResponse) Interlocked.Increment(ref _retainedResponseCount);
                (hasResponse ? _retainedPending : _pending).Enqueue(batch);
                if (hasResponse) MarkDirty();
            }
        }

        /// <param name="retryPending">Whether the dequeued batch is a queued range awaiting re-download, so dispatching it counts as a retry.</param>
        private bool TryDequeuePending([NotNullWhen(true)] out HeadersSyncBatch? batch, out bool retryPending)
        {
            retryPending = false;
            if (_retainedPending.TryDequeue(out batch))
            {
                Interlocked.Decrement(ref _retainedResponseCount);
                MarkDirty();
                return true;
            }
            if (!_pending.TryDequeue(out batch)) return false;
            retryPending = true;
            return true;
        }

        private void ClearPending()
        {
            lock (_handlerLock)
            {
                while (TryDequeuePending(out HeadersSyncBatch? batch, out _)) batch.Dispose();
            }
        }

        private bool PendingIsEmpty => _pending.IsEmpty && _retainedPending.IsEmpty;

        private int PendingCount => _pending.Count + _retainedPending.Count;

        private void EnqueueBatch(HeadersSyncBatch batch, bool skipPersisted = false)
        {
            HeadersSyncBatch? left = skipPersisted ? batch : ProcessPersistedPortion(batch);
            if (left is not null)
            {
                EnqueuePending(left);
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
            newBatchToProcess.Response = headers;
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
            (Hash256 nextHeaderHash, UInt256? nextHeaderTotalDifficulty) = _expectedNextHeader;

            ulong addedLast = batch.StartNumber == 0 ? 0UL : batch.StartNumber - 1UL;
            ulong addedEarliest = batch.EndNumber + 1UL;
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

            if (added == 0)
            {
                if (batch.ResponseSourcePeer is not null)
                {
                    if (_logger.IsDebug) _logger.Debug($"{batch} - reporting no progress");
                    _syncPeerPool.ReportNoSyncProgress(batch.ResponseSourcePeer, AllocationContexts.Headers);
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
                BlockHeader lowestInserted = LowestInsertedBlockHeader;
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
                    // `_dependencies` is only ever read at `lowest - 1`, so an entry at or above the lowest inserted header is dead.
                    // Those headers are already inserted, so account for them and let the filler ask for the rest.
                    if (lowestInserted is not null && header.Number > lowestInserted.Number)
                    {
                        if (_logger.IsDebug) _logger.Debug($"{batch} - already inserted above {lowestInserted.Number} - no dependency");
                        addedEarliest = Math.Max(batch.StartNumber, lowestInserted.Number);
                        addedLast = batch.EndNumber;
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

        private bool _disposed = false;

        public override void Dispose()
        {
            if (!_disposed)
            {
                // Finish re-enters here through ActivatedSyncFeed's state-changed handler, so claim
                // disposal first; otherwise the batches below would be disposed twice.
                _disposed = true;
                Finish();
                _sent.DisposeItems();
                ClearPending();
                foreach (KeyValuePair<ulong, HeadersSyncBatch> kvp in _dependencies)
                {
                    kvp.Value.Dispose();
                }
                base.Dispose();
            }
        }
    }
}
