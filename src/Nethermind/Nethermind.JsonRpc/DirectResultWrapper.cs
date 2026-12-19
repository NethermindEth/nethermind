// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Data;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc;

/// <summary>
/// A successful result that writes its JSON straight from the objects it is built from, without building its RPC model.
/// </summary>
/// <remarks>
/// <see cref="ResultWrapper{T}.Data"/> builds the model on first read, for callers in the process. Once the model
/// exists, responses use the base writer so mutations made by those callers are preserved. Before the model exists,
/// responses use the direct writer when the options are <see cref="EthereumJsonSerializer.JsonOptions"/> with the
/// default converters. Other options use the model writer, so the two paths always produce the same JSON.
/// </remarks>
/// <typeparam name="T">The RPC model the method declares.</typeparam>
internal abstract class DirectResultWrapper<T> : ResultWrapper<T> where T : class?
{
    private T? _data;

    /// <summary>Builds the RPC model the JSON is equivalent to.</summary>
    protected abstract T CreateData();

    /// <summary>Writes the result value, byte for byte as the model built by <see cref="CreateData"/> is written.</summary>
    protected abstract void WriteResult(Utf8JsonWriter writer);

    private protected sealed override T GetData()
    {
        T? data = Volatile.Read(ref _data);
        if (data is not null) return data;

        data = CreateData();
        return Interlocked.CompareExchange(ref _data, data, null) ?? data;
    }

    internal override bool TryGetStreamableResult([NotNullWhen(true)] out IStreamableResult? streamable)
    {
        streamable = null;
        return false;
    }

    internal override void WriteTo(Utf8JsonWriter writer, JsonSerializerOptions options)
    {
        if (Volatile.Read(ref _data) is not null || !DirectJson.CanWrite(options))
        {
            base.WriteTo(writer, options);
            return;
        }

        JsonRpcResponseWriter.WriteEnvelopeStart(writer);
        writer.WritePropertyName("result"u8);
        WriteResult(writer);
        JsonRpcResponseWriter.WriteEnvelopeEnd(writer, in _id);
    }

    protected override void DisposePayloads() => DisposeIfReferenceType(Volatile.Read(ref _data));
}

/// <summary>Decides when JSON written by hand is the JSON the serializer would write.</summary>
internal static class DirectJson
{
    private sealed class Eligibility(JsonSerializerOptions options, bool result)
    {
        public JsonSerializerOptions Options { get; } = options;
        public bool Result { get; } = result;
    }

    private static Eligibility? _eligibility;

    private static readonly Type[] HandwrittenModelTypes =
    [
        typeof(BlockForRpc),
        typeof(BlockTransactions),
        typeof(Withdrawal),
        typeof(Withdrawal[]),
        typeof(TransactionForRpc),
        typeof(LegacyTransactionForRpc),
        typeof(AccessListTransactionForRpc),
        typeof(EIP1559TransactionForRpc),
        typeof(BlobTransactionForRpc),
        typeof(SetCodeTransactionForRpc),
        typeof(FrameTransactionForRpc),
        typeof(AccessListForRpc),
        typeof(AccessListForRpc.Item),
        typeof(IEnumerable<AccessListForRpc.Item>),
        typeof(IEnumerable<UInt256>),
        typeof(AuthorizationListForRpc),
        typeof(AuthorizationListForRpc.RpcAuthTuple),
        typeof(IEnumerable<AuthorizationListForRpc.RpcAuthTuple>),
        typeof(List<AuthorizationListForRpc.RpcAuthTuple>),
        typeof(FrameForRpc),
        typeof(FrameForRpc[]),
        typeof(ReceiptForRpc),
        typeof(ReceiptsForRpc<ReceiptForRpc>),
        typeof(IEnumerable<ReceiptForRpc>),
        typeof(FrameReceiptForRpc),
        typeof(FrameReceiptForRpc[]),
        typeof(LogEntryForRpc),
        typeof(LogEntryForRpc[]),
        typeof(IReadOnlyList<LogEntryForRpc>),
    ];

