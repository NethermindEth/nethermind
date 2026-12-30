// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Evm.TransactionProcessing;

/// <summary>EIP-8141 frame transaction outer loop: pre-flight validation, then each frame as its own
/// EVM call, applying APPROVE effects, enforcing the payer gate and producing per-frame receipts.</summary>
public abstract partial class TransactionProcessorBase<TGasPolicy>
{
    // Wraps the world state the processor was built with, which never changes, so one wrapper serves every
    // transaction a pooled RPC processor runs.
    private TracedAccessWorldState? _assertDiffRecorder;

    /// <summary>EIP-7906: starts the slice the assertion opcodes read, for a transaction with ASSERT frames on a
    /// path that is not already recording one. Returns the recorder so the caller can stop it.</summary>
    /// <remarks>Recording starts before the transaction touches state, so the prestate is its own baseline.
    /// Block processing records every transaction into its block access list, and that slice is reused. Elsewhere
    /// <see cref="WorldState"/> is swapped for a recorder over it until the transaction ends, so every write must
    /// go through the property, including the code repository's, which take the world state as a parameter.
    /// The EIP-7928 condition mirrors block processing in both directions: without it, simulation could
    /// succeed on a chain whose blocks halt.</remarks>
    private IBlockAccessListSource? BeginAssertFrameDiffRecording(Transaction tx, ExecutionOptions opts, IReleaseSpec spec)
    {
        // The in-pool prefix simulation stops before the body, so no ASSERT frame ever runs under it.
        if (!spec.IsEip7906Enabled
            || !spec.BlockLevelAccessListsEnabled
            || opts.HasFlag(ExecutionOptions.FrameValidationPrefixOnly)
            || tx.Frames is not { } frames
            || WorldState is IBlockAccessListSource { GeneratedBlockAccessList: not null })
        {
            return null;
        }

        foreach (TxFrame frame in frames)
        {
            if (frame.Mode == FrameMode.Assert)
            {
                if (WorldState is IBlockAccessListSource idleRecorder)
                {
                    idleRecorder.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
                    return idleRecorder;
                }

                TracedAccessWorldState recorder = _assertDiffRecorder ??= new(WorldState, parallel: false);
                recorder.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
                WorldState = recorder;
                return recorder;
            }
        }

        return null;
    }

    /// <summary>Checks a frame transaction's nonce against the sender's state, under either nonce shape.</summary>
    /// <remarks>With a non-empty <see cref="Transaction.NonceKeys"/> every key must sit at <see cref="Transaction.Nonce"/>, or for a single-use set every key must read 0,
    /// so the set is consumed as a unit. Assumes the caller has already checked well-formedness.</remarks>
    private TransactionResult ValidateFrameTxNonce(Transaction tx, Address sender)
    {
        UInt256[]? nonceKeys = tx.NonceKeys;
        if (nonceKeys is null or [])
        {
            UInt256 accountNonce = WorldState.GetNonce(sender);
            return accountNonce == tx.Nonce
                ? TransactionResult.Ok
                : FrameTxNonceMismatch(tx.Nonce < accountNonce);
        }

        if (KeyedNonceManager.IsNonceSetValid(WorldState, sender, nonceKeys, tx.Nonce))
        {
            return TransactionResult.Ok;
        }

        if (tx.Nonce == Eip8250Constants.MaxNonceSeq)
        {
            return FrameTxNonceMismatch(tooLow: true);
        }

        // Cold path only: re-read to report the same too-low / too-high distinction as the account nonce.
        ulong current = KeyedNonceManager.CurrentNonceSeq(WorldState, sender, nonceKeys[0]);
        for (int i = 1; current == tx.Nonce && i < nonceKeys.Length; i++)
        {
            current = KeyedNonceManager.CurrentNonceSeq(WorldState, sender, nonceKeys[i]);
        }

        return FrameTxNonceMismatch(tx.Nonce < current);
    }

    private static TransactionResult FrameTxNonceMismatch(bool tooLow) => tooLow
        ? TransactionResult.ErrorType.TransactionNonceTooLow.WithDetail("frame transaction nonce too low")
        : TransactionResult.ErrorType.TransactionNonceTooHigh.WithDetail("frame transaction nonce too high");

