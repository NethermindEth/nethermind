// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// <see cref="EvmObjectPool{T}"/> fronts a shared queue with a per-thread free list, so the invariants
/// worth pinning are that an item is never handed to two renters and never silently lost, and that the
/// shared tier's bound still holds once the local tier overflows.
/// </summary>
/// <remarks>
/// Every test pools its own item type, and creates exactly one pool over it. The per-thread free list is
/// static per closed generic type, so tests sharing a type would see each other's cached items — which
/// is also what the pool's own debug assertion forbids.
/// </remarks>
public class EvmObjectPoolTests
{
    private class Item(int id)
    {
        public int Id { get; } = id;
    }

    private sealed class EmptyItem(int id) : Item(id);
    private sealed class LocalItem(int id) : Item(id);
    private sealed class OverflowItem(int id) : Item(id);
    private sealed class BoundItem(int id) : Item(id);
    private sealed class CrossThreadItem(int id) : Item(id);
    private sealed class ChurnItem(int id) : Item(id);
    private sealed class GuardItem(int id) : Item(id);
    private sealed class OrderItem(int id) : Item(id);
    private sealed class SharedItem(int id) : Item(id);
    private sealed class BatchOrderItem(int id) : Item(id);
    private sealed class BatchModelItem(int id) : Item(id);
    private sealed class BatchBoundItem(int id) : Item(id);
    private sealed class BatchCrossThreadItem(int id) : Item(id);
    private sealed class BatchChurnItem(int id) : Item(id);

