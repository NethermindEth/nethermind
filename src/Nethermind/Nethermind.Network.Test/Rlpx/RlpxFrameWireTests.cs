// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;
using NUnit.Framework;
using Snappier;

namespace Nethermind.Network.Test.Rlpx;

/// <summary>
/// Pins the bytes the RLPx frame codec puts on the wire, captured before the codec moved off DotNetty buffers, so a change
/// that alters both the encoder and the decoder in the same way cannot go unnoticed.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class RlpxFrameWireTests
{
    // Each packet sent without Snappy takes the next context id, starting at 1, so the last two framed packets carry
    // context ids 127 and 128, where the id's RLP grows from one byte to two. Both span two frames.
    private const int FramedPacketCount = 128;
    private const int ChunkedContentLength = Frame.DefaultMaxFrameSize + 76;

    private const string ChunkedFrameHeaders =
        "000400c5807f82044e0000000000000000004ec2807f00000000000000000000000400c680818082044e00000000000000004ec3808180000000000000000000";

    // Covers only the packets sent without Snappy: Snappy allows more than one valid compressed form of the same content,
    // so a Snappier upgrade could change the compressed bytes without breaking anything.
    private const string EncryptedFramedStreamHash = "0xfac25e79183c24f03aa3975de3cf1967ca590fdf31c9f7105875ebabebc8c709";

    private static readonly (int PacketType, int ContentLength)[] SnappyPackets = [(0x80, 3000), (2, 20), (0x10, 70_000)];

    private static readonly ILogger Logger = LimboLogs.Instance.GetClassLogger<RlpxFrameWireTests>();

    [Test]
    public void Chunked_frame_headers_match_master()
    {
        List<byte[]> packets = EncodeFramedPackets(new FrameEncoder(null, null));
        byte[] headers = [.. FrameHeaders(packets[^2]), .. FrameHeaders(packets[^1])];
        Assert.That(headers.ToHexString(), Is.EqualTo(ChunkedFrameHeaders));

        static IEnumerable<byte> FrameHeaders(byte[] encoded) =>
            [.. encoded.AsSpan(0, Frame.HeaderSize).ToArray(), .. encoded.AsSpan(Frame.HeaderSize + Frame.DefaultMaxFrameSize, Frame.HeaderSize).ToArray()];
    }

    [Test]
    public void Snappy_frame_keeps_the_packet_type_uncompressed()
    {
        FrameEncoder encoder = new(null, null);
        encoder.EnableSnappy(Logger);
        (int packetType, int contentLength) = SnappyPackets[0];
        byte[] content = Content(packetType, contentLength);
        byte[] encoded = Encode(encoder, packetType, content);
        int payloadLength = encoded[0] << 16 | encoded[1] << 8 | encoded[2];
        ReadOnlySpan<byte> payload = encoded.AsSpan(Frame.HeaderSize, payloadLength);
        using (Assert.EnterMultipleScope())
        {
            // The header body is the RLP list [0, 0]: capability id and context id, with no total packet size.
            Assert.That(encoded.AsSpan(3, Frame.HeaderSize - 3).ToArray().ToHexString(), Is.EqualTo("c28080" + new string('0', 20)));
            Assert.That(encoded, Has.Length.EqualTo(Frame.HeaderSize + payloadLength + Frame.CalculatePadding(payloadLength)));
            Assert.That(encoded.AsSpan(Frame.HeaderSize + payloadLength).ToArray(), Is.All.Zero, "padding");
            Assert.That(payload[..2].ToArray().ToHexString(), Is.EqualTo("8180"), "packet type");
            Assert.That(Snappy.DecompressToArray(payload[2..]), Is.EqualTo(content));
        }
    }

    [Test]
    public void Encrypted_stream_matches_master_and_decodes_to_the_packets_sent()
    {
        (EncryptionSecrets a, EncryptionSecrets b) = NetTestVectors.GetSecretsPair();
        using FrameMacProcessor outboundMac = new(a);
        using FrameMacProcessor inboundMac = new(b);
        FrameEncoder encoder = new(new FrameCipher(a.AesSecret), outboundMac);
        using MemoryStream stream = new();
        foreach (byte[] encoded in EncodeFramedPackets(encoder))
        {
            stream.Write(encoded);
        }

        Assert.That(Keccak.Compute(stream.ToArray()).ToString(), Is.EqualTo(EncryptedFramedStreamHash));

        encoder.EnableSnappy(Logger);
        foreach ((int packetType, int contentLength) in SnappyPackets)
        {
            stream.Write(Encode(encoder, packetType, Content(packetType, contentLength)));
        }

        byte[] wire = stream.ToArray();

        FrameDecoder decoder = new(new FrameCipher(b.AesSecret), inboundMac, int.MaxValue);
        List<(byte PacketType, byte[] Content)> packets = FrameCodec.ReadPackets(decoder, new FrameMerger(), wire);
        Assert.That(packets, Has.Count.EqualTo(FramedPacketCount + SnappyPackets.Length));
        for (int i = 1; i <= FramedPacketCount; i++)
        {
            (int packetType, int contentLength) = FramedPacket(i);
            AssertPacket(packets[i - 1], packetType, Content(packetType, contentLength), snappy: false);
        }

        for (int i = 0; i < SnappyPackets.Length; i++)
        {
            (int packetType, int contentLength) = SnappyPackets[i];
            AssertPacket(packets[FramedPacketCount + i], packetType, Content(packetType, contentLength), snappy: true);
        }
    }

    /// <summary>Gives the packet that takes context id <paramref name="contextId"/>: small single-frame packets with varied padding, then two chunked ones, the first with a packet type that takes two RLP bytes.</summary>
    private static (int PacketType, int ContentLength) FramedPacket(int contextId) => contextId switch
    {
        FramedPacketCount - 1 => (0x80, ChunkedContentLength),
        FramedPacketCount => (3, ChunkedContentLength + 1),
        _ => (2 + contextId % 3, 1 + contextId % 40),
    };

    private static List<byte[]> EncodeFramedPackets(FrameEncoder encoder)
    {
        List<byte[]> packets = [with(FramedPacketCount)];
        for (int i = 1; i <= FramedPacketCount; i++)
        {
            (int packetType, int contentLength) = FramedPacket(i);
            packets.Add(Encode(encoder, packetType, Content(packetType, contentLength)));
        }

        return packets;
    }

    private static byte[] Content(int packetType, int length)
    {
        byte[] content = new byte[length];
        for (int i = 0; i < length; i++)
        {
            content[i] = (byte)(i * 31 + packetType + i / 251);
        }

        return content;
    }

    private static byte[] Encode(FrameEncoder encoder, int packetType, byte[] content)
    {
        byte[] packet = packetType >= 0x80 ? [0x81, (byte)packetType, .. content] : [(byte)packetType, .. content];
        return FrameCodec.Encode(encoder, packet);
    }

    private static void AssertPacket((byte PacketType, byte[] Content) packet, int packetType, byte[] content, bool snappy)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(packet.PacketType, Is.EqualTo(packetType));
            Assert.That(snappy ? Snappy.DecompressToArray(packet.Content) : packet.Content, Is.EqualTo(content));
        }
    }
}
