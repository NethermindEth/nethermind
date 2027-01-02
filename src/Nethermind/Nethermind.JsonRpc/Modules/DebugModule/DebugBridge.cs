// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Reporting;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.TxPool;
using Autofac.Features.AttributeFilters;

namespace Nethermind.JsonRpc.Modules.DebugModule;

public class DebugBridge : IDebugBridge
{
    private readonly BlockTreeMutationLock _mutationLock;
    private readonly IBlockProcessingPauseControl _pauseControl;
    private readonly IBlockProcessingQueue _processingQueue;
    private readonly BlockProcessingTracker _processingTracker;
    private readonly ILogger _logger;
    private readonly IConfigProvider _configProvider;
    private readonly IGethStyleTracer _tracer;
    private readonly IBlockTree _blockTree;
    private readonly IReceiptStorage _receiptStorage;
    private readonly IReceiptFinder _receiptFinder;
    private readonly IReceiptsMigration _receiptsMigration;
    private readonly ISpecProvider _specProvider;
    private readonly IReceiptsRootCalculator _receiptsRootCalculator;
    private readonly ISyncModeSelector _syncModeSelector;
    private readonly ISyncProgressResolver _syncProgressResolver;
    private readonly ISyncPointers _syncPointers;
    private readonly IBadBlockStore _badBlockStore;
    private readonly IWorldStateManager _worldStateManager;
    private readonly ITxPool _txPool;
    private readonly Dictionary<string, IDb> _dbMappings;

    public DebugBridge(
        IConfigProvider configProvider,
        IReadOnlyDbProvider dbProvider,
        IGethStyleTracer tracer,
        IBlockTree blockTree,
        IReceiptStorage receiptStorage,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
        IReceiptsMigration receiptsMigration,
        ISpecProvider specProvider,
        IReceiptsRootCalculator receiptsRootCalculator,
        ISyncModeSelector syncModeSelector,
        IBadBlockStore badBlockStore,
        IWorldStateManager worldStateManager,
        ILogManager logManager,
        BlockTreeMutationLock mutationLock,
        IBlockProcessingPauseControl pauseControl,
        IBlockProcessingQueue processingQueue,
        BlockProcessingTracker processingTracker,
        ISyncProgressResolver syncProgressResolver,
        ISyncPointers syncPointers,
        ITxPool txPool)
    {
        _logger = logManager.GetClassLogger<DebugBridge>();
        _txPool = txPool;
        _mutationLock = mutationLock;
        _pauseControl = pauseControl;
        _processingQueue = processingQueue;
        _processingTracker = processingTracker;
        _syncProgressResolver = syncProgressResolver;
        _syncPointers = syncPointers;
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _tracer = tracer ?? throw new ArgumentNullException(nameof(tracer));
        _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
        _receiptStorage = receiptStorage ?? throw new ArgumentNullException(nameof(receiptStorage));
        _receiptFinder = receiptFinder ?? throw new ArgumentNullException(nameof(receiptFinder));
        _receiptsMigration = receiptsMigration ?? throw new ArgumentNullException(nameof(receiptsMigration));
        _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
        _receiptsRootCalculator = receiptsRootCalculator;
        _syncModeSelector = syncModeSelector ?? throw new ArgumentNullException(nameof(syncModeSelector));
        _badBlockStore = badBlockStore;
        _worldStateManager = worldStateManager ?? throw new ArgumentNullException(nameof(worldStateManager));
        dbProvider = dbProvider ?? throw new ArgumentNullException(nameof(dbProvider));
        IDb blockInfosDb = dbProvider.BlockInfosDb ?? throw new ArgumentNullException(nameof(dbProvider.BlockInfosDb));
        IDb headersDb = dbProvider.HeadersDb ?? throw new ArgumentNullException(nameof(dbProvider.HeadersDb));
        IDb codeDb = dbProvider.CodeDb ?? throw new ArgumentNullException(nameof(dbProvider.CodeDb));
        IDb metadataDb = dbProvider.MetadataDb ?? throw new ArgumentNullException(nameof(dbProvider.MetadataDb));

        _dbMappings = new Dictionary<string, IDb>(StringComparer.InvariantCultureIgnoreCase)
        {
            {DbNames.State, dbProvider.StateDb},
            {DbNames.Storage, dbProvider.StateDb},
            {DbNames.BlockInfos, blockInfosDb},
            {DbNames.Headers, headersDb},
            {DbNames.Metadata, metadataDb},
            {DbNames.Code, codeDb},
        };

        IColumnsDb<ReceiptsColumns> receiptsDb = dbProvider.ReceiptsDb ?? throw new ArgumentNullException(nameof(dbProvider.ReceiptsDb));
        foreach (ReceiptsColumns receiptsDbColumnKey in receiptsDb.ColumnKeys)
        {
            _dbMappings[DbNames.Receipts + receiptsDbColumnKey] = receiptsDb.GetColumnDb(receiptsDbColumnKey);
        }
    }

