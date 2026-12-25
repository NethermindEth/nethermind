// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.State;

namespace Nethermind.Blockchain.Tracing;

/// <summary>Finds the lowest gas limit a transaction executes successfully with, against one block context.</summary>
/// <remarks>
/// The search runs the transaction at the highest fundable gas limit first, starts the lower bound at the gas
/// that run used, tries an optimistic guess derived from its peak gas, then bisects with a midpoint skewed to
/// the low side until the bounds are within the allowed error ratio of the upper bound. Before searching, the
/// two gas limits that decide the search if the transaction needs its peak gas are run, so the search usually
/// finds every step it takes already decided.
/// </remarks>
public partial class GasEstimator(ITransactionProcessor transactionProcessor, IReadOnlyStateProvider stateProvider)
{
    /// <summary>Error margin used if none other is specified, expressed in basis points.</summary>
    public const int DefaultErrorMargin = 150;

    /// <summary>Prefix of the error message emitted when the required gas exceeds what the sender can afford.</summary>
    public const string GasExceedsAllowanceMsgPrefix = "gas required exceeds allowance";

    /// <summary>Message emitted when the sender's balance does not exceed the transferred value.</summary>
    public const string InsufficientBalance = TxErrorMessages.InsufficientFundsForTransfer;

    /// <summary>Message emitted when the sender cannot cover the blob fee on top of the value.</summary>
    public const string InsufficientFundsForGas = TxErrorMessages.InsufficientFundsForGas;

    /// <summary>Reported when an EIP-8141 frame transaction's reservation exceeds the block or transaction gas limits.</summary>
    public const string CannotEstimateGasExceeded = "Cannot estimate gas, gas spent exceeded transaction and block gas limit or transaction gas limit cap";

    private const int MaxErrorMargin = 10000;
    private const double BasisPointsDivisor = 10000d;
    private static readonly string InvalidErrorMarginTooHigh = $"Invalid error margin, must be lower than {MaxErrorMargin}.";
    private const string TransactionExecutionFails = "Transaction execution fails";
    private const string ExecutionReverted = "execution reverted";
    private const string FrameTxGasLimitOverflows = "frame transaction gas limit overflows";

