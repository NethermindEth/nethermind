// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;

namespace Nethermind.State.Flat;

/// <summary>
/// Counts the trie node reads that reach the database in each phase of the main block processing, and how much
/// trie warming was still pending when the state root batch started.
/// </summary>
internal static class TrieWarmupStats
{
    internal enum Phase
    {
        Execution,
        RootBatch,
        Commit,
    }

    private const int PhaseCount = 3;
    // A block cache hit takes a few microseconds; a read above this went to disk.
    private static readonly long SlowReadTicks = Stopwatch.Frequency * 30 / 1_000_000;

    private static volatile int _phase;
    private static readonly long[] _reads = new long[PhaseCount];
    private static readonly long[] _slowReads = new long[PhaseCount];
    private static readonly long[] _readTicks = new long[PhaseCount];
    private static long _pendingAtRootBatch;
    private static long _rootBatches;
    private static long _prefetchedPaths;

    private static readonly long[] _logged = new long[3 * PhaseCount + 3];

    internal static long ReadsDuringRootBatch => Volatile.Read(ref _reads[(int)Phase.RootBatch]);
    internal static long SlowReadsDuringRootBatch => Volatile.Read(ref _slowReads[(int)Phase.RootBatch]);
    internal static long PendingAtRootBatch => Volatile.Read(ref _pendingAtRootBatch);
    internal static long PrefetchedPaths => Volatile.Read(ref _prefetchedPaths);

    internal static void EnterRootBatch(int pendingWarmups)
    {
        Interlocked.Add(ref _pendingAtRootBatch, pendingWarmups);
        Interlocked.Increment(ref _rootBatches);
        _phase = (int)Phase.RootBatch;
    }

    internal static void EnterExecution() => _phase = (int)Phase.Execution;

    internal static void EnterCommit() => _phase = (int)Phase.Commit;

    internal static void RecordPrefetchedPath() => Interlocked.Increment(ref _prefetchedPaths);

    internal static long StartRead() => Stopwatch.GetTimestamp();

    internal static void EndRead(long startTimestamp)
    {
        long ticks = Stopwatch.GetTimestamp() - startTimestamp;
        int phase = _phase;
        Interlocked.Increment(ref _reads[phase]);
        Interlocked.Add(ref _readTicks[phase], ticks);
        if (ticks > SlowReadTicks) Interlocked.Increment(ref _slowReads[phase]);
    }

    /// <summary>The counts since the previous call, for one block's log line.</summary>
    internal static string TakeBlockLine()
    {
        Span<long> now = stackalloc long[_logged.Length];
        for (int phase = 0; phase < PhaseCount; phase++)
        {
            now[3 * phase] = Volatile.Read(ref _reads[phase]);
            now[3 * phase + 1] = Volatile.Read(ref _slowReads[phase]);
            now[3 * phase + 2] = Volatile.Read(ref _readTicks[phase]);
        }
        now[^3] = Volatile.Read(ref _rootBatches);
        now[^2] = PendingAtRootBatch;
        now[^1] = PrefetchedPaths;

        Span<long> delta = stackalloc long[_logged.Length];
        lock (_logged)
        {
            for (int i = 0; i < now.Length; i++)
            {
                delta[i] = now[i] - _logged[i];
                _logged[i] = now[i];
            }
        }

        return $"rootBatches={delta[^3]} pendingAtRootBatch={delta[^2]} prefetchedPaths={delta[^1]} " +
               $"exec(reads={delta[0]} slow={delta[1]} ms={Ms(delta[2]):F2}) " +
               $"root(reads={delta[3]} slow={delta[4]} ms={Ms(delta[5]):F2}) " +
               $"commit(reads={delta[6]} slow={delta[7]} ms={Ms(delta[8]):F2})";

        static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    }
}
