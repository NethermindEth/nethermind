// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only


using System;
using System.IO;
using Microsoft.ClearScript;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Evm.State;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

public class GethLikeBlockJavaScriptTracer(IWorldState worldState, IReleaseSpec spec, GethTraceOptions options)
    : BlockTracerBase<GethLikeTxTrace, GethLikeJavaScriptTxTracer>(options.TxHash), IDisposable
{
    private readonly Context _ctx = new();
    private readonly Db _db = new(worldState);
    private int _index;
    private Transaction? _indexedCall;
    // Validated on construction so an unusable tracer is refused before any transaction; inline code keeps the
    // runtime it was compiled in, with its script cached.
    private TracerRuntime? _runtime = CreateRuntime(options);
    private GethLikeJavaScriptTxTracer? _currentTxTracer;
    private Hash256? _blockHash;
    private Address? _coinbase;
    private UInt256 _baseFee;

    private static TracerRuntime? CreateRuntime(GethTraceOptions options)
    {
        try
        {
            if (options.RefuseInlineTracer && !TracerRuntime.IsShippedTracer(options.Tracer))
            {
                throw new ArgumentException(TracerRuntime.InlineTracerError(options.Tracer));
            }

            return options is { JavaScriptBatch: { } batch, Tracer: { } tracer }
                ? batch.Get(tracer)
                : TracerRuntime.CreateValidated(options.Tracer, options.JavaScriptRuntimeCount);
        }
        catch (Exception exception) when (options.CaptureJavaScriptErrors && exception is ArgumentException or InvalidDataException)
        {
            throw new JavaScriptTraceFailure(exception);
        }
    }

    public override void StartNewBlockTrace(Block block)
    {
        _ctx.block = block.Number;
        _coinbase = block.Header.GasBeneficiary ?? Address.Zero;
        _blockHash = block.Hash;
        _baseFee = block.BaseFeePerGas;
        _index = options.TxHash is { } txHash ? block.GetTransactionIndex(txHash.ValueHash256) : 0;
        _indexedCall = options.TxIndex is { } index && index < (ulong)block.Transactions.Length ? block.Transactions[(int)index] : null;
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
        _runtime ??= new TracerRuntime(options.JavaScriptRuntimeCount);
        Engine engine = new(spec, _runtime, options.JavaScriptMaxCollectionLength, options.JavaScriptMaxJsonParseLength);
        try
        {
            return _currentTxTracer = new GethLikeJavaScriptTxTracer(engine, _db, _ctx, options)
            {
                IsFrameTransaction = tx.SupportsFrames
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
        _ctx.GasPrice = tx.CalculateMaxPriorityFeePerGas(spec.IsEip1559Enabled, _baseFee);
        _ctx.TxHash = tx.Hash;
        // A seeded synthetic call can share a hash with an earlier transaction that was skipped.
        if (options.TxIndex is { } index && ReferenceEquals(tx, _indexedCall)) _index = (int)index;
        _ctx.txIndex = tx.Hash is not null ? _index++ : null;
        _ctx.gas = tx.GasLimit;
        _ctx.type = "CALL";
        _ctx.From = tx.SenderAddress;
        _ctx.To = tx.To;
        _ctx.Value = tx.Value;
        _ctx.Input = tx.Data;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The base calls this once per transaction start. Skipping an ownerless prefix advances its hashed-transaction
    /// index and appends an alignment placeholder for recovery and mux children. Filtered replay must discard and
    /// dispose these prefix entries through <c>KeepTrace</c> before publishing results.
    /// </remarks>
    protected override bool ShouldTraceTx(Transaction? tx)
    {
        if (tx is null || !base.ShouldTraceTx(tx)) return false;
        if (options.DeadlineScope is { Current: null })
        {
            if (tx.Hash is not null) _index++;
            AddTrace(new GethLikeTxTrace { TxHash = tx.Hash });
            return false;
        }
        return true;
    }

    protected override GethLikeTxTrace OnEnd(GethLikeJavaScriptTxTracer txTracer)
    {
        GethLikeTxTrace trace = txTracer.BuildResult();
        _currentTxTracer = null;
        return trace;
    }

    public void Dispose()
    {
        _currentTxTracer?.Dispose();
        _currentTxTracer = null;
        if (options.JavaScriptBatch is null) _runtime?.Dispose();
        _runtime = null;
    }
}
