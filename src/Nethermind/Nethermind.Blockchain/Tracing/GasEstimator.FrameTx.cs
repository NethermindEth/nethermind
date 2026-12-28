// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Blockchain.Tracing;

public partial class GasEstimator
{
    private const int MaxFrameProbes = 512;
    private const double OptimisticMultiplier = 64d / 63d;
    private const string InvalidErrorMarginNegative = "Invalid error margin, cannot be negative.";
    private const int RebalanceLevels = 2;

    /// <summary>Fills omitted frame limits by replaying the complete transaction in the caller's state scope.</summary>
    /// <remarks>Every probe keeps its omitted execution and state limits within the rooms the final limits must fit,
    /// and its frame limits within <paramref name="gasCap"/>, the work bound
    /// <c>FrameTransactionForRpc.ToTransaction</c> enforces on explicit limits. Frames are minimised in order: the
    /// leading proofs can use the full remaining execution budget. For other frames, later frames hold a reservation
    /// measured by a first probe that splits the rooms evenly. Probes retain the requested fees, or for a call priced per gas a
    /// finite <c>max_fee</c> over their own <c>max_gas</c>, while deferring the payer's gas reservation, so balance-dependent frame code observes the pre-escrow balance during the search. A final probe
    /// checks the filled limits with normal approval and settlement.</remarks>
    /// <param name="context">The block the estimate runs in; each probe runs in a copy of its header.</param>
    /// <param name="maxFeeAt">For a call priced per gas, the <c>max_fee</c> its prices buy over a given <c>max_gas</c>.
    /// The search uses the tip bought over the least <c>max_gas</c>. Each search probe takes the larger of its own
    /// budget and the base and blob fees plus that tip, capped at <see cref="FrameTxValidation.MaxAllowedFee"/>.
    /// The final probe uses the budget over the filled limits; <see langword="null"/> keeps the transaction's fees.</param>
    /// <param name="executionReverted">Whether the failure is a frame of an otherwise valid transaction reverting.</param>
    public Result<TxFrame[]> EstimateFrameGas(Transaction transaction, BlockExecutionContext context,
        bool[] fillExecution, bool[] fillState, ulong gasCap, int errorMargin, Func<ulong, UInt256>? maxFeeAt, CancellationToken token,
        out bool executionReverted)
    {
        executionReverted = false;
        if (errorMargin < 0 || errorMargin >= MaxErrorMargin)
            return Result<TxFrame[]>.Fail(errorMargin < 0 ? InvalidErrorMarginNegative : InvalidErrorMarginTooHigh);
        if (transaction.Frames is not { Length: > 0 and <= Eip8141Constants.MaxFrames })
            return Result<TxFrame[]>.Fail(FrameTxValidation.MissingFrames);
        Transaction tx = new();
        transaction.CopyTo(tx, copyHash: false);
        TxFrame[] frames = (TxFrame[])transaction.Frames.Clone();
        tx.Frames = frames;
        tx.SenderAddress ??= Address.Zero;
        if (!KeyedNonceManager.UsesKeyedNonce(tx)) tx.Nonce = stateProvider.GetNonce(tx.SenderAddress);
        MeasureFrameNonce(tx, context.Spec);

        Span<FrameReservation> reservations = stackalloc FrameReservation[Eip8141Constants.MaxFrames];
        Span<bool> pendingExecution = stackalloc bool[Eip8141Constants.MaxFrames];
        fillExecution.AsSpan(0, frames.Length).CopyTo(pendingExecution);
        FrameGasSearch search = new(transactionProcessor, tx, context, pendingExecution, fillState, gasCap, errorMargin, maxFeeAt, token,
            reservations[..frames.Length]);
        if (!search.TryPartitionRooms(out string? error))
        {
            executionReverted = search.LastProbeReverted;
            return Result<TxFrame[]>.Fail(error);
        }
        search.ReserveEvenSplit();
        search.MeasureReservations();
        if (!search.TryMinimizeFrames(out error))
        {
            executionReverted = search.LastProbeReverted;
            return Result<TxFrame[]>.Fail(error);
        }
        if (!search.FitsRooms() && !search.TryFitEncodingBoundaries()) return Result<TxFrame[]>.Fail(CannotEstimateGasExceeded);
        return search.Verify(out executionReverted);
    }

