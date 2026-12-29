// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.TxPool.Collections;

public class PersistentBlobTxDistinctSortedPool : BlobTxDistinctSortedPool, IDisposable
{
    private const int MaxBlobCellCandidates = BlobCellMask.CellCount;
    private const int MaxFullBlobCandidatesPerHash = 4;
    private readonly ITxStorage _blobTxStorage;
    private readonly IBlobTxMetadataStorage? _blobTxMetadataStorage;
    private readonly LruCache<ValueHash256, MempoolTransaction> _blobTxCache;
    private readonly int _blobTxCacheSize;
    private readonly LruCache<ValueHash256, MempoolTransaction> _blobTxMetadataCache;
    private readonly ILogger _logger;
    private readonly Dictionary<ValueHash256, PendingBlobUpdate> _pendingBlobUpdates = [];
    private readonly Dictionary<ValueHash256, MempoolTransaction> _unpersistableBlobUpdates = [];
    private readonly HashSet<ValueHash256> _metadataFallbackReads = [];
    private readonly Dictionary<ValueHash256, BatchedDeletes> _batchedDeletes = [];
    private bool _batchStorageDeletes;
    private readonly int _maxPendingBlobUpdates;
    private const int MaxBlobUpdateWriteAttempts = 2;
    private const int MaxBlobUpdateRetryExponent = 5;
    private static readonly TimeSpan InitialBlobUpdateRetryDelay = TimeSpan.FromSeconds(1);
    private readonly TimeProvider _timeProvider;
    private readonly Action? _onRetainedDeletesFlushed;
    private readonly object _blobUpdateRetryTimerLock = new();
    private ITimer? _blobUpdateRetryTimer;
    private DateTimeOffset? _nextBlobUpdateRetryAt;
    private long _nextBlobUpdateToken;
    private int _disposed;

    public PersistentBlobTxDistinctSortedPool(ITxStorage blobTxStorage, ITxPoolConfig txPoolConfig, IComparer<MempoolTransaction> comparer, ILogManager logManager)
        : this(blobTxStorage, txPoolConfig, comparer, logManager, TimeProvider.System, null)
    {
    }

    internal PersistentBlobTxDistinctSortedPool(
        ITxStorage blobTxStorage,
        ITxPoolConfig txPoolConfig,
        IComparer<MempoolTransaction> comparer,
        ILogManager logManager,
        TimeProvider timeProvider)
        : this(blobTxStorage, txPoolConfig, comparer, logManager, timeProvider, null)
    {
    }

    internal PersistentBlobTxDistinctSortedPool(
        ITxStorage blobTxStorage,
        ITxPoolConfig txPoolConfig,
        IComparer<MempoolTransaction> comparer,
        ILogManager logManager,
        TimeProvider timeProvider,
        Action? onRetainedDeletesFlushed)
        : base(
            txPoolConfig.PersistentBlobStorageSize,
            comparer,
            logManager,
            Math.Clamp(txPoolConfig.BlobCacheSize, 1, MaxExtendedCellsCacheCapacity))
    {
        _blobTxStorage = blobTxStorage ?? throw new ArgumentNullException(nameof(blobTxStorage));
        _blobTxMetadataStorage = blobTxStorage as IBlobTxMetadataStorage;
        _blobTxCache = new(txPoolConfig.BlobCacheSize, txPoolConfig.BlobCacheSize, "blob txs cache");
        _blobTxCacheSize = Math.Max(txPoolConfig.BlobCacheSize, 1);
        _blobTxMetadataCache = new(txPoolConfig.BlobCacheSize, txPoolConfig.BlobCacheSize, "blob tx metadata cache");
        _maxPendingBlobUpdates = Math.Max(1, txPoolConfig.BlobCacheSize);
        _logger = logManager?.GetClassLogger<PersistentBlobTxDistinctSortedPool>() ?? throw new ArgumentNullException(nameof(logManager));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _onRetainedDeletesFlushed = onRetainedDeletesFlushed;

        RecreateLightTxCollectionAndCache(blobTxStorage);
    }

    private void RecreateLightTxCollectionAndCache(ITxStorage blobTxStorage)
    {
        if (_logger.IsTrace) _logger.Trace("Recreating light collection of blob transactions and cache");
        int numberOfTxsInDb = 0;
        int numberOfBlobsInDb = 0;
        long startTime = Stopwatch.GetTimestamp();
        foreach (MempoolTransaction lightBlobTx in blobTxStorage.GetAll())
        {
            if (lightBlobTx.SenderAddress is not null
                && base.InsertCore(lightBlobTx.Hash, lightBlobTx, lightBlobTx.SenderAddress))
            {
                numberOfTxsInDb++;
                numberOfBlobsInDb += lightBlobTx.Transaction.GetBlobCount();
            }
        }

        if (_logger.IsInfo && numberOfTxsInDb != 0)
        {
            long loadingTime = (long)Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
            _logger.Info($"Loaded {numberOfTxsInDb} blob txs from persistent db, containing {numberOfBlobsInDb} blobs, in {loadingTime:N0}ms");
            _logger.Info($"There are {BlobIndex.Count} unique blobs indexed");
        }
    }

    protected override bool InsertCore(ValueHash256 hash, MempoolTransaction value, AddressAsKey groupKey)
    {
        // The full transaction goes to the cache and storage, not to the in-memory map of the base pool.
        if (value.Transaction is not LightTransaction { PendingInsert: { } fullBlobTx } lightTx)
        {
            return base.InsertCore(hash, value, groupKey);
        }

        lightTx.PendingInsert = null;
        if (base.InsertCore(hash, value, groupKey))
        {
            _blobTxCache.Set(hash, fullBlobTx);
            _blobTxMetadataCache.Set(hash, BlobTransactionPayload.Elide(fullBlobTx));
            if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate))
            {
                _ = TrackBlobUpdateNonLocked(fullBlobTx);
                if (!pendingUpdate.WriterActive)
                {
                    try
                    {
                        PersistBlobTransaction(fullBlobTx, pendingUpdate.DeleteTimestamps);
                        _pendingBlobUpdates.Remove(hash);
                        CompleteRetainedDeletesNonLocked(hash);
                    }
                    catch
                    {
                        DateTimeOffset retryAt = _timeProvider.GetUtcNow();
                        pendingUpdate.NextRetryAt = retryAt;
                        ScheduleBlobUpdateRetry(retryAt);
                        throw;
                    }
                }
            }
            else
            {
                PersistInsertedBlobTransaction(fullBlobTx);
            }

