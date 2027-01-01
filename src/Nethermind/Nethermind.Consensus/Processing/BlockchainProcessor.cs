// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing;
using Nethermind.Evm;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Metrics = Nethermind.Blockchain.Metrics;
using static Nethermind.Core.Threading.ProcessingThread;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The main block processing pipeline: queues suggested blocks, recovers their data and processes them on the
/// main world state.
/// </summary>
/// <remarks>
/// This is for main block processing only and is registered solely in the main processing context. It carries
/// a lot of main-specific logic (processing queue and thread, head updates, invalid block handling, stats,
/// diagnostic dumps), so other environments should use another implementation such as
/// <see cref="OneTimeChainProcessor"/> or <see cref="MainStateBlockBuildingChainProcessor"/>, or call
/// <see cref="IBranchProcessor"/> directly.
/// </remarks>
public sealed class BlockchainProcessor : IBlockchainProcessor, IBlockProcessingQueue, IBlockProcessingPauseControl
{
    public int SoftMaxRecoveryQueueSizeInTx = 10000; // adjust based on tx or gas
    public const int MaxProcessingQueueSize = 2048; // adjust based on tx or gas

    public static bool IsMainProcessingThread => IsBlockProcessingThread;

    private readonly IBranchProcessor _branchProcessor;
    private readonly Options _options;
    private readonly ProcessingBranchBuilder _branchBuilder;
    private readonly IBlockTree _blockTree;
    private readonly ILogger _logger;

    private readonly Channel<ProcessingWork> _recoveryQueue = Channel.CreateUnbounded<ProcessingWork>(
        new UnboundedChannelOptions()
        {
            // Optimize for single reader concurrency
            SingleReader = true,
        });

    private readonly Channel<ProcessingWork> _blockQueue = Channel.CreateBounded<ProcessingWork>(
        new BoundedChannelOptions(MaxProcessingQueueSize)
        {
            // Optimize for single reader concurrency
            SingleReader = true,
            // Default and direct enqueue keep inline processing on the producer; NonBlockingProcessing yields first.
            AllowSynchronousContinuations = true,
        });

    private readonly record struct ProcessingWork(BlockRef Reference, ParallelUnbalancedWork.WorkerGroup? Workers, bool AllowSynchronousProcessing, VerdictSource? Verdict);

    private bool _recoveryComplete = false;
    private int _queueCount;
    private bool _disposed;
    // Every block between Enqueue and its BlockRemoved, counted per copy: the engine API and sync can queue the
    // same hash twice. One wait is released once the last copy is gone, the other once the copy that had its verdict is.
    private readonly ConcurrentDictionary<Hash256, InFlightBlock> _inFlight = new();
    // Every verdict not yet answered by its copy's removal, so the copies a stop strands are answered too.
    private readonly ConcurrentDictionary<VerdictSource, byte> _pendingVerdicts = new();
    // Set only while the processing loop works on a queue entry, and only on the loop's thread.
    private VerdictSource? _processingVerdict;

    private readonly IProcessingStats _stats;

    private CancellationTokenSource? _loopCancellationSource;
    // Set only while the processing loop works on a queue entry; armed as each block of its branch starts, so loading
    // and preparing the branch is not charged to its first block.
    private CancellationTokenSource? _blockDeadline;
    private Hash256? _deadlineBlockHash;
    // How many times each block ran out of time: each retry gets twice the time, so a valid block that is just slow on
    // this node is still reached instead of being abandoned at the same point forever. Kept per block, as retries of
    // slow siblings can alternate.
    private readonly LruCache<Hash256AsKey, int> _timeouts = new(TimeoutCacheSize, nameof(BlockchainProcessor));
    private const int TimeoutCacheSize = 64;
    private const int MaxTimeoutDoublings = 4;
    private Task? _recoveryTask;
    private Task? _processorTask;
    private DateTime _lastProcessedBlock;
    // Whether the last queue entry that was not skipped failed. Only touched while a queue entry is processed, and
    // entries are processed one at a time.
    private bool _lastQueueEntryFailed;
    // When the first block failed with none processed since, in UTC ticks, and 0 while none has; read from other
    // threads. Not folded into the flag above because the recovery loop writes it too, on its own thread, and a block
    // that fails there while a branch is processed must not stop the blocks of that branch from counting.
    private long _firstFailureTicks;
    // The last total difficulty looked up for the metric, and the last block that has it; both null when it was unknown.
    private UInt256? _lastTotalDifficulty;
    private Hash256? _lastTotalDifficultyBlockHash;

    private int _currentRecoveryQueueSize;
    private bool _isProcessingBlock;
    private readonly CompositeBlockTracer _compositeBlockTracer = new();
    private readonly Stopwatch _stopwatch = new();
    private readonly BlockProcessingPauseGate _pauseGate = new();
    private readonly BlockTreeMutationLock _mutationLock;
    private readonly BlockProcessingTracker _processingTracker;

    /// <summary>
    ///
    /// </summary>
    /// <param name="blockTree"></param>
    /// <param name="branchProcessor"></param>
    /// <param name="preprocessorSteps"></param>
    /// <param name="stateReader"></param>
    /// <param name="logManager"></param>
    /// <param name="options"></param>
    /// <param name="processingStats"></param>
    /// <param name="blockTracers">Tracers seeded into the processor's composite tracer at construction.</param>
    /// <param name="mutationLock">The node's shared chain-maintenance lock.</param>
    public BlockchainProcessor(
        IBlockTree blockTree,
        IBranchProcessor branchProcessor,
        IReadOnlyList<IBlockPreprocessorStep> preprocessorSteps,
        IStateReader stateReader,
        ILogManager logManager,
        Options options,
        IProcessingStats processingStats,
        BlockTreeMutationLock mutationLock,
        BlockProcessingTracker processingTracker,
        IEnumerable<IBlockTracer>? blockTracers = null)
    {
        _logger = logManager.GetClassLogger<BlockchainProcessor>();
        _blockTree = blockTree;
        _mutationLock = mutationLock;
        _processingTracker = processingTracker;
        _branchProcessor = branchProcessor;
        _options = options;
        _branchBuilder = new ProcessingBranchBuilder(blockTree, stateReader, preprocessorSteps, logManager.GetClassLogger<ProcessingBranchBuilder>());

        _stats = processingStats;
        _loopCancellationSource = new CancellationTokenSource();
        _stats.NewProcessingStatistics += OnNewProcessingStatistics;
        _branchProcessor.BlockExecuted += OnBlockExecuted;
        _branchProcessor.BlockProcessing += RearmBlockDeadline;
        _branchProcessor.BlockProcessed += OnBranchBlockProcessed;
        if (blockTracers is not null) _compositeBlockTracer.AddRange(blockTracers);
    }

