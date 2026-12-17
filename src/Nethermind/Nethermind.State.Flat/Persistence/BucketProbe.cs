// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Probe (not for merge): per-block counts and times of storage node loads and bucket rebuilds, split by warm-up and other threads.</summary>
public static class BucketProbe
{
    [ThreadStatic] public static bool InWarmUp;

    private const int Fields = 12;
    // Per kind (0 warm-up, 1 other): loads, loadTicks, cacheHits, storedHits, rebuildAttempts, rebuildOk, seekTicks, slots, writeNodeTicks, missNoBucket, maxLoadTicks, spare
    private static readonly long[] Counters = new long[2 * Fields];
    private static long _writeSeeks, _writeSeekTicks, _writeKnown, _writeNodes;
    private static readonly long[] Last = new long[2 * Fields + 4];

    public const int Loads = 0, LoadTicks = 1, CacheHits = 2, StoredHits = 3, RebuildAttempts = 4, RebuildOk = 5, SeekTicks = 6, Slots = 7, WriteNodeTicks = 8, MissNoBucket = 9, MaxLoadTicks = 10;

    private static int Base => InWarmUp ? 0 : Fields;

    public static void Add(int field, long value) => Interlocked.Add(ref Counters[Base + field], value);

    public static void Max(int field, long value)
    {
        ref long slot = ref Counters[Base + field];
        long current;
        while (value > (current = Volatile.Read(ref slot)) && Interlocked.CompareExchange(ref slot, value, current) != current) { }
    }

    public static void Write(bool seek, long ticks)
    {
        Interlocked.Increment(ref _writeNodes);
        if (seek)
        {
            Interlocked.Increment(ref _writeSeeks);
            Interlocked.Add(ref _writeSeekTicks, ticks);
        }
        else Interlocked.Increment(ref _writeKnown);
    }

    // 0 no entry, 1 not-bucket bound too low, 2 bucket of another state, 3 bucket over the limit; then the seek: 4 empty, 5 bucket, 6 not.
    private static readonly long[] Misses = new long[10];
    private static readonly long[] LastMisses = new long[10];

    public static void WriteMiss(int reason) => Interlocked.Increment(ref Misses[reason]);

    private static string MissString()
    {
        Span<long> d = stackalloc long[10];
        for (int i = 0; i < 10; i++) { long now = Volatile.Read(ref Misses[i]); d[i] = now - LastMisses[i]; LastMisses[i] = now; }
        return $"miss none={d[0]} low={d[1]} stale={d[2]} over={d[3]} seek0={d[4]} seekB={d[5]} seekN={d[6]} invalidate={d[7]} disabled={d[8]} aborted={d[9]}";
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public static string Snapshot()
    {
        Span<long> now = stackalloc long[2 * Fields + 4];
        for (int i = 0; i < 2 * Fields; i++) now[i] = Volatile.Read(ref Counters[i]);
        now[2 * Fields] = Volatile.Read(ref _writeNodes);
        now[2 * Fields + 1] = Volatile.Read(ref _writeSeeks);
        now[2 * Fields + 2] = Volatile.Read(ref _writeSeekTicks);
        now[2 * Fields + 3] = Volatile.Read(ref _writeKnown);
        Span<long> d = stackalloc long[2 * Fields + 4];
        for (int i = 0; i < d.Length; i++) d[i] = now[i] - Last[i];
        for (int i = 0; i < d.Length; i++) Last[i] = now[i];
        // The max is per interval.
        Interlocked.Exchange(ref Counters[MaxLoadTicks], 0);
        Interlocked.Exchange(ref Counters[Fields + MaxLoadTicks], 0);
        Last[MaxLoadTicks] = 0;
        Last[Fields + MaxLoadTicks] = 0;
        return $"{Kind("warm", d, 0, now[MaxLoadTicks])} {Kind("main", d, Fields, now[Fields + MaxLoadTicks])} " +
            $"write nodes={d[2 * Fields]} seeks={d[2 * Fields + 1]} seekMs={Ms(d[2 * Fields + 2]):F2} known={d[2 * Fields + 3]} {MissString()}";
    }

    private static string Kind(string name, ReadOnlySpan<long> d, int b, long max) =>
        $"{name} loads={d[b + Loads]} loadMs={Ms(d[b + LoadTicks]):F2} maxLoadUs={Ms(max) * 1000:F0} cache={d[b + CacheHits]} stored={d[b + StoredHits]} " +
        $"rebuilds={d[b + RebuildOk]}/{d[b + RebuildAttempts]} noBucket={d[b + MissNoBucket]} seekMs={Ms(d[b + SeekTicks]):F2} slots={d[b + Slots]} nodeMs={Ms(d[b + WriteNodeTicks]):F2}";
}
