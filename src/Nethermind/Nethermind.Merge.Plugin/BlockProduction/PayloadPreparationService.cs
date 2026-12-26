// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.ServiceStopper;
using Nethermind.Core.Threading;
using Nethermind.Core.Timers;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.TxPool;

namespace Nethermind.Merge.Plugin.BlockProduction;

/// <summary>
/// A cache of pending payloads. A payload is created whenever a consensus client requests a payload creation in <see cref="ForkchoiceUpdatedHandler"/>.
/// <seealso cref="https://github.com/ethereum/execution-apis/blob/main/src/engine/specification.md#engine_forkchoiceupdatedv1"/>
/// Each payload is assigned a payloadId which can be used by the consensus client to retrieve payload later by calling a <see cref="GetPayloadV1Handler"/>.
/// <seealso cref="https://github.com/ethereum/execution-apis/blob/main/src/engine/specification.md#engine_getpayloadv1"/>
/// </summary>
public class PayloadPreparationService : IPayloadPreparationService, IStoppableService, IDisposable
{
    private CancellationTokenSource? _shutdown = new();
    private readonly IBlockProducer _blockProducer;
    private readonly ITxPool _txPool;
    private readonly IBlockImprovementContextFactory _blockImprovementContextFactory;
    private readonly ILogger _logger;
    private readonly Core.Timers.ITimer _timer;

    // by default we will cleanup the old payload once per six slot. There is no need to fire it more often
    public const int SlotsPerOldPayloadCleanup = 6;

    /// <summary>
    /// Delay between block improvements
    /// </summary>
    private readonly TimeSpan? _improvementDelay;

    private readonly TimeSpan _cleanupOldPayloadDelay;
    private readonly TimeSpan _timePerSlot;

    // first ExecutionPayloadV1 is empty (without txs), second one is the ideal one
    protected readonly ConcurrentDictionary<string, IBlockImprovementContext> _payloadStorage = new();
    private readonly ConcurrentDictionary<string, EmptyBlockPreparation> _emptyBlockPreparations = new();
    // Work that can still read the state after its cancellation was requested.
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private Hash256? _txPoolHead;
    private volatile RetrievedTransactions? _lastRetrieved;
    private int _preparingAccessList;

    internal PayloadTransactions? GetCommittedTransactions(Hash256 hash) =>
        _lastRetrieved is { } retrieved && retrieved.Hash == hash && retrieved.Transactions.TryGetTarget(out PayloadTransactions? transactions)
            ? transactions : null;

    private sealed record RetrievedTransactions(ValueHash256 Hash, WeakReference<PayloadTransactions> Transactions);

    private void PrepareAccessList(PayloadBlockAccessList list)
    {
        const int MinBackgroundDecodeBytes = 64 * 1024;
        if (Environment.ProcessorCount == 1 || list.Encoded.Length < MinBackgroundDecodeBytes ||
            Interlocked.CompareExchange(ref _preparingAccessList, 1, 0) != 0) return;

        // Claimed only once the job can run, so a list skipped while another decodes is tried again on a later request.
        if (!list.TryClaimPreparation())
        {
            Volatile.Write(ref _preparingAccessList, 0);
            return;
        }

        // Only the served candidate can come back through newPayload. Never delay either request for a hint.
        ThreadPool.UnsafeQueueUserWorkItem(static state =>
        {
            (PayloadPreparationService service, PayloadBlockAccessList list) = state;
            try
            {
                list.Publish(BlockAccessListDecoder.DecodeCommitted(list.Encoded, new Hash256(list.Hash)));
            }
            catch (Exception ex)
            {
                service._logger.DebugError("Failed to prepare the served block access list", ex);
            }
            finally
            {
                Volatile.Write(ref service._preparingAccessList, 0);
            }
        }, (this, list), preferLocal: false);
    }

