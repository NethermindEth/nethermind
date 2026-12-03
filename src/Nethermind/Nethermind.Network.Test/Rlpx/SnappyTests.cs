// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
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
    [TestCaseSource(nameof(MalformedSnappyPayloads))]
    public void When_malformed_snappy_data_then_throw_corrupted_frame(byte[] msg) =>
        Assert.That(() => SnappyDecoder.TryGetUncompressedLength(msg, out _, Logger), Throws.TypeOf<InvalidFrameException>());

    private static IEnumerable<TestCaseData> MalformedSnappyPayloads()
    {
        yield return new TestCaseData(new byte[] { 0x80 }).SetName("Invalid_length_varint");
        yield return new TestCaseData(new byte[] { 0x01 }).SetName("Missing_literal_data");
        yield return new TestCaseData(new byte[] { 0x01, 0x04, 0x41, 0x42 }).SetName("Literal_exceeds_declared_length");
        yield return new TestCaseData(new byte[] { 0x01, 0x00, 0x41, 0x01 }).SetName("Incomplete_tag_after_declared_length");
        yield return new TestCaseData(new byte[] { 0x00, 0x00 }).SetName("Suffix_after_zero_length_block");
        yield return new TestCaseData(new byte[] { 0x80, 0x80, 0x80, 0x08 }).SetName("Declared_length_cannot_be_represented_by_payload");
        // A frame sized exactly to its packet type prefix leaves no content bytes at all.
        yield return new TestCaseData(Array.Empty<byte>()).SetName("Empty_payload");
        foreach ((string hex, string name) in new (string, string)[]
        {
            ("0b00a51d01", "Copy1_overruns_declared_length_by_one"),
            ("4000a5fe0100", "Copy2_overruns_declared_length_by_one"),
            ("4000a5ff01000000", "Copy4_overruns_declared_length_by_one"),
            ("0c00a51d", "Copy1_missing_offset"),
            ("4100a5fe", "Copy2_missing_offset"),
            ("4100a5fe01", "Copy2_truncated_offset"),
            ("4100a5ff", "Copy4_missing_offset"),
            ("4100a5ff01", "Copy4_one_offset_byte"),
            ("4100a5ff0100", "Copy4_two_offset_bytes"),
            ("4100a5ff010000", "Copy4_three_offset_bytes"),
            ("0c00a51d00", "Copy1_zero_offset"),
            ("4100a5fe0200", "Copy2_offset_exceeds_history"),
            ("4100a5ffffffffff", "Copy4_offset_exceeds_history"),
            ("01f0", "Literal_missing_one_byte_length"),
            ("01f4ff", "Literal_truncated_two_byte_length"),
            ("01f8ffff", "Literal_truncated_three_byte_length"),
            ("01fcffffff", "Literal_truncated_four_byte_length"),
            ("01fcffffff7f", "Literal_length_overflows_signed_int"),
            ("01fcffffffff", "Literal_length_plus_one_overflows_uint")
        })
        {
            yield return new TestCaseData(Convert.FromHexString(hex)).SetName(name);
        }
    }

    [TestCase("81808008", TestName = "Declared_length_exceeds_limit")]
    [TestCase("ffffffff0f", TestName = "Declared_length_overflows_int")]
    public void When_message_exceeds_max_size_then_report_it_without_throwing(string hex) =>
        Assert.That(SnappyDecoder.TryGetUncompressedLength(Convert.FromHexString(hex), out _, Logger), Is.False);

    [Test]
    public void Snappy_accepts_declared_length_at_limit([Values(-1, 0)] int delta)
    {
        byte[] payload = new byte[SnappyParameters.MaxSnappyLength + delta];
        payload.AsSpan().Fill(0xa5);

        AssertRawSnappyBlock(Snappy.CompressToArray(payload), payload.Length, valid: true);
    }

    [Test]
    public void Truncated_snappy_blocks_are_rejected([Values(17, 128, 1024, 65537)] int length)
    {
        byte[] payload = new byte[length];
        Random random = new(13592);
        random.NextBytes(payload);
        byte[] compressed = Snappy.CompressToArray(payload);

        for (int i = 0; i < 32; i++)
        {
            int truncatedLength = i == 0 ? 0 : i == 1 ? compressed.Length - 1 : random.Next(compressed.Length);
            // The bytes after the cut stay in the array, but must never complete the truncated block.
            Assert.That(() => SnappyDecoder.TryGetUncompressedLength(compressed.AsMemory(0, truncatedLength), out _, Logger),
                Throws.TypeOf<InvalidFrameException>(), $"cut {truncatedLength}");
        }
    }

    [TestCase("0c00a51d01", 12)]
    [TestCase("4100a5fe0100", 65)]
    [TestCase("4100a5ff01000000", 65)]
    public void Snappy_maximum_length_copy_tags_support_overlapping_offset_one(string hex, int length)
        => AssertRawSnappyBlock(Convert.FromHexString(hex), length, valid: true);

    [Test]
    public void Snappy_overlapping_copies_end_at_output_limit_or_overrun_by_one([Values] bool overrun)
    {
        const int length = SnappyParameters.MaxSnappyLength;
        int fullCopies = (length - 1) / 64;
        byte[] encoded = new byte[6 + (fullCopies + 1) * 3];
        // Raw Snappy: 16 MiB varint, one literal, then offset-one COPY_2 commands.
        new byte[] { 0x80, 0x80, 0x80, 0x08, 0x00, 0xa5 }.CopyTo(encoded, 0);
        for (int offset = 6; offset < encoded.Length; offset += 3)
        {
            encoded[offset] = 0xfe;
            encoded[offset + 1] = 1;
        }
        if (!overrun) encoded[^3] = 0xfa; // Final copy is 63 bytes, completing exactly 16 MiB.
        AssertRawSnappyBlock(encoded, length, valid: !overrun);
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

    private static void AssertRawSnappyBlock(byte[] encoded, int length, bool valid)
    {
        if (!valid)
        {
            Assert.That(() => SnappyDecoder.TryGetUncompressedLength(encoded, out _, Logger), Throws.TypeOf<InvalidFrameException>());
            return;
        }

        Assert.That(SnappyDecoder.TryGetUncompressedLength(encoded, out int uncompressedLength, Logger), Is.True);
        ArrayBufferWriter<byte> output = new(uncompressedLength);
        SnappyDecoder.Decompress(encoded, output, Logger);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(uncompressedLength, Is.EqualTo(length));
            Assert.That(output.WrittenCount, Is.EqualTo(length));
            Assert.That(output.WrittenSpan.IndexOfAnyExcept((byte)0xa5), Is.EqualTo(-1));
        }
    }

    private static byte[] Compress(byte[] packet)
    {
        byte[] compressed = new byte[Snappy.GetMaxCompressedLength(packet.Length)];
        return compressed[..FrameEncoder.Compress(packet, compressed, Logger)];
    }
}
