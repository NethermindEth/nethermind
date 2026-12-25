// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Consensus.Tracing;

internal sealed class GethLikeBlockMuxTracer : IBlockTracer<GethLikeTxTrace>, IDisposable
{
    internal const string TracerName = "muxTracer";
    private const int MaxChildren = 32;
    private const int MaxJavaScriptChildren = 4;
    private const string CleanupExceptionKey = "MuxCleanupException";
    private static readonly JsonSerializerOptions _snapshotOptions = new(EthereumJsonSerializer.JsonOptions) { DictionaryKeyPolicy = null };

    private readonly Hash256? _txHash;
    private readonly GethTraceOptions _options;
    private int _completedTransactions;
    private bool _tracingTransaction;
    private readonly CompositeBlockTracer _composite = new();
    private readonly Dictionary<string, IBlockTracer<GethLikeTxTrace>> _children = [];
    private readonly List<Hash256?> _transactions = [];
    private IReadOnlyCollection<GethLikeTxTrace>? _results;
    private bool _releasedResults;
    private bool _disposed;

    internal GethLikeBlockMuxTracer(GethTraceOptions options, Func<GethTraceOptions, IBlockTracer<GethLikeTxTrace>> createChild)
    {
        _txHash = options.TxHash;
        _options = options;
        try
        {
            Dictionary<string, JsonElement> children = ParseConfig(options.TracerConfig);
            int runtimeCount = options.JavaScriptRuntimeCount;
            if (runtimeCount == 0)
            {
                int count = 0;
                CountChildren(children, ref count, ref runtimeCount);
                runtimeCount = Math.Max(1, runtimeCount);
            }

            foreach ((string name, JsonElement config) in children)
            {
                // A malformed timeout must not hide errors constructing later mux children.
                IBlockTracer<GethLikeTxTrace> child = createChild(options with
                {
                    Tracer = name,
                    TracerConfig = config,
                    JavaScriptBatch = null,
                    JavaScriptRuntimeCount = runtimeCount,
                    DeferTimeoutValidation = options.ParsedTimeout.Error is not null
                });
                _children.Add(name, child);
                _composite.Add(child);
            }
        }
        catch (Exception exception)
        {
            DisposeAfterFailure(this, exception);
            throw;
        }
    }

    private static void CountChildren(Dictionary<string, JsonElement> children, ref int count, ref int runtimeCount)
    {
        foreach ((string name, JsonElement config) in children)
        {
            if (name.Length == 0)
                throw new InvalidDataException("SyntaxError: SyntaxError: (anonymous): Line 1:3 Unexpected token )");
            if (++count > MaxChildren)
                throw new InvalidDataException($"muxTracer supports at most {MaxChildren} children");

            if (name == TracerName)
                CountChildren(ParseConfig(config), ref count, ref runtimeCount);
            else if (!GethLikeNativeTracerFactory.IsNativeTracer(name) && ++runtimeCount > MaxJavaScriptChildren)
                throw new InvalidDataException($"muxTracer supports at most {MaxJavaScriptChildren} JavaScript tracers");
        }
    }

