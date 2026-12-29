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
/// A slot holds the last block written for its number. The blob of a block that another one replaced there stays in the file,
/// and <paramref name="reorgLog"/> has its offset until <see cref="KeepOnly"/> settles the number.
/// </para>
/// <para>
/// The handle is leased for each use, so <paramref name="openFiles"/> can close it while the file is idle; the next use
/// opens it again.
/// </para>
/// </remarks>
internal sealed class HistoricalEraFile(string path, ulong firstBlock, OpenFileLimit openFiles, ReorgLog reorgLog) : IDisposable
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
    private Exception? _syncFailure;

    public Lock Lock { get; } = new();

    public bool IsDeleted { get; private set; }

    public bool IsEmpty
    {
        get
        {
            LoadWriteState();
            return _count == 0 && reorgLog.GetLastOffset(firstBlock, EndBlock) == 0;
        }
    }

    private ulong EndBlock => firstBlock + SlotCount;

    /// <summary>The payload of the block at the number of the slot. Needs no lock.</summary>
    public MemoryManager<byte>? Read(int slot, in ValueHash256 blockHash)
    {
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return null;

        try
        {
            if (!TryFindBlob(handle, slot, blockHash, out long offset, out BlobHeader header) || header.PayloadLength == 0) return null;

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

    /// <summary>Whether the file has a blob of the block at the number of the slot, even an empty one. Needs no lock.</summary>
    public bool Contains(int slot, in ValueHash256 blockHash) => TryGetPayloadLength(slot, blockHash, out _);

    /// <summary>As <see cref="Contains"/>, but not for an empty blob, which reads as missing.</summary>
    public bool ContainsPayload(int slot, in ValueHash256 blockHash) => TryGetPayloadLength(slot, blockHash, out uint payloadLength) && payloadLength > 0;

    private bool TryGetPayloadLength(int slot, in ValueHash256 blockHash, out uint payloadLength)
    {
        payloadLength = 0;
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return false;

        try
        {
            bool found = TryFindBlob(handle, slot, blockHash, out _, out BlobHeader header);
            payloadLength = header.PayloadLength;
            return found;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Whether the blob of the block is at the offset, which may be any number. Needs no lock.</summary>
    public bool IsBlobAt(long offset, in ValueHash256 blockHash)
    {
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return false;

        try
        {
            long length = RandomAccess.GetLength(handle);
            if (offset < BlobsStart || offset > length - BlobHeaderLength) return false;

            BlobHeader header = ReadBlobHeader(handle, offset);
            return header.BlockHash == blockHash && offset + BlobHeaderLength + header.StoredLength <= length;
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

    /// <summary>Writes a blob after the last committed one and makes it the one the slot holds, unless the file has it.</summary>
    /// <returns>Whether it wrote the blob.</returns>
    /// <param name="stored">The payload as <see cref="Encode"/> made it for <paramref name="codec"/>.</param>
    public bool AppendBlob(int slot, HistoricalBlobCodec codec, ReadOnlySpan<byte> stored, uint payloadLength, in ValueHash256 blockHash)
    {
        if (ContainsPayload(slot, blockHash)) return false;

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
            long replacedOffset = GetOffset(handle, slot);
            if (replacedOffset == 0)
            {
                _count++;
            }
            else
            {
                // Before the slot changes, so that a lookup always finds the block in one of them.
                ValueHash256 replacedHash = ReadBlobHeader(handle, replacedOffset).BlockHash;
                if (replacedHash != blockHash) reorgLog.Add(firstBlock + (ulong)slot, replacedHash, replacedOffset);
            }
        }
        finally
        {
            Release();
        }

        _blobsEnd = offset + BlobHeaderLength + stored.Length;
        _unflushedOffsets[slot] = offset;
        // An empty blob of the same block.
        reorgLog.Remove(firstBlock + (ulong)slot, blockHash);
        _needsSync = true;
        return true;
    }

    /// <summary>Makes the slot hold the block, and forgets the other blocks at its number.</summary>
    /// <remarks>Does nothing when the file does not have the block, as the others may still be all there is.</remarks>
    public void KeepOnly(int slot, in ValueHash256 blockHash)
    {
        LoadWriteState();
        ulong blockNumber = firstBlock + (ulong)slot;
        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            if (!TryFindBlob(handle, slot, blockHash, out long offset, out _)) return;

            long slotOffset = GetOffset(handle, slot);
            if (slotOffset == 0) _count++;
            if (slotOffset != offset) _unflushedOffsets[slot] = offset;
        }
        finally
        {
            Release();
        }

        reorgLog.RemoveRange(blockNumber, blockNumber + 1);
        _needsSync = true;
    }

    public void Delete(int slot, in ValueHash256 blockHash)
    {
        if (reorgLog.Remove(firstBlock + (ulong)slot, blockHash)) _needsSync = true;
        // Both, as a crash can leave a block in the slot after it was logged as replaced.
        if (Contains(slot, blockHash)) ClearSlots(slot, slot + 1);
    }

    /// <summary>Durably forgets every block at the numbers of the slots.</summary>
    /// <remarks>Synced here, because pruning saves how far it got as soon as this returns.</remarks>
    public void Clear(int firstSlot, int endSlot)
    {
        (ulong from, ulong to) = (firstBlock + (ulong)firstSlot, firstBlock + (ulong)endSlot);
        ClearSlots(firstSlot, endSlot);
        reorgLog.RemoveRange(from, to);
        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            Sync(handle);
        }
        finally
        {
            Release();
        }

        reorgLog.DropRemoved(from, to);
    }

    private void ClearSlots(int firstSlot, int endSlot)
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

    /// <remarks>
    /// The system can drop the writes of a failed sync and report nothing on the next one. So after a failure nothing is
    /// published anymore: a restart forgets the blobs that were not, and they are written again.
    /// </remarks>
    private void Sync(SafeFileHandle handle)
    {
        if (_syncFailure is not null) throw new IOException($"{path} takes no more writes until a restart, as syncing it failed.", _syncFailure);

        try
        {
            RandomAccess.FlushToDisk(handle);
        }
        catch (Exception e)
        {
            _syncFailure = e;
            throw;
        }
    }

    private void FlushTo(SafeFileHandle handle)
    {
        Sync(handle);
        if (_needsDirectorySync)
        {
            DurableDirectory.Fsync(Path.GetDirectoryName(path)!);
            _needsDirectorySync = false;
        }

        reorgLog.LogAdded(firstBlock, EndBlock);
        if (!_unflushedOffsets.IsEmpty)
        {
            Span<byte> buffer = stackalloc byte[OffsetLength];
            foreach (KeyValuePair<int, long> entry in _unflushedOffsets)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buffer, entry.Value);
                RandomAccess.Write(handle, buffer, OffsetPosition(entry.Key));
            }

            Sync(handle);
            _unflushedOffsets.Clear();
        }

        reorgLog.DropRemoved(firstBlock, EndBlock);
        _needsSync = false;
    }

    /// <remarks>
    /// Reads in flight finish, because the handle closes only when the last lease ends. A failed unlink leaves the file open
    /// and in use, so a later prune can retry it.
    /// </remarks>
    public void DeleteFile()
    {
        reorgLog.DropRemoved(firstBlock, EndBlock);
        File.Delete(path);
        IsDeleted = true;
        Dispose();
        DurableDirectory.Fsync(Path.GetDirectoryName(path)!);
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

        lastOffset = long.Max(lastOffset, reorgLog.GetLastOffset(firstBlock, EndBlock));

        _blobsEnd = lastOffset == 0 ? BlobsStart : lastOffset + BlobHeaderLength + ReadBlobHeader(handle, lastOffset).StoredLength;
        _count = count;
    }

    private bool TryFindBlob(SafeFileHandle handle, int slot, in ValueHash256 blockHash, out long offset, out BlobHeader header)
    {
        offset = GetOffset(handle, slot);
        while (true)
        {
            if (offset != 0)
            {
                header = ReadBlobHeader(handle, offset);
                if (header.BlockHash == blockHash) return true;
            }

            if (reorgLog.TryGet(firstBlock + (ulong)slot, blockHash, out long replacedOffset))
            {
                offset = replacedOffset;
                header = ReadBlobHeader(handle, offset);
                return true;
            }

            // The block may have gone from the log to the slot in between.
            long latestOffset = GetOffset(handle, slot);
            if (latestOffset == offset)
            {
                header = default;
                return false;
            }

            offset = latestOffset;
        }
    }

    // In memory first: a flush removes the offset from there only after writing it to the file.
    private long GetOffset(SafeFileHandle handle, int slot) =>
        _unflushedOffsets.TryGetValue(slot, out long offset) ? offset : ReadOffset(handle, slot);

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