    /// <typeparam name="TTracing"><see cref="OnFlag"/> when the tracer is tracing; <see cref="OffFlag"/> compiles the
    /// tracer hooks, including the <see cref="IFrameTxReceiptTracer"/> reports, out of the frame loop.</typeparam>
    private TransactionResult ExecuteFrameTx<TTracing>(Transaction tx, ITxTracer tracer, ExecutionOptions opts, BlockHeader header, IReleaseSpec spec)
        where TTracing : struct, IFlag
    {
        if (!SpecFlags.Eip8141(spec))
        {
            return TransactionResult.ErrorType.MalformedTransaction.WithDetail(TxErrorMessages.InvalidTxType(spec.Name));
        }

        // eth_call and the other estimation/tracing entry points reach the processor with validation
        // skipped, so the whole structural constraint set is enforced here and not only in TxValidator.
        if (!FrameTxValidation.IsWellFormed(tx, spec.IsEip7906Enabled, out string? malformed))
        {
            return TransactionResult.ErrorType.MalformedTransaction.WithDetail(malformed!);
        }

        UInt256[] nonceKeys = tx.NonceKeys ?? [];
        if (!spec.IsEip8250Enabled)
        {
            if (nonceKeys.Length != 0)
            {
                return TransactionResult.ErrorType.MalformedTransaction.WithDetail(FrameTxValidation.KeyedNoncesNotEnabled);
            }
        }
        // Structural, so it holds even where validation is skipped: the fixed-size buffers keyed on the set
        // take a well-formed one as their precondition, and eth_call and the simulator arrive without a validator.
        else if (!KeyedNonceManager.AreNonceKeysWellFormed(nonceKeys) || (nonceKeys.Length == 0 && tx.Nonce == Eip8250Constants.MaxNonceSeq))
        {
            return TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction nonce key set is not well-formed");
        }

        // Every transaction-wide snapshot below is taken on the far side of the frame loop's per-frame
        // discard, so an entry journal left dirty by a caller would make restoring to one throw.
        WorldState.ResetTransient();

        if (opts.HasFlag(ExecutionOptions.FrameValidationPrefixOnly))
        {
            return SimulateFrameValidationPrefix(tx, tracer, opts, header, spec);
        }

        Address sender = tx.SenderAddress!;
        Snapshot txSnapshot = WorldState.TakeSnapshot();

        // Follows SkipValidation as the account-nonce path does: eth_call overwrites the supplied nonce.
        if (ShouldValidate(opts))
        {
            TransactionResult nonceResult = ValidateFrameTxNonce(tx, sender);
            if (!nonceResult)
            {
                WorldState.Restore(txSnapshot);
                return nonceResult;
            }
        }

        // eth_call and the simulator run before any proof exists, so a claim that does not hold leaves them running:
        // execution-apis#907 exempts signature checks from eth_simulateV1.
        bool requireClaims = !SkipSenderChecks && ShouldValidate(opts);

        TxFrame[] frames = tx.Frames!;
        if (spec.IsEip8250Enabled)
        {
            tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
        }

        // Fails only on a frame gas sum past 2^64 - 1, which IsWellFormed above already rejects; a larger budget saturates.
        if (!FrameTxValidation.TryCalculateGasBudget(tx, spec, out ulong intrinsicGas, out ulong floorGas, out ulong txGasLimit))
        {
            WorldState.Restore(txSnapshot);
            return TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction gas limit overflows");
        }

        // The blob gas is priced at the block's blob_base_fee and paid from the max_fee budget: there is no per-blob-gas cap.
        UInt256 blobFee = UInt256.Zero;
        if (tx.BlobVersionedHashes is { Length: > 0 }
            && !_blobBaseFeeCalculator.TryCalculateBlobFees(header, tx, spec.BlobBaseFeeUpdateFraction, out _, out blobFee))
        {
            TraceLogInvalidTx(tx, "BLOB_BASE_FEE_OVERFLOW");
            WorldState.Restore(txSnapshot);
            return RequiredBalanceExceeds256Bits(tx);
        }

        TransactionResult budgetResult = PriceFeeBudget(tx, opts, header, txGasLimit, in blobFee, out UInt256 maxCost, out UInt256 effectiveGasPrice);
        if (!budgetResult)
        {
            WorldState.Restore(txSnapshot);
            return budgetResult;
        }

        FrameTxContext frameContext = new(
            sender,
            tx.Nonce,
            frames,
            tx,
            sigHash: null,
            in maxCost,
            in tx.MaxPriorityFeePerGas,
            WorldState.GetNonce(sender),
            tx.NonceKeys)
        {
            SkipFeeReservation = opts.HasFlag(ExecutionOptions.FrameGasEstimation) && opts.HasFlag(ExecutionOptions.Restore)
        };

        TxFrameReceipt[] frameReceipts = new TxFrameReceipt[frames.Length];
        ulong totalFrameGasUsed = 0;
        long totalFrameStateGasUsed = 0;
        // EIP-3529 storage refunds accumulate into a single transaction-scoped counter.
        long refundCounter = 0;

        // EIP-2929 warm/cold journal shared across frames (EIP-8141 § Cross-frame interactions): targets
        // per frame, sender and coinbase once per transaction. ENTRY_POINT-as-caller is unspecified: left cold.
        using StackAccessTracker accessTracker = new(TTracing.IsActive && _tracerFlags.IsTracingAccess);
        if (spec.UseHotAndColdStorage)
        {
            if (spec.AddCoinbaseToTxAccessList)
            {
                accessTracker.WarmUp(header.GasBeneficiary!);
            }

            accessTracker.WarmUp(sender);
        }

        // A batch is the maximal run [i, j] where i..j-1 carry ATOMIC_BATCH_FLAG and j does not; any
        // failure inside it rolls back to before the run and skips the rest of it.
        bool inBatch = false;
        StackAccessTracker batchTracker = default;
        FrameCheckpoint batchStart = new(
            Snapshot.Empty, Index: 0, Refund: 0, StateGas: 0, Journal: 0,
            Destroys: accessTracker.DestroyList.TakeSnapshot());

        FrameCheckpoint prefixEnd = new(
            txSnapshot, Index: -1, Refund: 0, StateGas: 0, Journal: 0,
            Destroys: accessTracker.DestroyList.TakeSnapshot());
        bool assertReverted = false;
        // EIP-161: once any frame touches RIPEMD-160, the touch outlives every later rollback that
        // leaves the transaction valid, so it is tracked for the whole transaction rather than per frame.
        bool shouldRestoreRipemdTouch = false;
        IFrameTxReceiptTracer? frameReceiptTracer = TTracing.IsActive ? tracer as IFrameTxReceiptTracer : null;

        for (int i = 0; i < frames.Length; i++)
        {
            TxFrame frame = frames[i];
            frameContext.CurrentFrameIndex = i;

            // A batch begins at the first flagged frame; snapshot the state and log count before it.
            if (!inBatch && frame.IsAtomicBatch)
            {
                inBatch = true;
                batchStart = new FrameCheckpoint(
                    WorldState.TakeSnapshot(), Index: i, Refund: refundCounter, StateGas: totalFrameStateGasUsed,
                    Journal: frameContext.FrameJournalCheckpoint, Destroys: accessTracker.DestroyList.TakeSnapshot());
                batchTracker = accessTracker;
                batchTracker.TakeSnapshot();
            }

            bool isSender = frame.Mode == FrameMode.Sender;
            if (isSender && !frameContext.SenderApproved)
            {
                WorldState.Restore(txSnapshot);
                return TransactionResult.ErrorType.MalformedTransaction.WithDetail("SENDER frame before execution approval");
            }

            Address resolvedTarget = frame.Target ?? sender;
            Address caller = isSender ? sender : Eip8141Constants.EntryPointAddress;

            // ORIGIN returns the frame's caller throughout all call depths.
            VirtualMachine.SetTxExecutionContext(new TxExecutionContext(
                caller, _codeInfoRepository, tx.BlobVersionedHashes, in effectiveGasPrice, frameContext)
            {
                SuppressLogs = ShouldSuppressLogs(opts, tracer),
                MaterializeLogMemory = TTracing.IsActive && (_tracerFlags.IsTracingInstructions || _tracerFlags.IsTracingMemory),
                IsPureContext = frame.IsProof
            });

            // The shared journal accumulates logs across frames; this frame's own logs start here.
            int frameLogStart = accessTracker.Logs.Count;
            int frameStartJournal = frameContext.FrameJournalCheckpoint;
            bool payerWasSet = frameContext.Payer is not null;
            TransactionSubstate substate = ExecuteFrame<TTracing>(frame, resolvedTarget, caller, frameContext, in accessTracker, spec, tracer, out ulong frameGasUsed, out long frameStateGas);
            // Transient storage is discarded between frames (EIP-8141 § Cross-frame interactions). Discarded
            // here rather than before the next frame: the batch and prefix-end snapshots straddle frames, and
            // a discard after either was taken truncates the journal it indexes into.
            WorldState.ResetTransient();
            shouldRestoreRipemdTouch |= substate.ShouldRestoreRipemdTouch;

            bool frameSucceeded = !substate.ShouldRevert && !substate.IsError;
            if (frame.IsProof && !frameSucceeded)
            {
                // A simulation takes a claim it has no proof for as holding, as the transaction it stands in for must
                // prove it, but not one its frame cannot afford, so a gas search still sizes the frame.
                if (requireClaims || substate.EvmExceptionType == EvmExceptionType.OutOfGas)
                {
                    if (frameContext.SkipFeeReservation) frameReceiptTracer?.ReportFrameEnd(i, substate.EvmExceptionType);
                    WorldState.Restore(txSnapshot);
                    return TransactionResult.ErrorType.MalformedTransaction.WithDetail(FrameTxValidation.ProofClaimDoesNotHold);
                }

                frameSucceeded = true;
            }

            frameReceiptTracer?.ReportFrameEnd(i, frameSucceeded ? null : substate.EvmExceptionType);

            totalFrameGasUsed += frameGasUsed;
            if (frameSucceeded)
            {
                totalFrameStateGasUsed += frameStateGas;
                frameContext.MarkFrameSucceeded(i);
                // A reverted frame's refunds go with its state; an in-batch contribution is unwound below.
                refundCounter += substate.Refund;
            }

            int frameLogCount = accessTracker.Logs.Count - frameLogStart;
            LogEntry[] frameLogs = frameSucceeded && frameLogCount > 0
                ? accessTracker.Logs.AsSpan().Slice(frameLogStart, frameLogCount).ToArray()
                : [];
            ulong frameStateGasUsed = frameSucceeded ? (ulong)frameStateGas : 0;
            frameReceipts[i] = new TxFrameReceipt(
                frameSucceeded ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure,
                frameGasUsed - frameStateGasUsed,
                frameStateGasUsed,
                frameLogs);
            frameContext.RecordFrameReceipt(i, frameGasUsed - frameStateGasUsed, frameStateGasUsed);

            if (frame.Mode == FrameMode.Verify && !frameSucceeded)
            {
                // A failed VERIFY frame invalidates the whole transaction.
                WorldState.Restore(txSnapshot);
                return TransactionResult.ErrorType.MalformedTransaction.WithDetail("VERIFY frame reverted");
            }

            if (frame.Mode == FrameMode.Assert && !frameSucceeded)
            {
                // A failed assertion discards the body down to the validation prefix, overriding any
                // batch unroll, but unlike a VERIFY revert it leaves the transaction valid.
                WorldState.Restore(prefixEnd.Snapshot);
                accessTracker.DestroyList.Restore(prefixEnd.Destroys);
                VirtualMachineStatics.RestoreRipemdTouch(WorldState, spec, shouldRestoreRipemdTouch);
                refundCounter = prefixEnd.Refund;

                // Body logs go with the state that produced them, and the bloom derives from these receipts.
                FrameTxRollback.ScrubReceipts(frameReceipts, frameContext, prefixEnd.Index + 1, i);
                frameReceiptTracer?.ReportFramesRolledBack(prefixEnd.Index + 1, i);

                totalFrameGasUsed -= (ulong)(totalFrameStateGasUsed - prefixEnd.StateGas);
                totalFrameStateGasUsed = prefixEnd.StateGas;
                frameContext.RestoreFrameJournal(prefixEnd.Journal);

                for (int s = i + 1; s < frames.Length; s++)
                {
                    frameReceipts[s] = new TxFrameReceipt(TxFrameReceipt.StatusSkipped, 0, 0, []);
                    frameContext.MarkFrameSkipped(s);
                }

                assertReverted = true;
                break;
            }

            if (frameSucceeded)
            {
                if (!payerWasSet && frameContext.Payer is not null)
                {
                    // End of the validation prefix: EIP-7906 keeps everything up to here when ASSERT reverts.
                    prefixEnd = new FrameCheckpoint(
                        WorldState.TakeSnapshot(), Index: i, Refund: refundCounter, StateGas: totalFrameStateGasUsed,
                        Journal: frameContext.FrameJournalCheckpoint, Destroys: accessTracker.DestroyList.TakeSnapshot());
                }
            }
            else if (!inBatch)
            {
                frameContext.RestoreFrameJournal(frameStartJournal);
            }

            if (inBatch)
            {
                if (!frameSucceeded)
                {
                    // Unroll: restore pre-batch state and skip the rest (status 0x2); the failed frame
                    // keeps its failure receipt.
                    WorldState.Restore(batchStart.Snapshot);
                    VirtualMachineStatics.RestoreRipemdTouch(WorldState, spec, shouldRestoreRipemdTouch);
                    batchTracker.Restore();

                    // Earlier frames' logs go with their state; status and gas_used stay.
                    FrameTxRollback.ScrubReceipts(frameReceipts, frameContext, batchStart.Index, i);
                    frameReceiptTracer?.ReportFramesRolledBack(batchStart.Index, i);

                    // The unrolled frames' writes are gone with the snapshot, so their state charges
                    // are not owed either; the counter only grows, so the batch-start value undoes them.
                    totalFrameGasUsed -= (ulong)(totalFrameStateGasUsed - batchStart.StateGas);
                    totalFrameStateGasUsed = batchStart.StateGas;
                    frameContext.RestoreFrameJournal(batchStart.Journal);
                    // Refunds from the reverted batch are discarded with its state, so roll the counter back.
                    refundCounter = batchStart.Refund;

                    if (prefixEnd.Index >= batchStart.Index)
                    {
                        // Its snapshot points past the truncated journal; unwinding to it would throw.
                        prefixEnd = batchStart with { Index = batchStart.Index - 1 };
                    }

                    int terminal = i;
                    while (terminal < frames.Length && frames[terminal].IsAtomicBatch) terminal++;
                    for (int s = i + 1; s <= terminal && s < frames.Length; s++)
                    {
                        frameReceipts[s] = new TxFrameReceipt(TxFrameReceipt.StatusSkipped, 0, 0, []);
                        frameContext.MarkFrameSkipped(s);
                    }

                    i = terminal;
                    inBatch = false;
                }
                else if (!frame.IsAtomicBatch)
                {
                    // Terminal frame reached without failure — the batch committed.
                    inBatch = false;
                }
            }
        }

        return SettleFrameTx<TTracing>(
            tx: tx,
            tracer: tracer,
            frameReceiptTracer: frameReceiptTracer,
            opts: opts,
            header: header,
            spec: spec,
            frameContext: frameContext,
            frameReceipts: frameReceipts,
            accessTracker: in accessTracker,
            txSnapshot: in txSnapshot,
            intrinsicGas: intrinsicGas,
            floorGas: floorGas,
            totalFrameGasUsed: totalFrameGasUsed,
            totalFrameStateGasUsed: totalFrameStateGasUsed,
            refundCounter: refundCounter,
            blobFee: in blobFee,
            maxCost: in maxCost,
            assertReverted: assertReverted);
    }

