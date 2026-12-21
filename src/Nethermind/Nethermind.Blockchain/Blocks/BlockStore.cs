// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Historical;
using Nethermind.Core.Buffers;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.Blocks;

public class BlockStore : IBlockStore, IClearableCache
{
    public const int CacheSize = 128 + 32;
    private const int NumberPrefixedKeyLength = sizeof(ulong) + Hash256.Size;

    private readonly IDb _blockDb;
    private readonly IHistoricalBlobStore _historicalBlocks;
    private readonly IHeaderDecoder _headerDecoder;
    private readonly BlockDecoder _blockDecoder;
    // A block body is a re-execution input, so the persistence barrier must make it durable before state. Null when off.
    // Holds a sanitized header+body snapshot (not the live block, not encoded bytes): the body RLP depends only
    // on header/txs/uncles/withdrawals, none mutated after processing, so encoding defers to the consumer.
    private readonly DeferredWriteOverlay<Block>? _pending;

    private readonly AssociativeCache<ValueHash256, Block>
        _blockCache = new(CacheSize);

    public BlockStore(
        [KeyFilter(DbNames.Blocks)] IDb blockDb,
        [KeyFilter(DbNames.Blocks)] IHistoricalBlobStore historicalBlocks,
        IHeaderDecoder? headerDecoder = null,
        IDeferredBlockDataWriter? deferredWriter = null,
        IStatePersistenceBarrier? persistenceBarrier = null)
    {
        _blockDb = blockDb;
        _historicalBlocks = historicalBlocks;
        _headerDecoder = headerDecoder ?? new HeaderDecoder();
        _blockDecoder = new(_headerDecoder);

        if (deferredWriter is { Enabled: true })
        {
            _pending = new DeferredWriteOverlay<Block>(deferredWriter, WriteBlock);
            (persistenceBarrier ?? NullStatePersistenceBarrier.Instance).RegisterBlockBodyFlush(() => _blockDb.Flush(onlyWal: true));
        }
    }

    public void SetMetadata(byte[] key, byte[] value) => _blockDb.Set(key, value);

    public byte[]? GetMetadata(byte[] key) => _blockDb.Get(key);