    public GasEstimation Estimate(
        Transaction tx,
        in BlockExecutionContext blockContext,
        ulong errorMargin = DefaultErrorMargin,
        ulong gasCap = 0,
        FundedRunContext? fundedRun = null,
        CancellationToken token = default)
    {
        if (errorMargin >= MaxErrorMargin)
            return GasEstimation.Failure(InvalidErrorMarginTooHigh);

        BlockHeader header = blockContext.Header;
        IReleaseSpec spec = blockContext.Spec;
        tx.SenderAddress ??= Address.Zero;

        if (tx.SupportsFrames)
            return EstimateFrameTx(tx, header, spec, gasCap);

        ulong hi = tx.GasLimit >= GasCostOf.Transaction ? tx.GasLimit : header.GasLimit;

        // EIP-7825 caps the gas of a single transaction until EIP-8037 lifts the cap to both gas dimensions.
        if (hi > Eip7825Constants.DefaultTxGasLimitCap && spec.IsEip7825Enabled && !spec.IsEip8037Enabled)
            hi = Eip7825Constants.DefaultTxGasLimitCap;

        UInt256 feeCap = tx.MaxFeePerGas;
        if (!feeCap.IsZero)
        {
            UInt256 available = stateProvider.GetBalance(tx.SenderAddress);
            if (tx.ValueRef >= available)
                return GasEstimation.Failure(InsufficientBalance);

            available -= tx.ValueRef;

            if (spec.IsEip4844Enabled && tx.BlobVersionedHashes is { Length: > 0 } blobHashes)
            {
                if (!BlobGasCalculator.TryCalculateBlobMaxFee(blobHashes.Length, tx.MaxFeePerBlobGas ?? UInt256.Zero, out UInt256 blobFee)
                    || blobFee >= available)
                    return GasEstimation.Failure(InsufficientFundsForGas);

                available -= blobFee;
            }

            UInt256 allowance = available / feeCap;
            if (allowance <= ulong.MaxValue && hi > (ulong)allowance)
                hi = (ulong)allowance;
        }

        if (gasCap != 0 && hi > gasCap)
            hi = gasCap;

        Execution execution = new(transactionProcessor, tx, blockContext, token);

        // A plain transfer runs no code and earns no refund, so one run at the base cost is exact when it passes.
        if (tx.Data.IsEmpty && tx.To is not null && !stateProvider.IsContract(tx.To))
        {
            Run transfer = execution.Run(GasCostOf.Transaction);
            if (transfer.Status == RunStatus.Succeeded)
                return GasEstimation.Success(transfer.GasUsed);
        }

        Run probe = execution.Run(hi, readsOutput: true);
        switch (probe.Status)
        {
            case RunStatus.Rejected:
                return GasEstimation.Rejected(probe.Error!, hi);
            case RunStatus.Failed when probe.Reverted:
                return GasEstimation.Revert(probe.Error!, probe.ReturnValue);
            case RunStatus.Failed when !probe.OutOfGas:
                return execution.TryDescribeFailure(hi, in probe, out string failureText)
                    ? GasEstimation.Failure(failureText)
                    : ReportFailure(execution, tx, fundedRun ?? new FundedRunContext(spec, null), probe, hi);
            case RunStatus.Failed:
            case RunStatus.FailedBelowGasLimitBounds:
                return GasEstimation.Failure($"{GasExceedsAllowanceMsgPrefix} ({hi})");
        }

        ulong lo = probe.GasUsed - 1;

        // EIP-150 withholds 1/64 of the gas at every call, so the peak gas plus a call stipend, scaled by 64/63,
        // is usually enough for the transaction to succeed.
        ulong optimistic = (probe.MaxUsedGas + GasCostOf.CallStipend) * 64 / 63;
        double errorRatio = errorMargin / BasisPointsDivisor;

        SearchRuns runs = new(execution, failsAtOrBelow: lo, succeedsAtOrAbove: hi, inferKnownBounds: SettlesSearchAhead);
        if (SettlesSearchAhead)
            SettleSearchAt(ref runs, probe.MaxUsedGas, lo, hi, optimistic, errorRatio);

        SearchStep searchStep = Search(ref runs, lo, hi, optimistic, errorRatio, out ulong gasLimit, out _);
        if (searchStep == SearchStep.Rejected)
            return GasEstimation.Rejected(runs.RejectionError!, gasLimit);

        if (SettlesSearchAhead && !runs.WasSuccessfulRun(gasLimit))
        {
            Run verification = execution.Run(gasLimit);
            if (verification.Status == RunStatus.Succeeded)
                return GasEstimation.Success(gasLimit);

            // A speculative bound relies on monotonic success. If the bound does not hold for this transaction,
            // restart the original search and execute each candidate so a gas-sensitive program is handled safely.
            SearchRuns fallback = new(execution, failsAtOrBelow: lo, succeedsAtOrAbove: hi, inferKnownBounds: false);
            SearchStep fallbackStep = Search(ref fallback, lo, hi, optimistic, errorRatio, out ulong fallbackGasLimit, out _);
            return fallbackStep == SearchStep.Rejected
                ? GasEstimation.Rejected(fallback.RejectionError!, fallbackGasLimit)
                : GasEstimation.Success(fallbackGasLimit);
        }

        return GasEstimation.Success(gasLimit);
    }

    /// <summary>Whether the search is settled ahead from a guess of the gas needed; off, every step of it runs.</summary>
    internal bool SettlesSearchAhead { get; init; } = true;

    /// <summary>How many guesses <see cref="SettleSearchAt"/> tries before leaving the rest to the search.</summary>
    private const int MaxSettleAttempts = 3;

