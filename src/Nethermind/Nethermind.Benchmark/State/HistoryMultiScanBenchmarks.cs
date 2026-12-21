// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.IO;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Nethermind.State.Flat;
using Nethermind.State.Flat.History;
using Testably.Abstractions;

namespace Nethermind.Benchmarks.State;

/// <summary>
/// As-of reads of a batch of accounts from an unwindowed RocksDB account history column: one floor seek per key, as a
/// historical read does today, against one multi-range scan over the batch.
/// </summary>
/// <remarks>
/// The column holds <see cref="Accounts"/> accounts with one to eight versions each at random blocks; it is built once
/// and compacted, then reused by every case. <see cref="Cold"/> opens it with direct reads and a 1 MB block cache, so
/// nearly every data block read goes to disk. Each job sets ROCKSDB_IO_URING, which a bindings build that defines
/// RocksDbIOUringEnable reads to turn io_uring on.
/// </remarks>
[Config(typeof(IoUringJobs))]
public class HistoryMultiScanBenchmarks
{
    private const int Accounts = 2_000_000;
    private const int MaxVersions = 8;
    private const ulong Blocks = 20_000_000;
    private const int ValueLength = 70;
    private const int BatchCount = 4096;
    private const int KeyLength = HistoryKeyLayout.AccountKeyLength;
    private const int ValueStride = 256;

    private static readonly string DbPath = Path.Combine(Path.GetTempPath(), "nethermind-history-multiscan-bench-v1");

    private HyperClockCacheWrapper _blockCache = null!;
    private ColumnsDb<FlatHistoryColumns> _columns = null!;
    private HistoryStore _store = null!;
    private byte[] _keys = null!;
    private ulong[] _blocks = null!;
    private byte[] _values = null!;
    private int[] _lengths = null!;
    private ulong[] _found = null!;
    private int _next;

    [Params(8, 32, 128)]
    public int Keys { get; set; }

    [Params(false, true)]
    public bool Cold { get; set; }

    private sealed class IoUringJobs : ManualConfig
    {
        public IoUringJobs()
        {
            // As the runner's job: BenchmarkDotNet does not recognize .NET 11 yet.
            Job job = Job.ShortRun.WithRuntime(CoreRuntime.Core10_0)
                .WithToolchain(CsProjCoreToolchain.From(new NetCoreAppSettings("net11.0", null, ".NET 11.0")));
            AddJob(job.WithEnvironmentVariable("ROCKSDB_IO_URING", "0").WithId("uring0"));
            AddJob(job.WithEnvironmentVariable("ROCKSDB_IO_URING", "1").WithId("uring1"));
        }
    }

