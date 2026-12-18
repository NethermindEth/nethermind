// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Extensions;

namespace Nethermind.Blockchain.Tracing.GethStyle;

/// <summary>
/// Block-level wrapper around <see cref="GethLikeTxDirectStreamingTracer"/>.
/// Mirrors <see cref="GethLikeBlockMemoryTracer"/> but every per-tx tracer it
/// creates writes its struct-log entries straight to the supplied JSON writer
/// without allocating per-opcode entries or cloning the storage dictionary.
/// </summary>
public sealed class GethLikeBlockStreamingMemoryTracer(
    GethTraceOptions options,
    Utf8JsonWriter writer,
    PipeWriter? pipeWriter,
    CancellationToken cancellationToken,
    long destroyRefund = 0,
    bool isEip8037Enabled = false)
    : BlockTracerBase<GethLikeTxTrace, GethLikeTxDirectStreamingTracer>(options.TxHash), IDisposable
{
    private GethLikeTxDirectStreamingTracer? _reusableTxTracer;
    private bool _isPostMerge;

    /// <inheritdoc/>
    public override void StartNewBlockTrace(Block block)
    {
        base.StartNewBlockTrace(block);
        _isPostMerge = block.Header.IsPostMerge;
    }

    protected override GethLikeTxDirectStreamingTracer OnStart(Transaction? tx)
    {
        options.ResolveTimeout();
        if (_reusableTxTracer is null)
        {
            _reusableTxTracer = new GethLikeTxDirectStreamingTracer(tx, options, writer, pipeWriter, cancellationToken, destroyRefund: destroyRefund, isEip8037Enabled: isEip8037Enabled);
        }
        else
        {
            _reusableTxTracer.ResetForNextTx(tx);
        }
        _reusableTxTracer.IsPostMerge = _isPostMerge;
        return _reusableTxTracer;
    }

    protected override GethLikeTxTrace OnEnd(GethLikeTxDirectStreamingTracer txTracer) => txTracer.BuildResult();

    public override void EndBlockTrace()
    {
        _reusableTxTracer?.ReleaseResources();
        base.EndBlockTrace();
    }

    public void Dispose()
    {
        _reusableTxTracer?.ReleaseResources();
        DisposableExtensions.DisposeAndNull(ref _reusableTxTracer);
    }
}
