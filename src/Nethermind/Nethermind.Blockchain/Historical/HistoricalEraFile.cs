// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>One era file: a magic, an offset for each of its slots, then the blobs in the order they were written.</summary>
/// <remarks>
/// <para>
/// A blob is a codec byte, the stored and the payload length as little-endian u32, the block hash and the stored
/// payload. An offset is a little-endian u64, zero for an empty slot.
/// </para>
/// <para>
/// An offset is written only after its blob is synced, so a power loss never leaves one that points at a torn blob. Until
/// then the offset is in memory only. A blob is never overwritten once committed, so reads take no lock. Every other member
/// needs <see cref="Lock"/>, except as noted.
/// </para>
/// <para>
/// The handle is leased for each use, so <paramref name="openFiles"/> can close it while the file is idle; the next use
/// opens it again.
/// </para>
/// </remarks>
internal sealed class HistoricalEraFile(string path, OpenFileLimit openFiles) : IDisposable
{
    public const int SlotCount = 8192;

    private const int OffsetLength = sizeof(ulong);
    private const int BlobHeaderLength = sizeof(byte) + 2 * sizeof(uint) + Hash256.Size;
    private const int BlobsStart = OffsetLength + SlotCount * OffsetLength;

    // The last byte is the format version.
    private static ReadOnlySpan<byte> Magic => "NMHIST\0\x01"u8;

    private readonly ConcurrentDictionary<int, long> _unflushedOffsets = new();
    private readonly Lock _openLock = new();
    private SafeFileHandle? _handle;
    private int _leases;
    private int _recentlyUsed;
    private bool _closed;
    private long _blobsEnd;
    private int _count = -1;
    private bool _needsSync;
    private bool _needsDirectorySync;

    public Lock Lock { get; } = new();

    public bool IsDeleted { get; private set; }

    public bool IsEmpty
    {
        get
        {
            LoadWriteState();
            return _count == 0;
        }
    }

