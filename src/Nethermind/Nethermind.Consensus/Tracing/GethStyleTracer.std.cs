// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Abstractions;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm;
using Nethermind.Serialization.FluentRlp;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using Nethermind.Evm.Tracing;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.Tracing;

public partial class GethStyleTracer(
    [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
    IBlockTree blockTree,
    IBadBlockStore badBlockStore,
    ISpecProvider specProvider,
    ChangeableTransactionProcessorAdapter transactionProcessorAdapter,
    IFileSystem fileSystem,
    IOverridableEnv<GethStyleTracer.BlockProcessingComponents> blockProcessingEnv,
    IPrefixStateSeedSource prefixSeeds,
    IOverridableCodeInfoRepository codeInfoRepository,
    ILogManager logManager,
    IPoSSwitcher poSSwitcher,
    ICallTransactionProcessorDecorator callDecorator,
    IParallelBlockTracer? parallelTracer = null,
    GethStyleTracer.TraceCallRequestState? callRequestState = null,
    IBlockExecutionContextFactory? blockExecutionContextFactory = null
) : IGethStyleTracer
{
    private readonly ILogger _logger = logManager.GetClassLogger<GethStyleTracer>();

    public GethLikeTxTrace? Trace(Hash256 blockHash, int txIndex, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
    {
        Block block = blockTree.FindBlock(blockHash, BlockTreeLookupOptions.None) ?? throw new InvalidOperationException($"No historical block found for {blockHash}");
        if ((uint)txIndex >= (uint)block.Transactions.Length) throw new InvalidOperationException($"Block {blockHash} has only {block.Transactions.Length} transactions and the requested tx index was {txIndex}");

        return TraceImpl(block, block.Transactions[txIndex].Hash, cancellationToken, options, writer: writer, pipeWriter: pipeWriter, txIndex: txIndex);
    }

    public GethLikeTxTrace? Trace(byte[] blockRlp, Hash256 txHash, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        TraceImpl(GetBlockToTrace(blockRlp), txHash, cancellationToken, options, writer: writer, pipeWriter: pipeWriter, allowIndexed: false, processingOptions: TraceProcessingOptions.ReadOnlySigned);

    public GethLikeTxTrace? Trace(Block block, Hash256 txHash, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        TraceImpl(block, txHash, cancellationToken, options, writer: writer, pipeWriter: pipeWriter, allowIndexed: false, processingOptions: TraceProcessingOptions.ReadOnlySigned);

    public GethLikeTxTrace? Trace(BlockParameter blockParameter, Transaction tx, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
    {
        tx.Hash ??= tx.CalculateHash();
        if (options.TxIndex is { } index)
        {
            Block parentBlock = blockTree.FindBlock(blockParameter) ?? throw new InvalidOperationException($"Cannot find block {blockParameter}");
            return TraceCallAtIndex(parentBlock, tx, index, options, cancellationToken, writer, pipeWriter);
        }

        // The call replaces the whole body, so only the header is read.
        BlockHeader header = blockTree.FindHeader(blockParameter) ?? throw new InvalidOperationException($"Cannot find block {blockParameter}");
        return TraceCall(header, tx, options, cancellationToken, writer, pipeWriter);
    }

    private GethLikeTxTrace? TraceCall(BlockHeader header, Transaction tx, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer, PipeWriter? pipeWriter, CallBatch? batch = null)
    {
        Block block = new(header.Clone(), BlockBody.WithOneTransactionOnly(tx));
        TransactionProcessorAdapterFactory previousAdapterFactory = transactionProcessorAdapter.CurrentAdapterFactory;
        (BlockHeader callHeader, _) = PrepareCallHeader(block, options);
        UInt256? blobBaseFee = GetCallBlobBaseFee(tx, options);
        // Only the call adapter hands the processor it runs the block execution context, which a wrapped processor needs.
        // It is built when the call starts, from the header of the block being processed, which carries what the
        // preprocessor steps fill in, with the call's own post-merge classification.
        Action<Block>? prepareCall = null;
        if (blobBaseFee is not null || options.BlockOverrides?.PrevRandao is not null || callDecorator.Wraps(RpcCallKind.TraceCall))
        {
            prepareCall = processed =>
            {
                BlockHeader processedHeader = processed.Header.Clone();
                processedHeader.IsPostMerge = callHeader.IsPostMerge;
                IReleaseSpec spec = specProvider.GetSpec(processedHeader);
                transactionProcessorAdapter.CurrentAdapterFactory = processor =>
                    CreateCallAdapter(processor, processedHeader, spec, options.BlockOverrides, blobBaseFee);
            };
        }

        transactionProcessorAdapter.CurrentAdapterFactory = processor => new TraceCallTransactionProcessorAdapter(processor, options.BlockOverrides, blobBaseFee);
        CancellationToken previousCancellation = callRequestState?.CancellationToken ?? default;
        try
        {
            if (callRequestState is not null)
            {
                callRequestState.BlobBaseFee = blobBaseFee;
                callRequestState.CancellationToken = cancellationToken;
            }
            return TraceImpl(block, tx.Hash, cancellationToken, options, useBlockAsBase: true, writer, pipeWriter, batch: batch, prepareCall: prepareCall);
        }
        finally
        {
            transactionProcessorAdapter.CurrentAdapterFactory = previousAdapterFactory;
            if (callRequestState is not null)
            {
                callRequestState.BlobBaseFee = null;
                callRequestState.CancellationToken = previousCancellation;
            }
        }
    }

    private GethLikeTxTrace? TraceCallAtIndex(Block block, Transaction call, ulong index, GethTraceOptions options,
        CancellationToken cancellationToken, Utf8JsonWriter? writer, PipeWriter? pipeWriter)
    {
        Block replay = CreateCallReplay(block, call, index);
        (BlockHeader callHeader, IReleaseSpec callSpec) = PrepareCallHeader(block, options);
        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverride(FindParent(block));
        IWorldState state = scope.Component.WorldState;
        bool wantsLogIndex = index > 0 && WantsLogIndex(options);
        using ArrayPoolList<int>? firstLogIndexes = wantsLogIndex ? FirstLogIndexes(block) : null;
        // Without receipts the prefix logs are counted while the prefix replays; the prefix itself is not traced.
        bool countPrefixLogs = wantsLogIndex && firstLogIndexes is null;
        BlockLogIndex? logIndex = wantsLogIndex ? new(firstLogIndexes?[(int)index] ?? 0) : null;
        IBlockTracer<GethLikeTxTrace> tracer = CreateIndexedCallTracer(callHeader, call, options, state, callSpec,
            cancellationToken, writer, pipeWriter, countPrefixLogs, (int)index, logIndex);
        TransactionProcessorAdapterFactory previous = transactionProcessorAdapter.CurrentAdapterFactory;
        CancellationToken previousCancellation = callRequestState?.CancellationToken ?? default;
        try
        {
            if (callRequestState is not null) callRequestState.CancellationToken = cancellationToken;
            // Prefix execution uses canonical state and block context. Overrides belong only to the synthetic call.
            CallAtIndexBlockTracer callTracer = new(GethLikeBlockDeadlineTracer.WithCancellation(tracer, cancellationToken), callHeader, (int)index,
                tracedBlock => PrepareIndexedCall(tracedBlock, call, options, state, callSpec), countPrefixLogs ? logIndex : null, cancellationToken);
            IBlockTracer boundary = TransactionTraceBoundary.WrapAt(callTracer, call.Hash, (int)index, countPrefixLogs ? null : prefixSeeds, block);
            scope.Component.BlockchainProcessor.Process(replay, TraceProcessingOptions.ReadOnlyReplay, boundary, cancellationToken);
            if (!callTracer.IsPrepared) throw new InvalidOperationException($"The synthetic call at index {index} in block {block.Hash} was not prepared for tracing.");
            // The replay ends at the selected call; an earlier transaction may have the same hash.
            GethLikeTxTrace? result = null;
            foreach (GethLikeTxTrace trace in tracer.BuildResult())
            {
                result?.Dispose();
                result = trace;
            }
            return result;
        }
        catch (Exception exception) when (tracer is GethLikeBlockDeadlineTracer deadline)
        {
            deadline.HandleFailure(exception);
            throw;
        }
        finally
        {
            transactionProcessorAdapter.CurrentAdapterFactory = previous;
            tracer.TryDispose();
            if (callRequestState is not null)
            {
                callRequestState.BlobBaseFee = null;
                callRequestState.CancellationToken = previousCancellation;
            }
        }
    }

    private (BlockHeader Header, IReleaseSpec Spec) PrepareCallHeader(Block block, GethTraceOptions options)
    {
        BlockHeader header = block.Header.Clone();
        // Taken before preprocessing restores IsPostMerge, which stored headers do not carry.
        poSSwitcher.RestorePostMergeForCall(header);
        options.BlockOverrides?.ApplyOverrides(header);
        if (options.NoBaseFee) header.BaseFeePerGas = UInt256.Zero;
        return (header, specProvider.GetSpec(header));
    }

    private IBlockTracer<GethLikeTxTrace> CreateIndexedCallTracer(BlockHeader header, Transaction call,
        GethTraceOptions options, IWorldState state, IReleaseSpec spec, CancellationToken cancellationToken,
        Utf8JsonWriter? writer, PipeWriter? pipeWriter, bool countPrefixLogs, int callIndex, BlockLogIndex? logIndex)
    {
        GethTraceOptions filtered = options with { TxHash = call.Hash, ExecutionCancellationToken = cancellationToken, IsTraceCall = true };
        return writer is null
            ? GethLikeBlockDeadlineTracer.Wrap(
                effective => CreateOptionsTracer(header, filtered with { DeadlineScope = effective.DeadlineScope }, state, specProvider,
                    logIndex is null ? null : (_, _) => countPrefixLogs ? logIndex : new BlockLogIndex(logIndex.Next)),
                options with { TxHash = call.Hash }, cancellationToken, callIndex)
            : new GethLikeBlockStreamingMemoryTracer(filtered, writer, pipeWriter, cancellationToken, (long)spec.GasCosts.DestroyRefund);
    }

    private static Block CreateCallReplay(Block block, Transaction call, ulong index)
    {
        if (block.IsGenesis) throw new GenesisNotTraceableException();
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, (ulong)Math.Max(block.Transactions.Length, 1));

        Transaction[] transactions = new Transaction[(int)index + 1];
        block.Transactions.AsSpan(0, (int)index).CopyTo(transactions);
        transactions[^1] = call;
        // The canonical access list describes the full block, not this truncated one with a synthetic call.
        return new Block(block.Header.Clone(), block.Body.WithChangedTransactions(transactions));
    }

    private void PrepareIndexedCall(Block tracedBlock, Transaction call, GethTraceOptions options, IWorldState state, IReleaseSpec callSpec)
    {
        UInt256? blobBaseFee = GetCallBlobBaseFee(call, options);
        if (callRequestState is not null) callRequestState.BlobBaseFee = blobBaseFee;
        options.BlockOverrides?.ApplyOverrides(tracedBlock.Header);
        if (options.NoBaseFee) tracedBlock.Header.BaseFeePerGas = UInt256.Zero;
        state.ApplyStateOverrides(codeInfoRepository, options.StateOverrides, callSpec, tracedBlock.Header.Number, merkleize: false);
        transactionProcessorAdapter.CurrentAdapterFactory = processor =>
            CreateCallAdapter(processor, tracedBlock.Header, callSpec, options.BlockOverrides, blobBaseFee);
    }

    private static UInt256? GetCallBlobBaseFee(Transaction call, GethTraceOptions options) =>
        call.MaxFeePerBlobGas is { IsZero: true } ? UInt256.Zero : options.BlockOverrides?.BlobBaseFee;

    private TraceCallTransactionProcessorAdapter CreateCallAdapter(ITransactionProcessor processor,
        BlockHeader header, IReleaseSpec spec, BlockOverride? overrides, UInt256? blobBaseFee)
    {
        TraceCallTransactionProcessorAdapter adapter = new(callDecorator.DecorateFor(processor, RpcCallKind.TraceCall), overrides, blobBaseFee);
        adapter.SetBlockExecutionContext(blockExecutionContextFactory?.Create(header, spec) ?? new BlockExecutionContext(header, spec));
        return adapter;
    }

    private sealed class TraceCallTransactionProcessorAdapter(ITransactionProcessor processor, BlockOverride? overrides, UInt256? blobBaseFee) : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer tracer) =>
            processor.Process(transaction, tracer, ExecutionOptions.SkipValidationAndCommit | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps);

        public void SetBlockExecutionContext(in BlockExecutionContext context)
        {
            // The spec of the call's overridden block: before London the call keeps the context's own PREVRANDAO.
            Hash256? prevRandao = overrides?.PrevRandaoFor(context.Spec);
            if (blobBaseFee is { } fee)
            {
                processor.SetBlockExecutionContext(context.With(prevRandao?.ValueHash256 ?? context.PrevRandao, fee));
            }
            else if (prevRandao is not null)
            {
                // Keeps the context's blob base fee, which a chain-specific context may not derive from the header.
                processor.SetBlockExecutionContext(context.With(prevRandao.ValueHash256, new UInt256(context.BlobBaseFee.Bytes, isBigEndian: true)));
            }
            else
            {
                processor.SetBlockExecutionContext(context);
            }
        }
    }

    /// <summary>Prepares the call when the transaction at <paramref name="callIndex"/> of the traced block starts.</summary>
    /// <remarks>The replay runs copies of the block's transactions, the call included, so the call is recognised by its
    /// position in the block the processor traces rather than by the instance the caller built.</remarks>
    private sealed class CallAtIndexBlockTracer(IBlockTracer inner, BlockHeader? callHeader, int callIndex, Action<Block>? prepareCall,
        BlockLogIndex? prefixLogIndex = null, CancellationToken cancellationToken = default) : IBlockTracer
    {
        private readonly PrefixLogCounter? _prefix = prefixLogIndex is null ? null : new(prefixLogIndex, cancellationToken);
        private Block _block = null!;
        private bool _countingPrefix;
        public bool IsPrepared { get; private set; }
        public bool IsTracingRewards => inner.IsTracingRewards;
        public void StartNewBlockTrace(Block block)
        {
            _block = block;
            // Tracers capture the call context now; prefix execution still uses its separate canonical header.
            inner.StartNewBlockTrace(callHeader is null ? block : block.WithReplacedHeader(callHeader));
        }
        public ITxTracer StartNewTxTrace(Transaction? transaction)
        {
            Transaction[] transactions = _block.Transactions;
            if (transaction is not null && (uint)callIndex < (uint)transactions.Length && ReferenceEquals(transaction, transactions[callIndex]))
            {
                prepareCall?.Invoke(_block);
                IsPrepared = true;
            }
            _countingPrefix = !IsPrepared && transaction is not null && _prefix is not null;
            if (_countingPrefix)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _prefix!.Reset();
                return _prefix;
            }
            return inner.StartNewTxTrace(transaction);
        }
        public void EndTxTrace()
        {
            if (!_countingPrefix) inner.EndTxTrace();
        }
        public void EndBlockTrace() => inner.EndBlockTrace();
        public void ReportReward(Address author, string rewardType, UInt256 rewardValue) => inner.ReportReward(author, rewardType, rewardValue);
    }

    private sealed class PrefixLogCounter(BlockLogIndex index, CancellationToken cancellationToken) : TxTracer, ITxTracer, IFrameTxReceiptTracer, ITxOutputTracingFilter
    {
        private int _frameLogCount;
        public override bool IsTracingReceipt => true;
        public bool IsTracingOutput => false;
        bool ITxTracer.IsCancelable => cancellationToken.CanBeCanceled;
        bool ITxTracer.IsCancelled => cancellationToken.IsCancellationRequested;

        public void Reset() => _frameLogCount = 0;

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) =>
            index.Next += logs.Length;

        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null) =>
            index.Next += _frameLogCount;

        public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
        {
            foreach (TxFrameReceipt receipt in frameReceipts)
            {
                _frameLogCount += receipt.Logs.Length;
            }
        }
    }

    public GethLikeTxTrace? Trace(Hash256 txHash, GethTraceOptions traceOptions, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
    {
        Hash256? blockHash = receiptFinder.FindBlockHash(txHash);
        return blockHash is null ? null : Trace(blockHash, txHash, traceOptions, cancellationToken, writer, pipeWriter);
    }

    public GethLikeTxTrace? Trace(Hash256 blockHash, Hash256 txHash, GethTraceOptions traceOptions, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
    {
        Block? block = blockTree.FindBlock(blockHash, BlockTreeLookupOptions.RequireCanonical);
        if (block is null) return null;

        return TraceImpl(block, txHash, cancellationToken, traceOptions, writer: writer, pipeWriter: pipeWriter);
    }

    [Obsolete("Use the Hash256 overload: a block number resolves only the canonical block at that height.")]
    public GethLikeTxTrace? Trace(ulong blockNumber, int txIndex, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
    {
        Block block = blockTree.FindBlock(blockNumber, BlockTreeLookupOptions.RequireCanonical) ?? throw new InvalidOperationException($"No historical block found for {blockNumber}");
        if ((uint)txIndex >= (uint)block.Transactions.Length) throw new InvalidOperationException($"Block {blockNumber} has only {block.Transactions.Length} transactions and the requested tx index was {txIndex}");

        return TraceImpl(block, block.Transactions[txIndex].Hash, cancellationToken, options, writer: writer, pipeWriter: pipeWriter, txIndex: txIndex);
    }

    public GethLikeTxTrace? Trace(ulong blockNumber, Transaction tx, GethTraceOptions options, CancellationToken cancellationToken)
    {
        Block block = blockTree.FindBlock(blockNumber, BlockTreeLookupOptions.RequireCanonical) ?? throw new InvalidOperationException($"No historical block found for {blockNumber}");
        if (tx.Hash is null) throw new InvalidOperationException("Cannot trace transactions without tx hash set.");

        block = new Block(block.Header.Clone(), BlockBody.WithOneTransactionOnly(tx));
        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverride(block.Header, options.StateOverrides);
        IBlockTracer<GethLikeTxTrace> blockTracer = CreateOptionsTracer(block.Header, options with { TxHash = tx.Hash, IsTraceCall = true }, scope.Component.WorldState, specProvider, null, cancellationToken);
        try
        {
            scope.Component.BlockchainProcessor.Process(block, TraceProcessingOptions.ReadOnlyReplay | ProcessingOptions.UseBlockAsBase, blockTracer.WithCancellation(cancellationToken), cancellationToken);
            return blockTracer.BuildResult().SingleOrDefault();
        }
        finally
        {
            blockTracer.TryDispose();
        }
    }

    public IReadOnlyCollection<GethLikeTxTrace> TraceBlock(BlockParameter blockParameter, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null)
    {
        Block? block = FindBlockForTrace(blockParameter);
        return TraceBlockImpl(block, options, cancellationToken, writer, pipeWriter, includeErrorResult: options.Tracer is { Length: > 0 }, enforceNativeExecutionDeadline: true);
    }

    private Block? FindBlockForTrace(BlockParameter selector)
    {
        if (selector.Type != BlockParameterType.BlockHash) return blockTree.FindBlock(selector);
        if (blockTree.Head is { } head && head.Hash == selector.BlockHash) return head;

        const BlockTreeLookupOptions ReadOnlyLookupOptions = BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing;
        BlockTreeLookupOptions lookupOptions = ReadOnlyLookupOptions;
        if (selector.RequireCanonical) lookupOptions |= BlockTreeLookupOptions.RequireCanonical;
        return blockTree.FindBlock(selector.BlockHash!, lookupOptions);
    }

    public IReadOnlyCollection<GethLikeTxTrace> TraceBlock(byte[] blockRlp, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        TraceBlockImpl(GetBlockToTrace(blockRlp), options, cancellationToken, writer, pipeWriter, allowIndexed: false, processingOptions: TraceProcessingOptions.ReadOnlySigned);

    public IReadOnlyCollection<GethLikeTxTrace> TraceBlock(Block block, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null) =>
        TraceBlockImpl(block, options, cancellationToken, writer, pipeWriter, allowIndexed: false,
            processingOptions: TraceProcessingOptions.ReadOnlySigned, enforceNativeExecutionDeadline: false);

    public IReadOnlyCollection<Hash256> TraceBlockIntermediateRoots(Hash256 blockHash, GethTraceOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blockHash);
        ArgumentNullException.ThrowIfNull(options);

        // Mirror geth: canonical blocks first, fall back to the bad-block store so the diagnostic
        // use case (replaying a rejected block to find divergence) works.
        Block block = blockTree.FindBlock(blockHash)
                      ?? badBlockStore.GetAll().FirstOrDefault(b => b.Hash == blockHash)
                      ?? throw new InvalidOperationException($"Cannot find block {blockHash}");
        if (block.IsGenesis) throw new GenesisNotTraceableException();

        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverrideAtTarget(block.Header, options.StateOverrides);
        IntermediateRootsBlockTracer tracer = new(scope.Component.WorldState, specProvider.GetSpec(block.Header));
        try
        {
            // The replay keeps the signed nonces, so the processor facade does not copy the transactions for it. It
            // still writes the senders it recovers and the gas it spends, so it runs on copies of its own.
            scope.Component.BlockchainProcessor.Process(block.WithOwnTransactions(), TraceProcessingOptions.ReadOnlySigned, tracer.WithCancellation(cancellationToken), cancellationToken);
        }
        catch (InvalidTransactionException e)
        {
            // Mirror geth: a rejected transaction ends the replay, returning the roots of the transactions before it.
            if (_logger.IsDebug) _logger.Debug($"Intermediate roots replay of block {block.ToString(Block.Format.FullHashAndNumber)} stopped: {e.Message}");
        }
        return tracer.BuildResult().OfType<Hash256>().ToArray();
    }

    public StorageRangeVisitor StorageRangeAt(Block block, int txIndex, Address address, in ValueHash256 startKey, int limit, CancellationToken cancellationToken)
    {
        if (block.IsGenesis) throw new GenesisNotTraceableException();
        if ((uint)txIndex >= (uint)Math.Max(block.Transactions.Length, 1)) throw new ArgumentOutOfRangeException(nameof(txIndex));

        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverrideAtTarget(block.Header);
        // Chains whose block processor cannot stop before a transaction (AuRa, Taiko) do not install the trace executor.
        if (scope.Component.TraceExecutor is null) throw new NotSupportedException("Replaying a block up to a transaction is not supported on this chain.");
        IWorldState worldState = scope.Component.WorldState;
        // Keep the lease off the world's read path: trie walks require real storage roots.
        IReleaseSpec commitSpec = specProvider.GetSpec(block.Header);
        StateReadOverlaySlot? slot = txIndex > 0 && prefixSeeds.MayCover(block) ? new() : null;
        try
        {
            IStorageRangeOverlay? storage = slot is not null && prefixSeeds.TrySeed(block, txIndex, slot)
                ? slot.Current as IStorageRangeOverlay : null;
            TransactionTraceBoundary boundary = TransactionTraceBoundary.BeforeTransaction(NullBlockTracer.Instance.WithCancellation(cancellationToken), block, storage is null ? txIndex : 0);
            scope.Component.BlockchainProcessor.Process(block, TraceProcessingOptions.ReadOnlyReplay, boundary, cancellationToken);
            if (!boundary.HasExecuted) throw new InvalidOperationException($"Block {block.Hash} was replayed past transaction {txIndex}, so the state before it is not available.");

            // TryGetAccount opens the storage trie, so check for pending writes before reading the account.
            bool canReadParent = (storage is not null || txIndex == 0) && !worldState.MayHavePendingStorage(address);
            if (storage is not null)
            {
                bool exists = worldState.TryGetAccount(address, out AccountStruct basis);
                if (storage.TryGetAccount(address, exists ? basis.ToAccount() : null, out Account? account))
                {
                    if (account is null) return new StorageRangeVisitor(address, startKey, limit);
                    if (!exists)
                    {
                        worldState.CreateAccount(address, account.Balance, account.Nonce);
                        // Only storage is materialized. A new contract may owe its existence to its code alone.
                        commitSpec = commitSpec.WithoutEip158();
                    }
                }
                if (storage.HasStorage(address))
                {
                    storage.ApplyStorage(worldState, address);
                    canReadParent = false;
                }
            }

            if (canReadParent)
            {
                if (!worldState.TryGetAccount(address, out AccountStruct current) || !current.HasStorage)
                    return new StorageRangeVisitor(address, startKey, limit);
                BlockHeader? parent = blockTree.FindParentHeader(block.Header, BlockTreeLookupOptions.None);
                if (parent is not null && scope.Component.StateReader.GetStorageRoot(parent, address) == current.StorageRoot)
                    return scope.Component.StateReader.CollectStorageRange(parent, address, startKey, limit);
            }
        }
        finally
        {
            slot?.Disarm();
        }

        worldState.Commit(commitSpec, commitRoots: true);
        worldState.CommitTree(block.Number);
        BlockHeader stateHeader = block.Header.Clone();
        stateHeader.StateRoot = worldState.StateRoot;

        return scope.Component.StateReader.CollectStorageRange(stateHeader, address, startKey, limit);
    }

    public IEnumerable<string> TraceBlockToFile(Hash256 blockHash, GethTraceOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blockHash);
        ArgumentNullException.ThrowIfNull(options);

        Block block = blockTree.FindBlock(blockHash) ?? throw new InvalidOperationException($"No historical block found for {blockHash}");

        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverrideAtTarget(block.Header, options.StateOverrides);
        IReleaseSpec spec = specProvider.GetSpec(block.Header);
        GethLikeBlockFileTracer tracer = new(block, options, fileSystem, spec);
        scope.Component.BlockchainProcessor.Process(block, TraceProcessingOptions.ReadOnlyReplay, tracer.WithCancellation(cancellationToken), cancellationToken);

        return tracer.FileNames;
    }

    public IEnumerable<string> TraceBadBlockToFile(Hash256 blockHash, GethTraceOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(blockHash);
        ArgumentNullException.ThrowIfNull(options);

        Block block = badBlockStore
                        .GetAll()
                        .FirstOrDefault(b => b.Hash == blockHash)
                    ?? throw new InvalidOperationException($"No historical block found for {blockHash}");
        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverrideAtTarget(block.Header, options.StateOverrides);
        IReleaseSpec spec = specProvider.GetSpec(block.Header);
        using GethLikeBlockFileTracer tracer = new(block, options, fileSystem, spec);
        scope.Component.BlockchainProcessor.Process(block, TraceProcessingOptions.ReadOnlySigned, tracer.WithCancellation(cancellationToken), cancellationToken);

        return tracer.FileNames;
    }

    private GethLikeTxTrace? TraceImpl(Block block, Hash256? txHash, CancellationToken cancellationToken, GethTraceOptions options,
        bool useBlockAsBase = false, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null, bool allowIndexed = true,
        ProcessingOptions processingOptions = TraceProcessingOptions.ReadOnlyReplay, int txIndex = -1, CallBatch? batch = null,
        Action<Block>? prepareCall = null, bool enforceNativeExecutionDeadline = false)
    {
        ArgumentNullException.ThrowIfNull(txHash);

        // For a synthetic tx trace (`debug_traceCall`), the base block must be the block itself rather than
        // its parent, so that the call runs on the block's post-state.
        if (options.BlockOverrides is not null || options.NoBaseFee)
        {
            block = block.WithReplacedBodyCloned(block.Body);
        }

        // The scope is opened before the block override lands on the header: the parent lookup keys on the
        // header's number, and an overridden number (zero included) would resolve the wrong state, or none.
        // A synthetic call applies its state overrides when it starts, without merkleizing them, as an indexed call does.
        using Scope<BlockProcessingComponents>? scope = batch is not null ? null : useBlockAsBase
            ? blockProcessingEnv.BuildAndOverride(block.Header, stateOverride: null, blockOverride: options.BlockOverrides)
            : blockProcessingEnv.BuildAndOverrideAtTarget(block.Header, options.StateOverrides);
        BlockProcessingComponents components = batch?.Components ?? scope!.Component;

        if (!useBlockAsBase || batch is not null)
        {
            options.BlockOverrides?.ApplyOverrides(block.Header);
        }
        if (options.NoBaseFee)
        {
            block.Header.BaseFeePerGas = UInt256.Zero;
        }

        bool unaltered = allowIndexed && options.StateOverrides is null && options.BlockOverrides is null && !options.NoBaseFee;
        if (txIndex < 0 && !useBlockAsBase && unaltered) txIndex = TransactionTraceBoundary.FindIndex(receiptFinder, prefixSeeds, block, txHash);
        BlockLogIndex? logIndex = null;
        bool countPrefixLogs = false;
        if (!useBlockAsBase && WantsLogIndex(options))
        {
            // Only the unaltered canonical body can take its prefix log count from stored receipts.
            if (txIndex < 0) txIndex = TransactionTraceBoundary.IndexOf(block.Transactions, txHash);
            using ArrayPoolList<int>? firstLogIndexes = unaltered && txIndex >= 0 ? FirstLogIndexes(block) : null;
            countPrefixLogs = firstLogIndexes is null;
            logIndex = new BlockLogIndex(countPrefixLogs ? 0 : firstLogIndexes![txIndex]);
        }

        options = options with { ExecutionCancellationToken = cancellationToken, IsTraceCall = useBlockAsBase };
        IReleaseSpec spec = specProvider.GetSpec(block.Header);
        long destroyRefund = (long)spec.GasCosts.DestroyRefund;
        IBlockTracer<GethLikeTxTrace> tracer = GethLikeBlockDeadlineTracer.Wrap(
            effective => writer is null
                ? CreateOptionsTracer(block.Header, effective, components.WorldState, specProvider, logIndex is null ? null : (_, _) => logIndex)
                : new GethLikeBlockStreamingMemoryTracer(effective, writer, pipeWriter, cancellationToken, destroyRefund),
            options.TxHash == txHash ? options : options with { TxHash = txHash }, cancellationToken, enforceNativeExecutionDeadline: enforceNativeExecutionDeadline);

        try
        {
            IBlockTracer traced = GethLikeBlockDeadlineTracer.WithCancellation(tracer, cancellationToken);
            CallAtIndexBlockTracer? overridesTracer = null;
            if (batch is not null && (!batch.Preparation.Prepared || options.StateOverrides is not null))
            {
                traced = overridesTracer = new CallAtIndexBlockTracer(traced, options.StateOverrides is null ? null : block.Header, 0,
                    b => batch.Prepare(b.Transactions[0], codeInfoRepository, spec, b.Number));
            }
            else if (useBlockAsBase && options.StateOverrides is { } stateOverrides)
            {
                IWorldState state = components.WorldState;
                traced = overridesTracer = new CallAtIndexBlockTracer(traced, block.Header, 0,
                    _ => state.ApplyStateOverrides(codeInfoRepository, stateOverrides, spec, block.Number, merkleize: false));
            }
            if (countPrefixLogs)
            {
                traced = new CallAtIndexBlockTracer(traced, null, txIndex, null, logIndex, cancellationToken);
            }
            CallAtIndexBlockTracer? callTracer = null;
            if (prepareCall is not null) traced = callTracer = new CallAtIndexBlockTracer(traced, null, 0, prepareCall);

            // Counting prefix logs requires replaying the prefix.
            IBlockTracer executionTracer = TransactionTraceBoundary.WrapAt(
                traced, txHash, txIndex, !useBlockAsBase && unaltered && !countPrefixLogs ? prefixSeeds : null);
            if (executionTracer is TransactionTraceBoundary boundary) boundary.CallBatch = batch?.Preparation;
            components.BlockchainProcessor.Process(block, useBlockAsBase ? processingOptions | ProcessingOptions.UseBlockAsBase : processingOptions, executionTracer, cancellationToken);
            if (options.StateOverrides is not null && overridesTracer is { IsPrepared: false }) throw new InvalidOperationException($"The state overrides of the call in block {block.Number} were not applied.");
            if (callTracer is { IsPrepared: false }) throw new InvalidOperationException($"The call in block {block.Number} was not prepared for tracing.");
            return tracer.BuildResult().SingleOrDefault();
        }
        catch (Exception exception) when (tracer is GethLikeBlockDeadlineTracer deadline)
        {
            deadline.HandleFailure(exception);
            throw;
        }
        finally
        {
            tracer.TryDispose();
        }
    }

    /// <summary>Creates the block tracer for <paramref name="options"/>; a JavaScript tracer stops when <paramref name="cancellationToken"/> is cancelled, including while it is being created.</summary>
    public static IBlockTracer<GethLikeTxTrace> CreateOptionsTracer(BlockHeader block, GethTraceOptions options, IWorldState worldState, ISpecProvider specProvider,
        Func<Block, Transaction, BlockLogIndex>? logIndex, CancellationToken cancellationToken) =>
        CreateOptionsTracer(block, options with { ExecutionCancellationToken = cancellationToken }, worldState, specProvider, logIndex);

    public static IBlockTracer<GethLikeTxTrace> CreateOptionsTracer(BlockHeader block, GethTraceOptions options, IWorldState worldState, ISpecProvider specProvider, Func<Block, Transaction, BlockLogIndex>? logIndex = null) =>
        options switch
        {
            { Tracer: GethLikeBlockMuxTracer.TracerName } => CreateMuxTracer(block, options, worldState, specProvider, logIndex),
            { Tracer: var t } when GethLikeNativeTracerFactory.IsNativeTracer(t) => new GethLikeBlockNativeTracer(options.TxHash, CreateNativeTracerFactory(options, worldState, specProvider, logIndex)),
            { Tracer.Length: > 0, CaptureJavaScriptErrors: true } => new RecoveringJavaScriptBlockTracer(
                () => new GethLikeBlockJavaScriptTracer(worldState, specProvider.GetSpec(block), options), options.TxHash, options.DeadlineScope),
            { Tracer.Length: > 0 } => new GethLikeBlockJavaScriptTracer(worldState, specProvider.GetSpec(block), options),
            _ => new GethLikeBlockMemoryTracer(options, (long)specProvider.GetSpec(block).GasCosts.DestroyRefund),
        };

    private static GethLikeBlockMuxTracer CreateMuxTracer(BlockHeader block, GethTraceOptions options, IWorldState worldState, ISpecProvider specProvider,
        Func<Block, Transaction, BlockLogIndex>? logIndex, bool validateWorkerCount = true)
    {
        if (validateWorkerCount && JavaScriptTracerWorker.IsRunnerProcess)
            ThrowIfJavaScriptChildrenExceed(options.TracerConfig, JavaScriptTracerWorker.MaxWorkers);
        return new GethLikeBlockMuxTracer(options,
            child => child.Tracer == GethLikeBlockMuxTracer.TracerName
                ? CreateMuxTracer(block, child, worldState, specProvider, logIndex, validateWorkerCount: false)
                : IsJavaScriptTracer(child)
                    ? new GethLikeBlockJavaScriptTracer(worldState, specProvider.GetSpec(block), child)
                    : CreateOptionsTracer(block, child, worldState, specProvider, logIndex));
    }

    private static NativeTracerFactory CreateNativeTracerFactory(GethTraceOptions options, IWorldState worldState, ISpecProvider specProvider, Func<Block, Transaction, BlockLogIndex>? logIndex) =>
        (b, tx) => GethLikeNativeTracerFactory.CreateTracer(
            logIndex is null ? options : options with { LogIndex = logIndex(b, tx) }, b, tx, worldState, specProvider.GetSpec(b.Header));

    private IReadOnlyCollection<GethLikeTxTrace> TraceBlockImpl(Block? block, GethTraceOptions options, CancellationToken cancellationToken, Utf8JsonWriter? writer = null, PipeWriter? pipeWriter = null, bool allowIndexed = true,
        ProcessingOptions processingOptions = TraceProcessingOptions.ReadOnlyReplay, bool includeErrorResult = false, bool enforceNativeExecutionDeadline = false)
    {
        ArgumentNullException.ThrowIfNull(block);

        // Standalone JavaScript block traces report per-transaction errors; mux child failures abort the RPC.
        options = options with
        {
            CaptureJavaScriptErrors = options.CaptureJavaScriptErrors || options.Tracer is { Length: > 0 },
            ExecutionCancellationToken = cancellationToken
        };

        // A block trace filtered to one transaction is that transaction's trace: the sequential tracer replays the
        // block and keeps one result, and the seeded single-transaction path produces the same result without the
        // replay. The block-level options the sequential path ignores stay with it.
        if (writer is null && options.TxHash is { } target && options.BlockOverrides is null && !options.NoBaseFee)
        {
            GethLikeTxTrace? single = TraceImpl(block, target, cancellationToken, options, allowIndexed: allowIndexed,
                processingOptions: processingOptions, enforceNativeExecutionDeadline: enforceNativeExecutionDeadline);
            IReadOnlyCollection<GethLikeTxTrace> filtered = single is null ? [] : [single];
            return new GethLikeTxTraceCollection(filtered);
        }

        bool streamsNative = writer is not null && options.TxHash is null && GethLikeNativeTracerFactory.IsNativeTracer(options.Tracer);
        bool wantsLogIndex = block.Transactions.Length != 0 && WantsLogIndex(options);
        if (allowIndexed && (writer is null || streamsNative) && options.TxHash is null && options.StateOverrides is null && parallelTracer is not null && !IsJavaScriptTracer(options)
            && TryGetParallelLogIndex(block, wantsLogIndex, out Func<Block, Transaction, BlockLogIndex>? parallelLogIndex)
            && FindParent(block) is { } parent)
        {
            Func<IWorldState, Hash256, IBlockTracer<GethLikeTxTrace>> forTransaction =
                (state, txHash) => GethLikeBlockDeadlineTracer.Wrap(
                    effective => CreateOptionsTracer(block.Header, effective, state, specProvider, parallelLogIndex),
                    options with { TxHash = txHash }, cancellationToken, enforceNativeExecutionDeadline: enforceNativeExecutionDeadline || writer is not null);
            if (writer is null)
            {
                if (parallelTracer.TryTrace(block, parent, forTransaction, afterTransactions: null, cancellationToken, out IReadOnlyList<GethLikeTxTrace>? parallel))
                    return new GethLikeTxTraceCollection(parallel);
            }
            else
            {
                GethLikeTraceStream stream = GethLikeTraceStream.Rent(writer, pipeWriter, cancellationToken, includeErrorResult);
                bool streamed;
                try
                {
                    streamed = parallelTracer.TryStream(block, parent, forTransaction, afterTransactions: null, stream, cancellationToken);
                }
                finally
                {
                    stream.Return();
                }

                if (streamed) return Array.Empty<GethLikeTxTrace>();
            }
        }

        // The replay numbers logs from the body it runs, so a filtered trace counts the logs of the transactions
        // before its target without tracing them.
        Hash256? keptTxHash = wantsLogIndex ? options.TxHash : null;
        int keptTxIndex = keptTxHash is null ? -1 : TransactionTraceBoundary.IndexOf(block.Transactions, keptTxHash);
        BlockLogIndex? sharedLogIndex = wantsLogIndex ? new() : null;

        using Scope<BlockProcessingComponents> scope = blockProcessingEnv.BuildAndOverrideAtTarget(block.Header, options.StateOverrides);

        long destroyRefund = (long)specProvider.GetSpec(block.Header).GasCosts.DestroyRefund;
        Func<Block, Transaction, BlockLogIndex>? logIndex = sharedLogIndex is null ? null : (_, _) => sharedLogIndex;
        IBlockTracer<GethLikeTxTrace> tracer = GethLikeBlockDeadlineTracer.Wrap(
            effective => writer is null
                ? CreateOptionsTracer(block.Header, effective, scope.Component.WorldState, specProvider, logIndex)
                : streamsNative
                    ? new GethLikeBlockNativeStreamingTracer(CreateNativeTracerFactory(effective, scope.Component.WorldState, specProvider, logIndex), writer, pipeWriter, cancellationToken, includeErrorResult, effective.DeadlineScope)
                    : new GethLikeBlockEnvelopeStreamingTracer(effective, writer, pipeWriter, cancellationToken, destroyRefund),
            options, cancellationToken,
            enforceNativeExecutionDeadline: enforceNativeExecutionDeadline || writer is not null, completeBeforeEmission: streamsNative);

        try
        {
            IBlockTracer traced = GethLikeBlockDeadlineTracer.WithCancellation(tracer, cancellationToken);
            if (keptTxIndex > 0)
            {
                traced = new CallAtIndexBlockTracer(traced, null, keptTxIndex, null, sharedLogIndex, cancellationToken);
            }

            IBlockTracer executionTracer = TransactionTraceBoundary.Wrap(traced, keptTxHash);
            scope.Component.BlockchainProcessor.Process(block, processingOptions, executionTracer, cancellationToken);
            // On the streaming path traces are written straight to the writer; the returned collection
            // is discarded by the caller, so avoid wrapping an empty BuildResult in a fresh collection.
            if (writer is not null) return Array.Empty<GethLikeTxTrace>();

            return new GethLikeTxTraceCollection(tracer.BuildResult());
        }
        catch (Exception exception)
        {
            if (tracer is GethLikeBlockDeadlineTracer deadline) deadline.HandleFailure(exception);
            else if (tracer is not IDisposable) DisposeCompletedTraces(tracer, exception);
            throw;
        }
        finally
        {
            tracer.TryDispose();
        }
    }

    private static bool WantsLogIndex(GethTraceOptions options)
    {
        if (options.Tracer == GethLikeBlockMuxTracer.TracerName)
        {
            foreach ((string name, JsonElement childConfig) in GethLikeBlockMuxTracer.ParseConfig(options.TracerConfig))
                if (WantsLogIndex(options with { Tracer = name, TracerConfig = childConfig })) return true;
            return false;
        }

        return options.Tracer == NativeCallTracer.CallTracer
            && NativeCallTracerConfig.FromJson(options.TracerConfig, EthereumJsonSerializer.JsonOptions).WithLog;
    }

    private static void DisposeCompletedTraces(IBlockTracer<GethLikeTxTrace> tracer, Exception failure)
    {
        try
        {
            foreach (GethLikeTxTrace trace in tracer.BuildResult()) trace.Dispose();
        }
        catch (Exception cleanupFailure)
        {
            failure.Data[nameof(DisposeCompletedTraces)] ??= cleanupFailure;
        }
    }

    /// <summary>Seeds each parallel worker's log index from the block's receipts, resolved once on the calling thread.</summary>
    /// <returns><c>false</c> when the indexes are wanted but the receipts cannot supply them, leaving the block to the
    /// sequential replay, which numbers logs from the body.</returns>
    private bool TryGetParallelLogIndex(Block block, bool wantsLogIndex, out Func<Block, Transaction, BlockLogIndex>? logIndex)
    {
        logIndex = null;
        if (!wantsLogIndex) return true;

        using ArrayPoolList<int>? firstLogIndexes = FirstLogIndexes(block);
        if (firstLogIndexes is null) return false;

        Dictionary<Hash256, int> firstLogIndexByTx = [with(block.Transactions.Length)];
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            firstLogIndexByTx[block.Transactions[i].Hash!] = firstLogIndexes[i];
        }

        // A fresh counter per call: a worker may retry a transaction, and each tracer advances its own.
        logIndex = (_, tx) => new BlockLogIndex(firstLogIndexByTx[tx.Hash!]);
        return true;
    }

    /// <summary>The block-wide index of each transaction's first log, from the block's receipts.</summary>
    /// <returns><c>null</c> when the receipts are neither stored nor reproducible, or do not match the body.</returns>
    private ArrayPoolList<int>? FirstLogIndexes(Block block)
    {
        TxReceipt[] receipts;
        try
        {
            if (TryCountStoredLogs(block, out ArrayPoolList<int>? counted)) return counted;
            receipts = receiptFinder.Get(block);
        }
        catch (ResourceNotFoundException)
        {
            // The caller falls back to counting the logs of the body it replays.
            return null;
        }

        if (receipts.Length != block.Transactions.Length) return null;

        ArrayPoolList<int> firstLogIndexes = new(receipts.Length, receipts.Length);
        int next = 0;
        for (int i = 0; i < receipts.Length; i++)
        {
            firstLogIndexes[i] = next;
            next += receipts[i].Logs?.Length ?? 0;
        }

        return firstLogIndexes;
    }

    /// <summary>Counts the logs of the stored receipts without decoding them, their topics or their data.</summary>
    /// <returns><c>false</c> when the iterator does not hold one receipt per transaction; the full read then decides.</returns>
    private bool TryCountStoredLogs(Block block, [NotNullWhen(true)] out ArrayPoolList<int>? firstLogIndexes)
    {
        firstLogIndexes = null;
        if (block.Hash is not { } blockHash || !receiptFinder.TryGetReceiptsIterator(block.Number, blockHash, out ReceiptsIterator iterator)) return false;

        int txCount = block.Transactions.Length;
        ArrayPoolList<int> counted = new(txCount, txCount);
        int next = 0;
        int count = 0;
        using (ReceiptsIterator receipts = iterator)
        {
            while (receipts.TryGetNext(out TxReceiptStructRef receipt))
            {
                if (count == txCount)
                {
                    counted.Dispose();
                    return false;
                }

                counted[count++] = next;
                next += CountLogs(in receipt);
            }
        }

        if (count != txCount)
        {
            counted.Dispose();
            return false;
        }

        firstLogIndexes = counted;
        return true;
    }

    private static int CountLogs(in TxReceiptStructRef receipt)
    {
        if (receipt.Logs is not null) return receipt.Logs.Length;
        if (receipt.LogsRlp.IsEmpty) return 0;

        RlpReader logs = new RlpReader(receipt.LogsRlp).EnterSequence<OffFlag>(out _);
        return logs.CountItems<OffFlag>(int.MaxValue);
    }

    /// <summary>A JavaScript tracer owns a script engine; one per worker at once is not a cost a block trace should pay.</summary>
    private static bool IsJavaScriptTracer(GethTraceOptions options) => IsJavaScriptTracer(options.Tracer);

    private static bool IsJavaScriptTracer(string? tracer) =>
        tracer is { Length: > 0 } && !GethLikeNativeTracerFactory.IsNativeTracer(tracer);

    internal static void ThrowIfJavaScriptChildrenExceed(JsonElement? config, int maxJavaScriptChildren)
    {
        int remaining = maxJavaScriptChildren;
        CountChildren(config);

        void CountChildren(JsonElement? children)
        {
            foreach ((string name, JsonElement child) in GethLikeBlockMuxTracer.ParseConfig(children))
            {
                if (name == GethLikeBlockMuxTracer.TracerName) CountChildren(child);
                else if (IsJavaScriptTracer(name) && --remaining < 0)
                    throw new InvalidDataException($"{GethLikeBlockMuxTracer.TracerName} supports at most {maxJavaScriptChildren} JavaScript tracers.");
            }
        }
    }

    private BlockHeader? FindParent(Block block)
    {
        BlockHeader? parent = null;

        if (!block.IsGenesis)
        {
            parent = blockTree.FindParentHeader(block.Header, BlockTreeLookupOptions.None);

            if (parent?.Hash is null)
                throw new InvalidOperationException("Cannot trace blocks with invalid parents");
        }

        return parent;
    }

    private static Block GetBlockToTrace(byte[] blockRlp) =>
        Rlp.Decode<Block>(blockRlp) ?? throw new RlpReaderException("Block decoded as null.");

    /// <summary>Holds fee overrides while executing a synthetic trace call.</summary>
    public sealed class TraceCallRequestState
    {
        /// <summary>The synthetic call blob fee, or null during canonical execution.</summary>
        public UInt256? BlobBaseFee { get; set; }

        /// <summary>Cancels synchronous ancestry lookup during a synthetic call.</summary>
        public CancellationToken CancellationToken { get; internal set; }
    }

    public record BlockProcessingComponents(IWorldState WorldState, BlockchainProcessorFacade BlockchainProcessor, IStateReader StateReader, TransactionTraceExecutor? TraceExecutor = null);
}