    // One queue entry can be a whole branch, as in a reorg or catching up, and the entry itself counts only when it is
    // done, so each of its blocks counts for IsProcessingBlocks as it completes. Not after a failed entry, until an
    // entry is processed again: the blocks of a branch that fails are not kept as processed, so a retry runs them
    // again, and a node that only ever fails the last block of its branch would look as if it were processing on
    // every retry.
    private void OnBranchBlockProcessed(object? sender, BlockProcessedEventArgs e)
    {
        if (!_lastQueueEntryFailed) _lastProcessedBlock = DateTime.UtcNow;
    }

    // The limit is per block, so a long branch, as in a reorg or catching up, is not judged by its total time.
    private void RearmBlockDeadline(object? sender, BlockEventArgs e)
    {
        if (_blockDeadline is null) return;
        // Finalization or commit may have exhausted the preceding block's budget after its last cancellation check.
        _blockDeadline.Token.ThrowIfCancellationRequested();
        _deadlineBlockHash = e.Block.Hash;
        _blockDeadline.CancelAfter(BlockProcessingTimeout(e.Block.Hash));
    }

    private int BlockProcessingTimeout(Hash256? blockHash)
    {
        int doublings = blockHash is not null && _timeouts.TryGet(blockHash, out int timeouts) ? Math.Min(timeouts, MaxTimeoutDoublings) : 0;
        return (int)Math.Min((long)_options.BlockProcessingTimeoutMs << doublings, int.MaxValue);
    }

    private void OnBlockExecuted(object? sender, BlockExecutedEventArgs e)
    {
        Block block = e.Block;
        Hash256 hash = block.Hash!;
        if (_inFlight.TryGetValue(hash, out InFlightBlock? inFlight)) inFlight.MarkExecuted();

        if (_processingVerdict is { } verdict && verdict.BlockHash == hash)
        {
            verdict.Executed(block.IsInclusionListSatisfied ? ProcessingResult.Success : ProcessingResult.InclusionListUnsatisfied);
            // Counted as answered whether or not its caller is still waiting: a resend can still take it.
            e.Answered = true;
        }
    }

    /// <inheritdoc/>
    public async Task<BlockVerdict> EnqueueAndWaitForVerdictAsync(Block block, ProcessingOptions processingOptions)
    {
        VerdictSource verdict = new(block.Hash!, block.InclusionListTransactions);
        _pendingVerdicts.TryAdd(verdict, 0);
        try
        {
            // The caller waits for the verdict only, so it must not be held through the commit after it.
            await Enqueue(block, processingOptions, allowSynchronousProcessing: false, verdict);
        }
        catch (Exception exception) when (verdict.Task.IsCompleted)
        {
            // The copy's removal has answered the failure already.
            if (_logger.IsDebug) _logger.Debug($"Enqueueing {block.ToString(Block.Format.FullHashAndNumber)} for its verdict failed: {exception}");
        }

        return await verdict.Task;
    }

    /// <inheritdoc/>
    public bool TryGetPendingVerdict(Block block, [NotNullWhen(true)] out Task<BlockVerdict>? verdict)
    {
        foreach (KeyValuePair<VerdictSource, byte> pending in _pendingVerdicts)
        {
            if (!pending.Key.IsPendingFor(block)) continue;
            verdict = pending.Key.Task;
            return true;
        }

        verdict = null;
        return false;
    }

    private void AnswerRemoval(VerdictSource? verdict, BlockRemovedEventArgs e)
    {
        if (verdict is null) return;
        _pendingVerdicts.TryRemove(verdict, out _);
        verdict.Removed(e);
    }

    /// <inheritdoc/>
    public ValueTask WaitUntilRemovedAsync(Hash256 blockHash, bool executedOnly = false)
        => _inFlight.TryGetValue(blockHash, out InFlightBlock? inFlight) && (!executedOnly || inFlight.Executed)
            ? new ValueTask(inFlight.Removed)
            : ValueTask.CompletedTask;

    /// <inheritdoc/>
    public ValueTask WaitUntilExecutedCopyRemovedAsync(Hash256 blockHash)
        => _inFlight.TryGetValue(blockHash, out InFlightBlock? inFlight)
            ? new ValueTask(inFlight.ExecutedCopyRemoved)
            : ValueTask.CompletedTask;

    private void TrackInFlight(Hash256 blockHash)
    {
        // An entry whose last copy has just left refuses the copy while its removal is still under way, a matter of
        // a few instructions on another thread; the next lookup creates a fresh one.
        SpinWait spinner = default;
        while (!_inFlight.GetOrAdd(blockHash, static _ => new InFlightBlock()).TryAddCopy()) spinner.SpinOnce();
    }

    /// <remarks>
    /// The removal is published before the waiters are released: a waiter that resumes must never find an event of
    /// the copy it waited out still pending, or it could take that event for its own. The release does not depend on
    /// the handlers, so a throwing one cannot leave a waiter parked.
    /// </remarks>
    /// <param name="e">The removal.</param>
    /// <param name="verdict">The verdict on the removed copy, if it was queued for one.</param>
    /// <param name="processed">
    /// Raised by the processing loop for the copy it took, which is the only copy that can have had its verdict. The
    /// enqueue and recovery paths remove copies that never got that far and leave a committing copy's waiters alone.
    /// </param>
    private void OnBlockRemoved(BlockRemovedEventArgs e, VerdictSource? verdict, bool processed = false)
    {
        try
        {
            AnswerRemoval(verdict, e);
            BlockRemoved?.Invoke(this, e);
        }
        catch (Exception exception)
        {
            // Not rethrown: the processing loop would report this removal a second time through its own catch, and
            // a second report takes a copy off whatever entry the hash names by then - after a re-enqueue, a live one.
            if (_logger.IsError) _logger.Error($"Block removed handler failed for {e.BlockHash}.", exception);
        }
        finally
        {
            if (_inFlight.TryGetValue(e.BlockHash, out InFlightBlock? inFlight) && inFlight.RemoveCopy(processed))
            {
                _inFlight.TryRemove(new KeyValuePair<Hash256, InFlightBlock>(e.BlockHash, inFlight));
            }
        }
    }