    internal static Dictionary<string, JsonElement> ParseConfig(JsonElement? config)
    {
        if (config is null || config.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return [];
        if (config.Value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"json: cannot unmarshal {GethLikeNativeTracerFactory.GoJsonKind(config.Value.ValueKind)} into Go value of type map[string]jsontext.Value");
        return TypeInfoJsonSerializer.Deserialize<Dictionary<string, JsonElement>>(config.Value, EthereumJsonSerializer.JsonOptions)!;
    }

    /// <inheritdoc/>
    public bool IsTracingRewards => _composite.IsTracingRewards;

    /// <inheritdoc/>
    public void StartNewBlockTrace(Block block)
    {
        ReleaseResults();
        _results = null;
        _releasedResults = false;
        _transactions.Clear();
        _completedTransactions = 0;
        _tracingTransaction = false;
        _composite.StartNewBlockTrace(block);
    }

    /// <inheritdoc/>
    public ITxTracer StartNewTxTrace(Transaction? tx)
    {
        _tracingTransaction = tx is not null && (_txHash is null || _txHash == tx.Hash);
        if (_tracingTransaction)
            _transactions.Add(tx!.Hash);
        List<ITxTracer> started = [with(_children.Count)];
        try
        {
            foreach (IBlockTracer<GethLikeTxTrace> child in _children.Values)
            {
                ITxTracer tracer = child.StartNewTxTrace(tx);
                if (tracer != NullTxTracer.Instance) started.Add(tracer);
            }
            if (tx is not null && (_txHash is null || _txHash == tx.Hash)) _options.ResolveTimeout();
            return started.Count switch
            {
                0 => NullTxTracer.Instance,
                1 => started[0],
                _ => new CompositeTxTracer(started)
            };
        }
        catch (Exception exception)
        {
            foreach (ITxTracer tracer in started) DisposeAfterFailure(tracer, exception);
            if (!_options.CollectCompletedTransactions) DisposeAfterFailure(this, exception);
            if (exception is ArgumentException or JsonException or FileNotFoundException)
                throw new InvalidDataException(exception.Message, exception);
            throw;
        }
    }

    /// <inheritdoc/>
    public void EndTxTrace()
    {
        _composite.EndTxTrace();
        if (_tracingTransaction) _completedTransactions++;
        _tracingTransaction = false;
    }
    /// <inheritdoc/>
    public void EndBlockTrace() => _composite.EndBlockTrace();
    /// <inheritdoc/>
    public void ReportReward(Address author, string rewardType, UInt256 rewardValue) =>
        _composite.ReportReward(author, rewardType, rewardValue);

    /// <inheritdoc/>
    public IReadOnlyCollection<GethLikeTxTrace> BuildResult()
    {
        if (_results is not null) return _results;
        int count = _options.CollectCompletedTransactions ? _completedTransactions : _transactions.Count;
        Dictionary<string, JsonElement>[] values = new Dictionary<string, JsonElement>[count];
        GethLikeTxTrace[] results = new GethLikeTxTrace[count];
        for (int i = 0; i < results.Length; i++)
        {
            values[i] = [with(_children.Count)];
            results[i] = new GethLikeTxTrace
            {
                TxHash = _transactions[i],
                CustomTracerResult = new GethLikeCustomTrace { Value = values[i] }
            };
        }
        try
        {
            foreach ((string name, IBlockTracer<GethLikeTxTrace> child) in _children)
            {
                int index = 0;
                foreach (GethLikeTxTrace trace in child.BuildResult())
                {
                    if (!_options.CollectCompletedTransactions && index == results.Length)
                        throw new InvalidOperationException("Mux child returned a different number of transaction traces.");
                    if (index < results.Length)
                    {
                        if (trace.TraceError is { } error) throw new GethTraceException(error);
                        values[index].Add(name, JsonSerializer.SerializeToElement(trace,
                            TypeInfoJsonSerializer.GetTypeInfo<GethLikeTxTrace>(EthereumJsonSerializer.JsonOptions)));
                    }
                    index++;
                }
                if (index < results.Length || index > _transactions.Count)
                    throw new InvalidOperationException("Mux child returned a different number of transaction traces.");
            }
            for (int i = 0; i < results.Length; i++)
                results[i].CustomTracerResult!.Value = JsonSerializer.SerializeToElement(values[i],
                    TypeInfoJsonSerializer.GetTypeInfo<Dictionary<string, JsonElement>>(_snapshotOptions));
            return _results = results;
        }
        finally
        {
            // Child results may own pooled memory; keep only their serialized values after aggregation.
            ReleaseResults();
        }
    }

    private void ReleaseResults()
    {
        if (_releasedResults) return;
        _releasedResults = true;
        Exception? failure = null;
        foreach (IBlockTracer<GethLikeTxTrace> child in _children.Values)
        {
            if (child is GethLikeBlockMuxTracer) continue;
            try
            {
                foreach (GethLikeTxTrace trace in child.BuildResult())
                    trace.Dispose();
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void DisposeAfterFailure(IDisposable disposable, Exception original)
    {
        try
        {
            disposable.Dispose();
        }
        catch (Exception cleanupFailure)
        {
            // Keep cleanup evidence without replacing the error that caused initialization to fail.
            original.Data[CleanupExceptionKey] ??= cleanupFailure;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ReleaseResults();
        }
        finally
        {
            foreach (IBlockTracer<GethLikeTxTrace> child in _children.Values)
                child.TryDispose();
        }
    }
}
