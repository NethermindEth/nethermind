// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.TxPool;

public class BlobTxStorage(IColumnsDb<BlobTxsColumns> database, ILogManager? logManager = null) : IBlobTxStorage, IBlobTxMetadataStorage, ISpecChangeValidationStorage, IAtomicBlobTxStorage, IProcessedBlobTxStorage, IBlobTxNetworkFormStorage, IBlobTxElidedReadStorage
{
    private const int TransactionLockCount = 64;
    private const int ProcessedTransactionKeyLength = sizeof(ulong) + sizeof(int);
    private const int ProcessedBlockIndexLength = 1 + sizeof(int);

    // Sidecar-free records live in the full-txs column under a key shape (prefix + hash) that
    // cannot collide with the 64-byte timestamp-prefixed full-tx keys.
    private const int FullTxKeyLength = 64;
    private const int ElidedTxKeyLength = 33;
    private const byte ElidedTxKeyPrefix = 0x01;
    private static readonly MempoolTxDecoder _txDecoder = MempoolTxDecoder.Instance;
    private static ReadOnlySpan<byte> SpecChangeValidationMarkerKey => "spec-change-validation"u8;
    private static readonly Lock[] _transactionLocks = CreateTransactionLocks();
    private readonly Lock _processedTransactionsLock = new();
    private readonly IColumnsDb<BlobTxsColumns> _database = database;
    private readonly IDb _fullBlobTxsDb = database.GetColumnDb(BlobTxsColumns.FullBlobTxs);
    private readonly IDb _lightBlobTxsDb = database.GetColumnDb(BlobTxsColumns.LightBlobTxs);
    private readonly IDb _processedBlobTxsDb = database.GetColumnDb(BlobTxsColumns.ProcessedTxs);
    private readonly ILogger _logger = (logManager ?? LimboLogs.Instance).GetClassLogger<BlobTxStorage>();

    public BlobTxStorage() : this(new MemColumnsDb<BlobTxsColumns>()) { }

