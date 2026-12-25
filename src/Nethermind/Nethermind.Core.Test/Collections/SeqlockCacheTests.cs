// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using NUnit.Framework;

namespace Nethermind.Core.Test.Collections;

public class SeqlockCacheTests
{
    /// <summary>
    /// All instances share the same 64-bit hash, forcing every key into the same
    /// cache set with the same header signature. Correctness depends entirely on
    /// the seqlock + Equals protocol — exactly where the ref-readonly bug lives.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SameHashKey(int id) : IHash64bit<SameHashKey>
    {
        public int Id = id;
        // Padding to ~48 bytes so the struct copy is non-trivial.
        private long _pad0, _pad1, _pad2, _pad3, _pad4;

        public readonly long GetHashCode64() => unchecked((long)0xDEAD_BEEF_CAFE_BABE);
        public readonly bool Equals(in SameHashKey other) => Id == other.Id;
    }

    private readonly struct InterleavedValue(UInt256 value) : IEquatable<InterleavedValue>
    {
        public static Action? OnEquals;
        private readonly UInt256 _value = value;

        public bool Equals(InterleavedValue other)
        {
            Action? callback = OnEquals;
            OnEquals = null;
            callback?.Invoke();
            return _value == other._value;
        }
    }

    [Test]
    public void TrySetExclusive_rechecks_header_after_value_comparison([Values] bool changeOtherWay)
    {
        SeqlockCache<ZeroHashKey, InterleavedValue> cache = new(1);
        ZeroHashKey key = new(1);
        InterleavedValue original = new(UInt256.One);
        cache.Set(in key, original);
        ZeroHashKey changedKey = changeOtherWay ? new(2) : key;
        InterleavedValue.OnEquals = () => cache.Set(in changedKey, new InterleavedValue(UInt256.MaxValue));
        try
        {
            Assert.That(cache.TrySetExclusive(in key, original), Is.False);
        }
        finally
        {
            InterleavedValue.OnEquals = null;
        }
    }

    [Test]
    public void Prefetch_leaves_what_the_cache_holds()
    {
        CheckPrefetch(CreateValue(1));
        CheckPrefetch(UInt256.MaxValue);
    }

