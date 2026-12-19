// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Consensus.Processing;

/// <summary>The footprints of one block's warm runs, by transaction index.</summary>
/// <remarks>
/// The storage writes and reads of the footprints are indexed by slot, so a footprint that read a slot an earlier
/// transaction writes, at a value other than the one that write leaves, is known to be invalidated and can be refreshed:
/// run again on the values the earlier footprints leave. Block processing reports the writes of the transactions it
/// executes, which take the place of what their footprints predicted.
/// </remarks>
internal sealed class BlockFootprints(Block block)
{
    /// <summary>
    /// Footprints indexed for one slot's writes, and for its reads. Past it, a slot's writes are no longer tracked and the
    /// footprints that read it are not refreshed; a reader past it is only not invalidated through that slot.
    /// </summary>
    internal const int MaxIndexedPerSlot = 64;

    /// <summary>Refreshes one block may run.</summary>
    internal const int MaxRefreshesPerBlock = 128;

    // Writes times effects past which block processing wakes the refresh worker rather than compare: comparing would
    // cost more than the wake.
    private const int MaxComparisons = 256;

    /// <summary>The number of block gas limits that the stored footprints may spend in total.</summary>
    /// <remarks>
    /// Block processing admits no more gas than the block gas limit, so the runs of a valid block spend about that much.
    /// Warm runs skip that check, and a footprint holds the logs of its run, which cost gas to make. A run on another
    /// state than the block's can spend more; past the budget, its transaction only loses the hand-off.
    /// </remarks>
    internal const int GasLimitsPerBlock = 2;

    private readonly Hash256? _blockHash = block.Hash;
    private readonly TransactionFootprint?[] _footprints = new TransactionFootprint?[block.Transactions.Length];

    private readonly ulong _gasBudget = block.GasLimit > ulong.MaxValue / GasLimitsPerBlock ? ulong.MaxValue : block.GasLimit * GasLimitsPerBlock;

    private readonly Lock _lock = new();
    private ulong _storedGas;
    // The writes and reads of each slot point into what is indexed at their position: the footprint stored there, or the
    // writes block processing reported for it, so indexing a footprint copies none of it.
    private readonly Dictionary<StorageCell, Slot> _slots = [];
    private readonly Indexed[] _indexed = new Indexed[block.Transactions.Length];
    private readonly bool[] _executed = new bool[block.Transactions.Length];
    private readonly ulong[] _invalidated = new ulong[(block.Transactions.Length + 63) >> 6];
    private int _invalidatedCount;
    private bool _awaitingSender;
    private int _untrackedCount;
    private int _refreshesRun;
    private int _writesVersion;
    private int _visit;

    // Written by block processing, applied by the refresh worker, so block processing never takes the lock.
    private readonly ConcurrentQueue<(int Position, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> Writes)> _reported = new();
    private readonly SemaphoreSlim _changed = new(0);
    private volatile bool _warmPassEnded;
    private volatile bool _waitsForBlockProcessing = true;

    /// <remarks>
    /// Needs receipts without a per-transaction state root (EIP-658). EIP-8037 gas accounting and a block access list
    /// (EIP-7928) are built while transactions execute, which a replay does not.
    /// </remarks>
    public static bool AppliesTo(Block block, IReleaseSpec spec) =>
        block.Transactions.Length > 0 && AppliesTo(spec) && block.BlockAccessList is null;

    /// <inheritdoc cref="AppliesTo(Block, IReleaseSpec)"/>
    public static bool AppliesTo(IReleaseSpec spec) =>
        spec.IsEip658Enabled && !spec.IsEip8037Enabled && !spec.BlockLevelAccessListsEnabled;

    /// <remarks>
    /// A warm run skips the pre-execution checks; the nonce is checked when it is recorded and the rest when it is
    /// replayed, except a nonce that would overflow (EIP-2681) and a zero fee, which are excluded here.
    /// </remarks>
    public static bool IsRecordable(Transaction tx) =>
        tx.SenderAddress is not null
        && !tx.SupportsFrames
        && !tx.IsSystem()
        && tx.Nonce != ulong.MaxValue
        && !(tx.MaxFeePerGas.IsZero && tx.MaxPriorityFeePerGas.IsZero);

    public int Count => _footprints.Length;

    public TransactionFootprint? Get(int index) => Volatile.Read(ref _footprints[index]);

