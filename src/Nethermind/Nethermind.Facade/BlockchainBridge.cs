// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Trie;
using Nethermind.TxPool;
using Block = Nethermind.Core.Block;
using System.Threading;
using Nethermind.Core.Specs;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Evm.GasPolicy;
using Nethermind.Core.Messages;
using Nethermind.Serialization.Rlp;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.State;
using Nethermind.Config;
using Nethermind.Facade.Find;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using Transaction = Nethermind.Core.Transaction;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus;
using Nethermind.Evm.State;
using Nethermind.State.OverridableEnv;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Eip2930;
using Nethermind.Consensus.Stateless;
using Autofac.Features.AttributeFilters;

namespace Nethermind.Facade
{
    [Todo(Improve.Refactor, "I want to remove BlockchainBridge, split it into something with logging, state and tx processing. Then we can start using independent modules.")]
    public class BlockchainBridge(
        IShareableOverridableEnvSource<BlockchainBridge.BlockProcessingComponents> processingEnv,
        IShareableTxProcessorSource shareableTxProcessorSource,
        SimulateReadOnlyBlocksProcessingEnvPool simulateEnvPool,
        Lazy<IWitnessGeneratingBlockProcessingEnvFactory> witnessGeneratingBlockProcessingEnvFactory,
        IBlockTree blockTree,
        IPoSSwitcher poSSwitcher,
        IBlockStore blockStore,
        IStateReader stateReader,
        ITxPool txPool,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptStorage,
        FilterStore filterStore,
        IEthereumEcdsa ecdsa,
        ITimestamper timestamper,
        IRpcLogFinder logFinder,
        IBlockAccessListStore balStore,
        ISpecProvider specProvider,
        IBlocksConfig blocksConfig,
        IBlockTimestampMsProvider blockTimestampMsProvider,
        ICallTransactionProcessorDecorator callProcessorDecorator,
        ITxValidator txValidator,
        IBlockExecutionContextFactory? blockExecutionContextFactory = null)
        : IBlockchainBridge
    {
        private readonly SimulateBridgeHelper _simulateBridgeHelper = new(blocksConfig, specProvider);

        public Block? HeadBlock
        {
            get
            {
                return blockTree.Head;
            }
        }

        private bool TryGetCanonicalTransaction(
            Hash256 txHash,
            [NotNullWhen(true)] out Transaction? transaction,
            [NotNullWhen(true)] out TxReceipt? receipt,
            [NotNullWhen(true)] out BlockHeader? header,
            out int logIndexStart)
        {
            Hash256? blockHash = receiptStorage.FindBlockHash(txHash);
            if (blockHash is not null)
            {
                header = blockTree.FindHeader(blockHash, BlockTreeLookupOptions.RequireCanonical);
                if (header is not null && TryGetFromStoredBlock(header, txHash, out transaction, out receipt, out logIndexStart))
                {
                    return true;
                }

                Block? block = blockTree.FindBlock(blockHash, BlockTreeLookupOptions.RequireCanonical);
                if (block is not null)
                {
                    int txIndex = block.GetTransactionIndex(txHash.ValueHash256);
                    if (txIndex != -1)
                    {
                        transaction = block.Transactions[txIndex];
                        TxReceipt[] receipts = receiptStorage.Get(block);
                        receipt = receipts.Length > txIndex ? receipts[txIndex] : null;
                        logIndexStart = receipts.GetBlockLogFirstIndex(txIndex);

                        if (receipt is not null && receipt.TxHash == txHash)
                        {
                            // A block decoded outside the block cache has no senders even when its receipts come from cache.
                            transaction.SenderAddress ??= receipt.Sender;
                            header = block.Header;
                            return true;
                        }
                    }
                }
            }

            transaction = null;
            receipt = null;
            header = null;
            logIndexStart = 0;
            return false;
        }

        public bool TryGetStoredTransaction(BlockHeader header, int index, out Transaction? transaction, out int transactionCount)
        {
            if (header.Hash is null || blockStore.GetReceiptRecoveryBlock(header.Number, header.Hash) is not { } block)
            {
                transaction = null;
                transactionCount = 0;
                return false;
            }

            try
            {
                transactionCount = block.TransactionCount;
                transaction = (uint)index < (uint)transactionCount ? block.GetTransaction(index) : null;
                return true;
            }
            finally
            {
                block.Dispose();
            }
        }

        /// <summary>Takes the transaction and its receipt from the stored block and receipts, decoding no other transaction or receipt.</summary>
        private bool TryGetFromStoredBlock(
            BlockHeader header,
            Hash256 txHash,
            [NotNullWhen(true)] out Transaction? transaction,
            [NotNullWhen(true)] out TxReceipt? receipt,
            out int logIndexStart)
        {
            transaction = null;
            if (blockStore.GetReceiptRecoveryBlock(header.Number, header.Hash!) is not { } block)
            {
                receipt = null;
                logIndexStart = 0;
                return false;
            }

            try
            {
                if (!receiptStorage.TryGetReceipt(block, txHash, out receipt, out int txIndex, out logIndexStart) || receipt.TxHash != txHash)
                {
                    return false;
                }

                transaction = block.GetTransaction(txIndex);
                transaction.SenderAddress ??= receipt.Sender;
                return true;
            }
            finally
            {
                block.Dispose();
            }
        }

        public (TxReceipt? Receipt, ulong BlockTimestamp, TxGasInfo? GasInfo, int LogIndexStart, ulong? BlockTimestampMs) GetTxReceiptInfo(Hash256 txHash)
        {
            if (TryGetCanonicalTransaction(txHash, out Transaction? tx, out TxReceipt? txReceipt, out BlockHeader? header, out int blockLogIndexStart))
            {
                IReleaseSpec spec = specProvider.GetSpec(header);
                // EIP-8116: logIndex counts within the receipt.
                int logIndexStart = spec.IsEip8116Enabled ? 0 : blockLogIndexStart;
                return (txReceipt, header.Timestamp, tx.GetGasInfo(spec, header), logIndexStart, blockTimestampMsProvider.GetTimestampMs(header));
            }

            return (null, 0, null, 0, null);
        }

        public bool TryGetTransaction(Hash256 txHash, [NotNullWhen(true)] out TransactionLookupResult? result, bool checkTxnPool = true)
        {
            if (TryGetCanonicalTransaction(txHash, out Transaction? tx, out TxReceipt? txReceipt, out BlockHeader? header, out int _))
            {
                TransactionForRpcContext extraData = new(
                    chainId: specProvider.ChainId,
                    blockHash: header.Hash!,
                    blockNumber: header.Number,
                    txIndex: txReceipt!.Index,
                    blockTimestamp: header.Timestamp,
                    baseFee: header.BaseFeePerGas,
                    receipt: txReceipt,
                    spec: specProvider.GetSpec(header),
                    excessBlobGas: header.ExcessBlobGas,
                    blockTimestampMs: blockTimestampMsProvider.GetTimestampMs(header));


                result = new TransactionLookupResult(tx, extraData, null);
                return true;
            }

            if (checkTxnPool && txPool.TryGetPendingTransaction(txHash, out MempoolTransaction? transaction))
            {
                result = new TransactionLookupResult(transaction.Transaction, TransactionForRpcContext.ForPending(specProvider, blockTree.Head?.Header, blocksConfig.SecondsPerSlot), transaction.NetworkWrapper);
                return true;
            }

            result = null;
            return false;
        }

        public TxReceipt? GetReceipt(Hash256 txHash)
        {
            Hash256? blockHash = receiptStorage.FindBlockHash(txHash);
            return blockHash is not null ? receiptStorage.Get(blockHash).ForTransaction(txHash) : null;
        }

        public CallOutput Call(BlockHeader header, Transaction tx, Dictionary<Address, AccountOverride>? stateOverride, UInt256? blobBaseFeeOverride, BlockOverride? blockOverride, bool noBaseFee, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            if (GetUnsupportedBlockOverrideError(blockOverride) is { } error) return new() { Error = error };
            blobBaseFeeOverride = GetBlobBaseFeeOverride(tx, blobBaseFeeOverride);
            header = CloneForCall(header, noBaseFee);
            return HasOverrides(stateOverride, blobBaseFeeOverride, blockOverride)
                ? CallExclusive(header, tx, stateOverride, blobBaseFeeOverride, blockOverride, cancellationToken, frameRequest)
                : CallShareable(header, tx, cancellationToken, frameRequest);
        }

        public Result<BundleSimulation> CallBundle(BlockHeader parent, Transaction[] transactions, BlockOverride blockOverride, ulong gasCap, CancellationToken cancellationToken)
        {
            (BlockHeader header, IReleaseSpec spec) = CreateBundleBlock(parent, blockOverride);
            if (ExceedsBlockSize(parent, transactions, spec))
                return Result<BundleSimulation>.Fail(BlockErrorMessages.ExceededBlockSizeLimit(spec.Eip7934MaxRlpBlockSize));
            using Scope<BlockProcessingComponents> scope = processingEnv.BuildAndOverride(parent.Clone());
            IWorldState worldState = scope.Component.WorldState;
            ITransactionProcessor processor = scope.Component.TransactionProcessor;
            scope.Component.RequestState.BlobBaseFeeOverride = null;
            if (header.Number > parent.Number)
            {
                ApplyBundleBlockhashHistory(scope.Component.BlockhashStore, parent, header, spec);
                worldState.Commit(spec, commitRoots: false);
            }
            processor.SetBlockExecutionContext(blockExecutionContextFactory?.Create(header, spec) ?? new BlockExecutionContext(header, spec));

            Address coinbase = header.GasBeneficiary ?? Address.Zero;
            UInt256 initialBalance = worldState.GetBalance(coinbase);
            UInt256 balanceBefore = initialBalance;
            ulong gasLeft = gasCap;
            ulong blobGas = 0;
            BundleTracer tracer = new();
            CancellationTxTracer cancellableTracer = tracer.WithCancellation(cancellationToken);
            BundledTransactionResult[] results = new BundledTransactionResult[transactions.Length];
            for (int i = 0; i < results.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Transaction tx = transactions[i];
                tx.Hash ??= tx.CalculateHash();
                blobGas += BlobGasCalculator.CalculateBlobGas(tx);
                if (GetBundledTransactionError(tx, header, spec, gasLeft, blobGas, tracer) is { } error)
                    return Result<BundleSimulation>.Fail($"transaction {i} ({tx.Hash}): {error}");

                tracer.StartTransaction();
                TransactionResult result = processor.Execute(tx, cancellableTracer);
                if (!result.TransactionExecuted)
                    return Result<BundleSimulation>.Fail($"transaction {i} ({tx.Hash}): {result.ErrorDescription}");

                gasLeft = gasLeft.SaturatingSub(tracer.GasSpent);
                UInt256 balance = worldState.GetBalance(coinbase);
                results[i] = new BundledTransactionResult(tx, tracer.GasSpent, tracer.Fees, balance.SaturatingSub(balanceBefore),
                    tracer.ReturnValue ?? [], tracer.StatusCode == StatusCode.Success ? null : DescribeBundledFailure(result, tracer.Error));
                balanceBefore = balance;
            }

            return Result<BundleSimulation>.Success(new BundleSimulation(balanceBefore.SaturatingSub(initialBalance), results));
        }

        /// <summary>Records the blocks from <paramref name="parent"/> up to the one of <paramref name="header"/> in the EIP-2935 history contract.</summary>
        /// <remarks>
        /// The blocks between the two do not exist, so their slots are cleared. The ring buffer would otherwise still hold the
        /// hashes of much older blocks there.
        /// </remarks>
        private static void ApplyBundleBlockhashHistory(IBlockhashStore store, BlockHeader parent, BlockHeader header, IReleaseSpec spec)
        {
            if (!spec.IsEip2935Enabled) return;

            BlockHeader recording = parent.CreateSimulatedChild(header.Timestamp);
            store.ApplyBlockhashStateChanges(recording, spec);
            recording.ParentHash = Keccak.Zero;
            recording.Number = Math.Max(recording.Number, header.Number.SaturatingSub(spec.Eip2935RingBufferSize));
            while (recording.Number < header.Number)
            {
                recording.Number++;
                store.ApplyBlockhashStateChanges(recording, spec);
            }
        }

        /// <remarks>As in Flashbots, a revert is named without its reason, which the return data holds.</remarks>
        private static string DescribeBundledFailure(TransactionResult result, string? tracerError) =>
            (result.EvmExceptionType == EvmExceptionType.Revert ? null : result.GetErrorMessage(tracerError))
            ?? EvmExceptionType.Revert.GetEvmExceptionDescription()!;

        private string? GetBundledTransactionError(Transaction tx, BlockHeader header, IReleaseSpec spec, ulong gasLeft, ulong blobGas, BundleTracer tracer)
        {
            // The gas limit of a frame transaction leaves out its intrinsic gas and calldata floor.
            ulong gasLimit = FrameTxValidation.TryCalculateGasBudget(tx, spec, out _, out _, out ulong maxGas) ? maxGas : tx.GasLimit;
            tx.SenderAddress ??= RecoverTxSender(tx, useSignatureChainId: !spec.ValidateChainId);
            return tx.SenderAddress is null ? "the sender cannot be recovered"
                : gasLimit > gasLeft ? $"gas limit {gasLimit} exceeds the gas left for the bundle, {gasLeft}"
                : !FitsBlockGas(tx, header.GasLimit, spec, tracer) ? TransactionResult.BlockGasLimitExceeded.ErrorDescription
                : blobGas > spec.GasCosts.MaxBlobGasPerBlock ? $"the bundle exceeds the blob gas limit of a block, {spec.GasCosts.MaxBlobGasPerBlock}"
                : txValidator.IsWellFormed(tx, spec, header.GasLimit).Error;
        }

        /// <summary>Whether <paramref name="tx"/> fits in the gas its block has left, in each dimension under EIP-8037.</summary>
        private static bool FitsBlockGas(Transaction tx, ulong blockGasLimit, IReleaseSpec spec, BundleTracer tracer) =>
            Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(tx, spec, out ulong executionReservation, out ulong stateReservation)
            && Eip8037BlockGasInclusionCheck.Validate(blockGasLimit, tracer.BlockExecutionGas, tracer.BlockStateGas, executionReservation, stateReservation) == Eip8037BlockGasInclusionCheck.Outcome.Ok;

        /// <summary>Whether a block of only <paramref name="transactions"/> is above the EIP-7934 limit.</summary>
        /// <remarks>The header of <paramref name="parent"/> stands in for the block's own, whose roots are unknown.</remarks>
        private static bool ExceedsBlockSize(BlockHeader parent, Transaction[] transactions, IReleaseSpec spec) =>
            spec.IsEip7934Enabled
            && (Rlp.GetDecoder<Block>() ?? new BlockDecoder()).GetLength(new Block(parent, new BlockBody(transactions, null, spec.WithdrawalsEnabled ? [] : null)), RlpBehaviors.None) > spec.Eip7934MaxRlpBlockSize;

        /// <summary>Creates the header of the block after <paramref name="parent"/> that a bundle runs in, and its spec.</summary>
        private (BlockHeader Header, IReleaseSpec Spec) CreateBundleBlock(BlockHeader parent, BlockOverride blockOverride)
        {
            BlockHeader source = CloneWithPostMergeFlag(parent);
            BlockHeader header = source.CreateSimulatedChild(parent.Timestamp + blocksConfig.SecondsPerSlot);
            ulong number = blockOverride.Number ?? header.Number;
            IReleaseSpec spec = specProvider.GetSpec(number, blockOverride.Time ?? header.Timestamp);
            bool followsParent = number > parent.Number;
            header.IsPostMerge = source.IsPostMerge
                || followsParent && SimulateBridgeHelper.IsChildPostMerge(specProvider, parent, blockTree.GetTotalDifficulty(parent), number);
            // The first block after the merge takes no difficulty from its proof-of-work parent.
            if (source.IsPostMerge || !header.IsPostMerge) header.Difficulty = parent.Difficulty;
            header.MixHash = parent.MixHash;
            header.Beneficiary = parent.GasBeneficiary;
            header.BaseFeePerGas = BaseFeeCalculator.Calculate(parent, spec);
            header.ExcessBlobGas = spec.IsEip4844Enabled ? BlobGasCalculator.CalculateExcessBlobGas(parent, spec) : null;
            blockOverride.ApplyOverrides(header);
            header.SlotNumber = _simulateBridgeHelper.GetSlotNumber(spec, specProvider, parent, header.SlotNumber, header.Timestamp);
            // BLOCKHASH finds the state block by Hash and serves it only to a block that descends from it.
            header.Hash = parent.Hash;
            header.ParentHash = followsParent ? parent.Hash : parent.ParentHash;
            return (header, spec);
        }

        private CallOutput CallShareable(BlockHeader header, Transaction tx, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            if (!shareableTxProcessorSource.TryBuild(header, out IReadOnlyTxProcessingScope? scope)) return StateUnavailable(header);
            using IDisposable _ = scope;
            return RunCall(scope.WorldState, scope.TransactionProcessor, header, tx, blobBaseFeeOverride: null, cancellationToken, frameRequest);
        }

        private CallOutput CallExclusive(BlockHeader header, Transaction tx, Dictionary<Address, AccountOverride>? stateOverride, UInt256? blobBaseFeeOverride, BlockOverride? blockOverride, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            // The env opens the scope on the base block, applies the block override, and commits the
            // (possibly empty) override at the overridden block number — so the overridden header used below resolves.
            if (!TryBuildAndOverrideCall(header, stateOverride, blockOverride, out Scope<BlockProcessingComponents>? scope)) return StateUnavailable(header);
            using IDisposable _ = scope;
            // Dual-write: RequestState feeds the VM-time decorator; RunCall applies it during pre-VM header prep.
            scope.Component.RequestState.BlobBaseFeeOverride = blobBaseFeeOverride;
            return RunCall(scope.Component.WorldState, scope.Component.TransactionProcessor, header, tx, blobBaseFeeOverride, cancellationToken, frameRequest);
        }

        /// <summary>
        /// The copy of <paramref name="header"/> a call runs in, which carries the restored <see cref="BlockHeader.IsPostMerge"/>
        /// and which the overrides and <see cref="PrepareCall"/> modify.
        /// </summary>
        private BlockHeader CloneForCall(BlockHeader header, bool noBaseFee)
        {
            BlockHeader callHeader = CloneWithPostMergeFlag(header);
            callHeader.GasUsed = 0;
            if (noBaseFee) callHeader.BaseFeePerGas = 0;
            return callHeader;
        }

        /// <summary>Copies <paramref name="header"/> with <see cref="BlockHeader.IsPostMerge"/> restored, before any override changes the copy.</summary>
        private BlockHeader CloneWithPostMergeFlag(BlockHeader header)
        {
            BlockHeader copy = header.Clone();
            poSSwitcher.RestorePostMergeForCall(copy);
            return copy;
        }

        /// <summary>Opens the exclusive scope on <paramref name="callHeader"/>, the call's own copy, and applies the overrides to it.</summary>
        /// <remarks>
        /// A <c>prevRandao</c> override that counts under the overridden block's spec (see <see cref="BlockOverride.PrevRandaoFor"/>)
        /// makes the copy post-merge, so PREVRANDAO returns it on a block from before the merge too. A set flag is never
        /// cleared. Unlike a value passed in the context, the flag survives the header clone the frame-gas search runs its probes on.
        /// </remarks>
        private bool TryBuildAndOverrideCall(BlockHeader callHeader, Dictionary<Address, AccountOverride>? stateOverride, BlockOverride? blockOverride,
            [NotNullWhen(true)] out Scope<BlockProcessingComponents>? scope)
        {
            if (!processingEnv.TryBuildAndOverride(callHeader, stateOverride, blockOverride, out scope)) return false;
            if (blockOverride?.PrevRandao is not null && blockOverride.PrevRandaoFor(specProvider.GetSpec(callHeader)) is not null)
                callHeader.IsPostMerge = true;
            return true;
        }

        private static CallOutput StateUnavailable(BlockHeader header) =>
            new() { Error = $"No state available for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}" };

        private CallOutput RunCall(IWorldState nonceSource, ITransactionProcessor txProcessor, BlockHeader header, Transaction tx, UInt256? blobBaseFeeOverride, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            txProcessor = callProcessorDecorator.DecorateFor(txProcessor, RpcCallKind.Call);
            CallOutputTracer tracer = new();
            BlockExecutionContext blockContext = PrepareCall(nonceSource, header, tx, blobBaseFeeOverride, frameRequest, out string? feeError);
            TransactionResult result = feeError is not null
                ? TransactionResult.ErrorType.MalformedTransaction.WithDetail(feeError)
                : TipAboveFeeCap(tx, blockContext.Spec) is { } tipAboveFeeCap
                ? tipAboveFeeCap
                : TryCall(txProcessor, tx, in blockContext, tracer.WithCancellation(cancellationToken));

            string? error = result.GetErrorMessage(tracer.Error);
            if (result.TransactionExecuted && error is not null && result.EvmExceptionType is not EvmExceptionType.Revert)
            {
                // The call keeps its changes, so the rerun that names the failure must start from the state the call started from.
                nonceSource.Reset(resetBlockChanges: false);
                if (ExecutionFailureText.TryDescribe(txProcessor, tx, in blockContext, result.EvmExceptionType, error, cancellationToken, out string failureText, ExecutionOptions.SkipTxGasCaps))
                {
                    error = failureText;
                }
            }

            return new CallOutput
            {
                Error = error,
                GasSpent = tracer.GasSpent,
                OutputData = tracer.ReturnValue,
                InputError = !result.TransactionExecuted,
                ExecutionReverted = result.EvmExceptionType == EvmExceptionType.Revert,
            };
        }

        // Empty dict coalesces to no override: the exclusive env path is a free DoS vector for a no-op overlay.
        private static bool HasOverrides(Dictionary<Address, AccountOverride>? stateOverride, UInt256? blobBaseFeeOverride, BlockOverride? blockOverride) =>
            stateOverride is { Count: > 0 } || blobBaseFeeOverride is not null ||
            blockOverride is not null && HasBlockOverrides(blockOverride);

        internal static string? GetUnsupportedBlockOverrideError(BlockOverride? blockOverride) =>
            blockOverride?.BeaconRoot is not null ? BlockOverride.BeaconRootNotSupported
            : blockOverride?.Withdrawals is not null ? BlockOverride.WithdrawalsNotSupported
            : null;

        internal static bool HasBlockOverrides(BlockOverride blockOverride) =>
            blockOverride.Number is not null ||
            blockOverride.PrevRandao is not null ||
            blockOverride.Time is not null ||
            blockOverride.GasLimit is not null ||
            blockOverride.FeeRecipient is not null ||
            blockOverride.BaseFeePerGas is not null ||
            blockOverride.BlobBaseFee is not null;

        /// <summary>
        /// Returns the blob base fee override <paramref name="tx"/> runs with: zero for a blob call without a positive blob
        /// fee cap, which then pays no blob fee, as in Geth's eth_call, and <paramref name="blobBaseFeeOverride"/> otherwise.
        /// An omitted cap of such a call is set to zero on <paramref name="tx"/>. A frame transaction is priced by its
        /// <c>max_fee</c>, which covers its blob gas.
        /// </summary>
        internal static UInt256? GetBlobBaseFeeOverride(Transaction tx, UInt256? blobBaseFeeOverride)
        {
            if (!tx.CarriesBlobs || !(tx.MaxFeePerBlobGas ?? UInt256.Zero).IsZero || (tx.Type == TxType.FrameTx && !tx.MaxFee.IsZero))
                return blobBaseFeeOverride;

            tx.MaxFeePerBlobGas = UInt256.Zero;
            return UInt256.Zero;
        }

        public SimulateOutput<TTrace> Simulate<TTrace>(BlockHeader header, SimulatePayload<TransactionWithSourceDetails> payload, ISimulateBlockTracerFactory<TTrace> simulateBlockTracerFactory, ulong gasCapLimit, CancellationToken cancellationToken)
        {
            using SimulateReadOnlyBlocksProcessingEnvPool.PooledScope pooled = simulateEnvPool.Begin(header);
            SimulateReadOnlyBlocksProcessingScope env = pooled.Scope;
            env.SimulateRequestState.Validate = payload.Validation;
            IBlockTracer<TTrace> tracer = simulateBlockTracerFactory.CreateSimulateBlockTracer(payload.TraceTransfers, env.WorldState, env.SpecProvider, header, cancellationToken);
            try
            {
                SimulateBridgeHelper.ExecutionEnvironment execution = new(env.WorldState, env.SpecProvider, env.CodeInfoRepository,
                    env.SimulateRequestState, env.BlockProcessor);
                return _simulateBridgeHelper.TrySimulate(header, payload, tracer, execution, gasCapLimit, cancellationToken, blockTree: env.BlockTree);
            }
            finally
            {
                tracer.TryDispose();
            }
        }

        public CallOutput EstimateGas(BlockHeader header, Transaction tx, int errorMargin, Dictionary<Address, AccountOverride>? stateOverride, UInt256? blobBaseFeeOverride, BlockOverride? blockOverride, ulong gasCap, bool noBaseFee, CancellationToken cancellationToken)
        {
            if (GetUnsupportedBlockOverrideError(blockOverride) is { } error) return new() { Error = error };
            BlobFeeCapFill blobFeeCapFill = new(tx.SupportsBlobs && tx.MaxFeePerBlobGas is null, blobBaseFeeOverride);
            blobBaseFeeOverride = GetBlobBaseFeeOverride(tx, blobBaseFeeOverride);
            header = CloneForCall(header, noBaseFee);

            return HasOverrides(stateOverride, blobBaseFeeOverride, blockOverride)
                ? EstimateGasExclusive(header, tx, errorMargin, stateOverride, blobBaseFeeOverride, blockOverride, gasCap, blobFeeCapFill, cancellationToken)
                : EstimateGasShareable(header, tx, errorMargin, gasCap, blobFeeCapFill, cancellationToken);
        }

        public Result<TxFrame[]> EstimateFrameGas(BlockHeader header, Transaction tx, bool[] fillExecution, bool[] fillState, ulong gasCap, int errorMargin,
            Func<ulong, UInt256>? maxFeeAt, Dictionary<Address, AccountOverride>? stateOverride, BlockOverride? blockOverride, CancellationToken cancellationToken,
            out bool executionReverted)
        {
            executionReverted = false;
            if (GetUnsupportedBlockOverrideError(blockOverride) is { } error) return Result<TxFrame[]>.Fail(error);
            BlockHeader executionHeader = CloneWithPostMergeFlag(header);
            // The requested block's context, as the gas estimate that follows uses.
            if (HasOverrides(stateOverride, null, blockOverride))
            {
                if (!TryBuildAndOverrideCall(executionHeader, stateOverride, blockOverride, out Scope<BlockProcessingComponents>? scope))
                    return Result<TxFrame[]>.Fail(StateUnavailable(header).Error!);
                using IDisposable _ = scope;
                GasEstimator estimator = new(scope.Component.TransactionProcessor, scope.Component.WorldState);
                scope.Component.RequestState.BlobBaseFeeOverride = blockOverride?.BlobBaseFee;
                return estimator.EstimateFrameGas(tx, PrepareCall(scope.Component.WorldState, executionHeader, tx, blobBaseFeeOverride: blockOverride?.BlobBaseFee),
                    fillExecution, fillState, gasCap, errorMargin, maxFeeAt, cancellationToken, out executionReverted);
            }
            if (!shareableTxProcessorSource.TryBuild(executionHeader, out IReadOnlyTxProcessingScope? shared))
                return Result<TxFrame[]>.Fail(StateUnavailable(header).Error!);
            using IDisposable __ = shared;
            GasEstimator sharedEstimator = new(shared.TransactionProcessor, shared.WorldState);
            return sharedEstimator.EstimateFrameGas(tx, PrepareCall(shared.WorldState, executionHeader, tx, blobBaseFeeOverride: null),
                fillExecution, fillState, gasCap, errorMargin, maxFeeAt, cancellationToken, out executionReverted);
        }

        private CallOutput EstimateGasShareable(BlockHeader header, Transaction tx, int errorMargin, ulong gasCap, BlobFeeCapFill blobFeeCapFill, CancellationToken cancellationToken)
        {
            if (!shareableTxProcessorSource.TryBuild(header, out IReadOnlyTxProcessingScope? scope)) return EstimateGasStateUnavailable(header, tx);
            using IDisposable _ = scope;
            return RunEstimateGas(scope.TransactionProcessor, scope.WorldState, header, tx, errorMargin, gasCap, blobBaseFeeOverride: null, blobFeeCapFill, cancellationToken);
        }

        private CallOutput EstimateGasExclusive(BlockHeader header, Transaction tx, int errorMargin, Dictionary<Address, AccountOverride>? stateOverride, UInt256? blobBaseFeeOverride, BlockOverride? blockOverride, ulong gasCap, BlobFeeCapFill blobFeeCapFill, CancellationToken cancellationToken)
        {
            if (!TryBuildAndOverrideCall(header, stateOverride, blockOverride, out Scope<BlockProcessingComponents>? scope)) return EstimateGasStateUnavailable(header, tx);
            using IDisposable _ = scope;
            BlockProcessingComponents components = scope.Component;
            components.RequestState.BlobBaseFeeOverride = blobBaseFeeOverride;
            return RunEstimateGas(components.TransactionProcessor, components.WorldState, header, tx, errorMargin, gasCap, blobBaseFeeOverride, blobFeeCapFill, cancellationToken);
        }

        /// <summary>Whether the request left the blob fee cap to be filled, and the blob base fee override it carried.</summary>
        private readonly record struct BlobFeeCapFill(bool IsFilled, UInt256? BlobBaseFeeOverride);

        /// <summary>
        /// A failure without standard text names the gas the next block's rules fund, run with the blob fee cap
        /// filled from the next block's blob base fee when the request left it out.
        /// </summary>
        private FundedRunContext CreateFundedRunContext(BlockHeader header, BlobFeeCapFill blobFeeCapFill)
        {
            IReleaseSpec fundingSpec = specProvider.GetSpec(header.Number + 1, header.Timestamp + blocksConfig.SecondsPerSlot);
            if (!blobFeeCapFill.IsFilled)
                return new FundedRunContext(fundingSpec, null);

            BlockHeader nextHeader = header.Clone();
            nextHeader.Number += 1;
            nextHeader.Timestamp = Math.Max(header.Timestamp + blocksConfig.SecondsPerSlot, timestamper.UnixTime.Seconds);
            IReleaseSpec nextSpec = specProvider.GetSpec(nextHeader);
            if (!nextSpec.IsEip4844Enabled)
                return new FundedRunContext(fundingSpec, null);

            nextHeader.ExcessBlobGas = BlobGasCalculator.CalculateExcessBlobGas(header, nextSpec);
            BlobGasCalculator.TryCalculateFeePerBlobGas(nextHeader, nextSpec.BlobBaseFeeUpdateFraction, out UInt256 blobBaseFee);
            return new FundedRunContext(fundingSpec, blobFeeCapFill.BlobBaseFeeOverride ?? blobBaseFee);
        }

        // A rejected transaction reports, as GasSpent, the gas limit the RPC error names.
        private static CallOutput EstimateGasStateUnavailable(BlockHeader header, Transaction tx)
        {
            CallOutput output = StateUnavailable(header);
            output.InputError = true;
            output.GasSpent = tx.GasLimit;
            return output;
        }

        private CallOutput RunEstimateGas(ITransactionProcessor txProcessor, IWorldState worldState, BlockHeader header, Transaction tx, int errorMargin, ulong gasCap, UInt256? blobBaseFeeOverride, BlobFeeCapFill blobFeeCapFill, CancellationToken cancellationToken)
        {
            // Before PrepareCall, which sets the header's blob gas used to the call's.
            FundedRunContext fundedRunContext = CreateFundedRunContext(header, blobFeeCapFill);
            BlockExecutionContext blockContext = PrepareCall(worldState, header, tx, blobBaseFeeOverride);
            GasEstimation estimation = new GasEstimator(callProcessorDecorator.DecorateFor(txProcessor, RpcCallKind.EstimateGas), worldState).Estimate(
                tx, in blockContext, (ulong)errorMargin, gasCap, fundedRunContext, cancellationToken);

            return new CallOutput
            {
                Error = estimation.Error,
                GasSpent = estimation.RejectedGasLimit ?? estimation.Gas,
                OutputData = estimation.RevertData ?? [],
                InputError = estimation.RejectedGasLimit is not null,
                ExecutionReverted = estimation.Reverted
            };
        }

        public CallOutput CreateAccessList(BlockHeader header, Transaction tx, Dictionary<Address, AccountOverride>? stateOverride, bool optimize, UInt256? blobBaseFeeOverride, bool noBaseFee, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            header = CloneForCall(header, noBaseFee);
            return HasOverrides(stateOverride, blobBaseFeeOverride, blockOverride: null)
                ? CreateAccessListExclusive(header, tx, stateOverride, optimize, blobBaseFeeOverride, cancellationToken, frameRequest)
                : CreateAccessListShareable(header, tx, optimize, cancellationToken, frameRequest);
        }

        private CallOutput CreateAccessListShareable(BlockHeader header, Transaction tx, bool optimize, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            if (!shareableTxProcessorSource.TryBuild(header, out IReadOnlyTxProcessingScope? scope)) return StateUnavailable(header);
            using IDisposable _ = scope;
            AccessList? originalAccessList = tx.AccessList;
            try
            {
                return ConvergeAccessList(scope.WorldState, scope.TransactionProcessor, blobBaseFeeOverride: null, header, tx, optimize, cancellationToken, frameRequest);
            }
            finally
            {
                tx.AccessList = originalAccessList;
            }
        }

        private CallOutput CreateAccessListExclusive(BlockHeader header, Transaction tx, Dictionary<Address, AccountOverride>? stateOverride, bool optimize, UInt256? blobBaseFeeOverride, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            if (!processingEnv.TryBuildAndOverride(header, stateOverride, blockOverride: null, out Scope<BlockProcessingComponents>? scope)) return StateUnavailable(header);
            using IDisposable _ = scope;
            BlockProcessingComponents components = scope.Component;
            components.RequestState.BlobBaseFeeOverride = blobBaseFeeOverride;

            AccessList? originalAccessList = tx.AccessList;
            try
            {
                return ConvergeAccessList(components.WorldState, components.TransactionProcessor, blobBaseFeeOverride, header, tx, optimize, cancellationToken, frameRequest);
            }
            finally
            {
                tx.AccessList = originalAccessList;
            }
        }

        private CallOutput ConvergeAccessList(IWorldState nonceSource, ITransactionProcessor txProcessor, UInt256? blobBaseFeeOverride,
            BlockHeader header, Transaction tx, bool optimize, CancellationToken cancellationToken, FrameTransactionForRpc? frameRequest)
        {
            txProcessor = callProcessorDecorator.DecorateFor(txProcessor, RpcCallKind.CreateAccessList);
            (CallOutput output, EvmExceptionType failure) = AccessListExecutor.Create(nonceSource, header, tx, specProvider.GetSpec(header), ecdsa, specProvider.ChainId, optimize,
                tracer => TryCallAndRestore(nonceSource, txProcessor, header, tx, blobBaseFeeOverride, frameRequest, tracer), cancellationToken);
            if (!output.InputError && output.Error is not null && !output.ExecutionReverted)
            {
                // The transaction still carries the access list of the final run, so the rerun fails the same way.
                BlockExecutionContext blockContext = PrepareCall(nonceSource, header, tx, blobBaseFeeOverride);
                if (ExecutionFailureText.TryDescribe(txProcessor, tx, in blockContext, failure, output.Error, cancellationToken, out string failureText))
                    output.Error = failureText;
            }
            return output;
        }

        /// <summary>Runs <paramref name="transaction"/> without validation and keeps its changes in the world state.</summary>
        /// <remarks>
        /// The call neither commits nor restores: the world state scope it runs in drops the changes when it closes.
        /// <see cref="ExecutionOptions.BuildUp"/> is set because <see cref="ExecutionOptions.SkipValidation"/> alone
        /// routes the call to the system transaction processor.
        /// </remarks>
        private static TransactionResult TryCall(ITransactionProcessor txProcessor, Transaction transaction, in BlockExecutionContext blockContext, ITxTracer tracer)
        {
            try
            {
                txProcessor.SetBlockExecutionContext(in blockContext);
                return txProcessor.Process(transaction, tracer,
                    ExecutionOptions.SkipValidation | ExecutionOptions.BuildUp | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps);
            }
            catch (InsufficientBalanceException)
            {
                return TransactionResult.InsufficientSenderBalance;
            }
        }

        private TransactionResult TryCallAndRestore(
            IWorldState nonceSource,
            ITransactionProcessor txProcessor,
            BlockHeader blockHeader,
            Transaction transaction,
            UInt256? blobBaseFeeOverride,
            FrameTransactionForRpc? frameRequest,
            ITxTracer tracer)
        {
            try
            {
                return CallAndRestore(nonceSource, txProcessor, blockHeader, transaction, blobBaseFeeOverride, frameRequest, tracer);
            }
            catch (InsufficientBalanceException)
            {
                return TransactionResult.InsufficientSenderBalance;
            }
        }

        private TransactionResult CallAndRestore(
            IWorldState nonceSource,
            ITransactionProcessor txProcessor,
            BlockHeader blockHeader,
            Transaction transaction,
            UInt256? blobBaseFeeOverride,
            FrameTransactionForRpc? frameRequest,
            ITxTracer tracer)
        {
            BlockExecutionContext blockExecutionContext = PrepareCall(nonceSource, blockHeader, transaction, blobBaseFeeOverride, frameRequest, out string? feeError);
            return feeError is not null
                ? TransactionResult.ErrorType.MalformedTransaction.WithDetail(feeError)
                : TipAboveFeeCap(transaction, blockExecutionContext.Spec) is { } tipAboveFeeCap
                ? tipAboveFeeCap
                : txProcessor.CallAndRestore(transaction, in blockExecutionContext, tracer);
        }

        /// <summary>Readies <paramref name="transaction"/> to run on top of <paramref name="blockHeader"/>, the call's own copy, and returns that block's execution context.</summary>
        private BlockExecutionContext PrepareCall(IWorldState nonceSource, BlockHeader blockHeader, Transaction transaction, UInt256? blobBaseFeeOverride, FrameTransactionForRpc? frameRequest = null) =>
            PrepareCall(nonceSource, blockHeader, transaction, blobBaseFeeOverride, frameRequest, out _);

        private BlockExecutionContext PrepareCall(IWorldState nonceSource, BlockHeader blockHeader, Transaction transaction, UInt256? blobBaseFeeOverride, FrameTransactionForRpc? frameRequest, out string? feeError)
        {
            transaction.SenderAddress ??= Address.Zero;

            IReleaseSpec releaseSpec = specProvider.GetSpec(blockHeader);
            feeError = FrameTransactionForRpc.ResolveCallNonce(transaction, nonceSource, releaseSpec, frameRequest);

            UInt256 blobBaseFee = UInt256.Zero;

            if (releaseSpec.IsEip4844Enabled)
            {
                blockHeader.BlobGasUsed = BlobGasCalculator.CalculateBlobGas(transaction);

                BlobGasCalculator.TryCalculateFeePerBlobGas(blockHeader, releaseSpec.BlobBaseFeeUpdateFraction, out blobBaseFee);

                if (blobBaseFeeOverride.HasValue)
                    blobBaseFee = blobBaseFeeOverride.Value;

                if (transaction.Type is TxType.Blob && transaction.MaxFeePerBlobGas is null)
                {
                    transaction.MaxFeePerBlobGas = blobBaseFee;
                }
            }
            transaction.Hash = transaction.Type <= TxType.FrameTx ? null : transaction.CalculateHash();
            return blockExecutionContextFactory?.Create(blockHeader, releaseSpec) ?? new BlockExecutionContext(blockHeader, releaseSpec, blobBaseFee);
        }

        /// <summary>Wraps <see cref="TransactionExtensions.GetTipAboveFeeCapError"/> as a <see cref="TransactionResult"/>.</summary>
        private static TransactionResult? TipAboveFeeCap(Transaction tx, IReleaseSpec spec) =>
            tx.GetTipAboveFeeCapError(spec) is { } error
                ? TransactionResult.ErrorType.MalformedTransaction.WithDetail(error)
                : null;

        public ulong GetChainId() => blockTree.ChainId;

        public IEnumerable<FilterLog> GetLogs(
            BlockParameter fromBlock,
            BlockParameter toBlock,
            HashSet<AddressAsKey>? addresses = null,
            IEnumerable<Hash256[]?>? topics = null,
            CancellationToken cancellationToken = default)
        {
            LogFilter filter = GetFilter(fromBlock, toBlock, addresses, topics);
            return logFinder.FindLogs(filter, cancellationToken);
        }

        public LogFilter GetFilter(
            BlockParameter fromBlock,
            BlockParameter toBlock,
            HashSet<AddressAsKey>? addresses = null,
            IEnumerable<Hash256[]?>? topics = null) => filterStore.CreateLogFilter(fromBlock, toBlock, addresses, topics, false);

        public IEnumerable<FilterLog> GetLogs(
            LogFilter filter,
            BlockHeader fromBlock,
            BlockHeader toBlock,
            CancellationToken cancellationToken = default) => logFinder.FindLogs(filter, fromBlock, toBlock, cancellationToken);

        public void RecoverTxSenders(Block block)
        {
            Transaction[] transactions = block.Transactions;
            if (HaveSenders(transactions)) return;

            // Senders are read straight from the stored receipts: decoding them whole would also build their logs,
            // blooms and recovered fields, and cache them, none of which a sender needs.
            if (!receiptStorage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator))
            {
                RecoverTxSendersFromReceipts(block);
                return;
            }

            using ReceiptsIterator receipts = iterator;
            if (receipts.CountRemaining() != transactions.Length)
            {
                RecoverEachTxSender(block);
                return;
            }

            bool? useSignatureChainId = null;
            int i = 0;
            for (; i < transactions.Length && receipts.TryGetNext(out TxReceiptStructRef receipt); i++)
            {
                Transaction transaction = transactions[i];
                if (transaction.SenderAddress is not null) continue;

                // An absent sender decodes to the shared zero address, which a stored one never aliases.
                transaction.SenderAddress = receipt.Sender.Bytes != Address.Zero.Bytes
                    ? receipt.Sender.ToAddress()
                    : RecoverTxSender(transaction, useSignatureChainId ??= UsesSignatureChainId(block.Header));
            }

            if (i < transactions.Length) RecoverEachTxSender(block);
        }