    public PayloadPreparationService(
        IBlockProducer blockProducer,
        ITxPool txPool,
        IBlockImprovementContextFactory blockImprovementContextFactory,
        ITimerFactory timerFactory,
        ILogManager logManager,
        IBlocksConfig blockConfig) : this(
        blockProducer,
        txPool,
        blockImprovementContextFactory,
        timerFactory,
        logManager,
        TimeSpan.FromSeconds(blockConfig.SecondsPerSlot))
    {
    }

    public PayloadPreparationService(
        IBlockProducer blockProducer,
        ITxPool txPool,
        IBlockImprovementContextFactory blockImprovementContextFactory,
        ITimerFactory timerFactory,
        ILogManager logManager,
        TimeSpan timePerSlot,
        int slotsPerOldPayloadCleanup = SlotsPerOldPayloadCleanup,
        TimeSpan? improvementDelay = null)
    {
        _blockProducer = blockProducer;
        _txPool = txPool;
        _blockImprovementContextFactory = blockImprovementContextFactory;
        _timePerSlot = timePerSlot;
        TimeSpan timeout = timePerSlot;
        _cleanupOldPayloadDelay = 3 * timePerSlot; // 3 * slots time
        _improvementDelay = improvementDelay;
        _timer = timerFactory.CreateTimer(slotsPerOldPayloadCleanup * timeout);
        _timer.Elapsed += CleanupOldPayloads;
        _timer.Start();
        _txPool.TxPoolHeadChanged += OnTxPoolHeadChanged;

        _logger = logManager.GetClassLogger<PayloadPreparationService>();
    }

    public string StartPreparingPayload(BlockHeader parentHeader, PayloadAttributes payloadAttributes)
    {
        string payloadId = payloadAttributes.GetPayloadId(parentHeader);
        EmptyBlockPreparation preparation = new(new SharedCancellationTokenSource(CreateShutdownLinkedSource()));
        if (_emptyBlockPreparations.TryAdd(payloadId, preparation))
        {
            // A preparation that finished before the add published its payload first.
            if (!_payloadStorage.ContainsKey(payloadId))
            {
                if (_logger.IsInfo) _logger.Info($" Production Request  {parentHeader.Number + 1} PayloadId: {payloadId}");
                // The empty block executes the inclusion list (EIP-7805) and waits for the producer, so the payload id must not wait for it.
                Track(preparation.Prepared.Task);
                _ = Task.Run(() => PrepareEmptyBlockAndImprove(payloadId, parentHeader, payloadAttributes, preparation));
                return payloadId;
            }

            preparation.Prepared.SetResult();
            _emptyBlockPreparations.TryRemove(new KeyValuePair<string, EmptyBlockPreparation>(payloadId, preparation));
        }

        preparation.Cts.CancelAndDispose();

        if (_logger.IsInfo)
        {
            // Shouldn't really happen so move string construction code out of hot method
            LogMultiStartRequest(payloadId, parentHeader.Number + 1);
        }

        return payloadId;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void LogMultiStartRequest(string payloadId, ulong number) => _logger.Info($"Payload for block {number} with same parameters has already started. PayloadId: {payloadId}");
    }

    private CancellationTokenSource CreateShutdownLinkedSource()
    {
        CancellationTokenSource? shutdown = Volatile.Read(ref _shutdown);
        if (shutdown is not null)
        {
            try
            {
                return CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            }
            catch (ObjectDisposedException)
            {
                // Dispose ran after the read, so the build starts cancelled like any build after shutdown.
                if (_logger.IsTrace) _logger.Trace("Shutdown source disposed while linking a payload build; starting it cancelled");
            }
        }

        return CancellationTokenSource.CreateLinkedTokenSource(CancellationTokenExtensions.AlreadyCancelledToken);
    }