    /// <summary>Runs the two gas limits that decide every step of the search if the transaction needs <paramref name="guess"/>.</summary>
    /// <remarks>
    /// The search narrows its bounds by whether each gas limit it tries succeeds, so it takes every limit at or above
    /// one that succeeded to succeed and every limit at or below one that failed to fail. Given the lowest gas limit
    /// that succeeds, each step is known in advance, and the search ends between the last limit it would see fail and
    /// the first it would see succeed. Once those two have run, every step follows from them and the search runs
    /// nothing more; a wrong guess only adds what its runs found to what the search knows, and the next guess is
    /// just above the highest gas limit seen to fail. Without a call, the peak gas is usually exactly what the
    /// transaction needs, and a call adds little to it.
    /// </remarks>
    private static void SettleSearchAt(ref SearchRuns runs, ulong guess, ulong lo, ulong hi, ulong optimistic, double errorRatio)
    {
        for (int attempt = 0; attempt < MaxSettleAttempts; attempt++)
        {
            PredictedRuns predicted = new(runs.FailsAtOrBelow, runs.SucceedsAtOrAbove, guess);
            Search(ref predicted, lo, hi, optimistic, errorRatio, out ulong upper, out ulong lower);

            // A rejected run is left for the search to meet, if it does.
            SearchStep atUpper = runs.Learn(upper);
            if (atUpper == SearchStep.Rejected)
                return;

            if (atUpper == SearchStep.Succeeded && runs.Learn(lower) != SearchStep.Succeeded)
                return;

            guess = runs.FailsAtOrBelow + 1;
        }
    }

    /// <summary>The outcome of one gas limit the search tries.</summary>
    private enum SearchStep
    {
        Succeeded,
        Failed,
        Rejected,
    }

    /// <summary>Tells the search how the transaction fares at a gas limit.</summary>
    private interface ISearchRuns
    {
        SearchStep Try(ulong gasLimit);
    }

    /// <summary>The search for the lowest gas limit the transaction succeeds with, above <paramref name="lo"/> and up to <paramref name="hi"/>.</summary>
    /// <remarks>
    /// Tries the optimistic guess first, then bisects with a midpoint skewed to the low side until the bounds are
    /// within <paramref name="errorRatio"/> of the upper bound.
    /// </remarks>
    /// <param name="gasLimit">The estimate, or the gas limit the transaction was rejected at.</param>
    /// <param name="lowerBound">The lower bound the search ended with.</param>
    private static SearchStep Search<TRuns>(ref TRuns runs, ulong lo, ulong hi, ulong optimistic, double errorRatio, out ulong gasLimit, out ulong lowerBound)
        where TRuns : struct, ISearchRuns
    {
        if (optimistic < hi)
        {
            SearchStep step = runs.Try(optimistic);
            if (step == SearchStep.Rejected)
            {
                gasLimit = optimistic;
                lowerBound = lo;
                return SearchStep.Rejected;
            }

            if (step == SearchStep.Succeeded)
                hi = optimistic;
            else
                lo = optimistic;
        }

        while (lo + 1 < hi)
        {
            if (errorRatio > 0 && IsWithinErrorRatio(lo, hi, errorRatio))
                break;

            ulong mid = NextGasLimit(lo, hi);
            SearchStep step = runs.Try(mid);
            if (step == SearchStep.Rejected)
            {
                gasLimit = mid;
                lowerBound = lo;
                return SearchStep.Rejected;
            }

            if (step == SearchStep.Succeeded)
                hi = mid;
            else
                lo = mid;
        }

        gasLimit = hi;
        lowerBound = lo;
        return SearchStep.Succeeded;
    }

