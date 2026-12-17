// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// Prototype (not for merge): once a contract has missed every managed cache <see cref="MissThreshold"/> times,
/// scans its whole flat storage range once on a background thread so the OS page cache holds it.
/// </summary>
/// <remarks>
/// Storage keys start with the first 4 bytes of the address hash, so one contract's slots are one contiguous range.
/// The scan does not fill the block cache: a large contract would evict everything else from it. Later point reads
/// in the range then cost a page-cache read and a block decode instead of an SSD read.
/// </remarks>
public static class HotStorageRangeWarmer
{
    private const int MissThreshold = 16;
    private const long MaxKeysPerRange = 60_000_000;
    private const long MaxTotalKeys = 250_000_000;
    private const int Queued = int.MinValue;

    private static ISortedKeyValueStore? _storage;
    private static readonly List<ISortedKeyValueStore> _attached = [];
    private static readonly ConcurrentDictionary<uint, int> _missesByPrefix = new();
    private static readonly Channel<(Address Address, uint Prefix)> _queue = Channel.CreateUnbounded<(Address, uint)>(new UnboundedChannelOptions { SingleReader = true });
    private static long _totalKeys;
    private static long _totalBytes;
    private static long _totalTicks;
    private static int _ranges;

    /// <remarks>
    /// The startup pipeline warmer opens a throwaway node next to the real one, so the latest store is used until it is
    /// found disposed, and then the one attached before it.
    /// </remarks>
    public static bool Attach(ISortedKeyValueStore storage)
    {
        bool first;
        lock (_attached)
        {
            first = _attached.Count == 0;
            _attached.Add(storage);
            _storage = storage;
        }
        if (!first) return true;
        Thread thread = new(Run) { IsBackground = true, Name = "HotRangeWarmer", Priority = ThreadPriority.BelowNormal };
        thread.Start();
        return true;
    }

    public static void OnSlotMiss(Address address)
    {
        if (_storage is null || Volatile.Read(ref _totalKeys) >= MaxTotalKeys) return;
        ValueHash256 addrHash = address.ToAccountPath;
        uint prefix = BinaryPrimitives.ReadUInt32BigEndian(addrHash.Bytes);
        int misses = _missesByPrefix.AddOrUpdate(prefix, 1, static (_, count) => count == Queued ? Queued : count + 1);
        if (misses == MissThreshold && _missesByPrefix.TryUpdate(prefix, Queued, MissThreshold))
        {
            _queue.Writer.TryWrite((address, prefix));
        }
    }

    private static void Run()
    {
        ChannelReader<(Address Address, uint Prefix)> reader = _queue.Reader;
        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            while (reader.TryRead(out (Address Address, uint Prefix) item))
            {
                if (Volatile.Read(ref _totalKeys) >= MaxTotalKeys) continue;
                try
                {
                    Warm(item.Address, item.Prefix);
                }
                catch (ObjectDisposedException) when (DropDisposedStore())
                {
                    Warm(item.Address, item.Prefix);
                }
                catch (Exception e)
                {
                    Console.WriteLine($"HotRangeWarm {item.Address} failed: {e.Message}");
                }
            }
        }
    }

    private static bool DropDisposedStore()
    {
        lock (_attached)
        {
            if (_storage is not null) _attached.Remove(_storage);
            _storage = _attached.Count == 0 ? null : _attached[^1];
            Console.WriteLine($"HotRangeWarm dropped a disposed store, {_attached.Count} left");
            return _storage is not null;
        }
    }

    private static void Warm(Address address, uint prefix)
    {
        ISortedKeyValueStore? storage = _storage;
        if (storage is null || prefix == uint.MaxValue) return;
        Span<byte> first = stackalloc byte[4];
        Span<byte> last = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(first, prefix);
        BinaryPrimitives.WriteUInt32BigEndian(last, prefix + 1);

        long start = Stopwatch.GetTimestamp();
        long keys = 0;
        long bytes = 0;
        using (ISortedView view = storage.GetViewBetween(first, last, ReadFlags.HintCacheMiss | ReadFlags.HintReadAhead))
        {
            while (keys < MaxKeysPerRange && view.MoveNext())
            {
                keys++;
                bytes += view.CurrentKey.Length + view.CurrentValue.Length;
            }
        }

        long ticks = Stopwatch.GetTimestamp() - start;
        long totalKeys = Interlocked.Add(ref _totalKeys, keys);
        long totalBytes = Interlocked.Add(ref _totalBytes, bytes);
        long totalTicks = Interlocked.Add(ref _totalTicks, ticks);
        int ranges = Interlocked.Increment(ref _ranges);
        if (keys >= 10_000 || ranges % 50 == 0)
        {
            Console.WriteLine($"HotRangeWarm {address} keys={keys} rawMB={bytes / 1_000_000.0:F1} ms={Stopwatch.GetElapsedTime(start, start + ticks).TotalMilliseconds:F0} " +
                              $"total ranges={ranges} keys={totalKeys} rawMB={totalBytes / 1_000_000.0:F0} ms={Stopwatch.GetElapsedTime(0, totalTicks).TotalMilliseconds:F0}");
        }
    }
}
