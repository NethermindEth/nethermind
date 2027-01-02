// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Repositories;
using Nethermind.Synchronization.ParallelSync;
using Timer = System.Timers.Timer;

namespace Nethermind.Init.Steps.Migrations
{
    public class ReceiptMigration : IDatabaseMigration, IReceiptsMigration
    {
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _migrationGate = new(1, 1);
        private CancellationTokenSource? _cancellationTokenSource;
        internal Task? _migrationTask;

        private readonly ProgressLogger _progressLogger;
        [NotNull]
        private readonly IReceiptMigrationStore? _migrationStore;
        [NotNull]
        private readonly IBlockTree? _blockTree;
        [NotNull]
        private readonly ISyncModeSelector? _syncModeSelector;
        [NotNull]
        private readonly IChainLevelInfoRepository? _chainLevelInfoRepository;

        private readonly IReceiptConfig _receiptConfig;
        private readonly IColumnsDb<ReceiptsColumns> _receiptsDb;
        private readonly IDb _txIndexDb;
        private readonly IDb _receiptsBlockDb;
        private readonly IReceiptsRecovery _recovery;

        public ReceiptMigration(
            IReceiptMigrationStore migrationStore,
            IBlockTree blockTree,
            ISyncModeSelector syncModeSelector,
            IChainLevelInfoRepository chainLevelInfoRepository,
            IReceiptConfig receiptConfig,
            IColumnsDb<ReceiptsColumns> receiptsDb,
            IReceiptsRecovery recovery,
            ILogManager logManager
        )
        {
            _migrationStore = migrationStore ?? throw new StepDependencyException(nameof(migrationStore));
            _blockTree = blockTree ?? throw new StepDependencyException(nameof(blockTree));
            _syncModeSelector = syncModeSelector ?? throw new StepDependencyException(nameof(syncModeSelector));
            _chainLevelInfoRepository = chainLevelInfoRepository ?? throw new StepDependencyException(nameof(chainLevelInfoRepository));
            _receiptConfig = receiptConfig ?? throw new StepDependencyException("receiptConfig");
            _receiptsDb = receiptsDb;
            _receiptsBlockDb = _receiptsDb.GetColumnDb(ReceiptsColumns.Blocks);
            _txIndexDb = _receiptsDb.GetColumnDb(ReceiptsColumns.Transactions);
            _recovery = recovery;
            _logger = logManager.GetClassLogger<ReceiptMigration>();
            _progressLogger = new ProgressLogger("Receipts migration", logManager);
        }

        // Actually start running it.
        public async Task<bool> Run(ulong from, ulong to)
        {
            await _migrationGate.WaitAsync();
            try
            {
                _cancellationTokenSource?.Cancel();
                await (_migrationTask ?? Task.CompletedTask);
                _cancellationTokenSource?.Dispose();

                _cancellationTokenSource = new CancellationTokenSource();
                CancellationToken token = _cancellationTokenSource.Token;
                _migrationTask = Task.Run(() => RunExplicitMigration(from, to, token));
            }
            finally
            {
                _migrationGate.Release();
            }
            return _receiptConfig.StoreReceipts && _receiptConfig.ReceiptsMigration;
        }