    /// <summary>The payload of the slot when it holds the block. Needs no lock.</summary>
    public MemoryManager<byte>? Read(int slot, in ValueHash256 blockHash)
    {
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return null;

        try
        {
            if (!TryReadBlobHeader(handle, slot, out long offset, out BlobHeader header) || header.BlockHash != blockHash || header.PayloadLength == 0) return null;

            long payloadStart = offset + BlobHeaderLength;
            if (payloadStart + header.StoredLength > RandomAccess.GetLength(handle)) throw CorruptBlob(slot);

            PooledBlobMemory payload = new((int)header.PayloadLength);
            if (header.Codec == HistoricalBlobCodec.None)
            {
                ReadExactly(handle, payload.GetSpan(), payloadStart);
                return payload;
            }

            byte[] stored = ArrayPool<byte>.Shared.Rent((int)header.StoredLength);
            ReadExactly(handle, stored.AsSpan(0, (int)header.StoredLength), payloadStart);
            MemoryStream storedStream = new(stored, 0, (int)header.StoredLength);
            using (Stream decompressor = LZ4Stream.Decode(storedStream))
            {
                decompressor.ReadExactly(payload.GetSpan());
            }

            ArrayPool<byte>.Shared.Return(stored);
            return payload;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>The hash of the block that the slot holds. Needs no lock.</summary>
    public bool TryGetBlockHash(int slot, out ValueHash256 blockHash)
    {
        blockHash = default;
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return false;

        try
        {
            bool found = TryReadBlobHeader(handle, slot, out _, out BlobHeader header);
            blockHash = header.BlockHash;
            return found;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>The bytes to store for a payload. Needs no lock, so that a payload is compressed outside it.</summary>
    /// <param name="compressed">Receives the compressed payload, which the result then points into.</param>
    public static ReadOnlySpan<byte> Encode(HistoricalBlobCodec codec, ReadOnlySpan<byte> payload, PooledBufferWriter compressed)
    {
        if (codec == HistoricalBlobCodec.None) return payload;

        LZ4Frame.Encode(payload, compressed, LZ4Level.L00_FAST, 0);
        return compressed.WrittenSpan;
    }

    /// <summary>Writes a blob after the last committed one and makes it the one the slot holds.</summary>
    /// <param name="stored">The payload as <see cref="Encode"/> made it for <paramref name="codec"/>.</param>
    public void AppendBlob(int slot, HistoricalBlobCodec codec, ReadOnlySpan<byte> stored, uint payloadLength, in ValueHash256 blockHash)
    {
        LoadWriteState();
        long offset = _blobsEnd;
        Span<byte> header = stackalloc byte[BlobHeaderLength];
        header[0] = (byte)codec;
        BinaryPrimitives.WriteUInt32LittleEndian(header[1..], checked((uint)stored.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(header[5..], payloadLength);
        blockHash.Bytes.CopyTo(header[9..]);

        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            RandomAccess.Write(handle, header, offset);
            RandomAccess.Write(handle, stored, offset + BlobHeaderLength);
            if (!_unflushedOffsets.ContainsKey(slot) && ReadOffset(handle, slot) == 0) _count++;
        }
        finally
        {
            Release();
        }

        _blobsEnd = offset + BlobHeaderLength + stored.Length;
        _unflushedOffsets[slot] = offset;
        _needsSync = true;
    }

    public void Clear(int firstSlot, int endSlot)
    {
        LoadWriteState();
        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            ClearOffsets(handle, firstSlot, endSlot);
        }
        finally
        {
            Release();
        }
    }

    private void ClearOffsets(SafeFileHandle handle, int firstSlot, int endSlot)
    {
        using ArrayPoolSpan<byte> offsets = new((endSlot - firstSlot) * OffsetLength);
        ReadExactly(handle, offsets, OffsetPosition(firstSlot));
        Span<long> storedOffsets = MemoryMarshal.Cast<byte, long>(offsets);
        int cleared = 0;
        for (int i = 0; i < storedOffsets.Length; i++)
        {
            if (storedOffsets[i] != 0 || _unflushedOffsets.ContainsKey(firstSlot + i)) cleared++;
        }

        storedOffsets.Clear();
        // The count changes only once the offsets are written, so a failed write leaves it right for a retry.
        RandomAccess.Write(handle, offsets, OffsetPosition(firstSlot));
        for (int slot = firstSlot; slot < endSlot; slot++) _unflushedOffsets.TryRemove(slot, out _);
        _count -= cleared;
        _needsSync = true;
    }

    public void Flush()
    {
        if (!_needsSync || IsDeleted) return;

        // A handle opened after the writes still syncs them, as a sync covers the file rather than the handle.
        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            FlushTo(handle);
        }
        finally
        {
            Release();
        }
    }

    private void FlushTo(SafeFileHandle handle)
    {
        RandomAccess.FlushToDisk(handle);
        if (_needsDirectorySync)
        {
            DurableDirectory.Fsync(Path.GetDirectoryName(path)!);
            _needsDirectorySync = false;
        }

        if (!_unflushedOffsets.IsEmpty)
        {
            Span<byte> buffer = stackalloc byte[OffsetLength];
            foreach (KeyValuePair<int, long> entry in _unflushedOffsets)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buffer, entry.Value);
                RandomAccess.Write(handle, buffer, OffsetPosition(entry.Key));
            }

            RandomAccess.FlushToDisk(handle);
            _unflushedOffsets.Clear();
        }

        _needsSync = false;
    }

    /// <remarks>
    /// Reads in flight finish, because the handle closes only when the last lease ends. A failed unlink leaves the file open
    /// and in use, so a later prune can retry it.
    /// </remarks>
    public void DeleteFile()
    {
        File.Delete(path);
        IsDeleted = true;
        Dispose();
    }

    /// <remarks>Needs no lock.</remarks>
    public void Dispose()
    {
        bool hadHandle;
        lock (_openLock)
        {
            _closed = true;
            hadHandle = _handle is not null;
            if (_leases == 0) CloseHandle();
        }

        if (hadHandle) openFiles.Closed(this);
    }

    /// <summary>Takes away the mark that the file was used since the last call.</summary>
    /// <returns>Whether it was used. Needs no lock.</returns>
    public bool TakeRecentUse() => Interlocked.Exchange(ref _recentlyUsed, 0) == 1;

    /// <summary>Closes the handle unless it is in use.</summary>
    /// <returns>Whether the file holds no open handle. Needs no lock.</returns>
    public bool TryCloseIdle()
    {
        lock (_openLock)
        {
            if (_leases > 0) return false;

            CloseHandle();
            return true;
        }
    }

    /// <remarks>Read at the first write rather than when the file is opened, as most files are only read.</remarks>
    private void LoadWriteState()
    {
        if (_count >= 0) return;

        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            LoadWriteState(handle);
        }
        finally
        {
            Release();
        }
    }