    public IEnumerable<Block> GetBadBlocks() => _badBlockStore.GetAll();

    public byte[]? GetDbValue(string dbName, byte[] key) =>
        _dbMappings.TryGetValue(dbName, out IDb? db)
            ? db[key]
            : throw new ArgumentException($"Unknown database, expected one of: {string.Join(", ", _dbMappings.Keys)}");

    public ChainLevelInfo? GetLevelInfo(ulong number) => _blockTree.FindLevel(number);

    public ResultWrapper<int> DeleteChainSlice(ulong startNumber, bool force = false)
    {
        ResultWrapper<int>? deletionError = GetDeletionError(startNumber, out _);
        if (deletionError is not null) return deletionError;
        if (!CanMutateChain()) return NotDrained();

        if (!_mutationLock.TryEnter(out BlockTreeMutationLock.Scope mutation, maintenance: true))
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot delete the chain slice from {startNumber}: chain mutation contention or overlapping maintenance; retry the request.");
            return ResultWrapper<int>.Fail("Chain mutation contention or overlapping maintenance; retry the request.", ErrorCodes.ResourceUnavailable);
        }
        using BlockTreeMutationLock.Scope mutationScope = mutation;
        if (!CanMutateChain()) return NotDrained();
        deletionError = GetDeletionError(startNumber, out ulong endNumber);
        if (deletionError is not null) return deletionError;

        bool replacesHead = _blockTree.Head?.Number >= startNumber;
        bool replacesPivot = startNumber <= _blockTree.SyncPivot.BlockNumber &&
                             _blockTree.SyncPivot.BlockNumber <= endNumber;
        Block? target = replacesHead
            ? _blockTree.FindBlock(startNumber - 1, BlockTreeLookupOptions.RequireCanonical)
            : _blockTree.Head;
        if ((replacesHead || replacesPivot) && (target is null || !HasProcessingState(target.Header)))
            return ResultWrapper<int>.Fail("The new head body or state is unavailable for block processing.", ErrorCodes.ResourceUnavailable);

        if (replacesPivot && HasHistoricalProgressAbove(target!.Number))
            return ResultWrapper<int>.Fail("Historical sync progress is above the replacement head; rewind less deeply before deleting chain levels.", ErrorCodes.ResourceUnavailable);

        bool replacesPreForkAccessListProgress = target is not null &&
            _syncPointers.LowestInsertedBlockAccessListBlockNumber >= startNumber &&
            _syncPointers.LowestInsertedBlockAccessListBlockNumber <= endNumber &&
            LowestRequiredBlockAccessListNumber is null;
        int deleted = _blockTree.DeleteChainSlice(startNumber, endNumber, force);
        // Completed history remains contiguous from its retained floors to target, below the deleted range.
        // Relocate only after deletion succeeds so a rejected deletion leaves the pivot unchanged.
        if (replacesPivot) _blockTree.SyncPivot = (target!.Number, target.Hash!);
        // Deletion removes the header proving this floor predates EIP-7928; retain that proof at the new head.
        if (deleted > 0 && replacesPreForkAccessListProgress)
            _syncPointers.LowestInsertedBlockAccessListBlockNumber = target!.Number;
        return ResultWrapper<int>.Success(deleted);