        private async Task RunExplicitMigration(ulong from, ulong to, CancellationToken token)
        {
            try
            {
                await _syncModeSelector.WaitUntilMode(CanMigrate, token);
                RunMigration(from, to, false, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (_logger.IsDebug) _logger.Debug("Receipt migration cancelled");
            }
            catch (Exception e)
            {
                _logger.Error("Error running receipt migration", e);
            }
        }

        public async Task Run(CancellationToken cancellationToken)
        {
            if (_receiptConfig.StoreReceipts)
            {
                if (_receiptConfig.ReceiptsMigration)
                {
                    ResetMigrationIndexIfNeeded();
                    await _syncModeSelector.WaitUntilMode(CanMigrate, cancellationToken);
                    RunIfNeeded(cancellationToken);
                }
            }
        }

        private static bool CanMigrate(SyncMode syncMode) => syncMode.NotSyncing();

        private void RunIfNeeded(CancellationToken cancellationToken)
        {
            // Note, it start in decreasing order from this high number.
            ulong migrateToBlockNumber = 0;
            if (_migrationStore.MigratedBlockNumber == ulong.MaxValue)
            {
                migrateToBlockNumber = _syncModeSelector.Current.NotSyncing()
                    ? _blockTree.Head?.Number ?? 0UL
                    : _blockTree.BestKnownNumber;
            }
            else if (_migrationStore.MigratedBlockNumber > 0)
            {
                migrateToBlockNumber = _migrationStore.MigratedBlockNumber - 1;
            }

            if (migrateToBlockNumber > 0)
            {
                try
                {
                    RunMigration(0, migrateToBlockNumber, true, cancellationToken);
                }
                catch (Exception e)
                {
                    _logger.Error("Error running receipt migration", e);
                }
            }
            else
            {
                if (_logger.IsInfo) _logger.Info($"ReceiptsDb migration not needed. {migrateToBlockNumber} {_migrationStore.MigratedBlockNumber}");
            }
        }

        private void RunMigration(ulong from, ulong to, bool updateReceiptMigrationPointer, CancellationToken token)
        {
            from = Math.Min(from, to);
            ulong synced = 0;
            long missingBlockBodies = 0;

            if (_logger.IsWarn) _logger.Warn($"Running migration from {from} to {to}");

            _progressLogger.Reset(synced, to - from + 1);

            using Timer timer = new(1000);
            timer.Enabled = true;
            timer.Elapsed += (_, _) =>
            {
                _progressLogger.LogProgress();
            };

            try
            {
                int parallelism = _receiptConfig.ReceiptsMigrationDegreeOfParallelism;
                if (parallelism == 0)
                {
                    parallelism = Environment.ProcessorCount;
                }

                MigrationPointerTracker? pointerTracker = updateReceiptMigrationPointer
                    ? new MigrationPointerTracker(_migrationStore, to, parallelism)
                    : null;

                // A migration can skip missing data and still advance its schema pointer. The transaction
                // index needs an unbroken range, and only an unlimited index is safe from concurrent pruning.
                ulong floor = _migrationStore.LowestIndexedTxBlockNumber;
                ReindexedRange? rebuilt = _receiptConfig.TxLookupLimit is null or 0 && from < floor && to >= floor - 1
                    ? new ReindexedRange(from, floor)
                    : null;

                GetBlockBodiesForMigration(from, to, pointerTracker, rebuilt, token)
                    .AsParallel().WithDegreeOfParallelism(parallelism).ForAll((item) =>
                {
                    (ulong blockNum, Hash256 blockHash) = item;
                    Block? storedBlock = _blockTree.FindBlock(blockHash, BlockTreeLookupOptions.None);
                    _progressLogger.Update(Interlocked.Increment(ref synced));
                    if (storedBlock is null)
                    {
                        Interlocked.Increment(ref missingBlockBodies);
                        rebuilt?.ReportGap(blockNum);
                        if (_logger.IsDebug) _logger.Debug($"Block {blockNum} not found. Logs will not be searchable for this block.");
                        pointerTracker?.ReportCompleted(blockNum);
                        return;
                    }

                    MigrationResult result = MigrateBlock(storedBlock);
                    // A rewind can replace the selected block while its receipts are being read.
                    if (rebuilt is not null && (result != MigrationResult.Indexed || !_blockTree.IsMainChain(storedBlock.Header)))
                        rebuilt.ReportGap(blockNum);
                    if (result == MigrationResult.Incomplete) pointerTracker?.ReportIncomplete(blockNum);
                    else pointerTracker?.ReportCompleted(blockNum);
                });

                if (missingBlockBodies > 0 && _logger.IsWarn)
                {
                    _logger.Warn($"Receipt migration skipped {missingBlockBodies} blocks with missing bodies; their legacy receipt data was left unchanged.");
                }

                if (!token.IsCancellationRequested)
                {
                    if (_logger.IsInfo) _logger.Info("Compacting receipts database");
                    _receiptsDb.Compact();
                    if (_logger.IsInfo) _logger.Info("Compacting receipts tx index database");
                    _txIndexDb.Compact();
                    if (_logger.IsInfo) _logger.Info("Compacting receipts block database");
                    _receiptsBlockDb.Compact();
                    if (rebuilt is not null && !token.IsCancellationRequested)
                        _migrationStore.RecordReindexedRange(rebuilt.Start, floor);
                }
            }
            finally
            {
                _progressLogger.MarkEnd();
                timer.Stop();
            }

            if (!token.IsCancellationRequested)
            {
                if (_logger.IsInfo) _logger.Info("Receipt migration finished");
            }
        }

        // Workers finish out of order. Only the highest gap below the old floor limits the restored range.
        private sealed class ReindexedRange(ulong from, ulong floor)
        {
            private readonly Lock _lock = new();
            public ulong Start { get; private set; } = from;

            public void ReportGap(ulong number)
            {
                if (number >= floor) return;
                lock (_lock) Start = Math.Max(Start, number + 1);
            }
        }

        private IEnumerable<(ulong, Hash256)> GetBlockBodiesForMigration(ulong from, ulong to, MigrationPointerTracker? pointerTracker, ReindexedRange? rebuilt, CancellationToken token)
        {
            bool TryGetMainChainBlockHashFromLevel(ulong number, out Hash256? blockHash, out bool incomplete)
            {
                incomplete = false;
                using BatchWrite batch = _chainLevelInfoRepository.StartBatch();
                ChainLevelInfo? level = _chainLevelInfoRepository.LoadLevel(number);
                if (level is not null)
                {
                    if (!level.HasBlockOnMainChain && level.BlockInfos.Length > 0)
                    {
                        if (_blockTree.Head is not { } head)
                        {
                            incomplete = true;
                        }
                        else if (number <= head.Number)
                        {
                            if (_chainLevelInfoRepository.LoadLevel(head.Number)?.MainChainBlock?.BlockHash == head.Hash)
                            {
                                level.HasBlockOnMainChain = true;
                                _chainLevelInfoRepository.PersistLevel(number, level, batch);
                            }
                            else
                            {
                                incomplete = true;
                            }
                        }
                    }

                    blockHash = level.MainChainBlock?.BlockHash;
                    return blockHash is not null;
                }
                else
                {
                    blockHash = null;
                    return false;
                }
            }

            if (to >= from)
            {
                for (ulong i = to; ; i--)
                {
                    if (token.IsCancellationRequested)
                    {
                        if (_logger.IsInfo) _logger.Info("Receipt migration cancelled");
                        yield break;
                    }

                    if (TryGetMainChainBlockHashFromLevel(i, out Hash256? blockHash, out bool incomplete))
                    {
                        yield return (i, blockHash!);
                    }
                    else
                    {
                        rebuilt?.ReportGap(i);
                        if (incomplete) pointerTracker?.ReportIncomplete(i);
                        else pointerTracker?.ReportCompleted(i);
                    }

                    if (i == from)
                    {
                        break;
                    }
                }
            }
        }

        private enum MigrationResult { Indexed, Skipped, Incomplete }

        private MigrationResult MigrateBlock(Block block)
        {
            Hash256 blockHash = block.Hash
                ?? throw new InvalidDataException($"Cannot migrate receipts for block {block.Number} without a block hash.");
            TxReceipt?[] receipts = _migrationStore.GetForMigration(block.Number, blockHash);
            // A reorg during the read may have moved these transactions. Neither overwrite nor delete their new entries.
            if (!_blockTree.IsMainChain(block.Header)) return MigrationResult.Incomplete;

            if (receipts.Length == 0)
            {
                // Receipts in the flat file store are already in their final form, but the index policy still applies to them.
                if (block.Transactions.Length == 0) return MigrationResult.Indexed;
                if (!_migrationStore.HasBlock(block.Number, blockHash)) return MigrationResult.Skipped;

                Hash256[] hashes = block.Transactions.Select(static tx => tx.Hash!).ToArray();
                return MigrateTransactionIndex(block.Number, hashes, _migrationStore.EnsureCanonical(block));
            }

            if (receipts.Length != block.Transactions.Length)
            {
                if (_logger.IsWarn)
                    _logger.Warn($"Block {block.ToString(Block.Format.FullHashAndNumber)} has {receipts.Length} receipts for {block.Transactions.Length} transactions; leaving its legacy receipt data unchanged.");
                return MigrationResult.Incomplete;
            }

            if (!TryGetCompleteReceipts(receipts, out TxReceipt[]? completeReceipts, out int missingCount))
            {
                if (_logger.IsWarn)
                    _logger.Warn($"Block {block.ToString(Block.Format.FullHashAndNumber)} is missing {missingCount} of {receipts.Length} receipts; leaving its legacy receipt data unchanged.");
                return MigrationResult.Incomplete;
            }

            if (_recovery.TryRecover(block, completeReceipts, forceRecoverSender: true) == ReceiptsRecoveryResult.Fail)
            {
                if (_logger.IsWarn)
                    _logger.Warn($"Could not recover receipt metadata for block {block.ToString(Block.Format.FullHashAndNumber)}; leaving its legacy receipt data unchanged.");
                return MigrationResult.Incomplete;
            }

            Hash256[] transactionHashes = new Hash256[completeReceipts.Length];
            for (int i = 0; i < completeReceipts.Length; i++)
            {
                if (completeReceipts[i].TxHash is not Hash256 transactionHash)
                {
                    if (_logger.IsWarn)
                        _logger.Warn($"Receipt {i} for block {block.ToString(Block.Format.FullHashAndNumber)} has no transaction hash after recovery; leaving its legacy receipt data unchanged.");
                    return MigrationResult.Incomplete;
                }

                transactionHashes[i] = transactionHash;
            }

            bool indexed = _migrationStore.InsertForMigration(block, completeReceipts);
            MigrationResult result = MigrateTransactionIndex(block.Number, transactionHashes, indexed);

            // Receipts are now prefixed with block number.
            _receiptsBlockDb.Delete(blockHash);
            return result;
        }

        private MigrationResult MigrateTransactionIndex(ulong blockNumber, Hash256[] transactionHashes, bool indexed)
        {
            // Use the storage decision, not a second snapshot of the head. A refusal must be recorded
            // before dropping the legacy entry, which may be the only way to find this transaction.
            if (!indexed) _migrationStore.DeleteTransactionIndexForMigration(blockNumber, transactionHashes);

            using IWriteBatch writeBatch = _receiptsDb.StartWriteBatch().GetColumnBatch(ReceiptsColumns.Default);
            foreach (Hash256 hash in transactionHashes) writeBatch[hash.Bytes] = null;
            return indexed ? MigrationResult.Indexed : MigrationResult.Skipped;
        }

        private static bool TryGetCompleteReceipts(
            TxReceipt?[] receipts,
            [NotNullWhen(true)] out TxReceipt[]? completeReceipts,
            out int missingCount)
        {
            missingCount = 0;
            TxReceipt[] candidates = new TxReceipt[receipts.Length];
            for (int i = 0; i < receipts.Length; i++)
            {
                TxReceipt? receipt = receipts[i];
                if (receipt is null)
                {
                    missingCount++;
                }
                else
                {
                    candidates[i] = receipt;
                }
            }

            completeReceipts = missingCount == 0 ? candidates : null;
            return completeReceipts is not null;
        }

        private void ResetMigrationIndexIfNeeded()
        {
            if (_receiptConfig.ForceReceiptsMigration)
            {
                _migrationStore.MigratedBlockNumber = ulong.MaxValue;
                return;
            }

            if (_migrationStore.MigratedBlockNumber == ulong.MaxValue) return;
            ulong blockNumber = _blockTree.Head?.Number ?? 0UL;
            while ((blockNumber = SkipBlocksNotInDatabase(blockNumber)) > 0)
            {
                ChainLevelInfo? level = _chainLevelInfoRepository.LoadLevel(blockNumber);
                BlockInfo? firstBlockInfo = level?.BlockInfos.FirstOrDefault();
                if (firstBlockInfo is not null)
                {
                    TxReceipt?[] receipts = _migrationStore.GetForMigration(blockNumber, firstBlockInfo.BlockHash);
                    if (receipts.Length > 0)
                    {
                        if (!TryGetCompleteReceipts(receipts, out TxReceipt[]? completeReceipts, out _) ||
                            IsMigrationNeeded(blockNumber, firstBlockInfo.BlockHash, completeReceipts))
                        {
                            _migrationStore.MigratedBlockNumber = ulong.MaxValue;
                        }

                        break;
                    }
                }

                blockNumber--;
            }
        }

        /// <summary>The highest block number up to <paramref name="blockNumber"/> that may have receipts in the database.</summary>
        /// <remarks>Receipts in the flat file store are not migrated, and there can be millions of blocks of them in a row.</remarks>
        private ulong SkipBlocksNotInDatabase(ulong blockNumber)
        {
            if (_receiptsBlockDb is not ISortedKeyValueStore sortedDb) return blockNumber;
            // Old versions stored receipts under the bare block hash, which does not tell the number. Those keys are the last ones.
            if (sortedDb.LastKey?.Length == Hash256.Size) return blockNumber;

            Span<byte> from = stackalloc byte[TieredBlockDataStore.KeyLength];
            Span<byte> to = stackalloc byte[TieredBlockDataStore.KeyLength];
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(0, default, from);
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber + 1, default, to);
            using ISortedView view = sortedDb.GetViewBetween(from, to);
            return view.StartBefore(to) ? BinaryPrimitives.ReadUInt64BigEndian(view.CurrentKey) : 0;
        }

