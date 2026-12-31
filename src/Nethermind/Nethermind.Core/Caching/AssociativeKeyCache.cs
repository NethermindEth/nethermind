// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Nethermind.Core.Collections;
using static Nethermind.Core.Caching.SeqlockHeader;

namespace Nethermind.Core.Caching;

/// <summary>
/// Key-only variant of <see cref="AssociativeCache{TKey,TValue}"/>.
/// 8-way set-associative cache with lock-free reads and 3-random eviction.
/// See <see cref="AssociativeCache{TKey,TValue}"/> for full design notes and tradeoff comparison.
/// </summary>
public sealed partial class AssociativeKeyCache<TKey>
    where TKey : struct, IHash64bit<TKey>
{
    private const int Ways = 8;
    private const int WayShift = 3;

    private readonly long[] _headers;
    private readonly long[] _tickers;
    private readonly TKey[] _keys;
    private readonly int _setMask;
    private readonly int _setCount;
    private readonly int _hashShift;
    private readonly int[] _setGates;
    private long _epochAndCount;

    public int Count => ReadCount(ref _epochAndCount);

    public AssociativeKeyCache(int maxCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)maxCapacity, MaxCapacity);

        if (maxCapacity == 0)
        {
            _headers = [];
            _tickers = [];
            _keys = [];
            _setGates = [];
            _setMask = 0;
            _setCount = 0;
            return;
        }
        _setCount = (int)BitOperations.RoundUpToPowerOf2((uint)((maxCapacity + Ways - 1) / Ways));
        _setMask = _setCount - 1;
        _hashShift = BitOperations.Log2((uint)_setCount);
        int totalSlots = _setCount * Ways;
        _headers = new long[totalSlots];
        _tickers = new long[totalSlots];
        _keys = new TKey[totalSlots];
        // Gate integers are packed (16 per cache line). Writers to different sets on the same
        // cache line cause false sharing, but writes are infrequent relative to lock-free reads,
        // so the memory cost of 64-byte padding per gate is not justified for current usage.
        _setGates = new int[_setCount];
    }

    /// <summary>Lookup that refreshes the eviction ticker on hit.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Get(in TKey key) => GetCore<OnFlag>(in key);

    /// <summary>Lookup without refreshing the eviction ticker. Use for Set-then-Get patterns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool GetNoRefresh(in TKey key) => GetCore<OffFlag>(in key);

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool GetCore<TRefreshTicker>(in TKey key)
        where TRefreshTicker : struct, IFlag
    {
        if (_setCount == 0) return false;

        long hashCode = key.GetHashCode64();
        int setIndex = (int)hashCode & _setMask;
        int baseIdx = setIndex << WayShift;

        long epochTag = ReadEpoch(ref _epochAndCount);
        long hashPart = ExtractHashPart(hashCode, _hashShift);
        long expectedTag = epochTag | hashPart | OccupiedBit;
        const long UnlockedTagMask = TagMask | LockMarker;

        ref long setHeaders = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_headers), baseIdx);

        if (Avx512F.IsSupported || Avx2.IsSupported)
        {
            uint mask = FindMatchingWaysX86(ref setHeaders, expectedTag, UnlockedTagMask);
            while (mask != 0)
            {
                int i = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                ref long headerRef = ref Unsafe.Add(ref setHeaders, i);
                long h1 = Volatile.Read(ref headerRef);
                if ((h1 & UnlockedTagMask) != expectedTag) continue;
                if (TryReadMatchedWay<TRefreshTicker>(ref headerRef, h1, baseIdx, i, in key))
                    return true;
            }
            return false;
        }

        if (AdvSimd.Arm64.IsSupported)
        {
            ulong byteMask = FindMatchingWaysArm64(ref setHeaders, expectedTag, UnlockedTagMask);
            while (byteMask != 0)
            {
                int shift = BitOperations.TrailingZeroCount(byteMask);
                byteMask ^= 0xFFUL << shift;
                int i = shift >> 3;
                ref long headerRef = ref Unsafe.Add(ref setHeaders, i);
                long h1 = Volatile.Read(ref headerRef);
                if ((h1 & UnlockedTagMask) != expectedTag) continue;
                if (TryReadMatchedWay<TRefreshTicker>(ref headerRef, h1, baseIdx, i, in key))
                    return true;
            }
            return false;
        }

        for (int i = 0; i < Ways; i++)
        {
            ref long headerRef = ref Unsafe.Add(ref setHeaders, i);
            long h1 = Volatile.Read(ref headerRef);
            if ((h1 & UnlockedTagMask) != expectedTag) continue;
            if (TryReadMatchedWay<TRefreshTicker>(ref headerRef, h1, baseIdx, i, in key))
                return true;
        }

        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadMatchedWay<TRefreshTicker>(ref long headerRef, long h1, int baseIdx, int way, in TKey key)
        where TRefreshTicker : struct, IFlag
    {
        TKey storedKey = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_keys), baseIdx + way);
        if (!Sse.IsSupported) Interlocked.MemoryBarrier();

        long h2 = Volatile.Read(ref headerRef);
        if (h1 != h2 || !storedKey.Equals(in key)) return false;

        if (TRefreshTicker.IsActive)
        {
            ref long setTickers = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tickers), baseIdx);
            ref long tickerRef = ref Unsafe.Add(ref setTickers, way);
            bool newest = false;
            CheckNewestInSet(ref setTickers, way, tickerRef, ref newest);
            if (!newest) tickerRef = Stopwatch.GetTimestamp();
        }
        return true;
    }

    public bool Set(in TKey key)
    {
        if (_setCount == 0) return true;

        long hashCode = key.GetHashCode64();
        int setIndex = (int)hashCode & _setMask;
        int baseIdx = setIndex << WayShift;
        long hashPart = ExtractHashPart(hashCode, _hashShift);

        ref int gate = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_setGates), setIndex);
        AcquireGate(ref gate);
        try
        {
            return SetCore(in key, baseIdx, hashPart);
        }
        finally
        {
            ReleaseGate(ref gate);
        }
    }

    private bool SetCore(in TKey key, int baseIdx, long hashPart)
    {
        ref long setHeaders = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_headers), baseIdx);
        ref long setTickers = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tickers), baseIdx);
        ref TKey setKeys = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_keys), baseIdx);

        // Retry with fresh epoch if Clear() races at any point — never drop an insert.
        while (true)
        {
            long epochTag = ReadEpoch(ref _epochAndCount);
            long tagToStore = epochTag | hashPart | OccupiedBit;
            long epochOccTag = epochTag | OccupiedBit;

            int bestEmpty = -1;
            int bestStale = -1;

            for (int i = 0; i < Ways; i++)
            {
                ref long headerRef = ref Unsafe.Add(ref setHeaders, i);
                long h = Volatile.Read(ref headerRef);

                bool occupied = (h & OccupiedBit) != 0;
                bool currentEpoch = (h & EpochMask) == epochTag;

                if (occupied && currentEpoch)
                {
                    if ((h & HashMask) == hashPart && Unsafe.Add(ref setKeys, i).Equals(in key))
                    {
                        // Key already present — just refresh the eviction ticker.
                        // Unlike AssociativeCache.SetCore (which calls WriteEntry to update the value),
                        // the key-only variant has nothing to write, so a bare ticker store suffices.
                        // The seqlock header is unchanged, which is correct: readers see a stable entry.
                        Unsafe.Add(ref setTickers, i) = Stopwatch.GetTimestamp();
                        return false;
                    }
                }
                else if (!occupied && bestEmpty < 0)
                {
                    bestEmpty = i;
                }
                else if (occupied && !currentEpoch && bestStale < 0)
                {
                    bestStale = i;
                }
            }

            if (ReadEpoch(ref _epochAndCount) != epochTag) continue;

            long timestamp = Stopwatch.GetTimestamp();
            int target = bestEmpty >= 0
                ? bestEmpty
                : bestStale >= 0
                    ? bestStale
                    : Pick3RandomEvictEntry(ref setTickers, timestamp, ++_evictProbe);

            ref long targetHeader = ref Unsafe.Add(ref setHeaders, target);
            long existing = Volatile.Read(ref targetHeader);

            bool evictingLive = (existing & EpochOccMask) == epochOccTag;

            WriteEntry(ref targetHeader, ref Unsafe.Add(ref setTickers, target), ref Unsafe.Add(ref setKeys, target), existing, in key, tagToStore, timestamp);
            if (!evictingLive) AdjustCountIfEpoch(ref _epochAndCount, epochTag, 1);

            // Final check: if Clear() raced after the write, the entry has a stale epoch
            // tag and is invisible to readers. AdjustCountIfEpoch already skipped the
            // count update (epoch mismatch). Retry to write with the current epoch.
            if (ReadEpoch(ref _epochAndCount) != epochTag) continue;

            return true;
        }
    }

    public bool Delete(in TKey key)
    {
        if (_setCount == 0) return false;

        long hashCode = key.GetHashCode64();
        int setIndex = (int)hashCode & _setMask;
        int baseIdx = setIndex << WayShift;
        long hashPart = ExtractHashPart(hashCode, _hashShift);

        ref int gate = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_setGates), setIndex);
        AcquireGate(ref gate);
        try
        {
            return DeleteCore(in key, baseIdx, hashPart);
        }
        finally
        {
            ReleaseGate(ref gate);
        }
    }

    private bool DeleteCore(in TKey key, int baseIdx, long hashPart)
    {
        long epochTag = ReadEpoch(ref _epochAndCount);
        long expectedTag = epochTag | hashPart | OccupiedBit;
        ref long setHeaders = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_headers), baseIdx);
        ref TKey setKeys = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_keys), baseIdx);

        for (int i = 0; i < Ways; i++)
        {
            ref long headerRef = ref Unsafe.Add(ref setHeaders, i);
            long h = Volatile.Read(ref headerRef);

            if ((h & TagMask) != expectedTag) continue;

            ref TKey storedKey = ref Unsafe.Add(ref setKeys, i);
            if (storedKey.Equals(in key))
            {
                long newSeq = ((h & SeqMask) + SeqInc) & SeqMask;
                long lockedHeader = (h & EpochMask) | newSeq | LockMarker;

                Volatile.Write(ref headerRef, lockedHeader);
                if (!Sse.IsSupported) Interlocked.MemoryBarrier();

                storedKey = default;
                Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_tickers), baseIdx + i) = 0;

                Volatile.Write(ref headerRef, (h & EpochMask) | newSeq);

                AdjustCountIfEpoch(ref _epochAndCount, epochTag, -1);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Logically invalidates all entries via an epoch bump.
    /// When <paramref name="releaseReferences"/> is true (the default) and <typeparamref name="TKey"/>
    /// contains references, also walks each set under its gate to null out Key fields (O(n)).
    /// Otherwise the clear is amortized O(1): once per 16,384 clears it walks every set (O(n))
    /// so that no entry outlives half of the epoch range.
    /// Pass false on hot paths where the amortized O(1) clear is preferred and stale GC roots are acceptable.
    /// </summary>
    public void Clear(bool releaseReferences = true)
    {
        if (_setCount != 0)
        {
            long currentEpoch = ClearEpochAndCount(ref _epochAndCount);

            if ((releaseReferences && RuntimeHelpers.IsReferenceOrContainsReferences<TKey>()) || IsSweepEpoch(currentEpoch))
            {
                ClearEntries(currentEpoch);
            }
        }
    }

    /// <remarks>
    /// Only wipes entries strictly older than <paramref name="currentEpoch"/>. A concurrent
    /// <c>Clear()</c> can publish a newer epoch mid-walk; those future-epoch slots are live
    /// and must be preserved — wiping them would drop a just-committed <see cref="Set"/> and
    /// strand its <c>+1</c> in <c>_epochAndCount</c>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ClearEntries(long currentEpoch)
    {
        ref long headers = ref MemoryMarshal.GetArrayDataReference(_headers);
        ref long tickers = ref MemoryMarshal.GetArrayDataReference(_tickers);
        ref TKey keys = ref MemoryMarshal.GetArrayDataReference(_keys);
        ref int gates = ref MemoryMarshal.GetArrayDataReference(_setGates);

        for (int s = 0; s < _setCount; s++)
        {
            ref int gate = ref Unsafe.Add(ref gates, s);
            AcquireGate(ref gate);
            try
            {
                int baseIdx = s << WayShift;
                for (int i = 0; i < Ways; i++)
                {
                    ref long headerRef = ref Unsafe.Add(ref headers, baseIdx + i);
                    long h = Volatile.Read(ref headerRef);

                    if ((h & OccupiedBit) == 0) continue;
                    if (!IsEpochOlderThan(h & EpochMask, currentEpoch)) continue;

                    // Seqlock write: lock → null Key → unlock (clears OccupiedBit)
                    long newSeq = ((h & SeqMask) + SeqInc) & SeqMask;
                    Volatile.Write(ref headerRef, (h & EpochMask) | newSeq | LockMarker);
                    if (!Sse.IsSupported) Interlocked.MemoryBarrier();

                    Unsafe.Add(ref keys, baseIdx + i) = default;
                    Unsafe.Add(ref tickers, baseIdx + i) = 0;

                    Volatile.Write(ref headerRef, (h & EpochMask) | newSeq);
                }
            }
            finally
            {
                ReleaseGate(ref gate);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(in TKey key) => Get(in key);

    // The recency stamp is a poor sample seed on a coarse clock: two inserts into one set inside a
    // single tick would sample the same three ways and tie on Ticker, and the tie breaks to the
    // first, so a same-tick burst keeps evicting one way. A thread-local probe counter varies the
    // sample per call without reintroducing a shared write. It seeds only the choice of ways; the
    // stamp written into the entry is still the raw timestamp.
    [ThreadStatic] private static int _evictProbe;

    /// <summary>
    /// Sets <paramref name="newest"/> when <paramref name="ticker"/> is newer than every other ticker in the set, so
    /// refreshing the entry at <paramref name="way"/> cannot change its rank; a tie is not newest.
    /// </summary>
    /// <remarks>
    /// Implemented only for the host, where a refresh's clock read and ticker write are what threads hitting one entry
    /// contend on. The zkEVM guest runs single-threaded, where the scan only adds work, so without an implementation the
    /// compiler drops the call and every hit refreshes.
    /// </remarks>
    static partial void CheckNewestInSet(ref long setTickers, int way, long ticker, ref bool newest);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Pick3RandomEvictEntry(ref long setTickers, long now, int probe)
    {
        (int a, int b, int c) = Pick3Indices(now + probe);

        long ta = Unsafe.Add(ref setTickers, a);
        long tb = Unsafe.Add(ref setTickers, b);
        long tc = Unsafe.Add(ref setTickers, c);

        return Pick3RandomEvict(ta, tb, tc, a, b, c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteEntry(ref long header, ref long tickerSlot, ref TKey keySlot, long existing, in TKey key, long tagToStore, long ticker)
    {
        long newSeq = ((existing & SeqMask) + SeqInc) & SeqMask;
        long lockedHeader = tagToStore | newSeq | LockMarker;

        // STLR on ARM64 is release-only: subsequent stores can move before it.
        // Barrier ensures Key/Ticker stores stay after the lock.
        Volatile.Write(ref header, lockedHeader);
        if (!Sse.IsSupported) Interlocked.MemoryBarrier();

        keySlot = key;
        tickerSlot = ticker;

        Volatile.Write(ref header, tagToStore | newSeq);
    }
}