    /// <inheritdoc/>
    /// <remarks>Deliberately does not consult <c>_blockCache</c>: it is a bounded read accelerator whose entries
    /// can be evicted at any time, and it holds blocks that were never written (a preloaded block cached by
    /// <c>UpdateMainChainCore</c>), so a hit there would report a body that is about to vanish. The pending
    /// overlay is durable - its entry is removed only after the write returns. Both key forms are probed, so this
    /// agrees with <see cref="Get"/> on a database predating the block-number prefix.</remarks>
    public bool HasBlock(ulong blockNumber, Hash256 blockHash)
    {
        if (_pending?.Contains(blockHash) == true) return true;

        Span<byte> dbKey = stackalloc byte[40];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, dbKey);
        return _historicalBlocks.Contains(blockNumber, blockHash)
            || _blockDb.KeyExists(dbKey)
            || _blockDb.KeyExists(blockHash.Bytes)
            // Moved there since the first look.
            || _historicalBlocks.Contains(blockNumber, blockHash);
    }

    public void Insert(Block block, WriteFlags writeFlags = WriteFlags.None)
    {
        if (block.Hash is null)
        {
            throw new InvalidOperationException("An attempt to store a block with a null hash.");
        }

        using ArrayPoolSpan<byte> rlp = _blockDecoder.EncodeToArrayPoolSpan(block);
        if (!_historicalBlocks.TryWrite(block.Number, block.Hash, rlp)) _blockDb.Set(block.Number, block.Hash, rlp, writeFlags);
    }

    /// <inheritdoc/>
    /// <remarks>The body is written as it is, so its transactions are not decoded.</remarks>
    public void Insert(BlockHeader header, ReadOnlySpan<byte> body, WriteFlags writeFlags = WriteFlags.None)
    {
        if (header.Hash is null)
        {
            throw new InvalidOperationException("An attempt to store a block with a null hash.");
        }

        RlpReader reader = new(body);
        RlpReader bodyItems = reader.EnterSequence(out _);
        ReadOnlySpan<byte> bodyContent = bodyItems.ReadRaw(bodyItems.Remaining);
        int headerLength = _headerDecoder.GetLength(header, RlpBehaviors.None);
        int contentLength = headerLength + bodyContent.Length;
        if (_historicalBlocks.TryBeginWrite(header.Number, header.Hash, out IHistoricalBlobWriter? historicalWriter))
        {
            using (historicalWriter)
            {
                using ArrayPoolSpan<byte> prefixAndHeader = new(Rlp.LengthOfSequence(contentLength) - bodyContent.Length);
                int headerStart = Rlp.StartSequence(prefixAndHeader, 0, contentLength);
                RlpWriter headerWriter = RlpWriter.ContentWriter(prefixAndHeader.Slice(headerStart, headerLength));
                _headerDecoder.Encode(ref headerWriter, header);
                historicalWriter.Write(prefixAndHeader);
                historicalWriter.Write(bodyContent);
                historicalWriter.Commit(header.Hash);
            }

            return;
        }

        using ArrayPoolSpan<byte> rlp = new(Rlp.LengthOfSequence(contentLength));
        RlpWriter writer = RlpWriter.ContentWriter(rlp);
        RlpSequence sequence = writer.StartSequence(contentLength);
        _headerDecoder.Encode(ref writer, header);
        writer.WriteEncoded(bodyContent);
        writer.EndSequence(sequence);
        _blockDb.Set(header.Number, header.Hash, rlp, writeFlags);
    }

    public void InsertDeferred(Block block)
    {
        if (_pending is null)
        {
            Insert(block);
            return;
        }

        if (block.Hash is null)
        {
            throw new InvalidOperationException("An attempt to store a block with a null hash.");
        }

        // Snapshot header+body only - a distinct instance from the live block, which additionally carries large
        // BAL/account-change structures downstream consumers dispose. No encode or copy here: the body RLP depends
        // solely on header/txs/uncles/withdrawals (none mutated after processing), so encoding defers to the consumer.
        // Carry the pre-encoded transactions (populated when built from an ExecutionPayload) so the consumer reuses
        // them instead of re-encoding every tx; the arrays are immutable encoded bytes, so sharing the reference is safe.
        _pending.Publish(block.Number, block.Hash, new Block(block.Header, block.Body) { EncodedTransactions = block.EncodedTransactions, EncodedSize = block.EncodedSize });
    }

    private void WriteBlock(ulong blockNumber, Hash256 blockHash, Block block)
    {
        // Runs on the deferred-writer consumer: encode here, off the processing path. Always to the database, whose
        // log the persistence barrier syncs.
        using ArrayPoolSpan<byte> rlp = _blockDecoder.EncodeToArrayPoolSpan(block);
        _blockDb.Set(blockNumber, blockHash, rlp, WriteFlags.None);
    }

    public void Delete(ulong blockNumber, Hash256 blockHash)
    {
        if (_pending is not null)
        {
            _pending.Remove(blockHash, () => DeleteFromDb(blockNumber, blockHash));
        }
        else
        {
            DeleteFromDb(blockNumber, blockHash);
        }
    }

    private void DeleteFromDb(ulong blockNumber, Hash256 blockHash)
    {
        _blockCache.Delete(in blockHash.ValueHash256);
        _blockDb.Delete(blockNumber, blockHash);
        _blockDb.Remove(blockHash.Bytes);
        // After the database, so a block that is being moved there is not left behind.
        _historicalBlocks.Delete(blockNumber, blockHash);
    }

    /// <summary>Drops every stored block in <c>[fromInclusive, toExclusive)</c> in one operation, whatever their
    /// hashes and whether or not a chain level lists them.</summary>
    /// <remarks>Reaches only block-number-prefixed keys. A database predating those stores bodies under the bare
    /// 32-byte hash, which <see cref="Get"/> still reads, so it reclaims nothing here and keeps serving blocks below
    /// the announced boundary. Accepted: it needs a node that never resynced since keys gained their prefix.</remarks>
    public void DeleteRange(ulong fromInclusive, ulong toExclusive) => DeleteRanges([(fromInclusive, toExclusive)]);

    /// <inheritdoc/>
    public void DeleteRanges(IReadOnlyList<(ulong FromInclusive, ulong ToExclusive)> ranges)
    {
        bool removedAny = false;
        foreach ((ulong fromInclusive, ulong toExclusive) in ranges)
        {
            if (_pending is not null)
            {
                _pending.RemoveRange(fromInclusive, toExclusive, () => DeleteRangeFromStorage(fromInclusive, toExclusive));
            }
            else
            {
                DeleteRangeFromStorage(fromInclusive, toExclusive);
            }

            removedAny |= fromInclusive < toExclusive;
        }

        if (!removedAny) return;

        // Before the reclaim, not after: keyed by hash so it cannot be narrowed to the range, and a block already off
        // disk must stop being served whatever the reclaim does.
        _blockCache.Clear();
        foreach ((ulong fromInclusive, ulong toExclusive) in ranges)
        {
            if (fromInclusive < toExclusive) _blockDb.ReclaimBlockNumberRange(fromInclusive, toExclusive);
        }
    }

    private void DeleteRangeFromStorage(ulong fromInclusive, ulong toExclusive)
    {
        _blockDb.DeleteBlockNumberRange(fromInclusive, toExclusive);
        _historicalBlocks.DeleteRange(fromInclusive, toExclusive);
    }

    public Block? Get(ulong blockNumber, Hash256 blockHash, RlpBehaviors rlpBehaviors = RlpBehaviors.None, bool shouldCache = false)
    {
        ValueHash256 cacheKey = blockHash.ValueHash256;
        if (_blockCache.TryGet(in cacheKey, out Block? cachedBlock)) return cachedBlock;

        // Served from the pending snapshot - a distinct instance from the live block - until the write lands.
        if (_pending is not null && _pending.TryGet(blockHash, out Block? pendingBlock))
        {
            return pendingBlock;
        }

        Block? block = GetStored(blockNumber, blockHash, rlpBehaviors | RlpBehaviors.ExcludeHashes);
        if (block is null) return null;

        block.Header.Hash = blockHash;
        if (shouldCache) _blockCache.Set(in cacheKey, block);
        return block;
    }

    private Block? GetStored(ulong blockNumber, Hash256 blockHash, RlpBehaviors rlpBehaviors)
    {
        Block? block = GetHistorical(blockNumber, blockHash, rlpBehaviors);
        if (block is not null) return block;

        block = _blockDb.Get(blockNumber, blockHash, _blockDecoder, cache: (AssociativeCache<ValueHash256, Block>?)null, rlpBehaviors: rlpBehaviors, shouldCache: false)
            ?? _blockDb.Get(blockHash, _blockDecoder, cache: (AssociativeCache<ValueHash256, Block>?)null, rlpBehaviors: rlpBehaviors, shouldCache: false);
        if (block is not null) return block;

        // Moved there since the first look.
        return GetHistorical(blockNumber, blockHash, rlpBehaviors);
    }

    private Block? GetHistorical(ulong blockNumber, Hash256 blockHash, RlpBehaviors rlpBehaviors)
    {
        using MemoryManager<byte>? rlp = _historicalBlocks.Get(blockNumber, blockHash);
        if (rlp is null) return null;

        RlpReader reader = new(rlp.GetSpan());
        return _blockDecoder.Decode(ref reader, rlpBehaviors | RlpBehaviors.AllowExtraBytes | RlpBehaviors.TrustedInput);
    }

    public byte[]? GetRlp(ulong blockNumber, Hash256 blockHash)
    {
        // Bytes are needed here, so encode the snapshot on demand - paid only on a rare read of a still-pending block.
        if (_pending is not null && _pending.TryGet(blockHash, out Block? pendingBlock))
        {
            return _blockDecoder.Encode(pendingBlock);
        }

        byte[]? historicalRlp = GetHistoricalRlp(blockNumber, blockHash);
        if (historicalRlp is not null) return historicalRlp;

        Span<byte> dbKey = stackalloc byte[40];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, dbKey);
        byte[]? b = _blockDb.Get(dbKey);
        if (b is not null) return b;
        b = _blockDb.Get(blockHash);
        if (b is not null) return b;

        // Moved there since the first look.
        return GetHistoricalRlp(blockNumber, blockHash);
    }

    private byte[]? GetHistoricalRlp(ulong blockNumber, Hash256 blockHash)
    {
        using MemoryManager<byte>? rlp = _historicalBlocks.Get(blockNumber, blockHash);
        return rlp?.GetSpan().ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Reads the number-prefixed keys in one batch. Pending and historical blocks are taken before the batch, as
    /// <see cref="GetRlp"/> does, so a block whose write lands during the batch is not missed. A block missing from the
    /// batch is read under its bare hash, as a database predating the block-number prefix stores it.</remarks>
    public void GetRlps(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, PooledSegmentedBuffer destination, Span<ReadOnlyMemory<byte>?> rlps)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(rlps.Length, blocks.Length);
        using ArrayPoolListRef<(int Index, ReadOnlyMemory<byte> Rlp)> found = new(0);
        for (int i = 0; i < blocks.Length; i++)
        {
            if (_pending is not null && _pending.TryGet(in blocks[i].Hash, out Block? pendingBlock))
            {
                found.Add((i, destination.Add(_blockDecoder.Encode(pendingBlock))));
            }
            else if (AddHistorical(blocks[i], destination) is { } historicalRlp)
            {
                found.Add((i, historicalRlp));
            }
        }

        if (found.Count < blocks.Length) GetStoredRlps(blocks, destination, rlps);
        foreach ((int index, ReadOnlyMemory<byte> rlp) in found.AsSpan()) rlps[index] = rlp;
        for (int i = 0; i < rlps.Length; i++)
        {
            if (rlps[i] is null && _blockDb.Get(blocks[i].Hash.Bytes) is { Length: > 0 } rlp) rlps[i] = destination.Add(rlp);
            // Moved there since the first look.
            if (rlps[i] is null) rlps[i] = AddHistorical(blocks[i], destination);
        }
    }

    private ReadOnlyMemory<byte>? AddHistorical((ulong Number, ValueHash256 Hash) block, PooledSegmentedBuffer destination)
    {
        using MemoryManager<byte>? rlp = _historicalBlocks.Get(block.Number, block.Hash);
        if (rlp is null) return null;
        return destination.Add(rlp.GetSpan());
    }

    private void GetStoredRlps(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, PooledSegmentedBuffer destination, Span<ReadOnlyMemory<byte>?> rlps)
    {
        using ArrayPoolSpan<byte> keys = new(blocks.Length * NumberPrefixedKeyLength);
        for (int i = 0; i < blocks.Length; i++)
        {
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blocks[i].Number, blocks[i].Hash, keys.Slice(i * NumberPrefixedKeyLength, NumberPrefixedKeyLength));
        }

        _blockDb.GetMany(keys, NumberPrefixedKeyLength, rlps, new AddingDecoder(destination));
    }

    /// <remarks>An empty value reads as missing, as <see cref="GetOwnedRlp"/> reads it.</remarks>
    private readonly struct AddingDecoder(PooledSegmentedBuffer destination) : IValueDecoder<ReadOnlyMemory<byte>?>
    {
        public ReadOnlyMemory<byte>? Decode(ReadOnlySpan<byte> buffer) => buffer.IsEmpty ? (ReadOnlyMemory<byte>?)null : destination.Add(buffer);
    }

    /// <inheritdoc/>
    public MemoryManager<byte>? GetOwnedRlp(ulong blockNumber, Hash256 blockHash)
    {
        if (_pending is not null && _pending.TryGet(blockHash, out Block? pendingBlock))
        {
            return ArrayMemoryManager.From(_blockDecoder.Encode(pendingBlock));
        }

        return ReadStoredBlock(blockNumber, blockHash);
    }

    private MemoryManager<byte>? ReadStoredBlock(ulong blockNumber, Hash256 blockHash)
    {
        MemoryManager<byte>? rlp = _historicalBlocks.Get(blockNumber, blockHash);
        if (rlp is not null) return rlp;

        Span<byte> dbKey = stackalloc byte[40];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, blockHash, dbKey);
        rlp = ReadBlockMemory(_blockDb, dbKey);
        if (rlp is not null) return rlp;
        rlp = ReadBlockMemory(_blockDb, blockHash.Bytes);
        if (rlp is not null) return rlp;

        // Moved there since the first look.
        return _historicalBlocks.Get(blockNumber, blockHash);
    }

    /// <inheritdoc/>
    /// <remarks>Skips the prefetch when the last block is already cached.</remarks>
    public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) =>
        KeyValueStoreExtensions.PrefetchBlockNumPrefixed(_blockDb, blocks);

    public ReceiptRecoveryBlock? GetReceiptRecoveryBlock(ulong blockNumber, Hash256 blockHash)
    {
        ValueHash256 cacheKey = blockHash.ValueHash256;
        if (_blockCache.TryGet(in cacheKey, out Block? cachedBlock) && cachedBlock is not null)
        {
            return new ReceiptRecoveryBlock(cachedBlock);
        }

        if (_pending is not null && _pending.TryGet(blockHash, out Block? pendingBlock))
        {
            return new ReceiptRecoveryBlock(pendingBlock);
        }

        MemoryManager<byte>? memoryOwner = ReadStoredBlock(blockNumber, blockHash);
        if (memoryOwner is null) return null;

        ReceiptRecoveryBlock? block = null;
        try
        {
            block = _blockDecoder.DecodeToReceiptRecoveryBlock(memoryOwner, memoryOwner.Memory, RlpBehaviors.ExcludeHashes);
            if (block is not null) block.Value.Header.Hash = blockHash;
            return block;
        }
        finally
        {
            if (block is null) ((IMemoryOwner<byte>)memoryOwner).Dispose();
        }
    }

    private static MemoryManager<byte>? ReadBlockMemory(IDb blockDb, ReadOnlySpan<byte> key)
    {
        if (blockDb is not IReadOnlyNativeKeyValueStore native) return blockDb.GetOwnedMemory(key);

        ReadOnlySpan<byte> bytes = native.GetNativeSlice(key, out nint handle);
        try
        {
            if (bytes.IsEmpty) return null;
            if (handle == 0) return ArrayMemoryManager.From(bytes.ToArray());

            PinnedBlockMemory owner = new(native, handle, bytes);
            handle = 0;
            return owner;
        }
        finally
        {
            if (handle != 0) native.DangerousReleaseHandle(handle);
        }
    }

    // A nonzero native lease keeps the pointer valid until disposal.
    private sealed unsafe class PinnedBlockMemory(IReadOnlyNativeKeyValueStore db, nint handle, ReadOnlySpan<byte> bytes) : MemoryManager<byte>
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

    public void Cache(Block block)
    {
        Hash256 blockHash = block.GetOrCalculateHash();
        ValueHash256 cacheKey = blockHash.ValueHash256;
        Block cachedBlock = _pending is not null && _pending.TryGet(blockHash, out Block? pendingBlock)
            ? pendingBlock
            // Cache a sanitized copy to avoid retaining large BAL/account-change structures without mutating
            // the original block, which downstream consumers may still use and dispose.
            : new Block(block.Header, block.Body) { EncodedSize = block.EncodedSize };

        _blockCache.Set(in cacheKey, cachedBlock);
    }

    public void Flush()
    {
        _blockDb.FlushOrThrow();
        _historicalBlocks.Flush();
    }

    void IClearableCache.ClearCache() => _blockCache.Clear();
}
