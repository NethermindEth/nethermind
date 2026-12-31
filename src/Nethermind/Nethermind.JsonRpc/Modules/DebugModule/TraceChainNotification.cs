// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Pipelines;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core.Extensions;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.DebugModule;

internal sealed class TraceChainNotification : JsonRpcSubscriptionResponse<TraceChainBlock>, IStreamableResult
{
    internal TraceChainNotification(string subscriptionId, TraceChainBlock block)
    {
        MethodName = "debug_subscription";
        Params = new() { Subscription = subscriptionId, Result = block };
    }

    public ValueTask WriteToAsync(PipeWriter pipe, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonSerializerOptions options = EthereumJsonSerializer.JsonOptions;
        using Utf8JsonWriter writer = new(pipe, new JsonWriterOptions { Encoder = options.Encoder, MaxDepth = options.MaxDepth });
        TraceChainBlock block = Params!.Result!;
        long flushed = 0;
        JsonRpcResponseWriter.WriteEnvelopeStart(writer);
        writer.WriteString("method"u8, MethodName);
        writer.WriteStartObject("params"u8);
        writer.WriteString("subscription"u8, Params.Subscription);
        writer.WriteStartObject("result"u8);
        writer.WritePropertyName("block"u8);
        TypeInfoJsonSerializer.Serialize(writer, block.Block, options);
        writer.WritePropertyName("hash"u8);
        TypeInfoJsonSerializer.Serialize(writer, block.Hash, options);
        writer.WriteStartArray("traces"u8);
        Action flush = FlushWhenFull;
        foreach (TraceChainTransaction? transaction in block.Traces)
        {
            if (transaction is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteStartObject();
                writer.WritePropertyName("txHash"u8);
                TypeInfoJsonSerializer.Serialize(writer, transaction.TxHash, options);
                if (transaction.Result is { } result)
                {
                    writer.WritePropertyName("result"u8);
                    GethLikeTxTraceConverter.WriteWithFlush(writer, result, options, flush);
                }
                if (transaction.Error is { } error) writer.WriteString("error"u8, error);
                writer.WriteEndObject();
            }
            FlushWhenFull();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return ValueTask.CompletedTask;

        void FlushWhenFull()
        {
            if (writer.BytesCommitted + writer.BytesPending - flushed < StreamableResultWriter.FlushThresholdBytes) return;
            cancellationToken.ThrowIfCancellationRequested();
            writer.Flush();
            FlushResult result = pipe.FlushAsync(cancellationToken).SafeGetResult();
            cancellationToken.ThrowIfCancellationRequested();
            if (result.IsCanceled || result.IsCompleted) throw new IOException("Trace chain notification could not be flushed.");
            flushed = writer.BytesCommitted;
        }
    }
}
