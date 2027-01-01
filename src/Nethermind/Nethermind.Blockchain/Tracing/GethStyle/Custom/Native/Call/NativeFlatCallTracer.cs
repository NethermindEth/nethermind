// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.IO;
using System.Text.Json;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core.Collections;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;

/// <summary>Renders the native call tracer's frames in Geth's flat, Parity-style format.</summary>
internal sealed class NativeFlatCallTracer : GethLikeNativeTxTracer, IFrameTxReceiptTracer
{
    internal const string FlatCallTracer = "flatCallTracer";
    private readonly NativeCallTracer _inner;
    private readonly IReleaseSpec _spec;
    private readonly GethTraceOptions _options;
    private readonly TraceDataBudget? _dataBudget;
    private readonly JsonConfig _config;
    private readonly string? _blockHash;
    private readonly ulong _blockNumber;
    private readonly BlockHeader? _simulatedHeader;
    private readonly Transaction? _simulatedTransaction;
    private string? _txHash;
    private readonly int _position;
    private GethLikeTxTrace? _result;
    private int _activeActions;
    private int _skippedActions;

    internal NativeFlatCallTracer(Transaction tx, Block block, IReleaseSpec spec, GethTraceOptions options) : base(options)
    {
        _config = ParseConfig(options.TracerConfig);
        _spec = spec;
        _options = options;
        if (!options.IsTraceCall)
        {
            _blockHash = block.Hash?.ToString();
            _blockNumber = block.Number;
            if (options.IsSimulation)
            {
                _simulatedHeader = block.Header;
                _simulatedTransaction = tx;
            }
            _position = PositionOf(block.Transactions, tx);
        }
        // Charged per transaction; the call frames charge a child of it, given back once the flat JSON replaces them.
        _dataBudget = options.NativeTraceDataBudget?.CreateChild();
        _inner = new NativeCallTracer(tx, spec, options with
        {
            Tracer = NativeCallTracer.CallTracer,
            TracerConfig = null,
            NativeTraceDataBudget = _dataBudget
        });
        IsTracingActions = true;
        IsTracingStack = false;
        IsTracingOpLevelStorage = false;
        IsTracingReturnData = false;
    }

    [ThreadStatic] private static int _nextPosition;

    /// <remarks>
    /// A whole block is traced in order on one thread, so the slot after the last match is checked first;
    /// a linear search for every transaction would make tracing a block quadratic.
    /// </remarks>
    private static int PositionOf(Transaction[] transactions, Transaction tx)
    {
        int hint = _nextPosition;
        int position = (uint)hint < (uint)transactions.Length && ReferenceEquals(transactions[hint], tx)
            ? hint
            : Array.IndexOf(transactions, tx);
        _nextPosition = position + 1;
        return position;
    }

    internal static JsonConfig ParseConfig(JsonElement? config) =>
        GethLikeNativeTracerFactory.ParseConfig<JsonConfig>(config, EthereumJsonSerializer.JsonOptions, "flatCallTracerConfig") ?? new();

    internal sealed class JsonConfig
    {
        public bool? IncludePrecompiles { get; set => field = value ?? field; } = false;
        public bool? ConvertParityErrors { get; set => field = value ?? field; } = false;
    }

