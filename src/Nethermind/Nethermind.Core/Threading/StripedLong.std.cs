// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nethermind.Core.Threading;

/// <summary>
/// Additive counter safe for hot concurrent paths: increments land on a per-thread slot with no
/// atomic RMW or processor-id lookup, and reads sum all thread slots.
/// </summary>
/// <remarks>
/// A shared counter word turns every increment into a serialized cross-core cache-line transfer
/// once several threads hit it (RPC workers, prewarm workers), and striping by
/// <see cref="Thread.GetCurrentProcessorId"/> still pays both the processor-id query and a locked
/// RMW per increment while spreading each counter across <c>ProcessorCount</c> cache lines.
/// Instead, each thread owns one 128-byte-aligned native <c>long</c> buffer holding its slot for
/// every live <see cref="StripedLong"/>, referenced via non-GC <see cref="ThreadStaticAttribute"/>
/// fields so the hot path avoids GC TLS indirection, atomic RMWs, and cross-core false sharing
/// while packing all counters touched by a thread into a handful of cache lines. Exited threads
/// are folded into <see cref="s_exitedTotals"/> and freed lazily on <see cref="Sum"/>, thread
/// growth, or counter creation; finalized counter slots are recycled so dynamic test instances do
/// not grow per-thread buffers without bound. Reads are O(threads) and torn only across threads:
/// fine for metrics, not for invariants.
/// </remarks>
public sealed unsafe partial class StripedLong
{
    // 128-byte alignment and size multiple isolate each thread's buffer from adjacent-line prefetch pairs.
    private const nuint CacheLinePairBytes = 128;
    private const int InitialSlots = 32;

    private static readonly Lock s_lock = new();
    private static readonly List<ThreadEntry> s_threads = [];
    private static readonly ConcurrentQueue<int> s_recycledSlots = new();
    private static long[] s_exitedTotals = new long[InitialSlots];
    private static int s_nextSlot;

    [ThreadStatic]
    private static long* t_values;

    [ThreadStatic]
    private static int t_limit;

    private readonly int _slot = -1;

    public StripedLong()
    {
        lock (s_lock)
        {
            if (s_recycledSlots.TryDequeue(out int recycled))
            {
                ReapDeadThreadsLocked();
                if (recycled < s_exitedTotals.Length)
                {
                    s_exitedTotals[recycled] = 0;
                }

                List<ThreadEntry> threads = s_threads;
                for (int i = 0; i < threads.Count; i++)
                {
                    ThreadEntry entry = threads[i];
                    if (recycled < entry.Capacity)
                    {
                        Volatile.Write(ref entry.Values[recycled], 0);
                    }
                }

                _slot = recycled;
            }
            else
            {
                _slot = s_nextSlot++;
            }
        }
    }

    ~StripedLong()
    {
        if (_slot >= 0)
        {
            s_recycledSlots.Enqueue(_slot);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(long value)
    {
        int slot = _slot;
        if ((uint)slot < (uint)t_limit)
        {
            // Safety: t_limit > 0 implies t_values points to at least t_limit aligned longs owned exclusively by
            // this thread; only this thread resizes t_values (after updating t_values/t_limit under s_lock), and
            // GC.KeepAlive(this) prevents _slot from being finalized and recycled before the store completes.
            ref long target = ref t_values[slot];
            if (Environment.Is64BitProcess)
            {
                target += value;
            }
            else
            {
                Interlocked.Add(ref target, value);
            }

            GC.KeepAlive(this);
            return;
        }

        AddSlow(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Increment() => Add(1);

    public long Sum
    {
        get
        {
            int slot = _slot;
            long sum;
            lock (s_lock)
            {
                ReapDeadThreadsLocked();
                sum = slot < s_exitedTotals.Length ? s_exitedTotals[slot] : 0;
                List<ThreadEntry> threads = s_threads;
                for (int i = 0; i < threads.Count; i++)
                {
                    ThreadEntry entry = threads[i];
                    if (slot < entry.Capacity)
                    {
                        sum += Volatile.Read(ref entry.Values[slot]);
                    }
                }
            }

            GC.KeepAlive(this);
            return sum;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AddSlow(long value)
    {
        int slot = _slot;
        long* values = EnsureThreadValues(slot);
        // Safety: EnsureThreadValues ensures values holds at least slot + 1 longs owned by this thread.
        ref long target = ref values[slot];
        if (Environment.Is64BitProcess)
        {
            target += value;
        }
        else
        {
            Interlocked.Add(ref target, value);
        }

        GC.KeepAlive(this);
    }

    private static long* EnsureThreadValues(int slot)
    {
        int newCapacity = Math.Max(InitialSlots, (int)BitOperations.RoundUpToPowerOf2((uint)(slot + 1)));
        nuint byteCount = (nuint)newCapacity * sizeof(long);
        long* newValues = (long*)NativeMemory.AlignedAlloc(byteCount, CacheLinePairBytes);
        NativeMemory.Clear(newValues, byteCount);

        lock (s_lock)
        {
            ReapDeadThreadsLocked();
            long* oldValues = t_values;
            if (oldValues is not null)
            {
                int oldCapacity = t_limit;
                // Safety: newCapacity > oldCapacity and only this thread writes to oldValues.
                Buffer.MemoryCopy(oldValues, newValues, byteCount, (nuint)oldCapacity * sizeof(long));
                Thread current = Thread.CurrentThread;
                List<ThreadEntry> threads = s_threads;
                for (int i = 0; i < threads.Count; i++)
                {
                    ThreadEntry entry = threads[i];
                    if (ReferenceEquals(entry.Thread, current))
                    {
                        entry.Values = newValues;
                        entry.Capacity = newCapacity;
                        t_values = newValues;
                        t_limit = newCapacity;
                        // Safety: s_lock excludes Sum/constructor/reap readers and this thread already switched t_values.
                        NativeMemory.AlignedFree(oldValues);
                        return newValues;
                    }
                }
            }

            s_threads.Add(new ThreadEntry(Thread.CurrentThread, newValues, newCapacity));
            t_values = newValues;
            t_limit = newCapacity;
            return newValues;
        }
    }

    private static void ReapDeadThreadsLocked()
    {
        List<ThreadEntry> threads = s_threads;
        for (int i = threads.Count - 1; i >= 0; i--)
        {
            ThreadEntry entry = threads[i];
            if (!entry.Thread.IsAlive)
            {
                long* values = entry.Values;
                int capacity = entry.Capacity;
                if (s_exitedTotals.Length < capacity)
                {
                    Array.Resize(ref s_exitedTotals, capacity);
                }

                for (int s = 0; s < capacity; s++)
                {
                    s_exitedTotals[s] += Volatile.Read(ref values[s]);
                }

                // Safety: the owning thread has exited and s_lock excludes all other readers.
                NativeMemory.AlignedFree(values);

                int last = threads.Count - 1;
                if (i != last)
                {
                    threads[i] = threads[last];
                }

                threads.RemoveAt(last);
            }
        }
    }

    private sealed class ThreadEntry(Thread thread, long* values, int capacity)
    {
        public readonly Thread Thread = thread;
        public long* Values = values;
        public int Capacity = capacity;
    }
}
