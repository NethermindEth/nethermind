// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core.Threading;

namespace Nethermind.Evm;

/// <summary>
/// Counters of the trie commit on FlatDb and of the trie warm-up feeding it, read by the slow-block log as deltas over each
/// processed branch, usually one block.
/// </summary>
/// <remarks>
/// The counting methods do not check the switch themselves: the production callers check <see cref="IsEnabled"/> before they
/// count, so they count nothing until <see cref="SetEnabled"/> turns the counting on, and while it is off each counted site
/// reads at most one static flag. The switch gates entry at those sites: a lookup already timed or a transaction already
/// marked when it changes still finishes its count. The counters are not exported as metrics. They are process-wide, except
/// the source split of the late hints and the start of the tail: each thread keeps its own split, and the window it opened
/// with <see cref="BeginWindow"/> keeps its own transaction marks, so another processor in the process cannot add to the
/// split or move the start of the tail. That processor's late hints still add to the totals and to the tail, which counts
/// every late hint since its start.
/// </remarks>
public static class TrieCommitMetrics
{
    /// <summary>How many of the last marked outer transactions <see cref="Counters.LateTail"/> covers.</summary>
    public const int TailTransactions = 16;

    /// <summary>How the block-processing thread ran a transaction.</summary>
    public enum HintSource { ReplayedMempool, ReplayedBlock, Executed }

    public struct Counters
    {
        /// <summary>
        /// Write batches started on a main-state scope: one per commit that updates the roots (before EIP-658, one per
        /// transaction) or direct block-level access list apply, even one with no changes.
        /// </summary>
        public long WriteBatches;
        /// <summary>Warm-up jobs asked for and not finished, summed at the start of each write batch.</summary>
        public long OutstandingWarmups;
        /// <summary>Time in the state trie bulk set of the write batches, in <see cref="System.TimeSpan"/> ticks.</summary>
        public long StateBulkSetTicks;
        /// <summary>
        /// Persisted lookups of state trie nodes a main-state bundle made because its warmed nodes missed, including
        /// lookups that found nothing.
        /// </summary>
        public long StateLoads;
        /// <summary>Time in those state lookups, summed over the threads that made them.</summary>
        public long StateLoadTicks;
        /// <summary>
        /// Persisted lookups of storage trie nodes a main-state bundle made because its warmed nodes missed, including
        /// lookups that found nothing.
        /// </summary>
        public long StorageLoads;
        /// <summary>Time in those storage lookups, summed over the threads that made them.</summary>
        public long StorageLoadTicks;
        /// <summary>
        /// The part of the load time spent on threads flagged as block processing, taken from the same samples as
        /// <see cref="StateLoadTicks"/> and <see cref="StorageLoadTicks"/>, so its delta never exceeds their sum.
        /// </summary>
        public long MainThreadLoadTicks;
        /// <summary>
        /// Account warm-ups first asked for by the block-processing thread, also those the warmer's queue rejected. The
        /// dedupe filter is approximate.
        /// </summary>
        public long LateAccountHints;
        /// <summary>
        /// Slot warm-ups the block-processing thread asked for that passed the dedupe filter, also those the warmer's queue
        /// rejected. A slot the shared queue rejected is not marked in the filter, so a later hint of it counts, even when
        /// another thread asked for it first.
        /// </summary>
        public long LateSlotHints;
        /// <summary>The late hints the reading thread made while it applied a transaction replayed from a mempool run.</summary>
        public long LateReplayedMempool;
        /// <summary>The late hints the reading thread made while it applied a transaction replayed from a run during the block.</summary>
        public long LateReplayedBlock;
        /// <summary>The late hints the reading thread made while it executed a transaction, also after a replay that fell back.</summary>
        public long LateExecuted;
        /// <summary>
        /// The late hints since the start of the <see cref="TailTransactions"/>th-last outer transaction the reading thread
        /// marked in its window, or of its first one; the whole window when it marked none. The start is the reading
        /// thread's; the hints since it are counted process-wide.
        /// </summary>
        public long LateTail;
        /// <summary>Slots the idle early storage pass wrote; approximate, as a pass still running at block end can add after the read.</summary>
        public long EarlyApplied;
        /// <summary>Early-written slots the commit adopted.</summary>
        public long EarlyReused;
        /// <summary>Early-written slots the commit had to put back.</summary>
        public long EarlyRestored;
        /// <summary>Storage trees whose batch adoption met a pass still applying.</summary>
        public long EarlyAbandoned;

