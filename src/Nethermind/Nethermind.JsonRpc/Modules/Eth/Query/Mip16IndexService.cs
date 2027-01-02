// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ServiceStopper;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.JsonRpc.Modules.Eth.Query;

/// <summary>
/// Manages an optional standalone HIST0003/LVWL0003 index for <see cref="QueryRpcModule"/>
/// enabled via the <c>NETHERMIND_MIP16_DIR</c> environment variable.
/// Owned by the node DI container so startup CRC verification runs off RPC threads and
/// shutdown cancels background indexing before closing the index lock.
/// </summary>
public sealed class Mip16IndexService : IStoppableService, IDisposable
{
    private readonly string _dir;
    private readonly IBlockFinder _blockFinder;
    private readonly Func<Transaction, bool, Address?> _recoverTxSender;
    private readonly IReceiptFinder _receiptFinder;
    private readonly IReceiptStorage? _receiptStorage;
    private readonly ISpecProvider _specProvider;
    private readonly IStoredTraceSource? _traceSource;
    private readonly IEthCapabilitiesProvider? _capabilitiesProvider;
    private readonly ISyncProgressResolver? _syncProgressResolver;
    private readonly ISyncConfig? _syncConfig;
    private readonly Func<BlockHeader?, bool>? _hasFullStateForBlock;
    private readonly ILogger _logger;
    private readonly object _syncLock = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task? _backgroundTask;
    private volatile Mip16Index.Engine? _engine;
    private int _disposed;
    private bool _warnedUnanchored;
    private ulong? _lastBackfillHole;
    private ulong? _stuckNextNum;
    private int _stuckTicks;

    internal int StuckGapRetries { get; set; } = 2;

    internal bool IsReady => _engine is not null;

    internal Mip16Index.Engine Engine =>
        _engine ?? throw new InvalidOperationException("MIP-16 index is still initializing");

    public string Description => "MIP-16 index service";

    public Mip16IndexService(
        string dir,
        IBlockFinder blockFinder,
        IEthereumEcdsa ecdsa,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
        ISpecProvider specProvider,
        IStoredTraceSource? traceSource = null,
        IEthCapabilitiesProvider? capabilitiesProvider = null,
        bool startBackground = true,
        ILogManager? logManager = null,
        ISyncProgressResolver? syncProgressResolver = null,
        ISyncConfig? syncConfig = null,
        IStateReader? stateReader = null,
        IReceiptStorage? receiptStorage = null)
        : this(
            dir,
            blockFinder,
            (tx, useSignatureChainId) => ecdsa.TryRecoverAddress(tx, out Address? sender, useSignatureChainId) ? sender : null,
            receiptFinder,
            receiptStorage,
            specProvider,
            traceSource,
            capabilitiesProvider,
            syncProgressResolver,
            syncConfig,
            stateReader is not null ? stateReader.HasFullStateForBlock : null,
            startBackground,
            logManager)
    {
    }

    internal Mip16IndexService(
        string dir,
        IBlockFinder blockFinder,
        IBlockchainBridge blockchainBridge,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
        ISpecProvider specProvider,
        IStoredTraceSource? traceSource,
        bool startTimer = false,
        ILogManager? logManager = null,
        IEthCapabilitiesProvider? capabilitiesProvider = null,
        ISyncProgressResolver? syncProgressResolver = null,
        ISyncConfig? syncConfig = null,
        IReceiptStorage? receiptStorage = null)
        : this(
            dir,
            blockFinder,
            blockchainBridge.RecoverTxSender,
            receiptFinder,
            receiptStorage,
            specProvider,
            traceSource,
            capabilitiesProvider,
            syncProgressResolver,
            syncConfig,
            blockchainBridge.HasFullStateForBlock,
            startBackground: startTimer,
            logManager)
    {
    }