    private static void MeasureFrameNonce(Transaction tx, IReleaseSpec spec)
    {
        // RPC calls can replace the account nonce after conversion, and a zero fee skips fee-budget pricing.
        if (spec.IsEip8250Enabled && tx.NonceKeys is not { Length: > Eip8250Constants.MaxNonceKeys })
            tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
    }

    private static ulong Used(TxFrameReceipt receipt, bool execution) => execution ? receipt.ExecutionGasUsed : receipt.StateGasUsed;

    private static ulong Optimistic(ulong used, ulong high, bool execution) =>
        Math.Min(high, execution ? (ulong)Math.Ceiling(used * OptimisticMultiplier) : used);

    private static ulong Deduct(ulong left, ulong amount) => left > amount ? left - amount : 0;

    private static TxFrame WithGas(TxFrame frame, ulong execution, ulong state) =>
        frame.ExecutionGasLimit == execution && frame.StateGasLimit == state
            ? frame
            : new(frame.Mode, frame.Flags, frame.Target, execution, state, frame.Value, frame.Data);

    private struct FrameReservation
    {
        public ulong Execution;
        public ulong State;
        public bool OutgrewSplit;
        public ulong ExecutionLowerBound;
        public ulong StateLowerBound;
    }

    /// <summary>The state of one <see cref="EstimateFrameGas"/> call, whose phases run in declaration order.</summary>
    /// <remarks>Probes share one header copy and one tracer, both reset before each run; each probe still gets a fresh
    /// transaction copy, since execution memoizes its gas budget on the transaction.</remarks>
    private ref struct FrameGasSearch
    {
        private readonly ITransactionProcessor _processor;
        private readonly Transaction _tx;
        private readonly TxFrame[] _frames;
        private readonly Span<bool> _fillExecution;
        private readonly bool[] _fillState;
        private readonly Span<FrameReservation> _reservations;
        private readonly IReleaseSpec _spec;
        private readonly BlockHeader _probeHeader;
        private readonly BlockExecutionContext _probeContext;
        private readonly FrameEstimateTracer _tracer = new();
        private readonly CancellationTxTracer _probeTracer;
        private readonly CancellationToken _token;
        private readonly Func<ulong, UInt256>? _maxFeeAt;
        private UInt256 _searchTip;
        private readonly ulong _gasCap;
        private readonly ulong _executionCap;
        private readonly ulong _stateCap;
        private readonly int _errorMargin;
        private int _executionCount;
        private readonly int _stateCount;
        private ulong _executionRoom;
        private ulong _stateRoom;
        private ulong _executionPool;
        private ulong _statePool;
        private bool _capLimited;
        private int _probes;
        private bool _probesExhausted;
        private TransactionResult _lastResult;
        private TxFrameReceipt[]? _receipts;
        private (int? Frame, EvmExceptionType? Error) _reservationFailure;

        public FrameGasSearch(ITransactionProcessor processor, Transaction tx, in BlockExecutionContext context, Span<bool> fillExecution,
            bool[] fillState, ulong gasCap, int errorMargin, Func<ulong, UInt256>? maxFeeAt, CancellationToken token,
            Span<FrameReservation> reservations)
        {
            _processor = processor;
            _tx = tx;
            _frames = tx.Frames!;
            _fillExecution = fillExecution;
            _fillState = fillState;
            _reservations = reservations;
            _spec = context.Spec;
            _probeHeader = context.Header.Clone();
            _probeContext = new BlockExecutionContext(_probeHeader, _spec, new UInt256(context.BlobBaseFee.Bytes, isBigEndian: true));
            _probeTracer = _tracer.WithCancellation(token);
            _token = token;
            _maxFeeAt = maxFeeAt;
            _searchTip = tx.MaxPriorityFeePerGas;
            _gasCap = Math.Min(gasCap, Eip8037Constants.TxMaxTotalGasLimit);
            _executionCap = Math.Min(_gasCap, Math.Min(context.Header.GasLimit, Eip7825Constants.DefaultTxGasLimitCap));
            _stateCap = Math.Min(_gasCap, context.Header.GasLimit);
            _errorMargin = errorMargin;
            for (int i = 0; i < _frames.Length; i++)
            {
                if (fillExecution[i]) _executionCount++;
                if (fillState[i]) _stateCount++;
            }
        }

        public bool LastProbeReverted { get; private set; }

        /// <summary>Sizes the pools the omitted limits share, or fails when the fixed gas leaves no room for them.</summary>
        public bool TryPartitionRooms([NotNullWhen(false)] out string? error)
        {
            error = CannotEstimateGasExceeded;
            if (!FrameTxValidation.TryCalculateGasBudget(_tx, _spec, out ulong intrinsicGas, out _, out ulong totalGas)) return false;
            if (totalGas > _gasCap)
            {
                error = _gasCap == Eip8037Constants.TxMaxTotalGasLimit
                    ? TxErrorMessages.TxGasLimitCapExceeded(totalGas, _gasCap)
                    : $"{GasExceedsAllowanceMsgPrefix} ({_gasCap})";
                return false;
            }
            if (_maxFeeAt is not null) _searchTip = TipBoughtAt(totalGas);
            if (!FitsBlockRooms()) return false;
            (ulong fixedExecution, ulong fixedState) = FixedGas();

            ulong fillBudget = _gasCap - fixedExecution - fixedState;
            // The calldata floor is a minimum reservation. Execution below that floor still fits.
            _executionRoom = _executionCap - intrinsicGas - fixedExecution;
            _stateRoom = _stateCap - fixedState;
            _capLimited = fillBudget < _executionRoom;
            if (!TrySizeProofs(ref fillBudget, out error)) return false;
            _executionPool = _executionCount == 0 ? 0 : Math.Min(_executionRoom, fillBudget);
            _statePool = _stateCount == 0 ? 0 : Math.Min(_stateRoom, fillBudget);
            // When the gas cap cannot cover both rooms, neither dimension is squeezed below half of the budget.
            _capLimited = (_executionCount > 0 && _executionPool < _executionRoom) || (_stateCount > 0 && _statePool < _stateRoom);
            if (_executionPool + _statePool > fillBudget)
            {
                _capLimited = true;
                ulong half = fillBudget / 2;
                if (_executionPool <= half) _statePool = fillBudget - _executionPool;
                else if (_statePool <= half) _executionPool = fillBudget - _statePool;
                else (_executionPool, _statePool) = (half, fillBudget - half);
            }
            error = null;
            return true;
        }

        // A gas-sensitive proof can revert instead of running out of gas, and simulation accepts reverts for
        // unsigned proofs. Probe each pure verifier at its true upper bound before reserving gas for later frames.
        private bool TrySizeProofs(ref ulong fillBudget, [NotNullWhen(false)] out string? error)
        {
            for (int i = 0; i < _frames.Length && _frames[i].IsProof; i++)
            {
                if (!_fillExecution[i]) continue;
                _frames[i] = WithGas(_frames[i], Math.Min(_executionRoom, fillBudget), _frames[i].StateGasLimit);
                if (_probes >= MaxFrameProbes - 2)
                {
                    error = $"frame gas search exhausted its {MaxFrameProbes} probes before sizing proof frame {i}";
                    return false;
                }
                if (!TryProbe(i, atUpperLimits: true))
                {
                    error = ProbeFailure(i);
                    return false;
                }
                Minimize(i, execution: true, measured: null);
                _fillExecution[i] = false;
                _executionCount--;
                fillBudget -= _frames[i].ExecutionGasLimit;
                _executionRoom -= _frames[i].ExecutionGasLimit;
            }
            error = null;
            return true;
        }

        /// <summary>The tip per gas the call's budget buys over <paramref name="maxGas"/>, the least the filled limits
        /// can reserve, so the search runs at the most the call can pay rather than a price that falls as probes grow.</summary>
        private readonly UInt256 TipBoughtAt(ulong maxGas)
        {
            if (maxGas == 0
                || !TryBlobFee(out UInt256 blobFee)
                || !FrameTxFeeBudget.TryCalculate(_maxFeeAt!(maxGas), in _tx.MaxPriorityFeePerGas, maxGas, _probeHeader.BaseFeePerGas, in blobFee,
                    out UInt256 requiredMaxFee, out UInt256 maxCost))
            {
                return _tx.MaxPriorityFeePerGas;
            }
            return maxCost > requiredMaxFee ? (maxCost - requiredMaxFee) / maxGas : UInt256.Zero;
        }

        /// <summary>The <c>max_fee</c> a search probe reserving <paramref name="maxGas"/> runs at: the call's budget over
        /// that <c>max_gas</c>, raised where needed to fund the search tip on top of the base fees and capped at
        /// <see cref="FrameTxValidation.MaxAllowedFee"/>.</summary>
        private readonly UInt256 SearchMaxFee(ulong maxGas)
        {
            UInt256 budget = _maxFeeAt!(maxGas);
            return UInt256.AddOverflow(_probeHeader.BaseFeePerGas, _searchTip, out UInt256 feePerGas)
                || UInt256.MultiplyOverflow(feePerGas, (UInt256)maxGas, out UInt256 fee)
                || !TryBlobFee(out UInt256 blobFee)
                || UInt256.AddOverflow(fee, blobFee, out fee)
                    ? FrameTxValidation.MaxAllowedFee
                    : UInt256.Min(UInt256.Max(budget, fee), FrameTxValidation.MaxAllowedFee);
        }

        private readonly bool TryBlobFee(out UInt256 blobFee) =>
            !UInt256.MultiplyOverflow((UInt256)BlobGasCalculator.CalculateBlobGas(_tx),
                new UInt256(_probeContext.BlobBaseFee.Bytes, isBigEndian: true), out blobFee);

        public void ReserveEvenSplit()
        {
            for (int i = 0; i < _frames.Length; i++)
            {
                ulong execution = _fillExecution[i] ? _executionPool / (ulong)_executionCount : _frames[i].ExecutionGasLimit;
                ulong state = _fillState[i] ? _statePool / (ulong)_stateCount : _frames[i].StateGasLimit;
                _reservations[i] = new FrameReservation { Execution = execution, State = state };
                _frames[i] = WithGas(_frames[i], execution, state);
            }
        }

        /// <summary>Probes the even split; later frames keep a margin over what they used on it, so their reservation
        /// absorbs usage that shifts as earlier frames are minimised.</summary>
        public void MeasureReservations()
        {
            if (_probes >= MaxFrameProbes - 1 || (_executionCount == 0 && _stateCount == 0)) return;
            Probe();
            TxFrameReceipt[]? split = _tracer.Receipts;
            for (int i = 0; i < _frames.Length; i++)
            {
                ref FrameReservation reservation = ref _reservations[i];
                reservation.OutgrewSplit = split?[i].Status != TxFrameReceipt.StatusSuccess;
                if (reservation.OutgrewSplit) continue;
                if (_fillExecution[i]) reservation.Execution = Math.Min(reservation.Execution, split![i].ExecutionGasUsed.SaturatingAdd(split[i].ExecutionGasUsed));
                if (_fillState[i]) reservation.State = Math.Min(reservation.State, split![i].StateGasUsed.SaturatingAdd(split[i].StateGasUsed));
            }
        }

        public bool TryMinimizeFrames([NotNullWhen(false)] out string? error)
        {
            for (int i = 0; i < _frames.Length; i++)
            {
                if (!_fillExecution[i] && !_fillState[i]) continue;
                RaiseToUpperLimits(i);
                _reservationFailure = default;
                if (_probes < MaxFrameProbes - 1 && !TryProbe(i, atUpperLimits: true) && !TryRecoverUpperProbe(i, out error))
                    return false;
                if (_fillState[i]) Minimize(i, false, _receipts?[i]);
                if (_fillExecution[i]) Minimize(i, true, _receipts?[i]);
            }
            error = null;
            return true;
        }

        public bool FitsRooms()
        {
            // The search fills the frames in place, and the gas budget memo is not keyed on their limits.
            _tx.IntrinsicGasMemo = null;
            return FitsBlockRooms()
                && FrameTxValidation.TryCalculateGasBudget(_tx, _spec, out _, out _, out ulong totalGas)
                && totalGas <= _gasCap;
        }

        /// <summary>Lowers filled limits that sit within the error margin above an RLP length boundary onto it, since the
        /// extra encoded byte raises the floor; a probe checks the lowered limits before they are accepted.</summary>
        /// <remarks>A limit is never lowered below the bound its search proved, and once the rooms fit, earlier lowerings
        /// the fit does not need are undone. A lowering that the probe rejects is taken back.</remarks>
        public bool TryFitEncodingBoundaries()
        {
            TxFrame[]? filled = null;
            for (int i = 0; i < _frames.Length; i++)
            {
                TxFrame frame = _frames[i];
                ulong execution = _fillExecution[i] ? LowerToEncodingBoundary(frame.ExecutionGasLimit, _reservations[i].ExecutionLowerBound) : frame.ExecutionGasLimit;
                ulong state = _fillState[i] ? LowerToEncodingBoundary(frame.StateGasLimit, _reservations[i].StateLowerBound) : frame.StateGasLimit;
                if (execution == frame.ExecutionGasLimit && state == frame.StateGasLimit) continue;
                filled ??= (TxFrame[])_frames.Clone();
                _frames[i] = WithGas(frame, execution, state);
                if (!FitsRooms()) continue;
                for (int j = 0; j < i; j++)
                {
                    TxFrame lowered = _frames[j];
                    if (ReferenceEquals(lowered, filled[j])) continue;
                    _frames[j] = filled[j];
                    if (!FitsRooms()) _frames[j] = lowered;
                }
                if (_probes >= MaxFrameProbes - 1 || Probe()) return true;
                _frames[i] = frame;
            }
            filled?.CopyTo(_frames, 0);
            return false;
        }

        private readonly ulong LowerToEncodingBoundary(ulong limit, ulong lowerBound)
        {
            int length = sizeof(ulong) - Bytes.LeadingZeroBytes(limit);
            if (limit < 0x80) return limit;
            ulong boundary = length == 1 ? 0x7f : (1UL << 8 * (length - 1)) - 1;
            return boundary >= lowerBound && limit - boundary <= limit * (ulong)_errorMargin / 10000 ? boundary : limit;
        }

        /// <summary>Runs the filled transaction at its real fees, which decides the outcome.</summary>
        public Result<TxFrame[]> Verify(out bool executionReverted)
        {
            bool succeeded = Probe(verifying: true);
            executionReverted = !succeeded && LastProbeReverted;
            if (succeeded) return _frames;
            string error = ProbeError();
            return Result<TxFrame[]>.Fail(_probesExhausted
                ? $"frame gas search used all {MaxFrameProbes} probes before verifying every limit: {error}"
                : error);
        }

        /// <summary>Retries a failed upper probe of frame <paramref name="index"/> with more room, or reports the
        /// first probe's failure.</summary>
        private bool TryRecoverUpperProbe(int index, [NotNullWhen(false)] out string? error)
        {
            error = ProbeFailure(index);
            bool reverted = LastProbeReverted;
            bool outOfGas = _tracer.FrameError == EvmExceptionType.OutOfGas;
            if (_tracer.FailedFrame == index && (TryFreeingOutgrownRoom(index) || (outOfGas && TryRebalancing(index))))
            {
                error = null;
                return true;
            }
            LastProbeReverted = reverted;
            return false;
        }

        /// <summary>Probes frame <paramref name="index"/> with the later frames that failed the even split holding nothing.</summary>
        /// <remarks>Such a frame may have failed or been skipped there only because this one did, so its reservation
        /// measured nothing.</remarks>
        private bool TryFreeingOutgrownRoom(int index)
        {
            if (_probes >= MaxFrameProbes - 1 || !HoldsOutgrownRoom(index)) return false;
            RaiseToUpperLimits(index, freeOutgrown: true);
            return TryProbe(index, atUpperLimits: true);
        }

        /// <summary>Probes frame <paramref name="index"/> with its room split differently between the dimensions,
        /// moving the capacity it takes from one pool to the other.</summary>
        /// <remarks>Only the gas cap couples the pools, so this applies only when it binds. A failed probe does not say
        /// which dimension ran short, so both ends of the range are tried first, then split points between them and the
        /// current one; the minimisation that follows returns whatever the frame does not use.</remarks>
        private bool TryRebalancing(int index)
        {
            if (!_capLimited) return false;
            (ulong execution, ulong state) = RaiseToUpperLimits(index);
            ulong total = execution + state;
            ulong most = Math.Min(total, _executionRoom - (_executionPool - execution));
            ulong least = total - Math.Min(total, _stateRoom - (_statePool - state));
            if (!_fillState[index]) return most > execution && TryShift(index, execution, state, most);
            if (!_fillExecution[index]) return least < execution && TryShift(index, execution, state, least);
            if (most > execution && TryShift(index, execution, state, most)) return true;
            if (least < execution && TryShift(index, execution, state, least)) return true;
            for (int level = 1; level <= RebalanceLevels; level++)
            {
                ulong parts = 1UL << level;
                for (ulong part = 1; part < parts; part += 2)
                {
                    if (most > execution && TryShift(index, execution, state, execution + (most - execution) / parts * part)) return true;
                    if (least < execution && TryShift(index, execution, state, execution - (execution - least) / parts * part)) return true;
                }
            }
            return false;
        }

        /// <param name="execution">The execution room the upper probe left frame <paramref name="index"/>.</param>
        /// <param name="state">The state room the upper probe left frame <paramref name="index"/>.</param>
        /// <param name="shifted">The execution room to try instead, the state room taking the rest.</param>
        private bool TryShift(int index, ulong execution, ulong state, ulong shifted)
        {
            if (_probes >= MaxFrameProbes - 1) return false;
            ulong shiftedState = execution + state - shifted;
            TxFrame frame = _frames[index];
            _frames[index] = WithGas(frame, _fillExecution[index] ? shifted : frame.ExecutionGasLimit,
                _fillState[index] ? shiftedState : frame.StateGasLimit);
            if (!TryProbe(index, atUpperLimits: true)) return false;
            _executionPool = _executionPool - execution + shifted;
            _statePool = _statePool - state + shiftedState;
            return true;
        }

        private bool HoldsOutgrownRoom(int index)
        {
            for (int i = index + 1; i < _frames.Length; i++)
                if (Reserved(i, execution: true, freeOutgrown: true) < _reservations[i].Execution
                    || Reserved(i, execution: false, freeOutgrown: true) < _reservations[i].State)
                    return true;
            return false;
        }

        private ulong Reserved(int index, bool execution, bool freeOutgrown)
        {
            FrameReservation reservation = _reservations[index];
            return freeOutgrown && reservation.OutgrewSplit && (execution ? _fillExecution[index] : _fillState[index])
                ? 0
                : execution ? reservation.Execution : reservation.State;
        }

        private bool FitsBlockRooms() =>
            FrameTxValidation.TryCalculateBlockGasReservations(_tx, _spec, out ulong execution, out ulong state)
            && execution <= _executionCap && state <= _stateCap;

        private (ulong Execution, ulong State) FixedGas()
        {
            ulong execution = 0, state = 0;
            for (int i = 0; i < _frames.Length; i++)
            {
                if (!_fillExecution[i]) execution += _frames[i].ExecutionGasLimit;
                if (!_fillState[i]) state += _frames[i].StateGasLimit;
            }
            return (execution, state);
        }

        // Frames before index hold their final limits and later frames their reservations; index takes the rest,
        // returned in both dimensions even where it has an explicit limit.
        private (ulong Execution, ulong State) RaiseToUpperLimits(int index, bool freeOutgrown = false)
        {
            ulong execution = _executionPool;
            ulong state = _statePool;
            for (int i = 0; i < _frames.Length; i++)
            {
                if (i == index) continue;
                ulong otherExecution = i < index ? _frames[i].ExecutionGasLimit : Reserved(i, execution: true, freeOutgrown);
                ulong otherState = i < index ? _frames[i].StateGasLimit : Reserved(i, execution: false, freeOutgrown);
                if (i > index)
                {
                    // An earlier frame that took freed room can leave less than the reservations; they yield, so the
                    // probe stays within the pools.
                    if (_fillExecution[i]) otherExecution = Math.Min(otherExecution, execution);
                    if (_fillState[i]) otherState = Math.Min(otherState, state);
                    _frames[i] = WithGas(_frames[i], otherExecution, otherState);
                }
                if (_fillExecution[i]) execution = Deduct(execution, otherExecution);
                if (_fillState[i]) state = Deduct(state, otherState);
            }
            _frames[index] = WithGas(_frames[index], _fillExecution[index] ? execution : _frames[index].ExecutionGasLimit,
                _fillState[index] ? state : _frames[index].StateGasLimit);
            return (execution, state);
        }

        // Seeded from the frame's measured use; without one, the first accepted probe supplies it.
        private void Minimize(int index, bool execution, TxFrameReceipt? measured)
        {
            TxFrame frame = _frames[index];
            // A proof pays its full limit. Try the verifier's actual cost first and preserve a successful
            // verification even when simulation would accept a revert for a placeholder proof.
            bool proof = execution && frame.IsProof;
            ulong? proofGas = proof ? _tracer.ProofGas : null;
            if (proof || measured?.Status != TxFrameReceipt.StatusSuccess) measured = null;
            ulong high = execution ? frame.ExecutionGasLimit : frame.StateGasLimit;
            ulong low = measured is null ? proofGas ?? 0 : Math.Min(Used(measured, execution), high);
            ulong candidate = measured is null ? proofGas ?? high / 2 : Optimistic(low, high, execution);
            // Out of probes: take a limit unverified; the final probe checks the whole assignment.
            if (_probes >= MaxFrameProbes - 1) (high, _probesExhausted) = (measured is null ? Unmeasured(index, execution, high) : candidate, true);
            for (int attempt = 0; (proof || attempt < 8) && _probes < MaxFrameProbes - 1; attempt++)
            {
                _frames[index] = WithGas(frame, execution ? candidate : frame.ExecutionGasLimit, execution ? frame.StateGasLimit : candidate);
                if (TryProbe(index, atUpperLimits: false) && (proofGas is null || _tracer.ProofGas is not null))
                {
                    high = candidate;
                    if (!proof && measured is null && _receipts is not null)
                    {
                        measured = _receipts[index];
                        low = Math.Max(low, Math.Min(Used(measured, execution), high));
                        candidate = Optimistic(low, high, execution);
                        if (candidate < high) continue;
                    }
                }
                else low = candidate + 1;
                if (low >= high || high - low <= high * (ulong)_errorMargin / 10000) break;
                candidate = low + (high - low) / 2;
            }
            _frames[index] = WithGas(frame, execution ? high : frame.ExecutionGasLimit, execution ? frame.StateGasLimit : high);
            if (execution) _reservations[index].ExecutionLowerBound = low;
            else _reservations[index].StateLowerBound = low;
        }

        // Without a measurement, a frame keeps its reservation plus an even part of the slack among the frames still
        // to come that outgrew the even split, since only those may need more than their reservation.
        private ulong Unmeasured(int index, bool execution, ulong high)
        {
            ulong reserve = Math.Min(execution ? _reservations[index].Execution : _reservations[index].State, high);
            if (!_reservations[index].OutgrewSplit) return reserve;
            ulong outgrown = 0;
            for (int i = index; i < _frames.Length; i++)
                if (_reservations[i].OutgrewSplit && (execution ? _fillExecution[i] : _fillState[i])) outgrown++;
            return reserve + (high - reserve) / outgrown;
        }

        // Frames up to and including index must succeed. At its upper limits a later frame may fail, since it holds
        // only a reservation until its own turn and may react to the gas it has; a smaller limit must not change that.
        private bool TryProbe(int index, bool atUpperLimits)
        {
            bool succeeded = Probe(index);
            (int? Frame, EvmExceptionType? Error) failure = (_tracer.FailedFrame, _tracer.FrameError);
            bool reservationBound = failure.Frame > index && (atUpperLimits || failure == _reservationFailure);
            if (!succeeded && !reservationBound) return false;
            if (atUpperLimits) _reservationFailure = failure;
            _receipts = _tracer.Receipts;
            return true;
        }

        /// <summary>The error <see cref="TryMinimizeFrames"/> reports for a failed probe of frame <paramref name="index"/>.</summary>
        private readonly string ProbeFailure(int index) =>
            _capLimited && _tracer.FailedFrame == index && _tracer.FrameError == EvmExceptionType.OutOfGas
                ? CannotEstimateGasExceeded
                : ProbeError();

        /// <param name="targetIndex">The frame whose verifier cost to measure, or null for a whole-transaction probe.</param>
        /// <param name="verifying">Whether this is the final probe, which checks normal gas reservation and payment.</param>
        /// <returns>Whether the probe ran every frame successfully.</returns>
        private bool Probe(int? targetIndex = null, bool verifying = false)
        {
            _token.ThrowIfCancellationRequested();
            _probes++;
            Transaction probe = new();
            _tx.CopyTo(probe, copyHash: false);
            probe.GasLimit = FrameTxValidation.TotalGasLimit(_frames);
            if (_maxFeeAt is not null)
            {
                probe.MaxFee = !FrameTxValidation.TryCalculateGasBudget(probe, _spec, out _, out _, out ulong maxGas)
                    ? FrameTxValidation.MaxAllowedFee
                    : verifying ? _maxFeeAt(maxGas) : SearchMaxFee(maxGas);
                if (!verifying) probe.GasPrice = _searchTip;
            }
            _probeHeader.GasUsed = 0;
            _tracer.Clear(targetIndex);
            _processor.SetBlockExecutionContext(in _probeContext);
            ExecutionOptions options = ExecutionOptions.CommitAndRestore;
            if (!verifying) options |= ExecutionOptions.FrameGasEstimation;
            _lastResult = _processor.Process(probe, _probeTracer, options);
            LastProbeReverted = _lastResult.TransactionExecuted && _tracer.FrameError == EvmExceptionType.Revert;
            return _lastResult.GetErrorMessage(_tracer.Error) is null && _tracer.FailedFrame is null && _tracer.Receipts is not null;
        }

        /// <summary>Describes why the last probe failed; formatted only when a failure is reported.</summary>
        private readonly string ProbeError() =>
            _lastResult.GetErrorMessage(_tracer.Error)
            ?? (_tracer.FailedFrame is { } index ? $"frame {index} failed: {_tracer.FrameError}" : "frame transaction simulation failed");
    }

    private sealed class FrameEstimateTracer : CallOutputTracer, IFrameTxReceiptTracer, IContractProofTracer
    {
        private int? _targetIndex;

        public ulong? ProofGas { get; private set; }

        public void ReportContractProof(int frameIndex, ulong gasUsed)
        {
            if (frameIndex == _targetIndex) ProofGas = gasUsed;
        }

        public TxFrameReceipt[]? Receipts { get; private set; }
        public int? FailedFrame { get; private set; }
        public EvmExceptionType? FrameError { get; private set; }
        public void ReportFrameEnd(int frameIndex, EvmExceptionType? error)
        {
            if (error is not null && FailedFrame is null)
            {
                FailedFrame = frameIndex;
                FrameError = error;
            }
        }
        public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts) => Receipts = frameReceipts;

        public void Clear(int? targetIndex)
        {
            Reset();
            _targetIndex = targetIndex;
            ProofGas = null;
            Receipts = null;
            FailedFrame = null;
            FrameError = null;
        }
    }
}
