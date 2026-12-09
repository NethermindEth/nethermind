// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.IO.Compression;
using CommunityToolkit.HighPerformance;
using Microsoft.IO;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Resettables;
using Nethermind.EraE.Exceptions;
using Snappier;
using EraException = Nethermind.Era1.Exceptions.EraException;
using Entry = Nethermind.Era1.Entry;
using EraWriter = Nethermind.EraE.Archive.EraWriter;

namespace Nethermind.EraE.E2Store;

public sealed class E2StoreReader : IDisposable
{
    private const int EntryHeaderSize = 8;
    private const int IndexFieldSize = 8; // sizeof(long) — each ComponentIndex field is a little-endian int64
    private const int AccumulatorRootSize = 32; // Bytes32 hash
    private const int MinComponentCount = 3; // post-merge: header, body, receipts
    private const int MaxComponentCount = 5; // future: transition with both TD and proof
    private const int ValueSizeLimit = 50 * MemorySizes.MiB;

    private readonly SafeFileHandle _file;
    private readonly long _fileLength;

    private ulong _startBlock;
    private ulong _blockCount;
    private int _componentCount;
    private int _slimReceiptsComponent = -1;
    private int _totalDifficultyComponent = -1;
    private long _accumulatorRootOffset = -1;
    private bool _indexLoaded;
    private long _componentIndexTlvStart; // absolute position of ComponentIndex entry header

    public E2StoreReader(string filePath)
    {
        _file = File.OpenHandle(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        _fileLength = RandomAccess.GetLength(_file);
    }

    public ulong First
    {
        get
        {
            EnsureIndexLoaded();
            return _startBlock;
        }
    }

    public ulong LastBlock => First + _blockCount - 1;

    public ulong BlockCount
    {
        get
        {
            EnsureIndexLoaded();
            return _blockCount;
        }
    }

    public bool HasTotalDifficulty
    {
        get
        {
            EnsureIndexLoaded();
            return _totalDifficultyComponent >= 0;
        }
    }

    public long HeaderOffset(ulong blockNumber) => ComponentOffset(blockNumber, 0);

    public long BodyOffset(ulong blockNumber) => ComponentOffset(blockNumber, 1);

    public long SlimReceiptsOffset(ulong blockNumber)
    {
        EnsureIndexLoaded();
        if (_slimReceiptsComponent < 0)
            throw new EraException("This EraE file does not contain CompressedSlimReceipts entries.");
        return ComponentOffset(blockNumber, _slimReceiptsComponent);
    }

    public long TotalDifficultyOffset(ulong blockNumber)
    {
        EnsureIndexLoaded();
        if (_totalDifficultyComponent < 0)
            throw new EraException("This EraE file does not contain TotalDifficulty entries (post-merge epoch).");
        return ComponentOffset(blockNumber, _totalDifficultyComponent);
    }

    public long AccumulatorRootOffset
    {
        get
        {
            EnsureIndexLoaded();
            return _accumulatorRootOffset;
        }
    }

    public long ReadEntryAndDecode<T>(long position, Func<Memory<byte>, T> decoder, ushort expectedType, out T value)
    {
        Entry entry = ReadEntry(position, expectedType);
        int length = (int)entry.Length;
        using ArrayPoolListRef<byte> buffer = new(length, length);
        ReadExactly(position + EntryHeaderSize, buffer.AsSpan());
        value = decoder(buffer.AsMemory());
        return (long)entry.Length + EntryHeaderSize;
    }

    public async Task<(T, long)> ReadSnappyCompressedEntryAndDecode<T>(
        long position, Func<Memory<byte>, T> decoder, ushort expectedType, CancellationToken token = default)
    {
        Entry entry = ReadEntry(position, expectedType);
        T value = await ReadEntryValueAsSnappy(position + EntryHeaderSize, entry.Length, decoder, token);
        return (value, (long)entry.Length + EntryHeaderSize);
    }

    private Entry ReadEntry(long position, ushort? expectedType)
    {
        if (position < 0 || position > _fileLength - EntryHeaderSize)
            throw new EraFormatException($"Entry header at position {position} extends past the end of the file ({_fileLength} bytes).");

        Span<byte> header = stackalloc byte[EntryHeaderSize];
        ReadExactly(position, header);
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(header);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header[2..]);
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(header[6..]);

        Entry entry = new(type, length);
        if (expectedType.HasValue && entry.Type != expectedType)
            throw new EraException($"Expected entry type 0x{expectedType:X4} but got 0x{entry.Type:X4} at position {position}.");
        // An entry spans [position, position + EntryHeaderSize + Length); the header itself counts towards the file length.
        if (entry.Length > (ulong)(_fileLength - position - EntryHeaderSize))
            throw new EraFormatException($"Entry length {entry.Length} at position {position} exceeds file length {_fileLength}.");
        if (entry.Length > ValueSizeLimit)
            throw new EraException($"Entry size {entry.Length} exceeds limit {ValueSizeLimit}.");
        if (reserved != 0)
            throw new EraFormatException($"Reserved header bytes are non-zero at position {position}.");
        return entry;
    }