    [Test]
    public void Empty_pool_reports_no_item()
    {
        EvmObjectPool<EmptyItem> pool = new(localCapacity: 4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.TryDequeue(out EmptyItem? item), Is.False);
            Assert.That(item, Is.Null);
        }
    }

    [Test]
    public void Returned_items_come_back_on_the_same_thread()
    {
        EvmObjectPool<LocalItem> pool = new(localCapacity: 4);
        LocalItem first = new(1);
        LocalItem second = new(2);

        pool.Enqueue(first);
        pool.Enqueue(second);

        // LIFO: the local free list hands back the most recently returned item first, which is what
        // keeps a call frame's stack hot in cache across the rent/return cycle.
#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(pool.TryDequeue(out LocalItem? a), Is.True);
#pragma warning restore NUnit2045
        Assert.That(a, Is.SameAs(second));
        Assert.That(pool.TryDequeue(out LocalItem? b), Is.True);
        Assert.That(b, Is.SameAs(first));
        Assert.That(pool.TryDequeue(out LocalItem? _), Is.False);
    }

    [Test]
    public void Local_overflow_falls_through_to_the_shared_tier()
    {
        const int localCapacity = 2;
        const int returned = 5;
        EvmObjectPool<OverflowItem> pool = new(localCapacity);

        for (int i = 0; i < returned; i++)
        {
            pool.Enqueue(new OverflowItem(i));
        }

        HashSet<int> seen = [];
        for (int i = 0; i < returned; i++)
        {
#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
            Assert.That(pool.TryDequeue(out OverflowItem? item), Is.True, $"item {i} was lost");
#pragma warning restore NUnit2045
            Assert.That(seen.Add(item!.Id), Is.True, $"item {item.Id} was handed out twice");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.TryDequeue(out OverflowItem? _), Is.False);
            Assert.That(seen, Has.Count.EqualTo(returned));
        }
    }

    [Test]
    public void Shared_tier_stops_retaining_at_its_bound() =>
        AssertRetainsUpToItsBound(localCapacity: 1, maxShared: 3, returned: 50, static id => new BoundItem(id));

    // The shared tier is given four items at a time here, and its bound is not a whole number of those
    // batches: the last items it has room for go in one by one. The returns past the local tier are a
    // whole number of them, so that none is left in the thread's hand.
    [Test]
    public void Shared_tier_filled_in_batches_stops_retaining_at_its_bound() =>
        AssertRetainsUpToItsBound(localCapacity: 8, maxShared: 10, returned: 52, static id => new BatchBoundItem(id));

    private static void AssertRetainsUpToItsBound<TItem>(int localCapacity, int maxShared, int returned, Func<int, TItem> create)
    {
        EvmObjectPool<TItem> pool = new(localCapacity, maxShared);

        // Twice: the second pass only retains as much if renting the first one's items gave their room back.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < returned; i++)
            {
                pool.Enqueue(create(i));
            }

            int drained = 0;
            while (pool.TryDequeue(out TItem? _))
            {
                drained++;
            }

            // The local tier plus the shared tier and nothing more: excess returns are dropped for the GC.
            Assert.That(drained, Is.EqualTo(localCapacity + maxShared), $"pass {pass}");
        }
    }

    [Test]
    public void Overflow_in_batches_comes_back_oldest_first()
    {
        // A local tier large enough to trade with the shared one in batches.
        const int localCapacity = 8;
        EvmObjectPool<BatchOrderItem> pool = new(localCapacity);

        // From a tier that never overflows to one that overflows several batches and a part of one, all on
        // one pool, so that a pass reuses the batch arrays of the ones before it.
        for (int returned = 1; returned <= localCapacity * 4; returned++)
        {
            for (int id = 0; id < returned; id++)
            {
                pool.Enqueue(new BatchOrderItem(id));
            }

            // The local tier answers first, newest first. What overflowed it follows in the order it was
            // returned, as from the shared queue item by item: a call chain reuses its frames in the order
            // it last touched them.
            List<int> expected = [];
            for (int id = Math.Min(returned, localCapacity) - 1; id >= 0; id--)
            {
                expected.Add(id);
            }

            for (int id = localCapacity; id < returned; id++)
            {
                expected.Add(id);
            }

            List<int> seen = [];
            while (pool.TryDequeue(out BatchOrderItem? item))
            {
                seen.Add(item.Id);
            }

            Assert.That(seen, Is.EqualTo(expected), $"{returned} items returned");
        }
    }

    [Test]
    public void Single_threaded_use_in_batches_matches_a_free_list_in_front_of_a_queue()
    {
        const int localCapacity = 8;
        EvmObjectPool<BatchModelItem> pool = new(localCapacity);

        // What the pool is to one thread, whatever it batches: a bounded free list, and a queue for the
        // returns that find it full.
        Stack<int> local = new();
        Queue<int> shared = new();

        Random random = new(8);
        List<BatchModelItem> rented = [];
        int created = 0;
        for (int step = 0; step < 20_000; step++)
        {
            // Long runs one way and the other, as call chains descend and unwind, with the odd reversal.
            bool rent = (step / 97 % 2 == 0) ^ (random.Next(8) == 0);
            if (rent)
            {
                int? expected = local.Count > 0 ? local.Pop() : shared.Count > 0 ? shared.Dequeue() : null;
                bool pooled = pool.TryDequeue(out BatchModelItem? item);
                Assert.That(pooled ? item!.Id : (int?)null, Is.EqualTo(expected), $"step {step}");
                rented.Add(item ?? new BatchModelItem(created++));
            }
            else if (rented.Count > 0)
            {
                // Not always the newest, though a call chain would return that one.
                int index = random.Next(4) == 0 ? random.Next(rented.Count) : rented.Count - 1;
                BatchModelItem item = rented[index];
                rented.RemoveAt(index);
                if (local.Count < localCapacity)
                {
                    local.Push(item.Id);
                }
                else
                {
                    shared.Enqueue(item.Id);
                }

                pool.Enqueue(item);
            }
        }
    }

    [Test]
    public void Items_overflowed_on_one_thread_are_rentable_on_another()
    {
        EvmObjectPool<CrossThreadItem> pool = new(localCapacity: 1);
        CrossThreadItem overflowed = new(42);
        CrossThreadItem? seen = null;

        // Dedicated threads, not the thread pool: two Task.Run bodies can land on the same thread,
        // where the producer's local free list would satisfy the rent and prove nothing.
        RunOnNewThread(() =>
        {
            pool.Enqueue(new CrossThreadItem(0)); // fills the producer's single local slot
            pool.Enqueue(overflowed);             // overflows to the shared tier
        });

        RunOnNewThread(() =>
        {
            pool.TryDequeue(out CrossThreadItem? item);
            seen = item;
        });

        Assert.That(seen, Is.SameAs(overflowed));
    }

    [Test]
    public void Batch_overflowed_on_one_thread_is_rentable_on_another()
    {
        const int localCapacity = 8;
        EvmObjectPool<BatchCrossThreadItem> pool = new(localCapacity);
        List<int> seen = [];

        RunOnNewThread(() =>
        {
            // A batch and one item more than the producer's local tier holds.
            for (int id = 0; id <= localCapacity + localCapacity / 2; id++)
            {
                pool.Enqueue(new BatchCrossThreadItem(id));
            }
        });

        RunOnNewThread(() =>
        {
            while (pool.TryDequeue(out BatchCrossThreadItem? item))
            {
                seen.Add(item.Id);
            }
        });

        // The returns past the local tier reach the shared one half a tier at a time, oldest first. The last
        // one stays with the producer, as its local tier does, until there is a batch of them.
        Assert.That(seen, Is.EqualTo(new[] { 8, 9, 10, 11 }));
    }

    [Test]
    public void Item_enqueued_to_the_shared_tier_skips_the_local_one()
    {
        EvmObjectPool<SharedItem> pool = new(localCapacity: 4);
        SharedItem kept = new(1);
        SharedItem shared = new(2);
        SharedItem? seen = null;

        RunOnNewThread(() =>
        {
            pool.Enqueue(kept);
            // The local tier has room, yet the item goes where every thread can rent it.
            pool.EnqueueShared(shared);
        });

        RunOnNewThread(() =>
        {
            pool.TryDequeue(out SharedItem? item);
            seen = item;
        });

        Assert.That(seen, Is.SameAs(shared));
    }

    [Test]
    public void Local_tier_is_preferred_over_a_non_empty_shared_tier()
    {
        const int localCapacity = 2;
        EvmObjectPool<OrderItem> pool = new(localCapacity);

        // The local tier fills first, so ids 0..1 stay on this thread and 2..5 overflow to the shared
        // queue. The local pair must be handed back first even though the shared queue holds newer
        // items - that ordering is what keeps the hot path free of atomics.
        for (int id = 0; id < localCapacity * 3; id++)
        {
            pool.Enqueue(new OrderItem(id));
        }

#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(pool.TryDequeue(out OrderItem? first), Is.True);
#pragma warning restore NUnit2045
        Assert.That(pool.TryDequeue(out OrderItem? second), Is.True);
        using (Assert.EnterMultipleScope())
        {
            // LIFO within the local tier.
            Assert.That(first!.Id, Is.EqualTo(1), "local tier must answer before the shared queue");
            Assert.That(second!.Id, Is.EqualTo(0), "local tier must answer before the shared queue");
        }

        // Only now does the shared tier answer, oldest first.
#pragma warning disable NUnit2045 // Each operation advances state required by the following check.
        Assert.That(pool.TryDequeue(out OrderItem? fromShared), Is.True);
#pragma warning restore NUnit2045
        Assert.That(fromShared!.Id, Is.EqualTo(2), "shared tier answers once the local tier is dry");
    }

    [Test]
    public void Second_pool_over_the_same_item_type_is_rejected()
    {
        // The per-thread free list is static per closed generic type, so two pools over one T would
        // hand each other's items out - two live renters of one frame or one pinned stack.
        EvmObjectPool<GuardItem> only = new();

        Assert.That(only.TryDequeue(out GuardItem? _), Is.False, "a fresh pool holds nothing");
        Assert.That(() => new EvmObjectPool<GuardItem>(), Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public void Concurrent_churn_never_duplicates_or_loses_an_item() =>
        AssertChurnKeepsEveryItem(localCapacity: 4, static id => new ChurnItem(id));

    // A local tier large enough for the threads to trade with the shared one in batches.
    [Test]
    public void Concurrent_churn_in_batches_never_duplicates_or_loses_an_item() =>
        AssertChurnKeepsEveryItem(localCapacity: 16, static id => new BatchChurnItem(id));

    private static void AssertChurnKeepsEveryItem<TItem>(int localCapacity, Func<int, TItem> create) where TItem : Item
    {
        const int threads = 8;
        const int itemsPerThread = 64;
        const int rounds = 500;
        const int maxShared = threads * itemsPerThread;

        EvmObjectPool<TItem> pool = new(localCapacity, maxShared);

        // A rented item is marked for as long as it is held, so a second concurrent hand-out of the
        // same instance finds the mark already set.
        ConcurrentDictionary<TItem, byte> rented = new();
        int duplicates = 0;
        int allocated = 0;
        ConcurrentQueue<Exception> failures = new();

        // Dedicated threads rather than Parallel.For, which is free to run the iterations on fewer
        // threads than requested - the duplicate check would then pass without ever renting the pool
        // concurrently, which is the whole point of this test.
        Thread[] workers = new Thread[threads];
        for (int worker = 0; worker < threads; worker++)
        {
            workers[worker] = new Thread(() =>
            {
                try
                {
                    TItem[] held = new TItem[itemsPerThread];
                    for (int round = 0; round < rounds; round++)
                    {
                        for (int i = 0; i < itemsPerThread; i++)
                        {
                            if (!pool.TryDequeue(out TItem? item))
                            {
                                item = create(Interlocked.Increment(ref allocated));
                            }

                            if (!rented.TryAdd(item!, 0))
                            {
                                Interlocked.Increment(ref duplicates);
                            }

                            held[i] = item!;
                        }

                        for (int i = 0; i < itemsPerThread; i++)
                        {
                            // Unmark before returning, so the next renter never observes a stale mark.
                            rented.TryRemove(held[i], out byte _);
                            pool.Enqueue(held[i]);
                            held[i] = null!;
                        }
                    }
                }
                catch (Exception e)
                {
                    // A thread body swallows its exception unless it is carried out explicitly, and a
                    // silent worker would look like a pass.
                    failures.Enqueue(e);
                }
            })
            { IsBackground = true };
        }

        foreach (Thread worker in workers) worker.Start();
        foreach (Thread worker in workers)
        {
            Assert.That(worker.Join(TimeSpan.FromSeconds(60)), Is.True, "worker thread did not finish");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failures, Is.Empty, "a worker thread threw");
            Assert.That(duplicates, Is.Zero, "the same instance was rented twice concurrently");
        }

        // A draining thread reaches the shared tier plus its own local list; the other threads' local
        // lists are private to them by design, so this is an upper bound, not an exact count.
        int drained = 0;
        while (pool.TryDequeue(out TItem? _))
        {
            drained++;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(drained, Is.LessThanOrEqualTo(maxShared + localCapacity));

            // Without recycling this workload would allocate threads * itemsPerThread * rounds = 256,000
            // instances. The bound is deliberately loose: a starved worker can find its local list empty
            // and the shared tier transiently drained while the other workers hold the whole working set,
            // so post-warm-up allocation is legitimate and its rate tracks scheduling, not correctness.
            // What is asserted is that recycling happens at all - a pool that stopped would miss by 100x.
            // Exact per-instance behaviour is pinned by the single-threaded tests above.
            Assert.That(Volatile.Read(ref allocated), Is.GreaterThan(0), "no item was ever allocated");
        }
        Assert.That(Volatile.Read(ref allocated), Is.LessThan(threads * itemsPerThread * 4),
            "the pool stopped recycling and kept allocating fresh instances");
    }

    internal static void RunOnNewThread(ThreadStart body)
    {
        Thread thread = new(body) { IsBackground = true };
        thread.Start();
        Assert.That(thread.Join(TimeSpan.FromSeconds(30)), Is.True, "worker thread did not finish");
    }
}
