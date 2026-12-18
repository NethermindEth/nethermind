// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using Nethermind.Core.Crypto;

namespace Nethermind.State.Flat.Persistence;

/// <summary>Probe (not for merge): why block persistence cannot decide some bucket candidates from recorded counts.</summary>
public static class BucketGapProbe
{
    [ThreadStatic] public static bool InWarmUp;

    // Every hash a count was ever recorded for, to tell an evicted count from one never recorded.
    public static readonly ConcurrentDictionary<ValueHash256, byte> Seen = new();

    public static readonly string[] Names =
    [
        "held", "fromCounts", "undecided", "truthBucket",
        "preStored", "preBucket", "preNone", "preLarge",
        "preStoredTruthBucket", "preBucketTruthBucket", "preNoneTruthBucket", "preLargeTruthBucket",
        "withDeletes", "withInserts", "withNeither",
        "ruleStoreNoRead", "ruleStoreNoReadWasBucket", "ruleElideNoRead", "ruleElideNoReadWasNotBucket", "ruleStillRead", "ruleStillReadBucket",
        "childInBatch", "childStoredOnDisk", "childSeenEvicted", "childNeverSeen", "childTotal",
        "recRebuildWarm", "recRebuildOther", "recLeaf", "recDecision",
        "undecidedWithOnlyInBatchChildren",
    ];

    private static readonly long[] Counters = new long[Names.Length];

    public static void Add(string name, long value = 1) => Interlocked.Add(ref Counters[Array.IndexOf(Names, name)], value);

    public static void Record(in ValueHash256 hash, string source)
    {
        Seen.TryAdd(hash, 0);
        Add(source);
    }

    public static string Summary()
    {
        StringBuilder text = new("GapProbe");
        for (int i = 0; i < Names.Length; i++) text.Append(' ').Append(Names[i]).Append('=').Append(Volatile.Read(ref Counters[i]));
        text.Append(" seen=").Append(Seen.Count);
        return text.ToString();
    }
}