    public ValueHash256 CalculateChecksum() =>
        Era1.E2StoreReader.ComputeChecksum(_file, _fileLength);

    public void Dispose() => _file.Dispose();

    private void EnsureIndexLoaded()
    {
        if (_indexLoaded) return;

        // ComponentIndex is the last entry in the file.
        // Layout of ComponentIndex data:
        //   starting_number  (8 bytes)
        //   [comp offsets]   (blockCount * componentCount * 8 bytes)
        //   component_count  (8 bytes)
        //   block_count      (8 bytes)

        // Minimum viable file: entry header + starting_number + component_count + block_count
        if (_fileLength < EntryHeaderSize + IndexFieldSize * 3)
            throw new EraFormatException($"File too small ({_fileLength} bytes) to contain a valid ComponentIndex.");

        // Read block_count from the last 8 bytes of file
        _blockCount = ReadUInt64(_fileLength - IndexFieldSize);
        if (_blockCount == 0 || _blockCount > EraWriter.MaxEraSize)
            throw new EraFormatException($"Invalid block count {_blockCount} in EraE ComponentIndex.");

        // Read component_count from the 8 bytes before block_count
        _componentCount = (int)ReadInt64(_fileLength - IndexFieldSize * 2);
        if (_componentCount < MinComponentCount || _componentCount > MaxComponentCount)
            throw new EraFormatException($"Invalid component count {_componentCount} in EraE ComponentIndex.");

        // Total data length = starting_number + offsets + component_count + block_count
        long indexDataLength = IndexFieldSize + (long)_blockCount * _componentCount * IndexFieldSize + IndexFieldSize + IndexFieldSize;

        // Verify entry type
        long indexEntryStart = _fileLength - EntryHeaderSize - indexDataLength;
        _ = ReadEntry(indexEntryStart, EntryTypes.ComponentIndex);

        _componentIndexTlvStart = indexEntryStart;

        // starting_number is int64 on disk; validate >= 0 so a malformed file fails parsing with
        // EraFormatException instead of reinterpreting the high bit as a huge ulong and only
        // surfacing later as a misleading ArgumentOutOfRangeException in ComponentOffset.
        long startBlock = ReadInt64(indexEntryStart + EntryHeaderSize);
        if (startBlock < 0)
            throw new EraFormatException($"Invalid starting block number {startBlock} in EraE ComponentIndex.");
        _startBlock = (ulong)startBlock;

        // The index lists the header and the body, then whichever of the optional receipts, total difficulty and
        // proof the file holds, so a component count alone does not tell them apart. Identify each by the entry
        // type it points at for the first block.
        for (int componentIdx = 2; componentIdx < _componentCount; componentIdx++)
        {
            ushort type = ReadEntry(ReadComponentOffset(0, componentIdx), null).Type;
            if (type == EntryTypes.CompressedSlimReceipts)
                _slimReceiptsComponent = componentIdx;
            else if (type == EntryTypes.TotalDifficulty)
                _totalDifficultyComponent = componentIdx;
        }

        // The AccumulatorRoot entry is optional, even in a file with total difficulty.
        if (_totalDifficultyComponent >= 0)
            _accumulatorRootOffset = FindAccumulatorRoot();

        _indexLoaded = true;
    }

