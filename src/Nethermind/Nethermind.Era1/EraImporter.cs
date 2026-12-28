// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Era1.Exceptions;
using Nethermind.Int256;
using Nethermind.Logging;


namespace Nethermind.Era1;

public class EraImporter(
    IFileSystem fileSystem,
    IBlockTree blockTree,
    IReceiptStorage receiptStorage,
    IBlockValidator blockValidator,
    ILogManager logManager,
    IEraConfig eraConfig,
    ISyncConfig syncConfig,
    IEraStoreFactory eraStoreFactory,
    [KeyFilter(DbNames.Blocks)] ITunableDb blocksDb,
    [KeyFilter(DbNames.Receipts)] ITunableDb receiptsDb)
    : IEraImporter
{

    private readonly ILogger _logger = logManager.GetClassLogger<EraImporter>();
    private readonly ulong _maxEra1Size = eraConfig.MaxEra1Size;
    private BlockTreeSuggestPacer? _currentPacer;

    /// <summary>
    /// Snapshot of the pacer used by the current import run. <see cref="BlockTreeSuggestPacer.WaitForPausedAsync"/>
    /// lets callers (notably tests) wait deterministically for the importer to back off when its suggest queue
    /// outruns the chain head, instead of relying on real-time delays.
    /// </summary>
    public BlockTreeSuggestPacer? CurrentPacer => Volatile.Read(ref _currentPacer);

    public async Task Import(string src, ulong from, ulong to, string? accumulatorFile, CancellationToken cancellation = default)
    {
        if (!fileSystem.Directory.Exists(src))
            throw new ArgumentException($"Import directory {src} does not exist");
        if (accumulatorFile != null && !fileSystem.File.Exists(accumulatorFile))
            throw new ArgumentException($"Accumulator file {accumulatorFile} not exist");

        HashSet<ValueHash256>? trustedAccumulators = null;
        if (accumulatorFile != null)
        {
            trustedAccumulators = (await fileSystem.File.ReadAllLinesAsync(accumulatorFile, cancellation)).Select(EraPathUtils.ExtractHashFromAccumulatorAndCheckSumEntry).ToHashSet();
        }

        using IEraStore eraStore = eraStoreFactory.Create(src, trustedAccumulators);

        ulong lastBlockInStore = eraStore.LastBlock;
        if (to == 0) to = ulong.MaxValue;
        if (to != ulong.MaxValue && lastBlockInStore < to)
        {
            throw new EraImportException($"The directory given for import '{src}' have highest block number {lastBlockInStore} which is lower then last requested block {to}.");
        }
        if (to == ulong.MaxValue)
        {
            to = lastBlockInStore;
        }

        ulong firstBlockInStore = eraStore.FirstBlock;
        if (from == 0 && firstBlockInStore != 0)
        {
            from = firstBlockInStore;
        }
        else if (from < firstBlockInStore)
        {
            throw new EraImportException($"The directory given for import '{src}' have lowest block number {firstBlockInStore} which is lower then first requested block {from}.");
        }
        if (from > to && to != 0)
            throw new ArgumentException($"Start block ({from}) must not be after end block ({to})");

        ulong headp1 = (blockTree.Head?.Number ?? 0UL) + 1UL;
        if (from > headp1)
        {
            throw new ArgumentException($"Start block ({from}) must not be after block after head ({headp1})");
        }

        receiptsDb.Tune(ITunableDb.TuneType.HeavyWrite);
        blocksDb.Tune(ITunableDb.TuneType.HeavyWrite);

        try
        {
            await ImportInternal(from, to, eraStore, cancellation);
        }
        finally
        {
            receiptsDb.Tune(ITunableDb.TuneType.Default);
            blocksDb.Tune(ITunableDb.TuneType.Default);
        }
    }

    private async Task ImportInternal(
        ulong from,
        ulong to,
        IEraStore eraStore,
        CancellationToken cancellation)
    {
        if (_logger.IsInfo) _logger.Info($"Starting history import from {from} to {to}");

        using IEraStore _ = eraStore;

        using ProgressReporter progress = new("Era import", logManager, to - from + 1);
        ulong blocksProcessed = 0;
        bool totalDifficultyMismatchReported = false;

        ulong resumeBatchSize = eraConfig.ImportBlocksBufferSize > 1024UL
            ? eraConfig.ImportBlocksBufferSize - 1024UL
            : eraConfig.ImportBlocksBufferSize / 2;
        using BlockTreeSuggestPacer pacer = new(blockTree, eraConfig.ImportBlocksBufferSize, resumeBatchSize);
        Volatile.Write(ref _currentPacer, pacer);
        ulong blockNumber = from;

        ulong suggestFromBlock = (blockTree.Head?.Number ?? 0UL) + 1UL;
        if (syncConfig.FastSync && suggestFromBlock == 1UL)
        {
            // Its syncing right now. So no state.
            suggestFromBlock = ulong.MaxValue;
        }

        await KnownHeaders.EnsureHeaderlessHeightsLinkToKnownHeaders(blockTree, from, to,
            async number =>
            {
                (Block? block, ArrayPoolList<byte>? body, TxReceipt[]? _, UInt256? _) = await eraStore.FindEncodedBlockAndReceipts(number, cancellation: cancellation);
                body?.Dispose();
                return block;
            },
            cancellation);

        // I wish I could say that EraStore can be run used in parallel in any way you like but I could not make it so.
        // This makes the `blockNumber` aligned to era file boundary so that when running parallel, each thread does not
        // work on the same era file as other thread.
        ulong nextEraStart = eraStore.NextEraStart(blockNumber);
        if (nextEraStart <= to)
        {
            for (; blockNumber < nextEraStart; blockNumber++)
            {
                await ImportBlock(blockNumber);
            }
        }

        // Earlier part can be parallelized
        ulong partitionSize = _maxEra1Size;
        if (blockNumber + partitionSize < suggestFromBlock)
        {
            ulong firstPartitionStart = blockNumber;
            ulong partitionLimit = Math.Min(suggestFromBlock, to);
            ulong partitionCount = partitionLimit > blockNumber ? (partitionLimit - blockNumber - 1) / partitionSize : 0;
            blockNumber += partitionCount * partitionSize;
            ulong nextPartition = 0;

            Task[] importTasks = Enumerable.Range(0, (eraConfig.Concurrency == 0 ? Environment.ProcessorCount : eraConfig.Concurrency)).Select((_) =>
            {
                return Task.Run(async () =>
                {
                    ulong partition;
                    while ((partition = Interlocked.Increment(ref nextPartition) - 1) < partitionCount)
                    {
                        ulong partitionStartBlock = firstPartitionStart + partition * partitionSize;
                        for (ulong i = 0; i < partitionSize; i++)
                        {
                            await ImportBlock(i + partitionStartBlock);
                        }
                    }
                });
            }).ToArray();

            await Task.WhenAll(importTasks);
        }

        for (; blockNumber <= to; blockNumber++)
        {
            await ImportBlock(blockNumber);
        }

        if (_logger.IsInfo) _logger.Info($"Finished history import from {from} to {to}");

        async Task ImportBlock(ulong blockNumber)
        {
            if (_logger.IsTrace) _logger.Trace($"Importing block {blockNumber}");
            cancellation.ThrowIfCancellationRequested();

            (Block? block, ArrayPoolList<byte>? body, TxReceipt[]? receipt, UInt256? totalDifficulty) = await eraStore.FindEncodedBlockAndReceipts(blockNumber, cancellation: cancellation);
            using ArrayPoolList<byte>? _ = body;

            if (block is null)
            {
                throw new EraImportException($"Unable to find block info for block {blockNumber}");
            }
            if (receipt is null)
            {
                throw new EraImportException($"Unable to find receipt for block {blockNumber}");
            }
            if (block.Number != blockNumber)
            {
                throw new EraImportException($"Unexpected block number. Expected {blockNumber}. Got {block.Number}");
            }

            if (block.IsGenesis)
            {
                return;
            }

            if (block.IsBodyMissing)
            {
                throw new EraImportException($"Unexpected block without a body found for block number {blockNumber}. Archive might be corrupted.");
            }

            KnownHeaders.EnsureMatch(blockTree, block);

            if (totalDifficulty is not null
                && blockTree.GetTotalDifficulty(block.Header) is { } knownTotalDifficulty
                && knownTotalDifficulty != totalDifficulty
                && !Interlocked.Exchange(ref totalDifficultyMismatchReported, true))
            {
                if (_logger.IsWarn) _logger.Warn($"The total difficulty {totalDifficulty} of block {block.Number} in archive differs from the known one {knownTotalDifficulty}, which is kept. Further differences are not reported.");
            }

            if (suggestFromBlock <= block.Number)
            {
                await pacer.WaitForQueue(block.Number, cancellation);
                await SuggestAndProcessBlock(block);
                blockTree.ForkChoiceUpdated(block.Hash, blockTree.SafeHash);
            }
            else
                InsertBlockAndReceipts(block, body!.AsSpan(), receipt, totalDifficulty, to);

            progress.Update(Interlocked.Increment(ref blocksProcessed));
        }
    }

    /// <param name="body">The encoded body of <paramref name="b"/>, stored as it is.</param>
    /// <param name="totalDifficulty">The total difficulty the archive records for <paramref name="b"/>, used only when the node cannot tell it from its own headers.</param>
    private void InsertBlockAndReceipts(Block b, ReadOnlySpan<byte> body, TxReceipt[] r, UInt256? totalDifficulty, ulong lastBlockNumber)
    {
        if (blockTree.FindBlock(b.Number) is null
            && blockTree.Insert(b.Header, body, BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks, bodiesWriteFlags: WriteFlags.DisableWAL) == AddBlockResult.Added)
            blockTree.Insert(b.Header, blockTree.GetTotalDifficulty(b.Header) ?? totalDifficulty, BlockTreeInsertHeaderOptions.None);
        if (!receiptStorage.HasBlock(b.Number, b.Hash!))
            receiptStorage.Insert(b, r, true, writeFlags: WriteFlags.DisableWAL, lastBlockNumber: lastBlockNumber);
    }

    private async Task SuggestAndProcessBlock(Block block)
    {
        const string unknownParentError = "Unknown parent for block in Era1 archive";

        // Processing recomputes only the execution results, so the parent-relative header rules and the body
        // roots are checked here, as they are for every other block handed to the processor.
        BlockHeader parent = blockTree.FindParentHeader(block.Header, BlockTreeLookupOptions.None)
            ?? throw new EraImportException(unknownParentError);

        if (!blockValidator.ValidateSuggestedBlock(block, parent, out string? error))
        {
            throw new EraVerificationException($"Block validation failed: {error}");
        }

        AddBlockResult addResult = await blockTree.SuggestBlockAsync(block, BlockTreeSuggestOptions.ShouldProcess);
        switch (addResult)
        {
            case AddBlockResult.AlreadyKnown:
                return;
            case AddBlockResult.CannotAccept:
                throw new EraImportException("Rejected block in Era1 archive");
            case AddBlockResult.UnknownParent:
                throw new EraImportException(unknownParentError);
            case AddBlockResult.InvalidBlock:
                throw new EraImportException("Invalid block in Era1 archive");
            case AddBlockResult.Added:
                // Hmm... this is weird. Could be beacon body. In any the head should be before this block
                // so it should get to this block eventually.
                break;
            default:
                throw new NotSupportedException($"Not supported value of {nameof(AddBlockResult)} = {addResult}");
        }
    }
}
