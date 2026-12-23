// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;

// The callTracer tracks all the call frames executed during a transaction, including depth 0.
// The result will be a nested list of call frames, resembling how the EVM works.
// They form a tree with the top-level call at root and sub-calls as children of the higher levels.
//
// TracerConfig options:
// onlyTopCall (default = false): Only the main (top-level) call will be processed to avoid any extra processing if only the main call info is required.
// withLog (default = false): Logs emitted during each call will also be collected and included in the result.
//
// An EIP-8141 frame transaction runs every frame as its own top-level invocation, so it has no single
// root call. Its trace is rooted in one synthetic transaction frame whose children are its frames, so
// that `calls[i]` is `tx.Frames[i]` and the result stays a single CallFrame for consumers that walk
// `calls`. Two deliberate divergences follow: onlyTopCall still returns that root with its frames as
// children, and a frame that never entered the VM is rendered from the transaction's frame list. Every
// frame's gas and gasUsed are its declared limit and its receipt's spend, so siblings read alike.
public sealed class NativeCallTracer : GethLikeNativeTxTracer, IFrameTxReceiptTracer, ITraceActionStateGas
{
    public const string CallTracer = "callTracer";
    internal const int CallFrameRetainedBytes = 256;
    internal const int LogEntryRetainedBytes = 128;

    /// <summary>The bytes a kept log is charged in one go: its entry, its data and its topics.</summary>
    internal static long RetainedLogBytes(int dataLength, int topicCount) =>
        LogEntryRetainedBytes + (long)dataLength + (long)topicCount * Keccak.Size;

    /// <summary>Error reported for a frame an unrolled atomic batch or a failed assertion never ran.</summary>
    private const string SkippedFrameError = "frame skipped";

    private readonly ulong _gasLimit;
    private readonly Hash256? _txHash;
    private readonly bool _isEip8037Enabled;
    private readonly bool _isFrameTx;
    private readonly Address? _sender;
    private readonly TxFrame[]? _frames;
    private readonly Transaction? _frameTx;
    private readonly Transaction? _creationTx;
    private readonly IReleaseSpec? _frameTxSpec;
    private readonly NativeCallTracerConfig _config;
    private readonly TraceDataBudget? _dataBudget;
    private readonly BlockLogIndex? _blockLogIndex;
    private readonly ArrayPoolList<NativeCallTracerCallFrame> _callStack;
    private readonly ArrayPoolList<ulong>? _logIndexAtEntry;
    private NativeCallTracerBuffer _buffer;

    private EvmExceptionType? _error;
    private NativeCallTracerCallFrame? _pendingSelfDestruct;
    private ulong _nextStateGasReservoir;
    private ulong _logIndexStart;
    private ulong _logIndex;
    private bool _framesCollapsed = false;
    private NativeCallTracerCallFrame?[]? _frameRoots;
    private EvmExceptionType?[]? _frameErrors;
    private TxFrameReceipt[]? _frameReceipts;
    private ulong?[]? _logIndexAfterFrame;
    private int _rootsClaimed;

    public NativeCallTracer(
        Transaction? tx,
        IReleaseSpec spec,
        GethTraceOptions options) : base(options)
    {
        IsTracingActions = true;
        IsTracingStack = false;
        IsTracingOpLevelStorage = false;
        IsTracingReturnData = false;
        _gasLimit = tx!.GasLimit;
        _txHash = tx.Hash;
        _isEip8037Enabled = spec.IsEip8037Enabled;
        _isFrameTx = tx.SupportsFrames;
        _sender = tx.SenderAddress;
        _frames = _isFrameTx ? tx.Frames : null;
        _frameTx = _isFrameTx ? tx : null;
        _creationTx = tx.IsContractCreation ? tx : null;
        _frameTxSpec = _isFrameTx ? spec : null;

        _config = NativeCallTracerConfig.FromJson(options.TracerConfig, EthereumJsonSerializer.JsonOptions);
        // Charged per transaction, so a streamed response can give the charges back once it has written the trace.
        _dataBudget = options.NativeTraceDataBudget?.CreateChild();
        _callStack = [with(1024)];

        if (_config.WithLog)
        {
            IsTracingLogs = true;
            _blockLogIndex = options.LogIndex;
            _logIndexStart = (ulong)(_blockLogIndex?.Next ?? 0);
            _logIndex = _logIndexStart;
            _logIndexAtEntry = [with(16)];
        }
    }