    /// <summary>
    /// The copies of one block hash between enqueue and removal, with two kinds of waiter: for the last copy to go,
    /// and for the copy that had its verdict to go. A waiter's source is created only when someone waits; once the
    /// last copy is removed both slots hold a completed sentinel, so a waiter arriving later finds it done.
    /// </summary>
    /// <remarks>
    /// The executed flag is read and written without a lock because every write happens on the processing loop's
    /// thread: <see cref="MarkExecuted"/> from <see cref="IBranchProcessor.BlockExecuted"/>, which the branch
    /// processor raises synchronously on that thread, and the clear in <see cref="RemoveCopy"/> from the loop's own
    /// removals. Moving either write off that thread would need the check-and-clear in RemoveCopy to become atomic,
    /// or a store landing in the middle would leave the flag false while a copy commits and release every
    /// executed-copy wait early.
    /// </remarks>
    private sealed class InFlightBlock
    {
        private static readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _copies;
        private TaskCompletionSource? _removed;
        private TaskCompletionSource? _executedCopyRemoved;
        private volatile bool _executed;

        static InFlightBlock() => Done.SetResult();

        /// <summary>Whether a copy has had its verdict: from here to removal the block is committing.</summary>
        public bool Executed => _executed;

        public void MarkExecuted() => _executed = true;

        public Task Removed
        {
            get
            {
                TaskCompletionSource? removed = Volatile.Read(ref _removed);
                if (removed is null)
                {
                    TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    removed = Interlocked.CompareExchange(ref _removed, created, null) ?? created;
                }

                return removed.Task;
            }
        }

        /// <summary>Completes when the copy that has had its verdict is removed; done at once when no copy has had one.</summary>
        public Task ExecutedCopyRemoved
        {
            get
            {
                if (!_executed) return Task.CompletedTask;

                TaskCompletionSource? removed = Volatile.Read(ref _executedCopyRemoved);
                if (removed is null)
                {
                    TaskCompletionSource created = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    removed = Interlocked.CompareExchange(ref _executedCopyRemoved, created, null) ?? created;
                }

                // Read after the source is published: a removal that cleared the flag before then took no source to
                // release, so this one would never complete.
                return _executed ? removed.Task : Task.CompletedTask;
            }
        }

        /// <summary><c>false</c> once the last copy has been removed; the entry is then being taken out.</summary>
        public bool TryAddCopy()
        {
            int copies = Volatile.Read(ref _copies);
            while (copies >= 0)
            {
                int seen = Interlocked.CompareExchange(ref _copies, copies + 1, copies);
                if (seen == copies) return true;
                copies = seen;
            }

            return false;
        }

        /// <summary><c>true</c> when this was the last copy, so the entry is to be removed and its waiters are released.</summary>
        /// <remarks>
        /// Each tracked copy owns one removal; enqueue, recovery and processing removals can overlap. The last
        /// removal atomically makes the count terminal, preventing new copies from joining this entry. Removals at
        /// zero or a terminal count do nothing; this does not make duplicate removal events safe after a re-enqueue.
        /// </remarks>
        /// <param name="processed">Whether the processing loop took this copy, so it is the one that can have had its verdict.</param>
        public bool RemoveCopy(bool processed)
        {
            // Copies are processed in order, so once the processed copy is gone none of the ones left has had its
            // verdict. The next one sets the flag again when its own lands; until then an executed-only wait must not
            // take the entry for a block that is committing. If copies remain, the flag is cleared before the source
            // is taken, which is the order ExecutedCopyRemoved relies on.
            bool executed = processed && _executed;

            int copies;
            while (true)
            {
                int previous = Volatile.Read(ref _copies);
                if (previous <= 0) return false;
                copies = previous == 1 ? -1 : previous - 1;
                if (Interlocked.CompareExchange(ref _copies, copies, previous) == previous) break;
            }

            if (copies == -1)
            {
                Release();
                return true;
            }

            if (executed)
            {
                _executed = false;
                if (copies > 0) Interlocked.Exchange(ref _executedCopyRemoved, null)?.TrySetResult();
            }
            return false;
        }

        public void Release()
        {
            // An executed-copy waiter can recheck all-copy removal as soon as it resumes.
            Interlocked.Exchange(ref _removed, Done)?.TrySetResult();
            Interlocked.Exchange(ref _executedCopyRemoved, Done)?.TrySetResult();
        }
    }

    /// <summary>The verdict on one queued copy, answered by its execution or by its removal, whichever comes first.</summary>
    private sealed class VerdictSource(Hash256 blockHash, Transaction[]? inclusionList)
    {
        private readonly TaskCompletionSource<BlockVerdict> _verdict = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ProcessingResult> _removed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Hash256 BlockHash { get; } = blockHash;

        public Task<BlockVerdict> Task => _verdict.Task;

        /// <summary>Whether this copy is of <paramref name="block"/> with the same inclusion list and has not had its verdict.</summary>
        public bool IsPendingFor(Block block) =>
            !_verdict.Task.IsCompleted
            && BlockHash == block.Hash
            && HasSameInclusionList(block.InclusionListTransactions ?? []);

        private bool HasSameInclusionList(Transaction[] otherList)
        {
            Transaction[] ownList = inclusionList ?? [];
            if (ownList.Length != otherList.Length) return false;
            for (int i = 0; i < ownList.Length; i++)
            {
                if (ownList[i].Hash != otherList[i].Hash) return false;
            }
            return true;
        }

        public void Executed(ProcessingResult result) => _verdict.TrySetResult(new BlockVerdict(result, null, null, _removed.Task));

        public void Removed(BlockRemovedEventArgs e)
        {
            // Removal first, so a verdict that is the removal arrives with it already done.
            _removed.TrySetResult(e.ProcessingResult);
            _verdict.TrySetResult(new BlockVerdict(e.ProcessingResult, e.Message, e.Exception, _removed.Task));
        }
    }

