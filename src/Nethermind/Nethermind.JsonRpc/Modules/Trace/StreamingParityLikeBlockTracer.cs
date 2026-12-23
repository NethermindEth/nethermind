// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.Trace;

public enum ParityTraceStreamMode
{
    Replay,
    Store,
}

public sealed class StreamingParityLikeBlockTracer : ParityLikeBlockTracer, IParallelTraceStream<ParityLikeTxTrace>, IDisposable
{
    /// <summary>Bytes buffered before they go to the wire: a flush per transaction blocks on the socket for traces of
    /// a few hundred bytes, and in a parallel trace it does so while the transactions after it wait to be written.
    /// Small enough that a sparse <c>trace_filter</c> still sends progress.</summary>
    internal const int FlushThresholdBytes = StreamableResultWriter.FlushThresholdBytes;

    private readonly Utf8JsonWriter _writer;
    private readonly PipeWriter? _pipeWriter;
    private readonly CancellationToken _cancellationToken;
    private readonly ParityTraceTypes _defaultTypes;
    private readonly IDictionary<Hash256, ParityTraceTypes>? _typesByTransaction;
    private readonly ParityTraceStreamMode _mode;
    private readonly bool _includeTxHash;
    private readonly TxTraceFilter? _storeFilter;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly ISpecProvider? _specProvider;
    private TraceStreamOutput _output;

    /// <summary>
    /// True when constructed with a transaction hash filter. Buffered parity attaches rewards onto
    /// that filtered transaction's trace; streaming must hold the same shell until
    /// <see cref="ReportReward"/> (or block end).
    /// </summary>
    private readonly bool _isFilteredTransaction;

    private ParityLikeTxTrace? _pendingRewardTrace;
    private ParityTraceAction? _rewardAction;
    private Block? _block;
    private StreamingParityLikeTxTracer? _reusableTxTracer;
    private ParityTraceTypes _reusableTxTracerTypes;
    private TraceOutputLimit? _outputLimit;
    private ParallelParityTxTracerPool? _parallelTxTracers;

    /// <summary>Set when the response is kept whole in memory by the transport, so everything it streams
    /// counts against <see cref="ParityLikeBlockTracer.MaxRetainedBytes"/>.</summary>
    public bool RetainsOutput { get; init; }

    private TraceOutputLimit? OutputLimit => RetainsOutput ? _outputLimit ??= new TraceOutputLimit(MaxRetainedBytes) : null;

    public StreamingParityLikeBlockTracer(
        ParityTraceTypes types,
        ParityTraceStreamMode mode,
        bool includeTxHash,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        TxTraceFilter? storeFilter = null,
        ISpecProvider? specProvider = null)
        : base(types, specProvider)
    {
        _specProvider = specProvider;
        ArgumentNullException.ThrowIfNull(writer);
        _defaultTypes = types;
        _mode = mode;
        _includeTxHash = includeTxHash;
        _writer = writer;
        _pipeWriter = pipeWriter;
        _cancellationToken = cancellationToken;
        _storeFilter = storeFilter;
        _jsonOptions = EthereumJsonSerializer.JsonOptions;
        _output = new TraceStreamOutput(writer, pipeWriter, cancellationToken, FlushThresholdBytes);
    }

    public StreamingParityLikeBlockTracer(
        Hash256 txHash,
        ParityTraceTypes types,
        ParityTraceStreamMode mode,
        bool includeTxHash,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        ISpecProvider? specProvider = null)
        : base(txHash, types, specProvider)
    {
        _specProvider = specProvider;
        ArgumentNullException.ThrowIfNull(writer);
        _defaultTypes = types;
        _mode = mode;
        _includeTxHash = includeTxHash;
        _isFilteredTransaction = true;
        _writer = writer;
        _pipeWriter = pipeWriter;
        _cancellationToken = cancellationToken;
        _jsonOptions = EthereumJsonSerializer.JsonOptions;
        _output = new TraceStreamOutput(writer, pipeWriter, cancellationToken, FlushThresholdBytes);
    }