        private static bool HaveSenders(Transaction[] transactions)
        {
            for (int i = 0; i < transactions.Length; i++)
            {
                if (transactions[i].SenderAddress is null) return false;
            }

            return true;
        }

        private void RecoverTxSendersFromReceipts(Block block)
        {
            TxReceipt[] receipts = receiptStorage.Get(block);
            if (block.Transactions.Length != receipts.Length)
            {
                RecoverEachTxSender(block);
                return;
            }

            bool? useSignatureChainId = null;
            for (int i = 0; i < block.Transactions.Length; i++)
            {
                Transaction transaction = block.Transactions[i];
                transaction.SenderAddress ??= receipts[i].Sender
                    ?? RecoverTxSender(transaction, useSignatureChainId ??= UsesSignatureChainId(block.Header));
            }
        }

        private void RecoverEachTxSender(Block block)
        {
            Transaction[] transactions = block.Transactions;
            bool? useSignatureChainId = null;
            for (int i = 0; i < transactions.Length; i++)
            {
                Transaction transaction = transactions[i];
                transaction.SenderAddress ??= RecoverTxSender(transaction, useSignatureChainId ??= UsesSignatureChainId(block.Header));
            }
        }

        /// <summary>Whether a legacy signature's own chain id recovers the sender, as the receipts recovery does.</summary>
        private bool UsesSignatureChainId(BlockHeader header) => !specProvider.GetSpec(header).ValidateChainId;

