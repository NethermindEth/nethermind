// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.Tracing.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Evm.Tracing;

public interface ITxTracer : IWorldStateTracer, IDisposable
{
    bool IsCancelable => false;
    bool IsCancelled => false;
    /// <summary>
    /// Defines whether MarkAsSuccess or MarkAsFailed will be called
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="MarkAsSuccess"/>
    /// - <see cref="MarkAsFailed"/>
    /// </remarks>
    bool IsTracingReceipt { get; }

    /// <summary>
    /// Whether receipt callbacks require the transaction's event logs.
    /// </summary>
    /// <remarks>
    /// Defaults to receipt tracing for compatibility. Tracers that only consume status, gas or output
    /// can return false. Per-opcode log callbacks are controlled separately by <see cref="IsTracingLogs"/>.
    /// Returning false permits an incomplete log array in receipt callbacks; it does not guarantee an empty array.
    /// </remarks>
    bool IsCollectingLogs => IsTracingReceipt;

    /// <summary>
    /// High level calls with information on the target account
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportSelfDestruct"/>
    /// - <see cref="ReportAction"/>
    /// - <see cref="ReportActionEnd(ulong, ReadOnlyMemory{byte})"/>
    /// - <see cref="ReportActionEnd(ulong, Address, ReadOnlyMemory{byte})"/>
    /// - <see cref="ReportActionRevert"/>
    /// - <see cref="ReportActionError"/>
    /// - <see cref="ReportPrecompileAccountRead"/>
    /// </remarks>
    bool IsTracingActions { get; }

    /// <summary>
    /// SSTORE and SLOAD level storage operations
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="SetOperationStorage"/>
    /// - <see cref="LoadOperationStorage"/>
    /// - <see cref="LoadOperationTransientStorage"/>
    /// - <see cref="SetOperationTransientStorage"/>
    /// </remarks>
    bool IsTracingOpLevelStorage { get; }

    /// <summary>
    /// EVM memory access operations
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="SetOperationMemory"/>
    /// - <see cref="SetOperationMemorySize"/>
    /// </remarks>
    bool IsTracingMemory { get; }

    /// <summary>
    /// EVM instructions
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="StartOperation"/>
    /// - <see cref="ReportOperationError"/>
    /// - <see cref="ReportOperationRemainingGas"/>
    /// - <see cref="ReportStackPush"/>
    /// - <see cref="ReportMemoryChange"/>
    /// - <see cref="ReportGasUpdateForVmTrace"/>
    /// - <see cref="ReportOperationStorageChange"/>
    /// </remarks>
    bool IsTracingInstructions { get; }

    /// <summary>
    /// Updates of refund counter
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportRefund"/>
    /// - <see cref="ReportExtraGasPressure"/>
    /// </remarks>
    bool IsTracingRefunds { get; }

    /// <summary>
    /// Per-opcode return-data buffer (the output of the most recent inner call/create).
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="SetOperationReturnData"/>
    /// </remarks>
    bool IsTracingReturnData { get; }

    /// <summary>
    /// The memory in a CALL-family operation's output window after the call returns
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <c>ReportMemoryChange</c> for the output window, which is read only when this is set.
    /// Depends on <see cref="IsTracingInstructions"/>.
    /// </remarks>
    bool IsTracingCallOutputMemory => false;

    /// <summary>
    /// Code deployment
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportByteCode"/>
    /// </remarks>
    bool IsTracingCode { get; }

    /// <summary>
    /// EVM stack tracing after each operation
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="SetOperationStack"/>
    /// </remarks>
    bool IsTracingStack { get; }

    /// <summary>
    /// Stack pushes during instruction tracing
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportStackPush(in ReadOnlySpan{byte})"/>
    /// Defaults to <see cref="IsTracingInstructions"/>. A tracer that reads the stack only through
    /// <see cref="SetOperationStack"/> snapshots returns <c>false</c>. Pushes are then skipped unless another tracer in
    /// the chain traces them, in which case this tracer receives them too. The value is read once per transaction, so
    /// it must stay stable for the transaction.
    /// </remarks>
    bool IsTracingStackPushes => IsTracingInstructions;