    private void LoadWriteState(SafeFileHandle handle)
    {
        // A deleted offset can still be on disk only until this sync. Its blob may be the last one, which is overwritten next.
        RandomAccess.FlushToDisk(handle);

        using ArrayPoolSpan<byte> offsets = new(SlotCount * OffsetLength);
        ReadExactly(handle, offsets, OffsetPosition(0));
        long lastOffset = 0;
        int count = 0;
        foreach (long offset in MemoryMarshal.Cast<byte, long>((ReadOnlySpan<byte>)offsets))
        {
            if (offset == 0) continue;
            count++;
            lastOffset = long.Max(lastOffset, offset);
        }

        _blobsEnd = lastOffset == 0 ? BlobsStart : lastOffset + BlobHeaderLength + ReadBlobHeader(handle, lastOffset).StoredLength;
        _count = count;
    }

    private bool TryReadBlobHeader(SafeFileHandle handle, int slot, out long offset, out BlobHeader header)
    {
        header = default;
        // In memory first: a flush removes the offset from there only after writing it to the file.
        if (!_unflushedOffsets.TryGetValue(slot, out offset)) offset = ReadOffset(handle, slot);
        if (offset == 0) return false;

        header = ReadBlobHeader(handle, offset);
        return true;
    }

    /// <summary>The handle, opened if needed, which stays open until <see cref="Release"/>.</summary>
    /// <returns><see langword="null"/> when there is nothing to read: the file is disposed or, unless <paramref name="create"/>, absent.</returns>
    private SafeFileHandle? Lease(bool create)
    {
        SafeFileHandle handle;
        bool opened = false;
        lock (_openLock)
        {
            if (_closed)
            {
                ObjectDisposedException.ThrowIf(create, this);
                return null;
            }

            if (_handle is null)
            {
                if (!create && !File.Exists(path)) return null;

                _handle = Open();
                opened = true;
            }

            _leases++;
            handle = _handle;
        }

        Volatile.Write(ref _recentlyUsed, 1);
        if (opened) openFiles.Opened(this);
        return handle;
    }

    private void Release()
    {
        lock (_openLock)
        {
            if (--_leases == 0 && _closed) CloseHandle();
        }
    }

    private void CloseHandle()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private SafeFileHandle Open()
    {
        SafeFileHandle handle = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            Initialize(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        return handle;
    }

    private void Initialize(SafeFileHandle handle)
    {
        Span<byte> magic = stackalloc byte[OffsetLength];
        magic.Clear();
        bool hasOffsets = RandomAccess.GetLength(handle) >= BlobsStart;
        if (hasOffsets) ReadExactly(handle, magic, 0);
        if (magic.SequenceEqual(Magic)) return;

        // Without a magic the file was never synced, so it holds nothing that was reported durable.
        if (magic.ContainsAnyExcept((byte)0)) throw new InvalidDataException($"{path} is not a historical era file of a supported version.");

        RandomAccess.SetLength(handle, 0);
        RandomAccess.SetLength(handle, BlobsStart);
        RandomAccess.Write(handle, Magic, 0);
        _needsDirectorySync = true;
    }

    private static long OffsetPosition(int slot) => OffsetLength + (long)slot * OffsetLength;

    private static long ReadOffset(SafeFileHandle handle, int slot)
    {
        Span<byte> buffer = stackalloc byte[OffsetLength];
        ReadExactly(handle, buffer, OffsetPosition(slot));
        return BinaryPrimitives.ReadInt64LittleEndian(buffer);
    }

    private static BlobHeader ReadBlobHeader(SafeFileHandle handle, long offset)
    {
        Span<byte> buffer = stackalloc byte[BlobHeaderLength];
        ReadExactly(handle, buffer, offset);
        return new BlobHeader(
            (HistoricalBlobCodec)buffer[0],
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[1..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[5..]),
            new ValueHash256(buffer[9..]));
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> destination, long position)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(handle, destination, position);
            if (read == 0) throw new EndOfStreamException();
            destination = destination[read..];
            position += read;
        }
    }

    private InvalidDataException CorruptBlob(int slot) => new($"The blob in slot {slot} of {path} runs past the end of the file.");

    private readonly record struct BlobHeader(HistoricalBlobCodec Codec, uint StoredLength, uint PayloadLength, ValueHash256 BlockHash);

    private sealed class PooledBlobMemory(int length) : MemoryManager<byte>
    {
        private byte[]? _array = ArrayPool<byte>.Shared.Rent(length);

        public override Span<byte> GetSpan()
        {
            byte[]? array = Volatile.Read(ref _array);
            ObjectDisposedException.ThrowIf(array is null, this);
            return array.AsSpan(0, length);
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            byte[]? array = Volatile.Read(ref _array);
            ObjectDisposedException.ThrowIf(array is null, this);
            return array.AsMemory(elementIndex).Pin();
        }

        public override void Unpin() { }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _array, null) is { } array) ArrayPool<byte>.Shared.Return(array);
        }
    }
}
