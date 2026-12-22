// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;

namespace Nethermind.Blockchain.Historical;

/// <summary>The values of a database keyed by block number and hash, with those at or below the sync pivot in a historical store.</summary>
/// <remarks>
/// A database key is the big-endian block number followed by the block hash, so its values are ordered by block number.
/// A value may move from the database to the historical store at any time, so lookups end with a second look there.
/// </remarks>
public sealed class BlockKeyedDb(IDb db, IHistoricalBlobStore historical) : IBlockKeyedStore
{
    public const int KeyLength = sizeof(ulong) + Hash256.Size;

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

    /// <summary>The value the historical store holds for the block, in memory that the caller disposes.</summary>
    public MemoryManager<byte>? GetHistorical(ulong blockNumber, in ValueHash256 blockHash) => historical.Get(blockNumber, blockHash);

    [SkipLocalsInit]
    private MemoryManager<byte>? GetFromDatabase(ulong blockNumber, in ValueHash256 blockHash)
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

    /// <summary>Decodes the values the database holds for a batch of blocks. A missing value leaves the default.</summary>
    public void GetMany<T, TDecoder>(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, Span<T> values, TDecoder decoder)
        where TDecoder : IValueDecoder<T>
    {
        using ArrayPoolSpan<byte> keys = new(blocks.Length * KeyLength);
        for (int i = 0; i < blocks.Length; i++)
        {
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blocks[i].Number, blocks[i].Hash, keys.Slice(i * KeyLength, KeyLength));
        }

        db.GetMany(keys, KeyLength, values, decoder);
    }

    /// <inheritdoc cref="GetMany{T, TDecoder}(ReadOnlySpan{ValueTuple{ulong, ValueHash256}}, Span{T}, TDecoder)"/>
    public void GetMany<T, TDecoder>(ReadOnlySpan<ulong> blockNumbers, ReadOnlySpan<ValueHash256> blockHashes, Span<T> values, TDecoder decoder)
        where TDecoder : IValueDecoder<T>
    {
        using ArrayPoolSpan<byte> keys = new(blockHashes.Length * KeyLength);
        for (int i = 0; i < blockHashes.Length; i++)
        {
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumbers[i], blockHashes[i], keys.Slice(i * KeyLength, KeyLength));
        }

        db.GetMany(keys, KeyLength, values, decoder);
    }

    /// <inheritdoc cref="KeyValueStoreExtensions.PrefetchBlockNumPrefixed"/>
    public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => KeyValueStoreExtensions.PrefetchBlockNumPrefixed(db, blocks);

    public bool Contains(ulong blockNumber, in ValueHash256 blockHash) =>
        historical.Contains(blockNumber, blockHash) || ContainsInDatabase(blockNumber, blockHash) || historical.Contains(blockNumber, blockHash);

    public bool ContainsHistorical(ulong blockNumber, in ValueHash256 blockHash) => historical.Contains(blockNumber, blockHash);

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
        if (!historical.TryWrite(blockNumber, blockHash, value, writeFlags)) WriteToDatabase(blockNumber, blockHash, value, writeFlags);
        return true;
    }

    /// <inheritdoc cref="IBlockKeyedStore.TryWrite"/>
    public bool TryWriteHistorical(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) =>
        historical.TryWrite(blockNumber, blockHash, value, writeFlags);

    /// <inheritdoc cref="IHistoricalBlobStore.TryBeginWrite"/>
    public bool TryBeginHistoricalWrite(ulong blockNumber, in ValueHash256 blockHash, [NotNullWhen(true)] out IHistoricalBlobWriter? writer) =>
        historical.TryBeginWrite(blockNumber, blockHash, out writer);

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
    public ISortedView GetViewBetween(ulong fromInclusive, ulong toExclusive)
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
