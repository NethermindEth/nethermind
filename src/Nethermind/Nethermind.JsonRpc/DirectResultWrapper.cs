// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc;

/// <summary>
/// A successful result that writes its JSON straight from the objects it is built from, without building its RPC model.
/// </summary>
/// <remarks>
/// <see cref="ResultWrapper{T}.Data"/> builds the model on first read, for callers in the process. Responses written
/// with other options than <see cref="EthereumJsonSerializer.JsonOptions"/>, or with converters that are not the
/// default ones, are written from the model, so the two paths always produce the same JSON.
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
        if (!DirectJson.CanWrite(options))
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
    private static JsonSerializerOptions? _checkedOptions;
    private static bool _checkedResult;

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

        if (ReferenceEquals(Volatile.Read(ref _checkedOptions), options))
        {
            return _checkedResult;
        }

        bool result = HasDefaultConverters(options);
        _checkedResult = result;
        Volatile.Write(ref _checkedOptions, options);
        return result;
    }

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
