// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only


using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using Microsoft.ClearScript;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Evm.State;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

public class GethLikeBlockJavaScriptTracer : BlockTracerBase<GethLikeTxTrace, GethLikeJavaScriptTxTracer>, IDisposable
{
    private readonly ISpecProvider? _specProvider;
    private IReleaseSpec _spec;
    private readonly GethTraceOptions _options;
    private readonly Func<CancellationToken, JavaScriptTracerWorker>? _startWorker;
    private readonly Context _ctx = new();
    private readonly Db _db;
    private int _index;
    private Transaction? _indexedCall;
    private Transaction? _simulatedTransaction;
    private TracerRuntime? _runtime;
    private JavaScriptTracerWorker? _worker;
    private GethLikeJavaScriptTxTracer? _currentTxTracer;
    private Hash256? _blockHash;
    private Address? _coinbase;
    private UInt256 _baseFee;

    internal GethLikeBlockJavaScriptTracer(IWorldState worldState, ISpecProvider specProvider, GethTraceOptions options)
        : this(worldState, specProvider.GenesisSpec, options) => _specProvider = specProvider;

    public GethLikeBlockJavaScriptTracer(IWorldState worldState, IReleaseSpec spec, GethTraceOptions options)
        : this(worldState, spec, options, JavaScriptTracerWorker.IsRunnerProcess ? JavaScriptTracerWorker.Start : (Func<CancellationToken, JavaScriptTracerWorker>?)null)
    {
    }

    /// <param name="startWorker">Starts the worker that runs the script, or null to run it in this process.</param>
    internal GethLikeBlockJavaScriptTracer(IWorldState worldState, IReleaseSpec spec, GethTraceOptions options,
        Func<CancellationToken, JavaScriptTracerWorker>? startWorker) : base(options.TxHash)
    {
        _spec = spec;
        _options = options;
        _startWorker = startWorker;
        _db = new(worldState);
        // Validated on construction so an unusable tracer is refused before any transaction; inline code keeps the
        // runtime it was compiled in, with its script cached.
        if (startWorker is null) _runtime = CreateRuntime(options);
        else _worker = CreateWorker(options, startWorker);
    }

    private static TracerRuntime? CreateRuntime(GethTraceOptions options)
    {
        try
        {
            ThrowIfInlineTracerRefused(options);
            return options is { JavaScriptBatch: { } batch, Tracer: { } tracer }
                ? batch.Get(tracer)
                : TracerRuntime.CreateValidated(options.Tracer, options.JavaScriptRuntimeCount);
        }
        catch (Exception exception) when (options.CaptureJavaScriptErrors && exception is ArgumentException or InvalidDataException)
        {
            throw new JavaScriptTraceFailure(exception);
        }
    }

    private static JavaScriptTracerWorker CreateWorker(GethTraceOptions options, Func<CancellationToken, JavaScriptTracerWorker> startWorker)
    {
        CancellationToken external = options.DeadlineScope?.External ?? options.ExecutionCancellationToken;
        using CancellationTokenSource startup = CancellationTokenSource.CreateLinkedTokenSource(external);
        startup.CancelAfter(JavaScriptTracerWorker.StartupTimeout);
        JavaScriptTracerWorker? worker = null;
        try
        {
            ThrowIfInlineTracerRefused(options);
            worker = startWorker(startup.Token);
            worker.Compile(options.Tracer ?? throw new ArgumentException("No tracer is selected."), options.JavaScriptMaxCollectionLength, options.JavaScriptMaxJsonParseLength, startup.Token);
            return worker;
        }
        catch (Exception exception)
        {
            worker?.Dispose();
            external.ThrowIfCancellationRequested();
            if (exception is OperationCanceledException && startup.IsCancellationRequested)
                throw new JavaScriptTraceFailure(exception, "The JavaScript tracer could not start before its startup deadline.");
            if (IsStartFailure(exception, options.CaptureJavaScriptErrors))
                throw new JavaScriptTraceFailure(exception);
            throw;
        }
    }

    private static void ThrowIfInlineTracerRefused(GethTraceOptions options)
    {
        if (options.RefuseInlineTracer && !TracerRuntime.IsShippedTracer(options.Tracer))
        {
            throw new ArgumentException(TracerRuntime.InlineTracerError(options.Tracer));
        }
    }

    internal static bool IsStartFailure(Exception exception, bool captureJavaScriptErrors) =>
        exception is ArgumentException
            ? captureJavaScriptErrors
            : exception is not ConcurrencyLimitReachedException and (IOException or InvalidDataException or InvalidOperationException or NotSupportedException or Win32Exception
                or TimeoutException or UnauthorizedAccessException);

