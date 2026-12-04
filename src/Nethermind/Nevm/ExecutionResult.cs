// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nevm;

/// <summary>How a transaction run by <see cref="NevmEngine"/> ended.</summary>
public enum ExecutionStatus
{
    /// <summary>The transaction ran to completion.</summary>
    Success,

    /// <summary>The top-level frame executed <c>REVERT</c>: its state changes are discarded, its gas is charged, and its output is the revert data.</summary>
    Revert,

    /// <summary>The top-level frame halted exceptionally, for example out of gas or on an invalid opcode: its state changes are discarded and all its gas is charged.</summary>
    Halt,

    /// <summary>The transaction was rejected before execution, for example for a wrong nonce or an unaffordable fee: nothing ran and nothing was charged.</summary>
    Invalid,
}

/// <summary>The outcome of a transaction run by <see cref="NevmEngine"/>.</summary>
public sealed class ExecutionResult
{
    internal ExecutionResult(ExecutionStatus status, ulong gasUsed, ulong gasRefunded, byte[] output, LogEntry[] logs, Address? createdAddress, string? error)
    {
        Status = status;
        GasUsed = gasUsed;
        GasRefunded = gasRefunded;
        Output = output;
        Logs = logs;
        CreatedAddress = createdAddress;
        Error = error;
    }

    /// <summary>How the transaction ended.</summary>
    public ExecutionStatus Status { get; }

    /// <summary>Whether the transaction ran to completion.</summary>
    public bool IsSuccess => Status == ExecutionStatus.Success;

    /// <summary>The gas charged to the sender, after refunds and the EIP-7623 calldata floor, as a receipt reports it.</summary>
    public ulong GasUsed { get; }

    /// <summary>The gas refund applied to <see cref="GasUsed"/>, after the cap on refunds.</summary>
    public ulong GasRefunded { get; }

    /// <summary>The return data, or the revert data when <see cref="Status"/> is <see cref="ExecutionStatus.Revert"/>; empty otherwise.</summary>
    /// <remarks>For a successful contract creation it is the deployed code.</remarks>
    public byte[] Output { get; }

    /// <summary>The logs the transaction emitted; empty unless it succeeded.</summary>
    public LogEntry[] Logs { get; }

    /// <summary>The address of the contract a successful creation transaction deployed; <c>null</c> otherwise.</summary>
    public Address? CreatedAddress { get; }

    /// <summary>Why the transaction did not succeed; <c>null</c> when it did.</summary>
    public string? Error { get; }
}
