// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Collections.Pooled;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.GethStyle;

/// <summary>
/// Streams Geth-style struct-log entries directly to a <see cref="Utf8JsonWriter"/> without allocating
/// per-opcode <see cref="GethTxMemoryTraceEntry"/> objects. Peak memory is bounded by a single opcode's
/// stack/memory plus, when storage tracing is enabled, the cumulative per-address storage map for the
/// transaction.
/// </summary>
/// <remarks>
/// The pipe is flushed whenever the unflushed output reaches the flush threshold, including partway through
/// a large memory or storage dump, so a slow reader holds execution back instead of letting the response
/// buffer grow with the size of each entry.
/// </remarks>
public sealed class GethLikeTxDirectStreamingTracer : GethLikeTxTracer, ITraceOperationGasCost, ITraceOperationStart, ITraceOperationStateGas, ITxTracer
{
    internal const int DefaultFlushThresholdBytes = 1024 * 1024;
    private const int EvmWordSize = EvmPooledMemory.WordSize;
    private static readonly JsonEncodedText ZeroMemoryWord = JsonEncodedText.Encode("0x" + new string('0', EvmWordSize * 2));
    private const int InitialStorageMapCapacity = 8;
    private const int ReturnDataHexChunkBytes = 1024;

    private readonly Utf8JsonWriter _writer;
    private readonly PipeWriter? _pipeWriter;
    private readonly CancellationToken _cancellationToken;
    private readonly GethTraceDeadlineScope? _deadlineScope;
    private Transaction? _transaction;
    private readonly int _flushThresholdBytes;

    private bool _hasPendingOpcode;
    private int _pendingPc;
    private Instruction _pendingOpcode;
    private bool _actionOnlyDetailReported;
    private bool _pendingUndefined;
    private ulong _pendingGas;
    private ulong _pendingGasCost;
    private long _pendingStateGasCost;
    private ulong _pendingStateGasReservoir;
    private int _pendingDepth;
    private string? _pendingError;
    private long _pendingRefund;
    private bool _gasCostAlreadySet;
    private ulong? _calculatedGasCost;
    private string? _gasError;
    private string? _stackFailure;
    private byte _immediate;
    private int _stackHead;
    private bool _pendingStorageTouched;

    private UInt256[]? _stackBuffer;
    private int _stackCount;

    private byte[]? _memoryBuffer;
    private int _memoryByteCount;

    private byte[]? _returnDataBuffer;
    private int _returnDataByteCount;

    private readonly PooledDictionary<AddressAsKey, PooledDictionary<UInt256, UInt256>> _storageByAddress = [with(InitialStorageMapCapacity)];
    private readonly Stack<PooledDictionary<UInt256, UInt256>> _storageMapPool = new();
    private PooledDictionary<UInt256, UInt256>? _pendingStorageMap;

    private readonly long _limit;
    private readonly long _stepLimit;
    private long _capturedSteps;
    private long _resultSize;
    private long _flushedBytes;
    private bool _disposed;

    public GethLikeTxDirectStreamingTracer(
        Transaction? transaction,
        GethTraceOptions options,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        int flushThresholdBytes = DefaultFlushThresholdBytes,
        long destroyRefund = 0,
        bool isEip8037Enabled = false)
        : base(options, destroyRefund, isEip8037Enabled)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(flushThresholdBytes);