    public bool TryGet(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
        TryGetFullTx(hash, sender, timestamp, RlpBehaviors.None, out transaction);

    /// <inheritdoc/>
    bool IBlobTxElidedReadStorage.TryGetFullRecordWithoutBlobs(in ValueHash256 hash, Address sender, in UInt256 timestamp, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
        TryGetFullTx(hash, sender, timestamp, RlpBehaviors.ExcludeBlobs, out transaction);

    private bool TryGetFullTx(in ValueHash256 hash, Address sender, in UInt256 timestamp, RlpBehaviors extraBehaviors, [NotNullWhen(true)] out MempoolTransaction? transaction)
    {
        Span<byte> txHashPrefixed = stackalloc byte[FullTxKeyLength];
        GetHashPrefixedByTimestamp(timestamp, hash, txHashPrefixed);

        Span<byte> txBytes = _fullBlobTxsDb.GetSpan(txHashPrefixed);
        try
        {
            return TryDecodeFullTx(txBytes, sender, timestamp, extraBehaviors, out transaction);
        }
        finally
        {
            _fullBlobTxsDb.DangerousReleaseMemory(txBytes);
        }
    }

    /// <inheritdoc/>
    public bool TryGetWithoutBlobs(in ValueHash256 hash, Address sender, [NotNullWhen(true)] out MempoolTransaction? transaction)
    {
        Span<byte> elidedKey = stackalloc byte[ElidedTxKeyLength];
        GetElidedTxKey(hash, elidedKey);

        Span<byte> elidedBytes = _fullBlobTxsDb.GetSpan(elidedKey);
        try
        {
            if (!elidedBytes.IsNull())
            {
                transaction = DecodePendingRecord(elidedBytes, RlpBehaviors.None);
                if (transaction is null)
                {
                    return false;
                }

                transaction.SenderAddress = sender;
                return true;
            }

            transaction = default;
            return false;
        }
        finally
        {
            _fullBlobTxsDb.DangerousReleaseMemory(elidedBytes);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <see cref="BlobTxDecoder.TryGetNetworkForm"/> writes the network form. A database that pins its values gives
    /// the record without a copy.
    /// </remarks>
    bool IBlobTxNetworkFormStorage.TryGetNetworkForm(in ValueHash256 hash, in UInt256 timestamp, [NotNullWhen(true)] out IOwnedReadOnlyList<byte>? networkForm)
    {
        Span<byte> txHashPrefixed = stackalloc byte[FullTxKeyLength];
        GetHashPrefixedByTimestamp(timestamp, hash, txHashPrefixed);

        if (_fullBlobTxsDb is IReadOnlyNativeKeyValueStore native)
        {
            ReadOnlySpan<byte> pinned = native.GetNativeSlice(txHashPrefixed, out IntPtr handle);
            try
            {
                return BlobTxDecoder.TryGetNetworkForm(pinned, out networkForm);
            }
            finally
            {
                if (handle != 0) native.DangerousReleaseHandle(handle);
            }
        }

        ReadOnlySpan<byte> record = _fullBlobTxsDb.GetSpan(txHashPrefixed);
        try
        {
            return BlobTxDecoder.TryGetNetworkForm(record, out networkForm);
        }
        finally
        {
            _fullBlobTxsDb.DangerousReleaseMemory(record);
        }
    }

    public int TryGetMany(TxLookupKey[] keys, int count, MempoolTransaction?[] results)
    {
        if (count == 0) return 0;

        ReadOnlySpan<TxLookupKey> lookups = keys.AsSpan(0, count);
        Span<MempoolTransaction?> transactions = results.AsSpan(0, count);
        using ArrayPoolSpan<byte> dbKeys = new(checked(count * FullTxKeyLength));
        Span<byte> keyBuffer = dbKeys;
        for (int i = 0; i < count; i++)
        {
            GetHashPrefixedByTimestamp(lookups[i].Timestamp, lookups[i].Hash,
                keyBuffer.Slice(i * FullTxKeyLength, FullTxKeyLength));
        }

        _fullBlobTxsDb.GetMany<MempoolTransaction?, FullTransactionDecoder>(keyBuffer, FullTxKeyLength,
            transactions, default);

        int found = 0;
        for (int i = 0; i < count; i++)
        {
            if (transactions[i] is not { Transaction: { } transaction }) continue;
            transaction.SenderAddress = lookups[i].Sender;
            transactions[i]!.Timestamp = lookups[i].Timestamp;
            found++;
        }
        return found;
    }

    /// <summary>Enumerates all stored light blob transactions.</summary>
    /// <remarks>
    /// Undecodable records are skipped so that a single corrupt entry cannot abort restoration of the whole pool at
    /// startup. Both counts and the first failure are reported once when enumeration ends, so that losing one record
    /// and losing every record — which a layout change does — stay distinguishable without logging per record.
    /// </remarks>
    public IEnumerable<MempoolTransaction> GetAll()
    {
        int skipped = 0;
        int restored = 0;
        string? firstFailure = null;

        try
        {
            foreach (byte[] txBytes in _lightBlobTxsDb.GetAllValues())
            {
                MempoolTransaction transaction;
                try
                {
                    transaction = LightTxDecoder.Decode(txBytes);
                    if (transaction.SupportsFrames && !MatchesStoredFrameHash(transaction))
                    {
                        skipped++;
                        firstFailure ??= "Stored frame transaction has an incompatible format or hash.";
                        continue;
                    }
                }
                // A truncated record surfaces from RlpReader's unchecked Span.Slice, not as an RlpReaderException, so the
                // filter spans every root a corrupt record is known to decode into.
                catch (Exception e) when (e is RlpReaderException or ArgumentOutOfRangeException or IndexOutOfRangeException)
                {
                    skipped++;
                    firstFailure ??= $"{e.GetType().Name}: {e.Message}";
                    continue;
                }

                restored++;
                yield return transaction;
            }
        }
        finally
        {
            if (skipped > 0 && _logger.IsWarn)
            {
                _logger.Warn($"Skipped {skipped} of {skipped + restored} blob transaction record(s) as unreadable while restoring the blob transaction pool. First failure: {firstFailure}");
            }
        }
    }

    // Older EIP-8141 payloads and transaction hashes used the same light record format.
    private bool MatchesStoredFrameHash(MempoolTransaction transaction)
    {
        Span<byte> key = stackalloc byte[FullTxKeyLength];
        Span<byte> elidedKey = key[..ElidedTxKeyLength];
        GetElidedTxKey(transaction.Hash, elidedKey);
        ReadOnlySpan<byte> record = _fullBlobTxsDb.GetSpan(elidedKey);
        RlpBehaviors behaviors = RlpBehaviors.None;
        if (record.IsNull())
        {
            GetHashPrefixedByTimestamp(transaction.Timestamp, transaction.Hash, key);
            record = _fullBlobTxsDb.GetSpan(key);
            behaviors = RlpBehaviors.Storage | RlpBehaviors.TrustedInput | RlpBehaviors.ExcludeBlobs;
        }
        try
        {
            return record.IsNull() || DecodePendingRecord(record, behaviors)?.Hash == transaction.Hash;
        }
        finally
        {
            _fullBlobTxsDb.DangerousReleaseMemory(record);
        }
    }

    private static bool HasSignatureList(ReadOnlySpan<byte> record)
    {
        ReadOnlySpan<byte> typed = new RlpReader(record).ReadBytes();
        if (typed.IsEmpty || typed[0] != (byte)TxType.FrameTx) return false;

        RlpReader wrapper = new RlpReader(typed[1..]).EnterSequence(out _);
        RlpReader payload = wrapper.EnterSequence(out _);
        payload.SkipItem(); // chain_id
        // A scalar nonce used to follow chain_id directly. With nonce_keys, the signature list was an extra field.
        return !payload.IsNextSequence || payload.CountItems(7) == 7;
    }

    public void Add(MempoolTransaction transaction)
        => Replace(transaction, []);

    void IAtomicBlobTxStorage.Replace(MempoolTransaction transaction, scoped ReadOnlySpan<UInt256> obsoleteTimestamps)
        => Replace(transaction, obsoleteTimestamps);

    private void Replace(MempoolTransaction transaction, scoped ReadOnlySpan<UInt256> obsoleteTimestamps)
    {
        if (transaction?.Transaction?.Hash is not { } transactionHash)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

        ValueHash256 hash = transactionHash.ValueHash256;
        lock (GetTransactionLock(hash))
        {
            using ArrayPoolSpan<byte> fullRlp = _txDecoder.EncodeToArrayPoolSpan(
                transaction,
                RlpBehaviors.Storage);
            byte[] lightRlp = LightTxDecoder.Encode(transaction);

            Span<byte> elidedKey = stackalloc byte[ElidedTxKeyLength];
            if (ShouldWriteElided(transaction, elidedKey))
            {
                using ArrayPoolSpan<byte> elidedRlp = _txDecoder.EncodeToArrayPoolSpan(
                    BlobTransactionPayload.Elide(transaction));
                WriteTransaction(transaction, obsoleteTimestamps, fullRlp, lightRlp, elidedKey, elidedRlp);
            }
            else
            {
                WriteTransaction(transaction, obsoleteTimestamps, fullRlp, lightRlp, elidedKey, []);
            }
        }
    }

    /// <inheritdoc/>
    public void AddWithoutBlobs(MempoolTransaction transaction)
    {
        if (transaction.Transaction?.Hash is not { } transactionHash)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

        ValueHash256 hash = transactionHash.ValueHash256;
        lock (GetTransactionLock(hash))
        {
            Span<byte> txHashPrefixed = stackalloc byte[FullTxKeyLength];
            GetHashPrefixedByTimestamp(transaction.Timestamp, hash, txHashPrefixed);
            if (!_fullBlobTxsDb.KeyExists(txHashPrefixed))
            {
                return;
            }

            SaveWithoutBlobsIfMissing(transaction);
        }
    }

    private void SaveWithoutBlobsIfMissing(MempoolTransaction transaction)
    {
        Span<byte> elidedKey = stackalloc byte[ElidedTxKeyLength];
        if (!ShouldWriteElided(transaction, elidedKey))
        {
            return;
        }

        using ArrayPoolSpan<byte> rlp = _txDecoder.EncodeToArrayPoolSpan(BlobTransactionPayload.Elide(transaction));
        _fullBlobTxsDb.PutSpan(elidedKey, rlp);
    }

    public void Delete(in ValueHash256 hash, in UInt256 timestamp)
    {
        lock (GetTransactionLock(hash))
        {
            Span<byte> txHashPrefixed = stackalloc byte[FullTxKeyLength];
            GetHashPrefixedByTimestamp(timestamp, hash, txHashPrefixed);

            Span<byte> elidedKey = stackalloc byte[ElidedTxKeyLength];
            GetElidedTxKey(hash, elidedKey);

            using IColumnsWriteBatch<BlobTxsColumns> batch = _database.StartWriteBatch();
            try
            {
                IWriteBatch fullBlobTxsBatch = batch.GetColumnBatch(BlobTxsColumns.FullBlobTxs);
                fullBlobTxsBatch.Remove(txHashPrefixed);
                fullBlobTxsBatch.Remove(elidedKey);
                batch.GetColumnBatch(BlobTxsColumns.LightBlobTxs).Remove(hash.BytesAsSpan);
            }
            catch
            {
                batch.Clear();
                throw;
            }
        }
    }

    void IAtomicBlobTxStorage.DeleteMany(scoped ReadOnlySpan<BlobTxDeleteKey> keys) =>
        DeleteMany(keys);

    private void WriteTransaction(
        MempoolTransaction transaction,
        scoped ReadOnlySpan<UInt256> obsoleteTimestamps,
        scoped ReadOnlySpan<byte> fullRlp,
        byte[] lightRlp,
        scoped ReadOnlySpan<byte> elidedKey,
        scoped ReadOnlySpan<byte> elidedRlp)
    {
        ValueHash256 hash = transaction.Hash!.ValueHash256;
        using IColumnsWriteBatch<BlobTxsColumns> batch = _database.StartWriteBatch();
        try
        {
            IWriteBatch fullBlobTxsBatch = batch.GetColumnBatch(BlobTxsColumns.FullBlobTxs);
            Span<byte> txHashPrefixed = stackalloc byte[FullTxKeyLength];
            // Obsolete timestamps can include the current one; remove first so the ordered batch's final put preserves it.
            for (int i = 0; i < obsoleteTimestamps.Length; i++)
            {
                GetHashPrefixedByTimestamp(obsoleteTimestamps[i], hash, txHashPrefixed);
                fullBlobTxsBatch.Remove(txHashPrefixed);
            }

            GetHashPrefixedByTimestamp(transaction.Timestamp, hash, txHashPrefixed);
            fullBlobTxsBatch.PutSpan(txHashPrefixed, fullRlp);
            if (!elidedRlp.IsEmpty)
            {
                fullBlobTxsBatch.PutSpan(elidedKey, elidedRlp);
            }

            batch.GetColumnBatch(BlobTxsColumns.LightBlobTxs).Set(hash.BytesAsSpan, lightRlp);
        }
        catch
        {
            batch.Clear();
            throw;
        }
    }

    private void DeleteMany(scoped ReadOnlySpan<BlobTxDeleteKey> keys)
    {
        if (keys.IsEmpty)
        {
            return;
        }

        Span<bool> requiredLocks = stackalloc bool[TransactionLockCount];
        for (int i = 0; i < keys.Length; i++)
        {
            requiredLocks[GetTransactionLockIndex(keys[i].Hash)] = true;
        }

        Span<int> acquiredLocks = stackalloc int[TransactionLockCount];
        int acquiredLockCount = 0;
        try
        {
            for (int i = 0; i < requiredLocks.Length; i++)
            {
                if (requiredLocks[i])
                {
                    _transactionLocks[i].Enter();
                    acquiredLocks[acquiredLockCount++] = i;
                }
            }

            DeleteManyFromStorage(keys);
        }
        finally
        {
            for (int i = acquiredLockCount - 1; i >= 0; i--)
            {
                _transactionLocks[acquiredLocks[i]].Exit();
            }
        }
    }

    private void DeleteManyFromStorage(scoped ReadOnlySpan<BlobTxDeleteKey> keys)
    {
        if (keys.IsEmpty)
        {
            return;
        }

        using IColumnsWriteBatch<BlobTxsColumns> batch = _database.StartWriteBatch();
        try
        {
            IWriteBatch fullBlobTxsBatch = batch.GetColumnBatch(BlobTxsColumns.FullBlobTxs);
            IWriteBatch lightBlobTxsBatch = batch.GetColumnBatch(BlobTxsColumns.LightBlobTxs);
            Span<byte> txHashPrefixed = stackalloc byte[FullTxKeyLength];
            Span<byte> elidedKey = stackalloc byte[ElidedTxKeyLength];
            for (int i = 0; i < keys.Length; i++)
            {
                ref readonly BlobTxDeleteKey key = ref keys[i];
                GetHashPrefixedByTimestamp(key.Timestamp, key.Hash, txHashPrefixed);
                fullBlobTxsBatch.Remove(txHashPrefixed);
                GetElidedTxKey(key.Hash, elidedKey);
                fullBlobTxsBatch.Remove(elidedKey);
                lightBlobTxsBatch.Remove(key.Hash.BytesAsSpan);
            }
        }
        catch
        {
            batch.Clear();
            throw;
        }
    }

    string? ISpecChangeValidationStorage.GetSpecChangeValidationMarker()
    {
        byte[]? marker = _fullBlobTxsDb.Get(SpecChangeValidationMarkerKey);
        return marker is null ? null : Encoding.UTF8.GetString(marker);
    }

    void ISpecChangeValidationStorage.SetSpecChangeValidationMarker(string? marker)
    {
        if (marker is null)
        {
            _fullBlobTxsDb.Remove(SpecChangeValidationMarkerKey);
        }
        else
        {
            _fullBlobTxsDb.Set(SpecChangeValidationMarkerKey, Encoding.UTF8.GetBytes(marker));
        }
    }

    [SkipLocalsInit]
    public void AddBlobTransactionsFromBlock(ulong blockNumber, in ArrayPoolListRef<MempoolTransaction> blockBlobTransactions)
    {
        if (blockBlobTransactions.Count == 0)
        {
            return;
        }

        using Lock.Scope locked = _processedTransactionsLock.EnterScope();
        using IColumnsWriteBatch<BlobTxsColumns> batch = _database.StartWriteBatch();
        try
        {
            IWriteBatch processed = batch.GetColumnBatch(BlobTxsColumns.ProcessedTxs);
            int previousCount = GetProcessedTransactionCount(blockNumber);
            Unsafe.SkipInit(out Vector128<byte> keyStorage);
            Span<byte> key = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref keyStorage, 1))[..ProcessedTransactionKeyLength];
            BinaryPrimitives.WriteUInt64BigEndian(key, blockNumber);
            SaveProcessedTransactions(processed, key, blockBlobTransactions.AsSpan());

            RemoveProcessedTransactionRecords(processed, key, blockBlobTransactions.Count, previousCount);
            // Zero cannot start the legacy RLP list. Payload keys are longer than any legacy block-number key.
            Unsafe.SkipInit(out ulong indexStorage);
            Span<byte> index = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref indexStorage, 1))[..ProcessedBlockIndexLength];
            index[0] = 0;
            BinaryPrimitives.WriteInt32BigEndian(index[1..], blockBlobTransactions.Count);
            processed.PutSpan(blockNumber.ToBigEndianSpanWithoutLeadingZeros(out _), index);
        }
        catch
        {
            batch.Clear();
            throw;
        }
    }