    private static void CheckPrefetch<T>(T value)
    {
        SeqlockCache<StorageCell, T> cache = new();
        StorageCell held = CreateKey(1), absent = CreateKey(2);
        cache.Set(in held, value);

        cache.Prefetch(in held);
        cache.Prefetch(in absent);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryGetValue(in held, out T? found), Is.True);
            Assert.That(found, Is.EqualTo(value));
            Assert.That(cache.TryGetValue(in absent, out _), Is.False);
        }
    }

    private static StorageCell CreateKey(int seed)
    {
        byte[] addressBytes = new byte[20];
        new Random(seed).NextBytes(addressBytes);
        return new StorageCell(new Address(addressBytes), new UInt256((ulong)seed));
    }

    private static byte[] CreateValue(int seed)
    {
        byte[] value = new byte[32];
        new Random(seed).NextBytes(value);
        return value;
    }

    /// <summary>Hashes to zero, so way 0 is entry 0 and way 1 is the first entry of the second half.</summary>
    private readonly struct ZeroHashKey(int id) : IHash64bit<ZeroHashKey>
    {
        private readonly int _id = id;

        public long GetHashCode64() => 0;
        public bool Equals(in ZeroHashKey other) => _id == other._id;
    }

    private static Array Entries<TKey, TValue>(SeqlockCache<TKey, TValue> cache)
        where TKey : struct, IHash64bit<TKey>
        => (Array)typeof(SeqlockCache<TKey, TValue>)
            .GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(cache)!;

    private static object? EntryValue(Array entries, int index)
    {
        object entry = entries.GetValue(index)!;
        return entry.GetType().GetField("Value")!.GetValue(entry);
    }

    private static void LockEntry(Array entries, int index)
    {
        object entry = entries.GetValue(index)!;
        FieldInfo header = entry.GetType().GetField("HashEpochSeqLock")!;
        header.SetValue(entry, (long)header.GetValue(entry)! | long.MinValue);
        entries.SetValue(entry, index);
    }

    private static long EntryHeader(Array entries, int index)
    {
        object entry = entries.GetValue(index)!;
        return (long)entry.GetType().GetField("HashEpochSeqLock")!.GetValue(entry)!;
    }

    [Test]
    public void Numeric_values_preserve_all_limbs_and_zero([Values] bool exclusive)
    {
        SeqlockCache<ZeroHashKey, UInt256> cache = new(1);
        ZeroHashKey key = new(1);
        UInt256[] values = [UInt256.Zero, UInt256.One, new(1_000_000_000_000_000_000UL), new(1, 2, 3, 4), UInt256.MaxValue];
        foreach (UInt256 expected in values)
        {
            if (exclusive) Assert.That(cache.TrySetExclusive(in key, in expected), Is.True);
            else cache.Set(in key, in expected);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.TryGetValue(in key, out UInt256 actual), Is.True);
                Assert.That(actual, Is.EqualTo(expected));
            }
            long header = EntryHeader(Entries(cache), 0);
            if (exclusive) Assert.That(cache.TrySetExclusive(in key, in expected), Is.True);
            else cache.Set(in key, in expected);
            Assert.That(EntryHeader(Entries(cache), 0), Is.EqualTo(header));
        }
        cache.Clear();
        Assert.That(cache.TryGetValue(in key, out _), Is.False);
    }

    [Test]
    public void Sequence_wrap_publishes_without_clearing_other_entries([Values] bool exclusive, [Values] bool replaceKey)
    {
        SeqlockCache<ZeroHashKey, UInt256> cache = new(1);
        ZeroHashKey key = new(1);
        ZeroHashKey otherKey = new(2);
        cache.Set(in key, UInt256.One);
        UInt256 otherValue = new(1, 2, 3, 4);
        cache.Set(in otherKey, in otherValue);
        Array entries = Entries(cache);
        int entryIndex = replaceKey ? 2 : 0;
        long initialHeader = EntryHeader(entries, entryIndex);
        object entry = entries.GetValue(entryIndex)!;
        entry.GetType().GetField("HashEpochSeqLock")!.SetValue(entry, initialHeader | SeqlockHeader.SeqMask);
        entries.SetValue(entry, entryIndex);

        if (replaceKey)
        {
            otherKey = key;
            otherValue = UInt256.One;
            key = new(3);
        }
        if (exclusive) Assert.That(cache.TrySetExclusive(in key, UInt256.MaxValue), Is.True);
        else cache.Set(in key, UInt256.MaxValue);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(EntryHeader(entries, entryIndex), Is.EqualTo(initialHeader & ~SeqlockHeader.SeqMask));
            Assert.That(cache.TryGetValue(in key, out UInt256 actual), Is.True);
            Assert.That(actual, Is.EqualTo(UInt256.MaxValue));
            Assert.That(cache.TryGetValue(in otherKey, out UInt256 otherActual), Is.True);
            Assert.That(otherActual, Is.EqualTo(otherValue));
        }
    }

    [Test]
    public void Epoch_wrap_empties_the_cache_and_keeps_it_working()
    {
        SeqlockCache<ZeroHashKey, UInt256> cache = new(1);
        ZeroHashKey key = new(1);
        cache.Set(in key, UInt256.One);

        for (int i = 0; i < 1 << 16; i++)
        {
            cache.Clear();
        }

        bool foundAfterWrap = cache.TryGetValue(in key, out _);
        cache.Set(in key, UInt256.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundAfterWrap, Is.False);
            Assert.That(cache.TryGetValue(in key, out UInt256 actual), Is.True);
            Assert.That(actual, Is.EqualTo(UInt256.MaxValue));
        }
    }

    [Test]
    public void Writer_that_read_the_tag_before_the_wrap_does_not_publish_after_it()
    {
        SeqlockCache<ZeroHashKey, UInt256> cache = new(1);
        ZeroHashKey key = new(1);
        FieldInfo epoch = typeof(SeqlockCache<ZeroHashKey, UInt256>).GetField("_shiftedEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!;
        epoch.SetValue(cache, SeqlockHeader.EpochMask);
        long staleTag = SeqlockHeader.EpochMask | SeqlockHeader.OccupiedBit;
        cache.Clear();

        Array entries = Entries(cache);
        object?[] arguments = [entries.GetValue(0), EntryHeader(entries, 0), key, UInt256.One, staleTag, false];
        MethodInfo write = cache.GetType().GetMethod("WriteEntry", BindingFlags.NonPublic | BindingFlags.Instance)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(write.Invoke(cache, arguments), Is.False);
            Assert.That((long)epoch.GetValue(cache)!, Is.Zero);
        }
    }

    [Test]
    public void Delayed_writer_cannot_restore_an_older_epoch()
    {
        SeqlockCache<ZeroHashKey, UInt256> cache = new(1);
        ZeroHashKey key = new(1);
        cache.Set(in key, UInt256.One);
        long oldTag = EntryHeader(Entries(cache), 0) & ~SeqlockHeader.SeqMask;
        cache.Clear();
        cache.Set(in key, UInt256.MaxValue);

        Array entries = Entries(cache);
        object?[] arguments = [entries.GetValue(0), EntryHeader(entries, 0), key, UInt256.One, oldTag, false];
        MethodInfo write = cache.GetType().GetMethod("WriteEntry", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.That(write.Invoke(cache, arguments), Is.False);
    }

    [Test]
    public async Task Concurrent_numeric_values_do_not_tear_or_cross_keys([Values] bool clear)
    {
        SeqlockCache<SameHashKey, UInt256> cache = new(2);
        using Barrier start = new(4);
        Task[] tasks = new Task[4];
        int totalHits = 0;
        for (int worker = 0; worker < tasks.Length; worker++)
        {
            int workerId = worker;
            tasks[worker] = Task.Run(() =>
            {
                start.SignalAndWait();
                int hits = 0;
                for (int i = 1; i <= 100_000; i++)
                {
                    int id = (i + workerId) % 3;
                    SameHashKey key = new(id);
                    ulong stamp = (ulong)i;
                    UInt256 written = new(stamp, ~stamp, (ulong)id, stamp);
                    cache.Set(in key, in written);
                    if (cache.TryGetValue(in key, out UInt256 read))
                    {
                        hits++;
                        UInt256 expected = new(read.u0, ~read.u0, (ulong)id, read.u0);
                        if (read != expected) Assert.Fail($"Torn value or wrong key: {read}");
                    }
                    if (clear && (i & 1023) == 0) cache.Clear();
                }
                Interlocked.Add(ref totalHits, hits);
            });
        }
        await Task.WhenAll(tasks);
        // Not per worker: a writer preempted mid-write keeps its entry locked, and while both ways of the set are
        // locked every read misses, which can span a running worker's whole loop.
        Assert.That(totalHits, Is.GreaterThan(0));
    }

    [Test]
    public void New_cache_returns_miss()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);

        bool found = cache.TryGetValue(in key, out byte[]? value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.False);
            Assert.That(value, Is.Null);
        }
    }

    [Test]
    public void Set_then_get_returns_value()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] expected = CreateValue(1);

        cache.Set(in key, expected);
        bool found = cache.TryGetValue(in key, out byte[]? value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.SameAs(expected));
        }
    }

    [Test]
    public void Set_overwrites_existing_value()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] first = CreateValue(1);
        byte[] second = CreateValue(2);

        cache.Set(in key, first);
        cache.Set(in key, second);
        bool found = cache.TryGetValue(in key, out byte[]? value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.SameAs(second));
        }
    }

    [Test]
    public void Set_with_same_value_is_noop()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] expected = CreateValue(1);

        cache.Set(in key, expected);
        cache.Set(in key, expected); // Same reference - should be fast-path no-op
        bool found = cache.TryGetValue(in key, out byte[]? value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.SameAs(expected));
        }
    }

    [Test]
    public void Null_value_can_be_stored_and_retrieved()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);

        cache.Set(in key, null);
        bool found = cache.TryGetValue(in key, out byte[]? value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.Null);
        }
    }

    [Test]
    public void GetOrAdd_returns_existing_value()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] expected = CreateValue(1);

        cache.Set(in key, expected);
        byte[]? result = cache.GetOrAdd(in key, static (in StorageCell _) => new byte[32]);

        Assert.That(result, Is.SameAs(expected));
    }

    [Test]
    public void GetOrAdd_calls_factory_on_miss()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] factoryResult = CreateValue(1);

        byte[]? result = cache.GetOrAdd(in key, (in StorageCell _) => factoryResult);

        Assert.That(result, Is.SameAs(factoryResult));

        // Value should now be cached
        bool found = cache.TryGetValue(in key, out byte[]? cached);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(cached, Is.SameAs(factoryResult));
        }
    }

    [Test]
    public void GetOrAdd_with_func_returns_existing_value()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] expected = CreateValue(1);

        cache.Set(in key, expected);
        byte[]? result = cache.GetOrAdd(in key, static (in _) => new byte[32]);

        Assert.That(result, Is.SameAs(expected));
    }

    [Test]
    public void GetOrAdd_with_func_calls_factory_on_miss()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] factoryResult = CreateValue(1);

        byte[]? result = cache.GetOrAdd(in key, (in _) => factoryResult);

        Assert.That(result, Is.SameAs(factoryResult));
    }

    [Test]
    public void GetOrAdd_with_state_returns_existing_value()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] expected = CreateValue(1);

        cache.Set(in key, expected);
        byte[]? result = cache.GetOrAdd(in key, 42, static (in StorageCell _, int _) => new byte[32]);

        Assert.That(result, Is.SameAs(expected));
    }

    [Test]
    public void GetOrAdd_with_state_calls_factory_on_miss()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] factoryResult = CreateValue(1);

        byte[]? result = cache.GetOrAdd(in key, factoryResult, static (in StorageCell _, byte[] state) => state);

        Assert.That(result, Is.SameAs(factoryResult));

        // Value should now be cached
        bool found = cache.TryGetValue(in key, out byte[]? cached);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(cached, Is.SameAs(factoryResult));
        }
    }

    [Test]
    public void Clear_invalidates_all_entries()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key1 = CreateKey(1);
        StorageCell key2 = CreateKey(2);

        cache.Set(in key1, CreateValue(1));
        cache.Set(in key2, CreateValue(2));

        cache.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cache.TryGetValue(in key1, out _), Is.False);
            Assert.That(cache.TryGetValue(in key2, out _), Is.False);
        }
    }

    [Test]
    public void Clear_allows_new_entries()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] beforeClear = CreateValue(1);
        byte[] afterClear = CreateValue(2);

        cache.Set(in key, beforeClear);
        cache.Clear();
        cache.Set(in key, afterClear);

        bool found = cache.TryGetValue(in key, out byte[]? value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(value, Is.SameAs(afterClear));
        }
    }

    [Test]
    public void Multiple_clears_work()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);

        for (int i = 0; i < 100; i++)
        {
            byte[] value = CreateValue(i);
            cache.Set(in key, value);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.TryGetValue(in key, out byte[]? retrieved), Is.True);
                Assert.That(retrieved, Is.SameAs(value));
            }
            cache.Clear();
            Assert.That(cache.TryGetValue(in key, out _), Is.False);
        }
    }

    [Test]
    public void Different_keys_can_be_stored()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        const int count = 100;

        StorageCell[] keys = new StorageCell[count];
        byte[][] values = new byte[count][];

        for (int i = 0; i < count; i++)
        {
            keys[i] = CreateKey(i);
            values[i] = CreateValue(i);
            cache.Set(in keys[i], values[i]);
        }

        // Note: This is a direct-mapped cache, so some entries may be evicted
        // due to hash collisions. We just verify that at least some survive.
        int hits = 0;
        for (int i = 0; i < count; i++)
        {
            if (cache.TryGetValue(in keys[i], out byte[]? value) && ReferenceEquals(value, values[i]))
            {
                hits++;
            }
        }

        Assert.That(hits, Is.GreaterThan(0), "at least some entries should survive");
    }

    [Test]
    public void Concurrent_reads_are_safe()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] expected = CreateValue(1);
        cache.Set(in key, expected);

        const int threadCount = 8;
        const int iterations = 10000;
        int successCount = 0;

        Parallel.For(0, threadCount, _ =>
        {
            for (int i = 0; i < iterations; i++)
            {
                if (cache.TryGetValue(in key, out byte[]? value) && ReferenceEquals(value, expected))
                {
                    Interlocked.Increment(ref successCount);
                }
            }
        });

        Assert.That(successCount, Is.EqualTo(threadCount * iterations));
    }

    [Test]
    public void Concurrent_writes_do_not_corrupt()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);

        const int threadCount = 8;
        const int iterations = 1000;
        byte[][] values = new byte[threadCount][];
        for (int i = 0; i < threadCount; i++)
        {
            values[i] = CreateValue(i);
        }

        Parallel.For(0, threadCount, t =>
        {
            for (int i = 0; i < iterations; i++)
            {
                cache.Set(in key, values[t]);
            }
        });

        // After concurrent writes, the cache should contain one of the values
        bool found = cache.TryGetValue(in key, out byte[]? result);
        if (found)
        {
            // Value should be one of the values we wrote
            bool isValid = false;
            for (int i = 0; i < threadCount; i++)
            {
                if (ReferenceEquals(result, values[i]))
                {
                    isValid = true;
                    break;
                }
            }
            Assert.That(isValid, Is.True, "cached value should be one of the written values");
        }
    }

    [Test]
    public void Concurrent_read_write_is_safe()
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] value1 = CreateValue(1);
        byte[] value2 = CreateValue(2);

        const int iterations = 10000;
        bool stop = false;

        // Writer thread
        Task writer = Task.Run(() =>
        {
            for (int i = 0; i < iterations && !stop; i++)
            {
                cache.Set(in key, i % 2 == 0 ? value1 : value2);
            }
        });

        // Reader thread
        int validReads = 0;
        int misses = 0;
        Task reader = Task.Run(() =>
        {
            for (int i = 0; i < iterations; i++)
            {
                if (cache.TryGetValue(in key, out byte[]? value))
                {
                    // Value should be either value1 or value2
                    if (ReferenceEquals(value, value1) || ReferenceEquals(value, value2))
                    {
                        Interlocked.Increment(ref validReads);
                    }
                }
                else
                {
                    Interlocked.Increment(ref misses);
                }
            }
        });

        Task.WaitAll(writer, reader);
        stop = true;

        // All reads should have returned valid values (or miss due to concurrent write)
        Assert.That((validReads + misses), Is.EqualTo(iterations));
    }

    [Test]
    public void TrySetExclusive_writes_value([Values] bool present)
    {
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        if (present) cache.Set(in key, CreateValue(1));
        byte[] value = CreateValue(2);

        bool written = cache.TrySetExclusive(in key, value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Is.True);
            Assert.That(cache.TryGetValue(in key, out byte[]? found), Is.True);
            Assert.That(found, Is.SameAs(value));
        }
    }

    [Test]
    public void TrySetExclusive_updates_every_way_holding_the_key()
    {
        SeqlockCache<ZeroHashKey, byte[]> cache = new(setsBits: 4);
        ZeroHashKey key = new(1);
        cache.Set(in key, CreateValue(1));
        Array entries = Entries(cache);
        int way1 = entries.Length / 2;
        // Only concurrent writers that skipped a locked way leave a key in both ways, so plant that state directly.
        entries.SetValue(entries.GetValue(0), way1);
        byte[] value = CreateValue(2);

        bool written = cache.TrySetExclusive(in key, value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Is.True);
            Assert.That(EntryValue(entries, 0), Is.SameAs(value), "way 0");
            Assert.That(EntryValue(entries, way1), Is.SameAs(value), "way 1");
        }
    }

    [Test]
    public void TrySetExclusive_same_reference_leaves_the_entry_untouched()
    {
        SeqlockCache<ZeroHashKey, byte[]> cache = new(setsBits: 4);
        ZeroHashKey key = new(1);
        byte[] value = CreateValue(1);
        cache.Set(in key, value);
        Array entries = Entries(cache);
        long headerBefore = EntryHeader(entries, 0);

        bool written = cache.TrySetExclusive(in key, value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Is.True);
            Assert.That(EntryHeader(entries, 0), Is.EqualTo(headerBefore), "re-offering the cached reference must not bump the sequence");
            Assert.That(EntryValue(entries, 0), Is.SameAs(value));
        }
    }

    [Test]
    public void Locked_entry_is_rejected([Values] bool exclusive)
    {
        SeqlockCache<ZeroHashKey, UInt256> cache = new(setsBits: 4);
        ZeroHashKey key = new(1);
        cache.Set(in key, new UInt256(1, 2, 3, 4));
        LockEntry(Entries(cache), 0);

        bool success = exclusive ? cache.TrySetExclusive(in key, UInt256.MaxValue) : cache.TryGetValue(in key, out _);
        Assert.That(success, Is.False);
    }

    [Test]
    public void AddressAsKey_works_with_cache()
    {
        SeqlockCache<AddressAsKey, Account> cache = new();
        Address address = new("0x1234567890123456789012345678901234567890");
        AddressAsKey key = address;
        Account account = new(100, 1);

        cache.Set(in key, account);
        bool found = cache.TryGetValue(in key, out Account? result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(result, Is.SameAs(account));
        }
    }

    [Test]
    public void Hash256AsKey_works_with_cache()
    {
        SeqlockCache<Hash256AsKey, byte[]> cache = new();
        Hash256 hash = new("0x1234567890123456789012345678901234567890123456789012345678901234");
        Hash256AsKey key = hash;
        byte[] value = CreateValue(3);

        cache.Set(in key, value);
        bool found = cache.TryGetValue(in key, out byte[]? result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(result, Is.SameAs(value));
        }
    }

    [Test]
    public void Concurrent_set_same_value_fast_path_is_safe()
    {
        // Tests the fast-path optimization where Set skips write if value matches.
        // This exercises the seqlock protocol in the fast-path to avoid torn reads.
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[] value = CreateValue(1);

        cache.Set(in key, value);

        const int threadCount = 8;
        const int iterations = 10000;

        // Multiple threads all trying to set the same key to the same value
        // This hammers the fast-path check
        Parallel.For(0, threadCount, _ =>
        {
            for (int i = 0; i < iterations; i++)
            {
                cache.Set(in key, value);
            }
        });

        // Value should still be retrievable and correct
        bool found = cache.TryGetValue(in key, out byte[]? result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(result, Is.SameAs(value));
        }
    }

    [Test]
    public void Concurrent_read_write_returns_correct_value_for_key()
    {
        // All keys share the same hash → same 2 slots (way 0 + way 1).
        // The hash-signature check always passes, so correctness relies on seqlock + Equals.
        SeqlockCache<SameHashKey, object> cache = new(1);

        const int keyCount = 16;
        const int writerCount = 4;
        // Keeps every cache below one 16-bit sequence cycle, past which a stalled reader can hit the documented ABA.
        const int roundsPerCache = (1 << 16) / (writerCount * keyCount) - 1;
        SameHashKey[] keys = new SameHashKey[keyCount];
        object[] values = new object[keyCount];
        for (int i = 0; i < keyCount; i++)
        {
            keys[i] = new SameHashKey(i);
            values[i] = new object(); // unique reference identity
        }

        using CancellationTokenSource cts = new();
        string? failure = null;
        int failureCount = 0;

        // 4 writers continuously cycling through all key-value pairs, moving to a fresh cache before its sequences can wrap
        Task writing = Task.Run(() =>
        {
            Task[] writers = new Task[writerCount];
            while (!cts.IsCancellationRequested && failure is null)
            {
                SeqlockCache<SameHashKey, object> current = cache;
                for (int w = 0; w < writers.Length; w++)
                {
                    writers[w] = Task.Run(() =>
                    {
                        for (int round = 0; round < roundsPerCache && failure is null; round++)
                        {
                            for (int i = 0; i < keyCount; i++)
                            {
                                SameHashKey k = keys[i];
                                current.Set(in k, values[i]);
                            }
                        }
                    });
                }

                Task.WaitAll(writers);
                Volatile.Write(ref cache, new SeqlockCache<SameHashKey, object>(1));
            }
        });

        // 4 readers: if TryGetValue(key_i) hits, the value MUST be values[i]
        Task[] readers = new Task[4];
        for (int r = 0; r < readers.Length; r++)
        {
            int readerIndex = r;
            readers[r] = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested && failure is null)
                {
                    SeqlockCache<SameHashKey, object> current = Volatile.Read(ref cache);
                    for (int i = 0; i < keyCount; i++)
                    {
                        SameHashKey k = keys[i];
                        if (current.TryGetValue(in k, out object? val) && val is not null
                            && !ReferenceEquals(val, values[i]))
                        {
                            Interlocked.Increment(ref failureCount);
                            Interlocked.CompareExchange(
                                ref failure,
                                $"Key[{i}] returned wrong value (reader {readerIndex})",
                                null);
                        }
                    }
                }
            });
        }

        // Cancel from the test thread: a timer callback needs a pool thread, which the spinning tasks can starve.
        Thread.Sleep(TimeSpan.FromSeconds(2));
        cts.Cancel();
        writing.Wait();
        Task.WaitAll(readers);

        Assert.That(failure, Is.Null, $"wrong key-value pairing detected {failureCount} time(s)");
    }

    [Test]
    public void Concurrent_set_alternating_values_is_safe()
    {
        // Tests concurrent writes with different values interleaved with same-value writes.
        // Exercises both the fast-path (same value) and slow-path (different value).
        SeqlockCache<StorageCell, byte[]> cache = new();
        StorageCell key = CreateKey(1);
        byte[][] values = new byte[4][];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = CreateValue(i);
        }

        const int threadCount = 8;
        const int iterations = 5000;

        Parallel.For(0, threadCount, t =>
        {
            for (int i = 0; i < iterations; i++)
            {
                // Each thread cycles through values, creating both fast-path and slow-path scenarios
                cache.Set(in key, values[(t + i) % values.Length]);
            }
        });

        // After all writes, cache should contain one of the valid values
        bool found = cache.TryGetValue(in key, out byte[]? result);
        if (found)
        {
            bool isValid = Array.Exists(values, v => ReferenceEquals(v, result));
            Assert.That(isValid, Is.True, "cached value should be one of the written values");
        }
    }

    [TestCase(1)]
    [TestCase(SeqlockCache<StorageCell, byte[]>.DefaultSetsBits)]
    [TestCase(SeqlockCache<StorageCell, byte[]>.MaxSetsBits)]
    public void Custom_size_set_then_get_returns_value(int setsBits)
    {
        SeqlockCache<StorageCell, byte[]> cache = new(setsBits);

        for (int i = 0; i < 100; i++)
        {
            StorageCell key = CreateKey(i);
            cache.Set(in key, CreateValue(i));
        }

        int hits = 0;
        for (int i = 0; i < 100; i++)
        {
            StorageCell key = CreateKey(i);
            if (cache.TryGetValue(in key, out byte[]? value))
            {
                hits++;
                Assert.That(value, Is.EqualTo(CreateValue(i)));
            }
        }

        // 2-way associativity allows conflict evictions at tiny sizes, but every surviving
        // entry must round-trip; at realistic sizes all 100 keys must survive.
        if (setsBits >= SeqlockCache<StorageCell, byte[]>.DefaultSetsBits)
        {
            Assert.That(hits, Is.EqualTo(100));
        }
    }

    [TestCase(0)]
    [TestCase(-1)]
    [TestCase(SeqlockCache<StorageCell, byte[]>.MaxSetsBits + 1)]
    public void Invalid_size_throws(int setsBits)
        => Assert.Throws<ArgumentOutOfRangeException>(() => _ = new SeqlockCache<StorageCell, byte[]>(setsBits));

    [Test]
    public void Larger_cache_retains_working_set_that_overflows_default_capacity()
    {
        // ~1.5x the default 32K-entry capacity: the default cache must evict, the larger one retain.
        const int workingSet = 48_000;

        SeqlockCache<StorageCell, byte[]> defaultCache = new();
        SeqlockCache<StorageCell, byte[]> largeCache = new(17);
        byte[] value = CreateValue(0);

        for (int i = 0; i < workingSet; i++)
        {
            StorageCell key = CreateKey(i);
            defaultCache.Set(in key, value);
            largeCache.Set(in key, value);
        }

        int defaultHits = 0;
        int largeHits = 0;
        for (int i = 0; i < workingSet; i++)
        {
            StorageCell key = CreateKey(i);
            if (defaultCache.TryGetValue(in key, out _)) defaultHits++;
            if (largeCache.TryGetValue(in key, out _)) largeHits++;
        }

        Assert.That(largeHits, Is.GreaterThan((int)(workingSet * 0.95)));
        Assert.That(largeHits, Is.GreaterThan(defaultHits));
    }
}
