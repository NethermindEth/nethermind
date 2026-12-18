// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nethermind.Evm;

/// <summary>
/// The per-thread local tiers of every <see cref="EvmObjectPool{T}"/>, one reserved slot each.
/// </summary>
/// <remarks>
/// A <see cref="ThreadStaticAttribute"/> field on the generic pool is per closed generic type, so each
/// pooled type costs its own out-of-line base lookup. One call frame touches the state, environment and
/// stack pools, so renting and returning a frame paid one lookup per pool rather than one in total.
/// Hanging every tier off a single non-generic thread-static leaves one base for all of them.
/// </remarks>
internal static class EvmPoolTiers
{
    // Slots are reserved per pool instance and never released, so this bounds the pools that may exist,
    // not the live ones. It costs one reference per slot per thread that has run an EVM frame.
    private const int MaxPools = 32;

    [ThreadStatic] private static object?[]? _current;

    private static int _reserved = -1;

    internal static object?[] Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _current ?? Create();
    }

    /// <summary>Reserves a caller-owned slot index for the lifetime of the process.</summary>
    /// <exception cref="InvalidOperationException">More than <c>MaxPools</c> pools were constructed.</exception>
    internal static int Reserve()
    {
        int index = Interlocked.Increment(ref _reserved);
        if (index >= MaxPools)
        {
            // Throws rather than growing: a slot index must stay a constant offset on the hot path.
            ThrowTooManyPools();
        }

        return index;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object?[] Create() => _current = new object?[MaxPools];

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowTooManyPools() =>
        throw new InvalidOperationException(
            $"More than {MaxPools} {nameof(EvmObjectPool<>)} instances were constructed; raise the slot count.");
}

/// <summary>
/// Object pool for the EVM call machinery: a per-thread free list in front of a shared queue.
/// </summary>
/// <remarks>
/// Frames rent and return in LIFO order on one thread, so the local tier serves almost every request
/// with no atomics; the shared queue only absorbs deep-frame overflow and cross-thread imbalance.
/// A single <see cref="ConcurrentQueue{T}"/> instead funnelled every thread through one segment head,
/// where the contended CAS dominates - markedly worse on arm64 under LL/SC than on x64 under TSO.
/// <para>
/// A local tier large enough for it trades with the shared one half a tier of items at a time. A call
/// chain deeper than the local tier rents every frame beyond it on the way down and returns it on the
/// way up, so trading them one by one put the shared queue's atomics back on each of those frames; a
/// batch spreads them over half a tier of frames. A thread keeps the batch it is filling and the one it
/// is using up to itself, and items still come back in the order the queue alone would have kept them
/// in. A chain then walks its frames in the order it last touched them, which the cache depends on:
/// handing a batch back newest first cost more in L1 misses than the batch saved in atomics.
/// </para>
/// <para>
/// Each instance reserves its own <see cref="EvmPoolTiers"/> slot, so it is the only writer of the tier
/// it reads back. One pool per pooled type stays a design rule the constructor enforces: a second pool
/// over the same <typeparamref name="T"/> would split that type's items across two free lists.
/// </para>
/// </remarks>
internal sealed class EvmObjectPool<T>
{
    private const int DefaultLocalCapacity = 16;

    // Below this a batch saves nothing, and its items trade one by one as they would without it: the
    // array that carries a batch is recycled through a queue of its own, so a batch of two costs the
    // queue operations of two items.
    private const int MinBatchSize = 4;

    /// <summary>Items and count in one object, so a pool operation costs one tier lookup.</summary>
    /// <remarks>
    /// Two <see cref="ThreadStaticAttribute"/> fields would be a GC and a non-GC thread-static, which
    /// live in separate per-thread blocks: the JIT cannot share a base between them, so each of
    /// <see cref="TryDequeue"/> and <see cref="Enqueue"/> would pay two out-of-line base lookups on the
    /// shared-generic instantiations - four per call frame.
    /// </remarks>
    private sealed class LocalTier
    {
        public T[] Items = null!;
        public int Count;

        /// <summary>
        /// The returns that found <see cref="Items"/> full, oldest first: the next batch for the shared tier,
        /// which takes it once it is full. Empty, it is the array the next such return starts.
        /// </summary>
        public T[]? Outgoing;
        public int OutgoingCount;

        /// <summary>
        /// The batch this thread is handing out, oldest first, from <see cref="IncomingNext"/> up to
        /// <see cref="IncomingEnd"/>; <c>null</c> once it is used up.
        /// </summary>
        public T[]? Incoming;
        public int IncomingNext;
        public int IncomingEnd;
    }

    /// <summary>An entry of the shared tier: one item, or a batch of them.</summary>
    private readonly struct SharedEntry(T item, T[]? batch)
    {
        /// <summary>The item, unless this is a batch.</summary>
        public readonly T Item = item;

        /// <summary>The items of a batch, oldest first, in an array they fill; <c>null</c> for one item.</summary>
        public readonly T[]? Batch = batch;
    }

