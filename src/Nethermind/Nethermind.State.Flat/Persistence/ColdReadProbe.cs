// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Measurement probe (not for merge): splits flat reads that miss every managed cache by thread (processing vs other),
/// kind, found/empty and latency, and tells whether another thread (the prewarmer) read the same key first.
/// </summary>
public static class ColdReadProbe
{
    public const int KindAccount = 0;
    public const int KindSlot = 1;

    // Latency buckets in microseconds.
    private static readonly double[] Buckets = [5, 20, 50, 100, 200, 500, 1000, double.MaxValue];
    // Lead of another thread's read of the same key before the processing thread's read (ms); index 0 = never read by other.
    private static readonly double[] LeadBuckets = [0, 1, 5, 20, double.MaxValue];
    private static readonly double TicksPerMicro = Stopwatch.Frequency / 1_000_000.0;

    private static readonly Lock _lock = new();
    private static ConcurrentDictionary<ulong, long> _otherReads = new();
    // Addresses any other thread read an account or slot of in the window.
    private static ConcurrentDictionary<Address, byte> _otherAddresses = new();
    // Slow processing-thread reads no other thread read: [kind, contract touched by another thread ? 1 : 0] count / ticks.
    private static readonly long[,] _noneCount = new long[2, 2], _noneTicks = new long[2, 2];
    private static Dictionary<Address, (long Count, long Ticks)> _noneByAddress = [];
    private static readonly Dictionary<Address, (long Count, long Ticks)> _noneByAddressTotal = [];
    private static Stats _window = new();
    private static readonly Stats _total = new();
    private static int _windows;

    private sealed class Stats
    {
        // [kind, found] -> count/ticks; [kind, found, bucket] -> count/ticks
        public readonly long[,] Count = new long[2, 2];
        public readonly long[,] Ticks = new long[2, 2];
        public readonly long[,,] BucketCount = new long[2, 2, 8];
        public readonly long[,,] BucketTicks = new long[2, 2, 8];
        // processing-thread slow reads (>= 50 us) by other-thread lead bucket (+1 for "other read started after")
        public readonly long[] SlowByLead = new long[6];
        public readonly long[] SlowTicksByLead = new long[6];
        public readonly long[] OtherCount = new long[2];
        public readonly long[] OtherTicks = new long[2];
        public readonly long[] OtherFound = new long[2];

        public void Add(Stats o)
        {
            for (int k = 0; k < 2; k++)
            {
                OtherCount[k] += o.OtherCount[k]; OtherTicks[k] += o.OtherTicks[k]; OtherFound[k] += o.OtherFound[k];
                for (int f = 0; f < 2; f++)
                {
                    Count[k, f] += o.Count[k, f]; Ticks[k, f] += o.Ticks[k, f];
                    for (int b = 0; b < 8; b++) { BucketCount[k, f, b] += o.BucketCount[k, f, b]; BucketTicks[k, f, b] += o.BucketTicks[k, f, b]; }
                }
            }
            for (int i = 0; i < SlowByLead.Length; i++) { SlowByLead[i] += o.SlowByLead[i]; SlowTicksByLead[i] += o.SlowTicksByLead[i]; }
        }
    }

    public static long Start() => Stopwatch.GetTimestamp();

    public static void Record(Address address, int kind, ulong keyHash, long start, bool found, bool processingThread)
    {
        long ticks = Stopwatch.GetTimestamp() - start;
        if (!processingThread)
        {
            _otherReads.TryAdd(keyHash, start);
            _otherAddresses.TryAdd(address, 0);
            lock (_lock)
            {
                _window.OtherCount[kind]++;
                _window.OtherTicks[kind] += ticks;
                if (found) _window.OtherFound[kind]++;
            }
            return;
        }

        double us = ticks / TicksPerMicro;
        int bucket = 0;
        while (us >= Buckets[bucket]) bucket++;

        int lead = -1;
        if (us >= 50)
        {
            if (!_otherReads.TryGetValue(keyHash, out long otherStart))
            {
                lead = 0;
                int touched = _otherAddresses.ContainsKey(address) ? 1 : 0;
                lock (_lock)
                {
                    _noneCount[kind, touched]++;
                    _noneTicks[kind, touched] += ticks;
                    _noneByAddress[address] = _noneByAddress.TryGetValue(address, out (long Count, long Ticks) c) ? (c.Count + 1, c.Ticks + ticks) : (1, ticks);
                }
            }
            else if (otherStart > start) lead = 5;
            else
            {
                double leadMs = (start - otherStart) / TicksPerMicro / 1000.0;
                lead = 1;
                while (lead < 4 && leadMs >= LeadBuckets[lead]) lead++;
            }
        }

        int f = found ? 1 : 0;
        lock (_lock)
        {
            _window.Count[kind, f]++;
            _window.Ticks[kind, f] += ticks;
            _window.BucketCount[kind, f, bucket]++;
            _window.BucketTicks[kind, f, bucket] += ticks;
            if (lead >= 0)
            {
                _window.SlowByLead[lead]++;
                _window.SlowTicksByLead[lead] += ticks;
            }
        }
    }

