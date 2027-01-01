// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.Receipts
{
    public class PersistentReceiptStorage : IReceiptStorage, IReceiptMigrationStore, IReceiptPruner
    {
        /// <summary>
        /// Key of the lowest-inserted-receipt-block pointer kept in <see cref="ReceiptsColumns.Default"/>. That column
        /// also holds pre-migration receipts keyed by transaction hash, so the legacy lookup must never decode it.
        /// </summary>
        public static readonly Hash256 LowestInsertedReceiptBlockKey = Keccak.Zero;

        private readonly IColumnsDb<ReceiptsColumns> _database;
        private readonly ISpecProvider _specProvider;
        private readonly bool _eip7668EverEnabled;
        private readonly IReceiptsRecovery _receiptsRecovery;
        private readonly ReceiptsRecovery? _defaultReceiptsRecovery;
        private readonly IDb _receiptsDb;
        private readonly TieredBlockDataStore _receipts;
        private readonly IDb _defaultColumn;
        private readonly IDb _transactionDb;
        private static readonly Hash256 MigrationBlockNumberKey = Keccak.Compute(nameof(MigratedBlockNumber));
        private ulong _migratedBlockNumber;
        private static readonly Hash256 LowestIndexedTxBlockNumberKey = Keccak.Compute(nameof(LowestIndexedTxBlockNumber));
        private ulong _lowestIndexedTxBlockNumber;
        private readonly Lock _lowestIndexedTxBlockNumberLock = new();
        private readonly ReceiptArrayStorageDecoder _storageDecoder;
        private readonly IBlockTree _blockTree;
        private readonly IBlockStore _blockStore;
        private readonly IReceiptConfig _receiptConfig;
        private readonly IStateHistoryCaptureStatus? _historyCaptureStatus;
        private readonly ILogger _logger;

        private const int SweepDeleteSliceSize = 4096;

        /// <summary>Entries examined before cancellation is honoured, so a spent budget costs a walk its tail.</summary>
        private const int SweepMinimumEntriesPerPass = 4096;

        private readonly LruCache<ValueHash256, TxReceipt[]> _receiptsCache;
        private readonly LruKeyCache<ValueHash256> _singleReceiptBlocks;

        // Where recent transactions are, as hints that spare the index read: an entry is added only for a block that
        // holds the transaction and whose index entry is written, and served only while that block is canonical, so a
        // hit names the block the index names. Index writes and removals drop the entries of their transactions.
        private readonly AssociativeCache<ValueHash256, TxLocation> _txLocations;
        private readonly bool _txLocationCacheEnabled;
        private sealed class TxLocation(ulong blockNumber, Hash256 blockHash, long generation)
        {
            public ulong BlockNumber { get; } = blockNumber;
            public Hash256 BlockHash { get; } = blockHash;
            public long Generation { get; } = generation;
        }

        private readonly IDeferredBlockDataWriter? _deferredWriter;

        // Read-through overlay of receipts whose write is still queued. Payload = recovered receipts (served
        // to reads) + the RLP behaviors the deferred write encodes with. Encoding runs on the consumer, off
        // the processing path, since reads use the receipts objects and never the bytes. Null when deferral is off.
        private readonly DeferredWriteOverlay<(TxReceipt[] Receipts, RlpBehaviors Behaviors)>? _pendingReceipts;
        // Block-level canonical overlay served to FindBlockHash until the write lands: set on BlockAddedToMain,
        // cleared by the write. A tx lookup scans these lazily, so processing pays nothing per transaction, and
        // this also doubles as the cancellation ledger - RemoveReceipts clears a block's entry so the write skips.
        private readonly ConcurrentDictionary<ValueHash256, PendingCanonicalEntry> _pendingCanonical = new();
        private long _nextCanonicalSequence;

        private sealed class PendingCanonicalEntry(
            PersistentReceiptStorage owner,
            Block block,
            ulong lastBlockNumber,
            PendingTxIndexValue txIndexValue,
            long publicationSequence) : IDeferredWriteOperation
        {
            public Block Block { get; } = block;
            public ulong LastBlockNumber { get; } = lastBlockNumber;
            public PendingTxIndexValue TxIndexValue { get; } = txIndexValue;
            public long PublicationSequence { get; } = publicationSequence;

            public void Execute() => owner.PersistDeferredCanonical(this);
        }

        private sealed class PruneTxIndexOperation(PersistentReceiptStorage owner, Block block) : IDeferredWriteOperation
        {
            public void Execute()
            {
                // Only skipped blocks take this path. Check the index after earlier queued writes have landed.
                if (block.Transactions.Length > 0) owner.RecordSkippedIndex(block);
                owner.PruneOldTxIndex(block);
            }
        }

        // Serialises deferred receipts/canonical writes and synchronous removals. Shared with _pendingReceipts.
        private readonly Lock _writeLock = new();
        // Direct foreground writes advance this generation at both boundaries; readers suppress cache hits while any are active.
        private long _txLocationCacheGeneration;
        private int _foregroundFallbackWriters;
        private readonly Lock _migratedBlockNumberLock = new();

        // Bodies skipped by StoresBodies, held until capture durably covers their block so a capture breakdown can
        // persist them before the pending state persist prunes the blocks' snapshots — their only other source.
        // Null when derivation is off or capture status is unwired, since then no body is ever skipped.
        private readonly ConcurrentDictionary<ValueHash256, RetainedBody>? _retainedBodies;
        private long _retainedBytes;

        // A block count alone does not bound memory: a block's receipts run from ~100 KB to ~5 MB.
        internal const int MaxRetainedBodies = 1024;
        internal const long MaxRetainedBytes = 256L * 1024 * 1024;

        // Deliberate over-estimates: binding a cap early is harmless, holding more than accounted for is not.
        private const int RetainedReceiptOverhead = 512;
        private const int RetainedLogOverhead = 96;
        private const int RetainedTopicBytes = 56;
        private volatile bool _retentionSaturationLogged;

        private sealed record RetainedBody(ulong BlockNumber, Hash256 BlockHash, TxReceipt[] Receipts, RlpBehaviors Behaviors, long EstimatedBytes);

        /// <summary>
        /// Mirrors the deferred tx-index write: block number under <see cref="IReceiptConfig.CompactTxIndex"/>
        /// (resolved canonically on read, so a reorged-out block self-heals like the persisted form), else block hash.
        /// </summary>
        private readonly record struct PendingTxIndexValue(ulong BlockNumber, Hash256? BlockHash);

        public event EventHandler<BlockReplacementEventArgs>? NewCanonicalReceipts;
        public event EventHandler<ReceiptsEventArgs>? ReceiptsInserted;

        private long _removalVersion;
        private int _activeRemovals;

        public long RemovalVersion => Volatile.Read(ref _activeRemovals) > 0 ? -1 : Volatile.Read(ref _removalVersion);

        public PersistentReceiptStorage(
            IColumnsDb<ReceiptsColumns> receiptsDb,
            [KeyFilter(DbNames.Receipts)] TieredBlockDataStore receipts,
            ISpecProvider specProvider,
            IReceiptsRecovery receiptsRecovery,
            IBlockTree blockTree,
            IBlockStore blockStore,
            IReceiptConfig receiptConfig,
            ReceiptArrayStorageDecoder? storageDecoder = null,
            IDeferredBlockDataWriter? deferredWriter = null,
            IStatePersistenceBarrier? persistenceBarrier = null,
            ILogManager? logManager = null,
            IStateHistoryCaptureStatus? historyCaptureStatus = null)
        {
            _historyCaptureStatus = historyCaptureStatus;
            _deferredWriter = deferredWriter is { Enabled: true } ? deferredWriter : null;
            _database = receiptsDb ?? throw new ArgumentNullException(nameof(receiptsDb));
            _defaultColumn = _database.GetColumnDb(ReceiptsColumns.Default);
            ulong Get(Hash256 key, ulong defaultValue) => _defaultColumn.Get(key)?.ToULongFromBigEndianByteArrayWithoutLeadingZeros() ?? defaultValue;

            _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
            _eip7668EverEnabled = specProvider.GetFinalSpec().IsEip7668Enabled;
            _receiptsRecovery = receiptsRecovery ?? throw new ArgumentNullException(nameof(receiptsRecovery));
            _defaultReceiptsRecovery = receiptsRecovery.GetType() == typeof(ReceiptsRecovery) ? (ReceiptsRecovery)receiptsRecovery : null;
            _receiptsDb = _database.GetColumnDb(ReceiptsColumns.Blocks);
            _receipts = receipts;
            _transactionDb = _database.GetColumnDb(ReceiptsColumns.Transactions);
            _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            _blockStore = blockStore ?? throw new ArgumentNullException(nameof(blockStore));
            _storageDecoder = storageDecoder ?? (receiptConfig is { StoreTxHashes: false } ? ReceiptArrayStorageDecoder.WithoutTxHashes : ReceiptArrayStorageDecoder.Instance);
            _receiptConfig = receiptConfig ?? throw new ArgumentNullException(nameof(receiptConfig));
            int cacheSize = Math.Max(1, receiptConfig.ReceiptsCacheSize);
            _receiptsCache = new(cacheSize, cacheSize, "receipts");
            _singleReceiptBlocks = new(cacheSize, cacheSize, "single receipt blocks");
            int txLocationCacheSize = receiptConfig.TxLookupLimit == ulong.MaxValue
                ? 0
                : Math.Max(0, receiptConfig.TxLookupCacheSize);
            _txLocationCacheEnabled = txLocationCacheSize > 0;
            _txLocations = new(txLocationCacheSize);
            _logger = (logManager ?? LimboLogs.Instance).GetClassLogger<PersistentReceiptStorage>();

            _migratedBlockNumber = Get(MigrationBlockNumberKey, ulong.MaxValue);
            _lowestIndexedTxBlockNumber = Get(LowestIndexedTxBlockNumberKey, 0ul);

            _blockTree.BlockAddedToMain += BlockTreeOnBlockAddedToMain;

            if (_deferredWriter is not null)
            {
                _pendingReceipts = new DeferredWriteOverlay<(TxReceipt[] Receipts, RlpBehaviors Behaviors)>(_deferredWriter, WriteReceipts, _writeLock);
            }

            // Fsync the whole receipts DB WAL (receipts + transaction columns), then the flat files, after the barrier drains the writer.
            if (_deferredWriter is not null || _receipts.StoresInFlatFiles) (persistenceBarrier ?? NullStatePersistenceBarrier.Instance).RegisterFlush(_receipts.FlushWal);

            if (historyCaptureStatus is not null && receiptConfig.DeriveFromState)
            {
                _retainedBodies = new ConcurrentDictionary<ValueHash256, RetainedBody>();
                historyCaptureStatus.WatermarkAdvanced += EvictRetainedBodies;
                historyCaptureStatus.CaptureDisabled += PersistRetainedBodies;
            }
        }

        private void BlockTreeOnBlockAddedToMain(object? sender, BlockReplacementEventArgs e)
        {
            Block block = e.Block;
            ulong lastBlockNumber = _blockTree.FindBestSuggestedHeader()?.Number ?? 0UL;

            // Capture the lookup-limit horizon now, for the deferred writer too; at dequeue time queue lag would skip near-horizon indexes.
            bool shouldIndex = ShouldIndexTxs(block.Number, lastBlockNumber);

            if (_deferredWriter is null)
            {
                if (block.Transactions.Length > 0)
                {
                    if (shouldIndex) WriteForegroundCanonical(block, lastBlockNumber);
                    else RecordSkippedIndex(block);
                }
                NewCanonicalReceipts?.Invoke(this, e);

                // Don't block the main loop on pruning the old index.
                Task.Run(() => PruneOldTxIndex(block));
                return;
            }

            if (shouldIndex)
            {
                PendingTxIndexValue pending = _receiptConfig.CompactTxIndex
                    ? new PendingTxIndexValue(block.Number, null)
                    : new PendingTxIndexValue(0, block.Hash);

                // Publish the block-level entry and enqueue BEFORE the event, so a state persist that observes
                // the block always drains this. FIFO order keeps a reorg remap and the prune correct.
                PendingCanonicalEntry canonical = new(
                    this,
                    block,
                    lastBlockNumber,
                    pending,
                    Interlocked.Increment(ref _nextCanonicalSequence));
                _pendingCanonical[block.Hash!.ValueHash256] = canonical;
                _deferredWriter.Enqueue(canonical);
            }
            else
            {
                _deferredWriter.Enqueue(new PruneTxIndexOperation(this, block));
            }

            NewCanonicalReceipts?.Invoke(this, e);
        }

        private void WriteForegroundCanonical(Block block, ulong lastBlockNumber)
        {
            if (!_txLocationCacheEnabled)
            {
                using IWriteBatch writeBatch = _transactionDb.StartWriteBatch();
                EnsureCanonical(block, lastBlockNumber, writeBatch);
                return;
            }

            if (_writeLock.TryEnter())
            {
                try
                {
                    // Capture before the durable commit: a fallback that overlaps this write must invalidate
                    // the location even if it starts after the batch has committed but before the cache is filled.
                    long cacheGeneration = Volatile.Read(ref _txLocationCacheGeneration);
                    using (IWriteBatch writeBatch = _transactionDb.StartWriteBatch())
                    {
                        EnsureCanonical(block, lastBlockNumber, writeBatch);
                    }
                    CacheTxLocations(block, cacheGeneration);
                }
                finally
                {
                    _writeLock.Exit();
                }

                return;
            }

            // Do not wait for a sweep or prune holding _writeLock. The generation brackets all cache entries
            // created by normal writers that overlap one or more direct foreground commits.
            Interlocked.Increment(ref _foregroundFallbackWriters);
            Interlocked.Increment(ref _txLocationCacheGeneration);
            try
            {
                using IWriteBatch writeBatch = _transactionDb.StartWriteBatch();
                EnsureCanonical(block, lastBlockNumber, writeBatch);
            }
            finally
            {
                Interlocked.Increment(ref _txLocationCacheGeneration);
                Interlocked.Decrement(ref _foregroundFallbackWriters);
            }
        }

        private void PersistDeferredCanonical(PendingCanonicalEntry entry)
        {
            lock (_writeLock)
            {
                // Skip if RemoveReceipts cancelled this block; writing would resurrect its tx-index. Reference-conditional.
                ValueHash256 key = entry.Block.Hash!.ValueHash256;
                if (!_pendingCanonical.TryGetValue(key, out PendingCanonicalEntry? current) || !ReferenceEquals(current, entry))
                {
                    return;
                }

                long cacheGeneration = Volatile.Read(ref _txLocationCacheGeneration);
                bool hasOldBlock = TryGetOldTxIndexBlock(entry.Block, out ReceiptRecoveryBlock oldBlock);
                HashSet<ValueHash256>? finalDeletedTxHashes = null;
                try
                {
                    if (_txLocationCacheEnabled && hasOldBlock && oldBlock.TransactionCount > 0)
                    {
                        finalDeletedTxHashes = [];
                        finalDeletedTxHashes.EnsureCapacity(oldBlock.TransactionCount);
                    }

                    WriteDeferredCanonicalBatch(entry, hasOldBlock, ref oldBlock, finalDeletedTxHashes);
                }
                finally
                {
                    if (hasOldBlock)
                    {
                        oldBlock.Dispose();
                    }
                }

                CacheTxLocations(entry.Block, cacheGeneration, finalDeletedTxHashes);

                // Removing the block-level entry drops all its txs from the lazy scan; the durable write above now serves them.
                _pendingCanonical.TryRemove(new KeyValuePair<ValueHash256, PendingCanonicalEntry>(key, entry));
            }
        }

        private void WriteDeferredCanonicalBatch(
            PendingCanonicalEntry entry,
            bool hasOldBlock,
            ref ReceiptRecoveryBlock oldBlock,
            HashSet<ValueHash256>? finalDeletedTxHashes)
        {
            using IColumnsWriteBatch<ReceiptsColumns> batch = _database.StartWriteBatch();
            IWriteBatch transactionBatch = batch.GetColumnBatch(ReceiptsColumns.Transactions);
            EnsureCanonical(entry.Block, entry.LastBlockNumber, transactionBatch);
            if (hasOldBlock && !TryRemoveBlockTx(ref oldBlock, transactionBatch, finalDeletedTxHashes))
            {
                // RemoveBlockTx clears the shared batch on failure, so restore the durability-critical insert.
                EnsureCanonical(entry.Block, entry.LastBlockNumber, transactionBatch);
            }
        }

        private void PruneOldTxIndex(Block newMain)
        {
            if (!TryGetOldTxIndexBlockNumber(newMain, out ulong oldBlockNumber)) return;

            lock (_writeLock)
            {
                if (!TryGetOldTxIndexBlock(oldBlockNumber, out ReceiptRecoveryBlock oldBlock)) return;

                try
                {
                    using IColumnsWriteBatch<ReceiptsColumns> batch = _database.StartWriteBatch();
                    IWriteBatch transactionBatch = batch.GetColumnBatch(ReceiptsColumns.Transactions);
                    TryRemoveBlockTx(ref oldBlock, transactionBatch);
                }
                finally
                {
                    oldBlock.Dispose();
                }
            }
        }

        private bool TryGetOldTxIndexBlock(Block newMain, out ReceiptRecoveryBlock oldBlock)
        {
            oldBlock = default;
            if (!TryGetOldTxIndexBlockNumber(newMain, out ulong oldBlockNumber)) return false;

            return TryGetOldTxIndexBlock(oldBlockNumber, out oldBlock);
        }

        private bool TryGetOldTxIndexBlockNumber(Block newMain, out ulong oldBlockNumber)
        {
            ulong txLookupLimit = _receiptConfig.TxLookupLimit.GetValueOrDefault();
            if (txLookupLimit == 0 || newMain.Number <= txLookupLimit)
            {
                oldBlockNumber = default;
                return false;
            }

            oldBlockNumber = newMain.Number - txLookupLimit;
            return true;
        }

        private bool TryGetOldTxIndexBlock(ulong oldBlockNumber, out ReceiptRecoveryBlock oldBlock)
        {
            oldBlock = default;

            Hash256? oldBlockHash = _blockTree.FindBlockHash(oldBlockNumber);
            if (oldBlockHash is null) return false;

            ReceiptRecoveryBlock? candidate;
            try
            {
                candidate = _blockStore.GetReceiptRecoveryBlock(oldBlockNumber, oldBlockHash);
            }
            catch (RlpReaderException exception)
            {
                WarnMalformedTxIndexPrune(oldBlockNumber, exception);
                return false;
            }

            if (candidate is not { } block) return false;

            oldBlock = block;
            return true;
        }

        private bool TryRemoveBlockTx(
            ref ReceiptRecoveryBlock block,
            IWriteBatch writeBatch,
            HashSet<ValueHash256>? finalDeletedTxHashes = null)
        {
            if (block.TransactionCount == 0) return true;

            try
            {
                RemoveBlockTx(ref block, writeBatch, finalDeletedTxHashes);
            }
            catch (RlpReaderException exception)
            {
                WarnMalformedTxIndexPrune(block.Number, exception);
                return false;
            }

            // Here and not where the prune starts: only a block whose entries are staged for removal leaves the
            // index, and a missing, empty or unreadable one stages none. Written before the batch is committed.
            try
            {
                RaiseLowestIndexedTxBlockNumber(block.Number + 1);
            }
            catch
            {
                // The caller commits the batch when it disposes it, and the record does not cover these removals.
                writeBatch.Clear();
                finalDeletedTxHashes?.Clear();
                throw;
            }

            return true;
        }

        private void WarnMalformedTxIndexPrune(ulong blockNumber, RlpReaderException exception)
        {
            if (_logger.IsWarn)
            {
                _logger.Warn($"Skipping transaction-index pruning for block {blockNumber} because its body RLP is malformed: {exception.Message}");
            }
        }

        /// <summary>Tells whether a canonical block is indexed under the current <see cref="IReceiptConfig.TxLookupLimit"/>.</summary>
        /// <remarks>
        /// Records nothing. A path that stores a canonical block on a refusal calls <see cref="RecordSkippedIndex(Block)"/>
        /// itself, once the block is accepted and before it is written.
        /// </remarks>
        private bool ShouldIndexTxs(ulong blockNumber, ulong lastBlockNumber) =>
            _receiptConfig.TxLookupLimit != ulong.MaxValue
            && !(_receiptConfig.TxLookupLimit is > 0ul and ulong txLookupLimit && lastBlockNumber >= txLookupLimit && blockNumber <= lastBlockNumber - txLookupLimit);

        /// <inheritdoc />
        public ulong LowestIndexedTxBlockNumber => Volatile.Read(ref _lowestIndexedTxBlockNumber);

        /// <summary>Records that the index no longer covers the blocks below <paramref name="blockNumber"/>.</summary>
        /// <remarks>
        /// Called before the entries are removed, or the unindexed block is stored, and written at once, not with
        /// their batch: an interruption between the two leaves the record above the index, never below it, and
        /// concurrent writers cannot persist a lower value after a higher one.
        /// </remarks>
        private void RaiseLowestIndexedTxBlockNumber(ulong blockNumber)
        {
            if (blockNumber <= Volatile.Read(ref _lowestIndexedTxBlockNumber)) return;

            lock (_lowestIndexedTxBlockNumberLock)
            {
                if (blockNumber <= _lowestIndexedTxBlockNumber) return;

                SetLowestIndexedTxBlockNumber(blockNumber);
            }
        }

        void IReceiptMigrationStore.RecordReindexedRange(ulong from, ulong previousFloor)
        {
            if (from >= previousFloor) return;

            // The rebuilt entries must be durable before a restart can see a lower floor.
            _transactionDb.SyncWal();
            lock (_lowestIndexedTxBlockNumberLock)
            {
                if (_lowestIndexedTxBlockNumber == previousFloor && _receiptConfig.TxLookupLimit is null or 0)
                    SetLowestIndexedTxBlockNumber(from);
            }
        }

        private void SetLowestIndexedTxBlockNumber(ulong blockNumber)
        {
            _defaultColumn.PutSpan(LowestIndexedTxBlockNumberKey.Bytes, blockNumber.ToBigEndianSpanWithoutLeadingZeros(out _));
            Volatile.Write(ref _lowestIndexedTxBlockNumber, blockNumber);
        }

        /// <summary>
        /// Raises <see cref="LowestIndexedTxBlockNumber"/> above a canonical block that is stored without being
        /// indexed, unless the index has every entry of the block already.
        /// </summary>
        /// <remarks>
        /// <see cref="ShouldIndexTxs"/> answers for the current limit only. A block that was indexed under an earlier
        /// one and is announced or stored again, as by a head rewind or a receipts migration, keeps its entries, and
        /// an empty block has none to miss. Nothing is read for a block below the record. The entries count only
        /// while no canonical write is queued, as one may still point a transaction of this block at another block.
        /// </remarks>
        private void RecordSkippedIndex(Block block)
        {
            if (block.Number < LowestIndexedTxBlockNumber) return;

            // Before the entries are read: a queued write is removed from here only once it is in the index.
            bool indexIsSettled = _pendingCanonical.IsEmpty;
            foreach (Transaction transaction in block.Transactions)
            {
                Hash256 transactionHash = transaction.Hash ?? transaction.CalculateHash();
                if (indexIsSettled && HasIndexEntry(transactionHash.Bytes, block.Number, block.Hash!)) continue;

                RaiseLowestIndexedTxBlockNumber(block.Number + 1);
                return;
            }
        }

        /// <inheritdoc cref="RecordSkippedIndex(Block)"/>
        private void RecordSkippedIndex(ulong blockNumber, Hash256 blockHash, ReadOnlySpan<ValueHash256> transactionHashes)
        {
            if (blockNumber < LowestIndexedTxBlockNumber) return;

            bool indexIsSettled = _pendingCanonical.IsEmpty;
            foreach (ref readonly ValueHash256 transactionHash in transactionHashes)
            {
                if (indexIsSettled && HasIndexEntry(transactionHash.Bytes, blockNumber, blockHash)) continue;

                RaiseLowestIndexedTxBlockNumber(blockNumber + 1);
                return;
            }
        }

        /// <summary>Tells whether the durable index names the block for a transaction, by hash or, in the compact form, by number.</summary>
        private bool HasIndexEntry(ReadOnlySpan<byte> transactionHash, ulong blockNumber, Hash256 blockHash)
        {
            TxIndexEntry entry = default;
            try
            {
                return _transactionDb.TryGet(transactionHash, ReadFlags.None, static (value, target) => target[0] = TxIndexEntry.Decode(value), new Span<TxIndexEntry>(ref entry))
                    && entry.Found
                    && (entry.BlockHash is { } indexedBlockHash ? indexedBlockHash == blockHash : entry.BlockNumber == blockNumber);
            }
            catch (RlpReaderException)
            {
                return false;
            }
        }

        public Hash256? FindBlockHash(Hash256 txHash)
        {
            if (!_pendingCanonical.IsEmpty && TryFindPendingBlockHash(txHash, out Hash256? pendingHash))
            {
                return pendingHash;
            }

            if (_txLocationCacheEnabled && TryGetTxLocation(txHash, out Hash256? cachedHash))
            {
                return cachedHash;
            }

            TxIndexEntry entry = default;
            if (!_transactionDb.TryGet(txHash.Bytes, ReadFlags.None, static (value, target) => target[0] = TxIndexEntry.Decode(value), new Span<TxIndexEntry>(ref entry))
                || !entry.Found)
            {
                return FindReceiptObsolete(txHash)?.BlockHash;
            }

            return entry.BlockHash ?? _blockTree.FindBlockHash(entry.BlockNumber);
        }

        /// <summary>Serves a cached location while its block is canonical: the index then names the same block.</summary>
        private bool TryGetTxLocation(Hash256 txHash, [NotNullWhen(true)] out Hash256? blockHash)
        {
            if (Volatile.Read(ref _foregroundFallbackWriters) != 0)
            {
                blockHash = null;
                return false;
            }

            long generation = Volatile.Read(ref _txLocationCacheGeneration);
            if (_txLocations.TryGet(txHash.ValueHash256, out TxLocation? location)
                && location is not null
                && location.Generation == generation
                && _blockTree.FindBlockHash(location.BlockNumber) is { } canonicalHash
                && canonicalHash == location.BlockHash)
            {
                if (Volatile.Read(ref _foregroundFallbackWriters) != 0
                    || Volatile.Read(ref _txLocationCacheGeneration) != generation)
                {
                    blockHash = null;
                    return false;
                }

                blockHash = location.BlockHash;
                return true;
            }

            blockHash = null;
            return false;
        }

        /// <summary>Caches the location of each transaction whose index entry remains after the canonical write.</summary>
        private void CacheTxLocations(Block block, long generation, HashSet<ValueHash256>? finalDeletedTxHashes = null)
        {
            if (!_txLocationCacheEnabled) return;

            Transaction[] transactions = block.Transactions;
            if (transactions.Length == 0 || block.Hash is not { } blockHash) return;

            // Callers hold _writeLock after the canonical index write commits.
            TxLocation location = new(block.Number, blockHash, generation);
            foreach (Transaction tx in transactions)
            {
                if (tx.Hash is { } txHash && (finalDeletedTxHashes is null || !finalDeletedTxHashes.Contains(txHash.ValueHash256)))
                {
                    _txLocations.Set(in txHash.ValueHash256, location);
                }
            }
        }

        private readonly record struct TxIndexEntry(bool Found, Hash256? BlockHash, ulong BlockNumber)
        {
            public static TxIndexEntry Decode(ReadOnlySpan<byte> value)
            {
                if (value.IsEmpty) return default;
                if (value.Length == Hash256.Size) return new TxIndexEntry(true, new Hash256(value), 0);

                RlpReader blockNumReader = new(value);
                return new TxIndexEntry(true, null, blockNumReader.DecodeULong<OffFlag>());
            }
        }

        /// <summary>
        /// Lazily scans the block-level pending overlay for a transaction, so the per-tx cost moves off the
        /// processing path onto the rare tx-hash lookup. The highest block number wins, then the latest
        /// publication at the same height, matching FIFO last-writer-wins of the durable index.
        /// </summary>
        private bool TryFindPendingBlockHash(Hash256 txHash, out Hash256? blockHash)
        {
            PendingCanonicalEntry? best = null;
            foreach (KeyValuePair<ValueHash256, PendingCanonicalEntry> kvp in _pendingCanonical)
            {
                PendingCanonicalEntry entry = kvp.Value;
                if (best is not null
                    && (entry.Block.Number < best.Block.Number
                        || (entry.Block.Number == best.Block.Number
                            && entry.PublicationSequence <= best.PublicationSequence))) continue;

                foreach (Transaction tx in entry.Block.Transactions)
                {
                    if ((tx.Hash ?? tx.CalculateHash()) == txHash)
                    {
                        best = entry;
                        break;
                    }
                }
            }

            if (best is null)
            {
                blockHash = null;
                return false;
            }

            // Number-valued entries re-resolve canonically like the persisted form, so a reorged-out block misses here too.
            blockHash = best.TxIndexValue.BlockHash ?? _blockTree.FindBlockHash(best.TxIndexValue.BlockNumber);
            return true;
        }

        // Find receipt stored with old - obsolete format.
        private TxReceipt? FindReceiptObsolete(Hash256 hash)
        {
            // The legacy column shares its keyspace with these metadata entries; none of the keys is a transaction hash.
            if (hash == LowestInsertedReceiptBlockKey || hash == MigrationBlockNumberKey || hash == LowestIndexedTxBlockNumberKey) return null;

            ReadOnlySpan<byte> receiptData = ReadPinned(_defaultColumn, hash.Bytes, out nint handle);
            try
            {
                return DeserializeReceiptObsolete(hash, receiptData);
            }
            finally
            {
                ReleasePinned(_defaultColumn, handle);
            }
        }

        private TxReceipt? DeserializeReceiptObsolete(Hash256 hash, ReadOnlySpan<byte> receiptData)
        {
            if (!receiptData.IsNullOrEmpty())
            {
                return _storageDecoder.DeserializeReceiptObsolete(hash, receiptData);
            }

            return null;
        }

        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true)
        {
            if (block.ReceiptsRoot == Keccak.EmptyTreeHash)
            {
                return [];
            }

            Hash256 blockHash = block.GetOrCalculateHash();
            if (_receiptsCache.TryGet(blockHash, out TxReceipt[]? receipts))
            {
                return receipts ?? [];
            }

            // Pending entries are already sender-recovered; served until the deferred write lands.
            if (_pendingReceipts is not null && _pendingReceipts.TryGet(blockHash, out (TxReceipt[] Receipts, RlpBehaviors Behaviors) pending))
            {
                return pending.Receipts;
            }

            ReadOnlySpan<byte> receiptsData = _receipts.GetPinned(block.Number, blockHash, out nint handle);

            try
            {
                if (receiptsData.IsNullOrEmpty())
                {
                    return [];
                }
                else
                {
                    receipts = Decode(in receiptsData, block.Header);

                    if (recover)
                    {
                        if (receipts.Length != block.Transactions.Length && _logger.IsWarn)
                        {
                            _logger.Warn($"Stored receipt count for block {block.ToString(Block.Format.FullHashAndNumber)} does not match its transactions: decoded {receipts.Length} for {block.Transactions.Length} transactions.");
                        }

                        _receiptsRecovery.TryRecover(block, receipts, forceRecoverSender: recoverSender);
                        // Without sender recovery, creations in a block decoded from the database (no tx senders) get
                        // no contract address; caching that would serve it to full reads.
                        if (recoverSender) _receiptsCache.Set(blockHash, receipts);
                    }

                    return receipts;
                }
            }
            finally
            {
                _receipts.ReleasePinned(handle);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Serves cached and pending receipts, and compact receipts read from the database. Stored transaction
        /// hashes give the transaction index; when absent, the block's transactions are hashed to locate it.
        /// </remarks>
        public bool TryGetReceipt(ReceiptRecoveryBlock block, Hash256 txHash, [NotNullWhen(true)] out TxReceipt? receipt, out int txIndex, out int logIndexStart)
        {
            receipt = null;
            txIndex = -1;
            logIndexStart = 0;
            BlockHeader header = block.Header;
            Hash256 blockHash = header.Hash!;
            if (header.ReceiptsRoot == Keccak.EmptyTreeHash) return false;

            if (_receiptsCache.TryGet(blockHash, out TxReceipt[]? cached))
            {
                return TryFind(cached, block.TransactionCount, txHash, out receipt, out txIndex, out logIndexStart);
            }

            if (_pendingReceipts is not null && _pendingReceipts.TryGet(blockHash, out (TxReceipt[] Receipts, RlpBehaviors Behaviors) pending))
            {
                return TryFind(pending.Receipts, block.TransactionCount, txHash, out receipt, out txIndex, out logIndexStart);
            }

            // A repeat lookup in one block, e.g. a backfill of all its transactions, is cheaper from the receipts cache Get fills.
            if (_defaultReceiptsRecovery is null || !_singleReceiptBlocks.Set(blockHash)) return false;

            ReadOnlySpan<byte> receiptsData = _receipts.GetPinned(header.Number, blockHash, out nint handle);
            try
            {
                RlpReader reader = new(receiptsData);
                if (!ReceiptArrayStorageDecoder.TrySkipCompactPrefix(ref reader, out ReadOnlySpan<byte> txHashes)) return false;

                int index = -1;
                if (txHashes.IsEmpty)
                {
                    // Hash a copy: RecoverReceiptData expects the block positioned at its first transaction.
                    ReceiptRecoveryBlock cursor = block;
                    for (int i = 0; i < block.TransactionCount; i++)
                    {
                        if (cursor.GetNextTransactionValueHash() == txHash.ValueHash256)
                        {
                            index = i;
                            break;
                        }
                    }
                }
                else
                {
                    index = IndexOf(txHashes, txHash);
                }
                if (index < 0) return false;

                // The compact list declares one byte less than its receipts take, so a receipt counts while it
                // starts before the declared end, as the receipts of the list do.
                int end = reader.EnterSequence<OffFlag>(out _).Remaining;
                RlpReader items = ReceiptArrayStorageDecoder.EnterCompactReceiptList<OffFlag>(ref reader);
                RlpBehaviors behaviors = RlpBehaviors.Storage | RlpBehaviors.AllowExtraBytes | RlpBehaviors.TrustedInput
                    | (_eip7668EverEnabled && _specProvider.GetSpec(header).IsEip7668Enabled ? RlpBehaviors.Eip7668Receipts : RlpBehaviors.None);
                IRlpDecoder<TxReceipt> decoder = ReceiptArrayStorageDecoder.GetCompactDecoder();
                IReceiptRefDecoder refDecoder = (IReceiptRefDecoder)decoder;
                TxReceipt? found = null;
                ulong gasUsedBefore = 0;
                int logsBefore = 0;
                int count = 0;
                for (; items.BytesRead < end; count++)
                {
                    // Get keeps only the receipts before an empty item, which then cannot be recovered.
                    if (items.IsNextItemEmptyList()) return false;

                    if (count < index)
                    {
                        refDecoder.DecodeStructRef(ref items, RlpBehaviors.Storage | RlpBehaviors.TrustedInput, out TxReceiptStructRef previous);
                        gasUsedBefore = previous.GasUsedTotal;
                        RlpReader logs = new RlpReader(previous.LogsRlp).EnterSequence<OffFlag>(out _);
                        logsBefore += logs.CountItems<OffFlag>(int.MaxValue);
                    }
                    else if (count == index)
                    {
                        found = decoder.Decode(ref items, behaviors);
                    }
                    else
                    {
                        items.SkipItem<OffFlag>();
                    }
                }

                // Get recovers receipts only when there is one for every transaction.
                if (found is null || count != block.TransactionCount) return false;

                _defaultReceiptsRecovery.RecoverReceiptData(block, index, gasUsedBefore, found);
                receipt = found;
                txIndex = index;
                logIndexStart = logsBefore;
                return true;
            }
            finally
            {
                _receipts.ReleasePinned(handle);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Serves cached and pending receipts, and compact receipts read from the database that store their
        /// transaction hashes. Only the transaction at the found index is hashed, to confirm it.
        /// </remarks>
        public int FindTransactionIndex(Block block, Hash256 txHash)
        {
            if (block.Hash is not { } blockHash || block.ReceiptsRoot == Keccak.EmptyTreeHash) return -1;

            int index = FindStoredTransactionIndex(block.Number, blockHash, txHash);
            Transaction[] transactions = block.Transactions;
            return (uint)index < (uint)transactions.Length && transactions[index].Hash == txHash ? index : -1;
        }

        private int FindStoredTransactionIndex(ulong blockNumber, Hash256 blockHash, Hash256 txHash)
        {
            if (_receiptsCache.TryGet(blockHash, out TxReceipt[]? cached)) return cached is null ? -1 : IndexOf(cached, cached.Length, txHash);

            if (_pendingReceipts is not null && _pendingReceipts.TryGet(blockHash, out (TxReceipt[] Receipts, RlpBehaviors Behaviors) pending))
            {
                return IndexOf(pending.Receipts, pending.Receipts.Length, txHash);
            }

            ReadOnlySpan<byte> receiptsData = _receipts.GetPinned(blockNumber, blockHash, out nint handle);
            try
            {
                if (receiptsData.IsEmpty) return -1;

                RlpReader reader = new(receiptsData);
                return ReceiptArrayStorageDecoder.TrySkipCompactPrefix(ref reader, out ReadOnlySpan<byte> txHashes) ? IndexOf(txHashes, txHash) : -1;
            }
            catch (RlpReaderException exception)
            {
                // The index only spares the caller a lookup by hash, which does not depend on the stored receipts.
                if (_logger.IsWarn) _logger.Warn($"Stored transaction hashes of block {blockNumber} ({blockHash}) are malformed: {exception.Message}");
                return -1;
            }
            finally
            {
                _receipts.ReleasePinned(handle);
            }
        }

        private static int IndexOf(ReadOnlySpan<byte> txHashes, Hash256 txHash) =>
            MemoryMarshal.Cast<byte, ValueHash256>(txHashes).IndexOf(txHash.ValueHash256);

        private static int IndexOf(TxReceipt[] receipts, int count, Hash256 txHash)
        {
            for (int i = 0; i < count; i++)
            {
                if (receipts[i].TxHash == txHash) return i;
            }

            return -1;
        }

        private static bool TryFind(TxReceipt[] receipts, int transactionCount, Hash256 txHash, [NotNullWhen(true)] out TxReceipt? receipt, out int txIndex, out int logIndexStart)
        {
            txIndex = IndexOf(receipts, Math.Min(receipts.Length, transactionCount), txHash);
            if (txIndex < 0)
            {
                receipt = null;
                logIndexStart = 0;
                return false;
            }

            receipt = receipts[txIndex];
            logIndexStart = receipts.GetBlockLogFirstIndex(txIndex);
            return true;
        }

        /// <remarks>Reads the database only: receipts in the flat file store are not migrated.</remarks>
        TxReceipt?[] IReceiptMigrationStore.GetForMigration(ulong blockNumber, Hash256 blockHash)
        {
            using MemoryManager<byte>? receiptsMemory = _receipts.GetForMigration(blockNumber, blockHash);
            if (receiptsMemory is null) return [];

            ReadOnlySpan<byte> receiptsData = receiptsMemory.GetSpan();
            return _storageDecoder.DecodeAllowingMissing(in receiptsData, RlpBehaviors.TrustedInput);
        }

        private static ReadOnlySpan<byte> ReadPinned(IDb db, scoped ReadOnlySpan<byte> key, out nint handle)
        {
            if (db is IReadOnlyNativeKeyValueStore native) return native.GetNativeSlice(key, out handle);

            handle = 0;
            return db.Get(key);
        }

        private static void ReleasePinned(IDb db, nint handle)
        {
            if (handle != 0) ((IReadOnlyNativeKeyValueStore)db).DangerousReleaseHandle(handle);
        }

        private static void GetBlockNumPrefixedKey(ulong blockNumber, Hash256 blockHash, Span<byte> output)
        {
            blockNumber.WriteBigEndian(output);
            blockHash!.Bytes.CopyTo(output[8..]);
        }

        public TxReceipt[] Get(Hash256 blockHash, bool recover = true)
        {
            Block? block = _blockTree.FindBlock(blockHash);
            if (block is not null) return Get(block, recover, false);
            return GetRetainedWithoutBody(blockHash);
        }

        /// <inheritdoc/>
        /// <remarks>Also prefetches the block bodies, which the compact receipts encoding needs. Receipts stored under hash keys are not prefetched.</remarks>
        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks) => Prefetch(blocks, prefetchBodies: true);

        /// <inheritdoc/>
        /// <remarks>
        /// Prefetches block bodies only when <paramref name="prefetchBodies"/> is <see langword="true"/>; when <see langword="false"/>,
        /// prefetches receipt keys only and leaves body reads lazy. Receipts stored under hash keys are not prefetched.
        /// </remarks>
        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, bool prefetchBodies)
        {
            KeyValueStoreExtensions.PrefetchBlockNumPrefixed(_receiptsDb, blocks);
            if (prefetchBodies) _blockStore.Prefetch(blocks);
        }

        /// <inheritdoc/>
        /// <remarks>Gives the compact values only; the block's receipts not yet written are left to <see cref="Get(Hash256, bool)"/>.</remarks>
        public bool TryAppendNetworkReceipts(BlockHeader header, bool withBloom, ArrayPoolList<byte> destination)
        {
            if (!_storageDecoder.CanEncodeNetworkReceipts) return false;

            Hash256 blockHash = header.Hash!;
            ReadOnlySpan<byte> receiptsData = _receipts.GetPinned(header.Number, blockHash, out nint handle);
            try
            {
                // Pending and non-compact receipts are left to the decoders before the block is read.
                if (receiptsData.IsEmpty || receiptsData[0] is not (ReceiptArrayStorageDecoder.CompactEncoding or ReceiptArrayStorageDecoder.CompactEncodingWithTxHashes)) return false;

                using MemoryManager<byte>? block = _blockStore.GetOwnedRlp(header.Number, blockHash);
                return block is not null && ReceiptArrayStorageDecoder.TryAppendNetworkReceipts(receiptsData, block.Memory.Span, withBloom,
                    _specProvider.GetReceiptSpec(header.Number).IsEip658Enabled,
                    _eip7668EverEnabled && _specProvider.GetSpec(header).IsEip7668Enabled,
                    destination);
            }
            finally
            {
                _receipts.ReleasePinned(handle);
            }
        }

        /// <summary>Serves a block whose body was pruned but whose receipts were retained self-describing: the
        /// encoding carries everything recovery would otherwise derive from the body, so it decodes standalone.
        /// A compact (body-dependent) record cannot be decoded any more and reports empty.</summary>
        private TxReceipt[] GetRetainedWithoutBody(Hash256 blockHash)
        {
            BlockHeader? header = _blockTree.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (header is null) return [];

            if (_receiptsCache.TryGet(blockHash, out TxReceipt[]? cached)) return cached ?? [];

            ReadOnlySpan<byte> receiptsData = _receipts.GetPinned(header.Number, blockHash, out nint handle);
            try
            {
                if (receiptsData.IsNullOrEmpty() || ReceiptArrayStorageDecoder.IsCompactEncoding(receiptsData)) return [];
                return Decode(in receiptsData, header);
            }
            finally
            {
                _receipts.ReleasePinned(handle);
            }
        }

        /// <remarks>
        /// After EIP-7668 the compact encoding skips computing each bloom and a receipt synced without one would
        /// compute it lazily, so every bloom is set to <see cref="Bloom.ZeroLength"/>. A chain that never schedules
        /// the EIP skips the spec lookup.
        /// </remarks>
        private TxReceipt[] Decode(in ReadOnlySpan<byte> receiptsData, BlockHeader header)
        {
            if (!_eip7668EverEnabled || !_specProvider.GetSpec(header).IsEip7668Enabled) return _storageDecoder.Decode(in receiptsData, RlpBehaviors.TrustedInput);

            TxReceipt[] receipts = _storageDecoder.Decode(in receiptsData, RlpBehaviors.Eip7668Receipts | RlpBehaviors.TrustedInput);
            receipts.SetZeroLengthBlooms();
            return receipts;
        }

        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            if (_receiptsCache.TryGet(blockHash, out TxReceipt[] receipts))
            {
                iterator = new ReceiptsIterator(receipts);
                return true;
            }

            // eth_getLogs reads receipts through this iterator; without this arm an evicted, unflushed block returns no logs.
            if (_pendingReceipts is not null && _pendingReceipts.TryGet(blockHash, out (TxReceipt[] Receipts, RlpBehaviors Behaviors) pending))
            {
                iterator = new ReceiptsIterator(pending.Receipts);
                return true;
            }

            if (blockNumber < MigratedBlockNumber)
            {
                iterator = new ReceiptsIterator();
                return false;
            }

            ReadOnlySpan<byte> receiptsData = _receipts.GetPinned(blockNumber, blockHash, out nint handle);
            try
            {
                bool compact = ReceiptArrayStorageDecoder.IsCompactEncoding(receiptsData);
                IReceiptRefDecoder refDecoder = ReceiptArrayStorageDecoder.GetRefDecoder(compact);
                if (_defaultReceiptsRecovery is not null && compact)
                {
                    IReceiptsRecovery.IDeferredLogRecoveryContext context = _defaultReceiptsRecovery.CreateDeferredLogRecoveryContext(
                        new RecoveryBlockSource(this, blockNumber, blockHash));
                    iterator = new ReceiptsIterator(receiptsData, _receipts, handle, refDecoder, context, blockHash, blockNumber);
                    return true;
                }
                iterator = CreateRecoveryIterator(receiptsData, handle, blockNumber, blockHash, refDecoder, compact);
                return true;
            }
            catch
            {
                // No iterator took the value, so nothing else will release it; a malformed one throws here.
                _receipts.ReleasePinned(handle);
                throw;
            }
        }

        private ReceiptsIterator CreateRecoveryIterator(ReadOnlySpan<byte> receiptsData, nint handle, ulong blockNumber, Hash256 blockHash, IReceiptRefDecoder refDecoder, bool compact)
        {
            Func<IReceiptsRecovery.IRecoveryContext?> recoveryContextFactory = static () => null;
            Func<IReceiptsRecovery.IRecoveryContext?>? logRecoveryContextFactory = null;
            if (compact)
            {
                recoveryContextFactory = () => _receiptsRecovery.CreateRecoveryContext(GetRecoveryBlock(blockNumber, blockHash));
                logRecoveryContextFactory = () => _receiptsRecovery.CreateLogRecoveryContext(GetRecoveryBlock(blockNumber, blockHash));
            }

            return new ReceiptsIterator(receiptsData, _receipts, handle, recoveryContextFactory, refDecoder, logRecoveryContextFactory);
        }

        private readonly struct RecoveryBlockSource(PersistentReceiptStorage storage, ulong blockNumber, Hash256 blockHash)
            : IReceiptsRecovery.IRecoveryBlockSource
        {
            public ReceiptRecoveryBlock GetBlock() => storage.GetRecoveryBlock(blockNumber, blockHash);
        }

        private ReceiptRecoveryBlock GetRecoveryBlock(ulong blockNumber, Hash256 blockHash) =>
            _blockStore.GetReceiptRecoveryBlock(blockNumber, blockHash)
            ?? throw new InvalidOperationException($"Unable to recover receipts for block {blockHash} because of missing block data.");

        public void Insert(Block block, TxReceipt[]? txReceipts, bool ensureCanonical = true, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null)
            => Insert(block, txReceipts, _specProvider.GetSpec(block.Header), ensureCanonical, writeFlags, lastBlockNumber);

        [SkipLocalsInit]
        public void Insert(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical = true, WriteFlags writeFlags = WriteFlags.None, ulong? lastBlockNumber = null)
        {
            InsertCore(block, txReceipts, spec, ensureCanonical, writeFlags, lastBlockNumber);
            LowerMigratedBlockNumber(block.Number);
        }

        bool IReceiptMigrationStore.InsertForMigration(Block block, TxReceipt[] receipts)
            // To the database, because the migration deletes the old entry without flushing the flat file store.
            => InsertCore(block, receipts, _specProvider.GetSpec(block.Header), ensureCanonical: true, WriteFlags.None, lastBlockNumber: null, toDatabase: true);

        void IReceiptMigrationStore.DeleteTransactionIndexForMigration(ulong blockNumber, ReadOnlySpan<Hash256> transactionHashes)
        {
            if (transactionHashes.IsEmpty) return;

            RaiseLowestIndexedTxBlockNumber(blockNumber + 1);
            lock (_writeLock)
            {
                using IWriteBatch writeBatch = _transactionDb.StartWriteBatch();
                foreach (Hash256 transactionHash in transactionHashes)
                {
                    writeBatch[transactionHash.Bytes] = null;
                    if (_txLocationCacheEnabled) _txLocations.Delete(in transactionHash.ValueHash256);
                }
            }
        }

        public void InsertDeferred(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec)
        {
            if (_pendingReceipts is null)
            {
                bool storesBody = StoresBodies(spec);
                InsertCore(block, txReceipts, spec, ensureCanonical: false, WriteFlags.None, lastBlockNumber: null,
                    storeBody: storesBody);
                if (!storesBody) RetainSkippedBody(block, txReceipts ?? []);
                LowerMigratedBlockNumber(block.Number);
                return;
            }

            txReceipts ??= [];
            if (block.Transactions.Length != txReceipts.Length)
            {
                throw new InvalidDataException(
                    $"Block {block.ToString(Block.Format.FullHashAndNumber)} has different numbers " +
                    $"of transactions {block.Transactions.Length} and receipts {txReceipts.Length}.");
            }

            // Everything visibility-relevant is synchronous (recovery, cache, overlay, watermark, event). Encoding
            // and the DB write both defer: reads serve the receipts objects, never the bytes, so the RLP is only
            // needed by the queued write and is produced on the consumer instead of on the processing path.
            _receiptsRecovery.TryRecover(block, txReceipts, false);
            if (spec.IsEip7668Enabled) txReceipts.SetZeroLengthBlooms();

            RlpBehaviors behaviors = spec.IsEip658Enabled ? RlpBehaviors.Eip658Receipts | RlpBehaviors.Storage : RlpBehaviors.Storage;

            Hash256 blockHash = block.Hash!;
            _receiptsCache.Set(blockHash, txReceipts);
            if (StoresBodies(spec)) _pendingReceipts.Publish(block.Number, blockHash, (txReceipts, behaviors));
            else RetainSkippedBody(block, txReceipts);

            LowerMigratedBlockNumber(block.Number);

            ReceiptsInserted?.Invoke(this, new(block.Header, txReceipts));
        }

        private void WriteReceipts(ulong blockNumber, Hash256 blockHash, (TxReceipt[] Receipts, RlpBehaviors Behaviors) payload)
        {
            // Runs on the deferred-writer consumer: encode here, off the processing path. The receipts array is
            // immutable after the synchronous recovery in InsertDeferred, so encoding it later is safe.
            using ArrayPoolSpan<byte> rlp = _storageDecoder.EncodeToArrayPoolSpan(payload.Receipts, payload.Behaviors);
            StoreReceipts(_receiptsDb, blockNumber, blockHash, rlp, WriteFlags.None, flatFileWrites: null);
        }

        /// <summary>
        /// Whether the block-processing path writes this block's receipt bodies. Pre-EIP-658 receipts carry a
        /// post-transaction state root that re-execution cannot reproduce, so they are stored even when deriving.
        /// </summary>
        /// <remarks>
        /// Only block processing may skip the write, because only its blocks are regenerable. Sync, era import and
        /// receipt migration write through unconditionally — migration in particular deletes the legacy key after
        /// re-inserting, so a skipped write there would destroy the bodies.
        /// </remarks>
        private bool StoresBodies(IReleaseSpec spec) =>
            !_receiptConfig.DeriveFromState
            || !spec.IsEip658Enabled
            // A skipped body is permanently lost once its block leaves the in-memory tier: follow live capture
            // health, and treat absent status (patricia backend) as unhealthy.
            || _historyCaptureStatus?.CaptureHealthy != true
            || IsRetentionSaturated();

        /// <summary>Whether either retention cap is reached — the skip then stops until an eviction drops below it.</summary>
        private bool IsRetentionSaturated()
        {
            if (_retainedBodies is null) return false;

            int count = _retainedBodies.Count;
            long bytes = Volatile.Read(ref _retainedBytes);
            if (count < MaxRetainedBodies && bytes < MaxRetainedBytes) return false;

            if (_logger.IsWarn && !_retentionSaturationLogged)
            {
                _retentionSaturationLogged = true;
                _logger.Warn(
                    $"Retained receipt bodies reached the retention cap ({count}/{MaxRetainedBodies} blocks, {bytes / (1024 * 1024)}/{MaxRetainedBytes / (1024 * 1024)} MB) - history capture is not keeping up, e.g. during a finality stall. Storing bodies to disk until it catches up.");
            }

            return true;
        }

        private void RetainSkippedBody(Block block, TxReceipt[] txReceipts)
        {
            if (_retainedBodies is null || txReceipts.Length == 0) return;

            // Post-EIP-658 by StoresBodies, so the storage encoding is fixed.
            RetainedBody body = new(block.Number, block.Hash!, txReceipts,
                RlpBehaviors.Eip658Receipts | RlpBehaviors.Storage, EstimateRetainedBytes(txReceipts));

            DropRetainedBody(block.Hash!.ValueHash256);
            _retainedBodies[block.Hash!.ValueHash256] = body;
            Interlocked.Add(ref _retainedBytes, body.EstimatedBytes);
            UpdateRetentionMetrics();

            // A disable may have drained between the health check that skipped the write and the add above,
            // which would strand this entry forever.
            if (_historyCaptureStatus?.CaptureHealthy is false) PersistRetainedBodies();
        }

        /// <summary>Discards a retained body, keeping <see cref="_retainedBytes"/> in step. Gauges are left to the
        /// caller so a bulk eviction settles them once.</summary>
        private bool DropRetainedBody(in ValueHash256 blockHash)
        {
            if (_retainedBodies is null || !_retainedBodies.TryRemove(blockHash, out RetainedBody? dropped)) return false;

            Interlocked.Add(ref _retainedBytes, -dropped.EstimatedBytes);
            return true;
        }

        /// <summary>Approximate live heap held by a retained body, for the byte cap (see <see cref="MaxRetainedBytes"/>).</summary>
        private static long EstimateRetainedBytes(TxReceipt[] txReceipts)
        {
            long bytes = 0;
            foreach (TxReceipt receipt in txReceipts)
            {
                bytes += RetainedReceiptOverhead;

                LogEntry[]? logs = receipt.Logs;
                if (logs is null) continue;

                foreach (LogEntry log in logs)
                {
                    bytes += RetainedLogOverhead + (log.Topics?.Length ?? 0) * RetainedTopicBytes + (log.Data?.Length ?? 0);
                }
            }

            return bytes;
        }

        private void EvictRetainedBodies(ulong watermark)
        {
            if (_retainedBodies is null) return;

            foreach (KeyValuePair<ValueHash256, RetainedBody> retained in _retainedBodies)
            {
                if (retained.Value.BlockNumber <= watermark) DropRetainedBody(retained.Key);
            }

            // Count locks every bucket, so sample it once for both the re-arm and the gauges.
            int remaining = _retainedBodies.Count;
            long remainingBytes = Volatile.Read(ref _retainedBytes);

            if (remaining < MaxRetainedBodies && remainingBytes < MaxRetainedBytes)
            {
                _retentionSaturationLogged = false;
            }

            UpdateRetentionMetrics(remaining, remainingBytes);
        }

        /// <summary>Retention state for tests, which cannot assert on the process-wide gauges while running in parallel.</summary>
        internal long RetainedBytes => Volatile.Read(ref _retainedBytes);

        internal int RetainedBodyCount => _retainedBodies?.Count ?? 0;

        private void UpdateRetentionMetrics() =>
            UpdateRetentionMetrics(_retainedBodies?.Count ?? 0, Volatile.Read(ref _retainedBytes));

        private static void UpdateRetentionMetrics(int count, long bytes)
        {
            Metrics.RetainedReceiptBodies = count;
            Metrics.RetainedReceiptBodyBytes = bytes;
        }

        /// <summary>
        /// Persists every retained body — capture stopped, so their blocks will never be derivable from history.
        /// </summary>
        /// <remarks>
        /// Runs before the pending state persist resumes, so the WAL sync makes the bodies durable before that
        /// persist prunes the blocks' snapshots. Must not throw: disabling is one-shot, so nothing re-notifies.
        /// </remarks>
        private void PersistRetainedBodies()
        {
            if (_retainedBodies is null || _retainedBodies.IsEmpty) return;

            int persisted = 0;
            bool allWritten = false;
            try
            {
                lock (_writeLock)
                {
                    foreach (KeyValuePair<ValueHash256, RetainedBody> retained in _retainedBodies)
                    {
                        if (!_retainedBodies.TryRemove(retained.Key, out RetainedBody? body)) continue;
                        // Subtract on removal: a throwing write must not leave the entry gone but its bytes counted.
                        Interlocked.Add(ref _retainedBytes, -body.EstimatedBytes);
                        WriteReceipts(body.BlockNumber, body.BlockHash, (body.Receipts, body.Behaviors));
                        persisted++;
                    }
                }

                allWritten = true;

                // SyncWal rethrows where Flush(onlyWal: true) degrades to a warning; this line carries the
                // durability claim above.
                _receipts.FlushWal();
                if (_logger.IsWarn) _logger.Warn(
                    $"History capture stopped: persisted the receipt bodies retained for {persisted} block(s) that can no longer be derived from state history.");
            }
            catch (Exception e)
            {
                string failure = allWritten
                    ? $"the write-ahead log sync failed after writing all {persisted} block(s), so none of them is guaranteed durable"
                    : $"writing failed after {persisted} block(s), leaving {_retainedBodies.Count} unwritten";
                if (_logger.IsError) _logger.Error(
                    $"Failed to persist the retained receipt bodies after history capture stopped: {failure} - the affected blocks cannot serve receipts; re-sync receipts to recover them.", e);
            }
            finally
            {
                UpdateRetentionMetrics();
            }
        }

        private bool InsertCore(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, bool ensureCanonical, WriteFlags writeFlags, ulong? lastBlockNumber, bool storeBody = true, bool toDatabase = false)
        {
            bool indexed;
            using StagedFlatFileWrites flatFileWrites = new(capacity: 1);
            // Until the receipts are written too, so a flush cannot make them durable without the index.
            _receipts.PreventFlush();
            try
            {
                bool recordSkippedIndex = false;
                if (ensureCanonical && block.Transactions.Length > 0)
                {
                    lastBlockNumber ??= _blockTree.FindBestSuggestedHeader()?.Number ?? 0UL;
                    recordSkippedIndex = !ShouldIndexTxs(block.Number, lastBlockNumber.Value);
                }

                txReceipts = WriteBody(block, txReceipts, spec, storeBody ? _receiptsDb : null, writeFlags, toDatabase, flatFileWrites, recordSkippedIndex);

                indexed = ensureCanonical && EnsureCanonical(block, lastBlockNumber);

                flatFileWrites.WriteTo(_receipts);
                CacheInserted(block, txReceipts);
            }
            catch
            {
                // The database may have the new receipts already.
                _receiptsCache.Delete(block.Hash);
                throw;
            }
            finally
            {
                _receipts.AllowFlush();
            }

            ReceiptsInserted?.Invoke(this, new(block.Header, txReceipts));
            return indexed;
        }

        /// <param name="recordSkippedIndex">Whether the block is stored as canonical with transactions the index leaves out.</param>
        private TxReceipt[] WriteBody(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, IWriteOnlyKeyValueStore? bodies, WriteFlags writeFlags, bool toDatabase, StagedFlatFileWrites? flatFileWrites, bool recordSkippedIndex)
        {
            txReceipts = PrepareReceiptsForWrite(block, txReceipts, spec, out RlpBehaviors behaviors);

            // Once the receipts are accepted, as rejected ones store no block, and before they are written, as the
            // record must not trail the stored blocks.
            if (recordSkippedIndex) RecordSkippedIndex(block);

            if (bodies is not null)
            {
                using ArrayPoolSpan<byte> rlp = _storageDecoder.EncodeToArrayPoolSpan(txReceipts, behaviors);
                if (toDatabase) PutReceipts(bodies, block.Number, block.Hash!, rlp, writeFlags);
                else StoreReceipts(bodies, block.Number, block.Hash!, rlp, writeFlags, flatFileWrites);
            }

            return txReceipts;
        }

        /// <param name="flatFileWrites">Receives the receipts when they go to the flat file store, for a batch to write there.</param>
        private void StoreReceipts(IWriteOnlyKeyValueStore database, ulong blockNumber, Hash256 blockHash, ReadOnlySpan<byte> rlp, WriteFlags writeFlags, StagedFlatFileWrites? flatFileWrites)
        {
            if (flatFileWrites is null || !_receipts.StoresInFlatFiles)
            {
                _receipts.Write(blockNumber, blockHash, rlp, writeFlags, database);
                return;
            }

            flatFileWrites.Add(blockNumber, blockHash, rlp);
        }

        /// <summary>Receipts for the flat file store, written there only after their transaction index is committed.</summary>
        /// <remarks>Sync skips a block that has receipts, so they must not be there without the index.</remarks>
        private sealed class StagedFlatFileWrites(int capacity) : IDisposable
        {
            private readonly ArrayPoolList<(ulong BlockNumber, Hash256 BlockHash, ArrayPoolSpan<byte> Rlp)> _writes = [with(capacity)];

            public void Add(ulong blockNumber, Hash256 blockHash, ReadOnlySpan<byte> rlp)
            {
                ArrayPoolSpan<byte> copy = new(rlp.Length);
                rlp.CopyTo(copy);
                _writes.Add((blockNumber, blockHash, copy));
            }

            public int Count => _writes.Count;

            /// <summary>Drops the receipts added after the first <paramref name="count"/>.</summary>
            public void Truncate(int count)
            {
                for (int i = count; i < _writes.Count; i++) _writes[i].Rlp.Dispose();
                _writes.Truncate(count);
            }

            public void WriteTo(TieredBlockDataStore receipts)
            {
                foreach ((ulong blockNumber, Hash256 blockHash, ArrayPoolSpan<byte> rlp) in _writes) receipts.TryWrite(blockNumber, blockHash, rlp, WriteFlags.None);
            }

            public void Dispose()
            {
                foreach ((_, _, ArrayPoolSpan<byte> rlp) in _writes) rlp.Dispose();
                _writes.Dispose();
            }
        }

        [SkipLocalsInit]
        private static void PutReceipts(IWriteOnlyKeyValueStore database, ulong blockNumber, Hash256 blockHash, ReadOnlySpan<byte> rlp, WriteFlags writeFlags)
        {
            Span<byte> blockNumPrefixed = stackalloc byte[40];
            GetBlockNumPrefixedKey(blockNumber, blockHash, blockNumPrefixed);
            database.PutSpan(blockNumPrefixed, rlp, writeFlags);
        }

        private TxReceipt[] PrepareReceiptsForWrite(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec, out RlpBehaviors behaviors)
        {
            txReceipts ??= [];
            if (block.Transactions.Length != txReceipts.Length)
            {
                throw new InvalidDataException(
                    $"Block {block.ToString(Block.Format.FullHashAndNumber)} has different numbers " +
                    $"of transactions {block.Transactions.Length} and receipts {txReceipts.Length}.");
            }

            _receiptsRecovery.TryRecover(block, txReceipts, false);
            if (spec.IsEip7668Enabled) txReceipts.SetZeroLengthBlooms();

            behaviors = spec.IsEip658Enabled ? RlpBehaviors.Eip658Receipts | RlpBehaviors.Storage : RlpBehaviors.Storage;
            return txReceipts;
        }

        private void CacheInserted(Block block, TxReceipt[] txReceipts)
        {
            // Sync and era import insert blocks decoded from the database, whose creations then get no contract address.
            if (HasAllSenders(block)) _receiptsCache.Set(block.Hash, txReceipts);
            else _receiptsCache.Delete(block.Hash);
        }

        private PreparedReceiptsInsert PrepareNetworkReceipts(
            BlockHeader header,
            ReadOnlySpan<byte> blockRlp,
            ReadOnlySpan<byte> blockReceipts,
            bool withBloom,
            IReleaseSpec spec)
        {
            ArrayPoolSpan<ValueHash256> txHashes = BlockBodyDecoder.HashTransactionsOfBlock(blockRlp);
            try
            {
                ArrayPoolSpan<byte> encodedRlp = _storageDecoder.EncodeNetworkReceipts(blockReceipts, withBloom, spec.IsEip658Enabled, txHashes.Length, txHashes);
                return new PreparedReceiptsInsert(this, header, spec, encodedRlp, txHashes, isNetworkEncoded: true);
            }
            catch
            {
                txHashes.Dispose();
                throw;
            }
        }

        private PreparedReceiptsInsert PrepareDecodedReceipts(Block block, TxReceipt[]? txReceipts, IReleaseSpec spec)
        {
            txReceipts = PrepareReceiptsForWrite(block, txReceipts, spec, out RlpBehaviors behaviors);
            ArrayPoolSpan<byte> encodedRlp = _storageDecoder.EncodeToArrayPoolSpan(txReceipts, behaviors);
            try
            {
                ArrayPoolSpan<ValueHash256> txHashes = _receiptConfig.TxLookupLimit == ulong.MaxValue
                    ? default
                    : GetOrComputeTransactionHashes(block.Transactions);
                return new PreparedReceiptsInsert(this, block.Header, spec, encodedRlp, txHashes, isNetworkEncoded: false, block, txReceipts);
            }
            catch
            {
                encodedRlp.Dispose();
                throw;
            }
        }

        public IReceiptsInsertBatch StartInsertBatch() => new ReceiptsInsertBatch(this);

        private sealed class ReceiptsInsertBatch : IPreparedReceiptsInsertBatch
        {
            private readonly PersistentReceiptStorage _storage;
            private readonly IColumnsWriteBatch<ReceiptsColumns> _batch;
            private readonly IWriteBatch _bodies;
            private readonly IWriteBatch _transactions;
            private readonly ArrayPoolList<(BlockHeader Header, TxReceipt[]? Receipts, bool Cache)> _inserted = [with(16)];
            private readonly StagedFlatFileWrites _flatFileWrites = new(capacity: 16);
            private readonly ArrayPoolList<ValueHash256>? _txLocationsToDelete;
            private ulong _lowestBlockNumber = ulong.MaxValue;
            private ulong? _lastBlockNumber;
            private bool _disposed;

            private ulong LastBlockNumber => _lastBlockNumber ??= _storage._blockTree.FindBestSuggestedHeader()?.Number ?? 0UL;

            public ReceiptsInsertBatch(PersistentReceiptStorage storage)
            {
                _storage = storage;
                _batch = storage._database.StartWriteBatch();
                _bodies = _batch.GetColumnBatch(ReceiptsColumns.Blocks);
                _transactions = _batch.GetColumnBatch(ReceiptsColumns.Transactions);
                _txLocationsToDelete = storage._txLocationCacheEnabled ? new(16) : null;
            }

            public void Insert(Block block, TxReceipt[]? receipts)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int stagedBefore = _flatFileWrites.Count;
                try
                {
                    bool recordSkippedIndex = block.Transactions.Length > 0 && !_storage.ShouldIndexTxs(block.Number, LastBlockNumber);
                    TxReceipt[] written = _storage.WriteBody(block, receipts, _storage._specProvider.GetSpec(block.Header), _bodies, WriteFlags.None, toDatabase: false, _flatFileWrites, recordSkippedIndex);
                    _storage.EnsureCanonical(block, LastBlockNumber, _transactions, _txLocationsToDelete);
                    _inserted.Add((block.Header, written, HasAllSenders(block)));
                    _lowestBlockNumber = Math.Min(_lowestBlockNumber, block.Number);
                }
                catch
                {
                    // The caller may still commit the blocks before this one.
                    _flatFileWrites.Truncate(stagedBefore);
                    throw;
                }
            }

            public bool TryInsertNetworkReceipts(Block block, ReadOnlyMemory<byte> blockReceipts, bool withBloom)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_storage._storageDecoder.CanEncodeNetworkReceipts) return false;

                Transaction[] transactions = block.Transactions;
                bool indexTxs = transactions.Length > 0 && _storage.ShouldIndexTxs(block.Number, LastBlockNumber);
                bool needTxHashes = transactions.Length > 0 && (_storage._storageDecoder.StoresTxHashes || indexTxs);

                using ArrayPoolSpan<ValueHash256> txHashes = needTxHashes ? GetOrComputeTransactionHashes(transactions) : default;
                int stagedBefore = _flatFileWrites.Count;
                try
                {
                    TxReceipt[]? receipts = _storage.WriteNetworkReceipts(block, blockReceipts, withBloom, transactions.Length, txHashes, _bodies, _flatFileWrites, recordSkippedIndex: transactions.Length > 0 && !indexTxs);
                    if (indexTxs)
                    {
                        _storage.EnsureCanonical(block.Number, block.Hash!, txHashes, LastBlockNumber, _transactions, _txLocationsToDelete);
                    }

                    _inserted.Add((block.Header, receipts, false));
                    _lowestBlockNumber = Math.Min(_lowestBlockNumber, block.Number);
                    return true;
                }
                catch
                {
                    _flatFileWrites.Truncate(stagedBefore);
                    throw;
                }
            }

            public bool TryPrepare(Block block, TxReceipt[]? receipts, IReleaseSpec spec, [NotNullWhen(true)] out PreparedReceiptsInsert? prepared)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                prepared = _storage.PrepareDecodedReceipts(block, receipts, spec);
                return true;
            }

            public bool TryPrepareNetworkReceipts(
                BlockHeader header,
                ReadOnlyMemory<byte> blockRlp,
                ReadOnlyMemory<byte> blockReceipts,
                bool withBloom,
                IReleaseSpec spec,
                [NotNullWhen(true)] out PreparedReceiptsInsert? prepared)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_storage._storageDecoder.CanEncodeNetworkReceipts)
                {
                    prepared = null;
                    return false;
                }

                prepared = _storage.PrepareNetworkReceipts(header, blockRlp.Span, blockReceipts.Span, withBloom, spec);
                return true;
            }

            public void InsertPrepared(PreparedReceiptsInsert prepared)
            {
                ArgumentNullException.ThrowIfNull(prepared);
                if (_disposed)
                {
                    prepared.Dispose();
                    ObjectDisposedException.ThrowIf(_disposed, this);
                }

                if (!ReferenceEquals(prepared.Storage, _storage))
                {
                    throw new ArgumentException("Prepared receipts belong to a different receipt storage instance.", nameof(prepared));
                }

                prepared.ConsumeBuffers(out ArrayPoolSpan<byte> encodedRlp, out ArrayPoolSpan<ValueHash256> txHashes);
                int stagedBefore = _flatFileWrites.Count;
                try
                {
                    BlockHeader header = prepared.Header;
                    if (!_storage.ShouldIndexTxs(header.Number, LastBlockNumber))
                    {
                        // Before the receipts are staged: the caller may commit the batch after a failure here.
                        // From the block when it is decoded, as its hashes are not prepared while the index is off.
                        if (prepared.IsNetworkEncoded) _storage.RecordSkippedIndex(header.Number, header.Hash!, txHashes);
                        else _storage.RecordSkippedIndex(prepared.DecodedBlock!);
                    }

                    _storage.StoreReceipts(_bodies, header.Number, header.Hash!, encodedRlp, WriteFlags.None, _flatFileWrites);
                    _storage.EnsureCanonical(header.Number, header.Hash!, txHashes, LastBlockNumber, _transactions, _txLocationsToDelete);

                    if (prepared.IsNetworkEncoded)
                    {
                        TxReceipt[]? insertedReceipts = _storage.DecodeInsertedNetworkReceiptsIfSubscribed(header, prepared.Spec, encodedRlp, txHashes);
                        _inserted.Add((header, insertedReceipts, false));
                    }
                    else
                    {
                        _inserted.Add((header, prepared.DecodedReceipts, HasAllSenders(prepared.DecodedBlock!)));
                    }

                    _lowestBlockNumber = Math.Min(_lowestBlockNumber, header.Number);
                }
                catch
                {
                    _flatFileWrites.Truncate(stagedBefore);
                    throw;
                }
                finally
                {
                    encodedRlp.Dispose();
                    txHashes.Dispose();
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                try
                {
                    _storage._receipts.PreventFlush();
                    try
                    {
                        lock (_storage._writeLock)
                        {
                            if (_txLocationsToDelete is not null) _storage.DeleteTxLocations(_txLocationsToDelete);
                            _batch.Dispose();
                        }

                        _flatFileWrites.WriteTo(_storage._receipts);
                    }
                    finally
                    {
                        _storage._receipts.AllowFlush();
                    }

                    if (_inserted.Count > 0) _storage.LowerMigratedBlockNumber(_lowestBlockNumber);

                    foreach ((BlockHeader header, TxReceipt[]? receipts, bool cache) in _inserted)
                    {
                        if (cache && receipts is not null) _storage._receiptsCache.Set(header.Hash, receipts);
                        else _storage._receiptsCache.Delete(header.Hash);

                        if (receipts is not null) _storage.ReceiptsInserted?.Invoke(_storage, new(header, receipts));
                    }
                }
                finally
                {
                    _inserted.Dispose();
                    _flatFileWrites.Dispose();
                    _txLocationsToDelete?.Dispose();
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Stores the receipts as <see cref="Insert(Block, TxReceipt[], IReleaseSpec, bool, WriteFlags, ulong?)"/> stores them
        /// once decoded. Only the compact form takes them, as it stores no field recovered from the transactions but their hashes.
        /// </remarks>
        public bool TryInsertNetworkReceipts(Block block, ReadOnlyMemory<byte> blockReceipts, bool withBloom, bool ensureCanonical)
        {
            if (!_storageDecoder.CanEncodeNetworkReceipts) return false;

            Transaction[] transactions = block.Transactions;
            ulong? lastBlockNumber = null;
            bool indexTxs = ensureCanonical
                && transactions.Length > 0
                && ShouldIndexTxs(block.Number, (lastBlockNumber = _blockTree.FindBestSuggestedHeader()?.Number ?? 0UL).Value);
            bool needTxHashes = transactions.Length > 0 && (_storageDecoder.StoresTxHashes || indexTxs);

            using ArrayPoolSpan<ValueHash256> txHashes = needTxHashes ? GetOrComputeTransactionHashes(transactions) : default;
            using StagedFlatFileWrites flatFileWrites = new(capacity: 1);
            TxReceipt[]? insertedReceipts;
            _receipts.PreventFlush();
            try
            {
                insertedReceipts = WriteNetworkReceipts(block, blockReceipts, withBloom, transactions.Length, txHashes, _receiptsDb, flatFileWrites, recordSkippedIndex: ensureCanonical && transactions.Length > 0 && !indexTxs);
                if (indexTxs)
                {
                    lock (_writeLock)
                    {
                        using IWriteBatch writeBatch = _transactionDb.StartWriteBatch();
                        EnsureCanonical(block.Number, block.Hash!, txHashes, lastBlockNumber, writeBatch);
                    }
                }

                flatFileWrites.WriteTo(_receipts);
            }
            finally
            {
                // Also after a failure, as the database may have the new receipts already.
                _receiptsCache.Delete(block.Hash);
                _receipts.AllowFlush();
            }

            LowerMigratedBlockNumber(block.Number);
            if (insertedReceipts is not null) ReceiptsInserted?.Invoke(this, new(block.Header, insertedReceipts));
            return true;
        }

        private TxReceipt[]? WriteNetworkReceipts(
            Block block,
            ReadOnlyMemory<byte> blockReceipts,
            bool withBloom,
            int expectedCount,
            ReadOnlySpan<ValueHash256> txHashes,
            IWriteOnlyKeyValueStore bodies,
            StagedFlatFileWrites? flatFileWrites,
            bool recordSkippedIndex)
        {
            IReleaseSpec spec = _specProvider.GetSpec(block.Header);
            TxReceipt[]? insertedReceipts = null;
            using (ArrayPoolSpan<byte> rlp = _storageDecoder.EncodeNetworkReceipts(blockReceipts.Span, withBloom, spec.IsEip658Enabled, expectedCount, txHashes))
            {
                // Once the receipts are accepted, as rejected ones store no block, and before they are written, as the
                // record must not trail the stored blocks.
                if (recordSkippedIndex) RecordSkippedIndex(block);
                StoreReceipts(bodies, block.Number, block.Hash!, rlp, WriteFlags.None, flatFileWrites);
                insertedReceipts = DecodeInsertedNetworkReceiptsIfSubscribed(block.Header, spec, rlp, txHashes, block);
            }

            return insertedReceipts;
        }

        private TxReceipt[]? DecodeInsertedNetworkReceiptsIfSubscribed(
            BlockHeader header,
            IReleaseSpec spec,
            ReadOnlySpan<byte> encodedRlp,
            ReadOnlySpan<ValueHash256> txHashes = default,
            Block? fallbackBlock = null)
        {
            if (ReceiptsInserted is null) return null;

            TxReceipt[] insertedReceipts = _storageDecoder.Decode(in encodedRlp, RlpBehaviors.TrustedInput);
            // The block may hold the transaction hashes only, and recovery reads the recipients.
            Block? recoveryBlock = _blockStore.Get(header.Number, header.Hash!, shouldCache: false) ?? fallbackBlock;
            if (recoveryBlock is null && insertedReceipts.Length > 0 && insertedReceipts.Length == txHashes.Length)
            {
                Transaction[] transactions = new Transaction[txHashes.Length];
                for (int i = 0; i < txHashes.Length; i++)
                {
                    transactions[i] = new Transaction { Hash = new Hash256(txHashes[i]) };
                }

                recoveryBlock = new Block(header, new BlockBody(transactions, []));
            }

            if (recoveryBlock is not null)
            {
                _receiptsRecovery.TryRecover(recoveryBlock, insertedReceipts, false);
            }

            if (spec.IsEip7668Enabled) insertedReceipts.SetZeroLengthBlooms();
            return insertedReceipts;
        }

        private static ArrayPoolSpan<ValueHash256> GetOrComputeTransactionHashes(ReadOnlySpan<Transaction> transactions)
        {
            if (transactions.IsEmpty) return default;

            ArrayPoolSpan<ValueHash256> hashes = new(transactions.Length);
            ArrayPoolListRef<(int Start, int Length)> ranges = default;
            ArrayPoolListRef<int> indices = default;
            try
            {
                byte[]? sharedSource = null;
                for (int i = 0; i < transactions.Length; i++)
                {
                    Transaction tx = transactions[i];
                    if (tx.TryGetUnownedPreHash(ref sharedSource, out ArraySegment<byte> segment, out Hash256? hash))
                    {
                        if (ranges.Capacity == 0)
                        {
                            int remaining = transactions.Length - i;
                            ranges = new ArrayPoolListRef<(int Start, int Length)>(remaining);
                            indices = new ArrayPoolListRef<int>(remaining);
                        }

                        ranges.Add((segment.Offset, segment.Count));
                        indices.Add(i);
                    }
                    else
                    {
                        hashes[i] = (hash ??= tx.CalculateHash()).ValueHash256;
                        tx.Hash ??= hash;
                    }
                }

                if (ranges.Count > 0)
                {
                    using ArrayPoolListRef<ValueHash256> batchHashes = new(ranges.Count, ranges.Count);
                    KeccakBatch.Hash(sharedSource!, ranges.AsSpan(), batchHashes.AsSpan());
                    ReadOnlySpan<ValueHash256> computed = batchHashes.AsSpan();
                    ReadOnlySpan<int> indicesSpan = indices.AsSpan();
                    for (int i = 0; i < computed.Length; i++)
                    {
                        hashes[indicesSpan[i]] = computed[i];
                    }
                }

                return hashes;
            }
            catch
            {
                hashes.Dispose();
                throw;
            }
            finally
            {
                ranges.Dispose();
                indices.Dispose();
            }
        }

        private static bool HasAllSenders(Block block)
        {
            foreach (Transaction tx in block.Transactions)
            {
                if (tx.SenderAddress is null) return false;
            }

            return true;
        }

        private void LowerMigratedBlockNumber(ulong blockNumber)
        {
            lock (_migratedBlockNumberLock)
            {
                if (blockNumber < _migratedBlockNumber) MigratedBlockNumber = blockNumber;
            }
        }

        public ulong MigratedBlockNumber
        {
            get => _migratedBlockNumber;
            set
            {
                _migratedBlockNumber = value;
                _defaultColumn.PutSpan(MigrationBlockNumberKey.Bytes, value.ToBigEndianSpanWithoutLeadingZeros(out _));
            }
        }

        internal void ClearCache()
        {
            _receiptsCache.Clear();
            _singleReceiptBlocks.Clear();
            if (_txLocationCacheEnabled)
            {
                lock (_writeLock)
                {
                    _txLocations.Clear();
                }
            }
        }

        public bool HasBlock(ulong blockNumber, Hash256 blockHash) =>
            _receiptsCache.Contains(blockHash) || HasDurableBlock(blockNumber, blockHash);

        public bool HasDurableBlock(ulong blockNumber, Hash256 blockHash)
        {
            if (_pendingReceipts?.Contains(blockHash) == true) return true;

            return _receipts.Contains(blockNumber, blockHash);
        }

        public void Flush()
        {
            _transactionDb.FlushOrThrow();
            _receipts.Flush();
        }

        public bool EnsureCanonical(Block block) => EnsureCanonical(block, null);

        public void RemoveReceipts(Block block)
        {
            if (_pendingReceipts is not null)
            {
                _pendingReceipts.Remove(block.Hash!, () => RemoveReceiptsCore(block));
            }
            else
            {
                RemoveReceiptsCore(block);
            }
        }

        private void RemoveReceiptsCore(Block block)
        {
            Interlocked.Increment(ref _activeRemovals);
            Interlocked.Increment(ref _removalVersion);
            try
            {
                // Cancel any queued canonical write for this block so it cannot resurrect the tx-index below. The
                // block-level entry is the only overlay state, so one removal drops all its txs from the lazy scan.
                _pendingCanonical.TryRemove(block.Hash!.ValueHash256, out _);
                if (DropRetainedBody(block.Hash!.ValueHash256)) UpdateRetentionMetrics();

                _receiptsCache.Delete(block.Hash);

                _receipts.Delete(block.Number, block.Hash);

                RemoveBlockTx(block);
            }
            finally
            {
                Interlocked.Increment(ref _removalVersion);
                Interlocked.Decrement(ref _activeRemovals);
            }
        }

        public void RemoveReceipts(ulong blockNumber, Hash256 blockHash)
        {
            if (_pendingReceipts is not null)
            {
                _pendingReceipts.Remove(blockHash, () => RemoveReceiptsCore(blockNumber, blockHash));
            }
            else
            {
                RemoveReceiptsCore(blockNumber, blockHash);
            }
        }

        private void RemoveReceiptsCore(ulong blockNumber, Hash256 blockHash)
        {
            Interlocked.Increment(ref _activeRemovals);
            Interlocked.Increment(ref _removalVersion);
            try
            {
                _pendingCanonical.TryRemove(blockHash.ValueHash256, out _);
                if (DropRetainedBody(blockHash.ValueHash256)) UpdateRetentionMetrics();

                _receiptsCache.Delete(blockHash);

                _receipts.Delete(blockNumber, blockHash);
            }
            finally
            {
                Interlocked.Increment(ref _removalVersion);
                Interlocked.Decrement(ref _activeRemovals);
            }
        }

        /// <summary>Drops the receipts of every block in <c>[fromInclusive, toExclusive)</c> in one operation. The
        /// transaction index is keyed by hash, so it is left to <see cref="SweepTransactionIndex"/>.</summary>
        public void RemoveReceiptsRange(ulong fromInclusive, ulong toExclusive) => RemoveReceiptsRanges([(fromInclusive, toExclusive)]);

        /// <summary>One cache invalidation for the whole batch: the cache is keyed by hash, so it cannot be narrowed
        /// to a range, and clearing it per range would keep it cold for as long as a caller has ranges to hand over.</summary>
        public void RemoveReceiptsRanges(IReadOnlyList<(ulong FromInclusive, ulong ToExclusive)> ranges)
        {
            Interlocked.Increment(ref _activeRemovals);
            Interlocked.Increment(ref _removalVersion);
            try
            {
                bool removedAny = false;
                foreach ((ulong fromInclusive, ulong toExclusive) in ranges)
                {
                    // _pendingCanonical is deliberately NOT drained: it is a cancellation ledger, not a cache, so clearing
                    // it would permanently drop the tx-index write of every block queued near the head.
                    if (_pendingReceipts is not null)
                    {
                        _pendingReceipts.RemoveRange(fromInclusive, toExclusive, () => _receipts.DeleteRange(fromInclusive, toExclusive));
                    }
                    else
                    {
                        _receipts.DeleteRange(fromInclusive, toExclusive);
                    }

                    removedAny |= fromInclusive < toExclusive;
                }

                if (!removedAny) return;
                _receiptsCache.Clear();
                foreach ((ulong fromInclusive, ulong toExclusive) in ranges)
                {
                    if (fromInclusive < toExclusive) _receipts.ReclaimRange(fromInclusive, toExclusive);
                }
            }
            finally
            {
                Interlocked.Increment(ref _removalVersion);
                Interlocked.Decrement(ref _activeRemovals);
            }
        }

        [SkipLocalsInit]
        public byte[]? SweepTransactionIndex(ulong retainedFromBlock, byte[]? resumeFrom, int maxEntries, Func<ulong, bool>? isHeightRetained, CancellationToken cancellationToken, out int removed)
        {
            removed = 0;
            // Not <= 0: the resume key is counted, so a budget of one returns where it started and stalls there.
            if (retainedFromBlock == 0 || maxEntries <= 1 || _transactionDb is not ISortedKeyValueStore sorted) return null;

            // Both sentinels mean the per-block path never removes anything, so an operator on either has asked for
            // the index to be left alone and master leaves it. Unset is the same promise.
            if (_receiptConfig.TxLookupLimit is not ulong limit || limit == 0 || limit == ulong.MaxValue) return null;

            // Below the TxLookupLimit horizon the per-block path already does this, at no read cost. On shipping
            // defaults the retained window is the wider of the two, so without this the walk never finds anything.
            // A head short of the limit deliberately falls through: the per-block path has not started, and when it
            // does it begins at head - limit and only moves forward, so nothing else ever reclaims what is below.
            ulong head = _blockTree.Head?.Number ?? 0;
            if (head > limit && retainedFromBlock <= head - limit) return null;

            Span<byte> upperBound = stackalloc byte[Hash256.Size + 1];
            upperBound.Fill(0xFF);

            int examined = 0;
            int sliceDeletes = 0;
            byte[]? resumeKey = null;
            IWriteBatch batch = _transactionDb.StartWriteBatch();
            using ArrayPoolList<ValueHash256>? removedTxHashes = _txLocationCacheEnabled ? new(256) : null;
            try
            {
                using ISortedView view = sorted.GetViewBetween(resumeFrom ?? ReadOnlySpan<byte>.Empty, upperBound);

                while (view.MoveNext())
                {
                    if (TryGetPointedBlock(view.CurrentValue, out ulong pointedBlock)
                        && pointedBlock < retainedFromBlock
                        && (isHeightRetained is null || !isHeightRetained(pointedBlock)))
                    {
                        if (removed == 0) RaiseLowestIndexedTxBlockNumber(retainedFromBlock);
                        batch[view.CurrentKey] = null;
                        if (removedTxHashes is not null && view.CurrentKey.Length == ValueHash256.MemorySize)
                        {
                            removedTxHashes.Add(new ValueHash256(view.CurrentKey));
                        }
                        removed++;

                        if (++sliceDeletes >= SweepDeleteSliceSize)
                        {
                            CommitSweepSlice(ref batch, removedTxHashes);
                            sliceDeletes = 0;
                        }
                    }

                    // Re-reads the last key once, cheaper than carrying a successor, and the walk's only allocation.
                    // Only after a minimum slice: running last, a token spent on arrival would otherwise stop this
                    // before it examined anything.
                    if (++examined >= maxEntries
                        || (examined >= SweepMinimumEntriesPerPass && cancellationToken.IsCancellationRequested))
                    {
                        resumeKey = view.CurrentKey.ToArray();
                        break;
                    }
                }
            }
            finally
            {
                lock (_writeLock)
                {
                    if (removedTxHashes is not null) DeleteTxLocations(removedTxHashes);
                    batch.Dispose();
                }
            }

            return resumeKey;
        }

        /// <summary>Commits what the walk has accumulated and starts a fresh batch. Sliced because one
        /// multi-thousand-key write stalls every other writer here; taken under the canonical writer's lock.</summary>
        private void CommitSweepSlice(ref IWriteBatch batch, ArrayPoolList<ValueHash256>? removedTxHashes)
        {
            lock (_writeLock)
            {
                if (removedTxHashes is not null) DeleteTxLocations(removedTxHashes);
                batch.Dispose();
            }

            removedTxHashes?.Clear();
            batch = _transactionDb.StartWriteBatch();
        }

        private void DeleteTxLocations(ArrayPoolList<ValueHash256> txHashes)
        {
            foreach (ValueHash256 txHash in txHashes)
            {
                _txLocations.Delete(in txHash);
            }
        }

        /// <summary>The block an index value names. Under <see cref="IReceiptConfig.CompactTxIndex"/> the value is
        /// the number, otherwise the hash, and the header supplies the number - headers never being pruned. A hash
        /// that does not resolve is left alone.
        /// The two branches are not the same cost: the number is read from the iterator's own buffer, while the hash
        /// costs a header lookup per entry, so the same pass budget covers far fewer entries.</summary>
        private bool TryGetPointedBlock(ReadOnlySpan<byte> value, out ulong number)
        {
            number = 0;
            if (value.Length == 0) return false;

            if (value.Length == Hash256.Size)
            {
                if (_blockTree.FindHeader(new Hash256(value), BlockTreeLookupOptions.TotalDifficultyNotNeeded)
                    is not { Number: ulong headerNumber }) return false;
                number = headerNumber;
                return true;
            }

            try
            {
                RlpReader reader = new(value);
                number = reader.DecodeULong<OffFlag>();
                return true;
            }
            catch (RlpReaderException)
            {
                return false;
            }
        }

        private void RemoveBlockTx(Block block)
        {
            lock (_writeLock)
            {
                using IWriteBatch writeBatch = _transactionDb.StartWriteBatch();
                foreach (Transaction tx in block.Transactions)
                {
                    Hash256 hash = tx.Hash ?? tx.CalculateHash();
                    writeBatch[hash.Bytes] = null;
                    if (_txLocationCacheEnabled) _txLocations.Delete(in hash.ValueHash256);
                }
            }
        }

        private void RemoveBlockTx(
            ref ReceiptRecoveryBlock block,
            IWriteBatch writeBatch,
            HashSet<ValueHash256>? finalDeletedTxHashes = null)
        {
            try
            {
                for (int i = 0; i < block.TransactionCount; i++)
                {
                    ValueHash256 txHash = block.GetNextTransactionValueHash();
                    writeBatch[txHash.Bytes] = null;
                    finalDeletedTxHashes?.Add(txHash);
                    if (_txLocationCacheEnabled) _txLocations.Delete(in txHash);
                }
            }
            catch
            {
                writeBatch.Clear();
                finalDeletedTxHashes?.Clear();
                throw;
            }
        }

        private bool EnsureCanonical(Block block, ulong? lastBlockNumber)
        {
            lock (_writeLock)
            {
                using IWriteBatch writeBatch = _transactionDb.StartWriteBatch();
                return EnsureCanonical(block, lastBlockNumber, writeBatch);
            }
        }

        [SkipLocalsInit]
        private bool EnsureCanonical(
            Block block,
            ulong? lastBlockNumber,
            IWriteBatch writeBatch,
            ArrayPoolList<ValueHash256>? txLocationsToDelete = null)
        {
            // Stages the index only. Callers either hold _writeLock through batch disposal or provide a private
            // invalidation list for publication-time cache removal.
            if (block.Transactions.Length == 0) return true;

            Span<byte> buffer = stackalloc byte[Rlp.MaxLengthOfUInt64Rlp];
            if (!TryGetCanonicalIndexValue(block.Number, block.Hash!, lastBlockNumber, buffer, out ReadOnlySpan<byte> value)) return false;

            // A cached location the entry moves away from may still be canonical, as when the transaction's earlier
            // block is not yet replaced, so it is dropped rather than left to the canonical check.
            foreach (Transaction tx in block.Transactions)
            {
                tx.Hash ??= tx.CalculateHash();
                writeBatch.PutSpan(tx.Hash.Bytes, value);
                if (txLocationsToDelete is not null)
                {
                    txLocationsToDelete.Add(tx.Hash.ValueHash256);
                }
                else if (_txLocationCacheEnabled)
                {
                    _txLocations.Delete(in tx.Hash.ValueHash256);
                }
            }

            return true;
        }

        [SkipLocalsInit]
        private void EnsureCanonical(
            ulong blockNumber,
            Hash256 blockHash,
            ReadOnlySpan<ValueHash256> txHashes,
            ulong? lastBlockNumber,
            IWriteBatch writeBatch,
            ArrayPoolList<ValueHash256>? txLocationsToDelete = null)
        {
            // Stages the index only. Callers either hold _writeLock through batch disposal or provide a private
            // invalidation list for publication-time cache removal.
            if (txHashes.IsEmpty) return;

            Span<byte> buffer = stackalloc byte[Rlp.MaxLengthOfUInt64Rlp];
            if (!TryGetCanonicalIndexValue(blockNumber, blockHash, lastBlockNumber, buffer, out ReadOnlySpan<byte> value)) return;

            txLocationsToDelete?.AddRange(txHashes);
            for (int i = 0; i < txHashes.Length; i++)
            {
                writeBatch.PutSpan(txHashes[i].Bytes, value);
                if (txLocationsToDelete is null && _txLocationCacheEnabled)
                {
                    _txLocations.Delete(in txHashes[i]);
                }
            }
        }

        private bool TryGetCanonicalIndexValue(ulong blockNumber, Hash256 blockHash, ulong? lastBlockNumber, Span<byte> buffer, out ReadOnlySpan<byte> value)
        {
            ulong bestBlockNumber = lastBlockNumber ?? _blockTree.FindBestSuggestedHeader()?.Number ?? 0UL;
            if (!ShouldIndexTxs(blockNumber, bestBlockNumber))
            {
                value = default;
                return false;
            }

            value = _receiptConfig.CompactTxIndex ? Rlp.Encode(blockNumber, buffer) : blockHash.Bytes;
            return true;
        }
    }
}