    /// <summary>Prices the <c>max_fee</c> budget at <paramref name="header"/>'s base fees.</summary>
    /// <param name="maxGas">The transaction's <c>max_gas</c>.</param>
    /// <param name="maxCost">The escrow the payer's approval collects.</param>
    /// <param name="effectiveGasPrice">The per-gas price <c>GASPRICE</c> reads; see <see cref="FrameTxFeeBudget.GasPrice"/>.</param>
    /// <returns>An error when <c>max_fee</c> is below <c>required_max_fee</c>, unless a fee-less simulation skips the check.</returns>
    private TransactionResult PriceFeeBudget(Transaction tx, ExecutionOptions opts, BlockHeader header, ulong maxGas,
        in UInt256 blobFee, out UInt256 maxCost, out UInt256 effectiveGasPrice)
    {
        effectiveGasPrice = default;
        UInt256 maxFee = tx.MaxFee;
        if (!FrameTxFeeBudget.TryCalculate(in maxFee, in tx.MaxPriorityFeePerGas, maxGas, header.BaseFeePerGas, in blobFee,
                out UInt256 requiredMaxFee, out maxCost))
        {
            TraceLogInvalidTx(tx, "REQUIRED_MAX_FEE_OVERFLOW");
            return RequiredBalanceExceeds256Bits(tx);
        }

        // The ShouldValidateGas rule with max_fee in place of max_fee_per_gas. A gas-search probe prices limits the
        // search picked, not the sender's, so like the escrow the budget is held only to the verifying run.
        bool validateGas = (!opts.HasFlag(ExecutionOptions.SkipValidation) || !maxFee.IsZero || !tx.MaxPriorityFeePerGas.IsZero)
            && !(opts.HasFlag(ExecutionOptions.FrameGasEstimation) && opts.HasFlag(ExecutionOptions.Restore));
        if (validateGas && maxFee < requiredMaxFee)
        {
            TraceLogInvalidTx(tx, "INSUFFICIENT_MAX_FEE");
            return TransactionResult.ErrorType.MaxFeePerGasBelowBaseFee.WithDetail(
                $"max fee less than required max fee: address {tx.SenderAddress?.ToString(withEip55Checksum: true) ?? "unknown"}, maxFee: {maxFee}, requiredMaxFee: {requiredMaxFee}");
        }

        // max_cost is required_max_fee plus max_priority_fee, unless an unchecked simulation left it short of the former.
        UInt256 maxPriorityFee = maxCost > requiredMaxFee ? maxCost - requiredMaxFee : UInt256.Zero;
        effectiveGasPrice = FrameTxFeeBudget.GasPrice(header.BaseFeePerGas, in maxPriorityFee, maxGas);
        return TransactionResult.Ok;
    }

    /// <summary>Settles a frame transaction once every frame has run: nets the EIP-3529 refund, computes the
    /// payer and block gas, returns the unspent <c>max_cost</c> escrow, credits the fee recipients, finalizes
    /// EIP-6780 destructions and commits or restores the transaction-wide snapshot.</summary>
    /// <remarks>Straight-line tail of <see cref="ExecuteFrameTx{TTracing}"/>, taking the loop's accumulated totals as
    /// inputs. Invalid settlement restores <paramref name="txSnapshot"/>.</remarks>
    /// <param name="intrinsicGas">The transaction's intrinsic gas, gross of any frame execution.</param>
    /// <param name="floorGas">The EIP-7623 calldata floor the net charge cannot fall below.</param>
    /// <param name="totalFrameGasUsed">Gas charged across all frames whose effects survived the loop.</param>
    /// <param name="totalFrameStateGasUsed">The state-gas dimension of that total, before correction.</param>
    /// <param name="refundCounter">The EIP-3529 refund accumulated by committed frames.</param>
    /// <param name="maxCost">The escrow, max_cost, charged to the payer at approval.</param>
    /// <param name="assertReverted">Whether an ASSERT frame discarded the body, which the receipt reports as a failure.</param>
    /// <typeparam name="TTracing">As in <see cref="ExecuteFrameTx{TTracing}"/>.</typeparam>
    private TransactionResult SettleFrameTx<TTracing>(
        Transaction tx,
        ITxTracer tracer,
        IFrameTxReceiptTracer? frameReceiptTracer,
        ExecutionOptions opts,
        BlockHeader header,
        IReleaseSpec spec,
        FrameTxContext frameContext,
        TxFrameReceipt[] frameReceipts,
        in StackAccessTracker accessTracker,
        in Snapshot txSnapshot,
        ulong intrinsicGas,
        ulong floorGas,
        ulong totalFrameGasUsed,
        long totalFrameStateGasUsed,
        long refundCounter,
        in UInt256 blobFee,
        in UInt256 maxCost,
        bool assertReverted)
        where TTracing : struct, IFlag
    {
        if (frameContext.Payer is null)
        {
            WorldState.Restore(txSnapshot);
            return TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction never set a payer");
        }

        // EIP-3529 refunds are netted once at the transaction level, capped at a fifth of the gross gas (uncapped under EIP-3298);
        // per-frame receipts stay gross of them, and the EIP-7623 floor bounds the net charge from below.
        long stateGasCorrection = 0;
        for (int f = 0; f < frameReceipts.Length; f++)
        {
            long correction = frameContext.StateGasCorrectionFor(f);
            if (correction > 0)
            {
                stateGasCorrection += correction;
                TxFrameReceipt corrected = frameReceipts[f];
                ulong reducedState = corrected.StateGasUsed > (ulong)correction ? corrected.StateGasUsed - (ulong)correction : 0;
                frameReceipts[f] = new TxFrameReceipt(corrected.Status, corrected.ExecutionGasUsed, reducedState, corrected.Logs);
            }
        }

        ulong grossGasBeforeCorrection = intrinsicGas + totalFrameGasUsed;
        ulong stateGasCorrectionApplied = (ulong)Math.Max(0, stateGasCorrection);
        ulong grossGas = grossGasBeforeCorrection > stateGasCorrectionApplied ? grossGasBeforeCorrection - stateGasCorrectionApplied : 0;
        Debug.Assert(spec.IsEip3298Enabled || refundCounter >= 0, $"frame-tx settlement invariant violated: negative refund counter ({refundCounter}).");
        ulong gasRefund = RefundHelper.CalculateClaimableRefund(grossGas, (ulong)Math.Max(0, refundCounter), spec);
        if (spec.IsEip3298Enabled && (refundCounter < 0 || gasRefund > grossGas))
        {
            WorldState.Restore(txSnapshot);
            return InvalidStateGas(Logger, $"Frame-tx settlement invariant violated: refund counter ({refundCounter}), claimable refund ({gasRefund}), gross gas ({grossGas}).").Result;
        }
        ulong gasAfterRefund = grossGas - gasRefund;
        ulong blockStateGas = (ulong)Math.Max(0, totalFrameStateGasUsed - stateGasCorrection);
        // EIP-7778: the payer pays the post-refund execution dimension, but the block counts it before the refund once active.
        ulong payerRegularGas = Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas(gasAfterRefund, blockStateGas, floorGas);
        ulong blockRegularGas = spec.IsEip7778Enabled
            ? Eip8037BlockGasInclusionCheck.CalculateBlockExecutionGas(grossGas, blockStateGas, floorGas)
            : payerRegularGas;
        ulong spentGas = payerRegularGas + blockStateGas;
        // Set explicitly like the regular path: the BlockGasUsed and SpentGas getters otherwise fall back to tx.GasLimit,
        // which for a frame tx is the frame-gas sum rather than the gas spent.
        if (!opts.HasFlag(ExecutionOptions.Warmup)) // only the main thread updates the transaction
        {
            tx.BlockGasUsed = blockRegularGas;
            tx.SpentGas = spentGas;
        }
        Address payer = frameContext.Payer;

        // The payer was charged max_cost at approval; refund the remainder, keeping the burned base-fee
        // and blob legs. Both legs are bounded by max_cost, so the subtraction cannot underflow.
        // The tip is bounded by what the escrow holds after the base fees, not by a per-gas cap.
        UInt256 refund = FrameTxFeeBudget.Settle(in maxCost, in tx.MaxPriorityFeePerGas, spentGas, header.BaseFeePerGas, in blobFee,
            out UInt256 baseFeePaid, out UInt256 blobFeePaid, out UInt256 fees);

        if (!frameContext.SkipFeeReservation && !refund.IsZero)
        {
            WorldState.AddToBalance(payer, refund, spec);
        }

        // Fee-collector chains collect the otherwise-burned legs, exactly as PayFees does.
        UInt256 collectedFees = spec.IsEip1559Enabled ? baseFeePaid : UInt256.Zero;
        if (spec.IsEip4844FeeCollectorEnabled)
        {
            collectedFees += blobFeePaid;
        }
        if (spec.FeeCollector is not null && !collectedFees.IsZero)
        {
            WorldState.AddToBalanceAndCreateIfNotExists(spec.FeeCollector, collectedFees, spec);
        }

        // EIP-7928: fee accounting touches the beneficiary regardless of premium, so the credit is
        // unconditional as in PayFees.
        WorldState.AddToBalanceAndCreateIfNotExists(header.GasBeneficiary!, fees, spec);

        if (accessTracker.TransientCreates is not null)
        {
            FinalizeTransientCreates(WorldState, in accessTracker, opts.HasFlag(ExecutionOptions.Commit) && !opts.HasFlag(ExecutionOptions.Restore));
        }

        // EIP-6780: finalize committed frames' self-destructs.
        if (accessTracker.DestroyList.Count > 0)
        {
            bool commitDestroys = opts.HasFlag(ExecutionOptions.Commit) && !opts.HasFlag(ExecutionOptions.Restore);
            bool removeSelfdestructBurn = spec.IsEip8246Enabled;
            Debug.Assert(removeSelfdestructBurn && spec.GasCosts.DestroyRefund == 0,
                "frame-tx self-destruct finalization assumes EIP-8246 (balance kept, no burn log) and a zero post-EIP-3529 destroy refund, so it emits no burn log, adds no refund and needs no canonical ordering");
            foreach (Address toBeDestroyed in accessTracker.DestroyList)
            {
                UInt256 destroyedBalance = removeSelfdestructBurn ? WorldState.GetBalance(toBeDestroyed) : default;
                DestroyAccount(WorldState, toBeDestroyed, in destroyedBalance, commitDestroys, removeSelfdestructBurn);
            }
        }

        // CommitAndRestore asks for both, but a commit clears the journals the snapshot indexes into; the
        // frame path journals the whole transaction, so the restore alone suffices.
        if (opts.HasFlag(ExecutionOptions.Restore))
        {
            WorldState.Restore(txSnapshot);
        }
        else if (opts.HasFlag(ExecutionOptions.Commit))
        {
            WorldState.Commit(spec, _tracerFlags.IsTracingState ? tracer : NullTxTracer.Instance, commitRoots: false);
        }

        if (TTracing.IsActive && tracer.IsTracingFees)
        {
            // Capped at the effective price paid, as in PayFees, so validation-off runs do not over-report.
            tracer.ReportFees(fees, baseFeePaid + blobFeePaid);
        }

        if (TTracing.IsActive && _tracerFlags.IsTracingReceipt)
        {
            frameReceiptTracer?.ReportFrameTxReceipt(payer, frameReceipts);

            GasConsumed gasConsumed = new(spentGas, spentGas, blockRegularGas, blockStateGas, blockRegularGas + blockStateGas, gasRefund);
            if (assertReverted)
            {
                // The failed receipt rebuilds the log set from the frame receipts reported above.
                tracer.MarkAsFailed(Eip8141Constants.EntryPointAddress, in gasConsumed, [], "ASSERT frame reverted");
            }
            else
            {
                // Derive the tx log set from the per-frame receipts rather than maintaining a parallel
                // union, so the two can't diverge: an unrolled batch clears its frames' logs above.
                tracer.MarkAsSuccess(Eip8141Constants.EntryPointAddress, in gasConsumed, [], TxFrameReceipt.ConcatLogs(frameReceipts));
            }
        }

        return TransactionResult.Ok;
    }