    private async Task PrepareEmptyBlockAndImprove(string payloadId, BlockHeader parentHeader, PayloadAttributes payloadAttributes, EmptyBlockPreparation preparation)
    {
        try
        {
            long startTimestamp = Stopwatch.GetTimestamp();
            Block? emptyBlock = null;
            try
            {
                emptyBlock = await ProduceEmptyBlock(payloadId, parentHeader, payloadAttributes, preparation.Cts.Token);
            }
            catch (OperationCanceledException) when (preparation.Cts.Token.IsCancellationRequested)
            {
                if (_logger.IsDebug) _logger.Debug($"Empty block for payload {payloadId} cancelled");
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Empty block for payload {payloadId} failed", e);
            }

            if (_logger.IsInfo && emptyBlock is not null) _logger.Info($" Produced (Empty)    {emptyBlock.ToString(emptyBlock.Difficulty != 0 ? Block.Format.HashNumberDiffAndTx : Block.Format.HashNumberMGasAndTx)} | {Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,8:N2} ms");
            ImproveBlock(payloadId, parentHeader, payloadAttributes, emptyBlock, DateTimeOffset.UtcNow, default, preparation.Cts);
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Block improvement for payload {payloadId} failed", e);
        }
        finally
        {
            // Removed after publishing, so getPayload finds either the preparation or the payload.
            _emptyBlockPreparations.TryRemove(new KeyValuePair<string, EmptyBlockPreparation>(payloadId, preparation));
            preparation.Prepared.SetResult();
        }
    }

