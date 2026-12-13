// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Messages;
using Nethermind.Core.Metric;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.State;
using Nethermind.State.Proofs;
using static Nethermind.Consensus.Processing.IBlockProcessor;

namespace Nethermind.Consensus.Processing;

public partial class BlockProcessor(
    ISpecProvider specProvider,
    IBlockValidator blockValidator,
    IRewardCalculator rewardCalculator,
    IBlockTransactionsExecutor blockTransactionsExecutor,
    IWorldState stateProvider,
    IReceiptStorage receiptStorage,
    IBeaconBlockRootHandler beaconBlockRootHandler,
    IBlockhashStore blockHashStore,
    ILogManager logManager,
    IWithdrawalProcessor withdrawalProcessor,
    IExecutionRequestsProcessor executionRequestsProcessor,
    IBlockAccessListManager balManager)
    : IBlockProcessor
{
    private static readonly ParallelOptions TwoThreadOptions = new() { MaxDegreeOfParallelism = 2 };
    protected readonly ISpecProvider _specProvider = specProvider;
    protected readonly IWorldState _stateProvider = stateProvider;
    protected readonly IBlockAccessListManager _balManager = balManager;
    protected readonly IBlockTransactionsExecutor _blockTransactionsExecutor = blockTransactionsExecutor;
    protected readonly ILogManager _logManager = logManager;
    private readonly ILogger _logger = logManager.GetClassLogger<BlockProcessor>();
    private readonly Lazy<BlockAccessListSystemContractHandler> _balSystemContractHandler = new(() => new(balManager));
    private readonly Lazy<SystemContractHandler> _standardSystemContractHandler = new(() =>
        new(beaconBlockRootHandler, blockHashStore, withdrawalProcessor, executionRequestsProcessor));
    private ISystemContractHandler _systemContractHandler;

    /// <summary>
    /// We use a single receipt tracer for all blocks. Internally receipt tracer forwards most of the calls
    /// to any block-specific tracers.
    /// </summary>
    protected BlockReceiptsTracer ReceiptsTracer { get; set; } = new();

    /// <summary>Requests a fresh parent-state scope and ordinary sequential execution.</summary>
    public sealed class BlockAccessListSequentialRetryException(BlockHeader block, string message, Exception? innerException = null)
        : InvalidBlockException(block, message, innerException);

    public event Action<Block>? TransactionsExecuted;

    public virtual (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token)
    {
        if (_logger.IsTrace) _logger.Trace($"Processing block {suggestedBlock.ToString(Block.Format.Short)} ({options})");

        _balManager.PrepareForProcessing(suggestedBlock, spec, options);

        _systemContractHandler = _balManager.Enabled ? _balSystemContractHandler.Value : _standardSystemContractHandler.Value;

        ApplyDaoTransition(suggestedBlock);
        Block block = PrepareBlockForProcessing(suggestedBlock);
        TxReceipt[] receipts;
        bool processed = false;
        try
        {
            receipts = ProcessBlock(block, blockTracer, options, spec, token);
            if (!ZkEvmFlag.IsActive && blockTracer is PayloadImprovementTracer { Discarded: true }) return (block, receipts);
            processed = true;
            ValidateProcessedBlock(suggestedBlock, options, block, receipts);
            _blockTransactionsExecutor.PublishTransactionProcessedEvents();
        }
        catch (InvalidBlockException ex) when (IsBlockAccessListFailure(ex))
        {
            if (_balManager.ParallelExecutionEnabled)
            {
                // Some checks run only on the parallel path, so record these rejections separately.
                Interlocked.Increment(ref Blockchain.Metrics.ParallelBlockAccessListRejections);
                if (_logger.IsWarn) _logger.Warn($"Parallel validation rejected block {suggestedBlock.ToString(Block.Format.FullHashAndNumber)} for its block access list: {ex.Message}");
            }

            KeepGeneratedBlockAccessList(suggestedBlock, block.GeneratedBlockAccessList);
            throw;
        }
        finally
        {
            _blockTransactionsExecutor.ClearTransactionProcessedEvents();
            if (!processed) block.DisposeAccountChanges();
        }

        if (options.ContainsFlag(ProcessingOptions.StoreReceipts))
        {
            StoreTxReceipts(block, receipts, spec);
        }

        return (block, receipts);
    }

    private static bool HasFrameTransaction(Block block)
    {
        foreach (Transaction tx in block.Transactions)
        {
            if (tx.Type == TxType.FrameTx) return true;
        }

        return false;
    }

    // The manager resets its generated access list in place for the next block, so the bad-block store gets a copy.
    private static void KeepGeneratedBlockAccessList(Block suggestedBlock, GeneratedBlockAccessList? generated) =>
        suggestedBlock.EncodedGeneratedBlockAccessList = generated is null ? null : BlockAccessListDecoder.EncodeToBytes(generated);

    private static bool IsBlockAccessListFailure(InvalidBlockException e) =>
        e is BlockAccessListBasedWorldState.InvalidBlockLevelAccessListException
            or BlockAccessListManager.ParallelExecutionException { InnerException: BlockAccessListBasedWorldState.InvalidBlockLevelAccessListException };

    private void ValidateProcessedBlock(Block suggestedBlock, ProcessingOptions options, Block block, TxReceipt[] receipts)
    {
        ThrowIfProducedBlockExceedsItemLimit(block);

        if (!options.ContainsFlag(ProcessingOptions.NoValidation) && !blockValidator.ValidateProcessedBlock(block, receipts, suggestedBlock, out string? error))
        {
            block.DisposeAccountChanges();
            KeepGeneratedBlockAccessList(suggestedBlock, suggestedBlock.GeneratedBlockAccessList);
            if (_logger.IsWarn) _logger.Warn(InvalidBlockHelper.GetMessage(suggestedBlock, "invalid block after processing"));
            throw new InvalidBlockException(suggestedBlock, error);
        }

        PostValidation(suggestedBlock, block, receipts, options);
    }

    /// <summary>
    /// EIP-7928: a producer's transaction selection leaves room for the end-of-block steps, so a built block over
    /// <c>block_gas_limit / ITEM_COST</c> means that reserve missed some end-of-block work. Such a block is invalid
    /// everywhere, so it is rejected here instead of being returned as a payload; the payload keeps its previous best
    /// build and the executor reserves the excess in later builds on the same parent.
    /// </summary>
    /// <remarks>
    /// A block without transactions is rejected too, but reserves nothing: transactions never remove items, so its
    /// items are the least any block on this parent with these withdrawals can have, and no build of this payload is
    /// valid.
    /// </remarks>
    private void ThrowIfProducedBlockExceedsItemLimit(Block block)
    {
        if (_blockTransactionsExecutor is not IBlockProductionTransactionsExecutor producer
            || block.GeneratedBlockAccessList is not { } blockAccessList)
        {
            return;
        }

        int itemCount = block is BlockToProduce { CommittedTransactions.AccessList: { } retained }
            ? retained.ItemCount
            : blockAccessList.ItemCount;
        if (!Eip7928Constants.ExceedsItemLimit(itemCount, block.Header.GasLimit)) return;

        ulong maxItems = block.Header.GasLimit / Eip7928Constants.ItemCost;
        string error = BlockErrorMessages.BlockAccessListGasLimitExceeded((ulong)itemCount, maxItems);
        if (block.Transactions.Length == 0)
        {
            if (_logger.IsError) _logger.Error($"Block {block.Number} cannot be built within the block access list item limit, even without transactions: {error}");
        }
        else
        {
            producer.ReportItemLimitExceeded(itemCount - (long)maxItems);
        }

        block.DisposeAccountChanges();
        throw new InvalidBlockException(block, error);
    }

    protected virtual void PostValidation(Block suggestedBlock, Block processedBlock, TxReceipt[] receipts, ProcessingOptions options)
    {
        // Block is valid, copy the execution artifacts back onto the suggested block.
        // Forward sync suggests blocks without BAL payloads, so the generated BAL needs to
        // follow the suggested block through main-chain updates and persistence.
        suggestedBlock.AccountChanges = processedBlock.AccountChanges;
        suggestedBlock.ExecutionRequests = processedBlock.ExecutionRequests;
        suggestedBlock.GeneratedBlockAccessList = processedBlock.GeneratedBlockAccessList;
        suggestedBlock.EncodedBlockAccessList = processedBlock.EncodedBlockAccessList ?? suggestedBlock.EncodedBlockAccessList;
    }

    protected bool ShouldComputeStateRoot(BlockHeader header) =>
        !header.IsGenesis || !_specProvider.GenesisStateUnavailable;

    protected virtual BlockExecutionContext CreateBlockExecutionContext(BlockHeader header, IReleaseSpec spec) =>
        new(header, spec);

    protected virtual TxReceipt[] ProcessBlock(
        Block block,
        IBlockTracer blockTracer,
        ProcessingOptions options,
        IReleaseSpec spec,
        CancellationToken token)
    {
        BlockBody body = block.Body;
        BlockHeader header = block.Header;

        // EIP-7668: set before tracing so receipts are built with the zero-length bloom instead of computing one.
        if (spec.IsEip7668Enabled) header.Bloom = Bloom.ZeroLength;

        ReceiptsTracer.SetOtherTracer(blockTracer);
        ReceiptsTracer.StartNewBlockTrace(block);

        _blockTransactionsExecutor.SetBlockExecutionContext(CreateBlockExecutionContext(block.Header, spec));

        _balManager.Setup(block);

        bool prepared = false;
        PrepareIncrementalPayloadState(block, blockTracer, spec, ref prepared);
        if (!prepared) ApplyPreExecutionChanges(block, spec, blockTracer);

        TxReceipt[]? receipts = null;
        TryProcessWithReceiptPrefix(block, blockTracer, options, spec, token, ref receipts);
        if (receipts is not null) return receipts;

        receipts = _blockTransactionsExecutor.ProcessTransactions(block, options, ReceiptsTracer, token);

        if (!ZkEvmFlag.IsActive && blockTracer is PayloadImprovementTracer { Discarded: true }) return receipts;

        // Signal that transactions are done — subscribers can cancel background work (e.g. prewarmer)
        // to free the thread pool for blooms, receipts root, state root parallel work below
        TransactionsExecuted?.Invoke(block);

        return FinalizeBlock(block, blockTracer, options, spec, receipts);
    }

    partial void TryProcessWithReceiptPrefix(Block block, IBlockTracer blockTracer, ProcessingOptions options,
        IReleaseSpec spec, CancellationToken token, ref TxReceipt[]? receipts);

    partial void PrepareIncrementalPayloadState(Block block, IBlockTracer tracer, IReleaseSpec spec, ref bool prepared);

    private protected virtual void ApplyPreExecutionChanges(Block block, IReleaseSpec spec, IBlockTracer blockTracer)
    {
        // EIP-8253: the fork-block nonce bump precedes every pre-execution system call.
        _balManager.ApplyZeroNonceStorageAccountsTransition(block.Header, spec);
        _systemContractHandler.StoreBeaconRoot(block, spec, NullTxTracer.Instance);
        _systemContractHandler.ApplyBlockhashStateChanges(block.Header, spec);
        CommitState(spec);
    }

    protected virtual TxReceipt[] FinalizeBlock(Block block, IBlockTracer blockTracer, ProcessingOptions options,
        IReleaseSpec spec, TxReceipt[] receipts) =>
        FinalizeBlock<OnFlag>(block, blockTracer, spec, receipts);

    /// <summary>
    /// Finalizes the block; <typeparamref name="TComputesCommitments"/> selects whether the blooms, the receipts root,
    /// the storage and state roots and the header hash are derived. A replay whose only product is its trace reads none of them.
    /// </summary>
    protected TxReceipt[] FinalizeBlock<TComputesCommitments>(Block block, IBlockTracer blockTracer, IReleaseSpec spec, TxReceipt[] receipts)
        where TComputesCommitments : struct, IFlag
    {
        using ParallelUnbalancedWork.WorkerScope workerScope = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        return FinalizeBlock<TComputesCommitments>(block, blockTracer, spec, receipts, null);
    }

    private TxReceipt[] FinalizeBlock<TComputesCommitments>(Block block, IBlockTracer blockTracer, IReleaseSpec spec,
        TxReceipt[] receipts, ReceiptTrie.IPreparedRoot? preparedRoot)
        where TComputesCommitments : struct, IFlag
    {
        // EIP-8116: execution relies on running totals, so convert to per-transaction gas once before the receipts root.
        if (spec.IsEip8116Enabled)
        {
            receipts.SetEip8116GasUsed();
        }

        BlockHeader header = block.Header;

        (Bloom BlockBloom, Hash256 ReceiptsRoot) receiptResults = default;
        // EIP-7668: ProcessBlock set the zero-length header bloom and the receipts were built with it, so no blooms are computed.
        bool bloomsRemoved = spec.IsEip7668Enabled;
        int firstNewReceipt = ZkEvmFlag.IsActive ? 0 : preparedRoot?.PrefixCount ?? (block as BlockToProduce)?.ReusedReceiptCount ?? 0;
        bool inBackground = preparedRoot is not null || (TComputesCommitments.IsActive && ShouldCalculateReceiptsInBackground(receipts));
        // Receipts are immutable apart from their blooms now; overlap with the first state commit too.
        using ParallelUnbalancedWork.BackgroundWork? bloomWork = inBackground && !bloomsRemoved
            ? StartBloomComputation(receipts, firstNewReceipt) : null;
        using ParallelUnbalancedWork.BackgroundWork? receiptWork = bloomWork is not null
            ? bloomWork.ContinueWith(() =>
            {
                if (preparedRoot is null)
                    receiptResults = (AccumulateBlockBloom(receipts), CalculateReceiptsRoot(receipts, spec, block));
                else
                    preparedRoot.CompleteSuffix(root => receiptResults = (AccumulateBlockBloom(receipts), root));
            })
            : inBackground
                ? ParallelUnbalancedWork.BackgroundFor(0, 1, TwoThreadOptions, _ => receiptResults = (Bloom.ZeroLength, CalculateReceiptsRoot(receipts, spec, block)))
                : null;

        CommitState(spec);

        if (spec.IsEip4844Enabled)
        {
            header.BlobGasUsed = BlobGasCalculator.CalculateBlobGas(block.Transactions);
        }

        if (receiptWork is null && TComputesCommitments.IsActive)
        {
            if (!bloomsRemoved)
            {
                CalculateBlooms(receipts, firstNewReceipt);
            }

            header.ReceiptsRoot = CalculateReceiptsRoot(receipts, spec, block);
        }

        ApplyMinerRewards(block, blockTracer, spec);
        _systemContractHandler.ProcessWithdrawals(block, spec);

        // We need to do a commit here as in _executionRequestsProcessor while executing system transactions
        // the spec has Eip158Enabled=false, so we end up persisting empty accounts created while processing withdrawals.
        CommitState(spec);

        _systemContractHandler.ProcessExecutionRequests(block, _stateProvider, receipts, spec);

        ReceiptsTracer.EndBlockTrace(accumulateBlockBloom: receiptWork is null && TComputesCommitments.IsActive && !bloomsRemoved);

        // The last system call has finished the producer's BAL. Join its encoder before the next build can reset the list.
        BlockAccessListManager? producerBal = !ZkEvmFlag.IsActive && inBackground && block is BlockToProduce { PayloadRound: not null }
            && _balManager is BlockAccessListManager { Enabled: true } manager ? manager : null;
        (byte[] Bytes, Hash256 Hash) encodedBal = default;
        using ParallelUnbalancedWork.BackgroundWork? balWork = producerBal?.PrepareBlockAccessList(block) is { } generated
            ? ParallelUnbalancedWork.BackgroundFor(0, 1, TwoThreadOptions, _ => encodedBal = producerBal.EncodeBlockAccessList(block, generated))
            : null;

        if (TComputesCommitments.IsActive)
        {
            if (!ZkEvmFlag.IsActive && block is BlockToProduce { PayloadRound: not null } candidate &&
                _stateProvider.ScopeProvider is PayloadFinalizationScopeProvider finalizer)
                finalizer.BeginFinalization(candidate, _stateProvider as WorldState, spec.BlockLevelAccessListsEnabled);
            CommitStateAndStorageRoots(spec);
        }
        else
        {
            CommitState(spec);
        }

        if (BlockchainProcessor.IsMainProcessingThread)
        {
            SetAccountChanges(block);
        }

        if (TComputesCommitments.IsActive && ShouldComputeStateRoot(header))
        {
            ComputeStateRoot(header);
        }

        if (receiptWork is not null)
        {
            receiptWork.WaitForCompletion();
            preparedRoot?.WaitForPrefix();
            (header.Bloom, header.ReceiptsRoot) = receiptResults;
        }

        if (balWork is not null)
        {
            balWork.WaitForCompletion();
            (block.EncodedBlockAccessList, header.BlockAccessListHash) = encodedBal;
        }
        else if (producerBal is null)
        {
            _balManager.SetBlockAccessList(block);
        }

        if (TComputesCommitments.IsActive)
        {
            header.Hash = header.CalculateHash();
        }

        if (BlockchainProcessor.IsMainProcessingThread)
        {
            Evm.Metrics.PublishBlockGasPrices(block.Transactions, spec.IsEip1559Enabled, header.BaseFeePerGas);
        }

        return receipts;
    }

    private void CommitState(IReleaseSpec spec)
    {
        using MetricsTimer<CommitTimeSink> _ = new();
        _stateProvider.Commit(spec, commitRoots: false);
    }

    private void CommitStateAndStorageRoots(IReleaseSpec spec)
    {
        using MetricsTimer<StorageMerkleTimeSink> _ = new();
        _stateProvider.Commit(spec, commitRoots: true);
    }

    private void ComputeStateRoot(BlockHeader header)
    {
        using (MetricsTimer<StateRootTimeSink> _ = new())
        {
            _stateProvider.RecalculateStateRoot();
        }
        header.StateRoot = _stateProvider.StateRoot;
    }

    private static partial bool ShouldCalculateReceiptsInBackground(TxReceipt[] receipts);

    private static int CountLogs(TxReceipt[] receipts)
    {
        int count = 0;
        foreach (TxReceipt? t in receipts)
        {
            count += t.Logs?.Length ?? 0;
        }

        return count;
    }

    private static Bloom AccumulateBlockBloom(TxReceipt[] receipts)
    {
        Bloom blockBloom = new();
        foreach (TxReceipt? t in receipts)
        {
            blockBloom.Accumulate(t.Bloom!);
        }

        return blockBloom;
    }

    protected virtual Hash256 CalculateReceiptsRoot(TxReceipt[] receipts, IReleaseSpec spec, Block block)
    {
        using MetricsTimer<ReceiptsRootTimeSink> _ = new();
        return ReceiptsRootCalculator.Instance.GetReceiptsRoot(receipts, spec, block.ReceiptsRoot);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ParallelUnbalancedWork.BackgroundWork StartBloomComputation(TxReceipt[] receipts, int firstNewReceipt)
    {
        long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
        ParallelOptions options = receipts.Length - firstNewReceipt <= Environment.ProcessorCount
            ? TwoThreadOptions : ParallelUnbalancedWork.DefaultOptions;
        return ParallelUnbalancedWork.BackgroundFor(firstNewReceipt, receipts.Length, options,
            i => receipts[i].CalculateBloom(), () =>
            {
                if (ExecutionMetricsFlag.IsActive)
                    BloomsTimeSink.AddTicks(Stopwatch.GetElapsedTime(started).Ticks);
            });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CalculateBlooms(TxReceipt[] receipts, int firstNewReceipt)
    {
        using MetricsTimer<BloomsTimeSink> _ = new();

        // Parallel scheduling overhead exceeds the bloom computation cost for small blocks.
        if (receipts.Length - firstNewReceipt <= Environment.ProcessorCount)
        {
            foreach (TxReceipt t in receipts.AsSpan(firstNewReceipt))
            {
                t.CalculateBloom();
            }

            return;
        }

        ParallelUnbalancedWork.For(
            firstNewReceipt,
            receipts.Length,
            ParallelUnbalancedWork.DefaultOptions,
            receipts,
            static (i, receipts) =>
            {
                receipts[i].CalculateBloom();
                return receipts;
            });
    }

    // Timing sinks — forward elapsed ticks into the appropriate EVM metric counters.
    // CommitStateAndStorageRoots and ComputeStateRoot both feed StateHashTime (sum of the two),
    // so each sink also bumps StateHashTime alongside its specific metric.
    // Each sink wires IsEnabled to ExecutionMetricsFlag.IsActive: when the flag is off, the JIT
    // folds the surrounding MetricsTimer's Stopwatch calls and AddTicks dispatch to nothing.
    private readonly struct CommitTimeSink : IMetricSink
    {
        public static void AddTicks(long ticks) => Evm.Metrics.IncrementCommitTime(ticks);
        public static bool IsEnabled => ExecutionMetricsFlag.IsActive;
    }

    private readonly struct StorageMerkleTimeSink : IMetricSink
    {
        public static void AddTicks(long ticks)
        {
            Evm.Metrics.IncrementStateHashTime(ticks);
            Evm.Metrics.IncrementStorageMerkleTime(ticks);
        }
        public static bool IsEnabled => ExecutionMetricsFlag.IsActive;
    }

    private readonly struct StateRootTimeSink : IMetricSink
    {
        public static void AddTicks(long ticks)
        {
            Evm.Metrics.IncrementStateHashTime(ticks);
            Evm.Metrics.IncrementStateRootTime(ticks);
        }
        public static bool IsEnabled => ExecutionMetricsFlag.IsActive;
    }

    private readonly struct ReceiptsRootTimeSink : IMetricSink
    {
        public static void AddTicks(long ticks) => Evm.Metrics.IncrementReceiptsRootTime(ticks);
        public static bool IsEnabled => ExecutionMetricsFlag.IsActive;
    }

    private readonly struct BloomsTimeSink : IMetricSink
    {
        public static void AddTicks(long ticks) => Evm.Metrics.IncrementBloomsTime(ticks);
        public static bool IsEnabled => ExecutionMetricsFlag.IsActive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SetAccountChanges(Block block)
    {
        ArrayPoolList<AddressAsKey>? worldStateChanges = _stateProvider.GetAccountChanges();
        // Already set from the BAL when its changes went straight to the scope: the world state adds only what it did not cover.
        if (block.AccountChanges is not { } balChanges || block.BlockAccessList is not { } bal)
        {
            block.AccountChanges = worldStateChanges;
            return;
        }

        if (worldStateChanges is null) return;

        using (worldStateChanges)
        {
            foreach (AddressAsKey address in worldStateChanges.AsSpan())
            {
                if (bal.GetAccountChanges(address) is not { HasStateChanges: true }) balChanges.Add(address);
            }
        }
    }

    private void StoreTxReceipts(Block block, TxReceipt[] txReceipts, IReleaseSpec spec) =>
        // Setting canonical is done when the BlockAddedToMain event is fired.
        // The durable write is deferred off the processing path; visibility is synchronous.
        receiptStorage.InsertDeferred(block, txReceipts, spec);

    protected virtual Block PrepareBlockForProcessing(Block suggestedBlock)
    {
        if (_logger.IsTrace) _logger.Trace($"{suggestedBlock.Header.ToString(BlockHeader.Format.Full)}");
        BlockHeader bh = suggestedBlock.Header;
        BlockHeader headerForProcessing = bh.CloneForProcessing();

        if (!ShouldComputeStateRoot(bh))
        {
            headerForProcessing.StateRoot = bh.StateRoot;
        }

        Block block = suggestedBlock.WithReplacedHeader(headerForProcessing);
        block.BlockAccessList = suggestedBlock.BlockAccessList;

        return block;
    }

    private void ApplyMinerRewards(Block block, IBlockTracer tracer, IReleaseSpec spec)
    {
        if (_logger.IsTrace) _logger.Trace("Applying miner rewards:");
        BlockReward[] rewards = rewardCalculator.CalculateRewards(block);
        if (tracer.IsTracingRewards)
        {
            for (int i = 0; i < rewards.Length; i++)
            {
                BlockReward reward = rewards[i];
                // we need this tracer to be able to track any potential miner account creation
                using ITxTracer txTracer = tracer.StartNewTxTrace(null);

                ApplyMinerReward(reward, spec);

                tracer.EndTxTrace();
                tracer.ReportReward(reward.Address, reward.RewardType.ToLowerString(), reward.Value);
                if (txTracer.IsTracingState)
                {
                    _stateProvider.Commit(spec, txTracer);
                }
            }
        }
        else
        {
            for (int i = 0; i < rewards.Length; i++)
            {
                ApplyMinerReward(rewards[i], spec);
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ApplyMinerReward(BlockReward reward, IReleaseSpec spec)
    {
        if (_logger.IsTrace) TraceMinerReward(reward);

        _stateProvider.AddToBalanceAndCreateIfNotExists(reward.Address, reward.Value, spec);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceMinerReward(BlockReward reward) => _logger.Trace($"  {(BigInteger)reward.Value / (BigInteger)Unit.Ether:N3}{Unit.EthSymbol} for account at {reward.Address}");

    /// <summary>Applies the DAO irregular state change when this block is the DAO fork block.</summary>
    /// <remarks>
    /// Split by build: the zkEVM guest serves post-merge blocks only, and naming the Dao fork here
    /// would compile its whole ancestor chain into the guest.
    /// </remarks>
    private partial void ApplyDaoTransition(Block block);

}