    /// <summary>Simulates a frame transaction's validation prefix against read-only head state for mempool
    /// admission, resolving the payer under the <c>MAX_VERIFY_GAS</c> bound.</summary>
    /// <remarks>Nonce equality is deliberately not required: only a deploy frame reads the account nonce, which it requires
    /// to be zero together with the transaction nonce.</remarks>
    private TransactionResult SimulateFrameValidationPrefix(Transaction tx, ITxTracer tracer, ExecutionOptions opts, BlockHeader header, IReleaseSpec spec)
    {
        Address sender = tx.SenderAddress!;
        Snapshot txSnapshot = WorldState.TakeSnapshot();
        try
        {
            using StackAccessTracker accessTracker = new(_tracerFlags.IsTracingAccess);
            IFrameTxPrefixTracer? prefixTracer = tracer as IFrameTxPrefixTracer;
            ulong maxVerifyGas = prefixTracer?.MaxVerifyGas ?? Eip8141Constants.MaxVerifyGas;
            TransactionResult prepared = PrepareValidationPrefixSimulation(
                tx, opts, header, spec, maxVerifyGas, in accessTracker,
                out FrameTxContext frameContext, out UInt256 effectiveGasPrice, out ulong verifyGasUsed);
            if (!prepared)
            {
                return prepared;
            }

            TxFrame[] frames = tx.Frames!;
            for (int i = 0; i < frames.Length; i++)
            {
                TxFrame frame = frames[i];
                bool isDeployFrame = OpensDeployPrefix(frames, i);

                // EIP-8141 § Validation Prefix: the shortest prefix that sets a payer, so a non-VERIFY frame
                // ends it. The proof frames, which lead it, and an opening deploy frame are the only others it admits.
                if (!isDeployFrame && frame.Mode != FrameMode.Verify && !frame.IsProof)
                {
                    break;
                }

                // EIP-8141 forbids the atomic-batch flag on any validation-prefix frame.
                if (frame.IsAtomicBatch)
                {
                    return TransactionResult.ErrorType.MalformedTransaction.WithDetail("atomic batch flag in validation prefix");
                }

                if (isDeployFrame && WorldState.IsContract(sender))
                {
                    return TransactionResult.ErrorType.MalformedTransaction.WithDetail("deploy frame targets an already-deployed tx.sender");
                }

                if (isDeployFrame && tx.Nonce != 0)
                {
                    return TransactionResult.ErrorType.MalformedTransaction.WithDetail("deploy frame requires a zero transaction nonce");
                }

                if (isDeployFrame && WorldState.GetNonce(sender) != 0)
                {
                    return TransactionResult.ErrorType.MalformedTransaction.WithDetail("deploy frame requires a zero tx.sender account nonce");
                }

                frameContext.CurrentFrameIndex = i;

                // The pool evaluated a protocol verifier's claim directly, gas included, so only its charge is left.
                if (frame.IsProof && opts.HasFlag(ExecutionOptions.FrameProofsPreVerified) && Eip8141Constants.IsProtocolVerifier(frame.Target ?? sender))
                {
                    if (frame.ExecutionGasLimit > maxVerifyGas - verifyGasUsed)
                    {
                        return TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction validation prefix exceeds MAX_VERIFY_GAS");
                    }

                    verifyGasUsed += frame.ExecutionGasLimit;
                    frameContext.MarkFrameSucceeded(i);
                    frameContext.RecordFrameReceipt(i, frame.ExecutionGasLimit, 0);
                    continue;
                }

                TxFrame boundedFrame = CapFrameGas(frame, maxVerifyGas - verifyGasUsed, out bool capped);

                Address resolvedTarget = frame.Target ?? sender;
                Address caller = Eip8141Constants.EntryPointAddress;

                VirtualMachine.SetTxExecutionContext(new TxExecutionContext(
                    caller, _codeInfoRepository, tx.BlobVersionedHashes, in effectiveGasPrice, frameContext)
                {
                    SuppressLogs = ShouldSuppressLogs(opts, tracer),
                    MaterializeLogMemory = _tracerFlags.IsTracingInstructions || _tracerFlags.IsTracingMemory,
                    IsPureContext = frame.IsProof
                });

                // The deploy-frame carve-outs are scoped to one frame and everything it calls, which the
                // tracer cannot see from opcodes alone.
                prefixTracer?.StartPrefixFrame(frame, isDeployFrame, resolvedTarget);

                // A deploy frame runs in DEFAULT mode, so unlike a VERIFY or PROOF frame it may write state.
                TransactionSubstate substate = ExecuteFrame<OnFlag>(boundedFrame, resolvedTarget, caller, frameContext, in accessTracker, spec, tracer, out ulong frameGasUsed, out long frameStateGas);
                // Discarded once the frame has run, as the main loop does.
                WorldState.ResetTransient();

                verifyGasUsed += frameGasUsed - (ulong)frameStateGas;

                if (substate.ShouldRevert || substate.IsError)
                {
                    // Only a capped frame that ran out of gas proves the prefix exceeds MAX_VERIFY_GAS;
                    // an explicit revert is a within-budget rejection.
                    return capped && !substate.ShouldRevert
                        ? TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction validation prefix exceeds MAX_VERIFY_GAS")
                        : TransactionResult.ErrorType.MalformedTransaction.WithDetail(frame.IsProof ? FrameTxValidation.ProofClaimDoesNotHold : "validation prefix frame reverted");
                }

                frameContext.MarkFrameSucceeded(i);
                // As full execution records it, so a later prefix frame reading gas_used through FRAMEPARAM sees
                // the same value — except behind a capped frame, whose run had the smaller allowance.
                frameContext.RecordFrameReceipt(i, frameGasUsed - (ulong)frameStateGas, (ulong)frameStateGas);

                // A deploy frame that leaves tx.sender codeless would have the VERIFY frames behind it
                // validate against default code instead of the account being deployed.
                if (isDeployFrame && !WorldState.IsContract(sender))
                {
                    return TransactionResult.ErrorType.MalformedTransaction.WithDetail("deploy frame installed no code at tx.sender");
                }

                // Simulation stops at the first payer, once its frame has completed successfully.
                if (frameContext.Payer is not null)
                {
                    if (tracer is IFrameTxReceiptTracer receiptTracer)
                    {
                        receiptTracer.ReportFrameTxReceipt(frameContext.Payer, []);
                    }

                    return TransactionResult.Ok;
                }
            }

            return TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction validation prefix never set a payer");
        }
        finally
        {
            WorldState.Restore(txSnapshot);
        }
    }

    /// <summary>Validates a prefix simulation's transaction-level preconditions and builds its context.</summary>
    private TransactionResult PrepareValidationPrefixSimulation(
        Transaction tx,
        ExecutionOptions opts,
        BlockHeader header,
        IReleaseSpec spec,
        ulong maxVerifyGas,
        in StackAccessTracker accessTracker,
        out FrameTxContext frameContext,
        out UInt256 effectiveGasPrice,
        out ulong verifyGasUsed)
    {
        frameContext = null!;
        effectiveGasPrice = default;
        verifyGasUsed = 0;

        Address sender = tx.SenderAddress!;

        // A bound this simulation rolls back, not an escrow: shared with the admission gate so both judge the
        // same number. It is max_fee, as the base fees at inclusion are unknown here.
        if (!FrameTxValidation.TryCalculateMaxCost(tx, spec, out UInt256 maxCost))
        {
            return TransactionResult.ErrorType.MalformedTransaction.WithDetail("frame transaction maximum cost cannot be priced");
        }

        effectiveGasPrice = CalculateEffectiveGasPrice(tx, spec.IsEip1559Enabled, header.BaseFeePerGas, out _);
        frameContext = new FrameTxContext(
            sender, tx.Nonce, tx.Frames!, tx, sigHash: null,
            in maxCost, in tx.MaxPriorityFeePerGas,
            WorldState.GetNonce(sender),
            tx.NonceKeys);

        if (spec.UseHotAndColdStorage)
        {
            if (spec.AddCoinbaseToTxAccessList) accessTracker.WarmUp(header.GasBeneficiary!);
            accessTracker.WarmUp(sender);
        }

        return TransactionResult.Ok;
    }

    /// <summary>Whether frame <paramref name="i"/> is a <c>deploy</c> frame opening the validation prefix.</summary>
    /// <remarks>Positional, as RecognizedPrefixLength reaches a deploy frame only past the optional protocol verifier frames.
    /// Spells the same prologue rule as <see cref="FrameTxValidation.ApprovalSearchStart"/>; a grammar change touches both.</remarks>
    private static bool OpensDeployPrefix(TxFrame[] frames, int i) =>
        i == FrameTxValidation.ProtocolVerifierFrameCount(frames)
        && i + 1 < frames.Length
        && FrameTxValidation.IsDeployFrame(frames[i])
        && frames[i + 1].Mode == FrameMode.Verify;