    private void Preprocess(Block block) => _branchBuilder.PreprocessQueued(block);

    private void OnNewProcessingStatistics(object? sender, BlockStatistics stats)
        => NewProcessingStatistics?.Invoke(sender, stats);

    private void OnNewHeadBlock(object? sender, BlockEventArgs e) => _lastProcessedBlock = DateTime.UtcNow;

    private void OnNewBestBlock(object? sender, BlockEventArgs blockEventArgs)
    {
        ProcessingOptions options = ProcessingOptions.None;
        if (_options.StoreReceiptsByDefault)
        {
            options |= ProcessingOptions.StoreReceipts;
        }

        if (blockEventArgs.Block is not null)
        {
            Enqueue(blockEventArgs.Block, options, allowSynchronousProcessing: !blockEventArgs.NonBlockingProcessing, verdict: null).Forget();
        }
    }

    public ValueTask Enqueue(Block block, ProcessingOptions processingOptions)
        => Enqueue(block, processingOptions, allowSynchronousProcessing: true, verdict: null);

    private async ValueTask Enqueue(Block block, ProcessingOptions processingOptions, bool allowSynchronousProcessing, VerdictSource? verdict)
    {
        if (_logger.IsTrace) _logger.Trace($"Enqueuing a new block {block.ToString(Block.Format.Short)} for processing.");

        Hash256? blockHash = block.Hash!;
        // InclusionListTransactions aren't in RLP, so a hash-only ref re-resolved from the DB would drop
        // them and pass a censoring payload.
        BlockRef blockRef = _currentRecoveryQueueSize >= SoftMaxRecoveryQueueSizeInTx && block.InclusionListTransactions is null
            ? new BlockRef(blockHash, processingOptions)
            : new BlockRef(block, processingOptions);
        ProcessingWork work = new(blockRef, ParallelUnbalancedWork.GetCurrentGroup(), allowSynchronousProcessing, verdict);

        if (!_recoveryComplete)
        {
            Interlocked.Increment(ref _queueCount);
            TrackInFlight(blockHash);
            try
            {
                BlockAdded?.Invoke(this, new BlockEventArgs(block));
                if (verdict is not null && blockRef.IsInDb)
                {
                    // Reading the block back must not hold up a caller that bounds its wait for the verdict.
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }

                if (blockRef.Resolve(_blockTree))
                {
                    if (_logger.IsTrace) _logger.Trace($"A new block {block.ToString(Block.Format.Short)} enqueued for processing.");
                    if (_queueCount > 1)
                    {
                        Interlocked.Add(ref _currentRecoveryQueueSize, block.Transactions.Length);
                        if (!_recoveryQueue.Writer.TryWrite(work))
                        {
                            // Refused only once the queue is completed, at shutdown. Dropped silently it would leave
                            // the in-flight entry a copy nothing takes off, and every later wait on that hash hanging.
                            Interlocked.Add(ref _currentRecoveryQueueSize, -block.Transactions.Length);
                            DecrementQueue(blockRef.BlockHash, verdict, ProcessingResult.QueueException);
                            return;
                        }
                    }
                    else
                    {
                        // Skip recovery queue if nothing in queue
                        if (!_blockQueue.Writer.TryWrite(work))
                        {
                            await _blockQueue.Writer.WriteAsync(work);
                        }
                    }
                }
                else
                {
                    DecrementQueue(blockRef.BlockHash, verdict, ProcessingResult.MissingBlock);
                    if (_logger.IsTrace) _logger.Trace("Block was removed from the DB and cannot be recovered (it belonged to an invalid branch). Skipping.");
                }
            }
            catch (Exception e)
            {
                DecrementQueue(blockHash, verdict, ProcessingResult.QueueException, e);
                if (e is not InvalidOperationException || !_recoveryComplete)
                {
                    throw;
                }
            }
        }
        else
        {
            AnswerRemoval(verdict, new BlockRemovedEventArgs(blockHash, ProcessingResult.QueueException));
        }
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_processorTask is not null) ThrowAlreadyStarted();

        _blockTree.NewBestSuggestedBlock += OnNewBestBlock;
        _blockTree.NewHeadBlock += OnNewHeadBlock;

        ReadOnlySpan<int> processingCpus = PerformanceCores.Cpus(_options.ProcessingCores);
        if (processingCpus.Length > 0)
        {
            if (_logger.IsInfo) _logger.Info($"Block processing runs on {_options.ProcessingCores} cores only: CPUs {string.Join(',', processingCpus.ToArray())}");
        }
        else if (_options.ProcessingCores != ProcessingCores.All && _logger.IsDebug)
        {
            // The default on every host, and most have one kind of core, so this is no warning.
            _logger.Debug($"Blocks.ProcessingCores is {_options.ProcessingCores}, but this host gives it nothing to narrow, so block processing runs on every core.");
        }

        _loopCancellationSource ??= new CancellationTokenSource();
        _recoveryTask = RunRecovery();
        _processorTask = RunProcessing();

        if (_logger.IsInfo) _logger.Info($"{nameof(BlockchainProcessor)} started.");

