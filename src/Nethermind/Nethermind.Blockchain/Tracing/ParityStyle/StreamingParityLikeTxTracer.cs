// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

/// <summary>
/// Streams the <c>vmTrace</c> portion of a parity-style trace straight to a
/// <see cref="Utf8JsonWriter"/> as opcodes execute. Action tree and state-diff stay
/// buffered in the base class — their JSON shape needs parent-known fields before children.
/// </summary>
/// <remarks>
/// The streamed value fills a slot the caller wrote as <c>"vmTrace":</c> before
/// constructing this tracer. When vmTrace is not requested but the slot is open, the
/// constructor writes <c>null</c>. Mirrors <see cref="GethStyle.GethLikeTxDirectStreamingTracer"/>.
/// </remarks>
public class StreamingParityLikeTxTracer : ParityLikeTxTracer
{
    private const int DefaultFlushThresholdBytes = 1024 * 1024;
    private const int DefaultFlushIntervalEntries = 8192;
    private const int InitialFrameStackCapacity = 8;
    private const int MaxPooledTraceItems = 256;
    private const int MaxPooledStorageDictionaryCapacity = 64;
    private const int MaxPooledActions = 8192;
    private const int MaxPooledSubtraceSlots = 8192;
    private const int MaxPooledTraceAddressElements = 128 * 1024;
    private const int MaxPooledOperationBufferBytes = 16 * 1024;
    private static readonly SerializedTraces.Pool BufferedVmTraces = new(8, 16);

    private readonly Utf8JsonWriter _writer;
    private readonly PipeWriter? _pipeWriter;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _fillVmTraceSlot;
    private bool _streamVmTrace;
    private bool _wroteVmFrame;
    private readonly int _flushThresholdBytes;
    private readonly int _flushIntervalEntries;

    private bool _hasPendingOp;
    private bool _pushAssigned;
    private int _pendingPc;
    private Instruction _pendingOpcode;
    private ulong _pendingCost;
    private ulong _pendingUsed;
    private long _pendingStateGasCost;
    private ulong _pendingStateUsed;
    private bool _pendingHalted;

    private byte[]? _memoryBuffer;
    private int _memoryByteCount;
    private long _memoryOffset;
    private bool _hasMemory;

    private byte[]? _storageKeyBuffer;
    private int _storageKeyByteCount;
    private byte[]? _storageValueBuffer;
    private int _storageValueByteCount;
    private bool _hasStorage;

    // The words an operation pushes, packed into one buffer that is reused across operations.
    private readonly ArrayPoolList<(int Offset, int Length)> _pushItems = [with(4)];
    private byte[]? _pushBytes;
    private int _pushBytesUsed;

    private readonly ArrayPoolList<VmFrame> _streamingFrames = [with(InitialFrameStackCapacity)];
    private readonly ArrayPoolList<VmFrame> _framePool = [with(InitialFrameStackCapacity)];

    private readonly ArrayPoolList<ParityTraceAction> _actionPool = [with(InitialFrameStackCapacity)];
    private int _pooledSubtraceSlots;
    private readonly ArrayPoolList<ParityAccountStateChange> _accountStateChangePool = [with(InitialFrameStackCapacity)];
    private readonly ArrayPoolList<Dictionary<UInt256, ParityStateChange<byte[]>?>> _storageDictPool = [with(InitialFrameStackCapacity)];
    private readonly ArrayPoolList<ParityStateChange<byte[]>> _byteStateChangePool = [with(InitialFrameStackCapacity)];
    private readonly ArrayPoolList<ParityStateChange<UInt256?>> _uint256StateChangePool = [with(InitialFrameStackCapacity)];
    private readonly RetainingArrayPool<byte> _inputPool = new();
    private long _pooledInputCharge;

    /// <summary>The bytes of input arrays the tracer keeps for its next traces; they stay charged to <see cref="ParityLikeTxTracer.DataBudget"/>.</summary>
    public long PooledInputBytes => _inputPool.RetainedLength;
    private readonly RetainingArrayPool<int> _traceAddressPool = new();

    private long _flushedBytes;
    private int _entriesSinceLastFlush;
    private bool _disposed;

    private bool _outerOpHasSubWritten;

    /// <summary>Set when the response is kept whole in memory, so the streamed vmTrace counts against its limit.</summary>
    public TraceOutputLimit? OutputLimit { get; init; }

