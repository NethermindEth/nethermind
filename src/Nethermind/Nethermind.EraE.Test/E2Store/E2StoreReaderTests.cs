// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Core.Test.IO;
using Nethermind.EraE.Exceptions;
using EraException = Nethermind.Era1.Exceptions.EraException;
using EraReader = Nethermind.EraE.Archive.EraReader;
using NUnit.Framework;
using E2StoreReader = Nethermind.EraE.E2Store.E2StoreReader;
using EntryTypes = Nethermind.EraE.E2Store.EntryTypes;

namespace Nethermind.EraE.Test.E2Store;

internal class E2StoreReaderTests
{
    private const int EntryHeaderSize = 8;

    [Test]
    public void ReadEntryAndDecode_WithCompleteEntry_DecodesPayload()
    {
        byte[] payload = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
        using TempPath tmpFile = WriteEntry(EntryTypes.AccumulatorRoot, payload, 0);

        using E2StoreReader sut = new(tmpFile.Path);
        long nextPosition = sut.ReadEntryAndDecode(
            0, static buffer => buffer.ToArray(), EntryTypes.AccumulatorRoot, out byte[] value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo(payload));
            Assert.That(nextPosition, Is.EqualTo(EntryHeaderSize + payload.Length));
        }
    }

    [Test]
    public void ReadEntryAndDecode_WhenPayloadTruncated_ThrowsEraFormatException([Values(1, 4, 8)] int missingBytes)
    {
        byte[] payload = new byte[32];
        using TempPath tmpFile = WriteEntry(EntryTypes.AccumulatorRoot, payload, missingBytes);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(
            () => sut.ReadEntryAndDecode(0, static buffer => buffer.ToArray(), EntryTypes.AccumulatorRoot, out _),
            Throws.TypeOf<EraFormatException>());
    }

    [Test]
    public void ReadEntryAndDecode_WhenPayloadTruncatedAfterOpening_ThrowsBeforeDecoding([Values(1, 4, 8)] int missingBytes)
    {
        byte[] payload = new byte[32];
        using TempPath tmpFile = WriteEntry(EntryTypes.AccumulatorRoot, payload, 0);
        using E2StoreReader sut = new(tmpFile.Path);

        using (FileStream file = new(tmpFile.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            file.SetLength(EntryHeaderSize + payload.Length - missingBytes);
        }

        bool decoderInvoked = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                () => sut.ReadEntryAndDecode(0, buffer =>
                {
                    decoderInvoked = true;
                    return buffer.ToArray();
                }, EntryTypes.AccumulatorRoot, out _),
                Throws.TypeOf<EraFormatException>());
            Assert.That(decoderInvoked, Is.False);
        }
    }

    [Test]
    public void ReadEntryAndDecode_WhenHeaderTruncated_ThrowsEraFormatException()
    {
        using TempPath tmpFile = WriteEntry(EntryTypes.AccumulatorRoot, [], 1);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(
            () => sut.ReadEntryAndDecode(0, static buffer => buffer.ToArray(), EntryTypes.AccumulatorRoot, out _),
            Throws.TypeOf<EraFormatException>());
    }

    [Test]
    public void ReadEntryAndDecode_WhenEntryHeaderPastEndOfFile_ThrowsEraFormatException()
    {
        using TempPath tmpFile = WriteEntry(EntryTypes.AccumulatorRoot, [0x01], 0);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(
            () => sut.ReadEntryAndDecode(1024, static buffer => buffer.ToArray(), EntryTypes.AccumulatorRoot, out _),
            Throws.TypeOf<EraFormatException>());
    }

    [Test]
    public void ReadSnappyCompressedEntryAndDecode_WhenPayloadTruncated_ThrowsEraFormatException([Values(1, 8)] int missingBytes)
    {
        byte[] payload = new byte[64];
        using TempPath tmpFile = WriteEntry(EntryTypes.CompressedHeader, payload, missingBytes);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(
            async () =>
            {
                await sut.ReadSnappyCompressedEntryAndDecode(
                    0, static buffer => buffer.Length, EntryTypes.CompressedHeader);
            },
            Throws.TypeOf<EraFormatException>());
    }

    [TestCase(new[] { EntryTypes.CompressedSlimReceipts, EntryTypes.TotalDifficulty }, 2, 3, false)]
    [TestCase(new[] { EntryTypes.CompressedSlimReceipts, EntryTypes.TotalDifficulty }, 2, 3, true)]
    [TestCase(new[] { EntryTypes.CompressedSlimReceipts, EntryTypes.Proof }, 2, -1, false)]
    [TestCase(new[] { EntryTypes.CompressedSlimReceipts, EntryTypes.TotalDifficulty, EntryTypes.Proof }, 2, 3, false)]
    [TestCase(new[] { EntryTypes.TotalDifficulty }, -1, 2, false)]
    [TestCase(new[] { EntryTypes.TotalDifficulty }, -1, 2, true)]
    public void ComponentOffsets_FollowEntryTypes(ushort[] optionalTypes, int receiptsComponent, int tdComponent, bool withAccumulator)
    {
        ushort[] types = [EntryTypes.CompressedHeader, EntryTypes.CompressedBody, .. optionalTypes];
        using TempPath tmpFile = WriteSingleBlockFile(types, withAccumulator, out long[] positions, out long accumulatorPosition);

        using E2StoreReader sut = new(tmpFile.Path);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sut.HeaderOffset(0), Is.EqualTo(positions[0]));
            Assert.That(sut.BodyOffset(0), Is.EqualTo(positions[1]));
            Assert.That(sut.HasTotalDifficulty, Is.EqualTo(tdComponent >= 0));
            if (receiptsComponent >= 0)
                Assert.That(sut.SlimReceiptsOffset(0), Is.EqualTo(positions[receiptsComponent]));
            else
                Assert.That(() => sut.SlimReceiptsOffset(0), Throws.TypeOf<EraException>());
            if (tdComponent >= 0)
                Assert.That(sut.TotalDifficultyOffset(0), Is.EqualTo(positions[tdComponent]));
            // Total difficulty alone does not imply an accumulator.
            Assert.That(sut.AccumulatorRootOffset, Is.EqualTo(tdComponent >= 0 && withAccumulator ? accumulatorPosition : -1));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AccumulatorRootOffset_SkipsUnindexedEntries(bool withAccumulator)
    {
        // The unindexed entry ends with bytes that read as an AccumulatorRoot entry 40 bytes before the next entry.
        byte[] extension = new byte[EntryHeaderSize + EntryHeaderSize + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(extension.AsSpan(EntryHeaderSize), EntryTypes.AccumulatorRoot);
        BinaryPrimitives.WriteUInt32LittleEndian(extension.AsSpan(EntryHeaderSize + 2), 32);
        ushort[] types = [EntryTypes.CompressedHeader, EntryTypes.CompressedBody, EntryTypes.TotalDifficulty];
        using TempPath tmpFile = WriteSingleBlockFile(types, withAccumulator, out _, out long accumulatorPosition, extension);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(sut.AccumulatorRootOffset, Is.EqualTo(withAccumulator ? accumulatorPosition : -1));
    }

    [Test]
    public void AccumulatorRootOffset_WithAccumulatorTypeOfOtherLength_IsMinusOne()
    {
        ushort[] types = [EntryTypes.CompressedHeader, EntryTypes.CompressedBody, EntryTypes.TotalDifficulty];
        using TempPath tmpFile = WriteSingleBlockFile(
            types, false, out _, out _, new byte[31], EntryTypes.AccumulatorRoot);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(sut.AccumulatorRootOffset, Is.EqualTo(-1));
    }

    [TestCase(2, 100u, (ushort)0, "Entries before the ComponentIndex end at 143, not at 47.")]
    [TestCase(2, 0u, (ushort)0, "Entry header at position 43 overlaps the ComponentIndex at 47.")]
    [TestCase(6, 4u, (ushort)1, "Reserved header bytes are non-zero at position 35.")]
    public void First_WithMalformedUnindexedEntry_ThrowsEraFormatException(
        int fieldOffset, uint length, ushort reserved, string message)
    {
        ushort[] types = [EntryTypes.CompressedHeader, EntryTypes.CompressedBody, EntryTypes.TotalDifficulty];
        using TempPath tmpFile = WriteSingleBlockFile(types, false, out long[] positions, out _, new byte[4]);

        // The unindexed entry follows the last indexed entry, whose payload is one byte.
        long extensionPosition = positions[^1] + EntryHeaderSize + 1;
        byte[] bytes = File.ReadAllBytes(tmpFile.Path);
        Span<byte> field = bytes.AsSpan((int)extensionPosition + fieldOffset);
        if (fieldOffset == 2)
            BinaryPrimitives.WriteUInt32LittleEndian(field, length);
        else
            BinaryPrimitives.WriteUInt16LittleEndian(field, reserved);
        File.WriteAllBytes(tmpFile.Path, bytes);

        using E2StoreReader sut = new(tmpFile.Path);
        Assert.That(() => sut.First, Throws.TypeOf<EraFormatException>().With.Message.EqualTo(message));
    }

    [Test]
    public void ReadAccumulatorRoot_WithTotalDifficultyAndNoAccumulator_SaysTheFileHasTotalDifficulty()
    {
        ushort[] types = [EntryTypes.CompressedHeader, EntryTypes.CompressedBody, EntryTypes.TotalDifficulty];
        using TempPath tmpFile = WriteSingleBlockFile(types, false, out _, out _);

        using EraReader sut = new(new E2StoreReader(tmpFile.Path));
        Assert.That(
            () => sut.ReadAccumulatorRoot(),
            Throws.TypeOf<EraException>().With.Message.EqualTo(
                "This EraE file has TotalDifficulty entries but no AccumulatorRoot."));
    }

    private static TempPath WriteSingleBlockFile(
        ushort[] types, bool withAccumulator, out long[] positions, out long accumulatorPosition,
        byte[]? extension = null, ushort extensionType = 0x1234)
    {
        using MemoryStream stream = new();
        WriteRawEntry(stream, EntryTypes.Version, []);
        positions = new long[types.Length];
        for (int i = 0; i < types.Length; i++)
        {
            positions[i] = stream.Position;
            WriteRawEntry(stream, types[i], [0x00]);
        }

        if (extension is not null)
            WriteRawEntry(stream, extensionType, extension);

        accumulatorPosition = -1;
        if (withAccumulator)
        {
            accumulatorPosition = stream.Position;
            WriteRawEntry(stream, EntryTypes.AccumulatorRoot, new byte[32]);
        }

        long indexStart = stream.Position;
        byte[] index = new byte[8 * (types.Length + 3)];
        for (int i = 0; i < types.Length; i++)
            BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(8 * (i + 1)), positions[i] - indexStart);
        BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(index.Length - 16), types.Length);
        BinaryPrimitives.WriteInt64LittleEndian(index.AsSpan(index.Length - 8), 1);
        WriteRawEntry(stream, EntryTypes.ComponentIndex, index);

        TempPath tmpFile = TempPath.GetTempFile();
        File.WriteAllBytes(tmpFile.Path, stream.ToArray());
        return tmpFile;
    }

    private static void WriteRawEntry(Stream stream, ushort type, byte[] payload)
    {
        byte[] header = new byte[EntryHeaderSize];
        BinaryPrimitives.WriteUInt16LittleEndian(header, type);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(2), (uint)payload.Length);
        stream.Write(header);
        stream.Write(payload);
    }

    private static TempPath WriteEntry(ushort type, byte[] payload, int missingBytes)
    {
        TempPath tmpFile = TempPath.GetTempFile();
        byte[] entry = new byte[EntryHeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(entry, type);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(2), (uint)payload.Length);
        payload.CopyTo(entry, EntryHeaderSize);
        File.WriteAllBytes(tmpFile.Path, entry[..^missingBytes]);
        return tmpFile;
    }
}