    protected virtual async Task<Block?> ProduceEmptyBlock(string payloadId, BlockHeader parentHeader, PayloadAttributes payloadAttributes, CancellationToken token)
    {
        bool isTrace = _logger.IsTrace;
        if (isTrace) TraceBefore(payloadId, parentHeader);

        Block? emptyBlock = await _blockProducer.BuildBlock(parentHeader, payloadAttributes: payloadAttributes, flags: IBlockProducer.Flags.PrepareEmptyBlock, cancellationToken: token);

        if (isTrace) TraceAfter(payloadId, emptyBlock);
        return emptyBlock;

        // Rarely in Trace so move string construction code out of hot method
        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceBefore(string payloadId, BlockHeader parentHeader)
            => _logger.Trace($"Preparing empty block from payload {payloadId} with parent {parentHeader}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceAfter(string payloadId, Block? emptyBlock)
            => _logger.Trace($"Prepared empty block from payload {payloadId} block: {emptyBlock}");
    }

    /// <remarks>
    /// Publishes with an explicit compare-and-swap rather than <c>AddOrUpdate</c>: creating a context starts
    /// a build and allocates cancellation sources, and <c>AddOrUpdate</c> may run its factories repeatedly
    /// under contention, leaving all but the last created context referenced by nobody. The candidate here is
    /// created at most once and re-offered until it is either published or disposed.
    /// </remarks>
    protected virtual void ImproveBlock(string payloadId, BlockHeader parentHeader, PayloadAttributes payloadAttributes, Block? currentBestBlock, DateTimeOffset startDateTime, UInt256 currentBlockFees, SharedCancellationTokenSource cts)
    {
        IBlockImprovementContext? candidate = null;
        try
        {
            while (true)
            {
                if (cts.IsCancellationRequested)
                {
                    // If cancelled, keep whatever is stored: a build started here belongs to a round nobody
                    // will collect from, and publishing it re-adds an id that shutdown or cleanup has removed.
                    if (_logger.IsTrace) _logger.Trace($"Block for payload {payloadId} with parent {parentHeader.ToString(BlockHeader.Format.FullHashAndNumber)} won't be improved, improvement has been cancelled");
                    return;
                }

                if (_payloadStorage.TryGetValue(payloadId, out IBlockImprovementContext? currentContext))
                {
                    if (!currentContext.ImprovementTask.IsCompleted)
                    {
                        // If there is payload improvement and its not yet finished leave it be
                        if (_logger.IsTrace) _logger.Trace($"Block for payload {payloadId} with parent {parentHeader.ToString(BlockHeader.Format.FullHashAndNumber)} won't be improved, previous improvement hasn't finished");
                        return;
                    }

                    candidate ??= CreateBlockImprovementContext(payloadId, parentHeader, payloadAttributes, currentBestBlock, startDateTime, currentBlockFees, cts);
                    currentContext.Dispose();
                    // The entry moved on under us: re-read and offer the same candidate again.
                    if (!_payloadStorage.TryUpdate(payloadId, candidate, currentContext)) continue;
                }
                else
                {
                    candidate ??= CreateBlockImprovementContext(payloadId, parentHeader, payloadAttributes, currentBestBlock, startDateTime, currentBlockFees, cts);
                    if (!_payloadStorage.TryAdd(payloadId, candidate)) continue;
                }

                IBlockImprovementContext published = candidate;
                candidate = null;

                // Only the context this call published may be cancelled here: an entry kept by another
                // round belongs to that round, whose `cts` is still live.
                if (cts.IsCancellationRequested)
                {
                    published.DisposeAndCancelOngoingImprovements();
                    // Dispose clears _shutdown before it empties the storage, so a publish it missed is removed here.
                    if (Volatile.Read(ref _shutdown) is null) _payloadStorage.TryRemove(new KeyValuePair<string, IBlockImprovementContext>(payloadId, published));
                }

                return;
            }
        }
        finally
        {
            // A candidate created but never published is referenced by nobody. Plain `Dispose`, as
            // cancelling would stop the round shared with whichever context is stored.
            candidate?.Dispose();
        }
    }

    private IBlockImprovementContext CreateBlockImprovementContext(string payloadId, BlockHeader parentHeader, PayloadAttributes payloadAttributes, Block? currentBestBlock, DateTimeOffset startDateTime, UInt256 currentBlockFees, SharedCancellationTokenSource cts)
    {
        if (_logger.IsTrace) _logger.Trace($"Start improving block from payload {payloadId} with parent {parentHeader.ToString(BlockHeader.Format.FullHashAndNumber)}");

        long startTimestamp = Stopwatch.GetTimestamp();
        CancellationToken token = cts.Token;
        PoolChanges changes = new(this, parentHeader.Hash);
        IBlockImprovementContext blockImprovementContext;
        try
        {
            blockImprovementContext = _blockImprovementContextFactory.StartBlockImprovementContext(currentBestBlock, parentHeader, payloadAttributes, startDateTime, currentBlockFees, cts);
        }
        catch
        {
            changes.Dispose();
            throw;
        }
        blockImprovementContext.ImprovementTask.ContinueWith(
            b =>
            {
                if (!token.IsCancellationRequested)
                {
                    LogProductionResult(b, currentBestBlock, blockImprovementContext.Best.BlockFees, Stopwatch.GetElapsedTime(startTimestamp));
                }
            },
            TaskContinuationOptions.RunContinuationsAsynchronously);

        Track(blockImprovementContext.ImprovementTask);
        Track(ScheduleNextBuild());
        return blockImprovementContext;

        async Task ScheduleNextBuild()
        {
            try
            {
                DateTimeOffset deadline = startDateTime + _timePerSlot * 1.3;
                TimeSpan remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) return;
                await ((Task)blockImprovementContext.ImprovementTask).WaitAsync(remaining, token)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
                if (token.IsCancellationRequested || !blockImprovementContext.ImprovementTask.IsCompleted) return;
                TimeSpan buildTime = Stopwatch.GetElapsedTime(startTimestamp);
                TimeSpan dynamicDelay = CalculateImprovementDelay(startDateTime, buildTime);
                if (dynamicDelay == Timeout.InfiniteTimeSpan) return;

                BlockProductionSnapshot best = blockImprovementContext.Best;
                changes.SetWatermark((blockImprovementContext as BlockImprovementContext)?.ArrivalWatermark);
                if (!changes.ParentReady.Task.IsCompleted)
                    await changes.ParentReady.Task.WaitAsync(dynamicDelay, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (token.IsCancellationRequested) return;

                remaining = deadline - buildTime - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero) return;
                try
                {
                    await changes.Changed.Task.WaitAsync(remaining, token);
                }
                catch (TimeoutException)
                {
                    if (_logger.IsTrace) _logger.Trace($"No further improvement fits in the slot for payload {payloadId}");
                    return;
                }
                ImproveBlock(payloadId, parentHeader, payloadAttributes, best.CurrentBestBlock ?? currentBestBlock, startDateTime, best.BlockFees, cts);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (_logger.IsTrace) _logger.Trace($"Stopped waiting for transactions for payload {payloadId}");
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Block improvement for payload {payloadId} failed", e);
            }
            finally
            {
                changes.Dispose();
            }
        }
    }