    [SkipLocalsInit]
    public bool TryGetBlobTransactionsFromBlock(ulong blockNumber, [NotNullWhen(true)] out MempoolTransaction[]? blockBlobTransactions)
    {
        using Lock.Scope locked = _processedTransactionsLock.EnterScope();
        using MemoryManager<byte>? bytes = _processedBlobTxsDb.GetOwnedMemory(blockNumber.ToBigEndianSpanWithoutLeadingZeros(out _));

        if (bytes is not null)
        {
            ReadOnlySpan<byte> encoded = bytes.GetSpan();
            if (encoded.IsEmpty)
            {
                blockBlobTransactions = null;
                return false;
            }
            if (encoded[0] != 0)
            {
                RlpReader ctx = new(encoded);
                blockBlobTransactions = _txDecoder.DecodeNonNullArray(ref ctx, RlpBehaviors.Storage | RlpBehaviors.TrustedInput);
                return true;
            }

            if (!TryDecodeProcessedTransactionCount(encoded, out int count))
            {
                blockBlobTransactions = null;
                return false;
            }
            MempoolTransaction[] transactions = new MempoolTransaction[count];
            Unsafe.SkipInit(out Vector128<byte> keyStorage);
            Span<byte> key = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref keyStorage, 1))[..ProcessedTransactionKeyLength];
            BinaryPrimitives.WriteUInt64BigEndian(key, blockNumber);
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(key[sizeof(ulong)..], i);
                using MemoryManager<byte>? payload = _processedBlobTxsDb.GetOwnedMemory(key);
                if (payload is null)
                {
                    // Finalization cleanup can remove payloads after the index was read.
                    blockBlobTransactions = null;
                    return false;
                }
                transactions[i] = DecodeProcessedTransaction(payload.GetSpan())
                    ?? throw new RlpReaderException($"Null processed blob transaction {i} for block {blockNumber}.");
            }
            blockBlobTransactions = transactions;
            return true;
        }

        blockBlobTransactions = default;
        return false;
    }

    /// <inheritdoc/>
    [SkipLocalsInit]
    bool IProcessedBlobTxStorage.TryGetProcessedTransaction(ulong blockNumber, int position, [NotNullWhen(true)] out MempoolTransaction? transaction)
    {
        transaction = default;

        Span<byte> key = stackalloc byte[ProcessedTransactionKeyLength];
        WriteProcessedTransactionKey(key, blockNumber, position);
        using MemoryManager<byte>? payload = _processedBlobTxsDb.GetOwnedMemory(key);
        return payload is not null && TryDecodeProcessedTransaction(payload.GetSpan(), out transaction);
    }

    /// <inheritdoc/>
    /// <remarks>Reads row by row: the multi-get indexer needs exact-size arrays and copies every payload.</remarks>
    [SkipLocalsInit]
    int IProcessedBlobTxStorage.TryGetProcessedTransactions(scoped ReadOnlySpan<ProcessedBlobTxKey> keys, scoped Span<MempoolTransaction?> results)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(results.Length, keys.Length);

        Span<byte> key = stackalloc byte[ProcessedTransactionKeyLength];
        int found = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            results[i] = default;
            WriteProcessedTransactionKey(key, keys[i].BlockNumber, keys[i].Position);
            using MemoryManager<byte>? payload = _processedBlobTxsDb.GetOwnedMemory(key);
            if (payload is not null && TryDecodeProcessedTransaction(payload.GetSpan(), out results[i]))
            {
                found++;
            }
        }

        return found;
    }

    [SkipLocalsInit]
    public void DeleteBlobTransactionsFromBlock(ulong blockNumber)
    {
        using Lock.Scope locked = _processedTransactionsLock.EnterScope();
        using IColumnsWriteBatch<BlobTxsColumns> batch = _database.StartWriteBatch();
        try
        {
            IWriteBatch processed = batch.GetColumnBatch(BlobTxsColumns.ProcessedTxs);
            Unsafe.SkipInit(out Vector128<byte> keyStorage);
            Span<byte> key = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref keyStorage, 1))[..ProcessedTransactionKeyLength];
            BinaryPrimitives.WriteUInt64BigEndian(key, blockNumber);
            RemoveProcessedTransactionRecords(processed, key, 0, GetProcessedTransactionCount(blockNumber));
            processed.Delete(blockNumber);
        }
        catch
        {
            batch.Clear();
            throw;
        }
    }

    private int GetProcessedTransactionCount(ulong blockNumber)
    {
        ReadOnlySpan<byte> index = _processedBlobTxsDb.GetSpan(blockNumber.ToBigEndianSpanWithoutLeadingZeros(out _));
        try
        {
            // Unreadable indexes must not abort head updates. Finalization cleanup reclaims any orphaned payloads.
            return !index.IsEmpty && index[0] == 0 && TryDecodeProcessedTransactionCount(index, out int count) ? count : 0;
        }
        finally
        {
            _processedBlobTxsDb.DangerousReleaseMemory(index);
        }
    }

    private static void WriteProcessedTransactionKey(Span<byte> key, ulong blockNumber, int position)
    {
        BinaryPrimitives.WriteUInt64BigEndian(key, blockNumber);
        BinaryPrimitives.WriteInt32BigEndian(key[sizeof(ulong)..], position);
    }

    private static MempoolTransaction? DecodeProcessedTransaction(ReadOnlySpan<byte> payload)
    {
        RlpReader reader = new(payload);
        return _txDecoder.Decode(ref reader, RlpBehaviors.Storage | RlpBehaviors.TrustedInput);
    }

    // A row that fails to decode as RLP reads as a miss, so a lock-free reader does not throw on it. Other failures still propagate.
    private static bool TryDecodeProcessedTransaction(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out MempoolTransaction? transaction)
    {
        try
        {
            transaction = DecodeProcessedTransaction(payload);
        }
        catch (RlpReaderException)
        {
            transaction = default;
        }

        return transaction is not null;
    }

    private static bool TryDecodeProcessedTransactionCount(ReadOnlySpan<byte> index, out int count)
    {
        count = 0;
        if (index.Length != ProcessedBlockIndexLength) return false;
        count = BinaryPrimitives.ReadInt32BigEndian(index[1..]);
        return count > 0 && count <= BlockBodyDecoder.TransactionsCountLimit.Limit;
    }

    private static void RemoveProcessedTransactionRecords(IWriteBatch batch, Span<byte> key, int start, int count)
    {
        for (int i = start; i < count; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(key[sizeof(ulong)..], i);
            batch.Remove(key);
        }
    }

    private static void SaveProcessedTransactions(IWriteBatch batch, Span<byte> key, ReadOnlySpan<MempoolTransaction> transactions)
    {
        const RlpBehaviors behaviors = RlpBehaviors.Storage;
        int maxLength = 0;
        foreach (MempoolTransaction transaction in transactions)
        {
            maxLength = Math.Max(maxLength, _txDecoder.GetLength(transaction, behaviors));
        }

        using ArrayPoolSpan<byte> rented = new(maxLength);
        Span<byte> buffer = rented;
        Span<byte> transactionIndex = key.Slice(sizeof(ulong), sizeof(int));
        int index = 0;
        foreach (MempoolTransaction transaction in transactions)
        {
            BinaryPrimitives.WriteInt32BigEndian(transactionIndex, index++);
            RlpWriter writer = RlpWriter.ContentWriter(buffer);
            _txDecoder.Encode(ref writer, transaction, behaviors);
            batch.PutSpan(key, buffer[..writer.Length]);
        }
    }

    private static bool TryDecodeFullTx(
        Span<byte> txBytes,
        Address sender,
        in UInt256 timestamp,
        RlpBehaviors extraBehaviors,
        [NotNullWhen(true)] out MempoolTransaction? transaction)
    {
        if (!txBytes.IsNull())
        {
            transaction = DecodePendingRecord(txBytes, RlpBehaviors.Storage | RlpBehaviors.TrustedInput | extraBehaviors);
            if (transaction is null)
            {
                return false;
            }

            transaction.SenderAddress = sender;
            transaction.Timestamp = timestamp;
            return true;
        }

        transaction = default;
        return false;
    }

    private static MempoolTransaction? DecodePendingRecord(ReadOnlySpan<byte> record, RlpBehaviors behaviors)
    {
        RlpReader reader = new(record);
        try
        {
            return _txDecoder.Decode(ref reader, behaviors);
        }
        catch (RlpReaderException) when (HasSignatureList(record))
        {
            return null;
        }
    }

    private readonly struct FullTransactionDecoder : IValueDecoder<MempoolTransaction?>
    {
        public MempoolTransaction? Decode(ReadOnlySpan<byte> buffer) =>
            DecodePendingRecord(buffer, RlpBehaviors.Storage | RlpBehaviors.TrustedInput);
    }

    private static void GetElidedTxKey(in ValueHash256 hash, scoped Span<byte> elidedKey)
    {
        elidedKey[0] = ElidedTxKeyPrefix;
        hash.Bytes.CopyTo(elidedKey[1..]);
    }

    private bool ShouldWriteElided(MempoolTransaction transaction, scoped Span<byte> elidedKey)
    {
        if (transaction.NetworkWrapper is null)
        {
            return false;
        }

        GetElidedTxKey(transaction.Hash, elidedKey);
        return !_fullBlobTxsDb.KeyExists(elidedKey);
    }

    private static void GetHashPrefixedByTimestamp(in UInt256 timestamp, in ValueHash256 hash, scoped Span<byte> txHashPrefixed)
    {
        timestamp.WriteBigEndian(txHashPrefixed);
        hash.Bytes.CopyTo(txHashPrefixed[32..]);
    }

    private static Lock GetTransactionLock(in ValueHash256 hash) => _transactionLocks[GetTransactionLockIndex(hash)];

    private static int GetTransactionLockIndex(in ValueHash256 hash) =>
        (int)((uint)hash.GetHashCode() % TransactionLockCount);

    private static Lock[] CreateTransactionLocks()
    {
        Lock[] locks = new Lock[TransactionLockCount];
        for (int i = 0; i < locks.Length; i++)
        {
            locks[i] = new Lock();
        }

        return locks;
    }
}

internal static class UInt256Extensions
{
    public static void WriteBigEndian(in this UInt256 value, scoped Span<byte> output)
    {
        BinaryPrimitives.WriteUInt64BigEndian(output[..8], value.u3);
        BinaryPrimitives.WriteUInt64BigEndian(output.Slice(8, 8), value.u2);
        BinaryPrimitives.WriteUInt64BigEndian(output.Slice(16, 8), value.u1);
        BinaryPrimitives.WriteUInt64BigEndian(output.Slice(24, 8), value.u0);
    }
}