        private bool IsMigrationNeeded(ulong blockNumber, Hash256 blockHash, TxReceipt[] receipts)
        {
            if (!_receiptConfig.CompactReceiptStore && _recovery.NeedRecover(receipts))
            {
                return true;
            }

            byte[]? receiptData = _receiptsBlockDb.Get(blockHash.Bytes);
            receiptData ??= _receiptsBlockDb.Get(Bytes.Concat(blockNumber.ToBigEndianByteArray(), blockHash.Bytes));

            if (receiptData is null)
            {
                return true;
            }

            bool isCompactEncoding = ReceiptArrayStorageDecoder.IsCompactEncoding(receiptData!);
            return _receiptConfig.CompactReceiptStore != isCompactEncoding;
        }

        internal sealed class MigrationPointerTracker(IReceiptMigrationStore receiptStorage, ulong to, int expectedBacklog = 16)
        {
            private readonly Lock _lock = new();
            private readonly HashSet<ulong> _completedAwaitingContiguity = [with(expectedBacklog)];
            private ulong _nextToConfirm = to;
            private ulong? _highestIncomplete;

            public void ReportIncomplete(ulong blockNumber)
            {
                lock (_lock)
                {
                    if (_highestIncomplete is null || blockNumber > _highestIncomplete)
                    {
                        _highestIncomplete = blockNumber;
                    }

                    ulong highestIncomplete = _highestIncomplete.Value;
                    _completedAwaitingContiguity.RemoveWhere(number => number <= highestIncomplete);
                }
            }

            public void ReportCompleted(ulong blockNumber)
            {
                lock (_lock)
                {
                    if (_highestIncomplete is ulong highestIncomplete && blockNumber <= highestIncomplete)
                    {
                        return;
                    }

                    _completedAwaitingContiguity.Add(blockNumber);

                    bool advanced = false;
                    bool reachedGenesis = false;
                    while (_completedAwaitingContiguity.Remove(_nextToConfirm))
                    {
                        advanced = true;
                        if (_nextToConfirm == 0) { reachedGenesis = true; break; }
                        _nextToConfirm--;
                    }

                    if (!advanced) return;
                    ulong migratedBlockNumber = reachedGenesis ? 0UL : _nextToConfirm + 1;
                    if (receiptStorage.MigratedBlockNumber > migratedBlockNumber)
                    {
                        receiptStorage.MigratedBlockNumber = migratedBlockNumber;
                    }
                }
            }
        }

    }
}