    public override bool IsTracingInstructions => false;

    public override GethLikeTxTrace BuildResult()
    {
        GethLikeTxTrace result = base.BuildResult();
        result.RetainedData = _dataBudget;

        CollapseFrameRoots();

        // CollapseFrameRoots folds a frame transaction's per-frame roots into one synthetic root.
        Debug.Assert(!_isFrameTx || _callStack.Count <= 1, $"Expected one collapsed root, found {_callStack.Count} frames.");

        if (_callStack.Count is not 0)
        {
            NativeCallTracerCallFrame firstCallFrame = _callStack[0];
            _callStack.RemoveAt(0);
            NativeCallTracerResult callTrace = new(firstCallFrame, ref _buffer);
            result.Disposable = callTrace;

            result.TxHash = _txHash;
            result.CustomTracerResult = callTrace;
        }

        result.TxHash = _txHash;

        return result;
    }

    public override void Dispose()
    {
        base.Dispose();

        // BuildResult already removed the frame it handed to the trace, so everything still here is ours.
        _callStack.DisposeRecursive();
        _pendingSelfDestruct?.Dispose();
        _logIndexAtEntry?.Dispose();
        _buffer.Release();
    }

    /// <inheritdoc/>
    public void ReportActionStateGasReservoir(ulong reservoir) => _nextStateGasReservoir = reservoir;

