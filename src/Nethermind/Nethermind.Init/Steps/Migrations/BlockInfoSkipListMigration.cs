// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.SkipList;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.Init.Steps.Migrations;

/// <summary>Builds the skip list entries of the main chain once, as after an upgrade.</summary>
/// <remarks>
/// <para>
/// The entries are built in the background. Meanwhile a lookup on a database written by an earlier version finds the
/// total difficulty that version stored, and otherwise builds the entries it needs. A marker is stored once every
/// entry is built, so an interrupted build starts again on the next run.
/// </para>
/// <para>
/// The chain is split into chunks of <see cref="ChunkLength"/> blocks, built in parallel. A chunk builds every entry
/// whose skip ancestor is in it or just below it, which leaves only its last block when that block's skip ancestor is
/// further down. Those are built last, in ascending order, from the entries the chunks stored.
/// </para>
/// </remarks>
public sealed class BlockInfoSkipListMigration(
    [KeyFilter(DbNames.BlockInfoSkipList)] IDb db,
    IBlockTree blockTree,
    IHeaderStore headerStore,
    IBlockInfoSkipList blockInfoSkipList,
    ILogManager logManager) : IDatabaseMigration, IAsyncDisposable
{
    private const ulong ChunkLength = 4096;

    /// <summary>The key of the marker stored once every entry is built; entry keys are 40 bytes long, so it cannot collide.</summary>
    internal static readonly Hash256 GeneratedKey = Keccak.Compute("BlockInfoSkipListGenerated");

    private readonly ILogger _logger = logManager.GetClassLogger<BlockInfoSkipListMigration>();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _linked;
    private Task _build = Task.CompletedTask;
    private int _disposed;

    internal Task Completion => _build;

    /// <summary>Starts the build in the background, so that node initialization does not wait for it.</summary>
    public Task Run(CancellationToken cancellationToken)
    {
        if (blockTree.Head is { } head && db.Get(GeneratedKey.Bytes) is null)
        {
            _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            CancellationToken token = _linked.Token;
            _build = Task.Run(() => Build(head.Number, token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    private void Build(ulong headNumber, CancellationToken cancellationToken)
    {
        try
        {
            // Headers sync leaves no headers below the lowest one it inserted.
            ulong firstNumber = Math.Max(1, blockTree.LowestInsertedHeader?.Number ?? 1);
            if (headNumber < firstNumber) return;

            if (_logger.IsInfo) _logger.Info($"Generating the block info skip list, blocks {firstNumber} to {headNumber}.");
            using (ProgressReporter progress = new("Generating block info skip list", logManager, headNumber - firstNumber + 1))
            {
                ulong builtBlocks = 0;
                ulong firstChunk = (firstNumber - 1) / ChunkLength;
                int chunkCount = (int)((headNumber - 1) / ChunkLength - firstChunk + 1);
                ParallelOptions options = new() { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Environment.ProcessorCount };

                // Hands out the chunks one at a time in ascending order, so the build advances roughly from the first block
                // to the head rather than from as many points as there are threads.
                Parallel.ForEach(Partitioner.Create(Enumerable.Range(0, chunkCount), EnumerablePartitionerOptions.NoBuffering), options, offset =>
                {
                    ulong chunk = firstChunk + (ulong)offset;
                    ulong start = Math.Max(firstNumber, chunk * ChunkLength + 1);
                    ulong end = Math.Min(headNumber, (chunk + 1) * ChunkLength);
                    BuildChunk(start, end);
                    progress.Update(Interlocked.Add(ref builtBlocks, end - start + 1));
                });
            }

            // Connects the chunks: an entry whose skip length is above ChunkLength spans more than its chunk, so the
            // chunks left it. Only a chunk's last block has one, and its entry sums the entries the chunks stored. That is
            // about 3,200 entries for 26 million blocks, so a single thread at 10k IOPS on an NVMe SSD takes about a second.
            using (ProgressReporter progress = new("Connecting block info skip list", logManager, headNumber / ChunkLength))
            {
                for (ulong number = ChunkLength; number <= headNumber; number += ChunkLength)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (number - BlockInfoSkipList.GetSkipNumber(number) > ChunkLength && FindHeader(number) is { } header)
                    {
                        blockInfoSkipList.BuildEntry(header);
                    }

                    progress.Update(number / ChunkLength);
                }
            }

            // The entries are written without the WAL, so they are flushed first: a crash must not keep the marker and lose them.
            db.Flush();
            db.Set(GeneratedKey.Bytes, [1]);
            if (_logger.IsInfo) _logger.Info("Generated the block info skip list.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Generating the block info skip list failed; lookups build the remaining entries when they need them.", e);
        }
    }

    /// <summary>Builds the entries of the main chain blocks <paramref name="start"/> to <paramref name="end"/>.</summary>
    private void BuildChunk(ulong start, ulong end)
    {
        if (FindHeader(end)?.Hash is not { } endHash) return;

        // The headers are read in one pass and walked back from the chunk's last block through parent hashes, so they
        // form a chain even if the main chain changes meanwhile. The walk stops at a missing header, dropping the ones
        // below it: the skip list need not be complete, so their entries are left to a lookup that needs them.
        using IOwnedReadOnlyList<BlockHeader> headers = headerStore.FindReversedHeaders(end, endHash, (int)(end - start + 1));
        blockInfoSkipList.BuildPartialEntries(headers);
    }

    private BlockHeader? FindHeader(ulong number) => blockTree.FindHeader(number, BlockTreeLookupOptions.None);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        await _stop.CancelAsync();
        await _build;
        _linked?.Dispose();
        _stop.Dispose();
    }
}
