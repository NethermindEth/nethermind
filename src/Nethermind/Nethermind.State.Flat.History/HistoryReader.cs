// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.State.Flat.History;

/// <summary>
/// Reads finalized historical state "as of block B" from the history columns. Serves block-parameter reads below
/// the finalization barrier, where the per-block snapshots have already been pruned.
/// </summary>
/// <remarks>v2 floor-seeks and needs no fallback; v3 forward-seeks and falls through to the persisted flat
/// column - see <see cref="HistoryStoreV3"/>.</remarks>
public sealed class HistoryReader
{
    // Slim-format account RLP is at most nonce + balance + two 32-byte hashes; 256 bytes is ample headroom.
    private const int AccountValueBufferSize = 256;

    // Ranges per multi-range scan, which bounds the scratch of one batch.
    private const int PrefetchBatchSize = 128;

    // 262,144 entries per domain; a whole-block trace reads about 2,800 distinct keys.
    private const int ReadCacheSetsBits = 17;

    private readonly HistoryStore? _accountHistory;
    private readonly HistoryStore? _storageHistory;
    private readonly HistoryStoreV3? _accountHistoryV3;
    private readonly HistoryStoreV3? _storageHistoryV3;
    private readonly IDb? _persistedAccounts;
    private readonly IDb? _persistedStorage;
    private readonly StorageClearStore _storageClears;
    private readonly HistoryAvailability _availability;
    private readonly bool _rlpWrapSlots;
    private readonly bool _isV3;

    // The state as of a covered block never changes, so one result serves every scope and request at that block:
    // repeated traces of a block, single-transaction traces and calls at past blocks. Created on the first store, so
    // a node that serves no historical reads does not hold it.
    private ReadCache? _reads;
    private readonly Lock _readsCreation = new();
    private long _cachedRecords;

    public HistoryReader(IColumnsDb<FlatDbColumns> db, IColumnsDb<FlatHistoryColumns> history, HistoryAvailability availability, HistoryRowFormat rowFormat, ILogManager logManager)
    {
        ArgumentNullException.ThrowIfNull(history);
        ILogger logger = logManager.GetClassLogger<HistoryReader>();
        _rlpWrapSlots = BasePersistence.ResolveSlotEncoding(
            db,
            (ISortedKeyValueStore)db.GetColumnDb(FlatDbColumns.Storage),
            logger);
        _storageClears = new StorageClearStore(history.GetColumnDb(FlatHistoryColumns.StorageClears));
        _availability = availability;
        _availability.VerifyFormat();

        // From config, not the on-disk stamp: a new windowed DB has no stamp until its writer's first capture.
        _isV3 = rowFormat.IsV3;
        if (_isV3)
        {
            _accountHistoryV3 = new HistoryStoreV3(history.GetColumnDb(FlatHistoryColumns.AccountHistory));
            _storageHistoryV3 = new HistoryStoreV3(history.GetColumnDb(FlatHistoryColumns.StorageHistory));
            _persistedAccounts = db.GetColumnDb(FlatDbColumns.Account);
            _persistedStorage = db.GetColumnDb(FlatDbColumns.Storage);
        }
        else
        {
            _accountHistory = new HistoryStore(history.GetColumnDb(FlatHistoryColumns.AccountHistory), logger);
            _storageHistory = new HistoryStore(history.GetColumnDb(FlatHistoryColumns.StorageHistory), logger);
        }
    }

    /// <summary>Whether contiguous history has been captured up to and including <paramref name="block"/>.</summary>
    public bool HasHistoryForBlock(ulong block) => _availability.IsCovered(block);

    /// <summary>At or below the watermark, at or above the floor, and root-matching, so EIP-1898 rejects a
    /// non-canonical hash.</summary>
    public bool IsAvailable(in StateId state) => _availability.Matches(state.BlockNumber, state.StateRoot);