    private TimeSpan CalculateImprovementDelay(DateTimeOffset startDateTime, TimeSpan lastBuildTime)
    {
        // We want to keep building better blocks throughout this slot so that when
        // the consensus client requests the block, we have the best version ready.
        // However, building blocks repeatedly is expensive. We also expect more
        // transactions towards the end of the slot, when it's more likely we will
        // actually need to deliver the block. So we slow down improvements early in
        // the slot (to save resources) and gradually increase the improvement
        // frequency toward the end of the slot.
        //
        // This is both to capture more transactions, and where the probability of
        // being asked for a block is highest; so where the improvements will
        // likely have highest impact.

        TimeSpan dynamicDelay;
        if (!_improvementDelay.HasValue)
        {
            // Calculate how much time is left in the slot:
            TimeSpan timeUsedInSlot = DateTimeOffset.UtcNow - startDateTime;
            TimeSpan timeRemainingInSlot = _timePerSlot - timeUsedInSlot;

            // Ensure we always have at least a tiny delay to avoid spinning too fast.
            TimeSpan minDelay = TimeSpan.FromMilliseconds(1);
            if (timeRemainingInSlot < minDelay)
            {
                timeRemainingInSlot = minDelay;
            }

            // progress = 0  => at the very start of the slot
            // progress = 1  => at the very end of the slot
            double progress = timeUsedInSlot.TotalSeconds / _timePerSlot.TotalSeconds;

            // Clamp progress to [0, 1] just in case:
            progress = Math.Clamp(progress, 0.0, 1.0);

            // We use a cubic curve (progress^3) so that improvement builds
            // start off quite spaced out (less frequent at the start) and
            // rapidly become more frequent as we near the end of the slot.
            progress *= progress * progress;

            // We'll interpolate between two fractional rates:
            // - fractionStart (1/6): a slower build rate at the start
            // - fractionEnd   (1/960): a faster build rate near the end
            const double fractionStart = 1.0 / 6.0;
            const double fractionEnd = 1.0 / 960.0;
            // Slot Timeline: 0% -------------------------- 100%
            //                |        (long gap)         |
            //    [Block Improvement #1]        <--- big delay here
            //
            //                                   (medium gap)
            //                                       [Block Improvement #2]
            //                                           (small gap)
            //                                              [Block Improvement #3]
            //                                                (tiny gap)
            //                                                   [Block Improvement #4]
            //
            double currentFraction = fractionStart + (fractionEnd - fractionStart) * progress;
            // Dynamic delay = currentFraction * (remaining slot time)
            // So near the start: delay is bigger (slower improvement)
            // Near the end: delay shrinks, allowing more frequent improvements
            dynamicDelay = TimeSpan.FromSeconds(timeRemainingInSlot.TotalSeconds * currentFraction);
            if (dynamicDelay < minDelay)
            {
                // Don't want to spin endlessly if no new txs
                dynamicDelay = minDelay;
            }
        }
        else
        {
            // In tests, we override the dynamic strategy with a fixed delay
            dynamicDelay = _improvementDelay.Value;
        }

        DateTimeOffset whenWeCouldFinishNextProduction = DateTimeOffset.UtcNow + dynamicDelay + lastBuildTime;
        // We don't want to keep improving a block too far beyond the slot duration.
        // Specifically, we allow ourselves at most 30% extra of the nominal slot time.
        // This is just a break in case the improvement is never cancelled.
        DateTimeOffset slotPlusThirdFinishTime = startDateTime + _timePerSlot * 1.3;
        if (whenWeCouldFinishNextProduction > slotPlusThirdFinishTime)
        {
            // If we can't finish before that cutoff, skip the improvement
            dynamicDelay = Timeout.InfiniteTimeSpan;
        }

        return dynamicDelay;
    }