    private TransactionSubstate ExecuteFrame<TTracing>(TxFrame frame, Address resolvedTarget, Address caller, FrameTxContext frameContext, in StackAccessTracker accessTracker, IReleaseSpec spec, ITxTracer tracer, out ulong gasUsed, out long stateGasUsed)
        where TTracing : struct, IFlag
    {
        stateGasUsed = 0;
        if (frame.IsProof)
        {
            return ExecuteProofFrame<TTracing>(frame, resolvedTarget, frameContext, spec, tracer, out gasUsed);
        }

        UInt256 value = frame.Value;
        bool isTracingInstructions = TTracing.IsActive && _tracerFlags.IsTracingInstructions;

        // create_evm_from_frame: the frame pays its target's access out of its own gas limit before the
        // balance check and before dispatch, resolving the target's code being what dispatch is. The charge
        // is therefore uniform across contract code, delegated code and the default code. Precompiles are
        // checked explicitly because EIP-2929 pre-warms them without the shared tracker holding them.
        ulong entryExecution = spec.UseHotAndColdStorage
            ? (accessTracker.IsCold(resolvedTarget) && !accessTracker.IsPrewarmedPrecompile(resolvedTarget, spec)
                ? TGasPolicy.GetColdAccountAccessCost(spec)
                : Eip8038Constants.WarmAccess)
            : 0;
        // Checked before the balance and deadness queries below, which are themselves recorded reads: a frame
        // that cannot afford its target's access must leave the target untouched, as the CALL path does.
        if (entryExecution > frame.ExecutionGasLimit)
        {
            gasUsed = frame.ExecutionGasLimit;
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        // The charge prices reading the target's account, so the read is recorded even where the frame
        // fails before dispatch would have read the code: EIP-7928 does not unwind a reverted frame's reads.
        WorldState.AddAccountRead(resolvedTarget);

        // As with an ordinary CALL, a caller unable to fund the value transfer reverts the frame,
        // consuming the gas charged so far.
        if (!value.IsZero && WorldState.GetBalance(caller) < value)
        {
            gasUsed = entryExecution;
            return new TransactionSubstate(EvmExceptionType.Revert, isTracingInstructions);
        }

        // EIP-8141: a precompile dispatches in every mode and a protocol verifier halts in every mode, leaving default
        // code to a VERIFY frame's other codeless targets. The repository decides what is a precompile, being what dispatches the frame.
        if (frame.Mode == FrameMode.Verify
            && !Eip8141Constants.IsProtocolVerifier(resolvedTarget)
            && _codeInfoRepository.GetPrecompile(resolvedTarget, spec) is null
            && RunsDefaultCode(resolvedTarget, spec, out _, out bool isKeyed))
        {
            TransactionSubstate defaultCode = ExecuteDefaultVerifyCode(frame, resolvedTarget, frameContext, spec, in accessTracker, isKeyed, isTracingInstructions, entryExecution, out gasUsed, out stateGasUsed);
            // The entry charge warms the target on this path too; a failing default-code frame is a failing
            // VERIFY frame, which invalidates the transaction, so there is nothing to unwind.
            if (spec.UseHotAndColdStorage && !defaultCode.IsError && !defaultCode.ShouldRevert)
            {
                accessTracker.WarmUp(resolvedTarget);
            }

            return defaultCode;
        }

        // No pre-EIP-8037 form: EIP-8141 is only composed onto specs carrying it.
        long entryState = spec.IsEip8037Enabled && !value.IsZero && WorldState.IsDeadAccount(resolvedTarget)
            ? TGasPolicy.GetNewAccountStateCost()
            : 0;
        TGasPolicy frameGas = TGasPolicy.FromFrameLimits(frame.ExecutionGasLimit, frame.StateGasLimit);
        if (!TGasPolicy.TryConsumeStateAndExecutionGas(ref frameGas, entryState, entryExecution))
        {
            gasUsed = frame.ExecutionGasLimit;
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        if (spec.IsEip7851Enabled && spec.IsEip8141Enabled
            && frame.Mode == FrameMode.Sender
            && resolvedTarget == frameContext.Sender
            && GetDefaultSenderOperation(frame.Data.Span, spec) is byte selector
            && _codeInfoRepository.GetPrecompile(resolvedTarget, spec) is null
            && RunsDefaultCode(resolvedTarget, spec, out bool senderIsDelegated, out bool senderIsKeyed))
        {
            return selector switch
            {
                Eip8141Constants.SetDelegateSelector => ExecuteDefaultSetDelegate(frame, resolvedTarget, frameContext, spec, frameGas, in accessTracker, senderIsDelegated, senderIsKeyed, isTracingInstructions, out gasUsed, out stateGasUsed),
                Eip8141Constants.VouchSelector => ExecuteDefaultVouch(frame, resolvedTarget, frameContext, spec, frameGas, in accessTracker, senderIsKeyed, isTracingInstructions, out gasUsed, out stateGasUsed),
                _ => ExecuteDefaultSetKey<TTracing>(frame, resolvedTarget, caller, frameContext, spec, frameGas, in accessTracker, senderIsDelegated, senderIsKeyed, tracer, isTracingInstructions, out gasUsed, out stateGasUsed),
            };
        }

        CodeInfo codeInfo = ProtocolVerifiers.IsActive(resolvedTarget, spec)
            ? ProtocolVerifiers.GetHaltingCode(resolvedTarget, WorldState, out Address? delegation)
            : _codeInfoRepository.GetCachedCodeInfo(resolvedTarget, followDelegation: false, spec, out delegation);
        if (delegation == Eip8141Constants.DefaultAccountAddress && Eip8141Constants.IsDelegatedToDefaultAccount(codeInfo.CodeSpan))
        {
            codeInfo = CodeInfo.Empty;
            delegation = null;
        }
        else if (delegation is null && codeInfo.IsEmpty && TTracing.IsActive)
        {
            (tracer as IFrameTxReceiptTracer)?.ReportFrameCodelessTarget();
        }

        if (delegation is not null)
        {
            // resolve_delegated_code_address: the target counts as accessed by now, so a self-designation is warm.
            if (spec.UseHotAndColdStorage)
            {
                ulong delegationAccess = delegation != resolvedTarget && accessTracker.IsCold(delegation) && !accessTracker.IsPrewarmedPrecompile(delegation, spec)
                    ? TGasPolicy.GetColdAccountAccessCost(spec)
                    : Eip8038Constants.WarmAccess;
                if (!TGasPolicy.TryConsume(ref frameGas, delegationAccess))
                {
                    gasUsed = frame.ExecutionGasLimit;
                    return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
                }
            }

            // Read only once the access is paid for.
            WorldState.AddAccountRead(delegation);
            codeInfo = _codeInfoRepository.GetDelegatedCodeInfo(delegation, spec);
        }

        return ExecuteFrameCode<TTracing>(frame, codeInfo, resolvedTarget, delegation, caller, in value, frameGas, in accessTracker, spec, tracer, isTracingInstructions, out gasUsed, out stateGasUsed);
    }

    /// <summary>Runs <paramref name="codeInfo"/> as the code of <paramref name="resolvedTarget"/> on the gas left after the frame's
    /// entry charges, under its own snapshot of the state and of the access sets, both undone if the frame fails.</summary>
    private TransactionSubstate ExecuteFrameCode<TTracing>(TxFrame frame, CodeInfo codeInfo, Address resolvedTarget, Address? delegation, Address caller,
        scoped in UInt256 value, TGasPolicy frameGas, scoped in StackAccessTracker accessTracker, IReleaseSpec spec, ITxTracer tracer, bool isTracingInstructions,
        out ulong gasUsed, out long stateGasUsed)
        where TTracing : struct, IFlag
    {
        ReadOnlyMemory<byte> inputData = frame.Data;
        // A guest whose memory is swizzled takes call input laid out the same way (see EvmPooledMemory.LoadInputAfterGas).
        if (EvmPooledMemory.IsSwizzled && !inputData.IsEmpty) inputData = SwizzledMemory.FromNatural(inputData.Span);

        // VmState.Dispose releases its environment only below the top level, so this one is caller-owned;
        // declared before the VmState so it returns to the pool after it.
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(
            codeInfo: codeInfo,
            executingAccount: resolvedTarget,
            caller: caller,
            codeSource: resolvedTarget,
            callDepth: 0,
            value: in value,
            inputData: in inputData);

        Snapshot snapshot = WorldState.TakeSnapshot();
        if (!value.IsZero)
        {
            // The VM credits the executing account; the caller-side debit is the processor's job.
            WorldState.SubtractFromBalance(caller, in value, spec);
        }

        // EIP-8141: a reverting frame also reverts its warm/cold touches, so snapshot before warming.
        StackAccessTracker frameTracker = accessTracker;
        frameTracker.TakeSnapshot();
        if (spec.UseHotAndColdStorage)
        {
            frameTracker.WarmUp(resolvedTarget);
            if (delegation is not null) frameTracker.WarmUp(delegation);
        }

        using VmState<TGasPolicy> state = VmState<TGasPolicy>.RentTopLevel(
            frameGas,
            frame.IsStatic ? ExecutionType.STATICCALL : ExecutionType.TRANSACTION,
            env,
            in frameTracker,
            in snapshot,
            isStatic: frame.IsStatic);

        state.MarkTopLevelStackEphemeral(VirtualMachine);
        // Selected explicitly: the parameterless ExecuteTransaction overload hard-codes OffFlag.
        // DispatchFlags folds the tracing arm out of the zkEVM guest, which compiles no tracing dispatch.
        TransactionSubstate substate = !DispatchFlags.Tracing(isTracingInstructions)
            ? VirtualMachine.ExecuteTransaction(state, WorldState, tracer)
            : VirtualMachine.ExecuteTransaction<OnFlag>(state, WorldState, tracer);

        long stateReservoirSeed = frame.StateGasLimit > long.MaxValue ? long.MaxValue : (long)frame.StateGasLimit;
        if (substate.IsError || substate.ShouldRevert)
        {
            TGasPolicy.ResetForHalt(ref state.Gas, stateReservoirSeed, 0);
        }

        ulong combinedLimit = frame.ExecutionGasLimit.SaturatingAdd(frame.StateGasLimit);
        gasUsed = substate.IsError
            ? combinedLimit - (ulong)Math.Max(0, TGasPolicy.GetStateReservoir(in state.Gas))
            : TGasPolicy.GetPreRefundGas(in state.Gas, combinedLimit);
        stateGasUsed = Math.Max(0, TGasPolicy.GetStateGasUsed(in state.Gas));

        if (substate.ShouldRevert || substate.IsError)
        {
            WorldState.Restore(snapshot);
            // The machine re-applies the EIP-161 RIPEMD touch over its own rollback; this restore
            // rewinds past that, so it has to be re-applied here too.
            VirtualMachineStatics.RestoreRipemdTouch(WorldState, spec, substate.ShouldRestoreRipemdTouch);
            frameTracker.Restore();
        }

        return substate;
    }

    /// <summary>EIP-8141 proof frame: evaluates a protocol verifier natively, or calls a contract verifier in the pure
    /// context, on the input <c>key || msg || proof</c>, the canonical signature hash standing in for a zero <c>msg</c>.</summary>
    /// <remarks>The claim holds iff the evaluation or the call succeeds. The frame runs under its own EIP-2929 access sets holding
    /// only the precompiles and the protocol verifiers, so a contract verifier is charged cold and warms nothing for later frames.
    /// A precompile is no verifier: it does not take <c>key || msg || proof</c>, and some succeed on any input.</remarks>
    /// <param name="gasUsed">Always the frame's full <see cref="TxFrame.ExecutionGasLimit"/>.</param>
    private TransactionSubstate ExecuteProofFrame<TTracing>(TxFrame frame, Address verifier, FrameTxContext frameContext, IReleaseSpec spec, ITxTracer tracer, out ulong gasUsed)
        where TTracing : struct, IFlag
    {
        gasUsed = frame.ExecutionGasLimit;
        bool isTracingInstructions = TTracing.IsActive && _tracerFlags.IsTracingInstructions;

        bool isProtocolVerifier = Eip8141Constants.IsProtocolVerifier(verifier);
        bool isPrecompile = !isProtocolVerifier && spec.IsPrecompile(verifier);
        ulong entryExecution = spec.UseHotAndColdStorage
            ? isProtocolVerifier || isPrecompile ? Eip8038Constants.WarmAccess : TGasPolicy.GetColdAccountAccessCost(spec)
            : 0;
        TGasPolicy gas = TGasPolicy.FromFrameLimits(frame.ExecutionGasLimit, 0);
        if (!TGasPolicy.TryConsume(ref gas, entryExecution))
        {
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        if (isProtocolVerifier)
        {
            return EvaluateProtocolVerifier(frame, verifier, frameContext, spec, entryExecution, isTracingInstructions, TTracing.IsActive);
        }

        if (isPrecompile)
        {
            return new TransactionSubstate(EvmExceptionType.PrecompileFailure, isTracingInstructions);
        }

        WorldState.AddAccountRead(verifier);
        if (!WorldState.IsContract(verifier))
        {
            return new TransactionSubstate(EvmExceptionType.Revert, isTracingInstructions);
        }

        CodeInfo codeInfo = _codeInfoRepository.GetCachedCodeInfo(verifier, followDelegation: false, spec, out Address? delegation);
        if (delegation is not null)
        {
            return new TransactionSubstate(EvmExceptionType.InvalidCode, isTracingInstructions);
        }

        // The guest's dispatch does not enforce the pure context, so it refuses a contract verifier rather than
        // prove a claim a node would reject.
        if (ZkEvmFlag.IsActive) ThrowContractVerifierUnsupportedInGuest();

        ReadOnlyMemory<byte> inputData = ResolveClaimInput(frame, frameContext);
        if (EvmPooledMemory.IsSwizzled) inputData = SwizzledMemory.FromNatural(inputData.Span);

        using ExecutionEnvironment env = ExecutionEnvironment.Rent(
            codeInfo: codeInfo,
            executingAccount: verifier,
            caller: Eip8141Constants.EntryPointAddress,
            codeSource: verifier,
            callDepth: 0,
            value: in UInt256.Zero,
            inputData: in inputData);

        using StackAccessTracker accessTracker = new(TTracing.IsActive && _tracerFlags.IsTracingAccess);
        Snapshot snapshot = WorldState.TakeSnapshot();
        if (spec.UseHotAndColdStorage) accessTracker.WarmUp(verifier);

        using VmState<TGasPolicy> state = VmState<TGasPolicy>.RentTopLevel(
            gas,
            ExecutionType.STATICCALL,
            env,
            in accessTracker,
            in snapshot,
            isStatic: true);

        TransactionSubstate substate = !DispatchFlags.Tracing(isTracingInstructions)
            ? VirtualMachine.ExecuteTransaction(state, WorldState, tracer)
            : VirtualMachine.ExecuteTransaction<OnFlag>(state, WorldState, tracer);

        if (substate.ShouldRevert || substate.IsError)
        {
            WorldState.Restore(snapshot);
            VirtualMachineStatics.RestoreRipemdTouch(WorldState, spec, substate.ShouldRestoreRipemdTouch);
        }
        else if (frameContext.SkipFeeReservation)
        {
            tracer.GetTracer<IContractProofTracer>()?.ReportContractProof(frameContext.CurrentFrameIndex,
                TGasPolicy.GetPreRefundGas(in state.Gas, frame.ExecutionGasLimit));
        }

        return substate;
    }

    /// <summary>Evaluates a protocol verifier natively: its claim holds iff the frame's gas covers the verifier's cost after
    /// <paramref name="entryExecution"/> and the verifier accepts the proof.</summary>
    /// <remarks>Reads no state, so the verifier enters no EIP-7928 block access list. One that rejects its input fails apart from
    /// running out of gas, which a simulation must tell from a frame that cannot afford its verifier.</remarks>
    private TransactionSubstate EvaluateProtocolVerifier(TxFrame frame, Address verifier, FrameTxContext frameContext, IReleaseSpec spec,
        ulong entryExecution, bool isTracingInstructions, bool isTracing)
    {
        // Resolved through the repository, which registers the verifiers' native evaluation.
        if (_codeInfoRepository.GetPrecompile(verifier, spec) is not IProtocolVerifier protocolVerifier)
        {
            return new TransactionSubstate(EvmExceptionType.PrecompileFailure, isTracingInstructions);
        }

        // Its gas does not depend on msg, so the unresolved data prices it.
        if (entryExecution + protocolVerifier.BaseGasCost(spec) + protocolVerifier.DataGasCost(frame.Data, spec) > frame.ExecutionGasLimit)
        {
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        ReadOnlySpan<byte> key = frame.GetProofKey();
        ReadOnlySpan<byte> msg = frame.GetProofMsg();
        if (frame.ProvesSigHash) msg = frameContext.SigHash40[..msg.Length];

        // A signer recovered ahead of execution, never in the guest, settles the secp256k1 verifier without running it.
        if (!ZkEvmFlag.IsActive && !isTracing && verifier == Eip8141Constants.Secp256k1VerifierAddress && frame.HasSecp256k1Recovery()
            && key.Length == Hash256.Size && msg.Length == Hash256.Size
            && frame.TryGetSecp256k1Recovery(new ValueHash256(msg), out Address? signer))
        {
            return key[(Hash256.Size - Address.Size)..].SequenceEqual(signer.Bytes)
                   && key[..(Hash256.Size - Address.Size)].IndexOfAnyExcept((byte)0) < 0
                ? DefaultCodeSuccess()
                : new TransactionSubstate(EvmExceptionType.PrecompileFailure, isTracingInstructions);
        }

        return protocolVerifier.Verify(key, msg, frame.Proof.Span, in frame.ProofDigest.ValueHash256, spec)
            ? DefaultCodeSuccess()
            : new TransactionSubstate(EvmExceptionType.PrecompileFailure, isTracingInstructions);
    }

    /// <summary>A proof frame's resolved claim followed by its proof, the calldata of its verifier.</summary>
    private static ReadOnlyMemory<byte> ResolveClaimInput(TxFrame frame, FrameTxContext frameContext)
    {
        if (!frame.ProvesSigHash) return frame.Data;

        byte[] input = frame.Data.ToArray();
        frame.ResolveClaim(frameContext.SigHash40, input);
        return input;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowContractVerifierUnsupportedInGuest() =>
        throw new NotSupportedException("EIP-8141 proof frames with a contract verifier are not supported in the zkEVM guest.");

    /// <summary>
    /// EIP-8141 default code of a <c>VERIFY</c> frame: require empty data and that the transaction proves the target's account key,
    /// then APPROVE.
    /// </summary>
    /// <remarks>Every claim holds by the time a non-proof frame runs, so the claim is only looked up, as <c>HASCLAIM</c> does.
    /// The approval runs the same guards as the <c>APPROVE</c> opcode.</remarks>
    /// <param name="entryExecution">
    /// Execution gas the frame already owes for its target's access, charged before dispatch and known to
    /// fit within <see cref="TxFrame.ExecutionGasLimit"/>.
    /// </param>
    /// <param name="isKeyed">Whether the target is a keyed account, whose key the default code reads from its storage.</param>
    private TransactionSubstate ExecuteDefaultVerifyCode(TxFrame frame, Address resolvedTarget, FrameTxContext frameContext, IReleaseSpec spec, in StackAccessTracker accessTracker, bool isKeyed, bool isTracingInstructions, ulong entryExecution, out ulong gasUsed, out long stateGasUsed)
    {
        gasUsed = entryExecution;
        stateGasUsed = 0;

        FrameFlags allowedScope = frame.AllowedApproveScope;
        if (allowedScope == 0 || !frame.Data.IsEmpty)
        {
            return new TransactionSubstate(EvmExceptionType.Revert, isTracingInstructions);
        }

        TGasPolicy keyGas = TGasPolicy.FromULong(frame.ExecutionGasLimit - entryExecution);
        EvmExceptionType keyOutcome = ProvesAccountKey(resolvedTarget, isKeyed, frameContext, ref keyGas, in accessTracker, spec);
        if (keyOutcome == EvmExceptionType.OutOfGas)
        {
            gasUsed = frame.ExecutionGasLimit;
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        gasUsed = frame.ExecutionGasLimit - TGasPolicy.GetRemainingGas(in keyGas);
        if (keyOutcome != EvmExceptionType.None)
        {
            return new TransactionSubstate(EvmExceptionType.Revert, isTracingInstructions);
        }

        FrameApprovalOutcome outcome = frameContext.PlanApproval(allowedScope, resolvedTarget, WorldState, out FrameApprovalPlan plan);
        if (outcome != FrameApprovalOutcome.Approved)
        {
            if (outcome == FrameApprovalOutcome.Rejected)
            {
                return new TransactionSubstate(EvmExceptionType.Revert, isTracingInstructions);
            }

            gasUsed = frame.ExecutionGasLimit;
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        // The declared limit still is state_gas_left: default code writes no state before the approval, so
        // it never draws on the state dimension. A state charge added ahead of this would silently undercharge.
        long nonceStateGas = frameContext.NonceStateGas<TGasPolicy>(in plan, WorldState);
        if ((ulong)nonceStateGas > frame.StateGasLimit)
        {
            gasUsed = frame.ExecutionGasLimit;
            return new TransactionSubstate(EvmExceptionType.OutOfGas, isTracingInstructions);
        }

        stateGasUsed = nonceStateGas;
        gasUsed += (ulong)nonceStateGas;

        frameContext.ApplyApproval(in plan, resolvedTarget, WorldState, spec, in accessTracker);
        return DefaultCodeSuccess();
    }

    /// <summary><c>proves_key(tx, *account_key(account))</c>: whether the transaction proves the key of <paramref name="account"/>.</summary>
    /// <remarks>A keyed account's key is read from its storage, each word charged from <paramref name="gas"/> as an <c>SLOAD</c>
    /// executed by the account. Any other account's key is its address under <c>SECP256K1_VERIFIER</c>.</remarks>
    /// <returns><see cref="EvmExceptionType.None"/> if the key is proven, <see cref="EvmExceptionType.OutOfGas"/> if a read cannot be
    /// paid for, otherwise <see cref="EvmExceptionType.Revert"/>.</returns>
    [SkipLocalsInit]
    private EvmExceptionType ProvesAccountKey(Address account, bool isKeyed, FrameTxContext frameContext, ref TGasPolicy gas, in StackAccessTracker accessTracker, IReleaseSpec spec)
    {
        if (!isKeyed)
        {
            Span<byte> addressKey = stackalloc byte[ValueHash256.MemorySize];
            addressKey.Clear();
            account.Bytes.CopyTo(addressKey[(ValueHash256.MemorySize - Address.Size)..]);
            return frameContext.ProvesKey(Eip8141Constants.Secp256k1VerifierAddress, addressKey) ? EvmExceptionType.None : EvmExceptionType.Revert;
        }

        Span<byte> stored = stackalloc byte[Eip8141Constants.AccountKeyMaxWords * ValueHash256.MemorySize];
        if (!TryLoadKeyWord(account, 0, stored, ref gas, in accessTracker, spec) || !TryLoadKeyWord(account, 1, stored, ref gas, in accessTracker, spec))
        {
            return EvmExceptionType.OutOfGas;
        }

        int keyLength = stored[Address.Size];
        if (keyLength is < Eip8141Constants.MinAccountKeyLength or > Eip8141Constants.MaxAccountKeyLength)
        {
            return EvmExceptionType.Revert;
        }

        if (keyLength > Eip8141Constants.MaxTwoWordAccountKeyLength && !TryLoadKeyWord(account, 2, stored, ref gas, in accessTracker, spec))
        {
            return EvmExceptionType.OutOfGas;
        }

        return frameContext.ProvesKey(new Address(stored[..Address.Size]), stored.Slice(Address.Size + 1, keyLength))
            ? EvmExceptionType.None
            : EvmExceptionType.Revert;
    }

    private bool TryLoadKeyWord(Address account, int index, Span<byte> stored, ref TGasPolicy gas, in StackAccessTracker accessTracker, IReleaseSpec spec)
    {
        StorageCell cell = new(account, Eip8141Constants.KeySlot + (UInt256)(ulong)index);
        if (!TGasPolicy.TryConsumeStorageAccessGas(ref gas, in accessTracker, in cell, StorageAccessType.SLOAD, spec)
            || VirtualMachine.TxExecutionContext.BalDataMeter?.TryMeterStorageKey(in cell) == false)
        {
            return false;
        }

        WorldState.Get(in cell, out UInt256 word);
        word.ToBigEndian(stored.Slice(index * ValueHash256.MemorySize, ValueHash256.MemorySize));
        return true;
    }

    /// <summary>Whether a frame targeting <paramref name="account"/> runs the default code: the account has no code, or is a keyed
    /// account, holding the EIP-7851 ECDSA-disabled delegation to <see cref="Eip8141Constants.DefaultAccountAddress"/>.</summary>
    /// <remarks>An EIP-7702 delegation <c>0xef0100 || DEFAULT_ACCOUNT</c> does not run the default code: the frame follows it as
    /// an ordinary delegation to an address without code.</remarks>
    /// <param name="isDelegated">Whether the account holds the keyed delegation rather than no code.</param>
    /// <param name="isKeyed">Whether the account is a keyed account.</param>
    private bool RunsDefaultCode(Address account, IReleaseSpec spec, out bool isDelegated, out bool isKeyed)
    {
        if (!WorldState.IsContract(account))
        {
            isDelegated = false;
            isKeyed = false;
            return true;
        }

        ReadOnlySpan<byte> code = _codeInfoRepository.GetCachedCodeInfoNoDelegation(account, spec).CodeSpan;
        isKeyed = spec.IsEip7851Enabled && Eip8141Constants.IsDelegatedToDefaultAccount(code);
        isDelegated = isKeyed;
        return isKeyed;
    }

    /// <summary>The selector of the set-delegate, set-key or vouch operation that <paramref name="data"/> opens with, if any.</summary>
    /// <remarks>The vouch operation is answered only where EIP-8565 vouch storage exists.</remarks>
    private static byte? GetDefaultSenderOperation(ReadOnlySpan<byte> data, IReleaseSpec spec)
    {
        if (data.IsEmpty) return null;
        byte selector = data[0];
        return selector is Eip8141Constants.SetDelegateSelector or Eip8141Constants.SetKeySelector
            || (selector == Eip8141Constants.VouchSelector && spec.IsEip8565Enabled)
            ? selector
            : null;
    }

    /// <summary>
    /// EIP-8141 vouch operation of the default code: sets the EIP-8565 vouch storage of the sender at <c>key</c> to <c>value</c>,
    /// as the <c>VOUCH</c> instruction executed by the sender would.
    /// </summary>
    /// <remarks>
    /// Reverts when the data is not <c>VOUCH_SELECTOR || key || value</c> or the transaction does not prove the sender's key. A charge
    /// <c>gas_left</c> cannot cover halts exceptionally, including one for reading the key of a keyed account. A zero value clears
    /// the vouch. The write goes through the frame's access tracker, so it lasts to the end of the transaction and is undone with
    /// the frame's atomic batch.
    /// </remarks>
    /// <param name="frameGas">The frame's gas, its entry charges already taken.</param>
    /// <param name="isKeyed">Whether the sender is a keyed account.</param>
    private TransactionSubstate ExecuteDefaultVouch(TxFrame frame, Address sender, FrameTxContext frameContext, IReleaseSpec spec, TGasPolicy frameGas, in StackAccessTracker accessTracker, bool isKeyed, bool isTracingInstructions, out ulong gasUsed, out long stateGasUsed)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        const int keyOffset = 1;
        const int valueOffset = keyOffset + ValueHash256.MemorySize;
        StackAccessTracker frameTracker = accessTracker;
        frameTracker.TakeSnapshot();

        EvmExceptionType outcome = data.Length != Eip8141Constants.VouchDataLength
            ? EvmExceptionType.Revert
            : ProvesAccountKey(sender, isKeyed, frameContext, ref frameGas, in frameTracker, spec);
        if (outcome == EvmExceptionType.None && !TGasPolicy.TryConsume(ref frameGas, Eip8565Constants.VouchGasCost))
        {
            outcome = EvmExceptionType.OutOfGas;
        }

        if (outcome == EvmExceptionType.None)
        {
            UInt256 key = new(data[keyOffset..valueOffset], isBigEndian: true);
            frameTracker.Vouch(sender, in key, data[valueOffset..].ContainsAnyExcept((byte)0));
        }

        return CompleteDefaultOperation(frame, frameGas, outcome, in frameTracker, isTracingInstructions, out gasUsed, out stateGasUsed);
    }

    /// <summary>
    /// EIP-8141 set-delegate operation of the default code: writes the EIP-7851 ECDSA-disabled delegation <c>0xef0101 || delegate</c>
    /// for the sender.
    /// </summary>
    /// <remarks>
    /// Reverts when the data is not <c>SET_DELEGATE_SELECTOR || delegate</c>, the delegate is zero or <c>DEFAULT_ACCOUNT</c>, or the
    /// transaction does not prove the sender's key. A charge its pool cannot cover halts exceptionally, including one for reading
    /// the key of a keyed account. The delegate is not accessed, and the self-transfer of the frame's value changes no balance.
    /// </remarks>
    /// <param name="frameGas">The frame's gas, its entry charges already taken.</param>
    /// <param name="isDelegated">The sender already holds an indicator, which the write replaces without new state, as <c>SETSELFDELEGATE</c> does.</param>
    /// <param name="isKeyed">Whether the sender is a keyed account.</param>
    private TransactionSubstate ExecuteDefaultSetDelegate(TxFrame frame, Address sender, FrameTxContext frameContext, IReleaseSpec spec, TGasPolicy frameGas, in StackAccessTracker accessTracker, bool isDelegated, bool isKeyed, bool isTracingInstructions, out ulong gasUsed, out long stateGasUsed)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        const int addressOffset = Eip8141Constants.SetDelegateDataLength - Address.Size;
        StackAccessTracker frameTracker = accessTracker;
        frameTracker.TakeSnapshot();

        EvmExceptionType outcome = data.Length != Eip8141Constants.SetDelegateDataLength
            || !data[addressOffset..].ContainsAnyExcept((byte)0)
            || data[addressOffset..].SequenceEqual(Eip8141Constants.DefaultAccountAddress.Bytes)
            ? EvmExceptionType.Revert
            : ProvesAccountKey(sender, isKeyed, frameContext, ref frameGas, in frameTracker, spec);
        if (outcome == EvmExceptionType.None && !TryWriteEcdsaDisabledDelegation(ref frameGas, sender, data[addressOffset..], isDelegated, spec))
        {
            outcome = EvmExceptionType.OutOfGas;
        }

        return CompleteDefaultOperation(frame, frameGas, outcome, in frameTracker, isTracingInstructions, out gasUsed, out stateGasUsed);
    }

    /// <summary>
    /// EIP-8141 set-key operation of the default code: stores <c>verifier || len(key) || key</c> at <c>KEY_SLOT</c> and makes the
    /// sender a keyed account if it is not one yet.
    /// </summary>
    /// <remarks>
    /// Reverts when the data is not 53 to 85 bytes, or the transaction does not prove both the sender's key and the new one. A charge
    /// its pool cannot cover halts exceptionally. The first time, it writes <c>0xef0101 || DEFAULT_ACCOUNT</c> with the charges of the
    /// set-delegate operation. The words are then written by <c>SSTORE</c>s the sender executes in increasing slot order, so they take
    /// that instruction's checks, charges, refunds and journaling; the gas of the pushes feeding them is given back up front.
    /// </remarks>
    /// <param name="frameGas">The frame's gas, its entry charges already taken.</param>
    /// <param name="isDelegated">The sender already holds an indicator, which the write replaces without new state.</param>
    /// <param name="isKeyed">Whether the sender is a keyed account, whose key is replaced.</param>
    private TransactionSubstate ExecuteDefaultSetKey<TTracing>(TxFrame frame, Address sender, Address caller, FrameTxContext frameContext, IReleaseSpec spec, TGasPolicy frameGas, in StackAccessTracker accessTracker, bool isDelegated, bool isKeyed, ITxTracer tracer, bool isTracingInstructions, out ulong gasUsed, out long stateGasUsed)
        where TTracing : struct, IFlag
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        const int verifierOffset = 1;
        const int keyOffset = verifierOffset + Address.Size;
        StackAccessTracker frameTracker = accessTracker;
        frameTracker.TakeSnapshot();
        Snapshot snapshot = WorldState.TakeSnapshot();

        EvmExceptionType outcome = data.Length is < Eip8141Constants.SetKeyMinDataLength or > Eip8141Constants.SetKeyMaxDataLength
            ? EvmExceptionType.Revert
            : ProvesAccountKey(sender, isKeyed, frameContext, ref frameGas, in frameTracker, spec);
        if (outcome == EvmExceptionType.None && !frameContext.ProvesKey(new Address(data[verifierOffset..keyOffset]), data[keyOffset..]))
        {
            outcome = EvmExceptionType.Revert;
        }

        if (outcome == EvmExceptionType.None && !isKeyed
            && !TryWriteEcdsaDisabledDelegation(ref frameGas, sender, Eip8141Constants.DefaultAccountAddress.Bytes, isDelegated, spec))
        {
            outcome = EvmExceptionType.OutOfGas;
        }

        if (outcome != EvmExceptionType.None)
        {
            return CompleteDefaultOperation(frame, frameGas, outcome, in frameTracker, isTracingInstructions, out gasUsed, out stateGasUsed);
        }

        CodeInfo keyStore = new(CreateKeyStoreCode(data[verifierOffset..], out ulong pushGas));
        TGasPolicy.UpdateGasUp(ref frameGas, pushGas);
        TransactionSubstate substate = ExecuteFrameCode<TTracing>(frame, keyStore, sender, delegation: null, caller, in UInt256.Zero, frameGas,
            in frameTracker, spec, tracer, isTracingInstructions, out gasUsed, out stateGasUsed);
        if (substate.IsError || substate.ShouldRevert)
        {
            WorldState.Restore(snapshot);
            frameTracker.Restore();
        }

        return substate;
    }

    /// <summary>Code that stores <c>verifier || len(key) || key</c>, right-padded to whole words, at <c>KEY_SLOT</c> onwards,
    /// in increasing slot order.</summary>
    /// <remarks>All <c>PUSH32 word, PUSH32 slot</c> pairs come first, last word deepest, followed by one <c>SSTORE</c> per word.
    /// The up-front push credit is then spent before any store, so the EIP-2200 stipend check of each <c>SSTORE</c> sees no
    /// leftover credit.</remarks>
    /// <param name="verifierAndKey">The set-key data after its selector.</param>
    /// <param name="pushGas">The gas of the pushes, which the operation does not charge.</param>
    private static byte[] CreateKeyStoreCode(ReadOnlySpan<byte> verifierAndKey, out ulong pushGas)
    {
        const int wordSize = ValueHash256.MemorySize;
        const int pushPairLength = 2 * (1 + wordSize);
        int keyLength = verifierAndKey.Length - Address.Size;
        int words = keyLength > Eip8141Constants.MaxTwoWordAccountKeyLength ? Eip8141Constants.AccountKeyMaxWords : Eip8141Constants.AccountKeyMaxWords - 1;

        Span<byte> record = stackalloc byte[words * wordSize];
        record.Clear();
        verifierAndKey[..Address.Size].CopyTo(record);
        record[Address.Size] = (byte)keyLength;
        verifierAndKey[Address.Size..].CopyTo(record[(Address.Size + 1)..]);

        byte[] code = new byte[words * (pushPairLength + 1) + 1];
        for (int i = 0; i < words; i++)
        {
            int word = words - 1 - i;
            Span<byte> pushes = code.AsSpan(i * pushPairLength, pushPairLength);
            pushes[0] = (byte)Instruction.PUSH32;
            record.Slice(word * wordSize, wordSize).CopyTo(pushes[1..]);
            pushes[1 + wordSize] = (byte)Instruction.PUSH32;
            (Eip8141Constants.KeySlot + (UInt256)(ulong)word).ToBigEndian(pushes.Slice(2 + wordSize, wordSize));
        }

        code.AsSpan(words * pushPairLength, words).Fill((byte)Instruction.SSTORE);

        pushGas = (ulong)(2 * words) * GasCostOf.VeryLow;
        return code;
    }

    /// <summary>Charges and writes the EIP-7851 ECDSA-disabled delegation <c>0xef0101 || delegate</c> for <paramref name="sender"/>:
    /// <c>SETSELFDELEGATE_WRITE_GAS</c>, and unless an indicator is replaced, the state gas of the new indicator and, if the sender does
    /// not exist yet, of its account.</summary>
    /// <returns>Whether every charge was covered; nothing is written otherwise.</returns>
    private bool TryWriteEcdsaDisabledDelegation(ref TGasPolicy gas, Address sender, ReadOnlySpan<byte> delegateAddress, bool replacesDelegation, IReleaseSpec spec)
    {
        long stateCost = replacesDelegation ? 0 : TGasPolicy.GetPerAuthBaseStateCost()
            + (WorldState.IsDeadAccount(sender) ? TGasPolicy.GetNewAccountStateCost() : 0);
        if (!TGasPolicy.TryConsume(ref gas, Eip7851Constants.SetSelfDelegateWriteGas)
            || !TGasPolicy.TryConsumeStateGas(ref gas, stateCost)
            // EIP-8279: inert until frame transactions carry a BAL meter.
            || VirtualMachine.TxExecutionContext.BalDataMeter?.TryMeter(Eip8279Constants.DelegationCodeBytes) == false)
        {
            return false;
        }

        WorldState.CreateAccountIfNotExists(sender, UInt256.Zero);
        _codeInfoRepository.InsertCode(WorldState, Eip7851Constants.CreateEcdsaDisabledDelegation(delegateAddress), sender, spec);
        return true;
    }

    /// <summary>Settles a default-code operation that ran natively: on failure its access-set changes are undone, its state gas is
    /// returned, and a halt consumes all its execution gas, as for a VM frame.</summary>
    private static TransactionSubstate CompleteDefaultOperation(TxFrame frame, TGasPolicy frameGas, EvmExceptionType outcome, scoped in StackAccessTracker frameTracker, bool isTracingInstructions, out ulong gasUsed, out long stateGasUsed)
    {
        ulong combinedLimit = frame.ExecutionGasLimit.SaturatingAdd(frame.StateGasLimit);
        if (outcome == EvmExceptionType.None)
        {
            gasUsed = TGasPolicy.GetPreRefundGas(in frameGas, combinedLimit);
            stateGasUsed = Math.Max(0, TGasPolicy.GetStateGasUsed(in frameGas));
            return DefaultCodeSuccess();
        }

        frameTracker.Restore();
        TGasPolicy.ResetForHalt(ref frameGas, frame.StateGasLimit > long.MaxValue ? long.MaxValue : (long)frame.StateGasLimit, 0);
        gasUsed = outcome == EvmExceptionType.Revert ? TGasPolicy.GetPreRefundGas(in frameGas, combinedLimit) : frame.ExecutionGasLimit;
        stateGasUsed = 0;
        return new TransactionSubstate(outcome, isTracingInstructions);
    }

    private static TransactionSubstate DefaultCodeSuccess() =>
        new(ReadOnlyMemory<byte>.Empty, refund: 0, destroyList: null, logs: null, shouldRevert: false);
}

/// <summary>A point in the frame loop a later failure can unwind the transaction to.</summary>
/// <remarks>The six members are only meaningful together: restoring <see cref="Snapshot"/> without
/// <see cref="Journal"/> would leave the frame journal indexing past its truncated end, and unwinding to it
/// would throw. Holding them as one value is what stops the two checkpoints the loop keeps from drifting.
/// The batch's <see cref="StackAccessTracker"/> copy stays outside: it carries its own snapshot/restore pair,
/// and the prefix-end checkpoint has no counterpart to it.</remarks>
/// <param name="Snapshot">World-state snapshot taken at the checkpoint.</param>
/// <param name="Index">Index of the last frame whose effects the checkpoint includes.</param>
/// <param name="Refund">The EIP-3529 refund counter at the checkpoint.</param>
/// <param name="StateGas">Accumulated frame state gas at the checkpoint.</param>
/// <param name="Journal">The frame journal position at the checkpoint.</param>
/// <param name="Destroys">The EIP-6780 destroy-list position at the checkpoint.</param>
file readonly record struct FrameCheckpoint(
    Snapshot Snapshot,
    int Index,
    long Refund,
    long StateGas,
    int Journal,
    int Destroys);

/// <summary>Frame-loop rollback bookkeeping that does not depend on the processor's gas policy.</summary>
file static class FrameTxRollback
{
    /// <summary>Drops the logs and state-gas charge from the receipts of frames over the half-open range
    /// <paramref name="from"/>..<paramref name="to"/>, whose writes a rollback has just discarded.</summary>
    /// <remarks>Status and execution gas stay: those frames ran and are charged for it. Callers pass the
    /// first rolled-back frame and the frame that failed, which keeps its own receipt.</remarks>
    public static void ScrubReceipts(TxFrameReceipt[] frameReceipts, FrameTxContext frameContext, int from, int to)
    {
        for (int s = from; s < to; s++)
        {
            TxFrameReceipt receipt = frameReceipts[s];
            if (receipt.Logs.Length > 0 || receipt.StateGasUsed > 0)
            {
                frameReceipts[s] = new TxFrameReceipt(receipt.Status, receipt.ExecutionGasUsed, 0, []);
                frameContext.ClearFrameStateGasUsed(s);
            }
        }
    }
}
