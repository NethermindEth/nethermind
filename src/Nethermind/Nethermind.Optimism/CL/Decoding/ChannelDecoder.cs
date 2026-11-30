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
            return DecompressDeflateWithLimit(data[2..]);
        }

        if (data[0] == 1)
        {
            return DecompressBrotliWithLimit(data[1..]);
        }

        throw new Exception($"Unsupported compression algorithm {data[0]}");
    }

    private static ReadOnlyMemory<byte> DecompressDeflateWithLimit(ReadOnlySpan<byte> compressed)
    {
        using DeflateDecoder decoder = new();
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

            throw new InvalidDataException($"Failed to decompress deflate channel ({status}).");
        }

        return output.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> DecompressBrotliWithLimit(ReadOnlySpan<byte> compressed)
    {
        using BrotliDecoder decoder = new();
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

            throw new InvalidDataException($"Failed to decompress brotli channel ({status}).");
        }

        return output.WrittenMemory;
    }
}

public readonly struct SingularBatch
{
    public bool IsFirstBlockInEpoch { get; init; }
    public ulong EpochNumber { get; init; }
    public ulong Timestamp { get; init; }
    public byte[][] Transactions { get; init; }
}