    /// <summary>The steps the search would take if the transaction needed exactly <paramref name="guess"/>, as far as nothing known says otherwise.</summary>
    private readonly struct PredictedRuns(ulong failsAtOrBelow, ulong succeedsAtOrAbove, ulong guess) : ISearchRuns
    {
        public SearchStep Try(ulong gasLimit) =>
            gasLimit >= succeedsAtOrAbove ? SearchStep.Succeeded
            : gasLimit <= failsAtOrBelow ? SearchStep.Failed
            : gasLimit >= guess ? SearchStep.Succeeded
            : SearchStep.Failed;
    }

    /// <summary>Runs the transaction at the gas limits whose outcome does not follow from the runs before.</summary>
    private struct SearchRuns(Execution execution, ulong failsAtOrBelow, ulong succeedsAtOrAbove, bool inferKnownBounds) : ISearchRuns
    {
        /// <summary>The highest gas limit known to fail; the search starts above it.</summary>
        public ulong FailsAtOrBelow { get; private set; } = failsAtOrBelow;

        /// <summary>The lowest gas limit known to succeed.</summary>
        public ulong SucceedsAtOrAbove { get; private set; } = succeedsAtOrAbove;

        private bool InferKnownBounds { get; } = inferKnownBounds;

        /// <summary>The error of the run the search met rejected.</summary>
        public string? RejectionError { get; private set; }

        public SearchStep Try(ulong gasLimit)
        {
            SearchStep step = Learn(gasLimit, out string? rejection);
            if (step == SearchStep.Rejected)
                RejectionError = rejection;
            return step;
        }

        /// <summary>Runs <paramref name="gasLimit"/> ahead of the search, unless its outcome is known.</summary>
        /// <returns><see cref="SearchStep.Rejected"/> when the run was rejected, which records nothing.</returns>
        public SearchStep Learn(ulong gasLimit) => Learn(gasLimit, out _);

        public bool WasSuccessfulRun(ulong gasLimit) => SucceedsAtOrAbove == gasLimit;

        private SearchStep Learn(ulong gasLimit, out string? rejection)
        {
            rejection = null;
            if (InferKnownBounds)
            {
                if (gasLimit >= SucceedsAtOrAbove) return SearchStep.Succeeded;
                if (gasLimit <= FailsAtOrBelow) return SearchStep.Failed;
            }

            Run run = execution.Run(gasLimit);
            switch (run.Status)
            {
                case RunStatus.Rejected:
                    rejection = run.Error;
                    return SearchStep.Rejected;
                case RunStatus.Succeeded:
                    SucceedsAtOrAbove = gasLimit;
                    return SearchStep.Succeeded;
                default:
                    FailsAtOrBelow = gasLimit;
                    return SearchStep.Failed;
            }
        }
    }

    /// <summary>Reports an execution failure at the highest gas limit that has no standard text, as it always was.</summary>
    /// <remarks>
    /// The run at the requested gas limit, capped by what the balance pays for at the fee cap, names the failure;
    /// when that run is below the intrinsic cost, or passes, the failure at the highest limit is reported as the
    /// processor described it.
    /// </remarks>
    private GasEstimation ReportFailure(Execution execution, Transaction tx, FundedRunContext fundedRun, in Run probe, ulong hi)
    {
        ulong fundedGasLimit = FundedGasLimit(tx, fundedRun.Spec);
        Run funded = fundedGasLimit == hi && fundedRun.MaxFeePerBlobGas is null
            ? probe
            : execution.Run(fundedGasLimit, fundedRun.MaxFeePerBlobGas);
        string processorError = probe.TracerError ?? TransactionExecutionFails;

        return funded switch
        {
            { Status: RunStatus.Succeeded } => GasEstimation.Failure(processorError),
            { Status: RunStatus.FailedBelowGasLimitBounds, RejectionType: TransactionResult.ErrorType.GasLimitBelowIntrinsicGas or TransactionResult.ErrorType.GasLimitExceedsMaxTotalCap }
                => GasEstimation.Failure(processorError),
            _ => GasEstimation.Rejected(funded.Error ?? processorError, fundedGasLimit),
        };
    }

