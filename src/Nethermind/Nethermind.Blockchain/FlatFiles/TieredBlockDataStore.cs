// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Repositories;

namespace Nethermind.Blockchain.FlatFiles;

/// <summary>
/// One value per block, keyed by block number and hash: in a flat file store if it takes the value, else in a database. What
/// the database has of canonical blocks from before the flat file store was enabled moves there.
/// </summary>
/// <remarks>
/// <para>
/// A database key is the big-endian block number followed by the block hash, so its values are ordered by block number.
/// A value may move from the database to the flat file store at any time, so lookups end with a second look there.
/// </para>
/// <para>
/// A move reads a value under the lock of its flat file, and deletes go to the database before the flat file store, so a
/// value deleted meanwhile does not come back. It leaves the database only after the flat file store is flushed. A pass
/// keeps no cursor: what it moved is gone from the database, so the next one starts at the first value that remains. The
/// values of other blocks at a moved height are deleted. A height without a canonical block, or whose canonical value is
/// not found, stays as it is.
/// </para>
/// <para>
/// A block is final once the sync pivot reaches it. The flat file store then forgets the other blocks at its number.
/// </para>
/// </remarks>
/// <param name="name">What the values are, for the log.</param>
/// <param name="bareHashFallback">Whether to also read and delete values that old versions stored under the bare block hash.</param>
public sealed class TieredBlockDataStore(
    string name,
    IDb db,
    bool bareHashFallback,
    IFlatFileStore flatFiles,
    IFlatFileValueConverter converter,
    ISyncPivotStore syncPivotStore,
    IChainLevelInfoRepository chainLevels,
    IHistoryCutoff historyCutoff,
    ILogManager logManager) : IBlockKeyedStore, IPinnedValueOwner, IAsyncDisposable
{
    public const int KeyLength = sizeof(ulong) + Hash256.Size;

    private const int MaxChunkEntries = 256;
    private const long MaxChunkBytes = 32 * 1024 * 1024;
    private const ulong ReclaimInterval = 8192;
    private const long FlushInterval = 8192;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);
    // In the database from before a move deletes anything there until the blob files are given back, across restarts. The zero
    // sorts it before the bare block hashes of old versions, which are known by being last.
    private static ReadOnlySpan<byte> ReclaimPendingKey => "\0flat-files-reclaim-pending"u8;

    private readonly ILogger _logger = logManager.GetClassLogger<TieredBlockDataStore>();
    private readonly Channel<bool> _wakeUps = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private readonly ReaderWriterLockSlim _flushLock = new(LockRecursionPolicy.SupportsRecursion);
    private Task _moving = Task.CompletedTask;
    private Task _flushing = Task.CompletedTask;
    private int _isFlushing;
    private long _flatFileWrites;
    private int _disposed;

    /// <inheritdoc/>
    /// <remarks>Pins the value in the database when it can, until the memory is disposed.</remarks>
    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash)
    {
        MemoryManager<byte>? value = flatFiles.Get(blockNumber, blockHash);
        if (value is not null) return value;

        value = GetUnderBlockKey(blockNumber, blockHash);
        if (value is not null) return value;

        value = flatFiles.Get(blockNumber, blockHash);
        if (value is not null || !bareHashFallback) return value;

        return ReadMemory(blockHash.Bytes);
    }

    /// <summary>The value for a migration to rewrite, in memory that the caller disposes.</summary>
    /// <remarks>
    /// The flat file store is never rewritten, so a value there reads as missing. So does one that the database has too, which
    /// may be older.
    /// </remarks>
    public MemoryManager<byte>? GetForMigration(ulong blockNumber, in ValueHash256 blockHash)
    {
        if (flatFiles.Contains(blockNumber, blockHash)) return null;

        MemoryManager<byte>? value = GetUnderBlockKey(blockNumber, blockHash);
        if (value is not null || !bareHashFallback) return value;

        return ReadMemory(blockHash.Bytes);
    }

    [SkipLocalsInit]
    private MemoryManager<byte>? GetUnderBlockKey(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        return ReadMemory(key);
    }

    private MemoryManager<byte>? ReadMemory(ReadOnlySpan<byte> key)
    {
        if (db is not IReadOnlyNativeKeyValueStore native) return db.GetOwnedMemory(key);

        ReadOnlySpan<byte> bytes = native.GetNativeSlice(key, out nint handle);
        try
        {
            if (bytes.IsEmpty) return null;
            if (handle == 0) return ArrayMemoryManager.From(bytes.ToArray());

            PinnedMemory owner = new(native, handle, bytes);
            handle = 0;
            return owner;
        }
        finally
        {
            if (handle != 0) native.DangerousReleaseHandle(handle);
        }
    }

    /// <summary>The value stored for the block, pinned until <see cref="ReleasePinned"/>.</summary>
    /// <param name="handle">The handle to release, or 0 when there is none.</param>
    [SkipLocalsInit]
    public ReadOnlySpan<byte> GetPinned(ulong blockNumber, scoped in ValueHash256 blockHash, out nint handle)
    {
        ReadOnlySpan<byte> value = LendFromFlatFiles(blockNumber, blockHash, out handle);
        if (!value.IsEmpty) return value;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        value = ReadPinned(key, out handle);
        if (!value.IsEmpty) return value;

        ReleasePinned(handle);
        value = LendFromFlatFiles(blockNumber, blockHash, out handle);
        if (!value.IsEmpty || !bareHashFallback) return value;

        return ReadPinned(blockHash.Bytes, out handle);
    }

    /// <remarks>
    /// The handle is the negated GC handle of the pooled memory, so lending allocates nothing. A database handle is a
    /// pointer or a count, which is never negative.
    /// </remarks>
    private ReadOnlySpan<byte> LendFromFlatFiles(ulong blockNumber, scoped in ValueHash256 blockHash, out nint handle)
    {
        handle = 0;
        MemoryManager<byte>? value = flatFiles.Get(blockNumber, blockHash);
        if (value is null) return default;

        handle = -GCHandle.ToIntPtr(GCHandle.Alloc(value));
        return value.GetSpan();
    }

    private ReadOnlySpan<byte> ReadPinned(scoped ReadOnlySpan<byte> key, out nint handle)
    {
        if (db is IReadOnlyNativeKeyValueStore native) return native.GetNativeSlice(key, out handle);

        handle = 0;
        return db.Get(key);
    }

    /// <inheritdoc/>
    public void ReleasePinned(nint handle)
    {
        if (handle > 0) ((IReadOnlyNativeKeyValueStore)db).DangerousReleaseHandle(handle);
        if (handle >= 0) return;

        GCHandle lent = GCHandle.FromIntPtr(-handle);
        if (lent.Target is IDisposable value) value.Dispose();
        lent.Free();
    }

    /// <summary>Decodes the values of a batch of blocks, in their order. A missing value leaves the default.</summary>
    /// <returns>
    /// The index of the first value that the read missed because it moved to the flat file store meanwhile, or the
    /// number of values when it missed none. The caller reads again from that index if it needs those values.
    /// </returns>
    public int GetMany<T, TDecoder>(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, Span<T> values, TDecoder decoder)
        where TDecoder : IValueDecoder<T>
    {
        using ArrayPoolSpan<byte> keys = new(blocks.Length * KeyLength);
        for (int i = 0; i < blocks.Length; i++)
        {
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blocks[i].Number, blocks[i].Hash, keys.Slice(i * KeyLength, KeyLength));
        }

        return GetMany<T, TDecoder>(keys, values, decoder);
    }

    /// <inheritdoc cref="GetMany{T, TDecoder}(ReadOnlySpan{ValueTuple{ulong, ValueHash256}}, Span{T}, TDecoder)"/>
    public int GetMany<T, TDecoder>(ReadOnlySpan<ulong> blockNumbers, ReadOnlySpan<ValueHash256> blockHashes, Span<T> values, TDecoder decoder)
        where TDecoder : IValueDecoder<T>
    {
        using ArrayPoolSpan<byte> keys = new(blockHashes.Length * KeyLength);
        for (int i = 0; i < blockHashes.Length; i++)
        {
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumbers[i], blockHashes[i], keys.Slice(i * KeyLength, KeyLength));
        }

        return GetMany<T, TDecoder>(keys, values, decoder);
    }

    /// <remarks>
    /// Each run of values between two in the flat file store is read from the database in one batch. Values under the
    /// bare block hash read as missing, so the caller reads those with <see cref="Get"/>.
    /// </remarks>
    private int GetMany<T, TDecoder>(ReadOnlySpan<byte> keys, Span<T> values, TDecoder decoder)
        where TDecoder : IValueDecoder<T>
    {
        int firstMoved = values.Length;
        int runStart = 0;
        // The run at the end is read at the index after the last value.
        for (int i = 0; i <= values.Length; i++)
        {
            using MemoryManager<byte>? flatFileValue = i < values.Length ? GetFromFlatFiles(keys.Slice(i * KeyLength, KeyLength)) : null;
            if (i < values.Length && flatFileValue is null) continue;

            if (runStart < i)
            {
                db.GetMany(keys[(runStart * KeyLength)..(i * KeyLength)], KeyLength, values[runStart..i], decoder);
                for (int missed = runStart; missed < i && firstMoved == values.Length; missed++)
                {
                    if (!EqualityComparer<T>.Default.Equals(values[missed], default)) continue;

                    // Moved meanwhile, unless the value is empty, which reads as missing in both places.
                    using MemoryManager<byte>? moved = GetFromFlatFiles(keys.Slice(missed * KeyLength, KeyLength));
                    if (moved is not null) firstMoved = missed;
                }
            }

            if (flatFileValue is null) break;

            values[i] = decoder.Decode(flatFileValue.GetSpan());
            runStart = i + 1;
        }

        return firstMoved;
    }

    private MemoryManager<byte>? GetFromFlatFiles(ReadOnlySpan<byte> key) =>
        flatFiles.Get(BinaryPrimitives.ReadUInt64BigEndian(key), new ValueHash256(key[sizeof(ulong)..]));

    /// <inheritdoc cref="KeyValueStoreExtensions.PrefetchBlockNumPrefixed"/>
    public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => KeyValueStoreExtensions.PrefetchBlockNumPrefixed(db, blocks);

    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) =>
        flatFiles.Contains(blockNumber, blockHash) || ContainsInDatabase(blockNumber, blockHash) || flatFiles.Contains(blockNumber, blockHash)
        || (bareHashFallback && db.KeyExists(blockHash.Bytes));

    [SkipLocalsInit]
    private bool ContainsInDatabase(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        return db.KeyExists(key);
    }

    /// <inheritdoc/>
    /// <remarks>Always writes: to the flat file store if it takes the value, else to the database.</remarks>
    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        if (!TryWriteToFlatFiles(blockNumber, blockHash, value, writeFlags)) WriteToDatabase(blockNumber, blockHash, value, writeFlags);
        return true;
    }

    /// <remarks>
    /// Flushes now and then, as what is not flushed takes memory, and an import does not flush. On another thread, as the caller
    /// may hold a lock that a write waits for under <see cref="PreventFlush"/>.
    /// </remarks>
    private bool TryWriteToFlatFiles(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        if (!flatFiles.TryWrite(blockNumber, blockHash, value, writeFlags)) return false;

        if (Interlocked.Increment(ref _flatFileWrites) % FlushInterval == 0
            && !_stop.IsCancellationRequested
            // One at a time, so that disposing waits for all of them.
            && Interlocked.Exchange(ref _isFlushing, 1) == 0)
        {
            _flushing = Task.Run(FlushInBackground);
        }

        return true;
    }

    private void FlushInBackground()
    {
        TryFlushWal();
        Volatile.Write(ref _isFlushing, 0);
    }

    private void TryFlushWal()
    {
        try
        {
            FlushWal();
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Flushing the flat files of {name} failed. The next flush retries, also after a restart.", e);
        }
    }

    /// <summary>Whether writes go to the flat file store, which cannot be part of a database batch.</summary>
    public bool StoresInFlatFiles => flatFiles.TakesWrites;

    /// <summary>Stores the value, sending a write to the database through <paramref name="databaseBatch"/>.</summary>
    /// <remarks>The flat file store does not wait for the batch, see <see cref="StoresInFlatFiles"/>.</remarks>
    [SkipLocalsInit]
    public void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags, IWriteOnlyKeyValueStore databaseBatch)
    {
        if (TryWriteToFlatFiles(blockNumber, blockHash, value, writeFlags)) return;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        databaseBatch.PutSpan(key, value, writeFlags);
    }

    [SkipLocalsInit]
    private void WriteToDatabase(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        db.PutSpan(key, value, writeFlags);
    }

    /// <inheritdoc/>
    /// <remarks>From the database first, so a value that is being moved to the flat file store is not left behind.</remarks>
    [SkipLocalsInit]
    public void Delete(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        db.Remove(key);
        if (bareHashFallback) db.Remove(blockHash.Bytes);
        flatFiles.Delete(blockNumber, blockHash);
    }

    /// <summary>Drops every value in <c>[fromInclusive, toExclusive)</c>, whatever its block hash.</summary>
    public void DeleteRange(ulong fromInclusive, ulong toExclusive)
    {
        db.DeleteBlockNumberRange(fromInclusive, toExclusive);
        flatFiles.DeleteRange(fromInclusive, toExclusive, db.SyncWal);
    }

    /// <inheritdoc cref="KeyValueStoreExtensions.ReclaimBlockNumberRange"/>
    public void ReclaimRange(ulong fromInclusive, ulong toExclusive) => db.ReclaimBlockNumberRange(fromInclusive, toExclusive);

    /// <summary>Iterates the database keys and values in <c>[fromInclusive, toExclusive)</c>, including entries under other keys there.</summary>
    [SkipLocalsInit]
    private ISortedView GetViewBetween(ulong fromInclusive, ulong toExclusive)
    {
        Span<byte> from = stackalloc byte[KeyLength];
        Span<byte> to = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(fromInclusive, default, from);
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(toExclusive, default, to);
        return ((ISortedKeyValueStore)db).GetViewBetween(from, to);
    }

    /// <summary>Holds off flushes until <see cref="AllowFlush"/>, on the same thread.</summary>
    /// <remarks>
    /// For a write that puts values in the flat file store together with database writes they depend on, such as the
    /// transaction index of receipts. A flush syncs the write-ahead log, shared by the columns of the database, before the
    /// flat file store, so those values never become durable without the writes.
    /// </remarks>
    public void PreventFlush() => _flushLock.EnterReadLock();

    public void AllowFlush() => _flushLock.ExitReadLock();

    public void Flush()
    {
        _flushLock.EnterWriteLock();
        try
        {
            db.SyncWal();
            db.FlushOrThrow();
            flatFiles.Flush();
        }
        finally
        {
            _flushLock.ExitWriteLock();
        }
    }

    /// <summary>Syncs the write-ahead log of the database, without flushing the memtables, and then flushes the flat file store.</summary>
    /// <remarks>A failed sync throws before the flat file store is flushed, as its values may depend on writes in that log.</remarks>
    public void FlushWal()
    {
        _flushLock.EnterWriteLock();
        try
        {
            db.SyncWal();
            flatFiles.Flush();
        }
        finally
        {
            _flushLock.ExitWriteLock();
        }
    }

    /// <summary>A store over <paramref name="database"/> that reads the flat file store of this one and never writes to it.</summary>
    public TieredBlockDataStore WithReadOnlyHistoryOver(IDb database) =>
        new(name, database, bareHashFallback, new ReadOnlyFlatFileStore(flatFiles), converter, syncPivotStore, chainLevels, historyCutoff, logManager);

    /// <summary>Starts moving to the flat file store and dropping its forks, and again on each sync pivot change.</summary>
    public void StartMoving()
    {
        syncPivotStore.SyncPivotChanged += OnSyncPivotChanged;
        _wakeUps.Writer.TryWrite(true);
        _moving = Task.Run(() => Move(_stop.Token));
    }

    // Raised inside main chain updates, so it only signals.
    private void OnSyncPivotChanged(object? sender, SyncPivotChangedEventArgs e) => _wakeUps.Writer.TryWrite(true);

    private async Task Move(CancellationToken cancellationToken)
    {
        bool reclaimBlobFiles = true;
        try
        {
            while (await _wakeUps.Reader.ReadAsync(cancellationToken))
            {
                try
                {
                    // The first pass reclaims whatever was moved, also by one before a restart.
                    reclaimBlobFiles |= MoveToPivot(cancellationToken) >= ReclaimInterval;
                    DropForks();
                    if (reclaimBlobFiles && db.KeyExists(ReclaimPendingKey)) ReclaimBlobFiles(cancellationToken);
                    reclaimBlobFiles = false;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (_logger.IsError) _logger.Error($"Moving {name} to flat files failed. It stays readable, and the next sync pivot change retries.", e);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Gives back the disk space of the blob files that hold what was moved.</summary>
    /// <remarks>
    /// The database keeps every blob file newer than the oldest one still referred to. After a fast sync that one has the
    /// highest blocks, which move last, so reclaiming ranges along the way frees none. Little is left to rewrite by now.
    /// </remarks>
    private void ReclaimBlobFiles(CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration interruption = cancellationToken.Register(db.InterruptCompactions);
        if (db.CompactReclaimingBlobFiles()) db.Remove(ReclaimPendingKey);
    }

    /// <summary>Forgets the non-canonical blocks at or below the sync pivot in the flat file store, and flushes it.</summary>
    public void DropForks()
    {
        flatFiles.DropForks(syncPivotStore.SyncPivot.BlockNumber, height =>
            chainLevels.TryGetMainChainBlockWithoutCaching(height, out ValueHash256 blockHash, out _) ? blockHash : null);
        FlushWal();
    }

    /// <summary>Moves the values of canonical blocks at or below the sync pivot, from the history cutoff up, to the flat file store.</summary>
    /// <remarks>
    /// Values below the cutoff are about to be pruned, so they are not moved. A database that cannot be iterated, as that of
    /// receipts when they are neither stored nor downloaded, has nothing to move.
    /// </remarks>
    /// <returns>The number of block numbers whose values moved.</returns>
    public ulong MoveToPivot(CancellationToken cancellationToken)
    {
        if (db is not ISortedKeyValueStore) return 0;

        ulong end = syncPivotStore.SyncPivot.BlockNumber + 1;
        ulong next = historyCutoff.CutoffBlockNumber ?? 0;
        // The contiguous range whose space is not reclaimed yet. A gap ends it, as the values in there stay.
        (ulong From, ulong To) unreclaimed = (next, next);
        ulong moved = 0;
        long lastLogged = Stopwatch.GetTimestamp();
        using ArrayPoolList<ulong> heights = new(MaxChunkEntries);
        while (next < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            heights.Clear();
            next = MoveChunk(next, end, heights, cancellationToken);
            if (heights.Count == 0) continue;

            if (moved == 0) db.Set(ReclaimPendingKey, [1]);
            FlushWal();
            int rangeStart = 0;
            for (int i = 1; i <= heights.Count; i++)
            {
                if (i < heights.Count && heights[i] == heights[i - 1] + 1) continue;

                (ulong from, ulong to) = (heights[rangeStart], heights[i - 1] + 1);
                rangeStart = i;
                // From the database only: what was moved stays in the flat file store.
                db.DeleteBlockNumberRange(from, to);
                unreclaimed = (from == unreclaimed.To ? unreclaimed.From : from, to);
                if (to - unreclaimed.From < ReclaimInterval) continue;

                ReclaimRange(unreclaimed.From, to);
                unreclaimed = (to, to);
            }

            moved += (ulong)heights.Count;
            if (_logger.IsInfo && Stopwatch.GetElapsedTime(lastLogged) >= ProgressInterval)
            {
                lastLogged = Stopwatch.GetTimestamp();
                _logger.Info($"Moving {name} to flat files: {heights[^1]} / {end - 1}");
            }
        }

        if (moved > 0 && _logger.IsInfo) _logger.Info($"Moved {name} of {moved} blocks up to {end - 1} to flat files.");
        return moved;
    }

    /// <param name="heights">Receives the heights whose canonical value is in the flat file store.</param>
    /// <returns>The height to continue from, or <paramref name="end"/>.</returns>
    /// <remarks>Each chunk has its own view, since a view keeps the deleted values of the chunks before it on disk.</remarks>
    private ulong MoveChunk(ulong start, ulong end, ArrayPoolList<ulong> heights, CancellationToken cancellationToken)
    {
        using ISortedView view = GetViewBetween(start, end);

        long bytes = 0;
        ulong? previous = null;
        while (view.MoveNext())
        {
            // The database also holds values under other keys, such as the bare hashes of old versions.
            if (view.CurrentKey.Length != KeyLength) continue;

            ulong height = BinaryPrimitives.ReadUInt64BigEndian(view.CurrentKey);
            if (height == previous) continue;
            if (heights.Count == MaxChunkEntries || bytes >= MaxChunkBytes) return height;

            cancellationToken.ThrowIfCancellationRequested();
            previous = height;
            if (!TryMove(height, out int length)) continue;

            heights.Add(height);
            bytes += length;
        }

        return end;
    }

    /// <returns>Whether the canonical value of the height is in the flat file store.</returns>
    private bool TryMove(ulong height, out int length)
    {
        length = 0;
        if (!chainLevels.TryGetMainChainBlockWithoutCaching(height, out ValueHash256 blockHash, out _)) return false;
        // Moved by a pass that stopped before it deleted the value.
        if (flatFiles.Contains(height, blockHash)) return true;

        if (!ContainsInDatabase(height, blockHash)) return false;

        using IFlatFileWriter writer = flatFiles.BeginWrite(height);
        // Written again meanwhile, which is newer than what the database has.
        if (flatFiles.Contains(height, blockHash)) return true;

        // Under the lock, not from the view, which still shows a value that was deleted since.
        using MemoryManager<byte>? payload = GetUnderBlockKey(height, blockHash);
        if (payload is null) return false;

        length = payload.Memory.Length;
        converter.Write(height, blockHash, payload.GetSpan(), writer);
        writer.Commit(blockHash);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        syncPivotStore.SyncPivotChanged -= OnSyncPivotChanged;
        await _stop.CancelAsync();
        await _moving;
        await _flushing;
        if (flatFiles.TakesWrites) TryFlushWal();
        _stop.Dispose();
    }

    // A nonzero native lease keeps the pointer valid until disposal.
    private sealed unsafe class PinnedMemory(IReadOnlyNativeKeyValueStore db, nint handle, ReadOnlySpan<byte> bytes) : MemoryManager<byte>
    {
        private nint _handle = handle;
        private readonly byte* _pointer = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(bytes));
        private readonly int _length = bytes.Length;

        public override Span<byte> GetSpan()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _handle) == 0, this);
            return new Span<byte>(_pointer, _length);
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _handle) == 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)elementIndex, (uint)_length);
            return new MemoryHandle(_pointer + elementIndex);
        }

        public override void Unpin() { }

        protected override void Dispose(bool disposing)
        {
            nint released = Interlocked.Exchange(ref _handle, 0);
            if (released != 0) db.DangerousReleaseHandle(released);
        }
    }
}
