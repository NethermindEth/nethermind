// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Evm.Tracing;

public abstract class TxTracer : ITxTracer
{
    private bool? _isTracing;

    public bool IsTracing
    {
        get => _isTracing ??= IsTracingReceipt
                              || IsTracingActions
                              || IsTracingOpLevelStorage
                              || IsTracingMemory
                              || IsTracingInstructions
                              || IsTracingRefunds
                              || IsTracingReturnData
                              || IsTracingCode
                              || IsTracingStack
                              || IsTracingBlockHash
                              || IsTracingAccess
                              || IsTracingFees
                              || IsTracingLogs;
        protected set => _isTracing = value;
    }

    public virtual bool IsTracingState { get; protected set; }
    public virtual bool IsTracingReceipt { get; protected set; }
    public virtual bool IsCollectingLogs => IsTracingReceipt;
    public virtual bool IsTracingActions { get; protected set; }
    public virtual bool IsTracingOpLevelStorage { get; protected set; }
    public virtual bool IsTracingMemory { get; protected set; }
    public virtual bool IsTracingInstructions { get; protected set; }
    public virtual bool IsTracingRefunds { get; protected set; }
    public virtual bool IsTracingReturnData { get; protected set; }
    public virtual bool IsTracingCallOutputMemory { get; protected set; }
    public virtual bool IsTracingCode { get; protected set; }
    public virtual bool IsTracingStack { get; protected set; }
    public virtual bool IsTracingStackPushes => IsTracingInstructions;
    public virtual bool IsTracingBlockHash { get; protected set; }
    public virtual bool IsTracingAccess { get; protected set; }
    public virtual bool IsTracingFees { get; protected set; }
    public virtual bool IsTracingStorage { get; protected set; }
    public virtual bool IsTracingLogs { get; protected set; }
    public virtual void ReportBalanceChange(Address address, UInt256? before, UInt256? after) { }
    public virtual void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after) { }
    public virtual void ReportNonceChange(Address address, UInt256? before, UInt256? after) { }
    public virtual void ReportAccountRead(Address address) { }
    public virtual void ReportOperationStorageChange(in ReadOnlySpan<byte> key, in ReadOnlySpan<byte> value) { }
    public virtual void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after) { }
    public virtual void ReportStorageClear(Address address) { }

    public virtual void ReportStorageRestore(in StorageCell storageCell, byte[] value) { }
    public virtual void ReportStorageRead(in StorageCell storageCell) { }
    public virtual void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) { }
    public virtual void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null) { }
    public virtual void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) { }
    public virtual void ReportOperationError(EvmExceptionType error) { }
    public virtual void ReportOperationRemainingGas(ulong gas) { }
    public virtual void ReportLog(LogEntry log) { }
    public virtual void SetOperationStack(TraceStack stack) { }
    public virtual void ReportStackPush(in ReadOnlySpan<byte> stackItem) { }
    public virtual void SetOperationMemory(TraceMemory memoryTrace) { }
    public virtual void SetOperationMemorySize(ulong newSize) { }
    public virtual void SetOperationReturnData(ReadOnlySpan<byte> returnData) { }
    public virtual void ReportMemoryChange(long offset, in ReadOnlySpan<byte> data) { }
    public virtual void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue) { }
    public virtual void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) { }
    public virtual void SetOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue) { }
    public virtual void LoadOperationTransientStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) { }
    public virtual void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress) { }
    public virtual void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false) { }
    public virtual void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) { }
    public virtual void ReportActionError(EvmExceptionType evmExceptionType) { }
    public virtual void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
        ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    { }
    public virtual void ReportActionErrorDetails(string error) { }
    public virtual void ReportCodeDepositError(string error) => ((ITxTracer)this).ReportActionErrorDetails(error, actionOnly: true);
    public virtual void ReportActionRemainingGas(ulong gas) { }
    public virtual void ReportPrecompileAccountRead(Address address) { }
    public virtual void ReportFeeRecipient(Address address) { }
    public virtual void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode) { }
    public virtual void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output) { }
    public virtual void ReportBlockHash(Hash256 blockHash) { }
    public virtual void ReportByteCode(ReadOnlyMemory<byte> byteCode) { }
    public virtual void ReportGasUpdateForVmTrace(ulong refund, ulong gasAvailable) { }
    public virtual void ReportRefund(long refund) { }
    public virtual void ReportExtraGasPressure(ulong extraGasPressure) { }
    public virtual void ReportAccess(IEnumerable<Address> accessedAddresses, IEnumerable<StorageCell> accessedStorageCells) { }
    public virtual void ReportFees(UInt256 fees, UInt256 burntFees) { }
    public virtual void Dispose() { }
}