            return true;
        }

        return false;
    }

    public override bool TryGetMempoolTransaction(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
        => TryGetFullBlobTransactionOutsideLock(hash, out blobTx);

    protected override bool TryGetMempoolTransactionNonLocked(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? fullBlobTx)
    {
        // Firstly check if tx is present in in-memory collection of light blob txs (without actual blobs).
        // If not, just return false
        if (base.TryGetValueNonLocked(hash, out MempoolTransaction? lightTx))
        {
            if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate)
                && pendingUpdate.Transaction is not null)
            {
                fullBlobTx = pendingUpdate.Transaction;
                return true;
            }

            // tx is present in light collection. Try to get full blob tx from cache
            if (_blobTxCache.TryGet(hash, out fullBlobTx))
            {
                return true;
            }

            // tx is present, but not cached, at this point we need to load it from db...
            if (_blobTxStorage.TryGet(hash, lightTx.SenderAddress!, lightTx.Timestamp, out fullBlobTx))
            {
                RestoreAdmissionMetadata(fullBlobTx, lightTx);
                // ...and we are saving recently used blob tx to cache
                _blobTxCache.Set(hash, fullBlobTx);
                return true;
            }
        }

        fullBlobTx = default;
        return false;
    }

    protected override bool TryGetValueForCellMerge(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
        => TryGetFullBlobTransactionOutsideLock(hash, out blobTx);

    /// <inheritdoc/>
    /// <remarks>
    /// A transaction held in the cache or by a pending update is served from memory instead, as
    /// <see cref="TryGetValueNonLocked"/> does. Unlike that read, this one does not add the transaction to the cache.
    /// </remarks>
    internal override bool TryGetAvailableCellMask(ValueHash256 hash, out BlobCellMask availableMask, out IOwnedReadOnlyList<byte>? networkForm)
    {
        networkForm = null;
        using McsLock.Disposable lockRelease = Lock.Acquire();
        if (!base.TryGetValueNonLocked(hash, out MempoolTransaction? lightTx))
        {
            availableMask = default;
            return false;
        }

        availableMask = GetAvailableCellMask(lightTx);
        if (lightTx.Transaction is LightTransaction { Type: TxType.Blob, BlobCellMask.IsFull: true }
            && !(_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate) && pendingUpdate.Transaction is not null)
            && !_blobTxCache.Contains(hash)
            && _blobTxStorage is IBlobTxNetworkFormStorage storage)
        {
            storage.TryGetNetworkForm(hash, lightTx.Timestamp, out networkForm);
        }

        return true;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A concurrent second caller reports the transaction as absent rather than waiting for the
    /// in-progress storage read, which keeps the read de-duplicated without blocking a pool thread.
    /// The miss is safe: callers treat it as "not in the pool yet" and retry on a later announcement.
    /// </remarks>
    internal override bool TryGetValueWithoutBlobs(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        MempoolTransaction? lightTx;
        BlobCellMask lightCellMask;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            if (!base.TryGetValueNonLocked(hash, out lightTx))
            {
                blobTx = default;
                return false;
            }

            if (TryGetCurrentValueWithoutBlobsNonLocked(hash, out blobTx))
            {
                return true;
            }

            lightCellMask = lightTx.Transaction is LightTransaction lightBlobTx
                ? lightBlobTx.BlobCellMask
                : BlobCellMask.Empty;
        }

        if (lightTx.SenderAddress is null)
        {
            blobTx = default;
            return false;
        }

        if (_blobTxMetadataStorage?.TryGetWithoutBlobs(hash, lightTx.SenderAddress, out MempoolTransaction? loadedTx) == true
            && loadedTx is not null)
        {
            return TryCompleteValueWithoutBlobsRead(hash, lightTx, lightCellMask, loadedTx, out blobTx);
        }

        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            if (!base.TryGetValueNonLocked(hash, out MempoolTransaction? currentLightTx))
            {
                blobTx = default;
                return false;
            }

            if (TryGetCurrentValueWithoutBlobsNonLocked(hash, out blobTx))
            {
                return true;
            }

            if (!MatchesLightTransactionSnapshot(currentLightTx, lightTx, lightCellMask))
            {
                blobTx = default;
                return false;
            }

            if (!_metadataFallbackReads.Add(hash))
            {
                blobTx = default;
                return false;
            }
        }

        try
        {
            bool loaded = _blobTxStorage is IBlobTxElidedReadStorage elidedReadStorage
                ? elidedReadStorage.TryGetFullRecordWithoutBlobs(hash, lightTx.SenderAddress, lightTx.Timestamp, out loadedTx)
                : _blobTxStorage.TryGet(hash, lightTx.SenderAddress, lightTx.Timestamp, out loadedTx);
            if (!loaded || loadedTx is null)
            {
                blobTx = default;
                return false;
            }

            bool readCompleted = TryCompleteValueWithoutBlobsRead(hash, lightTx, lightCellMask, loadedTx, out blobTx);
            if (readCompleted)
            {
                TryPersistMetadataRecord(loadedTx);
            }

            return readCompleted;
        }
        finally
        {
            using McsLock.Disposable lockRelease = Lock.Acquire();
            _metadataFallbackReads.Remove(hash);
        }
    }

    private bool TryCompleteValueWithoutBlobsRead(
        ValueHash256 hash,
        MempoolTransaction lightTx,
        BlobCellMask lightCellMask,
        MempoolTransaction loadedTx,
        [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        if (!base.TryGetValueNonLocked(hash, out MempoolTransaction? currentLightTx))
        {
            blobTx = default;
            return false;
        }

        if (TryGetCurrentValueWithoutBlobsNonLocked(hash, out blobTx))
        {
            return true;
        }

        if (!MatchesLightTransactionSnapshot(currentLightTx, lightTx, lightCellMask))
        {
            blobTx = default;
            return false;
        }

        // Built from the storage record, so it is payer-less exactly as a full reload is.
        blobTx = BlobTransactionPayload.Elide(loadedTx);
        RestoreAdmissionMetadata(blobTx, currentLightTx);
        _blobTxMetadataCache.Set(hash, blobTx);

        return true;
    }

    private void TryPersistMetadataRecord(MempoolTransaction transaction)
    {
        try
        {
            _blobTxMetadataStorage?.AddWithoutBlobs(transaction);
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error($"Failed to persist sidecar-free blob transaction {transaction.Hash}.", ex);
        }
    }

    private bool TryGetCurrentValueWithoutBlobsNonLocked(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        if (_blobTxMetadataCache.TryGet(hash, out blobTx) && blobTx is not null)
        {
            return true;
        }

        if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate)
            && pendingUpdate.Transaction is not null)
        {
            blobTx = BlobTransactionPayload.Elide(pendingUpdate.Transaction);
            _blobTxMetadataCache.Set(hash, blobTx);
            return true;
        }

        if (_blobTxCache.TryGet(hash, out blobTx) && blobTx is not null)
        {
            blobTx = BlobTransactionPayload.Elide(blobTx);
            _blobTxMetadataCache.Set(hash, blobTx);
            return true;
        }

        blobTx = default;
        return false;
    }

    private static bool MatchesLightTransactionSnapshot(MempoolTransaction currentLightTx, MempoolTransaction lightTx, BlobCellMask lightCellMask) =>
        ReferenceEquals(currentLightTx, lightTx)
        && currentLightTx.Timestamp == lightTx.Timestamp
        && (currentLightTx.Transaction is not LightTransaction currentLightBlobTx
            || currentLightBlobTx.BlobCellMask == lightCellMask);

    protected override bool TryGetValueForCellMergeNonLocked(ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? blobTx)
    {
        if (!base.TryGetValueNonLocked(hash, out _))
        {
            blobTx = default;
            return false;
        }

        if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate)
            && pendingUpdate.Transaction is not null)
        {
            blobTx = pendingUpdate.Transaction;
            return true;
        }

        return _blobTxCache.TryGet(hash, out blobTx);
    }

    /// <remarks>
    /// The full forms are cached only as they are added or read, so after a restart, or once newer transactions have
    /// pushed them out of the cache, the transactions a block is about to include are answered from storage when
    /// engine_getBlobs asks for them. Walking the pool in its own order (each sender's best transaction, then that
    /// sender's following nonces) and loading the misses outside the lock moves those reads off the request path.
    /// </remarks>
    public override int WarmBestBlobs(int maxBlobs) => WarmBestBlobs(maxBlobs, CancellationToken.None);

    internal override int WarmBestBlobs(int maxBlobs, CancellationToken cancellationToken)
    {
        if (maxBlobs <= 0) return 0;
        cancellationToken.ThrowIfCancellationRequested();

        // The miss buffer starts empty so an all-hit pass rents nothing.
        using ArrayPoolListRef<ValueHash256> misses = new(0);
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            int firstCapacity = Math.Min(maxBlobs, _buckets.Count);
            using ArrayPoolListRef<MempoolTransaction> firsts = new(firstCapacity, firstCapacity);
            int firstCount = GetFirstsNonLocked(IsFullBlobTransaction, firsts.AsSpan());
            int blobs = 0;
            // Loading more than the cache holds would evict what was just loaded.
            int cacheCandidates = 0;
            foreach (MempoolTransaction first in firsts.AsSpan()[..firstCount])
            {
                if (!_buckets.TryGetValue(MapToGroup(first), out EnhancedSortedSet<MempoolTransaction>? bucket)) continue;

                foreach (MempoolTransaction lightTx in bucket)
                {
                    // A partial transaction blocks this sender's following nonces.
                    if (!IsFullBlobTransaction(lightTx)) break;
                    if (blobs >= maxBlobs || cacheCandidates == _blobTxCacheSize) break;

                    blobs += lightTx.Transaction.GetBlobCount();
                    ValueHash256 hash = lightTx.Hash!.ValueHash256;
                    if (!_pendingBlobUpdates.ContainsKey(hash))
                    {
                        if (_blobTxCache.TryGet(hash, out _))
                        {
                            cacheCandidates++;
                        }
                        else
                        {
                            misses.Add(hash);
                            cacheCandidates++;
                        }
                    }
                }

                if (blobs >= maxBlobs || cacheCandidates == _blobTxCacheSize) break;
            }
        }

        int loaded = 0;
        foreach (ValueHash256 hash in misses.AsSpan())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryGetFullBlobTransactionOutsideLock(hash, out _, cancellationToken)) loaded++;
        }

        return loaded;
    }

    private static bool IsFullBlobTransaction(MempoolTransaction transaction) =>
        transaction.Transaction is LightTransaction { BlobCellMask.IsFull: true };

    public override int TryGetBlobsAndProofsV1(
         byte[][] requestedBlobVersionedHashes,
         Span<byte[]?> blobs,
         Span<ReadOnlyMemory<byte>> proofs)
    {
        int found = 0;
        using ArrayPoolListRef<TxLookupKey> dbKeys = new(requestedBlobVersionedHashes.Length);
        using ArrayPoolListRef<MempoolTransaction> dbLightTransactions = new(requestedBlobVersionedHashes.Length);
        using ArrayPoolListRef<int> missOutputIndex = new(requestedBlobVersionedHashes.Length);
        using ArrayPoolListRef<int> missBlobIndex = new(requestedBlobVersionedHashes.Length);

        // Phase 1: Under lock — in-memory lookups only
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            for (int i = 0; i < requestedBlobVersionedHashes.Length; i++)
            {
                byte[] requestedBlobVersionedHash = requestedBlobVersionedHashes[i];
                if (!BlobIndex.TryGetValue(requestedBlobVersionedHash, out List<Hash256>? txHashes))
                    continue;

                foreach (Hash256 hash in CollectionsMarshal.AsSpan(txHashes))
                {
                    if (!TryGetFullBlobCandidateNonLocked(hash, requestedBlobVersionedHash, out _, out int indexOfBlob))
                        continue;

                    // Try cache first — on hit, populate and stop searching for this blob hash
                    MempoolTransaction? cachedTx = _pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate)
                        ? pendingUpdate.Transaction
                        : default;
                    if ((cachedTx is not null || _blobTxCache.TryGet(hash, out cachedTx))
                        && cachedTx?.NetworkWrapper is ShardBlobNetworkWrapper { Version: ProofVersion.V1 } cachedWrapper
                        && cachedWrapper.HasFullBlobs())
                    {
                        blobs[i] = cachedWrapper.Blobs[indexOfBlob];
                        proofs[i] = cachedWrapper.GetProofs(Ckzg.CellsPerExtBlob * indexOfBlob, Ckzg.CellsPerExtBlob);
                        found++;
                        break;
                    }
                }

                if (blobs[i] is not null)
                {
                    continue;
                }

                int dbCandidateCount = 0;
                foreach (Hash256 hash in CollectionsMarshal.AsSpan(txHashes))
                {
                    if (TryGetFullBlobCandidateNonLocked(
                        hash,
                        requestedBlobVersionedHash,
                        out MempoolTransaction? lightTx,
                        out int indexOfBlob))
                    {
                        dbKeys.Add(new TxLookupKey(hash, lightTx.SenderAddress!, lightTx.Timestamp));
                        dbLightTransactions.Add(lightTx);
                        missOutputIndex.Add(i);
                        missBlobIndex.Add(indexOfBlob);
                        if (++dbCandidateCount == MaxFullBlobCandidatesPerHash)
                        {
                            break;
                        }
                    }
                }
            }
        }

        // Phase 2: Outside lock — single RocksDB MultiGet for all misses
        int missCount = dbKeys.Count;
        if (missCount > 0)
        {
            MempoolTransaction[] dbResults = ArrayPool<MempoolTransaction>.Shared.Rent(missCount);
            try
            {
                Array.Clear(dbResults, 0, missCount);
                ReadDistinctBlobTransactions(dbKeys.UnsafeGetInternalArray(), missCount, dbResults);

                using McsLock.Disposable lockRelease = Lock.Acquire();
                for (int m = 0; m < missCount; m++)
                {
                    int outIdx = missOutputIndex[m];
                    if (blobs[outIdx] is not null)
                    {
                        continue;
                    }

                    TxLookupKey dbKey = dbKeys[m];
                    if (!base.TryGetValueNonLocked(dbKey.Hash, out MempoolTransaction? currentLightTx)
                        || !ReferenceEquals(currentLightTx, dbLightTransactions[m])
                        || currentLightTx.SenderAddress != dbKey.Sender
                        || currentLightTx.Timestamp != dbKey.Timestamp
                        || currentLightTx.Transaction is not LightTransaction currentLightBlobTx
                        || currentLightBlobTx.ProofVersion != ProofVersion.V1
                        || !currentLightBlobTx.BlobCellMask.IsFull)
                    {
                        continue;
                    }

                    MempoolTransaction? fullTx;
                    bool cacheStorageResult = false;
                    if (_pendingBlobUpdates.TryGetValue(dbKey.Hash, out PendingBlobUpdate? pendingUpdate)
                        && pendingUpdate.Transaction is not null)
                    {
                        fullTx = pendingUpdate.Transaction;
                    }
                    else if (!_blobTxCache.TryGet(dbKey.Hash, out fullTx))
                    {
                        fullTx = dbResults[m];
                        cacheStorageResult = true;
                    }

                    int blobIdx = missBlobIndex[m];
                    if (fullTx?.NetworkWrapper is not ShardBlobNetworkWrapper { Version: ProofVersion.V1 } wrapper
                        || !wrapper.HasFullBlobs()
                        || (uint)blobIdx >= (uint)wrapper.Blobs.Length
                        || Ckzg.CellsPerExtBlob * (blobIdx + 1) > wrapper.ProofCount)
                    {
                        continue;
                    }

                    blobs[outIdx] = wrapper.Blobs[blobIdx];
                    proofs[outIdx] = wrapper.GetProofs(Ckzg.CellsPerExtBlob * blobIdx, Ckzg.CellsPerExtBlob);
                    found++;

                    if (cacheStorageResult)
                    {
                        RestoreAdmissionMetadata(fullTx, currentLightTx);
                        _blobTxCache.Set(dbKey.Hash, fullTx);
                    }
                }
            }
            finally
            {
                ArrayPool<MempoolTransaction>.Shared.Return(dbResults, clearArray: true);
            }
        }

        return found;
    }

    private void ReadDistinctBlobTransactions(TxLookupKey[] keys, int count, MempoolTransaction[] results)
    {
        if (count == 1)
        {
            _blobTxStorage.TryGetMany(keys, count, results);
            return;
        }

        using ArrayPoolListRef<int> resultIndices = new(count, count);
        int distinctCount = 0;
        if (count <= 512)
        {
            int tableSize = 2;
            while (tableSize < count * 2) tableSize <<= 1;
            using ArrayPoolListRef<int> slots = new(tableSize, tableSize);
            for (int i = 0; i < count; i++)
            {
                int slot = keys[i].GetHashCode() & (tableSize - 1);
                while (slots[slot] != 0 && keys[slots[slot] - 1] != keys[i])
                {
                    slot = (slot + 1) & (tableSize - 1);
                }

                if (slots[slot] == 0)
                {
                    slots[slot] = i + 1;
                    resultIndices[i] = distinctCount++;
                }
                else
                {
                    resultIndices[i] = resultIndices[slots[slot] - 1];
                }
            }
        }
        else
        {
            Dictionary<TxLookupKey, int> indices = [with(count)];
            for (int i = 0; i < count; i++)
            {
                if (!indices.TryGetValue(keys[i], out int index))
                {
                    index = distinctCount++;
                    indices.Add(keys[i], index);
                }

                resultIndices[i] = index;
            }
        }

        if (distinctCount == count)
        {
            _blobTxStorage.TryGetMany(keys, count, results);
            return;
        }

        using ArrayPoolListRef<TxLookupKey> distinctKeys = new(distinctCount);
        for (int i = 0; i < count; i++)
        {
            if (resultIndices[i] == distinctKeys.Count) distinctKeys.Add(keys[i]);
        }
        _blobTxStorage.TryGetMany(distinctKeys.UnsafeGetInternalArray(), distinctCount, results);

        // Expand backwards so mapped results are not overwritten before reuse.
        for (int i = count - 1; i >= 0; i--)
        {
            results[i] = results[resultIndices[i]];
        }
    }

    private bool TryGetFullBlobCandidateNonLocked(
        Hash256 hash,
        byte[] requestedBlobVersionedHash,
        [NotNullWhen(true)] out MempoolTransaction? lightTx,
        out int blobIndex)
    {
        if (!base.TryGetValueNonLocked(hash, out lightTx)
            || lightTx.Transaction is not LightTransaction { ProofVersion: ProofVersion.V1, BlobCellMask.IsFull: true }
            || lightTx.BlobVersionedHashes is not { Length: > 0 } blobVersionedHashes)
        {
            blobIndex = -1;
            return false;
        }

        for (int i = 0; i < blobVersionedHashes.Length; i++)
        {
            if (Bytes.AreEqual(blobVersionedHashes[i], requestedBlobVersionedHash))
            {
                blobIndex = i;
                return true;
            }
        }

        lightTx = default;
        blobIndex = -1;
        return false;
    }

    public override bool TryGetCells(ValueHash256 hash, BlobCellMask requestedMask, out BlobCellMask availableMask, out byte[][]? cells)
    {
        if (TryGetFullBlobTransactionOutsideLock(hash, out MempoolTransaction? blobTx)
            && blobTx.NetworkWrapper is ShardBlobNetworkWrapper wrapper
            && FrameTxSponsoredGossipPolicy.Instance.ShouldGossipTransaction(blobTx.Transaction)
            && TryGetFlattenedCellsFromValidatedBlobs(wrapper, blobTx.BlobVersionedHashes, requestedMask, out byte[][] flattenedCells))
        {
            availableMask = wrapper.GetAvailableCellMask() & requestedMask;
            cells = flattenedCells;
            return true;
        }

        availableMask = default;
        cells = default;
        return false;
    }

    public override bool TryGetBlobCellsAndProofsV1(
        byte[] requestedBlobVersionedHash,
        BlobCellMask requestedMask,
        out BlobCellMask availableMask,
        out byte[][]? cells,
        out byte[][]? proofs)
    {
        if (!TryLoadBlobCellsCandidates(requestedBlobVersionedHash, requestedMask, out ArrayPoolList<BlobCellsCandidate>? loadedCandidates, out bool hasV1Candidate))
        {
            availableMask = default;
            cells = hasV1Candidate ? [] : default;
            proofs = hasV1Candidate ? [] : default;
            return hasV1Candidate;
        }

        using ArrayPoolList<BlobCellsCandidate> ownedCandidates = loadedCandidates;
        return TryBuildBlobCellsAndProofsResponse(
            loadedCandidates,
            requestedBlobVersionedHash,
            requestedMask,
            ExtendedCellsCache,
            out availableMask,
            out cells,
            out proofs);
    }

    internal override int TryGetBlobCellsAndProofsV1(
        byte[][] requestedBlobVersionedHashes,
        BlobCellMask requestedMask,
        BlobCellMask[] availableMasks,
        byte[][]?[] cells,
        byte[][]?[] proofs)
    {
        int count = requestedBlobVersionedHashes.Length;
        if (count == 0)
        {
            return 0;
        }

        if (count == 1 || !HasExtendedCells(requestedMask))
        {
            int found = 0;
            for (int i = 0; i < count; i++)
            {
                if (TryGetBlobCellsAndProofsV1(requestedBlobVersionedHashes[i], requestedMask, out availableMasks[i], out cells[i], out proofs[i]))
                {
                    found++;
                }
            }

            return found;
        }

        ArrayPoolList<BlobCellsCandidate>?[] allCandidates = new ArrayPoolList<BlobCellsCandidate>?[count];
        int emptyV1Found = 0;
        int candidateEntries = 0;
        for (int i = 0; i < count; i++)
        {
            if (TryLoadBlobCellsCandidates(requestedBlobVersionedHashes[i], requestedMask, out ArrayPoolList<BlobCellsCandidate>? loadedCandidates, out bool hasV1Candidate))
            {
                allCandidates[i] = loadedCandidates;
                candidateEntries++;
            }
            else if (hasV1Candidate)
            {
                availableMasks[i] = default;
                cells[i] = [];
                proofs[i] = [];
                emptyV1Found++;
            }
            else
            {
                availableMasks[i] = default;
                cells[i] = default;
                proofs[i] = default;
            }
        }

        try
        {
            return emptyV1Found + BuildBlobCellsAndProofsResponses(
                allCandidates,
                requestedBlobVersionedHashes,
                requestedMask,
                availableMasks,
                cells,
                proofs,
                candidateEntries);
        }
        finally
        {
            DisposeCandidates(allCandidates);
        }
    }

    private bool TryLoadBlobCellsCandidates(
        byte[] requestedBlobVersionedHash,
        BlobCellMask requestedMask,
        [NotNullWhen(true)] out ArrayPoolList<BlobCellsCandidate>? loadedCandidates,
        out bool hasV1Candidate)
    {
        using ArrayPoolListRef<PersistentBlobCellsCandidate> candidates = new(0);
        hasV1Candidate = false;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            if (!BlobIndex.TryGetValue(requestedBlobVersionedHash, out List<Hash256>? txHashes))
            {
                loadedCandidates = null;
                return false;
            }

            BlobCellMask capturedMask = BlobCellMask.Empty;
            foreach (Hash256 hash in CollectionsMarshal.AsSpan(txHashes))
            {
                if (!base.TryGetValueNonLocked(hash, out MempoolTransaction? lightTx)
                    || lightTx.Transaction is not LightTransaction { ProofVersion: ProofVersion.V1 } lightBlobTx
                    || !TryFindBlobIndex(lightTx.Transaction, requestedBlobVersionedHash, out int blobIndex))
                {
                    continue;
                }

                hasV1Candidate = true;
                BlobCellMask candidateMask = lightBlobTx.BlobCellMask & requestedMask;
                if (!candidateMask.Except(capturedMask).IsEmpty)
                {
                    candidates.Add(new PersistentBlobCellsCandidate(hash.ValueHash256, blobIndex, candidateMask));
                    capturedMask |= candidateMask;
                    if (capturedMask == requestedMask || candidates.Count == MaxBlobCellCandidates)
                    {
                        break;
                    }
                }
            }
        }

        if (candidates.Count == 0)
        {
            loadedCandidates = null;
            return false;
        }

        candidates.Sort(static (x, y) => y.AvailableMask.Count.CompareTo(x.AvailableMask.Count));
        ArrayPoolList<BlobCellsCandidate> resolvedCandidates = [with(Math.Min(candidates.Count, requestedMask.Count))];
        BlobCellMask loadedMask = BlobCellMask.Empty;
        int candidateLoads = 0;
        for (int i = 0;
             i < candidates.Count && loadedMask != requestedMask && candidateLoads < BlobCellMask.CellCount;
             i++)
        {
            PersistentBlobCellsCandidate candidate = candidates[i];
            if ((candidate.AvailableMask.Except(loadedMask)).IsEmpty)
            {
                continue;
            }

            candidateLoads++;
            if (!TryGetFullBlobTransactionOutsideLock(candidate.Hash, out MempoolTransaction? blobTx)
                || blobTx.NetworkWrapper is not ShardBlobNetworkWrapper { Version: ProofVersion.V1 } wrapper)
            {
                continue;
            }

            BlobCellMask actualMask = wrapper.GetAvailableCellMask() & requestedMask;
            if ((actualMask.Except(loadedMask)).IsEmpty)
            {
                continue;
            }

            resolvedCandidates.Add(new BlobCellsCandidate(wrapper, candidate.BlobIndex));
            loadedMask |= actualMask;
        }

        if (resolvedCandidates.Count == 0)
        {
            resolvedCandidates.Dispose();
            loadedCandidates = null;
            hasV1Candidate = false;
            return false;
        }

        loadedCandidates = resolvedCandidates;
        return true;
    }

    private bool TryGetFullBlobTransactionOutsideLock(
        ValueHash256 hash,
        [NotNullWhen(true)] out MempoolTransaction? fullBlobTx,
        CancellationToken cancellationToken = default)
    {
        MempoolTransaction? lightTx;
        BlobCellMask lightCellMask;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            if (!base.TryGetValueNonLocked(hash, out lightTx))
            {
                fullBlobTx = default;
                return false;
            }

            if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate)
                && pendingUpdate.Transaction is not null)
            {
                fullBlobTx = pendingUpdate.Transaction;
                return true;
            }

            if (_blobTxCache.TryGet(hash, out fullBlobTx))
            {
                return true;
            }

            lightCellMask = lightTx.Transaction is LightTransaction lightBlobTx
                ? lightBlobTx.BlobCellMask
                : BlobCellMask.Empty;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (lightTx.SenderAddress is null
            || !_blobTxStorage.TryGet(hash, lightTx.SenderAddress, lightTx.Timestamp, out fullBlobTx))
        {
            fullBlobTx = default;
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            if (!base.TryGetValueNonLocked(hash, out MempoolTransaction? currentLightTx))
            {
                fullBlobTx = default;
                return false;
            }

            if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate)
                && pendingUpdate.Transaction is not null)
            {
                fullBlobTx = pendingUpdate.Transaction;
                _blobTxCache.Set(hash, fullBlobTx);
                return true;
            }

            if (_blobTxCache.TryGet(hash, out MempoolTransaction? currentCachedTx))
            {
                fullBlobTx = currentCachedTx;
                return true;
            }

            if (!ReferenceEquals(currentLightTx, lightTx)
                || currentLightTx.Timestamp != lightTx.Timestamp
                || currentLightTx.Transaction is LightTransaction currentLightBlobTx
                    && currentLightBlobTx.BlobCellMask != lightCellMask)
            {
                fullBlobTx = default;
                return false;
            }

            RestoreAdmissionMetadata(fullBlobTx, currentLightTx);
            _blobTxCache.Set(hash, fullBlobTx);
            return true;
        }
    }

    /// <summary>Puts back onto a storage-loaded copy what only the pooled record carries.</summary>
    /// <remarks>
    /// EIP-8141 resolves the payer at admission and records it on the light record, but the wire form kept in
    /// storage has no room for it, so a reloaded copy would otherwise read as having resolved none.
    /// </remarks>
    private static void RestoreAdmissionMetadata(MempoolTransaction fullBlobTx, MempoolTransaction lightTx)
    {
        fullBlobTx.PayerAddress = lightTx.PayerAddress;
        fullBlobTx.PayerExposure = lightTx.PayerExposure;
        fullBlobTx.FrameMaxGas = lightTx.FrameMaxGas;
    }

    protected override bool Remove(ValueHash256 hash, out MempoolTransaction? tx)
    {
        if (base.Remove(hash, out tx))
        {
            _unpersistableBlobUpdates.Remove(hash);
            bool hasPendingUpdate = false;
            DateTimeOffset? retryAt = null;
            if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingUpdate))
            {
                hasPendingUpdate = true;
                pendingUpdate.Token = ++_nextBlobUpdateToken;
                pendingUpdate.Transaction = default;
                pendingUpdate.Timestamp = tx?.Timestamp ?? pendingUpdate.Timestamp;
                pendingUpdate.DeleteTimestamps.Add(pendingUpdate.Timestamp);
                pendingUpdate.RetryCount = 0;
                if (!pendingUpdate.WriterActive)
                {
                    retryAt = _timeProvider.GetUtcNow();
                    pendingUpdate.NextRetryAt = retryAt;
                }
            }

            if (tx is not null)
            {
                if (_batchStorageDeletes)
                {
                    AddBatchedDeleteNonLocked(new BlobTxDeleteKey(hash, tx.Timestamp));
                }
                else if (!hasPendingUpdate)
                {
                    _blobTxStorage.Delete(hash, tx.Timestamp);
                }
            }

            _blobTxCache.Delete(hash);
            _blobTxMetadataCache.Delete(hash);
            if (retryAt is { } pendingRetryAt)
            {
                ScheduleBlobUpdateRetry(pendingRetryAt);
            }

            return true;
        }

        return false;
    }

    internal override void UpdatePoolForRevalidation(IAccountStateProvider accounts, UpdateGroupDelegate updateElements)
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();

        Debug.Assert(!_batchStorageDeletes);
        try
        {
            FlushPendingRevalidationDeletesNonLocked();
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error("Failed to flush retained blob revalidation deletes before revalidating the pool.", ex);
        }

        _batchStorageDeletes = true;
        try
        {
            UpdatePoolNonLocked(accounts, updateElements);
        }
        finally
        {
            _batchStorageDeletes = false;
        }

        FlushPendingRevalidationDeletesNonLocked();
    }

    internal override bool TryFlushPendingRevalidationDeletes()
    {
        using McsLock.Disposable lockRelease = Lock.Acquire();
        return FlushPendingRevalidationDeletesNonLocked();
    }

    private bool FlushPendingRevalidationDeletesNonLocked()
    {
        if (_batchedDeletes.Count == 0)
        {
            return true;
        }

        using ArrayPoolList<BlobTxDeleteKey> deletes = new(_batchedDeletes.Count);
        bool hasUnflushedDelete = false;
        foreach (KeyValuePair<ValueHash256, BatchedDeletes> pendingDeletes in _batchedDeletes)
        {
            if (base.TryGetValueNonLocked(pendingDeletes.Key, out _))
            {
                hasUnflushedDelete = true;
                continue;
            }

            if (_pendingBlobUpdates.TryGetValue(pendingDeletes.Key, out PendingBlobUpdate? pendingUpdate)
                && pendingUpdate.WriterActive)
            {
                hasUnflushedDelete = true;
                continue;
            }

            deletes.Add(pendingDeletes.Value.First);
            if (pendingDeletes.Value.Additional is { } additional)
            {
                deletes.AddRange(CollectionsMarshal.AsSpan(additional));
            }
        }

        if (_blobTxStorage is IAtomicBlobTxStorage batchStorage)
        {
            if (deletes.Count > 0)
            {
                batchStorage.DeleteMany(deletes.AsSpan());
            }
        }
        else
        {
            // No timestamp-only fallback exists; Delete also removes hash-keyed records owned by a reinserted transaction.
            for (int i = 0; i < deletes.Count; i++)
            {
                BlobTxDeleteKey key = deletes[i];
                _blobTxStorage.Delete(key.Hash, key.Timestamp);
            }
        }

        for (int i = 0; i < deletes.Count; i++)
        {
            _batchedDeletes.Remove(deletes[i].Hash);
        }

        return !hasUnflushedDelete;
    }

    protected override void OnBlobTransactionUpdatedNonLocked(MempoolTransaction blobTx)
    {
        ValueHash256 hash = blobTx.Hash!.ValueHash256;
        UpdateLightMetadataNonLocked(hash, blobTx);
        TryGetBlobTxSortingEquivalent(blobTx.Hash!, out MempoolTransaction? lightTx);

        _blobTxCache.Set(hash, blobTx);
        if (!_pendingBlobUpdates.ContainsKey(hash) && _pendingBlobUpdates.Count >= _maxPendingBlobUpdates)
        {
            if (lightTx is not null)
            {
                _unpersistableBlobUpdates[hash] = lightTx;
            }
        }
        else
        {
            _ = TrackBlobUpdateNonLocked(blobTx);
        }
    }

    protected override void OnBlobTransactionUpdated(ValueHash256 hash, in UInt256 updateTimestamp)
    {
        PendingBlobUpdate state;
        bool removeUnpersistableTransaction;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            removeUnpersistableTransaction = _unpersistableBlobUpdates.Remove(hash, out MempoolTransaction? failedGeneration)
                && base.TryGetValueNonLocked(hash, out MempoolTransaction? currentLightTx)
                && ReferenceEquals(currentLightTx, failedGeneration);
            if (removeUnpersistableTransaction)
            {
                state = null!;
            }
            else if (!_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? pendingState)
                || pendingState.WriterActive)
            {
                return;
            }
            else
            {
                state = pendingState;
                state.WriterActive = true;
                state.NextRetryAt = null;
            }
        }

        if (removeUnpersistableTransaction)
        {
            try
            {
                TryRemove(hash);
            }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error($"Failed to evict blob transaction {hash} after persistence retry capacity was exhausted.", ex);
            }

            if (_logger.IsError) _logger.Error($"Evicted blob transaction {hash} because persistence retry capacity was exhausted.");
            return;
        }

        int failedWriteAttempts = 0;
        try
        {
            while (true)
            {
                long token;
                MempoolTransaction? transaction;
                UInt256[] deleteTimestamps;
                using (McsLock.Disposable lockRelease = Lock.Acquire())
                {
                    if (!_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? current)
                        || !ReferenceEquals(current, state))
                    {
                        return;
                    }

                    token = current.Token;
                    transaction = current.Transaction;
                    deleteTimestamps = [.. current.DeleteTimestamps];
                }

                try
                {
                    if (transaction is not null)
                    {
                        PersistBlobTransaction(transaction, deleteTimestamps);
                    }
                    else
                    {
                        DeleteBlobTransactions(hash, deleteTimestamps);
                    }

                    failedWriteAttempts = 0;
                    using McsLock.Disposable lockRelease = Lock.Acquire();
                    if (!_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? current)
                        || !ReferenceEquals(current, state))
                    {
                        return;
                    }

                    if (current.Token == token)
                    {
                        _pendingBlobUpdates.Remove(hash);
                        CompleteRetainedDeletesNonLocked(hash);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    bool retry;
                    DateTimeOffset? retryAt = null;
                    using (McsLock.Disposable lockRelease = Lock.Acquire())
                    {
                        if (!_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? current)
                            || !ReferenceEquals(current, state))
                        {
                            throw;
                        }

                        retry = ++failedWriteAttempts < MaxBlobUpdateWriteAttempts;
                        if (!retry)
                        {
                            retryAt = PrepareBlobUpdateRetryNonLocked(current);
                        }
                    }

                    if (!retry)
                    {
                        if (_logger.IsError) _logger.Error($"Failed to persist blob transaction update for {hash}; retry scheduled.", ex);
                        ScheduleBlobUpdateRetry(retryAt!.Value);
                        return;
                    }
                }
            }
        }
        finally
        {
            DateTimeOffset? retryAt = null;
            using (McsLock.Disposable lockRelease = Lock.Acquire())
            {
                if (_pendingBlobUpdates.TryGetValue(hash, out PendingBlobUpdate? current)
                    && ReferenceEquals(current, state)
                    && current.WriterActive)
                {
                    retryAt = PrepareBlobUpdateRetryNonLocked(current);
                }
            }

            if (retryAt is { } pendingRetryAt)
            {
                ScheduleBlobUpdateRetry(pendingRetryAt);
            }
        }
    }

    private DateTimeOffset PrepareBlobUpdateRetryNonLocked(PendingBlobUpdate pendingUpdate)
    {
        pendingUpdate.WriterActive = false;
        int retryExponent = Math.Min(pendingUpdate.RetryCount++, MaxBlobUpdateRetryExponent);
        DateTimeOffset retryAt = _timeProvider.GetUtcNow() + InitialBlobUpdateRetryDelay * (1 << retryExponent);
        pendingUpdate.NextRetryAt = retryAt;
        return retryAt;
    }

    private void PersistBlobTransaction(MempoolTransaction transaction, HashSet<UInt256> obsoleteTimestamps)
    {
        using ArrayPoolSpan<UInt256> timestamps = new(obsoleteTimestamps.Count);
        int index = 0;
        foreach (UInt256 timestamp in obsoleteTimestamps)
        {
            timestamps[index++] = timestamp;
        }

        PersistBlobTransaction(transaction, timestamps);
    }

    private void PersistBlobTransaction(MempoolTransaction transaction, scoped ReadOnlySpan<UInt256> obsoleteTimestamps)
    {
        if (_blobTxStorage is IAtomicBlobTxStorage batchStorage)
        {
            batchStorage.Replace(transaction, obsoleteTimestamps);
            return;
        }

        for (int i = 0; i < obsoleteTimestamps.Length; i++)
        {
            _blobTxStorage.Delete(transaction.Hash!, obsoleteTimestamps[i]);
        }

        _blobTxStorage.Add(transaction);
    }

    private void DeleteBlobTransactions(
        in ValueHash256 hash,
        scoped ReadOnlySpan<UInt256> timestamps)
    {
        if (_blobTxStorage is IAtomicBlobTxStorage batchStorage)
        {
            using ArrayPoolSpan<BlobTxDeleteKey> keys = new(timestamps.Length);
            for (int i = 0; i < timestamps.Length; i++)
            {
                keys[i] = new BlobTxDeleteKey(hash, timestamps[i]);
            }

            batchStorage.DeleteMany(keys);
            return;
        }

        for (int i = 0; i < timestamps.Length; i++)
        {
            _blobTxStorage.Delete(hash, timestamps[i]);
        }
    }

    private void PersistInsertedBlobTransaction(MempoolTransaction transaction)
    {
        ValueHash256 hash = transaction.Hash!.ValueHash256;
        if (!_batchedDeletes.TryGetValue(hash, out BatchedDeletes obsoleteTransactions))
        {
            _blobTxStorage.Add(transaction);
            return;
        }

        using ArrayPoolSpan<UInt256> obsoleteTimestamps = new(obsoleteTransactions.Count);
        obsoleteTimestamps[0] = obsoleteTransactions.First.Timestamp;
        if (obsoleteTransactions.Additional is { } additional)
        {
            for (int i = 0; i < additional.Count; i++)
            {
                obsoleteTimestamps[i + 1] = additional[i].Timestamp;
            }
        }

        try
        {
            PersistBlobTransaction(transaction, obsoleteTimestamps);
            CompleteRetainedDeletesNonLocked(hash);
        }
        catch
        {
            // Retained deletes must remain retryable even when the ordinary cell-update queue is full.
            PendingBlobUpdate pendingUpdate = TrackBlobUpdateNonLocked(transaction);
            DateTimeOffset retryAt = _timeProvider.GetUtcNow();
            pendingUpdate.NextRetryAt = retryAt;
            ScheduleBlobUpdateRetry(retryAt);
            throw;
        }
    }

    private void AddBatchedDeleteNonLocked(in BlobTxDeleteKey key)
    {
        ref BatchedDeletes deletes = ref CollectionsMarshal.GetValueRefOrAddDefault(
            _batchedDeletes,
            key.Hash,
            out bool exists);
        if (!exists)
        {
            deletes.First = key;
            return;
        }

        deletes.AddAdditional(key);
    }

    private void CompleteRetainedDeletesNonLocked(in ValueHash256 hash)
    {
        if (_batchedDeletes.Remove(hash))
        {
            _onRetainedDeletesFlushed?.Invoke();
        }
    }

    private void ScheduleBlobUpdateRetry(DateTimeOffset retryAt)
    {
        lock (_blobUpdateRetryTimerLock)
        {
            if (Volatile.Read(ref _disposed) != 0
                || _nextBlobUpdateRetryAt is { } scheduledAt && scheduledAt <= retryAt)
            {
                return;
            }

            _nextBlobUpdateRetryAt = retryAt;
            _blobUpdateRetryTimer ??= _timeProvider.CreateTimer(
                static state => ((PersistentBlobTxDistinctSortedPool)state!).RetryPendingBlobUpdatesSafely(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            TimeSpan dueTime = retryAt - _timeProvider.GetUtcNow();
            _blobUpdateRetryTimer.Change(dueTime > TimeSpan.Zero ? dueTime : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private void RetryPendingBlobUpdatesSafely()
    {
        try
        {
            RetryPendingBlobUpdates();
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error("Failed to run blob transaction persistence retries; retry rescheduled.", ex);
            ScheduleBlobUpdateRetry(_timeProvider.GetUtcNow() + InitialBlobUpdateRetryDelay);
        }
    }

    private void RetryPendingBlobUpdates()
    {
        lock (_blobUpdateRetryTimerLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            _nextBlobUpdateRetryAt = null;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<(ValueHash256 Hash, UInt256 Timestamp)>? retries = null;
        DateTimeOffset? nextRetryAt = null;
        using (McsLock.Disposable lockRelease = Lock.Acquire())
        {
            foreach (KeyValuePair<ValueHash256, PendingBlobUpdate> entry in _pendingBlobUpdates)
            {
                PendingBlobUpdate state = entry.Value;
                if (state.WriterActive)
                {
                    continue;
                }

                if (state.NextRetryAt is { } retryAt && retryAt > now)
                {
                    nextRetryAt = nextRetryAt is null || retryAt < nextRetryAt ? retryAt : nextRetryAt;
                    continue;
                }

                (retries ??= []).Add((entry.Key, state.Timestamp));
            }
        }

        if (nextRetryAt is { } scheduledRetryAt)
        {
            ScheduleBlobUpdateRetry(scheduledRetryAt);
        }

        if (retries is null)
        {
            return;
        }

        for (int i = 0; i < retries.Count; i++)
        {
            (ValueHash256 hash, UInt256 timestamp) = retries[i];
            OnBlobTransactionUpdated(hash, timestamp);
        }
    }

    private PendingBlobUpdate TrackBlobUpdateNonLocked(MempoolTransaction tx)
    {
        long token = ++_nextBlobUpdateToken;
        if (_pendingBlobUpdates.TryGetValue(tx.Hash!, out PendingBlobUpdate? pendingUpdate))
        {
            pendingUpdate.Token = token;
            pendingUpdate.Transaction = tx;
            pendingUpdate.Timestamp = tx.Timestamp;
            pendingUpdate.RetryCount = 0;
            pendingUpdate.NextRetryAt = null;
            return pendingUpdate;
        }

        PendingBlobUpdate newPendingUpdate = new(token, tx, tx.Timestamp);
        // The writer consumes these deletes atomically with its own write before clearing the retained set.
        if (_batchedDeletes.TryGetValue(tx.Hash!.ValueHash256, out BatchedDeletes deletes))
        {
            newPendingUpdate.DeleteTimestamps.Add(deletes.First.Timestamp);
            if (deletes.Additional is { } additional)
            {
                for (int i = 0; i < additional.Count; i++)
                {
                    newPendingUpdate.DeleteTimestamps.Add(additional[i].Timestamp);
                }
            }
        }

        _pendingBlobUpdates[tx.Hash!] = newPendingUpdate;
        return newPendingUpdate;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ITimer? retryTimer;
        lock (_blobUpdateRetryTimerLock)
        {
            retryTimer = _blobUpdateRetryTimer;
            _blobUpdateRetryTimer = null;
            _nextBlobUpdateRetryAt = null;
        }

        if (retryTimer is not null)
        {
            retryTimer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private readonly record struct PersistentBlobCellsCandidate(
        ValueHash256 Hash,
        int BlobIndex,
        BlobCellMask AvailableMask);

    private struct BatchedDeletes
    {
        public BlobTxDeleteKey First;
        public List<BlobTxDeleteKey>? Additional;
        public readonly int Count => 1 + (Additional?.Count ?? 0);

        public void AddAdditional(in BlobTxDeleteKey key)
        {
            if (key == First || Additional?.Contains(key) == true)
            {
                return;
            }

            (Additional ??= []).Add(key);
        }
    }

    private sealed class PendingBlobUpdate(long token, MempoolTransaction transaction, UInt256 timestamp)
    {
        public long Token { get; set; } = token;
        public MempoolTransaction? Transaction { get; set; } = transaction;
        public UInt256 Timestamp { get; set; } = timestamp;
        public HashSet<UInt256> DeleteTimestamps { get; } = [];
        public bool WriterActive { get; set; }
        public int RetryCount { get; set; }
        public DateTimeOffset? NextRetryAt { get; set; }
    }
}
