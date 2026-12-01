// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Collections.Pooled;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Facade.Filters
{
    /// <summary>
    /// Serves <c>eth_getFilterChanges</c> for installed filters.
    /// </summary>
    /// <remarks>
    /// Filters do not buffer results. Canonical blocks with their receipts and reorg removals (for log filters),
    /// block hashes (for block filters) and new pending transactions are each appended once to a log shared by all
    /// filters of that kind, every filter holds only a cursor into it, and its results are matched when it is polled.
    /// Memory is therefore independent of the number of filters and of how many results they match: a log keeps what
    /// the least recently polled filter has not read yet, and a filter that stops polling is removed by the
    /// <see cref="FilterStore"/> timeout. With the receipt store on, only log filters keep receipts alive; the receipts
    /// cache already holds those of recent blocks, so an idle log filter adds only the older blocks processed within that
    /// timeout. With the receipt store off, processed receipts are held until their block becomes canonical, up to
    /// <see cref="PendingReceiptBlockLimit"/> blocks, and while a log filter is installed the receipts of up to
    /// <see cref="RecentCanonicalReceiptBlockLimit"/> canonical blocks are held to report their removal.
    /// A block already reported as added is not reported again until it is removed, so moving the head back to a
    /// canonical ancestor reports only the removed blocks.
    /// Results are returned as pooled lists that the caller disposes.
    /// </remarks>
    public sealed class FilterManager
    {
        // Bound outstanding additions and the recent canonical history independently.
        private const int PendingReceiptBlockLimit = 128;
        private const int RecentCanonicalReceiptBlockLimit = 128;

        private readonly FilterEventLog<BlockEvent> _blocks;
        private readonly FilterEventLog<Hash256> _blockHashes;
        private readonly FilterEventLog<PendingTransaction> _pendingTransactions;
        private readonly UnstoredReceipts? _unstoredReceipts;

        private Hash256? _lastBlockHash;
        private Hash256? _canonicalTip;
        private Hash256? _canonicalHashTip;
        private readonly FilterStore _filterStore;
        private readonly ITxPool _txPool;
        private readonly Eip8116Schedule _eip8116;

        public FilterManager(
            FilterStore filterStore,
            IMainProcessingContext mainProcessingContext,
            ITxPool txPool,
            IReceiptMonitor receiptMonitor,
            ILogManager logManager,
            ISpecProvider specProvider,
            IBlockTree blockTree,
            IReceiptConfig receiptConfig)
        {
            _eip8116 = new Eip8116Schedule(specProvider);
            _filterStore = filterStore ?? throw new ArgumentNullException(nameof(filterStore));
            _txPool = txPool ?? throw new ArgumentNullException(nameof(txPool));
            ArgumentNullException.ThrowIfNull(receiptMonitor);
            ArgumentNullException.ThrowIfNull(logManager);
            _unstoredReceipts = receiptConfig.StoreReceipts ? null : new UnstoredReceipts();
            _blocks = new FilterEventLog<BlockEvent>(filterStore, _unstoredReceipts is { } receipts ? receipts.ClearCanonical : null);
            _blockHashes = new FilterEventLog<Hash256>(filterStore);
            _pendingTransactions = new FilterEventLog<PendingTransaction>(filterStore);
            blockTree.BlockAddedToMain += OnBlockHashAddedToMain;
            blockTree.BlockRemovedFromMain += OnBlockHashRemovedFromMain;
            if (_unstoredReceipts is null)
            {
                receiptMonitor.ReceiptsInserted += OnCanonicalReceiptsInserted;
            }
            else
            {
                blockTree.BlockAddedToMain += OnBlockAddedToMain;
                blockTree.BlockRemovedFromMain += OnBlockRemovedFromMain;
                mainProcessingContext.BranchProcessor.BlockProcessed += OnBlockProcessed;
            }
            _filterStore.FilterSaved += OnFilterSaved;
            _filterStore.FilterRemoved += OnFilterRemoved;
            txPool.NewPending += OnNewPendingTransaction;

            // After subscribing, so a filter saved meanwhile is tracked either way.
            foreach (FilterBase filter in _filterStore.GetFilters<FilterBase>())
            {
                Track(filter);
            }
        }

        private void OnFilterSaved(object? sender, FilterEventArgs e)
        {
            if (_filterStore.GetFilter<FilterBase>(e.FilterId) is { } filter)
            {
                Track(filter);
            }
        }

        private void Track(FilterBase filter)
        {
            switch (filter)
            {
                case LogFilter:
                    _blocks.Track(filter.Id);
                    break;
                case BlockFilter:
                    _blockHashes.Track(filter.Id);
                    break;
                case PendingTransactionFilter:
                    _pendingTransactions.Track(filter.Id);
                    break;
            }
        }

        private void OnFilterRemoved(object sender, FilterEventArgs e)
        {
            _blocks.Untrack(e.FilterId);
            _blockHashes.Untrack(e.FilterId);
            _pendingTransactions.Untrack(e.FilterId);
        }

        private void OnBlockProcessed(object sender, BlockProcessedEventArgs e)
        {
            if (e.TxReceipts.Length != 0)
            {
                Hash256 blockHash = e.Block.Hash ?? throw new InvalidOperationException("Cannot filter on blocks without calculated hashes");
                _unstoredReceipts!.AddPending(blockHash.ValueHash256, e.TxReceipts);
            }
        }

        private void OnBlockAddedToMain(object? sender, BlockReplacementEventArgs e)
        {
            if (e.PreviousBlock is { } previous) OnBlockRemovedFromMain(previous.Header);
            BlockHeader header = e.Block.Header;
            if (!TryMoveCanonicalTip(header, removed: false)) return;
            if (_unstoredReceipts is { } receiptCache && header.Hash is { } hash
                && receiptCache.TryTakePending(hash.ValueHash256, out TxReceipt[]? receipts))
            {
                if (_blocks.IsTracking)
                {
                    BlockEvent item = new(header.Timestamp, header.Bloom, receipts, false, _eip8116.IsEnabled(header.Number, header.Timestamp));
                    _blocks.Append(item, (Cache: receiptCache, Hash: hash.ValueHash256, Receipts: receipts),
                        static state => state.Cache.AddCanonical(state.Hash, state.Receipts));
                }
            }
            else
            {
                AppendCanonicalReceipts(header, removed: false);
            }
        }

        private void OnBlockRemovedFromMain(object? sender, BlockHeaderEventArgs e) => OnBlockRemovedFromMain(e.Header);

        private void OnBlockRemovedFromMain(BlockHeader header)
        {
            TryMoveCanonicalTip(header, removed: true);
            AppendCanonicalReceipts(header, removed: true);
        }

        private bool TryMoveCanonicalTip(BlockHeader header, bool removed)
        {
            if (removed)
            {
                _canonicalTip = header.ParentHash;
                return true;
            }

            if (header.Hash is { } hash && hash == _canonicalTip) return false;
            _canonicalTip = header.Hash;
            return true;
        }

        private void AppendCanonicalReceipts(BlockHeader header, bool removed)
        {
            if (_blocks.IsTracking && header.Hash is { } hash && _unstoredReceipts!.TryGetCanonical(hash.ValueHash256, out TxReceipt[] receipts))
            {
                PublishReceipts(header, receipts, removed);
            }
        }

        private void PublishReceipts(BlockHeader header, TxReceipt[] receipts, bool removed)
        {
            if (_blocks.IsTracking)
                OnReceiptsInserted(this, new ReceiptsEventArgs(header, receipts, removed, _eip8116.IsEnabled(header.Number, header.Timestamp)));
        }

        private void OnCanonicalReceiptsInserted(object? sender, ReceiptsEventArgs e)
        {
            if (TryMoveCanonicalTip(e.BlockHeader, e.WasRemoved)) OnReceiptsInserted(sender, e);
        }

        /// <remarks>
        /// Block filters report a block when it becomes canonical, not when it is processed, so payloads that fork
        /// choice never selects are not reported. Blocks removed by a reorg are not reported again.
        /// The hashes come from the block tree in both receipt storage modes, so they neither wait for nor depend on
        /// reading the block's receipts.
        /// </remarks>
        private void OnBlockHashAddedToMain(object? sender, BlockReplacementEventArgs e)
        {
            Hash256 blockHash = e.Block.Hash ?? throw new InvalidOperationException("Cannot filter on blocks without calculated hashes");
            if (blockHash == _canonicalHashTip) return;
            _canonicalHashTip = blockHash;
            _lastBlockHash = blockHash;
            _blockHashes.Append(blockHash);
        }

        private void OnBlockHashRemovedFromMain(object? sender, BlockHeaderEventArgs e)
        {
            BlockHeader header = e.Header;
            _canonicalHashTip = header.ParentHash;
            // A rewind re-announces only its new head, which is dropped above as a duplicate,
            // so the first-poll fallback moves to the parent here
            if (_lastBlockHash is not null && _lastBlockHash == header.Hash) _lastBlockHash = header.ParentHash;
        }

        private void OnReceiptsInserted(object? sender, ReceiptsEventArgs e)
        {
            if (_blocks.IsTracking && e.TxReceipts is { Length: > 0 } receipts)
            {
                _blocks.Append(new BlockEvent(e.BlockHeader.Timestamp, e.BlockHeader.Bloom, receipts, e.WasRemoved, e.LogIndexPerReceipt));
            }
        }

        private void OnNewPendingTransaction(object sender, TxPool.TxEventArgs e)
        {
            if (e.Transaction.Hash is { } hash && _pendingTransactions.IsTracking)
            {
                _pendingTransactions.Append(new PendingTransaction(hash, e.Transaction.Type));
            }
        }

        public ArrayPoolList<FilterLog> GetLogs(int filterId) => GetLogs(filterId, advance: false);

        public ArrayPoolList<Hash256> GetBlocksHashes(int filterId) =>
            _blockHashes.Read(filterId, advance: false, out _) is { } blockHashes ? ToList(blockHashes) : ArrayPoolList<Hash256>.Empty();

        [Todo("Truffle sends transaction first and then polls so we hack it here for now")]
        public ArrayPoolList<Hash256> PollBlockHashes(int filterId)
        {
            _filterStore.RefreshFilter(filterId);
            if (_blockHashes.Read(filterId, advance: true, out bool noEventSinceTracked) is not { } blockHashes || noEventSinceTracked)
            {
                if (_lastBlockHash is not null)
                {
                    ArrayPoolList<Hash256> hackedResult = new(1) { _lastBlockHash }; // truffle hack
                    _lastBlockHash = null;
                    return hackedResult;
                }

                return ArrayPoolList<Hash256>.Empty();
            }

            return ToList(blockHashes);
        }

        public ArrayPoolList<FilterLog> PollLogs(int filterId)
        {
            _filterStore.RefreshFilter(filterId);
            return GetLogs(filterId, advance: true);
        }

        /// <remarks>
        /// Reports only the transactions that are still in the pool, so ones included, replaced or evicted since they
        /// arrived are skipped. A transaction removed and re-added since the last poll is reported once.
        /// </remarks>
        public ArrayPoolList<Hash256> PollPendingTransactionHashes(int filterId)
        {
            _filterStore.RefreshFilter(filterId);
            if (_pendingTransactions.Read(filterId, advance: true, out _) is not { } transactions)
                return ArrayPoolList<Hash256>.Empty();

            ArrayPoolList<Hash256> result = [with(transactions.Count)];
            using PooledSet<Hash256>? reported = transactions.Count > 1 ? new PooledSet<Hash256>(transactions.Count) : null;
            foreach (PendingTransaction transaction in transactions)
            {
                if (_txPool.ContainsTx(transaction.Hash, transaction.Type) && (reported?.Add(transaction.Hash) ?? true))
                {
                    result.Add(transaction.Hash);
                }
            }

            return result;
        }

        private static ArrayPoolList<Hash256> ToList(FilterEventLog<Hash256>.Events blockHashes)
        {
            ArrayPoolList<Hash256> result = new(blockHashes.Count);
            foreach (Hash256 blockHash in blockHashes)
            {
                result.Add(blockHash);
            }
            return result;
        }

        private ArrayPoolList<FilterLog> GetLogs(int filterId, bool advance)
        {
            if (_filterStore.GetFilter<LogFilter>(filterId) is not { } filter
                || _blocks.Read(filterId, advance, out _) is not { } events)
            {
                return ArrayPoolList<FilterLog>.Empty();
            }

            ArrayPoolList<FilterLog> result = new(0);
            foreach (BlockEvent blockEvent in events)
            {
                if (blockEvent.Bloom is not null && !filter.Matches(blockEvent.Bloom))
                {
                    continue;
                }

                long logIndex = 0;
                foreach (TxReceipt receipt in blockEvent.Receipts)
                {
                    if (blockEvent.LogIndexPerReceipt) logIndex = 0;
                    LogEntry[]? entries = receipt.Logs;
                    if (entries is null)
                    {
                        continue;
                    }

                    // A busy block's bloom matches most filters; a receipt's own bloom still rules most receipts out.
                    if (!filter.Matches(receipt.Bloom))
                    {
                        logIndex += entries.Length;
                        continue;
                    }

                    for (int i = 0; i < entries.Length; i++)
                    {
                        FilterLog? filterLog = CreateLog(filter, receipt, entries[i], logIndex++, blockEvent.Timestamp, blockEvent.Removed);
                        if (filterLog is not null)
                        {
                            result.Add(filterLog);
                        }
                    }
                }
            }
            return result;
        }

        private static FilterLog? CreateLog(LogFilter logFilter, TxReceipt txReceipt, LogEntry logEntry, long index, ulong blockTimestamp, bool removed = false)
        {
            if (logFilter.FromBlock.Type == BlockParameterType.BlockNumber &&
                logFilter.FromBlock.BlockNumber > txReceipt.BlockNumber)
            {
                return null;
            }

            if (logFilter.ToBlock.Type == BlockParameterType.BlockNumber && logFilter.ToBlock.BlockNumber < txReceipt.BlockNumber)
            {
                return null;
            }

            if (logFilter.IsBlockHashFilter && logFilter.FromBlock.BlockHash != txReceipt.BlockHash)
            {
                return null;
            }

            if (!logFilter.Accepts(logEntry))
            {
                return null;
            }

            if (logFilter.FromBlock.Type == BlockParameterType.Earliest
                || logFilter.FromBlock.Type == BlockParameterType.Pending
                || logFilter.ToBlock.Type == BlockParameterType.Earliest
                || logFilter.ToBlock.Type == BlockParameterType.Pending)
            {
                return new FilterLog(index, txReceipt, logEntry, blockTimestamp, removed);
            }

            if (logFilter.FromBlock.Type == BlockParameterType.Latest || logFilter.ToBlock.Type == BlockParameterType.Latest)
            {
                //TODO: check if is last mined block
                return new FilterLog(index, txReceipt, logEntry, blockTimestamp, removed);
            }

            return new FilterLog(index, txReceipt, logEntry, blockTimestamp, removed);
        }

        /// <param name="LogIndexPerReceipt">EIP-8116: logIndex counts within the receipt.</param>
        private sealed record BlockEvent(ulong Timestamp, Bloom? Bloom, TxReceipt[] Receipts, bool Removed, bool LogIndexPerReceipt);

        private readonly record struct PendingTransaction(Hash256 Hash, TxType Type);

        /// <summary>
        /// Events shared by the filters of one kind, each filter reading them through its own cursor.
        /// </summary>
        /// <remarks>
        /// The events form an append-only linked list whose nodes never change once linked, so a read takes two
        /// references under the lock and walks the list outside it without copying. A cursor points at the link after
        /// the last event its filter read, so an event stays reachable only until every tracked filter has read it,
        /// and the garbage collector releases the rest. Only reads that advance a cursor keep a filter alive in
        /// <see cref="FilterStore"/>, so a filter that stops polling times out and stops holding events back.
        /// </remarks>
        private sealed class FilterEventLog<TEvent>(FilterStore filterStore, Action? onLastFilterRemoved = null)
        {
            private readonly Lock _lock = new();
            private readonly Dictionary<int, Cursor> _cursors = [];
            private Link _tail = new(0);
            private bool _isTracking;

            /// <summary>
            /// Whether any filter is tracked, read without locking so callers can skip building an event nobody reads.
            /// </summary>
            /// <remarks>
            /// A filter tracked concurrently may miss that event, as if it had been installed a moment later.
            /// </remarks>
            public bool IsTracking => Volatile.Read(ref _isTracking);

            public void Track(int filterId)
            {
                lock (_lock)
                {
                    if (!_cursors.TryAdd(filterId, new Cursor(_tail)))
                    {
                        return;
                    }

                    Volatile.Write(ref _isTracking, true);
                }

                // A removal that ran before tracking would otherwise leave a cursor holding every later event.
                if (!filterStore.FilterExists(filterId))
                {
                    Untrack(filterId);
                }
            }

            public void Untrack(int filterId)
            {
                lock (_lock)
                {
                    if (_cursors.Remove(filterId) && _cursors.Count == 0)
                    {
                        Volatile.Write(ref _isTracking, false);
                        onLastFilterRemoved?.Invoke();
                    }
                }
            }

            /// <summary>
            /// Appends an event for the tracked filters to read; does nothing while no filter is tracked.
            /// </summary>
            public void Append(TEvent item)
            {
                if (!IsTracking)
                {
                    return;
                }

                lock (_lock)
                {
                    if (_cursors.Count == 0)
                    {
                        return;
                    }

                    AppendCore(item);
                }
            }

            public void Append<TState>(TEvent item, TState state, Action<TState> beforeAppend)
            {
                lock (_lock)
                {
                    if (_cursors.Count == 0) return;

                    beforeAppend(state);
                    AppendCore(item);
                }
            }

            private void AppendCore(TEvent item)
            {
                Node node = new(item, _tail.Sequence + 1);
                _tail.Next = node;
                _tail = node.After;
            }

            /// <summary>
            /// Returns the events the filter has not read yet, or <c>null</c> when the filter is not tracked.
            /// </summary>
            /// <param name="filterId">The filter to read for.</param>
            /// <param name="advance">Whether to mark the returned events as read.</param>
            /// <param name="noEventSinceTracked">Whether no event was appended since the filter was tracked.</param>
            public Events? Read(int filterId, bool advance, out bool noEventSinceTracked)
            {
                lock (_lock)
                {
                    if (!_cursors.TryGetValue(filterId, out Cursor? cursor))
                    {
                        noEventSinceTracked = false;
                        return null;
                    }

                    Link end = _tail;
                    noEventSinceTracked = end.Sequence == cursor.TrackedSequence;
                    Link start = cursor.Position;
                    if (advance)
                    {
                        cursor.Position = end;
                    }

                    return new Events(start, end);
                }
            }

            /// <summary>
            /// A range of events, enumerable without the lock because linked nodes never change.
            /// </summary>
            public readonly struct Events(Link start, Link end)
            {
                public int Count => (int)(end.Sequence - start.Sequence);

                public Enumerator GetEnumerator() => new(start, end);

                public struct Enumerator(Link start, Link end)
                {
                    private Link _position = start;
                    private TEvent _current = default!;

                    public readonly TEvent Current => _current;

                    public bool MoveNext()
                    {
                        if (_position == end)
                        {
                            return false;
                        }

                        Node node = _position.Next!;
                        _current = node.Value;
                        _position = node.After;
                        return true;
                    }
                }
            }

            /// <summary>
            /// The point after an event, or the start of the log; <see cref="Sequence"/> counts the events before it.
            /// </summary>
            public sealed class Link(long sequence)
            {
                public long Sequence { get; } = sequence;
                public Node? Next;
            }

            public sealed class Node(TEvent value, long sequence)
            {
                public TEvent Value { get; } = value;
                public Link After { get; } = new(sequence);
            }

            private sealed class Cursor(Link position)
            {
                public Link Position = position;
                public long TrackedSequence { get; } = position.Sequence;
            }
        }

        private sealed class UnstoredReceipts
        {
            private readonly LruCache<ValueHash256, TxReceipt[]> _pending = new(PendingReceiptBlockLimit, "pending filter receipts");
            private readonly LruCache<ValueHash256, TxReceipt[]> _canonical = new(RecentCanonicalReceiptBlockLimit, "canonical filter receipts");

            public void AddPending(in ValueHash256 blockHash, TxReceipt[] receipts) => _pending.Set(blockHash, receipts);

            public bool TryTakePending(in ValueHash256 blockHash, [MaybeNullWhen(false)] out TxReceipt[] receipts) =>
                _pending.TryRemove(blockHash, out receipts);

            public void AddCanonical(in ValueHash256 blockHash, TxReceipt[] receipts) => _canonical.Set(blockHash, receipts);

            public bool TryGetCanonical(in ValueHash256 blockHash, out TxReceipt[] receipts) => _canonical.TryGet(blockHash, out receipts);

            public void ClearCanonical() => _canonical.Clear();
        }
    }
}
