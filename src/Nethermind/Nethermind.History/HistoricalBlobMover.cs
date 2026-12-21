// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Repositories;

namespace Nethermind.History;

/// <summary>
/// Moves the canonical blocks, receipts and block access lists at or below the sync pivot from their databases to the
/// historical stores, at startup and whenever the pivot changes.
/// </summary>
/// <remarks>
/// <para>
/// An entry is read under the lock of its era file, and the data stores delete from the database before the files, so an
/// entry pruned meanwhile does not come back. It leaves the database only after the files are flushed. A pass keeps no
/// cursor: what it moved is gone from the database, so the next one starts at the first entry that remains.
/// </para>
/// <para>
/// The entries of other blocks at a moved height are deleted. A height without a canonical block, or whose canonical entry
/// is not found, stays as it is.
/// </para>
/// </remarks>
public sealed class HistoricalBlobMover(
    ISyncPivotStore syncPivotStore,
    IHistoryPruner historyPruner,
    IChainLevelInfoRepository chainLevels,
    [KeyFilter(DbNames.Blocks)] IDb blocksDb,
    IColumnsDb<ReceiptsColumns> receiptsDb,
    [KeyFilter(DbNames.BlockAccessLists)] IDb balDb,
    [KeyFilter(DbNames.Blocks)] IHistoricalBlobStore historicalBlocks,
    [KeyFilter(DbNames.Receipts)] IHistoricalBlobStore historicalReceipts,
    [KeyFilter(DbNames.BlockAccessLists)] IHistoricalBlobStore historicalBals,
    ILogManager logManager) : IAsyncDisposable
{
    private const int KeyLength = sizeof(ulong) + Hash256.Size;
    private const int MaxChunkEntries = 256;
    private const long MaxChunkBytes = 32 * 1024 * 1024;
    private const ulong ReclaimInterval = 8192;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);

    private readonly ILogger _logger = logManager.GetClassLogger<HistoricalBlobMover>();
    // What the pruner is about to delete is not moved.
    private readonly MovedData[] _movedData =
    [
        new("blocks", blocksDb, historicalBlocks, () => historyPruner.CutoffBlockNumber),
        new("receipts", receiptsDb.GetColumnDb(ReceiptsColumns.Blocks), historicalReceipts, () => historyPruner.CutoffBlockNumber),
        new("block access lists", balDb, historicalBals, () => historyPruner.BalCutoffBlockNumber),
    ];
    private readonly Channel<bool> _wakeUps = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private Task _moving = Task.CompletedTask;
    private int _disposed;

    /// <summary>Starts moving in the background once <paramref name="startAfter"/> completes.</summary>
    public void Start(Task startAfter)
    {
        syncPivotStore.SyncPivotChanged += OnSyncPivotChanged;
        _wakeUps.Writer.TryWrite(true);
        _moving = Task.Run(() => Run(startAfter, _stop.Token));
    }

    // Raised inside main chain updates, so it only signals.
    private void OnSyncPivotChanged(object? sender, SyncPivotChangedEventArgs e) => _wakeUps.Writer.TryWrite(true);

    private async Task Run(Task startAfter, CancellationToken cancellationToken)
    {
        try
        {
            await startAfter.WaitAsync(cancellationToken);
            while (await _wakeUps.Reader.ReadAsync(cancellationToken))
            {
                try
                {
                    MoveToPivot(cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (_logger.IsError) _logger.Error("Moving historical data to flat files failed. It stays readable, and the next sync pivot change retries.", e);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Prunes, then moves all that is at or below the sync pivot.</summary>
    public void MoveToPivot(CancellationToken cancellationToken)
    {
        if (historyPruner.CutoffBlockNumber is not null || historyPruner.BalCutoffBlockNumber is not null) historyPruner.SchedulePruneHistory();

        ulong end = syncPivotStore.SyncPivot.BlockNumber + 1;
        foreach (MovedData data in _movedData) Move(data, end, cancellationToken);
    }

    private void Move(MovedData data, ulong end, CancellationToken cancellationToken)
    {
        ulong next = data.GetCutoff() ?? 0;
        // The contiguous range whose space is not reclaimed yet. A gap ends it, as the entries in there stay.
        (ulong From, ulong To) unreclaimed = (next, next);
        long moved = 0;
        long lastLogged = Stopwatch.GetTimestamp();
        using ArrayPoolList<ulong> heights = new(MaxChunkEntries);
        while (next < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            heights.Clear();
            next = MoveChunk(data, next, end, heights, cancellationToken);
            if (heights.Count == 0) continue;

            data.Files.Flush();
            int rangeStart = 0;
            for (int i = 1; i <= heights.Count; i++)
            {
                if (i < heights.Count && heights[i] == heights[i - 1] + 1) continue;

                (ulong from, ulong to) = (heights[rangeStart], heights[i - 1] + 1);
                rangeStart = i;
                data.Database.DeleteBlockNumberRange(from, to);
                unreclaimed = (from == unreclaimed.To ? unreclaimed.From : from, to);
                if (to - unreclaimed.From < ReclaimInterval) continue;

                data.Database.ReclaimBlockNumberRange(unreclaimed.From, to);
                unreclaimed = (to, to);
            }

            moved += heights.Count;
            if (_logger.IsInfo && Stopwatch.GetElapsedTime(lastLogged) >= ProgressInterval)
            {
                lastLogged = Stopwatch.GetTimestamp();
                _logger.Info($"Moving {data.Name} to flat files: {heights[^1]} / {end - 1}");
            }
        }

        if (moved > 0 && _logger.IsInfo) _logger.Info($"Moved {data.Name} of {moved} blocks up to {end - 1} to flat files.");
    }

    /// <param name="heights">Receives the heights whose canonical entry is in the files.</param>
    /// <returns>The height to continue from, or <paramref name="end"/>.</returns>
    /// <remarks>Each chunk has its own view, since a view keeps the deleted entries of the chunks before it on disk.</remarks>
    private ulong MoveChunk(MovedData data, ulong start, ulong end, ArrayPoolList<ulong> heights, CancellationToken cancellationToken)
    {
        Span<byte> from = stackalloc byte[KeyLength];
        Span<byte> to = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(start, default, from);
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(end, default, to);
        using ISortedView view = ((ISortedKeyValueStore)data.Database).GetViewBetween(from, to);

        long bytes = 0;
        ulong? previous = null;
        while (view.MoveNext())
        {
            // The databases also hold entries under other keys, such as the bare hashes of old versions.
            if (view.CurrentKey.Length != KeyLength) continue;

            ulong height = BinaryPrimitives.ReadUInt64BigEndian(view.CurrentKey);
            if (height == previous) continue;
            if (heights.Count == MaxChunkEntries || bytes >= MaxChunkBytes) return height;

            cancellationToken.ThrowIfCancellationRequested();
            previous = height;
            if (!TryMove(data, height, out int length)) continue;

            heights.Add(height);
            bytes += length;
        }

        return end;
    }

    /// <returns>Whether the canonical entry of the height is in the files.</returns>
    private bool TryMove(MovedData data, ulong height, out int length)
    {
        length = 0;
        if (!chainLevels.TryGetMainChainBlockWithoutCaching(height, out ValueHash256 blockHash, out _)) return false;
        // Moved by a pass that stopped before it deleted the entry.
        if (data.Files.Contains(height, blockHash)) return true;

        Span<byte> key = stackalloc byte[KeyLength];
        KeyValueStoreExtensions.GetBlockNumPrefixedKey(height, blockHash, key);
        if (!data.Database.KeyExists(key)) return false;

        using IHistoricalBlobWriter writer = data.Files.BeginWrite(height);
        // Under the lock, not from the view, which still shows an entry that was pruned since.
        using MemoryManager<byte>? payload = data.Database.GetOwnedMemory(key);
        if (payload is null) return false;

        length = payload.Memory.Length;
        writer.Write(payload.GetSpan());
        writer.Commit(blockHash);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        syncPivotStore.SyncPivotChanged -= OnSyncPivotChanged;
        await _stop.CancelAsync();
        await _moving;
        _stop.Dispose();
    }

    private sealed record MovedData(string Name, IDb Database, IHistoricalBlobStore Files, Func<ulong?> GetCutoff);
}