    /// <remarks>
    /// Footprints are seeded while warm runs store theirs, so every store writes its footprint under the lock it indexes
    /// it under: the footprint at a position is always the one indexed for it.
    /// </remarks>
    /// <param name="seededAt">For a refreshed footprint, the <see cref="WritesVersion"/> its run was seeded at.</param>
    /// <returns>Whether it was stored: not when block processing has executed the transaction, or the gas the stored
    /// footprints spent would go past <see cref="GasLimitsPerBlock"/> gas limits.</returns>
    public bool Store(int index, TransactionFootprint footprint, int seededAt = -1) => StoreLocked(index, footprint, seededAt, onlyIfEmpty: false);

    /// <summary>
    /// Stores <paramref name="footprint"/> unless a footprint is already stored at <paramref name="index"/>, block
    /// processing has executed the transaction there, or the stored footprints have spent their gas budget.
    /// </summary>
    /// <returns>Whether it was stored.</returns>
    public bool TryStoreIfEmpty(int index, TransactionFootprint footprint) => StoreLocked(index, footprint, -1, onlyIfEmpty: true);

    private bool StoreLocked(int index, TransactionFootprint footprint, int seededAt, bool onlyIfEmpty)
    {
        bool invalidated;
        lock (_lock)
        {
            // A run that ends after block processing executed its transaction does not replace the writes it made, so
            // it is not stored either: the footprint at a position is always the one indexed for it.
            if (_executed[index] || (onlyIfEmpty && _footprints[index] is not null)) return false;
            ulong gas = footprint.Receipt.Gas.SpentGas;
            ulong storedWithout = _storedGas - (_footprints[index]?.Receipt.Gas.SpentGas ?? 0);
            if (gas > _gasBudget - storedWithout) return false;
            _storedGas = storedWithout + gas;
            Volatile.Write(ref _footprints[index], footprint);
            invalidated = IndexLocked(index, footprint, seededAt);
        }

        if (invalidated) _changed.Release();
        return true;
    }

    /// <summary>For tests: the footprint indexed at <paramref name="index"/>, or null when none is or the writes block processing reported are.</summary>
    internal TransactionFootprint? IndexedAt(int index)
    {
        lock (_lock) return _indexed[index].Footprint;
    }

    /// <summary>Changes whenever writes the footprints leave are replaced.</summary>
    public int WritesVersion => Volatile.Read(ref _writesVersion);

    /// <summary>Refreshes the block has run.</summary>
    public int RefreshesRun
    {
        get
        {
            lock (_lock) return _refreshesRun;
        }
    }

    /// <summary>The footprint of <paramref name="tx"/>, at <paramref name="index"/> in the block <paramref name="header"/> heads.</summary>
    /// <param name="next">The next footprint for prefetch when requested, even if the current position has none.</param>
    public TransactionFootprint? Find(int index, Transaction tx, BlockHeader header, bool includeNext, out TransactionFootprint? next)
    {
        next = null;
        TransactionFootprint?[] footprints = _footprints;
        if ((uint)index >= (uint)footprints.Length || _blockHash is null || header.Hash != _blockHash) return null;
        if (includeNext && index + 1 < footprints.Length) next = Get(index + 1);
        TransactionFootprint? footprint = Volatile.Read(ref footprints[index]);
        return footprint is not null && ReferenceEquals(footprint.Transaction, tx) ? footprint : null;
    }

