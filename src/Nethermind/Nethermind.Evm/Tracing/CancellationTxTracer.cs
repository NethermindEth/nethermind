// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Evm.Tracing;

/// <summary>Checks cancellation in tracer callbacks, never between an instruction's start and its completion.</summary>
/// <remarks>Wrap the complete tracer graph so cancellation cannot interrupt delivery to sibling observers.</remarks>
public class CancellationTxTracer(ITxTracer innerTracer, CancellationToken token = default) : ITxTracer, ITxTracerWrapper, IInstructionTracingFilter, IFrameTxReceiptTracer, ITxOutputTracingFilter
{
    private readonly bool _isTracingReceipt;
    private readonly bool _isTracingActions;
    private readonly bool _isTracingOpLevelStorage;
    private readonly bool _isTracingMemory;
    private readonly bool _isTracingInstructions;

    private readonly bool _isTracingRefunds;
    private readonly bool _isTracingReturnData;
    private readonly bool _isTracingCode;
    private readonly bool _isTracingStack;
    private readonly bool _isTracingState;
    private readonly bool _isTracingStorage;
    private readonly bool _isTracingBlockHash;
    private readonly bool _isTracingBlockAccess;
    private readonly bool _isTracingFees;
    private readonly bool _isTracingOpLevelLogs;

    // Resolved through the wrapper chain: a tracer that finds the frame hooks on this one stops looking deeper.
    private IFrameTxReceiptTracer? _frameTxTracer = IFrameTxReceiptTracer.FindIn(innerTracer);