    /// <summary>The position of the AccumulatorRoot entry, or -1 when the file has none.</summary>
    private long FindAccumulatorRoot()
    {
        // Unindexed entries may sit between the indexed components and the optional AccumulatorRoot, which is the
        // last entry before ComponentIndex. Start at the end of the last indexed entry and walk entry by entry.
        long lastBlockIdx = (long)_blockCount - 1;
        long position = 0;
        for (int componentIdx = 0; componentIdx < _componentCount; componentIdx++)
            position = Math.Max(position, ReadComponentOffset(lastBlockIdx, componentIdx));
        position += EntryHeaderSize + (long)ReadEntry(position, null).Length;

        long accumulatorRoot = -1;
        Span<byte> header = stackalloc byte[EntryHeaderSize];
        while (position < _componentIndexTlvStart)
        {
            // Read only the header: an unindexed entry is skipped, so its size limit does not apply.
            if (position > _componentIndexTlvStart - EntryHeaderSize)
                throw new EraFormatException($"Entry header at position {position} overlaps the ComponentIndex at {_componentIndexTlvStart}.");
            ReadExactly(position, header);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(header);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header[2..]);
            if (BinaryPrimitives.ReadUInt16LittleEndian(header[6..]) != 0)
                throw new EraFormatException($"Reserved header bytes are non-zero at position {position}.");

            long next = position + EntryHeaderSize + length;
            accumulatorRoot = type == EntryTypes.AccumulatorRoot && length == AccumulatorRootSize && next == _componentIndexTlvStart
                ? position
                : -1;
            position = next;
        }

        if (position != _componentIndexTlvStart)
            throw new EraFormatException($"Entries before the ComponentIndex end at {position}, not at {_componentIndexTlvStart}.");
        return accumulatorRoot;
    }

    private long ComponentOffset(ulong blockNumber, int componentIdx)
    {
        EnsureIndexLoaded();

        if (blockNumber < _startBlock || blockNumber >= _startBlock + _blockCount)
            throw new ArgumentOutOfRangeException(nameof(blockNumber), $"Block {blockNumber} is outside range [{_startBlock}, {_startBlock + _blockCount - 1}].");
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(componentIdx, _componentCount);

        return ReadComponentOffset((long)(blockNumber - _startBlock), componentIdx);
    }

    private long ReadComponentOffset(long blockIdx, int componentIdx)
    {
        // Offset table starts at: indexEntryStart + EntryHeaderSize + IndexFieldSize (starting_number)
        long offsetFieldPos = _componentIndexTlvStart + EntryHeaderSize + IndexFieldSize
            + blockIdx * _componentCount * IndexFieldSize
            + componentIdx * IndexFieldSize;

        long relativeOffset = ReadInt64(offsetFieldPos);
        // Offset is relative to the ComponentIndex TLV start (entry header included)
        return _componentIndexTlvStart + relativeOffset;
    }

    private async Task<T> ReadEntryValueAsSnappy<T>(long offset, ulong length, Func<Memory<byte>, T> decoder, CancellationToken cancellation = default)
    {
        using ArrayPoolList<byte> inputBuffer = new((int)length, (int)length);
        ReadExactly(offset, inputBuffer.AsSpan());
        Stream inputStream = inputBuffer.AsMemory().AsStream();

        await using SnappyStream decompressor = new(inputStream, CompressionMode.Decompress, true);
        await using RecyclableMemoryStream stream = RecyclableStream.GetStream(nameof(E2StoreReader));
        await decompressor.CopyToAsync(stream, cancellation);

        if (!stream.TryGetBuffer(out ArraySegment<byte> segment))
            throw new InvalidDataException("Unable to get buffer from memory stream.");

        return decoder(segment);
    }

    private long ReadInt64(long position)
    {
        Span<byte> buff = stackalloc byte[8];
        ReadExactly(position, buff);
        return BinaryPrimitives.ReadInt64LittleEndian(buff);
    }

    private ulong ReadUInt64(long position)
    {
        Span<byte> buff = stackalloc byte[8];
        ReadExactly(position, buff);
        return BinaryPrimitives.ReadUInt64LittleEndian(buff);
    }

    // RandomAccess.Read may return fewer bytes than requested, so a truncated file has to be rejected
    // here rather than decoded from a partially filled (and possibly pooled, non-zeroed) buffer.
    private void ReadExactly(long offset, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = RandomAccess.Read(_file, destination[totalRead..], offset + totalRead);
            if (read <= 0) break;
            totalRead += read;
        }

        if (totalRead != destination.Length)
            throw new EraFormatException($"Unexpected end of file: expected {destination.Length} bytes at offset {offset}, but got {totalRead}.");
    }
}