        [StackTraceHidden, DoesNotReturn]
        static void ThrowAlreadyStarted() => throw new InvalidOperationException($"{nameof(BlockchainProcessor)} already started");
    }

    public bool IsPaused => _pauseGate.IsPaused;

    public void Pause()
    {
        if (_pauseGate.Pause() && _logger.IsInfo) _logger.Info("Block processing paused.");
    }

    public void Resume()
    {
        using BlockTreeMutationLock.Scope mutation = _mutationLock.Enter();
        // Time spent paused is not time without a processed block. Set before the gate opens, so that nobody finds
        // the gate open and the time not yet moved.
        if (_pauseGate.IsPaused) _lastProcessedBlock = DateTime.UtcNow;
        if (_pauseGate.Resume() && _logger.IsInfo) _logger.Info("Block processing resumed.");
    }

    public async Task StopAsync(bool processRemainingBlocks = false)
    {
        if (_disposed) return;
        _disposed = true;

        bool isStarted = _processorTask is not null;
        if (isStarted)
        {
            _blockTree.NewBestSuggestedBlock -= OnNewBestBlock;
            _blockTree.NewHeadBlock -= OnNewHeadBlock;
        }

        _recoveryComplete = true;
        if (processRemainingBlocks)
        {
            _pauseGate.Resume();
            _recoveryQueue.Writer.TryComplete();
            await (_recoveryTask ?? Task.CompletedTask);
            _blockQueue.Writer.TryComplete();
        }
        else
        {
            CancellationTokenExtensions.CancelDisposeAndClear(ref _loopCancellationSource);
            _recoveryQueue.Writer.TryComplete();
            _blockQueue.Writer.TryComplete();
        }

        try
        {
            await Task.WhenAll(_recoveryTask ?? Task.CompletedTask, _processorTask ?? Task.CompletedTask);
        }
        finally
        {
            _branchProcessor.BlockExecuted -= OnBlockExecuted;
            _branchProcessor.BlockProcessing -= RearmBlockDeadline;
            _branchProcessor.BlockProcessed -= OnBranchBlockProcessed;
            // Blocks still queued when the loops ended get no BlockRemoved; whoever waits for them is let go here,
            // whether or not a loop faulted, since a waiter may be holding the engine API's lock.
            foreach (KeyValuePair<VerdictSource, byte> pending in _pendingVerdicts)
            {
                AnswerRemoval(pending.Key, new BlockRemovedEventArgs(pending.Key.BlockHash, ProcessingResult.QueueException));
            }

            foreach (KeyValuePair<Hash256, InFlightBlock> inFlight in _inFlight)
            {
                inFlight.Value.Release();
            }

            _inFlight.Clear();
        }

        if (isStarted && _logger.IsInfo) _logger.Info($"{nameof(BlockchainProcessor)} shutdown complete.");
    }

    private async Task RunRecovery()
    {
        try
        {
            await RunRecoveryLoop();
            if (_logger.IsDebug) _logger.Debug("Sender address recovery complete.");
        }
        catch (OperationCanceledException)
        {
            if (_logger.IsDebug) _logger.Debug("Sender address recovery stopped.");
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error("Sender address recovery encountered an exception.", ex);
        }
    }

    private void DecrementQueue(Hash256 blockHash, VerdictSource? verdict, ProcessingResult processingResult, Exception? exception = null)
    {
        Interlocked.Decrement(ref _queueCount);
        OnBlockRemoved(new BlockRemovedEventArgs(blockHash, processingResult, exception), verdict);
        FireProcessingQueueEmpty();
    }

    private async Task RunRecoveryLoop()
    {
        if (_logger.IsDebug) _logger.Debug($"Starting recovery loop - {_blockQueue.Reader.Count} blocks waiting in the queue.");
        _lastProcessedBlock = DateTime.UtcNow;
        await foreach (ProcessingWork work in _recoveryQueue.Reader.ReadAllAsync(CancellationToken))
        {
            BlockRef blockRef = work.Reference;
            bool notified = false;
            try
            {
                Interlocked.Add(ref _currentRecoveryQueueSize, -blockRef.Block!.Transactions.Length);
                if (_logger.IsTrace) _logger.Trace($"Recovering addresses for block {blockRef.BlockHash}.");
                using (work.Workers?.Enter()) Preprocess(blockRef.Block);

                try
                {
                    await _blockQueue.Writer.WriteAsync(work);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    DecrementQueue(blockRef.BlockHash, work.Verdict, ProcessingResult.QueueException, e);
                    notified = true;

                    if (e is InvalidOperationException)
                    {
                        if (_logger.IsDebug) _logger.Debug($"Recovery loop stopping.");
                        return;
                    }

                    throw;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !CancellationToken.IsCancellationRequested)
            {
                // One block failing to recover must not end the loop and strand every block queued behind it.
                if (_logger.IsWarn) _logger.Warn($"Recovering block failed. Block: {blockRef}, Exception: {e}");
                // Once per queued copy. A second removal for the same block takes a copy off whatever entry the
                // hash names by then, which after a re-enqueue is a live one, and releases its waiters early.
                if (!notified)
                {
                    MarkFailed();
                    DecrementQueue(blockRef.BlockHash, work.Verdict, ProcessingResult.Exception, e);
                }
            }
        }
    }

    private CancellationToken CancellationToken
        => _loopCancellationSource?.Token ?? CancellationTokenExtensions.AlreadyCancelledToken;

    private async Task RunProcessing()
    {
        try
        {
            await RunProcessingLoop();
            if (_logger.IsDebug) _logger.Debug($"{nameof(BlockchainProcessor)} complete.");
        }
        catch (OperationCanceledException)
        {
            if (_logger.IsDebug) _logger.Debug($"{nameof(BlockchainProcessor)} stopped.");
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error($"{nameof(BlockchainProcessor)} encountered an exception.", ex);
        }
    }

    private bool IsProcessingBlock { get => _isProcessingBlock; set { _isProcessingBlock = value; _processingTracker.IsProcessingBlock = value; } }

    private async Task RunProcessingLoop()
    {
        if (_logger.IsDebug) _logger.Debug($"Starting block processor - {_blockQueue.Reader.Count} blocks waiting in the queue.");

        FireProcessingQueueEmpty();

        GCScheduler.Instance.SwitchOnBackgroundGC(0);
        while (await _blockQueue.Reader.WaitToReadAsync(CancellationToken))
        {
            if (_blockQueue.Reader.TryPeek(out ProcessingWork firstWork) && !firstWork.AllowSynchronousProcessing)
            {
                // Let event-driven suggestions return before execution starts on their producer thread.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }

            await _pauseGate.WaitWhilePausedAsync(CancellationToken);

            using ThreadExtensions.Disposable handle = Thread.CurrentThread.SetHighestPriority();
            // Released within the iteration, before the loop awaits and the thread can go back to the pool.
            using PerformanceCores.Scope performanceCores = PerformanceCores.NarrowCurrentThread(_options.ProcessingCores, _logger);
            using (BlockTreeMutationLock.Scope mutation = _mutationLock.Enter())
            {
                if (_pauseGate.IsPaused) continue;
                IsProcessingBlock = true;
            }
            bool previousMainThread = IsBlockProcessingThread;
            IsBlockProcessingThread = true;
            try
            {
                GCScheduler.Instance.SwitchOffBackgroundGC(_blockQueue.Reader.Count);
                ProcessBlocks();
            }
            finally
            {
                if (ExecutionMetricsFlag.IsActive) PerTxTimingCollector.DiscardPending();
                IsBlockProcessingThread = previousMainThread;
                IsProcessingBlock = false;
                GCScheduler.Instance.SwitchOnBackgroundGC(_blockQueue.Reader.Count);
            }

            if (_logger.IsTrace) Trace();
            FireProcessingQueueEmpty();
        }

        if (_logger.IsInfo) _logger.Info("Block processor queue stopped.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Trace() => _logger.Trace($"Now {_blockQueue.Reader.Count} blocks waiting in the queue.");
    }

    private void ProcessBlocks()
    {
        bool isTrace = _logger.IsTrace;
        while (!_pauseGate.IsPaused && _blockQueue.Reader.TryRead(out ProcessingWork work))
        {
            using ParallelUnbalancedWork.WorkerScope workers = (work.Workers ?? new(Environment.ProcessorCount)).Enter();
            BlockRef blockRef = work.Reference;
            using CancellationTokenSource? deadline = _options.BlockProcessingTimeoutMs > 0
                ? new CancellationTokenSource(Timeout.InfiniteTimeSpan, _options.TimeProvider)
                : null;
            using CancellationTokenRegistration shutdownRegistration = deadline is null
                ? default
                : CancellationToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), deadline);
            _blockDeadline = deadline;
            _processingVerdict = work.Verdict;
            try
            {
                if (blockRef.IsInDb || blockRef.Block is null)
                {
                    ThrowIncorrectBlockReference(blockRef);
                }

                Block block = blockRef.Block;
                if (isTrace) TraceProcessing(block);

                _stats.Start();
                Block? processedBlock = Process(block, blockRef.ProcessingOptions, _compositeBlockTracer.GetTracer(), deadline?.Token ?? CancellationToken, out string? error);

                // A block counts for IsProcessingBlocks when it is processed, not when it is queued, so a node that
                // fails every block it is given does not look as if it were processing. A processed block need not
                // become the head, as the engine API's payloads do not, so a new head alone is not enough.
                if (processedBlock is not null)
                {
                    _lastProcessedBlock = DateTime.UtcNow;
                    _lastQueueEntryFailed = false;
                    Volatile.Write(ref _firstFailureTicks, 0);
                }

                if (processedBlock is null)
                {
                    NotifyFailedOrSkipped(blockRef, work.Verdict, block, error);
                }
                else if (!processedBlock.IsInclusionListSatisfied)
                {
                    // The block was committed normally; signal the CL via newPayload status only.
                    NotifyInclusionListUnsatisfied(blockRef, work.Verdict, processedBlock);
                }
                else
                {
                    if (isTrace) TraceProcessed(block);
                    OnBlockRemoved(new BlockRemovedEventArgs(blockRef.BlockHash, ProcessingResult.Success), work.Verdict, processed: true);
                }
            }
            catch (OperationCanceledException exception) when (deadline?.IsCancellationRequested == true && !CancellationToken.IsCancellationRequested)
            {
                NotifyTimedOut(blockRef, work.Verdict, exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                NotifyException(blockRef, work.Verdict, exception);
            }
            finally
            {
                _processingVerdict = null;
                _blockDeadline = null;
                _deadlineBlockHash = null;
                Interlocked.Decrement(ref _queueCount);
            }
        }

        // No verdict: a block this slow means the node is struggling or validation missed a reason to reject it, and
        // neither makes the block invalid. It leaves the queue so the chain can move on, and can be processed again.
        [MethodImpl(MethodImplOptions.NoInlining)]
        void NotifyTimedOut(BlockRef blockRef, VerdictSource? verdict, OperationCanceledException exception)
        {
            _lastQueueEntryFailed = true;
            MarkFailed();
            // The block that ran out of time can be an ancestor the queued block's branch had to process first.
            Hash256 slowBlockHash = _deadlineBlockHash ?? blockRef.BlockHash;
            int timeoutMs = BlockProcessingTimeout(slowBlockHash);
            int timeouts = _timeouts.Get(slowBlockHash) + 1;
            _timeouts.Set(slowBlockHash, timeouts);

            string retry = timeouts <= MaxTimeoutDoublings ? "a retry of it gets twice the time" : "a retry of it gets no more time";
            if (_logger.IsError) _logger.Error($"Processing block {slowBlockHash} took longer than {timeoutMs} ms; abandoned without a verdict, and {retry}. If this node is just slow, raise Blocks.BlockProcessingTimeoutMs or set it to 0 to disable.");
            OnBlockRemoved(new BlockRemovedEventArgs(blockRef.BlockHash, ProcessingResult.Exception, exception), verdict, processed: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void NotifyException(BlockRef blockRef, VerdictSource? verdict, Exception exception)
        {
            _lastQueueEntryFailed = true;
            MarkFailed();
            if (_logger.IsWarn) _logger.Warn($"Processing block failed. Block: {blockRef}, Exception: {exception}");
            OnBlockRemoved(new BlockRemovedEventArgs(blockRef.BlockHash, ProcessingResult.Exception, exception), verdict, processed: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void NotifyFailedOrSkipped(BlockRef blockRef, VerdictSource? verdict, Block block, string? error)
        {
            // Only an invalid block comes with an error; a skipped one, such as a block that is not better than the
            // head, says nothing about the processor either way.
            ProcessingResult result = ProcessingResult.Skipped;
            if (error is not null)
            {
                result = ProcessingResult.ProcessingError;
                _lastQueueEntryFailed = true;
                MarkFailed();
            }
            if (_logger.IsTrace) _logger.Trace($"Failed / skipped processing {block.ToString(Block.Format.Full)}");
            OnBlockRemoved(new BlockRemovedEventArgs(blockRef.BlockHash, result, error), verdict, processed: true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void NotifyInclusionListUnsatisfied(BlockRef blockRef, VerdictSource? verdict, Block block)
        {
            if (_logger.IsTrace) _logger.Trace($"Inclusion list unsatisfied for block {block.ToString(Block.Format.Full)}");
            OnBlockRemoved(new BlockRemovedEventArgs(blockRef.BlockHash, ProcessingResult.InclusionListUnsatisfied), verdict, processed: true);
        }

        // Reported by the catch below, which every other failure here goes through too: reporting twice would take a
        // second copy off whatever entry the hash names by then, and after a re-enqueue that is a live one.
        [DoesNotReturn]
        static void ThrowIncorrectBlockReference(BlockRef blockRef) =>
            throw new InvalidOperationException("Block processing expects only resolved blocks");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceProcessing(Block block) => _logger.Trace($"Processing block {block.ToString(Block.Format.Short)}).");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceProcessed(Block block) => _logger.Trace($"Processed block {block.ToString(Block.Format.Full)}");
    }

    private void FireProcessingQueueEmpty()
    {
        if (IsEmpty)
        {
            ProcessingQueueEmpty?.Invoke(this, EventArgs.Empty);
        }
    }

    public event EventHandler? ProcessingQueueEmpty;
    public event EventHandler<BlockRemovedEventArgs>? BlockRemoved;
    public event EventHandler<BlockEventArgs>? BlockAdded;
    public event EventHandler<IBlockProcessingQueue.InvalidBlockEventArgs>? InvalidBlock;
    public event EventHandler<BlockStatistics>? NewProcessingStatistics;
    public bool IsEmpty => Volatile.Read(ref _queueCount) == 0;
    public int Count => Volatile.Read(ref _queueCount);

    public Block? Process(Block suggestedBlock, ProcessingOptions options, IBlockTracer tracer, CancellationToken token = default) =>
        Process(suggestedBlock, options, tracer, token, out _);

    public Block? Process(Block suggestedBlock, ProcessingOptions options, IBlockTracer tracer, CancellationToken token, out string? error)
    {
        error = null;
        if (!_branchBuilder.RunSimpleChecksAheadOfProcessing(suggestedBlock, options))
        {
            return null;
        }

        bool shouldProcess =
            suggestedBlock.IsGenesis
            || _blockTree.IsBetterThanHead(suggestedBlock.Header)
            || options.ContainsFlag(ProcessingOptions.ForceProcessing);

        if (!shouldProcess)
        {
            if (_logger.IsDebug) _logger.Debug($"Skipped processing of {suggestedBlock.ToString(Block.Format.FullHashAndNumber)}, Head = {_blockTree.Head?.Header?.ToString(BlockHeader.Format.Short)}");
            return null;
        }

        _stats.CaptureStartStats();

        using ProcessingBranch processingBranch = PrepareBranchToProcess(suggestedBlock, options, token);

        _stopwatch.Restart();
        Block[]? processedBlocks = ProcessBranch(processingBranch, options, tracer, token, out error);
        _stopwatch.Stop();
        if (processedBlocks is null)
        {
            return null;
        }

        Block? lastProcessed = null;
        if (processedBlocks.Length > 0)
        {
            lastProcessed = processedBlocks[^1];
            UpdateTotalDifficultyMetric(lastProcessed);
        }
        else
        {
            if (_logger.IsDebug) _logger.Debug($"Skipped processing of {suggestedBlock.ToString(Block.Format.FullHashAndNumber)}, last processed is null: {true}, processedBlocks.Length: {processedBlocks.Length}");
        }

        long blockProcessingTimeInMicrosecs = _stopwatch.ElapsedMicroseconds();
        Metrics.LastBlockProcessingTimeInMs = blockProcessingTimeInMicrosecs / 1000;
        int blockQueueCount = _blockQueue.Reader.Count;
        Metrics.RecoveryQueueSize = Math.Max(_queueCount - blockQueueCount - (IsProcessingBlock ? 1 : 0), 0);
        Metrics.ProcessingQueueSize = blockQueueCount;
        _stats.UpdateStats(processedBlocks, processingBranch.BaseBlock, blockProcessingTimeInMicrosecs);

        bool updateHead = !options.ContainsFlag(ProcessingOptions.DoNotUpdateHead);
        if (updateHead)
        {
            if (_logger.IsTrace) _logger.Trace($"Updating main chain: {lastProcessed}, blocks count: {processedBlocks.Length}");
            // Pass the just-processed blocks as a cache; TryUpdateMainChain walks the rest of the branch
            // (any deeper blocks that already had state) on its own, loading them one at a time.
            if (!_blockTree.TryUpdateMainChain(suggestedBlock.Header, wereProcessed: true, preloadedBlocks: processingBranch.Blocks.AsSpan()))
            {
                if (_logger.IsWarn) _logger.Warn($"Failed to update main chain to {suggestedBlock.ToString(Block.Format.Short)}; a branch predecessor is missing or chain maintenance overlapped.");
            }
        }

        if ((options & ProcessingOptions.MarkAsProcessed) == ProcessingOptions.MarkAsProcessed)
        {
            if (_logger.IsTrace) _logger.Trace($"Marked blocks as processed {lastProcessed}, blocks count: {processedBlocks.Length}");
            _blockTree.MarkChainAsProcessed(processingBranch.Blocks);
        }

        Metrics.BestKnownBlockNumber = _blockTree.BestKnownNumber;

        return lastProcessed;
    }

    public bool IsProcessingBlocks(ulong? maxProcessingInterval) =>
        _processorTask?.IsCompleted == false && _recoveryTask?.IsCompleted == false &&
        (_pauseGate.IsPaused || maxProcessingInterval is null || _lastProcessedBlock.AddSeconds(maxProcessingInterval.Value) > DateTime.UtcNow);

    public DateTime? FirstFailureSinceLastProcessedBlock
    {
        get
        {
            long ticks = Volatile.Read(ref _firstFailureTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    private void MarkFailed() => Interlocked.CompareExchange(ref _firstFailureTicks, DateTime.UtcNow.Ticks, 0);

    private void UpdateTotalDifficultyMetric(Block lastProcessed)
    {
        // A zero-difficulty block has the total difficulty of its parent.
        if (!lastProcessed.Difficulty.IsZero || lastProcessed.ParentHash != _lastTotalDifficultyBlockHash)
        {
            _lastTotalDifficulty = _blockTree.GetTotalDifficulty(lastProcessed.Header);
        }

        // Set even without a lookup, as another processor, such as the startup warm-up's, may have overwritten it.
        Metrics.TotalDifficulty = _lastTotalDifficulty ?? UInt256.Zero;
        _lastTotalDifficultyBlockHash = _lastTotalDifficulty is null ? null : lastProcessed.Hash;
    }

    private Block[]? ProcessBranch(in ProcessingBranch processingBranch, ProcessingOptions options, IBlockTracer tracer, CancellationToken token, out string? error)
    {
        void DeleteInvalidBlocks(in ProcessingBranch processingBranch, Hash256 invalidBlockHash)
        {
            for (int i = 0; i < processingBranch.BlocksToProcess.Count; i++)
            {
                if (processingBranch.BlocksToProcess[i].Hash == invalidBlockHash)
                {
                    _blockTree.DeleteInvalidBlock(processingBranch.BlocksToProcess[i]);
                    if (_logger.IsDebug) _logger.Debug($"Skipped processing of {processingBranch.BlocksToProcess[^1].ToString(Block.Format.FullHashAndNumber)} because of {processingBranch.BlocksToProcess[i].ToString(Block.Format.FullHashAndNumber)} is invalid");
                }
            }
        }

        Block[]? processedBlocks;
        try
        {
            processedBlocks = _branchProcessor.Process(
                processingBranch.BaseBlock,
                processingBranch.BlocksToProcess,
                options,
                tracer,
                token);
            error = null;
        }
        catch (InvalidBlockException ex)
        {
            if (_logger.IsWarn) _logger.Warn($"Issue processing block {ex.InvalidBlock} {ex}");
            Hash256? invalidBlockHash = ex.InvalidBlock.Hash;
            error = ex.Message;
            Block? invalidBlock = processingBranch.BlocksToProcess.FirstOrDefault(b => b.Hash == invalidBlockHash);
            bool cleanupCompleted = false;
            try
            {
                if (invalidBlockHash is not null)
                {
                    DeleteInvalidBlocks(in processingBranch, invalidBlockHash);
                }
                cleanupCompleted = true;
            }
            finally
            {
                if (invalidBlock is not null)
                {
                    Metrics.BadBlocks++;
                    if (ex.InvalidBlock.IsByNethermindNode())
                    {
                        Metrics.BadBlocksByNethermindNodes++;
                    }
                    try
                    {
                        InvalidBlock?.Invoke(this, new IBlockProcessingQueue.InvalidBlockEventArgs { InvalidBlock = invalidBlock, });
                    }
                    catch (Exception exception) when (!cleanupCompleted)
                    {
                        if (_logger.IsError) _logger.Error("Invalid block notification failed during cleanup.", exception);
                    }
                }
            }

            processedBlocks = null;
        }
        return processedBlocks;
    }

    private ProcessingBranch PrepareBranchToProcess(Block suggestedBlock, ProcessingOptions options, CancellationToken token)
    {
        ProcessingBranch processingBranch = PrepareProcessingBranch(suggestedBlock, options);
        try
        {
            _branchBuilder.PrepareBlocksToProcess(suggestedBlock, options, processingBranch, token);
        }
        catch (Exception exception)
        {
            processingBranch.Dispose();
            if (exception is InvalidBlockException) TryDeleteRefusedBranch(suggestedBlock);
            throw;
        }

        return processingBranch;
    }

    private void TryDeleteRefusedBranch(Block suggestedBlock)
    {
        try
        {
            DeleteRefusedBranch(suggestedBlock);
        }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error($"Failed to delete the refused branch of {suggestedBlock.ToString(Block.Format.FullHashAndNumber)}", exception);
        }
    }

    private void DeleteRefusedBranch(Block suggestedBlock)
    {
        if (suggestedBlock.IsPoS() || _blockTree.IsMainChain(suggestedBlock.Header)) return;

        BlockHeader branchRoot = suggestedBlock.Header;
        BlockHeader? forkPoint = _blockTree.FindParentHeader(branchRoot, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
        while (forkPoint is not null && !_blockTree.IsMainChain(forkPoint) && _blockTree.HasBlock(forkPoint.Number, forkPoint.Hash!))
        {
            branchRoot = forkPoint;
            forkPoint = _blockTree.FindParentHeader(branchRoot, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
        }

        if (forkPoint is null || forkPoint.Number < (_blockTree.Head?.Number ?? 0))
        {
            if (_logger.IsDebug) _logger.Debug($"Deleting refused branch from {branchRoot.ToString(BlockHeader.Format.FullHashAndNumber)} to {suggestedBlock.ToString(Block.Format.FullHashAndNumber)}");
            _blockTree.DeleteBranchWithoutBadBlockReport(branchRoot);
        }
    }

    private ProcessingBranch PrepareProcessingBranch(Block suggestedBlock, ProcessingOptions options)
    {
        if (!options.ContainsFlag(ProcessingOptions.IgnoreParentNotOnMainChain))
        {
            return _branchBuilder.PrepareProcessingBranch(suggestedBlock, options);
        }

        // Engine API newPayload processes the block directly on its parent without collecting a branch.
        BlockHeader? parent = suggestedBlock.IsGenesis ? null : _blockTree.FindParentHeader(suggestedBlock.Header, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
        ArrayPoolList<Block> blocks = [with(1)];
        if (!options.ContainsFlag(ProcessingOptions.ForceProcessing)) blocks.Add(suggestedBlock);
        return new ProcessingBranch(parent, blocks);
    }

    public async ValueTask DisposeAsync()
    {
        _stats.NewProcessingStatistics -= OnNewProcessingStatistics;
        _blockTree.NewBestSuggestedBlock -= OnNewBestBlock;
        _blockTree.NewHeadBlock -= OnNewHeadBlock;
        await StopAsync(processRemainingBlocks: false);
    }

    public class Options
    {
        public static Options Default = new();

        public bool StoreReceiptsByDefault { get; set; } = true;

        /// <summary>The logical processors block processing runs on, on an Intel hybrid CPU; see <see cref="PerformanceCores"/>.</summary>
        public ProcessingCores ProcessingCores { get; set; }

        /// <summary>The longest a single block may take to process, in milliseconds; <c>0</c> disables the limit.</summary>
        public int BlockProcessingTimeoutMs { get; set; }

        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;
    }
}
