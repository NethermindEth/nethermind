// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;
using Collections.Pooled;
using Microsoft.Extensions.ObjectPool;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.Core.Eip2930;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Trie;
using SeededRuns = Nethermind.Consensus.Processing.MempoolFootprints.SeededRuns;

namespace Nethermind.Consensus.Processing;

public sealed class BlockCachePreWarmer : IBlockCachePreWarmer, IBlockProcessingProgress
{
    private const int MinTransactionsForReactiveWarming = 3;
    private const ulong AutomaticConcurrencyGasUsedLimit = 15_000_000;
    private const int AutomaticConcurrencyTransactionCountLimit = 128;

    /// <summary>How long a warmup pass spins for the next sender before falling back to sleeping.</summary>
    private static readonly TimeSpan SenderArrivalWindow = TimeSpan.FromMilliseconds(1);

    // One iteration plus the joiner's reserved slot: a limit of one, as the default gives on a single processor,
    // would defer a helper task until its join.
    private static readonly ParallelOptions HelperOptions = new() { MaxDegreeOfParallelism = 2 };

    private readonly int _concurrencyLevel;
    private readonly bool _automaticConcurrency;
    // On a CPU with performance and efficiency cores, which workers run where; null elsewhere.
    private readonly PerformanceCores.PrewarmSplit? _coreSplit;
    // Speculative warming runs in the idle gap alongside RPC, so it is capped below the reactive level to leave cores free.
    private readonly int _speculativeConcurrencyLevel;
    private readonly bool _parallelExecutionBatchRead;
    private readonly ObjectPool<IPrewarmerEnv> _envPool;
    private readonly WarmupQueue _warmupQueue;
    private readonly ISenderRecoveryTracker? _senderRecovery;
    private readonly ILogger _logger;
    private readonly PreBlockCaches _preBlockCaches;
    private readonly NodeStorageCache _nodeStorageCache;
    private readonly bool _parallelExecutionEnabled;
    private readonly BlockCodeCache? _blockCodeCache;
    private readonly bool _handoff;
    // IBlocksConfig.PreWarmInFlightReadAhead; each block applies it through BlockState.ReadsAhead.
    private readonly bool _readAhead;
    private readonly int _readAheadColdReads;
    private BlockFootprints? _footprints;
    // IBlocksConfig.BalFootprintReuse: the mempool runs a block with a block access list may take over.
    private readonly bool _balFootprintReuse;
    private BalFootprints? _balFootprints;
    private ISenderRecoveryProgress? _recovery;

    private const int MaxDiscoveryCandidates = 16;
    private const int MaxDiscoveryRounds = 6;
    /// <summary>
    /// Rounds that ran ready candidates, found nothing new and were not charged because a sender was still pending.
    /// Each one drops the candidates that ran, so it shrinks the set, but it also re-executes them: this keeps the
    /// speculative work bounded at <see cref="MaxDiscoveryRounds"/> plus this many block re-executions. Senders land
    /// within a round or two, so the cap is rarely reached.
    /// </summary>
    private const int MaxUnchargedRounds = 2;
    internal const int MaxDiscoveredCells = 8192;
    // Iterative discovery is substantially costlier than ordinary warmup; reserve it for exceptional transactions.
    private const ulong StorageDiscoveryGasThreshold = 10_000_000;
    // How many idle passes may try to warm one predicted slot's system hints before the slot is left cold.
    internal const int MaxSystemWarmAttempts = 3;

    private static readonly IComparer<StorageCell> _cellAddressComparer =
        Comparer<StorageCell>.Create(static (left, right) => left.Address.CompareTo(right.Address));

    private int _mainThreadTxIndex = -1;
    internal int MainThreadTxIndex => Volatile.Read(ref _mainThreadTxIndex);
    int IBlockProcessingProgress.MainThreadTxIndex => MainThreadTxIndex;

    // A session is always stopped (under _speculativeLock) before the reactive path touches the shared caches: waited
    // for while it is in a pass, left to end on its own between passes, since it then writes nothing further.
    private readonly Lock _speculativeLock = new();
    private CancellationTokenSource? _speculativeCts;
    private Task _speculativeTask = Task.CompletedTask;
    private long _speculativeGeneration = long.MinValue;
    // 1 while the session is in a pass: set with a full fence before each look at its token, cleared once the pass ends.
    private int _speculativePassActive;
    // Whether the current session was already stopped without a wait: a block stops it at scope open and again when its
    // pre-warming starts, and the metric counts sessions, not stops.
    private bool _speculativeStoppedWithoutWaiting;

    // Non-null writes come only from the speculative loop; every other writer nulls it after stopping that loop, which
    // is what makes the marker and its shared tx-hash set safe to read without further sync: a loop found between passes
    // published them before it cleared its pass flag, and writes nothing more.
    private WarmMarker? _warmMarker;

    private readonly PooledSet<Hash256> _warmedTxHashes = [];

    public BlockCachePreWarmer(
        PrewarmerEnvFactory envFactory,
        IBlocksConfig blocksConfig,
        NodeStorageCache nodeStorageCache,
        PreBlockCaches preBlockCaches,
        ILogManager logManager,
        ISenderRecoveryTracker? senderRecovery = null,
        BlockCodeCache? blockCodeCache = null
    ) : this(
        new ReadOnlyTxProcessingEnvPooledObjectPolicy(envFactory, preBlockCaches),
        Environment.ProcessorCount * 2,
        blocksConfig.PreWarmStateConcurrency,
        blocksConfig.ParallelExecutionBatchRead,
        nodeStorageCache,
        preBlockCaches,
        logManager,
        blocksConfig.MempoolPreWarmConcurrency,
        senderRecovery,
        handoff: envFactory.RecordsFootprints,
        readAhead: blocksConfig.PreWarmInFlightReadAhead,
        readAheadColdReads: blocksConfig.PreWarmInFlightReadAheadColdReads)
    {
        _parallelExecutionEnabled = blocksConfig.ParallelExecution;
        _balFootprintReuse = blocksConfig.BalFootprintReuse && blocksConfig.ParallelExecution;
        _blockCodeCache = blockCodeCache;
        // Under All nothing is pinned, and the near workers are sized around where the processing thread is pinned.
        _coreSplit = blocksConfig.PreWarmCoreSplit ? PerformanceCores.PrewarmFor(blocksConfig.ProcessingCores) : null;
    }

    internal BlockCachePreWarmer(
        IPooledObjectPolicy<IPrewarmerEnv> poolPolicy,
        int minPoolSize,
        int concurrency,
        bool parallelExecutionBatchRead,
        NodeStorageCache nodeStorageCache,
        PreBlockCaches preBlockCaches,
        ILogManager logManager,
        int speculativeConcurrency = 0,
        ISenderRecoveryTracker? senderRecovery = null,
        bool handoff = false,
        bool readAhead = false,
        int readAheadColdReads = DefaultReadAheadColdReads)
    {
        _senderRecovery = senderRecovery;
        _handoff = handoff;
        _readAhead = readAhead;
        _readAheadColdReads = Math.Max(0, readAheadColdReads);
        _automaticConcurrency = concurrency == 0;
        _concurrencyLevel = concurrency == 0 ? Environment.ProcessorCount - 1 : concurrency;
        _speculativeConcurrencyLevel = speculativeConcurrency == 0 ? Math.Max(1, _concurrencyLevel / 2) : speculativeConcurrency;
        _parallelExecutionBatchRead = parallelExecutionBatchRead;
        // Nested warming operations can retain an environment while their helpers rent others,
        // so keep enough environments for all three kinds of warmer even with a shared thread budget.
        _envPool = new DefaultObjectPoolProvider { MaximumRetained = Math.Max(minPoolSize, _concurrencyLevel * 3 + 1) }.Create(poolPolicy);
        _logger = logManager.GetClassLogger<BlockCachePreWarmer>();
        _preBlockCaches = preBlockCaches;
        _nodeStorageCache = nodeStorageCache;
        _warmupQueue = new WarmupQueue(this);
        // A consumer scope and a speculative pass never overlap: the session is stopped the moment a consumer opens.
        _preBlockCaches.ConsumerScopeOpened += StopSpeculative;
    }

    public IDisposable? PreWarmCaches(Block suggestedBlock, BlockHeader? parent, IReleaseSpec spec, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _footprints, null);
        Volatile.Write(ref _balFootprints, null);
        Volatile.Write(ref _recovery, null);
        // Join ahead of the gate: the session's spec comes from a synthetic next-block header, so it can enable warming
        // for a spec this block disables (a fork boundary), and no pass may run into execution.
        if (_preBlockCaches is null)
        {
            CancelAndJoinSpeculative();
            return null;
        }

        bool carried;
        lock (_speculativeLock)
        {
            StopSpeculativeLocked();
            // A spec that disables warming still needs the keep-or-clear decision: stopping keeps a session from writing
            // further, but the caches describe the state they were filled from, which need not be this block's parent.
            carried = _preBlockCaches.PrepareFor(parent?.StateRoot, _logger);
        }

        bool skipReactiveWarming = !ShouldPreWarm(spec) || ShouldSkipReactiveWarming(suggestedBlock, spec);
        // The marker's tx set only means anything while the entries it describes are still in the caches.
        WarmMarker? marker = TryConsumeWarmMarker(suggestedBlock.ParentHash, spec);
        if (_balFootprintReuse) Volatile.Write(ref _balFootprints, AdaptForBalReuse(marker?.Footprints, suggestedBlock, spec));
        ISet<Hash256>? speculativelyWarmed = carried ? marker?.WarmedTxHashes : null;
        if (speculativelyWarmed is not null)
        {
            // Handoff taken: the RLP cache holds the session's nodes for this parent, so keep RLP caching on for execution.
            _nodeStorageCache.Enabled = true;
        }
        else
        {
            _nodeStorageCache.ClearCaches();
            // Without a handoff or a reactive pass, leave RLP caching disabled for execution.
            if (skipReactiveWarming) return null;
            _nodeStorageCache.Enabled = true;
        }