    /// <summary>The requested gas limit, capped by what the balance left after the value and blob fee pays for.</summary>
    private ulong FundedGasLimit(Transaction tx, IReleaseSpec spec)
    {
        UInt256 feeCap = tx.CalculateFeeCap();
        if (feeCap.IsZero || UInt256.SubtractUnderflow(stateProvider.GetBalance(tx.SenderAddress!), tx.ValueRef, out UInt256 available))
            return tx.GasLimit;

        if (!BlobGasCalculator.TrySubtractBlobFee(spec, tx, ref available))
            available = UInt256.Zero;

        UInt256 allowance = available / feeCap;
        return allowance < tx.GasLimit ? (ulong)allowance : tx.GasLimit;
    }

    /// <summary>Whether the gap between the bounds is below <paramref name="errorRatio"/> of the upper bound.</summary>
    internal static bool IsWithinErrorRatio(ulong lo, ulong hi, double errorRatio) => (double)(hi - lo) / hi < errorRatio;

    /// <summary>The next gas limit to try: the midpoint, but never more than twice the lower bound.</summary>
    /// <remarks>Most transactions need little more than the gas they use, so the bisection is skewed to the low side.</remarks>
    internal static ulong NextGasLimit(ulong lo, ulong hi)
    {
        ulong mid = lo + (hi - lo) / 2;
        return mid > lo * 2 ? lo * 2 : mid;
    }

    /// <summary>The gas an EIP-8141 frame transaction reserves, or a failure when that budget is unestimable.</summary>
    /// <remarks>There is nothing to binary-search: the budget is fixed by the signed per-frame limits. The
    /// sender's balance is not gated on either, since the payer is frame-chosen rather than the sender.
    /// The reported budget is the combined reservation. Admission bounds it by <c>TX_MAX_TOTAL_GAS_LIMIT</c> and the
    /// execution and state dimensions separately, so the combined figure is tested against that cap alone.</remarks>
    private static GasEstimation EstimateFrameTx(Transaction tx, BlockHeader header, IReleaseSpec spec, ulong gasCap)
    {
        if (!spec.IsEip8141Enabled)
            return GasEstimation.Failure(TxErrorMessages.InvalidTxType(spec.Name));

        // The budget below is computable from an empty or oversized frame list, so a count no valid
        // transaction can carry is reported rather than priced.
        if (tx.Frames is not { Length: > 0 and <= Eip8141Constants.MaxFrames })
            return GasEstimation.Failure(FrameTxValidation.MissingFrames);

        MeasureFrameNonce(tx, spec);
        if (!FrameTxValidation.TryCalculateGasBudget(tx, spec, out _, out _, out ulong maxGas)
            || !FrameTxValidation.TryCalculateBlockGasReservations(tx, spec, out ulong executionReservation, out ulong stateReservation))
            return GasEstimation.Failure(FrameTxGasLimitOverflows);

        if (gasCap != 0 && maxGas > gasCap)
            return GasEstimation.Failure($"{GasExceedsAllowanceMsgPrefix} ({gasCap})");

        // EIP-8037: each dimension gets its own block budget, and execution carries the per-tx cap on top.
        return maxGas > Eip8037Constants.TxMaxTotalGasLimit
            || executionReservation > Math.Min(header.GasLimit, Eip7825Constants.DefaultTxGasLimitCap)
            || stateReservation > header.GasLimit
            ? GasEstimation.Failure(CannotEstimateGasExceeded)
            : GasEstimation.Success(maxGas);
    }

    private enum RunStatus
    {
        Succeeded,
        Failed,
        FailedBelowGasLimitBounds,
        Rejected,
    }

    private readonly record struct Run(
        RunStatus Status,
        ulong GasUsed = 0,
        ulong MaxUsedGas = 0,
        string? Error = null,
        bool Reverted = false,
        bool OutOfGas = false,
        byte[]? ReturnValue = null,
        EvmExceptionType ExceptionType = EvmExceptionType.None,
        string? TracerError = null,
        TransactionResult.ErrorType RejectionType = TransactionResult.ErrorType.None);

