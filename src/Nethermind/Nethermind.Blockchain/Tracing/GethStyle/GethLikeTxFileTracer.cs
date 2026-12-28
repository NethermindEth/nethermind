// SPDX-FileCopyrightText: 2023-2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle;

public class GethLikeTxFileTracer : GethLikeTxTracer<GethTxFileTraceEntry>, ITxTracer
{
    private const int MinStackBufferSize = 16 * EvmStack.WordSize;
    private const int MinMemoryBufferSize = 1024;
    private const string StackLimitReachedError = "stack limit reached 1024 (1023)";

    private readonly IGethFileTraceSink _sink;
    private readonly Stack<ulong>? _actionGas;
    private GethTxFileTraceEntry? _reusableEntry;
    private byte[] _stackBuffer = [];
    private byte[] _memoryBuffer = [];
    private TopLevelGasTracker _gasTracker;
    private bool _captureStopped;
    private string? _errorDetails;
    private Instruction _lastOpcode;
    private bool _undefinedOpcodeReported;
    private string? _codeDepositError;
    private bool _hasPendingActionEnd;
    private ulong _pendingActionEndGas;
    private string? _pendingActionEndError;

    /// <summary>
    /// Creates a streaming Geth-style transaction tracer.
    /// </summary>
    /// <param name="dumpCallback">Callback invoked for each completed trace entry. The entry, and the memory its
    /// <see cref="GethTxTraceEntry.Stack"/> and <see cref="GethTxTraceEntry.Memory"/> point to, are reused for the
    /// next opcode, so they are valid only during the callback.</param>
    /// <param name="options">Geth trace configuration.</param>
    /// <param name="destroyRefund">Refund awarded for the first successful legacy self-destruct of an account.</param>
    /// <param name="standardIntrinsicGas">Standard intrinsic gas removed from the receipt fallback when no action is traced.</param>
    public GethLikeTxFileTracer(
        Action<GethTxFileTraceEntry> dumpCallback,
        GethTraceOptions options,
        long destroyRefund = 0,
        ulong? standardIntrinsicGas = null) : this(new EntryCallbackSink(dumpCallback), options, destroyRefund, standardIntrinsicGas, false)
    {
    }

    internal GethLikeTxFileTracer(IGethFileTraceSink sink, GethTraceOptions options,
        long destroyRefund, ulong? standardIntrinsicGas) : this(sink, options, destroyRefund, standardIntrinsicGas, true)
    {
    }

    private GethLikeTxFileTracer(IGethFileTraceSink sink, GethTraceOptions options,
        long destroyRefund, ulong? standardIntrinsicGas, bool traceActionEnds) : base(options, destroyRefund)
    {
        _sink = sink;
        _gasTracker = new(standardIntrinsicGas);
        if (traceActionEnds)
            _actionGas = new();

        IsTracingMemory = true;
        IsTracingOpLevelStorage = false;
        IsTracingRefunds = true;
        IsTracingActions = true;
        if (options.Limit < 0) StopCapture();
    }

    /// <summary>The error the outermost frame ended with, which Geth reports in the transaction summary.</summary>
    internal string? TopLevelError { get; private set; }

