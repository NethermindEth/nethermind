// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.IO;
using System.Linq;
using DotNetty.Buffers;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Snappier;

namespace Nethermind.Network.Test.Rlpx;

public class SnappyTests
{
    private static readonly ILogger Logger = LimboLogs.Instance.GetClassLogger<SnappyTests>();
    private readonly string _uncompressedTestFileName = Path.Combine(TestContext.CurrentContext.WorkDirectory, "Rlpx", "block.rlp");

    public class ZeroSnappyEncoderForTest : ZeroSnappyEncoder
    {
        public ZeroSnappyEncoderForTest()
            : base(LimboLogs.Instance)
        {
        }

        public void TestEncode(IByteBuffer input, IByteBuffer output) => Encode(null, input, output);
    }

    [Test]
    public void Can_load_block_rlp_test_file()
    {
        byte[] bytes = File.ReadAllBytes(_uncompressedTestFileName);
        Assert.That(bytes.Length, Is.GreaterThan(2.9 * MemorySizes.MiB));
    }

    [Test]
    public void Can_load_compressed_test_file([Values("block.go.snappy", "block.py.snappy")] string compressedFileName)
    {
        byte[] bytes = Bytes.FromHexString(File.ReadAllText(Path.Combine(TestContext.CurrentContext.WorkDirectory, "Rlpx", compressedFileName)));
        Assert.That(bytes.Length, Is.GreaterThan(70 * MemorySizes.KiB));
    }

    [Test]
    public void Can_decompress_compressed_file([Values("block.go.snappy", "block.py.snappy")] string compressedFileName)
    {
        byte[] expectedUncompressed = Bytes.FromHexString(File.ReadAllText(_uncompressedTestFileName));
        byte[] compressed = Bytes.FromHexString(File.ReadAllText(Path.Combine(TestContext.CurrentContext.WorkDirectory, "Rlpx", compressedFileName)));

        Assert.That(SnappyDecoder.TryGetUncompressedLength(compressed, out int uncompressedLength, Logger), Is.True);
        ArrayBufferWriter<byte> output = new(uncompressedLength);
        SnappyDecoder.Decompress(compressed, output, Logger);

        Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(expectedUncompressed));
    }

    [Test]
    [Ignore("Needs further investigation. For now ignoring as it would be requiring too much time.")]
    public void Uses_same_compression_as_py_zero_or_go()
    {
        string rlpxDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "Rlpx");
        byte[] bytesPy = Bytes.FromHexString(File.ReadAllText(Path.Combine(rlpxDir, "block.py.snappy")));
        byte[] bytesGo = Bytes.FromHexString(File.ReadAllText(Path.Combine(rlpxDir, "block.go.snappy")));
        byte[] bytesUncompressed = Bytes.FromHexString(File.ReadAllText(_uncompressedTestFileName));

        byte[] compressed = Compress(Bytes.Concat(1, bytesUncompressed));
        bool oneOfTwoMatches = Bytes.AreEqual(bytesGo, compressed) || Bytes.AreEqual(bytesPy, compressed);
        Assert.That(oneOfTwoMatches, Is.True);
    }

    [Test]
    public void Roundtrip_zero()
    {
        byte[] expectedUncompressed = Bytes.FromHexString(File.ReadAllText(_uncompressedTestFileName));
        byte[] compressed = Compress(Bytes.Concat(1, expectedUncompressed));
        byte[] uncompressedResult = Snappy.DecompressToArray(compressed.Skip(1).ToArray());
        Assert.That(uncompressedResult, Is.EqualTo(expectedUncompressed));
    }

    /// <summary>
    /// Verifies that Encode does not leak an intermediate pooled IByteBuffer.
    /// Before the fix, ReadBytes(n) allocated a new pooled buffer that was written
    /// to output but never released, leaking one buffer per outbound P2P message.
    /// </summary>
    [Test]
    public void Encode_does_not_leak_pooled_buffers()
    {
        using PooledBufferLeakDetector detector = new();
        ZeroSnappyEncoderForTest encoder = new();

        // RLP-encoded packet type (0x01) followed by an RLP-encoded body
        byte[] packetType = Rlp.Encode(1);
        byte[] body = Rlp.Encode(new byte[100]);
        byte[] payload = Bytes.Concat(packetType, body);
        using DisposableByteBuffer input = detector.Allocator.Buffer().AsDisposable();
        using DisposableByteBuffer output = detector.Allocator.Buffer().AsDisposable();

        input.WriteBytes(payload);

        encoder.TestEncode(input, output);
    }

    private static byte[] Compress(byte[] packet)
    {
        byte[] compressed = new byte[Snappy.GetMaxCompressedLength(packet.Length)];
        return compressed[..FrameEncoder.Compress(packet, compressed, Logger)];
    }
}
