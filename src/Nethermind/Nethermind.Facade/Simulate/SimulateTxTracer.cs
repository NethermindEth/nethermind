// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Int256;
using Log = Nethermind.Facade.Proxy.Models.Simulate.Log;

namespace Nethermind.Facade.Simulate;

public sealed class SimulateTxTracer : TxTracer, IFrameTxReceiptTracer
{
    private readonly Hash256 _currentBlockHash;
    private readonly ulong _currentBlockNumber;
    private readonly ulong _currentBlockTimestamp;
    private readonly ulong _txIndex;
    private readonly ulong _logIndexStart;
    private readonly List<LogEntry> _logs;
    private readonly Transaction _tx;
    private readonly bool _isTracingTransfers;
    private List<Log>? _frameTxLogs;
    private FrameResult[]? _frameResults;
    private EvmExceptionType?[]? _frameErrors;
    private Address? _payer;
    private byte[]?[]? _frameOutputs;
    private int[]? _frameLogCounts;
    private byte[]? _frameOutput;
    private int[]? _frameLogStarts;
    private int _framesEnded;
    private int _frameLogEnd;
    private Stack<int>? _callLogStarts;
    private EvmExceptionType? _frameError;

    public SimulateTxTracer(
        bool isTracingTransfers,
        Transaction tx,
        ulong currentBlockNumber,
        Hash256 currentBlockHash,
        ulong currentBlockTimestamp,
        ulong txIndex,
        ulong logIndexStart)
    {
        // Note: Tx hash will be mutated as tx is modified while processing the block
        _tx = tx;
        _currentBlockNumber = currentBlockNumber;
        _currentBlockHash = currentBlockHash;
        _currentBlockTimestamp = currentBlockTimestamp;
        _txIndex = txIndex;
        _logIndexStart = logIndexStart;
        _isTracingTransfers = isTracingTransfers;
        IsTracingReceipt = true;
        // Call tracing turns off EVM fast paths, so it is kept only where the result needs it: synthetic transfer
        // logs, frame results, and creations, whose address collision fails with no action to report its error.
        bool isTracingCalls = isTracingTransfers || tx.SupportsFrames || tx.IsContractCreation;
        IsTracingLogs = isTracingCalls;
        IsTracingActions = isTracingCalls;
        _logs = [];
    }

