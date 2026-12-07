// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Validation;
using Nethermind.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;

namespace Nethermind.Evm.TransactionProcessing
{
    public sealed class TransactionProcessor<TGasPolicy>(
        ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
        ISpecProvider? specProvider,
        IWorldState? worldState,
        IVirtualMachine<TGasPolicy>? virtualMachine,
        ICodeInfoRepository? codeInfoRepository,
        ILogManager? logManager,
        bool parallel = false)
        : TransactionProcessorBase<TGasPolicy>(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager, parallel)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
    }

    /// <summary>
    /// Non-generic TransactionProcessor for backward compatibility with EthereumGasPolicy.
    /// </summary>
    public sealed class EthereumTransactionProcessor(
        ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
        ISpecProvider? specProvider,
        IWorldState? worldState,
        IVirtualMachine? virtualMachine,
        ICodeInfoRepository? codeInfoRepository,
        ILogManager? logManager,
        bool parallel = false)
        : EthereumTransactionProcessorBase(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager, parallel);

    public class BlobBaseFeeCalculator : ITransactionProcessor.IBlobBaseFeeCalculator
    {
        public static BlobBaseFeeCalculator Instance { get; } = new BlobBaseFeeCalculator();

        public bool TryCalculateBlobFees(BlockHeader header, Transaction transaction,
            ulong blobGasPriceUpdateFraction, out UInt256 feePerBlobGas, out UInt256 totalBlobBaseFee)
        {
            if (!BlobGasCalculator.TryCalculateFeePerBlobGas(header, blobGasPriceUpdateFraction, out feePerBlobGas))
            {
                totalBlobBaseFee = UInt256.Zero;
                return false;
            }
            return !UInt256.MultiplyOverflow(BlobGasCalculator.CalculateBlobGas(transaction), feePerBlobGas, out totalBlobBaseFee);
        }
    }

    public abstract class TransactionProcessorBase
    {
        internal static bool ForceSimpleTransferDisabled;

        /// <summary>
        /// When set, skips the sender checks eth_simulateV1 exempts: the EIP-3607 sender-has-code check, letting a
        /// state-overridden contract be the <c>from</c>, and EIP-8141 frame signature verification, keeping only
        /// the structural signature checks. Must be set before execution: parallel EIP-7928 workers read it
        /// without synchronisation, relying on the processor being fully configured before it is published.
        /// </summary>
        /// <remarks>
        /// execution-apis#907: simulation exempts contract sender and signature checks even with <c>validation: true</c>.
        /// It also exempts the EIP-8037 TX_MAX_TOTAL_GAS_LIMIT cap on the gas limit. With validation skipped, the processor
        /// also lifts the EIP-8037 execution-gas cap, as eth_simulateV1 and geth's eth_call require.
        /// </remarks>
        public bool SkipSenderChecks { get; set; }

        /// <summary>Whether LOG may skip materialising its entry: a prewarming run nobody observes.</summary>
        /// <remarks>Deliberately narrower than the tracer-requirement test the non-frame path uses: a frame
        /// transaction reads its own logs from an ASSERT frame (EIP-7906), which no tracer flag describes.
        /// The run is unobserved when the tracer traces nothing, whatever wraps it.</remarks>
        private protected static bool ShouldSuppressLogs(ExecutionOptions opts, ITxTracer tracer) =>
            opts.HasFlag(ExecutionOptions.Warmup)
            && !tracer.IsTracing && !tracer.IsTracingState && !tracer.IsTracingStorage && !tracer.IsCollectingLogs;

        private protected static RefundResult InvalidStateGas(ILogger logger, string message)
        {
            if (logger.IsError) logger.Error(message);
            return RefundResult.Invalid(TransactionResult.ErrorType.StateGasInvariantViolated.WithDetail(message));
        }

        /// <summary>Without validation (simulations, replays), a transaction that already carries a sender runs as that sender.</summary>
        private protected static bool KeepsSender(Transaction tx, ExecutionOptions opts) =>
            tx.SenderAddress is not null && opts.HasFlag(ExecutionOptions.SkipValidation);

        private protected static void DestroyAccount(IWorldState worldState, Address toBeDestroyed, in UInt256 balance, bool commit, bool removeSelfdestructBurn)
        {
            // Build-up rounds (!commit) span the whole block: later txs may redeploy this address,
            // so the order-preserving journaled clear is required; the O(1) mark needs a commit after.
            // Restore runs also pass !commit, since the restore must be able to undo the destroy.
            if (commit) worldState.MarkStorageDestroyed(toBeDestroyed);
            else worldState.ClearStorage(toBeDestroyed);
            worldState.DeleteAccount(toBeDestroyed);

            // EIP-8246: preserve any remaining balance as a fresh nonce-0, code-less account;
            // an empty account stays deleted via EIP-161.
            if (removeSelfdestructBurn && !balance.IsZero)
            {
                worldState.CreateAccount(toBeDestroyed, balance);
            }
        }

        /// <summary>
        /// Applies the EIP-8360 end-of-transaction finalization to every live <c>TCREATE</c> account.
        /// </summary>
        /// <remarks>
        /// Code, nonce and storage are dropped and the balance is kept as a fresh nonce-0, code-less account; an
        /// empty one stays deleted per EIP-161. Accounts on the destroy list are left to self-destruct finalization.
        /// </remarks>
        private protected static void FinalizeTransientCreates(IWorldState worldState, in StackAccessTracker accessTracker, bool commit)
        {
            foreach (AddressAsKey transientCreate in accessTracker.TransientCreates!.Keys)
            {
                if (!accessTracker.IsTransientCreate(worldState, transientCreate, out _) || accessTracker.DestroyList.Contains(transientCreate)) continue;

                UInt256 balance = worldState.GetBalance(transientCreate);
                DestroyAccount(worldState, transientCreate, in balance, commit, removeSelfdestructBurn: true);
            }
        }

        /// <summary>Bounds a prefix frame's execution gas by what is left of <c>MAX_VERIFY_GAS</c>.</summary>
        /// <remarks>An opaque prefix's declared gas_limits are not structurally bounded, so this cap is what
        /// keeps cumulative validation work under the budget.</remarks>
        /// <param name="frame">The validation-prefix frame about to run.</param>
        /// <param name="remainingVerifyGas">What is left of <c>MAX_VERIFY_GAS</c>, in gas.</param>
        /// <param name="capped">Whether the frame's declared execution gas exceeded that remainder.</param>
        /// <returns><paramref name="frame"/> itself when it fits, otherwise a copy bounded to the remainder.</returns>
        private protected static TxFrame CapFrameGas(TxFrame frame, ulong remainingVerifyGas, out bool capped)
        {
            capped = frame.ExecutionGasLimit > remainingVerifyGas;
            return capped
                ? new TxFrame(frame.Mode, frame.Flags, frame.Target, remainingVerifyGas, frame.StateGasLimit, frame.Value, frame.Data)
                : frame;
        }
    }

    /// <remarks>Locals are not zero-initialized anywhere in this type: both partials, nested types, lambdas, local
    /// functions and iterators. A <c>stackalloc</c> buffer, a local after <c>Unsafe.SkipInit</c>, or an <c>out</c> local
    /// a callee may leave unwritten must be fully written before it is read.</remarks>
    [SkipLocalsInit]
    public abstract partial class TransactionProcessorBase<TGasPolicy> : TransactionProcessorBase, ITransactionProcessor
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        protected EthereumEcdsa Ecdsa { get; }
        protected ILogger Logger { get; }
        protected ISpecProvider SpecProvider { get; }
        protected IWorldState WorldState { get; private set; }
        protected IVirtualMachine<TGasPolicy> VirtualMachine { get; }
        // The machine's frame and environment caches, whose slot 0 holds the top-level frame; null for other machines.
        private readonly Nethermind.Evm.VirtualMachine<TGasPolicy>? _frameCacheOwner;
        protected readonly ICodeInfoRepository _codeInfoRepository;
        private readonly bool _isCodeOverridable;
        private SystemTransactionProcessor<TGasPolicy>? _systemTransactionProcessor;
        protected readonly ITransactionProcessor.IBlobBaseFeeCalculator _blobBaseFeeCalculator;
        protected readonly ILogManager _logManager;
        private readonly bool _parallel;
        private BalDataMeter? _balDataMeter;
        // The access tracker state of the transaction being executed, kept across transactions instead of pooled.
        private readonly StackAccessTracker.StateKeeper _accessStateKeeper = new();
        private ulong _blockCumulativeExecutionGas;
        private ulong _blockCumulativeStateGas;
        private TracerFlags _tracerFlags;
        private bool _deferSenderDebit;
        private UInt256 _deferredSenderDebit;

        protected TransactionProcessorBase(
            ITransactionProcessor.IBlobBaseFeeCalculator? blobBaseFeeCalculator,
            ISpecProvider? specProvider,
            IWorldState? worldState,
            IVirtualMachine<TGasPolicy>? virtualMachine,
            ICodeInfoRepository? codeInfoRepository,
            ILogManager? logManager,
            bool parallel = false)
        {
            ArgumentNullException.ThrowIfNull(logManager);
            ArgumentNullException.ThrowIfNull(specProvider);
            ArgumentNullException.ThrowIfNull(worldState);
            ArgumentNullException.ThrowIfNull(virtualMachine);
            ArgumentNullException.ThrowIfNull(codeInfoRepository);
            ArgumentNullException.ThrowIfNull(blobBaseFeeCalculator);

            Logger = logManager.GetClassLogger(typeof(TransactionProcessorBase<>));
            SpecProvider = specProvider;
            WorldState = worldState;
            VirtualMachine = virtualMachine;
            _frameCacheOwner = virtualMachine as Nethermind.Evm.VirtualMachine<TGasPolicy>;
            _codeInfoRepository = codeInfoRepository;
            _isCodeOverridable = codeInfoRepository.IsCodeOverridable;
            _blobBaseFeeCalculator = blobBaseFeeCalculator;

            Ecdsa = new EthereumEcdsa(specProvider.ChainId);
            _logManager = logManager;
            _parallel = parallel;
        }

        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
        {
            _blockCumulativeExecutionGas = 0;
            _blockCumulativeStateGas = 0;
            VirtualMachine.SetBlockExecutionContext(in blockExecutionContext);
        }

        public void SetBlockExecutionContext(BlockHeader header)
        {
            IReleaseSpec spec = SpecProvider.GetSpec(header);
            BlockExecutionContext blockExecutionContext = new(header, spec);
            SetBlockExecutionContext(in blockExecutionContext);
        }

        public TransactionResult Process(
            Transaction transaction,
            ITxTracer txTracer,
            ExecutionOptions options)
        {
            if (options == ExecutionOptions.BuildUp)
            {
                // No per-tx commit in block production; snapshot the tx start so a state-gas invariant violation can be
                // rolled back without a Reset dropping the rest of the block.
                Snapshot buildUpSnapshot = WorldState.TakeSnapshot(true);
                TransactionResult result = ExecuteCore(transaction, txTracer, options);
                if (result.Error == TransactionResult.ErrorType.StateGasInvariantViolated)
                    WorldState.Restore(buildUpSnapshot);
                return result;
            }

            return ExecuteCore(transaction, txTracer, options);
        }
        private SystemTransactionProcessor<TGasPolicy> GetOrCreateSystemTransactionProcessor()
        {
            if (_systemTransactionProcessor is null)
            {
                Interlocked.CompareExchange(ref _systemTransactionProcessor, CreateSystemTransactionProcessor(), null);
            }
            return _systemTransactionProcessor;
        }

        /// <summary>
        /// Builds the per-instance system-transaction processor. Override to substitute an
        /// engine-specific variant (e.g. AuRa returns <c>AuRaSystemTransactionProcessor</c>).
        /// </summary>
        protected virtual SystemTransactionProcessor<TGasPolicy> CreateSystemTransactionProcessor() =>
            new(_blobBaseFeeCalculator, SpecProvider, WorldState, VirtualMachine, _codeInfoRepository, _logManager);

        protected virtual bool UsesSystemTransactionProcessor(Transaction tx) => tx.IsSystem();

        private TransactionResult ExecuteCore(Transaction tx, ITxTracer tracer, ExecutionOptions opts)
        {
            if (Logger.IsTrace) TraceExecuting(tx);
            // Warmup keeps real fee/nonce semantics, so it must not route to the system processor.
            TransactionResult result = UsesSystemTransactionProcessor(tx) || opts == ExecutionOptions.SkipValidation
                ? GetOrCreateSystemTransactionProcessor().Execute(tx, tracer, opts)
                : Execute(tx, tracer, opts);

            // EIP-8360: every end path drops the transaction's TCREATE code, a failed or rejected transaction's
            // included, since block production commits only once per block.
            if (VirtualMachine.BlockExecutionContext.Spec.IsEip8360Enabled) WorldState.DiscardTransientCode();

            if (Logger.IsTrace) TraceExecuted(tx, result);
            return result;
        }

        // Failure and trace formatting lives in non-inlined helpers: an interpolated string handler or a
        // ref-holding result temporary inlined into a hot method grows its frame, which the prologue must zero
        // on every transaction.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceExecuting(Transaction tx) => Logger.Trace($"Executing tx {tx.Hash}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void TraceExecuted(Transaction tx, TransactionResult result) => Logger.Trace($"Tx {tx.Hash} was executed, {result}");

        protected virtual TransactionResult Execute(Transaction tx, ITxTracer tracer, ExecutionOptions opts)
        {
            _tracerFlags = new(tracer);
            BlockHeader header = VirtualMachine.BlockExecutionContext.Header;
            IReleaseSpec spec = GetSpec(header);
            if (tx.Type == TxType.FrameTx)
            {
                IWorldState worldState = WorldState;
                IBlockAccessListSource? diffRecorder = BeginAssertFrameDiffRecording(tx, opts, spec);
                try
                {
                    return tracer.IsTracing
                        ? ExecuteFrameTx<OnFlag>(tx, tracer, opts, header, spec)
                        : ExecuteFrameTx<OffFlag>(tx, tracer, opts, header, spec);
                }
                finally
                {
                    diffRecorder?.SetGeneratingBlockAccessList(null);
                    WorldState = worldState;
                    // The VM holds its last TxExecutionContext, and RPC processors are pooled, so the
                    // view's diff and log payload would stay rooted while the processor sits idle.
                    if (VirtualMachine.TxExecutionContext.FrameTxContext is { } frameContext)
                    {
                        frameContext.AssertFrameDiffView = null;
                    }
                }
            }
            RecoverSenderBeforeIntrinsicGas(tx, spec, opts);
            IntrinsicGas<TGasPolicy> intrinsicGas = CalculateIntrinsicGas(tx, spec, header.GasLimit);
            return Execute(tx, tracer, opts, header, spec, in intrinsicGas);
        }

        // A sender still missing here is one the background recovery has not reached yet (blocks are
        // processed while it runs); EIP-2780 self-transfer pricing additionally needs the actual signer,
        // so both resolve before intrinsic gas. A run without validation keeps a given sender.
        private void RecoverSenderBeforeIntrinsicGas(Transaction tx, IReleaseSpec spec, ExecutionOptions opts)
        {
            if (tx.Signature is null) return;

            if (tx.SenderAddress is null
                || (spec.IsEip2780Enabled && tx.IsMessageCall && !WorldState.AccountExists(tx.SenderAddress) && !KeepsSender(tx, opts)))
            {
                tx.SenderAddress = Ecdsa.RecoverAddress(tx, !spec.ValidateChainId);
            }
        }

        private TransactionResult Execute(Transaction tx, ITxTracer tracer, ExecutionOptions opts, BlockHeader header, IReleaseSpec spec, in IntrinsicGas<TGasPolicy> intrinsicGas)
        {
            // restore is CallAndRestore - previous call, we will restore state after the execution
            bool restore = opts.HasFlag(ExecutionOptions.Restore);
            // commit - is for standard execute, we will commit the state after execution
            // !commit - is for build up during block production, we won't commit state after each transaction to support rollbacks
            // we commit only after all block is constructed
            bool commit = opts.HasFlag(ExecutionOptions.Commit) || (!opts.HasFlag(ExecutionOptions.SkipValidation) && !spec.IsEip658Enabled);

            TransactionResult result;
            if (!(result = ValidateStatic(tx, header, spec, opts, in intrinsicGas))) return result;

            UInt256 effectiveGasPrice = CalculateEffectiveGasPrice(tx, spec.IsEip1559Enabled, header.BaseFeePerGas, out UInt256 opcodeGasPrice);

            bool deleteCallerAccount = RecoverSenderIfNeeded(tx, spec, opts, effectiveGasPrice);

            _deferSenderDebit = true;
            _deferredSenderDebit = default;
            if (!(result = ValidateSender(tx, header, spec, tracer, opts)) ||
                !(result = BuyGas(tx, spec, tracer, opts, effectiveGasPrice, out UInt256 premiumPerGas, out UInt256 senderReservedGasPayment, out UInt256 blobBaseFee)) ||
                !(result = IncrementNonce(tx, header, spec, tracer, opts)))
            {
                ApplyDeferredSenderDebit(tx, spec);
                if (restore)
                {
                    WorldState.Reset(resetBlockChanges: false);
                }
                return result;
            }

            ApplyDeferredSenderDebit(tx, spec);

            Address? simpleTransferRecipient = PrepareSimpleTransferFastPath(tx, spec, out CodeInfo? preloadedCodeInfo, out Address? preloadedDelegationAddress);

            // The gas purchase and nonce sit below the execution snapshot, so a failed execution keeps them without a commit.
            bool commitBeforeExecution = commit && (restore || _tracerFlags.IsTracingState);
            if (commitBeforeExecution) WorldState.Commit(spec, _tracerFlags.IsTracingState ? tracer : NullTxTracer.Instance, commitRoots: false);

            // The callees compute the available gas first thing, so the 48-byte policy is never copied
            // across the call.
            if (simpleTransferRecipient is not null)
            {
                return ExecuteSimpleTransfer(tx, header, spec, tracer, opts, restore, commit, deleteCallerAccount, simpleTransferRecipient, in intrinsicGas, in opcodeGasPrice, in premiumPerGas, in senderReservedGasPayment, in blobBaseFee);
            }

            return ExecuteEvmTransaction(tx, header, spec, tracer, opts, restore, commit, deleteCallerAccount, in intrinsicGas, in opcodeGasPrice, in premiumPerGas, in senderReservedGasPayment, in blobBaseFee, preloadedCodeInfo, preloadedDelegationAddress);
        }

        /// <summary>
        /// Determines whether a transaction may use the empty-account simple-transfer optimization.
        /// </summary>
        /// <returns><c>true</c> when the optimization may be considered.</returns>
        /// <remarks>
        /// Specialized transaction processors can disable the optimization when their execution rules
        /// require the full virtual-machine frame lifecycle.
        /// </remarks>
        protected virtual bool IsSimpleTransferFastPathCandidate(Transaction tx) =>
            !ForceSimpleTransferDisabled && !_isCodeOverridable && tx.AuthorizationList is null;

        /// <summary>
        /// Resolves the code used to initialize a top-level transaction frame.
        /// </summary>
        /// <param name="codeInfoRepository">The repository associated with the transaction environment.</param>
        /// <param name="codeSource">The transaction recipient.</param>
        /// <param name="followDelegation">Whether the effective delegated code should be loaded.</param>
        /// <param name="spec">The active release specification.</param>
        /// <param name="delegationAddress">The delegation target encoded by the source account, if any.</param>
        /// <returns>The code information used to create the top-level execution environment.</returns>
        /// <remarks>
        /// This hook resolves code for both the simple-transfer preload and the regular top-level frame
        /// path. Under EIP-8037, it resolves the delegation designator only; the delegated target is loaded
        /// after its delayed access charge. Frame transactions likewise resolve their delegated target directly.
        /// </remarks>
        protected virtual CodeInfo ResolveTopLevelCodeInfo(
            ICodeInfoRepository codeInfoRepository,
            Address codeSource,
            bool followDelegation,
            IReleaseSpec spec,
            out Address? delegationAddress) =>
            codeInfoRepository.GetCachedCodeInfo(codeSource, followDelegation, spec, out delegationAddress);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasNoExecutableCode(CodeInfo codeInfo, Address? delegationAddress)
            => delegationAddress is null && codeInfo.IsEmpty;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private Address? PrepareSimpleTransferFastPath(
            Transaction tx,
            IReleaseSpec spec,
            out CodeInfo? preloadedCodeInfo,
            out Address? preloadedDelegationAddress)
        {
            preloadedCodeInfo = null;
            preloadedDelegationAddress = null;
            Address? recipient = tx.To;
            if (recipient is null || !IsSimpleTransferFastPathCandidate(tx)) return null;

            preloadedCodeInfo = ResolveTopLevelCodeInfo(_codeInfoRepository, recipient, followDelegation: !spec.IsEip8037Enabled, spec, out preloadedDelegationAddress);
            return HasNoExecutableCode(preloadedCodeInfo, preloadedDelegationAddress) ? recipient : null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult ExecuteEvmTransaction(
            Transaction tx,
            BlockHeader header,
            IReleaseSpec spec,
            ITxTracer tracer,
            ExecutionOptions opts,
            bool restore,
            bool commit,
            bool deleteCallerAccount,
            in IntrinsicGas<TGasPolicy> intrinsicGas,
            in UInt256 opcodeGasPrice,
            in UInt256 premiumPerGas,
            in UInt256 senderReservedGasPayment,
            in UInt256 blobBaseFee,
            CodeInfo? preloadedCodeInfo,
            Address? preloadedDelegationAddress)
        {
            TransactionResult result;
            if (!(result = CalculateAvailableGas(tx, spec, opts, in intrinsicGas, out TGasPolicy gasAvailable))) return result;

            bool eip8037 = spec.IsEip8037Enabled;
            VirtualMachine.SetTxExecutionContext(new(tx.SenderAddress!, _codeInfoRepository, tx.BlobVersionedHashes, in opcodeGasPrice)
            {
                SuppressLogs = !_tracerFlags.IsCollectingLogs && !_tracerFlags.IsTracingLogs,
                MaterializeLogMemory = _tracerFlags.IsTracingInstructions || _tracerFlags.IsTracingMemory,
                // EIP-8279: system calls have no floor to settle against, so they are not metered.
                BalDataMeter = SpecFlags.Eip8279(spec) && !tx.IsSystem()
                    ? (_balDataMeter ??= new()).Reset(TGasPolicy.GetRemainingGas(intrinsicGas.FloorGas), tx.GasLimit)
                    : null,
            });
            // Top-level CREATE tx; the opcode-level CREATE/CREATE2 path bumps this counter from EvmInstructions.Create.
            if (tx.IsContractCreation) Metrics.IncrementCreates();
            // substate.Logs contains a reference to accessTracker.Logs so we can't Dispose until end of the method
            using StackAccessTracker accessTracker = new(_tracerFlags.IsTracingAccess, _accessStateKeeper);
            long delegationRefunds = 0;
            TGasPolicy executionIntrinsicGasStandard = intrinsicGas.Standard;
            TGasPolicy prePreparationGas = gasAvailable;
            // The flag defers the halt to ExecuteEvmCall after the entire preparation phase is rolled back.
            bool topFrameOutOfGas = false;
            Snapshot preExecutionSnapshot = Snapshot.Empty;
            bool hasPreExecutionSnapshot = false;

            if (spec.IsEip7702Enabled && tx.HasAuthorizationList)
            {
                if (eip8037)
                {
                    preExecutionSnapshot = WorldState.TakeSnapshot();
                    hasPreExecutionSnapshot = true;
                }

                if (!ProcessDelegations(tx, spec, accessTracker, ref gasAvailable, ref executionIntrinsicGasStandard, out delegationRefunds))
                {
                    if (eip8037)
                    {
                        topFrameOutOfGas = true;
                    }
                    else
                    {
                        return TransactionResult.GasLimitBelowIntrinsicGas;
                    }
                }
            }

            bool loadRecipient = !topFrameOutOfGas;
            if (!(result = BuildExecutionEnvironment(tx, spec, _codeInfoRepository, accessTracker, preloadedCodeInfo, preloadedDelegationAddress, loadRecipient, ref gasAvailable, ref topFrameOutOfGas, out ExecutionEnvironment e))) return result;
            using ExecutionEnvironment env = e;

            // EIP-7702/EIP-8037: capture after durable authorizations but before reversible top-level state charges.
            long postIntrinsicStateReservoir = TGasPolicy.GetStateReservoir(in gasAvailable);

            // A new (dead) recipient — including an empty precompile — pays NEW_ACCOUNT state gas.
            if (!topFrameOutOfGas && eip8037 && !tx.IsContractCreation && !tx.ValueRef.IsZero
                && tx.To is not null && tx.SenderAddress != tx.To
                && WorldState.IsDeadAccount(tx.To))
            {
                topFrameOutOfGas = !TGasPolicy.TryConsumeStateGas(ref gasAvailable, TGasPolicy.GetNewAccountStateCost());
            }

            if (topFrameOutOfGas && eip8037)
            {
                if (hasPreExecutionSnapshot)
                {
                    WorldState.Restore(preExecutionSnapshot);
                }

                gasAvailable = prePreparationGas;
                executionIntrinsicGasStandard = intrinsicGas.Standard;
                postIntrinsicStateReservoir = TGasPolicy.GetStateReservoir(in gasAvailable);
            }

            if (delegationRefunds > 0 && _tracerFlags.IsTracingRefunds)
            {
                // EIP-7702 credits the global refund counter before EVM execution.
                ulong executionRefund = TGasPolicy.GetCodeInsertExecutionRefund((ulong)delegationRefunds, spec);
                if (executionRefund != 0)
                    tracer.ReportRefund((long)executionRefund);
            }

            // ExecuteEvmCall takes the floor as a gas amount, not a second policy struct: the call copies
            // its arguments on every transaction, and the floor's other fields are never read.
            ulong floorGas = TGasPolicy.GetRemainingGas(intrinsicGas.FloorGas);

            int statusCode = !DispatchFlags.Tracing(_tracerFlags.IsTracingInstructions) ?
                ExecuteEvmCall<OffFlag>(tx, header, spec, tracer, opts, delegationRefunds, executionIntrinsicGasStandard, floorGas, postIntrinsicStateReservoir, accessTracker, gasAvailable, env, topFrameOutOfGas, out TransactionSubstate substate, out RefundResult refundResult) :
                ExecuteEvmCall<OnFlag>(tx, header, spec, tracer, opts, delegationRefunds, executionIntrinsicGasStandard, floorGas, postIntrinsicStateReservoir, accessTracker, gasAvailable, env, topFrameOutOfGas, out substate, out refundResult);

#if !ZK_EVM
            if (refundResult.Result)
                refundResult = AdjustSettledGas(tx, header, spec, opts, in opcodeGasPrice, refundResult.Gas);
#endif

            if (!refundResult.Result)
                return InvalidStateGasResult(tx, spec, restore, deleteCallerAccount, in senderReservedGasPayment, refundResult.Result);

            GasConsumed spentGas = refundResult.Gas;

            UpdateHeaderGasUsedAndPayFees(tx, header, spec, tracer, opts, in substate, in spentGas, premiumPerGas, in opcodeGasPrice, blobBaseFee, statusCode);

            // EIP-8037: process destroy list after PayFees so the burn, and the EIP-7708 burn log,
            // include the priority fee in the destroyed account's balance.
            if (eip8037 && statusCode == StatusCode.Success)
            {
                JournalSet<Address>? destroyList = substate.DestroyList;
                if (destroyList is not null)
                {
                    bool removeSelfdestructBurn = spec.IsEip8246Enabled;
                    bool logBurn = spec.IsEip7708Enabled && !removeSelfdestructBurn;
                    bool tracingRefunds = _tracerFlags.IsTracingRefunds;
                    bool tracingLogs = _tracerFlags.IsTracingLogs;
                    long destroyRefund = (long)spec.GasCosts.DestroyRefund;
                    foreach (Address toBeDestroyed in destroyList)
                    {
                        // A restore run must be able to undo the destroy, so it takes the journaled clear.
                        FinalizeDestroyedAccount(WorldState, in substate, toBeDestroyed, commit && !restore, removeSelfdestructBurn, logBurn, tracer, tracingLogs);
                        if (tracingRefunds) tracer.ReportRefund(destroyRefund);
                    }
                }

                static void FinalizeDestroyedAccount(IWorldState worldState, in TransactionSubstate substate, Address toBeDestroyed, bool commit, bool removeSelfdestructBurn, bool logBurn, ITxTracer tracer, bool tracingLogs)
                {
                    UInt256 balance = worldState.GetBalance(toBeDestroyed);
                    // Post-fee path: the burn covers the whole balance incl. priority fees, hence a
                    // Burn (not SelfDestruct) log; EIP-8246 removes the burn and its log entirely.
                    if (!balance.IsZero && logBurn)
                    {
                        LogEntry burnLog = TransferLog.CreateBurn(toBeDestroyed, balance);
                        substate.Logs!.Add(burnLog);
                        if (tracingLogs) tracer.ReportLog(burnLog);
                    }

                    DestroyAccount(worldState, toBeDestroyed, in balance, commit, removeSelfdestructBurn);
                }
            }

            return FinalizeTransaction(tx, spec, tracer, opts, restore, commit, deleteCallerAccount, in senderReservedGasPayment, env.ExecutingAccount, in substate, spentGas, statusCode);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult ExecuteSimpleTransfer(
            Transaction tx,
            BlockHeader header,
            IReleaseSpec spec,
            ITxTracer tracer,
            ExecutionOptions opts,
            bool restore,
            bool commit,
            bool deleteCallerAccount,
            Address recipient,
            in IntrinsicGas<TGasPolicy> intrinsicGas,
            in UInt256 opcodeGasPrice,
            in UInt256 premiumPerGas,
            in UInt256 senderReservedGasPayment,
            in UInt256 blobBaseFee)
        {
            TransactionResult result;
            if (!(result = CalculateAvailableGas(tx, spec, opts, in intrinsicGas, out TGasPolicy gasAvailable))) return result;

            Metrics.IncrementEmptyCalls();

            ref readonly UInt256 value = ref tx.ValueRef;
            bool hasValueTransfer = !value.IsZero;
            bool senderIsRecipient = tx.SenderAddress == recipient;
            bool isTracingActions = _tracerFlags.IsTracingActions;

            // EIP-8037: a value transfer materialising a new (dead) recipient — including an empty
            // precompile — pays NEW_ACCOUNT state gas; if uncovered, no value moves and all gas is forfeit.
            bool newAccountOutOfGas = false;
            if (spec.IsEip8037Enabled && hasValueTransfer && !senderIsRecipient
                && WorldState.IsDeadAccount(recipient))
            {
                newAccountOutOfGas = !TGasPolicy.TryConsumeStateGas(ref gasAvailable, TGasPolicy.GetNewAccountStateCost());
            }

            // Self-send: sender account is already touched/warmed by gas charging and any
            // +/- value balance ops would cancel to a net no-op, so skip both state writes.
            if (!senderIsRecipient && !newAccountOutOfGas)
            {
                if (hasValueTransfer) PayValue(tx, spec, opts);
                WorldState.AddToBalanceAndCreateIfNotEmpty(recipient, in value, spec);
            }

            if (isTracingActions)
            {
                TraceSimpleTransferActionStart(tx, recipient, tracer, in value, in gasAvailable);
            }

            // Forfeit after the action start is traced: a halted frame reports the gas it would have received.
            if (newAccountOutOfGas)
                TGasPolicy.ClearExecutionGas(ref gasAvailable);

            JournalCollection<LogEntry>? logs = null;
            if (spec.IsEip7708Enabled && hasValueTransfer && !senderIsRecipient && !newAccountOutOfGas)
            {
                LogEntry transferLog = TransferLog.CreateTransfer(tx.SenderAddress!, recipient, in value);
                logs = [transferLog];
                if (_tracerFlags.IsTracingLogs) tracer.ReportLog(transferLog);
            }

            TransactionSubstate substate = new(
                bytes: default,
                refund: 0,
                destroyList: null,
                logs: logs,
                // shouldRevert: false keeps IsError false — Refund and CalculateSpentGasAndRefund branch on
                // IsError, so this halt must surface via EvmExceptionType only, or gas accounting changes.
                shouldRevert: false,
                isTracerConnected: false, // safe: the ctor reads this only when shouldRevert is true
                evmExceptionType: newAccountOutOfGas ? EvmExceptionType.OutOfGas : EvmExceptionType.None,
                logger: Logger);

            if (isTracingActions)
            {
                if (newAccountOutOfGas)
                {
                    tracer.ReportActionError(EvmExceptionType.OutOfGas);
                }
                else
                {
                    tracer.ReportActionEnd(TGasPolicy.GetRemainingGas(in gasAvailable), default);
                }
            }

            TGasPolicy floorGas = intrinsicGas.FloorGas;
            TGasPolicy standardGas = intrinsicGas.Standard;
            long postIntrinsicStateReservoir = TGasPolicy.GetStateReservoir(in gasAvailable);
            RefundResult refundResult = Refund(tx, header, spec, opts, in substate, in gasAvailable, in opcodeGasPrice, codeInsertRefunds: 0, in floorGas, in standardGas, postIntrinsicStateReservoir);
#if !ZK_EVM
            if (refundResult.Result)
                refundResult = AdjustSettledGas(tx, header, spec, opts, in opcodeGasPrice, refundResult.Gas);
#endif

            if (!refundResult.Result)
                return InvalidStateGasResult(tx, spec, restore, deleteCallerAccount, in senderReservedGasPayment, refundResult.Result);

            GasConsumed spentGas = refundResult.Gas;
            int statusCode = newAccountOutOfGas ? StatusCode.Failure : StatusCode.Success;

            if (_tracerFlags.IsTracingAccess)
            {
                ReportSimpleTransferAccess(tx, spec, tracer, recipient);
            }

            UpdateHeaderGasUsedAndPayFees(tx, header, spec, tracer, opts, in substate, in spentGas, premiumPerGas, in opcodeGasPrice, blobBaseFee, statusCode);
            return FinalizeTransaction(tx, spec, tracer, opts, restore, commit, deleteCallerAccount, in senderReservedGasPayment, recipient, in substate, spentGas, statusCode);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSimpleTransferActionStart(Transaction tx, Address recipient, ITxTracer tracer, in UInt256 value, in TGasPolicy gasAvailable)
        {
            tracer.ReportAction(
                TGasPolicy.GetRemainingGas(in gasAvailable),
                value,
                tx.SenderAddress!,
                recipient,
                tx.Data,
                ExecutionType.TRANSACTION);

            if (tracer.IsTracingCode)
            {
                tracer.ReportByteCode(default);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceHaltedTopFrameAction(Transaction tx, ExecutionEnvironment env, ITxTracer tracer, in TGasPolicy gasAvailable)
        {
            if (!tracer.IsTracingActions) return;

            bool isContractCreation = tx.IsContractCreation;
            tracer.ReportAction(
                TGasPolicy.GetRemainingGas(in gasAvailable),
                env.Value,
                env.Caller,
                env.CodeSource ?? env.ExecutingAccount,
                isContractCreation ? env.CodeInfo.Code : env.InputData,
                isContractCreation ? ExecutionType.CREATE : ExecutionType.TRANSACTION);

            if (tracer.IsTracingCode) tracer.ReportByteCode(env.CodeInfo.Code);
            tracer.ReportActionError(EvmExceptionType.OutOfGas);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReportSimpleTransferAccess(Transaction tx, IReleaseSpec spec, ITxTracer tracer, Address recipient)
        {
            using StackAccessTracker accessTracker = new(isTracingAccess: true);
            WarmUpTxAccesses(tx, spec, in accessTracker, recipient);
            tracer.ReportAccess(EnumerateAccessedAddresses(accessTracker.AccessedAddresses), accessTracker.AccessedStorageCells);
        }

        private static IEnumerable<Address> EnumerateAccessedAddresses(JournalSet<AddressAsKey> addresses)
        {
            foreach (AddressAsKey address in addresses)
            {
                yield return address.Value;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WarmUpTxAccesses(Transaction tx, IReleaseSpec spec, in StackAccessTracker accessTracker, Address recipient, bool warmUpRecipient = true)
        {
            if (!spec.UseHotAndColdStorage) return;

            if (spec.UseTxAccessLists)
                accessTracker.WarmUp(tx.AccessList); // eip-2930

            if (spec.AddCoinbaseToTxAccessList)
                accessTracker.WarmUp(VirtualMachine.BlockExecutionContext.Header.GasBeneficiary!);

            if (warmUpRecipient)
                accessTracker.WarmUp(recipient);
            accessTracker.WarmUp(tx.SenderAddress!);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UpdateHeaderGasUsedAndPayFees(
            Transaction tx,
            BlockHeader header,
            IReleaseSpec spec,
            ITxTracer tracer,
            ExecutionOptions opts,
            in TransactionSubstate substate,
            in GasConsumed spentGas,
            in UInt256 premiumPerGas,
            in UInt256 effectiveGasPrice,
            in UInt256 blobBaseFee,
            int statusCode)
        {
            if (!opts.HasFlag(ExecutionOptions.SkipValidation) && !_parallel)
            {
                if (spec.IsEip8037Enabled)
                {
                    if (opts == ExecutionOptions.BuildUp)
                    {
                        // Production can resume an executed prefix or discard a transaction over the BAL budget.
                        (_blockCumulativeExecutionGas, _blockCumulativeStateGas) = header.GasUsedPerDimension.GetValueOrDefault();
                    }
                    _blockCumulativeExecutionGas += spentGas.EffectiveBlockGas;
                    _blockCumulativeStateGas += spentGas.BlockStateGas;
                    header.GasUsed = TGasPolicy.CombineBlockGas(_blockCumulativeExecutionGas, _blockCumulativeStateGas);
                    header.GasUsedPerDimension = (_blockCumulativeExecutionGas, _blockCumulativeStateGas);
                }
                else
                {
                    header.GasUsed += spentGas.EffectiveBlockGas;
                }
            }

            // A restore run discards the fee payment, so skip it unless a tracer can see it.
            if (!opts.HasFlag(ExecutionOptions.Restore) || tracer.IsObservingFeePayment)
            {
                PayFees(tx, header, spec, tracer, in substate, spentGas.SpentGas, premiumPerGas, in effectiveGasPrice, blobBaseFee, statusCode);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult FinalizeTransaction(
            Transaction tx,
            IReleaseSpec spec,
            ITxTracer tracer,
            ExecutionOptions opts,
            bool restore,
            bool commit,
            bool deleteCallerAccount,
            in UInt256 senderReservedGasPayment,
            Address executingAccount,
            in TransactionSubstate substate,
            GasConsumed spentGas,
            int statusCode)
        {
            if (!opts.HasFlag(ExecutionOptions.Warmup))
            {
                tx.BlockGasUsed = spentGas.EffectiveBlockGas;
            }

            //only main thread updates transaction
            if (!opts.HasFlag(ExecutionOptions.Warmup))
                tx.SpentGas = spentGas.SpentGas;

            // Finalize
            if (restore)
            {
                RestoreAndRefundSender(tx, spec, deleteCallerAccount, in senderReservedGasPayment);
            }
            else if (commit)
            {
                WorldState.Commit(spec, _tracerFlags.IsTracingState ? tracer : NullStateTracer.Instance, commitRoots: !spec.IsEip658Enabled);
            }
            else
            {
                WorldState.ResetTransient();
            }

            if (_tracerFlags.IsTracingReceipt)
            {
                Hash256? stateRoot = null;
                if (!spec.IsEip658Enabled)
                {
                    WorldState.RecalculateStateRoot();
                    stateRoot = WorldState.StateRoot;
                }

                if (statusCode == StatusCode.Failure)
                {
                    byte[] output = substate.ShouldRevert && _tracerFlags.IsTracingOutput ? substate.Output.AsReadOnlyArray() : [];
                    string? error = substate.Error;
                    if (error is null && substate.EvmExceptionType is not EvmExceptionType.None)
                    {
                        error = substate.EvmExceptionType.FastToString();
                    }
                    tracer.MarkAsFailed(executingAccount, spentGas, output, error, stateRoot);
                }
                else
                {
                    LogEntry[] logs = substate.Logs is { Count: > 0 } ? substate.LogsToArray() : [];
                    byte[] output = _tracerFlags.IsTracingOutput ? substate.Output.AsReadOnlyArray() : [];
                    tracer.MarkAsSuccess(executingAccount, spentGas, output, logs, stateRoot);
                }
            }

            return substate.EvmExceptionType != EvmExceptionType.None
                ? TransactionResult.EvmException(substate.EvmExceptionType, substate.SubstateError)
                : TransactionResult.Ok;
        }

        protected virtual TransactionResult CalculateAvailableGas(Transaction tx, IReleaseSpec spec, ExecutionOptions opts, in IntrinsicGas<TGasPolicy> intrinsicGas, out TGasPolicy gasAvailable) =>
            TGasPolicy.TryCreateAvailableFromIntrinsic(tx.GasLimit, intrinsicGas.Standard, spec, out gasAvailable, capExecutionGas: !SkipsExecutionGasCap(opts))
                ? TransactionResult.Ok
                : TransactionResult.GasLimitBelowIntrinsicGas;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool ProcessDelegations(
            Transaction tx,
            IReleaseSpec spec,
            in StackAccessTracker accessTracker,
            ref TGasPolicy gasAvailable,
            ref TGasPolicy executionIntrinsicGasStandard,
            out long codeInsertRefunds)
        {
            Debug.Assert(spec.IsEip7702Enabled && tx.HasAuthorizationList);

            codeInsertRefunds = 0;
            long preAuthorizationStateGasUsed = TGasPolicy.GetStateGasUsed(in gasAvailable);
            // Authorities delegated when first seen or set earlier in the tx. Only an authority's own tuples
            // change its delegation, so a first sighting sees the pre-tx status and AUTH_BASE is charged once.
            HashSet<Address>? delegationSetFor = spec.IsEip8037Enabled ? [] : null;
            HashSet<Address>? writtenAccounts = null;
            if (spec.IsEip8037Enabled)
            {
                writtenAccounts = [with(Address.EqualityComparer), tx.SenderAddress!];
                if (!tx.ValueRef.IsZero && tx.To is not null)
                {
                    writtenAccounts.Add(tx.To);
                }
            }

            foreach (AuthorizationTuple authTuple in tx.AuthorizationList)
            {
                Address authority = (authTuple.Authority ??= Ecdsa.RecoverAddress(authTuple))!;

                AuthorizationTupleResult authorizationResult = IsValidForExecution(authTuple, accessTracker, spec, out bool hasDelegation);
                if (authorizationResult == AuthorizationTupleResult.Valid)
                {
                    bool accountExists = WorldState.AccountExists(authority);

                    if (spec.IsEip8037Enabled)
                    {
                        bool clearsDelegation = authTuple.CodeAddress == Address.Zero;

                        if (!accountExists && !TGasPolicy.TryConsumeStateGas(ref gasAvailable, TGasPolicy.GetNewAccountStateCost()))
                        {
                            return false;
                        }

                        if (writtenAccounts!.Add(authority))
                        {
                            ulong accountWriteGas = spec.IsEip8038Enabled ? Eip8038Constants.AccountWrite : 0;
                            if (accountWriteGas != 0 && !TGasPolicy.UpdateGas(ref gasAvailable, accountWriteGas))
                            {
                                return false;
                            }
                        }

                        if ((!clearsDelegation || hasDelegation) && delegationSetFor!.Add(authority) && !hasDelegation
                            && !TGasPolicy.TryConsumeStateGas(ref gasAvailable, TGasPolicy.GetPerAuthBaseStateCost()))
                        {
                            return false;
                        }
                    }

                    if (!accountExists)
                    {
                        WorldState.CreateAccount(authority, 0, 1);
                    }
                    else
                    {
                        if (!spec.IsEip8037Enabled)
                        {
                            codeInsertRefunds++;
                        }

                        WorldState.IncrementNonce(authority);
                    }

                    _codeInfoRepository.SetDelegation(WorldState, authTuple.CodeAddress, authority, spec);
                }
            }

            if (spec.IsEip8037Enabled)
            {
                long authorizationStateGasUsed = TGasPolicy.GetStateGasUsed(in gasAvailable) - preAuthorizationStateGasUsed;
                TGasPolicy.FoldTopFrameStateGas(ref gasAvailable, ref executionIntrinsicGasStandard, authorizationStateGasUsed);
            }

            return true;
        }

        private enum AuthorizationTupleResult
        {
            Valid,
            IncorrectNonce,
            InvalidNonce,
            InvalidChainId,
            InvalidSignature,
            InvalidAsCodeDeployed,
            RejectedByPolicy
        }

        /// <summary>Determines whether a valid authorization may access and update its authority.</summary>
        /// <remarks>Called after signature validation and before the authority is warmed or read.</remarks>
        protected virtual bool IsAuthorizationAllowed(Address authority, IReleaseSpec spec) => true;

        private AuthorizationTupleResult IsValidForExecution(
            AuthorizationTuple authorizationTuple,
            in StackAccessTracker accessTracker,
            IReleaseSpec spec,
            out bool hasDelegation)
        {
            hasDelegation = false;
            if (authorizationTuple.ChainId != 0 && SpecProvider.ChainId != authorizationTuple.ChainId)
            {
                if (Logger.IsDebug) DebugLogInvalidAuthorization(authorizationTuple, $"Chain id ({authorizationTuple.ChainId}) does not match.");
                return AuthorizationTupleResult.InvalidChainId;
            }

            if (authorizationTuple.Nonce == ulong.MaxValue)
            {
                if (Logger.IsDebug) DebugLogInvalidAuthorization(authorizationTuple, $"Nonce ({authorizationTuple.Nonce}) must be less than 2**64 - 1.");
                return AuthorizationTupleResult.InvalidNonce;
            }

            UInt256 s = new(authorizationTuple.AuthoritySignature.SAsSpan, isBigEndian: true);
            if (authorizationTuple.Authority is null
                || s > SecP256k1Curve.HalfN
                //V minus the offset can only be 1 or 0 since eip-155 does not apply to Setcode signatures
                || authorizationTuple.AuthoritySignature.V - Signature.VOffset > 1)
            {
                if (Logger.IsDebug) DebugLogInvalidAuthorization(authorizationTuple, "Bad signature.");
                return AuthorizationTupleResult.InvalidSignature;
            }

            if (!IsAuthorizationAllowed(authorizationTuple.Authority, spec))
            {
                if (Logger.IsDebug) DebugLogInvalidAuthorization(authorizationTuple, "Authorization rejected by policy.");
                return AuthorizationTupleResult.RejectedByPolicy;
            }

            accessTracker.WarmUp(authorizationTuple.Authority);

            if (WorldState.HasCode(authorizationTuple.Authority))
            {
                hasDelegation = _codeInfoRepository.TryGetDelegation(authorizationTuple.Authority, spec, out _);
                if (!hasDelegation)
                {
                    if (Logger.IsDebug) DebugLogInvalidAuthorization(authorizationTuple, $"Authority ({authorizationTuple.Authority}) has code deployed.");
                    return AuthorizationTupleResult.InvalidAsCodeDeployed;
                }
            }

            ulong authNonce = WorldState.GetNonce(authorizationTuple.Authority);
            if (authNonce != authorizationTuple.Nonce)
            {
                if (Logger.IsDebug) DebugLogInvalidAuthorization(authorizationTuple, $"Skipping tuple in authorization_list because nonce is set to {authorizationTuple.Nonce}, but authority ({authorizationTuple.Authority}) has {authNonce}.");
                return AuthorizationTupleResult.IncorrectNonce;
            }

            return AuthorizationTupleResult.Valid;
        }

        private void DebugLogInvalidAuthorization(AuthorizationTuple authorizationTuple, string error) =>
            Logger.Debug($"Delegation {authorizationTuple} is invalid with error: {error}");

        protected virtual IReleaseSpec GetSpec(BlockHeader header) => VirtualMachine.BlockExecutionContext.Spec;

        /// <summary>
        /// Validates the transaction, in a static manner (i.e. without accessing state/storage).
        /// It basically ensures the transaction is well formed (i.e. no null values where not allowed, no overflows, etc).
        /// As a part of validating the transaction the premium per gas will be calculated, to save computation this
        /// is returned in an out parameter.
        /// </summary>
        /// <param name="tx">The transaction to validate</param>
        /// <param name="header">The block containing the transaction. Only BaseFee is being used from the block atm.</param>
        /// <param name="spec">The release spec with which the transaction will be executed</param>
        /// <param name="opts">Options (Flags) to use for execution</param>
        /// <param name="intrinsicGas">Calculated intrinsic gas</param>
        /// <returns></returns>
        protected virtual TransactionResult ValidateStatic(
            Transaction tx,
            BlockHeader header,
            IReleaseSpec spec,
            ExecutionOptions opts,
            in IntrinsicGas<TGasPolicy> intrinsicGas)
        {

            bool validate = !opts.HasFlag(ExecutionOptions.SkipValidation);

            if (tx.SenderAddress is null)
            {
                TraceLogInvalidTx(tx, "SENDER_NOT_SPECIFIED");
                return TransactionResult.SenderNotSpecified;
            }

            // EIP-2681 rejects the transaction nonce that would overflow the sender nonce after inclusion.
            if (validate && tx.Nonce == ulong.MaxValue)
            {
                TraceLogInvalidTx(tx, "NONCE_OVERFLOW");
                return TransactionResult.NonceOverflow;
            }

            if (IsAboveInitCode(tx, spec))
                return InitCodeSizeExceeded(tx, spec);

            if (tx.SupportsAuthorizationList)
            {
                TransactionResult setCodeResult = ValidateSetCodeTx(tx);
                if (!setCodeResult) return setCodeResult;
            }

            // EIP-8037: tx.gas as a whole (both dimensions) is capped at TX_MAX_TOTAL_GAS_LIMIT. Simulation (SkipSenderChecks) and SkipTxGasCaps do not apply the cap.
            if (spec.IsEip8037Enabled && !SkipSenderChecks && !opts.HasFlag(ExecutionOptions.SkipTxGasCaps) && tx.GasLimit > Eip8037Constants.TxMaxTotalGasLimit)
                return TotalGasCapExceeded(tx);

            if (spec.IsEip8037Enabled && !SkipsExecutionGasCap(opts) && intrinsicGas.ExceedsCap(Eip7825Constants.DefaultTxGasLimitCap, out ulong execution, out ulong floor))
                return IntrinsicGasCapExceeded(tx, execution, floor);

            TGasPolicy standard = intrinsicGas.Standard;
            TGasPolicy floorGas = intrinsicGas.FloorGas;

            ulong standardGasUsed = TGasPolicy.GetRemainingGas(in standard);
            ulong floorGasUsed = TGasPolicy.GetRemainingGas(in floorGas);

            if (tx.GasLimit < standardGasUsed)
                return GasLimitBelowIntrinsicGas(tx, standardGasUsed);

            if (tx.GasLimit < floorGasUsed)
                return GasLimitBelowFloorGas(tx, floorGasUsed);

            ulong minGasRequired = intrinsicGas.MinRequiredGasLimit;

            return ValidateGas(tx, header, spec, in standard, minGasRequired, validate);
        }

        protected virtual bool IsAboveInitCode(Transaction tx, IReleaseSpec spec) => tx.IsAboveInitCode(spec);

        // The rejections below build their messages out of line. Inlined, each interpolated string adds a handler
        // local that the validation zeroes in its prologue on every call, accepted or not.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult InitCodeSizeExceeded(Transaction tx, IReleaseSpec spec)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"CREATE_TRANSACTION_SIZE_EXCEEDS_MAX_INIT_CODE_SIZE {tx.DataLength} > {spec.MaxInitCodeSize}");
            return TransactionResult.TransactionSizeOverMaxInitCodeSize;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult ValidateSetCodeTx(Transaction tx)
        {
            ValidationResult noCreation = SetCodeTxValidation.ValidateNoContractCreation(tx);
            if (!noCreation)
            {
                TraceLogInvalidTx(tx, "SETCODE_TX_CREATE");
                return TransactionResult.ErrorType.MalformedTransaction.WithDetail($"{noCreation.Error} (sender {tx.SenderAddress})");
            }

            ValidationResult authList = SetCodeTxValidation.ValidateAuthorizationList(tx);
            if (!authList)
            {
                TraceLogInvalidTx(tx, "EMPTY_AUTHORIZATION_LIST");
                return TransactionResult.ErrorType.MalformedTransaction.WithDetail($"{authList.Error} (sender {tx.SenderAddress})");
            }

            return TransactionResult.Ok;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult TotalGasCapExceeded(Transaction tx)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"TX_GAS_LIMIT_EXCEEDS_MAX_TOTAL {tx.GasLimit} > {Eip8037Constants.TxMaxTotalGasLimit}");
            return TransactionResult.ErrorType.GasLimitExceedsMaxTotalCap.WithDetail(
                TxErrorMessages.TxGasLimitCapExceeded(tx.GasLimit, Eip8037Constants.TxMaxTotalGasLimit));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult IntrinsicGasCapExceeded(Transaction tx, ulong execution, ulong floor)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"TX_INTRINSIC_GAS_EXCEEDS_CAP execution={execution} floor={floor} > {Eip7825Constants.DefaultTxGasLimitCap}");
            return TransactionResult.ErrorType.GasLimitBelowIntrinsicGas.WithDetail(
                TxErrorMessages.TxIntrinsicGasExceedsCap(execution, floor, Eip7825Constants.DefaultTxGasLimitCap));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult GasLimitBelowIntrinsicGas(Transaction tx, ulong standardGasUsed)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"GAS_LIMIT_BELOW_INTRINSIC_GAS {tx.GasLimit} < {standardGasUsed}");
            return TransactionResult.ErrorType.GasLimitBelowIntrinsicGas.WithDetail(
                $"{TxErrorMessages.IntrinsicGasTooLow}: have {tx.GasLimit}, want {standardGasUsed}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult GasLimitBelowFloorGas(Transaction tx, ulong floorGasUsed)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"GAS_LIMIT_BELOW_FLOOR_DATA_GAS {tx.GasLimit} < {floorGasUsed}");
            return TransactionResult.ErrorType.GasLimitBelowFloorGas.WithDetail(
                $"{TxErrorMessages.GasBelowFloorDataCost}: have {tx.GasLimit}, want {floorGasUsed}");
        }

        protected virtual TransactionResult ValidateGas(Transaction tx, BlockHeader header, IReleaseSpec spec, in TGasPolicy intrinsicGas, ulong minGasRequired, bool validate)
        {
            if (tx.GasLimit < minGasRequired)
                return GasLimitBelowMinRequiredGas(tx, minGasRequired);

            if (validate)
            {
                if (spec.IsEip8037Enabled)
                {
                    if (tx.GasLimit > header.GasLimit)
                        return BlockGasLimitExceeded(tx, header.GasLimit, gasUsedForAllowance: null);

                    // Per-block EIP-8037 inclusion depends on cumulative execution/state gas,
                    // so block validation performs the 2D check in BlockAccessListManager
                    // where those accumulators are available. Direct Execute/BuildUp/estimator
                    // callers can only validate the tx-local allowance here.
                    return TransactionResult.Ok;
                }

                // Admission must use the same basis as block accounting (header.GasUsed): pre-refund under EIP-7778, post-refund otherwise.
                ulong gasUsedForAllowance = _parallel ? 0 : header.GasUsed;

                ulong maxTransactionGasLimit = header.GasLimit - gasUsedForAllowance;
                if (tx.GasLimit > maxTransactionGasLimit)
                    return BlockGasLimitExceeded(tx, header.GasLimit, _parallel ? null : gasUsedForAllowance);
            }

            return TransactionResult.Ok;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult GasLimitBelowMinRequiredGas(Transaction tx, ulong minGasRequired)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"GAS_LIMIT_BELOW_INTRINSIC_GAS {tx.GasLimit} < {minGasRequired}");
            return TransactionResult.ErrorType.GasLimitBelowIntrinsicGas.WithDetail($"intrinsic gas too low: have {tx.GasLimit}, want {minGasRequired}");
        }

        /// <param name="gasUsedForAllowance">The block gas already used that the allowance subtracts, or <c>null</c> when it subtracts none.</param>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult BlockGasLimitExceeded(Transaction tx, ulong blockGasLimit, ulong? gasUsedForAllowance)
        {
            if (Logger.IsTrace)
            {
                string limitDescription = gasUsedForAllowance is { } used
                    ? $"{blockGasLimit} - {used}"
                    : $"{blockGasLimit}";
                TraceLogInvalidTx(tx, $"BLOCK_GAS_LIMIT_EXCEEDED {tx.GasLimit} > {limitDescription}");
            }
            return TransactionResult.BlockGasLimitExceeded;
        }

        protected virtual bool RecoverSenderIfNeeded(Transaction tx, IReleaseSpec spec, ExecutionOptions opts, in UInt256 effectiveGasPrice)
        {
            Address? sender = tx.SenderAddress;
            return (sender is null || !WorldState.AccountExists(sender)) && RecoverMissingSender(tx, spec, opts, in effectiveGasPrice);
        }

        /// <returns>Whether the sender account was created for this run and must be deleted when it is restored.</returns>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool RecoverMissingSender(Transaction tx, IReleaseSpec spec, ExecutionOptions opts, in UInt256 effectiveGasPrice)
        {
            bool deleteCallerAccount = false;
            Address? sender = tx.SenderAddress;
            bool commit = opts.HasFlag(ExecutionOptions.Commit) || !spec.IsEip658Enabled;
            bool restore = opts.HasFlag(ExecutionOptions.Restore);
            bool noValidation = opts.HasFlag(ExecutionOptions.SkipValidation);

            if (Logger.IsDebug) Logger.Debug($"TX sender account does not exist {sender} - trying to recover it");

            // Message calls under EIP-2780 were re-recovered against this state before intrinsic gas;
            // repeating it here would only redo that work. A run without validation keeps a given sender.
            if (tx.Signature is not null && (!spec.IsEip2780Enabled || !tx.IsMessageCall) && !KeepsSender(tx, opts))
                tx.SenderAddress = Ecdsa.RecoverAddress(tx, !spec.ValidateChainId);

            if (sender != tx.SenderAddress)
            {
                if (Logger.IsWarn) Logger.Warn($"TX recovery issue fixed - tx was coming with sender {sender} and the now it recovers to {tx.SenderAddress}");
                sender = tx.SenderAddress;
            }
            else
            {
                if (Logger.IsTrace) TraceLogInvalidTx(tx, $"SENDER_ACCOUNT_DOES_NOT_EXIST {sender}");
                if (!commit || noValidation || effectiveGasPrice.IsZero)
                {
                    deleteCallerAccount = !commit || restore;
                    WorldState.CreateAccount(sender!, in UInt256.Zero);
                }
            }

            if (sender is null)
            {
                ThrowInvalidDataException($"Failed to recover sender address on tx {tx.Hash} when previously recovered sender account did not exist.");
            }

            return deleteCallerAccount;
        }

        protected virtual IntrinsicGas<TGasPolicy> CalculateIntrinsicGas(Transaction tx, IReleaseSpec spec, ulong blockGasLimit)
            => TGasPolicy.CalculateIntrinsicGas(tx, spec, blockGasLimit);

        protected virtual UInt256 CalculateEffectiveGasPrice(Transaction tx, bool eip1559Enabled, in UInt256 baseFee, out UInt256 opcodeGasPrice)
        {
            opcodeGasPrice = tx.CalculateEffectiveGasPrice(eip1559Enabled, in baseFee);
            return opcodeGasPrice;
        }

        protected virtual bool TryCalculatePremiumPerGas(Transaction tx, in UInt256 baseFee, out UInt256 premiumPerGas) =>
            tx.TryCalculatePremiumPerGas(baseFee, out premiumPerGas);

        protected virtual TransactionResult ValidateSender(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts)
        {
            bool validate = !opts.HasFlag(ExecutionOptions.SkipValidation);

            if (validate
                && !SkipSenderChecks
                && WorldState.IsInvalidContractSender(spec, tx.SenderAddress!, _codeInfoRepository))
            {
                TraceLogInvalidTx(tx, "SENDER_IS_CONTRACT");
                return TransactionResult.SenderHasDeployedCode;
            }

            return TransactionResult.Ok;
        }

        protected static bool ShouldValidateGas(Transaction tx, ExecutionOptions opts)
            => !opts.HasFlag(ExecutionOptions.SkipValidation) || tx.MaxFeePerGas != 0UL || tx.MaxPriorityFeePerGas != 0UL;

        /// <remarks>
        /// Within <c>Execute</c>, the sender debit is deferred until the base <see cref="IncrementNonce"/> runs, so the sender account is written once.
        /// </remarks>
        protected virtual TransactionResult BuyGas(Transaction tx, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts,
                in UInt256 effectiveGasPrice, out UInt256 premiumPerGas, out UInt256 senderReservedGasPayment, out UInt256 blobBaseFee)
        {
            Address? sender = tx.SenderAddress;
            Debug.Assert(sender is not null, "Static transaction validation must resolve the sender before gas is charged.");
            premiumPerGas = UInt256.Zero;
            senderReservedGasPayment = UInt256.Zero;
            blobBaseFee = UInt256.Zero;
            UInt256 balance = WorldState.GetBalance(sender);

            bool validate = ShouldValidateGas(tx, opts);

            BlockHeader header = VirtualMachine.BlockExecutionContext.Header;
            if (validate && !TryCalculatePremiumPerGas(tx, header.BaseFeePerGas, out premiumPerGas))
                return MaxFeePerGasBelowBaseFee(tx, header);

            // mgval = gasLimit * effectiveGasPrice.
            // Constructed in place: a converted temporary is copied with one 32-byte load over its four 8-byte
            // stores, which cannot be forwarded and stalls.
            UInt256 gasLimit = new(tx.GasLimit);
            if (UInt256.MultiplyOverflow(in gasLimit, in effectiveGasPrice, out senderReservedGasPayment))
                return BalanceRequirementOverflow(tx, "INSUFFICIENT_SENDER_BALANCE", in balance);

            // balanceCheck = gasLimit * MaxFeePerGas (EIP-1559) or mgval — the maximum the sender must hold.
            UInt256 balanceCheck;
            if (spec.IsEip1559Enabled && !tx.IsFree())
            {
                if (UInt256.MultiplyOverflow(in gasLimit, tx.MaxFeePerGas, out balanceCheck))
                    return MaxFeeRequirementOverflow(tx, in balance);
            }
            else
            {
                balanceCheck = senderReservedGasPayment;
            }

            // Include tx.Value in the balance requirement.
            if (UInt256.AddOverflow(balanceCheck, tx.ValueRef, out balanceCheck))
                return BalanceRequirementOverflow(tx, "INSUFFICIENT_SENDER_BALANCE", in balance);

            if (tx.SupportsBlobs)
            {
                TransactionResult blobResult = AddBlobFees(tx, spec, header, in balance, ref balanceCheck, ref senderReservedGasPayment, ref blobBaseFee);
                if (!blobResult) return blobResult;
            }

            if (opts.HasFlag(ExecutionOptions.StrictWarmup)) WorldState.NoteMinimumBalance(sender, in balanceCheck);

            if (balance < balanceCheck)
            {
                // A warm sender may be funded earlier in the block by another sender's
                // transaction, which per-sender warm groups cannot see; charge best-effort
                // instead of losing that sender's warming entirely.
                if (opts.HasFlag(ExecutionOptions.Warmup) && !opts.HasFlag(ExecutionOptions.StrictWarmup))
                {
                    UInt256 warmCharge = UInt256.Min(senderReservedGasPayment, balance);
                    if (!warmCharge.IsZero) DebitSender(sender, in warmCharge, spec);
                    return TransactionResult.Ok;
                }

                return InsufficientSenderBalance(tx, in balance, in balanceCheck);
            }

            if (!senderReservedGasPayment.IsZero) DebitSender(sender, in senderReservedGasPayment, spec);

            return TransactionResult.Ok;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult AddBlobFees(Transaction tx, IReleaseSpec spec, BlockHeader header, in UInt256 balance,
            ref UInt256 balanceCheck, ref UInt256 senderReservedGasPayment, ref UInt256 blobBaseFee)
        {
            UInt256 blobGas = BlobGasCalculator.CalculateBlobGas(tx);

            // Add blob fee cap to balance check.
            if (UInt256.MultiplyOverflow(blobGas, (UInt256)tx.MaxFeePerBlobGas!, out UInt256 maxBlobGasFee)
                || UInt256.AddOverflow(balanceCheck, maxBlobGasFee, out balanceCheck))
                return BalanceRequirementOverflow(tx, "INSUFFICIENT_MAX_FEE_PER_BLOB_GAS_FOR_SENDER_BALANCE", in balance);

            // Compute actual blob fee and add to mgval.
            if (!_blobBaseFeeCalculator.TryCalculateBlobFees(header, tx, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas, out blobBaseFee))
                return BalanceRequirementOverflow(tx, "BLOB_BASE_FEE_OVERFLOW", in balance);

            if (tx.MaxFeePerBlobGas < feePerBlobGas)
            {
                TraceLogInvalidTx(tx, "INSUFFICIENT_MAX_FEE_PER_BLOB_GAS");
                return TransactionResult.WithDetail(TransactionResult.ErrorType.InsufficientSenderBalance, BlockErrorMessages.InsufficientMaxFeePerBlobGas(tx.SenderAddress, tx.MaxFeePerBlobGas, feePerBlobGas));
            }

            if (UInt256.AddOverflow(senderReservedGasPayment, blobBaseFee, out senderReservedGasPayment))
                return BalanceRequirementOverflow(tx, "INSUFFICIENT_SENDER_BALANCE", in balance);

            return TransactionResult.Ok;
        }

        // Out of line for the same reason as InitCodeSizeExceeded.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult MaxFeePerGasBelowBaseFee(Transaction tx, BlockHeader header)
        {
            TraceLogInvalidTx(tx, "MINER_PREMIUM_IS_NEGATIVE");
            string errorDetail = $"max fee per gas less than block base fee: address {tx.SenderAddress?.ToString(withEip55Checksum: true) ?? "unknown"}, maxFeePerGas: {tx.MaxFeePerGas}, baseFee: {header.BaseFeePerGas}";
            return TransactionResult.ErrorType.MaxFeePerGasBelowBaseFee.WithDetail(errorDetail);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult BalanceRequirementOverflow(Transaction tx, string reason, in UInt256 balance)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"{reason}: ({tx.SenderAddress})_BALANCE = {balance}");
            return RequiredBalanceExceeds256Bits(tx);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult MaxFeeRequirementOverflow(Transaction tx, in UInt256 balance)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"INSUFFICIENT_MAX_FEE_PER_GAS_FOR_SENDER_BALANCE: ({tx.SenderAddress})_BALANCE = {balance}, MAX_FEE_PER_GAS: {tx.MaxFeePerGas}");
            return RequiredBalanceExceeds256Bits(tx);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult InsufficientSenderBalance(Transaction tx, in UInt256 balance, in UInt256 balanceCheck)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"INSUFFICIENT_SENDER_BALANCE: ({tx.SenderAddress})_BALANCE = {balance}");
            return InsufficientFundsForGas(tx, balance, balanceCheck);
        }

        private void DebitSender(Address sender, in UInt256 amount, IReleaseSpec spec)
        {
            if (_deferSenderDebit) _deferredSenderDebit = amount;
            else WorldState.SubtractFromBalance(sender, in amount, spec);
        }

        private void ApplyDeferredSenderDebit(Transaction tx, IReleaseSpec spec)
        {
            _deferSenderDebit = false;
            if (_deferredSenderDebit.IsZero) return;

            WorldState.SubtractFromBalance(tx.SenderAddress!, in _deferredSenderDebit, spec);
            _deferredSenderDebit = default;
        }

        private static TransactionResult RequiredBalanceExceeds256Bits(Transaction tx) =>
            TransactionResult.ErrorType.InsufficientMaxFeePerGasForSenderBalance.WithDetail(
                $"{TxErrorMessages.InsufficientFundsForGas}: address {tx.SenderAddress?.ToString(withEip55Checksum: true)} required balance exceeds 256 bits");

        private static TransactionResult InsufficientFundsForGas(Transaction tx, UInt256 senderBalance, UInt256 want) =>
            TransactionResult.ErrorType.InsufficientMaxFeePerGasForSenderBalance.WithDetail(
                $"{TxErrorMessages.InsufficientFundsForGas}: address {tx.SenderAddress?.ToString(withEip55Checksum: true)} have {senderBalance} want {want}");

        /// <remarks>
        /// Within <c>Execute</c>, the base implementation also applies the gas debit deferred by the base <see cref="BuyGas"/>;
        /// until it runs, the sender balance does not reflect that debit.
        /// </remarks>
        protected virtual TransactionResult IncrementNonce(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts)
        {
            Address? senderAddress = tx.SenderAddress;
            Debug.Assert(senderAddress is not null, "Static transaction validation must resolve the sender before its nonce is updated.");
            bool validate = !opts.HasFlag(ExecutionOptions.SkipValidation);
            ulong nonce = WorldState.GetNonce(senderAddress);
            if (validate && tx.Nonce != nonce)
                return WrongNonce(tx, nonce);

            if (nonce == ulong.MaxValue && IsNonStrictSimulation(opts))
            {
                TraceLogInvalidTx(tx, "NONCE_OVERFLOW");
                return TransactionResult.NonceOverflow;
            }

            ulong newNonce = validate || nonce < ulong.MaxValue ? nonce + 1 : 0;
            if (_deferredSenderDebit.IsZero)
            {
                WorldState.SetNonce(senderAddress, newNonce);
            }
            else
            {
                WorldState.SubtractFromBalanceAndSetNonce(senderAddress, in _deferredSenderDebit, newNonce, spec);
                _deferredSenderDebit = default;
            }

            return TransactionResult.Ok;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private TransactionResult WrongNonce(Transaction tx, ulong nonce)
        {
            if (Logger.IsTrace) TraceLogInvalidTx(tx, $"WRONG_TRANSACTION_NONCE: {tx.Nonce} (expected {nonce})");
            // Geth core/state_transition.go ErrNonceTooHigh / ErrNonceTooLow.
            string sender = tx.SenderAddress?.ToString(withEip55Checksum: true) ?? "unknown";
            return tx.Nonce > nonce
                ? TransactionResult.ErrorType.TransactionNonceTooHigh.WithDetail(
                    $"nonce too high: address {sender}, tx: {tx.Nonce} state: {nonce}")
                : TransactionResult.ErrorType.TransactionNonceTooLow.WithDetail(
                    $"nonce too low: address {sender}, tx: {tx.Nonce} state: {nonce}");
        }

        protected virtual void DecrementNonce(Transaction tx) => WorldState.DecrementNonce(tx.SenderAddress!);

        private TransactionResult BuildExecutionEnvironment(
            Transaction tx,
            IReleaseSpec spec,
            ICodeInfoRepository codeInfoRepository,
            in StackAccessTracker accessTracker,
            CodeInfo? preloadedCodeInfo,
            Address? preloadedDelegationAddress,
            bool loadRecipient,
            ref TGasPolicy gasAvailable,
            ref bool topFrameOutOfGas,
            out ExecutionEnvironment env)
        {
            Address recipient = tx.GetRecipient(tx.IsContractCreation ? WorldState.GetNonce(tx.SenderAddress!) : 0);
            if (recipient is null) ThrowInvalidDataException("Recipient has not been resolved properly before tx execution");
            CodeInfo? codeInfo;
            ReadOnlyMemory<byte> inputData = tx.IsMessageCall ? tx.Data : default;
            WarmUpTxAccesses(tx, spec, in accessTracker, recipient, warmUpRecipient: loadRecipient);
            if (tx.IsContractCreation)
            {
                codeInfo = new CodeInfo(tx.Data);
            }
            else if (!loadRecipient)
            {
                codeInfo = CodeInfo.Empty;
            }
            else
            {
                Address? delegationAddress;
                if (preloadedCodeInfo is not null)
                {
                    codeInfo = preloadedCodeInfo;
                    delegationAddress = preloadedDelegationAddress;
                }
                else
                {
                    codeInfo = ResolveTopLevelCodeInfo(codeInfoRepository, recipient, followDelegation: !spec.IsEip8037Enabled, spec, out delegationAddress);
                }

                if (delegationAddress is not null)
                {
                    if (spec.IsEip8037Enabled)
                    {
                        // EIP-8037: load delegated-recipient target code only after the
                        // target's normal EIP-2929 warm/cold account-access charge succeeds.
                        topFrameOutOfGas = !TGasPolicy.TryConsumeAccountAccessGas(
                            ref gasAvailable,
                            spec,
                            in accessTracker,
                            delegationAddress);

                        if (topFrameOutOfGas)
                        {
                            codeInfo = CodeInfo.Empty;
                        }
                        else
                        {
                            // EIP-7928: decorator fast-path skips world-state reads; record explicitly.
                            WorldState.AddAccountRead(delegationAddress);

                            codeInfo = codeInfoRepository.GetDelegatedCodeInfo(delegationAddress, spec);
                        }
                    }
                    else
                    {
                        accessTracker.WarmUp(delegationAddress);
                    }
                }
            }

            // A guest whose memory is swizzled takes call input laid out the same way (see EvmPooledMemory.LoadInputAfterGas).
            if (EvmPooledMemory.IsSwizzled && !inputData.IsEmpty) inputData = SwizzledMemory.FromNatural(inputData.Span);
            Nethermind.Evm.VirtualMachine<TGasPolicy>? frameCacheOwner = _frameCacheOwner;
            env = frameCacheOwner is not null
                ? ExecutionEnvironment.Rent(
                    frameCacheOwner.EnvironmentCache,
                    codeInfo: codeInfo,
                    executingAccount: recipient,
                    caller: tx.SenderAddress!,
                    codeSource: recipient,
                    callDepth: 0,
                    value: in tx.ValueRef,
                    inputData: in inputData)
                : ExecutionEnvironment.Rent(
                    codeInfo: codeInfo,
                    executingAccount: recipient,
                    caller: tx.SenderAddress!,
                    codeSource: recipient,
                    callDepth: 0,
                    value: in tx.ValueRef,
                    inputData: in inputData);

            return TransactionResult.Ok;
        }

        protected bool ShouldValidate(ExecutionOptions opts) => !opts.HasFlag(ExecutionOptions.SkipValidation);

        /// <summary>Whether this is an eth_simulateV1 call with <c>validation: false</c>.</summary>
        private bool IsNonStrictSimulation(ExecutionOptions opts) => SkipSenderChecks && !ShouldValidate(opts);

        /// <summary>Whether all gas after the intrinsic cost is execution gas, with no EIP-7825 cap moving the rest into the EIP-8037 state-gas reservoir.</summary>
        private bool SkipsExecutionGasCap(ExecutionOptions opts) => IsNonStrictSimulation(opts) || opts.HasFlag(ExecutionOptions.SkipTxGasCaps);

        private int ExecuteEvmCall<TTracingInst>(
            Transaction tx,
            BlockHeader header,
            IReleaseSpec spec,
            ITxTracer tracer,
            ExecutionOptions opts,
            long delegationRefunds,
            TGasPolicy intrinsicGasStandard,
            ulong floorGasLong,
            long postIntrinsicStateReservoir,
            in StackAccessTracker accessedItems,
            TGasPolicy gasAvailable,
            ExecutionEnvironment env,
            bool topFrameOutOfGas,
            out TransactionSubstate substate,
            out RefundResult gasConsumed)
            where TTracingInst : struct, IFlag
        {
            substate = default;
            gasConsumed = tx.GasLimit;
            byte statusCode = StatusCode.Failure;

            Snapshot snapshot = WorldState.TakeSnapshot();

            bool createdTargetAlive = tx.IsContractCreation && !WorldState.IsDeadAccount(env.ExecutingAccount);
            bool topLevelCreateStateGasCharged = tx.IsContractCreation && !createdTargetAlive;

            if (topFrameOutOfGas)
            {
                TraceHaltedTopFrameAction(tx, env, tracer, in gasAvailable);
                gasConsumed = HaltTopFrame(tx, spec, tracer, opts, intrinsicGasStandard, gasAvailable, floorGasLong, postIntrinsicStateReservoir, out substate);
                goto CompleteWithoutFrame;
            }

            PayValue(tx, spec, opts);

            if (env.CodeInfo is not null)
            {
                if (tx.IsContractCreation)
                {
                    // if transaction is a contract creation then recipient address is the contract deployment address
                    if (!PrepareDeployment(env.ExecutingAccount))
                    {
                        gasConsumed = ContractCollision(tx, spec, tracer, opts, gasAvailable, intrinsicGasStandard, floorGasLong, snapshot, out substate);
                        goto CompleteWithoutFrame;
                    }
                }
            }
            else
            {
                // Gas for initcode execution is not consumed, only intrinsic creation transaction costs are charged.
                // IntrinsicGas.MinimalGas is whichever of the standard and floor costs has more remaining gas.
                ulong minimalGasLong = Math.Max(TGasPolicy.GetRemainingGas(intrinsicGasStandard), floorGasLong);
                gasConsumed = minimalGasLong;
                // If noValidation we didn't charge for gas, so do not refund; otherwise return unspent gas
                if (!opts.HasFlag(ExecutionOptions.SkipValidation))
                    WorldState.AddToBalance(tx.SenderAddress!, (tx.GasLimit - minimalGasLong) * VirtualMachine.TxExecutionContext.GasPrice, spec);
                goto CompleteWithoutFrame;
            }

            ExecutionType executionType = tx.IsContractCreation ? ExecutionType.CREATE : ExecutionType.TRANSACTION;

            Nethermind.Evm.VirtualMachine<TGasPolicy>? frameCacheOwner = _frameCacheOwner;
            using (VmState<TGasPolicy> state = frameCacheOwner is not null
                ? VmState<TGasPolicy>.RentTopLevel(frameCacheOwner.FrameCache, gasAvailable, executionType, env, in accessedItems, in snapshot)
                : VmState<TGasPolicy>.RentTopLevel(gasAvailable, executionType, env, in accessedItems, in snapshot))
            {
                if (spec.IsEip8037Enabled && topLevelCreateStateGasCharged && !TGasPolicy.TryConsumeCreateStateGas(ref state.Gas))
                {
                    TraceHaltedTopFrameAction(tx, env, tracer, in gasAvailable);
                    WorldState.Restore(snapshot);
                    gasConsumed = HaltTopFrame(tx, spec, tracer, opts, intrinsicGasStandard, state.Gas, floorGasLong, postIntrinsicStateReservoir, out substate);
                    goto CompleteWithoutFrame;
                }

                substate = !DispatchFlags.Tracing(TTracingInst.IsActive)
                    ? VirtualMachine.ExecuteTransaction(state, WorldState, tracer) // no GVM trick for ZK
                    : VirtualMachine.ExecuteTransaction<OnFlag>(state, WorldState, tracer);

                gasAvailable = state.Gas;

                if (_tracerFlags.IsTracingAccess)
                {
                    tracer.ReportAccess(EnumerateAccessedAddresses(accessedItems.AccessedAddresses), accessedItems.AccessedStorageCells);
                }

                if (substate.ShouldRevert || substate.IsError)
                {
                    if (Logger.IsTrace) Logger.Trace("Restoring state from before transaction");
                    WorldState.Restore(snapshot);
                    VirtualMachineStatics.RestoreRipemdTouch(WorldState, spec, substate.ShouldRestoreRipemdTouch);
                }
                else
                {
                    if (tx.IsContractCreation)
                    {
                        // EIP-8298: adopted code is already in place, so the creation reports it rather than
                        // the initcode's ignored return data, as the create-end trace does.
                        if (CodeDepositHandler.HasAdoptedCode(spec, WorldState, env.ExecutingAccount))
                        {
                            if (_tracerFlags.IsTracingReceipt)
                            {
                                ReportAdoptedCode(ref substate, env.ExecutingAccount);
                            }
                        }
                        else if (!DeployContract(spec, env.ExecutingAccount, in substate, in accessedItems, ref gasAvailable))
                        {
                            goto FailContractCreate;
                        }
                    }

                    if (accessedItems.TransientCreates is not null)
                    {
                        FinalizeTransientCreates(WorldState, in accessedItems,
                            opts.HasFlag(ExecutionOptions.Commit) || (!opts.HasFlag(ExecutionOptions.SkipValidation) && !spec.IsEip658Enabled));
                    }

                    // EIP-8037: defer destroy list processing to after PayFees so that
                    // burn logs include the priority fee in the balance.
                    bool deferFinalization = spec.IsEip8037Enabled;
                    JournalSet<Address>? destroyList = substate.DestroyList;
                    if (!deferFinalization && destroyList?.Count > 0)
                        DestroyAccounts(destroyList, in substate, spec, opts, tracer);

                    statusCode = StatusCode.Success;
                }
            }

            gasConsumed = Refund(tx, header, spec, opts, in substate, gasAvailable, VirtualMachine.TxExecutionContext.GasPrice, (ulong)delegationRefunds, TGasPolicy.FromULong(ExecutedFloorGas(spec, floorGasLong)), intrinsicGasStandard, postIntrinsicStateReservoir, topLevelCreateStateGasCharged);
            goto Complete;
        FailContractCreate:
            gasConsumed = FailContractDeployment(tx, spec, opts, ref substate, gasAvailable, intrinsicGasStandard, floorGasLong, postIntrinsicStateReservoir, snapshot);
            goto Complete;
        CompleteWithoutFrame:
            // The create-state-gas halt jumps here from inside the top-level `using (VmState ...)`, so the
            // tracker outlives the Dispose: RentTopLevel leaves `_canRestore` false, so it never Restores.
            if (_tracerFlags.IsTracingAccess)
            {
                tracer.ReportAccess(EnumerateAccessedAddresses(accessedItems.AccessedAddresses), accessedItems.AccessedStorageCells);
            }
        Complete:
            return statusCode;
        }

        // Cold exits of ExecuteEvmCall live out of line: each builds its own TransactionSubstate, and inlined
        // they would add their GC-tracked temporaries to the frame every transaction zeroes on entry.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private RefundResult HaltTopFrame(Transaction tx, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts,
            TGasPolicy intrinsicGasStandard, TGasPolicy gasAvailable, ulong floorGas, long postIntrinsicStateReservoir, out TransactionSubstate substate)
        {
            substate = new TransactionSubstate(EvmExceptionType.OutOfGas, tracer.IsTracing);
            return CompleteEip8037Halt(tx, spec, opts, ref gasAvailable, VirtualMachine.TxExecutionContext.GasPrice, in intrinsicGasStandard, floorGas, postIntrinsicStateReservoir);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private RefundResult ContractCollision(Transaction tx, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts,
            TGasPolicy gasAvailable, TGasPolicy intrinsicGasStandard, ulong floorGas, Snapshot snapshot, out TransactionSubstate substate)
        {
            if (Logger.IsTrace) Logger.Trace("Restoring state from before transaction");
            WorldState.Restore(snapshot);
            substate = new TransactionSubstate(EvmExceptionType.TransactionCollision, tracer.IsTracing);
            return RefundOnContractCollision(tx, spec, opts, in gasAvailable, VirtualMachine.TxExecutionContext.GasPrice, in intrinsicGasStandard, floorGas);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void ReportAdoptedCode(ref TransactionSubstate substate, Address executingAccount) =>
            substate = new(WorldState.GetCode(executingAccount), substate.Refund, substate.DestroyList, substate.Logs, shouldRevert: false, logger: Logger)
            {
                ShouldRestoreRipemdTouch = substate.ShouldRestoreRipemdTouch,
            };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private RefundResult FailContractDeployment(Transaction tx, IReleaseSpec spec, ExecutionOptions opts, ref TransactionSubstate substate,
            TGasPolicy gasAvailable, TGasPolicy intrinsicGasStandard, ulong floorGasLong, long postIntrinsicStateReservoir, Snapshot snapshot)
        {
            if (Logger.IsTrace) Logger.Trace("Restoring state from before transaction");
            // Surface the deployment failure to RPC while keeping Error null — IsError must stay
            // false because Refund and CalculateSpentGasAndRefund branch on it for gas accounting.
            EvmExceptionType deployException = CodeDepositHandler.CodeIsInvalid(spec, substate.Output)
                ? EvmExceptionType.InvalidCode
                : EvmExceptionType.OutOfGas;
            bool shouldRestoreRipemdTouch = substate.ShouldRestoreRipemdTouch;
            substate = new(substate.Output, substate.Refund, substate.DestroyList, substate.Logs,
                shouldRevert: false, isTracerConnected: false, evmExceptionType: deployException, logger: Logger)
            {
                ShouldRestoreRipemdTouch = shouldRestoreRipemdTouch,
            };
            WorldState.Restore(snapshot);
            VirtualMachineStatics.RestoreRipemdTouch(WorldState, spec, substate.ShouldRestoreRipemdTouch);
            return spec.IsEip8037Enabled
                // Preserve the top-frame authorization state gas folded into the execution baseline.
                ? CompleteEip8037Halt(tx, spec, opts, ref gasAvailable, VirtualMachine.TxExecutionContext.GasPrice, in intrinsicGasStandard, ExecutedFloorGas(spec, floorGasLong), postIntrinsicStateReservoir)
                : RefundOnFail(tx, spec, opts, in gasAvailable, VirtualMachine.TxExecutionContext.GasPrice, in intrinsicGasStandard, ExecutedFloorGas(spec, floorGasLong));
        }

        /// <summary>Destroys the accounts a successful transaction self-destructed, before EIP-8037 defers that until after the fees.</summary>
        /// <remarks>Out of line: only a transaction that self-destructs gets here, and inlined, its locals would widen the frame every transaction zeroes.</remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DestroyAccounts(JournalSet<Address> destroyList, in TransactionSubstate substate, IReleaseSpec spec, ExecutionOptions opts, ITxTracer tracer)
        {
            // Same derivation as Execute: !commit = build-up round spanning the block. A restore run
            // (eth_call, estimateGas) must be able to undo the destroy, so it takes the journaled clear too.
            bool commit = (opts.HasFlag(ExecutionOptions.Commit) || (!opts.HasFlag(ExecutionOptions.SkipValidation) && !spec.IsEip658Enabled))
                          && !opts.HasFlag(ExecutionOptions.Restore);
            bool eip7708Enabled = spec.IsEip7708Enabled;
            bool removeSelfdestructBurn = spec.IsEip8246Enabled;
            bool tracingRefunds = _tracerFlags.IsTracingRefunds;
            bool tracingLogs = _tracerFlags.IsTracingLogs;
            foreach (Address toBeDestroyed in destroyList)
            {
                if (Logger.IsTrace) Logger.Trace($"Destroying account {toBeDestroyed}");

                UInt256 balance = eip7708Enabled || removeSelfdestructBurn ? WorldState.GetBalance(toBeDestroyed) : default;

                // EIP-7708 logs the burn; suppressed once EIP-8246 stops burning.
                if (eip7708Enabled && !removeSelfdestructBurn && !balance.IsZero)
                {
                    LogEntry selfDestructLog = TransferLog.CreateSelfDestruct(toBeDestroyed, balance);
                    substate.Logs!.Add(selfDestructLog);
                    if (tracingLogs) tracer.ReportLog(selfDestructLog);
                }

                DestroyAccount(WorldState, toBeDestroyed, in balance, commit, removeSelfdestructBurn);

                if (tracingRefunds)
                {
                    tracer.ReportRefund((long)spec.GasCosts.DestroyRefund);
                }
            }
        }

        /// <summary>The floor to settle an executed transaction against: the static floor extended by EIP-8279's metered bytes.</summary>
        /// <remarks>Metered bytes are never rewound, so the extension applies whether execution succeeded, reverted or halted.</remarks>
        private ulong ExecutedFloorGas(IReleaseSpec spec, ulong staticFloorGas) =>
            SpecFlags.Eip8279(spec) && VirtualMachine.TxExecutionContext.BalDataMeter is { } balDataMeter
                ? balDataMeter.FloorGas
                : staticFloorGas;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void RefundRevertedExecutionStateGas(IReleaseSpec spec, long stateGasFloor, ref TGasPolicy gas)
        {
            if (!spec.IsEip8037Enabled)
            {
                return;
            }

            long revertedStateGas = TGasPolicy.GetStateGasUsed(in gas);
            if (revertedStateGas > stateGasFloor)
            {
                TGasPolicy.RefundStateGas(ref gas, revertedStateGas, stateGasFloor);
            }
        }

        // Halt path, kept out of line so its locals do not widen ExecuteEvmCall's frame.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal RefundResult CompleteEip8037Halt(
            Transaction tx,
            IReleaseSpec spec,
            ExecutionOptions opts,
            ref TGasPolicy gas,
            in UInt256 gasPrice,
            in TGasPolicy intrinsicGasStandard,
            ulong floorGas,
            long postIntrinsicStateReservoir,
            ulong codeInsertExecutionRefund = 0)
        {
            long intrinsicStateGas = TGasPolicy.GetStateReservoir(in intrinsicGasStandard);
            long refundedTopLevelCreateStateGas = CalculateTopLevelCreateIntrinsicStateRefund(tx, in intrinsicGasStandard);
            long initialStateReservoir = SkipsExecutionGasCap(opts) ? 0 : CalculateInitialStateReservoir((long)tx.GasLimit, in intrinsicGasStandard);
            long refundedIntrinsicStateGas = Math.Max(0, postIntrinsicStateReservoir - initialStateReservoir) + refundedTopLevelCreateStateGas;
            long postHaltIntrinsicStateGas = Math.Max(0, intrinsicStateGas - refundedIntrinsicStateGas);
            if (refundedTopLevelCreateStateGas > 0)
            {
                long topLevelCreateStateGasFloor = intrinsicStateGas - refundedTopLevelCreateStateGas;
                TGasPolicy.RefundStateGas(ref gas, refundedTopLevelCreateStateGas, topLevelCreateStateGasFloor, trackSpillRefund: false);
            }

            RefundRevertedExecutionStateGas(spec, postHaltIntrinsicStateGas, ref gas);
            long postHaltStateReservoir = postIntrinsicStateReservoir;
            if (refundedTopLevelCreateStateGas > 0)
            {
                postHaltStateReservoir = Math.Max(postHaltStateReservoir, refundedTopLevelCreateStateGas);
            }

            TGasPolicy.ResetForHalt(ref gas, postHaltStateReservoir, postHaltIntrinsicStateGas);
            // EIP-8037: burn execution gas after rollback, including any refilled state-gas spill.
            TGasPolicy.ClearExecutionGas(ref gas);
            return RefundOnTopLevelHalt(tx, spec, opts, in gas, in gasPrice, in intrinsicGasStandard, floorGas, codeInsertExecutionRefund);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        protected RefundResult RefundOnFail(
            Transaction tx,
            IReleaseSpec spec,
            ExecutionOptions opts,
            in TGasPolicy gas,
            in UInt256 gasPrice,
            in TGasPolicy intrinsicGasStandard,
            ulong floorGas = 0)
        {
            if (!spec.IsEip8037Enabled)
                return tx.GasLimit;

            ulong preRefundGas = TGasPolicy.GetPreRefundGas(in gas, tx.GasLimit);
            ulong spentGas = Math.Max(preRefundGas, floorGas);
            long blockStateGas = TGasPolicy.GetStateGasUsed(in gas);
            if (blockStateGas < 0)
                return InvalidStateGas(Logger, $"EIP-8037 fail-path invariant violated: negative block state gas ({blockStateGas}).");
            ulong blockGas = Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas(preRefundGas, (ulong)blockStateGas, floorGas);

            return RefundFailedEip8037Gas(tx, spec, opts, in gasPrice, spentGas, blockGas, blockStateGas);
        }

        // Keep available for override for Arbitrum plugin needs
        [MethodImpl(MethodImplOptions.NoInlining)]
        protected virtual RefundResult RefundOnContractCollision(
            Transaction tx,
            IReleaseSpec spec,
            ExecutionOptions opts,
            in TGasPolicy gas,
            in UInt256 gasPrice,
            in TGasPolicy intrinsicGasStandard,
            ulong floorGas)
        {
            if (!spec.IsEip8037Enabled)
                return tx.GasLimit;

            TGasPolicy gasAfterCollision = gas;
            long refundedTopLevelCreateStateGas = CalculateTopLevelCreateIntrinsicStateRefund(tx, in intrinsicGasStandard);
            if (refundedTopLevelCreateStateGas > 0)
            {
                long stateGasFloor = TGasPolicy.GetStateReservoir(in intrinsicGasStandard) - refundedTopLevelCreateStateGas;
                TGasPolicy.RefundStateGas(ref gasAfterCollision, refundedTopLevelCreateStateGas, stateGasFloor, trackSpillRefund: false);
            }

            TGasPolicy.ClearExecutionGas(ref gasAfterCollision);
            ulong preRefundGas = TGasPolicy.GetPreRefundGas(in gasAfterCollision, tx.GasLimit);
            ulong spentGas = Math.Max(preRefundGas, floorGas);
            long blockStateGas = TGasPolicy.GetStateGasUsed(in gasAfterCollision);
            if (blockStateGas < 0)
                return InvalidStateGas(Logger, $"EIP-8037 collision-path invariant violated: negative block state gas ({blockStateGas}).");
            ulong blockGas = Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas(preRefundGas, (ulong)blockStateGas, floorGas);

            return RefundFailedEip8037Gas(tx, spec, opts, in gasPrice, spentGas, blockGas, blockStateGas);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        protected RefundResult RefundOnTopLevelHalt(
            Transaction tx,
            IReleaseSpec spec,
            ExecutionOptions opts,
            in TGasPolicy gas,
            in UInt256 gasPrice,
            in TGasPolicy intrinsicGasStandard,
            ulong floorGas,
            ulong codeInsertExecutionRefund = 0)
        {
            if (!spec.IsEip8037Enabled)
                return tx.GasLimit;

            long stateReservoir = TGasPolicy.GetStateReservoir(in gas);
            if (stateReservoir < 0 || (ulong)stateReservoir > tx.GasLimit)
                return InvalidStateGas(Logger, $"EIP-8037 halt-path invariant violated: reservoir ({stateReservoir}) exceeds gasLimit ({tx.GasLimit}).");
            // tx_gas_used_before_refund = tx.gas - gas_left - state_gas_left. The halt burns anything
            // left in gas_left (including refunded spill), so only the reservoir goes unspent here.
            ulong preRefundGas = tx.GasLimit - (ulong)stateReservoir;
            // The execution gas refund (e.g. EIP-7702 ACCOUNT_WRITE) survives a halt: the spec adds it to
            // the refund counter pre-execution and applies min(before_refund / 5, counter) (uncapped under EIP-3298).
            ulong executionRefund = CalculateClaimableRefund(preRefundGas, codeInsertExecutionRefund, spec);
            if (spec.IsEip3298Enabled && executionRefund > preRefundGas)
                return InvalidStateGas(Logger, $"EIP-3298 halt-path invariant violated: refund ({executionRefund}) exceeds gas used ({preRefundGas}).");
            ulong spentGas = Math.Max(preRefundGas - executionRefund, floorGas);
            // Spilled state gas burns in gas_left as execution gas; the state dimension keeps
            // only the post-reset intrinsic remainder.
            long effectiveStateGas = TGasPolicy.GetStateGasUsed(in gas);
            if (!tx.IsSystem() && (ulong)effectiveStateGas > preRefundGas)
                return InvalidStateGas(Logger, $"EIP-8037 halt-path invariant violated: state gas ({effectiveStateGas}) exceeds pre-refund gas ({preRefundGas}).");
            ulong blockAccountingGas = spec.IsEip7778Enabled ? preRefundGas : preRefundGas - executionRefund;
            ulong blockGas = Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas(blockAccountingGas, (ulong)effectiveStateGas, floorGas);

            return RefundFailedEip8037Gas(tx, spec, opts, in gasPrice, spentGas, blockGas, effectiveStateGas, executionRefund);
        }

        private GasConsumed RefundFailedEip8037Gas(
            Transaction tx,
            IReleaseSpec spec,
            ExecutionOptions opts,
            in UInt256 gasPrice,
            ulong spentGas,
            ulong blockGas,
            long blockStateGas,
            ulong gasRefund = 0)
        {
            if (ShouldRefundGas(tx, opts, in gasPrice) && spentGas < tx.GasLimit)
                PayRefund(tx, (tx.GasLimit - spentGas) * gasPrice, spec);

            return new GasConsumed(spentGas, spentGas, blockGas, (ulong)blockStateGas, spentGas, gasRefund);
        }

        protected bool DeployContract(IReleaseSpec spec, Address codeOwner, in TransactionSubstate substate, in StackAccessTracker accessedItems, ref TGasPolicy unspentGas)
        {
            if (!CodeDepositHandler.CalculateCost(spec, substate.Output.Length, in unspentGas, out ulong executionDepositCost, out long stateDepositCost))
                return false;

            if (CodeDepositHandler.CodeIsInvalid(spec, substate.Output))
                return false;

            return TryChargeCodeDeposit(spec, codeOwner, in accessedItems, ref unspentGas, executionDepositCost, stateDepositCost, substate.Output.AsReadOnlyArray());
        }

        private bool TryChargeCodeDeposit(
            IReleaseSpec spec,
            Address codeOwner,
            in StackAccessTracker accessedItems,
            ref TGasPolicy unspentGas,
            ulong executionDepositCost,
            long stateDepositCost,
            byte[] code)
        {
            ulong remainingGas = TGasPolicy.GetRemainingGas(in unspentGas);
            ulong stateSpill = TGasPolicy.CalculateStateGasSpill(in unspentGas, stateDepositCost);
            bool hasEnoughGas = remainingGas >= executionDepositCost
                && remainingGas - executionDepositCost >= stateSpill;

            if (!hasEnoughGas)
                return !spec.ChargeForTopLevelCreate;

            TGasPolicy gasAfterCodeDeposit = unspentGas;
            if (!TGasPolicy.TryConsumeStateAndExecutionGas(ref gasAfterCodeDeposit, stateDepositCost, executionDepositCost))
                return false;

            // EIP-8279: the deployed code joins the block access list once its deposit is paid for.
            if (VirtualMachine.TxExecutionContext.BalDataMeter?.TryMeter((ulong)code.Length) == false)
                return false;

            _codeInfoRepository.InsertCode(WorldState, code, codeOwner, spec);

            unspentGas = gasAfterCodeDeposit;
            return true;
        }

        protected virtual void PayValue(Transaction tx, IReleaseSpec spec, ExecutionOptions opts)
        {
            if (tx.ValueRef.IsZero) return;

            // Same best-effort rule as BuyGas: a warm sender funded earlier in the block has no
            // parent-state balance to move, and failing here would abort its warming.
            if (opts.HasFlag(ExecutionOptions.Warmup) && !opts.HasFlag(ExecutionOptions.StrictWarmup))
            {
                UInt256 charge = UInt256.Min(tx.Value, WorldState.GetBalance(tx.SenderAddress!));
                if (!charge.IsZero) WorldState.SubtractFromBalance(tx.SenderAddress!, in charge, spec);
                return;
            }

            WorldState.SubtractFromBalance(tx.SenderAddress!, in tx.ValueRef, spec);
        }

        protected virtual void PayFees(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, in TransactionSubstate substate, ulong spentGas, in UInt256 premiumPerGas, in UInt256 effectiveGasPrice, in UInt256 blobBaseFee, int statusCode)
        {
            // Constructed in place, as in BuyGas: a converted temporary would be copied over its four 8-byte stores.
            UInt256 spent = new(spentGas);
            UInt256.Multiply(in premiumPerGas, in spent, out UInt256 fees);

            // Without EIP-8037 the destroy list is already finalized, so a destroyed beneficiary of a successful tx is paid
            // only when EIP-8246 keeps a destroyed account's balance.
            // EIP-8037 defers finalization past PayFees, so it always pays and the fee is burned with the balance unless
            // EIP-8246 keeps it.
            if (statusCode == StatusCode.Failure || !substate.DestroyListContains(header.GasBeneficiary) || spec.IsEip8037Enabled || spec.IsEip8246Enabled)
            {
                WorldState.AddToBalanceAndCreateIfNotEmpty(header.GasBeneficiary!, fees, spec);
            }

            bool isTracingFees = tracer.IsTracingFees;
            if (spec.FeeCollector is null && !isTracingFees) return;

            // Cap collected base fee at the effective price paid — a no-op for validated blocks; prevents fee-collector minting in validation-off eth_simulateV1 where maxFeePerGas < baseFee.
            UInt256 effectiveBaseFee = UInt256.Min(header.BaseFeePerGas, effectiveGasPrice);
            UInt256 eip1559Fees = !tx.IsFree() ? effectiveBaseFee * spent : UInt256.Zero;
            UInt256 collectedFees = spec.IsEip1559Enabled ? eip1559Fees : UInt256.Zero;

            if (tx.SupportsBlobs && spec.IsEip4844FeeCollectorEnabled)
            {
                collectedFees += blobBaseFee;
            }

            if (spec.FeeCollector is not null && !collectedFees.IsZero)
            {
                WorldState.AddToBalanceAndCreateIfNotExists(spec.FeeCollector, collectedFees, spec);
            }

            if (isTracingFees)
            {
                tracer.ReportFees(fees, eip1559Fees + blobBaseFee);
            }
        }

        protected bool PrepareDeployment(Address contractAddress)
        {
            if (WorldState.IsNonZeroAccount(contractAddress, out _))
            {
                if (Logger.IsTrace) Logger.Trace($"Contract collision at {contractAddress}");
                return false;
            }

            WorldState.ClearStorage(contractAddress);

            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        protected void TraceLogInvalidTx(Transaction transaction, string reason)
        {
            if (Logger.IsTrace) Logger.Trace($"Invalid tx {transaction.Hash} ({reason})");
        }

        protected virtual RefundResult Refund(Transaction tx, BlockHeader header, IReleaseSpec spec, ExecutionOptions opts,
            in TransactionSubstate substate, in TGasPolicy unspentGas, in UInt256 gasPrice, ulong codeInsertRefunds, in TGasPolicy floorGas, in TGasPolicy intrinsicGasStandard, long postIntrinsicStateReservoir, bool topLevelCreateStateGasCharged = false)
        {
            TGasPolicy gasAfterExecution = unspentGas;
            long stateGasFloor = TGasPolicy.GetStateReservoir(in intrinsicGasStandard);
            // EIP-8037: refund a charged top-level CREATE state cost on REVERT. Exceptional halts
            // refund reverted execution state in CompleteEip8037Halt.
            if (spec.IsEip8037Enabled && substate.ShouldRevert && topLevelCreateStateGasCharged)
            {
                long topLevelCreateStateGas = tx.IsContractCreation ? TGasPolicy.GetCreateStateCost() : 0;
                if (topLevelCreateStateGas > 0)
                {
                    TGasPolicy.RefundStateGas(ref gasAfterExecution, topLevelCreateStateGas, stateGasFloor, trackSpillRefund: false);
                }
            }

            ulong codeInsertExecutionRefund = TGasPolicy.ApplyCodeInsertRefunds(ref gasAfterExecution, codeInsertRefunds, spec, stateGasFloor);
            ulong floorGasLong = TGasPolicy.GetRemainingGas(floorGas);

            if (substate.IsError && spec.IsEip8037Enabled)
            {
                // Preserve the top-frame authorization state gas folded into the execution baseline.
                return CompleteEip8037Halt(tx, spec, opts, ref gasAfterExecution, in gasPrice, in intrinsicGasStandard, floorGasLong, postIntrinsicStateReservoir, codeInsertExecutionRefund);
            }

            (ulong spentGas, long refund) = CalculateSpentGasAndRefund(tx, spec, in substate, in gasAfterExecution, codeInsertExecutionRefund);
            if (spec.IsEip3298Enabled && refund > 0 && (ulong)refund > spentGas)
                return RefundExceedsGasUsed(refund, spentGas);

            ulong operationGas = refund >= 0 ? spentGas - (ulong)refund : spentGas + (ulong)(-refund);
            ulong blockAccountingGas = spec.IsEip7778Enabled ? spentGas : operationGas;
            (ulong blockGas, long blockStateGas) = CalculateBlockGas(spec, in gasAfterExecution, blockAccountingGas, floorGasLong);
            if (blockStateGas < 0)
                return NegativeBlockStateGas(blockStateGas);

            ulong spentGasAfterFloor = Math.Max(operationGas, floorGasLong);

            if (ShouldRefundGas(tx, opts, in gasPrice) && (spec.IsEip8037Enabled || substate.ShouldRevert || substate.IsError || !substate.DestroyListContains(tx.SenderAddress)))
            {
                // Constructed in place, as in BuyGas: a converted temporary would be copied over its four 8-byte stores.
                UInt256 refundGas = new(tx.GasLimit - spentGasAfterFloor);
                UInt256.Multiply(in refundGas, in gasPrice, out UInt256 refundAmount);
                PayRefund(tx, refundAmount, spec);
            }

            return new GasConsumed(spentGasAfterFloor, operationGas, blockGas, (ulong)blockStateGas, Math.Max(spentGas, floorGasLong), refund > 0 ? (ulong)refund : 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private RefundResult RefundExceedsGasUsed(long refund, ulong spentGas) =>
            InvalidStateGas(Logger, $"EIP-3298 invariant violated: refund ({refund}) exceeds gas used ({spentGas}).");

        [MethodImpl(MethodImplOptions.NoInlining)]
        private RefundResult NegativeBlockStateGas(long blockStateGas) =>
            InvalidStateGas(Logger, $"EIP-8037 invariant violated: negative block state gas ({blockStateGas}).");

        /// <summary>Adjusts a transaction's settled gas before it is added to the block's gas used and fees are paid on it.</summary>
        /// <remarks>
        /// Runs once per executed non-frame transaction, whatever its outcome. Receipt gas and fees follow
        /// <see cref="GasConsumed.SpentGas"/>; block gas used follows <see cref="GasConsumed.EffectiveBlockGas"/>, plus
        /// <see cref="GasConsumed.BlockStateGas"/> under EIP-8037. Return an adjusted copy of <paramref name="gas"/>: a bare
        /// <c>ulong</c> converts to a result with zero <see cref="GasConsumed.BlockGas"/> and <see cref="GasConsumed.BlockStateGas"/>.
        /// The zkEVM guest uses unadjusted Ethereum settlement and omits this host extension hook.
        /// Unspent gas is already refunded, so an override that lowers the gas credits the sender the difference through
        /// <see cref="PayRefund"/>. Returning <see cref="RefundResult.Invalid"/> rejects the transaction, but block building
        /// does not roll back its state changes.
        /// </remarks>
        /// <param name="effectiveGasPrice">The price unspent gas is refunded at.</param>
        protected virtual RefundResult AdjustSettledGas(Transaction tx, BlockHeader header, IReleaseSpec spec, ExecutionOptions opts,
            in UInt256 effectiveGasPrice, in GasConsumed gas) => gas;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long CalculateTopLevelCreateIntrinsicStateRefund(
            Transaction tx,
            in TGasPolicy intrinsicGasStandard)
        {
            if (!tx.IsContractCreation)
            {
                return 0;
            }

            return Math.Min(
                TGasPolicy.GetCreateStateCost(),
                TGasPolicy.GetStateReservoir(in intrinsicGasStandard));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long CalculateInitialStateReservoir(
            long txGasLimit,
            in TGasPolicy intrinsicGasStandard)
        {
            long intrinsicStateGas = TGasPolicy.GetStateReservoir(in intrinsicGasStandard);
            return Math.Max(0, txGasLimit - intrinsicStateGas - (long)Eip7825Constants.DefaultTxGasLimitCap);
        }

        private (ulong spentGas, long refund) CalculateSpentGasAndRefund(
            Transaction tx,
            IReleaseSpec spec,
            in TransactionSubstate substate,
            in TGasPolicy gasAfterExecution,
            ulong codeInsertExecutionRefund)
        {
            ulong spentGas = substate.IsError
                ? tx.GasLimit
                : TGasPolicy.GetPreRefundGas(in gasAfterExecution, tx.GasLimit);

            long totalToRefund = (long)codeInsertExecutionRefund;
            if (!substate.IsError && !substate.ShouldRevert)
                totalToRefund += substate.Refund + (substate.DestroyList?.Count ?? 0) * (long)spec.GasCosts.DestroyRefund;

            // EIP-3298: no cap; the remaining refunds never exceed the same transaction's charges.
            if (spec.IsEip3298Enabled)
                return (spentGas, totalToRefund);

            long quotient = spec.IsEip3529Enabled ? (long)RefundHelper.MaxRefundQuotientEIP3529 : (long)RefundHelper.MaxRefundQuotient;
            return (spentGas, Math.Min((long)(spentGas / (ulong)quotient), totalToRefund));
        }

        protected ulong CalculateClaimableRefund(ulong spentGas, ulong totalRefund, IReleaseSpec spec)
            => RefundHelper.CalculateClaimableRefund(spentGas, totalRefund, spec);

        private static (ulong blockGas, long blockStateGas) CalculateBlockGas(
            IReleaseSpec spec,
            in TGasPolicy gasAfterExecution,
            ulong blockAccountingGas,
            ulong floorGas)
        {
            if (!spec.IsEip8037Enabled)
                return (spec.IsEip7778Enabled ? Math.Max(blockAccountingGas, floorGas) : 0, 0);

            long blockStateGas = TGasPolicy.GetStateGasUsed(in gasAfterExecution);
            ulong blockGas = Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas(blockAccountingGas, (ulong)blockStateGas, floorGas);

            return (blockGas, blockStateGas);
        }

        protected virtual void PayRefund(Transaction tx, UInt256 refundAmount, IReleaseSpec spec)
        {
            if (!refundAmount.IsZero)
                WorldState.AddToBalance(tx.SenderAddress!, refundAmount, spec);
        }

        private static bool ShouldRefundGas(Transaction tx, ExecutionOptions opts, in UInt256 gasPrice) =>
            !gasPrice.IsZero && ShouldValidateGas(tx, opts);

        private TransactionResult InvalidStateGasResult(Transaction tx, IReleaseSpec spec, bool restore, bool deleteCallerAccount, in UInt256 senderReservedGasPayment, TransactionResult error)
        {
            // eth_call/estimate committed gas + nonce pre-execution, so mirror the restore finalize; production is undone
            // in Process, import discards the block.
            if (restore)
                RestoreAndRefundSender(tx, spec, deleteCallerAccount, in senderReservedGasPayment);

            return error;
        }

        private void RestoreAndRefundSender(Transaction tx, IReleaseSpec spec, bool deleteCallerAccount, in UInt256 senderReservedGasPayment)
        {
            WorldState.Reset(resetBlockChanges: false);
            if (deleteCallerAccount)
            {
                WorldState.DeleteAccount(tx.SenderAddress!);
            }
            else
            {
                if (!senderReservedGasPayment.IsZero)
                {
                    WorldState.AddToBalance(tx.SenderAddress!, senderReservedGasPayment, spec);
                }

                DecrementNonce(tx);

                WorldState.Commit(spec, commitRoots: false);
            }
        }

        [DoesNotReturn, StackTraceHidden]
        private static void ThrowInvalidDataException(string message) => throw new InvalidDataException(message);
    }

    /// <summary>
    /// Non-generic TransactionProcessorBase for backward compatibility with EthereumGasPolicy.
    /// </summary>
    public abstract class EthereumTransactionProcessorBase(
        ITransactionProcessor.IBlobBaseFeeCalculator? blobBaseFeeCalculator,
        ISpecProvider? specProvider,
        IWorldState? worldState,
        IVirtualMachine? virtualMachine,
        ICodeInfoRepository? codeInfoRepository,
        ILogManager? logManager,
        bool parallel = false)
        : TransactionProcessorBase<EthereumGasPolicy>(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager, parallel);

    public readonly struct TransactionResult : IEquatable<TransactionResult>
    {
        private TransactionResult(ErrorType error = ErrorType.None, EvmExceptionType evmException = EvmExceptionType.None, string errorDescription = "")
        {
            Error = error;
            EvmExceptionType = evmException;
            ErrorDescription = errorDescription;
        }

        public ErrorType Error { get; }
        public bool TransactionExecuted => Error is ErrorType.None;
        public EvmExceptionType EvmExceptionType { get; }
        public string ErrorDescription { get; }

        public static implicit operator TransactionResult(ErrorType error) => new(error);
        public static implicit operator bool(TransactionResult result) => result.TransactionExecuted;
        public bool Equals(TransactionResult other) => (TransactionExecuted && other.TransactionExecuted) || (Error == other.Error);
        public static bool operator ==(TransactionResult obj1, TransactionResult obj2) => obj1.Equals(obj2);
        public static bool operator !=(TransactionResult obj1, TransactionResult obj2) => !obj1.Equals(obj2);
        public override bool Equals(object? obj) => obj is TransactionResult result && Equals(result);
        public override int GetHashCode() => TransactionExecuted ? 1 : Error.GetHashCode();
        public override string ToString() => Error is not ErrorType.None ? $"Fail : {ErrorDescription}" : "Success";

        public static TransactionResult EvmException(EvmExceptionType evmExceptionType, string? description = null) =>
            new(evmException: evmExceptionType, errorDescription: description ?? "");

        public static TransactionResult WithDetail(ErrorType errorType, string detail) => new(errorType, errorDescription: detail);

        // A property rather than a static field: a struct holding a string cannot be preinitialized by ILC, so a
        // field would make every hot success return pay a class-constructor check in the zkVM guest.
        public static TransactionResult Ok => new();
        public static readonly TransactionResult BlockGasLimitExceeded = new(ErrorType.BlockGasLimitExceeded, errorDescription: "Block gas limit exceeded");
        public static readonly TransactionResult GasLimitBelowIntrinsicGas = new(ErrorType.GasLimitBelowIntrinsicGas, errorDescription: "intrinsic gas too low");
        public static readonly TransactionResult GasLimitBelowFloorGas = new(ErrorType.GasLimitBelowFloorGas, errorDescription: "gas below floor data cost");
        public static readonly TransactionResult InsufficientMaxFeePerGasForSenderBalance = new(ErrorType.InsufficientMaxFeePerGasForSenderBalance, errorDescription: TxErrorMessages.InsufficientFundsForGas);
        public static readonly TransactionResult InsufficientSenderBalance = new(ErrorType.InsufficientSenderBalance, errorDescription: TxErrorMessages.InsufficientFundsForTransfer);
        public static readonly TransactionResult MalformedTransaction = new(ErrorType.MalformedTransaction, errorDescription: "malformed");
        public static readonly TransactionResult MinerPremiumNegative = new(ErrorType.MinerPremiumNegative, errorDescription: "miner premium is negative");
        public static readonly TransactionResult NonceOverflow = new(ErrorType.NonceOverflow, errorDescription: "nonce overflow");
        public static readonly TransactionResult SenderHasDeployedCode = new(ErrorType.SenderHasDeployedCode, errorDescription: "sender has deployed code");
        public static readonly TransactionResult SenderNotSpecified = new(ErrorType.SenderNotSpecified, errorDescription: "sender not specified");
        public static readonly TransactionResult TransactionSizeOverMaxInitCodeSize = new(ErrorType.TransactionSizeOverMaxInitCodeSize, errorDescription: "EIP-3860 - transaction size over max init code size");
        public static readonly TransactionResult TransactionNonceTooHigh = new(ErrorType.TransactionNonceTooHigh, errorDescription: "nonce too high");
        public static readonly TransactionResult TransactionNonceTooLow = new(ErrorType.TransactionNonceTooLow, errorDescription: "nonce too low");

        public enum ErrorType
        {
            None,
            BlockGasLimitExceeded,
            GasLimitBelowIntrinsicGas,
            GasLimitBelowFloorGas,
            GasLimitExceedsMaxTotalCap,
            InsufficientMaxFeePerGasForSenderBalance,
            InsufficientSenderBalance,
            MalformedTransaction,
            MaxFeePerGasBelowBaseFee,
            MinerPremiumNegative,
            NonceOverflow,
            SenderHasDeployedCode,
            SenderNotSpecified,
            TransactionSizeOverMaxInitCodeSize,
            TransactionNonceTooHigh,
            TransactionNonceTooLow,
            // A violated EIP-8037 state-gas accounting invariant (internal accounting bug, not the sender's fault).
            StateGasInvariantViolated,
        }
    }

    public static class TransactionResultExtensions
    {
        public static TransactionResult WithDetail(this TransactionResult.ErrorType errorType, string detail) =>
            TransactionResult.WithDetail(errorType, detail);

        /// <summary>
        /// Composes the user-facing error string from a <see cref="TransactionResult"/> and an optional
        /// tracer-supplied error. Used by <c>eth_call</c> and <c>proof_call</c> so both report the same
        /// error strings for the same failures.
        /// </summary>
        public static string? GetErrorMessage(this TransactionResult txResult, string? tracerError) => txResult switch
        {
            { TransactionExecuted: true } when txResult.EvmExceptionType is not (EvmExceptionType.None or EvmExceptionType.Revert)
                => txResult.ErrorDescription is { Length: > 0 } d ? d : txResult.EvmExceptionType.GetEvmExceptionDescription(),
            { TransactionExecuted: true } when tracerError is not null => tracerError,
            { TransactionExecuted: false, Error: not TransactionResult.ErrorType.None } => txResult.ErrorDescription,
            _ => null,
        };
    }
}
