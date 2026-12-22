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

namespace Nethermind.Blockchain.Historical;

/// <summary>
/// One value per block, keyed by block number and hash: in a database above the sync pivot, and in a historical store at or
/// below it, where the values of canonical blocks are moved as the pivot advances.
/// </summary>
/// <remarks>
/// <para>
/// A database key is the big-endian block number followed by the block hash, so its values are ordered by block number.
/// A value may move from the database to the historical store at any time, so lookups end with a second look there.
/// </para>
/// <para>
/// A move reads a value under the lock of its era file, and deletes go to the database before the historical store, so a
/// value deleted meanwhile does not come back. It leaves the database only after the historical store is flushed. A pass
/// keeps no cursor: what it moved is gone from the database, so the next one starts at the first value that remains. The
/// values of other blocks at a moved height are deleted. A height without a canonical block, or whose canonical value is
/// not found, stays as it is.
/// </para>
/// </remarks>
public sealed class TieredBlockDataStore(
    IDb db,
    IHistoricalBlobStore historical,
    ISyncPivotStore syncPivotStore,
    IChainLevelInfoRepository chainLevels,
    IHistoryCutoff historyCutoff,
    ILogManager logManager) : IBlockKeyedStore, IAsyncDisposable
{
    public const int KeyLength = sizeof(ulong) + Hash256.Size;

    private const int MaxChunkEntries = 256;
    private const long MaxChunkBytes = 32 * 1024 * 1024;
    private const ulong ReclaimInterval = 8192;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = logManager.GetClassLogger<TieredBlockDataStore>();
    private readonly Channel<bool> _wakeUps = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private Task _moving = Task.CompletedTask;
    private int _disposed;

    /// <inheritdoc/>
    /// <remarks>Pins the value in the database when it can, until the memory is disposed.</remarks>
    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash)
    {
        MemoryManager<byte>? value = historical.Get(blockNumber, blockHash);
        if (value is not null) return value;

        value = GetFromDatabase(blockNumber, blockHash);
        if (value is not null) return value;

        return historical.Get(blockNumber, blockHash);
    }

    /// <summary>The value the database holds, in memory that the caller disposes; a value in the historical store reads as missing.</summary>
    [SkipLocalsInit]
    public MemoryManager<byte>? GetFromDatabase(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        return ReadMemory(key);
    }

    /// <summary>The value an old version stored under the bare block hash, in memory that the caller disposes.</summary>
    /// <remarks>Pins the value in the database when it can, until the memory is disposed.</remarks>
    public MemoryManager<byte>? GetUnderBareHash(in ValueHash256 blockHash) => ReadMemory(blockHash.Bytes);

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
        handle = 0;
        ReadOnlySpan<byte> value = CopyHistorical(blockNumber, blockHash);
        if (!value.IsEmpty) return value;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        if (db is not IReadOnlyNativeKeyValueStore native) return db.Get(key) ?? CopyHistorical(blockNumber, blockHash);

        value = native.GetNativeSlice(key, out handle);
        if (!value.IsEmpty) return value;

        ReleasePinned(handle);
        handle = 0;
        return CopyHistorical(blockNumber, blockHash);
    }

    public void ReleasePinned(nint handle)
    {
        if (handle != 0) ((IReadOnlyNativeKeyValueStore)db).DangerousReleaseHandle(handle);
    }

    /// <summary>The value stored for the block.</summary>
    /// <param name="owner">The database to release the value to, or <see langword="null"/> when it needs no release.</param>
    [SkipLocalsInit]
    public Span<byte> GetSpan(ulong blockNumber, scoped in ValueHash256 blockHash, out IDb? owner)
    {
        owner = null;
        Span<byte> value = CopyHistorical(blockNumber, blockHash);
        if (!value.IsEmpty) return value;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        value = db.GetSpan(key);
        if (!value.IsEmpty)
        {
            owner = db;
            return value;
        }

        db.DangerousReleaseMemory(value);
        return CopyHistorical(blockNumber, blockHash);
    }

    private byte[]? CopyHistorical(ulong blockNumber, in ValueHash256 blockHash)
    {
        using MemoryManager<byte>? value = historical.Get(blockNumber, blockHash);
        return value?.GetSpan().ToArray();
    }

    /// <summary>Decodes the values of a batch of blocks, in their order. A missing value leaves the default.</summary>
    /// <returns>
    /// The index of the first value that the read missed because it moved to the historical store meanwhile, or the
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

    /// <remarks>Each run of values between two in the historical store is read from the database in one batch.</remarks>
    private int GetMany<T, TDecoder>(ReadOnlySpan<byte> keys, Span<T> values, TDecoder decoder)
        where TDecoder : IValueDecoder<T>
    {
        int firstMoved = values.Length;
        int runStart = 0;
        // The run at the end is read at the index after the last value.
        for (int i = 0; i <= values.Length; i++)
        {
            using MemoryManager<byte>? historicalValue = i < values.Length ? GetHistorical(keys.Slice(i * KeyLength, KeyLength)) : null;
            if (i < values.Length && historicalValue is null) continue;

            if (runStart < i)
            {
                db.GetMany(keys[(runStart * KeyLength)..(i * KeyLength)], KeyLength, values[runStart..i], decoder);
                for (int missed = runStart; missed < i && firstMoved == values.Length; missed++)
                {
                    if (EqualityComparer<T>.Default.Equals(values[missed], default) && ContainsHistorical(keys.Slice(missed * KeyLength, KeyLength))) firstMoved = missed;
                }
            }

            if (historicalValue is null) break;

            values[i] = decoder.Decode(historicalValue.GetSpan());
            runStart = i + 1;
        }

        return firstMoved;
    }

    private bool ContainsHistorical(ReadOnlySpan<byte> key) =>
        historical.Contains(BinaryPrimitives.ReadUInt64BigEndian(key), new ValueHash256(key[sizeof(ulong)..]));

    private MemoryManager<byte>? GetHistorical(ReadOnlySpan<byte> key) =>
        historical.Get(BinaryPrimitives.ReadUInt64BigEndian(key), new ValueHash256(key[sizeof(ulong)..]));

    /// <inheritdoc cref="KeyValueStoreExtensions.PrefetchBlockNumPrefixed"/>
    public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => KeyValueStoreExtensions.PrefetchBlockNumPrefixed(db, blocks);

    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) =>
        historical.Contains(blockNumber, blockHash) || ContainsInDatabase(blockNumber, blockHash) || historical.Contains(blockNumber, blockHash);

    [SkipLocalsInit]
    private bool ContainsInDatabase(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        return db.KeyExists(key);
    }

    /// <inheritdoc/>
    /// <remarks>Always writes: to the historical store if the block belongs there, else to the database.</remarks>
    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        if (!TryWriteHistorical(blockNumber, blockHash, value, writeFlags)) WriteToDatabase(blockNumber, blockHash, value, writeFlags);
        return true;
    }

    private bool IsHistorical(ulong blockNumber) => blockNumber <= syncPivotStore.SyncPivot.BlockNumber;

    private bool TryWriteHistorical(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        if (!IsHistorical(blockNumber)) return false;

        return historical.TryWrite(blockNumber, blockHash, value, writeFlags);
    }

    /// <summary>Stores a value given in two parts, without joining them when it can be streamed.</summary>
    public void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> firstPart, ReadOnlySpan<byte> secondPart, WriteFlags writeFlags)
    {
        if (IsHistorical(blockNumber) && historical.TryBeginWrite(blockNumber, blockHash, out IHistoricalBlobWriter? writer))
        {
            using (writer)
            {
                writer.Write(firstPart);
                writer.Write(secondPart);
                writer.Commit(blockHash);
            }

            return;
        }

        using ArrayPoolSpan<byte> value = new(firstPart.Length + secondPart.Length);
        firstPart.CopyTo(value);
        secondPart.CopyTo(value.Slice(firstPart.Length, secondPart.Length));
        WriteToDatabase(blockNumber, blockHash, value, writeFlags);
    }

    /// <summary>Stores the value, sending a write to the database through <paramref name="databaseBatch"/>.</summary>
    [SkipLocalsInit]
    public void Write(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags, IWriteOnlyKeyValueStore databaseBatch)
    {
        if (TryWriteHistorical(blockNumber, blockHash, value, writeFlags)) return;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        databaseBatch.PutSpan(key, value, writeFlags);
    }

    /// <summary>Stores the value in the database, even for a block that belongs in the historical store.</summary>
    [SkipLocalsInit]
    public void WriteToDatabase(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        db.PutSpan(key, value, writeFlags);
    }

    /// <inheritdoc/>
    /// <remarks>From the database first, so a value that is being moved to the historical store is not left behind.</remarks>
    [SkipLocalsInit]
    public void Delete(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        db.Remove(key);
        historical.Delete(blockNumber, blockHash);
    }

    public void DeleteRange(ulong fromInclusive, ulong toExclusive)
    {
        db.DeleteBlockNumberRange(fromInclusive, toExclusive);
        historical.DeleteRange(fromInclusive, toExclusive);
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

    public void Flush()
    {
        db.FlushOrThrow();
        historical.Flush();
    }

    /// <summary>Syncs the write-ahead log of the database, without flushing the memtables.</summary>
    public void FlushWal() => db.Flush(onlyWal: true);

    /// <summary>A store over <paramref name="database"/> that reads the historical store of this one and never writes to it.</summary>
    public TieredBlockDataStore WithReadOnlyHistoryOver(IDb database) =>
        new(database, new ReadOnlyHistoricalBlobStore(historical), syncPivotStore, chainLevels, historyCutoff, logManager);

    /// <summary>Starts moving to the historical store once <paramref name="startAfter"/> completes, and again on each sync pivot change.</summary>
    public void StartMoving(Task startAfter)
    {
        syncPivotStore.SyncPivotChanged += OnSyncPivotChanged;
        _wakeUps.Writer.TryWrite(true);
        _moving = Task.Run(() => Move(startAfter, _stop.Token));
    }

    // Raised inside main chain updates, so it only signals.
    private void OnSyncPivotChanged(object? sender, SyncPivotChangedEventArgs e) => _wakeUps.Writer.TryWrite(true);

    private async Task Move(Task startAfter, CancellationToken cancellationToken)
    {
        try
        {
            await startAfter.WaitAsync(cancellationToken);
            while (await _wakeUps.Reader.ReadAsync(cancellationToken))
            {
                try
                {
                    MoveToPivot(cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (_logger.IsError) _logger.Error($"Moving {db.Name} to flat files failed. It stays readable, and the next sync pivot change retries.", e);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Moves the values of canonical blocks at or below the sync pivot, from the history cutoff up, to the historical store.</summary>
    /// <remarks>Values below the cutoff are about to be pruned, so they are not moved.</remarks>
    public void MoveToPivot(CancellationToken cancellationToken)
    {
        ulong end = syncPivotStore.SyncPivot.BlockNumber + 1;
        ulong next = historyCutoff.CutoffBlockNumber ?? 0;
        // The contiguous range whose space is not reclaimed yet. A gap ends it, as the values in there stay.
        (ulong From, ulong To) unreclaimed = (next, next);
        long moved = 0;
        long lastLogged = Stopwatch.GetTimestamp();
        using ArrayPoolList<ulong> heights = new(MaxChunkEntries);
        while (next < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            heights.Clear();
            next = MoveChunk(next, end, heights, cancellationToken);
            if (heights.Count == 0) continue;

            historical.Flush();
            int rangeStart = 0;
            for (int i = 1; i <= heights.Count; i++)
            {
                if (i < heights.Count && heights[i] == heights[i - 1] + 1) continue;

                (ulong from, ulong to) = (heights[rangeStart], heights[i - 1] + 1);
                rangeStart = i;
                // From the database only: what was moved stays in the historical store.
                db.DeleteBlockNumberRange(from, to);
                unreclaimed = (from == unreclaimed.To ? unreclaimed.From : from, to);
                if (to - unreclaimed.From < ReclaimInterval) continue;

                ReclaimRange(unreclaimed.From, to);
                unreclaimed = (to, to);
            }

            moved += heights.Count;
            if (_logger.IsInfo && Stopwatch.GetElapsedTime(lastLogged) >= ProgressInterval)
            {
                lastLogged = Stopwatch.GetTimestamp();
                _logger.Info($"Moving {db.Name} to flat files: {heights[^1]} / {end - 1}");
            }
        }

        if (moved > 0 && _logger.IsInfo) _logger.Info($"Moved {db.Name} of {moved} blocks up to {end - 1} to flat files.");
    }

    /// <param name="heights">Receives the heights whose canonical value is in the historical store.</param>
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

    /// <returns>Whether the canonical value of the height is in the historical store.</returns>
    private bool TryMove(ulong height, out int length)
    {
        length = 0;
        if (!chainLevels.TryGetMainChainBlockWithoutCaching(height, out ValueHash256 blockHash, out _)) return false;
        // Moved by a pass that stopped before it deleted the value.
        if (historical.Contains(height, blockHash)) return true;

        if (!ContainsInDatabase(height, blockHash)) return false;

        using IHistoricalBlobWriter writer = historical.BeginWrite(height);
        // Under the lock, not from the view, which still shows a value that was deleted since.
        using MemoryManager<byte>? payload = GetFromDatabase(height, blockHash);
        if (payload is null) return false;

        length = payload.Memory.Length;
        writer.Write(payload.GetSpan());
        writer.Commit(blockHash);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        syncPivotStore.SyncPivotChanged -= OnSyncPivotChanged;
        await _stop.CancelAsync();
        await _moving;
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