    internal void StopCapture()
    {
        _captureStopped = true;
        CurrentTraceEntry = null;
        IsTracingMemory = false;
        IsTracingStack = false;
    }

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        _lastOpcode = opcode;
        _undefinedOpcodeReported = false;
        if (_captureStopped) return;
        base.StartOperation(pc, opcode, gas, in env);
        if (_captureStopped) CurrentTraceEntry = null;
    }

    // The entry is written to the sink before the next opcode starts, so the snapshots can live in pooled buffers reused
    // across opcodes. The buffers go back to the pool on Dispose.
    public override void SetOperationStack(TraceStack stack)
    {
        if (CurrentTraceEntry is null) return;

        int length = stack.RawByteLength;
        EnsureCapacity(ref _stackBuffer, length, MinStackBufferSize);
        stack.CopyRawBytesTo(_stackBuffer);
        CurrentTraceEntry.Stack = _stackBuffer.AsMemory(0, length);
    }

    public override void SetOperationMemory(TraceMemory memoryTrace)
    {
        if (!IsTracingFullMemory || CurrentTraceEntry is null) return;

        int length = memoryTrace.RawWordByteLength;
        EnsureCapacity(ref _memoryBuffer, length, MinMemoryBufferSize);
        memoryTrace.CopyRawWordBytesTo(_memoryBuffer);
        CurrentTraceEntry.Memory = _memoryBuffer.AsMemory(0, length);
    }

    public override void Dispose()
    {
        if (_reusableEntry is not null)
        {
            _reusableEntry.Stack = default;
            _reusableEntry.Memory = default;
        }

        ReturnBuffer(ref _stackBuffer);
        ReturnBuffer(ref _memoryBuffer);
        base.Dispose();
    }

    private static void EnsureCapacity(ref byte[] buffer, int length, int minLength)
    {
        if (buffer.Length >= length) return;

        byte[] previous = buffer;
        buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, minLength));
        if (previous.Length != 0) ArrayPool<byte>.Shared.Return(previous);
    }

    private static void ReturnBuffer(ref byte[] buffer)
    {
        if (buffer.Length == 0) return;

        ArrayPool<byte>.Shared.Return(buffer);
        buffer = [];
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        base.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        SetReceiptGasFallback(in gasSpent);
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        ulong executionGas = Trace.Gas;
        base.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
        Trace.Gas = executionGas;
        SetReceiptGasFallback(in gasSpent);
    }

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);

        _gasTracker.StartAction(gas);
        _actionGas?.Push(gas);
    }

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        base.ReportActionEnd(gas, output);
        CompleteAction(gas, output);
    }

    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        base.ReportActionEnd(gas, deploymentAddress, deployedCode);
        CompleteAction(gas, deployedCode);
    }

    public override void ReportActionRevert(ulong gasLeft, ReadOnlyMemory<byte> output)
    {
        base.ReportActionRevert(gasLeft, output);
        string error = EvmExceptionType.Revert.GetEvmExceptionDescription()!;
        if (CurrentTraceEntry?.OpcodeRaw == Instruction.REVERT)
            WriteFault(error);
        CompleteAction(gasLeft, output, error);
    }

    public override void ReportActionError(EvmExceptionType evmExceptionType)
    {
        base.ReportActionError(evmExceptionType);
        string? error = _errorDetails ?? _codeDepositError ?? GetActionErrorDescription(evmExceptionType);
        _codeDepositError = null;
        CompleteAction(0, default, error);
    }

    /// <summary>Returns the error Geth reports for an action that ended with <paramref name="error"/>.</summary>
    private string? GetActionErrorDescription(EvmExceptionType error) => error switch
    {
        // Only opcodes that push one item more than they pop can overflow, which happens on a full stack, and Geth's
        // limit for them is one below the stack size.
        EvmExceptionType.StackOverflow => StackLimitReachedError,
        EvmExceptionType.BadInstruction => $"invalid opcode: {GetBadInstructionName(_lastOpcode)}",
        _ => error.GetEvmExceptionDescription()
    };

    /// <summary>Returns the name Geth gives an opcode that failed as a bad instruction.</summary>
    /// <remarks>Geth's JSON logger names the opcodes it knows on every fork, so only a byte it has no name for reads as
    /// undefined when the fork does not define it.</remarks>
    private string GetBadInstructionName(Instruction opcode) => _undefinedOpcodeReported
        ? InstructionNames.GetNameWhenUndefined(opcode)
        : OpcodeJsonNames.GetName(opcode);

    /// <remarks>
    /// Only the handler for opcodes the active fork does not define sends an action-only detail on a step that fails as a
    /// bad instruction; this tracer takes code deposit errors through <see cref="ReportCodeDepositError"/>.
    /// </remarks>
    void ITxTracer.ReportActionErrorDetails(string error, bool actionOnly)
    {
        if (actionOnly)
            _undefinedOpcodeReported = true;
        else
            ReportActionErrorDetails(error);
    }

    public override void ReportActionErrorDetails(string error)
    {
        base.ReportActionErrorDetails(error);
        _errorDetails = error;
    }

    public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to,
        ReadOnlyMemory<byte> input, ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        base.ReportRejectedAction(gas, gasLeft, value, from, to, input, callType, error, isPrecompileCall);
        DeferActionEnd(gas.SaturatingSub(gasLeft), error.GetEvmExceptionDescription());
    }

    // Geth wraps a SELFDESTRUCT that completes in an empty frame with no gas.
    public override void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        base.ReportSelfDestruct(address, balance, refundAddress);
        DeferActionEnd(0, null);
    }

    /// <inheritdoc/>
    public override void ReportCodeDepositError(string error) => _codeDepositError = error;

    /// <inheritdoc/>
    protected override bool ReportsRefundAfterOperation => true;

    /// <inheritdoc/>
    /// <remarks>
    /// As in Geth, the designated INVALID opcode is written as an executed step that costs no gas, followed by its
    /// fault record. Defined opcodes that fail on their operands with the same error keep a single error record.
    /// </remarks>
    public override void ReportOperationError(EvmExceptionType error)
    {
        if (error != EvmExceptionType.BadInstruction || CurrentTraceEntry?.OpcodeRaw != Instruction.INVALID)
        {
            if (error == EvmExceptionType.BadInstruction && _undefinedOpcodeReported && CurrentTraceEntry is not null)
            {
                CurrentTraceEntry.Opcode = GetBadInstructionName(_lastOpcode);
                CurrentTraceEntry.Error ??= $"invalid opcode: {CurrentTraceEntry.Opcode}";
            }
            base.ReportOperationError(error);
            return;
        }

        CurrentTraceEntry.GasCost = 0;
        _errorDetails = $"invalid opcode: {CurrentTraceEntry.Opcode}";
        WriteFault(_errorDetails);
    }

    protected override void AddTraceEntry(GethTxFileTraceEntry entry)
    {
        _sink.WriteEntry(entry);

        if (!_hasPendingActionEnd) return;

        _hasPendingActionEnd = false;
        _sink.WriteActionEnd(default, _pendingActionEndGas, _pendingActionEndError);
    }

    // The exit follows its opcode's record, which is complete only once the opcode has finished.
    private void DeferActionEnd(ulong gasUsed, string? error)
    {
        if (_actionGas is null || CurrentTraceEntry is null) return;

        _hasPendingActionEnd = true;
        _pendingActionEndGas = gasUsed;
        _pendingActionEndError = error;
    }

    protected override GethTxFileTraceEntry CreateTraceEntry(Instruction opcode)
    {
        GethTxFileTraceEntry entry = GetOrCreateTraceEntry();

        entry.OpcodeRaw = opcode;

        return entry;
    }

    private GethTxFileTraceEntry GetOrCreateTraceEntry()
    {
        GethTxFileTraceEntry entry = _reusableEntry ??= new();

        entry.Depth = default;
        entry.Error = default;
        entry.Gas = default;
        entry.GasCost = default;
        entry.Memory = default;
        entry.MemorySize = default;
        entry.Opcode = default;
        entry.OpcodeRaw = default;
        entry.ProgramCounter = default;
        entry.Refund = default;
        entry.ReturnData = default;
        entry.Stack = default;
        entry.Storage = default;

        return entry;
    }

    /// <summary>
    /// Writes the faulting opcode's record, then the same record with <paramref name="error"/>, as Geth's JSON logger
    /// does for an opcode that fails while executing.
    /// </summary>
    private void WriteFault(string error)
    {
        if (CurrentTraceEntry is not { } entry)
            return;

        CurrentTraceEntry = null;
        AddTraceEntry(entry);
        if (entry.OpcodeRaw == Instruction.REVERT)
            ApplyExecutedRevert(entry);
        entry.Error = error;
        entry.ReturnData = null;
        AddTraceEntry(entry);
    }

    /// <summary>
    /// Updates a REVERT record to the frame state after the opcode ran: its offset and size are popped, and the memory
    /// they cover is allocated.
    /// </summary>
    /// <remarks>
    /// Geth's JSON logger reads the stack and memory again when it writes the fault record, after the interpreter
    /// expanded the memory and executed the opcode.
    /// </remarks>
    private void ApplyExecutedRevert(GethTxFileTraceEntry entry)
    {
        const int OperandsLength = 2 * EvmStack.WordSize;
        if (entry.Stack is not { Length: >= OperandsLength } stack)
            return;

        ReadOnlySpan<byte> operands = stack.Span[^OperandsLength..];
        UInt256 size = new(operands[..EvmStack.WordSize], isBigEndian: true);
        UInt256 offset = new(operands[EvmStack.WordSize..], isBigEndian: true);
        entry.Stack = stack[..^OperandsLength];
        if (size.IsZero)
            return;

        // A REVERT that ran had the gas to expand memory to its end, so the end fits in a ulong.
        ulong memorySize = Math.Max(entry.MemorySize ?? 0, (offset.u0 + size.u0 + EvmStack.WordSize - 1) / EvmStack.WordSize * EvmStack.WordSize);
        entry.MemorySize = memorySize;
        if (IsTracingFullMemory && entry.Memory is { } memory && (ulong)memory.Length < memorySize)
        {
            byte[] expanded = new byte[memorySize];
            memory.Span.CopyTo(expanded);
            entry.Memory = expanded;
        }
    }

    private void CompleteAction(ulong gas, ReadOnlyMemory<byte> output, string? error = null)
    {
        if (_gasTracker.EndAction(gas) is ulong gasUsed)
            Trace.Gas = gasUsed;

        _errorDetails = null;
        if (_actionGas?.TryPop(out ulong initialGas) != true)
            return;

        // A frame failing in its SELFDESTRUCT, which reported before charging all of its gas, never completed it.
        if (error is not null)
            _hasPendingActionEnd = false;

        if (_actionGas.Count == 0)
            TopLevelError = error;
        else
        {
            // The terminal opcode (or caller's CALL for an empty child) precedes the exit record.
            if (CurrentTraceEntry is not null)
            {
                AddTraceEntry(CurrentTraceEntry);
                CurrentTraceEntry = null;
            }

            _sink.WriteActionEnd(output, initialGas.SaturatingSub(gas), error);
        }
    }

    private void SetReceiptGasFallback(in GasConsumed gasSpent)
    {
        if (_gasTracker.GetReceiptFallback(in gasSpent) is ulong gasUsed)
            Trace.Gas = gasUsed;
    }
    private sealed class EntryCallbackSink(Action<GethTxFileTraceEntry> callback) : IGethFileTraceSink
    {
        private readonly Action<GethTxFileTraceEntry> _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        public void WriteEntry(GethTxFileTraceEntry entry) => _callback(entry);
        public void WriteActionEnd(ReadOnlyMemory<byte> output, ulong gas, string? error) { }
    }
}

internal interface IGethFileTraceSink
{
    void WriteEntry(GethTxFileTraceEntry entry);
    void WriteActionEnd(ReadOnlyMemory<byte> output, ulong gas, string? error);
}