    private sealed class Execution
    {
        private readonly ITransactionProcessor _transactionProcessor;
        // Every run reuses one copy; PrepareRun drops its memoized encoded length, the only state derived from the gas limit or blob fee cap.
        private readonly Transaction _runTx = new();
        private readonly UInt256? _maxFeePerBlobGas;
        private readonly BlockExecutionContext _blockContext;
        private readonly EstimationTracer _tracer;
        private readonly ITxTracer _cancellableTracer;
        private readonly CancellationToken _token;

        public Execution(ITransactionProcessor transactionProcessor, Transaction tx, in BlockExecutionContext blockContext, CancellationToken token)
        {
            _transactionProcessor = transactionProcessor;
            _token = token;
            tx.CopyTo(_runTx, copyHash: false);
            _maxFeePerBlobGas = tx.MaxFeePerBlobGas;
            _blockContext = blockContext;
            // Only a creation can run out of gas after its frame completes, while depositing the code.
            _tracer = new EstimationTracer(tracksFrames: tx.IsContractCreation);
            _cancellableTracer = _tracer.WithCancellation(token);
            _tipAboveFeeCap = tx.GetTipAboveFeeCapError(blockContext.Spec);
        }

        /// <summary>Rejects every run before any gas is bought, whatever its gas limit.</summary>
        private readonly string? _tipAboveFeeCap;

        public bool TryDescribeFailure(ulong gasLimit, in Run run, out string text) =>
            ExecutionFailureText.TryDescribe(_transactionProcessor, PrepareRun(gasLimit), in _blockContext, run.ExceptionType, run.Error!, _token, out text);

        private Transaction PrepareRun(ulong gasLimit, UInt256? maxFeePerBlobGas = null)
        {
            _runTx.GasLimit = gasLimit;
            _runTx.MaxFeePerBlobGas = maxFeePerBlobGas ?? _maxFeePerBlobGas;
            _runTx.ClearLengthCache();
            return _runTx;
        }

        /// <param name="readsOutput">Whether the result keeps the output; only the probe run reports a revert with its data.</param>
        public Run Run(ulong gasLimit, UInt256? maxFeePerBlobGas = null, bool readsOutput = false)
        {
            if (_tipAboveFeeCap is not null)
                return new Run(RunStatus.Rejected, Error: _tipAboveFeeCap);

            Transaction runTx = PrepareRun(gasLimit, maxFeePerBlobGas);

            _tracer.ResetRun(readsOutput);
            TransactionResult result;
            try
            {
                result = _transactionProcessor.CallAndRestore(runTx, in _blockContext, _cancellableTracer);
            }
            catch (InsufficientBalanceException)
            {
                result = TransactionResult.InsufficientSenderBalance;
            }

            if (!result.TransactionExecuted)
            {
                // A limit below the intrinsic cost, or above what one transaction may carry, is fixed by moving
                // the gas limit, so it narrows the search instead of ending it.
                return result.Error is TransactionResult.ErrorType.GasLimitBelowIntrinsicGas
                    or TransactionResult.ErrorType.GasLimitExceedsMaxTotalCap
                    or TransactionResult.ErrorType.BlockGasLimitExceeded
                    ? new Run(RunStatus.FailedBelowGasLimitBounds, Error: result.ErrorDescription, RejectionType: result.Error)
                    : new Run(RunStatus.Rejected, Error: result.ErrorDescription, RejectionType: result.Error);
            }

            if (result.EvmExceptionType == EvmExceptionType.None && _tracer.StatusCode == StatusCode.Success)
                return new Run(RunStatus.Succeeded, _tracer.GasSpent, _tracer.MaxUsedGas);

            bool reverted = result.EvmExceptionType == EvmExceptionType.Revert;
            EvmExceptionType exceptionType = GetExceptionType(in result);
            return new Run(
                RunStatus.Failed,
                _tracer.GasSpent,
                _tracer.MaxUsedGas,
                result.GetErrorMessage(_tracer.Error) ?? (reverted ? ExecutionReverted : TransactionExecutionFails),
                reverted,
                exceptionType == EvmExceptionType.OutOfGas && (!_tracer.TracksFrames || _tracer.TopFrameOutOfGas),
                _tracer.ReturnValue,
                exceptionType,
                _tracer.Error);
        }

