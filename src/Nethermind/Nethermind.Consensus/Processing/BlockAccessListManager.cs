// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// Coordinates all BAL-aware processing for a block: spinning up the right tx-processor pool
/// (parallel vs sequential), publishing the cumulative <see cref="GeneratedBlockAccessList"/>,
/// and orchestrating tx execution → incremental validation → state apply.
/// Implementation is split across partial files by concern:
///   * BlockAccessListManager.cs                       — lifecycle, per-tx hot path, fields
///   * BlockAccessListManager.Validation.cs            — incremental + per-tx 2D inclusion check
///   * BlockAccessListManager.StateChanges.cs          — SetBlockAccessList
///   * BlockAccessListManager.SystemContracts.cs       — beacon root, blockhash, withdrawals, requests
///   * BlockAccessListManager.TxProcessorPool.cs       — nested pool / processor / world-state types
/// </summary>
/// <remarks>
/// Parent-state fallbacks (for slots the suggested BAL doesn't cover) flow through a pooled
/// <see cref="IReadOnlyTxProcessingEnvFactory"/>: each parallel worker rents a snapshot at the
/// parent of the block being processed. Passing <c>null</c>
/// disables this and thus parallel execution.
/// </remarks>
public partial class BlockAccessListManager(
    IWorldState stateProvider,
    ILogManager logManager,
    IBlocksConfig blocksConfig,
    IWithdrawalProcessorFactory withdrawalProcessorFactory,
    BalTxProcessorFactory txProcessorFactory,
    PrewarmerEnvFactory? prewarmerEnvFactory = null,
    PreBlockCaches? preBlockCaches = null,
    IReadOnlyTxProcessingEnvFactory? readOnlyTxProcessingEnvFactory = null,
    ZeroNonceStorageAccountsTransition? zeroNonceStorageAccountsTransition = null)
    : IBlockAccessListManager, IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<BlockAccessListManager>();
    private BlockExecutionContext? _blockExecutionContext;
    private ITxProcessorWithWorldStateManager? _txProcessorWithWorldStateManager;
    private Task? _balWarmupTask;
    private BalReadStoragePlan? _readPlan;
    // Null in a build that folds parallel execution out, so nothing behind the pool is compiled.
    private readonly Lazy<ParallelTxProcessorWithWorldStateManager>? _parallelTxProcessorWithWorldStateManager = !ZkEvmFlag.IsActive
        ? new Lazy<ParallelTxProcessorWithWorldStateManager>(() => new(stateProvider, logManager, prewarmerEnvFactory, preBlockCaches, readOnlyTxProcessingEnvFactory, txProcessorFactory))
        : null;
    private readonly Lazy<SequentialTxProcessorWithWorldStateManager> _sequentialTxProcessorWithWorldStateManager =
        new(() => new(stateProvider, logManager, txProcessorFactory));
    private const int GasValidationChunkSize = 8;
    private ulong? _gasRemaining;
    private byte[]? _suggestedEncodedBlockAccessList;
    private Hash256? _suggestedBlockAccessListHash;
    private bool _isBuilding;
    private bool _blockAccessListsEnabled;

    // Parallel execution requires this pool (mirrors CreateParentReaderEnvPool); witness/stateless supply none.
    private readonly bool _hasParentReaderPool =
        (prewarmerEnvFactory is not null && preBlockCaches is not null)
        || readOnlyTxProcessingEnvFactory is not null;

    // Column-oriented validation index used by the fast path in ValidateBlockAccessList. The
    // suggested index is built once at PrepareForProcessing; the generated index mirrors its
    // layout and is appended-to per-tx from MergeAndReturnBal. Equality at a given tx index
    // collapses to row-aligned span compares — no per-account dictionary lookups, no per-tx
    // walks over the whole BAL. Null when BlockAccessList is unset (e.g. pre-Amsterdam).
    private BlockAccessListValidationIndex? _suggestedValidationIndex;
    private BlockAccessListValidationIndex? _generatedValidationIndex;
    // Total chargeable storage reads on each side. Suggested is computed once at Build time;
    // generated is incremented as each per-tx slice merges in. ValidateBlockAccessList's
    // fast path checks (suggestedReads - generatedReads) * Eip7928Constants.ItemCost against
    // _gasRemaining instead of re-walking the whole BAL.
    private ulong _suggestedChargeableStorageReads;
    private ulong _generatedChargeableStorageReads;
    // EIP-7928: post-execution system calls read storage without spending block gas, so the
    // surplus-reads budget must leave room for what their own execution grant can read.
    private ulong _postExecutionReadAllowance;
    private bool _hasGeneratedValidationIndexUpdates;
    // Number of leading rows (0, 1, ...) that ValidateBlockAccessList has compared against the suggested BAL.
    private uint _validatedRowCount;
    // for tests
    internal bool HasGeneratedValidationIndexUpdates => _hasGeneratedValidationIndexUpdates;
    // Latched when a per-tx slice surfaces a generated-only account that the column index
    // can't see (no lane data on either side). Forces the validator's fallback walk so the
    // same "missing account changes" error fires as on the sequential path.
    private bool _hasGeneratedRequiredReadAccountMismatch;

    public class ParallelExecutionException(InvalidBlockException innerException)
        : InvalidTransactionException(
            innerException.InvalidBlock,
            innerException.Message,
            (innerException as InvalidTransactionException)?.Reason
                ?? TransactionResult.ErrorType.MalformedTransaction.WithDetail($"Parallel execution failure: {innerException.Message}"),
            innerException);

    public GeneratedBlockAccessList GeneratedBlockAccessList { get; set; } = new();
    public bool Enabled { get; private set; }
    public bool ParallelExecutionEnabled { get; private set; }
    public bool BatchReadEnabled { get; private set; }

    /// <summary>
    /// When set, the manager always builds the constructed GeneratedBlockAccessList even on
    /// the parallel-validation path where the column-index validator suffices on its own.
    /// Wrappers that read the constructed BAL after processing (BAL recorder, RPC diagnostics)
    /// must set this before PrepareForProcessing runs.
    /// </summary>
    public bool ForceConstructGeneratedBlockAccessList { get; set; }

    // Non-null when the manager is constructing the per-block aggregate (always points at
    // GeneratedBlockAccessList itself in that case); null on the verify-only path where the
    // column-index validator stands in for the constructed list. Drives both the per-tx
    // Merge target and the end-of-block encode + Keccak step.
    private GeneratedBlockAccessList? _currentGeneratedBlockAccessList;
    private bool VerifyOnly => _currentGeneratedBlockAccessList is null;

    /// <summary>Told which executor runs each block; null in a node.</summary>
    internal IBlockAccessListExecutionObserver? ExecutionObserver { get; set; }

    public void PrepareForProcessing(Block suggestedBlock, IReleaseSpec spec, ProcessingOptions options)
    {
        DisposableExtensions.DisposeAndNull(ref _readPlan);
        _blockAccessListsEnabled = spec.BlockLevelAccessListsEnabled;
        Enabled = _blockAccessListsEnabled && !suggestedBlock.IsGenesis;
        _isBuilding = options.ContainsFlag(ProcessingOptions.ProducingBlock);

        ParallelExecutionEnabled = !ZkEvmFlag.IsActive
            && Enabled
            && blocksConfig.ParallelExecution
            && !options.ContainsFlag(ProcessingOptions.ForceSequentialBlockAccessList)
            && !_isBuilding
            && suggestedBlock.BlockAccessList is not null
            && stateProvider.IsInScope
            && _hasParentReaderPool;

        if (ExecutionObserver is not null && !suggestedBlock.IsGenesis)
        {
            ExecutionObserver.OnExecutionPathChosen(suggestedBlock, ParallelExecutionEnabled ? null : SequentialExecutionReason(suggestedBlock, options));
        }

        // BAL-driven read warming: mirrors BlockCachePreWarmer.IsBalReadWarmingEnabled so
        // HintBal honours the same opt-in config as the prewarmer path.
        BatchReadEnabled = Enabled && blocksConfig.ParallelExecutionBatchRead;

        if (Enabled)
        {
            Reset();
            // A list kept undecoded is checked by comparing its bytes with the encoding of the generated one.
            _suggestedEncodedBlockAccessList = suggestedBlock.BlockAccessList is null ? suggestedBlock.EncodedBlockAccessList : null;
            _suggestedBlockAccessListHash = suggestedBlock.Header.BlockAccessListHash;
            _currentGeneratedBlockAccessList = (ParallelExecutionEnabled && !ForceConstructGeneratedBlockAccessList) ? null : GeneratedBlockAccessList;
            // A valid block generates the accounts its access list holds.
            if (suggestedBlock.BlockAccessList is { } suggestedAccess)
                _currentGeneratedBlockAccessList?.EnsureCapacity(suggestedAccess.AccountChanges.Count);
            if (VerifyOnly && suggestedBlock.BlockAccessList is { TotalStorageReads: > 0 } bal)
                _readPlan = new BalReadStoragePlan(bal);
            // Build the column-oriented validation index once per block; per-tx ChangesEqual
            // then collapses to row-aligned span compares. Tally suggested chargeable storage
            // reads here so the per-tx surplus-reads gas check avoids re-walking the BAL.
            // Skipped when building a block or in RLP fixtures (no suggested)
            if (!_isBuilding && suggestedBlock.BlockAccessList is not null)
            {
                BlockAccessListValidationIndex.AddressIndex addressIndex = new();
                ReadOnlyBlockAccessList suggested = suggestedBlock.BlockAccessList;
                _suggestedValidationIndex = BlockAccessListValidationIndex.Build(suggested, suggestedBlock.Header, suggestedBlock.Transactions.Length, addressIndex);
                _generatedValidationIndex = new(suggestedBlock.Transactions.Length, addressIndex, _suggestedValidationIndex, suggested.TotalStorageReads, suggested.TotalStorageChangeEvents, trackStorageReads: VerifyOnly && _readPlan is null);
                _suggestedChargeableStorageReads = (ulong)suggested.TotalStorageReads - SystemContractStorageReads(suggested);
            }
            _gasRemaining = suggestedBlock.GasUsed;
            if (ParallelExecutionEnabled)
                PrepareSlicePrecompute(suggestedBlock.Transactions.Length);
        }

        _balWarmupTask = StartBalReadWarmup(suggestedBlock);
    }

    /// <summary>Names the first condition of <see cref="ParallelExecutionEnabled"/> that fails, in the order <see cref="PrepareForProcessing"/> checks them.</summary>
    private string SequentialExecutionReason(Block suggestedBlock, ProcessingOptions options) =>
        ZkEvmFlag.IsActive ? "single-threaded"
        : !_blockAccessListsEnabled ? "pre-amsterdam"
        : !blocksConfig.ParallelExecution ? "disabled"
        : options.ContainsFlag(ProcessingOptions.ForceSequentialBlockAccessList) ? "forced"
        : _isBuilding ? "building"
        : suggestedBlock.BlockAccessList is null ? "no-access-list"
        : !stateProvider.IsInScope ? "no-scope"
        : "no-reader-pool";

    // Only the parallel executor drains the hint; sequential execution contends with the warming reads.
    private Task? StartBalReadWarmup(Block suggestedBlock)
    {
        if (ZkEvmFlag.IsActive || !BatchReadEnabled || !ParallelExecutionEnabled || suggestedBlock.BlockAccessList is null)
            return null;

        try
        {
            return Nethermind.State.WorldState.HintBalForParallelApply(stateProvider, suggestedBlock.BlockAccessList);
        }
        catch (Exception ex)
        {
            if (_logger.IsDebug) _logger.Debug($"BAL read warming hint failed to start: {ex}");
            return null;
        }
    }

    public void WaitForBalWarmup()
    {
        // Only the parallel path starts warming, so a build without it has nothing to wait for.
        if (ZkEvmFlag.IsActive) return;

        Task? task = _balWarmupTask;
        if (task is null) return;
        _balWarmupTask = null;

        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Expected when warming was already cancelled, e.g. by an earlier write batch.
        }
        catch (Exception ex)
        {
            // Warming is best-effort: a faulted task only means fewer pre-block cache hits and
            // must never fail the block. Log so a slow block can be correlated with the failure.
            if (_logger.IsDebug) _logger.Debug($"BAL read warming faulted: {ex}");
        }
    }

    public void Setup(Block block)
    {
        // A block that does not run in parallel releases what an earlier parallel block that failed still kept.
        if (!ParallelExecutionEnabled && _parallelTxProcessorWithWorldStateManager is { IsValueCreated: true } parallel)
        {
            parallel.Value.ReleaseKeptParentReaders();
        }

        if (Enabled)
        {
            _txProcessorWithWorldStateManager = !ZkEvmFlag.IsActive && ParallelExecutionEnabled
                ? _parallelTxProcessorWithWorldStateManager!.Value
                : _sequentialTxProcessorWithWorldStateManager.Value;
            CheckInitialized();
            BlockExecutionContext context = _blockExecutionContext.Value;
            _txProcessorWithWorldStateManager.Setup(block, in context, _readPlan);
            _postExecutionReadAllowance = _suggestedChargeableStorageReads > 0ul
                ? PostExecutionReadAllowance(context.Spec)
                : 0ul;
        }
    }

    public void SpendGas(ulong gas)
    {
        CheckInitialized();
        _gasRemaining = _gasRemaining.Value.SaturatingSub(gas);
    }

    public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
        => _blockExecutionContext = blockExecutionContext;

    public ITransactionProcessorAdapter GetTxProcessor(uint? balIndex = null)
    {
        CheckInitialized();
        TxProcessorWithWorldState worker = _txProcessorWithWorldStateManager.Get(balIndex);
        if (worker.TxProcessor is BalFootprintTransactionProcessor reuse)
        {
            reuse.SuggestedValidationIndex = _suggestedValidationIndex;
        }
        return worker.TxProcessorAdapter;
    }

    public void NextTransaction()
    {
        if (Enabled)
        {
            CheckInitialized();
            MergeAndReturnBal();
            _txProcessorWithWorldStateManager.NextTransaction();
        }
    }

    public int CountPendingTransactionItems()
    {
        // Block building runs sequentially, so the current slice is the single processor's.
        if (!Enabled || ParallelExecutionEnabled || _currentGeneratedBlockAccessList is null) return 0;

        CheckInitialized();
        BlockAccessListAtIndex? slice = _txProcessorWithWorldStateManager.Get(null).WorldState.GetGeneratingBlockAccessList();
        return slice is null ? 0 : _currentGeneratedBlockAccessList.CountNewItems(slice);
    }

    internal bool TryMergeProductionSlice(long remaining, out int added)
    {
        BlockAccessListAtIndex slice = _txProcessorWithWorldStateManager!.Get(null).WorldState.GetGeneratingBlockAccessList()!;
        return GeneratedBlockAccessList.TryMergeWithinBudget(slice, remaining, out added);
    }

    internal void AdvanceMergedProductionSlice() => _txProcessorWithWorldStateManager!.NextTransaction();

    internal int CountRetainedProductionItems(int remainingCapacity)
    {
        BlockAccessListAtIndex slice = _txProcessorWithWorldStateManager!.Get(null).WorldState.GetGeneratingBlockAccessList()!;
        int retainedItems = slice.ChangeCapacity + slice.AccountCount;
        foreach (AccountChangesAtIndex account in slice.AccountChanges)
        {
            retainedItems += account.StorageReads.Count + account.StorageChangeCount;
            if (retainedItems > remainingCapacity) break;
        }
        return retainedItems;
    }

    internal BlockAccessListAtIndex RetainProductionSlice(bool advance = true, bool merged = false)
    {
        TracedAccessWorldState state = _txProcessorWithWorldStateManager!.Get(null).WorldState;
        BlockAccessListAtIndex slice = state.GetGeneratingBlockAccessList()!;
        if (!merged) GeneratedBlockAccessList.Merge(slice);
        state.SetGeneratingBlockAccessList(new(8, 4) { Index = advance ? slice.Index + 1 : slice.Index });
        return slice;
    }

    internal void ApplyProductionSlice(BlockAccessListAtIndex slice)
    {
        GeneratedBlockAccessList.Merge(slice);
        _txProcessorWithWorldStateManager!.NextTransaction();
    }

    public void Rollback()
    {
        if (Enabled)
        {
            CheckInitialized();
            _txProcessorWithWorldStateManager.Rollback();
        }
    }

    public void ReturnTxProcessor(uint balIndex)
    {
        if (!ZkEvmFlag.IsActive && Enabled && ParallelExecutionEnabled)
        {
            // Eagerly detach the worker's generated BAL into a per-tx slot and recycle the
            // pool slot. Workers therefore never block on the validator — but the validator
            // still merges per-tx slots into the target in order, preserving incremental
            // validation semantics.
            _parallelTxProcessorWithWorldStateManager!.Value.Return(balIndex);
            PrecomputeSliceValidation(balIndex);
        }
    }

    public void Dispose()
    {
        DisposableExtensions.DisposeAndNull(ref _readPlan);
        if (!ZkEvmFlag.IsActive && _parallelTxProcessorWithWorldStateManager!.IsValueCreated)
        {
            _parallelTxProcessorWithWorldStateManager.Value.Dispose();
        }
        if (_sequentialTxProcessorWithWorldStateManager.IsValueCreated)
        {
            _sequentialTxProcessorWithWorldStateManager.Value.Dispose();
        }
        DisposableExtensions.DisposeAndNull(ref _suggestedValidationIndex);
        DisposableExtensions.DisposeAndNull(ref _generatedValidationIndex);
    }

    /// <summary>
    /// Detach the slice for <paramref name="balIndex"/>, fold it into
    /// <see cref="GeneratedBlockAccessList"/> (or skip the fold in verify-only mode), and feed
    /// it to <see cref="RegisterGeneratedSlice"/> so the column-index fast path stays in sync.
    /// </summary>
    /// <remarks>
    /// The <paramref name="balIndex"/> default exists for the sequential per-tx hook
    /// (<see cref="NextTransaction"/>), where the underlying pool ignores the index. Parallel
    /// callers (<c>IncrementalValidation</c>, <c>SetBlockAccessList</c>) always pass an explicit
    /// value to identify the per-tx slot to detach.
    /// </remarks>
    private void MergeAndReturnBal(uint balIndex = 0)
        => _txProcessorWithWorldStateManager!.MergeAndReturnBal(
            balIndex,
            _currentGeneratedBlockAccessList,
            OnSliceMerged);

    [MemberNotNull(nameof(_txProcessorWithWorldStateManager), nameof(_gasRemaining), nameof(_blockExecutionContext))]
    private void CheckInitialized()
    {
        if (_txProcessorWithWorldStateManager is null) ThrowNotInitialized(nameof(_txProcessorWithWorldStateManager));
        if (_gasRemaining is null) ThrowNotInitialized(nameof(_gasRemaining));
        if (_blockExecutionContext is null) ThrowNotInitialized(nameof(_blockExecutionContext));
    }

    private void Reset()
    {
        _txProcessorWithWorldStateManager = null;
        _blockExecutionContext = null;
        _gasRemaining = null;
        GeneratedBlockAccessList.Reset();
        DisposableExtensions.DisposeAndNull(ref _suggestedValidationIndex);
        DisposableExtensions.DisposeAndNull(ref _generatedValidationIndex);
        _suggestedChargeableStorageReads = 0ul;
        _generatedChargeableStorageReads = 0ul;
        _postExecutionReadAllowance = 0ul;
        _hasGeneratedValidationIndexUpdates = false;
        _validatedRowCount = 0;
        _hasGeneratedRequiredReadAccountMismatch = false;
        _currentGeneratedBlockAccessList = null;
        _preBlockStorageWipes.Clear();
        _preBlockStorageWriteBacks.Clear();
    }

    [DoesNotReturn]
    private static void ThrowNotInitialized(string fieldName)
        => throw new InvalidOperationException($"{fieldName} was not initialized.");
}
