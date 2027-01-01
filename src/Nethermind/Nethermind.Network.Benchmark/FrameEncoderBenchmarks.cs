// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using BenchmarkDotNet.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;

namespace Nethermind.Network.Benchmarks;

/// <summary>
/// Measures the outbound encoder, including the output buffer allocation.
/// </summary>
[MemoryDiagnoser]
public class FrameEncoderBenchmarks
{
    private const int MessagesPerOperation = 64;

    [Params(100, 1024, 16384, 262144)]
    public int PacketSize { get; set; }

    [Params(false, true)]
    public bool Snappy { get; set; }

    private byte[] _packet = null!;
    private FrameEncoder _encoder = null!;
    private FrameMacProcessor _macProcessor = null!;

    [GlobalSetup]
    public void Setup()
    {
        Random random = new(42);
        byte[] aes = new byte[32];
        byte[] macSecret = new byte[32];
        random.NextBytes(aes);
        random.NextBytes(macSecret);
        KeccakHash macTemplate = KeccakHash.Create();
        macTemplate.Update(aes);
        EncryptionSecrets secrets = new()
        {
            AesSecret = aes,
            MacSecret = macSecret,
            IngressMac = macTemplate.Copy(),
            EgressMac = macTemplate.Copy()
        };

        // Half random bytes and half zeros, so Snappy compresses part of the payload.
        _packet = new byte[PacketSize];
        random.NextBytes(_packet.AsSpan(0, PacketSize / 2));
        _packet[0] = 0x10;

        _macProcessor = new FrameMacProcessor(secrets);
        _encoder = new FrameEncoder(new FrameCipher(aes), _macProcessor);
        if (Snappy) _encoder.EnableSnappy(NullLogManager.Instance.GetClassLogger<FrameEncoderBenchmarks>());
    }

    [Benchmark(OperationsPerInvoke = MessagesPerOperation)]
    public int Encode()
    {
        int written = 0;
        for (int i = 0; i < MessagesPerOperation; i++)
        {
            FrameEncoder.EncodingMode mode = _encoder.Mode;
            byte[] output = ArrayPool<byte>.Shared.Rent(_encoder.GetMaxEncodedLength(_packet.Length, mode));
            written += _encoder.Encode(_packet, output, mode);
            ArrayPool<byte>.Shared.Return(output);
        }

        return written;
    }

    [GlobalCleanup]
    public void Cleanup() => _macProcessor.Dispose();
}
