// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

public partial class ParityLikeTxTracer : IFrameTxReceiptTracer
{
    private readonly IReleaseSpec? _spec;
    private FrameTxTraceBuilder? _frameTx;

    private FrameTxTraceBuilder? CreateFrameTxTraceBuilder(Transaction? tx) =>
        tx?.Type == TxType.FrameTx && IsTracingActions ? new FrameTxTraceBuilder(this, tx) : null;

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFrameEnd(int frameIndex, EvmExceptionType? error) =>
        _frameTx?.ReportFrameEnd(frameIndex, error);

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFrameCodelessTarget() =>
        _frameTx?.ReportFrameCodelessTarget();

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts) =>
        _frameTx?.ReportFrameTxReceipt(frameReceipts);

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex) =>
        _frameTx?.ReportFramesRolledBack(fromFrameIndex, toFrameIndex);

    /// <summary>The synthetic transaction root's error when a frame failed, which is an aggregate status rather than a rollback of every sibling frame.</summary>
    internal const string FrameTxFailedError = "frame failed";

    /// <summary>The synthetic transaction root's error when an EIP-7906 ASSERT frame reverted.</summary>
    internal const string AssertFrameRevertedError = "ASSERT frame reverted";

    /// <summary>The error recorded for an EIP-8141 frame that was skipped after an earlier failure.</summary>
    internal const string SkippedFrameError = "frame skipped";

    internal static bool IsFrameTxAggregateRootError(string? error) =>
        error is FrameTxFailedError or AssertFrameRevertedError;

    /// <summary>Roots an EIP-8141 frame transaction's trace in one synthetic transaction call whose children are its frames.</summary>
    /// <remarks>
    /// A frame transaction has no single top-level call: each frame is its own top-level invocation. Frame <c>i</c> sits
    /// at trace address <c>[i]</c>; frames that never entered the VM are rebuilt from the transaction once the receipts
    /// are reported, with a frame's gas and gasUsed being its limit and its receipt's spend, as in callTracer. In the
    /// vmTrace, each frame that ran hangs off a synthetic operation of the root, as a callee hangs off its CALL: its
    /// <c>pc</c> is the frame index, its <c>cost</c> the frame's gas limit and its <c>ex.used</c> that limit less the
    /// receipt's gasUsed, per the execution-apis frame transaction trace profile.
    /// </remarks>
    private sealed class FrameTxTraceBuilder(ParityLikeTxTracer tracer, Transaction tx)
    {
        /// <summary>The root's error when a frame failed, which the receipt reports as a failed transaction.</summary>
        private const string FrameFailedError = FrameTxFailedError;

        private readonly TxFrame[] _frames = tx.Frames ?? [];
        private ParityTraceAction? _root;
        private ParityTraceAction? _lastFrameAction;
        private ParityVmOperationTrace? _lastFrameOperation;
        private ParityVmOperationTrace?[]? _frameOperations;
        private ParityTraceAction?[]? _frameActions;
        private EvmExceptionType?[]? _frameErrors;
        private TxFrameReceipt[]? _frameReceipts;
        private bool _framesOrdered;
        private bool _targetCodeless;

        public void EnsureRoot()
        {
            if (_root is not null) return;
            _root = CreateRoot();
            tracer.PushAction(_root);
        }

        public void CloseRoot()
        {
            if (_root is not null && tracer._currentAction == _root)
            {
                tracer.PopAction();
            }
        }

        public void MarkSucceeded(in GasConsumed gasSpent)
        {
            EnsureRoot();
            CloseRoot();
            _root!.Result!.GasUsed = gasSpent.SpentGas;
            // The processor marks an included frame transaction successful whatever its frames did; its receipt
            // derives the status from the frames instead.
            if (_frameReceipts is not null && TxFrameReceipt.AggregateStatus(_frameReceipts) != TxFrameReceipt.StatusSuccess)
            {
                _root.Error = FrameFailedError;
            }
        }

        public void MarkFailed(in GasConsumed gasSpent, byte[] output, string? error)
        {
            EnsureRoot();
            CloseRoot();
            // A frame transaction fails at the transaction level, so the reason is the root's; its figures stay.
            _root!.Error = error;
            _root.Result!.GasUsed = gasSpent.SpentGas;
            _root.Result.Output = output;
        }

        public void OnChildPushed(ParityTraceAction parent, ParityTraceAction child)
        {
            if (parent != _root) return;

            // A frame is a top-level invocation, so a precompile frame is kept like a top-level precompile call.
            child.IncludeInTrace = true;
            _lastFrameAction = child;
            if (tracer.IsTracingInstructions)
            {
                AddFrameOperation(child);
            }
        }

        public void OnPopped(ParityTraceAction action)
        {
            if (!IsFrame(action) || !tracer.IsTracingInstructions) return;
            // A frame is not an operation of its caller, so no call's gas carries over to the next frame's first one.
            tracer._treatGasParityStyle = false;
            if (_targetCodeless)
            {
                _targetCodeless = false;
                DropLastFrameOperation();
                return;
            }

            // The gas the VM left until a receipt reports the frame's spend: a frame that halted exceptionally has no
            // result and consumed all its gas; a reverted one keeps its result.
            _lastFrameOperation?.Used = action.Result is null ? 0 : action.Gas - action.Result.GasUsed;
        }

        private bool IsFrame(ParityTraceAction action) => _root is not null && action.TraceAddress.Length == 1;

        /// <summary>A frame whose target has no code has no operation; one that delegates to an account without code
        /// or halts on its first instruction keeps it.</summary>
        public void ReportFrameCodelessTarget() => _targetCodeless = true;

        private void DropLastFrameOperation()
        {
            List<ParityVmOperationTrace> ops = tracer._currentVmTrace.Ops;
            ops.Remove(_lastFrameOperation!);
            _lastFrameOperation = null;
            tracer._currentOperation = ops.Count == 0 ? null : ops[^1];
        }

        private void AddFrameOperation(ParityTraceAction frame)
        {
            _lastFrameOperation = new ParityVmOperationTrace { Pc = frame.TraceAddress.AsSpan()[0], Cost = frame.Gas, Push = [] };
            tracer._currentVmTrace.Ops.Add(_lastFrameOperation);
            tracer._currentOperation = _lastFrameOperation;
        }

        public void ReportFrameEnd(int frameIndex, EvmExceptionType? error)
        {
            _targetCodeless = false;
            if ((uint)frameIndex >= (uint)_frames.Length) return;

            _frameActions ??= new ParityTraceAction?[_frames.Length];
            _frameErrors ??= new EvmExceptionType?[_frames.Length];
            _frameActions[frameIndex] = _lastFrameAction;
            _frameErrors[frameIndex] = error;
            _lastFrameAction = null;
            if (_lastFrameOperation is not null)
            {
                _lastFrameOperation.Pc = frameIndex;
                _lastFrameOperation.Cost = _frames[frameIndex].ExecutionGasLimit;
                _lastFrameOperation.Op = _frames[frameIndex].IsStatic ? Instruction.STATICCALL : Instruction.CALL;
                _frameOperations ??= new ParityVmOperationTrace?[_frames.Length];
                _frameOperations[frameIndex] = _lastFrameOperation;
                _lastFrameOperation = null;
            }
        }

        public void ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex)
        {
            if (fromFrameIndex > toFrameIndex) return;
            // Only populate TraceStore/query metadata when Precompiles capture is enabled,
            // keeping public trace_* / trace_simulateV1 JSON responses unchanged.
            if (tracer._trace.Precompiles is null) return;
            List<int> rolledBack = tracer._trace.RolledBackFrames ??= [];
            rolledBack.Add(fromFrameIndex);
            rolledBack.Add(toFrameIndex);
        }

        public void ReportFrameTxReceipt(TxFrameReceipt[] frameReceipts)
        {
            // The validation-prefix simulation reports no receipts, which pin no frame's outcome.
            if (frameReceipts.Length == 0 || _framesOrdered) return;
            _framesOrdered = true;
            _frameReceipts = frameReceipts;

            EnsureRoot();
            int frameCount = Math.Min(frameReceipts.Length, _frames.Length);
            int dispatchedCount = _root!.Subtraces.Count;
            int[]? precompileFrameMap = null;
            if (tracer._trace.Precompiles is { Count: > 0 } && dispatchedCount > 0)
            {
                precompileFrameMap = new int[dispatchedCount];
                for (int k = 0; k < dispatchedCount; k++) precompileFrameMap[k] = k;
            }

            // The processor reports every frame's end before the receipts, so each dispatched frame is claimed here.
            List<ParityTraceAction> ordered = [with(frameCount)];
            for (int i = 0; i < frameCount; i++)
            {
                ParityTraceAction? action = _frameActions?[i];
                if (action is null)
                {
                    action = BuildUndispatchedFrameAction(_frames[i], frameReceipts[i], _frameErrors?[i]);
                    _root!.Subtraces.Add(action);
                }
                else if (precompileFrameMap is not null)
                {
                    int oldPos = action.TraceAddress.AsSpan()[0];
                    if ((uint)oldPos < (uint)precompileFrameMap.Length)
                    {
                        precompileFrameMap[oldPos] = i;
                    }
                }
                action.Gas = _frames[i].ExecutionGasLimit;
                if (action.Result is not null)
                {
                    action.Result.GasUsed = frameReceipts[i].ExecutionGasUsed;
                }
                else if (tracer._trace.Precompiles is not null && frameReceipts[i].ExecutionGasUsed > 0)
                {
                    action.ExecutionGasUsed = frameReceipts[i].ExecutionGasUsed;
                }
                if (_frameOperations?[i] is { } operation)
                {
                    operation.Used = operation.Cost > frameReceipts[i].ExecutionGasUsed ? operation.Cost - frameReceipts[i].ExecutionGasUsed : 0;
                }

                MoveToFramePosition(action, i);
                ordered.Add(action);
            }

            if (precompileFrameMap is not null && tracer._trace.Precompiles is { Count: > 0 } precompiles)
            {
                foreach (ParityTraceAction precompile in precompiles)
                {
                    Span<int> path = precompile.TraceAddress.AsSpan();
                    if (!path.IsEmpty && (uint)path[0] < (uint)precompileFrameMap.Length)
                    {
                        path[0] = precompileFrameMap[path[0]];
                    }
                }
            }

            _root!.Subtraces = ordered;
        }

        private ParityTraceAction CreateRoot()
        {
            ParityTraceAction action = tracer.CreateRetainedAction();
            action.Type = "call";
            action.CallType = "call";
            action.From = tx.SenderAddress;
            action.To = Eip8141Constants.EntryPointAddress;
            action.Input = CappedArray<byte>.Empty;
            // GasLimit carries only the frame limits, short of the intrinsic gas the transaction also spends.
            action.Gas = tracer._spec is not null && FrameTxValidation.TryCalculateGasBudget(tx, tracer._spec, out _, out _, out ulong maxGas)
                ? maxGas
                : tx.GasLimit;
            return action;
        }

        private ParityTraceAction BuildUndispatchedFrameAction(TxFrame frame, TxFrameReceipt receipt, EvmExceptionType? error)
        {
            ParityTraceAction action = tracer.CreateRetainedAction();
            try
            {
                action.TraceAddress = tracer.CreateRetainedTraceAddress(1);
                action.Input = tracer.CopyActionInput(frame.Data);
            }
            catch (TraceDataLimitExceededException)
            {
                tracer.ReturnExcludedAction(action);
                throw;
            }
            action.Type = "call";
            action.CallType = frame.IsStatic ? "staticcall" : "call";
            action.From = frame.Mode == FrameMode.Sender ? tx.SenderAddress : Eip8141Constants.EntryPointAddress;
            action.To = frame.Target ?? tx.SenderAddress;
            action.Value = frame.Value;
            action.Error = receipt.Status switch
            {
                TxFrameReceipt.StatusSuccess => null,
                TxFrameReceipt.StatusSkipped => SkippedFrameError,
                _ => GetErrorDescription(error ?? EvmExceptionType.Revert)
            };

            if (action.Error is null)
            {
                action.Result!.Output = [];
            }
            else
            {
                action.Result = null;
            }

            return action;
        }

        private static void MoveToFramePosition(ParityTraceAction action, int position)
        {
            Span<int> traceAddress = action.TraceAddress.AsSpan();
            if (traceAddress[0] == position) return;
            traceAddress[0] = position;
            foreach (ParityTraceAction subtrace in action.Subtraces)
            {
                MoveToFramePosition(subtrace, position);
            }
        }
    }
}
