// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Measures what EVM memory pooling costs threads that run many mid-sized frames after one huge frame each, as
/// prewarmer and RPC threads can: bytes allocated, gen2 collections and wall time, to compare builds.
/// </summary>
[Explicit("Measurement; compare its output between builds")]
public class EvmPooledMemoryConcurrencyTests
{
    private const int MiB = 1024 * 1024;

    [TestCase(1, 400)]
    [TestCase(8, 400)]
    [TestCase(16, 400)]
    public void Mid_sized_frames_after_a_huge_frame(int threads, int frames)
    {
        Thread[] workers = new Thread[threads];
        long[] backingSum = new long[threads];
        using Barrier barrier = new(threads + 1);
        for (int t = 0; t < threads; t++)
        {
            int id = t;
            workers[t] = new Thread(() =>
            {
                EvmPooledMemory huge = new();
                huge.TrySaveByte((UInt256)(16 * MiB - 1), 1);
                huge.Dispose();
                barrier.SignalAndWait();
                byte[] word = new byte[EvmPooledMemory.WordSize];
                for (int f = 0; f < frames; f++)
                {
                    EvmPooledMemory memory = new();
                    memory.TrySaveWord((UInt256)(300 * 1024), word);
                    backingSum[id] += memory.BackingArray!.Length;
                    memory.Dispose();
                }

                barrier.SignalAndWait();
            }, 16 * MiB);
            workers[t].Start();
        }

        barrier.SignalAndWait();
        long allocated = GC.GetTotalAllocatedBytes(true);
        int gen2 = GC.CollectionCount(2);
        long start = Stopwatch.GetTimestamp();
        barrier.SignalAndWait();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        foreach (Thread worker in workers) worker.Join();

        long sum = 0;
        foreach (long backing in backingSum) sum += backing;
        TestContext.Out.WriteLine(
            $"threads={threads} frames={frames} avgBacking={sum / (threads * frames)} " +
            $"allocatedKiB={(GC.GetTotalAllocatedBytes(true) - allocated) / 1024} gen2={GC.CollectionCount(2) - gen2} ms={ms:F1}");
    }
}