    /// <summary>
    /// The value the footprints before <paramref name="position"/> leave <paramref name="cell"/> at; null when none
    /// writes it, so it is at its parent value.
    /// </summary>
    public UInt256? ValueBefore(in StorageCell cell, int position)
    {
        lock (_lock)
        {
            ref Slot slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, cell);
            return Unsafe.IsNullRef(ref slot) || slot.Untracked ? null : ValueBefore(in slot.Writers, position);
        }
    }

    /// <summary>Whether the footprint read a slot too many transactions write for its writes to be tracked.</summary>
    public bool ReadsUntrackedSlot(TransactionFootprint footprint)
    {
        lock (_lock)
        {
            if (_untrackedCount == 0) return false;
            foreach (ref readonly SlotPrecondition read in footprint.Slots)
            {
                ref Slot slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, read.Cell);
                if (!Unsafe.IsNullRef(ref slot) && slot.Untracked) return true;
            }

            return false;
        }
    }

    /// <summary>Takes the first ready invalidation after <paramref name="after"/>, dropping the ones before it.</summary>
    public bool TryTakeInvalidated(int after, out int position)
    {
        lock (_lock)
        {
            if (_invalidatedCount > 0 && _refreshesRun < MaxRefreshesPerBlock)
            {
                int first = after + 1;
                int word = first >> 6;
                for (int i = 0; i < word && i < _invalidated.Length; i++) Drop(i, ulong.MaxValue);
                if (word < _invalidated.Length) Drop(word, (1UL << (first & 63)) - 1);
                for (; word < _invalidated.Length; word++)
                {
                    for (ulong pending = _invalidated[word]; pending != 0; pending &= pending - 1)
                    {
                        int index = (word << 6) + BitOperations.TrailingZeroCount(pending);
                        // Seeding matches by hash before recovery publishes the sender. Keep the bit for the next wave.
                        bool missingSender = _footprints[index] is { FromMempool: true, Transaction.SenderAddress: null };
                        if (missingSender && !_warmPassEnded)
                        {
                            _awaitingSender = true;
                            continue;
                        }

                        _invalidated[word] &= ~(1UL << (index & 63));
                        _invalidatedCount--;
                        if (missingSender) continue;
                        position = index;
                        return true;
                    }
                }
            }
        }

        position = -1;
        return false;
    }

    /// <summary>Wakes the refresh worker when a new batch of senders may unblock a pending refresh.</summary>
    public void NotifySendersRecovered()
    {
        lock (_lock)
        {
            if (!_awaitingSender) return;
            _awaitingSender = false;
        }
        _changed.Release();
    }

    /// <summary>Counts a refresh that runs; once the block has run its refreshes, no more are taken.</summary>
    public void CountRefresh()
    {
        lock (_lock) _refreshesRun++;
    }

    /// <summary>Whether a refresh or a write block processing reported is waiting.</summary>
    public bool HasWork
    {
        get
        {
            if (!_reported.IsEmpty) return true;
            lock (_lock) return _invalidatedCount > 0 && _refreshesRun < MaxRefreshesPerBlock;
        }
    }

    public bool WarmPassEnded => _warmPassEnded;

    public void EndWarmPass()
    {
        lock (_lock) _warmPassEnded = true;
        _changed.Release();
    }

    /// <summary>Whether the refresh worker waits for the writes block processing reports once it has nothing left.</summary>
    public bool WaitsForBlockProcessing => _waitsForBlockProcessing;

    /// <summary>For a pass waited on before block processing: the refresh worker ends once it has nothing left.</summary>
    public void StopWaitingForBlockProcessing()
    {
        _waitsForBlockProcessing = false;
        _changed.Release();
    }

    /// <summary>
    /// Waits until a footprint is invalidated, block processing reports writes, the warm pass ends or the pass stops
    /// waiting for block processing.
    /// </summary>
    public void WaitForWork(CancellationToken token) => _changed.Wait(token);

    /// <summary>For tests: the wakes the refresh worker has not taken.</summary>
    internal int PendingWakes => _changed.CurrentCount;

    /// <summary>
    /// Queues the storage writes block processing committed when it executed the transaction at <paramref name="position"/>;
    /// empty when it wrote none.
    /// </summary>
    /// <remarks>
    /// Writes its footprint predicted invalidate nothing, so they wait for the refresh worker's next wake: waking a
    /// blocked worker costs block processing microseconds.
    /// </remarks>
    public void QueueExecuted(int position, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> writes)
    {
        _reported.Enqueue((position, writes));
        if (!WerePredicted(position, writes)) _changed.Release();
    }

    [SkipLocalsInit]
    private bool WerePredicted(int position, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> writes)
    {
        TransactionFootprint?[] footprints = _footprints;
        TransactionFootprint? footprint = (uint)position < (uint)footprints.Length ? Volatile.Read(ref footprints[position]) : null;
        int count = writes.Length;
        if ((footprint?.StorageWrites ?? 0) != count) return false;
        if (count == 0) return true;
        ReadOnlySpan<StateEffect> effects = footprint!.Effects;
        if (count * effects.Length > MaxComparisons) return false;
        // A footprint writes each slot once, and a commit reports each slot once.
        foreach ((StorageCell cell, UInt256 value) in writes.Span)
        {
            if (!Writes(effects, in cell, in value)) return false;
        }

        return true;
    }

    private static bool Writes(ReadOnlySpan<StateEffect> effects, in StorageCell cell, in UInt256 value)
    {
        foreach (ref readonly StateEffect effect in effects)
        {
            if (effect.Kind == EffectKind.SetStorage && effect.Value == value && effect.Cell.Equals(in cell)) return true;
        }

        return false;
    }

    /// <summary>Puts the writes block processing reported in place of what their footprints predicted, in the order it executed them.</summary>
    public void ApplyExecuted()
    {
        while (_reported.TryDequeue(out (int Position, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> Writes) executed))
        {
            ApplyExecuted(executed.Position, executed.Writes);
        }
    }

    private void ApplyExecuted(int position, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> writes)
    {
        if ((uint)position >= (uint)_footprints.Length) return;
        bool invalidated;
        lock (_lock)
        {
            // The transaction is done: its reads no longer invalidate it, and its writes are the ones it made.
            _executed[position] = true;
            invalidated = Replace(position, new Indexed(null, writes));
        }

        if (invalidated) _changed.Release();
    }

    /// <returns>Whether a footprint was invalidated.</returns>
    /// <remarks>Called under the lock, for a position block processing has not executed.</remarks>
    private bool IndexLocked(int position, TransactionFootprint footprint, int seededAt)
    {
        // With no write replaced since the refresh seeded the slots the footprint before it read, a refreshed run
        // that read one of them at another value than its seed changed it itself first (a creation clears the
        // storage), and running it again reads the same.
        TransactionFootprint? seeded = seededAt == _writesVersion ? _indexed[position].Footprint : null;
        bool invalidated = Replace(position, new Indexed(footprint, default));

        ReadOnlySpan<SlotPrecondition> reads = footprint.Slots;
        bool outdated = false;
        for (int i = 0; i < reads.Length; i++)
        {
            ref Slot slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, reads[i].Cell, out _);
            if (slot.Untracked) continue;
            outdated |= ValueBefore(in slot.Writers, position) is { } value && value != reads[i].Value && (seeded is null || !Reads(seeded, reads[i].Cell));
            if (slot.Readers.Count < MaxIndexedPerSlot) slot.Readers.Add(new Entry(position, i));
        }

        if (outdated) invalidated |= Invalidate(position);
        return invalidated;
    }

    // Puts what the position now writes, from a refreshed footprint or the transaction executed there, in place of what
    // was indexed for it, and marks the later readers of the slots either writes. A slot written many times is handled
    // once per pass; its entry keeps the last write.
    private bool Replace(int position, in Indexed source)
    {
        Indexed previous = _indexed[position];
        Unindex(position, in previous);
        _indexed[position] = source;
        _writesVersion++;
        foreach ((StorageCell cell, int index) in source.Writes)
        {
            ref Slot slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, cell, out _);
            if (!slot.Untracked && !slot.Writers.Put(new Entry(position, index), MaxIndexedPerSlot)) Untrack(ref slot);
        }

        int visit = ++_visit;
        bool invalidated = false;
        foreach ((StorageCell cell, _) in source.Writes) invalidated |= InvalidateReaders(in cell, position, visit);
        foreach ((StorageCell cell, _) in previous.Writes) invalidated |= InvalidateReaders(in cell, position, visit);
        return invalidated;
    }

    private void Unindex(int position, in Indexed previous)
    {
        int visit = ++_visit;
        foreach ((StorageCell cell, _) in previous.Writes)
        {
            ref Slot slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, cell);
            if (Unsafe.IsNullRef(ref slot) || slot.Visited == visit) continue;
            slot.Visited = visit;
            slot.Writers.Remove(position);
        }

        if (previous.Footprint is not { } footprint) return;
        foreach (ref readonly SlotPrecondition read in footprint.Slots)
        {
            ref Slot slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, read.Cell);
            if (!Unsafe.IsNullRef(ref slot)) slot.Readers.Remove(position);
        }
    }

    // A slot too many footprints write is no longer tracked: its writes and its readers leave the index.
    private void Untrack(ref Slot slot)
    {
        slot.Untracked = true;
        slot.Writers.Clear();
        slot.Readers.Clear();
        _untrackedCount++;
    }

    // Marks the later footprints that read the slot at a value other than the one the block now leaves before them. With
    // no earlier write left, the slot is back at its parent value, which only a refresh reads: its readers are marked.
    private bool InvalidateReaders(in StorageCell cell, int position, int visit)
    {
        ref Slot slot = ref CollectionsMarshal.GetValueRefOrNullRef(_slots, cell);
        if (Unsafe.IsNullRef(ref slot) || slot.Visited == visit) return false;
        slot.Visited = visit;
        bool invalidated = false;
        for (int i = 0; i < slot.Readers.Count; i++)
        {
            Entry reader = slot.Readers[i];
            if (reader.Position > position && (ValueBefore(in slot.Writers, reader.Position) is not { } value || value != ReadValue(reader)))
            {
                invalidated |= Invalidate(reader.Position);
            }
        }

        return invalidated;
    }

    private bool Invalidate(int position)
    {
        ref ulong word = ref _invalidated[position >> 6];
        ulong bit = 1UL << (position & 63);
        if ((word & bit) != 0) return false;
        word |= bit;
        _invalidatedCount++;
        return true;
    }

    private void Drop(int word, ulong mask)
    {
        ulong dropped = _invalidated[word] & mask;
        _invalidated[word] &= ~dropped;
        _invalidatedCount -= BitOperations.PopCount(dropped);
    }

    private UInt256? ValueBefore(in Entries writers, int position)
    {
        int at = writers.FirstAtOrAfter(position);
        return at == 0 ? null : WrittenValue(writers[at - 1]);
    }

    private UInt256 WrittenValue(Entry writer) => _indexed[writer.Position].WrittenValue(writer.Index);

    // A reader's position always has its footprint indexed: executed positions keep no readers.
    private UInt256 ReadValue(Entry reader) => _indexed[reader.Position].Footprint!.Slots[reader.Index].Value;

    private static bool Reads(TransactionFootprint footprint, in StorageCell cell)
    {
        foreach (ref readonly SlotPrecondition read in footprint.Slots)
        {
            if (read.Cell.Equals(cell)) return true;
        }

        return false;
    }

    // A position, and where in what is indexed there the slot's write or read is.
    private readonly record struct Entry(int Position, int Index);

    // What is indexed at a position: the footprint stored there, or the writes block processing reported for it.
    private readonly struct Indexed(TransactionFootprint? footprint, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> executed)
    {
        public TransactionFootprint? Footprint => footprint;

        public WrittenSlots Writes => new(footprint, executed);

        public UInt256 WrittenValue(int index) => footprint is not null ? footprint.Effects[index].Value : executed.Span[index].Value;
    }

    private struct Slot
    {
        public Entries Writers;
        public Entries Readers;
        public bool Untracked;
        // The pass of Replace that last handled the slot.
        public int Visited;
    }

    // One slot's writers, in ascending position, or its readers: inline while there is one, in a list from the second.
    private struct Entries
    {
        private Entry _one;
        private List<Entry>? _many;
        private int _count;

        public readonly int Count => _count;

        public readonly Entry this[int i] => _many is null ? _one : _many[i];

        public void Add(Entry entry)
        {
            if (_many is not null) _many.Add(entry);
            else if (_count == 0) _one = entry;
            else _many = [_one, entry];
            _count++;
        }

        // Keeps ascending position and one entry per position; false when as many entries as allowed are taken.
        public bool Put(Entry entry, int capacity)
        {
            int at = FirstAtOrAfter(entry.Position);
            if (at < _count && this[at].Position == entry.Position)
            {
                if (_many is null) _one = entry;
                else _many[at] = entry;
                return true;
            }

            if (_count >= capacity) return false;
            if (_many is not null) _many.Insert(at, entry);
            else if (_count == 0) _one = entry;
            else _many = at == 0 ? [entry, _one] : [_one, entry];
            _count++;
            return true;
        }

        public void Remove(int position)
        {
            if (_many is null)
            {
                if (_count == 1 && _one.Position == position) _count = 0;
                return;
            }

            for (int i = _many.Count - 1; i >= 0; i--)
            {
                if (_many[i].Position == position) _many.RemoveAt(i);
            }

            _count = _many.Count;
        }

        public void Clear()
        {
            _many = null;
            _count = 0;
        }

        public readonly int FirstAtOrAfter(int position)
        {
            int low = 0, high = _count;
            while (low < high)
            {
                int mid = (low + high) >>> 1;
                if (this[mid].Position < position) low = mid + 1;
                else high = mid;
            }

            return low;
        }
    }

    // The slots a footprint's storage effects or reported writes write, with where each write is in them.
    private struct WrittenSlots(TransactionFootprint? footprint, ReadOnlyMemory<(StorageCell Cell, UInt256 Value)> executed)
    {
        private int _index = -1;

        public (StorageCell Cell, int Index) Current { get; private set; }

        public readonly WrittenSlots GetEnumerator() => this;

        public bool MoveNext()
        {
            if (footprint is not null)
            {
                ReadOnlySpan<StateEffect> effects = footprint.Effects;
                while (++_index < effects.Length)
                {
                    ref readonly StateEffect effect = ref effects[_index];
                    if (effect.Kind != EffectKind.SetStorage) continue;
                    Current = (effect.Cell, _index);
                    return true;
                }

                return false;
            }

            if (++_index >= executed.Length) return false;
            Current = (executed.Span[_index].Cell, _index);
            return true;
        }
    }
}