    /// <inheritdoc/>
    /// <remarks>A frame that reverts reports no state gas, so <see cref="ReportActionRevert"/> clears it.</remarks>
    public void ReportActionStateGasUsed(long stateGasUsed, ulong stateGasReservoir)
    {
        if (!_config.OnlyTopCall) _callStack[^1].StateGasUsed = stateGasUsed;
    }

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);

        _logIndexAtEntry?.Add(_logIndex);
        ulong stateGasReservoir = _nextStateGasReservoir;
        _nextStateGasReservoir = 0;

        if (_config.OnlyTopCall && Depth > 0)
            return;

        _dataBudget?.Add(CallFrameRetainedBytes + (long)input.Length);
        Instruction callOpcode = callType.ToInstruction();
        NativeCallTracerCallFrame callFrame = new()
        {
            Type = callOpcode,
            From = from,
            To = to,
            // A frame transaction's top-level invocations each carry their own limit; the whole
            // transaction's belongs to the synthetic root CollapseFrameRoots builds.
            Gas = Depth == 0 && !_isFrameTx ? _gasLimit : gas,
            StateGasReservoir = stateGasReservoir,
            Value = callOpcode == Instruction.STATICCALL ? null : value
        };
        // A top-level input is the transaction's own data; a nested one is a view into the caller's pooled memory.
        if (Depth == 0) callFrame.Input = input;
        else callFrame.Input = _buffer.Copy(input.Span);
        _callStack.Add(callFrame);
    }

    public override void ReportLog(LogEntry log)
    {
        base.ReportLog(log);

        ulong index = _logIndex++;
        if (_config.OnlyTopCall && Depth > 0)
            return;

        // A frame transaction running entirely through default code (an EOA sender's codeless
        // SENDER transfer) emits a log without any ReportAction, so the call stack can be empty.
        if (_callStack.Count == 0)
            return;

        _dataBudget?.Add(RetainedLogBytes(log.Data.Length, log.Topics.Length));
        NativeCallTracerCallFrame callFrame = _callStack[^1];

        NativeCallTracerLogEntry callLog = new(
            log.Address,
            log.Data,
            log.Topics,
            index,
            (ulong)callFrame.CallsSpan.Length);

        callFrame.Logs ??= [with(8)];
        callFrame.Logs.Add(callLog);
    }

    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        OnExit(gas, deployedCode);
        base.ReportActionEnd(gas, deploymentAddress, deployedCode);
    }

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        OnExit(gas, output);
        base.ReportActionEnd(gas, output);
    }

    /// <inheritdoc/>
    public override void ReportActionErrorDetails(string error)
    {
        if (_callStack.Count != 0 && (!_config.OnlyTopCall || Depth == 0))
            _callStack[^1].Error = error;
    }

    /// <inheritdoc/>
    /// <remarks>An exceptional halt consumes all of the frame's gas, so its <c>gasUsed</c> equals its <c>gas</c>.</remarks>
    public override void ReportActionError(EvmExceptionType evmExceptionType) => OnError(0, evmExceptionType);

    /// <summary>
    /// Like Geth, records a call or creation that failed its precheck or collided as a frame that failed with that
    /// error; a failed creation drops its <c>to</c>.
    /// </summary>
    public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to,
        ReadOnlyMemory<byte> input, ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
        OnError(gasLeft, error);
    }

    private void OnError(ulong gasLeft, EvmExceptionType error)
    {
        _error = error;
        OnExit(gasLeft, null, _error);
        base.ReportActionError(error);
    }

    public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output)
    {
        if (!_config.OnlyTopCall && _callStack.Count != 0) _callStack[^1].StateGasUsed = 0;
        _error = EvmExceptionType.Revert;
        OnExit(gas, output, _error);
        base.ReportActionRevert(gas, output);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The SELFDESTRUCT frame is added when the halted frame ends: the opcode can still run out of gas after this call,
    /// and Geth then reports no frame. Geth also reports the frame after the EIP-7708 transfer log, which so takes the
    /// frame's <c>position</c>.
    /// </remarks>
    public override void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        base.ReportSelfDestruct(address, balance, refundAddress);
        if (!_config.OnlyTopCall && _callStack.Count > 0)
        {
            _pendingSelfDestruct = new()
            {
                Type = Instruction.SELFDESTRUCT,
                From = address,
                To = refundAddress,
                Value = balance
            };
        }
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        _dataBudget?.Add(output.Length);
        base.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        _blockLogIndex?.Next = (int)_logIndexStart + logs.Length;

        CollapseFrameRoots();
        if (_callStack.Count == 0) return;
        NativeCallTracerCallFrame firstCallFrame = _callStack[0];
        firstCallFrame.GasUsed = gasSpent.SpentGas;
        firstCallFrame.Output = output;
        ApplyTwoDimensionalGas(firstCallFrame, in gasSpent);

        if (_config.WithLog)
        {
            ClearFailedLogs(firstCallFrame, parentFailed: false);
        }
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        _dataBudget?.Add(output?.Length ?? 0);
        base.MarkAsFailed(recipient, gasSpent, output!, error, stateRoot);
        _blockLogIndex?.Next = (int)_logIndexStart + KeptFrameLogCount();

        CollapseFrameRoots();
        if (_callStack.Count == 0 && _creationTx is not null && error == nameof(EvmExceptionType.TransactionCollision))
        {
            _dataBudget?.Add(CallFrameRetainedBytes + (long)_creationTx.Data.Length);
            // A creation colliding with an existing account fails before its frame starts; Geth still reports the frame.
            _error = EvmExceptionType.TransactionCollision;
            _callStack.Add(new NativeCallTracerCallFrame
            {
                Type = Instruction.CREATE,
                From = _sender,
                Gas = _gasLimit,
                StateGasReservoir = _nextStateGasReservoir,
                Value = _creationTx.Value,
                Input = _creationTx.Data
            });
        }

        if (_callStack.Count == 0) return;
        NativeCallTracerCallFrame firstCallFrame = _callStack[0];
        firstCallFrame.GasUsed = gasSpent.SpentGas;
        ApplyTwoDimensionalGas(firstCallFrame, in gasSpent);
        if (output is not null)
            firstCallFrame.Output = output;

        if (_isFrameTx)
        {
            // A frame transaction fails at the transaction level — an ASSERT frame failing before dispatch
            // reports no EVM error at all — so the reason the processor gives is the root's.
            firstCallFrame.Error = error ?? EvmExceptionType.Revert.GetEvmExceptionDescription();
        }
        else if (_error is not null)
        {
            EvmExceptionType errorType = _error.Value;
            MarkFrameFailed(firstCallFrame, errorType);
            if (errorType == EvmExceptionType.Revert)
            {
                // The error text already holds the decoded reason, except "revert", which reads the same for
                // undecodable data and for a decoded Error("revert"); only then, or with no text, decode the output.
                if (error is null or TransactionSubstate.Revert)
                    ProcessRevertReason(firstCallFrame, output);
                else
                    SetRevertReason(firstCallFrame, error);
            }
        }

        if (_config.WithLog)
        {
            if (_isFrameTx)
            {
                // The synthetic root's error is transaction-level, so it must not propagate: the committed
                // frames keep their logs as the receipt does, having been cleared against it already.
                foreach (NativeCallTracerCallFrame frameCallFrame in firstCallFrame.CallsSpan)
                {
                    ClearFailedLogs(frameCallFrame, parentFailed: false);
                }
            }
            else
            {
                ClearFailedLogs(firstCallFrame, parentFailed: true);
            }
        }
    }

    /// <inheritdoc/>
    public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
    {
        // The validation-prefix simulation reports an empty set, which pins no frame's outcome and so
        // must not collapse the result either.
        if (frameReceipts.Length == 0) return;

        _frameReceipts = frameReceipts;
        CollapseFrameRoots();
    }

    /// <inheritdoc/>
    public void ReportFrameEnd(int frameIndex, EvmExceptionType? error)
    {
        if (_frames is null || (uint)frameIndex >= (uint)_frames.Length) return;

        _frameRoots ??= new NativeCallTracerCallFrame?[_frames.Length];
        _frameErrors ??= new EvmExceptionType?[_frames.Length];
        _frameErrors[frameIndex] = error;

        if (_config.WithLog)
        {
            _logIndexAfterFrame ??= new ulong?[_frames.Length];
            _logIndexAfterFrame[frameIndex] = _logIndex;
        }

        // Only a frame that entered the VM pushed a root, and it pushed exactly one.
        if (_callStack.Count > _rootsClaimed)
        {
            _frameRoots[frameIndex] = _callStack[_rootsClaimed++];
        }
    }

    /// <inheritdoc/>
    public void ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex)
    {
        if (_logIndexAfterFrame is null) return;

        // The rolled-back frames keep their success status but lose their logs, so the frames after them
        // number from where the rollback started.
        _logIndex = LogIndexBeforeFrame(fromFrameIndex);
        for (int i = fromFrameIndex; i <= toFrameIndex && i < _logIndexAfterFrame.Length; i++)
        {
            _logIndexAfterFrame[i] = _logIndex;
        }
    }

    /// <summary>The log index left by the last frame before <paramref name="frameIndex"/> that ran; skipped frames
    /// report no end.</summary>
    private ulong LogIndexBeforeFrame(int frameIndex)
    {
        for (int i = Math.Min(frameIndex, _logIndexAfterFrame!.Length) - 1; i >= 0; i--)
        {
            if (_logIndexAfterFrame[i] is ulong logIndex) return logIndex;
        }

        return _logIndexStart;
    }

    /// <summary>Roots an EIP-8141 frame transaction's trace in one synthetic transaction frame whose
    /// children are its frames, in frame order.</summary>
    /// <remarks>A frame transaction has no single root call: each frame is its own top-level invocation, so
    /// without this every frame after the first is dropped from the result. Children come from the per-frame
    /// receipts rather than from the VM roots, because a frame that fails before dispatch — and a
    /// <c>VERIFY</c> frame running the default code — never enters the VM, and because only the receipt says
    /// which frames kept their logs. The synthetic root is the only frame carrying the transaction-wide gas
    /// figures. Idempotent, because both the receipt callbacks and <see cref="BuildResult"/> reach it.</remarks>
    private void CollapseFrameRoots()
    {
        if (!_isFrameTx || _framesCollapsed) return;
        _framesCollapsed = true;

        _dataBudget?.Add(CallFrameRetainedBytes);
        int frameCount = _frameReceipts is not null && _frames is not null && _frameRoots is not null
            ? Math.Min(_frameReceipts.Length, _frames.Length)
            : 0;
        if (_dataBudget is not null)
        {
            for (int i = 0; i < frameCount; i++)
            {
                if (_frameRoots![i] is not null) continue;
                _dataBudget.Add(CallFrameRetainedBytes + (long)_frames![i].Data.Length);
            }
        }

        NativeCallTracerCallFrame txCallFrame = new()
        {
            Type = Instruction.CALL,
            From = _sender,
            To = Eip8141Constants.EntryPointAddress,
            // Priced here rather than at construction: the processor measures the calldata the budget counts
            // only once it runs. GasLimit alone carries just the frame limits, short of the intrinsic gas.
            Gas = FrameTxValidation.TryCalculateGasBudget(_frameTx!, _frameTxSpec!, out _, out _, out ulong maxGas) ? maxGas : _gasLimit,
            Value = UInt256.Zero
        };

        int rootsTaken = 0;
        if (_frameReceipts is not null && _frames is not null && _frameRoots is not null)
        {
            rootsTaken = _rootsClaimed;
            for (int i = 0; i < frameCount; i++)
            {
                TxFrameReceipt frameReceipt = _frameReceipts[i];
                NativeCallTracerCallFrame frameCallFrame = _frameRoots[i] ?? BuildUndispatchedFrame(i, frameReceipt);

                // Uniform across dispatched and undispatched frames, where the VM's own figures would be the
                // execution dimension net of the pre-dispatch charges.
                frameCallFrame.Gas = _frames[i].ExecutionGasLimit;
                frameCallFrame.GasUsed = frameReceipt.ExecutionGasUsed;
                // Each frame is a top-level invocation, so only its receipt has its state gas.
                frameCallFrame.StateGasUsed = (long)frameReceipt.StateGasUsed;
                frameCallFrame.GasUsedIsRegular = true;

                if (_config.WithLog && frameReceipt.Logs.Length == 0)
                {
                    // The receipt is what the frame committed: an unrolled atomic batch and an ASSERT
                    // rollback both keep the frame's success status while dropping its logs.
                    ClearFailedLogs(frameCallFrame, parentFailed: true);
                }

                txCallFrame.Calls.Add(frameCallFrame);
            }
        }

        // Everything left over, so no root is dropped on a path that reports no receipts.
        for (int i = rootsTaken; i < _callStack.Count; i++)
        {
            txCallFrame.Calls.Add(_callStack[i]);
        }

        _callStack.Clear();
        _callStack.Add(txCallFrame);
    }

    /// <summary>Renders a frame that never entered the VM from the transaction's own frame list.</summary>
    private NativeCallTracerCallFrame BuildUndispatchedFrame(int frameIndex, TxFrameReceipt frameReceipt)
    {
        TxFrame frame = _frames![frameIndex];
        bool isStatic = frame.IsStatic;
        return new NativeCallTracerCallFrame
        {
            Type = isStatic ? Instruction.STATICCALL : Instruction.CALL,
            From = frame.Mode == FrameMode.Sender ? _sender : Eip8141Constants.EntryPointAddress,
            To = frame.Target ?? _sender,
            Value = isStatic ? null : frame.Value,
            Input = frame.Data,
            // A default-code VERIFY frame runs outside the VM, from its whole state gas limit.
            StateGasReservoir = frameReceipt.Status == TxFrameReceipt.StatusSuccess ? frame.StateGasLimit : 0,
            Error = UndispatchedFrameError(frameIndex, frameReceipt)
        };
    }

    private string? UndispatchedFrameError(int frameIndex, TxFrameReceipt frameReceipt) => frameReceipt.Status switch
    {
        TxFrameReceipt.StatusSuccess => null,
        TxFrameReceipt.StatusSkipped => SkippedFrameError,
        _ => (_frameErrors?[frameIndex] ?? EvmExceptionType.Revert).GetEvmExceptionDescription()
    };

    /// <summary>The logs a failed transaction's receipt still carries: an EIP-8141 transaction keeps its
    /// validation prefix's logs, every other failed transaction keeps none.</summary>
    private int KeptFrameLogCount()
    {
        int count = 0;
        foreach (TxFrameReceipt frameReceipt in _frameReceipts ?? [])
        {
            count += frameReceipt.Logs.Length;
        }

        return count;
    }

    private void ApplyTwoDimensionalGas(NativeCallTracerCallFrame firstCallFrame, in GasConsumed gasSpent)
    {
        if (!_isEip8037Enabled) return;

        firstCallFrame.Eip8037Gas = new TwoDimensionalGas(gasSpent.EffectiveBlockGas, gasSpent.BlockStateGas, gasSpent.GasRefund);
    }

    private void OnExit(ulong gas, ReadOnlyMemory<byte>? output, EvmExceptionType? error = null)
    {
        if (_pendingSelfDestruct is not null)
        {
            if (error is null)
            {
                _dataBudget?.Add(CallFrameRetainedBytes);
                _callStack[^1].Calls.Add(_pendingSelfDestruct);
            }
            else _pendingSelfDestruct.Dispose();
            _pendingSelfDestruct = null;
        }

        if (_logIndexAtEntry is not null)
        {
            // Logs of a halted frame never reach the receipt, so they do not consume an index.
            ulong logIndexAtEntry = _logIndexAtEntry[^1];
            _logIndexAtEntry.RemoveAt(_logIndexAtEntry.Count - 1);
            if (error is not null)
            {
                _logIndex = logIndexAtEntry;
            }
        }

        if (Depth == 0)
        {
            // Only a frame transaction reaches this with more frames to come; every other transaction's
            // root is finished by MarkAsSuccess/MarkAsFailed with the transaction-wide figures.
            if (_isFrameTx && _callStack.Count > 0)
            {
                NativeCallTracerCallFrame frameRoot = _callStack[^1];
                frameRoot.GasUsed = frameRoot.Gas - gas;
                ProcessOutput(frameRoot, output, error);
            }

            return;
        }

        if (!_config.OnlyTopCall && Depth > 0)
        {
            NativeCallTracerCallFrame callFrame = _callStack[^1];

            int size = _callStack.Count;
            if (size > 1)
            {
                callFrame.GasUsed = callFrame.Gas - gas;

                ProcessOutput(callFrame, output, error);

                _callStack.RemoveAt(size - 1);
                _callStack[^1].Calls.Add(callFrame);
            }
        }
    }

    /// <summary>Records an EVM halt on a call frame, for the root frame and the nested ones alike.</summary>
    /// <remarks>
    /// A CREATE, CREATE2 or TCREATE frame that halted deployed no contract, so its <c>to</c> is dropped —
    /// the execution-apis <c>CallFrame</c> schema requires it to be omitted there.
    /// A stack overflow uses Geth's text, which is always the same: no opcode grows the stack by more than one item,
    /// so it overflows only on a full stack of 1024 items against a limit of 1023.
    /// </remarks>
    private static void MarkFrameFailed(NativeCallTracerCallFrame callFrame, EvmExceptionType error)
    {
        callFrame.Error ??= error == EvmExceptionType.StackOverflow
            ? "stack limit reached 1024 (1023)"
            : error.GetEvmExceptionDescription();
        if (callFrame.Type is Instruction.CREATE or Instruction.CREATE2 or Instruction.TCREATE)
        {
            callFrame.To = null;
        }
    }

    private void ProcessOutput(NativeCallTracerCallFrame callFrame, ReadOnlyMemory<byte>? output, EvmExceptionType? error)
    {
        if (error is not null)
        {
            MarkFrameFailed(callFrame, error.Value);

            if (error == EvmExceptionType.Revert && output is { IsEmpty: false } revertOutput)
            {
                _dataBudget?.Add(revertOutput.Length);
                callFrame.Output = _buffer.Copy(revertOutput.Span);

                if (revertOutput.Length >= 4)
                {
                    ProcessRevertReason(callFrame, revertOutput.Span);
                }
            }
        }
        else
        {
            ReadOnlyMemory<byte> data = output.GetValueOrDefault();
            _dataBudget?.Add(data.Length);
            callFrame.Output = _buffer.Copy(data.Span);
        }
    }

    /// <summary>Sets the reason decoded from <c>Error(string)</c> or <c>Panic(uint256)</c> revert data, and none
    /// for any other data.</summary>
    private void ProcessRevertReason(NativeCallTracerCallFrame callFrame, ReadOnlySpan<byte> output)
    {
        string? reason;
        try
        {
            reason = TransactionSubstate.GetErrorMessage(output);
        }
        catch
        {
            reason = null;
        }
        SetRevertReason(callFrame, reason);
    }

    private void SetRevertReason(NativeCallTracerCallFrame callFrame, string? reason)
    {
        if (_dataBudget is { } budget)
        {
            int retained = (reason?.Length ?? 0) * sizeof(char);
            int previous = (callFrame.RevertReason?.Length ?? 0) * sizeof(char);
            if (retained > previous) budget.Add(retained - previous);
            else if (previous > retained) budget.Release(previous - retained);
        }
        callFrame.RevertReason = reason;
    }

    private void ClearFailedLogs(NativeCallTracerCallFrame callFrame, bool parentFailed)
    {
        bool failed = callFrame.Error is not null || parentFailed;
        if (failed && callFrame.Logs is { } logs)
        {
            if (_dataBudget is { } budget)
            {
                foreach (NativeCallTracerLogEntry log in logs.AsSpan())
                {
                    budget.Release(RetainedLogBytes(log.Data.Length, log.Topics.Length));
                }
            }
            logs.Dispose();
            callFrame.Logs = null;
        }

        foreach (NativeCallTracerCallFrame childCallFrame in callFrame.CallsSpan)
        {
            ClearFailedLogs(childCallFrame, failed);
        }
    }
}
