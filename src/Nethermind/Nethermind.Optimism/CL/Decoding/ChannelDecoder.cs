// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;

namespace Nethermind.Optimism.CL.Decoding;

public class ChannelDecoder
{
    private const int MaxRlpBytesPerChannel = 100_000_000;

    public static ReadOnlyMemory<byte> DecodeChannel(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return DecodeChannel(data.AsSpan());
    }

    internal static ReadOnlyMemory<byte> DecodeChannel(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            throw new InvalidDataException("Channel data is empty.");
        }

        if ((data[0] & 0x0F) == 8 || (data[0] & 0x0F) == 15)
        {
            if (data.Length < 2)
            {
                throw new InvalidDataException("Truncated zlib channel header.");
            }

            // Raw deflate stream after the 2-byte zlib header; Optimism also permits CM=15.
            return DecompressWithLimit(new DeflateAdapter(new DeflateDecoder()), data[2..], "deflate");
        }

        if (data[0] == 1)
        {
            return DecompressWithLimit(default(BrotliAdapter), data[1..], "brotli");
        }

        throw new Exception($"Unsupported compression algorithm {data[0]}");
    }

    private interface IChannelDecompressor
    {
        OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten);
    }

    private struct DeflateAdapter(DeflateDecoder decoder) : IChannelDecompressor, IDisposable
    {
        public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten) =>
            decoder.Decompress(source, destination, out bytesConsumed, out bytesWritten);

        public void Dispose() => decoder.Dispose();
    }

    private struct BrotliAdapter : IChannelDecompressor, IDisposable
    {
        private BrotliDecoder _decoder;

        public OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten) =>
            _decoder.Decompress(source, destination, out bytesConsumed, out bytesWritten);

        public void Dispose() => _decoder.Dispose();
    }

    private static ReadOnlyMemory<byte> DecompressWithLimit<TDecoder>(TDecoder decoder, ReadOnlySpan<byte> compressed, string algorithm)
        where TDecoder : struct, IChannelDecompressor, IDisposable
    {
        try
        {
            ArrayBufferWriter<byte> output = new();
            ReadOnlySpan<byte> remaining = compressed;

            while (output.WrittenCount < MaxRlpBytesPerChannel)
            {
                int remainingCapacity = MaxRlpBytesPerChannel - output.WrittenCount;
                Span<byte> dest = output.GetSpan(Math.Min(4096, remainingCapacity));
                if (dest.Length > remainingCapacity)
                {
                    dest = dest[..remainingCapacity];
                }

                OperationStatus status = decoder.Decompress(remaining, dest, out int consumed, out int written);
                output.Advance(written);
                remaining = remaining[consumed..];

                if (status == OperationStatus.Done)
                {
                    break;
                }

                if (status == OperationStatus.DestinationTooSmall && (consumed > 0 || written > 0))
                {
                    continue;
                }

                throw new InvalidDataException($"Failed to decompress {algorithm} channel ({status}).");
            }

            return output.WrittenMemory;
        }
        finally
        {
            decoder.Dispose();
        }
    }
}

public readonly struct SingularBatch
{
    public bool IsFirstBlockInEpoch { get; init; }
    public ulong EpochNumber { get; init; }
    public ulong Timestamp { get; init; }
    public byte[][] Transactions { get; init; }
}
