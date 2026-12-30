// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Network.Rlpx;
using NUnit.Framework;

namespace Nethermind.Network.Test.Rlpx;

/// <summary>Drives the span RLPx frame codec over whole arrays, as the socket transport does over received bytes.</summary>
internal static class FrameCodec
{
    private const byte Sentinel = 0xa5;

    /// <summary>Encodes a packet, its packet type first, in the encoder's current mode.</summary>
    /// <remarks>
    /// Encodes into a destination of exactly <see cref="FrameEncoder.GetMaxEncodedLength"/> bytes filled with a sentinel,
    /// so the encoder has to write every byte it returns and nothing past them.
    /// </remarks>
    public static byte[] Encode(FrameEncoder encoder, ReadOnlySpan<byte> packet)
    {
        FrameEncoder.EncodingMode mode = encoder.Mode;
        byte[] destination = new byte[encoder.GetMaxEncodedLength(packet.Length, mode)];
        destination.AsSpan().Fill(Sentinel);
        int written = encoder.Encode(packet, destination, mode);
        Assert.That(destination.AsSpan(written).ContainsAnyExcept(Sentinel), Is.False, "bytes past the encoded frames are left alone");
        return destination[..written];
    }

    /// <summary>Reads the packets that a stream of whole frames completes.</summary>
    /// <param name="decoder">Authenticates and decrypts the frames, or <see langword="null"/> for plaintext frames.</param>
    /// <returns>The packet types and the content as sent, so compressed if sent with Snappy.</returns>
    public static List<(byte PacketType, byte[] Content)> ReadPackets(FrameDecoder? decoder, FrameMerger merger, ReadOnlySpan<byte> frames)
    {
        List<(byte PacketType, byte[] Content)> packets = [];
        List<byte>? chunks = null;
        byte packetType = 0;
        int position = 0;
        while (position < frames.Length)
        {
            byte[] frame = decoder is null ? ReadPlaintextFrame(frames, ref position) : DecryptFrame(decoder, frames, ref position);
            MergedFrame merged = merger.Read(frame);
            ReadOnlySpan<byte> content = frame.AsSpan(merged.ContentOffset, merged.ContentLength);
            if (merged.Kind == MergedFrameKind.SinglePacket)
            {
                packets.Add((merged.PacketType, content.ToArray()));
                continue;
            }

            if (merged.Kind == MergedFrameKind.FirstChunk)
            {
                packetType = merged.PacketType;
                chunks = [];
            }

            chunks!.AddRange(content);
            if (merged.IsComplete)
            {
                packets.Add((packetType, [.. chunks!]));
                chunks = null;
            }
        }

        return packets;
    }

    private static byte[] ReadPlaintextFrame(ReadOnlySpan<byte> frames, ref int position)
    {
        int size = frames[position] << 16 | frames[position + 1] << 8 | frames[position + 2];
        int length = Frame.HeaderSize + size + Frame.CalculatePadding(size);
        byte[] frame = frames.Slice(position, length).ToArray();
        position += length;
        return frame;
    }

    private static byte[] DecryptFrame(FrameDecoder decoder, ReadOnlySpan<byte> wire, ref int position)
    {
        Span<byte> header = stackalloc byte[Frame.HeaderSize];
        int payloadSize = decoder.ReadHeader(wire.Slice(position, Frame.HeaderSize), wire.Slice(position + Frame.HeaderSize, Frame.MacSize), header);
        position += Frame.HeaderSize + Frame.MacSize;

        ReadOnlySpan<byte> payload = wire.Slice(position, payloadSize);
        decoder.AbsorbPayload(payload);
        decoder.CheckPayloadMac(wire.Slice(position + payloadSize, Frame.MacSize));
        byte[] frame = new byte[Frame.HeaderSize + payloadSize];
        header.CopyTo(frame);
        decoder.DecryptPayload(payload, frame.AsSpan(Frame.HeaderSize));
        position += payloadSize + Frame.MacSize;
        return frame;
    }
}