        public Address? RecoverTxSender(Transaction tx, bool useSignatureChainId) =>
            ecdsa.TryRecoverAddress(tx, out Address? senderAddress, useSignatureChainId) ? senderAddress : null;

        public Address? RecoverTxSender(Transaction tx) =>
            ecdsa.TryRecoverAddress(tx, out Address? senderAddress) ? senderAddress : null;

        public void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingStats? diagnostics = null) where TCtx : struct, INodeContext<TCtx>
            => stateReader.RunTreeVisitor(treeVisitor, baseBlock, diagnostics: diagnostics);

        public bool HasStateForBlock(BlockHeader? baseBlock) => stateReader.HasStateForBlock(baseBlock);

        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default) => logFinder.FindLogs(filter, fromBlock, toBlock, cancellationToken);

        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) => logFinder.FindLogs(filter, cancellationToken);

        public ReadOnlyBlockAccessList? GetBlockAccessList(ulong blockNumber, Hash256 blockHash)
            => balStore.Get(blockNumber, blockHash);

        public MemoryManager<byte>? GetBlockAccessListRlp(ulong blockNumber, Hash256 blockHash)
            => balStore.GetRlp(blockNumber, blockHash);

        public Witness GenerateExecutionWitness(BlockHeader parent, Block block) =>
            GenerateExecutionWitness(parent, block, NullBlockTracer.Instance);

        public Witness GenerateExecutionWitness(BlockHeader parent, Block block, IBlockTracer tracer)
        {
            RecoverTxSenders(block);
            using IWitnessGeneratingBlockProcessingEnvScope scope = witnessGeneratingBlockProcessingEnvFactory.Value.CreateScope();
            IExistingBlockWitnessCollector witnessCollector = scope.Env.CreateExistingBlockWitnessCollector();
            return witnessCollector.GetWitnessForExistingBlock(parent, block, tracer);
        }

        public SingleCallWitnessResult GenerateExecutionWitness(BlockHeader header, Func<IAccountStateProvider, Transaction> prepareCall, CancellationToken cancellationToken = default)
        {
            using IWitnessGeneratingBlockProcessingEnvScope scope = witnessGeneratingBlockProcessingEnvFactory.Value.CreateScope();
            ISingleCallWitnessCollector collector = scope.Env.CreateSingleCallWitnessCollector();
            return collector.ExecuteCallAndCollectWitness(header, prepareCall, cancellationToken);
        }

        public record BlockProcessingComponents(
            ITransactionProcessor TransactionProcessor,
            IWorldState WorldState,
            IBlockhashStore BlockhashStore,
            SingleCallRequestState RequestState
        );
    }

    public interface IBlockchainBridgeFactory
    {
        IBlockchainBridge CreateBlockchainBridge();
    }

    public class BlockchainBridgeFactory(
        ISimulateReadOnlyBlocksProcessingEnvFactory simulateEnvFactory,
        IOverridableEnvFactory envFactory,
        ILifetimeScope rootLifetimeScope,
        int overridableEnvPoolSize
    ) : IBlockchainBridgeFactory
    {
        // Read once: the root scope's registrations do not change after it is built.
        private IReadOnlyQueryModule[]? _readOnlyQueryModules;

        public IBlockchainBridge CreateBlockchainBridge()
        {
            ShareableOverridableEnvSource<BlockchainBridge.BlockProcessingComponents> blockProcessingEnv = new(
                BuildSingleEnv, overridableEnvPoolSize);

            SimulateReadOnlyBlocksProcessingEnvPool simulateEnvPool = new(simulateEnvFactory.Create, overridableEnvPoolSize);

            ILifetimeScope blockchainBridgeLifetime = rootLifetimeScope.BeginLifetimeScope((builder) => builder
                .AddScoped<BlockchainBridge>()
                .AddScoped<SimulateReadOnlyBlocksProcessingEnvPool>(simulateEnvPool)
                .AddScoped<IShareableOverridableEnvSource<BlockchainBridge.BlockProcessingComponents>>(blockProcessingEnv));

            blockchainBridgeLifetime.Disposer.AddInstanceForDisposal(blockProcessingEnv);
            blockchainBridgeLifetime.Disposer.AddInstanceForDisposal(simulateEnvPool);
            rootLifetimeScope.Disposer.AddInstanceForDisposal(blockchainBridgeLifetime);

            return blockchainBridgeLifetime.Resolve<BlockchainBridge>();
        }

        // One env per invocation — independent _worldScopeCloser and decorator chain so concurrent renters share no mutable state.
        internal IOverridableEnv<BlockchainBridge.BlockProcessingComponents> BuildSingleEnv()
        {
            IOverridableEnv env = envFactory.Create();
            IReadOnlyQueryModule[] readOnlyQueryModules = _readOnlyQueryModules ??= rootLifetimeScope.Resolve<IReadOnlyQueryModule[]>();
            // Only SETCODEFROM writes code past the code repository, so the extra world-state layer is skipped otherwise.
            bool adoptsCode = rootLifetimeScope.Resolve<ISpecProvider>().GetFinalSpec().IsEip8298Enabled;
            ILifetimeScope overridableScopeLifetime = rootLifetimeScope.BeginLifetimeScope((builder) =>
            {
                builder
                    .AddModule(env)
                    .AddScoped<SingleCallRequestState>()
                    .BindScoped<IBlobBaseFeeOverrideProvider, SingleCallRequestState>()
                    .AddDecorator<ITransactionProcessor.IBlobBaseFeeCalculator, BlobBaseFeeOverrideCalculatorDecorator>()
                    // Geth's eth_call, unlike its debug_traceCall, does not serve the base block's hash to its successor.
                    .AddDecorator<IBlockhashProvider>((ctx, inner) => new BlockNumberOverrideBlockhashProvider(inner, ctx.Resolve<IBlockFinder>(), servesBaseToSuccessor: false))
                    // Resolved code is remembered across the restored re-runs of estimateGas and createAccessList; the
                    // processor decorator drops it after any transaction that keeps its changes.
                    .AddScoped<ResolvedCodeMemo>()
                    .AddDecorator<ICodeInfoRepository, MemoizingCodeInfoRepository>()
                    .AddDecorator<ITransactionProcessor, ResolvedCodeClearingTransactionProcessor>()
                    .Add<BlockchainBridge.BlockProcessingComponents>()
                    // Calls with state, block or blob overrides run here rather than in the shared read-only envs.
                    .AddReadOnlyQueryModules(readOnlyQueryModules, ReadOnlyQueryKind.Call);
                if (adoptsCode)
                {
                    builder.AddDecorator<IWorldState, ResolvedCodeForgettingWorldState>();
                }
            });

            // Pool owns the scope. Registering with rootLifetimeScope.Disposer would retain every created env until shutdown
            // and turn burst override traffic into long-lived memory.
            IOverridableEnv<BlockchainBridge.BlockProcessingComponents> inner =
                overridableScopeLifetime.Resolve<IOverridableEnv<BlockchainBridge.BlockProcessingComponents>>();
            return new DisposableOverridableEnv(
                inner,
                overridableScopeLifetime,
                overridableScopeLifetime.Resolve<IOverridableCodeInfoRepository>(),
                overridableScopeLifetime.Resolve<ResolvedCodeMemo>(),
                overridableScopeLifetime.Resolve<ISpecProvider>());
        }

        private sealed class DisposableOverridableEnv(
            IOverridableEnv<BlockchainBridge.BlockProcessingComponents> inner,
            IDisposable scope,
            IOverridableCodeInfoRepository codeInfoRepository,
            ResolvedCodeMemo resolvedCode,
            ISpecProvider specProvider) : IOverridableEnv<BlockchainBridge.BlockProcessingComponents>, IDisposable
        {
            /// <inheritdoc/>
            /// <remarks>
            /// Deviates from <see cref="IOverridableEnv.BuildAndOverride"/>: the state override is applied to
            /// the scope's world state but left unmerkleized, because everything the bridge runs in this scope
            /// executes against that world state and never resolves state through a root, so the trie path load
            /// and rehash per overridden account is pure cost. The header therefore does not receive a
            /// post-state-override root (a <paramref name="blockOverride"/> is still applied and committed by the
            /// inner env), and nonces on these paths must be read from the world state rather than through an
            /// <see cref="IStateReader"/>.
            /// </remarks>
            public bool TryBuildAndOverride(
                BlockHeader? header,
                Dictionary<Address, AccountOverride>? stateOverride,
                IReleaseSpec? specOverride,
                BlockOverride? blockOverride,
                [NotNullWhen(true)] out Scope<BlockchainBridge.BlockProcessingComponents>? scope)
            {
                // A block override still goes through the env so it keeps committing the unchanged state at
                // the overridden block number, which the overridden header relies on to resolve.
                if (!inner.TryBuildAndOverride(header, stateOverride: null, specOverride, blockOverride, out scope)) return false;

                scope = ClearResolvedCodeOnDispose(scope);
                if (stateOverride is null || header is null) return true;
                ApplyUnmerkleizedStateOverride(scope, stateOverride, header);
                return true;
            }

            /// <inheritdoc/>
            /// <remarks>Same unmerkleized state override as <see cref="TryBuildAndOverride"/>.</remarks>
            public bool TryBuildAndOverrideAtTarget(BlockHeader targetBlock, Dictionary<Address, AccountOverride>? stateOverride, IReleaseSpec? specOverride, [NotNullWhen(true)] out Scope<BlockchainBridge.BlockProcessingComponents>? scope)
            {
                if (!inner.TryBuildAndOverrideAtTarget(targetBlock, stateOverride: null, specOverride, out scope)) return false;

                scope = ClearResolvedCodeOnDispose(scope);
                if (stateOverride is null) return true;
                ApplyUnmerkleizedStateOverride(scope, stateOverride, targetBlock);
                return true;
            }

            private void ApplyUnmerkleizedStateOverride(Scope<BlockchainBridge.BlockProcessingComponents> scope, Dictionary<Address, AccountOverride> stateOverride, BlockHeader header)
            {
                try
                {
                    scope.Component.WorldState.ApplyStateOverrides(codeInfoRepository, stateOverride, specProvider.GetSpec(header), header.Number, merkleize: false);
                }
                catch
                {
                    scope.Dispose();
                    throw;
                }
            }

            // The next renter of this pooled env must not be answered with code this scope resolved.
            private Scope<BlockchainBridge.BlockProcessingComponents> ClearResolvedCodeOnDispose(Scope<BlockchainBridge.BlockProcessingComponents> scope) =>
                new(scope.Component, new ResolvedCodeClearingCloser(scope, resolvedCode));

            public void Dispose() => scope.Dispose();

            private sealed class ResolvedCodeClearingCloser(IDisposable scope, ResolvedCodeMemo resolvedCode) : IDisposable
            {
                public void Dispose()
                {
                    resolvedCode.Clear();
                    scope.Dispose();
                }
            }
        }
    }
}
