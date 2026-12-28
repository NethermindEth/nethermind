// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Nethermind.Core.Caching;

namespace Nethermind.Core.Collections;

/// <summary>
/// A high-performance 2-way skew-associative cache using a seqlock-style header per entry.
///
/// Design goals:
/// - Lock-free reads (seqlock pattern) - readers never take locks.
/// - Best-effort writes - writers skip on contention.
/// - Amortized O(1) logical Clear() via a global epoch (no per-entry zeroing on most calls). Once per 65,536
///   clears the epoch wraps and that Clear() empties every entry (O(n)). Cleared entries keep referencing their
///   key and value until the slot is written again, so a cache sized for its working set holds that working
///   set alive whether or not it has been cleared.
/// - 2-way skew-associative: each way uses independent hash bits for set indexing,
///   breaking correlation between ways ("power of two choices"). Keys that collide
///   in way 0 scatter to different sets in way 1, virtually eliminating conflict misses.
///
/// Hash bit partitioning (64-bit hash) for a cache with setsBits set-index bits
/// (<see cref="DefaultSetsBits"/> unless specified, at most <see cref="MaxSetsBits"/>):
///   Bits 0..setsBits-1: way 0 set index (bits 0-13 at the default size)
///   Bits 22-41: hash signature stored in header (20 bits)
///   Bits 42..41+setsBits: way 1 set index (bits 42-55 at the default size, independent from way 0)
///
/// Header layout (64-bit), shared with the associative caches (<see cref="SeqlockHeader"/>):
/// [Lock:1][Epoch:16][Hash:20][Seq:26][Occ:1]
/// - Lock (bit 63): set during writes - readers retry/miss
/// - Epoch (bits 47-62): global epoch tag - changes on Clear()
/// - Hash  (bits 27-46): per-bucket hash signature (20 bits)
/// - Seq   (bits  1-26): per-entry sequence counter (26 bits) - increments on every successful write
/// - Occ   (bit   0): occupied flag - set when slot contains valid data (value may still be null)
///
/// Array layout: [way0_set0..way0_setN, way1_set0..way1_setN] (split, not interleaved).
/// </summary>
/// <remarks>
/// Entry sequences wrap after 2^26 writes without clearing the cache. Validation assumes that fewer than
/// 2^26 publications to the same entry occur between observing its header and rechecking it or acquiring
/// its write lock. The 16-bit epoch wraps after 65,536 clears; the clear that wraps it empties every entry
/// first (see <see cref="Clear"/>), so a stale entry never looks current.
/// </remarks>
/// <typeparam name="TKey">The key type (struct implementing IHash64bit)</typeparam>
/// <typeparam name="TValue">The cached value type; null and default values are allowed.</typeparam>
public sealed class SeqlockCache<TKey, TValue>
    where TKey : struct, IHash64bit<TKey>
{
    /// <summary>
    /// Default number of set-index bits: 16384 sets × 2 ways = 32768 total entries.
    /// </summary>
    public const int DefaultSetsBits = 14;

    /// <summary>
    /// Upper bound keeping the way 0 index (bits 0..setsBits-1), hash signature (bits 22-41) and
    /// way 1 index (bits 42..41+setsBits) independent.
    /// </summary>
    public const int MaxSetsBits = 20;

    /// <summary>Number of sets per way. Power of 2 for mask operations.</summary>
    private readonly int _sets;
    private readonly int _setMask;

    private const long LockMarker = SeqlockHeader.LockMarker;
    private const int EpochShift = SeqlockHeader.EpochShift;
    private const long EpochMask = SeqlockHeader.EpochMask;
    private const long HashMask = SeqlockHeader.HashMask;
    private const long SeqMask = SeqlockHeader.SeqMask;
    private const long SeqInc = SeqlockHeader.SeqInc;
    private const long OccupiedBit = SeqlockHeader.OccupiedBit;

    // The lowest signature bit, used to pick a way when both are live.
    private const long WayPickBit = 1L << SeqlockHeader.HashFieldShift;

    // Mask of all "identity" bits for an entry, excluding Lock and Seq.
    private const long TagMask = EpochMask | HashMask | OccupiedBit;

    // Mask for checking if an entry is live in the current epoch.
    private const long EpochOccMask = EpochMask | OccupiedBit;

    // Way 0 uses at most bits 0..MaxSetsBits-1; the hash signature needs independent bits.
    // Shifting left by 5 maps original bits 22-41 to header bits 27-46, avoiding overlap with both ways
    // at any allowed set width.
    private const int HashShift = 5;

    // Way 1 uses at most bits 42..41+MaxSetsBits of the original hash (completely independent
    // from way 0's low bits and from the signature bits 22-41).
    private const int Way1Shift = 42;

    /// <summary>
    /// Array of entries: [way0_set0..way0_setN, way1_set0..way1_setN].
    /// Split layout ensures each way is a contiguous block for better prefetch behavior.
    /// </summary>
    private readonly Entry[] _entries;

    /// <summary>
    /// Pre-shifted epoch tag, or an unmatchable sentinel while the clear that wraps the epoch empties the entries.
    /// Readers use this directly to avoid shift/mask in the hot path.
    /// </summary>
    private long _shiftedEpoch;

    public SeqlockCache() : this(DefaultSetsBits)
    {
    }

    /// <summary>
    /// Creates a cache with 2^<paramref name="setsBits"/> sets per way (total entries = 2^(setsBits+1),
    /// allocated upfront). Size to the expected working set — capacity evictions turn repeat reads
    /// into backing-store reads.
    /// </summary>
    /// <param name="setsBits">Number of set-index bits, between 1 and <see cref="MaxSetsBits"/>.</param>
    public SeqlockCache(int setsBits)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(setsBits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(setsBits, MaxSetsBits);
        _sets = 1 << setsBits;
        _setMask = _sets - 1;
        _entries = new Entry[_sets << 1]; // sets * 2 ways
        _shiftedEpoch = 0;
    }

    /// <summary>
    /// Tries to get a value from the cache using a seqlock pattern (lock-free reads).
    /// Checks both ways of the target set for the key.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(in TKey key, out TValue? value)
    {
        long hashCode = key.GetHashCode64();
        int idx0 = (int)hashCode & _setMask;
        int idx1 = _sets + ((int)(hashCode >> Way1Shift) & _setMask);

        long epochTag = Volatile.Read(ref _shiftedEpoch);
        long hashPart = (hashCode << HashShift) & HashMask;
        long expectedTag = epochTag | hashPart | OccupiedBit;

        ref Entry entries = ref MemoryMarshal.GetArrayDataReference(_entries);

        // === Way 0 ===
        ref Entry e0 = ref Unsafe.Add(ref entries, idx0);
        long h1 = Volatile.Read(ref e0.HashEpochSeqLock);

        if ((h1 & (TagMask | LockMarker)) == expectedTag)
        {
            TKey storedKey = e0.Key;
            TValue? storedValue = e0.Value;
            // Keep the trailing re-read after the Key/Value loads. The header read above is a load-acquire, which
            // already stops those loads moving in front of it, so only this side needs a fence.
            Volatile.ReadBarrier();

            long h2 = Volatile.Read(ref e0.HashEpochSeqLock);
            if (h1 == h2 && storedKey.Equals(in key))
            {
                value = storedValue;
                return true;
            }
        }

        // === Way 1 ===
        ref Entry e1 = ref Unsafe.Add(ref entries, idx1);
        long w1 = Volatile.Read(ref e1.HashEpochSeqLock);

        if ((w1 & (TagMask | LockMarker)) == expectedTag)
        {
            TKey storedKey = e1.Key;
            TValue? storedValue = e1.Value;
            Volatile.ReadBarrier();

            long w2 = Volatile.Read(ref e1.HashEpochSeqLock);
            if (w1 == w2 && storedKey.Equals(in key))
            {
                value = storedValue;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>Starts loading the two entries <paramref name="key"/> can occupy into the CPU caches, for a lookup soon after.</summary>
    /// <remarks>A table larger than the last-level cache makes the first lookup of a key a memory read; a prefetch overlaps it with other work.</remarks>
    public void Prefetch(in TKey key)
    {
        if (!Sse.IsSupported) return;
        long hashCode = key.GetHashCode64();
        ref Entry entries = ref MemoryMarshal.GetArrayDataReference(_entries);
        // The mask confines each index to its half of _entries.
        PrefetchEntry(ref Unsafe.Add(ref entries, (int)hashCode & _setMask));
        PrefetchEntry(ref Unsafe.Add(ref entries, _sets + ((int)(hashCode >> Way1Shift) & _setMask)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void PrefetchEntry(ref Entry entry)
    {
        // Only hint addresses inside this entry. Its value can span cache lines beyond the header.
        const int LineSize = 64;
        byte* start = (byte*)Unsafe.AsPointer(ref entry);
        Sse.Prefetch0(start);
        int nextLine = LineSize - (int)((nuint)start & (LineSize - 1));
        for (int offset = nextLine; offset < Unsafe.SizeOf<Entry>(); offset += LineSize)
            Sse.Prefetch0(start + offset);
    }

    /// <summary>
    /// Delegate-based factory that avoids copying large keys (passes by in).
    /// Prefer this over Func&lt;TKey, TValue?&gt; when TKey is big (eg 48 bytes).
    /// </summary>
    public delegate TValue? ValueFactory(in TKey key);

    /// <summary>
    /// Delegate-based factory with state parameter to avoid closure/delegate allocations.
    /// Cache the delegate in a static field and pass instance state via <paramref name="state"/>.
    /// </summary>
    public delegate TValue? ValueFactory<TState>(in TKey key, TState state);

    /// <summary>
    /// Gets a value from the cache, or adds it using the factory if not present.
    /// Delegates to the state-based overload to avoid code duplication.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TValue? GetOrAdd(in TKey key, ValueFactory valueFactory)
        => GetOrAdd(in key, valueFactory, static (in TKey k, ValueFactory f) => f(in k));

    /// <summary>
    /// Gets a value from the cache, or adds it using the factory with state if not present.
    /// Use this overload to avoid per-call delegate allocations by passing a static method
    /// and the required state separately.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TValue? GetOrAdd<TState>(in TKey key, TState state, ValueFactory<TState> valueFactory)
    {
        long hashCode = key.GetHashCode64();
        int idx0 = (int)hashCode & _setMask;
        int idx1 = _sets + ((int)(hashCode >> Way1Shift) & _setMask);
        long hashPart = (hashCode << HashShift) & HashMask;

        if (TryGetValueCore(in key, idx0, idx1, hashPart, out TValue? value))
        {
            return value;
        }

        return GetOrAddMiss(in key, state, valueFactory, idx0, idx1, hashPart);
    }

    /// <summary>
    /// Cold path for GetOrAdd: invokes factory and stores the result.
    /// Kept out-of-line so the hot path (cache hit) compiles to a lean method body
    /// with minimal register saves and stack frame.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TValue? GetOrAddMiss<TState>(in TKey key, TState state, ValueFactory<TState> valueFactory, int idx0, int idx1, long hashPart)
    {
        TValue? value = valueFactory(in key, state);
        SetCore(in key, value, idx0, idx1, hashPart);
        return value;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetValueCore(in TKey key, int idx0, int idx1, long hashPart, out TValue? value)
    {
        long epochTag = Volatile.Read(ref _shiftedEpoch);
        long expectedTag = epochTag | hashPart | OccupiedBit;

        ref Entry entries = ref MemoryMarshal.GetArrayDataReference(_entries);

        // Way 0
        ref Entry e0 = ref Unsafe.Add(ref entries, idx0);
        long h1 = Volatile.Read(ref e0.HashEpochSeqLock);

        if ((h1 & (TagMask | LockMarker)) == expectedTag)
        {
            TKey storedKey = e0.Key;
            TValue? storedValue = e0.Value;
            Volatile.ReadBarrier();

            long h2 = Volatile.Read(ref e0.HashEpochSeqLock);
            if (h1 == h2 && storedKey.Equals(in key))
            {
                value = storedValue;
                return true;
            }
        }

        // Way 1
        ref Entry e1 = ref Unsafe.Add(ref entries, idx1);
        long w1 = Volatile.Read(ref e1.HashEpochSeqLock);

        if ((w1 & (TagMask | LockMarker)) == expectedTag)
        {
            TKey storedKey = e1.Key;
            TValue? storedValue = e1.Value;
            Volatile.ReadBarrier();

            long w2 = Volatile.Read(ref e1.HashEpochSeqLock);
            if (w1 == w2 && storedKey.Equals(in key))
            {
                value = storedValue;
                return true;
            }
        }

        value = default;
        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetCore(in TKey key, in TValue? value, int idx0, int idx1, long hashPart)
    {
        long epochTag = Volatile.Read(ref _shiftedEpoch);
        long tagToStore = epochTag | hashPart | OccupiedBit;
        long epochOccTag = epochTag | OccupiedBit;

        ref Entry entries = ref MemoryMarshal.GetArrayDataReference(_entries);
        ref Entry e0 = ref Unsafe.Add(ref entries, idx0);

        long h0 = Volatile.Read(ref e0.HashEpochSeqLock);

        // === Way 0: check for matching key ===
        if (h0 >= 0 && (h0 & TagMask) == tagToStore)
        {
            TKey k0 = e0.Key;
            TValue? v0 = e0.Value;
            Volatile.ReadBarrier();

            long h0_2 = Volatile.Read(ref e0.HashEpochSeqLock);
            if (h0 == h0_2 && k0.Equals(in key))
            {
                if (SameValue(in v0, in value)) return;
                WriteEntry(ref e0, h0_2, in key, value, tagToStore, keyMatches: true);
                return;
            }
            h0 = h0_2;
        }

        // === Way 1: check for matching key ===
        ref Entry e1 = ref Unsafe.Add(ref entries, idx1);
        long h1 = Volatile.Read(ref e1.HashEpochSeqLock);

        if (h1 >= 0 && (h1 & TagMask) == tagToStore)
        {
            TKey k1 = e1.Key;
            TValue? v1 = e1.Value;
            Volatile.ReadBarrier();

            long h1_2 = Volatile.Read(ref e1.HashEpochSeqLock);
            if (h1 == h1_2 && k1.Equals(in key))
            {
                if (SameValue(in v1, in value)) return;
                WriteEntry(ref e1, h1_2, in key, value, tagToStore, keyMatches: true);
                return;
            }
            h1 = h1_2;
        }

        // === Key not in either way. Evict into an available slot. ===
        // Priority: stale/empty unlocked > live (alternating by hash bit) > any unlocked > skip.
        // The decision tree selects which way to evict into, then issues a single WriteEntry call.
        bool h0Live = h0 >= 0 && (h0 & EpochOccMask) == epochOccTag;
        bool h1Live = h1 >= 0 && (h1 & EpochOccMask) == epochOccTag;

        bool pick0;
        if (!h0Live && h0 >= 0) pick0 = true;
        else if (!h1Live && h1 >= 0) pick0 = false;
        else if (h0Live && h1Live) pick0 = (hashPart & WayPickBit) != 0;
        else if (h0 >= 0) pick0 = true;
        else if (h1 >= 0) pick0 = false;
        else return; // both locked, skip

        WriteEntry(
            ref pick0 ? ref e0 : ref e1,
            pick0 ? h0 : h1,
            in key, value, tagToStore);
    }

    /// <summary>
    /// Sets a key-value pair in the cache.
    /// Checks both ways of the target set for an existing key match before evicting.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(in TKey key, in TValue? value)
    {
        long hashCode = key.GetHashCode64();
        int idx0 = (int)hashCode & _setMask;
        int idx1 = _sets + ((int)(hashCode >> Way1Shift) & _setMask);
        long hashPart = (hashCode << HashShift) & HashMask;

        SetCore(in key, value, idx0, idx1, hashPart);
    }

    /// <summary>
    /// Single-writer upsert that is never silently dropped: overwrites every live copy of <paramref name="key"/>
    /// (both ways are checked, since concurrent best-effort writers can leave the same key in both) or inserts
    /// it when absent. Equal value types and identical references are left untouched.
    /// </summary>
    /// <remarks>
    /// The caller must be the only writer. Any observed lock or lost CAS means another writer is live, and the
    /// method reports that instead of waiting for it.
    /// </remarks>
    /// <returns>
    /// <see langword="true"/> when every copy of the key now holds <paramref name="value"/>; <see langword="false"/>
    /// when the write could not complete, in which case a stale copy may remain and the caller must <see cref="Clear"/>.
    /// </returns>
    public bool TrySetExclusive(in TKey key, in TValue? value)
    {
        long hashCode = key.GetHashCode64();
        int idx0 = (int)hashCode & _setMask;
        int idx1 = _sets + ((int)(hashCode >> Way1Shift) & _setMask);
        long hashPart = (hashCode << HashShift) & HashMask;

        long epochTag = Volatile.Read(ref _shiftedEpoch);
        long tagToStore = epochTag | hashPart | OccupiedBit;
        long epochOccTag = epochTag | OccupiedBit;

        ref Entry entries = ref MemoryMarshal.GetArrayDataReference(_entries);
        ref Entry e0 = ref Unsafe.Add(ref entries, idx0);
        ref Entry e1 = ref Unsafe.Add(ref entries, idx1);

        long h0 = Volatile.Read(ref e0.HashEpochSeqLock);
        long h1 = Volatile.Read(ref e1.HashEpochSeqLock);
        if (h0 < 0 || h1 < 0) return false; // locked: another writer is live

        bool inWay0 = (h0 & TagMask) == tagToStore && e0.Key.Equals(in key);
        bool inWay1 = (h1 & TagMask) == tagToStore && e1.Key.Equals(in key);
        if (inWay0 || inWay1)
        {
            bool sameValue = (!inWay0 || SameValue(in e0.Value, in value)) && (!inWay1 || SameValue(in e1.Value, in value));
            Volatile.ReadBarrier();
            if (h0 != Volatile.Read(ref e0.HashEpochSeqLock) || h1 != Volatile.Read(ref e1.HashEpochSeqLock)) return false;
            if (sameValue) return true;
            if (inWay0 && !WriteEntry(ref e0, h0, in key, value, tagToStore, keyMatches: true)) return false;
            return !inWay1 || WriteEntry(ref e1, h1, in key, value, tagToStore, keyMatches: true);
        }

        // Absent: same victim preference as Set (stale/empty first, else alternate by hash bit).
        bool h0Live = (h0 & EpochOccMask) == epochOccTag;
        bool h1Live = (h1 & EpochOccMask) == epochOccTag;
        bool pick0 = !h0Live || (h1Live && (hashPart & WayPickBit) != 0);
        return pick0
            ? WriteEntry(ref e0, h0, in key, value, tagToStore)
            : WriteEntry(ref e1, h1, in key, value, tagToStore);
    }

    /// <summary>
    /// Attempts a CAS-guarded write to a single entry.
    /// Kept out-of-line: the CAS atomic dominates latency, so call overhead is invisible,
    /// while de-duplication reclaims ~350 bytes of inlined copies across SetCore call sites.
    /// </summary>
    /// <returns><see langword="false"/> when contention or exhausted/stale version tags prevent publication.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WriteEntry(ref Entry entry, long existing, in TKey key, in TValue? value, long tagToStore, bool keyMatches = false)
    {
        if (existing < 0) return false; // locked

        // Do not let a delayed writer restore an older epoch or publish after epoch exhaustion.
        if (!keyMatches && ((existing & EpochMask) > (tagToStore & EpochMask) || (tagToStore & SeqMask) != 0)) return false;

        long newSeq = ((existing & SeqMask) + SeqInc) & SeqMask;
        long lockedHeader = tagToStore | newSeq | LockMarker;

        if (Interlocked.CompareExchange(ref entry.HashEpochSeqLock, lockedHeader, existing) != existing)
        {
            return false;
        }

        // A clear that wraps the epoch may have started since the tag was read; publishing the old tag then could
        // leave an entry that looks current again after the wrap, so the lock is given up unchanged.
        if (Volatile.Read(ref _shiftedEpoch) != (tagToStore & EpochMask))
        {
            Volatile.Write(ref entry.HashEpochSeqLock, (existing & ~SeqMask) | newSeq);
            return false;
        }

        // A matching snapshot and successful CAS let the writer retain the stored key.
        if (!keyMatches) entry.Key = key;
        entry.Value = value;

        Volatile.Write(ref entry.HashEpochSeqLock, tagToStore | newSeq);
        return true;
    }

    /// <summary>
    /// Clears all cached entries by incrementing the global epoch tag.
    /// Entries with stale epochs are treated as empty on subsequent lookups.
    /// Amortized O(1): most calls only increment the epoch, but the call after the last epoch tag
    /// (once per 65,536 clears) is O(n).
    /// </summary>
    /// <remarks>
    /// The clear after the last epoch tag empties every entry and starts again at epoch 0. It first publishes an
    /// unmatchable tag, so readers miss and writers do not publish while it runs. It walks the whole cache and spins
    /// on each entry that a writer holds locked, so that one call has O(n) latency.
    /// </remarks>
    public void Clear()
    {
        long oldShifted = Volatile.Read(ref _shiftedEpoch);

        while (true)
        {
            if ((oldShifted & SeqMask) != 0) return;
            long newShifted = oldShifted == EpochMask ? EpochMask | SeqInc : oldShifted + (1L << EpochShift);

            long prev = Interlocked.CompareExchange(ref _shiftedEpoch, newShifted, oldShifted);
            if (prev == oldShifted)
            {
                if (oldShifted == EpochMask) EmptyAndRestartEpochs();
                return;
            }

            oldShifted = prev;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EmptyAndRestartEpochs()
    {
        ref Entry entries = ref MemoryMarshal.GetArrayDataReference(_entries);
        for (int i = 0; i < _entries.Length; i++)
        {
            ref Entry entry = ref Unsafe.Add(ref entries, i);
            SpinWait spin = default;
            while (true)
            {
                long existing = Volatile.Read(ref entry.HashEpochSeqLock);
                long newSeq = ((existing & SeqMask) + SeqInc) & SeqMask;
                if (existing >= 0 && Interlocked.CompareExchange(ref entry.HashEpochSeqLock, newSeq | LockMarker, existing) == existing)
                {
                    entry.Key = default;
                    entry.Value = default;
                    Volatile.Write(ref entry.HashEpochSeqLock, newSeq);
                    break;
                }

                spin.SpinOnce();
            }
        }

        Volatile.Write(ref _shiftedEpoch, 0);
    }

    /// <summary>For tests: the entries the cache holds, read with no regard for concurrent writers.</summary>
    internal List<KeyValuePair<TKey, TValue?>> SnapshotForTests()
    {
        long live = Volatile.Read(ref _shiftedEpoch) | OccupiedBit;
        List<KeyValuePair<TKey, TValue?>> entries = [];
        foreach (Entry entry in _entries)
        {
            if ((entry.HashEpochSeqLock & (EpochOccMask | LockMarker)) == live) entries.Add(new(entry.Key, entry.Value));
        }

        return entries;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SameValue(in TValue? left, in TValue? right) => typeof(TValue).IsValueType
        ? EqualityComparer<TValue>.Default.Equals(left!, right!)
        : ReferenceEquals(left, right);

    /// <summary>
    /// Cache entry struct.
    /// Header is a single 64-bit field to keep the seqlock control word in one atomic unit.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        public long HashEpochSeqLock; // [Lock|Epoch|Hash|Seq|Occ]
        public TKey Key;
        public TValue? Value;
    }
}