    /// <summary>This pool's slot in the per-thread tier array, reserved for the process lifetime.</summary>
    private readonly int _tierIndex;

    // Never decremented: the pools are singletons built in static field initialisers, so this is a
    // construct-once count, not a live one. A test needing a second pool needs a distinct T.
    private static int _instanceCount;

    private readonly ConcurrentQueue<SharedEntry> _shared = new();

    /// <summary>
    /// Emptied <see cref="SharedEntry.Batch"/> arrays for the next batches, so that a thread trading with the
    /// shared tier allocates nothing once the arrays it needs exist.
    /// </summary>
    /// <remarks>
    /// Never trimmed: an array is only created when none is spare, so there are no more of them than
    /// batches were ever queued at once, and the two each thread may have in hand.
    /// </remarks>
    private readonly ConcurrentQueue<T[]> _spareBatches = new();

    private readonly int _localCapacity;

    /// <summary>Items the shared tier is given at a time; zero where they trade singly.</summary>
    private readonly int _batchSize;

    private readonly int _maxShared;

    /// <summary>
    /// Counts the items in <see cref="_shared"/> to bound it, as <see cref="ConcurrentQueue{T}.Count"/>
    /// counts entries and walks the segments to do it. Reserved before an enqueue and released after a
    /// dequeue, so it can read high but never low — zero proves the queue is empty, letting an empty
    /// local tier skip it entirely.
    /// </summary>
    private int _sharedCount;

    /// <param name="localCapacity">Items each thread may retain. Overflow goes to the shared queue: half of
    /// this at a time where that is <see cref="MinBatchSize"/> items or more, else item by item. A thread
    /// trading in batches may also hold one it has yet to fill and one it has yet to use up.</param>
    /// <param name="maxShared">Items the shared queue may retain; further returns are dropped.</param>
    public EvmObjectPool(int localCapacity = DefaultLocalCapacity, int maxShared = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(localCapacity);
        ArgumentOutOfRangeException.ThrowIfNegative(maxShared);
        _localCapacity = localCapacity;
        int batchSize = localCapacity / 2;
        _batchSize = batchSize >= MinBatchSize ? batchSize : 0;
        _maxShared = maxShared;
        // Throws rather than asserts: Debug.Assert is erased from Release and CI runs -c release, so an
        // assertion would guard the type's most dangerous property in neither the node nor the build.
        // Every pool is a static field initialiser, so a violation fails at type init instead of
        // silently splitting one type's items across two free lists.
        if (Interlocked.Increment(ref _instanceCount) != 1)
        {
            ThrowDuplicatePool();
        }

        // Reserved after the uniqueness check so a rejected pool does not consume a slot.
        _tierIndex = EvmPoolTiers.Reserve();
    }

