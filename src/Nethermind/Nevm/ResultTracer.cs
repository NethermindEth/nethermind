// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;

namespace Nevm;

/// <summary>Captures the receipt-level outcome of one transaction and turns it into an <see cref="ExecutionResult"/>.</summary>
/// <remarks>Reused across transactions; <see cref="Reset"/> before each.</remarks>
internal sealed class ResultTracer : TxTracer
{
    private bool _success;
    private GasConsumed _gas;
    private byte[] _output = [];
    private LogEntry[] _logs = [];
    private Address? _recipient;
    private string? _error;

    public ResultTracer() => IsTracingReceipt = true;

    public void Reset()
    {
        _success = false;
        _gas = default;
        _output = [];
        _logs = [];
        _recipient = null;
        _error = null;
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        _success = true;
        _gas = gasSpent;
        _output = output;
        _logs = logs;
        _recipient = recipient;
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        _success = false;
        _gas = gasSpent;
        _output = output;
        _error = error;
    }

    public ExecutionResult ToResult(Transaction tx, in TransactionResult result)
    {
        if (!result.TransactionExecuted)
            return new ExecutionResult(ExecutionStatus.Invalid, 0, 0, [], [], null, result.ErrorDescription);

        ExecutionStatus status = _success ? ExecutionStatus.Success
            : result.EvmExceptionType == EvmExceptionType.Revert ? ExecutionStatus.Revert
            : ExecutionStatus.Halt;
        Address? createdAddress = _success && tx.IsContractCreation ? _recipient : null;
        return new ExecutionResult(status, _gas.SpentGas, _gas.GasRefund, _output, _logs, createdAddress, _error);
    }
}