    [GlobalSetup]
    public void Setup()
    {
        bool load = !File.Exists(Path.Combine(DbPath, "loaded"));
        if (load && Directory.Exists(DbPath)) Directory.Delete(DbPath, recursive: true);
        Directory.CreateDirectory(DbPath);

        DbConfig dbConfig = new();
        if (Cold) dbConfig.FlatHistoryDbAdditionalRocksDbOptions = "block_based_table_factory.block_cache=1048576;use_direct_reads=true;";
        RocksDbConfigFactory configFactory = new(dbConfig, new PruningConfig(), new TestHardwareInfo(8L * 1024 * 1024 * 1024), NullLogManager.Instance, validateConfig: false);
        _blockCache = new HyperClockCacheWrapper();
        RocksDbFactory factory = new(configFactory, dbConfig, _blockCache, new RealFileSystem(), NullLogManager.Instance, DbPath);
        _columns = (ColumnsDb<FlatHistoryColumns>)factory.CreateColumnsDb<FlatHistoryColumns>(new DbSettings("FlatHistory", "history"));
        IDb column = _columns.GetColumnDb(FlatHistoryColumns.AccountHistory);
        if (load)
        {
            Load(column);
            File.WriteAllText(Path.Combine(DbPath, "loaded"), "");
        }

        _store = new HistoryStore(column, NullLogManager.Instance.GetClassLogger<HistoryStore>());
        BuildBatches();
        _values = new byte[Keys * ValueStride];
        _lengths = new int[Keys];
        _found = new ulong[Keys];
        Verify();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _columns.Dispose();
        _blockCache.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int Seeks()
    {
        int batch = NextBatch();
        int found = 0;
        for (int i = 0; i < Keys; i++)
        {
            if (_store.TryGetAt(_blocks[batch], KeySpan(batch, i), _values.AsSpan(i * ValueStride, ValueStride)) >= 0) found++;
        }

        return found;
    }

    [Benchmark]
    public int MultiScan() => ReadBatch(NextBatch(), useAsyncIo: false);

    [Benchmark]
    public int MultiScanAsyncIo() => ReadBatch(NextBatch(), useAsyncIo: true);

    private int ReadBatch(int batch, bool useAsyncIo)
    {
        _store.TryGetAtBatch(_blocks[batch], _keys.AsSpan(batch * Keys * KeyLength, Keys * KeyLength), KeyLength, _values, ValueStride, _lengths, _found, useAsyncIo);
        int found = 0;
        foreach (int length in _lengths) if (length >= 0) found++;
        return found;
    }

    private int NextBatch() => _next++ & (BatchCount - 1);

    private ReadOnlySpan<byte> KeySpan(int batch, int i) => _keys.AsSpan((batch * Keys + i) * KeyLength, KeyLength);

    private static ValueHash256 KeyOf(int account)
    {
        Span<byte> seed = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(seed, account);
        return ValueKeccak.Compute(seed);
    }

    private static void Load(IDb column)
    {
        Random random = new(1);
        byte[] value = new byte[ValueLength];
        Span<byte> key = stackalloc byte[KeyLength + sizeof(ulong)];
        IWriteBatch batch = column.StartWriteBatch();
        try
        {
            for (int account = 0; account < Accounts; account++)
            {
                KeyOf(account).Bytes.CopyTo(key);
                int versions = random.Next(1, MaxVersions + 1);
                for (int v = 0; v < versions; v++)
                {
                    BinaryPrimitives.WriteUInt64BigEndian(key[KeyLength..], ~(ulong)random.NextInt64(1, (long)Blocks));
                    random.NextBytes(value);
                    batch.PutSpan(key, value);
                }

                if (account % 50_000 == 49_999)
                {
                    batch.Dispose();
                    batch = column.StartWriteBatch();
                }
            }
        }
        finally
        {
            batch.Dispose();
        }

        column.Flush();
        column.Compact();
    }

    private void BuildBatches()
    {
        Random random = new(2);
        _keys = new byte[BatchCount * Keys * KeyLength];
        _blocks = new ulong[BatchCount];
        byte[][] batchKeys = new byte[Keys][];
        for (int batch = 0; batch < BatchCount; batch++)
        {
            _blocks[batch] = (ulong)random.NextInt64(1, (long)Blocks);
            for (int i = 0; i < Keys; i++) batchKeys[i] = KeyOf(random.Next(Accounts)).ToByteArray();
            Array.Sort(batchKeys, static (x, y) => x.AsSpan().SequenceCompareTo(y));
            for (int i = 0; i < Keys; i++)
            {
                // A repeated key would overlap its range; nudge it past its neighbour instead.
                if (i > 0 && batchKeys[i].AsSpan().SequenceEqual(batchKeys[i - 1])) batchKeys[i] = KeyOf(Accounts + batch * Keys + i).ToByteArray();
            }

            Array.Sort(batchKeys, static (x, y) => x.AsSpan().SequenceCompareTo(y));
            for (int i = 0; i < Keys; i++) batchKeys[i].CopyTo(_keys, (batch * Keys + i) * KeyLength);
        }
    }

    // Both reads must answer every key alike, value bytes included.
    private void Verify()
    {
        byte[] single = new byte[ValueStride];
        for (int batch = 0; batch < 64; batch++)
        {
            ReadBatch(batch, useAsyncIo: true);
            for (int i = 0; i < Keys; i++)
            {
                int length = _store.TryGetAt(_blocks[batch], KeySpan(batch, i), single, out ulong foundAt);
                if (length != _lengths[i] || (length >= 0 && (foundAt != _found[i] || !single.AsSpan(0, length).SequenceEqual(_values.AsSpan(i * ValueStride, length)))))
                    throw new InvalidOperationException($"Batch {batch} key {i}: the multi-range scan read {_lengths[i]} bytes at {_found[i]}, the seek {length} at {foundAt}.");
            }
        }

        _next = 0;
    }
}
