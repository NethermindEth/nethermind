// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Facade.Filters;

/// <summary>Consecutive logs, each serialized as the JSON object of its <see cref="FilterLog"/>.</summary>
/// <remarks>The JSON lives in buffers rented from <see cref="ArrayPool{T}.Shared"/> until <see cref="Dispose"/>.</remarks>
public sealed class SerializedLogs : IBufferWriter<byte>, IDisposable
{
    private const int InitialBufferSize = 4096;
    private const int InitialLogCapacity = 16;
    private const int MaxStackDataLength = 256;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        SkipValidation = true,
        Encoder = EthereumJsonSerializer.JsonOptions.Encoder,
        MaxDepth = EthereumJsonSerializer.JsonOptions.MaxDepth
    };

    private static readonly ArrayBufferWriter<byte> DetachedOutput = new(1);

    [ThreadStatic] private static Utf8JsonWriter? _threadWriter;

    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(InitialBufferSize);
    private int _written;
    private int[] _ends = ArrayPool<int>.Shared.Rent(InitialLogCapacity);

    internal SerializedLogs()
    {
    }

    public int Count { get; private set; }

    /// <summary>Gets the JSON object of the log at <paramref name="index"/>.</summary>
    public ReadOnlySpan<byte> this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Count, nameof(index));
            int start = index == 0 ? 0 : _ends[index - 1];
            return _buffer.AsSpan(start, _ends[index] - start);
        }
    }

    internal void Add(FilterLog log)
    {
        Utf8JsonWriter writer = RentWriter();
        try
        {
            TypeInfoJsonSerializer.Serialize(writer, log, EthereumJsonSerializer.JsonOptions);
            CompleteLog(writer);
        }
        finally
        {
            writer.Reset(DetachedOutput);
        }
    }

    /// <summary>Writes the log exactly as the JSON writer of <see cref="FilterLog"/> would, without materializing it.</summary>
    /// <exception cref="ArgumentException"><paramref name="transactionHash"/> is not <see cref="Hash256.Size"/> bytes, as when it was not recovered.</exception>
    /// <exception cref="RlpReaderException">The stored topics are malformed; the log is left partly written, possibly after some of its topics, and the instance must be disposed.</exception>
    internal void Add(
        long logIndex,
        ulong blockNumber,
        ulong blockTimestamp,
        IDictionary<string, JsonElement>? extraFields,
        Hash256 blockHash,
        long transactionIndex,
        ReadOnlySpan<byte> transactionHash,
        scoped in LogEntryStructRef log,
        scoped in ReceiptsIterator iterator)
    {
        if (transactionHash.Length != Hash256.Size)
        {
            ThrowInvalidTransactionHash(transactionHash.Length);
        }

        Utf8JsonWriter writer = RentWriter();
        try
        {
            writer.WriteStartObject();
            writer.WritePropertyName("address"u8);
            ByteArrayConverter.Convert(writer, log.Address.Bytes, skipLeadingZeros: false);
            writer.WritePropertyName("blockHash"u8);
            HexWriter.WriteFixed32HexRawValue(writer, blockHash.Bytes);
            writer.WritePropertyName("blockNumber"u8);
            NumericConverterHelper.Write(writer, blockNumber);
            writer.WritePropertyName("blockTimestamp"u8);
            NumericConverterHelper.Write(writer, blockTimestamp);
            writer.WritePropertyName("data"u8);
            WriteData(writer, log);
            writer.WritePropertyName("logIndex"u8);
            NumericConverterHelper.Write(writer, logIndex);
            writer.WriteBoolean("removed"u8, false);
            writer.WritePropertyName("topics"u8);
            writer.WriteStartArray();
            WriteTopics(writer, log, iterator);
            writer.WriteEndArray();
            writer.WritePropertyName("transactionHash"u8);
            HexWriter.WriteFixed32HexRawValue(writer, transactionHash);
            writer.WritePropertyName("transactionIndex"u8);
            NumericConverterHelper.Write(writer, transactionIndex);
            if (extraFields is not null)
            {
                // Last, where FilterLog's [JsonExtensionData] puts them, so both log paths write the same object.
                foreach (KeyValuePair<string, JsonElement> field in extraFields)
                {
                    writer.WritePropertyName(field.Key);
                    field.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
            CompleteLog(writer);
        }
        finally
        {
            writer.Reset(DetachedOutput);
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowInvalidTransactionHash(int length) =>
        throw new ArgumentException($"Transaction hash must be {Hash256.Size} bytes and was {length} bytes", "transactionHash");

    [SkipLocalsInit]
    private static void WriteTopics(Utf8JsonWriter writer, scoped in LogEntryStructRef log, scoped in ReceiptsIterator iterator)
    {
        if (log.Topics is null && iterator.TryIterateTopics(log.TopicsRlp, out LogTopicsIterator encoded))
        {
            Span<byte> buffer = stackalloc byte[Hash256.Size];
            while (encoded.TryGetNext(buffer))
            {
                HexWriter.WriteFixed32HexRawValue(writer, buffer);
            }
        }
        else
        {
            foreach (Hash256 topic in log.Topics ?? iterator.DecodeTopics(new RlpReader(log.TopicsRlp)))
            {
                HexWriter.WriteFixed32HexRawValue(writer, topic.Bytes);
            }
        }
    }

    private static void WriteData(Utf8JsonWriter writer, scoped in LogEntryStructRef log)
    {
        int length = log.DataLength;
        byte[]? rented = length > MaxStackDataLength ? ArrayPool<byte>.Shared.Rent(length) : null;
        Span<byte> data = (rented is null ? stackalloc byte[MaxStackDataLength] : rented)[..length];
        log.CopyDataTo(data);
        ByteArrayConverter.Convert(writer, data, skipLeadingZeros: false);
        if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
    }

    private Utf8JsonWriter RentWriter()
    {
        Utf8JsonWriter? writer = _threadWriter;
        if (writer is null)
        {
            _threadWriter = writer = new Utf8JsonWriter(this, WriterOptions);
        }
        else
        {
            // Each log is a separate top-level value; a reset keeps the writer from separating them with a comma.
            writer.Reset(this);
        }

        return writer;
    }

    private void CompleteLog(Utf8JsonWriter writer)
    {
        writer.Flush();
        if (Count == _ends.Length)
        {
            _ends = Grow(_ends, Count + 1, Count);
        }

        _ends[Count++] = _written;
    }

    public void Dispose()
    {
        if (_buffer.Length == 0) return;

        ArrayPool<byte>.Shared.Return(_buffer);
        ArrayPool<int>.Shared.Return(_ends);
        _buffer = [];
        _ends = [];
        _written = 0;
        Count = 0;
    }

    void IBufferWriter<byte>.Advance(int count) => _written += count;

    Memory<byte> IBufferWriter<byte>.GetMemory(int sizeHint) => EnsureCapacity(sizeHint).AsMemory(_written);

    Span<byte> IBufferWriter<byte>.GetSpan(int sizeHint) => EnsureCapacity(sizeHint).AsSpan(_written);

    private byte[] EnsureCapacity(int sizeHint)
    {
        int required = _written + Math.Max(sizeHint, 1);
        if (required > _buffer.Length)
        {
            _buffer = Grow(_buffer, required, _written);
        }

        return _buffer;
    }

    private static T[] Grow<T>(T[] array, int required, int used)
    {
        T[] grown = ArrayPool<T>.Shared.Rent(Math.Max(required, array.Length * 2));
        array.AsSpan(0, used).CopyTo(grown);
        ArrayPool<T>.Shared.Return(array);
        return grown;
    }
}