    public override bool IsTracingInstructions => false;

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false)
    {
        if (Skip(callType, to)) _skippedActions++;
        else _inner.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
        _activeActions++;
    }

    public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        // Rejected actions report both entry and exit in this single callback.
        if (!Skip(callType, to))
            _inner.ReportRejectedAction(gas, gasLeft, value, from, to, input, callType, error, isPrecompileCall);
    }

    private bool Skip(ExecutionType callType, Address to) => _skippedActions > 0
        || (_activeActions > 0 && _config.IncludePrecompiles != true
            && callType is (ExecutionType.CALL or ExecutionType.STATICCALL) && _spec.IsPrecompile(to));

    private bool SkipExit()
    {
        _activeActions--;
        if (_skippedActions == 0) return false;
        _skippedActions--;
        return true;
    }

    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
    {
        if (!SkipExit()) _inner.ReportActionEnd(gas, deploymentAddress, deployedCode);
    }

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output)
    {
        if (!SkipExit()) _inner.ReportActionEnd(gas, output);
    }

    public override void ReportActionError(EvmExceptionType error)
    {
        if (!SkipExit()) _inner.ReportActionError(error);
    }

    public override void ReportActionErrorDetails(string error)
    {
        if (_skippedActions == 0) _inner.ReportActionErrorDetails(error);
    }

    public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output)
    {
        if (!SkipExit()) _inner.ReportActionRevert(gas, output);
    }

    public override void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
    {
        if (_skippedActions == 0) _inner.ReportSelfDestruct(address, balance, refundAddress);
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) => _inner.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null) => _inner.MarkAsFailed(recipient, gasSpent, output, error, stateRoot);
    public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts) => _inner.ReportFrameTxReceipt(payer, frameReceipts);
    public void ReportFrameEnd(int frameIndex, EvmExceptionType? error) => _inner.ReportFrameEnd(frameIndex, error);
    public void ReportFramesRolledBack(int fromFrameIndex, int toFrameIndex) => _inner.ReportFramesRolledBack(fromFrameIndex, toFrameIndex);

    public override GethLikeTxTrace BuildResult()
    {
        if (_result is not null) return _result;
        using GethLikeTxTrace trace = _inner.BuildResult();
        if (trace.CustomTracerResult?.Value is not NativeCallTracerCallFrame root)
            throw new InvalidDataException("invalid number of calls");
        // Ordinary traces keep the inner tracer's snapshot. Simulation rehashes the transaction during execution.
        Hash256? txHash = _simulatedTransaction?.Hash ?? trace.TxHash;
        _txHash = _options.IsTraceCall ? null : txHash?.ToString();
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartArray();
            WriteFrame(writer, root, [], root.CallsSpan.Length);
            if (!root.CallsSpan.IsEmpty)
            {
                // Preorder walk: path holds the trace address of the current frame, parents its ancestors.
                using ArrayPoolListRef<NativeCallTracerCallFrame> parents = new(0);
                using ArrayPoolListRef<int> path = new(0);
                NativeCallTracerCallFrame parent = root;
                int next = 0;
                while (true)
                {
                    ReadOnlySpan<NativeCallTracerCallFrame> calls = parent.CallsSpan;
                    if (next < calls.Length)
                    {
                        NativeCallTracerCallFrame child = calls[next];
                        path.Add(next);
                        WriteFrame(writer, child, path.AsSpan(), child.CallsSpan.Length);
                        parents.Add(parent);
                        parent = child;
                        next = 0;
                    }
                    else
                    {
                        if (parents.Count == 0) break;
                        parent = parents[^1];
                        parents.RemoveAt(parents.Count - 1);
                        next = path[^1] + 1;
                        path.RemoveAt(path.Count - 1);
                    }
                }
            }
            writer.WriteEndArray();
        }
        // The flat frames are kept as their JSON, which can be larger than the call frames charged for them.
        _dataBudget?.Add(buffer.WrittenCount);
        GethLikeCustomTrace frames = _simulatedHeader is null ? new GethLikeCustomTrace() : new SimulatedFrames(_simulatedHeader);
        frames.Value = JsonElement.Parse(buffer.WrittenSpan);
        GethLikeTxTrace result = new()
        {
            TxHash = txHash,
            CustomTracerResult = frames,
            RetainedData = _dataBudget
        };
        // The result keeps only the JSON, and the call frames are disposed with their trace.
        trace.ReleaseRetainedData();
        return _result = result;
    }

    // Keep charging the full JSON and releasing pooled call frames at transaction end. Both the RPC writer
    // and muxTracer serialize these frames after the simulated header has its final hash.
    internal sealed class SimulatedFrames(BlockHeader header) : GethLikeCustomTrace
    {
        internal void WriteTo(Utf8JsonWriter writer)
        {
            string? hash = header.Hash?.ToString();
            writer.WriteStartArray();
            foreach (JsonElement frame in ((JsonElement)Value).EnumerateArray())
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in frame.EnumerateObject())
                {
                    if (property.NameEquals("blockHash"u8)) writer.WriteString("blockHash"u8, hash);
                    else property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
    }

    private void WriteFrame(Utf8JsonWriter writer, NativeCallTracerCallFrame frame, ReadOnlySpan<int> path, int children)
    {
        _options.ExecutionCancellationToken.ThrowIfCancellationRequested();
        _options.DeadlineScope?.Current?.Token.ThrowIfCancellationRequested();
        bool create = frame.Type is Instruction.CREATE or Instruction.CREATE2;
        bool suicide = frame.Type == Instruction.SELFDESTRUCT;
        string callType = frame.Type switch
        {
            Instruction.CALL => "call",
            Instruction.CALLCODE => "callcode",
            Instruction.DELEGATECALL => "delegatecall",
            Instruction.STATICCALL => "staticcall",
            Instruction.CREATE => "create",
            Instruction.CREATE2 => "create2",
            Instruction.SELFDESTRUCT => "suicide",
            _ => throw new InvalidDataException($"unrecognized call frame type: {frame.Type}")
        };
        writer.WriteStartObject();
        writer.WritePropertyName("action");
        writer.WriteStartObject();
        if (suicide)
        {
            WriteAddress(writer, "address"u8, frame.From);
            WriteQuantity(writer, "balance"u8, frame.Value ?? UInt256.Zero);
            WriteAddress(writer, "refundAddress"u8, frame.To);
        }
        else
        {
            writer.WriteString(create ? "creationMethod" : "callType", callType);
            WriteAddress(writer, "from"u8, frame.From);
            writer.WritePropertyName("gas"u8);
            HexWriter.WriteUlongHexStringValue(writer, frame.Gas);
            WriteBytes(writer, create ? "init" : "input", frame.Input);
            if (!create && frame.To is { } to) WriteAddress(writer, "to"u8, to);
            // Geth gives nested frames without a value (STATICCALL) a zero value.
            if ((frame.Value ?? (path.IsEmpty ? null : UInt256.Zero)) is { } value) WriteQuantity(writer, "value"u8, value);
        }
        writer.WriteEndObject();
        writer.WriteString("blockHash", _blockHash);
        writer.WriteNumber("blockNumber", _blockNumber);
        if (!string.IsNullOrEmpty(frame.Error))
            writer.WriteString("error", _config.ConvertParityErrors == true ? ConvertError(frame.Error) : frame.Error);
        if (!suicide && (string.IsNullOrEmpty(frame.Error) || frame.Error == "execution reverted"))
        {
            writer.WritePropertyName("result");
            writer.WriteStartObject();
            if (create && frame.To is { } address) WriteAddress(writer, "address"u8, address);
            WriteBytes(writer, create ? "code" : "output", frame.Output);
            writer.WritePropertyName("gasUsed"u8);
            HexWriter.WriteUlongHexStringValue(writer, frame.GasUsed);
            writer.WriteEndObject();
        }
        writer.WriteNumber("subtraces", children);
        writer.WritePropertyName("traceAddress");
        writer.WriteStartArray();
        foreach (int part in path) writer.WriteNumberValue(part);
        writer.WriteEndArray();
        writer.WriteString("transactionHash", _txHash);
        writer.WriteNumber("transactionPosition", _position);
        writer.WriteString("type", suicide ? "suicide" : create ? "create" : "call");
        writer.WriteEndObject();
    }

    private static void WriteAddress(Utf8JsonWriter writer, ReadOnlySpan<byte> name, Address? address)
    {
        writer.WritePropertyName(name);
        if (address is null) writer.WriteNullValue();
        else HexWriter.WriteHexStringValue(writer, address.Bytes);
    }

    private static void WriteQuantity(Utf8JsonWriter writer, ReadOnlySpan<byte> name, UInt256 value)
    {
        writer.WritePropertyName(name);
        HexWriter.WriteUInt256HexRawValue(writer, value);
    }

    private static void WriteBytes(Utf8JsonWriter writer, string name, ReadOnlyMemory<byte> value)
    {
        writer.WritePropertyName(name);
        HexWriter.WriteHexStringValue(writer, value.Span);
    }

    /// <remarks>Geth native/call_flat.go maps the call tracer's error text, not the EVM exception categories.</remarks>
    private static string ConvertError(string error) => error switch
    {
        "contract creation code storage out of gas" or "out of gas" or "gas uint64 overflow" or "max code size exceeded" => "Out of gas",
        "invalid jump destination" => "Bad jump destination",
        "execution reverted" => "Reverted",
        "return data out of bounds" => "Out of bounds",
        "stack limit reached 1024 (1023)" => "Out of stack",
        "precompiled failed" or "invalid input length" => "Built-in failed",
        _ when error.StartsWith("out of gas:", StringComparison.Ordinal) => "Out of gas",
        _ when error.StartsWith("invalid opcode:", StringComparison.Ordinal) => "Bad instruction",
        _ when error.StartsWith("stack underflow", StringComparison.Ordinal) => "Stack underflow",
        _ => error
    };

    public override void Dispose()
    {
        _inner.Dispose();
        base.Dispose();
    }
}