    /// <inheritdoc/>
    public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts) =>
        _frameTxTracer?.ReportFrameTxReceipt(payer, frameReceipts);

    /// <inheritdoc/>
    public void ReportFrameEnd(int frameIndex, EvmExceptionType? error)
    {
        token.ThrowIfCancellationRequested();
        _frameTxTracer?.ReportFrameEnd(frameIndex, error);
    }

    /// <inheritdoc/>
    public void ReportFrameCodelessTarget() =>
        _frameTxTracer?.ReportFrameCodelessTarget();

    /// <inheritdoc/>
    public void ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex) =>
        _frameTxTracer?.ReportFramesRolledBack(fromFrameIndex, toFrameIndex);

    /// <summary>Rewraps this tracer around <paramref name="tracer"/> so a block tracer can reuse it for its next transaction.</summary>
    internal void Reset(ITxTracer tracer)
    {
        innerTracer = tracer;
        _frameTxTracer = IFrameTxReceiptTracer.FindIn(tracer);
    }

    public ITxTracer InnerTracer => innerTracer;

    public UInt256 InstructionMask => !_isTracingInstructions && !_isTracingStack && !_isTracingMemory && !_isTracingReturnData
        && innerTracer is IInstructionTracingFilter filter
        ? filter.InstructionMask
        : UInt256.MaxValue;

    /// <inheritdoc/>
    public bool IsTracingOutput => innerTracer is not ITxOutputTracingFilter { IsTracingOutput: false };

    public bool IsCancelable => true;
    public bool IsCancelled => token.IsCancellationRequested;

    public bool IsTracingReceipt
    {
        get => _isTracingReceipt || innerTracer.IsTracingReceipt;
        init => _isTracingReceipt = value;
    }

    public bool IsCollectingLogs => _isTracingReceipt || innerTracer.IsCollectingLogs;

    public bool IsTracingActions
    {
        get => _isTracingActions || innerTracer.IsTracingActions;
        init => _isTracingActions = value;
    }

    public bool IsTracingOpLevelStorage
    {
        get => _isTracingOpLevelStorage || innerTracer.IsTracingOpLevelStorage;
        init => _isTracingOpLevelStorage = value;
    }

    public bool IsTracingMemory
    {
        get => _isTracingMemory || innerTracer.IsTracingMemory;
        init => _isTracingMemory = value;
    }

    public bool IsTracingInstructions
    {
        get => _isTracingInstructions || innerTracer.IsTracingInstructions;
        init => _isTracingInstructions = value;
    }

    public bool IsTracingRefunds
    {
        get => _isTracingRefunds || innerTracer.IsTracingRefunds;
        init => _isTracingRefunds = value;
    }

    public bool IsTracingReturnData
    {
        get => _isTracingReturnData || innerTracer.IsTracingReturnData;
        init => _isTracingReturnData = value;
    }

    public bool IsTracingCallOutputMemory => innerTracer.IsTracingCallOutputMemory;

    public bool IsTracingCode
    {
        get => _isTracingCode || innerTracer.IsTracingCode;
        init => _isTracingCode = value;
    }

    public bool IsTracingStack
    {
        get => _isTracingStack || innerTracer.IsTracingStack;
        init => _isTracingStack = value;
    }

    // Pushes are also cancellation points while the inner tracer traces no instructions.
    public bool IsTracingStackPushes => innerTracer.IsTracingInstructions ? innerTracer.IsTracingStackPushes : _isTracingInstructions;

    public bool IsTracingState
    {
        get => _isTracingState || innerTracer.IsTracingState;
        init => _isTracingState = value;
    }

    public bool IsTracingStorage
    {
        get => _isTracingStorage || innerTracer.IsTracingStorage;
        init => _isTracingStorage = value;
    }

    public bool IsTracingBlockHash
    {
        get => _isTracingBlockHash || innerTracer.IsTracingBlockHash;
        init => _isTracingBlockHash = value;
    }

    public bool IsTracingAccess
    {
        get => _isTracingBlockAccess || innerTracer.IsTracingAccess;
        init => _isTracingBlockAccess = value;
    }

    public bool IsTracingFees
    {
        get => _isTracingFees || innerTracer.IsTracingFees;
        init => _isTracingFees = value;
    }

    public bool IsTracingLogs
    {
        get => _isTracingOpLevelLogs || innerTracer.IsTracingLogs;
        init => _isTracingOpLevelLogs = value;
    }


    public void ReportBalanceChange(Address address, UInt256? before, UInt256? after)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingState)
        {
            innerTracer.ReportBalanceChange(address, before, after);
        }
    }

    public void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingState)
        {
            innerTracer.ReportCodeChange(address, before, after);
        }
    }

    public void ReportNonceChange(Address address, UInt256? before, UInt256? after)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingState)
        {
            innerTracer.ReportNonceChange(address, before, after);
        }
    }

    public void ReportAccountRead(Address address)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingState)
        {
            innerTracer.ReportAccountRead(address);
        }
    }

    public void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingStorage)
        {
            innerTracer.ReportStorageChange(storageCell, before, after);
        }
    }

    public void ReportStorageClear(Address address)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingStorage) innerTracer.ReportStorageClear(address);
    }

    public void ReportStorageRestore(in StorageCell storageCell, byte[] value)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingStorage) innerTracer.ReportStorageRestore(storageCell, value);
    }

    public void ReportStorageRead(in StorageCell storageCell)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingStorage)
        {
            innerTracer.ReportStorageRead(storageCell);
        }
    }

    public void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingReceipt)
        {
            innerTracer.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        }
    }

    public void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingReceipt)
        {
            innerTracer.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
        }
    }

    public void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.StartOperation(pc, opcode, gas, env);
        }
    }

    public void ReportOperationError(EvmExceptionType error)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportOperationError(error);
        }
    }

    public void ReportOperationRemainingGas(ulong gas)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportOperationRemainingGas(gas);
        }
    }

    public void ReportLog(LogEntry log)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingLogs)
        {
            innerTracer.ReportLog(log);
        }
    }

    public void SetOperationStack(TraceStack stack)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingStack)
        {
            innerTracer.SetOperationStack(stack);
        }
    }

    public void ReportStackPush(in ReadOnlySpan<byte> stackItem)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportStackPush(stackItem);
        }
    }

    public void ReportStackPush(byte stackItem)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportStackPush(stackItem);
        }
    }

    public void SetOperationMemory(TraceMemory memoryTrace)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingMemory)
        {
            innerTracer.SetOperationMemory(memoryTrace);
        }
    }

    public void SetOperationMemorySize(ulong newSize)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingMemory)
        {
            innerTracer.SetOperationMemorySize(newSize);
        }
    }

    public void SetOperationReturnData(ReadOnlySpan<byte> returnData)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingReturnData)
        {
            innerTracer.SetOperationReturnData(returnData);
        }
    }

    public void ReportMemoryChange(long offset, in ReadOnlySpan<byte> data)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportMemoryChange(offset, data);
        }
    }

    public void ReportMemoryChange(UInt256 offset, byte data)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportMemoryChange(offset, data);
        }
    }

    public void ReportOperationStorageChange(in ReadOnlySpan<byte> key, in ReadOnlySpan<byte> value)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportOperationStorageChange(key, value);
        }
    }

    public void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingOpLevelStorage)
        {
            innerTracer.SetOperationStorage(address, storageIndex, newValue, currentValue);
        }
    }

    public void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingOpLevelStorage)
        {
            innerTracer.LoadOperationStorage(address, storageIndex, value);
        }
    }

    public void SetOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingOpLevelStorage)
        {
            innerTracer.SetOperationTransientStorage(address, storageIndex, newValue, currentValue);
        }
    }

    public void LoadOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingOpLevelStorage)
        {
            innerTracer.LoadOperationTransientStorage(address, storageIndex, value);
        }
    }

    public void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportSelfDestruct(address, balance, refundAddress);
        }
    }

    public void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
        }
    }

    public void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportActionEnd(gas, output);
        }
    }

    public void ReportActionError(EvmExceptionType evmExceptionType)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportActionError(evmExceptionType);
        }
    }

    /// <inheritdoc/>
    public void ReportActionErrorDetails(string error) => ReportActionErrorDetails(error, actionOnly: false);

    /// <inheritdoc/>
    public void ReportActionErrorDetails(string error, bool actionOnly)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingActions)
        {
            if (actionOnly)
                innerTracer.ReportActionErrorDetails(error, actionOnly: true);
            else
                innerTracer.ReportActionErrorDetails(error);
        }
    }

    /// <inheritdoc/>
    public void ReportCodeDepositError(string error)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingActions)
            innerTracer.ReportCodeDepositError(error);
    }

    public void ReportActionRemainingGas(ulong gas)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportActionRemainingGas(gas);
        }
    }

    public void ReportPrecompileAccountRead(Address address)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportPrecompileAccountRead(address);
        }
    }

    public void ReportFeeRecipient(Address address)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportFeeRecipient(address);
        }
    }

    public void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
        ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportRejectedAction(gas, gasLeft, value, from, to, input, callType, error, isPrecompileCall);
        }
    }

    public void ReportActionRevert(ulong gasLeft, ReadOnlyMemory<byte> output)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportActionRevert(gasLeft, output);
        }
    }

    public void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingActions)
        {
            innerTracer.ReportActionEnd(gas, deploymentAddress, deployedCode);
        }
    }

    public void ReportBlockHash(Hash256 blockHash)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingBlockHash)
        {
            innerTracer.ReportBlockHash(blockHash);
        }
    }

    public void ReportByteCode(ReadOnlyMemory<byte> byteCode)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingCode)
        {
            innerTracer.ReportByteCode(byteCode);
        }
    }

    public void ReportGasUpdateForVmTrace(ulong refund, ulong gasAvailable)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingInstructions)
        {
            innerTracer.ReportGasUpdateForVmTrace(refund, gasAvailable);
        }
    }

    public void ReportRefund(long refund)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingRefunds)
        {
            innerTracer.ReportRefund(refund);
        }
    }

    public void ReportExtraGasPressure(ulong extraGasPressure)
    {
        ThrowIfCancellationRequestedUnlessTracingInstructions();
        if (innerTracer.IsTracingRefunds)
        {
            innerTracer.ReportExtraGasPressure(extraGasPressure);
        }
    }

    public void ReportAccess(IEnumerable<Address> accessedAddresses, IEnumerable<StorageCell> accessedStorageCells)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingAccess)
        {
            innerTracer.ReportAccess(accessedAddresses, accessedStorageCells);
        }
    }

    public void ReportFees(UInt256 fees, UInt256 burntFees)
    {
        token.ThrowIfCancellationRequested();
        if (innerTracer.IsTracingFees)
        {
            innerTracer.ReportFees(fees, burntFees);
        }
    }

    // With instruction tracing, StartOperation checks before every start it forwards, so callbacks that can fire
    // inside an instruction skip the check and cancellation cannot split a start from its completion.
    private void ThrowIfCancellationRequestedUnlessTracingInstructions()
    {
        if (!innerTracer.IsTracingInstructions)
            token.ThrowIfCancellationRequested();
    }

    public void Dispose() => innerTracer.Dispose();
}