    public StreamingParityLikeBlockTracer(
        IDictionary<Hash256, ParityTraceTypes> typesByTransaction,
        ParityTraceTypes defaultTypes,
        ParityTraceStreamMode mode,
        bool includeTxHash,
        Utf8JsonWriter writer,
        PipeWriter? pipeWriter,
        CancellationToken cancellationToken,
        ISpecProvider? specProvider = null)
        : base(typesByTransaction, specProvider)
    {
        _specProvider = specProvider;
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(typesByTransaction);
        _defaultTypes = defaultTypes;
        _typesByTransaction = typesByTransaction;
        _mode = mode;
        _includeTxHash = includeTxHash;
        _writer = writer;
        _pipeWriter = pipeWriter;
        _cancellationToken = cancellationToken;
        _jsonOptions = EthereumJsonSerializer.JsonOptions;
        _output = new TraceStreamOutput(writer, pipeWriter, cancellationToken, FlushThresholdBytes);
    }

    public override void StartNewBlockTrace(Block block)
    {
        _block = block;
        base.StartNewBlockTrace(block);
    }

    protected override ParityLikeTxTracer OnStart(Transaction? tx)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        // BlockProcessor commits reward state after ReportReward; flush the previous shell now so
        // its stateDiff includes that commit before this tracer is reset for the next transaction.
        FlushPendingRewardTrace();

        ParityTraceTypes resolvedTypes = ResolveTypes(tx);
        bool fillVmTraceSlot = _mode == ParityTraceStreamMode.Replay;

        if (fillVmTraceSlot)
        {
            _writer.WriteStartObject();
            _writer.WritePropertyName("vmTrace"u8);
        }

        if (_reusableTxTracer is null || _reusableTxTracerTypes != resolvedTypes)
        {
            _reusableTxTracer?.ReleaseResources();
            _reusableTxTracer = new StreamingParityLikeTxTracer(
                _block!, tx, resolvedTypes, _writer, _pipeWriter, _cancellationToken, fillVmTraceSlot,
                StreamingParityLikeTxTracer.FlushThreshold.Default,
                spec: _specProvider?.GetSpec(_block!.Header))
            {
                DataBudget = new TraceDataBudget(MaxRetainedBytes),
                OutputLimit = OutputLimit
            };
            _reusableTxTracerTypes = resolvedTypes;
        }
        else
        {
            _reusableTxTracer.ResetForNextTx(_block!, tx);
        }