        /// <summary>How a run failed, with a precompile that rejected its input told apart from running out of gas.</summary>
        /// <remarks>
        /// The VM halts a called precompile that rejects its input the way it halts one that runs out of gas, and
        /// the precompile's own error, the only description an exception result carries, is what sets it apart.
        /// More gas does not fix it, so the estimate ends with that error instead of searching for an allowance.
        /// </remarks>
        private static EvmExceptionType GetExceptionType(in TransactionResult result) =>
            result.EvmExceptionType == EvmExceptionType.OutOfGas && result.ErrorDescription.Length > 0
                ? EvmExceptionType.PrecompileFailure
                : result.EvmExceptionType;
    }

    /// <summary>Output tracer that can also tell whether the outermost frame itself ran out of gas.</summary>
    private sealed class EstimationTracer(bool tracksFrames) : CallOutputTracer, ITxOutputTracingFilter
    {
        private int _depth;
        private bool _inPrecompile;

        public bool TracksFrames => tracksFrames;
        public bool TopFrameOutOfGas { get; private set; }
        public override bool IsTracingActions => tracksFrames;

        public bool IsTracingOutput { get; private set; }

        public void ResetRun(bool readsOutput)
        {
            Reset();
            _depth = 0;
            _inPrecompile = false;
            TopFrameOutOfGas = false;
            IsTracingOutput = readsOutput;
        }

        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
        {
            if (isPrecompileCall)
                _inPrecompile = true;
            else
                _depth++;
        }

        public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) => ExitFrame();

        public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode) => ExitFrame();

        public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output) => ExitFrame();

        public override void ReportActionError(EvmExceptionType exceptionType)
        {
            if (!_inPrecompile && _depth == 1 && exceptionType == EvmExceptionType.OutOfGas)
                TopFrameOutOfGas = true;

            ExitFrame();
        }

        private void ExitFrame()
        {
            if (_inPrecompile)
                _inPrecompile = false;
            else
                _depth--;
        }
    }
}

/// <summary>How a failure without standard text is reported.</summary>
/// <param name="Spec">The spec the funded gas limit's blob fee is gated by.</param>
/// <param name="MaxFeePerBlobGas">The blob fee cap the run at the funded gas limit uses in place of the request's, if any.</param>
public readonly record struct FundedRunContext(IReleaseSpec Spec, UInt256? MaxFeePerBlobGas);

/// <summary>The outcome of a gas estimation.</summary>
/// <param name="Gas">The estimated gas limit; zero on failure.</param>
/// <param name="Error">Why estimation failed, or null on success.</param>
/// <param name="Reverted">Whether the failure is a revert of the transaction at the highest gas limit.</param>
/// <param name="RevertData">The revert payload when <paramref name="Reverted"/>.</param>
/// <param name="RejectedGasLimit">The gas limit the transaction was rejected at before execution, or null when it was not rejected.</param>
public readonly record struct GasEstimation(ulong Gas, string? Error, bool Reverted = false, byte[]? RevertData = null, ulong? RejectedGasLimit = null)
{
    public static GasEstimation Success(ulong gas) => new(gas, null);
    public static GasEstimation Failure(string error) => new(0, error);
    public static GasEstimation Revert(string error, byte[]? revertData) => new(0, error, Reverted: true, RevertData: revertData);
    public static GasEstimation Rejected(string error, ulong gasLimit) => new(0, error, RejectedGasLimit: gasLimit);
}