    public SimulateCallResult? TraceResult { get; set; }

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
        // Logs and synthetic transfers emitted by a reverted call frame do not survive in the transaction result.
        (_callLogStarts ??= new Stack<int>()).Push(_logs.Count);
        if (!_isTracingTransfers) return;
        // DELEGATECALL reports the caller's value without moving it, and CALLCODE
        // credits its value back to the caller, so neither moves ether.
        if (callType is ExecutionType.DELEGATECALL or ExecutionType.CALLCODE) return;
        if (!value.IsZero)
        {
            _logs.Add(TransferLog.CreateSimulateTransfer(from, to, value));
        }
    }

    public override void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        base.ReportSelfDestruct(address, balance, refundAddress);
        if (!_isTracingTransfers) return;
        if (!balance.IsZero)
        {
            _logs.Add(TransferLog.CreateSimulateTransfer(address, refundAddress, balance));
        }
    }

    public override void ReportLog(LogEntry log)
    {
        base.ReportLog(log);
        _logs.Add(log);
    }

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
    {
        // The validation-prefix simulation reports an empty set, which pins no frame's outcome.
        if (frameReceipts.Length == 0) return;

        _payer = payer;
        // Built once so the call's logs and each frame's slice share instances that ReapplyBlockHash updates.
        _frameTxLogs = BuildLogs();
        int logOffset = 0;
        _frameResults = new FrameResult[frameReceipts.Length];
        for (int i = 0; i < frameReceipts.Length; i++)
        {
            TxFrameReceipt receipt = frameReceipts[i];
            int logCount = _frameLogCounts?[i] ?? 0;
            byte[] output = _frameOutputs?[i] ?? [];
            _frameResults[i] = new FrameResult
            {
                Status = receipt.Status,
                GasUsed = receipt.GasUsed,
                ExecutionGasUsed = receipt.ExecutionGasUsed,
                StateGasUsed = receipt.StateGasUsed,
                Logs = _frameTxLogs.GetRange(logOffset, logCount),
                ReturnData = output,
                Error = receipt.Status == TxFrameReceipt.StatusFailure ? FrameError(_frameErrors?[i] ?? EvmExceptionType.Revert, output) : null
            };
            logOffset += logCount;
        }
    }

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFrameEnd(int frameIndex, EvmExceptionType? error)
    {
        _frameLogStarts ??= new int[_tx.Frames?.Length ?? 0];
        if ((uint)frameIndex >= (uint)_frameLogStarts.Length) return;

        // A skipped frame emits nothing, so it starts where the next frame to run does.
        for (; _framesEnded <= frameIndex; _framesEnded++)
        {
            _frameLogStarts[_framesEnded] = _frameLogEnd;
        }

        if (error is not null)
        {
            EvmExceptionType frameError = error == EvmExceptionType.None ? EvmExceptionType.Revert : error.Value;
            (_frameErrors ??= new EvmExceptionType?[_frameLogStarts.Length])[frameIndex] = frameError;
            // The first failed frame is the one the aggregate status fails on.
            _frameError ??= frameError;

            TruncateLogs(_frameLogStarts[frameIndex]);
        }

        _frameOutputs ??= new byte[]?[_frameLogStarts.Length];
        _frameLogCounts ??= new int[_frameLogStarts.Length];
        _frameOutputs[frameIndex] = _frameOutput;
        _frameLogCounts[frameIndex] = _logs.Count - _frameLogStarts[frameIndex];
        _frameOutput = null;
        _frameLogEnd = _logs.Count;
    }

    /// <inheritdoc/>
    void IFrameTxReceiptTracer.ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex)
    {
        if (_frameLogStarts is null || (uint)fromFrameIndex >= (uint)_framesEnded) return;

        if (_frameLogCounts is not null)
            Array.Clear(_frameLogCounts, fromFrameIndex, toFrameIndex - fromFrameIndex);
        TruncateLogs(_frameLogStarts[fromFrameIndex]);
        _frameLogEnd = _logs.Count;
    }

    private void TruncateLogs(int count) => _logs.RemoveRange(count, _logs.Count - count);

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        // The receipt logs exclude the logs of reverted call frames, as the reported logs do once their frames end.
        if (!IsTracingLogs) _logs.AddRange(logs);

        TraceResult = new SimulateCallResult
        {
            GasUsed = gasSpent.SpentGas,
            MaxUsedGas = gasSpent.EffectiveMaxUsedGas,
            ReturnData = _frameResults is { Length: > 0 } ? _frameResults[^1].ReturnData : output,
            FrameResults = _frameResults,
            Payer = _payer,
            Status = StatusCode.Success,
            Logs = _frameTxLogs ?? BuildLogs()
        };
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        byte[] failedFrameOutput = _frameResults?.FirstOrDefault(static frame => frame.Status == TxFrameReceipt.StatusFailure)?.ReturnData ?? [];
        TraceResult = new SimulateCallResult
        {
            GasUsed = gasSpent.SpentGas,
            MaxUsedGas = gasSpent.EffectiveMaxUsedGas,
            Error = new Error
            {
                Message = FailureMessage(error),
                // A frame transaction fails for the frame that failed, not for whichever call last errored.
                EvmException = _frameError ?? (IsTracingActions ? _exceptionType : TopLevelException(output, error)),
                // The processor reports no output for a frame transaction, so the revert data is the frame's own.
                Data = _frameError is null ? output : failedFrameOutput
            },
            ReturnData = failedFrameOutput,
            FrameResults = _frameResults,
            Payer = _payer,
            Status = StatusCode.Failure,
            // A failed frame transaction keeps the logs of the frames that committed, as its receipt does.
            Logs = _frameTxLogs ?? []
        };
    }

    private string FailureMessage(string? error) => _frameError is { } frameError && frameError != EvmExceptionType.Revert
        ? frameError.GetEvmExceptionDescription() ?? frameError.ToString()
        : error is TransactionSubstate.Revert ? "execution reverted" : "execution reverted: " + error;

    /// <summary>The error of a failed frame: a revert with its message and data, or another VM error's description.</summary>
    /// <remarks>Its code is assigned with the call's own error, by the RPC that maps exceptions to error codes.</remarks>
    private static Error FrameError(EvmExceptionType exception, byte[] output) => exception == EvmExceptionType.Revert
        ? new Error
        {
            Message = TransactionSubstate.BuildRevertMessage(output, TransactionSubstate.GetErrorMessage(output)),
            EvmException = exception,
            Data = output
        }
        : new Error
        {
            Message = exception.GetEvmExceptionDescription() ?? exception.ToString(),
            EvmException = exception
        };

    /// <summary>The exception that failed the top-level call, read from the failure the processor reports.</summary>
    /// <remarks>
    /// For a transaction traced without actions. A revert reports its output, or no output and the
    /// <see cref="TransactionSubstate.Revert"/> error. An exceptional halt reports no output and the
    /// <see cref="EvmExceptionTypeExtensions.FastToString"/> name of its exception.
    /// </remarks>
    private static EvmExceptionType TopLevelException(byte[] output, string? error) =>
        output.Length > 0 || error is TransactionSubstate.Revert ? EvmExceptionType.Revert
        : EvmExceptionTypeExtensions.FastParse(error);

    private List<Log> BuildLogs()
    {
        List<Log> logs = [with(_logs.Count)];
        for (int i = 0; i < _logs.Count; i++)
        {
            LogEntry entry = _logs[i];
            logs.Add(new Log
            {
                Address = entry.Address,
                Topics = entry.Topics,
                Data = entry.Data,
                LogIndex = _logIndexStart + (ulong)i,
                TransactionHash = _tx.Hash!,
                TransactionIndex = _txIndex,
                BlockHash = _currentBlockHash,
                BlockNumber = _currentBlockNumber,
                BlockTimestamp = _currentBlockTimestamp
            });
        }

        return logs;
    }

    private EvmExceptionType _exceptionType = EvmExceptionType.None;

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        base.ReportActionEnd(gas, output);
        if (_callLogStarts is not null && _callLogStarts.TryPop(out _) && _callLogStarts.Count == 0 && _tx.SupportsFrames)
            _frameOutput = output.ToArray();
    }

    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        base.ReportActionEnd(gas, deploymentAddress, deployedCode);
        _callLogStarts?.TryPop(out _);
    }

    public override void ReportActionError(EvmExceptionType evmExceptionType)
    {
        base.ReportActionError(evmExceptionType);
        _exceptionType = evmExceptionType;
        EndFailedCall(default);
    }

    public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output)
    {
        base.ReportActionRevert(gas, output);
        _exceptionType = EvmExceptionType.Revert;
        EndFailedCall(output);
    }

    private void EndFailedCall(ReadOnlyMemory<byte> output)
    {
        if (_callLogStarts is null || !_callLogStarts.TryPop(out int logStart)) return;

        TruncateLogs(logStart);
        if (_callLogStarts.Count == 0 && _tx.SupportsFrames)
        {
            _frameOutput = output.ToArray();
        }
    }
}