        /// <summary>The counts since <paramref name="start"/>; <see cref="LateTail"/> already covers the window and is kept as it is.</summary>
        public readonly Counters Since(in Counters start) => new()
        {
            WriteBatches = WriteBatches - start.WriteBatches,
            OutstandingWarmups = OutstandingWarmups - start.OutstandingWarmups,
            StateBulkSetTicks = StateBulkSetTicks - start.StateBulkSetTicks,
            StateLoads = StateLoads - start.StateLoads,
            StateLoadTicks = StateLoadTicks - start.StateLoadTicks,
            StorageLoads = StorageLoads - start.StorageLoads,
            StorageLoadTicks = StorageLoadTicks - start.StorageLoadTicks,
            MainThreadLoadTicks = MainThreadLoadTicks - start.MainThreadLoadTicks,
            LateAccountHints = LateAccountHints - start.LateAccountHints,
            LateSlotHints = LateSlotHints - start.LateSlotHints,
            LateReplayedMempool = LateReplayedMempool - start.LateReplayedMempool,
            LateReplayedBlock = LateReplayedBlock - start.LateReplayedBlock,
            LateExecuted = LateExecuted - start.LateExecuted,
            LateTail = LateTail,
            EarlyApplied = EarlyApplied - start.EarlyApplied,
            EarlyReused = EarlyReused - start.EarlyReused,
            EarlyRestored = EarlyRestored - start.EarlyRestored,
            EarlyAbandoned = EarlyAbandoned - start.EarlyAbandoned,
        };
    }

    private static volatile bool _enabled;

    /// <summary>Whether the counted sites count.</summary>
    public static bool IsEnabled => ExecutionMetricsFlag.IsActive && _enabled;

    /// <summary>
    /// Turns the counting on or off. The live processor's slow-block capture with a threshold of 0 or more sets it from its
    /// SlowBlocks logger's Warn level; a negative threshold leaves it as it is, and nothing turns it off at the end of a window.
    /// </summary>
    public static void SetEnabled(bool enabled) => _enabled = enabled;

    // Added to by the trie bulk-set workers, so each on its own cache line. A lookup adds its time to one of four cells, by
    // kind and by whether a thread flagged as block processing made it, so Read derives the three load times from one
    // sample of each cell.
    private static CacheLinePaddedLong _stateLoads;
    private static CacheLinePaddedLong _storageLoads;
    private static CacheLinePaddedLong _stateMainLoadTicks;
    private static CacheLinePaddedLong _stateOtherLoadTicks;
    private static CacheLinePaddedLong _storageMainLoadTicks;
    private static CacheLinePaddedLong _storageOtherLoadTicks;

    private static long _writeBatches;
    private static long _outstandingWarmups;
    private static long _stateBulkSetTicks;
    private static long _lateAccountHints;
    private static long _lateSlotHints;
    private static long _earlyApplied;
    private static long _earlyReused;
    private static long _earlyRestored;
    private static long _earlyAbandoned;

    // The late hints of the transactions this thread ran, by source; per thread, as only the thread that ran a transaction
    // adds its hints and the window on that thread reads them.
    [ThreadStatic] private static long _lateReplayedMempool;
    [ThreadStatic] private static long _lateReplayedBlock;
    [ThreadStatic] private static long _lateExecuted;