    /// <summary>Covered by the watermark but below the floor - pruned under Rolling, never captured under SinceBlock;
    /// distinct from never covered.</summary>
    public bool IsPrunedBelowFloor(ulong block) => _availability.IsCovered(block) && _availability.IsBelowGlobalFloor(block);

    /// <summary>Covered and root-matching, independent of the general floor, for a per-slice bundle to
    /// re-verify canonicity.</summary>
    public bool IsCoveredAndRootMatches(in StateId state) => _availability.IsCoveredAndRootMatches(state.BlockNumber, state.StateRoot);

    /// <summary>Whether <paramref name="block"/> sits below the published general (all-keys) retention floor.</summary>
    public bool IsBelowGlobalFloor(ulong block) => _availability.IsBelowGlobalFloor(block);

    /// <summary>Every configured slice scope, for a restricted bundle's in-memory gate. Internal because the
    /// array and its keys are shared and mutable.</summary>
    internal ScopeFloor[] GetSliceScopesArray() => _availability.GetScopesArray();

    /// <summary>Resolves the account as of <paramref name="block"/>. False when it did not exist there.</summary>
    public bool TryGetAccount(ulong block, Address address, out AccountStruct account) => TryGetAccount(block, address, out account, null);

    internal bool TryGetAccount(ulong block, Address address, out AccountStruct account, ReadScope? scope)
    {
        Account? found = GetAccount(block, address, scope);
        account = found?.ToStruct() ?? default;
        return found is not null;
    }

    /// <summary>Resolves the account as of <paramref name="block"/>; null when it did not exist there.</summary>
    internal Account? GetAccount(ulong block, Address address, ReadScope? scope)
    {
        long records = SyncRecordsGeneration();
        AccountAtBlock key = new(block, address);
        ReadCache? reads = Volatile.Read(ref _reads);
        if (reads is not null && reads.Accounts.TryGetValue(in key, out Account? cached)) return cached;

        bool covered = _availability.IsCovered(block);
        Account? account = ReadAccount(block, address, out AccountStruct value, scope) ? value.ToAccount() : null;
        if (IsSettled(covered, records))
        {
            (reads ?? CreateReads()).Accounts.Set(in key, account);
            DropIfRestartedDuring(records);
        }

        return account;
    }

    [SkipLocalsInit]
    private bool ReadAccount(ulong block, Address address, out AccountStruct account, ReadScope? scope)
    {
        ValueHash256 accountPath = address.ToAccountPath;
        ReadOnlySpan<byte> flatKey = accountPath.Bytes;

        Span<byte> valueBuffer = stackalloc byte[AccountValueBufferSize];
        int written = _isV3
            ? TryGetAccountV3(block, flatKey, valueBuffer, scope)
            : _accountHistory!.TryGetAt(block, flatKey, valueBuffer);
        return TryDecodeAccount(valueBuffer, written, out account);
    }

    private static bool TryDecodeAccount(ReadOnlySpan<byte> valueBuffer, int written, out AccountStruct account)
    {
        if (written <= 0) // -1 = no such row; 0 = deletion tombstone, or a live-column miss under v3
        {
            account = default;
            return false;
        }

        RlpReader context = new(valueBuffer[..written]);
        return AccountDecoder.Slim.TryDecodeStruct<OffFlag>(ref context, out account);
    }

    /// <remarks>A found row is always the answer. A miss falls through to the live column, and a capture round can
    /// commit in between; the second seek settles that, since a row commits before the persist superseding it. It is
    /// worth only when a capture actually landed, so the generation sampled before the first seek gates it.</remarks>
    [SkipLocalsInit]
    private int TryGetAccountV3(ulong block, ReadOnlySpan<byte> flatKey, Span<byte> valueBuffer, ReadScope? scope)
    {
        long generation = _availability.CaptureGeneration;

        int written = _accountHistoryV3!.TryGetValueBeforeNextChange(block, flatKey, valueBuffer, out _, scope?.Accounts, generation);
        if (written >= 0) return written;

        Span<byte> liveBuffer = stackalloc byte[AccountValueBufferSize];
        int live = _persistedAccounts!.Get(HistoryKeyLayout.ToFlatStateKey(flatKey), liveBuffer);

        if (_availability.HasCapturedSince(generation))
        {
            written = _accountHistoryV3.TryGetValueBeforeNextChange(block, flatKey, valueBuffer, out _, scope?.Accounts, _availability.CaptureGeneration);
            if (written >= 0) return written;
        }

        if (live > 0) liveBuffer[..live].CopyTo(valueBuffer);
        return live;
    }

