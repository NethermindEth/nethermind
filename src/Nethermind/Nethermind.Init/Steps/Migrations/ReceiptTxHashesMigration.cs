// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Repositories;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Init.Steps.Migrations;

/// <summary>
/// Rewrites stored compact receipts so that they carry the block's transaction hashes, which lets log queries skip
/// the block body read. Receipts written by this version already carry them; this pass covers older ones.
/// </summary>
/// <remarks>
/// Walks from the head down to the lowest stored block and keeps its position, so a restart continues where it
/// stopped. It yields to block processing before each block. A value is rewritten only when it is compact without
/// hashes; the receipt bytes are copied as they are, and the hashes are a function of the block hash in the key, so a
/// concurrent write of the same block stores the same content.
/// The lowest block is read again before each block and stays <see cref="PruningMargin"/> blocks above the history
/// pruning cutoff, so the pass does not write back receipts that the pruner removes.
/// A replaced value takes disk space until a compaction merges the new one into its level, and RocksDB alone does that
/// only once the levels above are full. The pass therefore compacts each finished range of blocks before it continues.
/// </remarks>
public sealed class ReceiptTxHashesMigration(
    IReceiptConfig receiptConfig,
    IColumnsDb<ReceiptsColumns> receiptsDb,
    IBlockStore blockStore,
    IBlockTree blockTree,
    IChainLevelInfoRepository chainLevels,
    ISyncReport syncReport,
    IBlockProcessingQueue blockProcessingQueue,
    IHistoryPruner historyPruner,
    ITimestamper timestamper,
    ILogManager logManager) : IDatabaseMigration, IAsyncDisposable
{
    internal const int SaveInterval = 64;
    internal const ulong PruningMargin = 1024;
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProcessingPause = TimeSpan.FromMilliseconds(200);
    private static readonly long DefaultCompactionBatchSize = 512.MB;
    internal static readonly Hash256 NextBlockKey = Keccak.Compute("ReceiptTxHashesMigrationNextBlock");

    private readonly ILogger _logger = logManager.GetClassLogger<ReceiptTxHashesMigration>();
    private readonly ProgressLogger _progress = new("Receipt hashes", logManager, timestamper);
    private readonly IDb _receipts = receiptsDb.GetColumnDb(ReceiptsColumns.Blocks);
    private readonly IDb _metadata = receiptsDb.GetColumnDb(ReceiptsColumns.Default);
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _linked;
    private Task _migration = Task.CompletedTask;
    private int _disposed;
    private long _uncompactedBytes;

    /// <summary>Bytes of rewritten values, before compression, after which the pass compacts their range.</summary>
    internal long CompactionBatchSize { get; set; } = DefaultCompactionBatchSize;

    internal Task Completion => _migration;

    /// <summary>Starts the pass in the background, so that node initialization does not wait for it.</summary>
    public Task Run(CancellationToken cancellationToken)
    {
        if (receiptConfig.StoreReceipts && receiptConfig.CompactReceiptStore && receiptConfig.StoreTxHashes)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            CancellationToken token = _linked.Token;
            _migration = Task.Run(() => RunInBackground(token), CancellationToken.None);
        }
        else
        {
            // Receipts written while the pass is off have no hashes, so the next enabled run starts from the head again.
            _metadata.Remove(NextBlockKey.Bytes);
        }

        return Task.CompletedTask;
    }

    private async Task RunInBackground(CancellationToken cancellationToken)
    {
        try
        {
            await syncReport.WaitUntilSyncStatus(static status => status.NotSyncing(), cancellationToken);
            await Migrate(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Adding transaction hashes to stored receipts failed; log queries read block bodies for the remaining blocks.", e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        await _stop.CancelAsync();
        await _migration;
        _linked?.Dispose();
        _stop.Dispose();
    }

    private async Task Migrate(CancellationToken cancellationToken)
    {
        ulong next = ReadNextBlock() ?? blockTree.Head?.Number ?? 0;
        // Until the pruner loads its pointers, the lowest block reads as at least the configured ancient barrier. Blocks below it
        // can still hold receipts, and a position saved below it would read as done.
        BlockHeader? oldest = historyPruner.OldestBlockHeader;
        ulong lowest = GetLowestBlock();
        if (next < lowest)
        {
            if (oldest is null && _logger.IsDebug) _logger.Debug($"Receipt hashes: the history pruner has not loaded its pointers; blocks from #{next} down wait for a later start.");
            return;
        }

        if (_logger.IsInfo) _logger.Info($"Adding transaction hashes to stored receipts, blocks {lowest} to {next}.");

        long rewritten = 0;
        long bytesAdded = 0;
        int sinceSaved = 0;
        // The highest and lowest rewritten block since the last compaction; the blocks the pass skips need none.
        ulong? uncompactedTop = null;
        ulong uncompactedBottom = next;
        // After a restart the pass resumes below the head; blocks above its position already carry the hashes.
        ulong head = Math.Max(blockTree.Head?.Number ?? next, next);
        _progress.Reset(head - next, head - lowest + 1);
        DateTime lastProgress = timestamper.UtcNow;
        while (next >= lowest && !cancellationToken.IsCancellationRequested)
        {
            await WaitWhileProcessing(cancellationToken);

            lowest = GetLowestBlock();
            if (next < lowest) break;

            (int blocks, long bytes) = MigrateLevel(next);
            rewritten += blocks;
            bytesAdded += bytes;
            if (blocks > 0)
            {
                uncompactedTop ??= next;
                uncompactedBottom = next;
            }

            next--;

            _progress.TargetValue = head - lowest + 1;
            _progress.Update(head - next);
            DateTime now = timestamper.UtcNow;
            if (now - lastProgress >= ProgressInterval)
            {
                _progress.LogProgress();
                lastProgress = now;
            }

            if (++sinceSaved == SaveInterval)
            {
                WriteNextBlock(next);
                sinceSaved = 0;
            }

            if (uncompactedTop is { } batchTop && _uncompactedBytes >= CompactionBatchSize)
            {
                await CompactRewritten(uncompactedBottom, batchTop, cancellationToken);
                uncompactedTop = null;
            }
        }

        if (next < lowest) _progress.TargetValue = _progress.CurrentValue;
        _progress.MarkEnd();
        _progress.LogProgress();
        // A position below the lowest block reads as done. It is kept rather than a fixed marker: until the pruner loads its
        // pointers the lowest block can still be the barrier, and a later start continues from here once it drops.
        WriteNextBlock(next);
        if (uncompactedTop is { } lastTop) await CompactRewritten(uncompactedBottom, lastTop, cancellationToken);
        if (next < lowest && _logger.IsInfo) _logger.Info($"Transaction hashes added to stored receipts of {rewritten} blocks, {bytesAdded} bytes added.");
    }

    /// <summary>Compacts the receipts of blocks <paramref name="from"/> to <paramref name="to"/>, which drops the values the pass replaced.</summary>
    /// <remarks>
    /// Only the start waits for block processing: a running compaction can overlap the next block. It is not exclusive, so
    /// automatic compactions can run beside it.
    /// Cancellation interrupts the compaction, so a shutdown does not wait for it. The interruption lasts for the life of the database.
    /// </remarks>
    private async Task CompactRewritten(ulong from, ulong to, CancellationToken cancellationToken)
    {
        await WaitWhileProcessing(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        using (cancellationToken.Register(static db => ((IDb)db!).InterruptCompactions(), _receipts))
        {
            Span<byte> first = stackalloc byte[40];
            Span<byte> last = stackalloc byte[40];
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(from, default, first);
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(to + 1, default, last);
            _receipts.CompactRange(first, last);
        }

        _uncompactedBytes = 0;
    }

    private ulong GetLowestBlock()
    {
        ulong lowest = Math.Max(Math.Max(1, blockTree.GetLowestBlock()), historyPruner.OldestUnreclaimedBlockNumber);
        return historyPruner.CutoffBlockNumber is { } cutoff ? Math.Max(lowest, cutoff + PruningMargin) : lowest;
    }

    /// <returns>The number of rewritten blocks and the bytes their values grew by.</returns>
    internal (int Blocks, long Bytes) MigrateLevel(ulong number)
    {
        ChainLevelInfo? level = chainLevels.LoadLevel(number);
        if (level is null) return (0, 0);

        int rewritten = 0;
        long bytesAdded = 0;
        foreach (BlockInfo blockInfo in level.BlockInfos)
        {
            int added = MigrateBlock(number, blockInfo.BlockHash);
            if (added < 0) continue;

            rewritten++;
            bytesAdded += added;
        }

        return (rewritten, bytesAdded);
    }

    /// <returns>The bytes the value grew by, or -1 when it was not rewritten.</returns>
    /// <remarks>
    /// Receipts of a full block are larger than 85 KB, so a copy of them goes to the large object heap. The pass reads
    /// them as a borrowed database value and builds the new value in a pooled buffer: a copy per block causes gen2
    /// collections that pause the threads that serve RPC.
    /// </remarks>
    private int MigrateBlock(ulong number, Hash256 blockHash)
    {
        Span<byte> key = stackalloc byte[40];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(number, blockHash, key);
        int added = -1;
        _receipts.TryGet(key, ReadFlags.HintCacheMiss,
            static (receipts, block) => block.Migration.Rewrite(receipts, block),
            new BlockRewrite(this, number, blockHash, key, ref added));
        return added;
    }

    private void Rewrite(ReadOnlySpan<byte> receipts, BlockRewrite rewrite)
    {
        if (!ReceiptArrayStorageDecoder.IsCompactEncodingWithoutTxHashes(receipts)) return;

        ReceiptRecoveryBlock? recoveryBlock = blockStore.GetReceiptRecoveryBlock(rewrite.Number, rewrite.BlockHash);
        if (recoveryBlock is null) return;

        ReceiptRecoveryBlock block = recoveryBlock.Value;
        byte[]? buffer = null;
        try
        {
            int txHashesLength = block.TransactionCount * Hash256.Size;
            int migratedLength = ReceiptArrayStorageDecoder.GetLengthWithTxHashes(receipts.Length, txHashesLength);
            buffer = ArrayPool<byte>.Shared.Rent(migratedLength);
            Span<byte> migrated = buffer.AsSpan(0, migratedLength);
            Span<byte> txHashes = ReceiptArrayStorageDecoder.AddTxHashes(receipts, txHashesLength, migrated);
            for (int i = 0; i < block.TransactionCount; i++)
            {
                block.GetNextTransactionValueHash().Bytes.CopyTo(txHashes[(i * Hash256.Size)..]);
            }

            _receipts.PutSpan(rewrite.Key, migrated);
            rewrite.Added = migratedLength - receipts.Length;
            _uncompactedBytes += migratedLength;
        }
        finally
        {
            if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
            block.Dispose();
        }
    }

    private readonly ref struct BlockRewrite(ReceiptTxHashesMigration migration, ulong number, Hash256 blockHash, ReadOnlySpan<byte> key, ref int added)
    {
        public readonly ReceiptTxHashesMigration Migration = migration;
        public readonly ulong Number = number;
        public readonly Hash256 BlockHash = blockHash;
        public readonly ReadOnlySpan<byte> Key = key;
        public readonly ref int Added = ref added;
    }

    private async Task WaitWhileProcessing(CancellationToken cancellationToken)
    {
        while (!blockProcessingQueue.IsEmpty || blockProcessingQueue.IsProcessingBlocks(1))
        {
            await Task.Delay(ProcessingPause, cancellationToken);
        }
    }

    private ulong? ReadNextBlock()
    {
        byte[]? value = _metadata.Get(NextBlockKey.Bytes);
        return value is null ? null : value.AsSpan().ToULongFromBigEndianByteArrayWithoutLeadingZeros();
    }

    private void WriteNextBlock(ulong next) =>
        _metadata.PutSpan(NextBlockKey.Bytes, next.ToBigEndianSpanWithoutLeadingZeros(out _));
}
