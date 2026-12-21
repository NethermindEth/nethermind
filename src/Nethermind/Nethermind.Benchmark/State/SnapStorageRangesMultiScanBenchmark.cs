// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Autofac;
using BenchmarkDotNet.Attributes;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using Testably.Abstractions;

namespace Nethermind.Benchmarks.State;

/// <summary>
/// Serves snap storage-ranges requests of <see cref="AccountsPerRequest"/> small contracts from a compacted RocksDB flat state,
/// walking each account's storage trie on its own or reading the tries of the request in one RocksDB multi-range scan first.
/// </summary>
/// <remarks>
/// Every iteration serves <see cref="RequestsPerInvocation"/> requests at new random positions. <see cref="Cold"/> drops the
/// page cache of the database files before each iteration, so the reads go to the disk. The database is built once in a
/// temporary directory and reused by the other cases, which run in their own processes. Each case prints the median and
/// p99 of its per-request times at cleanup, as the BenchmarkDotNet statistics are over whole iterations.
/// </remarks>
[MemoryDiagnoser]
public class SnapStorageRangesMultiScanBenchmark
{
    public enum ServeMode
    {
        Walk,
        MultiScan,
        MultiScanAsyncIo,
    }

    public enum RequestPattern
    {
        /// <summary>Consecutive storage accounts, as a client asks for the contracts of one account range.</summary>
        Consecutive,

        /// <summary>Accounts spread over the whole state.</summary>
        Scattered,
    }

    private const int StorageAccountCount = 400_000;
    private const int PlainAccountCount = 600_000;
    private const int AccountsPerRequest = 128;
    private const int RequestsPerInvocation = 32;
    private const string DbVersion = "v1";

    private string _dbPath = null!;
    private IColumnsDb<FlatDbColumns> _columnsDb = null!;
    private INodeRecordBuffer _nodeRecordBuffer = null!;
    private SnapFlatStateServer _server = null!;
    private Hash256 _rootHash = null!;
    private PathWithAccount[] _accounts = null!;
    private Random _random = null!;
    private readonly List<double> _requestMicros = [];

    [Params(ServeMode.Walk, ServeMode.MultiScan, ServeMode.MultiScanAsyncIo)]
    public ServeMode Mode { get; set; }

    [Params(RequestPattern.Consecutive, RequestPattern.Scattered)]
    public RequestPattern Pattern { get; set; }

    [Params(false, true)]
    public bool Cold { get; set; }

    /// <summary>Sets ROCKSDB_IO_URING for the native library, which reads it once; each case runs in its own process.</summary>
    [Params(false, true)]
    public bool IoUring { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        if (OperatingSystem.IsLinux()) _ = setenv("ROCKSDB_IO_URING", IoUring ? "1" : "0", 1);

        _dbPath = Path.Combine(Path.GetTempPath(), $"nethermind-snap-multiscan-{DbVersion}");
        string accountsFile = Path.Combine(_dbPath, "accounts.bin");
        bool built = File.Exists(accountsFile);
        if (!built && Directory.Exists(_dbPath)) Directory.Delete(_dbPath, recursive: true);
        Directory.CreateDirectory(_dbPath);

        using (IContainer configs = new ContainerBuilder().AddModule(new TestNethermindModule()).Build())
        {
            _columnsDb = new RocksDbFactory(configs.Resolve<IRocksDbConfigFactory>(), configs.Resolve<IDbConfig>(),
                    new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, _dbPath)
                .CreateColumnsDb<FlatDbColumns>(new DbSettings(DbNames.Flat, DbNames.Flat));
        }

        RocksDbPersistence persistence = new(_columnsDb, NullLogManager.Instance, NullTrieNodeLog.Instance);
        StateId stateId = built ? ReadAccounts(accountsFile) : Build(persistence, accountsFile);
        _rootHash = stateId.StateRoot.ToCommitment();
        _nodeRecordBuffer = new NodeRecordBuffer(0, NodeRecordBuffer.DefaultGenerationBytes);
        SnapFlatStateServerBenchmark.InMemoryFlatDbManager manager = new(persistence, _nodeRecordBuffer, []);
        SnapFlatStateServerBenchmark.SingleStateRootIndex rootIndex = new(stateId);
        _server = new SnapFlatStateServer(manager, rootIndex, NullLogManager.Instance, Config(Mode));

        // The multi-range path must serve what the walk serves.
        SnapFlatStateServer walk = new(manager, rootIndex, NullLogManager.Instance);
        SnapFlatStateServer multiScan = new(manager, rootIndex, NullLogManager.Instance, Config(ServeMode.MultiScan));
        Random random = new(7);
        for (int i = 0; i < 8; i++)
        {
            PathWithAccount[] request = NextRequest(random);
            if (Serialize(walk, request) != Serialize(multiScan, request)) throw new InvalidOperationException("The multi-range scan served another response.");
        }

        _random = new Random(42);
    }

    private static FlatDbConfig Config(ServeMode mode) => new()
    {
        SnapServeMultiScanBatch = mode == ServeMode.Walk ? 0 : AccountsPerRequest,
        SnapServeMultiScanAsyncIo = mode == ServeMode.MultiScanAsyncIo,
    };