    /// <summary>Resolves the slot as of <paramref name="block"/>. False when it was unset there.</summary>
    public bool TryGetStorage(ulong block, Address address, in UInt256 index, out UInt256 value) =>
        TryGetStorage(block, address, index, out value, clearsCache: null);

    /// <param name="clearsCache">Skips the per-slot destruct probes for an account with no clear markers.</param>
    internal bool TryGetStorage(ulong block, Address address, in UInt256 index, out UInt256 value, StorageClearsScopeCache? clearsCache, ReadScope? scope = null)
    {
        long records = SyncRecordsGeneration();
        SlotAtBlock key = new(block, address, index);
        ReadCache? reads = Volatile.Read(ref _reads);
        if (reads is not null && reads.Slots.TryGetValue(in key, out CachedSlot cached))
        {
            value = cached.Value;
            return cached.Exists;
        }

        bool covered = _availability.IsCovered(block);
        bool exists = ReadStorage(block, address, index, out value, clearsCache, scope);
        if (IsSettled(covered, records))
        {
            (reads ?? CreateReads()).Slots.Set(in key, new CachedSlot(exists, value));
            DropIfRestartedDuring(records);
        }

        return exists;
    }

    [SkipLocalsInit]
    private bool ReadStorage(ulong block, Address address, in UInt256 index, out UInt256 value, StorageClearsScopeCache? clearsCache, ReadScope? scope)
    {
        ValueHash256 addrHash = address.ToAccountPath;
        ValueHash256 slotHash = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(index, ref slotHash);
        ReadOnlySpan<byte> flatKey = BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(
            stackalloc byte[BaseFlatPersistence.StorageKeyLength], addrHash, slotHash);

        Span<byte> valueBuffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];

        if (_isV3)
        {
            // Seek, live only on a miss, then seek again only if a capture landed - see TryGetAccountV3's remarks.
            long generation = _availability.CaptureGeneration;
            int written = _storageHistoryV3!.TryGetValueBeforeNextChange(block, flatKey, valueBuffer, out ulong rowBlock, scope?.Storage, generation);
            if (written < 0)
            {
                Span<byte> liveBuffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
                int live = _persistedStorage!.Get(flatKey, liveBuffer);

                if (_availability.HasCapturedSince(generation))
                {
                    written = _storageHistoryV3.TryGetValueBeforeNextChange(block, flatKey, valueBuffer, out rowBlock, scope?.Storage, _availability.CaptureGeneration);
                }

                if (written < 0)
                {
                    rowBlock = ulong.MaxValue;
                    if (live > 0) liveBuffer[..live].CopyTo(valueBuffer);
                    written = live;
                }
            }

            return ResolveStorageV3(block, addrHash, valueBuffer, written, rowBlock, clearsCache, out value);
        }

