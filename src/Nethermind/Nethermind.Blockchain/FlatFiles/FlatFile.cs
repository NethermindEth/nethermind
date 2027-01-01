// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Streams;
using K4os.Hash.xxHash;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>One flat file: a magic, its slots, then the blobs in the order they were written.</summary>
/// <remarks>
/// <para>
/// A blob is a codec byte, the stored and the payload length as little-endian u32, the block hash and the stored
/// payload. A slot is the offset of a blob as a little-endian u64, zero when it is empty, then the block hash of that blob.
/// </para>
/// <para>
/// A slot is written only after its blob is synced, so a power loss never leaves one that points at a torn blob. Until
/// then the slot is in memory only. A slot never crosses a disk sector, so it is not torn either. A blob is never
/// overwritten once committed, so reads take no lock. Every other member needs <see cref="Lock"/>, except as noted.
/// </para>
/// <para>
/// The slots in memory are also in a log beside the file, which <see cref="LoadUnflushed"/> reads back after the process was
/// killed. It has the deletions since the last flush too. The log is not synced, as it is not for a power loss, so a record
/// has a checksum of its blob.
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
internal sealed class FlatFile(string path, ulong firstBlock, FileAccess access, OpenFileLimit openFiles, ReorgLog reorgLog) : IDisposable
{
    public const int SlotCount = 8192;

    private const int SlotLength = 64;
    private const int BlobHeaderLength = sizeof(byte) + 2 * sizeof(uint) + Hash256.Size;
    private const int BlobsStart = SlotLength + SlotCount * SlotLength;
    private const int SlotLogRecordLength = 3 * sizeof(ulong);
    private const int RewriteChunkLength = 1 << 20;

    // The last byte is the format version.
    private static ReadOnlySpan<byte> Magic => "NMHIST\0\x02"u8;

    private readonly string _slotLogPath = path + ".log";
    private readonly ConcurrentDictionary<int, Slot> _unflushedSlots = new();
    private readonly Lock _openLock = new();
    private SafeFileHandle? _handle;
    private int _leases;
    private int _recentlyUsed;
    private bool _closed;
    private long _blobsEnd;
    private int _count = -1;
    private long _slotLogLength;
    private long _firstLoadedOffset = long.MaxValue;
    private bool _needsSync;
    private bool _flushedOnce;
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

