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
    /// When a single transaction is filtered and rewards are requested, the buffered tracer attaches the
    /// reward action to that transaction's trace. Streaming must hold the same trace until
    /// <see cref="ReportReward"/> (or block end) rather than emitting an empty envelope early.
    /// </summary>
    private readonly bool _attachRewardsToFilteredTx;

    private ParityLikeTxTrace? _pendingRewardTrace;
    private Block? _block;
    private StreamingParityLikeTxTracer? _reusableTxTracer;
    private ParityTraceTypes _reusableTxTracerTypes;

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
        _attachRewardsToFilteredTx = IsTracingRewards;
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
                spec: _specProvider?.GetSpec(_block!.Header));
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

        // Block-level reward shell: StartNewTxTrace(null) then ReportReward fills Action; emission
        // waits until the post-ReportReward Commit (see FlushPendingRewardTrace from OnStart/EndBlockTrace).
        if (IsTracingRewards && trace.TransactionHash is null && trace.Action is null)
        {
            _pendingRewardTrace = trace;
            return;
        }

        // Single-tx replay with rewards: match buffered ParityLikeBlockTracer, which attaches the
        // reward action onto the filtered transaction rather than emitting a second envelope.
        if (_attachRewardsToFilteredTx)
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
        if (_pendingRewardTrace.Action is not null)
        {
            _reusableTxTracer?.ReturnBuiltActionTree(_pendingRewardTrace.Action);
            _pendingRewardTrace.Action = null;
        }

        _pendingRewardTrace.Action = new ParityTraceAction
        {
            RewardType = rewardType,
            Value = rewardValue,
            Author = author,
            CallType = "reward",
            TraceAddress = CappedArray<int>.Empty,
            Type = "reward",
            Result = null
        };

        // Do not emit here: ApplyMinerRewards commits state onto this same trace after ReportReward.
    }

    /// <summary>A filter counts what it has written, so its traces are serialized in block order; any other trace is
    /// serialized on its own by the worker that traced it.</summary>
    public JsonWriterOptions? SerializeAheadOptions => _storeFilter is null ? ParallelTraceStream.SerializeAheadOptions(_writer) : null;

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
    public void WriteSerialized(in ReadOnlySequence<byte> elements) => _output.WriteSerialized(elements);

    /// <summary>Tracers for the transactions of <paramref name="block"/> when it is traced in parallel; their traces are
    /// recycled once they are serialized.</summary>
    internal ParallelParityTxTracerPool CreateParallelTxTracers(Block block, ParityTraceTypes types) =>
        new(_writer, _cancellationToken, types, _specProvider?.GetSpec(block.Header));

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
        ParityReplayEnvelopeWriter.WriteTail(_writer, trace, _includeTxHash, _jsonOptions);

    private void EmitStoreItems(Utf8JsonWriter writer, ParityLikeTxTrace trace) =>
        ParityTxTraceFromStore.Write(writer, trace, _storeFilter, _jsonOptions);

    private void FlushPipe() => _output.FlushIfDue();
}
