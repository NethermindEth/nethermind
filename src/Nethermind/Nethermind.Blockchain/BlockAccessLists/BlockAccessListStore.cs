// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Historical;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;

namespace Nethermind.Blockchain.BlockAccessLists;

public class BlockAccessListStore : IBlockAccessListStore
{
    private const int KeyLength = 40;

    /// <inheritdoc/>
    public Lock WriteLock { get; } = new();

    private readonly IDb _balDb;
    private readonly IHistoricalBlobStore _historicalBals;
    private readonly BlockAccessListDecoder _balDecoder;
    // Like a block body, a lost BAL cannot be regenerated, so the barrier must make it durable before state. Null when off.
    private readonly DeferredWriteOverlay<byte[]>? _pending;

    public BlockAccessListStore(
        [KeyFilter(DbNames.BlockAccessLists)] IDb balDb,
        [KeyFilter(DbNames.BlockAccessLists)] IHistoricalBlobStore historicalBals,
        BlockAccessListDecoder? decoder = null,
        IDeferredBlockDataWriter? deferredWriter = null,
        IStatePersistenceBarrier? persistenceBarrier = null)
    {
        _balDb = balDb;
        _historicalBals = historicalBals;
        _balDecoder = decoder ?? new();

        if (deferredWriter is { Enabled: true })
        {
            _pending = new DeferredWriteOverlay<byte[]>(deferredWriter, (number, hash, rlp) => InsertToDb(number, hash, rlp));
            (persistenceBarrier ?? NullStatePersistenceBarrier.Instance).RegisterFlush(() => _balDb.Flush(onlyWal: true));
        }
    }

    public void Insert(ulong blockNumber, Hash256 blockHash, ReadOnlyBlockAccessList bal)
    {
        using ArrayPoolSpan<byte> rlp = _balDecoder.EncodeToArrayPoolSpan(bal);
        Insert(blockNumber, blockHash, (ReadOnlySpan<byte>)rlp);
    }

    public void Insert(ulong blockNumber, Hash256 blockHash, byte[] encodedBal) => Insert(blockNumber, blockHash, encodedBal.AsSpan());

    public void Insert(ulong blockNumber, Hash256 blockHash, scoped ReadOnlySpan<byte> encodedBal)
    {
        if (!_historicalBals.TryWrite(blockNumber, blockHash, encodedBal)) InsertToDb(blockNumber, blockHash, encodedBal);
    }

