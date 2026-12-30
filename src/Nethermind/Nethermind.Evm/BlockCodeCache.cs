// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

/// <summary>An <see cref="ICodeCache"/> that also keeps the code a block loads until <see cref="ClearBlock"/>.</summary>
/// <remarks>
/// A warm CALL costs 100 gas whatever the size of the code, so a block can call more distinct large contracts, round
/// and round, than the process-wide cache holds; each call would then read and analyse its code again. Code loaded
/// during the block is kept here, up to a cap on the memory it retains. Past the cap, a running transaction reclaims
/// entries whose latest recorded user is no longer running, including code loaded by warming; evicting what running
/// transactions use instead would miss on every load of a cycle over a set larger than the cache. Retention is best
/// effort: a later user that finishes first, or a hit racing a sweep, can leave an earlier running transaction to
/// reload shared code once. Warmth does not outlive a transaction, so each such eviction takes another transaction
/// paying cold access for that code, and earlier transactions cannot fill the cap to leave a later one without retention.
/// The process-wide cache is probed first, so a block it serves pays nothing here.
/// </remarks>
public sealed partial class BlockCodeCache : ICodeCache
{
    /// <summary>The default cap on retained memory: about 14k contracts of 64 KiB.</summary>
    public static readonly long DefaultMaxBytes = 1.GiB;

    /// <summary>Charged per entry on top of its code and jump-destination bitmap: the objects, padding and dictionary entry.</summary>
    internal const int EntryOverheadBytes = 256;

    /// <summary>The transaction executing on this thread, or 0 outside one.</summary>
    [ThreadStatic] private static long _currentTransaction;

    /// <summary>The entries the transactions executing on this thread stamped, in order.</summary>
    [ThreadStatic] private static List<Entry>? _stamped;

    private static long _lastTransaction;

    private readonly ICodeCache _inner;
    private readonly long _maxBytes;
    private readonly Retained _retained;

    /// <param name="inner">The process-wide cache.</param>
    public BlockCodeCache(ICodeCache inner) : this(inner, DefaultMaxBytes) { }

    /// <param name="inner">The process-wide cache.</param>
    /// <param name="maxBytes">The most memory the block's code retains, in bytes.</param>
    public BlockCodeCache(ICodeCache inner, long maxBytes) : this(inner, maxBytes, new Retained()) { }

    private BlockCodeCache(ICodeCache inner, long maxBytes, Retained retained)
    {
        _inner = inner;
        _maxBytes = maxBytes;
        _retained = retained;
    }

    /// <summary>The memory charged for the block's code, in bytes.</summary>
    internal long Bytes => Volatile.Read(ref _retained.Bytes);

    /// <summary>A view of the same block's code that takes code in only while the block retains less than <paramref name="maxBytes"/>.</summary>
    /// <remarks>Lets warming share the block's code without spending the budget of the block's own execution.</remarks>
    public BlockCodeCache WithLimit(long maxBytes) => new(_inner, maxBytes, _retained);

    /// <summary>Marks the calling thread as executing a block transaction until the returned scope is disposed.</summary>
    /// <remarks>Code loaded outside a transaction, as warming does, is kept too, but gives way to a transaction's code past the cap.</remarks>
    public TransactionScope BeginTransaction()
    {
        long transaction = Interlocked.Increment(ref _lastTransaction);
        long previous = _currentTransaction;
        _currentTransaction = transaction;
        return new TransactionScope(this, transaction, previous, (_stamped ??= []).Count);
    }

    public CodeInfo? Get(in ValueHash256 codeHash)
    {
        CodeInfo? codeInfo = _inner.Get(in codeHash);
        if (codeInfo is not null || Volatile.Read(ref _retained.Bytes) == 0 || !_retained.Code.TryGetValue(codeHash, out Entry? entry))
        {
            return codeInfo;
        }

        Record(entry);
        return entry.Code;
    }

    static partial void AddDispatchMapCharge(int codeLength, ref long charge);

    public void Set(in ValueHash256 codeHash, CodeInfo codeInfo)
    {
        _inner.Set(in codeHash, codeInfo);

        // Read the budget before looking up the key. A concurrent load could otherwise fill
        // the cache with this entry between the miss and the budget check, causing a needless eviction.
        long retainedBytes = Volatile.Read(ref _retained.Bytes);
        if (_retained.Code.TryGetValue(codeHash, out Entry? loaded))
        {
            Record(loaded);
            return;
        }

        // Racing loads may each pass the check, overshooting the cap by at most one code per thread.
        long charge = codeInfo.CodeLength + (codeInfo.CodeLength >> 3) + EntryOverheadBytes;
        AddDispatchMapCharge(codeInfo.CodeLength, ref charge);
        long transaction = _currentTransaction;
        if (retainedBytes + charge > _maxBytes && (transaction == 0 || !_retained.TryMakeRoom(charge, _maxBytes)))
        {
            return;
        }

        Entry entry = new(codeHash, codeInfo, charge, transaction, _retained.Block);
        loaded = _retained.Code.GetOrAdd(codeHash, entry);
        if (ReferenceEquals(loaded, entry))
        {
            Interlocked.Add(ref _retained.Bytes, charge);
            if (transaction == 0) _retained.Enqueue(entry);
            else _stamped!.Add(entry);
        }
        else
        {
            Record(loaded);
        }
    }

    private static void Record(Entry entry)
    {
        long transaction = _currentTransaction;
        if (transaction != 0 && entry.Transaction != transaction)
        {
            entry.Transaction = transaction;
            _stamped!.Add(entry);
        }
    }