    private Mip16IndexService(
        string dir,
        IBlockFinder blockFinder,
        Func<Transaction, bool, Address?> recoverTxSender,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
        IReceiptStorage? receiptStorage,
        ISpecProvider specProvider,
        IStoredTraceSource? traceSource,
        IEthCapabilitiesProvider? capabilitiesProvider,
        ISyncProgressResolver? syncProgressResolver,
        ISyncConfig? syncConfig,
        Func<BlockHeader?, bool>? hasFullStateForBlock,
        bool startBackground,
        ILogManager? logManager)
    {
        _dir = dir;
        _blockFinder = blockFinder;
        _recoverTxSender = recoverTxSender;
        _receiptFinder = receiptFinder;
        _receiptStorage = receiptStorage;
        _specProvider = specProvider;
        _traceSource = traceSource;
        _capabilitiesProvider = capabilitiesProvider;
        _syncProgressResolver = syncProgressResolver;
        _syncConfig = syncConfig;
        _hasFullStateForBlock = hasFullStateForBlock;
        _logger = (logManager ?? LimboLogs.Instance).GetClassLogger<Mip16IndexService>();
        if (startBackground)
        {
            _backgroundTask = Task.Run(() => RunBackgroundLoopAsync(_shutdownCts.Token));
        }
        else
        {
            _engine = Mip16Index.Engine.Open(_dir, 1);
        }
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        try
        {
            Mip16Index.Engine opened = Mip16Index.Engine.Open(_dir, 1);
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                opened.Dispose();
                return;
            }
            _engine = opened;
            if (Volatile.Read(ref _disposed) != 0)
            {
                Interlocked.Exchange(ref _engine, null)?.Dispose();
                return;
            }
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"MIP-16 index open failed; falling back to native scans: {e}");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            SyncToHeadSafe();
            try
            {
                await Task.Delay(500, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal void SyncToHeadSafe()
    {
        try
        {
            SyncToHead();
        }
        catch (Exception e)
        {
            if (_logger.IsWarn) _logger.Warn($"MIP-16 index background sync failed: {e}");
        }
    }

    internal bool Covers(ulong lo, ulong hi, bool needTraces = false) =>
        _engine is { } eng &&
        eng.CoversRange(lo, hi, needTraces, n => _blockFinder.FindHeader(n)?.Hash?.Bytes.ToArray());

    internal bool TryQueryCandidates(
        List<ulong[]> clauses,
        ulong from,
        ulong to,
        bool desc,
        bool needTraces,
        out List<Mip16Index.BlockTx> candidates)
    {
        if (_engine is not { } eng)
        {
            candidates = [];
            return false;
        }
        return eng.TryQueryCandidates(
            clauses,
            from,
            to,
            desc,
            needTraces,
            n => _blockFinder.FindHeader(n)?.Hash?.Bytes.ToArray(),
            out candidates);
    }

    internal bool TryQueryCandidatesBatchPlan(
        Mip16Index.ClausePlan plan,
        ulong lo,
        ulong hi,
        bool desc,
        bool needTraces,
        int maxBlocks,
        out List<Mip16Index.BlockTx> candidates,
        out ulong lastBlock,
        out bool hasMore)
    {
        if (_engine is not { } eng)
        {
            candidates = [];
            lastBlock = 0;
            hasMore = false;
            return false;
        }
        return eng.TryQueryCandidatesBatchPlan(
            plan,
            lo,
            hi,
            desc,
            needTraces,
            maxBlocks,
            n => _blockFinder.FindHeader(n)?.Hash?.Bytes.ToArray(),
            out candidates,
            out lastBlock,
            out hasMore);
    }

    internal void SyncToHead()
    {
        if (_shutdownCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
        if (!Monitor.TryEnter(_syncLock)) return;
        try
        {
            Mip16Index.Engine? eng = _engine;
            if (eng is null || _shutdownCts.IsCancellationRequested) return;

            BlockHeader? head = _blockFinder.Head?.Header;
            if (head is null) return;
            ulong headNum = (ulong)head.Number;

            if (eng.HasUnanchoredHashlessSnapshot)
            {
                if (!_warnedUnanchored && _logger.IsWarn)
                {
                    _warnedUnanchored = true;
                    _logger.Warn("MIP-16 index contains an unanchored hashless snapshot; provide anchor.json to certify and extend it.");
                }
                return;
            }

            EthCapabilities? caps = _capabilitiesProvider?.GetCapabilities();
            bool BlockReady(ulong bn)
            {
                // Empty blocks can precede a pruned receipt range. Probe through them.
                for (; ; bn++)
                {
                    if (_shutdownCts.IsCancellationRequested) return false;
                    Block? b = _blockFinder.FindBlock(bn);
                    if (b is null) return false;
                    if (b.Transactions.Length != 0)
                    {
                        try
                        {
                            return _receiptFinder.Get(b).Length == b.Transactions.Length;
                        }
                        catch (ResourceNotFoundException)
                        {
                            return false;
                        }
                    }
                    if (bn == headNum) return true;
                }
            }

            ulong FindReadyFloor(ulong searchStart, ulong? upperHint = null)
            {
                if (searchStart > headNum) return searchStart;
                if (BlockReady(searchStart)) return searchStart;
                ulong hi = headNum;
                if (upperHint is { } hint && hint > searchStart && hint < headNum && BlockReady(hint))
                {
                    hi = hint;
                }
                else if (!BlockReady(headNum))
                {
                    return headNum + 1;
                }
                ulong lo = searchStart + 1;
                while (lo < hi)
                {
                    ulong mid = lo + (hi - lo) / 2;
                    if (BlockReady(mid)) hi = mid;
                    else lo = mid + 1;
                }
                return lo;
            }

            ulong retainedFloor = Math.Max(
                _blockFinder.GetLowestBlock(),
                Math.Max(caps?.Blocks.OldestBlock ?? 0UL, caps?.Receipts.OldestBlock ?? 0UL));

            // Only wait on fast-sync ancient feeds when synchronization can actually run; with SynchronizationEnabled=false,
            // BodiesSyncFeed/ReceiptsSyncFeed never initialize their barriers and report IsFinished=false forever.
            bool syncCanRun = _syncConfig?.SynchronizationEnabled ?? true;
            bool ancientHistoryPending = syncCanRun && (_syncProgressResolver is not null
                ? !_syncProgressResolver.IsFastBlocksBodiesFinished() || !_syncProgressResolver.IsFastBlocksReceiptsFinished()
                : caps is not null && (caps.Blocks.Disabled || caps.Receipts.Disabled));

            // When an ancient feed was intentionally skipped (e.g. FastSync with DownloadReceiptsInFastSync=false),
            // SyncProgressResolver.SyncPivot may later advance with finalized state beyond the original fast-sync pivot.
            // Treat pivot + 1 as an upper bound on skipped history (never skipping a transiently missing first post-pivot
            // block), while discovering the actual receipt boundary from retainedFloor / nextNum upward.
            bool hasSkippedAncientFeed = !ancientHistoryPending &&
                ((caps is not null && (caps.Blocks.Disabled || caps.Receipts.Disabled)) ||
                 (_syncConfig is { FastSync: true } && (!_syncConfig.DownloadBodiesInFastSync || !_syncConfig.DownloadReceiptsInFastSync)));
            ulong skippedPivot = _syncProgressResolver?.SyncPivot.BlockNumber is > 0 and var sp
                ? sp
                : (_syncConfig?.PivotNumber ?? 0UL);
            ulong skippedFeedBound = hasSkippedAncientFeed && skippedPivot > 0 && skippedPivot < ulong.MaxValue
                ? skippedPivot + 1
                : 0UL;
            ulong effectiveRetainedFloor = Math.Max(retainedFloor, skippedFeedBound);

            // While an enabled descending ancient download has not yet reached the existing indexed tip,
            // wait instead of discarding the existing index and rebuilding from a moving partial floor.
            if (ancientHistoryPending && eng.IndexedRange() is { } indexed && indexed.hi < effectiveRetainedFloor)
                return;

            bool dirty = false;
            // If rolling pruning already removed the canonical header at our indexed tip, restart at the retained floor
            // before Reconcile fails looking up that pruned header.
            if (eng.IndexedRange() is { } preRng &&
                preRng.hi < effectiveRetainedFloor &&
                _blockFinder.FindHeader(preRng.hi) is null)
            {
                ulong searchFrom = Math.Max(preRng.hi + 1, retainedFloor);
                ulong restartAt = FindReadyFloor(searchFrom, effectiveRetainedFloor);
                if (restartAt <= headNum && restartAt <= effectiveRetainedFloor)
                {
                    eng.ResetToStart(restartAt);
                    dirty = true;
                }
            }

            (ulong lo, ulong hi)? prevRng = eng.IndexedRange();
            ulong nextNum = eng.Reconcile(headNum, n => _blockFinder.FindHeader(n)?.Hash?.Bytes.ToArray());
            if (eng.IndexedRange() != prevRng) dirty = true;

            bool CanRegenerateFromState(ulong bn)
            {
                if (bn == 0) return false;
                BlockHeader? hdr = _blockFinder.FindHeader(bn);
                if (hdr is null || !_specProvider.GetSpec(hdr).IsEip658Enabled) return false;
                BlockHeader? parent = _blockFinder.FindHeader(hdr.ParentHash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded, bn - 1);
                if (parent is null) return false;
                if (_hasFullStateForBlock is not null) return _hasFullStateForBlock(parent);
                return caps is not null && !caps.State.Disabled && caps.State.OldestBlock is { } sf && sf <= parent.Number;
            }

            IReceiptStorage? fastReceiptStorage = _receiptFinder as IReceiptStorage
                ?? (_receiptFinder is FullInfoReceiptFinder ? _receiptStorage : null);

            bool SingleBlockReady(ulong bn)
            {
                if (_shutdownCts.IsCancellationRequested) return false;
                if (fastReceiptStorage is not null)
                {
                    BlockHeader? hdr = _blockFinder.FindHeader(bn);
                    if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!)) return false;
                    return hdr.ReceiptsRoot == Keccak.EmptyTreeHash || fastReceiptStorage.HasBlock(bn, hdr.Hash!);
                }
                if (_receiptFinder is RegeneratingReceiptFinder && _receiptStorage is not null)
                {
                    BlockHeader? hdr = _blockFinder.FindHeader(bn);
                    if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!)) return false;
                    if (hdr.ReceiptsRoot == Keccak.EmptyTreeHash) return true;
                    return _receiptStorage.HasDurableBlock(bn, hdr.Hash!) || CanRegenerateFromState(bn);
                }
                Block? b = _blockFinder.FindBlock(bn);
                if (b is null) return false;
                if (b.Transactions.Length == 0) return true;
                try
                {
                    return _receiptFinder.Get(b).Length == b.Transactions.Length;
                }
                catch (ResourceNotFoundException)
                {
                    return false;
                }
            }

            bool CanBackfillRange(ulong backfillStart, ulong gapEnd)
            {
                if (_lastBackfillHole is { } hole && hole >= backfillStart && hole <= gapEnd)
                {
                    if (!SingleBlockReady(hole)) return false;
                    _lastBackfillHole = null;
                }

                if (!SingleBlockReady(gapEnd))
                {
                    _lastBackfillHole = gapEnd;
                    return false;
                }
                if (!SingleBlockReady(backfillStart))
                {
                    _lastBackfillHole = backfillStart;
                    return false;
                }

                ulong checkHi = gapEnd;
                if (_receiptFinder is RegeneratingReceiptFinder)
                {
                    if (CanRegenerateFromState(backfillStart))
                    {
                        // Every block in [backfillStart..gapEnd] is post-EIP-658 with retained parent state; verify bodies exist.
                        for (ulong bn = gapEnd; ; bn--)
                        {
                            if (_shutdownCts.IsCancellationRequested) return false;
                            BlockHeader? hdr = _blockFinder.FindHeader(bn);
                            if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!))
                            {
                                _lastBackfillHole = bn;
                                return false;
                            }
                            if (bn == backfillStart) return true;
                        }
                    }

                    if (CanRegenerateFromState(gapEnd))
                    {
                        // Binary search for the highest block that cannot be regenerated (pre-EIP-658 or expired parent state),
                        // verify bodies across the regenerable suffix, then require stored receipts below it.
                        ulong sLo = backfillStart;
                        ulong sHi = gapEnd;
                        while (sLo < sHi)
                        {
                            if (_shutdownCts.IsCancellationRequested) return false;
                            ulong mid = sLo + (sHi - sLo + 1) / 2;
                            if (!CanRegenerateFromState(mid)) sLo = mid;
                            else sHi = mid - 1;
                        }
                        checkHi = sLo;
                        for (ulong bn = gapEnd; bn > checkHi; bn--)
                        {
                            if (_shutdownCts.IsCancellationRequested) return false;
                            BlockHeader? hdr = _blockFinder.FindHeader(bn);
                            if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!))
                            {
                                _lastBackfillHole = bn;
                                return false;
                            }
                        }
                    }
                }

                // Verify the interior downward from checkHi so any missing receipt in the middle keeps the
                // usable suffix intact instead of resetting and stalling on the hole.
                for (ulong bn = checkHi; ; bn--)
                {
                    if (_shutdownCts.IsCancellationRequested) return false;
                    if (!SingleBlockReady(bn))
                    {
                        _lastBackfillHole = bn;
                        return false;
                    }
                    if (bn == backfillStart) return true;
                }
            }

            // Gate destructive backfill on completion of enabled ancient downloads, head catching up to the
            // existing indexed tip (so a lagging head after LoadStartBlock cannot drop a preserved suffix
            // without checking above head), and proof that the full range through curRngForBackfill.hi can be
            // replayed without stalling on an interior or suffix-start hole.
            if (!ancientHistoryPending &&
                headNum > 0 &&
                eng.IndexedRange() is { } curRngForBackfill &&
                curRngForBackfill.lo > 1 &&
                headNum >= curRngForBackfill.hi &&
                caps is not null &&
                !caps.Blocks.Disabled &&
                !caps.Receipts.Disabled)
            {
                ulong availFloor = Math.Max(1UL, Math.Max(caps.Blocks.OldestBlock ?? 1UL, caps.Receipts.OldestBlock ?? 1UL));
                if (availFloor < curRngForBackfill.lo && CanBackfillRange(availFloor, curRngForBackfill.hi))
                {
                    eng.ResetToStart(availFloor);
                    nextNum = availFloor;
                    dirty = true;
                    _stuckNextNum = null;
                    _stuckTicks = 0;
                }
            }

            if (headNum > 0 && nextNum <= headNum)
            {
                (ulong lo, ulong hi)? curRng = eng.IndexedRange();
                if (curRng is null)
                {
                    // Defer initial anchoring only while enabled ancient downloads are still in progress;
                    // if ancient receipts are intentionally skipped or sync is disabled, start at the verified retained suffix.
                    if (ancientHistoryPending)
                        return;

                    ulong start = FindReadyFloor(nextNum);
                    if (start > headNum) return;
                    // Do not skip past a known post-pivot boundary on a transient miss at the first post-pivot block.
                    if (start > nextNum && skippedFeedBound > 0 && start > Math.Max(retainedFloor, skippedFeedBound))
                        return;
                    if (start != nextNum)
                    {
                        eng.SetStartBlockIfEmpty(start);
                        nextNum = start;
                    }
                }
                else
                {
                    bool HasReadableNonEmptyFrom(ulong startBn)
                    {
                        for (ulong bn = startBn; bn <= headNum; bn++)
                        {
                            if (_shutdownCts.IsCancellationRequested) return false;
                            if (fastReceiptStorage is not null)
                            {
                                BlockHeader? hdr = _blockFinder.FindHeader(bn);
                                if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!)) return false;
                                if (hdr.ReceiptsRoot != Keccak.EmptyTreeHash)
                                    return fastReceiptStorage.HasBlock(bn, hdr.Hash!);
                            }
                            else if (_receiptFinder is RegeneratingReceiptFinder && _receiptStorage is not null)
                            {
                                BlockHeader? hdr = _blockFinder.FindHeader(bn);
                                if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!)) return false;
                                if (hdr.ReceiptsRoot != Keccak.EmptyTreeHash)
                                    return _receiptStorage.HasDurableBlock(bn, hdr.Hash!) || CanRegenerateFromState(bn);
                            }
                            else
                            {
                                Block? b = _blockFinder.FindBlock(bn);
                                if (b is null) return false;
                                if (b.Transactions.Length != 0)
                                {
                                    try
                                    {
                                        return _receiptFinder.Get(b).Length == b.Transactions.Length;
                                    }
                                    catch (ResourceNotFoundException)
                                    {
                                        return false;
                                    }
                                }
                            }
                        }
                        return false;
                    }

                    bool didReset = false;
                    // If pruning or an intentionally skipped ancient feed permanently left nextNum unreadable on a
                    // non-empty index, discover the actual retained suffix without jumping past a transiently missing
                    // boundary block (e.g. first post-pivot block when head = suffixStart + 1 is readable) or
                    // dropping a useful prefix for an empty-only tip.
                    if (nextNum < effectiveRetainedFloor && !BlockReady(nextNum))
                    {
                        ulong searchFrom = Math.Max(nextNum, retainedFloor);
                        ulong restartAt = FindReadyFloor(searchFrom, effectiveRetainedFloor);
                        if (restartAt <= headNum && restartAt <= effectiveRetainedFloor && HasReadableNonEmptyFrom(restartAt))
                        {
                            eng.ResetToStart(restartAt);
                            nextNum = restartAt;
                            dirty = true;
                            didReset = true;
                        }
                    }

                    if (!didReset && !ancientHistoryPending && _receiptFinder is RegeneratingReceiptFinder && !BlockReady(nextNum))
                    {
                        // Under Receipt.DeriveFromState with rolling flat history, parent state can expire without
                        // moving block/receipt floors. Confirm expiry of the required parent state before resetting.
                        ulong probe = nextNum;
                        while (probe <= headNum)
                        {
                            if (_shutdownCts.IsCancellationRequested) return;
                            Block? pb = _blockFinder.FindBlock(probe);
                            if (pb is null || pb.Transactions.Length != 0) break;
                            probe++;
                        }

                        if (probe <= headNum && probe > 0)
                        {
                            if (!CanRegenerateFromState(probe))
                            {
                                // Binary search [probe + 1 .. headNum] for the lowest post-EIP-658 block with retained parent state.
                                ulong stateReadyStart = headNum + 1;
                                if (probe < headNum && CanRegenerateFromState(headNum))
                                {
                                    ulong sLo = probe + 1;
                                    ulong sHi = headNum;
                                    while (sLo < sHi)
                                    {
                                        if (_shutdownCts.IsCancellationRequested) return;
                                        ulong mid = sLo + (sHi - sLo) / 2;
                                        if (CanRegenerateFromState(mid)) sHi = mid;
                                        else sLo = mid + 1;
                                    }
                                    stateReadyStart = sLo;
                                }

                                if (stateReadyStart <= headNum && BlockReady(stateReadyStart))
                                {
                                    // Walk back from the state-history boundary over contiguous blocks whose receipts are
                                    // still stored on disk so recovery starts immediately above the highest unavailable block.
                                    ulong restartAt = stateReadyStart;
                                    while (restartAt > probe + 1 && SingleBlockReady(restartAt - 1))
                                    {
                                        restartAt--;
                                    }

                                    if (HasReadableNonEmptyFrom(restartAt))
                                    {
                                        eng.ResetToStart(restartAt);
                                        nextNum = restartAt;
                                        dirty = true;
                                        didReset = true;
                                        _lastBackfillHole = restartAt > 0 ? restartAt - 1 : null;
                                        _stuckNextNum = null;
                                        _stuckTicks = 0;
                                    }
                                }
                            }
                        }
                    }

                    bool HasReadableNonEmptyTail(ulong minBn)
                    {
                        for (ulong bn = headNum; ; bn--)
                        {
                            if (_shutdownCts.IsCancellationRequested) return false;
                            if (fastReceiptStorage is not null)
                            {
                                BlockHeader? hdr = _blockFinder.FindHeader(bn);
                                if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!)) return false;
                                if (hdr.ReceiptsRoot != Keccak.EmptyTreeHash)
                                    return fastReceiptStorage.HasBlock(bn, hdr.Hash!);
                            }
                            else if (_receiptFinder is RegeneratingReceiptFinder && _receiptStorage is not null)
                            {
                                BlockHeader? hdr = _blockFinder.FindHeader(bn);
                                if (hdr is null || !_blockFinder.HasBlock(bn, hdr.Hash!)) return false;
                                if (hdr.ReceiptsRoot != Keccak.EmptyTreeHash)
                                    return _receiptStorage.HasDurableBlock(bn, hdr.Hash!) || CanRegenerateFromState(bn);
                            }
                            else
                            {
                                Block? b = _blockFinder.FindBlock(bn);
                                if (b is null) return false;
                                if (b.Transactions.Length != 0)
                                {
                                    try
                                    {
                                        return _receiptFinder.Get(b).Length == b.Transactions.Length;
                                    }
                                    catch (ResourceNotFoundException)
                                    {
                                        return false;
                                    }
                                }
                            }
                            if (bn <= minBn) return false;
                        }
                    }

                    // If an ordinary receipt finder stalls on a permanent interior gap (e.g. StoreReceipts was off
                    // for an earlier range) while newer blocks at head contain at least one readable nonempty block,
                    // recover the readable tail after StuckGapRetries consecutive failed ticks so neither a transient
                    // miss nor empty blocks beyond the gap drop a useful indexed prefix.
                    if (!didReset &&
                        !ancientHistoryPending &&
                        nextNum < headNum &&
                        !(nextNum < effectiveRetainedFloor && skippedFeedBound > 0) &&
                        !BlockReady(nextNum) &&
                        HasReadableNonEmptyTail(nextNum + 1))
                    {
                        if (_stuckNextNum == nextNum) _stuckTicks++;
                        else
                        {
                            _stuckNextNum = nextNum;
                            _stuckTicks = 1;
                        }

                        if (_stuckTicks >= Math.Max(1, StuckGapRetries))
                        {
                            ulong tailStart = FindReadyFloor(nextNum + 1);
                            if (tailStart <= headNum && SingleBlockReady(tailStart))
                            {
                                eng.ResetToStart(tailStart);
                                nextNum = tailStart;
                                dirty = true;
                                _stuckNextNum = null;
                                _stuckTicks = 0;
                            }
                        }
                    }
                }

                for (ulong n = nextNum; n <= headNum; n++)
                {
                    if (_shutdownCts.IsCancellationRequested) break;
                    Block? block = _blockFinder.FindBlock(n);
                    if (block is null) break;
                    TxReceipt[] receipts = block.Transactions.Length == 0 ? [] : _receiptFinder.Get(block);
                    // Require complete receipts before committing so log queries never silently miss entries.
                    if (block.Transactions.Length > 0 && (receipts is null || receipts.Length != block.Transactions.Length)) break;
                    List<Mip16Index.Posting> posts = ExtractPostings(block, receipts, out bool tracedOk);
                    if (_shutdownCts.IsCancellationRequested) break;
                    Hash256? blockHash = block.Hash ?? block.Header.Hash;
                    Hash256? curCanon = _blockFinder.FindHeader(n)?.Hash;
                    if (blockHash is null || curCanon is null || curCanon != blockHash) break;
                    byte[] bhash = blockHash.Bytes.ToArray();
                    byte[] phash = block.Header.ParentHash?.Bytes.ToArray() ?? new byte[32];
                    byte[] miner = block.Header.Beneficiary?.Bytes.ToArray() ?? new byte[20];
                    eng.PushBlock(new Mip16Index.BlockEvent(n, bhash, phash, miner, block.Header.Timestamp, tracedOk, (uint)block.Transactions.Length, posts));
                    dirty = true;
                    _stuckNextNum = null;
                    _stuckTicks = 0;
                }
            }
            if (dirty) eng.MarkClean();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ResourceNotFoundException or InvalidOperationException or ObjectDisposedException or OperationCanceledException)
        {
            // Retry on next timer tick if head moved or files raced mid-sync.
            if (!_shutdownCts.IsCancellationRequested && _logger.IsWarn)
                _logger.Warn($"MIP-16 index sync deferred; will retry: {e.Message}");
        }
        finally
        {
            Monitor.Exit(_syncLock);
        }
    }

    private List<Mip16Index.Posting> ExtractPostings(Block block, TxReceipt[] receipts, out bool tracedOk)
    {
        List<Mip16Index.Posting> posts = [];
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Transaction tx = block.Transactions[i];
            TxReceipt? rc = i < receipts.Length ? receipts[i] : null;
            Address? sender = tx.SenderAddress ?? rc?.Sender ?? _recoverTxSender(tx, !spec.ValidateChainId);
            if (sender is not null)
            {
                posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, sender.Bytes), (uint)i));
            }
            Address? toAddr = tx.To;
            if (toAddr is not null)
            {
                posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagTxTo, toAddr.Bytes), (uint)i));
                if (tx.Data.Length >= 4)
                {
                    posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddrSel(Mip16Index.TagTxToSel, toAddr.Bytes, tx.Data.Span[..4]), (uint)i));
                }
            }
            if (rc?.Logs is not null)
            {
                foreach (LogEntry lg in rc.Logs)
                {
                    ReadOnlySpan<byte> la = lg.Address.Bytes;
                    posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagLogAddr, la), (uint)i));
                    int tLen = Math.Min(4, lg.Topics.Length);
                    for (int tp = 0; tp < tLen; tp++)
                    {
                        posts.Add(new Mip16Index.Posting(Mip16Index.HashTagTopic(tp, lg.Topics[tp].Bytes), (uint)i));
                    }
                    if (lg.Topics.Length >= 1)
                    {
                        ReadOnlySpan<byte> t0 = lg.Topics[0].Bytes;
                        posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddrT0(la, t0), (uint)i));
                        if (lg.Topics.Length >= 2)
                            posts.Add(new Mip16Index.Posting(Mip16Index.HashTagT0Ti(Mip16Index.TagLogT0T1, t0, lg.Topics[1].Bytes), (uint)i));
                        if (lg.Topics.Length >= 3)
                            posts.Add(new Mip16Index.Posting(Mip16Index.HashTagT0Ti(Mip16Index.TagLogT0T2, t0, lg.Topics[2].Bytes), (uint)i));
                    }
                }
            }
        }

        Hash256? expectedHash = block.Hash ?? block.Header.Hash;
        tracedOk = block.Transactions.Length == 0;
        if (_traceSource is not null && block.Transactions.Length > 0 && expectedHash is not null)
        {
            int tracePostStart = posts.Count;
            try
            {
                QueryTraceFilter all = new(null, null, null, IncludeReverted: true, TransfersOnly: false, SelectedFields: null);
                int frameCount = 0;
                bool hashMismatch = false;
                foreach ((BlockHeader traceHeader, List<QueryFrame> frames) in _traceSource.ReadFrames((ulong)block.Number, (ulong)block.Number, false, all, _shutdownCts.Token))
                {
                    if (traceHeader.Hash != expectedHash)
                    {
                        hashMismatch = true;
                        break;
                    }
                    frameCount += frames.Count;
                    foreach (QueryFrame f in frames)
                    {
                        uint ti = (uint)f.TxPosition;
                        byte[]? fromB = TryParseHexAddr(f.From);
                        byte[]? toB = TryParseHexAddr(f.To);
                        if (fromB is not null)
                            posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagTraceFrom, fromB), ti));
                        if (toB is not null)
                        {
                            posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagTraceTo, toB), ti));
                            if (TryParseHexSel(f.Input, out byte[] sel))
                                posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddrSel(Mip16Index.TagTraceToSel, toB, sel), ti));
                        }
                        bool movesValue = IsNonZeroHexQuantity(f.Value) && f.Type is not ("DELEGATECALL" or "CALLCODE");
                        if (movesValue)
                        {
                            if (fromB is not null)
                                posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagEthOut, fromB), ti));
                            if (toB is not null)
                                posts.Add(new Mip16Index.Posting(Mip16Index.HashTagAddr(Mip16Index.TagEthIn, toB), ti));
                        }
                    }
                }
                if (hashMismatch)
                {
                    posts.RemoveRange(tracePostStart, posts.Count - tracePostStart);
                    tracedOk = false;
                }
                else
                {
                    tracedOk = frameCount > 0;
                }
            }
            catch (Exception e) when (e is ResourceNotFoundException or TraceDataLimitExceededException or QueryBudgetExceededException
                || (e is OperationCanceledException && !_shutdownCts.IsCancellationRequested))
            {
                posts.RemoveRange(tracePostStart, posts.Count - tracePostStart);
                tracedOk = false;
                // Stored traces may not cover every block, or a slow legacy replay may exceed its timeout/buffer.
                if (_logger.IsDebug) _logger.Debug($"MIP-16 trace indexing skipped for block {block.Number}: {e.Message}");
            }
        }
        return posts;
    }

    private static bool IsNonZeroHexQuantity(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        ReadOnlySpan<char> hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.AsSpan(2) : s.AsSpan();
        for (int i = 0; i < hex.Length; i++)
        {
            if (hex[i] != '0') return true;
        }
        return false;
    }

    private static byte[]? TryParseHexAddr(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        ReadOnlySpan<char> hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.AsSpan(2) : s.AsSpan();
        if (hex.Length != 40) return null;
        return Convert.FromHexString(hex);
    }

    private static bool TryParseHexSel(string? s, out byte[] sel)
    {
        sel = [];
        if (string.IsNullOrEmpty(s)) return false;
        ReadOnlySpan<char> hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.AsSpan(2) : s.AsSpan();
        if (hex.Length < 8) return false;
        sel = Convert.FromHexString(hex[..8]);
        return true;
    }

    private static byte[][]? AddressBytes(QueryRequest r, string key)
    {
        if (!r.Addresses.TryGetValue(key, out HashSet<Address>? set) || set.Count == 0) return null;
        byte[][] outArr = new byte[set.Count][];
        int k = 0;
        foreach (Address a in set) outArr[k++] = a.Bytes.ToArray();
        return outArr;
    }

    internal static Mip16Index.ClausePlan BuildTxPlan(QueryRequest r)
    {
        byte[][]? froms = AddressBytes(r, "from");
        byte[][]? tos = AddressBytes(r, "to");
        byte[][]? sels = r.Selectors;
        return (flags, allTraced) => Mip16Index.BuildTxClauses(flags, allTraced, froms, tos, sels);
    }

    internal static Mip16Index.ClausePlan BuildLogPlan(QueryRequest r)
    {
        byte[][]? addrs = AddressBytes(r, "address");
        byte[][][]? topics = null;
        if (r.Topics is { Length: > 0 })
        {
            int n = Math.Min(4, r.Topics.Length);
            topics = new byte[n][][];
            for (int tp = 0; tp < n; tp++)
            {
                Hash256[]? set = ExtractTopicSet(r.Topics[tp]);
                if (set is { Length: > 0 })
                {
                    byte[][] arr = new byte[set.Length][];
                    for (int i = 0; i < set.Length; i++) arr[i] = set[i].Bytes.ToArray();
                    topics[tp] = arr;
                }
            }
        }
        return (flags, _) => Mip16Index.BuildLogClauses(flags, addrs, topics);
    }

    private static Hash256[]? ExtractTopicSet(object? topicSpec) => topicSpec switch
    {
        Hash256 h => [h],
        Hash256[] arr when arr.Length > 0 => arr,
        IEnumerable<Hash256> seq => [.. seq],
        _ => null,
    };

    internal static Mip16Index.ClausePlan BuildFramePlan(QueryRequest r, bool transfersOnly)
    {
        byte[][]? froms = AddressBytes(r, "from");
        byte[][]? tos = AddressBytes(r, "to");
        byte[][]? sels = transfersOnly ? null : r.Selectors;
        return (flags, _) => Mip16Index.BuildFrameClauses(flags, transfersOnly, froms, tos, sels);
    }

    public async Task StopAsync()
    {
        try { await _shutdownCts.CancelAsync(); }
        catch (ObjectDisposedException) { }
        if (_backgroundTask is not null)
        {
            try { await _backgroundTask; }
            catch (OperationCanceledException) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _shutdownCts.Cancel(); }
        catch (ObjectDisposedException) { }
        if (_backgroundTask is not null)
        {
            try { _backgroundTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
        lock (_syncLock)
        {
            Interlocked.Exchange(ref _engine, null)?.Dispose();
        }
        _shutdownCts.Dispose();
    }
}