    /// <summary>Whether values may be written by hand with <paramref name="options"/>.</summary>
    /// <remarks>
    /// Only the response options qualify, with hex numbers and the default converters for every type written by hand.
    /// </remarks>
    public static bool CanWrite(JsonSerializerOptions options)
    {
        if (!ReferenceEquals(options, EthereumJsonSerializer.JsonOptions) || ForcedNumberConversion.Value != NumberConversion.Hex)
        {
            return false;
        }

        Eligibility? eligibility = Volatile.Read(ref _eligibility);
        if (eligibility is not null && ReferenceEquals(eligibility.Options, options))
        {
            return eligibility.Result;
        }

        bool result = IsEligibleOptions(options);
        Volatile.Write(ref _eligibility, new Eligibility(options, result));
        return result;
    }

    internal static bool IsEligibleOptions(JsonSerializerOptions options) =>
        HasDefaultConverters(options)
        && HasAllowedConverters(options)
        && HasAllowedResolvers(options)
        && HasAllowedResolvers(GeneratedJsonWriters.CreateMetadataOptions(options));

    private static bool HasAllowedConverters(JsonSerializerOptions options)
    {
        foreach (JsonConverter converter in options.Converters)
        {
            // Nullable leaves use built-in wrappers; custom converters for exact nullable types must fall back.
            if (converter.CanConvert(typeof(bool?)) || converter.CanConvert(typeof(TxType?))) return false;

            foreach (Type modelType in HandwrittenModelTypes)
            {
                if (converter.CanConvert(modelType)) return false;
            }
        }

        return true;
    }

    private static bool HasAllowedResolvers(JsonSerializerOptions options)
    {
        if (options.TypeInfoResolverChain.Count == 0) return false;

        foreach (Type modelType in HandwrittenModelTypes)
        {
            bool foundContract = false;
            foreach (IJsonTypeInfoResolver resolver in options.TypeInfoResolverChain)
            {
                try
                {
                    if (resolver.GetTypeInfo(modelType, options) is null) continue;
                }
                catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
                {
                    return false;
                }

                foundContract = true;
                if (!IsAllowedResolver(resolver, modelType)) return false;
                break;
            }

            if (!foundContract) return false;
        }

        return true;
    }

    private static bool IsAllowedResolver(IJsonTypeInfoResolver resolver, Type modelType) =>
        resolver is IGeneratedJsonWriterResolver
        || resolver.GetType() == typeof(SerializationJsonContext)
        || resolver.GetType() == typeof(FacadeJsonContext)
        || resolver.GetType() == typeof(EthRpcJsonContext)
        || resolver.GetType() == typeof(JsonRpcResponseJsonContext)
        || resolver is JsonSerializerContext
            && resolver.GetType().Assembly == typeof(DirectJson).Assembly
            && resolver.GetType().Name == "GeneratedRpcJsonContext"
        || resolver.GetType() == typeof(DefaultJsonTypeInfoResolver) && ((DefaultJsonTypeInfoResolver)resolver).Modifiers.Count == 0
        || (modelType == typeof(Withdrawal) || modelType == typeof(Withdrawal[]))
            && resolver.GetType().FullName == "Nethermind.Merge.Plugin.Data.EngineApiJsonContext"
            && resolver.GetType().Assembly.GetName().Name == "Nethermind.Merge.Plugin";

    private static bool HasDefaultConverters(JsonSerializerOptions options) =>
        Uses<Hash256, Hash256Converter>(options)
        && Uses<Address, AddressConverter>(options)
        && Uses<UInt256, UInt256Converter>(options)
        && Uses<UInt256?, NullableUInt256Converter>(options)
        && Uses<ulong, ULongConverter>(options)
        && Uses<ulong?, NullableULongConverter>(options)
        && Uses<long, LongConverter>(options)
        && Uses<long?, NullableLongConverter>(options)
        && Uses<byte[], ByteArrayConverter>(options)
        && Uses<byte[][], ByteArrayArrayConverter>(options)
        && Uses<Hash256[], Hash256ArrayConverter>(options)
        && Uses<Bloom, BloomConverter>(options)
        && Uses<TxType, TxTypeConverter>(options)
        && Uses<bool, BooleanConverter>(options);

    private static bool Uses<T, TConverter>(JsonSerializerOptions options)
    {
        try
        {
            return options.GetConverter(typeof(T)).GetType() == typeof(TConverter);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }
}