    /// <summary>The number of serialized bytes between flushes.</summary>
    public readonly record struct FlushThreshold(int Bytes)
    {
        /// <summary>The threshold used by the trace RPC.</summary>
        public static FlushThreshold Default => new(DefaultFlushThresholdBytes);
    }

    public StreamingParityLikeTxTracer(
        Block block,
        Transaction? tx,
        ParityTraceTypes parityTraceTypes,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        bool fillVmTraceSlot,
        int flushIntervalEntries = DefaultFlushIntervalEntries,
        IReleaseSpec? spec = null)
        : this(block, tx, parityTraceTypes, writer, pipeWriter, cancellationToken, fillVmTraceSlot, default,
            ValidateThreshold(flushIntervalEntries, nameof(flushIntervalEntries)), spec)
    {
    }

    public StreamingParityLikeTxTracer(
        Block block,
        Transaction? tx,
        ParityTraceTypes parityTraceTypes,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        bool fillVmTraceSlot,
        FlushThreshold flushThreshold,
        IReleaseSpec? spec = null)
        : this(block, tx, parityTraceTypes, writer, pipeWriter, cancellationToken, fillVmTraceSlot,
            new FlushThreshold(ValidateThreshold(flushThreshold.Bytes, nameof(flushThreshold))), 0, spec)
    {
    }

    private static int ValidateThreshold(int value, string parameter) => value > 0 ? value : throw new ArgumentOutOfRangeException(parameter);

    private StreamingParityLikeTxTracer(
        Block block,
        Transaction? tx,
        ParityTraceTypes parityTraceTypes,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        bool fillVmTraceSlot,
        FlushThreshold flushThreshold,
        int flushIntervalEntries,
        IReleaseSpec? spec)
        : base(block, tx, parityTraceTypes, spec)
    {
        ArgumentNullException.ThrowIfNull(writer);

        _writer = writer;
        _pipeWriter = pipeWriter;
        _cancellationToken = cancellationToken;
        _fillVmTraceSlot = fillVmTraceSlot;
        _streamVmTrace = StreamsVmTraceOf(tx);
        _flushThresholdBytes = flushThreshold.Bytes;
        _flushIntervalEntries = flushIntervalEntries;
        _flushedBytes = writer.BytesCommitted;

        if (fillVmTraceSlot && !IsTracingInstructions)
        {
            _writer.WriteNullValue();
        }
    }

    public void ResetForNextTx(Block block, Transaction? tx)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ResetTracerState(block, tx);
        _wroteVmFrame = false;
        _streamVmTrace = StreamsVmTraceOf(tx);

        _hasPendingOp = false;
        _pushAssigned = false;
        _pendingPc = 0;
        _pendingCost = 0;
        _pendingUsed = 0;
        _outerOpHasSubWritten = false;
        ReleaseOpBuffers();

        while (_streamingFrames.Count > 0)
        {
            ReturnFrame(PopLast(_streamingFrames));
        }

        _flushedBytes = _writer.BytesCommitted + _writer.BytesPending;
        _entriesSinceLastFlush = 0;