    /// <remarks>Also takes the deferred writes, as the persistence barrier syncs only the log of the database.</remarks>
    [SkipLocalsInit]
    private void InsertToDb(ulong blockNumber, Hash256 blockHash, scoped ReadOnlySpan<byte> encodedBal)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        _balDb.PutSpan(key, encodedBal);
    }

    public void InsertFromBlockDeferred(Block block)
    {
        if (_pending is null)
        {
            ((IBlockAccessListStore)this).InsertFromBlock(block);
            return;
        }

        Hash256 blockHash = block.Hash ?? throw new ArgumentException("Block hash is required to persist a block access list.", nameof(block));

        // Reuse the block's owned encoding. The fallback must also be owned because the overlay and its
        // non-owning read views can outlive this call, so a pool-rented buffer could be returned too early.
        byte[]? rlp = block.EncodedBlockAccessList is { } encoded ? encoded
            : block.BlockAccessList is { } bal && !Exists(block.Number, blockHash) ? BlockAccessListDecoder.EncodeToBytes(bal)
            : null;

        block.GeneratedBlockAccessList = null;
        block.EncodedBlockAccessList = null;

        if (rlp is null) return;

        _pending.Publish(block.Number, blockHash, rlp);
    }

    [SkipLocalsInit]
    public MemoryManager<byte>? GetRlp(ulong blockNumber, Hash256 blockHash)
    {
        MemoryManager<byte>? rlp = GetPendingOrHistorical(blockNumber, blockHash);
        if (rlp is not null) return rlp;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        rlp = _balDb.GetOwnedMemory(key);
        if (rlp is not null) return rlp;

        // Moved there since the first look.
        return _historicalBals.Get(blockNumber, blockHash);
    }

    private MemoryManager<byte>? GetPendingOrHistorical(ulong blockNumber, in ValueHash256 blockHash)
    {
        // Non-owning wrapper: disposing the returned manager must not free the still-pending overlay buffer.
        if (_pending is not null && _pending.TryGet(in blockHash, out byte[] pendingRlp)) return ArrayMemoryManager.From(pendingRlp);

        return _historicalBals.Get(blockNumber, blockHash);
    }

    /// <inheritdoc/>
    public void AppendRlps(ReadOnlySpan<ulong> blockNumbers, ReadOnlySpan<ValueHash256> blockHashes, ArrayPoolList<byte> destination, Span<Range?> ranges) =>
        AppendRlps(blockNumbers, blockHashes, destination, ranges, long.MaxValue);

    /// <inheritdoc/>
    /// <remarks>
    /// Appends the lists in the order of <paramref name="blockHashes"/>. Each run of lists stored in the database, between
    /// pending and historical lists, is read in one batch.
    /// </remarks>
    public int AppendRlps(ReadOnlySpan<ulong> blockNumbers, ReadOnlySpan<ValueHash256> blockHashes, ArrayPoolList<byte> destination, Span<Range?> ranges, long byteLimit)
    {
        AppendingDecoder decoder = new(destination, destination.Count, Math.Max(byteLimit, 0));
        using ArrayPoolSpan<byte> keys = new(blockHashes.Length * KeyLength);
        int runStart = 0;
        // The run at the end is appended at the index after the last list.
        for (int i = 0; i <= blockHashes.Length; i++)
        {
            using MemoryManager<byte>? rlp = i < blockHashes.Length ? GetPendingOrHistorical(blockNumbers[i], blockHashes[i]) : null;
            if (i < blockHashes.Length && rlp is null)
            {
                KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumbers[i], blockHashes[i], keys.Slice((i - runStart) * KeyLength, KeyLength));
                continue;
            }

            int appended = AppendStored(keys, blockNumbers[runStart..i], blockHashes[runStart..i], destination, ranges[runStart..i], decoder) + runStart;
            if (appended < i)
            {
                if (decoder.LimitExceeded) return appended;

                // Goes back to a list that moved to the historical store after it was looked up there.
                runStart = appended;
                i = appended - 1;
                continue;
            }

            if (rlp is null) break;

            ranges[i] = decoder.Decode(rlp.GetSpan());
            if (ranges[i] is { } range && range.Equals(AppendingDecoder.Skipped)) return i;

            runStart = i + 1;
            if (decoder.LimitExceeded) return runStart;
        }

        return blockHashes.Length;
    }

    /// <returns>How many lists of the run have their range set. The next one is over the limit or in the historical store.</returns>
    private int AppendStored(ReadOnlySpan<byte> keys, ReadOnlySpan<ulong> blockNumbers, ReadOnlySpan<ValueHash256> blockHashes, ArrayPoolList<byte> destination, Span<Range?> ranges, AppendingDecoder decoder)
    {
        if (ranges.IsEmpty) return 0;

        int end = destination.Count;
        _balDb.GetMany<Range?, AppendingDecoder>(keys[..(ranges.Length * KeyLength)], KeyLength, ranges, decoder);
        for (int i = 0; i < ranges.Length; i++)
        {
            if (ranges[i] is { } range)
            {
                if (range.Equals(AppendingDecoder.Skipped)) return i;
                end = range.End.Value;
            }
            else if (_historicalBals.Contains(blockNumbers[i], blockHashes[i]))
            {
                destination.Truncate(end);
                return i;
            }
        }

        return ranges.Length;
    }

    /// <remarks>
    /// An empty value reads as missing, as <see cref="IReadOnlyKeyValueStore.GetOwnedMemory"/> reads it. When the bytes
    /// appended from <paramref name="first"/> pass <paramref name="byteLimit"/>, the next lists are <see cref="Skipped"/>.
    /// The limit is not negative, so the first list is always appended and each call makes progress.
    /// </remarks>
    private readonly struct AppendingDecoder(ArrayPoolList<byte> destination, int first = 0, long byteLimit = long.MaxValue)
        : IValueDecoder<Range?>
    {
        /// <summary>Marks a list that is not appended. An appended list never gets a range from the end.</summary>
        public static readonly Range Skipped = ^0..^0;

        public bool LimitExceeded => destination.Count - first > byteLimit;

        public Range? Decode(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty) return null;
            if (LimitExceeded) return Skipped;

            int start = destination.Count;
            destination.AddRange(buffer);
            return new Range(start, destination.Count);
        }
    }

    [SkipLocalsInit]
    public bool Exists(ulong blockNumber, Hash256 blockHash)
    {
        if (_pending?.Contains(blockHash) == true) return true;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        return _historicalBals.Contains(blockNumber, blockHash)
            || _balDb.KeyExists(key)
            // Moved there since the first look.
            || _historicalBals.Contains(blockNumber, blockHash);
    }

    public ReadOnlyBlockAccessList? Get(ulong blockNumber, Hash256 blockHash)
    {
        using MemoryManager<byte>? rlp = GetRlp(blockNumber, blockHash);
        return rlp is null ? null : _balDecoder.Decode(rlp.Memory.Span, RlpBehaviors.TrustedInput);
    }

    [SkipLocalsInit]
    public void Delete(ulong blockNumber, Hash256 blockHash)
    {
        if (_pending is not null)
        {
            _pending.Remove(blockHash, () => Remove(blockNumber, blockHash));
        }
        else
        {
            Remove(blockNumber, blockHash);
        }
    }

    /// <summary>Drops every access list in <c>[fromInclusive, toExclusive)</c> in one operation, draining the
    /// deferred overlay for the range under its own lock so a queued write cannot resurrect one.</summary>
    public void DeleteRange(ulong fromInclusive, ulong toExclusive)
    {
        lock (WriteLock)
        {
            if (_pending is not null)
            {
                _pending.RemoveRange(fromInclusive, toExclusive, () => RemoveRange(fromInclusive, toExclusive));
            }
            else
            {
                RemoveRange(fromInclusive, toExclusive);
            }
        }

        _balDb.ReclaimBlockNumberRange(fromInclusive, toExclusive);
    }

    public void Flush()
    {
        _balDb.FlushOrThrow();
        _historicalBals.Flush();
    }

    [SkipLocalsInit]
    private void Remove(ulong blockNumber, Hash256 blockHash)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, key);
        _balDb.Remove(key);
        // After the database, so a list that is being moved there is not left behind.
        _historicalBals.Delete(blockNumber, blockHash);
    }

    private void RemoveRange(ulong fromInclusive, ulong toExclusive)
    {
        _balDb.DeleteBlockNumberRange(fromInclusive, toExclusive);
        _historicalBals.DeleteRange(fromInclusive, toExclusive);
    }
}