        _transaction = transaction;
        _limit = options.Limit;
        _stepLimit = options.OpcodeStepLimit;
        _writer = writer;
        _pipeWriter = pipeWriter;
        _cancellationToken = cancellationToken;
        _deadlineScope = options.DeadlineScope;
        _flushThresholdBytes = flushThresholdBytes;
        _flushedBytes = writer.BytesCommitted;
        IsTracingMemory = IsTracingFullMemory;
        IsTracingRefunds = true;
        IsTracingActions = true;
    }

    internal void ResetForNextTx(Transaction? transaction)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _transaction = transaction;
        _hasPendingOpcode = false;
        _pendingPc = 0;
        _pendingOpcode = default;
        _actionOnlyDetailReported = false;
        _pendingUndefined = false;
        _pendingGas = 0;
        _pendingGasCost = 0;
        _pendingStateGasCost = 0;
        _pendingStateGasReservoir = 0;
        _pendingDepth = 0;
        _pendingError = null;
        _pendingRefund = 0;
        _gasCostAlreadySet = false;
        _calculatedGasCost = null;
        _gasError = null;
        _stackFailure = null;
        _pendingStorageTouched = false;
        ResetRefund();
        _stackCount = 0;
        _memoryByteCount = 0;
        _returnDataByteCount = 0;
        // PooledDictionary.Clear makes the next insert rent new arrays without returning the old ones;
        // Dispose returns them to the pool and leaves the map reusable.
        foreach (PooledDictionary<UInt256, UInt256> map in _storageByAddress.Values)
        {
            map.Dispose();
            _storageMapPool.Push(map);
        }
        _storageByAddress.Dispose();
        _pendingStorageMap = null;
        _resultSize = 0;
        _capturedSteps = 0;
        ResetTrace();
    }

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        base.MarkAsSuccess(recipient, gasSpent, output, logs, stateRoot);
        Trace.Gas = gasSpent.SpentGas;
    }

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        FinalizePendingOpcode();
        if ((_limit != 0 && _resultSize > _limit) || (_stepLimit > 0 && _capturedSteps >= _stepLimit)) return;

        _hasPendingOpcode = true;
        _pendingPc = pc;
        _pendingOpcode = opcode;
        _actionOnlyDetailReported = false;
        _pendingUndefined = false;
        _pendingGas = gas;
        _pendingGasCost = 0;
        _pendingStateGasCost = 0;
        _pendingStateGasReservoir = 0;
        _pendingDepth = env.GetGethTraceDepth();
        _immediate = ReadEip8024Immediate(opcode, pc, in env);
        _pendingError = null;
        _pendingRefund = CurrentRefund;
        _gasCostAlreadySet = false;
        _calculatedGasCost = null;
        _gasError = null;
        _stackFailure = null;
        _pendingStorageTouched = false;
        _pendingStorageMap = null;
        _stackCount = 0;
        _memoryByteCount = 0;
        _returnDataByteCount = 0;
    }

    public override void ReportOperationRemainingGas(ulong gas)
    {
        if (_gasCostAlreadySet || !_hasPendingOpcode) return;
        _pendingGasCost = GetGasCost(_pendingGas, gas, _calculatedGasCost);
        _gasCostAlreadySet = true;
    }

    /// <inheritdoc/>
    public void ReportOperationGasCost(ulong gasCost)
    {
        if (_hasPendingOpcode)
        {
            _pendingGasCost = gasCost;
            _gasCostAlreadySet = true;
        }
    }

    /// <inheritdoc/>
    public void ReportOperationStateGasReservoir(ulong reservoir)
    {
        if (_hasPendingOpcode)
            _pendingStateGasReservoir = reservoir;
    }

    /// <inheritdoc/>
    public void ReportOperationStateGasCost(long stateGasCost)
    {
        if (_hasPendingOpcode)
            _pendingStateGasCost = stateGasCost;
    }

    /// <inheritdoc/>
    public void ReportOperationStart(ulong gasCost, int stackHead, int stackInputs, int stackGrowth)
    {
        _calculatedGasCost = gasCost;
        _stackHead = stackHead;
        _stackFailure = GetStackFailure(_pendingOpcode, stackHead, stackInputs, stackGrowth);
    }

    /// <inheritdoc/>
    public void ReportOperationReady(ulong gasCost, string? error)
    {
        _calculatedGasCost = gasCost;
        _gasError = error;
    }

    /// <inheritdoc/>
    public override void ReportActionErrorDetails(string error)
    {
        if (_hasPendingOpcode)
            _pendingError = error;
    }

    /// <remarks>
    /// Only the handler for opcodes the active fork does not define sends an action-only detail on a step that fails as a
    /// bad instruction; defined opcodes that fail as one, and code deposit errors, do not.
    /// </remarks>
    void ITxTracer.ReportActionErrorDetails(string error, bool actionOnly)
    {
        if (actionOnly)
            _actionOnlyDetailReported = true;
        else
            ReportActionErrorDetails(error);
    }

    /// <inheritdoc/>
    /// <remarks>As in Geth, a step that halts exceptionally carries its error and a zero gas cost.</remarks>
    public override void ReportOperationError(EvmExceptionType error)
    {
        if (!_hasPendingOpcode || IsRejectedActionPrecheck(error)) return;
        if (error == EvmExceptionType.BadInstruction && _actionOnlyDetailReported)
        {
            _pendingUndefined = true;
            _pendingError ??= $"invalid opcode: {OpcodeJsonNames.GetUndefinedName(_pendingOpcode)}";
        }
        _pendingError ??= GetStepError(error, _pendingOpcode, _immediate, _stackHead, _stackFailure, _pendingGas,
            _calculatedGasCost, _gasError);
        _pendingGasCost = 0;
        _pendingStateGasCost = 0;
    }

    public override void SetOperationMemorySize(ulong newSize)
    {
        // Memory size is implicit in the data captured by SetOperationMemory — no separate field in JSON.
    }

    public override void SetOperationStack(TraceStack stack)
    {
        if (!IsTracingStack || !_hasPendingOpcode) return;
        int count = stack.Count;
        _stackCount = count;
        if (count == 0) return;

        EnsureBuffer(ref _stackBuffer, count);
        for (int i = 0; i < count; i++)
        {
            _stackBuffer[i] = stack.PeekUInt256(count - 1 - i);
        }
    }

    public override void SetOperationMemory(TraceMemory memoryTrace)
    {
        if (!IsTracingFullMemory || !_hasPendingOpcode) return;
        int wordCount = (int)((memoryTrace.Size + EvmWordSize - 1) / EvmWordSize);
        if (wordCount == 0) { _memoryByteCount = 0; return; }

        int needed = wordCount * EvmWordSize;
        EnsureBuffer(ref _memoryBuffer, needed);
        Span<byte> destination = _memoryBuffer.AsSpan(0, needed);
        int copyLength = Math.Min((int)memoryTrace.Size, needed);
        if (copyLength > 0)
        {
            memoryTrace.Slice(0, copyLength, limit: false).CopyTo(destination);
        }
        if (copyLength < needed) destination[copyLength..].Clear();
        _memoryByteCount = needed;
    }

    public override void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue) =>
        RecordStorage(address, storageIndex, newValue);

    public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) =>
        RecordStorage(address, storageIndex, value);

    private void RecordStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value)
    {
        if (!IsTracingOpLevelStorage || !_hasPendingOpcode) return;
        if (!_storageByAddress.TryGetValue(address, out PooledDictionary<UInt256, UInt256>? contractStorage))
        {
            contractStorage = _storageMapPool.TryPop(out PooledDictionary<UInt256, UInt256>? pooled)
                ? pooled
                : [with(InitialStorageMapCapacity)];
            _storageByAddress[address] = contractStorage;
        }
        contractStorage[storageIndex] = new UInt256(value, isBigEndian: true);
        _pendingStorageMap = contractStorage;
        _pendingStorageTouched = true;
    }

    public override void SetOperationReturnData(ReadOnlySpan<byte> returnData)
    {
        if (!_hasPendingOpcode) return;
        int needed = returnData.Length;
        if (needed == 0) { _returnDataByteCount = 0; return; }

        // The source buffer is reused across opcodes, so copy the bytes into our own scratch.
        EnsureBuffer(ref _returnDataBuffer, needed);
        returnData.CopyTo(_returnDataBuffer.AsSpan(0, needed));
        _returnDataByteCount = needed;
    }

    public override GethLikeTxTrace BuildResult()
    {
        FinalizePendingOpcode();
        GethLikeTxTrace result = base.BuildResult();
        result.TxHash = _transaction?.Hash;
        return result;
    }

    // Dispose is left as a no-op: the per-tx `using` in TransactionProcessorAdapterExtensions
    // would otherwise release the pooled buffers between txs and defeat reuse. The owning
    // block tracer drives the real cleanup via ReleaseResources from EndBlockTrace/Dispose.

    internal void ReleaseResources()
    {
        if (_disposed) return;
        ReturnPooledBuffers();
        _disposed = true;
    }

    private static void EnsureBuffer<T>([NotNull] ref T[]? buffer, int requiredLength)
    {
        if (buffer is not null && buffer.Length >= requiredLength) return;
        if (buffer is not null) ArrayPool<T>.Shared.Return(buffer);
        buffer = ArrayPool<T>.Shared.Rent(requiredLength);
    }

    private void ReturnPooledBuffers()
    {
        if (_stackBuffer is not null) { ArrayPool<UInt256>.Shared.Return(_stackBuffer); _stackBuffer = null; }
        if (_memoryBuffer is not null) { ArrayPool<byte>.Shared.Return(_memoryBuffer); _memoryBuffer = null; }
        if (_returnDataBuffer is not null) { ArrayPool<byte>.Shared.Return(_returnDataBuffer); _returnDataBuffer = null; }
        foreach (PooledDictionary<UInt256, UInt256> map in _storageByAddress.Values) map.Dispose();
        _storageByAddress.Dispose();

        while (_storageMapPool.TryPop(out PooledDictionary<UInt256, UInt256>? map)) map.Dispose();

        _pendingStorageMap = null;
    }

    private void FinalizePendingOpcode()
    {
        if (!_hasPendingOpcode) return;
        WriteOpcodeJson();
        _hasPendingOpcode = false;
        FlushToWireIfOverThreshold();
    }

    private void WriteOpcodeJson()
    {
        _writer.WriteStartObject();
        // Exclude the array separator: Geth counts individually serialized log objects.
        long entryStart = _writer.BytesCommitted + _writer.BytesPending - 1;
        _writer.WriteNumber("pc"u8, _pendingPc);
        if (_pendingUndefined)
            _writer.WriteString("op"u8, OpcodeJsonNames.GetUndefinedName(_pendingOpcode));
        else
            _writer.WriteString("op"u8, GetOpcodeJsonName(_pendingOpcode));
        _writer.WriteNumber("gas"u8, _pendingGas);
        _writer.WriteNumber("gasCost"u8, _pendingGasCost);
        if (_pendingStateGasCost != 0) _writer.WriteNumber("stateGasCost"u8, _pendingStateGasCost);
        if (_pendingStateGasReservoir != 0) _writer.WriteNumber("stateGasReservoir"u8, _pendingStateGasReservoir);
        _writer.WriteNumber("depth"u8, _pendingDepth);

        if (_pendingRefund != 0) _writer.WriteNumber("refund"u8, _pendingRefund);

        if (_pendingError is not null) _writer.WriteString("error"u8, _pendingError);

        if (IsTracingStack) WriteStackArrayIfPresent();
        if (IsTracingFullMemory && _memoryByteCount > 0) WriteMemoryArrayIfPresent();
        if (IsTracingOpLevelStorage && _pendingStorageTouched) WriteStorageObjectIfPresent();
        if (IsTracingReturnData && _returnDataByteCount > 0) WriteReturnDataValue();

        _writer.WriteEndObject();
        if (_stepLimit > 0) _capturedSteps++;
        if (_limit > 0)
            _resultSize += _writer.BytesCommitted + _writer.BytesPending - entryStart;
    }

    private void WriteReturnDataValue()
    {
        // Hex-encode in fixed-size string segments so a large return value is flushed as it is written instead of
        // being materialized as one token first; hex digits are never escaped, so the bytes match a single string.
        Span<byte> hex = stackalloc byte[Math.Min(_returnDataByteCount, ReturnDataHexChunkBytes) * 2];
        _writer.WritePropertyName("returnData"u8);
        _writer.WriteStringValueSegment("0x"u8, isFinalSegment: false);
        ReadOnlySpan<byte> remaining = _returnDataBuffer.AsSpan(0, _returnDataByteCount);
        while (remaining.Length > ReturnDataHexChunkBytes)
        {
            remaining[..ReturnDataHexChunkBytes].OutputBytesToByteHex(hex, extraNibble: false);
            _writer.WriteStringValueSegment(hex, isFinalSegment: false);
            remaining = remaining[ReturnDataHexChunkBytes..];
            FlushToWireIfOverThreshold();
        }
        Span<byte> last = hex[..(remaining.Length * 2)];
        remaining.OutputBytesToByteHex(last, extraNibble: false);
        _writer.WriteStringValueSegment(last, isFinalSegment: true);
    }

    private void WriteStackArrayIfPresent()
    {
        _writer.WriteStartArray("stack"u8);
        foreach (UInt256 word in _stackBuffer.AsSpan(0, _stackCount))
        {
            HexWriter.WriteUInt256HexRawValue(_writer, word);
        }
        _writer.WriteEndArray();
    }

    private void WriteMemoryArrayIfPresent()
    {
        _writer.WriteStartArray("memory"u8);
        for (int offset = 0; offset < _memoryByteCount; offset += EvmWordSize)
        {
            ReadOnlySpan<byte> slot = _memoryBuffer!.AsSpan(offset, EvmWordSize);
            if (slot.IndexOfAnyExcept((byte)0) < 0)
            {
                _writer.WriteStringValue(ZeroMemoryWord);
            }
            else
            {
                HexWriter.WriteFixed32HexRawValue(_writer, slot, addHexPrefix: true);
            }
            FlushToWireIfOverThreshold();
        }
        _writer.WriteEndArray();
    }

    private void WriteStorageObjectIfPresent()
    {
        _writer.WriteStartObject("storage"u8);
        foreach (KeyValuePair<UInt256, UInt256> kv in _pendingStorageMap!)
        {
            HexWriter.WriteUInt256StorageSlot(_writer, kv.Key, kv.Value);
            FlushToWireIfOverThreshold();
        }
        _writer.WriteEndObject();
    }

    private void FlushToWireIfOverThreshold()
    {
        if (_pipeWriter is null || _writer.BytesCommitted + _writer.BytesPending - _flushedBytes < _flushThresholdBytes) return;
        _writer.Flush();
        // Exclude transport wait, not execution time already spent before the flush.
        GethTraceDeadline? deadline = _deadlineScope?.Current;
        deadline?.Pause();
        try
        {
            _pipeWriter.FlushAsync(_cancellationToken).SafeWait();
        }
        finally
        {
            deadline?.Resume();
        }
        _flushedBytes = _writer.BytesCommitted;
    }

}