        if (_fillVmTraceSlot && !IsTracingInstructions)
        {
            _writer.WriteNullValue();
        }
    }

    public void ReleaseResources()
    {
        if (_disposed) return;
        _disposed = true;

        RecycleTrace();
        base.ReleaseRetainedData();

        ReturnByteBuffer(ref _memoryBuffer);
        ReturnByteBuffer(ref _storageKeyBuffer);
        ReturnByteBuffer(ref _storageValueBuffer);
        ReleasePushBuffers();
        ReturnByteBuffer(ref _pushBytes);

        while (_streamingFrames.Count > 0)
        {
            ReturnFrame(PopLast(_streamingFrames));
        }

        while (_framePool.Count > 0)
        {
            PopLast(_framePool).ReleaseBuffers();
        }
        _streamingFrames.Dispose();
        _framePool.Dispose();
        _actionPool.Dispose();
        _accountStateChangePool.Dispose();
        _storageDictPool.Dispose();
        _byteStateChangePool.Dispose();
        _uint256StateChangePool.Dispose();
        _pushItems.Dispose();
        _inputPool.Clear();
        DataBudget.Release(_pooledInputCharge);
        _pooledInputCharge = 0;
        _traceAddressPool.Clear();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The buffers of the released trace go back to the pools first. The input arrays the tracer keeps for its next
    /// traces stay charged; when the budget has no room for them, the tracer drops them.
    /// </remarks>
    public override void ReleaseRetainedData()
    {
        RecycleTrace();
        base.ReleaseRetainedData();
        if (_memoryBuffer is { Length: > MaxPooledOperationBufferBytes }) ReturnByteBuffer(ref _memoryBuffer);
        if (_pushBytes is { Length: > MaxPooledOperationBufferBytes }) ReturnByteBuffer(ref _pushBytes);

        long pooled = _inputPool.RetainedLength;
        if (pooled > _pooledInputCharge && !DataBudget.TryAdd(pooled - _pooledInputCharge))
        {
            _inputPool.Clear();
            pooled = 0;
        }

        if (pooled < _pooledInputCharge) DataBudget.Release(_pooledInputCharge - pooled);
        _pooledInputCharge = pooled;
    }

    /// <summary>Drops the input arrays kept for later traces and gives back their charge.</summary>
    public void DropPooledInputs()
    {
        _inputPool.Clear();
        DataBudget.Release(_pooledInputCharge);
        _pooledInputCharge = 0;
    }

    private void RecycleTrace()
    {
        ReturnActiveExcludedActions();
        if (_trace.Action is not null)
        {
            ReturnActionTree(_trace.Action);
            _trace.Action = null;
        }

        if (_trace.StateChanges is not null)
        {
            ReturnStateChanges(_trace.StateChanges);
            if (_trace.StateChanges.EnsureCapacity(0) > MaxPooledTraceItems) _trace.StateChanges = [];
        }

        ClearTraceReferences();
    }

    private static T PopLast<T>(ArrayPoolList<T> list)
    {
        int last = list.Count - 1;
        T item = list[last];
        list.Truncate(last);
        return item;
    }

    private static T PeekLast<T>(ArrayPoolList<T> list) => list[list.Count - 1];

    protected override ParityTraceAction RentAction()
    {
        if (_actionPool.Count == 0) return new ParityTraceAction();
        ParityTraceAction action = PopLast(_actionPool);
        _pooledSubtraceSlots -= action.Subtraces.Capacity;
        action.Reset();
        return action;
    }

    protected override CappedArray<int> RentTraceAddress(int length)
    {
        if (length == 0) return CappedArray<int>.Empty;
        return new CappedArray<int>(_traceAddressPool.Rent(length), length);
    }

    protected override void ReturnTraceAddress(CappedArray<int> address)
    {
        if (address.IsNotNull && address.UnderlyingLength > 0)
        {
            int[] buffer = address.UnderlyingArray!;
            if (_traceAddressPool.RetainedLength + buffer.Length <= MaxPooledTraceAddressElements)
                _traceAddressPool.Return(buffer);
            else
                ArrayPool<int>.Shared.Return(buffer);
        }
    }

    protected override ParityAccountStateChange RentAccountStateChange()
    {
        if (_accountStateChangePool.Count == 0) return new ParityAccountStateChange();
        return PopLast(_accountStateChangePool);
    }

    protected override Dictionary<UInt256, ParityStateChange<byte[]>?> RentStorageDictionary()
    {
        if (_storageDictPool.Count == 0) return [];
        return PopLast(_storageDictPool);
    }

    protected override ParityStateChange<byte[]> RentByteStateChange(byte[]? before, byte[]? after)
    {
        if (_byteStateChangePool.Count == 0) return new ParityStateChange<byte[]>(before, after);
        ParityStateChange<byte[]> sc = PopLast(_byteStateChangePool);
        sc.Before = before;
        sc.After = after;
        return sc;
    }

    protected override ParityStateChange<UInt256?> RentNullableUInt256StateChange(UInt256? before, UInt256? after)
    {
        if (_uint256StateChangePool.Count == 0) return new ParityStateChange<UInt256?>(before, after);
        ParityStateChange<UInt256?> sc = PopLast(_uint256StateChangePool);
        sc.Before = before;
        sc.After = after;
        return sc;
    }

    /// <remarks>
    /// A kept array is charged already, so it moves into the trace without a new charge. A new one is charged before it
    /// is rented: a charge may wait for room, and an array rented first would be held outside the budget meanwhile.
    /// </remarks>
    protected override CappedArray<byte> CopyInput(ReadOnlyMemory<byte> input)
    {
        if (input.IsEmpty) return CappedArray<byte>.Empty;
        if (_inputPool.TryRentRetained(input.Length, out byte[]? rented))
        {
            // Its charge as a kept input becomes trace data.
            int moved = (int)Math.Min(rented.Length, _pooledInputCharge);
            _pooledInputCharge -= moved;
            TakeOverRetainedData(moved);
        }
        else
        {
            Retain(RetainingArrayPool<byte>.SharedRentLength(input.Length));
            rented = ArrayPool<byte>.Shared.Rent(input.Length);
        }

        CappedArray<byte> buffer = new(rented, input.Length);
        input.Span.CopyTo(buffer.AsSpan());
        return buffer;
    }

    protected override void ReturnInputBytes(in CappedArray<byte> input)
    {
        if (input.IsNotNull && input.UnderlyingLength > 0)
        {
            _inputPool.Return(input.UnderlyingArray!);
        }
    }

    protected override void ChargeRetainedData(int length)
    {
        if (_pooledInputCharge > 0)
        {
            if (DataBudget.TryAdd(length)) return;
            DropPooledInputs();
        }

        base.ChargeRetainedData(length);
    }

    protected override void ReturnExcludedAction(ParityTraceAction action)
    {
        int inputBytes = action.Input.UnderlyingLength;
        ReturnActionTree(action);
        if (inputBytes == 0) return;

        _pooledInputCharge += inputBytes;
        TransferRetainedData(inputBytes);
    }

    /// <summary>Returns an action tree that left this tracer via <see cref="BuildResult"/> so a later
    /// replacement (for example attaching a reward) does not leak pooled nodes.</summary>
    internal void ReturnBuiltActionTree(ParityTraceAction action) => ReturnActionTree(action);

    private void ReturnActionTree(ParityTraceAction action)
    {
        List<ParityTraceAction> subtraces = action.Subtraces;
        for (int i = 0; i < subtraces.Count; i++)
        {
            ReturnActionTree(subtraces[i]);
        }
        ReturnTraceAddress(action.TraceAddress);
        ReturnInputBytes(action.Input);
        if (_actionPool.Count < MaxPooledActions && subtraces.Capacity <= MaxPooledSubtraceSlots - _pooledSubtraceSlots)
        {
            action.Reset();
            _actionPool.Add(action);
            _pooledSubtraceSlots += subtraces.Capacity;
        }
    }

    private void ReturnStateChanges(Dictionary<Address, ParityAccountStateChange> changes)
    {
        foreach (ParityAccountStateChange account in changes.Values)
        {
            if (account.Storage is not null)
            {
                foreach (KeyValuePair<UInt256, ParityStateChange<byte[]>?> kv in account.Storage)
                {
                    if (kv.Value is not null) ReturnByteStateChange(kv.Value);
                }
                Dictionary<UInt256, ParityStateChange<byte[]>?> storage = account.Storage;
                if (_storageDictPool.Count < MaxPooledTraceItems && storage.EnsureCapacity(0) <= MaxPooledStorageDictionaryCapacity)
                {
                    storage.Clear();
                    _storageDictPool.Add(storage);
                }
                account.Storage = null;
            }
            if (account.Balance is not null) { ReturnStateChange(account.Balance); account.Balance = null; }
            if (account.Code is not null) { ReturnByteStateChange(account.Code); account.Code = null; }
            if (account.Nonce is not null) { ReturnStateChange(account.Nonce); account.Nonce = null; }
            if (_accountStateChangePool.Count < MaxPooledTraceItems) _accountStateChangePool.Add(account);
        }
    }

    private void ReturnByteStateChange(ParityStateChange<byte[]> change)
    {
        change.Before = null;
        change.After = null;
        if (_byteStateChangePool.Count < MaxPooledTraceItems) _byteStateChangePool.Add(change);
    }

    private void ReturnStateChange(ParityStateChange<UInt256?> change)
    {
        if (_uint256StateChangePool.Count < MaxPooledTraceItems) _uint256StateChangePool.Add(change);
    }

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
    {
        if (!_streamVmTrace) { base.StartOperation(pc, opcode, gas, env); return; }

        VmFrame frame = PeekLast(_streamingFrames);
        FinalizePendingOp(frame, closeWithNullSub: true);

        if (!frame.JsonObjectOpened)
        {
            OpenFrameJson(frame);
        }

        _hasPendingOp = true;
        _pushAssigned = false;
        _pendingPc = pc;
        _pendingOpcode = opcode;
        _pendingCost = gas;
        _pendingUsed = 0;
        _pendingStateGasCost = 0;
        _pendingStateUsed = 0;
        _gasAlreadySetForCurrentOp = false;
        ClearOperationExecutionCost();
        ReleaseOpBuffers();
    }

    protected override void SetOperationStateGasCost(long stateGasCost)
    {
        if (!_streamVmTrace) { base.SetOperationStateGasCost(stateGasCost); return; }

        if (_hasPendingOp) _pendingStateGasCost = stateGasCost;
    }

    protected override void SetOperationRemainingStateGas(ulong reservoir)
    {
        if (!_streamVmTrace) { base.SetOperationRemainingStateGas(reservoir); return; }

        if (_hasPendingOp) _pendingStateUsed = reservoir;
    }

    public override void ReportOperationRemainingGas(ulong gas)
    {
        if (!_streamVmTrace) { base.ReportOperationRemainingGas(gas); return; }

        if (_gasAlreadySetForCurrentOp || !_hasPendingOp) return;
        _gasAlreadySetForCurrentOp = true;

        if (!_treatGasParityStyle) _pendingCost = GetOperationCost(_pendingCost, gas, _pendingStateGasCost);
        _pendingUsed = gas;
        _pushAssigned = true;
        _treatGasParityStyle = false;
    }

    public override void ReportOperationError(EvmExceptionType error)
    {
        if (!_streamVmTrace) { base.ReportOperationError(error); return; }

        if (error is EvmExceptionType.NotEnoughBalance or EvmExceptionType.CallDepthExceeded || !_hasPendingOp) return;

        if (IsRejectedBeforeExecution(_pendingOpcode, error))
        {
            _hasPendingOp = false;
            ReleaseOpBuffers();
        }
        else
        {
            _pendingHalted = true;
        }
    }

    public override void ReportStackPush(in ReadOnlySpan<byte> stackItem)
    {
        if (!_streamVmTrace) { base.ReportStackPush(stackItem); return; }

        int offset = _pushBytesUsed;
        int used = offset + stackItem.Length;
        if (_pushBytes is null || _pushBytes.Length < used)
        {
            byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Max(used, 2 * (_pushBytes?.Length ?? 0)));
            if (_pushBytes is not null)
            {
                _pushBytes.AsSpan(0, offset).CopyTo(grown);
                ArrayPool<byte>.Shared.Return(_pushBytes);
            }

            _pushBytes = grown;
        }

        stackItem.CopyTo(_pushBytes.AsSpan(offset));
        _pushBytesUsed = used;
        _pushItems.Add((offset, stackItem.Length));
    }

    public override void ReportMemoryChange(long offset, in ReadOnlySpan<byte> data)
    {
        if (!_streamVmTrace) { base.ReportMemoryChange(offset, data); return; }

        if (data.IsEmpty) return;

        EnsureBuffer(ref _memoryBuffer, data.Length);
        data.CopyTo(_memoryBuffer);
        _memoryByteCount = data.Length;
        _memoryOffset = offset;
        _hasMemory = true;
    }

    public override void ReportOperationStorageChange(in ReadOnlySpan<byte> key, in ReadOnlySpan<byte> value)
    {
        if (!_streamVmTrace) { base.ReportOperationStorageChange(key, value); return; }

        EnsureBuffer(ref _storageKeyBuffer, key.Length);
        key.CopyTo(_storageKeyBuffer);
        _storageKeyByteCount = key.Length;

        EnsureBuffer(ref _storageValueBuffer, value.Length);
        value.CopyTo(_storageValueBuffer);
        _storageValueByteCount = value.Length;

        _hasStorage = true;
    }

    public override void ReportByteCode(ReadOnlyMemory<byte> byteCode)
    {
        if (!_streamVmTrace) { base.ReportByteCode(byteCode); return; }

        if (_streamingFrames.Count == 0) return;

        VmFrame frame = PeekLast(_streamingFrames);
        ReadOnlySpan<byte> codeSpan = byteCode.Span;
        EnsureBuffer(ref frame.CodeBuffer, codeSpan.Length);
        codeSpan.CopyTo(frame.CodeBuffer);
        frame.CodeLength = codeSpan.Length;
    }

    public override void ReportGasUpdateForVmTrace(ulong refund, ulong gasAvailable)
    {
        if (!_streamVmTrace) { base.ReportGasUpdateForVmTrace(refund, gasAvailable); return; }

        if (!_hasPendingOp) return;

        _pendingUsed = gasAvailable;
        if (!_gasAlreadySetForCurrentOp)
        {
            _gasAlreadySetForCurrentOp = true;
            _pushAssigned = true;
            _treatGasParityStyle = false;
        }
    }

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
        ExecutionType callType, bool isPrecompileCall = false)
    {
        // Mirrors the base tracer, which adds the gas forwarded to a CREATE/CREATE2 frame to the operation's cost.
        if (_streamVmTrace && _hasPendingOp && callType.IsAnyCreate()) _pendingCost += gas;

        base.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
    }

    public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to,
        ReadOnlyMemory<byte> input, ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
    {
        // Mirrors the base tracer, which adds the gas made available to a rejected creation to the operation's cost.
        if (_streamVmTrace && _hasPendingOp && callType.IsAnyCreate()) _pendingCost += gas;

        base.ReportRejectedAction(gas, gasLeft, value, from, to, input, callType, error, isPrecompileCall);
    }

    protected override void OnEnterVmFrame(ParityTraceAction action)
    {
        if (!_streamVmTrace) { base.OnEnterVmFrame(action); return; }

        VmFrame frame = RentFrame();

        if (action.Type == "suicide")
        {
            frame.IsSuicide = true;
            _streamingFrames.Add(frame);
            return;
        }

        if (_hasPendingOp)
        {
            _writer.WriteStartObject();
            _writer.WritePropertyName("sub"u8);
            frame.OuterPendingPc = _pendingPc;
            frame.OuterPendingCost = _pendingCost;
            frame.OuterPendingStateGasCost = _pendingStateGasCost;
            _hasPendingOp = false;
            frame.HasPendingParentOpToClose = true;
        }

        _streamingFrames.Add(frame);
    }

    protected override void OnLeaveVmFrame(ParityTraceAction action)
    {
        if (!_streamVmTrace) { base.OnLeaveVmFrame(action); return; }

        VmFrame frame = PopLast(_streamingFrames);

        bool hadPendingParent = frame.HasPendingParentOpToClose;
        int outerPc = frame.OuterPendingPc;
        ulong outerCost = frame.OuterPendingCost;
        long outerStateGasCost = frame.OuterPendingStateGasCost;
        try
        {
            if (frame.IsSuicide) return;

            FinalizePendingOp(frame, closeWithNullSub: true);
            _wroteVmFrame = true;
            if (frame.JsonObjectOpened)
            {
                _writer.WriteEndArray();
                _writer.WriteEndObject();
            }
            else
            {
                WriteEmptyFrame(frame);
            }
        }
        finally
        {
            ReturnFrame(frame);
        }

        if (hadPendingParent)
        {
            ReleaseOpBuffers();
            _pendingPc = outerPc;
            _pendingCost = outerCost;
            _pendingUsed = 0;
            _pendingStateGasCost = outerStateGasCost;
            _pendingStateUsed = 0;
            _pushAssigned = false;
            _gasAlreadySetForCurrentOp = false;
            _hasPendingOp = true;
            _outerOpHasSubWritten = true;
        }

        _gasAlreadySetForCurrentOp = false;
        _treatGasParityStyle = true;

        MaybeFlushToWire();
    }

    /// <summary>Whether <paramref name="tx"/>'s vmTrace is written as it executes.</summary>
    /// <remarks>
    /// An EIP-8141 frame transaction's is buffered and written once it ends: each frame's operation carries
    /// the frame's gas limit and its receipt's gasUsed, which only the end of the transaction reports.
    /// A null transaction is the reward placeholder: it never runs the EVM, so the slot is filled with
    /// <c>null</c> from <see cref="BuildResult"/> rather than left open for streaming opcodes.
    /// </remarks>
    private bool StreamsVmTraceOf(Transaction? tx) =>
        tx is not null && _fillVmTraceSlot && IsTracingInstructions && tx.Type != TxType.FrameTx;

    public override ParityLikeTxTrace BuildResult()
    {
        if (_streamVmTrace)
        {
            FinalizePendingOp(_streamingFrames.Count > 0 ? PeekLast(_streamingFrames) : null, closeWithNullSub: true);
        }
        if (_streamVmTrace && !_wroteVmFrame) _writer.WriteNullValue();
        ParityTraceAction? action = _trace.Action;
        ParityLikeTxTrace result = base.BuildResult();
        if (action is not null && result.Action is null) ReturnActionTree(action);
        if (_fillVmTraceSlot && IsTracingInstructions && !_streamVmTrace)
        {
            WriteMaterializedVmTrace(result.VmTrace);
        }

        return result;
    }

    private void WriteMaterializedVmTrace(ParityVmTrace? trace)
    {
        if (OutputLimit is not { } limit)
        {
            TypeInfoJsonSerializer.Serialize(_writer, trace, EthereumJsonSerializer.JsonOptions);
            return;
        }

        JsonWriterOptions options = _writer.Options;
        options.MaxDepth = Math.Max(1, options.MaxDepth - _writer.CurrentDepth);
        SerializedTraces serialized = BufferedVmTraces.Rent(options);
        try
        {
            Utf8JsonWriter writer = serialized.Start(options, limit, _writer.BytesCommitted + _writer.BytesPending);
            TypeInfoJsonSerializer.Serialize(writer, trace, EthereumJsonSerializer.JsonOptions);
            writer.Flush();
            serialized.Seal();
            _writer.WriteRawValue(serialized.Written, skipInputValidation: true);
        }
        finally
        {
            BufferedVmTraces.Return(serialized);
        }
    }

    /// <param name="frame">The frame the pending operation runs in, whose code names it.</param>
    private void FinalizePendingOp(VmFrame? frame, bool closeWithNullSub)
    {
        if (!_hasPendingOp) return;

        if (_outerOpHasSubWritten)
        {
            EmitOuterOpTail(frame);
            _outerOpHasSubWritten = false;
        }
        else
        {
            EmitPendingOpUpToSub(frame);
            if (closeWithNullSub)
            {
                _writer.WriteNullValue();
                _writer.WriteEndObject();
            }
        }

        _hasPendingOp = false;
        ReleaseOpBuffers();
        MaybeFlushToWire(completedEntry: true);
    }

    private void EmitOuterOpTail(VmFrame? frame)
    {
        _writer.WriteNumber("cost"u8, _pendingCost);
        WritePendingStateGasCost();
        WritePendingEx();
        WritePendingOpName(frame);
        _writer.WriteNumber("pc"u8, _pendingPc);
        _writer.WriteEndObject();
    }

    private void EmitPendingOpUpToSub(VmFrame? frame)
    {
        _writer.WriteStartObject();
        _writer.WriteNumber("cost"u8, _pendingCost);
        WritePendingStateGasCost();
        WritePendingEx();
        WritePendingOpName(frame);
        _writer.WriteNumber("pc"u8, _pendingPc);
        _writer.WritePropertyName("sub"u8);
    }

    private void WritePendingOpName(VmFrame? frame)
    {
        if (frame is not null && (uint)_pendingPc < (uint)frame.CodeLength)
        {
            _writer.WriteString("op"u8, OpcodeJsonNames.Get((Instruction)frame.CodeBuffer![_pendingPc]));
        }
    }

    private void WritePendingStateGasCost()
    {
        if (_pendingStateGasCost != 0) _writer.WriteNumber("stateGasCost"u8, _pendingStateGasCost);
    }

    private void WritePendingEx()
    {
        _writer.WritePropertyName("ex"u8);
        if (_pendingHalted)
        {
            _writer.WriteNullValue();
            return;
        }

        _writer.WriteStartObject();

        _writer.WritePropertyName("mem"u8);
        if (_hasMemory)
        {
            _writer.WriteStartObject();
            _writer.WritePropertyName("data"u8);
            WriteHexBytes(_memoryBuffer.AsSpan(0, _memoryByteCount));
            _writer.WriteNumber("off"u8, _memoryOffset);
            _writer.WriteEndObject();
        }
        else
        {
            _writer.WriteNullValue();
        }

        _writer.WritePropertyName("push"u8);
        if (_pushAssigned)
        {
            _writer.WriteStartArray();
            for (int i = 0; i < _pushItems.Count; i++)
            {
                (int offset, int length) = _pushItems[i];
                ByteArrayConverter.Convert(_writer, _pushBytes.AsSpan(offset, length), skipLeadingZeros: true);
            }
            _writer.WriteEndArray();
        }
        else
        {
            _writer.WriteNullValue();
        }

        _writer.WritePropertyName("store"u8);
        if (_hasStorage)
        {
            _writer.WriteStartObject();
            _writer.WritePropertyName("key"u8);
            ByteArrayConverter.Convert(_writer, _storageKeyBuffer.AsSpan(0, _storageKeyByteCount), skipLeadingZeros: true);
            _writer.WritePropertyName("val"u8);
            ByteArrayConverter.Convert(_writer, _storageValueBuffer.AsSpan(0, _storageValueByteCount), skipLeadingZeros: true);
            _writer.WriteEndObject();
        }
        else
        {
            _writer.WriteNullValue();
        }

        if (_pendingStateUsed != 0) _writer.WriteNumber("stateUsed"u8, _pendingStateUsed);
        _writer.WriteNumber("used"u8, _pendingUsed);
        _writer.WriteEndObject();
    }

    private void OpenFrameJson(VmFrame frame)
    {
        _writer.WriteStartObject();
        _writer.WritePropertyName("code"u8);
        WriteHexBytes(frame.CodeBuffer.AsSpan(0, frame.CodeLength));
        _writer.WritePropertyName("ops"u8);
        _writer.WriteStartArray();
        frame.JsonObjectOpened = true;
    }

    private void WriteEmptyFrame(VmFrame frame)
    {
        _writer.WriteStartObject();
        _writer.WritePropertyName("code"u8);
        WriteHexBytes(frame.CodeBuffer.AsSpan(0, frame.CodeLength));
        _writer.WritePropertyName("ops"u8);
        _writer.WriteStartArray();
        _writer.WriteEndArray();
        _writer.WriteEndObject();
    }

    private void WriteHexBytes(ReadOnlySpan<byte> bytes) =>
        ByteArrayConverter.Convert(_writer, bytes, skipLeadingZeros: false);

    private void MaybeFlushToWire(bool completedEntry = false)
    {
        long writtenBytes = _writer.BytesCommitted + _writer.BytesPending;
        OutputLimit?.Check(writtenBytes);
        if (_pipeWriter is null) return;
        if (_flushIntervalEntries != 0)
        {
            if (completedEntry) _entriesSinceLastFlush++;
            if (_entriesSinceLastFlush < _flushIntervalEntries) return;
        }
        else if (writtenBytes - _flushedBytes < _flushThresholdBytes)
        {
            return;
        }
        _writer.Flush();
        _pipeWriter.FlushAsync(_cancellationToken).SafeWait();
        _flushedBytes = _writer.BytesCommitted;
        _entriesSinceLastFlush = 0;
    }

    private void ReleaseOpBuffers()
    {
        _pendingHalted = false;
        _hasMemory = false;
        _memoryByteCount = 0;
        _hasStorage = false;
        _storageKeyByteCount = 0;
        _storageValueByteCount = 0;
        ReleasePushBuffers();
    }

    private void ReleasePushBuffers()
    {
        _pushItems.Clear();
        _pushBytesUsed = 0;
    }

    private static void EnsureBuffer(ref byte[]? buffer, int requiredLength)
    {
        if (buffer is not null && buffer.Length >= requiredLength) return;
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
        buffer = ArrayPool<byte>.Shared.Rent(requiredLength);
    }

    private static void ReturnByteBuffer(ref byte[]? buffer)
    {
        if (buffer is null) return;
        ArrayPool<byte>.Shared.Return(buffer);
        buffer = null;
    }

    private VmFrame RentFrame() => _framePool.Count > 0 ? PopLast(_framePool) : new VmFrame();

    private void ReturnFrame(VmFrame frame)
    {
        frame.Reset();
        _framePool.Add(frame);
    }

    private sealed class VmFrame
    {
        public byte[]? CodeBuffer;
        public int CodeLength;
        public bool IsSuicide;
        public bool JsonObjectOpened;
        public bool HasPendingParentOpToClose;
        public int OuterPendingPc;
        public ulong OuterPendingCost;
        public long OuterPendingStateGasCost;

        public void Reset()
        {
            ReleaseBuffers();
            IsSuicide = false;
            JsonObjectOpened = false;
            HasPendingParentOpToClose = false;
            OuterPendingPc = 0;
            OuterPendingCost = 0;
            OuterPendingStateGasCost = 0;
        }

        public void ReleaseBuffers()
        {
            if (CodeBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(CodeBuffer);
                CodeBuffer = null;
            }
            CodeLength = 0;
        }
    }
}