    public static void LogAndReset(string label)
    {
        Stats window;
        lock (_lock)
        {
            window = _window;
            _window = new Stats();
            _total.Add(window);
            _windows++;
            _otherReads = new ConcurrentDictionary<ulong, long>();
            _otherAddresses = new ConcurrentDictionary<Address, byte>();
            foreach (KeyValuePair<Address, (long Count, long Ticks)> kv in _noneByAddress)
                _noneByAddressTotal[kv.Key] = _noneByAddressTotal.TryGetValue(kv.Key, out (long Count, long Ticks) t) ? (t.Count + kv.Value.Count, t.Ticks + kv.Value.Ticks) : kv.Value;
            _noneByAddress = [];
        }

        Console.WriteLine($"ColdProbe2 window {label}: {Format(window)}");
        if (_windows % 10 == 0)
        {
            lock (_lock)
            {
                Console.WriteLine($"ColdProbe2 TOTAL windows={_windows}: {Format(_total)}");
                Console.WriteLine($"ColdProbe3 none acc untouched={_noneCount[0, 0]}/{_noneTicks[0, 0] / TicksPerMicro / 1000:F0}ms touched={_noneCount[0, 1]}/{_noneTicks[0, 1] / TicksPerMicro / 1000:F0}ms; slot untouched={_noneCount[1, 0]}/{_noneTicks[1, 0] / TicksPerMicro / 1000:F0}ms touched={_noneCount[1, 1]}/{_noneTicks[1, 1] / TicksPerMicro / 1000:F0}ms; addresses={_noneByAddressTotal.Count}");
                Console.WriteLine("ColdProbe3 top: " + string.Join(" ", _noneByAddressTotal.OrderByDescending(kv => kv.Value.Ticks).Take(25)
                    .Select(kv => $"{kv.Key}={kv.Value.Count}/{kv.Value.Ticks / TicksPerMicro / 1000:F0}ms")));
            }
        }
    }

    private static string Format(Stats s)
    {
        StringBuilder sb = new();
        string[] kinds = ["acc", "slot"];
        for (int k = 0; k < 2; k++)
        {
            for (int f = 1; f >= 0; f--)
            {
                sb.Append(kinds[k]).Append(f == 1 ? "-found" : "-empty")
                    .Append(" n=").Append(s.Count[k, f])
                    .Append(" ms=").Append((s.Ticks[k, f] / TicksPerMicro / 1000.0).ToString("F2"))
                    .Append(" hist=");
                for (int b = 0; b < 8; b++)
                {
                    sb.Append(s.BucketCount[k, f, b]).Append('/').Append((s.BucketTicks[k, f, b] / TicksPerMicro / 1000.0).ToString("F1"));
                    if (b < 7) sb.Append(',');
                }
                sb.Append("; ");
            }
        }
        sb.Append("slowLead(none,<1ms,<5ms,<20ms,>=20ms,after)=");
        for (int i = 0; i < 6; i++)
        {
            sb.Append(s.SlowByLead[i]).Append('/').Append((s.SlowTicksByLead[i] / TicksPerMicro / 1000.0).ToString("F1"));
            if (i < 5) sb.Append(',');
        }
        sb.Append("; other acc n=").Append(s.OtherCount[0]).Append(" found=").Append(s.OtherFound[0])
            .Append(" ms=").Append((s.OtherTicks[0] / TicksPerMicro / 1000.0).ToString("F1"))
            .Append(" slot n=").Append(s.OtherCount[1]).Append(" found=").Append(s.OtherFound[1])
            .Append(" ms=").Append((s.OtherTicks[1] / TicksPerMicro / 1000.0).ToString("F1"));
        return sb.ToString();
    }
}