        return _reusableTxTracer;
    }

    protected override ParityLikeTxTrace OnEnd(ParityLikeTxTracer txTracer) => txTracer.BuildResult();

    protected override void AddTrace(ParityLikeTxTrace trace)
    {
        _cancellationToken.ThrowIfCancellationRequested();

        // Hold reward shells (and the filtered tx when rewards are on) until ReportReward / flush.
        // IsTracingRewards is set in the base ctor and does not change afterward.
        if (IsTracingRewards &&
            ((trace.TransactionHash is null && trace.Action is null) || _isFilteredTransaction))
        {
            _pendingRewardTrace = trace;
            return;
        }

        EmitTrace(trace);
        FlushPipe();
    }

    public override void ReportReward(Address author, string rewardType, UInt256 rewardValue)
    {
        if (_pendingRewardTrace is null) return;

        // Filtered trace+rewards held the transaction action tree on this shell. Return it before
        // attaching the reward so pooled subtraces are not leaked.
        if (_pendingRewardTrace.Action is { } action && !ReferenceEquals(action, _rewardAction))
        {
            _reusableTxTracer!.ReturnBuiltActionTree(action);
        }

        _rewardAction ??= new ParityTraceAction
        {
            CallType = "reward",
            TraceAddress = CappedArray<int>.Empty,
            Type = "reward",
            Result = null
        };
        _rewardAction.RewardType = rewardType;
        _rewardAction.Value = rewardValue;
        _rewardAction.Author = author;
        _pendingRewardTrace.Action = _rewardAction;
    }

    /// <summary>A filter counts what it has written, so its traces are serialized in block order; any other trace is
    /// serialized on its own by the worker that traced it.</summary>
    public JsonWriterOptions? SerializeAheadOptions => _storeFilter is null ? ParallelTraceStream.SerializeAheadOptions(_writer) : null;

    /// <inheritdoc />
    public void OnBlockStart(CancellationToken stop, bool serializedAhead) => _parallelTxTracers?.OnBlockStart(stop, serializedAhead);

    /// <summary>Writes traces produced elsewhere exactly as they would have been streamed while being produced here.
    /// Called in block order when the traces cannot be serialized ahead, as when a store filter counts what it writes.</summary>
    public void Write(IReadOnlyCollection<ParityLikeTxTrace> traces)
    {
        Serialize(traces, _writer);
        FlushPipe();
    }

    /// <inheritdoc />
    public void Serialize(IReadOnlyCollection<ParityLikeTxTrace> traces, Utf8JsonWriter writer)
    {
        try
        {
            if (traces is IReadOnlyList<ParityLikeTxTrace> list)
            {
                for (int i = 0; i < list.Count; i++) SerializeOne(writer, list[i]);
            }
            else
            {
                foreach (ParityLikeTxTrace trace in traces) SerializeOne(writer, trace);
            }
        }
        finally
        {
            traces.TryDispose();
        }
    }

    private void SerializeOne(Utf8JsonWriter writer, ParityLikeTxTrace trace)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_mode == ParityTraceStreamMode.Replay)
            ParityReplayEnvelopeWriter.WriteFromTrace(writer, trace, _includeTxHash, _jsonOptions);
        else
            EmitStoreItems(writer, trace);
    }

    /// <inheritdoc />
    public void WriteSerialized(in ReadOnlySequence<byte> elements)
    {
        CheckOutputLimit(elements.Length + 1);
        _output.WriteSerialized(elements);
    }

    /// <summary>Tracers for the transactions of <paramref name="block"/> when it is traced in parallel; their traces are
    /// recycled once they are serialized.</summary>
    internal ParallelParityTxTracerPool CreateParallelTxTracers(Block block, ParityTraceTypes types) =>
        _parallelTxTracers = new(_writer, _cancellationToken, types, _specProvider?.GetSpec(block.Header), MaxRetainedBytes, block.Transactions.Length);

    public override void EndBlockTrace()
    {
        FlushPendingRewardTrace();

        _reusableTxTracer?.ReleaseResources();
        _reusableTxTracer = null;
        base.EndBlockTrace();
    }

    private void FlushPendingRewardTrace()
    {
        if (_pendingRewardTrace is null) return;

        EmitTrace(_pendingRewardTrace);
        // The block tracer owns the reward action. Only transaction actions return to the tx tracer's pool.
        if (ReferenceEquals(_pendingRewardTrace.Action, _rewardAction))
            _pendingRewardTrace.Action = null;
        _pendingRewardTrace = null;
        FlushPipe();
    }

    public void Dispose()
    {
        _reusableTxTracer?.ReleaseResources();
        _reusableTxTracer = null;
    }

    private ParityTraceTypes ResolveTypes(Transaction? tx) =>
        tx is not null && _typesByTransaction is not null && _typesByTransaction.TryGetValue(tx.Hash!, out ParityTraceTypes perTxTypes)
            ? perTxTypes
            : _defaultTypes;

    private void EmitTrace(ParityLikeTxTrace trace)
    {
        if (_mode == ParityTraceStreamMode.Replay)
        {
            EmitReplayEnvelopeTail(trace);
        }
        else
        {
            EmitStoreItems(_writer, trace);
        }
    }

    private void EmitReplayEnvelopeTail(ParityLikeTxTrace trace) =>
        ParityReplayEnvelopeWriter.WriteTail(ref _output, trace, _includeTxHash, _jsonOptions, OutputLimit);

    private void EmitStoreItems(Utf8JsonWriter writer, ParityLikeTxTrace trace)
    {
        if (RetainsOutput && ReferenceEquals(writer, _writer))
            ParityTxTraceFromStore.Write(ref _output, trace, _storeFilter, _jsonOptions, OutputLimit);
        else
            ParityTxTraceFromStore.Write(writer, trace, _storeFilter, _jsonOptions, _cancellationToken);
    }

    private void FlushPipe()
    {
        CheckOutputLimit();
        _output.FlushIfDue();
    }

    private void CheckOutputLimit(long additionalBytes = 0)
    {
        if (OutputLimit is not { } limit) return;
        limit.BypassedBytes = _output.BypassedBytes;
        limit.Check(_writer.BytesCommitted + _writer.BytesPending + additionalBytes);
    }
}
