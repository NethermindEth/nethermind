// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Filters.Topics;
using Nethermind.Logging;
using Testably.Abstractions;

namespace Nethermind.Benchmarks.Store;

/// <summary>
/// Resolves the block numbers of an address filter from a RocksDB log index, reading the postings of the addresses
/// key by key or with one prepared multi-range scan.
/// </summary>
/// <remarks>
/// The index holds <see cref="Blocks"/> blocks of <see cref="LogsPerBlock"/> logs, with addresses drawn from a Zipf
/// distribution, so a few addresses log in almost every block and most of them rarely. It is built once under
/// <c>NETHERMIND_LOGINDEX_BENCH_DB</c> (the temp folder by default) and reused by later processes.
/// A cold iteration reopens the database after dropping its files from the page cache (Linux only), so its reads
/// come from the disk. <see cref="IoUring"/> sets <see cref="ILogIndexConfig.UseIoUring"/>. The multi-scan caps keep
/// their defaults.
/// </remarks>
[MemoryDiagnoser]
public class LogIndexMultiScanBenchmark
{
    private const int Blocks = 200_000;
    private const int LogsPerBlock = 30;
    private const int Population = 100_000;
    private const int RecentBlocks = 10_000;

    private string _dbPath = null!;
    private LogIndexStorage _storage = null!;
    private LogFilter _filter = null!;
    private int _from;

    /// <summary>Addresses in the filter; one takes the single-key path in both arms.</summary>
    [Params(1, 10, 100)]
    public int Keys { get; set; }

    [Params(false, true)]
    public bool MultiScan { get; set; }

    /// <summary>Whether each iteration starts with no block or page cache.</summary>
    [Params(false, true)]
    public bool Cold { get; set; }

    /// <summary>Whether the query covers the last <see cref="RecentBlocks"/> blocks or the whole index.</summary>
    [Params(true, false)]
    public bool Recent { get; set; }

    [Params(false, true)]
    public bool IoUring { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _dbPath = Environment.GetEnvironmentVariable("NETHERMIND_LOGINDEX_BENCH_DB")
            ?? Path.Combine(Path.GetTempPath(), "nethermind-logindex-multiscan-bench");
        string marker = Path.Combine(_dbPath, "complete-v1");
        if (!File.Exists(marker))
        {
            if (Directory.Exists(_dbPath)) Directory.Delete(_dbPath, recursive: true);
            Build();
            File.WriteAllText(marker, "");
        }

        _storage = Open(MultiScan, IoUring);

        Random random = new(Keys);
        HashSet<AddressAsKey> addresses = [];
        while (addresses.Count < Keys)
        {
            // Log-uniform ranks mix busy and rare addresses.
            int rank = (int)Math.Exp(random.NextDouble() * Math.Log(Population));
            addresses.Add(AddressAt(Math.Min(rank, Population - 1)));
        }

        _from = Recent ? Blocks - RecentBlocks : 0;
        _filter = new LogFilter(0, new BlockParameter((ulong)_from), new BlockParameter((ulong)Blocks - 1),
            new AddressFilter(addresses), SequenceTopicsFilter.AnyTopic);
    }

    [IterationSetup]
    public void DropCaches()
    {
        if (!Cold) return;

        Close(_storage);
        if (OperatingSystem.IsLinux())
        {
            foreach (string file in Directory.EnumerateFiles(_dbPath, "*", SearchOption.AllDirectories))
                DropFromPageCache(file);
        }

        _storage = Open(MultiScan, IoUring);
    }

    /// <remarks>
    /// Prints the peak working set of the process, which also counts the native read-ahead buffers that
    /// <see cref="MemoryDiagnoserAttribute"/> does not see. BenchmarkDotNet runs each case in its own process.
    /// </remarks>
    [GlobalCleanup]
    public void Cleanup()
    {
        Close(_storage);
        using Process process = Process.GetCurrentProcess();
        Console.WriteLine($"// PeakWorkingSet Keys={Keys} MultiScan={MultiScan} Cold={Cold} Recent={Recent} IoUring={IoUring}: {process.PeakWorkingSet64 / (1024 * 1024)} MiB");
    }

    [Benchmark]
    public long GetLogBlocks()
    {
        long count = 0;
        foreach (long _ in _storage.EnumerateBlockNumbersFor(_filter, (ulong)_from, Blocks - 1)) count++;
        return count;
    }

    private void Build()
    {
        double[] cumulative = new double[Population];
        double total = 0;
        for (int i = 0; i < Population; i++) cumulative[i] = total += 1.0 / (i + 1);

        Address[] pool = new Address[Population];
        for (int i = 0; i < Population; i++) pool[i] = AddressAt(i);

        LogIndexStorage storage = Open(multiScan: false, ioUring: false);
        try
        {
            Random random = new(42);
            const int batchSize = 256;
            BlockReceipts[] batch = new BlockReceipts[batchSize];
            for (int start = 0; start < Blocks; start += batchSize)
            {
                int count = Math.Min(batchSize, Blocks - start);
                for (int i = 0; i < count; i++)
                {
                    LogEntry[] logs = new LogEntry[LogsPerBlock];
                    for (int log = 0; log < logs.Length; log++)
                    {
                        int index = Array.BinarySearch(cumulative, random.NextDouble() * total);
                        logs[log] = new LogEntry(pool[index < 0 ? ~index : index], [], []);
                    }

                    batch[i] = new BlockReceipts(start + i, [new TxReceipt { Logs = logs }]);
                }

                BlockReceipts[] slice = batch[..count];
                storage.AddReceiptsAsync(storage.Aggregate(slice, isBackwardSync: false, null), null).GetAwaiter().GetResult();
                foreach (BlockReceipts receipts in slice) receipts.Dispose();
            }

            storage.CompactAsync(flush: true).GetAwaiter().GetResult();
        }
        finally
        {
            Close(storage);
        }
    }

    private LogIndexStorage Open(bool multiScan, bool ioUring)
    {
        Directory.CreateDirectory(_dbPath);
        DbConfig dbConfig = new();
        RocksDbConfigFactory configFactory = new(dbConfig, new PruningConfig(), new TestHardwareInfo(8L * 1024 * 1024 * 1024), NullLogManager.Instance, validateConfig: false);
        RocksDbFactory dbFactory = new(configFactory, dbConfig, new HyperClockCacheWrapper(), new RealFileSystem(), NullLogManager.Instance, _dbPath);
        return new LogIndexStorage(dbFactory, NullLogManager.Instance,
            new LogIndexConfig { Enabled = true, MaxReorgDepth = 64, UseMultiScan = multiScan, UseIoUring = ioUring });
    }

    private static void Close(LogIndexStorage storage)
    {
        storage.StopAsync().GetAwaiter().GetResult();
        ((IAsyncDisposable)storage).DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static Address AddressAt(int rank)
    {
        byte[] bytes = new byte[Address.Size];
        BitConverter.TryWriteBytes(bytes, rank * 2_654_435_761u);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), rank);
        return new Address(bytes);
    }

    private static void DropFromPageCache(string path)
    {
        const int readOnly = 0;
        const int dontNeed = 4;
        int fd = OpenFile(path, readOnly);
        if (fd < 0) return;
        _ = FAdvise(fd, 0, 0, dontNeed);
        _ = CloseFile(fd);
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenFile(string path, int flags);

    [DllImport("libc", EntryPoint = "posix_fadvise")]
    private static extern int FAdvise(int fd, long offset, long length, int advice);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseFile(int fd);
}