    private StateId Build(RocksDbPersistence persistence, string accountsFile)
    {
        NodeStorage nodeStorage = new(new MemDb());
        StateTree stateTree = new(new RawScopedTrieStore(nodeStorage), NullLogManager.Instance);
        Random random = new(1);
        _accounts = new PathWithAccount[StorageAccountCount];
        for (int i = 0; i < StorageAccountCount; i++)
        {
            Hash256 path = Keccak.Compute(BitConverter.GetBytes(i));
            StorageTree storageTree = new(new RawScopedTrieStore(nodeStorage, path), NullLogManager.Instance);
            // Mostly one to a few slots, with a tail of a few dozen, as most contracts hold.
            int slots = 1 + (int)(Math.Pow(random.NextDouble(), 4) * 48);
            for (int slot = 0; slot < slots; slot++) storageTree.Set((UInt256)(slot + i), [(byte)(slot + 1)]);
            storageTree.Commit();

            Account account = new Account(1).WithChangedStorageRoot(storageTree.RootHash);
            stateTree.Set(path, account);
            _accounts[i] = new PathWithAccount(path, account.ToStruct());
        }

        for (int i = 0; i < PlainAccountCount; i++) stateTree.Set(Keccak.Compute(BitConverter.GetBytes(-1 - i)), new Account((UInt256)i));
        stateTree.Commit();

        StateId stateId = new(0, stateTree.RootHash.ValueHash256);
        new Importer(nodeStorage, persistence, NullLogManager.Instance).Copy(stateId).GetAwaiter().GetResult();
        _columnsDb.Flush();
        foreach (FlatDbColumns column in Enum.GetValues<FlatDbColumns>()) _columnsDb.GetColumnDb(column).Compact();

        Array.Sort(_accounts, static (a, b) => a.Path.CompareTo(b.Path));
        using BinaryWriter writer = new(File.Create(accountsFile + ".tmp"));
        writer.Write(stateId.StateRoot.Bytes);
        writer.Write(_accounts.Length);
        foreach (PathWithAccount account in _accounts)
        {
            writer.Write(account.Path.Bytes);
            writer.Write(account.Account.StorageRoot.Bytes);
        }

        writer.Close();
        File.Move(accountsFile + ".tmp", accountsFile);
        return stateId;
    }

    private StateId ReadAccounts(string accountsFile)
    {
        using BinaryReader reader = new(File.OpenRead(accountsFile));
        ValueHash256 stateRoot = new(reader.ReadBytes(32));
        _accounts = new PathWithAccount[reader.ReadInt32()];
        for (int i = 0; i < _accounts.Length; i++)
        {
            ValueHash256 path = new(reader.ReadBytes(32));
            Hash256 storageRoot = new(reader.ReadBytes(32));
            _accounts[i] = new PathWithAccount(path, new Account(1).WithChangedStorageRoot(storageRoot).ToStruct());
        }

        return new StateId(0, stateRoot);
    }

    private PathWithAccount[] NextRequest(Random random)
    {
        if (Pattern == RequestPattern.Consecutive)
        {
            return _accounts.AsSpan(random.Next(_accounts.Length - AccountsPerRequest), AccountsPerRequest).ToArray();
        }

        HashSet<int> indices = [with(AccountsPerRequest)];
        while (indices.Count < AccountsPerRequest) indices.Add(random.Next(_accounts.Length));
        int[] sorted = [.. indices];
        Array.Sort(sorted);
        return [.. sorted.Select(i => _accounts[i])];
    }

    private string Serialize(SnapFlatStateServer server, PathWithAccount[] request)
    {
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList proofs) =
            server.GetStorageRanges(_rootHash, request, null, null, ISnapStateServer.HardResponseByteLimit, CancellationToken.None);
        string result = string.Join("|", slots.Select(static s => string.Join(",", s.Select(static slot => $"{slot.Path}={Convert.ToHexString(slot.SlotRlpValue)}"))))
            + "#" + (proofs?.Count ?? 0);
        slots.DisposeRecursive();
        proofs?.Dispose();
        return result;
    }

    [IterationSetup]
    public void DropPageCache()
    {
        if (!Cold || !OperatingSystem.IsLinux()) return;
        foreach (string file in Directory.EnumerateFiles(_dbPath, "*.sst", SearchOption.AllDirectories))
        {
            using SafeFileHandle handle = File.OpenHandle(file);
            _ = posix_fadvise((int)handle.DangerousGetHandle(), 0, 0, PosixFadvDontNeed);
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_requestMicros.Count > 0)
        {
            double[] sorted = [.. _requestMicros];
            Array.Sort(sorted);
            Console.WriteLine($"// MULTISCAN-RESULT Mode={Mode} Pattern={Pattern} Cold={Cold} IoUring={IoUring} requests={sorted.Length} " +
                $"median_us={sorted[sorted.Length / 2]:F1} p99_us={sorted[(int)(sorted.Length * 0.99)]:F1} mean_us={sorted.Average():F1}");
        }

        _nodeRecordBuffer.Dispose();
        _columnsDb.Dispose();
    }

    [Benchmark(OperationsPerInvoke = RequestsPerInvocation)]
    public int ServeRequests()
    {
        int slots = 0;
        for (int i = 0; i < RequestsPerInvocation; i++)
        {
            PathWithAccount[] request = NextRequest(_random);
            long start = Stopwatch.GetTimestamp();
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> response, IByteArrayList proofs) =
                _server.GetStorageRanges(_rootHash, request, null, null, ISnapStateServer.HardResponseByteLimit, CancellationToken.None);
            _requestMicros.Add(Stopwatch.GetElapsedTime(start).TotalMicroseconds);
            foreach (IOwnedReadOnlyList<PathWithStorageSlot> account in response) slots += account.Count;
            response.DisposeRecursive();
            proofs?.Dispose();
        }

        return slots;
    }

    private const int PosixFadvDontNeed = 4;

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_fadvise(int fd, long offset, long length, int advice);

    [DllImport("libc", SetLastError = true)]
    private static extern int setenv(string name, string value, int overwrite);
}