    /// <summary>
    /// Traces blockhash calls
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportBlockHash"/>
    /// </remarks>
    bool IsTracingBlockHash { get; }

    /// <summary>
    /// Traces storage access
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportAccess"/>
    /// </remarks>
    bool IsTracingAccess { get; }

    /// <summary>
    /// Traces fees and burned fees
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportFees"/>
    /// </remarks>
    bool IsTracingFees { get; }

    /// <summary>
    /// Traces operation logs
    /// </summary>
    /// <remarks>
    /// Controls
    /// - <see cref="ReportLog"/>
    /// </remarks>
    bool IsTracingLogs { get; }

    bool IsTracing => IsTracingReceipt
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

    /// <summary>
    /// Whether the tracer can see the fee payment: the fees, the state changes, or the logs
    /// </summary>
    /// <remarks>
    /// The logs include the EIP-8037 burn log of a destroyed beneficiary, which includes its fee.
    /// </remarks>
    bool IsObservingFeePayment => IsTracingFees || IsTracingState || IsCollectingLogs || IsTracingLogs;

    /// <summary>
    /// Transaction completed successfully
    /// </summary>
    /// <param name="recipient">Transaction recipient</param>
    /// <param name="gasSpent">Gas spent on transaction execution</param>
    /// <param name="output">Output of transaction</param>
    /// <param name="logs">Logs for transaction</param>
    /// <param name="stateRoot">State root after transaction, depends on EIP-658</param>
    /// <remarks>Depends on <see cref="IsTracingReceipt"/></remarks>
    void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null);

    /// <summary>
    /// Transaction failed
    /// </summary>
    /// <param name="recipient">Transaction recipient</param>
    /// <param name="gasSpent">Gas spent on transaction execution</param>
    /// <param name="output">Output of transaction</param>
    /// <param name="error">Error that failed the transaction</param>
    /// <param name="stateRoot">State root after transaction, depends on EIP-658</param>
    /// <remarks>Depends on <see cref="IsTracingReceipt"/></remarks>
    void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null);

    /// <summary>
    ///
    /// </summary>
    /// <param name="pc"></param>
    /// <param name="opcode"></param>
    /// <param name="gas"></param>
    /// <param name="env"></param>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env);

    /// <summary>
    ///
    /// </summary>
    /// <param name="error"></param>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void ReportOperationError(EvmExceptionType error);

    /// <summary>
    ///
    /// </summary>
    /// <param name="gas"></param>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void ReportOperationRemainingGas(ulong gas);


    /// <summary>
    ///
    /// </summary>
    /// <param name="log"></param>
    /// <remarks>Depends on <see cref="IsTracingLogs"/></remarks>
    void ReportLog(LogEntry log);

    /// <summary>
    ///
    /// </summary>
    /// <param name="stack"></param>
    /// <remarks>Depends on <see cref="IsTracingStack"/></remarks>
    void SetOperationStack(TraceStack stack);

    /// <summary>
    ///
    /// </summary>
    /// <param name="stackItem"></param>
    /// <remarks>Depends on <see cref="IsTracingStackPushes"/></remarks>
    void ReportStackPush(in ReadOnlySpan<byte> stackItem);

    /// <summary>
    /// </summary>
    /// <param name="stackItem"></param>
    /// <remarks>Depends on <see cref="IsTracingStackPushes"/></remarks>
    void ReportStackPush(byte stackItem) => ReportStackPush(new ReadOnlySpan<byte>(in stackItem));

    /// <summary>
    ///
    /// </summary>
    /// <param name="memoryTrace"></param>
    /// <remarks>Depends on <see cref="IsTracingMemory"/></remarks>
    void SetOperationMemory(TraceMemory memoryTrace);

    /// <summary>
    ///
    /// </summary>
    /// <param name="newSize"></param>
    /// <remarks>Depends on <see cref="IsTracingMemory"/></remarks>
    void SetOperationMemorySize(ulong newSize);

    /// <summary>
    /// Reports the return-data buffer visible to the current opcode (the output of the most
    /// recent inner call or create).
    /// </summary>
    /// <param name="returnData">The current return-data buffer.</param>
    /// <remarks>Depends on <see cref="IsTracingReturnData"/></remarks>
    void SetOperationReturnData(ReadOnlySpan<byte> returnData);

    /// <summary>
    ///
    /// </summary>
    /// <param name="offset"></param>
    /// <param name="data"></param>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void ReportMemoryChange(long offset, in ReadOnlySpan<byte> data);

    /// <summary>
    ///
    /// </summary>
    /// <param name="offset"></param>
    /// <param name="data"></param>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void ReportMemoryChange(UInt256 offset, in ReadOnlySpan<byte> data)
    {
        if (offset is { u1: <= 0, u2: <= 0, u3: <= 0, u0: <= long.MaxValue })
        {
            ReportMemoryChange((long)offset, data);
        }
    }

    /// <summary>
    ///
    /// </summary>
    /// <param name="offset"></param>
    /// <param name="data"></param>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void ReportMemoryChange(UInt256 offset, byte data) => ReportMemoryChange(offset, new ReadOnlySpan<byte>(in data));

    /// <summary>
    /// Reports the slot key and new value written by SSTORE, for the vmTrace <c>store</c> entry.
    /// </summary>
    /// <remarks>Depends on <see cref="IsTracingInstructions"/></remarks>
    void ReportOperationStorageChange(in ReadOnlySpan<byte> key, in ReadOnlySpan<byte> value);

    /// <summary>
    ///
    /// </summary>
    /// <param name="address"></param>
    /// <param name="storageIndex"></param>
    /// <param name="newValue"></param>
    /// <param name="currentValue"></param>
    /// <remarks>Depends on <see cref="IsTracingOpLevelStorage"/></remarks>
    void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue);

    /// <summary>
    ///
    /// </summary>
    /// <param name="storageCellAddress"></param>
    /// <param name="storageIndex"></param>
    /// <param name="newValue">32-byte big-endian value, including zero.</param>
    /// <param name="currentValue">The value held in the cell immediately before this write, encoded as one zero byte for zero or 32-byte big-endian otherwise.</param>
    /// <remarks>Depends on <see cref="IsTracingOpLevelStorage"/></remarks>
    void SetOperationTransientStorage(Address storageCellAddress, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue) { }

    /// <summary>
    ///
    /// </summary>
    /// <param name="address"></param>
    /// <param name="storageIndex"></param>
    /// <param name="value"></param>
    /// <remarks>Depends on <see cref="IsTracingOpLevelStorage"/></remarks>
    void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value);

    /// <summary>
    ///
    /// </summary>
    /// <param name="storageCellAddress"></param>
    /// <param name="storageIndex"></param>
    /// <param name="value">Big-endian value: one zero byte for zero, otherwise 32 bytes.</param>
    /// <remarks>Depends on <see cref="IsTracingOpLevelStorage"/></remarks>
    void LoadOperationTransientStorage(Address storageCellAddress, UInt256 storageIndex, ReadOnlySpan<byte> value) { }

    /// <summary>
    ///
    /// </summary>
    /// <param name="address"></param>
    /// <param name="balance"></param>
    /// <param name="refundAddress"></param>
    /// <remarks>Depends on <see cref="IsTracingActions"/></remarks>
    void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress);

    /// <summary>
    ///
    /// </summary>
    /// <param name="gas"></param>
    /// <param name="value"></param>
    /// <param name="from"></param>
    /// <param name="to"></param>
    /// <param name="input"></param>
    /// <param name="callType"></param>
    /// <param name="isPrecompileCall"></param>
    /// <remarks>Depends on <see cref="IsTracingActions"/></remarks>
    void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false);

    /// <summary>
    ///
    /// </summary>
    /// <param name="gas"></param>
    /// <param name="output">Never mutated afterwards, so a tracer may keep a whole underlying array without copying it.</param>
    /// <remarks>Depends on <see cref="IsTracingActions"/></remarks>
    void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output);

    /// <summary>
    ///
    /// </summary>
    /// <param name="gasLeft"></param>
    /// <param name="output">Never mutated afterwards, so a tracer may keep a whole underlying array without copying it.</param>
    /// <remarks>Depends on <see cref="IsTracingActions"/></remarks>
    void ReportActionRevert(ulong gasLeft, ReadOnlyMemory<byte> output);

    /// <summary>
    ///
    /// </summary>
    /// <param name="evmExceptionType"></param>
    /// <remarks>Depends on <see cref="IsTracingActions"/></remarks>
    void ReportActionError(EvmExceptionType evmExceptionType);

    /// <summary>Sets additional diagnostic information for the current action's subsequent error.</summary>
    void ReportActionErrorDetails(string error) { }

    /// <summary>Sets diagnostic information for the current action, optionally excluding instruction and memory tracers.</summary>
    /// <param name="error">The diagnostic information for the subsequent action error.</param>
    /// <param name="actionOnly">Whether only leaves tracing actions without instructions or memory receive the information.</param>
    /// <remarks>Wrappers and composites forward the scope to their children rather than filtering aggregate capabilities.</remarks>
    void ReportActionErrorDetails(string error, bool actionOnly)
    {
        if (!actionOnly || (IsTracingActions && !IsTracingInstructions && !IsTracingMemory))
            ReportActionErrorDetails(error);
    }

    /// <summary>Sets Geth's error text for the current creation, whose code deposit failed, before its <see cref="ReportActionError"/>.</summary>
    /// <param name="error">The error Geth reports, such as <c>max code size exceeded</c>.</param>
    /// <remarks>
    /// The action error still reports <see cref="EvmExceptionType.OutOfGas"/> or <see cref="EvmExceptionType.InvalidCode"/>.
    /// By default this is an action-only detail, see <see cref="ReportActionErrorDetails(string, bool)"/>; tracers that
    /// write Geth's frame exits alongside instructions take it here.
    /// </remarks>
    void ReportCodeDepositError(string error) => ReportActionErrorDetails(error, actionOnly: true);

    /// <summary>
    /// Reports the remaining gas observed at an execution-segment boundary.
    /// </summary>
    /// <param name="gas">Gas remaining in the frame.</param>
    /// <remarks>
    /// Depends on <see cref="IsTracingActions"/>. Checkpoints are emitted when execution suspends,
    /// resumes, completes or fails, before the corresponding action completion or error notification
    /// where applicable. An exceptional halt consumes all the frame's gas, so the checkpoint before
    /// its error reports zero. These are not per-opcode updates; early action failures can occur without
    /// a new checkpoint, leaving the previous observation in effect. The default implementation drops it.
    /// </remarks>
    void ReportActionRemainingGas(ulong gas) { }

    /// <summary>
    /// Reports an account a precompile read, which no opcode names: EIP-8151 ecRecover reads the recovered account's code.
    /// </summary>
    /// <param name="address">The account read.</param>
    /// <remarks>Depends on <see cref="IsTracingActions"/>. Reported only once the read happens, so a call that cannot
    /// pay for the access reports nothing. The default implementation drops it.</remarks>
    void ReportPrecompileAccountRead(Address address) { }

    /// <summary>
    /// Reports an account that fee settlement is about to credit outside the EVM, such as the chain's fee collector.
    /// </summary>
    /// <param name="address">The account to be credited.</param>
    /// <remarks>Depends on <see cref="IsTracingActions"/>. Reported before the credit, so the account still holds its
    /// balance from before the transaction unless the transaction itself changed it. The default implementation drops it.</remarks>
    void ReportFeeRecipient(Address address) { }

    /// <summary>
    /// Reports a CALL-family or CREATE operation that entered no frame: it failed its depth or balance precheck, which
    /// returns <paramref name="gas"/> to the caller at once, or its creation address collided, which consumes it.
    /// </summary>
    /// <param name="gas">Gas the frame would have received, including a value call's stipend.</param>
    /// <param name="gasLeft">Gas returned to the caller: all of <paramref name="gas"/> after a failed precheck, none after a collision.</param>
    /// <param name="value">Value the operation would have transferred.</param>
    /// <param name="from">The calling or creating account.</param>
    /// <param name="to">The callee, or the address the creation would have used.</param>
    /// <param name="input">Call data or init code.</param>
    /// <param name="callType">The CALL-family or CREATE operation.</param>
    /// <param name="error"><see cref="EvmExceptionType.NotEnoughBalance"/>, <see cref="EvmExceptionType.CallDepthExceeded"/> or <see cref="EvmExceptionType.TransactionCollision"/>.</param>
    /// <param name="isPrecompileCall">Whether <paramref name="to"/> is a precompile.</param>
    /// <remarks>
    /// Depends on <see cref="IsTracingActions"/>. The action is complete when reported, so no action end or error
    /// follows. From EIP-8037 a creation runs its precheck in the creating operation, so only its collision is reported.
    /// The default implementation drops it.
    /// </remarks>
    void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
        ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    { }

    /// <summary>
    ///
    /// </summary>
    /// <param name="gas"></param>
    /// <param name="deploymentAddress"></param>
    /// <param name="deployedCode">Never mutated afterwards, so a tracer may keep a whole underlying array without copying it.</param>
    /// <remarks>Depends on <see cref="IsTracingActions"/></remarks>
    void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode);

    /// <summary>
    ///
    /// </summary>
    /// <param name="blockHash"></param>
    /// <remarks>Depends on <see cref="IsTracingBlockHash"/></remarks>
    void ReportBlockHash(Hash256 blockHash);

    /// <summary>
    ///
    /// </summary>
    /// <param name="byteCode"></param>
    /// <remarks>Depends on <see cref="IsTracingCode"/></remarks>
    void ReportByteCode(ReadOnlyMemory<byte> byteCode);

    /// <summary>
    /// Reports gas remaining for an instruction that is not currently open, so
    /// <see cref="ReportOperationRemainingGas"/> would pair with no <see cref="StartOperation"/>.
    /// </summary>
    /// <param name="refund">Gas credited back to the frame, or <c>0</c> when the update carries no refund.</param>
    /// <param name="gasAvailable">Gas remaining once the update is applied.</param>
    /// <remarks>
    /// Raised when a call or create frame returns and the parent instruction resumes, when gas is credited back to a
    /// call that could not proceed, and immediately before <see cref="ReportOperationError"/> when execution fails
    /// with no instruction start open (the start was filtered out, CREATE already completed, or execution failed
    /// outside any instruction, such as a precompile).
    /// A tracer that follows gas checkpoints has to observe this alongside
    /// <see cref="ReportOperationRemainingGas"/>; the parity <c>vmTrace</c> uses it to amend the operation's
    /// recorded gas without recomputing its cost.
    /// <para>Depends on <see cref="IsTracingInstructions"/>.</para>
    /// </remarks>
    void ReportGasUpdateForVmTrace(ulong refund, ulong gasAvailable);

    /// <summary>
    ///
    /// </summary>
    /// <param name="refund"></param>
    /// <remarks>Depends on <see cref="IsTracingRefunds"/></remarks>
    void ReportRefund(long refund);

    /// <summary>
    ///
    /// </summary>
    /// <param name="extraGasPressure"></param>
    /// <remarks>Depends on <see cref="IsTracingRefunds"/></remarks>
    void ReportExtraGasPressure(ulong extraGasPressure);

    /// <summary>
    /// Reports access to storage cell
    /// </summary>
    /// <param name="accessedAddresses">address</param>
    /// <param name="accessedStorageCells">cell</param>
    /// <remarks>Depends on <see cref="IsTracingAccess"/></remarks>
    void ReportAccess(IEnumerable<Address> accessedAddresses, IEnumerable<StorageCell> accessedStorageCells);

    /// <summary>
    /// Reports fees of a transaction
    /// </summary>
    /// <param name="fees">Fees sent to block author</param>
    /// <param name="burntFees">EIP-1559 burnt fees</param>
    /// <remarks>Depends on <see cref="IsTracingFees"/></remarks>
    void ReportFees(UInt256 fees, UInt256 burntFees);
}