    // The window this thread opened: the late-hint total at the start of each of its last outer transactions, in a ring that
    // BeginWindow allocates; how many it marked; and the late-hint total of its start counters.
    [ThreadStatic] private static long[]? _transactionMarks;
    [ThreadStatic] private static int _transactions;
    [ThreadStatic] private static long _windowStartLateHints;

    // The late hints this thread made in its current transaction, and how deep its transactions nest (an adapter can wrap
    // another one); per thread, so the hints of other threads and of an enclosing transaction are not counted again.
    [ThreadStatic] private static long _transactionLateHints;
    [ThreadStatic] private static int _transactionDepth;

    /// <summary>
    /// Counts a completed persisted lookup of a trie node after a warmed-node miss, also one that found nothing, taking
    /// <paramref name="ticks"/>: hits in the persisted snapshots and the caller's callback included, so not disk wait.
    /// </summary>
    /// <param name="storage">Whether the node is in a storage trie.</param>
    /// <param name="ticks">The lookup's duration in <see cref="TimeSpan"/> ticks, not negative.</param>
    public static void AddSyncLoad(bool storage, long ticks)
    {
        bool main = ProcessingThread.IsBlockProcessingThread;
        if (storage)
        {
            Interlocked.Increment(ref _storageLoads.Value);
            Interlocked.Add(ref main ? ref _storageMainLoadTicks.Value : ref _storageOtherLoadTicks.Value, ticks);
        }
        else
        {
            Interlocked.Increment(ref _stateLoads.Value);
            Interlocked.Add(ref main ? ref _stateMainLoadTicks.Value : ref _stateOtherLoadTicks.Value, ticks);
        }
    }

    /// <summary>Counts an account warm-up first asked for, when the caller is the block-processing thread.</summary>
    public static void IncrementLateAccountHint()
    {
        if (!ProcessingThread.IsBlockProcessingThread) return;
        Interlocked.Increment(ref _lateAccountHints);
        _transactionLateHints++;
    }

    /// <summary>Counts a slot warm-up that passed the dedupe filter, when the caller is the block-processing thread.</summary>
    public static void IncrementLateSlotHint()
    {
        if (!ProcessingThread.IsBlockProcessingThread) return;
        Interlocked.Increment(ref _lateSlotHints);
        _transactionLateHints++;
    }

    /// <summary>Counts a write batch starting with <paramref name="outstandingWarmups"/> warm-up jobs not finished.</summary>
    public static void ReportWriteBatchStart(int outstandingWarmups)
    {
        Interlocked.Increment(ref _writeBatches);
        Interlocked.Add(ref _outstandingWarmups, outstandingWarmups);
    }

    public static void AddStateBulkSetTicks(long ticks) => Interlocked.Add(ref _stateBulkSetTicks, ticks);

    /// <summary>Adds what the idle early storage pass of a block did.</summary>
    public static void AddEarlyApply(int applied, int reused, int restored, int abandoned)
    {
        Interlocked.Add(ref _earlyApplied, applied);
        Interlocked.Add(ref _earlyReused, reused);
        Interlocked.Add(ref _earlyRestored, restored);
        Interlocked.Add(ref _earlyAbandoned, abandoned);
    }

    private static long LateHints => Volatile.Read(ref _lateAccountHints) + Volatile.Read(ref _lateSlotHints);

    /// <summary>Marks the start of a transaction on the block-processing thread.</summary>
    /// <remarks>An outer transaction enters the tail of the thread's window; a thread that never opened one keeps no marks.</remarks>
    /// <returns>The mark to pass to <see cref="AddTransactionLateHints"/> when the transaction ends.</returns>
    public static long MarkTransactionStart()
    {
        if (_transactionDepth++ == 0 && _transactionMarks is { } marks) marks[(uint)_transactions++ % TailTransactions] = LateHints;
        long enclosing = _transactionLateHints;
        _transactionLateHints = 0;
        return enclosing;
    }

