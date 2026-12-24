// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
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
using Nethermind.EraE.Config;
using EraImportException = Nethermind.Era1.EraImportException;
using KnownHeaders = Nethermind.Era1.KnownHeaders;
using EraVerificationException = Nethermind.Era1.Exceptions.EraVerificationException;
using Nethermind.EraE.Export;
using Nethermind.EraE.Store;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.EraE.Import;

public sealed class EraImporter(
    IFileSystem fileSystem,
    IBlockTree blockTree,
    IReceiptStorage receiptStorage,
    IBlockValidator blockValidator,
    ILogManager logManager,
    IEraEConfig eraConfig,
    ISyncConfig syncConfig,
    IEraStoreFactory eraStoreFactory,
    [KeyFilter(DbNames.Blocks)] ITunableDb blocksDb,
    [KeyFilter(DbNames.Receipts)] ITunableDb receiptsDb)
    : IEraImporter
{
    private readonly ILogger _logger = logManager.GetClassLogger<EraImporter>();
    private readonly ulong _maxEraSize = eraConfig.MaxEraSize;

    public async Task Import(string src, ulong from, ulong to, string? accumulatorFile, CancellationToken cancellation = default)
    {
        if (!fileSystem.Directory.Exists(src))
        {
            if (string.IsNullOrEmpty(eraConfig.RemoteBaseUrl))
                throw new ArgumentException($"Import source directory does not exist: {src}");
            fileSystem.Directory.CreateDirectory(src);
        }
        if (accumulatorFile != null && !fileSystem.File.Exists(accumulatorFile))
            throw new ArgumentException($"Accumulator file {accumulatorFile} does not exist.");

        Dictionary<long, ValueHash256>? trustedAccumulators = null;
        if (accumulatorFile != null)
        {
            trustedAccumulators = [];
            foreach (string line in await fileSystem.File.ReadAllLinesAsync(accumulatorFile, cancellation))
            {
                (long epoch, ValueHash256 accumulator) = EraPathUtils.ParseChecksumEntry(line);
                if (!trustedAccumulators.TryAdd(epoch, accumulator) && trustedAccumulators[epoch] != accumulator)
                    throw new ArgumentException($"Accumulator file {accumulatorFile} pins epoch {epoch} to more than one root.");
            }
        }

        using IEraStore eraStore = eraStoreFactory.Create(src, trustedAccumulators);

        (ulong firstBlockInStore, ulong lastBlockInStore) = eraStore.BlockRange;
        if (to is 0 or ulong.MaxValue)
            to = eraStore.NextEraStart(lastBlockInStore) - 1;
        else if (to > lastBlockInStore)
            throw new EraImportException($"Store highest block {lastBlockInStore} is lower than requested end {to}.");

        if (from == 0)
            from = firstBlockInStore;
        else if (from < firstBlockInStore)
            throw new EraImportException($"Store first block {firstBlockInStore} is higher than requested start {from}.");
        if (from > to)
            throw new ArgumentException($"Start block ({from}) must not be after end block ({to}).");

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

    private async Task ImportInternal(ulong from, ulong to, IEraStore eraStore, CancellationToken cancellation)
    {
        if (_logger.IsInfo) _logger.Info($"Starting EraE import from {from} to {to}");

        using ProgressReporter progress = new("EraE import", logManager, to - from + 1);
        ulong blocksProcessed = 0;

        ulong resumeBatchSize = eraConfig.ImportBlocksBufferSize > 1024UL
            ? eraConfig.ImportBlocksBufferSize - 1024UL
            : eraConfig.ImportBlocksBufferSize / 2;
        using BlockTreeSuggestPacer pacer = new(blockTree, eraConfig.ImportBlocksBufferSize, resumeBatchSize);
        ulong blockNumber = from;

        ulong suggestFromBlock = (blockTree.Head?.Number ?? 0UL) + 1;
        if (syncConfig.FastSync && suggestFromBlock == 1)
            suggestFromBlock = ulong.MaxValue;

        await KnownHeaders.EnsureHeaderlessHeightsLinkToKnownHeaders(blockTree, from, to,
            async number =>
            {
                (Block? block, ArrayPoolList<byte>? body, TxReceipt[]? _, UInt256? _) = await eraStore.FindEncodedBlockAndReceipts(number, cancellation: cancellation);
                body?.Dispose();
                return block;
            },
            cancellation);

        // Align to era boundary for parallel section
        ulong nextEraStart = eraStore.NextEraStart(blockNumber);
        if (nextEraStart <= to)
        {
            for (; blockNumber < nextEraStart; blockNumber++)
                await ImportBlock(blockNumber);
        }

        // Parallel historical import (blocks without state)
        ulong partitionSize = _maxEraSize;
        if (blockNumber + partitionSize < suggestFromBlock)
        {
            ulong firstPartitionStart = blockNumber;
            ulong partitionLimit = Math.Min(suggestFromBlock, to);
            ulong partitionCount = partitionLimit > blockNumber ? (partitionLimit - blockNumber - 1) / partitionSize : 0;
            blockNumber += partitionCount * partitionSize;
            ulong nextPartition = 0;

            int concurrency = eraConfig.Concurrency == 0 ? Environment.ProcessorCount : eraConfig.Concurrency;
            Task[] workers = new Task[concurrency];
            for (int i = 0; i < concurrency; i++)
            {
                workers[i] = Task.Run(async () =>
                {
                    ulong partition;
                    while ((partition = Interlocked.Increment(ref nextPartition) - 1) < partitionCount)
                    {
                        ulong partStart = firstPartitionStart + partition * partitionSize;
                        for (ulong j = 0; j < partitionSize; j++)
                        {
                            await ImportBlock(partStart + j);
                        }
                    }
                }, cancellation);
            }

            await Task.WhenAll(workers);
            RecordMissingTotalDifficulties(firstPartitionStart, blockNumber, cancellation);
        }

        // Sequential near-head import
        for (; blockNumber <= to; blockNumber++)
            await ImportBlock(blockNumber);

        if (_logger.IsInfo) _logger.Info($"Finished EraE import from {from} to {to}");

        async Task ImportBlock(ulong number)
        {
            if (_logger.IsTrace) _logger.Trace($"Importing EraE block {number}");
            cancellation.ThrowIfCancellationRequested();

            (Block? block, ArrayPoolList<byte>? body, TxReceipt[]? receipts, UInt256? _) = await eraStore.FindEncodedBlockAndReceipts(number, cancellation: cancellation);
            using ArrayPoolList<byte>? _ = body;

            if (block is null)
                throw new EraImportException($"Block {number} not found in archive.");
            if (receipts is null)
                throw new EraImportException($"Receipts for block {number} not found in archive.");
            if (block.Number != number)
                throw new EraImportException($"Unexpected block number {block.Number}, expected {number}.");
            if (block.IsGenesis)
                return;
            if (block.IsBodyMissing)
                throw new EraImportException($"Block {number} body is missing — archive may be corrupted.");

            KnownHeaders.EnsureMatch(blockTree, block);

            if (suggestFromBlock <= block.Number)
            {
                await pacer.WaitForQueue(block.Number, cancellation);
                await SuggestAndProcessBlock(block);
                blockTree.ForkChoiceUpdated(block.Hash, blockTree.SafeHash);
            }
            else
            {
                InsertBlockAndReceipts(block, body!.AsSpan(), receipts, to);
            }

            progress.Update(Interlocked.Increment(ref blocksProcessed));
        }
    }

    /// <param name="body">The encoded body of <paramref name="block"/>, stored as it is.</param>
    /// <remarks>
    /// The total difficulty comes from the known headers and stays unrecorded when they do not give it. The archive's own value
    /// is not used: the public mainnet archive stores wrong ones from epoch 591 to the merge.
    /// </remarks>
    private void InsertBlockAndReceipts(Block block, ReadOnlySpan<byte> body, TxReceipt[] receipts, ulong lastBlockNumber)
    {
        if (blockTree.FindBlock(block.Number) is null)
        {
            AddBlockResult result = blockTree.Insert(block.Header, body, BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks, bodiesWriteFlags: WriteFlags.DisableWAL);
            if (result == AddBlockResult.Added)
                blockTree.Insert(block.Header, blockTree.GetTotalDifficulty(block.Header), BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded);
            else if (result != AddBlockResult.AlreadyKnown)
                if (_logger.IsWarn) _logger.Warn($"Unexpected block tree insert result {result} for block {block.Number}.");
        }
        else if (!block.Header.IsPostMerge)
        {
            // The body can be known without a total difficulty, e.g. when snap sync downloaded it.
            RecordTotalDifficultyIfMissing(block.Header);
        }
        if (!receiptStorage.HasBlock(block.Number, block.Hash!))
            receiptStorage.Insert(block, receipts, true, writeFlags: WriteFlags.DisableWAL, lastBlockNumber: lastBlockNumber);
    }

    /// <summary>
    /// Records the total difficulty of the pre-merge blocks that the parallel import inserted before their parent.
    /// </summary>
    private void RecordMissingTotalDifficulties(ulong from, ulong end, CancellationToken cancellation)
    {
        if (_logger.IsInfo) _logger.Info($"Recording missing total difficulties of blocks {from} to {end - 1}");

        for (ulong number = Math.Max(from, 1UL); number < end; number++)
        {
            cancellation.ThrowIfCancellationRequested();

            if (blockTree.FindHeader(number, BlockTreeLookupOptions.TotalDifficultyNotNeeded) is not { Difficulty.IsZero: false } header)
                return;
            RecordTotalDifficultyIfMissing(header);
        }
    }

    private void RecordTotalDifficultyIfMissing(BlockHeader header)
    {
        if (blockTree.GetInfo(header.Number, header.Hash!).Info?.TotalDifficulty is not { IsZero: false }
            && blockTree.GetTotalDifficulty(header) is { } totalDifficulty)
        {
            AddBlockResult result = blockTree.Insert(header, totalDifficulty);
            if (result != AddBlockResult.Added)
                if (_logger.IsWarn) _logger.Warn($"Unexpected block tree insert result {result} for the total difficulty of block {header.Number}.");
        }
    }

    private async Task SuggestAndProcessBlock(Block block)
    {
        const string unknownParentError = "Unknown parent for block in EraE archive.";

        // Processing recomputes only the execution results, so the parent-relative header rules and the body
        // roots are checked here, as they are for every other block handed to the processor.
        BlockHeader parent = blockTree.FindParentHeader(block.Header, BlockTreeLookupOptions.None)
            ?? throw new EraImportException(unknownParentError);

        if (!blockValidator.ValidateSuggestedBlock(block, parent, out string? error))
            throw new EraVerificationException($"Block validation failed: {error}");

        AddBlockResult addResult = await blockTree.SuggestBlockAsync(block, BlockTreeSuggestOptions.ShouldProcess);
        switch (addResult)
        {
            case AddBlockResult.AlreadyKnown:
                return;
            case AddBlockResult.CannotAccept:
                throw new EraImportException("Block rejected from EraE archive.");
            case AddBlockResult.UnknownParent:
                throw new EraImportException(unknownParentError);
            case AddBlockResult.InvalidBlock:
                throw new EraImportException("Invalid block in EraE archive.");
            case AddBlockResult.Added:
                break;
            default:
                throw new NotSupportedException($"Unexpected {nameof(AddBlockResult)}: {addResult}");
        }
    }
}