        if (skipReactiveWarming) return null;
        return WarmCaches(suggestedBlock, parent, spec, speculativelyWarmed, marker?.Footprints, cancellationToken);
    }

    /// <param name="recorded">The footprints the mempool pass recorded on the parent; they hold whether or not the caches carried over.</param>
    private IDisposable? WarmCaches(Block suggestedBlock, BlockHeader? parent, IReleaseSpec spec, ISet<Hash256>? speculativelyWarmed,
        MempoolFootprints? recorded, CancellationToken cancellationToken)
    {
        if (parent is null || _concurrencyLevel <= 1 || cancellationToken.IsCancellationRequested) return null;

        int executionConcurrency = GetExecutionConcurrency(
            _concurrencyLevel,
            _automaticConcurrency,
            suggestedBlock.GasUsed,
            suggestedBlock.Transactions.Length,
            spec.BlockLevelAccessListsEnabled);

        // Asked once, up front: a recovery that ends before the block is done is still the one every wait below rests on.
        ISenderRecoveryProgress? recovery = _senderRecovery?.GetInFlight(suggestedBlock.Transactions);
        PrewarmingSession session = new(cancellationToken, _logger);
        try
        {
            CancellationToken token = session.Token;
            BlockFootprints? footprints = _handoff && BlockFootprints.AppliesTo(suggestedBlock, spec) ? new BlockFootprints(suggestedBlock) : null;
            // Transactions the mempool pass warmed run again unless a footprint it recorded holds in the block; those are
            // stored on the session alongside the warms. Where the caches did not carry over they run again to refill
            // them, and a footprint they record replaces the seeded one.
            bool seeds = footprints is not null && recorded is { Count: > 0 };
            (BlockState blockState, ParallelOptions parallelOptions, AddressWarmer addressWarmer) = PrepareWarm(
                suggestedBlock, spec, footprints is null ? speculativelyWarmed : null, recovery, executionConcurrency, token, warmSystemAccessLists: true,
                warmCalldataAddresses: true, handColdChainsToDiscovery: true, readAhead: _readAhead);
            Volatile.Write(ref _recovery, recovery);
            if (footprints is not null)
            {
                blockState.Footprints = footprints;
                if (speculativelyWarmed is not null)
                    blockState.Seeded = recorded?.ForSeeding(footprints, suggestedBlock.Header, spec);
                Volatile.Write(ref _footprints, footprints);
            }
            // A block access list already enumerates the block's reads; discovery adds nothing.
            List<(int Index, Transaction Tx)>? discoveryCandidates = addressWarmer.HasBal
                ? null
                : SelectDiscoveryCandidates(suggestedBlock, speculativelyWarmed);
            blockState.UpFrontDiscovery = discoveryCandidates;
            if (!addressWarmer.HasBal)
            {
                // The sender and recipient fan-out is held until the transaction workers are queued, so they take the
                // worker budget ahead of it; the coinbase, withdrawals and system access lists are warmed at once.
                addressWarmer.HoldFanOut();
                blockState.FanOutAfterWorkers = addressWarmer;
            }
            ReadAhead? readAhead = blockState.ReadsAhead ? new ReadAhead(this, blockState, _readAheadColdReads) : null;
            session.Start(() =>
            {
                // The coordinator owns the caller slot; all nested fan-outs share the remaining workers.
                using ParallelUnbalancedWork.WorkerScope workerScope = ParallelUnbalancedWork.BeginLimitedWorkerScope(executionConcurrency);
                using ParallelUnbalancedWork.BackgroundWork? seedWork = seeds
                    ? ParallelUnbalancedWork.BackgroundFor(0, 1, HelperOptions, _ =>
                    {
                        SeedWhereEmpty(recorded!, suggestedBlock, spec, footprints!, token);
                        // Drain on the seeding helper. Parking here would take the only helper at concurrency two.
                        if (!footprints!.HasWork || !blockState.TryClaimDrain()) return;
                        try
                        {
                            RefreshInvalidated(blockState, footprints, token, waitForWork: false);
                        }
                        finally
                        {
                            if (blockState.ReleaseDrain()) StartRefreshing(blockState);
                        }
                    })
                    : null;
                using ParallelUnbalancedWork.BackgroundWork addressWork = ParallelUnbalancedWork.BackgroundFor(
                    0, 1, HelperOptions, _ => ((IThreadPoolWorkItem)addressWarmer).Execute());
                using ParallelUnbalancedWork.BackgroundWork? discoveryWork = discoveryCandidates is null ? null
                    : ParallelUnbalancedWork.BackgroundFor(0, 1, HelperOptions, _ =>
                    {
                        try
                        {
                            DiscoverAndWarmStorageSafely(discoveryCandidates, suggestedBlock, spec, recovery, token, footprints: footprints,
                                readAhead: blockState.ReadsAhead);
                        }
                        finally
                        {
                            blockState.UpFrontDiscoveryEnded = true;
                        }
                    });
                try
                {
                    BeforeTransactionWorkers?.Invoke();
                    PreWarmCachesParallel(blockState, suggestedBlock, parallelOptions, addressWarmer,
                        suggestedBlock is BlockToProduce, suggestedBlock.Transactions.Length, token, addressWork);
                    BeforeSeedingJoin?.Invoke();
                    // The seeding belongs to the warm pass: a refresh worker that ends with the pass must have seen every
                    // invalidation a seed causes.
                    seedWork?.WaitForCompletion();
                    if (footprints is not null)
                    {
                        footprints.EndWarmPass();
                        // A block whose workers never ran out of jobs starts its refresh worker here.
                        StartRefreshing(blockState);
                    }

                    discoveryWork?.WaitForCompletion();
                }
                finally
                {
                    // A fan-out held for the transaction workers is let go before the address warmer is joined, however the
                    // pass left the try.
                    addressWarmer.ReleaseFanOut();
                    try
                    {
                        // Every warm has returned, so nothing queues behind this: the session must not end with discovery still writing.
                        blockState.JoinDiscoveryHandOffs();
                    }
                    finally
                    {
                        blockState.JoinRefreshing();
                    }
                }
            }, readAhead is null ? addressWarmer : new ReadAheadResources(readAhead, addressWarmer),
                footprints is null ? null : footprints.StopWaitingForBlockProcessing);
            // Only once the session owns it: the session's end is what closes it and joins its runs.
            if (readAhead is not null) _preBlockCaches!.ColdReadObserver = readAhead;
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void SeedWhereEmpty(MempoolFootprints recorded, Block block, IReleaseSpec spec, BlockFootprints footprints, CancellationToken token)
    {
        BeforeSeeding?.Invoke();
        try
        {
            // A run taken over has its writes hinted from here, so its replay finds most of their trie paths already queued.
            Blockchain.Metrics.PrewarmMempoolRunsStored += recorded.SeedWhereEmpty(block, spec, footprints, this, token, _preBlockCaches.MainScope);
        }
        catch (Exception ex)
        {
            _logger.DebugError($"Error taking the mempool footprints for block {block.Number}", ex);
        }

        Seeded?.Invoke();
    }

    /// <summary>Test hook on the seeding thread before it stores any mempool runs.</summary>
    internal Action? BeforeSeeding { get; set; }

    /// <summary>For tests: runs on the thread that took the mempool pass's runs over, once it has stored them.</summary>
    internal Action? Seeded { get; set; }

    /// <summary>For tests: runs before the seeding helper returns or the refresh worker waits.</summary>
    internal Action<bool>? RefreshIdle { get; set; }

    /// <summary>For tests: runs on a block's warm pass before it groups the transactions and starts their workers.</summary>
    internal Action? BeforeTransactionWorkers { get; set; }

    /// <summary>For tests: runs on a block's warm pass once it has grouped the transactions, before it starts their workers.</summary>
    internal Action? AfterTransactionGrouping { get; set; }

    /// <summary>For tests: runs on a block's warm pass once its transaction workers have returned, before it joins the seeding.</summary>
    internal Action? BeforeSeedingJoin { get; set; }

    private void DiscoverAndWarmStorageSafely(List<(int Index, Transaction Tx)> candidates, Block block, IReleaseSpec spec, ISenderRecoveryProgress? recovery,
        CancellationToken cancellationToken, StrongBox<int>? sharedCells = null, BlockFootprints? footprints = null, bool readAhead = false, bool inFlight = false)
    {
        try
        {
            DiscoverAndWarmStorage(candidates, block, spec, recovery, cancellationToken, sharedCells, footprints, readAhead, inFlight);
        }
        catch (Exception ex)
        {
            _logger.DebugWarn($"Error discovering storage reads for block {block.Number}. {ex}");
        }
    }

    /// <summary>Backing-store slot reads after which a warm hands its transaction to storage discovery.</summary>
    internal const int ColdReadsBeforeDiscovery = 24;

    /// <summary>How many warms handed their transaction to discovery; for tests.</summary>
    internal int DiscoveryHandOffCount => Volatile.Read(ref _discoveryHandOffs);
    private int _discoveryHandOffs;

    /// <summary>Starts storage discovery for one transaction whose warm is caught in a chain of cold reads.</summary>
    /// <remarks>
    /// A transaction in the block's up-front discovery is left to it. A block hands off at most
    /// <see cref="MaxDiscoveryCandidates"/> transactions, and its hand-offs share one budget of
    /// <see cref="MaxDiscoveredCells"/> cells, the limits the up-front discovery has.
    /// </remarks>
    private void HandToDiscovery(int txIndex, Transaction tx, BlockState blockState)
    {
        CancellationToken token = blockState.Token;
        bool readAhead = blockState.ReadsAhead;
        if (IsPastDiscovery(txIndex, readAhead) || token.IsCancellationRequested || tx.SenderAddress is null || !blockState.HandsColdChainsToDiscovery
            || blockState.IsDiscoveredUpFront(txIndex) || !blockState.TryClaimDiscoveryHandOff())
        {
            return;
        }

        Interlocked.Increment(ref _discoveryHandOffs);
        Block block = blockState.Block;
        IReleaseSpec spec = blockState.Spec;
        StrongBox<int> cells = blockState.HandOffCells;
        BlockFootprints? footprints = blockState.Footprints;
        blockState.AddDiscoveryHandOff(ParallelUnbalancedWork.BackgroundFor(0, 1, HelperOptions,
            _ => DiscoverAndWarmStorageSafely([(txIndex, tx)], block, spec, null, token, cells, footprints, readAhead)));
    }

    /// <summary>
    /// Whether block processing has gone past the point where discovering the reads of the transaction at
    /// <paramref name="txIndex"/> still helps it: started it, or in a block that reads ahead of it (see
    /// <see cref="BlockState.ReadsAhead"/>), finished it.
    /// </summary>
    private bool IsPastDiscovery(int txIndex, bool readAhead) => IsPastDiscovery(txIndex, MainThreadTxIndex, readAhead);

    private static bool IsPastDiscovery(int txIndex, int mainThreadTxIndex, bool readAhead) =>
        readAhead ? mainThreadTxIndex > txIndex : mainThreadTxIndex >= txIndex;

    /// <summary>The default of <see cref="IBlocksConfig.PreWarmInFlightReadAheadColdReads"/>.</summary>
    internal const int DefaultReadAheadColdReads = 32;

    /// <summary>How many in-flight read-aheads block processing started; for tests.</summary>
    internal int ReadAheadsStarted => Volatile.Read(ref _readAheadsStarted);
    private int _readAheadsStarted;

    /// <summary>How many in-flight read-aheads of the current block are running; for tests.</summary>
    internal int ReadAheadsRunning => (_preBlockCaches?.ColdReadObserver as ReadAhead)?.Running ?? 0;

    /// <summary>
    /// Starts storage discovery for the transaction block processing is executing once it has made enough reads past the
    /// pre-block caches, so the reads of the chain the transaction is walking are found, and read side by side, while
    /// block processing still walks it one read at a time.
    /// </summary>
    /// <remarks>
    /// Counts only the reads of the block's transactions, which block processing makes on its own thread, in order, so
    /// its counting needs no synchronisation: a block whose transactions run in parallel has an access list and does not
    /// read ahead (see <see cref="BlockState.ReadsAhead"/>). <see cref="Start"/> still tolerates two callers reaching
    /// the threshold together, and starts one run per transaction. The block's token is cancelled once the transactions
    /// are executed; the reads that follow, of the work that finalises the block, may run on other threads and belong to
    /// no transaction, so they are not counted. Its runs are discovery hand-offs: they share the block's hand-off cap and
    /// cell budget, put only values read at the parent state into the caches, and record no footprint. The session's end
    /// closes it after cancelling the block's token, and joins every run it started; none starts after that.
    /// </remarks>
    private sealed class ReadAhead(BlockCachePreWarmer preWarmer, BlockState blockState, int coldReads) : IConsumerColdReadObserver
    {
        private readonly int _threshold = Math.Max(1, coldReads);
        private readonly CancellationToken _token = blockState.Token;
        private readonly Lock _gate = new();
        private readonly List<ParallelUnbalancedWork.BackgroundWork> _runs = [];
        private bool _closed;
        private int _countedIndex = -1;
        private int _count;
        private int _startedIndex = -1;
        private int _running;

        public int Running => Volatile.Read(ref _running);

        public void OnColdRead()
        {
            // Written by block processing's thread, so read as it is; a read on another thread is turned away by the token.
            int index = preWarmer._mainThreadTxIndex;
            if (index < 0 || _token.IsCancellationRequested) return;
            if (index != _countedIndex)
            {
                _countedIndex = index;
                _count = 0;
            }

            int count = ++_count;
            if (count == _threshold) Start(index);
            else if (count > _threshold && index == _startedIndex) Blockchain.Metrics.PrewarmInFlightLateMisses++;
        }

        private void Start(int index)
        {
            try
            {
                Transaction[] transactions = blockState.Block.Transactions;
                if ((uint)index >= (uint)transactions.Length) return;
                Transaction tx = transactions[index];
                CancellationToken token = _token;
                // A transaction the block's up-front discovery is still on is left to it.
                if (tx.SenderAddress is null || token.IsCancellationRequested
                    || (blockState.IsDiscoveredUpFront(index) && !blockState.UpFrontDiscoveryEnded))
                {
                    return;
                }

                lock (_gate)
                {
                    // One run per transaction, even if reads on two threads both reached the threshold; the hand-off
                    // is claimed only for the run that starts.
                    if (_closed || index == _startedIndex || !blockState.TryClaimDiscoveryHandOff()) return;
                    Interlocked.Increment(ref _running);
                    try
                    {
                        _runs.Add(ParallelUnbalancedWork.BackgroundFor(0, 1, HelperOptions, _ => Run(index, tx, token)));
                    }
                    catch
                    {
                        Interlocked.Decrement(ref _running);
                        throw;
                    }

                    _startedIndex = index;
                }

                Interlocked.Increment(ref preWarmer._readAheadsStarted);
                Blockchain.Metrics.PrewarmInFlightStarted++;
            }
            catch (Exception ex)
            {
                // Called inside a read of block processing, which must not fail on it.
                preWarmer._logger.DebugError($"Error starting the read-ahead of tx[{index}] of block {blockState.Block.Number}", ex);
            }
        }

        private void Run(int index, Transaction tx, CancellationToken token)
        {
            try
            {
                preWarmer.DiscoverAndWarmStorageSafely([(index, tx)], blockState.Block, blockState.Spec, null, token,
                    blockState.HandOffCells, blockState.Footprints, blockState.ReadsAhead, inFlight: true);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        /// <summary>Stops taking block processing's reads and joins the runs; for the session's end, once its token is cancelled.</summary>
        public void Close()
        {
            preWarmer._preBlockCaches.ClearColdReadObserver(this);
            lock (_gate) _closed = true;
            foreach (ParallelUnbalancedWork.BackgroundWork run in _runs)
            {
                try
                {
                    // Abandons a run not started yet and waits for one running.
                    run.Dispose();
                }
                catch (Exception ex)
                {
                    preWarmer._logger.DebugError("Error joining a read-ahead", ex);
                }
            }

            _runs.Clear();
            // A run abandoned before it started never counted itself out.
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>A session's resources when it has a read-ahead: the read-ahead is closed before the address warmer goes.</summary>
    private sealed class ReadAheadResources(ReadAhead readAhead, AddressWarmer addressWarmer) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                readAhead.Close();
            }
            finally
            {
                addressWarmer.Dispose();
            }
        }
    }

    /// <summary>Whether the up-front discovery may select <paramref name="tx"/>; it takes at most <see cref="MaxDiscoveryCandidates"/>.</summary>
    private static bool IsUpFrontDiscoveryCandidate(Transaction tx) => tx.GasLimit > StorageDiscoveryGasThreshold && tx.To is not null;

    internal static List<(int Index, Transaction Tx)>? SelectDiscoveryCandidates(Block block, ISet<Hash256>? speculativelyWarmed)
    {
        List<(int Index, Transaction Tx)>? candidates = null;

        Transaction[] transactions = block.Transactions;
        for (int i = 0; i < transactions.Length; i++)
        {
            Transaction tx = transactions[i];
            // Deliberately not filtered on the sender: selection runs while recovery is still in flight, and
            // dropping a heavy transaction here would switch discovery off for it for the whole block.
            if (!IsUpFrontDiscoveryCandidate(tx)) continue;
            if (speculativelyWarmed is not null && tx.Hash is Hash256 hash && speculativelyWarmed.Contains(hash)) continue;

            (candidates ??= [with(MaxDiscoveryCandidates)]).Add((i, tx));
            if (candidates.Count == MaxDiscoveryCandidates) break;
        }

        return candidates;
    }

    /// <param name="sharedCells">Cells left in a budget this discovery shares with others; it stops once the budget is spent.</param>
    /// <param name="footprints">
    /// The block's footprints: with <paramref name="readAhead"/>, each run is seeded with the values the block's earlier
    /// transactions leave the cells the candidate read, executed or as their footprints predict; none without them.
    /// </param>
    /// <param name="readAhead">
    /// Whether the block reads ahead of block processing (see <see cref="BlockState.ReadsAhead"/>): a candidate block
    /// processing is executing is still discovered, a run stops once block processing has finished its transaction, and a
    /// run that reverts with every placeholder is repeated with zero.
    /// </param>
    /// <param name="inFlight">
    /// Whether this is the read-ahead of the transaction block processing is executing, its only candidate: for the metrics,
    /// and its warm stops once block processing has finished that transaction.
    /// </param>
    internal void DiscoverAndWarmStorage(List<(int Index, Transaction Tx)> candidates, Block block, IReleaseSpec spec, ISenderRecoveryProgress? recovery,
        CancellationToken cancellationToken, StrongBox<int>? sharedCells = null, BlockFootprints? footprints = null, bool readAhead = false,
        bool inFlight = false)
    {
        if (cancellationToken.IsCancellationRequested) return;

        using PooledSet<StorageCell> allDiscoveredCells = [];
        using PooledSet<StorageCell> roundCells = [];
        Lock roundCellsLock = new();
        // Copy: candidate lists are round-local state from here on.
        List<(int Index, Transaction Tx)> currentCandidates = [.. candidates];
        List<(int Index, Transaction Tx)> nextRoundCandidates = [with(candidates.Count)];
        List<(int Index, Transaction Tx)> admitted = [with(candidates.Count)];
        List<(int Index, Transaction Tx)> deferred = [with(candidates.Count)];
        int uncharged = 0;
        // Per candidate, kept across rounds; created between rounds, so a round only reads the dictionary.
        Dictionary<int, CellSeeds>? seeds = readAhead && footprints is not null ? new(candidates.Count) : null;
        // A read-ahead's warm stops, as its runs do, once block processing has finished its transaction.
        int warmedFor = inFlight && candidates.Count > 0 ? candidates[0].Index : int.MaxValue;

        for (int round = 0; round < MaxDiscoveryRounds && currentCandidates.Count > 0; round++)
        {
            roundCells.Clear();
            nextRoundCandidates.Clear();
            admitted.Clear();
            deferred.Clear();
            SplitByRoundGasBudget(currentCandidates, block.GasLimit, admitted, deferred);
            if (admitted.Count == 0) return;

            // A candidate still without a sender does not join the round: waiting for it inside the fan-out would
            // hold every cell the others found back from warming until it landed. It waits the round out as a
            // survivor, and only when no candidate is ready at all does the round wait for the first sender, on
            // this thread and off the depth budget.
            int awaiting = DeferUnrecovered(admitted, nextRoundCandidates);
            if (admitted.Count == 0)
            {
                (int Index, Transaction Tx) first = nextRoundCandidates[0];
                if (!WaitForSender(first, recovery, readAhead, cancellationToken))
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    // Reached by the main thread, or left without a sender for good: out, with everything else the
                    // main thread has reached, so the wait is never repeated for the same candidate.
                    DropUnwarmable(currentCandidates, first.Index, readAhead);
                }

                round--;
                continue;
            }

            int cellBudget = MaxDiscoveredCells - allDiscoveredCells.Count;
            if (sharedCells is not null) cellBudget = Math.Min(cellBudget, Volatile.Read(ref sharedCells.Value));
            if (cellBudget <= 0) return;
            // A shared budget is charged as cells are captured, so concurrent discoveries can't overrun it together.
            StrongBox<int> remainingCaptureCells = sharedCells ?? new StrongBox<int>(cellBudget);
            if (seeds is not null)
            {
                foreach ((int index, Transaction _) in admitted)
                {
                    // Created only in the first round the candidate is admitted to.
                    ref CellSeeds? candidateSeeds = ref CollectionsMarshal.GetValueRefOrAddDefault(seeds, index, out _);
                    candidateSeeds ??= new CellSeeds();
                }
            }

            DiscoveryRound roundState = new(block, spec, cellBudget, remainingCaptureCells, roundCells, roundCellsLock, nextRoundCandidates, cancellationToken)
            {
                ReadsAhead = readAhead,
                Footprints = seeds is null ? null : footprints,
                Seeds = seeds
            };
            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = Math.Min(_concurrencyLevel, admitted.Count),
                CancellationToken = cancellationToken
            };

            try
            {
                ParallelUnbalancedWork.For(0, admitted.Count, parallelOptions, i =>
                    DiscoverTransactionStorageReads(admitted[i], roundState));
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Two read-aheads can run their rounds at once, so the counters are updated atomically.
            if (inFlight) Interlocked.Increment(ref Blockchain.Metrics.PrewarmInFlightRounds);
            int capturedCount = roundCells.Count;
            roundCells.ExceptWith(allDiscoveredCells);
            // Cells an earlier round already found were charged again by this round's captures.
            int rediscovered = capturedCount - roundCells.Count;
            if (rediscovered > 0) Interlocked.Add(ref remainingCaptureCells.Value, rediscovered);
            if (cancellationToken.IsCancellationRequested) return;

            int productive = nextRoundCandidates.Count - awaiting;
            if (roundCells.Count > 0)
            {
                allDiscoveredCells.UnionWith(roundCells);
                if (!WarmDiscoveredStorage(block.Header, roundCells, cancellationToken, out int readCells, warmedFor)) return;
                if (inFlight) Interlocked.Add(ref Blockchain.Metrics.PrewarmInFlightCells, readCells);
                // An exhausted shared budget ends discovery at the next round's budget check.
                if (allDiscoveredCells.Count >= MaxDiscoveredCells) return;
            }
            // A candidate that learned seeds runs again on them even if it found no new cell.
            else if (!roundState.Seeded && awaiting == 0 && (deferred.Count == 0 || productive == admitted.Count))
            {
                // No progress and no budget freed for the deferred — the next round would repeat this one.
                return;
            }
            else if (!roundState.Seeded && awaiting > 0)
            {
                // The candidates that ran would only repeat themselves; the ones still waiting for a sender go on,
                // and the round is not charged to the depth budget they have not used yet - up to MaxUnchargedRounds
                // times, since unlike the wait above this round did execute.
                nextRoundCandidates.RemoveRange(awaiting, productive);
                if (uncharged++ < MaxUnchargedRounds) round--;
            }

            // Survivors: productive candidates plus the ones this round's budget deferred, back in block order.
            nextRoundCandidates.AddRange(deferred);
            nextRoundCandidates.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            (currentCandidates, nextRoundCandidates) = (nextRoundCandidates, currentCandidates);
        }
    }

    /// <summary>Splits candidates into the greedy first-fit set (in block order) whose declared gas fits one block re-execution, and the deferred rest.</summary>
    /// <remarks>
    /// Declared limits are unvalidated under SkipValidation and placeholder values can steer execution into
    /// paths real execution never takes, so each round's speculative work is capped at re-executing the block
    /// once. Splitting anew each round is deterministic and lets budget freed by dropped candidates be
    /// reclaimed by deferred ones. A persistently productive low-index candidate keeps its admission every
    /// round, deferring later ones for the whole discovery window — deliberate: finishing one read chain
    /// beats time-slicing several.
    /// </remarks>
    internal static void SplitByRoundGasBudget(
        List<(int Index, Transaction Tx)> candidates,
        ulong blockGasLimit,
        List<(int Index, Transaction Tx)> admitted,
        List<(int Index, Transaction Tx)> deferred)
    {
        long remaining = (long)Math.Min(blockGasLimit, (ulong)long.MaxValue);
        foreach ((int Index, Transaction Tx) candidate in candidates)
        {
            long cost = (long)Math.Min(candidate.Tx.GasLimit, (ulong)long.MaxValue);
            if (cost <= remaining)
            {
                remaining -= cost;
                admitted.Add(candidate);
            }
            else
            {
                deferred.Add(candidate);
            }
        }
    }

    /// <summary>
    /// Moves the candidates still without a sender from <paramref name="admitted"/> to <paramref name="nextRound"/>,
    /// both kept in block order; returns how many moved.
    /// </summary>
    private static int DeferUnrecovered(List<(int Index, Transaction Tx)> admitted, List<(int Index, Transaction Tx)> nextRound)
    {
        int kept = 0;
        for (int i = 0; i < admitted.Count; i++)
        {
            (int Index, Transaction Tx) candidate = admitted[i];
            if (candidate.Tx.SenderAddress is null) nextRound.Add(candidate);
            else admitted[kept++] = candidate;
        }

        int moved = admitted.Count - kept;
        admitted.RemoveRange(kept, moved);
        return moved;
    }

    /// <summary>
    /// Removes the candidate at <paramref name="index"/> and every candidate block processing is past (see
    /// <see cref="IsPastDiscovery(int, bool)"/>); discovering their reads would only contend with it.
    /// </summary>
    private void DropUnwarmable(List<(int Index, Transaction Tx)> candidates, int index, bool readAhead)
    {
        int mainThreadTxIndex = MainThreadTxIndex;
        int kept = 0;
        for (int i = 0; i < candidates.Count; i++)
        {
            (int Index, Transaction Tx) candidate = candidates[i];
            if (!IsPastDiscovery(candidate.Index, mainThreadTxIndex, readAhead) && candidate.Index != index) candidates[kept++] = candidate;
        }

        candidates.RemoveRange(kept, candidates.Count - kept);
    }

    /// <summary>Shared state of one discovery round.</summary>
    private sealed class DiscoveryRound(
        Block block,
        IReleaseSpec spec,
        int cellBudget,
        StrongBox<int> remainingCaptureCells,
        PooledSet<StorageCell> cells,
        Lock cellsLock,
        List<(int Index, Transaction Tx)> nextRoundCandidates,
        CancellationToken cancellationToken)
    {
        public readonly Block Block = block;
        public readonly IReleaseSpec Spec = spec;
        public readonly int CellBudget = cellBudget;
        public readonly StrongBox<int> RemainingCaptureCells = remainingCaptureCells;
        public readonly PooledSet<StorageCell> Cells = cells;
        public readonly Lock CellsLock = cellsLock;
        public readonly List<(int Index, Transaction Tx)> NextRoundCandidates = nextRoundCandidates;
        public readonly CancellationToken CancellationToken = cancellationToken;
        public readonly CancellationTxTracer Tracer = new(NullTxTracer.Instance, cancellationToken);

        /// <summary>Whether the block reads ahead of block processing; see <see cref="BlockState.ReadsAhead"/>.</summary>
        public bool ReadsAhead { get; init; }

        /// <summary>Where the seeds are looked up; null when the runs are not seeded.</summary>
        public BlockFootprints? Footprints { get; init; }

        /// <summary>The seeds of each candidate; only read during a round.</summary>
        public Dictionary<int, CellSeeds>? Seeds { get; init; }

        /// <summary>Whether a candidate learned a seed this round; written under <see cref="CellsLock"/>.</summary>
        public bool Seeded { get; set; }
    }

    /// <summary>
    /// The values the block's earlier transactions leave cells a discovery candidate read, set in each of its runs' own
    /// world state, so a transaction that reads what an earlier one writes discovers the reads that follow from it.
    /// </summary>
    /// <remarks>
    /// A run is seeded in its env's world-state layer and committed without roots: nothing reaches the scope it was built
    /// on, so the caches only ever see what the run reads at the parent state. A seed can be wrong (a footprint's
    /// prediction, or a write block processing has reported but the footprints have not taken yet); that costs the run's
    /// precision, not its safety. Used by one run at a time.
    /// </remarks>
    internal sealed class CellSeeds
    {
        /// <summary>The most cells a candidate's runs look up seeds for.</summary>
        internal const int MaxLookups = 4096;

        private readonly HashSet<StorageCell> _lookedUp = [];

        public Dictionary<StorageCell, UInt256> Values { get; } = [];

        /// <summary>Looks up the seeds of the cells <paramref name="capture"/> read; whether any was found.</summary>
        public bool Learn(PreBlockCaches.StorageReadCapture capture, BlockFootprints footprints, int position)
        {
            bool learned = Learn(capture.Cells, footprints, position);
            if (capture.Reads is { } reads) learned |= Learn(reads, footprints, position);
            return learned;
        }

        private bool Learn(PooledSet<StorageCell> cells, BlockFootprints footprints, int position)
        {
            bool learned = false;
            foreach (StorageCell cell in cells)
            {
                if (_lookedUp.Count >= MaxLookups) break;
                if (!_lookedUp.Add(cell)) continue;
                if (footprints.ValueBefore(in cell, position) is not { } value) continue;
                Values[cell] = value;
                learned = true;
            }

            return learned;
        }

        /// <summary>Sets the seeds in <paramref name="worldState"/>'s own layer and commits them there, without roots.</summary>
        public void Apply(IWorldState worldState, IReleaseSpec spec)
        {
            foreach ((StorageCell cell, UInt256 value) in Values)
            {
                // A seed of an account the parent state lacks has nothing to belong to; the run reads it as it is.
                if (worldState.AccountExists(cell.Address)) worldState.Set(in cell, in value);
            }

            worldState.Commit(spec, NullStateTracer.Instance, commitRoots: false);
        }
    }

    /// <summary>
    /// Waits for a candidate's sender; <c>false</c> once it will not land in time: block processing is past the candidate
    /// (see <see cref="IsPastDiscovery(int, bool)"/>), the recovery finished without it, or the block is done.
    /// </summary>
    /// <remarks>
    /// Inside the spin window the sender is re-read only when the recovery's count has moved; past it the wait is on
    /// the recovery's completion, which pulses it awake, and every wake re-reads. Only the discovery thread waits
    /// here, between rounds, so the spin window costs one core for a millisecond at most.
    /// </remarks>
    private bool WaitForSender((int Index, Transaction Tx) candidate, ISenderRecoveryProgress? recovery, bool readAhead, CancellationToken cancellationToken)
    {
        Transaction tx = candidate.Tx;
        // Nothing in flight: the sender is final.
        if (recovery is null) return tx.SenderAddress is not null;

        int seen = -1;
        long start = Stopwatch.GetTimestamp();
        SpinWait spinner = default;
        while (!cancellationToken.IsCancellationRequested && !IsPastDiscovery(candidate.Index, readAhead))
        {
            bool completed = recovery.IsCompleted;
            int recovered = recovery.Recovered;
            if (recovered != seen || completed)
            {
                seen = recovered;
                if (tx.SenderAddress is not null) return true;
                if (completed) return false;
            }

            if (Stopwatch.GetElapsedTime(start) < SenderArrivalWindow)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }
            else
            {
                // Past the window every wake re-reads the sender: it may have been filled in by a path the count
                // never sees, such as the transaction processor recovering it inline.
                recovery.WaitForCompletion(1);
                seen = -1;
            }
        }

        return false;
    }

    private void DiscoverTransactionStorageReads((int Index, Transaction Tx) candidate, DiscoveryRound round)
    {
        // Block processing has started it (or in a block that reads ahead, finished it): warming it now only contends; skip.
        if (IsPastDiscovery(candidate.Index, round.ReadsAhead)) return;

        // The round admits only candidates whose sender has landed; see DeferUnrecovered.
        Transaction tx = candidate.Tx;
        CellSeeds? seeds = round.Seeds?.GetValueOrDefault(candidate.Index);
        IPrewarmerEnv env = _envPool.Get();
        try
        {
            // A packed slot read as 1 has every field but the lowest zero, which trips divide-by-zero checks and ends a
            // loop over such slots at its first one; 0x01 in every byte keeps each byte-aligned field non-zero.
            CaptureEnd first = CaptureRun(env, candidate, round, UInt256.One, seeds);
            CaptureEnd last = first;
            if (first == CaptureEnd.Failed && !round.CancellationToken.IsCancellationRequested)
                last = CaptureRun(env, candidate, round, EveryBytePlaceholder, seeds);
            // Any revert on both, such as a check that a slot is still zero, which both placeholders fail.
            if (round.ReadsAhead && first is CaptureEnd.Failed or CaptureEnd.Reverted && last is CaptureEnd.Failed or CaptureEnd.Reverted
                && !round.CancellationToken.IsCancellationRequested)
                CaptureRun(env, candidate, round, UInt256.Zero, seeds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.DebugError($"Error discovering storage reads for {tx.Hash}", ex);
        }
        finally
        {
            _envPool.Return(env);
        }
    }

    private static readonly UInt256 EveryBytePlaceholder = new(0x0101010101010101UL, 0x0101010101010101UL, 0x0101010101010101UL, 0x0101010101010101UL);

    /// <summary>How a capture run ended.</summary>
    private enum CaptureEnd
    {
        Succeeded,
        /// <summary>Reverted otherwise than <see cref="Failed"/> does.</summary>
        Reverted,
        /// <summary>Halted, panicked or threw: the failures a placeholder can cause and another can avoid.</summary>
        Failed,
        /// <summary>Stopped because block processing finished the transaction; what it found is dropped.</summary>
        Overtaken
    }

    /// <summary>One speculative run of a candidate with <paramref name="placeholder"/> for every skipped read; its cells join the round.</summary>
    private CaptureEnd CaptureRun(IPrewarmerEnv env, (int Index, Transaction Tx) candidate, DiscoveryRound round, UInt256 placeholder, CellSeeds? seeds)
    {
        Transaction tx = candidate.Tx;
        using PreBlockCaches.StorageReadCapture capture = _preBlockCaches.BeginStorageReadCapture(round.RemainingCaptureCells);
        capture.Placeholder = placeholder;
        // The cells read from the cache too, so their seeds can be looked up.
        if (seeds is not null) capture.RecordReads(CellSeeds.MaxLookups);
        using IReadOnlyTxProcessingScope scope = env.BuildAtTarget(round.Block.Header);
        scope.TransactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(round.Block.Header, round.Spec));

        PlaceholderFailureTracer status = new();
        CaptureEnd end;
        try
        {
            IWorldState worldState = scope.WorldState;
            if (seeds is { Values.Count: > 0 }) seeds.Apply(worldState, round.Spec);
            Address senderAddress = tx.SenderAddress!;
            if (!worldState.AccountExists(senderAddress))
            {
                worldState.CreateAccountIfNotExists(senderAddress, UInt256.Zero);
            }

            // Access-list cells are not warmed here: the normal warm task covers them, and reading
            // them under the capture would re-record already-covered cells as discovered.
            // In a block that reads ahead, a run also stops once block processing has finished its transaction.
            scope.TransactionProcessor.Warmup(tx, round.ReadsAhead
                ? new InFlightCancellationTracer(status, this, candidate.Index, round.CancellationToken)
                : new CancellationTxTracer(status, round.CancellationToken));
            end = status.Failed ? CaptureEnd.Failed : status.Reverted ? CaptureEnd.Reverted : CaptureEnd.Succeeded;
        }
        catch (Exception ex) when (ex is EvmException or OverflowException)
        {
            if (_logger.IsTrace) _logger.Trace($"Discovery execution of {tx.Hash} stopped on {ex.GetType().Name}");
            end = CaptureEnd.Failed;
        }
        catch (OperationCanceledException) when (round.ReadsAhead && !round.CancellationToken.IsCancellationRequested)
        {
            // Only the read-ahead's tracer stops a run with the block's token still live. What the run found is dropped, so
            // its cells go back to the budget, as the cells that do not extend the round do below.
            int dropped = capture.Cells.Count;
            if (dropped > 0)
            {
                using (round.CellsLock.EnterScope())
                {
                    if (round.Cells.Count < round.CellBudget) Interlocked.Add(ref round.RemainingCaptureCells.Value, dropped);
                }
            }

            return CaptureEnd.Overtaken;
        }

        bool seeded = seeds is not null && round.Footprints is { } footprints && seeds.Learn(capture, footprints, candidate.Index);
        if (capture.Cells.Count == 0 && !seeded) return end;

        using (round.CellsLock.EnterScope())
        {
            if (seeded) round.Seeded = true;
            if (!round.NextRoundCandidates.Contains(candidate)) round.NextRoundCandidates.Add(candidate);
            int added = 0;
            bool roundFull = false;
            foreach (StorageCell cell in capture.Cells)
            {
                if (round.Cells.Count >= round.CellBudget)
                {
                    roundFull = true;
                    break;
                }

                if (round.Cells.Add(cell)) added++;
            }

            // Refund cells that did not extend the round (duplicates across captures), so overlapping
            // candidates of one heavy contract don't multiply-charge the shared budget — but not when
            // the round is saturated, or concurrent captures would keep recording cells only to be discarded.
            int unused = capture.Cells.Count - added;
            if (unused > 0 && !roundFull) Interlocked.Add(ref round.RemainingCaptureCells.Value, unused);
        }

        return end;
    }

    /// <summary>
    /// Stops a capture run on the block's token, as <see cref="CancellationTxTracer"/> does, and also once block
    /// processing has finished the run's transaction: its reads then help nobody.
    /// </summary>
    internal sealed class InFlightCancellationTracer(ITxTracer innerTracer, BlockCachePreWarmer preWarmer, int txIndex, CancellationToken token)
        : CancellationTxTracer(innerTracer, token), ITxTracer, IStackIndependentCancellationPoll
    {
        bool ITxTracer.IsCancelled => base.IsCancelled || preWarmer.MainThreadTxIndex > txIndex;
    }

    /// <summary>
    /// Records whether a speculative run ended in a halt, such as the invalid opcode older compilers emit on division by
    /// zero, or in a <c>Panic(uint256)</c> revert, which newer ones use for it and for overflow and out-of-bounds access.
    /// </summary>
    /// <remarks>
    /// Any other revert (a failed <c>require</c>, a passed deadline, slippage) is not counted: the run fails the same way
    /// whatever the placeholder, so repeating it would only double its cost.
    /// </remarks>
    internal sealed class PlaceholderFailureTracer : TxTracer
    {
        public bool Failed { get; private set; }

        /// <summary>Whether the run ended in any failure, <see cref="Failed"/> or not.</summary>
        public bool Reverted { get; private set; }

        public override bool IsTracingReceipt => true;
        public override bool IsCollectingLogs => false;

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) { }

        // A revert hands over its data, and one without data reports the revert sentinel; a halt has neither.
        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
        {
            Reverted = true;
            Failed = output.AsSpan().StartsWith(TransactionSubstate.PanicFunctionSelector) || (output.Length == 0 && error != TransactionSubstate.Revert);
        }
    }

    /// <param name="read">The cells actually read: fewer than discovered when the warm stops early.</param>
    /// <param name="txIndex">The transaction the cells are warmed for: the warm stops once block processing has finished it.</param>
    private bool WarmDiscoveredStorage(BlockHeader target, PooledSet<StorageCell> discoveredCells, CancellationToken cancellationToken,
        out int read, int txIndex = int.MaxValue)
    {
        read = 0;
        int cellCount = discoveredCells.Count;
        if (cellCount == 0) return true;
        int readCells = 0;
        StorageCell[] cells = ArrayPool<StorageCell>.Shared.Rent(cellCount);
        try
        {
            discoveredCells.CopyTo(cells, 0);
            // Sorting by address keeps a contract's slots adjacent, so most partitions resolve one account and storage root.
            Array.Sort(cells, 0, cellCount, _cellAddressComparer);
            ParallelOptions parallelOptions = new()
            {
                MaxDegreeOfParallelism = Math.Min(_concurrencyLevel, cellCount),
                CancellationToken = cancellationToken
            };

            // Wide ranges so one scope build serves many reads rather than a handful.
            int rangeSize = Math.Max(16, cellCount / (parallelOptions.MaxDegreeOfParallelism * 4));

            // Reads through a prewarmer scope populate PreBlockCaches, so plain parallel reads are the warm-up.
            ParallelUnbalancedWork.For(0, (cellCount - 1) / rangeSize + 1, parallelOptions, range =>
            {
                int start = range * rangeSize;
                int end = Math.Min(start + rangeSize, cellCount);
                IPrewarmerEnv env = _envPool.Get();
                try
                {
                    using IReadOnlyTxProcessingScope scope = env.BuildAtTarget(target);
                    IWorldState worldState = scope.WorldState;
                    int unreadable = 0;
                    int i = start;
                    for (; i < end; i++)
                    {
                        if (((i - start) & 0x3F) == 0 && (cancellationToken.IsCancellationRequested || MainThreadTxIndex > txIndex)) break;
                        try
                        {
                            worldState.Get(in cells[i], out _);
                        }
                        catch (MissingTrieNodeException)
                        {
                            unreadable++;
                        }
                    }

                    Interlocked.Add(ref readCells, i - start - unreadable);
                    if (unreadable > 0 && _logger.IsTrace) _logger.Trace($"Skipped {unreadable} discovered cells with missing trie nodes");
                }
                finally
                {
                    _envPool.Return(env);
                }
            });
            read = readCells;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.DebugError("Error warming discovered storage reads", ex);
            return false;
        }
        finally
        {
            ArrayPool<StorageCell>.Shared.Return(cells, clearArray: true);
        }
    }

    /// <returns>Whether the system-contract hints were warmed; false when they were requested but the pass did not reach them.</returns>
    /// <param name="recording">Where the runs' footprints go; <see langword="null"/> when none is recorded.</param>
    private bool WarmDeltaSync(Block delta, IReleaseSpec spec, bool warmSystemAccessLists, MempoolFootprints? recording, CancellationToken token)
    {
        // The runs pay their fees to the recording's coinbase, while the account warmed stays the predicted one. The
        // header is copied first: the caller may hold the delta, even as the block it will process.
        Address? predictedCoinbase = delta.Header.GasBeneficiary;
        if (recording is not null)
        {
            delta = delta.WithReplacedBodyCloned(delta.Body);
            delta.Header.Author = null;
            delta.Header.Beneficiary = recording.Coinbase;
        }

        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(_speculativeConcurrencyLevel);
        // The delta comes from the txpool, where every sender is already recovered, so there is no recovery to wait on.
        // The address warmer runs inline ahead of the delta's transaction warming, so the calldata pass is left to the
        // block: it repeats the scan anyway, with the full fan-out, and here it would only delay the warming.
        (BlockState blockState, ParallelOptions parallelOptions, AddressWarmer addressWarmer) = PrepareWarm(
            delta, spec, speculativelyWarmed: null, recovery: null, _speculativeConcurrencyLevel, token, warmSystemAccessLists,
            warmCalldataAddresses: false, handColdChainsToDiscovery: false);
        blockState.Recording = recording;
        addressWarmer.Beneficiary = predictedCoinbase;
        // Run inline rather than through the pool: this pass is going to block on the warmer anyway, and the block
        // that ends the gap joins this thread, so a queued item would put thread-pool dispatch latency on its path.
        ((IThreadPoolWorkItem)addressWarmer).Execute();
        PreWarmCachesParallel(
            blockState,
            delta,
            parallelOptions,
            addressWarmer,
            isPreparation: true,
            transactionCount: delta.Transactions.Length,
            cancellationToken: token);

        // PreWarmCachesParallel joins the address warmer before returning, so the flag is settled here.
        return addressWarmer.SystemAccessListsWarmed;
    }

    private (BlockState BlockState, ParallelOptions ParallelOptions, AddressWarmer AddressWarmer) PrepareWarm(Block block, IReleaseSpec spec, ISet<Hash256>? speculativelyWarmed, ISenderRecoveryProgress? recovery, int maxDegreeOfParallelism, CancellationToken token, bool warmSystemAccessLists, bool warmCalldataAddresses, bool handColdChainsToDiscovery, bool readAhead = false)
    {
        // BAL makes speculative tx execution redundant — when BAL-based read warming is in use, drive warmup
        // directly off the block's access list.
        ReadOnlyBlockAccessList? bal = IsBalReadWarmingEnabled(spec) ? block.BlockAccessList : null;
        BlockState blockState = new(this, block, spec, speculativelyWarmed, recovery)
        {
            // A block access list already enumerates the block's reads, so discovery adds nothing; a block without one,
            // such as a block being produced, is warmed by executing its transactions and hands off like any other.
            HandsColdChainsToDiscovery = handColdChainsToDiscovery && bal is null,
            // A block being produced has no fixed list of transactions to follow block processing into, and one with an
            // access list needs no discovery.
            ReadsAhead = readAhead && bal is null && block is not BlockToProduce,
            Token = token
        };
        // Safe for the speculative caller: it never overlaps main execution, since it is stopped before ProcessOne:
        // a pass in flight is waited for, and none starts after.
        Volatile.Write(ref _mainThreadTxIndex, -1);
        ParallelOptions parallelOptions = new() { MaxDegreeOfParallelism = maxDegreeOfParallelism, CancellationToken = token };
        AddressWarmer addressWarmer = new(parallelOptions, block, spec, warmSystemAccessLists, warmCalldataAddresses, this, bal);
        return (blockState, parallelOptions, addressWarmer);
    }

    public Task StartSpeculativePreWarm(BlockHeader head, IReleaseSpec spec, long generation, Func<CancellationToken, (Block Block, IReleaseSpec Spec)?> nextDelta, int idlePassDelayMs, CancellationToken cancellationToken)
    {
        if (_preBlockCaches is null || _concurrencyLevel <= 1) return Task.CompletedTask;
        if (!ShouldPreWarm(spec) && !(_handoff && RecordsForBalReuse(spec))) return Task.CompletedTask;
        if (head.Hash is not Hash256 headHash) return Task.CompletedTask;

        lock (_speculativeLock)
        {
            // An equal-or-newer session already started (out-of-order work item); don't clobber it.
            if (generation <= _speculativeGeneration) return _speculativeTask;
            // A consumer is open: the caches describe its parent, and a late session for another head must not
            // repurpose them underneath it. Its head's own successor will start a session of its own.
            if (_preBlockCaches.ConsumerScopeOpen) return Task.CompletedTask;
            _speculativeGeneration = generation;

            CancelAndJoinSpeculativeLocked();

            CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _speculativeCts = cts;
            _speculativeStoppedWithoutWaiting = false;
            CancellationToken token = cts.Token;

            ClearWarmMarker();
            _warmedTxHashes.Clear();
            _preBlockCaches.PrepareFor(head.StateRoot, _logger);
            _nodeStorageCache.ClearCaches();
            _nodeStorageCache.Enabled = true;

            return _speculativeTask = Task.Run(() => RunSpeculativeLoop(headHash, head, spec, nextDelta, idlePassDelayMs, token), CancellationToken.None);
        }
    }

    private async Task RunSpeculativeLoop(Hash256 headHash, BlockHeader head, IReleaseSpec spec, Func<CancellationToken, (Block Block, IReleaseSpec Spec)?> nextDelta, int idlePassDelayMs, CancellationToken token)
    {
        // _warmedTxHashes is reused across sessions (cleared at session start); only the small marker is per-session.
        MempoolFootprints? recorded = _handoff ? new MempoolFootprints(head) : null;
        WarmMarker marker = new(headHash, spec, _warmedTxHashes, recorded);
        try
        {
            int delay = Math.Max(1, idlePassDelayMs);
            // The EIP-4788 ring-buffer cells are indexed by the predicted timestamp, so the system warm is redone only
            // when the prediction moves to another slot (a missed slot), not on every pass.
            ulong? warmedSystemTimestamp = null;
            ulong attemptedSystemTimestamp = 0;
            int systemWarmAttempts = 0;
            while (!token.IsCancellationRequested)
            {
                // Before the token is looked at again, so a stop that finds no pass knows this one ends before it warms.
                Interlocked.Exchange(ref _speculativePassActive, 1);
                try
                {
                    if (token.IsCancellationRequested) break;
                    (Block Block, IReleaseSpec Spec)? next = nextDelta(token);
                    if (token.IsCancellationRequested) break;

                    if (next is (Block delta, IReleaseSpec deltaSpec))
                    {
                        bool warmSystemAccessLists = warmedSystemTimestamp != delta.Timestamp;
                        // An empty delta still warms the system-contract slots and the beneficiary for the predicted block.
                        if (warmSystemAccessLists || delta.Transactions.Length > 0)
                        {
                            // Not for a block the footprints do not apply to: nothing recorded for it would be used.
                            MempoolFootprints? recording = recorded is not null && (BlockFootprints.AppliesTo(deltaSpec) || RecordsForBalReuse(deltaSpec)) ? recorded : null;
                            bool systemWarmed = WarmDeltaSync(delta, deltaSpec, warmSystemAccessLists, recording, token);
                            // Don't record a delta cancelled mid-warm, or the reactive pass would skip a half-warmed sender.
                            if (token.IsCancellationRequested) break;
                            if (warmSystemAccessLists)
                            {
                                systemWarmAttempts = attemptedSystemTimestamp == delta.Timestamp ? systemWarmAttempts + 1 : 1;
                                attemptedSystemTimestamp = delta.Timestamp;
                                // Retire the slot only once its hints actually landed, since re-warming on the next pass is
                                // cheaper than leaving the slot cold for the rest of the gap - but give up after a few
                                // tries, so a hint that never recovers cannot charge a warm pass to every pass in the gap.
                                if (systemWarmed || systemWarmAttempts >= MaxSystemWarmAttempts) warmedSystemTimestamp = delta.Timestamp;
                            }
                            foreach (Transaction tx in delta.Transactions)
                            {
                                if (tx.Hash is Hash256 hash) _warmedTxHashes.Add(hash);
                            }
                            // A fork activating inside the gap moves the predicted spec; the marker must name the one warmed.
                            if (!ReferenceEquals(marker.Spec, deltaSpec)) marker = marker with { Spec = deltaSpec };
                            Volatile.Write(ref _warmMarker, marker);
                        }
                    }
                }
                finally
                {
                    // Released after the pass's last write, so a stop that reads it clear also sees what the pass published.
                    Volatile.Write(ref _speculativePassActive, 0);
                }

                // Rate-limit every pass so a churning mempool can't keep tx selection continuously in flight.
                await Task.Delay(delay, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.DebugWarn($"Error during speculative pre-warming. {ex}");
        }
    }

    // For tests: the runs the mempool pass recorded for the marker's block.
    internal int MempoolRunsRecorded => Volatile.Read(ref _warmMarker)?.Footprints?.Count ?? 0;

    // For tests: true once a session has published its handoff marker.
    internal bool SpeculativeMarkerPublished => Volatile.Read(ref _warmMarker) is not null;

    internal PreBlockCaches? GetWarmedProducerAccounts(Hash256? parentHash) =>
        Volatile.Read(ref _warmMarker) is { } marker && marker.ParentHash == parentHash ? _preBlockCaches : null;

    // For tests: the recovery tracker the container wired in.
    internal ISenderRecoveryTracker? SenderRecovery => _senderRecovery;

    // For tests: how many late-wave regroups the last warm pass ran.
    internal int LateRegroupCount => _warmupQueue.LateRegroupCount;

    /// <summary>For tests, the initial and late transaction jobs grouped in the last warm pass.</summary>
    internal int LastTransactionJobCount { get; private set; }

    // For tests: whether the session is in a pass, and whether a stopped session is still left to end on its own rather
    // than joined.
    internal bool SpeculativePassActive => Volatile.Read(ref _speculativePassActive) != 0;
    internal bool SpeculativeSessionPending
    {
        get
        {
            lock (_speculativeLock) return _speculativeCts is not null;
        }
    }

    private void StopSpeculative()
    {
        lock (_speculativeLock)
        {
            StopSpeculativeLocked();
        }
    }

    /// <summary>Stops the session, waiting for it only while it is in a pass.</summary>
    /// <remarks>
    /// The loop sets <see cref="_speculativePassActive"/> with a full fence before each look at its token, and this
    /// cancels, then fences, before reading it: either this sees the pass and waits for it, or the pass sees the stop and
    /// ends before it warms anything. Between passes the session writes nothing further, so waiting for it
    /// would only wait for its delay's continuation to be scheduled; the next start, clear or dispose joins it.
    /// </remarks>
    private void StopSpeculativeLocked()
    {
        if (_speculativeCts is null) return;

        _speculativeCts.Cancel();
        // Cancel happens to fence today; the handshake must not depend on that.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _speculativePassActive) != 0)
        {
            CancelAndJoinSpeculativeLocked();
            return;
        }

        if (_speculativeStoppedWithoutWaiting) return;
        _speculativeStoppedWithoutWaiting = true;
        Blockchain.Metrics.PrewarmSpeculativeStopsWithoutWaiting++;
    }

    private void CancelAndJoinSpeculative()
    {
        lock (_speculativeLock)
        {
            CancelAndJoinSpeculativeLocked();
        }
    }

    private void CancelAndJoinSpeculativeLocked()
    {
        if (_speculativeCts is null) return;

        _speculativeCts.Cancel();
        try
        {
            _speculativeTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.DebugError("Speculative pre-warming pass ended with an error", ex);
        }
        _speculativeCts.Dispose();
        _speculativeCts = null;
        _speculativeTask = Task.CompletedTask;
    }

    private void ClearWarmMarker() => Volatile.Write(ref _warmMarker, null);

    private WarmMarker? TryConsumeWarmMarker(Hash256? parentHash, IReleaseSpec spec)
    {
        WarmMarker? marker = Interlocked.Exchange(ref _warmMarker, null);
        // ReferenceEquals on the per-fork spec singleton: a mismatch only disables the handoff, never a correctness issue.
        return marker is not null && parentHash is not null && marker.ParentHash == parentHash && ReferenceEquals(marker.Spec, spec)
            ? marker
            : null;
    }

    private bool ShouldPreWarm(IReleaseSpec spec)
        => !_parallelExecutionEnabled
        || !spec.BlockLevelAccessListsEnabled
        || IsBalReadWarmingEnabled(spec);

    // Tiny blocks normally don't justify reactive warming overhead. BAL read warming is cheap
    // and remains useful regardless of transaction count.
    private bool ShouldSkipReactiveWarming(Block block, IReleaseSpec spec)
        => block.Transactions.Length < MinTransactionsForReactiveWarming
        && !(IsBalReadWarmingEnabled(spec) && block.BlockAccessList is not null);

    internal bool IsBalReadWarmingEnabled(IReleaseSpec spec)
        => _parallelExecutionBatchRead && spec.BlockLevelAccessListsEnabled;

    internal static int GetExecutionConcurrency(
        int concurrency,
        bool automaticConcurrency,
        ulong gasUsed,
        int transactionCount,
        bool balFork)
    {
        if (!automaticConcurrency
            || balFork
            || gasUsed is 0 or > AutomaticConcurrencyGasUsedLimit
            || transactionCount is < 1 or > AutomaticConcurrencyTransactionCountLimit
            || concurrency <= 4)
        {
            return concurrency;
        }

        int halfRoundedUp = concurrency / 2 + concurrency % 2;
        return Math.Min(concurrency, Math.Max(4, halfRoundedUp));
    }

    /// <summary>Reports main-thread progress (called via <see cref="PrewarmerTxAdapter"/>) so warming can skip already-started txs.</summary>
    /// <remarks>Only the single main execution thread writes, in ascending tx order, so a plain release store publishes progress to the polling warmup workers — no interlocked read-modify-write is needed.</remarks>
    public void OnBeforeTxExecution() => Volatile.Write(ref _mainThreadTxIndex, _mainThreadTxIndex + 1);

    /// <summary>Has the main thread help the block's sender recovery until <paramref name="tx"/> has its sender.</summary>
    internal void HelpRecoverSender(Transaction tx) => Volatile.Read(ref _recovery)?.HelpUntilRecovered(tx);

    /// <summary>The footprint of <paramref name="tx"/>, the transaction the main thread just reported starting.</summary>
    /// <param name="eligible">Whether the transaction can have one at all.</param>
    internal TransactionFootprint? FindFootprint(Transaction tx, BlockHeader header, out bool eligible)
    {
        BlockFootprints? footprints = Volatile.Read(ref _footprints);
        eligible = footprints is not null && BlockFootprints.IsRecordable(tx);
        if (footprints is null) return null;
        TransactionFootprint? footprint = footprints.Find(_mainThreadTxIndex, tx, header,
            System.Runtime.Intrinsics.X86.Sse.IsSupported, out TransactionFootprint? next);
        if (next is not null) PrefetchPreconditions(next);
        return footprint;
    }

    internal (int Accounts, int Slots) PrefetchPreconditions(TransactionFootprint footprint)
    {
        // Each key hints both ways. Follow Matches so the budget covers the first checks in replay order.
        const int MaxPrefetchedPreconditions = 16;
        ReadOnlySpan<AccountPrecondition> accounts = footprint.Accounts;
        ReadOnlySpan<SlotPrecondition> slots = footprint.Slots;
        int account = 0;
        int slot = 0;
        while (account + slot < MaxPrefetchedPreconditions)
        {
            if (slot < slots.Length && slots[slot].AccountsBefore <= account)
                _preBlockCaches.StorageCache.Prefetch(in slots[slot++].Cell);
            else if (account < accounts.Length)
                _preBlockCaches.StateCache.Prefetch(accounts[account++].Address);
            else
                break;
        }

        return (account, slot);
    }

    /// <summary>The mempool runs the block being processed may take over in parallel execution with its block access list.</summary>
    internal BalFootprints? BalFootprints => Volatile.Read(ref _balFootprints);

    // Only a block that runs in parallel on its access list replays them, so the runs are recorded only for such a block.
    private bool RecordsForBalReuse(IReleaseSpec spec) => _balFootprintReuse && spec.BlockLevelAccessListsEnabled;

    private BalFootprints? AdaptForBalReuse(MempoolFootprints? recorded, Block block, IReleaseSpec spec)
    {
        if (recorded is null || block.BlockAccessList is null || !spec.BlockLevelAccessListsEnabled) return null;
        if (recorded.AdaptTo(block, spec, _logger, out int count) is not { } adapted) return null;
        Blockchain.Metrics.BalFootprintsAvailable += count;
        return new BalFootprints(block, adapted);
    }

    public void ClearCaches()
    {
        if (_logger.IsDebug) _logger.Debug("Clearing caches");
        Volatile.Write(ref _footprints, null);
        Volatile.Write(ref _balFootprints, null);
        Volatile.Write(ref _recovery, null);
        CancelAndJoinSpeculative();
        ClearWarmMarker();
        // The account and storage caches carry over: the block's commit writes its final values into them, and PrepareFor
        // keeps or clears them before the next use.
        _preBlockCaches?.ClearPrecompileCache();
        _blockCodeCache?.ClearBlock();
        _nodeStorageCache.ClearCaches();
    }

    public void Dispose()
    {
        if (_preBlockCaches is not null) _preBlockCaches.ConsumerScopeOpened -= StopSpeculative;
        CancelAndJoinSpeculative();
        _warmedTxHashes.Dispose();
        _warmupQueue.Dispose();
        (_envPool as IDisposable)?.Dispose();
    }

    private void PreWarmCachesParallel(
        BlockState blockState,
        Block suggestedBlock,
        ParallelOptions parallelOptions,
        AddressWarmer addressWarmer,
        bool isPreparation,
        int transactionCount,
        CancellationToken cancellationToken,
        ParallelUnbalancedWork.BackgroundWork? addressWork = null)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return;

            if (_logger.IsDebug) DebugPreWarming("Started", suggestedBlock.Number, isPreparation, transactionCount);

            if (!addressWarmer.HasBal)
            {
                WarmupTransactions(blockState, parallelOptions);
            }

            if (_logger.IsDebug) DebugPreWarming("Finished", suggestedBlock.Number, isPreparation, transactionCount);
        }
        catch (Exception ex)
        {
            _logger.DebugWarn($"Error pre-warming {suggestedBlock.Number}. {ex}");
        }
        finally
        {
            // A fan-out held for transaction workers that never started is not held any longer.
            addressWarmer.ReleaseFanOut();
            // Don't complete the task until address warmer is also done.
            if (addressWork is null)
            {
                addressWarmer.Wait();
                addressWarmer.Dispose();
            }
            else addressWork.WaitForCompletion();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void DebugPreWarming(string state, ulong blockNumber, bool isPreparation, int transactionCount) =>
            _logger.Debug(
                $"{state} pre-warming caches for {(isPreparation ? "preparation" : "validation")} of block {blockNumber} with {transactionCount} {(isPreparation ? "new transactions" : "transactions")}.");
    }

    private void WarmupTransactions(BlockState blockState, ParallelOptions parallelOptions)
    {
        Block block = blockState.Block;
        int txCount = block.Transactions.Length;
        if (txCount == 0 || parallelOptions.CancellationToken.IsCancellationRequested) return;

        // Senders may still be arriving while the block is already being processed (recovery runs in
        // ascending index order, see RecoverSignatures.StartRecovery). One fan-out serves the whole block:
        // workers drain the jobs grouped up front, then when the queue runs dry and recovery advances, a
        // single elected worker sweeps newly recovered transactions into another batch of grouped jobs.
        // The queue, its workers and the grouping scratch live with the prewarmer; a block only loads them, so past
        // the first block nothing is allocated for them. Warms of one prewarmer never overlap - the speculative
        // session is joined before a consumer opens - and if one ever did, it would get a queue of its own rather
        // than share.
        WarmupQueue queue = _warmupQueue.TryAcquire() ? _warmupQueue : new WarmupQueue(this);
        try
        {
            // Loading groups the transactions by sender: an unsplit group warms sequentially so state changes
            // (balance, storage) from tx[N] are visible to tx[N+1]; exceptionally heavy chains are split into
            // independent parent-state jobs. Warming is speculative — canonical execution never consumes its
            // writes — so the split only trades warm relevance for parallelism, never correctness. What the
            // grouping left unclaimed is still waiting for its sender; with the jobs, that is every unit of work a
            // worker could ever pick up, so no more workers than that are started: a block that groups into two
            // jobs must not queue a dozen pool items that each rent an env, find nothing and leave.
            int pending = queue.Load(blockState, txCount, parallelOptions);
            AfterTransactionGrouping?.Invoke();
            if (pending > 0)
            {
                // Each iteration is one worker that runs until the block has nothing left for it; the range only
                // bounds how many are started. A worker that runs dry is parked, and the one that stays behind
                // recruits parked workers when a wave of senders lands, so the wave is warmed with the fan-out's
                // full degree rather than one transaction at a time.
                queue.RunWorkers(ParallelUnbalancedWork.GetWorkerCount(0, Math.Clamp(queue.Degree, 1, pending), parallelOptions));
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore, block completed cancel
        }
        catch (Exception ex)
        {
            _logger.DebugError("Error pre-warming transactions", ex);
        }
        finally
        {
            // Joins the helpers, which outlive the fan-out's own join, takes the job lists back and
            // drops the block.
            queue.Unload();
            if (queue != _warmupQueue) queue.Dispose();
        }
    }

    /// <summary>
    /// Claims one of <paramref name="count"/> jobs from the front or the back. <paramref name="taken"/> packs how many
    /// were taken from each end, so the two ends meet on a single exchange and never hand out the same job.
    /// </summary>
    internal static bool TryClaimJob(ref long taken, int count, bool fromBack, out int index)
    {
        while (true)
        {
            long current = Volatile.Read(ref taken);
            int front = (int)current;
            int back = (int)(current >> 32);
            // Once the jobs are gone every worker asks again on its way to the late waves; nothing changes for that.
            if (front + back >= count)
            {
                index = -1;
                return false;
            }

            long next = fromBack ? current + (1L << 32) : current + 1;
            if (Interlocked.CompareExchange(ref taken, next, current) == current)
            {
                index = fromBack ? count - 1 - back : front;
                return true;
            }
        }
    }

    internal static int UnclaimedWordCount(int txCount) => (txCount + 63) >> 6;

    internal static void InitUnclaimed(Span<ulong> unclaimed, int txCount)
    {
        int fullWords = txCount >> 6;
        unclaimed[..fullWords].Fill(ulong.MaxValue);
        int tailBits = txCount & 63;
        if (tailBits != 0) unclaimed[fullWords] = (1UL << tailBits) - 1;
    }

    /// <summary>For tests: the jobs, and with them their transaction lists, are the caller's to dispose; the scratch is released here.</summary>
    internal static ArrayPoolList<WarmupJob> GroupTransactionsBySender(
        Block block,
        int maxWorkers,
        ISet<Hash256>? speculativelyWarmed = null,
        ulong[]? unclaimed = null,
        int mainThreadTxIndex = -1)
    {
        int txCount = block.Transactions.Length;
        if (txCount == 0) return ArrayPoolList<WarmupJob>.Empty();

        int wordCount = UnclaimedWordCount(txCount);
        if (unclaimed is null)
        {
            unclaimed = new ulong[wordCount];
            InitUnclaimed(unclaimed, txCount);
        }

        using GroupingScratch scratch = new();
        WarmupJob[] buffer = ArrayPool<WarmupJob>.Shared.Rent(txCount);
        int firstWord = 0;
        int jobCount = GroupTransactionsBySender(
            block,
            maxWorkers,
            speculativelyWarmed,
            seeded: null,
            mainThreadTxIndex,
            unclaimed,
            wordCount,
            ref firstWord,
            out _,
            scratch,
            buffer.AsSpan(0, txCount));
        ArrayPoolList<WarmupJob> jobs = [with(buffer.AsSpan(0, jobCount))];
        Array.Clear(buffer, 0, jobCount);
        ArrayPool<WarmupJob>.Shared.Return(buffer);
        return jobs;
    }

    /// <summary>
    /// Sweeps unclaimed recovered transactions from <paramref name="unclaimed"/> into <paramref name="destination"/>,
    /// reusing <paramref name="scratch"/>'s lists and dictionary across waves and blocks.
    /// </summary>
    /// <remarks>
    /// Each bit in <paramref name="unclaimed"/> is 1 while its transaction has not been claimed yet and is cleared
    /// once claimed; already-overtaken transactions (<c>index &lt;= mainThreadTxIndex</c>) are claimed and dropped up
    /// front so they neither generate jobs nor keep <paramref name="firstUnclaimedWord"/> pinned.
    /// </remarks>
    private static int GroupTransactionsBySender(
        Block block,
        int maxWorkers,
        ISet<Hash256>? speculativelyWarmed,
        SeededRuns? seeded,
        int mainThreadTxIndex,
        ulong[] unclaimed,
        int wordCount,
        ref int firstUnclaimedWord,
        out int claimedCount,
        GroupingScratch scratch,
        Span<WarmupJob> destination)
    {
        Dictionary<AddressAsKey, ArrayPoolList<(int Index, Transaction Tx)>> groups = scratch.Groups;
        groups.Clear();

        Transaction[] txs = block.Transactions;
        int claimed = 0;
        int firstWord = firstUnclaimedWord;

        // Transactions the main thread has already started will never be warmed; claim them up front
        // so they cannot pin firstUnclaimedWord or keep WaitForArrival scanning past them.
        int minTxIndex = mainThreadTxIndex + 1;
        if (minTxIndex > 0)
        {
            int overtakenWords = Math.Min(minTxIndex >> 6, wordCount);
            for (int w = firstWord; w < overtakenWords; w++)
            {
                ulong word = unclaimed[w];
                if (word != 0)
                {
                    claimed += BitOperations.PopCount(word);
                    Volatile.Write(ref unclaimed[w], 0);
                }
            }

            if (overtakenWords > firstWord) firstWord = overtakenWords;

            int overtakenTailBits = minTxIndex & 63;
            if (overtakenTailBits != 0 && overtakenWords == firstWord && firstWord < wordCount)
            {
                ulong mask = (1UL << overtakenTailBits) - 1;
                ulong word = unclaimed[firstWord];
                ulong overtaken = word & mask;
                if (overtaken != 0)
                {
                    claimed += BitOperations.PopCount(overtaken);
                    Volatile.Write(ref unclaimed[firstWord], word & ~overtaken);
                }
            }
        }

        int nextFirstWord = -1;
        for (int w = firstWord; w < wordCount; w++)
        {
            ulong original = unclaimed[w];
            if (original == 0) continue;

            int baseIndex = w << 6;
            ulong remaining = original;
            ulong pending = original;
            while (pending != 0)
            {
                int bit = BitOperations.TrailingZeroCount(pending);
                pending &= pending - 1;
                int i = baseIndex + bit;
                Transaction tx = txs[i];
                if (tx.SenderAddress is not Address sender)
                {
                    // Not recovered yet (a later wave claims it once its sender lands) or an invalid signature (the block will be rejected).
                    continue;
                }

                remaining &= ~(1UL << bit);
                claimed++;
                ref ArrayPoolList<(int Index, Transaction Tx)>? list = ref CollectionsMarshal.GetValueRefOrAddDefault(groups, sender, out _);
                (list ??= scratch.RentList()).Add((i, tx));
            }

            if (remaining != original)
            {
                Volatile.Write(ref unclaimed[w], remaining);
            }

            if (remaining != 0 && nextFirstWord < 0)
            {
                nextFirstWord = w;
            }
        }

        firstUnclaimedWord = nextFirstWord < 0 ? wordCount : nextFirstWord;
        claimedCount = claimed;

        if (groups.Count == 0) return 0;

        int jobCount = 0;
        foreach (ArrayPoolList<(int Index, Transaction Tx)> group in groups.Values)
        {
            // The sender counters stay per original sender group; splitting below must not inflate them.
            if ((speculativelyWarmed is not null && AllSpeculativelyWarmed(group, speculativelyWarmed))
                || (seeded is not null && AllSeeded(group, seeded, mainThreadTxIndex)))
            {
                // The whole group was warmed speculatively or can be left to its mempool runs.
                scratch.ReturnList(group);
                continue;
            }

            ulong groupGas = TotalGasLimit(group);

            // Splitting pays only when idle workers exist to absorb the singleton jobs; with one
            // worker it just discards same-sender state propagation for nothing. Negative follows
            // ParallelOptions.MaxDegreeOfParallelism semantics: unlimited.
            if (maxWorkers is < 0 or >= 2 && group.Count >= 2 && groupGas > SplitSenderGroupGasThreshold)
            {
                // A heavy chain warms slower than the main loop executes it; warm each tx in parallel from parent state instead.
                foreach ((int Index, Transaction Tx) item in group.AsSpan())
                {
                    if ((item.Tx.Hash is Hash256 hash && speculativelyWarmed?.Contains(hash) == true)
                        || (seeded is not null && seeded.Covers(item.Index, item.Tx)))
                    {
                        // A speculative warm or eligible mempool run already covers this transaction.
                        continue;
                    }
                    ArrayPoolList<(int Index, Transaction Tx)> single = scratch.RentList();
                    single.Add(item);
                    destination[jobCount++] = new WarmupJob(single, item.Tx.GasLimit);
                }
                scratch.ReturnList(group);
            }
            else
            {
                destination[jobCount++] = new WarmupJob(group, groupGas);
            }
        }

        groups.Clear();

        // Hoist heavy jobs to the front (heaviest first): they take the longest to warm and gain
        // the most from lead time. The rest keep block order, which streams just ahead of the main
        // thread on transaction-dense blocks. First-index tie-breaks keep equal-estimate ordering
        // deterministic under the unstable span sort.
        if (jobCount > 1)
        {
            destination[..jobCount].Sort(static (a, b) =>
            {
                if (a.IsHoisted != b.IsHoisted) return a.IsHoisted ? -1 : 1;
                if (a.IsHoisted)
                {
                    int byGas = b.GasEstimate.CompareTo(a.GasEstimate);
                    if (byGas != 0) return byGas;
                }
                return a.FirstIndex.CompareTo(b.FirstIndex);
            });
        }

        return jobCount;
    }

    /// <summary>
    /// What grouping a block works in: the sender dictionary and the pooled transaction lists behind the jobs, all
    /// kept from block to block so grouping allocates nothing once warm.
    /// </summary>
    internal sealed class GroupingScratch : IDisposable
    {
        // Lists beyond this many are released rather than kept; a block with more senders than this is rare enough
        // that keeping their arrays rented between blocks would cost more than allocating them then.
        private const int MaxRetainedLists = 1024;

        public readonly Dictionary<AddressAsKey, ArrayPoolList<(int Index, Transaction Tx)>> Groups = [];
        private readonly Stack<ArrayPoolList<(int Index, Transaction Tx)>> _lists = new();

        public ArrayPoolList<(int Index, Transaction Tx)> RentList() => _lists.TryPop(out ArrayPoolList<(int Index, Transaction Tx)>? list) ? list : [with(4)];

        public void ReturnList(ArrayPoolList<(int Index, Transaction Tx)> list)
        {
            if (_lists.Count >= MaxRetainedLists)
            {
                list.Dispose();
                return;
            }

            list.Clear();
            _lists.Push(list);
        }

        /// <summary>Takes every job's list back.</summary>
        public void ReturnJobs(ReadOnlySpan<WarmupJob> jobs)
        {
            foreach (WarmupJob job in jobs)
            {
                ReturnList(job.Transactions);
            }
        }

        public void Dispose()
        {
            Groups.Clear();
            while (_lists.TryPop(out ArrayPoolList<(int Index, Transaction Tx)>? list))
            {
                list.Dispose();
            }
        }
    }

    /// <summary>Total gas limit above which a multi-tx sender group is warmed per-tx in parallel instead of sequentially.</summary>
    private const ulong SplitSenderGroupGasThreshold = 4_000_000;

    private static ulong TotalGasLimit(ArrayPoolList<(int Index, Transaction Tx)> group)
    {
        ulong totalGasLimit = 0;
        foreach ((int _, Transaction tx) in group.AsSpan())
        {
            // Declared gas limits are unvalidated at prewarm time; saturate so an extreme
            // payload cannot wrap the estimate and invert the split/hoist decision.
            totalGasLimit = totalGasLimit.SaturatingAdd(tx.GasLimit);
        }

        return totalGasLimit;
    }

    /// <summary>
    /// One transaction-warming job: an unsplit sender group, or a singleton child of a split
    /// exceptional group. Scheduling values are cached at formation so sorting never rescans
    /// the transaction list. The job owns <see cref="Transactions"/>; the warm loop's outer
    /// finally disposes it.
    /// </summary>
    /// <remarks>Deliberately a plain struct, not a record struct: generated equality and
    /// with-copying would obscure ownership of the pooled transaction list.</remarks>
    internal readonly struct WarmupJob(
        ArrayPoolList<(int Index, Transaction Tx)> transactions,
        ulong gasEstimate)
    {
        public readonly ArrayPoolList<(int Index, Transaction Tx)> Transactions = transactions;
        /// <summary>Saturating aggregate of the declared gas limits (see <see cref="TotalGasLimit"/>).</summary>
        public readonly ulong GasEstimate = gasEstimate;
        /// <summary>Block position of the job's first transaction; also the hoist sort's tie-break.</summary>
        public readonly int FirstIndex = transactions[0].Index;

        public int LastIndex => Transactions[^1].Index;
        public bool IsHoisted => GasEstimate > SplitSenderGroupGasThreshold;

        public bool IsSeeded(SeededRuns? seeded, BlockCachePreWarmer preWarmer) =>
            seeded is not null && AllSeeded(Transactions, seeded, preWarmer.MainThreadTxIndex);
    }

    private static bool AllSpeculativelyWarmed(ArrayPoolList<(int Index, Transaction Tx)> group, ISet<Hash256> warmed)
    {
        foreach ((int _, Transaction tx) in group.AsSpan())
        {
            if (tx.Hash is not Hash256 hash || !warmed.Contains(hash)) return false;
        }

        return true;
    }

    private static bool AllSeeded(ArrayPoolList<(int Index, Transaction Tx)> group, SeededRuns seeded, int mainThreadTxIndex)
    {
        foreach ((int index, Transaction tx) in group.AsSpan())
        {
            if (index > mainThreadTxIndex && !seeded.Covers(index, tx)) return false;
        }

        return true;
    }

    internal static bool HasStaleAccountNonce(IWorldState state, Transaction tx, Address sender) =>
        !KeyedNonceManager.UsesKeyedNonce(tx) && state.GetNonce(sender) > tx.Nonce;

    private static void WarmupSingleTransaction(
        IReadOnlyTxProcessingScope scope,
        Transaction tx,
        int txIndex,
        BlockState blockState,
        FootprintRecorder? recorder,
        CancellationTxTracer tracer,
        CancellationToken cancellationToken)
    {
        try
        {
            // Already started by the main thread — warming it now is redundant and contends; skip.
            if (blockState.PreWarmer.MainThreadTxIndex >= txIndex) return;

            // Non-null guaranteed: GroupTransactionsBySender skips null-sender txs
            Address senderAddress = tx.SenderAddress!;
            IWorldState worldState = scope.WorldState;

            if (!worldState.AccountExists(senderAddress))
            {
                worldState.CreateAccountIfNotExists(senderAddress, UInt256.Zero);
            }
            // An unvalidated stale run would advance the sender's account nonce past its next transactions.
            // Frames with nonce keys use an independent sequence.
            else if (HasStaleAccountNonce(worldState, tx, senderAddress))
            {
                return;
            }

            // eip-2930; cancellation-responsive so an over-declared access list can't stall the end-of-block join.
            if (blockState.Spec.UseTxAccessLists)
            {
                worldState.WarmUp(tx.AccessList, cancellationToken);
            }

            // A run that keeps reading cold slots one after another is a chain this warm cannot get ahead of; discovery
            // collects the slots behind placeholders and reads them side by side instead.
            bool watched = blockState.HandsColdChainsToDiscovery;
            if (watched) ColdReadWatch.Arm(ColdReadsBeforeDiscovery, blockState, txIndex, tx);

            TransactionResult result;
            try
            {
                result = (blockState.Footprints is not null || blockState.Recording is not null) && recorder is not null && BlockFootprints.IsRecordable(tx)
                    ? WarmupWithFootprint(scope, tx, txIndex, blockState, recorder, tracer, cancellationToken)
                    : scope.TransactionProcessor.Warmup(tx, tracer);
            }
            finally
            {
                if (watched) ColdReadWatch.Disarm();
            }

            if (blockState.PreWarmer._logger.IsTrace) blockState.PreWarmer._logger.Trace($"Finished pre-warming cache for tx[{txIndex}] {tx.Hash} with {result}");
        }
        catch (Exception ex) when (ex is EvmException or OverflowException)
        {
            // Ignore, regular tx processing exceptions
            if (blockState.PreWarmer._logger.IsTrace) blockState.PreWarmer._logger.Trace($"Pre-warming tx[{txIndex}] {tx.Hash} stopped: {ex.Message}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The pass ended mid-transaction; the worker disposes the scope at park without running anything else on it.
        }
        catch (Exception ex)
        {
            blockState.PreWarmer._logger.DebugError($"Error pre-warming cache {tx.Hash}", ex);
        }
    }

    private static TransactionResult WarmupWithFootprint(
        IReadOnlyTxProcessingScope scope,
        Transaction tx,
        int txIndex,
        BlockState blockState,
        FootprintRecorder recorder,
        CancellationTxTracer tracer,
        CancellationToken cancellationToken)
    {
        TransactionResult result;
        // A heavy sender's transactions are warmed apart on the parent state; each starts at its own nonce.
        Address sender = tx.SenderAddress!;
        if (recorder.GetNonce(sender) < tx.Nonce) recorder.SetNonce(sender, tx.Nonce);
        recorder.Start(blockState.PreWarmer, txIndex, cancellationToken);
        try
        {
            result = scope.TransactionProcessor.Process(tx, recorder.Outcome,
                ExecutionOptions.Warmup | ExecutionOptions.SkipValidation | ExecutionOptions.StrictWarmup);
            if (result && recorder.Finish(tx, in result) is { } footprint)
            {
                if (blockState.Footprints is { } footprints) footprints.Store(txIndex, footprint);
                else blockState.Recording!.Record(footprint, blockState.Block.Header, blockState.Spec);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            recorder.Discard();
            return TransactionResult.Ok;
        }
        finally
        {
            recorder.Stop();
        }

        // A sender the parent state cannot fund fails before anything runs; warm it as before.
        return result.Error is TransactionResult.ErrorType.InsufficientMaxFeePerGasForSenderBalance or TransactionResult.ErrorType.InsufficientSenderBalance
            ? scope.TransactionProcessor.Warmup(tx, tracer)
            : result;
    }

    /// <summary>
    /// Starts the waiting refresh worker once the warm pass has handed out its jobs.
    /// If the seeding helper is still draining, it starts the requested worker when it releases the drain.
    /// </summary>
    private void StartRefreshing(BlockState blockState)
    {
        if (blockState.Footprints is not { } footprints || blockState.Token.IsCancellationRequested || !blockState.TryRequestRefreshing()) return;
        CancellationToken token = blockState.Token;
        blockState.SetRefreshing(ParallelUnbalancedWork.BackgroundFor(0, 1, HelperOptions, _ => RefreshInvalidated(blockState, footprints, token)));
    }

    /// <summary>
    /// Refreshes the footprints the block's earlier transactions invalidate, nearest to block processing first, and takes
    /// the writes block processing reports, until block processing starts the block's last transaction.
    /// </summary>
    private void RefreshInvalidated(BlockState blockState, BlockFootprints footprints, CancellationToken token, bool waitForWork = true)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                footprints.ApplyExecuted();
                // The next transaction is the one block processing reaches next; it is left to execution.
                if (footprints.TryTakeInvalidated(MainThreadTxIndex + 1, out int position))
                {
                    // Held only while there are refreshes to run.
                    IPrewarmerEnv env = _envPool.Get();
                    IReadOnlyTxProcessingScope? scope = null;
                    try
                    {
                        do
                        {
                            Refresh(env, ref scope, blockState, footprints, position, token);
                            if (token.IsCancellationRequested) return;
                            footprints.ApplyExecuted();
                        }
                        while (footprints.TryTakeInvalidated(MainThreadTxIndex + 1, out position));
                    }
                    finally
                    {
                        try
                        {
                            scope?.Dispose();
                        }
                        finally
                        {
                            _envPool.Return(env);
                        }
                    }
                }

                RefreshIdle?.Invoke(waitForWork);
                if (!waitForWork) return;
                int processing = MainThreadTxIndex;
                // Checked only when the worker wakes: block processing moving on signals nothing, so after the last report
                // the worker waits for the session to end, holding no env.
                if (processing >= footprints.Count - 1) return;
                // A pass waited on before block processing ends with what it has refreshed.
                if (processing < 0 && !footprints.WaitsForBlockProcessing && footprints.WarmPassEnded && !footprints.HasWork) return;
                footprints.WaitForWork(token);
            }
        }
        catch (OperationCanceledException)
        {
            // Block processing finished its transactions.
        }
        catch (Exception ex)
        {
            _logger.DebugError("Error refreshing invalidated footprints", ex);
        }
    }

    /// <summary>Runs the transaction at <paramref name="position"/> again on the slot values the footprints before it leave.</summary>
    /// <param name="scope">The block's scope on <paramref name="env"/>, opened by the first refresh of the batch and reset for each one after it.</param>
    /// <remarks>A refresh commits only to the world state's block changes, which the reset drops, never to the scope's backend.</remarks>
    private static void Refresh(IPrewarmerEnv env, ref IReadOnlyTxProcessingScope? scope, BlockState blockState, BlockFootprints footprints, int position, CancellationToken token)
    {
        Blockchain.Metrics.PrewarmRefreshes++;
        if (footprints.Get(position) is not { } invalidated || env.Recorder is not { } recorder || footprints.ReadsUntrackedSlot(invalidated))
        {
            Blockchain.Metrics.PrewarmRefreshesSkipped++;
            return;
        }

        Transaction tx = invalidated.Transaction;
        if (scope is null)
        {
            BlockHeader header = blockState.Block.Header;
            scope = env.BuildAtTarget(header);
            scope.TransactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, blockState.Spec));
        }
        else
        {
            scope.WorldState.Reset();
        }

        IWorldState state = scope.WorldState;
        bool running = false;
        try
        {
            int seededAt = footprints.WritesVersion;
            bool moved = false;
            foreach (ref readonly SlotPrecondition slot in invalidated.Slots)
            {
                if (footprints.ValueBefore(in slot.Cell, position) is { } value)
                {
                    moved |= value != slot.Value;
                    state.Set(in slot.Cell, in value);
                }
                else if (!moved)
                {
                    // No footprint before it writes the slot, which is at its parent value; the run may have read another.
                    state.Get(in slot.Cell, out UInt256 parent);
                    moved = parent != slot.Value;
                }
            }

            if (!moved)
            {
                Blockchain.Metrics.PrewarmRefreshesSkipped++;
                return;
            }

            footprints.CountRefresh();
            // A heavy sender's transactions are warmed apart on the parent state; each starts at its own nonce.
            Address sender = tx.SenderAddress!;
            if (state.GetNonce(sender) < tx.Nonce) state.SetNonce(sender, tx.Nonce);
            // Committed, so the run's EIP-2200 originals are the values it starts from, as in block processing.
            state.Commit(blockState.Spec, NullStateTracer.Instance, commitRoots: false);

            recorder.Start(blockState.PreWarmer, position, token);
            running = true;
            TransactionResult result = scope.TransactionProcessor.Process(tx, recorder.Outcome,
                ExecutionOptions.Warmup | ExecutionOptions.SkipValidation | ExecutionOptions.StrictWarmup);
            if (result && recorder.Finish(tx, in result, refreshed: true) is { } footprint && footprints.Store(position, footprint, seededAt))
            {
                Blockchain.Metrics.PrewarmRefreshesStored++;
            }
            else
            {
                Blockchain.Metrics.PrewarmRefreshesFailed++;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Block processing reached the transaction.
            if (running) recorder.Discard();
            Blockchain.Metrics.PrewarmRefreshesCancelled++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A run that fails leaves the block's other refreshes to go, as a warm run does.
            if (running) recorder.Discard();
            Blockchain.Metrics.PrewarmRefreshesFailed++;
            if (ex is not (EvmException or OverflowException)) blockState.PreWarmer._logger.DebugError($"Error refreshing the pre-warm run of tx[{position}] {tx.Hash}", ex);
        }
        finally
        {
            if (running) recorder.Stop();
        }
    }

    /// <summary>Hands the storage writes of the transaction block processing just executed to the block's footprints; empty when it wrote none.</summary>
    internal void ReportExecutedWrites(ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> writes) =>
        Volatile.Read(ref _footprints)?.QueueExecuted(_mainThreadTxIndex, writes);

    /// <summary>Whether the block's footprints take the writes of the transactions block processing executes.</summary>
    internal bool TakesExecutedWrites => Volatile.Read(ref _footprints) is not null;

    /// <summary>For tests.</summary>
    internal BlockFootprints? Footprints => Volatile.Read(ref _footprints);

    internal const int MinCalldataWordsForAddressWarm = 8;
    internal const int MaxCalldataAddressesPerBlock = 4096;

    /// <summary>The distinct addresses the block's large calldata names as ABI words, in calldata order; the caller disposes the list.</summary>
    /// <remarks>
    /// Words are deduplicated as they are: an ABI address word is the address left-padded to 32 bytes, the
    /// <see cref="ValueHash256"/> that <see cref="Address.ToHash"/> builds, so a repeated word allocates nothing.
    /// Inclusion-list transactions are scanned after the block's own, as the sender and recipient pass covers them.
    /// Once <paramref name="cancellationToken"/> is cancelled, the scan stops and returns what it has collected.
    /// </remarks>
    internal static ArrayPoolList<Address>? CollectCalldataAddresses(Block block, CancellationToken cancellationToken = default)
    {
        PooledSet<ValueHash256>? seen = null;
        ArrayPoolList<Address>? addresses = null;
        try
        {
            int count = block.Transactions.Length + (block.InclusionListTransactions?.Length ?? 0);
            for (int i = 0; i < count; i++)
            {
                if (cancellationToken.IsCancellationRequested) return addresses;
                ReadOnlySpan<byte> data = AddressWarmer.TransactionAt(block, i).Data.Span;
                if (data.Length < 4 + MinCalldataWordsForAddressWarm * 32) continue;
                for (int offset = 4; offset + 32 <= data.Length; offset += 32)
                {
                    if (cancellationToken.IsCancellationRequested) return addresses;
                    ReadOnlySpan<byte> word = data.Slice(offset, 32);
                    if (!IsAddressWord(word) || !(seen ??= [with(64)]).Add(new ValueHash256(word))) continue;
                    (addresses ??= [with(64)]).Add(new Address(word[12..]));
                    if (addresses.Count == MaxCalldataAddressesPerBlock) return addresses;
                }
            }

            return addresses;
        }
        finally
        {
            seen?.Dispose();
        }
    }

    /// <summary>
    /// Reads the accounts in <paramref name="addresses"/> from <paramref name="start"/> up to <paramref name="end"/>, stopping
    /// once <paramref name="cancellationToken"/> is cancelled: the prewarming session drains this work before it ends.
    /// </summary>
    internal static void WarmCalldataRange<TState>(ArrayPoolList<Address> addresses, int start, int end, TState state,
        Action<TState, Address> warmUp, CancellationToken cancellationToken)
    {
        for (int i = start; i < end; i++)
        {
            if (cancellationToken.IsCancellationRequested) return;
            warmUp(state, addresses[i]);
        }
    }

    /// <summary>Whether a 32-byte word is an ABI address: the top twelve bytes zero and the address's top four bytes not all zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsAddressWord(ReadOnlySpan<byte> word)
    {
        // Bit i is set when byte i is zero.
        uint zeros = Vector256.Equals(Vector256.Create(word), Vector256<byte>.Zero).ExtractMostSignificantBits();
        return (zeros & 0xFFFu) == 0xFFFu && (zeros & 0xF000u) != 0xF000u;
    }

    private class AddressWarmer(ParallelOptions parallelOptions, Block block, IReleaseSpec spec, bool warmSystemAccessLists, bool warmCalldataAddresses, BlockCachePreWarmer preWarmer, ReadOnlyBlockAccessList? bal = null)
        : IThreadPoolWorkItem, IDisposable
    {
        private readonly Block Block = block;
        private readonly IReleaseSpec Spec = spec;
        private readonly BlockCachePreWarmer PreWarmer = preWarmer;
        private readonly ReadOnlyBlockAccessList? Bal = bal;
        private readonly bool WarmWithdrawals = bal is null && spec.WithdrawalsEnabled && block.Withdrawals?.Length > 0;
        private readonly ManualResetEventSlim _doneEvent = new(initialState: false);
        // Set when the sender and recipient fan-out may start; null when it is not held.
        private ManualResetEventSlim? _fanOutReleased;
        private bool _systemAccessListsWarmed;

        public bool HasBal => Bal is not null;

        /// <summary>Holds the sender and recipient fan-out until <see cref="ReleaseFanOut"/>; called before the warmer is queued.</summary>
        public void HoldFanOut() => _fanOutReleased = new ManualResetEventSlim(initialState: false);

        public void ReleaseFanOut() => _fanOutReleased?.Set();

        /// <summary>The coinbase whose account is warmed; the block's unless set.</summary>
        public Address? Beneficiary { get; set; } = block.Header.GasBeneficiary;

        /// <summary>Whether the system-contract hints were evaluated and warmed; false if the pass was cancelled or faulted.</summary>
        /// <remarks>Only meaningful after <see cref="Wait"/>, which orders this read after the warming thread's write.</remarks>
        public bool SystemAccessListsWarmed => Volatile.Read(ref _systemAccessListsWarmed);

        public void Wait() => _doneEvent.Wait();

        public void Dispose()
        {
            _doneEvent.Dispose();
            _fanOutReleased?.Dispose();
        }

        void IThreadPoolWorkItem.Execute()
        {
            try
            {
                if (parallelOptions.CancellationToken.IsCancellationRequested) return;
                WarmupAddresses(parallelOptions, Block);
            }
            catch (Exception ex)
            {
                PreWarmer._logger.DebugError("Error pre-warming addresses", ex);
            }
            finally
            {
                _doneEvent.Set();
            }
        }

        private void WarmupAddresses(ParallelOptions parallelOptions, Block block)
        {
            if (parallelOptions.CancellationToken.IsCancellationRequested) return;

            ObjectPool<IPrewarmerEnv> envPool = PreWarmer._envPool;
            try
            {
                using ArrayPoolList<Address>? senders = CollectInclusionListSenders(block, parallelOptions.CancellationToken);
                Address? beneficiary = Beneficiary;
                if (warmSystemAccessLists || beneficiary is not null || WarmWithdrawals || senders is { Count: > 0 })
                {
                    IPrewarmerEnv env = envPool.Get();
                    try
                    {
                        using IReadOnlyTxProcessingScope scope = env.BuildAtTarget(block.Header);

                        // First, on this worker and scope: the backend decides from a few cached probes, so a cached
                        // block costs only those, and a cold one has its reads in flight before the warm passes.
                        // It reuses this guard's scope rather than opening its own: every block after the merge
                        // names a fee recipient, so the guard holds. With a block access list, HintBal prefetches
                        // the whole read set instead.
                        if (Bal is null && scope.WorldState.SupportsPrefetch) PrefetchKnownState(block, scope.WorldState, parallelOptions.CancellationToken);

                        if (senders is { Count: > 0 } && scope.WorldState.SupportsPrefetch)
                        {
                            // Prefetch may compact its input. The warm pass still needs every sender.
                            using ArrayPoolListRef<Address> hints = new(senders.AsSpan());
                            scope.WorldState.Prefetch(hints.AsSpan(), [], parallelOptions.CancellationToken);
                        }

                        WarmupSender(beneficiary, null, scope.WorldState);

                        if (WarmWithdrawals)
                        {
                            // Withdrawal recipients are applied at block end; warming them here rather than after
                            // every transaction keeps their account reads off the main thread on dense blocks.
                            // Cancellation-responsive so an oversized list can't stall the end-of-block join.
                            foreach (Withdrawal withdrawal in block.Withdrawals!)
                            {
                                if (parallelOptions.CancellationToken.IsCancellationRequested) break;
                                WarmupSender(withdrawal.Address, null, scope.WorldState);
                            }
                        }

                        if (warmSystemAccessLists)
                        {
                            // Evaluated here rather than up front: the hints read state, and the only world state with an
                            // open scope on the speculative path is this env's own.
                            if (WarmupSystemAccessLists(env.SystemAccessLists, scope.WorldState))
                            {
                                Volatile.Write(ref _systemAccessListsWarmed, true);
                            }
                        }
                    }
                    finally
                    {
                        envPool.Return(env);
                    }
                }

                // BAL warmup is driven from BlockProcessor.HintBal; skip speculative warming here.
                if (Bal is null)
                {
                    // One pass over the recipients and the senders recovered by now. A sender that lands later is not
                    // lost: the transaction fan-out claims its transaction as it arrives and reads the account when it
                    // executes it, which is the warm this pass would give it. Repeating the pass for late senders would
                    // build a scope per worker and join a fan-out per repeat to warm accounts the fan-out warms anyway.
                    // Below MinTransactionsForReactiveWarming there is no fan-out, and there a late sender costs the
                    // main thread one account read.
                    // In ranges, as WarmDiscoveredStorage does: an iteration per transaction would put one interlocked
                    // increment per transaction on the fan-out's shared index, which on a dense block is thousands of
                    // contended writes to one cache line for a few nanoseconds of work each.
                    _fanOutReleased?.Wait(parallelOptions.CancellationToken);
                    int count = block.Transactions.Length + (block.InclusionListTransactions?.Length ?? 0);
                    int rangeSize = Math.Max(16, count / (parallelOptions.MaxDegreeOfParallelism * 4));
                    WarmingState<(Block Block, int RangeSize, int Count)> baseState = new(envPool, (block, rangeSize, count), block.Header);
                    ParallelUnbalancedWork.For(
                        0,
                        (count + rangeSize - 1) / rangeSize,
                        parallelOptions,
                        baseState.InitThreadState,
                        static (range, state) =>
                        {
                            (Block block, int rangeSize, int count) = state.Payload;
                            IWorldState worldState = state.Scope!.WorldState;
                            int end = Math.Min((range + 1) * rangeSize, count);
                            for (int i = range * rangeSize; i < end; i++)
                            {
                                Transaction tx = TransactionAt(block, i);
                                WarmupSender(tx.SenderAddress, tx.To, worldState);
                            }

                            return state;
                        },
                        WarmingState<(Block, int, int)>.FinallyAction);

                    if (warmCalldataAddresses) WarmCalldataAddresses(parallelOptions, block, envPool);
                }
                else if (senders is { Count: > 0 })
                {
                    WarmAddresses(parallelOptions, block, envPool, senders, WarmInclusionListSender);
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore, block completed cancel
            }
        }

        private void WarmInclusionListSender(IWorldState state, Address sender)
        {
            if (state.TryGetAccount(sender, out AccountStruct account) && account.HasCode)
            {
                if (PreWarmer._preBlockCaches.CodePrefetcher is { } prefetcher) prefetcher.Enqueue(account.CodeHash);
                else _ = state.GetCode(account.CodeHash);
            }
        }

        private ArrayPoolList<Address>? CollectInclusionListSenders(Block block, CancellationToken token)
        {
            if (Bal is null || !InclusionListValidator.HasRoom(block, block.InclusionListTransactions, Spec)) return null;
            ArrayPoolList<Address>? senders = null;
            foreach (Transaction tx in block.InclusionListTransactions!)
            {
                if (token.IsCancellationRequested) break;
                // Included senders are already declared in the BAL and warmed by HintBal.
                if (tx.SenderAddress is { } sender && InclusionListValidator.IsCandidate(tx, block, Spec) && !Bal.HasAccount(sender))
                    (senders ??= [with(4)]).Add(sender);
            }
            if (senders is not null)
                senders.Truncate(senders.AsSpan().SortUnique(default(AddressComparer)).Length);
            return senders;
        }

        /// <summary>
        /// Starts one asynchronous batched read of every account and slot known before execution: senders,
        /// recipients, declared access lists, the beneficiary and withdrawal recipients. The warm passes that follow
        /// read the same keys one at a time; with their disk reads already overlapped they find the blocks cached.
        /// </summary>
        private void PrefetchKnownState(Block block, IWorldState worldState, CancellationToken token)
        {
            int count = block.Transactions.Length + (block.InclusionListTransactions?.Length ?? 0);
            PayloadStatePrefetch? hints = PayloadStatePrefetch.For(block, worldState);
            int accountCapacity = 2 * count + 1 + (WarmWithdrawals ? block.Withdrawals!.Length : 0) + (hints?.Accounts.Length ?? 0);
            int slotCapacity = hints?.Slots.Length ?? 0;
            for (int i = 0; i < count; i++)
            {
                if (TransactionAt(block, i).AccessList is { IsEmpty: false } accessList)
                {
                    (int addresses, int storageKeys) = accessList.Count;
                    accountCapacity += addresses;
                    slotCapacity += storageKeys;
                }
            }

            // Filled once at the exact bound, then sorted and deduplicated in place: no set, no second copy.
            Address[] accounts = ArrayPool<Address>.Shared.Rent(accountCapacity);
            StorageCell[] slots = ArrayPool<StorageCell>.Shared.Rent(slotCapacity);
            try
            {
                hints?.Accounts.CopyTo(accounts, 0);
                hints?.Slots.CopyTo(slots, 0);
                int accountCount = hints?.Accounts.Length ?? 0;
                int slotCount = hints?.Slots.Length ?? 0;
                for (int i = 0; i < count; i++)
                {
                    if ((i & 0x3F) == 0 && token.IsCancellationRequested) return;
                    Transaction tx = TransactionAt(block, i);
                    if (tx.SenderAddress is { } sender) accounts[accountCount++] = sender;
                    if (tx.To is { } recipient) accounts[accountCount++] = recipient;
                    if (tx.AccessList is { IsEmpty: false } accessList)
                    {
                        foreach ((Address address, AccessList.StorageKeysEnumerable storages) in accessList)
                        {
                            accounts[accountCount++] = address;
                            foreach (UInt256 storage in storages) slots[slotCount++] = new StorageCell(address, in storage);
                        }
                    }
                }

                if (Beneficiary is { } beneficiary) accounts[accountCount++] = beneficiary;
                if (WarmWithdrawals)
                {
                    foreach (Withdrawal withdrawal in block.Withdrawals!) accounts[accountCount++] = withdrawal.Address;
                }

                Span<Address> uniqueAccounts = accounts.AsSpan(0, accountCount).SortUnique(default(AddressComparer));
                // Sorting by account also keeps each account's slots adjacent, so its hash is computed once.
                Span<StorageCell> uniqueSlots = slots.AsSpan(0, slotCount).SortUnique(default(StorageCellComparer));
                if (uniqueAccounts.IsEmpty && uniqueSlots.IsEmpty) return;
                worldState.Prefetch(uniqueAccounts, uniqueSlots, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A prefetch only warms caches; the warm passes that follow read and report on their own.
                PreWarmer._logger.DebugError("Error prefetching transaction state", ex);
            }
            finally
            {
                ArrayPool<Address>.Shared.Return(accounts, clearArray: true);
                ArrayPool<StorageCell>.Shared.Return(slots, clearArray: true);
            }
        }

        /// <summary>Indexes past the block transactions address inclusion-list ones, which may be promoted into the block.</summary>
        internal static Transaction TransactionAt(Block block, int i)
        {
            Transaction[] txs = block.Transactions;
            return i < txs.Length ? txs[i] : block.InclusionListTransactions![i - txs.Length];
        }

        /// <summary>Warms every system-contract hint.</summary>
        /// <returns>Whether all of them landed.</returns>
        /// <remarks>
        /// Tolerates a pruned root the same way <see cref="WarmupSender"/> does: losing a hint costs a cold read, it is
        /// not a reason to abandon the rest of the pass. The hints are plugin-supplied, so any other failure is
        /// contained here as well rather than costing the pass its transaction warming too.
        /// </remarks>
        private bool WarmupSystemAccessLists(ReadOnlySpan<IHasAccessList> systemAccessLists, IWorldState worldState)
        {
            bool warmed = true;
            CancellationToken token = parallelOptions.CancellationToken;
            foreach (IHasAccessList systemAccessList in systemAccessLists)
            {
                // The hints are plugin-supplied and read state, so bound them on the token the way the transaction
                // and withdrawal loops are: this warmer is joined on the way into block processing.
                if (token.IsCancellationRequested) return false;
                try
                {
                    if (systemAccessList.GetAccessList(Block, Spec) is AccessList list) worldState.WarmUp(list, token);
                }
                catch (MissingTrieNodeException)
                {
                    warmed = false;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    PreWarmer._logger.DebugError($"Error pre-warming the {systemAccessList.GetType().Name} access list", ex);
                    warmed = false;
                }
            }

            return warmed;
        }

        /// <summary>
        /// Reads the accounts that large calldata names as ABI address words, all of them across the fan-out.
        /// </summary>
        /// <remarks>
        /// A batch transfer lists its recipients in calldata and touches each one, and the transaction warm reads them
        /// one after another in a single job, which a chain of such transactions leaves far behind the main thread. A
        /// word counts as an address when its top twelve bytes are zero and the address's top four bytes are not. This is
        /// a heuristic that excludes small integers, which is what offsets, lengths and most amounts are; a larger value
        /// can still pass (a uint256 of 2^128 does), and a word that only looks like an address costs one account read.
        /// </remarks>
        private static void WarmCalldataAddresses(ParallelOptions parallelOptions, Block block, ObjectPool<IPrewarmerEnv> envPool)
        {
            CancellationToken token = parallelOptions.CancellationToken;
            if (token.IsCancellationRequested) return;
            using ArrayPoolList<Address>? addresses = CollectCalldataAddresses(block, token);
            if (addresses is null || token.IsCancellationRequested) return;

            WarmAddresses(parallelOptions, block, envPool, addresses, static (state, address) => WarmupSender(address, null, state));
        }

        private static void WarmAddresses(ParallelOptions parallelOptions, Block block, ObjectPool<IPrewarmerEnv> envPool, ArrayPoolList<Address> addresses,
            Action<IWorldState, Address> warm)
        {
            CancellationToken token = parallelOptions.CancellationToken;
            int rangeSize = Math.Max(8, addresses.Count / (parallelOptions.MaxDegreeOfParallelism * 4));
            WarmingState<(ArrayPoolList<Address>, int, CancellationToken, Action<IWorldState, Address>)> baseState = new(envPool, (addresses, rangeSize, token, warm), block.Header);
            ParallelUnbalancedWork.For(
                0,
                (addresses.Count + rangeSize - 1) / rangeSize,
                parallelOptions,
                baseState.InitThreadState,
                static (range, state) =>
                {
                    (ArrayPoolList<Address> addresses, int rangeSize, CancellationToken token, Action<IWorldState, Address> warm) = state.Payload;
                    WarmCalldataRange(addresses, range * rangeSize, Math.Min((range + 1) * rangeSize, addresses.Count), state.Scope!.WorldState, warm, token);
                    return state;
                },
                WarmingState<(ArrayPoolList<Address>, int, CancellationToken, Action<IWorldState, Address>)>.FinallyAction);
        }

        internal static void WarmupSender(Address? sender, Address? to, IWorldState worldState)
        {
            try
            {
                if (sender is not null)
                {
                    worldState.WarmUp(sender);
                }

                if (to is not null)
                {
                    worldState.WarmUp(to);
                }
            }
            catch (MissingTrieNodeException ex)
            {
                ILogger logger = Static.LogManager.GetClassLogger<BlockCachePreWarmer>();
                if (logger.IsTrace) logger.Trace($"Skipped warming {sender} and {to}: {ex.Message}");
            }
        }
    }

    private readonly struct WarmingState<TPayload>(ObjectPool<IPrewarmerEnv> envPool, TPayload payload, BlockHeader target) : IDisposable
    {
        public static Action<WarmingState<TPayload>> FinallyAction { get; } = DisposeThreadState;

        private readonly ObjectPool<IPrewarmerEnv> EnvPool = envPool;
        private readonly IPrewarmerEnv? Env;
        public readonly TPayload Payload = payload;
        public readonly IReadOnlyTxProcessingScope? Scope;

        private WarmingState(ObjectPool<IPrewarmerEnv> envPool, TPayload payload, BlockHeader target, IPrewarmerEnv env, IReadOnlyTxProcessingScope scope) : this(envPool, payload, target)
        {
            Env = env;
            Scope = scope;
        }

        public WarmingState<TPayload> InitThreadState()
        {
            IPrewarmerEnv env = EnvPool.Get();
            try
            {
                return new(EnvPool, Payload, target, env, scope: env.BuildAtTarget(target));
            }
            catch
            {
                EnvPool.Return(env);
                throw;
            }
        }

        public void Dispose()
        {
            Scope?.Dispose();
            if (Env is not null)
            {
                EnvPool.Return(Env);
            }
        }

        private static void DisposeThreadState(WarmingState<TPayload> state) => state.Dispose();
    }

    /// <summary>
    /// Pool policy for the <see cref="IPrewarmerEnv"/> instances used by the prewarmer.
    /// </summary>
    internal class ReadOnlyTxProcessingEnvPooledObjectPolicy(PrewarmerEnvFactory envFactory, PreBlockCaches _preBlockCaches) : IPooledObjectPolicy<IPrewarmerEnv>
    {
        public IPrewarmerEnv Create() => envFactory.Create(_preBlockCaches);

        /// <remarks>
        /// Always returns true — the env is valid for reuse. The pool that owns this policy
        /// must call <see cref="IDisposable.Dispose"/> on any item it cannot retain; failing
        /// to do so leaks resources held by the env for the lifetime of the process.
        /// </remarks>
        public bool Return(IPrewarmerEnv obj) => true;
    }

    /// <param name="Recovery">The sender recovery still running for the block, or <c>null</c> when every sender is final.</param>
    private record BlockState(BlockCachePreWarmer PreWarmer, Block Block, IReleaseSpec Spec, ISet<Hash256>? SpeculativelyWarmed = null, ISenderRecoveryProgress? Recovery = null)
        : IColdReadHandler
    {
        private ConcurrentQueue<ParallelUnbalancedWork.BackgroundWork>? _discoveryHandOffs;
        private StrongBox<int>? _handOffCells;
        private int _handOffClaims;

        /// <summary>Whether a warm caught in cold reads hands its transaction to discovery.</summary>
        public bool HandsColdChainsToDiscovery { get; init; }

        /// <summary>
        /// Whether the block reads ahead of block processing (<see cref="IBlocksConfig.PreWarmInFlightReadAhead"/>): its
        /// reads past the caches start an in-flight read-ahead, and its discovery keeps a transaction block processing is
        /// executing, stops a run once block processing has finished its transaction, repeats with zero a run that reverts
        /// with every placeholder, and seeds its runs with what the block's earlier transactions wrote.
        /// </summary>
        public bool ReadsAhead { get; init; }

        /// <summary>The token the block's warms and their hand-offs stop on.</summary>
        public CancellationToken Token { get; init; }

        public BlockFootprints? Footprints { get; set; }

        /// <summary>Runs the workers can skip even before seeding reaches their positions.</summary>
        public SeededRuns? Seeded { get; set; }

        /// <summary>The address warmer whose sender and recipient fan-out waits for the transaction workers to be queued.</summary>
        public AddressWarmer? FanOutAfterWorkers { get; set; }

        /// <summary>For a mempool pass, where its runs' footprints go.</summary>
        public MempoolFootprints? Recording { get; set; }

        void IColdReadHandler.OnColdReads(int index, object? item) => PreWarmer.HandToDiscovery(index, (Transaction)item!, this);

        /// <summary>Created on the first hand-off: most blocks have none.</summary>
        public void AddDiscoveryHandOff(ParallelUnbalancedWork.BackgroundWork work) =>
            LazyInitializer.EnsureInitialized(ref _discoveryHandOffs).Enqueue(work);

        /// <summary>The transactions the block's up-front discovery runs; set before any warm starts.</summary>
        public List<(int Index, Transaction Tx)>? UpFrontDiscovery { get; set; }

        private volatile bool _upFrontDiscoveryEnded;

        /// <summary>Whether the block's up-front discovery, if it has one, has returned.</summary>
        public bool UpFrontDiscoveryEnded
        {
            get => _upFrontDiscoveryEnded;
            set => _upFrontDiscoveryEnded = value;
        }

        public bool IsDiscoveredUpFront(int txIndex)
        {
            if (UpFrontDiscovery is not { } candidates) return false;
            foreach ((int index, Transaction _) in candidates)
            {
                if (index == txIndex) return true;
            }

            return false;
        }

        /// <summary>Whether the block may hand one more transaction to discovery.</summary>
        public bool TryClaimDiscoveryHandOff() => Interlocked.Increment(ref _handOffClaims) <= MaxDiscoveryCandidates;

        private const int Draining = 1;
        private const int WorkerRequested = 2;
        private int _refreshState;
        private ParallelUnbalancedWork.BackgroundWork? _refreshing;

        public bool TryClaimDrain() => Interlocked.CompareExchange(ref _refreshState, Draining, 0) == 0;

        // A request racing the drain either starts the worker itself or leaves the request for the helper.
        public bool TryRequestRefreshing() => Interlocked.Exchange(ref _refreshState, WorkerRequested) == 0;

        public bool ReleaseDrain() => Interlocked.Exchange(ref _refreshState, 0) == WorkerRequested;

        public void SetRefreshing(ParallelUnbalancedWork.BackgroundWork work) => Volatile.Write(ref _refreshing, work);

        /// <summary>Waits for the refresh worker, if one started; it ends with the block's transactions, or once it has nothing left in a pass waited on before them.</summary>
        public void JoinRefreshing()
        {
            if (Interlocked.Exchange(ref _refreshing, null) is not { } work) return;
            using (work) work.WaitForCompletion();
        }

        /// <summary>The cells the block's hand-offs may still discover between them.</summary>
        public StrongBox<int> HandOffCells => LazyInitializer.EnsureInitialized(ref _handOffCells, static () => new StrongBox<int>(MaxDiscoveredCells));

        /// <summary>Waits for every hand-off; one that faults is rethrown only after the rest are joined.</summary>
        public void JoinDiscoveryHandOffs()
        {
            ConcurrentQueue<ParallelUnbalancedWork.BackgroundWork>? handOffs = Volatile.Read(ref _discoveryHandOffs);
            if (handOffs is null) return;
            List<Exception>? faults = null;
            while (handOffs.TryDequeue(out ParallelUnbalancedWork.BackgroundWork? work))
            {
                try
                {
                    work.WaitForCompletion();
                }
                catch (Exception e)
                {
                    (faults ??= []).Add(e);
                }
                finally
                {
                    work.Dispose();
                }
            }

            if (faults is not null) throw new AggregateException(faults);
        }
    }

    /// <summary>
    /// What the transaction-warming workers share, owned by the prewarmer and loaded with one block at a time: the
    /// jobs grouped up front, taken in order; the unclaimed bitmap that a single elected worker sweeps into late
    /// waves as senders arrive; the parked workers a wave of late senders is warmed with; and the degree that bounds
    /// them all.
    /// </summary>
    private sealed class WarmupQueue : IDisposable
    {
        public readonly BlockCachePreWarmer PreWarmer;
        private readonly Action<int> _runWorker;
        private readonly Action _workersCompleted;
        private readonly GroupingScratch _scratch = new();
        private readonly Lock _parkedLock = new();
        // Monitor rather than an event: the last helper out pulses under the gate and the join checks the count
        // under it too, so there is no window for a lost wake and nothing to dispose.
        private readonly object _helpersGate = new();
        private readonly Queue<ParallelUnbalancedWork.BackgroundWork> _helperWork = new();
        private TxWarmupWorker? _parked;
        private int _inUse;

        // The loaded block. Cleared on unload so the queue pins nothing between blocks.
        public BlockState BlockState { get; private set; } = null!;
        public CancellationToken Token { get; private set; }
        public CancellationTxTracer Tracer { get; private set; } = null!;
        public int Degree { get; private set; }
        private int _maxDegree;
        private Transaction[] _txs = [];
        private ISet<Hash256>? _speculativelyWarmed;
        // The mempool runs a transaction is left to; null when those are warmed.
        private SeededRuns? _seeded;
        // Pre-sized to _txCount at Load so late waves append in place without resizing under concurrent readers.
        private WarmupJob[] _jobs = [];
        // Bit i is 1 while transaction i is unclaimed, 0 once claimed by Load or a late wave regroup.
        private ulong[] _unclaimed = [];
        private int _txCount;
        private int _wordCount;
        private int _initialJobCount;
        // Initial jobs taken from the front in the low half, from the back in the high half; see TryClaimJob.
        private long _jobsTaken;
        // Late-wave jobs occupy _jobs[_initialJobCount .. _totalJobCount) and are claimed sequentially via _lateJobNext.
        private int _totalJobCount;
        private int _lateJobNext;
        // Single-worker election flag for sweeping newly recovered transactions into the next late wave.
        private int _regrouping;
        private int _firstUnclaimedWord;
        private int _remainingUnclaimed;
        private int _regroupedAtRecovered;
        private bool _regroupedAfterCompletion;
        private int _nearJobsCompleted;
        // Near initial jobs completed before the last empty untracked sweep, or -1 when none has run dry yet.
        private int _emptySweepAtCompleted;
        private int _lateRegroupCount;
        private int _waiter;
        private int _active;
        private int _helpers;
        private bool _initialWorkersComplete = true;

        public WarmupQueue(BlockCachePreWarmer preWarmer)
        {
            PreWarmer = preWarmer;
            _runWorker = RunWorker;
            _workersCompleted = WorkersCompleted;
        }

        /// <summary><c>true</c> when the caller now owns the queue; it is handed back by <see cref="Unload"/>.</summary>
        public bool TryAcquire() => Interlocked.CompareExchange(ref _inUse, 1, 0) == 0;

        /// <summary>Loads the block and groups its transactions; returns the jobs plus the transactions still awaiting recovery.</summary>
        public int Load(BlockState blockState, int txCount, ParallelOptions parallelOptions)
        {
            BlockState = blockState;
            Token = parallelOptions.CancellationToken;
            Tracer = new(NullTxTracer.Instance, Token);
            int maxDegree = parallelOptions.MaxDegreeOfParallelism;
            _maxDegree = maxDegree;
            Degree = maxDegree > 0 ? maxDegree : PreWarmer._concurrencyLevel;
            _txs = blockState.Block.Transactions;
            _speculativelyWarmed = blockState.SpeculativelyWarmed;
            _seeded = blockState.Seeded;
            _txCount = txCount;
            _wordCount = UnclaimedWordCount(txCount);
            _jobs = ArrayPool<WarmupJob>.Shared.Rent(txCount);
            _unclaimed = ArrayPool<ulong>.Shared.Rent(_wordCount);
            InitUnclaimed(_unclaimed.AsSpan(0, _wordCount), txCount);

            ISenderRecoveryProgress? recovery = blockState.Recovery;
            bool completedBefore = recovery?.IsCompleted ?? true;
            int recoveredBefore = recovery?.Recovered ?? 0;

            int firstWord = 0;
            int initialJobs = GroupTransactionsBySender(
                blockState.Block,
                maxDegree,
                _speculativelyWarmed,
                _seeded,
                PreWarmer.MainThreadTxIndex,
                _unclaimed,
                _wordCount,
                ref firstWord,
                out int claimedCount,
                _scratch,
                _jobs.AsSpan(0, txCount));

            _initialJobCount = initialJobs;
            _jobsTaken = 0;
            _totalJobCount = initialJobs;
            _lateJobNext = initialJobs;
            _regrouping = 0;
            _firstUnclaimedWord = firstWord;
            _remainingUnclaimed = txCount - claimedCount;
            _regroupedAtRecovered = recoveredBefore;
            _regroupedAfterCompletion = completedBefore;
            _nearJobsCompleted = 0;
            _emptySweepAtCompleted = -1;
            _lateRegroupCount = 0;
            _waiter = 0;
            _active = 0;
            _helpers = 0;
            int pending = initialJobs + (recovery is null ? 0 : _remainingUnclaimed);
            // Without a recovery in flight, only a worker's sweep finds a sender that lands after grouping. Where every
            // known sender was left to a speculative warm or a mempool run, one worker still runs that sweep.
            return pending == 0 && claimedCount > 0 && _remainingUnclaimed > 0 ? 1 : pending;
        }

        public void RunWorkers(int count)
        {
            if (count == 1)
            {
                BlockState.FanOutAfterWorkers?.ReleaseFanOut();
                RunWorker(0);
                return;
            }

            // Cancellation is handled by Drain: every scheduled slot must retire before the join completes.
            ParallelOptions options = new() { MaxDegreeOfParallelism = count };
            _initialWorkersComplete = false;
            try
            {
                using ParallelUnbalancedWork.BackgroundWork workers = ParallelUnbalancedWork.BackgroundFor(
                    1, count, options, _runWorker, _workersCompleted);
                // Queued behind the workers, the sender and recipient fan-out takes what of the budget they leave.
                BlockState.FanOutAfterWorkers?.ReleaseFanOut();
                RunWorker(0);
                // The caller must assist late helpers before joining the initial workers: those workers can
                // still be busy while a helper needs the caller's otherwise idle share of the budget.
                WaitForHelpers(workers);
                workers.WaitForCompletion();
            }
            finally
            {
                WorkersCompleted();
            }
        }

        private void RunWorker(int slot)
        {
            try
            {
                TxWarmupWorker worker = RentAttached();
                try { worker.Drain(slot); }
                finally { worker.Park(); }
            }
            catch (OperationCanceledException)
            {
                // Block processing has finished warming.
            }
            catch (Exception ex)
            {
                PreWarmer._logger.DebugError("Error pre-warming transactions", ex);
            }
        }

        private void WorkersCompleted()
        {
            lock (_helpersGate)
            {
                _initialWorkersComplete = true;
                Monitor.PulseAll(_helpersGate);
            }
        }

        /// <summary>Joins the helpers, takes the job lists back, drops every reference to the block and hands the queue back.</summary>
        public void Unload()
        {
            WaitForHelpers();
            int totalJobs = _totalJobCount;
            PreWarmer.LastTransactionJobCount = totalJobs;
            WarmupJob[] jobs = _jobs;
            if (jobs.Length > 0)
            {
                _scratch.ReturnJobs(jobs.AsSpan(0, totalJobs));
                Array.Clear(jobs, 0, totalJobs);
                ArrayPool<WarmupJob>.Shared.Return(jobs);
                _jobs = [];
            }

            ulong[] unclaimed = _unclaimed;
            if (unclaimed.Length > 0)
            {
                ArrayPool<ulong>.Shared.Return(unclaimed);
                _unclaimed = [];
            }

            BlockState = null!;
            Token = default;
            Tracer = null!;
            _txs = [];
            _speculativelyWarmed = null;
            _seeded = null;
            _txCount = 0;
            _wordCount = 0;
            _initialJobCount = 0;
            _totalJobCount = 0;
            _lateJobNext = 0;
            _remainingUnclaimed = 0;
            Volatile.Write(ref _inUse, 0);
        }

        /// <summary>
        /// Whether every remaining transaction in <paramref name="job"/> has a stored footprint or an eligible mempool run.
        /// </summary>
        public bool IsSeeded(in WarmupJob job) => job.IsSeeded(_seeded, PreWarmer);

        /// <summary>
        /// Takes the next initial job from the front - the heavy jobs, then block order, which is what the processing
        /// thread reaches first - or, for a worker on an efficiency core, from the back, which it reaches last.
        /// </summary>
        public bool TryTakeJob(bool fromBack, out WarmupJob job)
        {
            if (TryClaimJob(ref _jobsTaken, _initialJobCount, fromBack, out int index))
            {
                job = _jobs[index];
                return true;
            }

            job = default;
            return false;
        }

        /// <summary>
        /// Claims the next job from the late-wave queue, or elects one worker via CAS to sweep newly recovered
        /// transactions into a new batch of grouped jobs when the queue is dry and recovery has advanced.
        /// </summary>
        /// <param name="forceRegroup">
        /// <see langword="true"/> after <see cref="WaitForArrival"/> directly observed a ready unclaimed sender,
        /// ensuring a sweep runs even when <see cref="ISenderRecoveryProgress.Recovered"/> has not flushed its batch yet.
        /// </param>
        /// <param name="job">The claimed late-wave job, when this method returns <see langword="true"/>.</param>
        /// <param name="remaining">How many late-wave jobs remained in the queue behind <paramref name="job"/>.</param>
        public bool TryTakeLateJob(bool forceRegroup, out WarmupJob job, out int remaining)
        {
            while (!Token.IsCancellationRequested)
            {
                if (TryClaimLateJob(out job, out remaining)) return true;

                if (Volatile.Read(ref _regrouping) != 0)
                {
                    WaitForRegroup();
                    continue;
                }

                if (Volatile.Read(ref _remainingUnclaimed) == 0)
                {
                    // Re-check once: a concurrent final regroup publishes _totalJobCount before zeroing _remainingUnclaimed.
                    return TryClaimLateJob(out job, out remaining);
                }

                if (!forceRegroup && !ShouldRegroup()) break;

                if (Interlocked.CompareExchange(ref _regrouping, 1, 0) != 0) continue;

                bool published;
                try
                {
                    published = HasPendingLateJobs()
                        || (Volatile.Read(ref _remainingUnclaimed) != 0
                            && (forceRegroup || ShouldRegroup())
                            && RegroupLateWaveLocked() > 0);
                }
                finally
                {
                    Volatile.Write(ref _regrouping, 0);
                }

                if (published)
                {
                    forceRegroup = false;
                    continue;
                }

                break;
            }

            job = default;
            remaining = 0;
            return false;
        }

        private bool TryClaimLateJob(out WarmupJob job, out int remaining)
        {
            while (true)
            {
                int total = Volatile.Read(ref _totalJobCount);
                int next = Volatile.Read(ref _lateJobNext);
                if (next >= total)
                {
                    job = default;
                    remaining = 0;
                    return false;
                }

                if (Interlocked.CompareExchange(ref _lateJobNext, next + 1, next) == next)
                {
                    job = _jobs[next];
                    remaining = total - (next + 1);
                    return true;
                }
            }
        }

        private bool HasPendingLateJobs() => Volatile.Read(ref _lateJobNext) < Volatile.Read(ref _totalJobCount);

        public int LateRegroupCount => Volatile.Read(ref _lateRegroupCount);

        public void CompleteNearInitialJobs(int count) => Interlocked.Add(ref _nearJobsCompleted, count);

        private bool ShouldRegroup()
        {
            ISenderRecoveryProgress? recovery = BlockState.Recovery;
            if (recovery is null)
            {
                // Coalesce empty sweeps across draining workers: run once when a worker first runs dry, and at most
                // once more after all near initial jobs finish in case a displaced recovery landed senders meanwhile.
                int emptyAt = Volatile.Read(ref _emptySweepAtCompleted);
                if (emptyAt < 0) return true;
                int nearJobs = (int)Volatile.Read(ref _jobsTaken);
                return emptyAt < nearJobs && Volatile.Read(ref _nearJobsCompleted) >= nearJobs;
            }
            if (recovery.Recovered != Volatile.Read(ref _regroupedAtRecovered)) return true;
            return recovery.IsCompleted && !Volatile.Read(ref _regroupedAfterCompletion);
        }

        private int RegroupLateWaveLocked()
        {
            ISenderRecoveryProgress? recovery = BlockState.Recovery;
            // Read completion and progress before scanning so any sender published mid-scan either joins this wave
            // or advances Recovered/IsCompleted beyond what we record here.
            bool completedBefore = recovery?.IsCompleted ?? true;
            int recoveredBefore = recovery?.Recovered ?? 0;
            int nearCompletedBefore = recovery is null ? Volatile.Read(ref _nearJobsCompleted) : 0;

            int start = _totalJobCount;
            int firstWord = _firstUnclaimedWord;
            int added = GroupTransactionsBySender(
                BlockState.Block,
                _maxDegree,
                _speculativelyWarmed,
                _seeded,
                PreWarmer.MainThreadTxIndex,
                _unclaimed,
                _wordCount,
                ref firstWord,
                out int claimedCount,
                _scratch,
                _jobs.AsSpan(start, _txCount - start));

            if (claimedCount > 0) BlockState.Footprints?.NotifySendersRecovered();

            // Publish _totalJobCount before lowering _remainingUnclaimed so a concurrent reader observing
            // _remainingUnclaimed == 0 is guaranteed to see the final wave's jobs when it re-checks the queue.
            if (added > 0)
            {
                Volatile.Write(ref _totalJobCount, start + added);
            }

            if (firstWord != _firstUnclaimedWord)
            {
                Volatile.Write(ref _firstUnclaimedWord, firstWord);
            }

            if (claimedCount > 0)
            {
                Volatile.Write(ref _remainingUnclaimed, _remainingUnclaimed - claimedCount);
            }

            if (recovery is null)
            {
                Volatile.Write(ref _emptySweepAtCompleted, added == 0 ? nearCompletedBefore : -1);
            }
            else
            {
                Volatile.Write(ref _regroupedAtRecovered, recoveredBefore);
                if (completedBefore) Volatile.Write(ref _regroupedAfterCompletion, true);
            }
            Volatile.Write(ref _lateRegroupCount, _lateRegroupCount + 1);
            return added;
        }

        private void WaitForRegroup()
        {
            SpinWait spinner = default;
            while (Volatile.Read(ref _regrouping) != 0 && !Token.IsCancellationRequested)
            {
                spinner.SpinOnce(sleep1Threshold: -1);
            }
        }

        /// <summary>The one worker that stays behind for stragglers; the rest are parked.</summary>
        public bool TryBecomeWaiter() => Interlocked.CompareExchange(ref _waiter, 1, 0) == 0;

        /// <summary>A worker of the fan-out is draining; it counts against the degree until it leaves.</summary>
        public void Enter() => Interlocked.Increment(ref _active);

        public void Leave() => Interlocked.Decrement(ref _active);

        /// <summary>
        /// Queues a helper for each job that is ready with no worker free for it, never beyond the degree the fan-out
        /// was given. The fan-out's own workers are parked as soon as they run dry and its range is spent once they
        /// have, so this is what gives a wave of late senders its parallelism back. A helper is a parked worker when
        /// there is one, rents its env on its own thread rather than the recruiter's, and is parked again as soon as
        /// nothing is ready, so no thread waits on the pool that recovery needs.
        /// </summary>
        /// <remarks>
        /// The block joins helpers on <c>_helpers</c>, so the count is only raised once the helper exists and is
        /// lowered again if it cannot be queued: a count left high would hold the join, and with it the processing
        /// thread at the top of the next block, forever.
        /// </remarks>
        public void Recruit(int wanted)
        {
            if (Volatile.Read(ref _active) >= Degree) return;

            while (wanted-- > 0)
            {
                // A helper queued for a block that is already done would only be dispatched behind the pool's other
                // work to find its token cancelled, and the block's join would wait for that; the join sits on the
                // processing thread.
                if (Token.IsCancellationRequested || Volatile.Read(ref _active) >= Degree) return;

                TxWarmupWorker helper = Rent();
                if (Interlocked.Increment(ref _active) > Degree)
                {
                    Interlocked.Decrement(ref _active);
                    Park(helper);
                    return;
                }

                Interlocked.Increment(ref _helpers);
                try
                {
                    ParallelUnbalancedWork.BackgroundWork work = ParallelUnbalancedWork.BackgroundFor(
                        0, 1, HelperOptions, _ => helper.Execute());
                    lock (_helpersGate)
                    {
                        _helperWork.Enqueue(work);
                        Monitor.PulseAll(_helpersGate);
                    }
                }
                catch
                {
                    Park(helper);
                    HelperExited();
                    throw;
                }
            }
        }

        public void HelperExited()
        {
            Interlocked.Decrement(ref _active);
            if (Interlocked.Decrement(ref _helpers) != 0) return;

            lock (_helpersGate)
            {
                Monitor.PulseAll(_helpersGate);
            }
        }

        /// <summary>
        /// Joins late helpers, and runs initial worker slots still queued, until the initial workers and every helper
        /// are done.
        /// </summary>
        /// <remarks>
        /// Helpers are joined through their work handles, so the caller runs them when the shared budget is full.
        /// The state is rechecked under the gate that helper submission, the last helper and
        /// <see cref="WorkersCompleted"/> pulse, and <see cref="Monitor.Wait(object)"/> releases it atomically, so no
        /// pulse falls between the check and the wait.
        /// </remarks>
        /// <param name="initialWorkers">The initial worker slots to help while no helper is queued, if any.</param>
        private void WaitForHelpers(ParallelUnbalancedWork.BackgroundWork? initialWorkers = null)
        {
            while (true)
            {
                ParallelUnbalancedWork.BackgroundWork? work;
                lock (_helpersGate)
                {
                    if (!_helperWork.TryDequeue(out work) && _initialWorkersComplete && Volatile.Read(ref _helpers) == 0) return;
                }
                if (work is not null)
                {
                    // Joining executes a queued helper on this thread when the shared budget is full.
                    using (work) work.WaitForCompletion();
                    continue;
                }
                // A slot queued behind other warming would otherwise wait while this thread sleeps.
                if (initialWorkers?.TryHelp() == true) continue;
                lock (_helpersGate)
                {
                    if (_helperWork.Count == 0 && !(_initialWorkersComplete && Volatile.Read(ref _helpers) == 0))
                        Monitor.Wait(_helpersGate);
                }
            }
        }

        /// <summary>
        /// Waits until a late-wave job is available or an unclaimed transaction has its sender; <c>false</c> once
        /// nothing more will land, the main thread has passed every unclaimed transaction, or the block is done. Every
        /// <c>true</c> is followed by a claim or forced wave regroup in <see cref="TryTakeLateJob"/> - claiming the
        /// transaction, or the fact that the main thread reached it first - so the caller always makes progress before
        /// asking again.
        /// </summary>
        /// <remarks>
        /// Inside the spin window the bitmap is rescanned only when the recovery's count has moved; past it the wait
        /// is on the recovery's completion, which pulses it awake, and every wake rescans. The speculative caller
        /// has no recovery in flight and never enters the loop; neither does a block whose recovery ended before it
        /// was warmed, where an unclaimed transaction can only be one with an invalid signature.
        /// </remarks>
        public bool WaitForArrival()
        {
            ISenderRecoveryProgress? recovery = BlockState.Recovery;
            if (recovery is null) return false;
            if (HasPendingLateJobs()) return true;
            if (Volatile.Read(ref _remainingUnclaimed) == 0 && Volatile.Read(ref _regrouping) == 0)
            {
                return HasPendingLateJobs();
            }

            CancellationToken cancellationToken = Token;
            Transaction[] txs = _txs;
            ulong[] unclaimed = _unclaimed;
            int wordCount = _wordCount;
            int seen = -1;
            int lastPending = int.MaxValue;
            long start = Stopwatch.GetTimestamp();
            SpinWait spinner = default;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (HasPendingLateJobs()) return true;

                bool completed = recovery.IsCompleted;
                int recovered = recovery.Recovered;
                if (recovered != seen || completed)
                {
                    if (Volatile.Read(ref _regrouping) != 0)
                    {
                        WaitForRegroup();
                        if (HasPendingLateJobs()) return true;
                    }

                    if (Volatile.Read(ref _remainingUnclaimed) == 0)
                    {
                        return HasPendingLateJobs();
                    }

                    seen = recovered;
                    lastPending = -1;
                    int firstWord = Volatile.Read(ref _firstUnclaimedWord);
                    for (int w = firstWord; w < wordCount; w++)
                    {
                        ulong pending = Volatile.Read(ref unclaimed[w]);
                        if (pending == 0) continue;

                        int baseIndex = w << 6;
                        ulong bits = pending;
                        while (bits != 0)
                        {
                            int bit = BitOperations.TrailingZeroCount(bits);
                            bits &= bits - 1;
                            int i = baseIndex + bit;
                            if (txs[i].SenderAddress is not null) return true;
                            lastPending = i;
                        }
                    }

                    if (Volatile.Read(ref _regrouping) != 0)
                    {
                        WaitForRegroup();
                        if (HasPendingLateJobs()) return true;
                    }

                    // Nothing is left, or nothing more will land and what is pending has no valid signature.
                    if (lastPending < 0 || completed) return HasPendingLateJobs();
                }

                // The main thread has executed everything still pending — warming an account it has already read
                // only contends with it.
                if (PreWarmer.MainThreadTxIndex >= lastPending) return HasPendingLateJobs();

                // The threshold disables SpinWait's own Sleep(1) backoff, so SenderArrivalWindow is the only bound
                // on the busy spin; past it the wait is the recovery's, bounded so cancellation is seen within a
                // millisecond, and every wake rescans: a sender can be filled in by a path the count never sees,
                // such as the transaction processor recovering it inline.
                if (Stopwatch.GetElapsedTime(start) < SenderArrivalWindow)
                {
                    spinner.SpinOnce(sleep1Threshold: -1);
                }
                else
                {
                    recovery.WaitForCompletion(1);
                    seen = -1;
                }
            }

            return false;
        }

        /// <summary>A parked worker, or a new one when none is parked; it has no env yet.</summary>
        private TxWarmupWorker Rent()
        {
            TxWarmupWorker? worker;
            using (_parkedLock.EnterScope())
            {
                worker = _parked;
                if (worker is not null) _parked = worker.NextParked;
            }

            return worker ?? new TxWarmupWorker(this);
        }

        /// <summary>The fan-out's init: runs on the worker's own thread, so the env is rented there.</summary>
        private TxWarmupWorker RentAttached()
        {
            TxWarmupWorker worker = Rent();
            worker.Attach();
            return worker;
        }

        /// <summary>Takes the worker's env back and keeps the worker for the next rent, this block's or a later one's.</summary>
        public void Park(TxWarmupWorker worker)
        {
            worker.Detach();
            using (_parkedLock.EnterScope())
            {
                worker.NextParked = _parked;
                _parked = worker;
            }
        }

        /// <remarks>
        /// The prewarmer joins only its speculative session before disposing, so a reactive warm may still be running
        /// here; its lists and jobs are then left to the collector rather than returned under a fan-out still
        /// indexing them, since a pooled array returned twice corrupts the pool silently.
        /// </remarks>
        public void Dispose()
        {
            if (!TryAcquire()) return;

            using (_parkedLock.EnterScope())
            {
                _parked = null;
            }

            _scratch.Dispose();
        }
    }

    /// <summary>
    /// A transaction-warming worker, kept by its queue across blocks; it holds an env, and the block's scope on it
    /// once it has warmed a job, only from rent to park. The fan-out's own workers run <see cref="Drain"/> and are
    /// parked by its loop finalizer; a helper recruited for a wave of late senders is submitted as joinable
    /// background work and runs <see cref="Execute"/>.
    /// </summary>
    private sealed class TxWarmupWorker(WarmupQueue queue) : IThreadPoolWorkItem
    {
        private readonly WarmupQueue _queue = queue;
        private IPrewarmerEnv? _env;
        private IReadOnlyTxProcessingScope? _scope;

        /// <summary>Link of the queue's parked list; owned by the queue.</summary>
        public TxWarmupWorker? NextParked;

        public void Attach() => _env = _queue.PreWarmer._envPool.Get();

        /// <summary>Returns the env if one was rented; a helper whose rent threw parks without one.</summary>
        public void Detach()
        {
            IPrewarmerEnv? env = _env;
            if (env is null) return;
            _env = null;
            IReadOnlyTxProcessingScope? scope = _scope;
            _scope = null;
            try
            {
                scope?.Dispose();
            }
            finally
            {
                _queue.PreWarmer._envPool.Return(env);
            }
        }

        public void Park() => _queue.Park(this);

        /// <summary>
        /// One of the fan-out's own workers; it counts against the degree from here until it leaves, however it leaves.
        /// On a CPU with performance and efficiency cores the first workers stay on the performance cores and warm what
        /// the processing thread reaches next; the rest stay on the efficiency cores, warm the far end of the block
        /// and leave the late arrivals, which the processing thread reaches soon, to the others.
        /// </summary>
        public void Drain(int slot)
        {
            WarmupQueue queue = _queue;
            BlockCachePreWarmer preWarmer = queue.PreWarmer;
            PerformanceCores.PrewarmSplit? split = preWarmer._coreSplit;
            bool far = split is not null && slot >= split.NearWorkers;
            using PerformanceCores.Scope cores = split is null ? default : far ? split.NarrowFar(preWarmer._logger) : split.NarrowNear(preWarmer._logger);
            queue.Enter();
            try
            {
                CancellationToken token = queue.Token;
                int completed = 0;
                while (!token.IsCancellationRequested && queue.TryTakeJob(far, out WarmupJob job))
                {
                    completed++;
                    // Coverage may have changed since grouping.
                    if (queue.IsSeeded(in job)) continue;
                    Warm(job.Transactions.AsSpan(), job.LastIndex);
                }

                // The jobs are all handed out: the refresh worker takes what this worker leaves idle.
                preWarmer.StartRefreshing(queue.BlockState);

                if (far) return;
                if (completed > 0) queue.CompleteNearInitialJobs(completed);

                bool noRecovery = queue.BlockState.Recovery is null;
                bool waiter = false;
                bool forceRegroup = false;
                while (!token.IsCancellationRequested)
                {
                    if (WarmLate(ref forceRegroup)) continue;

                    // Nothing is ready: one worker stays for stragglers, the rest are parked rather than left waiting
                    // on the pool while the recovery they would wait for needs it.
                    if (noRecovery || (!waiter && !(waiter = queue.TryBecomeWaiter()))) return;
                    if (!queue.WaitForArrival()) return;
                    forceRegroup = true;
                }
            }
            finally
            {
                queue.Leave();
            }
        }

        /// <summary>
        /// A helper recruited for a wave of late senders. Nothing may escape a pool work item, and the block joins
        /// helpers on the count <see cref="WarmupQueue.HelperExited"/> lowers, so the env is rented and returned
        /// inside the guarded region and the count is lowered whatever happened before. Parking comes before the
        /// count-out: the moment the count reaches zero the block may unload and dispose the queue, and a worker
        /// parked after that would sit on a disposed list. Nothing here touches the worker after it is parked, so
        /// being rented again at once is harmless.
        /// </summary>
        public void Execute()
        {
            try
            {
                CancellationToken token = _queue.Token;
                // Dispatched after the block finished: leave without renting an env.
                if (token.IsCancellationRequested) return;

                BlockCachePreWarmer preWarmer = _queue.PreWarmer;
                // Late runs are the ones the processing thread reaches soon.
                using PerformanceCores.Scope cores = preWarmer._coreSplit?.NarrowNear(preWarmer._logger) ?? default;
                try
                {
                    Attach();
                    bool forceRegroup = false;
                    while (!token.IsCancellationRequested && WarmLate(ref forceRegroup)) { }
                }
                finally
                {
                    Detach();
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore, block completed cancel
            }
            catch (Exception ex)
            {
                _queue.PreWarmer._logger.DebugError("Error pre-warming late transactions", ex);
            }
            finally
            {
                Park();
                _queue.HelperExited();
            }
        }

        /// <summary>
        /// Claims and warms the next late-wave job; <c>false</c> when nothing is ready. Remaining jobs in the wave
        /// recruit parked helpers up to the fan-out's degree.
        /// </summary>
        private bool WarmLate(ref bool forceRegroup)
        {
            WarmupQueue queue = _queue;
            CancellationToken token = queue.Token;
            while (!token.IsCancellationRequested)
            {
                if (!queue.TryTakeLateJob(forceRegroup, out WarmupJob job, out int remaining))
                {
                    forceRegroup = false;
                    return false;
                }

                forceRegroup = false;
                if (queue.IsSeeded(in job) || queue.PreWarmer.MainThreadTxIndex >= job.LastIndex) continue;

                if (remaining > 0) queue.Recruit(remaining);
                Warm(job.Transactions.AsSpan(), job.LastIndex);
                return true;
            }

            return false;
        }

        private void Warm(ReadOnlySpan<(int Index, Transaction Tx)> transactions, int lastIndex)
        {
            BlockState blockState = _queue.BlockState;
            // Indices are ascending, so if the main thread has started the job's last tx it has started them all;
            // the per-tx guard would discard each one, so skip before opening or resetting the scope.
            if (blockState.PreWarmer.MainThreadTxIndex >= lastIndex) return;

            CancellationToken token = _queue.Token;
            IReadOnlyTxProcessingScope scope = OpenScope(blockState);
            CancellationTxTracer tracer = _queue.Tracer;
            FootprintRecorder? recorder = _env!.Recorder;

            foreach ((int txIndex, Transaction tx) in transactions)
            {
                if (token.IsCancellationRequested) return;
                WarmupSingleTransaction(scope, tx, txIndex, blockState, recorder, tracer, token);
            }
        }

        /// <summary>The block's scope on the env, opened by the worker's first job and reset for each one after it.</summary>
        /// <remarks>
        /// A warm run never commits to the scope's backend, so the reset leaves the state a new scope would: no
        /// speculative state crosses jobs, and the worker opens one scope per block instead of one per job.
        /// </remarks>
        private IReadOnlyTxProcessingScope OpenScope(BlockState blockState)
        {
            if (_scope is { } scope)
            {
                scope.WorldState.Reset();
                return scope;
            }

            scope = _scope = _env!.BuildAtTarget(blockState.Block.Header);
            scope.TransactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(blockState.Block.Header, blockState.Spec));
            return scope;
        }
    }

    private sealed record WarmMarker(Hash256 ParentHash, IReleaseSpec Spec, ISet<Hash256> WarmedTxHashes, MempoolFootprints? Footprints);
}