            NeedFirstFlush();
            PooledBlobMemory payload = new((int)header.PayloadLength);
            try
            {
                if (header.Codec == FlatFileCodec.None)
                {
                    ReadExactly(handle, payload.GetSpan(), payloadStart);
                    return payload;
                }

                using Stream decompressor = LZ4Stream.Decode(new BlobStream(handle, payloadStart, payloadStart + header.StoredLength));
                decompressor.ReadExactly(payload.GetSpan());
                return payload;
            }
            catch
            {
                ((IDisposable)payload).Dispose();
                throw;
            }
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Whether the file has a blob of the block at the number of the slot, even an empty one. Needs no lock.</summary>
    public bool Contains(int slot, in ValueHash256 blockHash)
    {
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return false;

        try
        {
            if (!TryFindOffset(handle, slot, blockHash, out _)) return false;

            NeedFirstFlush();
            return true;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Whether the blob of the block is just as <see cref="AppendBlob"/> would write it. Needs no lock.</summary>
    /// <remarks>Compares the stored bytes, as a damaged payload that is to be replaced may not decompress.</remarks>
    public bool HasBlob(int slot, FlatFileCodec codec, ReadOnlySpan<byte> stored, uint payloadLength, in ValueHash256 blockHash)
    {
        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return false;

        try
        {
            if (!TryFindBlob(handle, slot, blockHash, out long offset, out BlobHeader header)
                || header.Codec != codec || header.StoredLength != (uint)stored.Length || header.PayloadLength != payloadLength
                || offset + BlobHeaderLength + stored.Length > RandomAccess.GetLength(handle)) return false;

            using ArrayPoolSpan<byte> existing = new(stored.Length);
            ReadExactly(handle, existing, offset + BlobHeaderLength);
            if (!stored.SequenceEqual(existing)) return false;

            NeedFirstFlush();
            return true;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Makes the next flush sync the file if none did since it was opened.</summary>
    /// <remarks>
    /// The process may have stopped before it synced what is found now, or the name of the file. The caller does not write the
    /// block again, so the next flush has to make it durable.
    /// </remarks>
    private void NeedFirstFlush()
    {
        if (!_flushedOnce) _needsSync = true;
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

    /// <summary>Reads back the slots that were not flushed when the process stopped.</summary>
    /// <remarks>Leaves the files as they are, as the store may only be read. The entries of the reorg log are loaded first.</remarks>
    public void LoadUnflushed()
    {
        if (!File.Exists(_slotLogPath)) return;

        SafeFileHandle? handle = Lease(create: false);
        if (handle is null) return;

        try
        {
            ReadOnlySpan<byte> log = File.ReadAllBytes(_slotLogPath);
            ReadOnlySpan<SlotLogRecord> records = MemoryMarshal.Cast<byte, SlotLogRecord>(log);
            _slotLogLength = records.Length * SlotLogRecordLength;
            foreach (SlotLogRecord record in records)
            {
                if (!TryReadLoggedBlob(handle, record, out BlobHeader header)) continue;

                ValueHash256 blockHash = header.BlockHash;
                // Even a blob that is not used anymore stays, as its records are read again until the log is deleted.
                _blobsEnd = long.Max(_blobsEnd, record.Offset + BlobHeaderLength + header.StoredLength);
                _needsSync = true;
                // The slots or the reorg log have a newer value, whose record a power loss can drop while it keeps this one.
                if (TryFindOffset(handle, record.SlotIndex, blockHash, out long held) && held > record.Offset) continue;

                if (record.IsDeletion)
                {
                    // Emptied by the next flush too, as clearing the slot may not have been synced.
                    if (!TryForget(handle, record.SlotIndex, blockHash) || GetSlot(handle, record.SlotIndex).Offset == 0) _unflushedSlots[record.SlotIndex] = default;
                    continue;
                }

                _firstLoadedOffset = long.Min(_firstLoadedOffset, record.Offset);
                Slot logged = new(record.Offset, blockHash);
                Slot current = GetSlot(handle, record.SlotIndex);
                // A flush that did not finish may have written it already. As its sync may have failed, the next one writes it again.
                if (current == logged) _unflushedSlots[record.SlotIndex] = logged;
                // That flush may also have logged it as replaced, which it stays unless the slot still has an older value of it.
                else if (current.BlockHash == blockHash || !reorgLog.TryGet(firstBlock + (ulong)record.SlotIndex, blockHash, out long offset) || offset != record.Offset) SetUnflushedSlot(record.SlotIndex, current, logged);
            }
        }
        finally
        {
            Release();
        }
    }

    private static bool TryReadLoggedBlob(SafeFileHandle handle, in SlotLogRecord record, out BlobHeader header)
    {
        header = default;
        long length = RandomAccess.GetLength(handle);
        if (record.SlotIndex >= SlotCount || record.Offset < BlobsStart || record.Offset > length - BlobHeaderLength) return false;

        header = ReadBlobHeader(handle, record.Offset);
        if (header.StoredLength > length - BlobHeaderLength - record.Offset || header.StoredLength > Array.MaxLength - BlobHeaderLength) return false;

        using ArrayPoolSpan<byte> blob = new(BlobHeaderLength + (record.IsDeletion ? 0 : (int)header.StoredLength));
        ReadExactly(handle, blob, record.Offset);
        return ChecksumOf(record.Slot, blob[..BlobHeaderLength], blob[BlobHeaderLength..]) == record.Checksum;
    }

    private static ulong ChecksumOf(int slot, ReadOnlySpan<byte> blobHeader, ReadOnlySpan<byte> stored)
    {
        XXH64 checksum = new();
        checksum.Update(MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in slot)));
        checksum.Update(blobHeader);
        checksum.Update(stored);
        return checksum.Digest();
    }

    private void LogUnflushed(in SlotLogRecord record)
    {
        using SafeFileHandle handle = File.OpenHandle(_slotLogPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<SlotLogRecord>(in record));
        RandomAccess.Write(handle, bytes, _slotLogLength);
        _slotLogLength += bytes.Length;
    }

    private void SetUnflushedSlot(int slot, in Slot replaced, in Slot value)
    {
        ulong blockNumber = firstBlock + (ulong)slot;
        // Before the slot changes, so that a lookup always finds the block in one of them.
        if (replaced.Offset != 0 && replaced.BlockHash != value.BlockHash) reorgLog.Add(blockNumber, replaced.BlockHash, replaced.Offset);
        _unflushedSlots[slot] = value;
        // An older value of the same block.
        reorgLog.Remove(blockNumber, value.BlockHash);
    }

    /// <summary>The bytes to store for a payload. Needs no lock, so that a payload is compressed outside it.</summary>
    /// <param name="compressed">Receives the compressed payload, which the result then points into.</param>
    public static ReadOnlySpan<byte> Encode(FlatFileCodec codec, ReadOnlySpan<byte> payload, PooledBufferWriter compressed)
    {
        if (codec == FlatFileCodec.None) return payload;

        LZ4Frame.Encode(payload, compressed, LZ4Level.L00_FAST, 0);
        return compressed.WrittenSpan;
    }

    /// <summary>Writes a blob after the last committed one and makes it the one the slot holds.</summary>
    /// <param name="stored">The payload as <see cref="Encode"/> made it for <paramref name="codec"/>.</param>
    public void AppendBlob(int slot, FlatFileCodec codec, ReadOnlySpan<byte> stored, uint payloadLength, in ValueHash256 blockHash)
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
            Slot replaced = GetSlot(handle, slot);
            LogUnflushed(new SlotLogRecord(slot, offset, ChecksumOf(slot, header, stored)));
            if (replaced.Offset == 0) _count++;
            SetUnflushedSlot(slot, replaced, new Slot(offset, blockHash));
        }
        finally
        {
            Release();
        }

        _blobsEnd = offset + BlobHeaderLength + stored.Length;
        _needsSync = true;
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
            if (!TryFindOffset(handle, slot, blockHash, out long offset)) return;

            long slotOffset = GetSlot(handle, slot).Offset;
            if (slotOffset == 0) _count++;
            if (slotOffset != offset) _unflushedSlots[slot] = new Slot(offset, blockHash);
        }
        finally
        {
            Release();
        }

        reorgLog.RemoveRange(blockNumber, blockNumber + 1);
        _needsSync = true;
    }