    /// <summary>Drops the code kept for the block, for every view of it.</summary>
    public void ClearBlock()
    {
        _retained.ClearEvictable();
        _retained.Code.Clear();
        Volatile.Write(ref _retained.Bytes, 0);
    }

    public void Clear()
    {
        ClearBlock();
        _inner.Clear();
    }

    private void EndTransaction(long transaction, long previous, int firstStamp)
    {
        _currentTransaction = previous;
        List<Entry> stamped = _stamped!;
        _retained.Enqueue(stamped, firstStamp, transaction);
        stamped.RemoveRange(firstStamp, stamped.Count - firstStamp);
    }

    public readonly struct TransactionScope : IDisposable
    {
        private readonly BlockCodeCache _cache;
        private readonly long _transaction;
        private readonly long _previous;
        private readonly int _firstStamp;

        internal TransactionScope(BlockCodeCache cache, long transaction, long previous, int firstStamp)
        {
            _cache = cache;
            _transaction = transaction;
            _previous = previous;
            _firstStamp = firstStamp;
        }

        public void Dispose() => _cache.EndTransaction(_transaction, _previous, _firstStamp);
    }

    private sealed class Entry(in ValueHash256 hash, CodeInfo code, long charge, long transaction, object block)
    {
        public readonly ValueHash256 Hash = hash;
        public readonly CodeInfo Code = code;
        public readonly long Charge = charge;
        // The queue lock protects this marker. An entry selected for eviction no longer belongs to the block.
        public object? Block = block;

        /// <summary>The latest transaction to use the code, or 0 if only code outside a transaction has.</summary>
        public long Transaction = transaction;

        /// <summary>The stamp of the entry's latest queued copy.</summary>
        public long Queued;
    }

    private sealed class Retained
    {
        // Clear retains every lock added on growth. Keep the stripe count fixed across blocks.
        public readonly ConcurrentDictionary<ValueHash256, Entry> Code =
            new(concurrencyLevel: Math.Max(Environment.ProcessorCount, 16), capacity: 1_024);

        /// <summary>Entries with the stamp each had when its user finished, or 0 when loaded outside a transaction, oldest first from <see cref="_evictableHead"/>.</summary>
        /// <remarks>
        /// A copy whose stamp is still the entry's latest has no running user, as only finished transactions queue
        /// copies. A later stamp makes the copy stale, and the later user queues its own when it finishes, so each stamp
        /// is visited once however many sweeps run, and code is evicted by its latest use. The list keeps its storage
        /// across blocks, so queuing allocates nothing once it has grown to a block's stamps.
        /// </remarks>
        private readonly List<(Entry Entry, long Stamp)> _evictable = [];

        private readonly Lock _sweepLock = new();
        private int _evictableHead;
        private object _block = new();
        public long Bytes;

        /// <summary>Identifies this cache's block until its code is cleared.</summary>
        public object Block => Volatile.Read(ref _block);

        /// <summary>Queues an entry loaded outside a transaction.</summary>
        public void Enqueue(Entry entry)
        {
            lock (_evictable)
            {
                // A transaction can stamp and even evict a warmer's entry before the warmer queues it.
                if (entry.Block == _block && entry.Transaction == 0) _evictable.Add((entry, 0));
            }
        }

        /// <summary>Queues the entries a finished transaction stamped from <paramref name="first"/> on.</summary>
        public void Enqueue(List<Entry> stamped, int first, long transaction)
        {
            if (first == stamped.Count) return;
            lock (_evictable)
            {
                for (int i = first; i < stamped.Count; i++)
                {
                    // Queuing would only keep alive an entry this queue cannot evict: one of a block cleared while the
                    // transaction ran, or of another cache. One a later transaction stamped since is that one's to queue.
                    // One the transaction stamped again after another did is in the batch twice, and is queued once.
                    Entry entry = stamped[i];
                    if (entry.Block == _block && entry.Transaction == transaction && entry.Queued != transaction)
                    {
                        entry.Queued = transaction;
                        _evictable.Add((entry, transaction));
                    }
                }
            }
        }

        public void ClearEvictable()
        {
            lock (_evictable)
            {
                Volatile.Write(ref _block, new object());
                _evictable.Clear();
                _evictableHead = 0;
            }
        }

        private Entry? DequeueEvictable()
        {
            lock (_evictable)
            {
                while (_evictableHead < _evictable.Count)
                {
                    (Entry entry, long stamp) = _evictable[_evictableHead];
                    _evictable[_evictableHead++] = default;
                    if (_evictableHead == _evictable.Count)
                    {
                        _evictable.Clear();
                        _evictableHead = 0;
                    }

                    if (entry.Transaction == stamp)
                    {
                        // A hit racing removal can still stamp this entry. Prevent it from queuing the evicted code again.
                        entry.Block = null;
                        return entry;
                    }
                }

                return null;
            }
        }

        /// <summary>Evicts queued entries whose latest user has finished, oldest first, until <paramref name="charge"/> fits.</summary>
        /// <returns>Whether <paramref name="charge"/> now fits under <paramref name="maxBytes"/>.</returns>
        public bool TryMakeRoom(long charge, long maxBytes)
        {
            if (charge > maxBytes || !_sweepLock.TryEnter()) return false;
            try
            {
                while (Volatile.Read(ref Bytes) + charge > maxBytes && DequeueEvictable() is { } entry)
                {
                    if (Code.TryRemove(new KeyValuePair<ValueHash256, Entry>(entry.Hash, entry)))
                    {
                        Interlocked.Add(ref Bytes, -entry.Charge);
                    }
                }

                return Volatile.Read(ref Bytes) + charge <= maxBytes;
            }
            finally
            {
                _sweepLock.Exit();
            }
        }
    }
}