    /// <summary>Reads this pool's local tier for the calling thread.</summary>
    /// <remarks>
    /// The slot is reserved to this instance, which is therefore its only writer, so whatever it holds is
    /// this instantiation's tier. That makes the cast a reinterpret; a checked one would put a helper call
    /// back on the per-frame path.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LocalTier? GetLocalTier() => Unsafe.As<LocalTier>(
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(EvmPoolTiers.Current), (uint)_tierIndex));

    public bool TryDequeue([MaybeNullWhen(false)] out T item)
    {
        LocalTier? local = GetLocalTier();
        if (local is not null)
        {
            int count = local.Count - 1;
            if (count >= 0)
            {
                T[] items = local.Items;
                item = items[count];
                // Don't keep the item reachable while it is rented out.
                items[count] = default!;
                local.Count = count;
                return true;
            }
        }

        return TryDequeueOverflow(local, out item);
    }

    public void Enqueue(T item)
    {
        LocalTier local = GetLocalTier() ?? CreateLocalTier();
        T[] items = local.Items;
        int count = local.Count;
        if ((uint)count < (uint)items.Length)
        {
            // The array is created in CreateLocalTier as exactly T[] and never escapes this type, so
            // the covariance check a plain store would emit is dead weight: on the three reference-type
            // pools the generic code is shared, the JIT cannot prove the store type-exact, and it
            // lowers to an out-of-line CORINFO_HELP_ARRADDR_ST on the per-frame return path. The
            // (uint) comparison above replaces the bounds check that Unsafe.Add skips.
            Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(items), (uint)count) = item;
            local.Count = count + 1;
            return;
        }

        EnqueueOverflow(local, item);
    }

    // Out of line so the array allocation and its generic-dictionary lookup stay off the per-frame
    // return path, as TryDequeueOverflow and EnqueueOverflow already are. Runs once per thread per pool, so
    // re-reading the tier array and taking its bounds check costs nothing measurable.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private LocalTier CreateLocalTier()
    {
        LocalTier local = new() { Items = new T[_localCapacity] };
        EvmPoolTiers.Current[_tierIndex] = local;
        return local;
    }

    /// <summary>
    /// Rents past an empty local tier: the oldest of what the calling thread has left of its last batch, of
    /// the shared tier, and of the returns the thread has yet to hand over, in that order.
    /// </summary>
    /// <param name="local">The calling thread's tier, unless it is yet to be created.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryDequeueOverflow(LocalTier? local, [MaybeNullWhen(false)] out T item)
    {
        T[]? incoming = local?.Incoming;
        if (incoming is not null)
        {
            int next = local!.IncomingNext;
            item = incoming[next];
            // Don't keep the item reachable while it is rented out.
            incoming[next] = default!;
            if (++next == local.IncomingEnd)
            {
                local.Incoming = null;
                RecycleBatch(local, incoming);
            }
            else
            {
                local.IncomingNext = next;
            }

            return true;
        }

        if (Volatile.Read(ref _sharedCount) > 0 && _shared.TryDequeue(out SharedEntry entry))
        {
            T[]? batch = entry.Batch;
            if (batch is null)
            {
                Interlocked.Decrement(ref _sharedCount);
                item = entry.Item;
                return true;
            }

            Interlocked.Add(ref _sharedCount, -batch.Length);
            local ??= CreateLocalTier();
            item = batch[0];
            batch[0] = default!;
            local.Incoming = batch;
            local.IncomingNext = 1;
            local.IncomingEnd = batch.Length;
            return true;
        }

        if (local is not null && local.OutgoingCount > 0)
        {
            T[] outgoing = local.Outgoing!;
            item = outgoing[0];
            outgoing[0] = default!;
            if (local.OutgoingCount > 1)
            {
                // The rest follows oldest first, like a batch that has been to the shared tier and back.
                local.Incoming = outgoing;
                local.IncomingNext = 1;
                local.IncomingEnd = local.OutgoingCount;
                local.Outgoing = null;
            }

            local.OutgoingCount = 0;
            return true;
        }

        item = default!;
        return false;
    }

    /// <summary>Keeps an emptied batch array for the next batch of <paramref name="local"/>, or of any thread.</summary>
    private void RecycleBatch(LocalTier local, T[] batch)
    {
        if (local.Outgoing is null)
        {
            local.Outgoing = batch;
        }
        else
        {
            _spareBatches.Enqueue(batch);
        }
    }

    /// <summary>
    /// Returns <paramref name="item"/> when <paramref name="local"/>, the calling thread's tier, is full: adds it to
    /// the batch the thread is filling, and hands that to the shared tier once it is full.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnqueueOverflow(LocalTier local, T item)
    {
        int batchSize = _batchSize;
        if (batchSize == 0)
        {
            EnqueueShared(item);
            return;
        }

        T[]? outgoing = local.Outgoing;
        if (outgoing is null)
        {
            if (!_spareBatches.TryDequeue(out outgoing))
            {
                outgoing = new T[batchSize];
            }

            local.Outgoing = outgoing;
        }

        int count = local.OutgoingCount;
        // As in Enqueue: the array is exactly T[], and count is below its length until the batch leaves.
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(outgoing), (uint)count) = item;
        if (++count < batchSize)
        {
            local.OutgoingCount = count;
            return;
        }

        local.OutgoingCount = 0;
        if (TryReserveShared(batchSize))
        {
            local.Outgoing = null;
            _shared.Enqueue(new SharedEntry(default!, outgoing));
            return;
        }

        // Too close to its bound for a batch, the shared tier takes the items it still has room for one by
        // one, so the bound is reached exactly and only then are returns dropped.
        for (int i = 0; i < outgoing.Length; i++)
        {
            EnqueueShared(outgoing[i]);
            outgoing[i] = default!;
        }
    }

    /// <summary>Reserves room for <paramref name="count"/> items in the shared tier, unless that exceeds its bound.</summary>
    /// <remarks>Reserving before the enqueue is what lets the bound cost no queue walk.</remarks>
    private bool TryReserveShared(int count)
    {
        if (Interlocked.Add(ref _sharedCount, count) > _maxShared)
        {
            Interlocked.Add(ref _sharedCount, -count);
            return false;
        }

        return true;
    }

    /// <summary>Returns <paramref name="item"/> to the shared tier, bypassing the calling thread's local tier.</summary>
    /// <remarks>
    /// For an item whose owner ends its life on a thread that may never rent from this pool again: kept in that
    /// thread's local tier, it would be out of reach of every other thread.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void EnqueueShared(T item)
    {
        if (TryReserveShared(1))
        {
            _shared.Enqueue(new SharedEntry(item, null));
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowDuplicatePool() =>
        throw new InvalidOperationException(
            $"{typeof(T).Name} is pooled by more than one {nameof(EvmObjectPool<>)}; each would keep its own " +
            "per-thread free list, halving reuse and doubling retention. Hoist the pool to a single instance.");
}
