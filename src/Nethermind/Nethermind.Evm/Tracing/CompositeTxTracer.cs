// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Evm.Tracing;

public class CompositeTxTracer : ITxTracer, IInstructionTracingFilter, IFrameTxReceiptTracer, ITxOutputTracingFilter
{
    internal readonly ITxTracer[] _txTracers;

    public CompositeTxTracer(params ITxTracer[] txTracers) : this((IList<ITxTracer>)txTracers)
    {
    }

    public CompositeTxTracer(IList<ITxTracer> txTracers)
    {
        if (txTracers is not ITxTracer[] tracers)
        {
            tracers = new ITxTracer[txTracers.Count];
            txTracers.CopyTo(tracers, 0);
        }

        _txTracers = tracers;
        for (int index = 0; index < tracers.Length; index++)
        {
            ITxTracer t = tracers[index];
            IsCancelable |= t.IsCancelable;
            IsTracingState |= t.IsTracingState;
            IsTracingReceipt |= t.IsTracingReceipt;
            IsCollectingLogs |= t.IsCollectingLogs;
            IsTracingActions |= t.IsTracingActions;
            IsTracingOpLevelStorage |= t.IsTracingOpLevelStorage;
            IsTracingMemory |= t.IsTracingMemory;
            IsTracingInstructions |= t.IsTracingInstructions;
            IsTracingRefunds |= t.IsTracingRefunds;
            IsTracingReturnData |= t.IsTracingReturnData;
            IsTracingCallOutputMemory |= t.IsTracingCallOutputMemory;
            IsTracingCode |= t.IsTracingCode;
            IsTracingStack |= t.IsTracingStack;
            IsTracingStackPushes |= t.IsTracingStackPushes;
            IsTracingBlockHash |= t.IsTracingBlockHash;
            IsTracingStorage |= t.IsTracingStorage;
            IsTracingAccess |= t.IsTracingAccess;
            IsTracingFees |= t.IsTracingFees;
            IsTracingLogs |= t.IsTracingLogs;
        }
    }

    public bool IsCancelable { get; }

    public bool IsCancelled
    {
        get
        {
            for (int index = 0; index < _txTracers.Length; index++)
            {
                if (_txTracers[index].IsCancelled) return true;
            }

            return false;
        }
    }

    public bool IsTracingState { get; }
    public bool IsTracingStorage { get; }
    public bool IsTracingReceipt { get; }
    public bool IsCollectingLogs { get; }
    public bool IsTracingActions { get; }
    public bool IsTracingOpLevelStorage { get; }
    public bool IsTracingMemory { get; private set; }
    public bool IsTracingInstructions { get; }
    public bool IsTracingRefunds { get; }
    public bool IsTracingReturnData { get; }
    public bool IsTracingCallOutputMemory { get; }
    public bool IsTracingCode { get; }
    public bool IsTracingStack { get; private set; }
    public bool IsTracingStackPushes { get; }
    public bool IsTracingBlockHash { get; }
    public bool IsTracingAccess { get; }
    public bool IsTracingFees { get; }
    public bool IsTracingLogs { get; }