        static ResultWrapper<int> NotDrained() =>
            ResultWrapper<int>.Fail("Pause block processing and wait for it to drain before deleting chain levels.", ErrorCodes.ResourceUnavailable);
    }

    private ResultWrapper<int>? GetDeletionError(ulong startNumber, out ulong endNumber)
    {
        endNumber = _blockTree.BestKnownNumber;
        if (startNumber == 0 || startNumber > endNumber)
            return ResultWrapper<int>.Fail($"startNumber must be positive and cannot exceed the known chain high-water mark ({endNumber}).", ErrorCodes.InvalidParams);
        if (endNumber - startNumber > IBlockTree.MaxDeletionSpan)
            return ResultWrapper<int>.Fail($"The deletion range cannot span more than {IBlockTree.MaxDeletionSpan + 1} chain levels.", ErrorCodes.InvalidParams);

        SyncMode mode = _syncModeSelector.Current;
        if (IsInitialSyncActive(mode))
            return ResultWrapper<int>.Fail("Initial synchronization is active; wait for it to complete before deleting chain levels.", ErrorCodes.ResourceUnavailable);
        if (startNumber <= _blockTree.SyncPivot.BlockNumber)
        {
            if ((mode & SyncMode.FastBlocks) != 0)
                return ResultWrapper<int>.Fail("Ancient backfill is running below the sync pivot; choose a startNumber above it.", ErrorCodes.ResourceUnavailable);
            if (!IsHistoricalSyncFinished())
                return ResultWrapper<int>.Fail("Historical sync is unfinished; wait for it to complete or choose a startNumber above the sync pivot.", ErrorCodes.ResourceUnavailable);
        }

        ulong validatedEnd = endNumber;
        return IsDeleted(_blockTree.LowestInsertedHeader?.Number) ||
               IsDeleted(_syncPointers.LowestInsertedBodyNumber) ||
               IsDeleted(_syncPointers.LowestInsertedReceiptBlockNumber) ||
               IsDeleted(LowestRequiredBlockAccessListNumber)
            ? ResultWrapper<int>.Fail("Historical sync progress lies in the deletion range; choose a higher startNumber.", ErrorCodes.ResourceUnavailable)
            : null;

        bool IsDeleted(ulong? number) => number >= startNumber && number <= validatedEnd;
    }

    public bool UpdateHeadBlock(Hash256 blockHash) => UpdateHeadBlock(new BlockParameter(blockHash));

    public bool UpdateHeadBlock(BlockParameter blockParameter)
    {
        if (!CanRewindChain()) return false;

        if (!_mutationLock.TryEnter(out BlockTreeMutationLock.Scope mutation, maintenance: true))
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot rewind the head to {blockParameter}: chain mutation contention or overlapping maintenance; retry the request.");
            return false;
        }
        using BlockTreeMutationLock.Scope mutationScope = mutation;
        if (!CanRewindChain()) return false;

        BlockHeader? header = _blockTree.FindHeader(blockParameter);
        if (header is null)
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot rewind the head to {blockParameter}: block is unknown.");
            return false;
        }

        if (!HasProcessingState(header))
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot rewind the head to {blockParameter}: state is unavailable for block processing.");
            return false;
        }

        bool rewindPivot = header.Number < _blockTree.SyncPivot.BlockNumber;
        if (rewindPivot && ((_syncModeSelector.Current & SyncMode.FastBlocks) != 0 ||
                            !IsHistoricalSyncFinished() || HasHistoricalProgressAbove(header.Number)))
        {
            if (_logger.IsWarn) _logger.Warn($"Cannot rewind the head to {blockParameter}: the sync pivot cannot follow it; rewind less deeply.");
            return false;
        }
        if (!_blockTree.TryRewindHead(header.Hash!)) return false;
        // Keep completed sync aligned with the rewound head before state cleanup can yield to the selector.
        if (rewindPivot) _blockTree.SyncPivot = (header.Number, header.Hash!);

        _worldStateManager.DropStateNotReachableFrom(header);
        return true;
    }

    private static bool IsInitialSyncActive(SyncMode mode) => (mode &
        (SyncMode.BeaconHeaders | SyncMode.StateNodes | SyncMode.UpdatingPivot | SyncMode.DbLoad)) != 0;

    private bool IsHistoricalSyncFinished() =>
        _syncProgressResolver.IsFastBlocksHeadersFinished() &&
        _syncProgressResolver.IsFastBlocksBodiesFinished() &&
        _syncProgressResolver.IsFastBlocksReceiptsFinished() &&
        _syncProgressResolver.IsFastBlockAccessListsFinished();

    private bool HasHistoricalProgressAbove(ulong number) =>
        _blockTree.LowestInsertedHeader?.Number > number ||
        _syncPointers.LowestInsertedBodyNumber > number ||
        _syncPointers.LowestInsertedReceiptBlockNumber > number ||
        LowestRequiredBlockAccessListNumber > number;

    /// <summary>
    /// Gets the lowest block access list sync progress, or <see langword="null"/> when every block at or below it predates EIP-7928.
    /// </summary>
    /// <remarks>
    /// Blocks before EIP-7928 activation have no access lists, so the sync stops at the activation and the progress it
    /// leaves there does not bound how deep the chain can be rewound or deleted.
    /// </remarks>
    private ulong? LowestRequiredBlockAccessListNumber
    {
        get
        {
            ulong? progress = _syncPointers.LowestInsertedBlockAccessListBlockNumber;
            if (progress is not { } lowest || lowest == 0) return progress;
            if (_blockTree.FindHeader(lowest, BlockTreeLookupOptions.RequireCanonical) is { } canonical)
                return canonical.BlockAccessListHash is null ? null : progress;

            // Rewind clears canonical markers above the head; every retained candidate must prove the floor is pre-fork.
            if (_blockTree.Head is not { } head || lowest <= head.Number ||
                _blockTree.FindLevel(lowest)?.BlockInfos is not { Length: > 0 } candidates)
                return progress;
            foreach (BlockInfo candidate in candidates)
                if (_blockTree.FindHeader(candidate.BlockHash, blockNumber: lowest) is not { BlockAccessListHash: null })
                    return progress;
            return null;
        }
    }

    private bool CanRewindChain()
    {
        if (!CanMutateChain()) return false;
        if (!IsInitialSyncActive(_syncModeSelector.Current)) return true;
        if (_logger.IsWarn) _logger.Warn("Cannot rewind the head while initial synchronization is active; wait for synchronization to complete.");
        return false;
    }

    private bool CanMutateChain()
    {
        if (_pauseControl.IsPaused && _processingQueue.IsEmpty && !_processingTracker.IsProcessingBlock) return true;
        if (_logger.IsWarn) _logger.Warn("Cannot mutate the chain: pause block processing and wait for it to drain.");
        return false;
    }

    private bool HasProcessingState(BlockHeader header) =>
        // The scope provider rejects read-only flat history; the reader enforces trie pruning retention.
        _worldStateManager.GlobalWorldState.HasRoot(header) && _worldStateManager.GlobalStateReader.HasStateForBlock(header);

    public Task<bool> MigrateReceipts(ulong from, ulong to) => _receiptsMigration.Run(from, to);

    public void InsertReceipts(BlockParameter blockParameter, TxReceipt[] txReceipts)
    {
        SearchResult<Block> searchResult = _blockTree.SearchForBlock(blockParameter);
        if (searchResult.IsError)
        {
            throw new InvalidDataException(searchResult.Error);
        }

        Block block = searchResult.Object!;
        Hash256 root = _receiptsRootCalculator.GetReceiptsRoot(txReceipts, _specProvider.GetSpec(block.Header), block.ReceiptsRoot);
        if (block.ReceiptsRoot != root)
        {
            throw new InvalidDataException("Receipts root mismatch");
        }

        _receiptStorage.Insert(block, txReceipts);
    }

    public GethLikeTxTrace? GetTransactionTrace(Hash256 transactionHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(transactionHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public GethLikeTxTrace? GetTransactionTrace(Hash256 blockHash, Hash256 transactionHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(blockHash, transactionHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public TxReceipt[] GetReceiptsForBlock(Block block) => _receiptFinder.Get(block);

    public MempoolTransaction? GetTransactionFromHash(Hash256 txHash) =>
        GetMinedTransaction(txHash) is { } mined ? mined : _txPool.TryGetPendingTransaction(txHash, out MempoolTransaction? pending) ? pending : null;

    private Transaction? GetMinedTransaction(Hash256 txHash)
    {
        Hash256? blockHash = _receiptStorage.FindBlockHash(txHash);
        if (blockHash is null)
            return null;
        SearchResult<Block> searchResult = _blockTree.SearchForBlock(new BlockParameter(blockHash));
        if (searchResult.IsError)
        {
            throw new InvalidDataException(searchResult.Error);
        }
        Block block = searchResult.Object!;
        int index = block.GetTransactionIndex(txHash.ValueHash256);
        return index < 0 ? null : block.Transactions[index];
    }

    [Obsolete("Use the Hash256 overload: a block number resolves only the canonical block at that height.")]
    public GethLikeTxTrace? GetTransactionTrace(ulong blockNumber, int index, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(blockNumber, index, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public GethLikeTxTrace? GetTransactionTrace(Hash256 blockHash, int index, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(blockHash, index, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public GethLikeTxTrace? GetTransactionTrace(byte[] blockRlp, Hash256 transactionHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(blockRlp, transactionHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public GethLikeTxTrace? GetTransactionTrace(Block block, Hash256 txHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(block, txHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public GethLikeTxTrace? GetTransactionTrace(Transaction transaction, BlockParameter blockParameter, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.Trace(blockParameter, transaction, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public IReadOnlyCollection<GethLikeTxTrace> GetBlockTrace(BlockParameter blockParameter, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.TraceBlock(blockParameter, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public IReadOnlyCollection<GethLikeTxTrace> GetBlockTrace(byte[] blockRlp, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.TraceBlock(blockRlp, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public IReadOnlyCollection<GethLikeTxTrace> GetBlockTrace(Block block, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        _tracer.TraceBlock(block, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken, writer, pipeWriter);

    public IReadOnlyCollection<Hash256> GetBlockIntermediateRoots(Hash256 blockHash, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null) =>
        _tracer.TraceBlockIntermediateRoots(blockHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken);

    public StorageRangeVisitor GetStorageRange(Block block, int txIndex, Address address, in ValueHash256 startKey, int limit, CancellationToken cancellationToken) =>
        _tracer.StorageRangeAt(block, txIndex, address, startKey, limit, cancellationToken);

    public Block? GetBlock(BlockParameter param)
        => _blockTree.FindBlock(param);

    public object? GetConfigValue(string category, string name) => _configProvider.GetRawValue(category, name);

    public SyncReportSummary GetCurrentSyncStage() => new()
    {
        CurrentStage = _syncModeSelector.Current.ToFlagsString()
    };

    public bool HaveNotSyncedHeadersYet() => _syncModeSelector.Current.HaveNotSyncedHeadersYet();

    public IEnumerable<string> TraceBlockToFile(
        Hash256 blockHash,
        CancellationToken cancellationToken,
        GethTraceOptions? gethTraceOptions = null) =>
        _tracer.TraceBlockToFile(blockHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken);

    public IEnumerable<string> TraceBadBlockToFile(
        Hash256 blockHash,
        CancellationToken cancellationToken,
        GethTraceOptions? gethTraceOptions = null) =>
        _tracer.TraceBadBlockToFile(blockHash, gethTraceOptions ?? GethTraceOptions.Default, cancellationToken);

    public Hash256? GetTransactionBlockHash(Hash256 transactionHash) => _receiptStorage.FindBlockHash(transactionHash);

    public IGethTraceCallBatch? OpenCallBatch(BlockHeader header, GethTraceOptions options) => _tracer.OpenCallBatch(header, options);

    public IEnumerable<IEnumerable<GethLikeTxTrace>> GetBundleTraces(TransactionBundle[] bundles, BlockParameter blockParameter, ulong? gasCap, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions = null)
    {
        if (gethTraceOptions?.JavaScriptResultBudget is { } budget)
            gethTraceOptions = gethTraceOptions with { JavaScriptResultBudget = new TraceDataBudget(budget.Limit) };

        BlockHeader? header = _blockTree.FindHeader(blockParameter);
        // Bundles without their own block overrides run on the header with the trace options' overrides applied.
        IReleaseSpec? spec = header is null ? null : _specProvider.GetSpec(gethTraceOptions?.BlockOverrides?.ApplyTo(header) ?? header);
        using IGethTraceCallBatch? batch = header is not null && TransactionBundle.HasMultipleCalls(bundles)
            ? OpenCallBatch(header, gethTraceOptions ?? GethTraceOptions.Default) : null;
        StrongBox<bool> failureWarned = new();
        foreach (TransactionBundle bundle in bundles)
        {
            yield return GetBundleTrace(bundle, blockParameter, gasCap, spec, cancellationToken, gethTraceOptions, batch, failureWarned);
        }
    }

    private IEnumerable<GethLikeTxTrace> GetBundleTrace(TransactionBundle bundle, BlockParameter blockParameter, ulong? gasCap, IReleaseSpec? spec, CancellationToken cancellationToken, GethTraceOptions? gethTraceOptions, IGethTraceCallBatch? batch, StrongBox<bool> failureWarned)
    {
        foreach (TransactionForRpc txForRpc in bundle.Transactions)
        {
            // A call that cannot be converted is not traced, so nothing else would notice the cancellation.
            cancellationToken.ThrowIfCancellationRequested();
            Result<Transaction> txResult = txForRpc.ToCallTransaction(spec, gasCap);
            if (txResult.IsError)
            {
                yield return CreateFailTrace(txForRpc.Gas, $"tracing failed: {txResult.Error}", ErrorCodes.InvalidInput);
                continue;
            }

            Transaction tx = txResult.Data;
            GethTraceOptions options = gethTraceOptions ?? GethTraceOptions.Default;
            // Each call charges budgets of its own within the shared limits, so that what it charged can be given back.
            TraceDataBudget? nativeBudget = options.NativeTraceDataBudget?.CreateChild();
            TraceDataBudget? resultBudget = options.JavaScriptResultBudget?.CreateChild();
            GethLikeTxTrace? trace;
            try
            {
                // A batch that takes the budgets needs no copy of the options. Any batch serves a call without budgets.
                // A call with budgets that the batch cannot take is traced on its own.
                trace = batch switch
                {
                    IBudgetedGethTraceCallBatch budgeted => budgeted.Trace(tx, nativeBudget, resultBudget, cancellationToken),
                    not null when nativeBudget is null && resultBudget is null => batch.Trace(tx, cancellationToken),
                    _ => _tracer.Trace(blockParameter, tx, WithBudgets(options, nativeBudget, resultBudget), cancellationToken)
                };
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TraceDataLimitExceededException? limit = FindTraceLimit(exception);
                if (limit is not null && !IsCallLimit(limit, nativeBudget, resultBudget))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(limit);
                if (limit is null)
                {
                    int errorCode = StructLogEnvelopeWriter.ResolveErrorCode(exception);
                    LogCallFailure(exception, IsCallerFault(exception, errorCode, options), failureWarned);
                    trace = CreateFailTrace(tx.GasLimit, StructLogEnvelopeWriter.FormatErrorMessage(exception), errorCode);
                }
                else
                {
                    trace = new GethLikeTxTrace { Failed = true, TraceError = limit.Message };
                }
            }

            try
            {
                if (trace is not null) yield return trace;
            }
            finally
            {
                // The response has written the call's trace once the caller asks for the next one.
                trace?.ReleaseRetainedData();
                nativeBudget?.Release(nativeBudget.Used);
                resultBudget?.Release(resultBudget.Used);
            }
        }

        GethLikeTxTrace CreateFailTrace(ulong? gasLimit, string error, int errorCode) => new()
        {
            Failed = true,
            Gas = gasLimit ?? 0UL,
            TraceError = error,
            StructLogErrorCode = gethTraceOptions?.Tracer is { Length: > 0 } ? null : errorCode
        };
    }

    /// <summary>Logs the type of a node-side failure at Warn, once per request, and the messages of any failure at Debug.</summary>
    /// <remarks>Messages can repeat values from the request, so they stay below the default level and are marked <c>:hide</c>.</remarks>
    private void LogCallFailure(Exception exception, bool isCallerFault, StrongBox<bool> warned)
    {
        if (!isCallerFault && !warned.Value)
        {
            warned.Value = true;
            if (_logger.IsWarn) _logger.Warn($"debug_traceCallMany failed to trace a call: {exception.GetType().Name}{JsonRpcService.DiagnosticStackTrace(exception)}");
        }

        if (_logger.IsDebug) _logger.Debug($"debug_traceCallMany call failure cause: {exception.DescribeChain(JsonRpcService.MaxLoggedExceptionChainDepth):hide}");
    }

    /// <summary>Whether the call or the tracer options that came with it caused the failure, as <c>debug_traceCall</c> decides it.</summary>
    private static bool IsCallerFault(Exception exception, int errorCode, GethTraceOptions options) =>
        errorCode == ErrorCodes.InvalidInput
        || exception is NativeTracerConfigException or TraceDurationFormatException or GethTraceDeadlineException or ConcurrencyLimitReachedException
        || exception is InvalidDataException && DebugRpcModule.IsJavaScriptOrMuxTracer(options);

    private static GethTraceOptions WithBudgets(GethTraceOptions options, TraceDataBudget? nativeBudget, TraceDataBudget? resultBudget) =>
        nativeBudget is null && resultBudget is null
            ? options
            : options with
            {
                NativeTraceDataBudget = nativeBudget ?? options.NativeTraceDataBudget,
                JavaScriptResultBudget = resultBudget ?? options.JavaScriptResultBudget
            };

    /// <summary>Whether <paramref name="limit"/> was reached by the request's shared budgets, which fails only the call.</summary>
    private static bool IsCallLimit(TraceDataLimitExceededException limit, TraceDataBudget? nativeBudget, TraceDataBudget? resultBudget) =>
        limit.Budget?.Root is { } root && (ReferenceEquals(root, nativeBudget?.Root) || ReferenceEquals(root, resultBudget?.Root));

    private static TraceDataLimitExceededException? FindTraceLimit(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is TraceDataLimitExceededException limit) return limit;
        }
        return null;
    }
}
