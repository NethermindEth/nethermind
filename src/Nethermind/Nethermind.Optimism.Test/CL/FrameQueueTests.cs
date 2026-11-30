// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Compression;
using Nethermind.Logging;
using Nethermind.Optimism.CL.Decoding;
using NUnit.Framework;

namespace Nethermind.Optimism.Test.CL;

public class FrameQueueTests
{
    [Test]
    public void Clear_DropsBufferedFrameData()
    {
        FrameQueue queue = new(LimboLogs.Instance);

        // A non-last frame with a leading byte that is not a valid channel-compression marker
        // (not zlib `*8`/`*F` and not brotli `0x01`).
        Frame staleFrame = new()
        {
            ChannelId = 1,
            FrameNumber = 0,
            FrameData = [0x77, 0x77, 0x77],
            IsLast = false,
        };
        Assert.That(queue.ConsumeFrame(staleFrame), Is.Null);

        queue.Clear();

        // Build a self-contained brotli-encoded channel: marker byte `0x01` followed by a
        // brotli stream of an empty RLP byte array (`0x80`).
        byte[] brotli = BrotliCompress([0x80]);
        byte[] channelPayload = new byte[brotli.Length + 1];
        channelPayload[0] = 0x01;
        brotli.CopyTo(channelPayload, 1);

        Frame freshFrame = new()
        {
            ChannelId = 2,
            FrameNumber = 0,
            FrameData = channelPayload,
            IsLast = true,
        };

        // If Clear() leaks `_frameData`, the leftover `0x77` prefix makes ChannelDecoder
        // throw "Unsupported compression algorithm 119" before the fresh payload is read.
        BatchV1[]? result = null;
        Action consume = () => result = queue.ConsumeFrame(freshFrame);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(consume, Throws.Nothing);
            Assert.That(result, Is.Not.Null);
        }
    }

    private static byte[] BrotliCompress(ReadOnlySpan<byte> data)
    {
        using MemoryStream output = new();
        using (BrotliStream brotli = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            brotli.Write(data);
        }
        return output.ToArray();
    }

    private static byte[] ZLibCompress(ReadOnlySpan<byte> data)
    {
        using MemoryStream output = new();
        using (ZLibStream zlib = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data);
        }
        return output.ToArray();
    }

    [TestCase((byte)0x78, TestName = "Zlib_CM8")]
    [TestCase((byte)0x7F, TestName = "Zlib_CM15")]
    [TestCase((byte)0x01, TestName = "Brotli")]
    public void ChannelDecoder_DecodesLargeCompressedChannel(byte headerByte)
    {
        byte[] payload = new byte[12_345];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31 + (i >> 5));

        byte[] encoded;
        if (headerByte == 0x01)
        {
            byte[] compressed = BrotliCompress(payload);
            encoded = new byte[compressed.Length + 1];
            encoded[0] = headerByte;
            compressed.CopyTo(encoded, 1);
        }
        else
        {
            encoded = ZLibCompress(payload);
            encoded[0] = headerByte;
        }

        ReadOnlyMemory<byte> decoded = ChannelDecoder.DecodeChannel(encoded);

        Assert.That(decoded.Span.SequenceEqual(payload), Is.True);
    }

    [TestCase(new byte[] { 0x78, 0x9C, 0xFF, 0xFF }, TestName = "Invalid_Zlib")]
    [TestCase(new byte[] { 0x01, 0xFF, 0xFF, 0xFF }, TestName = "Invalid_Brotli")]
    [TestCase(new byte[] { 0x78 }, TestName = "Truncated_ZlibHeader")]
    [TestCase(new byte[] { }, TestName = "Empty")]
    public void ChannelDecoder_InvalidInput_ThrowsInvalidDataException(byte[] data) =>
        Assert.That(() => ChannelDecoder.DecodeChannel(data), Throws.TypeOf<InvalidDataException>());

    [Test]
    public void ChannelDecoder_UnsupportedAlgorithm_Throws() =>
        Assert.That(() => ChannelDecoder.DecodeChannel([0x77, 0x00]), Throws.Exception.With.Message.Contains("Unsupported compression algorithm"));
}
