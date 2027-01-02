// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.FourByte;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle;

internal sealed class GethLikeBlockDeadlineTracer(
    IBlockTracer<GethLikeTxTrace> inner, GethTraceOptions options, CancellationToken external, GethTraceDeadlineScope? scope = null, int? transactionIndex = null)
    : IBlockTracer<GethLikeTxTrace>, IDisposable
{
    private readonly GethTraceDeadlineScope _scope = scope ?? new();
    private CancellationToken _external = external;
    private GethTraceDeadline? _deadline;
    private Transaction? _targetTransaction;
    private bool _transferred;
    private bool _disposed;
    private bool _expired;

    internal bool Expired => (_expired || _deadline?.Expired == true) && !_external.IsCancellationRequested;
    public bool IsTracingRewards => inner.IsTracingRewards;

    internal static IBlockTracer<GethLikeTxTrace> Wrap(
        Func<GethTraceOptions, IBlockTracer<GethLikeTxTrace>> createTracer, GethTraceOptions options, CancellationToken external, int? transactionIndex = null, bool enforceNativeExecutionDeadline = false, bool completeBeforeEmission = false)
    {
        if (!options.EnforceExecutionDeadline || options.ParsedTimeout.Error is not null
            || !enforceNativeExecutionDeadline && !SupportsExecutionDeadline(options.Tracer, options.TracerConfig)) return createTracer(options);
        GethTraceDeadlineScope scope = new() { External = external };
        GethLikeBlockDeadlineTracer tracer = new(createTracer(options with { DeadlineScope = scope }), options, external, scope, transactionIndex);
        if (completeBeforeEmission) scope.BeforeEmission = tracer.CompleteExecution;
        return tracer;
    }

    private static bool SupportsExecutionDeadline(string? tracer, JsonElement? config)
    {
        if (tracer != "muxTracer")
            return !GethLikeNativeTracerFactory.IsNativeTracer(tracer)
                || tracer is NativeCallTracer.CallTracer or NativeFlatCallTracer.FlatCallTracer or NativePrestateTracer.PrestateTracer or Native4ByteTracer.FourByteTracer;

        // Leave malformed configurations to the mux factory's existing error mapping.
        if (config is not { ValueKind: JsonValueKind.Object } children) return false;
        // Match the mux factory's last-value-wins dictionary without parsing child configurations.
        Dictionary<string, JsonElement> effectiveChildren = [];
        foreach (JsonProperty child in children.EnumerateObject()) effectiveChildren[child.Name] = child.Value;
        foreach ((string name, JsonElement childConfig) in effectiveChildren)
            if (SupportsExecutionDeadline(name, childConfig)) return true;
        return false;
    }

    // A second cancellation wrapper would hide the transaction's IsCancelled from VM dispatch.
    internal static IBlockTracer WithCancellation(IBlockTracer tracer, CancellationToken external)
    {
        if (tracer is not GethLikeBlockDeadlineTracer deadline) return tracer.WithCancellation(external);
        deadline._external = external;
        deadline._scope.External = external;
        return deadline;
    }

    public void StartNewBlockTrace(Block block)
    {
        _external.ThrowIfCancellationRequested();
        _targetTransaction = transactionIndex is { } index ? block.Transactions[index] : null;
        inner.StartNewBlockTrace(block);
    }

    public ITxTracer StartNewTxTrace(Transaction? tx)
    {
        ReleaseDeadline();
        _scope.HasRecoverableSetupFailure = false;
        CheckDeadline();
        _scope.External = _external;
        if (tx is null || (transactionIndex is not null
            ? !ReferenceEquals(tx, _targetTransaction)
            : options.TxHash is { } target && target != tx.Hash))
            return inner.StartNewTxTrace(tx).WithCancellation(_external);

        ITxTracer? current = null;
        try
        {
            _scope.Current = _deadline = new(_external, options.DeadlineClock);
            current = inner.StartNewTxTrace(tx);
            if (current == NullTxTracer.Instance && _scope.HasRecoverableSetupFailure)
            {
                ReleaseDeadline(trackExpiry: false);
                return current.WithCancellation(_external);
            }
            TimeSpan duration = options.ResolveTimeout() ?? GethTraceDeadline.DefaultTimeout;
            if (!_deadline.HasStarted || duration <= TimeSpan.Zero) _deadline.Start(duration);
            CheckDeadline();
            return current.WithCancellation(_deadline.Token);
        }
        catch (Exception exception)
        {
            try
            {
                try { current?.Dispose(); }
                finally { ReleaseDeadline(); }
            }
            catch (Exception cleanupException)
            {
                exception.Data[nameof(GethLikeBlockDeadlineTracer)] = cleanupException;
            }
            throw;
        }
    }

    public void EndTxTrace()
    {
        try
        {
            CheckDeadline();
            inner.EndTxTrace();
            CheckDeadline();
        }
        catch (OperationCanceledException) when (Expired)
        {
            throw new GethTraceDeadlineException();
        }
        finally
        {
            ReleaseDeadline();
        }
        CheckDeadline();
    }

    private void CheckDeadline()
    {
        _external.ThrowIfCancellationRequested();
        if (Expired) throw new GethTraceDeadlineException();
    }

    public void EndBlockTrace() => inner.EndBlockTrace();

    public void ReportReward(Address author, string rewardType, UInt256 rewardValue)
    {
        _external.ThrowIfCancellationRequested();
        inner.ReportReward(author, rewardType, rewardValue);
    }

    public IReadOnlyCollection<GethLikeTxTrace> BuildResult()
    {
        CheckDeadline();
        IReadOnlyCollection<GethLikeTxTrace> result = inner.BuildResult();
        _transferred = true;
        return result;
    }

    private void CompleteExecution()
    {
        CheckDeadline();
        ReleaseDeadline();
        CheckDeadline();
    }

    private void ReleaseDeadline(bool trackExpiry = true)
    {
        _scope.Current = null;
        GethTraceDeadline? deadline = _deadline;
        _deadline = null;
        if (deadline is null) return;
        deadline.Dispose();
        // Disposal serializes with the watcher, so capture its final delivery state afterward.
        if (trackExpiry) _expired |= deadline.Expired;
    }

    internal void HandleFailure(Exception exception)
    {
        Exception failure = exception is OperationCanceledException && Expired ? new GethTraceDeadlineException() : exception;
        if (failure is GethTraceDeadlineException && inner is GethLikeBlockEnvelopeStreamingTracer envelope)
            envelope.AbandonEnvelope();
        try { Dispose(); }
        catch (Exception cleanupException)
        {
            failure.Data[nameof(GethLikeBlockDeadlineTracer)] = cleanupException;
        }
        if (!ReferenceEquals(failure, exception)) throw failure;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ReleaseDeadline();
            // Disposable graphs release their children without aggregating an incomplete mux result.
            if (!_transferred && inner is not IDisposable)
                foreach (GethLikeTxTrace trace in inner.BuildResult()) trace.Dispose();
        }
        finally
        {
            inner.TryDispose();
        }
    }
}

/// <summary>Shares the current transaction deadline within one tracer graph.</summary>
/// <remarks>Not thread-safe. Each graph requires a fresh scope; parallel traces must not share an instance.</remarks>
internal sealed class GethTraceDeadlineScope
{
    internal GethTraceDeadline? Current { get; set; }
    internal bool HasRecoverableSetupFailure { get; set; }
    internal bool DeferStartUntilSetupCompletes { get; init; }
    internal Action? BeforeEmission { get; set; }
    internal CancellationToken External { get; set; }
}

internal sealed class GethTraceDeadlineException() : Exception("execution timeout");