    /// <summary>Adds the late hints this thread made since <paramref name="mark"/> to this thread's count of <paramref name="source"/>.</summary>
    /// <remarks>A transaction run inside another one (an adapter wrapping another) keeps its hints to itself.</remarks>
    public static void AddTransactionLateHints(long mark, HintSource source)
    {
        long hints = _transactionLateHints;
        _transactionLateHints = mark;
        _transactionDepth--;
        if (hints == 0) return;
        switch (source)
        {
            case HintSource.ReplayedMempool: _lateReplayedMempool += hints; break;
            case HintSource.ReplayedBlock: _lateReplayedBlock += hints; break;
            default: _lateExecuted += hints; break;
        }
    }

    /// <summary>Starts a stats window on the calling thread, forgetting its transaction marks.</summary>
    /// <remarks>
    /// The window's source split and transaction marks are this thread's own, so the same thread reads the end with
    /// <see cref="Read"/>.
    /// Also forgets, on this thread, a transaction that never ended, as one whose block was rejected by an exception.
    /// It does not consult the switch; the first window on a thread allocates the thread's ring.
    /// </remarks>
    /// <returns>The start counters, whose late-hint totals are the tail's start while no transaction is marked.</returns>
    public static Counters BeginWindow()
    {
        _transactionMarks ??= new long[TailTransactions];
        _transactions = 0;
        _transactionLateHints = 0;
        _transactionDepth = 0;
        Counters start = Read();
        _windowStartLateHints = start.LateAccountHints + start.LateSlotHints;
        start.LateTail = 0;
        return start;
    }

    /// <summary>
    /// The process-wide totals, with the calling thread's cumulative source split of the late hints and the
    /// <see cref="Counters.LateTail"/> of its window.
    /// </summary>
    /// <remarks>
    /// Each load-time cell is read once and the three load times are sums of those samples, so between two reads
    /// <see cref="Counters.MainThreadLoadTicks"/> grows by at most the growth of the two kind times together. The other
    /// counters are read one by one, so a delta can hold the count of an event and not yet its time, or the reverse.
    /// </remarks>
    public static Counters Read()
    {
        long stateMainLoadTicks = Volatile.Read(ref _stateMainLoadTicks.Value);
        long stateOtherLoadTicks = Volatile.Read(ref _stateOtherLoadTicks.Value);
        long storageMainLoadTicks = Volatile.Read(ref _storageMainLoadTicks.Value);
        long storageOtherLoadTicks = Volatile.Read(ref _storageOtherLoadTicks.Value);
        long lateAccountHints = Volatile.Read(ref _lateAccountHints);
        long lateSlotHints = Volatile.Read(ref _lateSlotHints);
        int transactions = _transactions;
        long tailStart = transactions == 0 ? _windowStartLateHints
            : _transactionMarks![transactions >= TailTransactions ? (uint)transactions % TailTransactions : 0];
        return new Counters
        {
            WriteBatches = Volatile.Read(ref _writeBatches),
            OutstandingWarmups = Volatile.Read(ref _outstandingWarmups),
            StateBulkSetTicks = Volatile.Read(ref _stateBulkSetTicks),
            StateLoads = Volatile.Read(ref _stateLoads.Value),
            StateLoadTicks = stateMainLoadTicks + stateOtherLoadTicks,
            StorageLoads = Volatile.Read(ref _storageLoads.Value),
            StorageLoadTicks = storageMainLoadTicks + storageOtherLoadTicks,
            MainThreadLoadTicks = stateMainLoadTicks + storageMainLoadTicks,
            LateAccountHints = lateAccountHints,
            LateSlotHints = lateSlotHints,
            LateReplayedMempool = _lateReplayedMempool,
            LateReplayedBlock = _lateReplayedBlock,
            LateExecuted = _lateExecuted,
            LateTail = lateAccountHints + lateSlotHints - tailStart,
            EarlyApplied = Volatile.Read(ref _earlyApplied),
            EarlyReused = Volatile.Read(ref _earlyReused),
            EarlyRestored = Volatile.Read(ref _earlyRestored),
            EarlyAbandoned = Volatile.Read(ref _earlyAbandoned),
        };
    }
}