    /// <remarks>Logged rather than flushed, as a flush would also make other blocks durable, which may depend on database writes that are not.</remarks>
    public void Delete(int slot, in ValueHash256 blockHash)
    {
        // Before the block is forgotten, so that no blob is written over its own, which a read may still use.
        LoadWriteState();
        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            if (!TryFindOffset(handle, slot, blockHash, out long offset)) return;

            Span<byte> header = stackalloc byte[BlobHeaderLength];
            ReadExactly(handle, header, offset);
            LogUnflushed(new SlotLogRecord(~slot, offset, ChecksumOf(~slot, header, stored: default)));
            _needsSync = true;
            if (!TryForget(handle, slot, blockHash)) ClearSlots(handle, slot, slot + 1);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>Forgets the block, unless that takes clearing the slot.</summary>
    /// <returns>Whether the slot is right: it holds another block, or again the one that it still holds on disk.</returns>
    private bool TryForget(SafeFileHandle handle, int slot, in ValueHash256 blockHash)
    {
        ulong blockNumber = firstBlock + (ulong)slot;
        // Both, as a crash can leave a block in the slot after it was logged as replaced.
        reorgLog.Remove(blockNumber, blockHash);
        if (GetSlot(handle, slot).BlockHash != blockHash) return true;

        // The reorg log file does not have a block that was replaced since the last flush, so a crash after clearing the slot on
        // disk would lose it.
        ValueHash256 replacedHash = ReadSlot(handle, slot).BlockHash;
        if (!reorgLog.TryGet(blockNumber, replacedHash, out long offset)) return false;

        _unflushedSlots[slot] = new Slot(offset, replacedHash);
        reorgLog.Remove(blockNumber, replacedHash);
        return true;
    }

    /// <summary>Durably forgets every block at the numbers of the slots.</summary>
    /// <remarks>
    /// Synced here, because pruning saves how far it got as soon as this returns. That flushes the other blocks too, so
    /// <paramref name="syncDatabase"/> comes first. The lock keeps out blocks whose database writes it would miss.
    /// </remarks>
    public void Clear(int firstSlot, int endSlot, Action syncDatabase)
    {
        if (_needsSync) syncDatabase();
        (ulong from, ulong to) = (firstBlock + (ulong)firstSlot, firstBlock + (ulong)endSlot);
        LoadWriteState();
        SafeFileHandle handle = Lease(create: true)!;
        try
        {
            ClearSlots(handle, firstSlot, endSlot);
            reorgLog.RemoveRange(from, to);
            FlushTo(handle);
        }
        finally
        {
            Release();
        }
    }

    private void ClearSlots(SafeFileHandle handle, int firstSlot, int endSlot)
    {
        using ArrayPoolSpan<byte> buffer = new((endSlot - firstSlot) * SlotLength);
        ReadExactly(handle, buffer, SlotPosition(firstSlot));
        Span<Slot> slots = MemoryMarshal.Cast<byte, Slot>(buffer);
        int cleared = 0;
        for (int i = 0; i < slots.Length; i++)
        {
            Slot held = _unflushedSlots.TryGetValue(firstSlot + i, out Slot unflushed) ? unflushed : slots[i];
            if (held.Offset != 0) cleared++;
        }

        slots.Clear();
        // The count changes only once the slots are written, so a failed write leaves it right for a retry.
        RandomAccess.Write(handle, buffer, SlotPosition(firstSlot));
        for (int slot = firstSlot; slot < endSlot; slot++) _unflushedSlots.TryRemove(slot, out _);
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
    /// published anymore, until a restart loads the blobs that were not and <see cref="RewriteLoaded"/> writes them again.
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
        RewriteLoaded(handle);
        Sync(handle);
        if (!_flushedOnce)
        {
            DurableDirectory.Fsync(Path.GetDirectoryName(path)!);
            _flushedOnce = true;
        }

        reorgLog.LogAdded(firstBlock, EndBlock);
        if (!_unflushedSlots.IsEmpty)
        {
            foreach ((int slot, Slot value) in _unflushedSlots)
            {
                RandomAccess.Write(handle, MemoryMarshal.AsBytes(new ReadOnlySpan<Slot>(in value)), SlotPosition(slot));
            }

            Sync(handle);
            _unflushedSlots.Clear();
        }

        reorgLog.DropRemoved(firstBlock, EndBlock);
        if (_slotLogLength > 0)
        {
            File.Delete(_slotLogPath);
            // It would bring back what changed since, such as deleted blocks, if a power loss undid its deletion.
            DurableDirectory.Fsync(Path.GetDirectoryName(path)!);
            _slotLogLength = 0;
        }

        _needsSync = false;
    }

    /// <summary>Writes the loaded blobs again, so that the next sync covers them even if one failed before the restart.</summary>
    private void RewriteLoaded(SafeFileHandle handle)
    {
        if (_firstLoadedOffset == long.MaxValue) return;

        long end = RandomAccess.GetLength(handle);
        using ArrayPoolSpan<byte> buffer = new(RewriteChunkLength);
        for (long position = _firstLoadedOffset; position < end; position += RewriteChunkLength)
        {
            Span<byte> chunk = buffer[..(int)long.Min(RewriteChunkLength, end - position)];
            ReadExactly(handle, chunk, position);
            RandomAccess.Write(handle, chunk, position);
        }

        _firstLoadedOffset = long.MaxValue;
    }

    /// <remarks>
    /// Reads in flight finish, because the handle closes only when the last lease ends. A failed unlink leaves the file open
    /// and in use, so a later prune can retry it.
    /// </remarks>
    public void DeleteFile()
    {
        reorgLog.DropRemoved(firstBlock, EndBlock);
        File.Delete(_slotLogPath);
        _slotLogLength = 0;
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
        // A deleted slot can still be on disk only until this sync. Its blob may be the last one, which is overwritten next.
        Sync(handle);
        // Likewise for a record of a blob that is gone. One that a loaded slot replaces has to stay until the next flush syncs that slot.
        if (_unflushedSlots.IsEmpty) reorgLog.DropRemoved(firstBlock, EndBlock);

        using ArrayPoolSpan<byte> slots = new(SlotCount * SlotLength);
        ReadExactly(handle, slots, SlotPosition(0));
        long lastOffset = 0;
        int count = 0;
        foreach (ref readonly Slot slot in MemoryMarshal.Cast<byte, Slot>((ReadOnlySpan<byte>)slots))
        {
            if (slot.Offset == 0) continue;
            count++;
            lastOffset = long.Max(lastOffset, slot.Offset);
        }

        // Loaded from the log.
        foreach ((int slot, Slot value) in _unflushedSlots)
        {
            if (ReadSlot(handle, slot).Offset != 0) count--;
            if (value.Offset != 0) count++;
            lastOffset = long.Max(lastOffset, value.Offset);
        }

        lastOffset = long.Max(lastOffset, reorgLog.GetLastOffset(firstBlock, EndBlock));

        _blobsEnd = long.Max(_blobsEnd, lastOffset == 0 ? BlobsStart : lastOffset + BlobHeaderLength + ReadBlobHeader(handle, lastOffset).StoredLength);
        _count = count;
    }

    private bool TryFindBlob(SafeFileHandle handle, int slot, in ValueHash256 blockHash, out long offset, out BlobHeader header)
    {
        // Reading a slot while a flush writes it can mix two blocks, which the hash of the blob gives away. That flush is over
        // by the second attempt.
        for (int attempt = 0; attempt < 2 && TryFindOffset(handle, slot, blockHash, out offset); attempt++)
        {
            header = ReadBlobHeader(handle, offset);
            if (header.BlockHash == blockHash) return true;
        }

        offset = 0;
        header = default;
        return false;
    }

    private bool TryFindOffset(SafeFileHandle handle, int slot, in ValueHash256 blockHash, out long offset)
    {
        Slot found = GetSlot(handle, slot);
        while (true)
        {
            offset = found.Offset;
            if (offset != 0 && found.BlockHash == blockHash) return true;
            // Once this file is deleted, the log is about the one created after it at the path.
            if (reorgLog.TryGet(firstBlock + (ulong)slot, blockHash, out offset)) return !IsDeleted;

            // The block may have gone from the log to the slot in between.
            Slot latest = GetSlot(handle, slot);
            if (latest == found) return false;

            found = latest;
        }
    }

    // In memory first: a flush removes the slot from there only after writing it to the file.
    private Slot GetSlot(SafeFileHandle handle, int slot) =>
        _unflushedSlots.TryGetValue(slot, out Slot unflushed) ? unflushed : ReadSlot(handle, slot);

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

                _handle = Open(create);
                if (_handle is null) return null;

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

    /// <returns><see langword="null"/> when the file holds nothing yet, unless <paramref name="create"/>.</returns>
    private SafeFileHandle? Open(bool create)
    {
        SafeFileHandle handle = File.OpenHandle(path, access == FileAccess.Read ? FileMode.Open : FileMode.OpenOrCreate, access, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (HasMagic(handle)) return handle;

            if (create)
            {
                Initialize(handle);
                return handle;
            }
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        handle.Dispose();
        return null;
    }

    private bool HasMagic(SafeFileHandle handle)
    {
        Span<byte> magic = stackalloc byte[Magic.Length];
        magic.Clear();
        long length = RandomAccess.GetLength(handle);
        if (length >= Magic.Length) ReadExactly(handle, magic, 0);
        if (length >= BlobsStart && magic.SequenceEqual(Magic)) return true;

        // Without a magic the file was never synced, so it holds nothing that was reported durable. The magic is written after
        // the file has its slots, so a shorter file with one is of another version.
        if (magic.ContainsAnyExcept((byte)0)) throw new InvalidDataException($"{path} is not a flat file of a supported version.");

        return false;
    }

    private void Initialize(SafeFileHandle handle)
    {
        RandomAccess.SetLength(handle, 0);
        RandomAccess.SetLength(handle, BlobsStart);
        RandomAccess.Write(handle, Magic, 0);
    }

    private static long SlotPosition(int slot) => SlotLength + (long)slot * SlotLength;

    private static Slot ReadSlot(SafeFileHandle handle, int slot)
    {
        Slot value = default;
        ReadExactly(handle, MemoryMarshal.AsBytes(new Span<Slot>(ref value)), SlotPosition(slot));
        return value;
    }

    private static BlobHeader ReadBlobHeader(SafeFileHandle handle, long offset)
    {
        Span<byte> buffer = stackalloc byte[BlobHeaderLength];
        ReadExactly(handle, buffer, offset);
        return new BlobHeader(
            (FlatFileCodec)buffer[0],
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

    [StructLayout(LayoutKind.Explicit, Size = SlotLength)]
    private readonly record struct Slot(
        [field: FieldOffset(0)] long Offset,
        [field: FieldOffset(sizeof(long))] ValueHash256 BlockHash);

    /// <param name="Slot">The slot the blob was written for, or its complement when the block of the blob was deleted.</param>
    [StructLayout(LayoutKind.Explicit, Size = SlotLogRecordLength)]
    private readonly record struct SlotLogRecord(
        [field: FieldOffset(0)] int Slot,
        [field: FieldOffset(sizeof(long))] long Offset,
        [field: FieldOffset(2 * sizeof(long))] ulong Checksum)
    {
        public bool IsDeletion => Slot < 0;
        public int SlotIndex => IsDeletion ? ~Slot : Slot;
    }

    private readonly record struct BlobHeader(FlatFileCodec Codec, uint StoredLength, uint PayloadLength, ValueHash256 BlockHash);

    /// <summary>Reads the stored payload of a blob as it is decompressed.</summary>
    private sealed class BlobStream(SafeFileHandle handle, long position, long end) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read = RandomAccess.Read(handle, buffer[..(int)long.Min(buffer.Length, end - position)], position);
            position += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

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
