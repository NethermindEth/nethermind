// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Db.LogIndex;
using Nethermind.Facade.Eth;
using Nethermind.History;
using Nethermind.Logging;
using Autofac.Features.AttributeFilters;

namespace Nethermind.Facade.Find;

/// <summary>
/// Extended <see cref="LogFinder"/> that adds log index support for faster eth_getLogs queries.
/// When the log index is available and applicable, it uses the index to identify relevant blocks
/// before fetching logs from those specific blocks.
/// </summary>
public class IndexedLogFinder(
    IBlockFinder blockFinder,
    [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
    IReceiptStorage receiptStorage,
    ILogManager logManager,
    IReceiptsRecovery receiptsRecovery,
    ISpecProvider specProvider,
    ILogIndexStorage logIndexStorage,
    int minBlocksToUseIndex = 32,
    IReceiptConfig? receiptConfig = null,
    IPrunedLogsRetention? prunedLogsRetention = null,
    IHistoryPruner? historyPruner = null,
    IBlockTimestampMsProvider? blockTimestampMsProvider = null)
    : LogFinder(blockFinder, receiptFinder, receiptStorage, logManager, receiptsRecovery, specProvider, receiptConfig, prunedLogsRetention, blockTimestampMsProvider)
{
    private readonly ILogIndexStorage _logIndexStorage = logIndexStorage ?? throw new ArgumentNullException(nameof(logIndexStorage));
    // CS9107: a primary-ctor parameter that also flows to the base ctor cannot be used in a method body.
    private readonly IBlockFinder _blockFinder = blockFinder;

    public override IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
    {
        // The index reads blocks by number, so it would answer for the canonical block in place of an unprocessed end.
        if (fromBlock.Number < toBlock.Number)
        {
            ThrowIfNotProcessed(fromBlock);
            ThrowIfNotProcessed(toBlock);
        }

        return GetLogIndexRange(filter, fromBlock, toBlock) is not { } indexRange
            ? base.FindLogs(filter, fromBlock, toBlock, cancellationToken)
            : new FoundLogs(
                FindIndexedLogs<BlockFilterLogs, FilterLog>(filter, fromBlock, toBlock, indexRange, cancellationToken),
                FindIndexedLogs<BlockSerializedLogs, SerializedLogs>(filter, fromBlock, toBlock, indexRange, cancellationToken));
    }

    private IEnumerable<TLog> FindIndexedLogs<TBlockLogs, TLog>(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, (int from, int to) indexRange, CancellationToken cancellationToken)
        where TBlockLogs : struct, IBlockLogs<TBlockLogs, TLog>
    {
        if ((ulong)indexRange.from > fromBlock.Number && FindHeaderOrLogError((ulong)(indexRange.from - 1), cancellationToken) is { } beforeIndex)
        {
            foreach (TLog log in TBlockLogs.From(base.FindLogs(filter, fromBlock, beforeIndex, cancellationToken)))
                yield return log;
        }

        cancellationToken.ThrowIfCancellationRequested();

        IEnumerable<ulong> indexBlockNumbers = _logIndexStorage
            .EnumerateBlockNumbersFor(filter, (ulong)indexRange.from, (ulong)indexRange.to)
            .Select(static n => (ulong)n);

        foreach (TLog log in FilterLogsInBlocksParallel<TBlockLogs, TLog>(filter, indexBlockNumbers, cancellationToken: cancellationToken))
        {
            yield return log;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if ((ulong)indexRange.to < toBlock.Number && FindHeaderOrLogError((ulong)(indexRange.to + 1), cancellationToken) is { } afterIndex)
        {
            foreach (TLog log in TBlockLogs.From(base.FindLogs(filter, afterIndex, toBlock, cancellationToken)))
                yield return log;
        }
    }

    private (int from, int to)? GetLogIndexRange(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock)
    {
        if (!filter.UseIndex || filter.AcceptsAnyBlock)
            return null;

        // The log index maps canonical block numbers; a single-block hash filter must use the requested block.
        if (filter.IsBlockHashFilter)
            return null;

        if (_logIndexStorage.MinBlockNumber is not { } indexFrom || _logIndexStorage.MaxBlockNumber is not { } indexTo)
            return null;

        // Rejected eagerly once the index is in play: the endpoint probe only sees the two endpoint headers,
        // so it cannot notice reclaimed receipts in the interior. Keyed on the reclaim cursor, not the
        // published boundary - the boundary jumps ahead of the physical reclaim by design, and everything
        // between the two is declared absent but still readable, so refusing it would fail closed over data
        // that is on disk for the months the reclaim takes. Genesis carries no receipts on any chain, so a
        // query confined to it (or reaching below on a never-pruned node) has nothing to lose. A topic-only
        // filter is held to this too - retention can never vouch for it, and a sliced index holds fabricated
        // empties below the reclaimed line, so answering it from the index would be silently short.
        ulong lowestStored = historyPruner?.OldestUnreclaimedBlockNumber ?? _blockFinder.GetLowestBlock();
        bool uncoveredBelowBoundary = fromBlock.Number < lowestStored
            && !RetainsLogsForFilter(filter, fromBlock.Number, toBlock.Number);
        if (uncoveredBelowBoundary && fromBlock.Number <= toBlock.Number && toBlock.Number != 0 && (fromBlock.Number != 0 || lowestStored != 1))
        {
            throw new ResourceNotFoundException($"Receipt not available for From block {fromBlock.Number}.");
        }

        (int from, int to) range = (
            Math.Max((int)fromBlock.Number, indexFrom),
            Math.Min((int)toBlock.Number, indexTo)
        );

        // Only the genesis carve-out reaches here uncovered; lift block 0 out of the index range.
        if (uncoveredBelowBoundary && range.from == 0)
            range.from = 1;

        if (range.from > range.to)
            return null;

        if (range.to - range.from + 1 < minBlocksToUseIndex)
            return null;

        return range;
    }
}
