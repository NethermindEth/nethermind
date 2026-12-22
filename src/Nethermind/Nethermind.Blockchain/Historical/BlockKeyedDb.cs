// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;

namespace Nethermind.Blockchain.Historical;

/// <summary>The values of a database keyed by block number and hash.</summary>
/// <remarks>A key is the big-endian block number followed by the block hash, so the values are ordered by block number.</remarks>
public sealed class BlockKeyedDb(IDb db) : IBlockKeyedStore
{
    public const int KeyLength = sizeof(ulong) + Hash256.Size;

    /// <inheritdoc/>
    /// <remarks>Pins the value in the database when it can, until the memory is disposed.</remarks>
    [SkipLocalsInit]
    public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash)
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

    /// <summary>The value stored for the block, pinned in the database until <see cref="ReleasePinned"/>.</summary>
    /// <param name="handle">The handle to release, or 0 when there is none.</param>
    [SkipLocalsInit]
    public ReadOnlySpan<byte> GetPinned(ulong blockNumber, in ValueHash256 blockHash, out nint handle)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        if (db is IReadOnlyNativeKeyValueStore native) return native.GetNativeSlice(key, out handle);

        handle = 0;
        return db.Get(key);
    }

    public void ReleasePinned(nint handle)
    {
        if (handle != 0) ((IReadOnlyNativeKeyValueStore)db).DangerousReleaseHandle(handle);
    }

    /// <summary>Decodes the values of a batch of blocks. A missing value leaves the default.</summary>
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

    [SkipLocalsInit]
    public bool Contains(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        return db.KeyExists(key);
    }

    /// <inheritdoc/>
    /// <remarks>Always writes.</remarks>
    [SkipLocalsInit]
    public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        db.PutSpan(key, value, writeFlags);
        return true;
    }

    [SkipLocalsInit]
    public void Delete(ulong blockNumber, in ValueHash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        db.Remove(key);
    }

    /// <inheritdoc cref="KeyValueStoreExtensions.DeleteBlockNumberRange"/>
    public void DeleteRange(ulong fromInclusive, ulong toExclusive) => db.DeleteBlockNumberRange(fromInclusive, toExclusive);

    /// <inheritdoc cref="KeyValueStoreExtensions.ReclaimBlockNumberRange"/>
    public void ReclaimRange(ulong fromInclusive, ulong toExclusive) => db.ReclaimBlockNumberRange(fromInclusive, toExclusive);

    /// <summary>Iterates the keys and values in <c>[fromInclusive, toExclusive)</c>, including entries under other keys there.</summary>
    [SkipLocalsInit]
    public ISortedView GetViewBetween(ulong fromInclusive, ulong toExclusive)
    {
        Span<byte> from = stackalloc byte[KeyLength];
        Span<byte> to = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(fromInclusive, default, from);
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(toExclusive, default, to);
        return ((ISortedKeyValueStore)db).GetViewBetween(from, to);
    }

    public void Flush() => db.FlushOrThrow();

    /// <summary>Syncs the write-ahead log, without flushing the memtables.</summary>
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
