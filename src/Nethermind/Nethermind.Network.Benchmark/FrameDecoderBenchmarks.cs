// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Network.Rlpx;

namespace Nethermind.Network.Benchmarks;

[MemoryDiagnoser]
public class FrameDecoderBenchmarks
{
    private const int StreamBytes = 4 * 1024 * 1024;

    [Params(1024, 65536, 1048576)]
    public int PacketSize { get; set; }

    [Params(16384, 65536)]
    public int ReadSize { get; set; }

    [Params(false, true)]
    public bool Framed { get; set; }

    private byte[] _aes = null!;
    private byte[] _macSecret = null!;
    private KeccakHash _macTemplate = null!;
    private byte[] _wire = null!;
    private int _packets;

    [GlobalSetup]
    public void Setup()
    {
        Random random = new(42);
        _aes = new byte[32];
        _macSecret = new byte[32];
        random.NextBytes(_aes);
        random.NextBytes(_macSecret);
        _macTemplate = KeccakHash.Create();
        _macTemplate.Update(_aes);
        _packets = Math.Max(1, StreamBytes / PacketSize);

        using FrameMacProcessor mac = new(Secrets());
        FrameEncoder encoder = new(new FrameCipher(_aes), mac);
        if (!Framed)
        {
            encoder.DisableFraming();
        }

        byte[] packet = new byte[PacketSize];
        random.NextBytes(packet);
        packet[0] = 2;
        FrameEncoder.EncodingMode mode = encoder.Mode;
        byte[] output = new byte[encoder.GetMaxEncodedLength(packet.Length, mode)];
        List<byte> wire = [];
        for (int i = 0; i < _packets; i++)
        {
            int written = encoder.Encode(packet, output, mode);
            wire.AddRange(output.AsSpan(0, written));
        }

        _wire = wire.ToArray();
        int decoded = Decode();
        int expected = Framed ? _packets * ((PacketSize - 1) / Frame.DefaultMaxFrameSize + 1) : _packets;
        if (decoded != expected)
        {
            throw new InvalidOperationException($"Decoded {decoded} frames, expected {expected}");
        }
    }

    private EncryptionSecrets Secrets() => new()
    {
        AesSecret = _aes,
        MacSecret = _macSecret,
        IngressMac = _macTemplate.Copy(),
        EgressMac = _macTemplate.Copy()
    };

    /// <summary>Decodes the stream as it arrives in reads of <see cref="ReadSize"/> bytes, into a rented buffer per frame.</summary>
    /// <remarks>
    /// Mirrors the socket transport: a frame received whole is authenticated before it is decrypted, and a frame split
    /// across reads is decrypted block by block as its bytes arrive, into a buffer that grows with them.
    /// </remarks>
    [Benchmark]
    public int Decode()
    {
        using FrameMacProcessor mac = new(Secrets());
        FrameDecoder decoder = new(new FrameCipher(_aes), mac, Frame.DefaultMaxInboundFrameSize);
        Span<byte> header = stackalloc byte[Frame.HeaderSize];
        byte[]? frame = null;
        int frameSize = 0;
        int filled = 0;
        int frames = 0;
        int position = 0;
        byte[] wire = _wire;
        for (int received = 0; received < wire.Length;)
        {
            received = Math.Min(received + ReadSize, wire.Length);
            while (received - position >= Frame.BlockSize)
            {
                if (frame is null)
                {
                    if (received - position < Frame.HeaderSize + Frame.MacSize)
                    {
                        break;
                    }

                    frameSize = decoder.ReadHeader(wire.AsSpan(position, Frame.HeaderSize), wire.AsSpan(position + Frame.HeaderSize, Frame.MacSize), header);
                    position += Frame.HeaderSize + Frame.MacSize;
                    int buffered = Math.Min(received - position, frameSize);
                    frame = ArrayPool<byte>.Shared.Rent(Math.Min(Frame.HeaderSize + frameSize, Math.Max(Frame.InitialPartialFrameBufferSize, Frame.HeaderSize + buffered)));
                    header.CopyTo(frame);
                    filled = 0;
                    if (received - position < frameSize + Frame.MacSize)
                    {
                        continue;
                    }

                    ReadOnlySpan<byte> payload = wire.AsSpan(position, frameSize);
                    decoder.AbsorbPayload(payload);
                    decoder.CheckPayloadMac(wire.AsSpan(position + frameSize, Frame.MacSize));
                    decoder.DecryptPayload(payload, frame.AsSpan(Frame.HeaderSize, frameSize));
                    position += frameSize + Frame.MacSize;
                }
                else if (filled < frameSize)
                {
                    int length = Math.Min(frameSize - filled, (received - position) / Frame.BlockSize * Frame.BlockSize);
                    if (Frame.HeaderSize + filled + length > frame.Length)
                    {
                        frame = Grow(frame, Frame.HeaderSize + filled, Frame.HeaderSize + filled + Math.Min(received - position, frameSize - filled), Frame.HeaderSize + frameSize);
                    }

                    ReadOnlySpan<byte> ciphertext = wire.AsSpan(position, length);
                    decoder.AbsorbPayload(ciphertext);
                    decoder.DecryptPayload(ciphertext, frame.AsSpan(Frame.HeaderSize + filled, length));
                    position += length;
                    filled += length;
                    continue;
                }
                else
                {
                    decoder.CheckPayloadMac(wire.AsSpan(position, Frame.MacSize));
                    position += Frame.MacSize;
                }

                ArrayPool<byte>.Shared.Return(frame);
                frame = null;
                frames++;
            }
        }

        return frames;
    }

    /// <summary>Replaces <paramref name="frame"/> with a larger buffer that keeps its first <paramref name="filled"/> bytes.</summary>
    private static byte[] Grow(byte[] frame, int filled, int bufferedEnd, int frameLength)
    {
        byte[] grown = ArrayPool<byte>.Shared.Rent(Math.Min(frameLength, Math.Max(bufferedEnd, frame.Length * 2)));
        frame.AsSpan(0, filled).CopyTo(grown);
        ArrayPool<byte>.Shared.Return(frame);
        return grown;
    }
}