    public override void StartNewBlockTrace(Block block)
    {
        // Simulation creates one tracer at the parent, but each child has its own gas schedule.
        if (_specProvider is not null) _spec = _specProvider.GetSpec(block.Header);
        _ctx.block = block.Number;
        _coinbase = block.Header.GasBeneficiary ?? Address.Zero;
        // result(ctx, db) must run against this transaction's state, before the simulated header is final.
        _blockHash = _options.IsSimulation ? null : block.Hash;
        _baseFee = block.BaseFeePerGas;
        _index = _options.TxHash is { } txHash ? block.GetTransactionIndex(txHash.ValueHash256) : 0;
        _indexedCall = _options.TxIndex is { } index && index < (ulong)block.Transactions.Length ? block.Transactions[(int)index] : null;
        base.StartNewBlockTrace(block);
    }

    /// <summary>
    /// Starts a transaction trace in its own engine inside the tracer's runtime, so script globals never outlive a
    /// transaction while the runtime, and the scripts compiled in it, serve every transaction the tracer traces.
    /// The engine is released as soon as the transaction's result is built, the runtime when the tracer is disposed.
    /// </summary>
    /// <remarks>
    /// The runtime outlives <see cref="EndBlockTrace"/> so that a tracer reused across blocks, as
    /// <c>debug_simulateV1</c> does for every block state call, builds one V8 isolate per request rather than one
    /// per block. The tracer's owner must therefore dispose it on every path.
    /// </remarks>
    protected override GethLikeJavaScriptTxTracer OnStart(Transaction? tx)
    {
        ArgumentNullException.ThrowIfNull(tx);
        SetTransactionCtx(tx);
        IReleaseSpec? frameTxSpec = tx.SupportsFrames ? _spec : null;
        if (_worker is { } worker)
        {
            if (!worker.CanReuse)
            {
                worker.Dispose();
                _worker = CreateWorker(_options, _startWorker!);
            }
            return _currentTxTracer = new GethLikeJavaScriptTxTracer(_worker, _db, _ctx, _options, _spec.IsPrecompile)
            {
                Transaction = tx,
                FrameTxSpec = frameTxSpec,
                IsEip8565Enabled = _spec.IsEip8565Enabled,
                IsEip8563Enabled = _spec.IsEip8563Enabled
            };
        }
        _runtime ??= new TracerRuntime(_options.JavaScriptRuntimeCount);
        Engine engine = new(_spec, _runtime, _options.JavaScriptMaxCollectionLength, _options.JavaScriptMaxJsonParseLength);
        try
        {
            return _currentTxTracer = new GethLikeJavaScriptTxTracer(engine, _db, _ctx, _options)
            {
                Transaction = tx,
                FrameTxSpec = frameTxSpec,
                IsEip8565Enabled = _spec.IsEip8565Enabled,
                IsEip8563Enabled = _spec.IsEip8563Enabled
            };
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    private void SetTransactionCtx(Transaction tx)
    {
        _ctx.BlockHash = _blockHash;
        _ctx.Coinbase = _coinbase;
        _ctx.error = Undefined.Value;
        _ctx.Output = null;
        _ctx.gasUsed = 0;
        // Geth exposes the effective gas tip, not the effective gas price, as ctx.gasPrice.
        _ctx.GasPrice = tx.CalculateMaxPriorityFeePerGas(_spec.IsEip1559Enabled, _baseFee);
        if (_options.IsSimulation) _simulatedTransaction = tx;
        else _ctx.TxHash = tx.Hash;
        // A seeded synthetic call can share a hash with an earlier transaction that was skipped.
        if (_options.TxIndex is { } index && ReferenceEquals(tx, _indexedCall)) _index = (int)index;
        _ctx.txIndex = tx.Hash is not null ? _index++ : null;
        _ctx.type = "CALL";
        _ctx.From = tx.SenderAddress;
        _ctx.To = tx.To;
        _ctx.Value = tx.Value;
        _ctx.Input = tx.Data;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The base calls this once per transaction start. Skipping an ownerless prefix advances its hashed-transaction
    /// index and appends an alignment placeholder for recovery and mux children.
    /// </remarks>
    protected override bool ShouldTraceTx(Transaction? tx)
    {
        if (tx is null || !base.ShouldTraceTx(tx)) return false;
        if (_options.DeadlineScope is { Current: null })
        {
            if (tx.Hash is not null) _index++;
            AddTrace(new GethLikeTxTrace { TxHash = tx.Hash });
            return false;
        }
        return true;
    }

    protected override GethLikeTxTrace OnEnd(GethLikeJavaScriptTxTracer txTracer)
    {
        // Simulation fills in the nonce and gas limit after the tracer starts.
        if (_simulatedTransaction is { } tx)
        {
            _ctx.TxHash = tx.Hash;
            _simulatedTransaction = null;
        }
        GethLikeTxTrace trace = txTracer.BuildResult();
        _currentTxTracer = null;
        return trace;
    }

    public void Dispose()
    {
        _currentTxTracer?.Dispose();
        _currentTxTracer = null;
        if (_options.JavaScriptBatch is null) _runtime?.Dispose();
        _runtime = null;
        _worker?.Dispose();
        _worker = null;
    }
}