    public UInt256 InstructionMask
    {
        get
        {
            UInt256 mask = UInt256.Zero;
            for (int index = 0; index < _txTracers.Length; index++)
            {
                ITxTracer tracer = _txTracers[index];
                if (!tracer.IsTracingInstructions && !tracer.IsTracingStack && !tracer.IsTracingMemory && !tracer.IsTracingReturnData) continue;
                if (tracer is not IInstructionTracingFilter filter) return UInt256.MaxValue;
                mask |= filter.InstructionMask;
            }
            return mask;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Only the tracers that trace receipts get the output, so only they can read it.</remarks>
    public bool IsTracingOutput
    {
        get
        {
            for (int index = 0; index < _txTracers.Length; index++)
            {
                ITxTracer tracer = _txTracers[index];
                if (tracer.IsTracingReceipt && tracer is not ITxOutputTracingFilter { IsTracingOutput: false }) return true;
            }
            return false;
        }
    }

    public void ReportBalanceChange(Address address, UInt256? before, UInt256? after)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingState)
            {
                innerTracer.ReportBalanceChange(address, before, after);
            }
        }
    }

    public void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingState)
            {
                innerTracer.ReportCodeChange(address, before, after);
            }
        }
    }

    public void ReportNonceChange(Address address, UInt256? before, UInt256? after)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingState)
            {
                innerTracer.ReportNonceChange(address, before, after);
            }
        }
    }

    public void ReportAccountRead(Address address)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingState)
            {
                innerTracer.ReportAccountRead(address);
            }
        }
    }

    public void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingStorage)
            {
                innerTracer.ReportStorageChange(storageCell, before, after);
            }
        }
    }

    public void ReportStorageClear(Address address)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingStorage) innerTracer.ReportStorageClear(address);
        }
    }

    public void ReportStorageRestore(in StorageCell storageCell, byte[] value)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingStorage) innerTracer.ReportStorageRestore(storageCell, value);
        }
    }

    public void ReportStorageRead(in StorageCell storageCell)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingStorage)
            {
                innerTracer.ReportStorageRead(storageCell);
            }
        }
    }

    public void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingReceipt)
            {
                innerTracer.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
            }
        }
    }

    public void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingReceipt)
            {
                innerTracer.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
            }
        }
    }

    void IFrameTxReceiptTracer.ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingReceipt)
            {
                IFrameTxReceiptTracer.FindIn(innerTracer)?.ReportFrameTxReceipt(payer, frameReceipts);
            }
        }
    }

    void IFrameTxReceiptTracer.ReportFrameEnd(int frameIndex, EvmExceptionType? error)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            IFrameTxReceiptTracer.FindIn(_txTracers[index])?.ReportFrameEnd(frameIndex, error);
        }
    }

    void IFrameTxReceiptTracer.ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            IFrameTxReceiptTracer.FindIn(_txTracers[index])?.ReportFramesRolledBack(fromFrameIndex, toFrameIndex);
        }
    }

    public void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        bool tracingMemory = false;
        bool tracingStack = false;
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.StartOperation(pc, opcode, gas, env);
            }
            tracingMemory |= innerTracer.IsTracingMemory;
            tracingStack |= innerTracer.IsTracingStack;
        }
        IsTracingMemory = tracingMemory;
        IsTracingStack = tracingStack;
    }

    public void ReportOperationError(EvmExceptionType error)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportOperationError(error);
            }
        }
    }

    public void ReportOperationRemainingGas(ulong gas)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportOperationRemainingGas(gas);
            }
        }
    }

    public void ReportLog(LogEntry log)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingLogs)
            {
                innerTracer.ReportLog(log);
            }
        }
    }

    public void SetOperationStack(TraceStack stack)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingStack)
            {
                innerTracer.SetOperationStack(stack);
            }
        }
    }

    public void ReportStackPush(in ReadOnlySpan<byte> stackItem)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportStackPush(stackItem);
            }
        }
    }

    public void ReportStackPush(byte stackItem)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportStackPush(stackItem);
            }
        }
    }

    public void SetOperationMemory(TraceMemory memoryTrace)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingMemory)
            {
                innerTracer.SetOperationMemory(memoryTrace);
            }
        }
    }

    public void SetOperationMemorySize(ulong newSize)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingMemory)
            {
                innerTracer.SetOperationMemorySize(newSize);
            }
        }
    }

    public void SetOperationReturnData(ReadOnlySpan<byte> returnData)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingReturnData)
            {
                innerTracer.SetOperationReturnData(returnData);
            }
        }
    }

    public void ReportMemoryChange(long offset, in ReadOnlySpan<byte> data)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportMemoryChange(offset, data);
            }
        }
    }

    public void ReportMemoryChange(UInt256 offset, byte data)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportMemoryChange(offset, data);
            }
        }
    }

    public void ReportOperationStorageChange(in ReadOnlySpan<byte> key, in ReadOnlySpan<byte> value)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportOperationStorageChange(key, value);
            }
        }
    }

    public void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingOpLevelStorage)
            {
                innerTracer.SetOperationStorage(address, storageIndex, newValue, currentValue);
            }
        }
    }

    public void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingOpLevelStorage)
            {
                innerTracer.LoadOperationStorage(address, storageIndex, value);
            }
        }
    }

    public void SetOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingOpLevelStorage)
            {
                innerTracer.SetOperationTransientStorage(address, storageIndex, newValue, currentValue);
            }
        }
    }

    public void LoadOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingOpLevelStorage)
            {
                innerTracer.LoadOperationTransientStorage(address, storageIndex, value);
            }
        }
    }

    public void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportSelfDestruct(address, balance, refundAddress);
            }
        }
    }

    public void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
            }
        }
    }

    public void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportActionEnd(gas, output);
            }
        }
    }

    public void ReportActionError(EvmExceptionType evmExceptionType)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportActionError(evmExceptionType);
            }
        }
    }

    /// <inheritdoc/>
    public void ReportActionErrorDetails(string error) => ReportActionErrorDetails(error, actionOnly: false);

    /// <inheritdoc/>
    public void ReportActionErrorDetails(string error, bool actionOnly)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                if (actionOnly)
                    innerTracer.ReportActionErrorDetails(error, actionOnly: true);
                else
                    innerTracer.ReportActionErrorDetails(error);
            }
        }
    }

    /// <inheritdoc/>
    public void ReportCodeDepositError(string error)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
                innerTracer.ReportCodeDepositError(error);
        }
    }

    public void ReportActionRemainingGas(ulong gas)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportActionRemainingGas(gas);
            }
        }
    }

    public void ReportPrecompileAccountRead(Address address)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportPrecompileAccountRead(address);
            }
        }
    }

    public void ReportFeeRecipient(Address address)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportFeeRecipient(address);
            }
        }
    }

    public void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
        ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportRejectedAction(gas, gasLeft, value, from, to, input, callType, error, isPrecompileCall);
            }
        }
    }

    public void ReportActionRevert(ulong gasLeft, ReadOnlyMemory<byte> output)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportActionRevert(gasLeft, output);
            }
        }
    }

    public void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingActions)
            {
                innerTracer.ReportActionEnd(gas, deploymentAddress, deployedCode);
            }
        }
    }

    public void ReportBlockHash(Hash256 blockHash)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingBlockHash)
            {
                innerTracer.ReportBlockHash(blockHash);
            }
        }
    }

    public void ReportByteCode(ReadOnlyMemory<byte> byteCode)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingCode)
            {
                innerTracer.ReportByteCode(byteCode);
            }
        }
    }

    public void ReportGasUpdateForVmTrace(ulong refund, ulong gasAvailable)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingInstructions)
            {
                innerTracer.ReportGasUpdateForVmTrace(refund, gasAvailable);
            }
        }
    }

    public void ReportRefund(long refund)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingRefunds)
            {
                innerTracer.ReportRefund(refund);
            }
        }
    }

    public void ReportExtraGasPressure(ulong extraGasPressure)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingRefunds)
            {
                innerTracer.ReportExtraGasPressure(extraGasPressure);
            }
        }
    }

    public void ReportAccess(IEnumerable<Address> accessedAddresses, IEnumerable<StorageCell> accessedStorageCells)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingAccess)
            {
                innerTracer.ReportAccess(accessedAddresses, accessedStorageCells);
            }
        }
    }

    public void ReportFees(UInt256 fees, UInt256 burntFees)
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            ITxTracer innerTracer = _txTracers[index];
            if (innerTracer.IsTracingFees)
            {
                innerTracer.ReportFees(fees, burntFees);
            }
        }
    }

    public void Dispose()
    {
        for (int index = 0; index < _txTracers.Length; index++)
        {
            _txTracers[index].Dispose();
        }
    }
}