    private void OnTxPoolHeadChanged(object? sender, Block block) =>
        Volatile.Write(ref _txPoolHead, block.Hash);

    private void CleanupOldPayloads(object? sender, EventArgs e)
    {
        try
        {
            if (_logger.IsTrace) _logger.Trace("Started old payloads cleanup");
            foreach (KeyValuePair<string, IBlockImprovementContext> payload in _payloadStorage)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (payload.Value.StartDateTime + _cleanupOldPayloadDelay <= now)
                {
                    if (_logger.IsDebug) _logger.Debug($"A new payload to remove: {payload.Key}, Current time {now:t}, Payload timestamp: {payload.Value.Best.CurrentBestBlock?.Timestamp}");

                    if (_payloadStorage.TryRemove(payload.Key, out IBlockImprovementContext? context))
                    {
                        context.DisposeAndCancelOngoingImprovements();
                        if (_logger.IsDebug) _logger.Debug($"Cleaned up payload with id={payload.Key} as it was not requested");
                    }
                }
            }

            if (_logger.IsTrace) _logger.Trace($"Finished old payloads cleanup");
        }
        catch (Exception ex)
        {
            _logger.Error($"Exception in old payloads cleanup: {ex}");
        }

    }

    private void LogProductionResult(Task<Block?> t, Block? currentBestBlock, UInt256 blockFees, TimeSpan time)
    {
        const long weiToEth = 1_000_000_000_000_000_000;
        const long weiToGwei = 1_000_000_000;

        if (t.IsCompletedSuccessfully)
        {
            Block? block = t.Result;
            if (block is not null && !ReferenceEquals(block, currentBestBlock))
            {
                ulong blobs = 0UL;
                int blobTx = 0;
                UInt256 gas = 0;
                foreach (Transaction tx in block.Transactions)
                {
                    ulong blobCount = (ulong)tx.GetBlobCount();
                    if (blobCount > 0UL)
                    {
                        blobs += blobCount;
                        blobTx++;
                        tx.TryCalculatePremiumPerGas(block.BaseFeePerGas, out UInt256 premiumPerGas);
                        gas += tx.SpentGas * premiumPerGas;
                    }
                }
                _logger.Info($" Produced {blockFees.ToDecimal(null) / weiToEth,6:N4}{BlocksConfig.GasTokenTicker,4} {block.ToString(block.Difficulty != 0 ? Block.Format.HashNumberDiffAndTx : Block.Format.HashNumberMGasAndTx)} | {time.TotalMilliseconds,8:N2} ms {((blobs > 0UL) ? $"{blobs,2:N0} blobs in {blobTx,2:N0} tx @ {(decimal)gas / weiToGwei,7:N0} gwei" : "")}");
            }
            else
            {
                if (_logger.IsDebug) _logger.Debug(" Block improvement attempt did not produce a better block");
            }
        }
        else if (t.IsFaulted)
        {
            _logger.DebugError("Block improvement failed", t.Exception);
        }
        else if (t.IsCanceled)
        {
            if (_logger.IsDebug) _logger.Debug("Block improvement was canceled");
        }
    }

    public async ValueTask<IBlockProductionContext?> GetPayload(string payloadId, bool skipCancel = false)
    {
        await WaitForPreparation(payloadId);

        if (_payloadStorage.TryGetValue(payloadId, out IBlockImprovementContext? blockContext))
        {
            // No payload has been handed out yet; leave the build available for a later request.
            if (!skipCancel && blockContext.Best.CurrentBestBlock is null) return null;

            try
            {
                if (skipCancel && blockContext.Best.CurrentBestBlock is null or { Transactions.Length: 0 })
                {
                    await blockContext.ImprovementTask;
                }

                // Stopped before reading, so a build finishing later cannot change what this and later calls return.
                blockContext.DisposeAndCancelOngoingImprovements();
                BlockProductionSnapshot best = blockContext.Best;
                if (best.CurrentBestBlock is BlockToProduce { Hash: { } hash, CommittedTransactions: { } transactions })
                {
                    _lastRetrieved = new(hash, new(transactions));
                    if (transactions.AccessList is { } list) PrepareAccessList(list);
                }
                else
                {
                    _lastRetrieved = null;
                }
                return best;
            }
            finally
            {
                // Also stops the context when retrieval throws or is cancelled
                blockContext.DisposeAndCancelOngoingImprovements();
                RetainRetrievedContext(payloadId, blockContext);
            }
        }

        return null;
    }

    internal Task WaitForPreparation(string payloadId) =>
        _emptyBlockPreparations.TryGetValue(payloadId, out EmptyBlockPreparation? preparation) ? preparation.Prepared.Task : Task.CompletedTask;

    /// <summary>
    /// Keeps the retrieved context as the stored one, disposing a replacement published while it was being retrieved.
    /// </summary>
    /// <remarks>
    /// <see cref="ImproveBlock"/> publishes a replacement before it re-reads the round's shared cancellation
    /// source, so a replacement published before that cancellation is only seen from this side. A context
    /// belonging to a later round is left alone: all contexts of one round share
    /// <see cref="IBlockImprovementContext.StartDateTime"/> — it is threaded unchanged through the improvement
    /// chain — so a differing one owns a cancellation source that is still live. The swap comes before the
    /// disposal and is retried, so a context is only ever disposed once it has actually been replaced.
    /// </remarks>
    private void RetainRetrievedContext(string payloadId, IBlockImprovementContext retrieved)
    {
        while (_payloadStorage.TryGetValue(payloadId, out IBlockImprovementContext? stored)
               && !ReferenceEquals(stored, retrieved)
               && stored.StartDateTime == retrieved.StartDateTime)
        {
            if (_payloadStorage.TryUpdate(payloadId, retrieved, stored))
            {
                stored.DisposeAndCancelOngoingImprovements();
                return;
            }
        }
    }

    private void Track(Task task)
    {
        _running.TryAdd(task, 0);
        task.ContinueWith(static (completed, running) => ((ConcurrentDictionary<Task, byte>)running!).TryRemove(completed, out _),
            _running, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    string IStoppableService.Description => "payload preparation";

    /// <summary>Cancels the payload builds and waits for them, as a cancelled build reads the state until its next cancellation check.</summary>
    public async Task StopAsync()
    {
        Dispose();

        // A task tracked while this waits was started by one that is waited for, so once none is left all are done.
        while (!_running.IsEmpty)
        {
            foreach ((Task task, _) in _running)
            {
                await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _running.TryRemove(task, out _);
            }
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _txPool.TxPoolHeadChanged -= OnTxPoolHeadChanged;
        CancellationTokenExtensions.CancelDisposeAndClear(ref _shutdown);

        foreach (KeyValuePair<string, IBlockImprovementContext> payload in _payloadStorage)
        {
            if (_payloadStorage.TryRemove(payload.Key, out IBlockImprovementContext? context))
            {
                context.DisposeAndCancelOngoingImprovements();
            }
        }
    }

    /// <inheritdoc/>
    public void CancelBlockProduction(string payloadId)
    {
        // Stops a build whose empty block is still pending, so its improvements never start.
        if (_emptyBlockPreparations.TryGetValue(payloadId, out EmptyBlockPreparation? preparation)) preparation.Cts.CancelAndDispose();

        if (_payloadStorage.TryGetValue(payloadId, out IBlockImprovementContext? blockContext))
        {
            blockContext.DisposeAndCancelOngoingImprovements();
            RetainRetrievedContext(payloadId, blockContext);
        }
    }

    private sealed class EmptyBlockPreparation(SharedCancellationTokenSource cts)
    {
        public TaskCompletionSource Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SharedCancellationTokenSource Cts { get; } = cts;
    }

    private sealed class PoolChanges : IDisposable
    {
        private readonly ITxPool _pool;
        private readonly Hash256? _parent;
        private readonly Lock _lock = new();
        private BlockMarginalWatermark? _watermark;
        private bool _hasBuildResult;
        private List<(Transaction Tx, bool ChangesOnlySenderTail, bool Removed)>? _duringBuild;
        internal TaskCompletionSource Changed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ParentReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal PoolChanges(PayloadPreparationService service, Hash256? parent)
        {
            _pool = service._txPool;
            _parent = parent;
            _pool.NewPending += OnAdded;
            _pool.BlobDataReady += OnAdded;
            _pool.RemovedPending += OnRemoved;
            _pool.EvictedPending += OnRemoved;
            if (Volatile.Read(ref service._txPoolHead) != parent)
            {
                _pool.TxPoolHeadChanged += OnHead;
                if (Volatile.Read(ref service._txPoolHead) == parent) MarkParentReady();
            }
        }

        internal void SetWatermark(BlockMarginalWatermark? watermark)
        {
            lock (_lock)
            {
                _watermark = watermark;
                Volatile.Write(ref _hasBuildResult, true);
                if (_duringBuild is null) return;
                foreach ((Transaction tx, bool extendsSenderQueue, bool removed) in _duringBuild)
                {
                    if (SignalIfRelevant(tx, extendsSenderQueue, removed)) break;
                }
                _duringBuild = null;
            }
        }

        private void OnAdded(object? sender, TxEventArgs args) => Record(args.Transaction, args.ChangesOnlySenderTail, false);
        private void OnRemoved(object? sender, TxEventArgs args) => Record(args.Transaction, args.ChangesOnlySenderTail, true);
        private void OnHead(object? sender, Block block)
        {
            if (block.Hash == _parent) MarkParentReady();
        }

        private void MarkParentReady()
        {
            ParentReady.TrySetResult();
            Changed.TrySetResult();
        }

        private void Record(Transaction tx, bool extendsSenderQueue, bool removed)
        {
            if (Changed.Task.IsCompleted) return;
            if (Volatile.Read(ref _hasBuildResult))
            {
                SignalIfRelevant(tx, extendsSenderQueue, removed);
                return;
            }
            lock (_lock)
            {
                if (_hasBuildResult) SignalIfRelevant(tx, extendsSenderQueue, removed);
                else if (_duringBuild is { Count: >= 64 }) Changed.TrySetResult();
                else (_duringBuild ??= []).Add((tx, extendsSenderQueue, removed));
            }
        }

        private bool SignalIfRelevant(Transaction tx, bool extendsSenderQueue, bool removed) =>
            (_watermark is null || !extendsSenderQueue || (removed ? _watermark.Includes(tx) : _watermark.MayImprove(tx, extendsSenderQueue))) && Changed.TrySetResult();

        public void Dispose()
        {
            _pool.NewPending -= OnAdded;
            _pool.BlobDataReady -= OnAdded;
            _pool.RemovedPending -= OnRemoved;
            _pool.EvictedPending -= OnRemoved;
            _pool.TxPoolHeadChanged -= OnHead;
        }
    }
}