        int v2Written = _storageHistory!.TryGetAt(block, flatKey, valueBuffer, out ulong changedAtBlock);
        return ResolveStorageV2(block, addrHash, valueBuffer, v2Written, changedAtBlock, clearsCache, out value);
    }

    /// <param name="rowBlock">The block of the history row read, <see cref="ulong.MaxValue"/> for the live value.</param>
    /// <exception cref="StateUnavailableException">An over-cap destruct above <paramref name="block"/> left no per-slot rows.</exception>
    private bool ResolveStorageV3(ulong block, in ValueHash256 addrHash, ReadOnlySpan<byte> valueBuffer, int written, ulong rowBlock,
        StorageClearsScopeCache? clearsCache, out UInt256 value)
    {
        // An over-cap destruct left no per-slot rows, so fail closed rather than omit slots.
        bool poisoned = clearsCache is not null
            ? clearsCache.TryGetPoisonedClearAbove(addrHash, _storageClears, _availability, block, out ulong poisonBlock)
            : _storageClears.TryGetPoisonedClearAbove(addrHash.Bytes, block, out poisonBlock);
        if (poisoned && rowBlock > poisonBlock)
            throw new StateUnavailableException(
                $"Storage history for account {addrHash} above block {block} was not fully captured (a self-destruct " +
                "exceeded the per-slot enumeration cap) - the exact value cannot be determined.");

        if (written <= 0) { value = default; return false; }
        value = DecodeSlotValue(valueBuffer[..written]);
        return true;
    }

    private bool ResolveStorageV2(ulong block, in ValueHash256 addrHash, ReadOnlySpan<byte> valueBuffer, int v2Written, ulong changedAtBlock,
        StorageClearsScopeCache? clearsCache, out UInt256 value)
    {
        if (v2Written <= 0) // -1 = never changed at/before block, 0 = cleared tombstone
        {
            value = default;
            return false;
        }

        // A destruct between the last write and the read block kills the value, leaving no per-slot tombstone.
        ReadOnlySpan<byte> accountKey = addrHash.Bytes;
        bool mayHaveClear = clearsCache?.HasAnyClearUpTo(addrHash, accountKey, _storageClears, block) ?? true;
        if (mayHaveClear && _storageClears.HasClearInRange(accountKey, changedAtBlock, block))
        {
            value = default;
            return false;
        }

        value = DecodeSlotValue(valueBuffer[..v2Written]);
        return true;
    }

    /// <summary>Reads the <paramref name="accounts"/> and <paramref name="slots"/> as of <paramref name="block"/> into the
    /// read cache, each column's history rows through multi-range scans, so later reads at <paramref name="block"/> find them there.</summary>
    /// <remarks>Best effort: a key whose answer is not final, such as one a capture raced or a poisoned slot, is left to its own read.</remarks>
    internal void Prefetch(ulong block, ReadOnlySpan<Address> accounts, ReadOnlySpan<StorageCell> slots, StorageClearsScopeCache? clearsCache,
        bool useAsyncIo, CancellationToken cancellationToken)
    {
        long records = SyncRecordsGeneration();
        // Only an answer for a covered block is cached, so for any other block the reads would be wasted.
        if (!_availability.IsCovered(block)) return;

        ReadCache reads = Volatile.Read(ref _reads) ?? CreateReads();
        for (int start = 0; start < accounts.Length && !cancellationToken.IsCancellationRequested; start += PrefetchBatchSize)
            PrefetchAccounts(block, accounts.Slice(start, Math.Min(PrefetchBatchSize, accounts.Length - start)), reads, records, useAsyncIo);

        for (int start = 0; start < slots.Length && !cancellationToken.IsCancellationRequested; start += PrefetchBatchSize)
            PrefetchSlots(block, slots.Slice(start, Math.Min(PrefetchBatchSize, slots.Length - start)), reads, records, clearsCache, useAsyncIo);

        DropIfRestartedDuring(records);
    }

    [SkipLocalsInit]
    private void PrefetchAccounts(ulong block, ReadOnlySpan<Address> accounts, ReadCache reads, long records, bool useAsyncIo)
    {
        const int keyLength = HistoryKeyLayout.AccountKeyLength;
        byte[] keys = ArrayPool<byte>.Shared.Rent(accounts.Length * keyLength * 2);
        byte[] values = ArrayPool<byte>.Shared.Rent(accounts.Length * AccountValueBufferSize);
        try
        {
            Span<int> order = stackalloc int[accounts.Length];
            int count = 0;
            for (int i = 0; i < accounts.Length; i++)
            {
                if (reads.Accounts.TryGetValue(new AccountAtBlock(block, accounts[i]), out _)) continue;
                accounts[i].ToAccountPath.Bytes.CopyTo(keys.AsSpan(count * keyLength, keyLength));
                order[count++] = i;
            }

            Span<byte> sorted = keys.AsSpan(accounts.Length * keyLength);
            count = SortUnique(keys, keyLength, order[..count], sorted);
            if (count == 0) return;

            Span<int> lengths = stackalloc int[count];
            Span<ulong> blocks = stackalloc ulong[count];
            long generation = _availability.CaptureGeneration;
            ReadOnlySpan<byte> sortedKeys = sorted[..(count * keyLength)];
            if (_isV3)
                _accountHistoryV3!.TryGetValueBeforeNextChangeBatch(block, sortedKeys, keyLength, values, AccountValueBufferSize, lengths, blocks, useAsyncIo);
            else
                _accountHistory!.TryGetAtBatch(block, sortedKeys, keyLength, values, AccountValueBufferSize, lengths, blocks, useAsyncIo);

            for (int i = 0; i < count; i++)
            {
                Span<byte> value = values.AsSpan(i * AccountValueBufferSize, AccountValueBufferSize);
                int written = lengths[i];
                if (_isV3 && written < 0)
                {
                    // As TryGetAccountV3: a miss is the live value unless a capture landed since the scan began.
                    written = _persistedAccounts!.Get(HistoryKeyLayout.ToFlatStateKey(sortedKeys.Slice(i * keyLength, keyLength)), value);
                    if (_availability.HasCapturedSince(generation)) continue;
                }

                Account? account = TryDecodeAccount(value, written, out AccountStruct found) ? found.ToAccount() : null;
                if (!IsSettled(coveredBeforeRead: true, records)) return;
                reads.Accounts.Set(new AccountAtBlock(block, accounts[order[i]]), account);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(values);
            ArrayPool<byte>.Shared.Return(keys);
        }
    }

    [SkipLocalsInit]
    private void PrefetchSlots(ulong block, ReadOnlySpan<StorageCell> slots, ReadCache reads, long records, StorageClearsScopeCache? clearsCache, bool useAsyncIo)
    {
        const int keyLength = BaseFlatPersistence.StorageKeyLength;
        const int stride = BaseFlatPersistence.RlpSlotValueBufferSize;
        byte[] keys = ArrayPool<byte>.Shared.Rent(slots.Length * keyLength * 2);
        byte[] values = ArrayPool<byte>.Shared.Rent(slots.Length * stride);
        ValueHash256[] addrHashes = ArrayPool<ValueHash256>.Shared.Rent(slots.Length);
        try
        {
            Span<int> order = stackalloc int[slots.Length];
            int count = 0;
            Address? lastAddress = null;
            ValueHash256 addrHash = default;
            for (int i = 0; i < slots.Length; i++)
            {
                ref readonly StorageCell cell = ref slots[i];
                if (reads.Slots.TryGetValue(new SlotAtBlock(block, cell.Address, cell.Index), out _)) continue;

                // Callers pass an account's slots together, so its hash is computed once.
                if (!ReferenceEquals(cell.Address, lastAddress))
                {
                    lastAddress = cell.Address;
                    addrHash = cell.Address.ToAccountPath;
                }

                ValueHash256 slotHash = ValueKeccak.Zero;
                StorageTree.ComputeKeyWithLookup(cell.Index, ref slotHash);
                BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(keys.AsSpan(count * keyLength, keyLength), addrHash, slotHash);
                addrHashes[i] = addrHash;
                order[count++] = i;
            }

            Span<byte> sorted = keys.AsSpan(slots.Length * keyLength);
            count = SortUnique(keys, keyLength, order[..count], sorted);
            if (count == 0) return;

            Span<int> lengths = stackalloc int[count];
            Span<ulong> blocks = stackalloc ulong[count];
            long generation = _availability.CaptureGeneration;
            ReadOnlySpan<byte> sortedKeys = sorted[..(count * keyLength)];
            if (_isV3)
                _storageHistoryV3!.TryGetValueBeforeNextChangeBatch(block, sortedKeys, keyLength, values, stride, lengths, blocks, useAsyncIo);
            else
                _storageHistory!.TryGetAtBatch(block, sortedKeys, keyLength, values, stride, lengths, blocks, useAsyncIo);

            for (int i = 0; i < count; i++)
            {
                Span<byte> value = values.AsSpan(i * stride, stride);
                int index = order[i];
                int written = lengths[i];
                bool exists;
                UInt256 slotValue;
                try
                {
                    if (_isV3)
                    {
                        ulong rowBlock = blocks[i];
                        if (written < 0)
                        {
                            // As ReadStorage: a miss is the live value unless a capture landed since the scan began.
                            written = _persistedStorage!.Get(sortedKeys.Slice(i * keyLength, keyLength), value);
                            if (_availability.HasCapturedSince(generation)) continue;
                            rowBlock = ulong.MaxValue;
                        }

                        exists = ResolveStorageV3(block, addrHashes[index], value, written, rowBlock, clearsCache, out slotValue);
                    }
                    else
                    {
                        exists = ResolveStorageV2(block, addrHashes[index], value, written, blocks[i], clearsCache, out slotValue);
                    }
                }
                catch (StateUnavailableException)
                {
                    continue;
                }

                if (!IsSettled(coveredBeforeRead: true, records)) return;
                ref readonly StorageCell cell = ref slots[index];
                reads.Slots.Set(new SlotAtBlock(block, cell.Address, cell.Index), new CachedSlot(exists, slotValue));
            }
        }
        finally
        {
            ArrayPool<ValueHash256>.Shared.Return(addrHashes);
            ArrayPool<byte>.Shared.Return(values);
            ArrayPool<byte>.Shared.Return(keys);
        }
    }

    /// <summary>Copies the first <paramref name="order"/>.Length keys of <paramref name="keys"/> into <paramref name="sorted"/> in
    /// ascending order without duplicates, permuting <paramref name="order"/> to match.</summary>
    /// <returns>The number of keys written.</returns>
    private static int SortUnique(byte[] keys, int keyLength, Span<int> order, Span<byte> sorted)
    {
        int count = order.Length;
        if (count == 0) return 0;

        int[] positions = ArrayPool<int>.Shared.Rent(count);
        int[] indexes = ArrayPool<int>.Shared.Rent(count);
        try
        {
            for (int i = 0; i < count; i++) positions[i] = i;
            order.CopyTo(indexes);
            positions.AsSpan(0, count).Sort((x, y) =>
                keys.AsSpan(x * keyLength, keyLength).SequenceCompareTo(keys.AsSpan(y * keyLength, keyLength)));

            int unique = 0;
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> key = keys.AsSpan(positions[i] * keyLength, keyLength);
                if (unique > 0 && key.SequenceEqual(sorted.Slice((unique - 1) * keyLength, keyLength))) continue;
                key.CopyTo(sorted.Slice(unique * keyLength, keyLength));
                order[unique++] = indexes[positions[i]];
            }

            return unique;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(indexes);
            ArrayPool<int>.Shared.Return(positions);
        }
    }

    internal ReadScopeState CreateReadScopeState() => new(_isV3);

    internal struct ReadScopeState(bool enabled) : IDisposable
    {
        private static readonly object FirstRead = new();
        private static readonly object ReuseReads = new();
        private static readonly object Disposed = new();
        private object? _scope = enabled ? FirstRead : null;

        internal ReadScope? GetScope()
        {
            object? scope = Volatile.Read(ref _scope);
            if (ReferenceEquals(scope, FirstRead))
            {
                scope = Interlocked.CompareExchange(ref _scope, ReuseReads, FirstRead);
                if (ReferenceEquals(scope, FirstRead)) return null;
            }

            if (ReferenceEquals(scope, ReuseReads))
            {
                ReadScope created = new();
                scope = Interlocked.CompareExchange(ref _scope, created, ReuseReads);
                if (ReferenceEquals(scope, ReuseReads)) return created;

                created.Dispose();
            }

            ObjectDisposedException.ThrowIf(ReferenceEquals(scope, Disposed), typeof(ReadScopeState));
            return (ReadScope?)scope;
        }

        public void Dispose()
        {
            object? scope = Interlocked.Exchange(ref _scope, Disposed);
            (scope as ReadScope)?.Dispose();
        }
    }

    internal sealed class ReadScope : IDisposable
    {
        internal HistoryStoreV3.ReadScope Accounts { get; } = new();
        internal HistoryStoreV3.ReadScope Storage { get; } = new();

        public void Dispose()
        {
            Accounts.Dispose();
            Storage.Dispose();
        }
    }

    private UInt256 DecodeSlotValue(ReadOnlySpan<byte> stored)
    {
        if (_rlpWrapSlots)
        {
            RlpReader context = new(stored);
            stored = context.DecodeByteArraySpan<OffFlag>();
        }

        return BaseFlatPersistence.DecodeSlotValue(stored);
    }

    /// <summary>Returns the records generation, first dropping every cached answer if the records restarted since
    /// the last read.</summary>
    private long SyncRecordsGeneration()
    {
        long records = _availability.RecordsGeneration;
        if (records != Volatile.Read(ref _cachedRecords))
        {
            Volatile.Read(ref _reads)?.Clear();
            Volatile.Write(ref _cachedRecords, records);
        }

        return records;
    }

    // Under a lock, so concurrent first stores do not each build the large arrays only to discard them.
    private ReadCache CreateReads()
    {
        using Lock.Scope scope = _readsCreation.EnterScope();
        ReadCache? reads = _reads;
        if (reads is null)
        {
            reads = new ReadCache();
            Volatile.Write(ref _reads, reads);
        }

        return reads;
    }

    /// <summary>Only an answer read while its block was already covered is final, and only if no restart removed the
    /// records it was read from. Coverage is sampled before the read, since a capture can land during it.</summary>
    private bool IsSettled(bool coveredBeforeRead, long records) =>
        coveredBeforeRead && _availability.RecordsGeneration == records;

    /// <summary>A restart between the settle check and the store can clear the cache first, so the store is checked
    /// again afterwards.</summary>
    private void DropIfRestartedDuring(long records)
    {
        if (_availability.RecordsGeneration == records) return;

        Volatile.Read(ref _reads)?.Clear();
    }

    // Accounts are immutable, so a hit hands out the cached instance without allocating.
    private sealed class ReadCache
    {
        public readonly SeqlockCache<AccountAtBlock, Account?> Accounts = new(ReadCacheSetsBits);
        public readonly SeqlockCache<SlotAtBlock, CachedSlot> Slots = new(ReadCacheSetsBits);

        public void Clear()
        {
            Accounts.Clear();
            Slots.Clear();
        }
    }

    // The cache indexes sets with low and high hash bits, so the block is spread over all of them.
    private static long MixBlock(long hash, ulong block) =>
        hash ^ (long)BitOperations.RotateLeft(block * 0x9E3779B97F4A7C15UL, 23);

    private readonly struct AccountAtBlock(ulong block, Address address) : IHash64bit<AccountAtBlock>
    {
        private readonly ulong _block = block;
        private readonly AddressAsKey _address = address;

        public long GetHashCode64() => MixBlock(_address.GetHashCode64(), _block);

        public bool Equals(in AccountAtBlock other) => _block == other._block && _address.Equals(in other._address);
    }

    private readonly struct SlotAtBlock(ulong block, Address address, in UInt256 index) : IHash64bit<SlotAtBlock>
    {
        private readonly ulong _block = block;
        private readonly StorageCell _cell = new(address, index);

        public long GetHashCode64() => MixBlock(_cell.GetHashCode64(), _block);

        public bool Equals(in SlotAtBlock other) => _block == other._block && _cell.Equals(in other._cell);
    }

    private readonly record struct CachedSlot(bool Exists, UInt256 Value);
}
