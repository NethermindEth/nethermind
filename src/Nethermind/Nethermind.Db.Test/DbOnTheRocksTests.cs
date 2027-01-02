// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Test.Db;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Db.Rpc;
using Nethermind.Init;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.RocksDbBindings;
using Nethermind.Serialization.Json;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;
using IWriteBatch = Nethermind.Core.IWriteBatch;

namespace Nethermind.Db.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.None)]
    public class DbOnTheRocksTests
    {
        private RocksDbConfigFactory _rocksdbConfigFactory = null!;
        private DbConfig _dbConfig = new();
        string DbPath => Path.Combine("testdb", TestContext.CurrentContext.Test.ID);

        [SetUp]
        public void Setup()
        {
            Directory.CreateDirectory(DbPath);
            _rocksdbConfigFactory = new RocksDbConfigFactory(_dbConfig, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
        }

        [Test]
        public void GetMany_WithMissingEmptyAndDuplicateKeys_PreservesResultsAndDecoderState(
            [Values("memory", "default", "column")] string backend, [Values(0, 1, 2, 3, 257)] int count)
        {
            using IDisposable owner = CreateBatchDatabase(backend);
            IDb store = owner is ColumnsDb<ReceiptsColumns> columns ? columns.GetColumnDb(ReceiptsColumns.Blocks) : (IDb)owner;
            Span<byte> key = stackalloc byte[sizeof(int)];
            for (int i = 0; i < 7; i++)
            {
                if (i == 1) continue;
                BinaryPrimitives.WriteInt32BigEndian(key, i);
                store.PutSpan(key, i == 0 ? [] : new byte[] { (byte)i, (byte)(i + 1), 99 });
            }

            byte[] keys = new byte[count * sizeof(int)];
            long?[] expected = new long?[count + 1];
            expected[^1] = -1;
            int decoded = 0;
            for (int i = 0; i < count; i++)
            {
                int number = i % 7;
                BinaryPrimitives.WriteInt32BigEndian(keys.AsSpan(i * sizeof(int)), number);
                if (number != 1) expected[i] = ++decoded * 1000 + (number == 0 ? 0 : 2 * number + 100);
            }
            long?[] output = Enumerable.Repeat<long?>(-1, count + 1).ToArray();

            store.GetMany<long?, CountingValueDecoder>(keys, sizeof(int), output.AsSpan(0, count), default);

            Assert.That(output, Is.EqualTo(expected));
        }

        [Test]
        public void GetMany_WithScalarFallback_PassesReadFlags()
        {
            using TestMemDb store = new();
            store.Set(new byte[] { 0 }, new byte[] { 1 });

            store.GetMany<long?, CountingValueDecoder>([0, 1], 1, new long?[2], default, ReadFlags.HintCacheMiss);

            store.KeyWasReadWithFlags([0], ReadFlags.HintCacheMiss);
            store.KeyWasReadWithFlags([1], ReadFlags.HintCacheMiss);
        }

        [Test]
        public void TryGet_borrowed_value_stays_intact_while_its_key_is_rewritten_in_the_callback([Values] bool flush)
        {
            using DbOnTheRocks db = CreateFreshDb("Blocks");
            byte[] key = [1];
            byte[] original = new byte[200_000];
            byte[] rewritten = new byte[210_000];
            new Random(42).NextBytes(original);
            new Random(43).NextBytes(rewritten);
            db.PutSpan(key, original, WriteFlags.None);
            if (flush) db.Flush();

            bool borrowedIntactAfterWrite = false;
            bool found = ((IReadOnlyKeyValueStore)db).TryGet(key, ReadFlags.HintCacheMiss, (borrowed, _) =>
            {
                db.PutSpan(key, rewritten, WriteFlags.None);
                borrowedIntactAfterWrite = borrowed.SequenceEqual(original);
            }, 0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(borrowedIntactAfterWrite, Is.True);
                Assert.That(((IReadOnlyKeyValueStore)db).Get(key), Is.EqualTo(rewritten));
            }
        }

        [Test]
        public void GetMany_WithCacheMissHint_DoesNotFillBlockCache([Values(ReadFlags.None, ReadFlags.HintCacheMiss)] ReadFlags flags)
        {
            const int keyCount = 4096;
            const int valueSize = 256;
            using DbOnTheRocks db = CreateFreshDb("Blocks");
            Random random = new(42);
            byte[] keys = new byte[keyCount * sizeof(int)];
            byte[] value = new byte[valueSize];
            for (int i = 0; i < keyCount; i++)
            {
                Span<byte> key = keys.AsSpan(i * sizeof(int), sizeof(int));
                BinaryPrimitives.WriteInt32BigEndian(key, i);
                random.NextBytes(value);
                db.PutSpan(key, value, WriteFlags.None);
            }

            db.Flush();
            long usageBefore = BlockCacheUsage();

            ((IDb)db).GetMany<long?, CountingValueDecoder>(keys, sizeof(int), new long?[keyCount], default, flags);

            long added = BlockCacheUsage() - usageBefore;
            Assert.That(added, flags == ReadFlags.HintCacheMiss ? Is.LessThan(keyCount * valueSize / 10) : Is.GreaterThan(keyCount * valueSize / 2));

            long BlockCacheUsage() => long.Parse(db.GatherProperty("rocksdb.block-cache-usage")!);
        }

        [Test]
        public void GetMany_WithScalarFallback_ReplacesPreviousValueAfterDecoding([Values(1, 2, 3, 257)] int count)
        {
            using IDb store = new MemDb();
            store.PutSpan([0], [1, 2, 3]);
            byte[] previous = new byte[131072];
            byte[]?[] output = Enumerable.Repeat<byte[]?>(previous, count).ToArray();
            byte[] keys = Enumerable.Repeat((byte)1, count).ToArray();
            keys[0] = 0;

            store.GetMany<byte[]?, ReplacementValueDecoder>(keys, 1, output, new(output, previous));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(output[0], Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That(output.Skip(1), Is.All.Null);
            }
        }

        [Test]
        public void GetMany_WhenDecoderThrows_PreservesPrefixAndClearsTail(
            [Values("memory", "default", "column")] string backend)
        {
            using IDisposable owner = CreateBatchDatabase(backend);
            IDb store = owner is ColumnsDb<ReceiptsColumns> columns ? columns.GetColumnDb(ReceiptsColumns.Blocks) : (IDb)owner;
            store.PutSpan([1], [10]);
            store.PutSpan([2], [20]);
            store.PutSpan([3], [30]);
            long?[] output = [-1, -1, -1, -1];

            Assert.That(() => store.GetMany<long?, ThrowingValueDecoder>([1, 2, 3], 1, output.AsSpan(0, 3), default),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(output, Is.EqualTo(new long?[] { 1, null, null, -1 }));

            store.GetMany<long?, CountingValueDecoder>([1, 2, 3], 1, output.AsSpan(0, 3), default);
            Assert.That(output, Is.EqualTo(new long?[] { 1010, 2020, 3030, -1 }));
        }

        [Test]
        public void GetMany_OnLinux_PrefetchesUncachedBatchKeys([Values("default", "column")] string backend, [Values(15, 16)] int count,
            [Values(ReadFlags.None, ReadFlags.HintCacheMiss)] ReadFlags flags)
        {
            using IDisposable owner = CreateBatchDatabase(backend);
            IDb store = owner is ColumnsDb<ReceiptsColumns> columns ? columns.GetColumnDb(ReceiptsColumns.Blocks) : (IDb)owner;
            byte[] keys = new byte[count * sizeof(int)];
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt32BigEndian(keys.AsSpan(i * sizeof(int)), i);
                store.PutSpan(keys.AsSpan(i * sizeof(int), sizeof(int)), [(byte)i]);
            }
            store.Flush();
            long?[] output = new long?[count];

            long before = Metrics.PrefetchedKeys;
            store.GetMany<long?, CountingValueDecoder>(keys, sizeof(int), output, default, flags);
            long afterUncached = Metrics.PrefetchedKeys;
            store.GetMany<long?, CountingValueDecoder>(keys, sizeof(int), output, default, flags);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterUncached - before, Is.EqualTo(OperatingSystem.IsLinux() && count >= 16 && flags == ReadFlags.None ? count : 0));
                Assert.That(Metrics.PrefetchedKeys - afterUncached, Is.Zero);
                Assert.That(output, Is.All.Not.Null);
            }
        }

        [Test]
        public void GetMany_ThroughBatchCapability_WithInvalidBuffers_PreservesOutput(
            [Values("default", "column")] string backend, [Values(1, 2, 3, 257)] int count)
        {
            using IDisposable owner = CreateBatchDatabase(backend);
            IDb store = owner is ColumnsDb<ReceiptsColumns> columns ? columns.GetColumnDb(ReceiptsColumns.Blocks) : (IDb)owner;
            IBatchReadOnlyDb batch = (IBatchReadOnlyDb)store;
            long?[] output = Enumerable.Repeat<long?>(-1, count).ToArray();

            Assert.That(() => batch.GetMany<long?, CountingValueDecoder>(new byte[count], 0, output, default),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => batch.GetMany<long?, CountingValueDecoder>(new byte[count - 1], 1, output, default),
                Throws.TypeOf<ArgumentException>());
            Assert.That(() => batch.GetMany<long?, CountingValueDecoder>(new byte[count + 1], 1, output, default),
                Throws.TypeOf<ArgumentException>());
            Assert.That(() => batch.GetMany<long?, IValueDecoder<long?>>(new byte[count], 1, output, null!),
                Throws.TypeOf<ArgumentNullException>());
            Assert.That(output, Is.All.EqualTo(-1));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(DbPath)) Directory.Delete(DbPath, true);
        }

        [TestCase("State0", true, false, null, false, 262144UL)]
        [TestCase("State0", false, null, 0UL, false, 0UL)]
        [TestCase("Flat", true, false, 1048576UL, false, 1048576UL)]
        [TestCase("Blocks", false, null, null, false, 262144UL)]
        [TestCase("Blocks", null, null, null, true, 262144UL)]
        public void Read_settings_follow_table_config(string dbName, bool? generic, bool? prefixed, ulong? readAhead, bool expectedChecksum, ulong expectedReadAhead)
        {
            DbConfig config = new()
            {
                VerifyChecksum = generic,
                StateDbVerifyChecksum = prefixed,
                FlatDbVerifyChecksum = prefixed,
                ReadAheadSize = readAhead
            };
            RocksDbConfigFactory factory = new(config, new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false);
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, dbName), config, factory, LimboLogs.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.VerifyChecksum, Is.EqualTo(expectedChecksum));
                Assert.That(db.ReadAheadSize, Is.EqualTo(expectedReadAhead));
            }
        }

        [Test]
        public void Atomic_native_write_failure_is_terminal_and_never_publishes_pending_records()
        {
            DbSettings settings = GetRocksDbSettings(DbPath, "Blocks");
            using (DbOnTheRocks writable = TestRocksDbFactory.OpenDb(DbPath, settings, _dbConfig, _rocksdbConfigFactory, LimboLogs.Instance))
            {
                writable.Set([255], [42]);
                writable.Flush();
            }
            using DbOnTheRocks db = (DbOnTheRocks)new ReadOnlyRocksDbFactory(_rocksdbConfigFactory, _dbConfig, DbPath).CreateDb(settings);
            using IAtomicWriteBatch batch = db.StartAtomicWriteBatch();
            batch.Set([255], [43], WriteFlags.DisableWAL);
            for (int i = 0; i < 300; i++) batch.Set(BitConverter.GetBytes(i), [1], WriteFlags.DisableWAL);
            Assert.Throws<RocksDbNativeException>(() => batch.Commit());
            batch.Dispose();
            batch.Dispose();
            Assert.Throws<ObjectDisposedException>(() => batch.Commit());
            Assert.Throws<ObjectDisposedException>(batch.Clear);
            Assert.Throws<ObjectDisposedException>(() => batch.Set([1], [2]));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(((IDb)db).Get([255]), Is.EqualTo(new byte[] { 42 }));
                for (int i = 0; i < 300; i++) Assert.That(((IDb)db).Get(BitConverter.GetBytes(i)), Is.Null);
            }
        }

        [Test]
        public void WriteOptions_is_correct()
        {
            IDbConfig config = new DbConfig();
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            WriteOptions options = db.WriteFlagsToWriteOptions(WriteFlags.LowPriority)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(options.GetLowPriority(), Is.True);
                Assert.That(options.GetDisableWal(), Is.False);
            }

            options = db.WriteFlagsToWriteOptions(WriteFlags.LowPriority | WriteFlags.DisableWAL)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(options.GetLowPriority(), Is.True);
                Assert.That(options.GetDisableWal(), Is.True);
            }

            options = db.WriteFlagsToWriteOptions(WriteFlags.DisableWAL)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(options.GetLowPriority(), Is.False);
                Assert.That(options.GetDisableWal(), Is.True);
            }
        }

        [TestCase(null, "async_wal_precreate=true", TestName = "AsyncWalPrecreate_DefaultsToTrue")]
        [TestCase("async_wal_precreate=false;", "async_wal_precreate=false", TestName = "AsyncWalPrecreate_CanBeDisabled")]
        [TestCase("recycle_log_file_num=2;", "async_wal_precreate=false", TestName = "AsyncWalPrecreate_IsDisabledWhenWalRecyclingIsEnabled")]
        public void AsyncWalPrecreate_IsPersistedAndReopened(string? additionalOptions, string expectedAsyncWalOption)
        {
            byte[] flushedKey = [1, 2, 3];
            byte[] flushedValue = [4, 5, 6];
            byte[] walKey = [7, 8, 9];
            byte[] walValue = [10, 11, 12];
            DbConfig config = new();
            config.AdditionalRocksDbOptions = additionalOptions;
            config.FlushOnExit = FlushOnExitMode.WalOnly;
            long sstBytesAfterFlush = 0;
            int sstFileCountAfterFlush = 0;

            using (IContainer container = CreateRocksDbContainer(config))
            {
                using IDb db = container.Resolve<IDbFactory>().CreateDb(GetRocksDbSettings(DbPath, "Blocks"));
                db.Set(flushedKey, flushedValue);

                // Flush the first record to SST and rotate its WAL before adding the recovery-only record.
                db.Flush();
                sstBytesAfterFlush = SstBytes(DbPath);
                sstFileCountAfterFlush = SstFileCount(DbPath);
                Assert.That(sstBytesAfterFlush, Is.GreaterThan(0), "the first record must be materialized in SST");

                db.Set(walKey, walValue);
                db.SyncWal();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(SstBytes(DbPath), Is.EqualTo(sstBytesAfterFlush),
                        "syncing the WAL must not flush the newer record to SST");
                    Assert.That(SstFileCount(DbPath), Is.EqualTo(sstFileCountAfterFlush),
                        "the newer record must remain WAL-backed before shutdown");
                }

                string fullPath = DbOnTheRocks.GetFullDbPath(DbPath, DbPath);
                string decoyOption = expectedAsyncWalOption == "async_wal_precreate=true"
                    ? "async_wal_precreate=false"
                    : "async_wal_precreate=true";
                // A temporary OPTIONS file must not be selected; make its payload contradict the expected value.
                File.WriteAllText(Path.Combine(fullPath, "OPTIONS-999999.dbtmp"), decoyOption);
                Assert.That(ReadOptionsFile(DbPath), Does.Contain(expectedAsyncWalOption));
            }

            long sstBytesBeforeReopen = SstBytes(DbPath);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sstBytesBeforeReopen, Is.EqualTo(sstBytesAfterFlush),
                    "WalOnly shutdown must not flush the newer record to SST");
                Assert.That(SstFileCount(DbPath), Is.EqualTo(sstFileCountAfterFlush),
                    "WalOnly shutdown must leave the newer record WAL-backed");
            }

            using IContainer reopenedContainer = CreateRocksDbContainer(config);
            using IDb reopened = reopenedContainer.Resolve<IDbFactory>().CreateDb(GetRocksDbSettings(DbPath, "Blocks"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetValue(reopened, flushedKey), Is.EqualTo(flushedValue));
                Assert.That(GetValue(reopened, walKey), Is.EqualTo(walValue),
                    "the synced record must be recovered from the WAL after reopen");
                Assert.That(ReadOptionsFile(DbPath), Does.Contain(expectedAsyncWalOption));
            }
        }

        [Test]
        public void AvoidUnnecessaryBlockingIo_IsPersistedAndCanBeOverridden()
        {
            byte[] key = [1, 2, 3];
            byte[] value = [4, 5, 6];
            DbConfig config = new();
            InitConfig initConfig = new() { BaseDbPath = DbPath };
            ReceiptConfig receiptConfig = new();
            SyncConfig syncConfig = new();

            using IContainer container = new ContainerBuilder()
                .AddModule(new DbModule(initConfig, receiptConfig, syncConfig))
                .AddSingleton<IDbConfig>(config)
                .AddSingleton<IInitConfig>(initConfig)
                .AddSingleton<IReceiptConfig>(receiptConfig)
                .AddSingleton<ISyncConfig>(syncConfig)
                .AddSingleton<IPruningConfig>(new PruningConfig())
                .AddSingleton<IHardwareInfo>(new TestHardwareInfo(1.GiB))
                .AddSingleton<IFileSystem>(new RealFileSystem())
                .AddSingleton<ILogManager>(LimboLogs.Instance)
                .Build();

            IDbFactory dbFactory = container.Resolve<IDbFactory>();
            using (IDb db = dbFactory.CreateDb(new DbSettings("Blocks", DbPath)))
            {
                db.Set(key, value);
                db.Flush();

                Assert.That(ReadOptionsFile(DbPath), Does.Contain("avoid_unnecessary_blocking_io=true"));
            }

            config.AdditionalRocksDbOptions = "avoid_unnecessary_blocking_io=false;";
            using IDb reopened = dbFactory.CreateDb(new DbSettings("Blocks", DbPath));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetValue(reopened, key), Is.EqualTo(value));
                Assert.That(ReadOptionsFile(DbPath), Does.Contain("avoid_unnecessary_blocking_io=false"));
            }
        }

        [Test]
        public void Factory_DatabaseDirectoryHoldsSnapshotExtractionMarker_OpensNoDatabaseUntilItIsRemoved()
        {
            DbConfig config = new();
            InitConfig initConfig = new() { BaseDbPath = DbPath };
            ReceiptConfig receiptConfig = new();
            SyncConfig syncConfig = new();
            using IContainer container = new ContainerBuilder()
                .AddModule(new DbModule(initConfig, receiptConfig, syncConfig))
                .AddSingleton<IDbConfig>(config)
                .AddSingleton<IInitConfig>(initConfig)
                .AddSingleton<IReceiptConfig>(receiptConfig)
                .AddSingleton<ISyncConfig>(syncConfig)
                .AddSingleton<IPruningConfig>(new PruningConfig())
                .AddSingleton<IHardwareInfo>(new TestHardwareInfo(1.GiB))
                .AddSingleton<IFileSystem>(new RealFileSystem())
                .AddSingleton<ILogManager>(LimboLogs.Instance)
                .Build();
            IDbFactory dbFactory = container.Resolve<IDbFactory>();
            string marker = Path.Combine(DbPath, SnapshotExtractionMarker.FileName);
            File.WriteAllBytes(marker, []);

            IOException single = Assert.Throws<IOException>(() => dbFactory.CreateDb(new DbSettings(DbNames.State, DbNames.State)))!;
            IOException columns = Assert.Throws<IOException>(() => dbFactory.CreateColumnsDb<ReceiptsColumns>(new DbSettings(DbNames.Receipts, DbNames.Receipts)))!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(single.Message, Does.Contain(SnapshotExtractionMarker.FileName).And.Contain("empty the directory by hand"));
                Assert.That(columns.Message, Does.Contain(SnapshotExtractionMarker.FileName));
                Assert.That(Directory.GetFileSystemEntries(DbPath), Is.EqualTo(new[] { marker }), "a refused open must create nothing");
            }

            File.Delete(marker);
            using IDb db = dbFactory.CreateDb(new DbSettings(DbNames.State, DbNames.State));
            Assert.That(Directory.Exists(Path.Combine(DbPath, DbNames.State)), Is.True);
        }

        [Test]
        [NonParallelizable] // Changes the process's current directory.
        public void Factory_RelativeBasePathAndAnotherCurrentDirectory_FindsTheMarkerWhereTheDatabasesOpen()
        {
            string resolvedBasePath = DbPath.GetApplicationResourcePath();
            Directory.CreateDirectory(resolvedBasePath);
            File.WriteAllBytes(Path.Combine(resolvedBasePath, SnapshotExtractionMarker.FileName), []);
            RocksDbFactory factory = new(_rocksdbConfigFactory, _dbConfig, new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, DbPath);
            string currentDirectory = Environment.CurrentDirectory;
            DirectoryInfo elsewhere = Directory.CreateTempSubdirectory();
            try
            {
                Environment.CurrentDirectory = elsewhere.FullName;
                Assert.That(() => factory.CreateDb(new DbSettings(DbNames.State, DbNames.State)),
                    Throws.TypeOf<IOException>().With.Message.Contain(SnapshotExtractionMarker.FileName),
                    "a plain relative base path is resolved against the executable's directory, where the databases open");
            }
            finally
            {
                Environment.CurrentDirectory = currentDirectory;
                elsewhere.Delete(recursive: true);
            }

            bool created = Directory.Exists(Path.Combine(resolvedBasePath, DbNames.State));
            Directory.Delete(resolvedBasePath, recursive: true);
            Assert.That(created, Is.False, "the refused open must create nothing");
        }

        [TestCase("compression=kLZ4Compression")]
        [TestCase("allow_mmap_reads=false", TestName = "No mmap reads: a page fault per cold contract reads 3.8 GB of fresh code about 3x slower than pread")]
        public void CodeDb_applies_default_option(string option)
        {
            using IContainer container = CreateRocksDbContainer(new DbConfig());
            using IDb db = container.Resolve<IDbFactory>().CreateDb(new DbSettings(DbNames.Code, DbPath));
            db.Flush();

            Assert.That(ReadOptionsFile(DbPath), Does.Contain(option));
        }

        [TestCase(null, "ttl=86400")]
        [TestCase("ttl=0;", "ttl=0", TestName = "The user can turn the receipts ttl off")]
        public void ReceiptsBlocksColumn_applies_ttl(string? additionalOptions, string expected)
        {
            using IContainer container = CreateRocksDbContainer(new DbConfig { ReceiptsBlocksDbAdditionalRocksDbOptions = additionalOptions });
            using IColumnsDb<ReceiptsColumns> db = container.Resolve<IDbFactory>().CreateColumnsDb<ReceiptsColumns>(new DbSettings(DbNames.Receipts, DbPath));

            string blocksColumn = ReadOptionsFile(DbPath).Split("[CFOptions\"Blocks\"]")[1].Split('[')[0];
            Assert.That(blocksColumn.Split('\n'), Does.Contain(expected));
        }

        [Test]
        public async Task Dispose_while_writing_does_not_cause_access_violation_exception()
        {
            IDbConfig config = new DbConfig();
            DbOnTheRocks db = TestRocksDbFactory.OpenDb("testDispose1", GetRocksDbSettings("testDispose1", "TestDispose1"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            CancellationTokenSource cancelSource = new();
            ManualResetEventSlim firstWriteWait = new();
            firstWriteWait.Reset();
            bool writeCompleted = false;

            Task task = new(() =>
            {
                for (int i = 0; i < 10000; i++)
                {
                    db.Set(Keccak.Zero, new byte[] { 1, 2, 3 });
                    if (i == 0) firstWriteWait.Set();

                    if (cancelSource.IsCancellationRequested)
                    {
                        return;
                    }
                }

                writeCompleted = true;
            });

            task.Start();

            Assert.That(firstWriteWait.Wait(TimeSpan.FromSeconds(1)), Is.True);

            db.Dispose();

            await Task.Delay(100);

            cancelSource.Cancel();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(writeCompleted, Is.False);

                Assert.That(task.IsFaulted, Is.True);
            }
            task.Dispose();
        }

        [Test]
        public void Dispose_wont_cause_ObjectDisposedException_when_batch_is_still_open()
        {
            IDbConfig config = new DbConfig();
            DbOnTheRocks db = TestRocksDbFactory.OpenDb("testDispose2", GetRocksDbSettings("testDispose2", "TestDispose2"), config, _rocksdbConfigFactory, LimboLogs.Instance);
            _ = db.StartWriteBatch();
            db.Dispose();
        }

        [Test]
        public void CanOpenWithFileWarmer()
        {
            IDbConfig config = new DbConfig();
            config.EnableFileWarmer = true;
            RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            {
                using DbOnTheRocks db = TestRocksDbFactory.OpenDb("testFileWarmer", GetRocksDbSettings("testFileWarmer", "FileWarmerTest"), config, configFactory, LimboLogs.Instance);
                IKeyValueStore asKv = db;
                for (int i = 0; i < 1000; i++)
                {
                    asKv[i.ToBigEndianByteArray()] = i.ToBigEndianByteArray();
                }
            }

            {
                using DbOnTheRocks _ = TestRocksDbFactory.OpenDb("testFileWarmer", GetRocksDbSettings("testFileWarmer", "FileWarmerTest"), config, configFactory, LimboLogs.Instance);
            }
        }

        [TestCase("compaction_pri=kByCompensatedSize", true, TestName = "CanOpenWithAdditionalConfig_SingleOption")]
        [TestCase("compaction_pri=kByCompensatedSize;num_levels=4", true, TestName = "CanOpenWithAdditionalConfig_MultipleOptions")]
        [TestCase("compaction_pri=kSomethingElse", false, TestName = "CanOpenWithAdditionalConfig_InvalidOption")]
        public void CanOpenWithAdditionalConfig(string opts, bool success)
        {
            IDbConfig config = new DbConfig();
            config.AdditionalRocksDbOptions = opts;

            Action act = () =>
            {
                RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
                using DbOnTheRocks _ = TestRocksDbFactory.OpenDb("testFileWarmer", GetRocksDbSettings("testFileWarmer", "FileWarmerTest"), config, configFactory, LimboLogs.Instance);
            };

            if (success)
            {
                Assert.That(act, Throws.Nothing);
            }
            else
            {
                Assert.That(act, Throws.InstanceOf<RocksDbException>());
            }
        }

        [Test]
        public void FlatAccountColumn_UsesAutoIndexAndRoundTripsAfterReopen(
            [Values(FlatLayout.Flat, FlatLayout.FlatInTrie)] FlatLayout layout,
            [Values] bool writeLegacyBinarySst)
        {
            DbConfig config = new();
            FlatDbConfig flatConfig = new() { Layout = layout, BlockCacheSizeBudget = 64UL.MiB };
            using IContainer configContainer = CreateRocksDbContainer(config, flatConfig);
            IRocksDbConfigFactory configFactory = configContainer.Resolve<IRocksDbConfigFactory>();
            IDictionary<string, string> resolvedOptions = DbOnTheRocks.ExtractOptions(
                configFactory.GetForDatabase(nameof(DbNames.Flat), nameof(FlatDbColumns.Account)).RocksDbOptions);

            using (Assert.EnterMultipleScope())
            {
                string expectedIndexType = layout == FlatLayout.Flat ? "kBinarySearch" : "kTwoLevelIndexSearch";
                Assert.That(resolvedOptions["block_based_table_factory.index_type"], Is.EqualTo(expectedIndexType));
                Assert.That(resolvedOptions["block_based_table_factory.index_block_search_type"], Is.EqualTo("kAuto"));
                Assert.That(resolvedOptions["block_based_table_factory.uniform_cv_threshold"], Is.EqualTo("0.2"));
            }

            byte[][] keys = CreateAccountKeys();
            byte[][] values = new byte[keys.Length][];

            DbConfig writerConfig = config;
            if (writeLegacyBinarySst)
            {
                writerConfig = new DbConfig
                {
                    FlatAccountDbAdditionalRocksDbOptions =
                        "block_based_table_factory.index_block_search_type=kBinary;" +
                        "block_based_table_factory.uniform_cv_threshold=-1;"
                };
            }

            using (IContainer writerContainer = CreateRocksDbContainer(writerConfig, flatConfig))
            {
                IDbFactory dbFactory = writerContainer.Resolve<IDbFactory>();
                using IColumnsDb<FlatDbColumns> db = dbFactory.CreateColumnsDb<FlatDbColumns>(new(nameof(DbNames.Flat), DbNames.Flat));
                IDb account = db.GetColumnDb(FlatDbColumns.Account);
                for (int i = 0; i < keys.Length; i++)
                {
                    values[i] = CreateAccountValue(i);
                    account.PutSpan(keys[i], values[i], WriteFlags.None);
                }

                db.Flush();
            }

            using IContainer reopenedContainer = CreateRocksDbContainer(config, flatConfig);
            using IColumnsDb<FlatDbColumns> reopened = reopenedContainer.Resolve<IDbFactory>()
                .CreateColumnsDb<FlatDbColumns>(new(nameof(DbNames.Flat), DbNames.Flat));
            IDb reopenedAccount = reopened.GetColumnDb(FlatDbColumns.Account);
            for (int i = 0; i < keys.Length; i++)
            {
                Assert.That(reopenedAccount.Get(keys[i]), Is.EqualTo(values[i]), $"account key {i}");
            }

            Assert.That(reopenedAccount.Get(CreateMissingAccountKey()), Is.Null);

            int index = 0;
            using ISortedView view = ((ISortedKeyValueStore)reopenedAccount).GetViewBetween(keys[100], keys[110]);
            while (view.MoveNext())
            {
                Assert.That(index, Is.LessThan(10), "bounded scan returned more rows than requested");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(view.CurrentKey, Is.SequenceEqualTo(keys[100 + index]));
                    Assert.That(view.CurrentValue, Is.SequenceEqualTo(values[100 + index]));
                }

                index++;
            }

            Assert.That(index, Is.EqualTo(10));

            long uniformBlocks = GetUniformBlockCount(reopened);
            Assert.That(uniformBlocks, writeLegacyBinarySst ? Is.EqualTo(0) : Is.GreaterThan(0));
        }

        // #13601: a key-by-key wipe leaves the disk taken until compaction, while a range deletion alone is invisible to
        // tailing iterators, so the keys of the flushed file and of the memtable must still read back as deleted.
        [Test]
        public void FlatClearAllColumns_GivesBackTheFilesAndHidesEveryKeyFromTailingReads()
        {
            using IContainer container = CreateRocksDbContainer(new DbConfig());
            using IColumnsDb<FlatDbColumns> db = container.Resolve<IDbFactory>().CreateColumnsDb<FlatDbColumns>(new(nameof(DbNames.Flat), DbNames.Flat));
            FlatDbColumns[] dataColumns = Enum.GetValues<FlatDbColumns>().Where(static c => c != FlatDbColumns.Metadata).ToArray();
            byte[][] compacted = CreateAccountKeys();
            // The single-byte snap checkpoint sentinel sorts first; no flat key is longer than 54 bytes.
            byte[][] flushed = [[0x00], Enumerable.Repeat((byte)0xFF, 54).ToArray()];
            byte[] unflushed = CreateMissingAccountKey();
            foreach (FlatDbColumns column in dataColumns)
            {
                IDb columnDb = db.GetColumnDb(column);
                for (int i = 0; i < compacted.Length; i++) columnDb.PutSpan(compacted[i], CreateAccountValue(i), WriteFlags.None);
                columnDb.Flush();
                columnDb.Compact();
                foreach (byte[] key in flushed) columnDb.PutSpan(key, CreateAccountValue(0), WriteFlags.None);
                columnDb.Flush();
                columnDb.PutSpan(unflushed, CreateAccountValue(0), WriteFlags.None);
            }

            string flatPath = Path.Combine(DbPath, DbNames.Flat);
            long before = SstBytes(flatPath);

            BasePersistence.ClearAllColumns(db);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(SstBytes(flatPath), Is.LessThan(before / 10), "the compacted files have to be given back now rather than at the next compaction");
                foreach (FlatDbColumns column in dataColumns)
                {
                    IDb columnDb = db.GetColumnDb(column);
                    Assert.That(columnDb.GetAllKeys(), Is.Empty, column.ToString());
                    foreach (byte[] key in (byte[][])[compacted[0], .. flushed, unflushed])
                        Assert.That(columnDb.Get(key, ReadFlags.HintReadAhead), Is.Null, $"{column} {key.ToHexString()}");
                }

                Assert.That(BasePersistence.ReadWipedForSync(db.GetColumnDb(FlatDbColumns.Metadata)), Is.True);
            }
        }

        private static byte[][] CreateAccountKeys()
        {
            byte[][] keys = new byte[4096][];
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = ValueKeccak.Compute(i.ToBigEndianByteArray()).Bytes[..20].ToArray();
            }

            Array.Sort(keys, Bytes.Comparer);
            return keys;
        }

        private static byte[] CreateAccountValue(int index)
        {
            byte[] value = new byte[128];
            for (int i = 0; i < value.Length; i++)
            {
                value[i] = (byte)(index + i);
            }

            return value;
        }

        private static byte[] CreateMissingAccountKey() => ValueKeccak.Compute("missing-flat-account").Bytes[..20].ToArray();

        private IContainer CreateRocksDbContainer(DbConfig config, FlatDbConfig? flatConfig = null)
        {
            InitConfig initConfig = new() { BaseDbPath = DbPath };
            flatConfig ??= new FlatDbConfig { Layout = FlatLayout.Flat };
            return new ContainerBuilder()
                .AddModule(new DbModule(initConfig, new ReceiptConfig(), new SyncConfig()))
                .AddModule(new FlatWorldStateModule(flatConfig))
                .AddSingleton<IDbConfig>(config)
                .AddSingleton<IFlatDbConfig>(flatConfig)
                .AddSingleton<IInitConfig>(initConfig)
                .AddSingleton<IPruningConfig>(new PruningConfig())
                .AddSingleton<IHardwareInfo>(new TestHardwareInfo(1.GiB))
                .AddSingleton<IFileSystem>(new RealFileSystem())
                .AddSingleton<ILogManager>(LimboLogs.Instance)
                .Add<IDisposableStack, AutofacDisposableStack>()
                .Build();
        }

        private static long GetUniformBlockCount(IColumnsDb<FlatDbColumns> db)
        {
            ColumnDb account = (ColumnDb)db.GetColumnDb(FlatDbColumns.Account);
            string? properties = account.GatherProperty("rocksdb.aggregated-table-properties");
            Assert.That(properties, Is.Not.Null);

            const string propertyName = "# uniform blocks=";
            int start = properties!.IndexOf(propertyName, StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThanOrEqualTo(0), properties);
            start += propertyName.Length;

            int end = start;
            while (end < properties.Length && char.IsAsciiDigit(properties[end])) end++;

#pragma warning disable NUnit2045 // The range must be nonempty before its span is parsed.
            Assert.That(end, Is.GreaterThan(start), properties);
#pragma warning restore NUnit2045
            Assert.That(long.TryParse(properties.AsSpan(start, end - start), out long value), Is.True, properties);
            return value;
        }

        [Test]
        public void SharedCacheCanBeCreatedAndDisposed()
        {
            HyperClockCacheWrapper cache = new((ulong)10.KiB);

            Assert.That(cache.Handle, Is.Not.Zero);
            Assert.That(() => cache.GetUsage(), Throws.Nothing);

            cache.Dispose();
            // Disposal must stay exactly-once so the GC memory pressure accounting cannot go negative.
            cache.Dispose();
        }

        [Test]
        // rocksdb aborts the process on a zero capacity, so this must fail as a configuration error.
        public void SharedCacheRejectsZeroCapacity() =>
            Assert.That(() => new HyperClockCacheWrapper(0), Throws.TypeOf<InvalidConfigurationException>());

        [Test]
        public void UseSharedCacheIfNoCacheIsSpecified([Values] bool explicitCache)
        {
            if (Directory.Exists(DbPath)) Directory.Delete(DbPath, true);
            long sharedCacheSize = 10.KiB;

            using HyperClockCacheWrapper cache = new((ulong)sharedCacheSize);
            _dbConfig.BlocksDbRocksDbOptions = "block_based_table_factory.block_size=512;block_based_table_factory.prepopulate_block_cache=kFlushOnly;";
            if (explicitCache)
            {
                _dbConfig.BlocksDbRocksDbOptions += "block_based_table_factory.block_cache=1000000;";
            }

            using DbOnTheRocks db = (DbOnTheRocks)new RocksDbFactory(_rocksdbConfigFactory, _dbConfig, cache, new RealFileSystem(), LimboLogs.Instance, DbPath)
                .CreateDb(GetRocksDbSettings(DbPath, DbNames.Blocks));

            Random rng = new();
            byte[] buffer = new byte[1024];
            for (int i = 0; i < 100; i++)
            {
                Hash256 someKey = Keccak.Compute(i.ToBigEndianByteArray());
                rng.NextBytes(buffer);
                db.PutSpan(someKey.Bytes, buffer, WriteFlags.None);
            }
            db.Flush();

            if (explicitCache)
            {
                Assert.That(db.GatherMetric().CacheSize, Is.GreaterThan(sharedCacheSize));
            }
            else
            {
                Assert.That(db.GatherMetric().CacheSize, Is.LessThan(sharedCacheSize));
            }
        }

        [Test]
        public void UseExplicitlyGivenCache()
        {
            _dbConfig.BlocksDbRocksDbOptions = "block_based_table_factory.block_size=512;block_based_table_factory.prepopulate_block_cache=kFlushOnly;";

            long cacheSize = 10.KiB;
            using HyperClockCacheWrapper cache = new((ulong)cacheSize);

            IRocksDbConfigFactory rocksDbConfigFactory = Substitute.For<IRocksDbConfigFactory>();
            rocksDbConfigFactory.GetForDatabase(Arg.Any<string>(), Arg.Any<string?>())
                .Returns<IRocksDbConfig>((c) =>
                {
                    string? arg1 = (string?)c[0];
                    string? arg2 = (string?)c[1];

                    IRocksDbConfig baseConfig = _rocksdbConfigFactory.GetForDatabase(arg1, arg2);

                    baseConfig = new AdjustedRocksdbConfig(baseConfig,
                        "",
                        0,
                        cache.Handle);

                    return baseConfig;
                });

            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, DbNames.Blocks), _dbConfig,
                rocksDbConfigFactory, LimboLogs.Instance);

            Random rng = new();
            byte[] buffer = new byte[1024];
            for (int i = 0; i < 100; i++)
            {
                Hash256 someKey = Keccak.Compute(i.ToBigEndianByteArray());
                rng.NextBytes(buffer);
                db.PutSpan(someKey.Bytes, buffer, WriteFlags.None);
            }
            db.Flush();

            long metricCacheUsage = db.GatherMetric().CacheSize;
            long directCacheUsage = cache.GetUsage();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(metricCacheUsage, Is.GreaterThan(0));
                Assert.That(directCacheUsage, Is.GreaterThan(0));
            }
            Assert.That(metricCacheUsage, Is.EqualTo(directCacheUsage).Within(4.KiB));
        }

        [Test]
        public void Corrupted_exception_on_open_writes_marker_and_shuts_down()
        {
            IDbConfig config = new DbConfig();

            IFile file = Substitute.For<IFile>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            fileSystem.File.Returns(file);

            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsWarn.Returns(true);
            logger.IsError.Returns(true);

            bool exceptionThrown = false;
            bool didShutDown = false;
            try
            {
                _ = new TestRocksDbFactory(_rocksdbConfigFactory, config, new OneLoggerLogManager(new ILogger(logger)), "test", fileSystem)
                {
                    OpenExceptionMessage = "Corruption: test corruption",
                    OnFatalShutdown = () => didShutDown = true
                }.CreateDb(GetRocksDbSettings("test", "test"));
            }
            catch (RocksDbException)
            {
                exceptionThrown = true;
            }

            Assert.That(exceptionThrown, Is.True);
            // Genuine "Corruption:" writes the marker with its cause (schedules repair on restart) and shuts down.
            file.Received().WriteAllText(Arg.Any<string>(), "Corruption: test corruption");
            Assert.That(didShutDown, Is.True);
        }

        public enum GetPath { ByteArray, CallerBuffer, NativeSlice, OwnedMemory }

        [Test]
        public void Scalar_reads_count_each_attempt_including_misses(
            [Values(GetPath.CallerBuffer, GetPath.NativeSlice, GetPath.OwnedMemory)] GetPath path, [Values] bool found)
        {
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
            byte[] key = [1, 2, 3];
            if (found) db.PutSpan(key, new byte[32768], WriteFlags.None);
            long before = db.GatherMetric().TotalReads;

            for (int i = 0; i < 32; i++) ReadBy(db, path, key, 32768);

            Assert.That(db.GatherMetric().TotalReads - before, Is.EqualTo(32));
        }

        [TestCase(GetPath.ByteArray, TestName = "Corrupted_exception_on_byte_array_get_writes_marker_and_shuts_down")]
        [TestCase(GetPath.CallerBuffer, TestName = "Corrupted_exception_on_caller_buffer_get_writes_marker_and_shuts_down")]
        [TestCase(GetPath.NativeSlice, TestName = "Corrupted_exception_on_native_slice_get_writes_marker_and_shuts_down")]
        [TestCase(GetPath.OwnedMemory, TestName = "Corrupted_exception_on_owned_memory_get_writes_marker_and_shuts_down")]
        public void Corrupted_exception_on_get_writes_marker_and_shuts_down(GetPath path)
        {
            IDbConfig config = new DbConfig();
            byte[] key = [1, 2, 3];
            byte[] value = new byte[4096];
            value.AsSpan().Fill(0xA5);

            using (DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance))
            {
                db.PutSpan(key, value, WriteFlags.None);
                db.Flush();
            }

            string[] sstFiles = Directory.GetFiles(DbPath, "*.sst", SearchOption.AllDirectories);
            Assert.That(sstFiles, Has.Length.EqualTo(1));
            byte[] sst = File.ReadAllBytes(sstFiles[0]);
            Assert.That(sst, Is.Not.Empty);
            sst[0] ^= byte.MaxValue;
            File.WriteAllBytes(sstFiles[0], sst);

            bool didShutDown = false;

            NativeCloseTrackingDbOnTheRocks corruptedDb;
            IRocksDbConfig rocksDbConfig = _rocksdbConfigFactory.GetForDatabase("Blocks", null);
            using (RocksDbInstance instance = new TestRocksDbFactory(_rocksdbConfigFactory, config, LimboLogs.Instance, DbPath, new RealFileSystem())
            {
                OnFatalShutdown = () => didShutDown = true
            }.Open(GetRocksDbSettings(DbPath, "Blocks"), rocksDbConfig, null))
            {
                corruptedDb = new(instance, rocksDbConfig, LimboLogs.Instance);
            }

            using (corruptedDb)
            {
                for (int i = 0; i < 8; i++)
                    Assert.That(() => ReadBy(corruptedDb, path, key, value.Length), Throws.InstanceOf<RocksDbException>());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(Directory.GetFiles(DbPath, "corrupt.marker", SearchOption.AllDirectories), Has.Length.EqualTo(1));
                    Assert.That(didShutDown, Is.True);
                }
                corruptedDb.Dispose();
                Assert.That(corruptedDb.NativeCloses, Is.EqualTo(1), "failed reads must not leave a lease deferring native close");
            }
        }

        public enum IteratorRead { MoveNext, MovePrevious, SeekTo, StartBefore, FirstKey, LastKey, TryGetCeiling, TryGetCeilingInSnapshot, SnapshotFirstKey, SnapshotLastKey, GetAll }

        [TestCase(IteratorRead.MoveNext, 1)]
        [TestCase(IteratorRead.MovePrevious, 1)]
        [TestCase(IteratorRead.SeekTo, 1)]
        [TestCase(IteratorRead.StartBefore, 1)]
        [TestCase(IteratorRead.FirstKey, 0)]
        [TestCase(IteratorRead.LastKey, 2)]
        [TestCase(IteratorRead.TryGetCeiling, 1)]
        [TestCase(IteratorRead.TryGetCeilingInSnapshot, 1)]
        [TestCase(IteratorRead.SnapshotFirstKey, 0)]
        [TestCase(IteratorRead.SnapshotLastKey, 2)]
        [TestCase(IteratorRead.GetAll, 1)]
        public void Iterator_read_of_a_corrupted_block_throws_writes_marker_and_shuts_down(IteratorRead read, int corruptedBlock)
        {
            // Larger than the block size, so every entry gets a data block of its own.
            const int valueLength = 32768;
            DbSettings settings = GetRocksDbSettings(DbPath, "Blocks");
            Random random = new(42);

            using (DbOnTheRocks writable = TestRocksDbFactory.OpenDb(DbPath, settings, new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance))
            {
                for (byte i = 0; i < 3; i++)
                {
                    byte[] value = new byte[valueLength];
                    random.NextBytes(value);
                    writable.PutSpan([i], value, WriteFlags.None);
                }

                writable.Flush();
            }

            string[] sstFiles = Directory.GetFiles(DbPath, "*.sst", SearchOption.AllDirectories);
            Assert.That(sstFiles, Has.Length.EqualTo(1));
            byte[] sst = File.ReadAllBytes(sstFiles[0]);
            sst[corruptedBlock * valueLength + valueLength / 2] ^= byte.MaxValue;
            File.WriteAllBytes(sstFiles[0], sst);

            bool didShutDown = false;
            using DbOnTheRocks corruptedDb = (DbOnTheRocks)new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem())
            {
                OnFatalShutdown = () => didShutDown = true
            }.CreateDb(settings);
            using IKeyValueStoreSnapshot snapshot = corruptedDb.CreateSnapshot();
            ISortedKeyValueStore db = corruptedDb;
            ISortedKeyValueStore sortedSnapshot = (ISortedKeyValueStore)snapshot;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read, Throws.InstanceOf<RocksDbException>().With.Message.Contains("Corruption"));
                Assert.That(Directory.GetFiles(DbPath, "corrupt.marker", SearchOption.AllDirectories), Has.Length.EqualTo(1));
                Assert.That(didShutDown, Is.True);
            }

            void Read()
            {
                switch (read)
                {
                    case IteratorRead.MoveNext:
                        using (ISortedView view = db.GetViewBetween([0], [3]))
                            while (view.MoveNext()) { }
                        break;
                    case IteratorRead.MovePrevious:
                        using (ISortedView view = db.GetViewBetween([0], [3]))
                        {
                            ((ISeekableSortedView)view).SeekTo([2]);
                            ((IReverseSortedView)view).MovePrevious();
                        }
                        break;
                    case IteratorRead.StartBefore:
                        using (ISortedView view = db.GetViewBetween([0], [3]))
                            view.StartBefore([1]);
                        break;
                    case IteratorRead.SeekTo:
                        using (ISortedView view = db.GetViewBetween([0], [3]))
                            ((ISeekableSortedView)view).SeekTo([1]);
                        break;
                    case IteratorRead.TryGetCeiling:
                        db.TryGetCeiling([1], [3], [], out _, [], out _);
                        break;
                    case IteratorRead.TryGetCeilingInSnapshot:
                        corruptedDb.TryGetCeilingInSnapshot([1], [3], [], out _, [], out _);
                        break;
                    case IteratorRead.FirstKey: _ = db.FirstKey; break;
                    case IteratorRead.LastKey: _ = db.LastKey; break;
                    case IteratorRead.SnapshotFirstKey: _ = sortedSnapshot.FirstKey; break;
                    case IteratorRead.SnapshotLastKey: _ = sortedSnapshot.LastKey; break;
                    case IteratorRead.GetAll: _ = corruptedDb.GetAll().Count(); break;
                }
            }
        }

        [Test]
        public void Iterator_read_of_a_failed_merge_throws_without_writing_marker_or_shutting_down([Values] bool useGetAll)
        {
            DbSettings settings = GetRocksDbSettings(DbPath, "Blocks");
            settings.MergeOperator = new FailingMergeOperator();
            bool didShutDown = false;
            using DbOnTheRocks db = (DbOnTheRocks)new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem())
            {
                OnFatalShutdown = () => didShutDown = true
            }.CreateDb(settings);
            db.Merge([1], [1]);
            db.Merge([1], [2]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(() =>
                {
                    if (useGetAll)
                    {
                        _ = db.GetAll().Count();
                        return;
                    }

                    using ISortedView view = db.GetViewBetween([0], [3]);
                    view.MoveNext();
                }, Throws.InstanceOf<RocksDbException>().With.Message.Contains("Merge operator failed"));
                Assert.That(Directory.GetFiles(DbPath, "corrupt.marker", SearchOption.AllDirectories), Is.Empty);
                Assert.That(didShutDown, Is.False);
            }
        }

        private sealed class FailingMergeOperator : IMergeOperator
        {
            public string Name => nameof(FailingMergeOperator);
            public LogIndexUpdateStats Stats => throw new NotSupportedException();
            public LogIndexUpdateStats GetAndResetStats() => throw new NotSupportedException();
            public ArrayPoolList<byte>? FullMerge(ReadOnlySpan<byte> key, RocksDbMergeEnumerator enumerator) => null;
            public ArrayPoolList<byte>? PartialMerge(ReadOnlySpan<byte> key, RocksDbMergeEnumerator enumerator) => null;
        }

        [Test]
        public void Open_with_delete_on_start_fails_when_the_old_files_remain()
        {
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            TestRocksDbFactory factory = new(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, fileSystem);
            DbSettings settings = GetRocksDbSettings(DbPath, "Blocks");
            settings.DeleteOnStart = true;
            string fullPath = factory.GetFullDbPath(settings);
            Directory.CreateDirectory(fullPath);
            string table = Path.Join(fullPath, "000001.sst");
            fileSystem.Directory.Exists(fullPath).Returns(true);
            fileSystem.Directory.EnumerateFiles(fullPath).Returns([table]);
            fileSystem.File.When(f => f.Delete(table)).Do(static _ => throw new IOException());

            Assert.That(() => factory.Open(settings, _rocksdbConfigFactory.GetForDatabase("Blocks", null), null), Throws.InstanceOf<IOException>());
        }

        // Background readers can outlive the block that queued them; a read after dispose begins must not reach the closed native DB.
        [Test]
        public void Get_after_dispose_begins_throws_instead_of_reading_the_closed_db([Values] GetPath path)
        {
            byte[] key = [1, 2, 3];
            DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
            db.PutSpan(key, new byte[64], WriteFlags.None);
            db.Dispose();

            Assert.That(() => ReadBy(db, path, key, 64), Throws.InstanceOf<ObjectDisposedException>());
        }

        [Test]
        public void Native_slice_get_counts_one_read([Values] bool present, [Values(ReadFlags.None, ReadFlags.HintCacheMiss)] ReadFlags flags)
        {
            byte[] key = [1, 2, 3];
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
            if (present) db.PutSpan(key, new byte[64], WriteFlags.None);
            long before = db.GatherMetric().TotalReads;

            ReadOnlySpan<byte> value = db.GetNativeSlice(key, out nint handle, flags);
            bool matches = present ? value.SequenceEqual(new byte[64]) : value.IsEmpty;
            db.DangerousReleaseHandle(handle);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(matches, Is.True);
                Assert.That(db.GatherMetric().TotalReads - before, Is.EqualTo(1));
            }
        }

        // A background code read can still hold a pinned slice when shutdown disposes the database; the slice must be
        // released before RocksDB closes, or releasing it afterwards touches freed native memory.
        [Test]
        public void Dispose_waits_for_a_pinned_slice_to_be_released_before_closing_the_db()
        {
            byte[] key = [1, 2, 3];
            DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
            db.PutSpan(key, new byte[64], WriteFlags.None);
            _ = db.GetNativeSlice(key, out nint handle, ReadFlags.HintCacheMiss);

            Task disposing = Task.Run(db.Dispose);
            Assert.That(disposing.Wait(TimeSpan.FromMilliseconds(200)), Is.False, "the database closed under a pinned slice");

            db.DangerousReleaseHandle(handle);
            Assert.That(disposing.Wait(TimeSpan.FromSeconds(10)), "dispose never finished after the slice was released");
        }

        // Shutdown cannot wait forever for a slow reader, but closing under its slice frees memory the reader still uses.
        // A release between the timeout and the hand-off must still close the database, as neither side would otherwise.
        [Test]
        public void A_slice_held_past_the_dispose_timeout_keeps_the_db_open_until_it_is_released([Values] bool releasedAsDisposeTimesOut)
        {
            byte[] key = [1, 2, 3];
            nint handle = 0;
            NativeCloseTrackingDbOnTheRocks? db = null;
            // The timeout warning is logged just before dispose hands the close to the last release.
            WarnHookLogger logger = new(() => { if (releasedAsDisposeTimesOut) db!.DangerousReleaseHandle(handle); });
            IRocksDbConfig config = _rocksdbConfigFactory.GetForDatabase("Blocks", null);
            using (RocksDbInstance instance = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem())
                       .Open(GetRocksDbSettings(DbPath, "Blocks"), config, null))
            {
                db = new(instance, config, new OneLoggerLogManager(new ILogger(logger)))
                {
                    PinnedSliceDrainTimeout = TimeSpan.FromMilliseconds(50)
                };
            }
            db.PutSpan(key, new byte[64], WriteFlags.None);
            _ = db.GetNativeSlice(key, out handle, ReadFlags.HintCacheMiss);

            Assert.That(Task.Run(db.Dispose).Wait(TimeSpan.FromSeconds(10)), "dispose waited past its timeout");
            if (!releasedAsDisposeTimesOut)
            {
                Assert.That(db.NativeCloses, Is.Zero, "the database closed under a pinned slice");
                db.DangerousReleaseHandle(handle);
            }

            Assert.That(db.NativeCloses, Is.EqualTo(1), "the last release must close the database once");
        }

        [Test]
        public void Dispose_under_concurrent_pinned_reads_lets_each_read_finish_or_throw_object_disposed([Values] bool snapshot)
        {
            const int Readers = 8;
            byte[] key = [1, 2, 3];
            NativeCloseTrackingDbOnTheRocks db;
            IRocksDbConfig config = _rocksdbConfigFactory.GetForDatabase("Blocks", null);
            using (RocksDbInstance instance = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem())
                       .Open(GetRocksDbSettings(DbPath, "Blocks"), config, null))
            {
                db = new(instance, config, LimboLogs.Instance);
            }
            db.PutSpan(key, new byte[64], WriteFlags.None);
            IKeyValueStoreSnapshot? view = snapshot ? db.CreateSnapshot() : null;
            IReadOnlyKeyValueStore store = (IReadOnlyKeyValueStore?)view ?? db;

            using CountdownEvent started = new(Readers);
            Task<int>[] readers = new Task<int>[Readers];
            for (int i = 0; i < Readers; i++)
            {
                bool nativeSlice = !snapshot && i % 2 == 1;
                readers[i] = Task.Factory.StartNew(() =>
                {
                    started.Signal();
                    int reads = 0;
                    try
                    {
                        while (true)
                        {
                            if (nativeSlice)
                            {
                                ReadOnlySpan<byte> value = db.GetNativeSlice(key, out nint handle, ReadFlags.None);
                                int length = value.Length;
                                db.DangerousReleaseHandle(handle);
                                if (length != 64) throw new InvalidOperationException($"read {length} bytes");
                            }
                            else if (!store.TryGet(key, ReadFlags.None, CheckValueLength, 64))
                            {
                                throw new InvalidOperationException("the key was not found");
                            }

                            reads++;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        return reads;
                    }
                }, TaskCreationOptions.LongRunning);
            }

            Assert.That(started.Wait(TimeSpan.FromSeconds(10)), "the readers never started");
            Thread.Sleep(50);
            view?.Dispose();
            db.Dispose();

            Assert.That(Task.WaitAll(readers, TimeSpan.FromSeconds(10)), "a reader never stopped");
            int reads = readers.Sum(static r => r.Result);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reads, Is.GreaterThan(0));
                Assert.That(db.NativeCloses, Is.EqualTo(1));
            }
        }

        [Test]
        public void Snapshot_dispose_waits_for_a_pinned_read_in_flight([Values] bool hintCacheMiss)
        {
            byte[] key = [1, 2, 3];
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
            db.PutSpan(key, new byte[64], WriteFlags.None);
            IKeyValueStoreSnapshot snapshot = db.CreateSnapshot();
            using ReadGate gate = new();
            Task reading = gate.Read(snapshot, key, hintCacheMiss ? ReadFlags.HintCacheMiss : ReadFlags.None);

            Task disposing = Task.Run(snapshot.Dispose);
            Assert.That(disposing.Wait(TimeSpan.FromMilliseconds(200)), Is.False, "the snapshot was disposed under a pinned read");

            gate.Release();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reading.Wait(TimeSpan.FromSeconds(10)), "the read never finished");
                Assert.That(disposing.Wait(TimeSpan.FromSeconds(10)), "dispose never finished after the read ended");
                Assert.That(() => snapshot.TryGet(key, ReadFlags.None, static (_, _) => { }, 0), Throws.InstanceOf<ObjectDisposedException>());
            }
        }

        [Test]
        public void A_snapshot_read_past_the_dispose_timeout_releases_the_snapshot_once_when_it_ends()
        {
            byte[] key = [1, 2, 3];
            int warnings = 0;
            WarnHookLogger logger = new(() => Interlocked.Increment(ref warnings));
            IRocksDbConfig config = _rocksdbConfigFactory.GetForDatabase("Blocks", null);
            NativeCloseTrackingDbOnTheRocks db;
            using (RocksDbInstance instance = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem())
                       .Open(GetRocksDbSettings(DbPath, "Blocks"), config, null))
            {
                db = new(instance, config, new OneLoggerLogManager(new ILogger(logger)))
                {
                    PinnedSliceDrainTimeout = TimeSpan.FromMilliseconds(50)
                };
            }

            using (db)
            {
                db.PutSpan(key, new byte[64], WriteFlags.None);
                IKeyValueStoreSnapshot snapshot = db.CreateSnapshot();
                using ReadGate gate = new();
                Task reading = gate.Read(snapshot, key);

                Assert.That(Task.Run(snapshot.Dispose).Wait(TimeSpan.FromSeconds(10)), "dispose waited past its timeout");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(LiveSnapshots(db), Is.EqualTo(1), "the snapshot was released under a read");
                    Assert.That(Volatile.Read(ref warnings), Is.EqualTo(1));
                }

                gate.Release();
                Assert.That(reading.Wait(TimeSpan.FromSeconds(10)), "the read never finished");
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(LiveSnapshots(db), Is.Zero, "the last read did not release the snapshot");
                    Assert.That(() => snapshot.TryGet(key, ReadFlags.None, static (_, _) => { }, 0), Throws.InstanceOf<ObjectDisposedException>());
                }
            }
        }

        [Test]
        public void Snapshot_disposed_inside_its_own_read_does_not_wait_and_is_released_when_the_read_ends()
        {
            byte[] key = [1, 2, 3];
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
            db.PutSpan(key, new byte[64], WriteFlags.None);
            IKeyValueStoreSnapshot snapshot = db.CreateSnapshot();
            long disposeTicks = 0;
            ulong snapshotsInRead = 0;

            snapshot.TryGet(key, ReadFlags.None, (_, _) =>
            {
                long start = Stopwatch.GetTimestamp();
                snapshot.Dispose();
                disposeTicks = Stopwatch.GetTimestamp() - start;
                snapshotsInRead = LiveSnapshots(db);
            }, 0);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Stopwatch.GetElapsedTime(0, disposeTicks), Is.LessThan(db.PinnedSliceDrainTimeout / 2), "dispose waited for its own read");
                Assert.That(snapshotsInRead, Is.EqualTo(1), "the snapshot was released under its own read");
                Assert.That(LiveSnapshots(db), Is.Zero, "the read did not release the snapshot when it ended");
            }
        }

        internal static ulong LiveSnapshots(DbOnTheRocks db) =>
            db._db.TryGetIntProperty("rocksdb.num-snapshots", out ulong count) ? count : throw new InvalidOperationException("no snapshot count");

        internal static void CheckValueLength(ReadOnlySpan<byte> value, int expected)
        {
            if (value.Length != expected) throw new InvalidOperationException($"read {value.Length} bytes, expected {expected}");
        }

        internal sealed class ReadGate : IDisposable
        {
            private readonly ManualResetEventSlim _entered = new();
            private readonly ManualResetEventSlim _release = new();

            public Task Read(IReadOnlyKeyValueStore store, byte[] key, ReadFlags flags = ReadFlags.None)
            {
                Task reading = Task.Factory.StartNew(() => store.TryGet(key, flags, static (_, gate) =>
                {
                    gate._entered.Set();
                    gate._release.Wait();
                }, this), TaskCreationOptions.LongRunning);
                Assert.That(_entered.Wait(TimeSpan.FromSeconds(10)), "the read never reached its value");
                return reading;
            }

            public void Release() => _release.Set();

            public void Dispose()
            {
                _release.Set();
                _entered.Dispose();
                _release.Dispose();
            }
        }

        /// <summary>Runs an action on every warning.</summary>
        private sealed class WarnHookLogger(Action onWarn) : InterfaceLogger
        {
            public void Info(string text) { }
            public void Warn(string text) => onWarn();
            public void Debug(string text) { }
            public void Trace(string text) { }
            public void Error(string text, Exception? ex = null) { }
            public bool IsInfo => false;
            public bool IsWarn => true;
            public bool IsDebug => false;
            public bool IsTrace => false;
            public bool IsError => false;
        }

        private static void ReadBy(DbOnTheRocks db, GetPath path, byte[] key, int length)
        {
            IReadOnlyKeyValueStore keyValueStore = db;
            switch (path)
            {
                case GetPath.CallerBuffer:
                    keyValueStore.Get(key, new byte[length]);
                    break;
                case GetPath.NativeSlice:
                    // Code reads for execution take this path.
                    _ = db.GetNativeSlice(key, out nint handle, ReadFlags.HintCacheMiss);
                    db.DangerousReleaseHandle(handle);
                    break;
                case GetPath.OwnedMemory:
                    using (IMemoryOwner<byte>? owner = keyValueStore.GetOwnedMemory(key)) { }
                    break;
                default:
                    keyValueStore.Get(key);
                    break;
            }
        }

        // An "IO error" (fd exhaustion, full disk, permissions) is not on-disk corruption, so it
        // must NOT write the marker (that would run the lossy repair on a healthy DB on restart),
        // but it must still fast-shut down so partial writes aren't built upon.
        [TestCase("IO error: While open a file for random read: /db/000123.sst: Too many open files")]
        [TestCase("IO error: No space left on device")]
        [TestCase("IO error: While fsync: /db/000123.sst: Permission denied")]
        public void Io_error_on_open_shuts_down_without_writing_marker(string exceptionMessage)
        {
            IDbConfig config = new DbConfig();

            IFile file = Substitute.For<IFile>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            fileSystem.File.Returns(file);

            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsWarn.Returns(true);
            logger.IsError.Returns(true);

            bool exceptionThrown = false;
            bool didShutDown = false;
            try
            {
                _ = new TestRocksDbFactory(_rocksdbConfigFactory, config, new OneLoggerLogManager(new ILogger(logger)), "test", fileSystem)
                {
                    OpenExceptionMessage = exceptionMessage,
                    OnFatalShutdown = () => didShutDown = true
                }.CreateDb(GetRocksDbSettings("test", "test"));
            }
            catch (RocksDbException)
            {
                exceptionThrown = true;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exceptionThrown, Is.True);
                Assert.That(didShutDown, Is.True);
            }
            file.DidNotReceive().WriteAllText(Arg.Any<string>(), Arg.Any<string>());
            logger.Received(1).Warn(Arg.Is<string>(s => s.StartsWith("IO error on DB path ", StringComparison.Ordinal)
                && s.EndsWith($": {exceptionMessage}. Shutting down without repair; fix the cause (for example, free disk space) and restart Nethermind.", StringComparison.Ordinal)));
            logger.Received(1).Error($"Fast shutdown due to test DB IO error: {exceptionMessage}. Fix the cause (for example, free disk space) and restart Nethermind.", null);
        }

        [TestCase(false, TestName = "Repair_does_not_write_repaired_marker_unless_it_persists_until_acknowledge")]
        [TestCase(true, TestName = "Repair_writes_repaired_marker_when_it_persists_until_acknowledge")]
        public void Repair_writes_repaired_marker_only_when_it_persists_until_acknowledge(bool persistUntilAcknowledged)
        {
            IDbConfig config = new DbConfig();

            IFile file = Substitute.For<IFile>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            fileSystem.File.Returns(file);

            string fullPath = DbOnTheRocks.GetFullDbPath(DbPath, DbPath);
            string markerFile = Path.Join(fullPath, "corrupt.marker");
            string repairedMarker = Path.Join(fullPath, "repaired.marker");
            file.Exists(markerFile).Returns(true);

            DbSettings settings = GetRocksDbSettings(DbPath, "test");
            settings.PersistRepairMarkerUntilAcknowledged = persistUntilAcknowledged;

            bool didRepair = false;
            using IDb db = new TestRocksDbFactory(_rocksdbConfigFactory, config, LimboLogs.Instance, DbPath, fileSystem)
            {
                OnRepair = () => didRepair = true
            }.CreateDb(settings);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(didRepair, Is.True);
                Assert.That(db.WasRepairedOnOpen, Is.True);
                file.Received().Delete(markerFile);
                // repaired.marker must be durable before corrupt.marker goes, or a crash in between forgets the repair.
                if (persistUntilAcknowledged)
                    Received.InOrder(() =>
                    {
                        file.WriteAllText(repairedMarker, Arg.Any<string>());
                        file.Delete(markerFile);
                    });
                else
                    file.DidNotReceive().WriteAllText(Arg.Is<string>(static path => path.Contains("repaired.marker")), Arg.Any<string>());
            }
        }

        [Test]
        public void If_no_corrupt_marker_on_open_then_repaired_marker_is_not_written()
        {
            IFile file = Substitute.For<IFile>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            fileSystem.File.Returns(file);

            DbSettings settings = GetRocksDbSettings(DbPath, "test");
            settings.PersistRepairMarkerUntilAcknowledged = true;

            bool didRepair = false;
            using IDb db = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, fileSystem)
            {
                OnRepair = () => didRepair = true
            }.CreateDb(settings);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(didRepair, Is.False);
                Assert.That(db.WasRepairedOnOpen, Is.False);
                file.DidNotReceive().WriteAllText(Arg.Is<string>(static path => path.Contains("repaired.marker")), Arg.Any<string>());
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Repaired_marker_survives_reopen_only_until_acknowledge(bool persistUntilAcknowledged)
        {
            IDbConfig config = new DbConfig();
            string fullPath = DbOnTheRocks.GetFullDbPath(DbPath, DbPath);
            Directory.CreateDirectory(fullPath);
            string corruptMarker = Path.Join(fullPath, "corrupt.marker");
            string repairedMarker = Path.Join(fullPath, "repaired.marker");
            File.WriteAllText(corruptMarker, "marker");

            DbSettings settings = GetRocksDbSettings(DbPath, "test");
            settings.PersistRepairMarkerUntilAcknowledged = persistUntilAcknowledged;
            IFileSystem fileSystem = new RealFileSystem();

            bool didRepair = false;
            TestRocksDbFactory factory = new(_rocksdbConfigFactory, config, LimboLogs.Instance, DbPath, fileSystem)
            {
                OnRepair = () => didRepair = true
            };
            using (IDb db = factory.CreateDb(settings))
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(didRepair, Is.True);
                    Assert.That(db.WasRepairedOnOpen, Is.True);
                    Assert.That(File.Exists(corruptMarker), Is.False);
                    Assert.That(File.Exists(repairedMarker), Is.EqualTo(persistUntilAcknowledged));
                }
            }

            didRepair = false;
            using (IDb reopened = factory.CreateDb(settings))
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(didRepair, Is.False);
                    Assert.That(reopened.WasRepairedOnOpen, Is.EqualTo(persistUntilAcknowledged));
                    Assert.That(File.Exists(repairedMarker), Is.EqualTo(persistUntilAcknowledged));
                }

                if (!persistUntilAcknowledged)
                    return;

                reopened.AcknowledgeRepair();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(reopened.WasRepairedOnOpen, Is.False);
                    Assert.That(File.Exists(repairedMarker), Is.False);
                }
            }

            using IDb afterAcknowledge = factory.CreateDb(settings);
            Assert.That(afterAcknowledge.WasRepairedOnOpen, Is.False);
        }

        // The second round checks that a repair reports only the files it moved itself, not those of an earlier one.
        [Test]
        public void Repair_logs_the_table_files_it_moved_to_lost()
        {
            string fullPath = DbOnTheRocks.GetFullDbPath(DbPath, DbPath);
            string lost = Path.Join(fullPath, "lost");
            DbSettings settings = GetRocksDbSettings(DbPath, "test");
            string? earlierTable = null;
            foreach (Hash256 key in new[] { TestItem.KeccakA, TestItem.KeccakB })
            {
                using (IDb db = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem()).CreateDb(settings))
                {
                    db.Set(key, [1, 2, 3]);
                    db.Flush();
                }

                string tablePath = Directory.GetFiles(fullPath, "*.sst").Single();
                string table = Path.GetFileName(tablePath);
                // Garble the whole table so repair cannot read it, like the flipped metaindex byte in #17142.
                File.WriteAllBytes(tablePath, Enumerable.Repeat((byte)0xFF, (int)new FileInfo(tablePath).Length).ToArray());
                File.WriteAllText(Path.Join(fullPath, "corrupt.marker"), "marker");

                TestLogger logger = new();
                using (IDb repaired = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), new OneLoggerLogManager(new ILogger(logger)), DbPath, new RealFileSystem()).CreateDb(settings))
                {
                    string[] logs = logger.GetSnapshot();
                    string allLogs = $"{Environment.NewLine}{string.Join(Environment.NewLine, logs)}";
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(File.Exists(Path.Join(lost, table)), Is.True, "RocksDB repair should move the unreadable table to lost/");
                        Assert.That(repaired.Get(key), Is.Null, "the key in the dropped table should be gone");
                        Assert.That(logs.Any(log => log.Contains(lost) && log.Contains(table) && log.Contains("Keys in the 1 table file(s) (.sst) may be missing")), Is.True,
                            $"no log names {table} under {lost} with the lost table count:{allLogs}");
                        if (earlierTable is not null)
                            Assert.That(logs.Any(log => log.Contains(earlierTable)), Is.False, $"the second repair reported {earlierTable} of the first one again:{allLogs}");
                    }
                }

                earlierTable = table;
            }
        }

        [Test]
        public void Refused_repaired_db_logs_the_way_forward_at_error()
        {
            string fullPath = DbOnTheRocks.GetFullDbPath(DbPath, DbPath);
            DbSettings settings = GetRocksDbSettings(DbPath, "test");
            settings.RefuseToOpenAfterRepair = true;
            using (IDb db = new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), LimboLogs.Instance, DbPath, new RealFileSystem()).CreateDb(settings))
            {
                db.Set(TestItem.KeccakA, [1, 2, 3]);
            }

            File.WriteAllText(RocksDbInstance.RepairedMarkerPath(fullPath), "marker");
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsError.Returns(true);

            Assert.That(() => new TestRocksDbFactory(_rocksdbConfigFactory, new DbConfig(), new OneLoggerLogManager(new ILogger(logger)), DbPath, new RealFileSystem()).CreateDb(settings),
                Throws.TypeOf<InvalidConfigurationException>().With.Message.Contain("--force-resync"));
            logger.Received(1).Error(Arg.Is<string>(message =>
                message.Contains("--force-resync") && message.Contains(RocksDbInstance.RepairedMarkerPath(fullPath))), Arg.Any<Exception?>());
        }

        [Test]
        public void Corrupt_marker_on_a_db_with_blob_files_refuses_repair_and_keeps_the_values()
        {
            DbConfig config = new() { AdditionalRocksDbOptions = "enable_blob_files=true;min_blob_size=256;blob_compression_type=kNoCompression;" };
            RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            DbSettings settings = GetRocksDbSettings(DbPath, "Blocks");
            byte[] key = [1, 2, 3];
            byte[] value = new byte[4096];
            value.AsSpan().Fill(0xA5);
            using (DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, settings, config, configFactory, LimboLogs.Instance))
            {
                db.PutSpan(key, value, WriteFlags.None);
                db.Flush();
            }

            string[] blobFiles = Directory.GetFiles(DbPath, "*.blob", SearchOption.AllDirectories);
            Assert.That(blobFiles, Is.Not.Empty, "the value has to live in a blob file for a repair to lose it");
            string corruptMarker = Path.Join(DbOnTheRocks.GetFullDbPath(DbPath, DbPath), "corrupt.marker");
            File.WriteAllText(corruptMarker, "Corruption: block checksum mismatch");

            // A synced node opens the blocks DB with blob writes off (they are on only during bodies sync), so the
            // refusal has to follow the files on disk rather than the options of this start.
            DbConfig restartConfig = new();
            RocksDbConfigFactory restartConfigFactory = new(restartConfig, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            bool didShutDown = false;
            TestRocksDbFactory factory = new(restartConfigFactory, restartConfig, LimboLogs.Instance, DbPath, new RealFileSystem())
            {
                OnFatalShutdown = () => didShutDown = true
            };

            // RocksDB repair rebuilds the MANIFEST without the blob files and the next open deletes them, so a node
            // that repaired here would lose the value and fail on every start with "Invalid blob file number".
            Assert.That(() => factory.CreateDb(settings), Throws.InstanceOf<IOException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(didShutDown, Is.True);
                Assert.That(File.Exists(corruptMarker), Is.True, "the refusal has to hold on every start");
                Assert.That(blobFiles, Has.All.Matches<string>(File.Exists));
            }

            File.Delete(corruptMarker);
            using DbOnTheRocks reopened = TestRocksDbFactory.OpenDb(DbPath, settings, restartConfig, restartConfigFactory, LimboLogs.Instance);
            Assert.That(GetValue(reopened, key), Is.EqualTo(value));
        }

        [Test]
        public void Corrupt_marker_on_a_db_without_blob_files_repairs_and_keeps_the_values()
        {
            DbConfig config = new();
            RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            DbSettings settings = GetRocksDbSettings(DbPath, "Blocks");
            byte[] key = [1, 2, 3];
            byte[] value = new byte[4096];
            value.AsSpan().Fill(0xA5);
            using (DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, settings, config, configFactory, LimboLogs.Instance))
            {
                db.PutSpan(key, value, WriteFlags.None);
                db.Flush();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.GetFiles(DbPath, "*.sst", SearchOption.AllDirectories), Is.Not.Empty, "the value has to live in a table file");
                Assert.That(Directory.GetFiles(DbPath, "*.blob", SearchOption.AllDirectories), Is.Empty);
            }

            string corruptMarker = Path.Join(DbOnTheRocks.GetFullDbPath(DbPath, DbPath), "corrupt.marker");
            File.WriteAllText(corruptMarker, "Corruption: block checksum mismatch");

            bool didShutDown = false;
            using DbOnTheRocks repaired = (DbOnTheRocks)new TestRocksDbFactory(configFactory, config, LimboLogs.Instance, DbPath, new RealFileSystem())
            {
                OnFatalShutdown = () => didShutDown = true
            }.CreateDb(settings);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(didShutDown, Is.False);
                Assert.That(repaired.WasRepairedOnOpen, Is.True);
                Assert.That(File.Exists(corruptMarker), Is.False);
                Assert.That(GetValue(repaired, key), Is.EqualTo(value));
            }
        }

        [TestCase(typeof(FileNotFoundException))]
        [TestCase(typeof(UnauthorizedAccessException))]
        public void Corrupt_marker_on_a_db_with_blob_files_refuses_repair_when_the_marker_cannot_be_read(Type readError)
        {
            IFile file = Substitute.For<IFile>();
            IDirectory directory = Substitute.For<IDirectory>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            fileSystem.File.Returns(file);
            fileSystem.Directory.Returns(directory);

            string fullPath = DbOnTheRocks.GetFullDbPath(DbPath, DbPath);
            string corruptMarker = Path.Join(fullPath, "corrupt.marker");
            file.Exists(corruptMarker).Returns(true);
            file.ReadAllText(corruptMarker).Returns(_ => throw (Exception)Activator.CreateInstance(readError)!);
            directory.EnumerateFiles(fullPath, "*.blob").Returns([Path.Join(fullPath, "000011.blob")]);

            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsError.Returns(true);

            bool didRepair = false;
            bool didShutDown = false;
            TestRocksDbFactory factory = new(_rocksdbConfigFactory, new DbConfig(), new OneLoggerLogManager(new ILogger(logger)), DbPath, fileSystem)
            {
                OnRepair = () => didRepair = true,
                OnFatalShutdown = () => didShutDown = true
            };

            Assert.That(() => factory.CreateDb(GetRocksDbSettings(DbPath, "Blocks")), Throws.TypeOf<IOException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(didRepair, Is.False);
                Assert.That(didShutDown, Is.True);
                logger.Received(1).Error(Arg.Is<string>(message => message.Contains("--force-resync") && message.Contains(corruptMarker)), Arg.Any<Exception?>());
                file.DidNotReceive().Delete(corruptMarker);
            }
        }

        [Test]
        public void Corrupted_exception_on_a_db_with_blob_files_advises_restore_or_resync_instead_of_restart()
        {
            IFile file = Substitute.For<IFile>();
            IDirectory directory = Substitute.For<IDirectory>();
            IFileSystem fileSystem = Substitute.For<IFileSystem>();
            fileSystem.File.Returns(file);
            fileSystem.Directory.Returns(directory);
            directory.EnumerateFiles(Arg.Any<string>(), "*.blob").Returns(["000011.blob"]);

            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsWarn.Returns(true);
            logger.IsError.Returns(true);

            bool didShutDown = false;
            TestRocksDbFactory factory = new(_rocksdbConfigFactory, new DbConfig(), new OneLoggerLogManager(new ILogger(logger)), "test", fileSystem)
            {
                OpenExceptionMessage = "Corruption: test corruption",
                OnFatalShutdown = () => didShutDown = true
            };

            Assert.That(() => factory.CreateDb(GetRocksDbSettings("test", "test")), Throws.TypeOf<RocksDbException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(didShutDown, Is.True);
                file.Received().WriteAllText(Arg.Any<string>(), "Corruption: test corruption");
                logger.Received(1).Warn(Arg.Is<string>(message => message.Contains("--force-resync")));
                logger.DidNotReceive().Warn(Arg.Is<string>(message => message.Contains("attempt repair")));
                logger.DidNotReceive().Error(Arg.Is<string>(message => message.Contains("Please restart")), Arg.Any<Exception?>());
            }
        }

        [Test]
        public void TestExtractOptions()
        {
            string options = "compression=kSnappyCompression;optimize_filters_for_hits=true;optimize_filters_for_hits=false;memtable_whole_key_filtering=true;memtable_prefix_bloom_size_ratio=0.02;advise_random_on_open=true;block_based_table_factory.block_size=16000;block_based_table_factory.pin_l0_filter_and_index_blocks_in_cache=true;block_based_table_factory.cache_index_and_filter_blocks_with_high_priority=true;block_based_table_factory.format_version=5;block_based_table_factory.index_type=kTwoLevelIndexSearch;block_based_table_factory.partition_filters=true;block_based_table_factory.metadata_block_size=4096;";
            IDictionary<string, string> parsedOptions = DbOnTheRocks.ExtractOptions(options);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsedOptions["compression"], Is.EqualTo("kSnappyCompression"));
                Assert.That(parsedOptions["block_based_table_factory.metadata_block_size"], Is.EqualTo("4096"));
                Assert.That(parsedOptions["optimize_filters_for_hits"], Is.EqualTo("false"));
                Assert.That(parsedOptions["memtable_whole_key_filtering"], Is.EqualTo("true"));
            }
        }

        [Test]
        public void TestNormalizeRocksDbOptions_RemovesDuplicateOptimizeFiltersForHits()
        {
            string options = "optimize_filters_for_hits=true;compression=kSnappyCompression;optimize_filters_for_hits=false;";
            string normalized = RocksDbFactory.NormalizeRocksDbOptions(options);

            Assert.That(normalized, Is.EqualTo("compression=kSnappyCompression;optimize_filters_for_hits=false;"));
        }

        [Test]
        public void TestNormalizeRocksDbOptions_HandlesEmptyString()
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(RocksDbFactory.NormalizeRocksDbOptions(""), Is.EqualTo(""));
                Assert.That(RocksDbFactory.NormalizeRocksDbOptions(null!), Is.EqualTo(""));
            }
        }

        [Test]
        public void TestNormalizeRocksDbOptions_PreservesStringWithoutDuplicates()
        {
            string options = "compression=kSnappyCompression;block_size=16000;optimize_filters_for_hits=true;";
            string normalized = RocksDbFactory.NormalizeRocksDbOptions(options);

            Assert.That(normalized, Is.EqualTo(options));
        }

        [Test]
        public void TestNormalizeRocksDbOptions_HandlesMultipleDuplicates()
        {
            string options = "optimize_filters_for_hits=true;foo=bar;optimize_filters_for_hits=false;baz=qux;optimize_filters_for_hits=true;";
            string normalized = RocksDbFactory.NormalizeRocksDbOptions(options);

            Assert.That(normalized, Is.EqualTo("foo=bar;baz=qux;optimize_filters_for_hits=true;"));
        }

        [Test]
        public void RemoveRange_RemovesTheRangeAndNothingTouchingIt()
        {
            IDbConfig config = new DbConfig();
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            for (byte i = 0; i < 10; i++)
            {
                db.PutSpan([i], [i], WriteFlags.None);
            }

            db.RemoveRange([3], [7]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetValue(db, [2]), Is.EqualTo(new byte[] { 2 }), "the key below the lower bound must survive");
                Assert.That(GetValue(db, [3]), Is.Null, "the lower bound is inclusive");
                Assert.That(GetValue(db, [6]), Is.Null);
                Assert.That(GetValue(db, [7]), Is.EqualTo(new byte[] { 7 }),
                    "the upper bound is EXCLUSIVE - this is the block a pruning node still promises to serve");
                Assert.That(GetValue(db, [8]), Is.EqualTo(new byte[] { 8 }));
            }
        }

        [Test]
        public void RemoveRange_OnAnEmptyRange_RemovesNothing()
        {
            IDbConfig config = new DbConfig();
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            db.PutSpan([5], [5], WriteFlags.None);
            db.RemoveRange([5], [5]);

            Assert.That(GetValue(db, [5]), Is.EqualTo(new byte[] { 5 }),
                "first == last is an empty half-open range and must be a no-op, not a one-key delete");
        }

        [Test]
        public void RemoveRange_SurvivesReopen()
        {
            IDbConfig config = new DbConfig();
            using (DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance))
            {
                for (byte i = 0; i < 6; i++)
                {
                    db.PutSpan([i], [i], WriteFlags.None);
                }

                db.RemoveRange([1], [4]);
            }

            using DbOnTheRocks reopened = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetValue(reopened, [0]), Is.EqualTo(new byte[] { 0 }));
                Assert.That(GetValue(reopened, [1]), Is.Null, "the tombstone has to reach the WAL, or a restart resurrects a range the node already stopped announcing");
                Assert.That(GetValue(reopened, [3]), Is.Null);
                Assert.That(GetValue(reopened, [4]), Is.EqualTo(new byte[] { 4 }));
            }
        }

        [Test]
        public void RemoveRange_HidesTheRangeFromCeilingSeeks([Values] bool flushRows, [Values] bool flushRemoval, [Values] bool seekBeforeRemoval)
        {
            // Auto-compaction off, as a removal that is never compacted with the rows it covers must hide them too.
            IDbConfig config = new DbConfig { AdditionalRocksDbOptions = "disable_auto_compactions=true;" };
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            db.PutSpan([5], [5], WriteFlags.None);
            if (flushRows) db.Flush();
            if (seekBeforeRemoval) Assert.That(TryGetCeiling(out byte before) ? before : -1, Is.EqualTo(5));
            db.RemoveRange([0], [7]);
            if (flushRemoval) db.Flush();
            db.PutSpan([8], [8], WriteFlags.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetValue(db, [5]), Is.Null);
                Assert.That(TryGetCeiling(out byte after) ? after : -1, Is.EqualTo(8), "the seek must skip the removed key");
            }

            bool TryGetCeiling(out byte found)
            {
                Span<byte> key = stackalloc byte[1];
                Span<byte> value = stackalloc byte[1];
                bool any = ((ISortedKeyValueStore)db).TryGetCeiling([4], [9], key, out _, value, out _);
                found = key[0];
                return any;
            }
        }

        [Test]
        public void RemoveRange_OnBlockNumberPrefixedKeys_TakesEveryHashAtEveryHeightInRange()
        {
            IDbConfig config = new DbConfig();
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            for (ulong number = 1; number <= 5; number++)
            {
                foreach (byte tag in new byte[] { 0xAA, 0xBB })
                {
                    db.PutSpan(BlockKey(number, tag), [tag], WriteFlags.None);
                }
            }

            db.RemoveRange(BlockKey(2, 0x00), BlockKey(4, 0x00));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetValue(db, BlockKey(1, 0xAA)), Is.Not.Null);
                Assert.That(GetValue(db, BlockKey(2, 0xAA)), Is.Null);
                Assert.That(GetValue(db, BlockKey(2, 0xBB)), Is.Null, "both hashes at a covered height must go, orphans included");
                Assert.That(GetValue(db, BlockKey(3, 0xBB)), Is.Null);
                Assert.That(GetValue(db, BlockKey(4, 0xAA)), Is.Not.Null, "the first retained height must be untouched");
                Assert.That(GetValue(db, BlockKey(5, 0xBB)), Is.Not.Null);
            }
        }

        [Test]
        public void ReclaimRange_GivesBackTheDiskTheRemovedRangeStillHolds()
        {
            // Auto-compaction off so each flush stays its own file, as a real block-numbered bottom level is.
            IDbConfig config = new DbConfig { AdditionalRocksDbOptions = "disable_auto_compactions=true;" };
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            byte[] value = new byte[4096];
            for (ulong number = 1; number <= 8; number++)
            {
                for (byte tag = 0; tag < 32; tag++)
                {
                    db.PutSpan(BlockKey(number, tag), value, WriteFlags.None);
                }

                db.Flush();
            }

            long before = SstBytes(DbPath);
            Assert.That(before, Is.GreaterThan(0), "the data has to be in SST files for there to be anything to give back");

            db.RemoveRange(BlockKey(1, 0x00), BlockKey(5, 0x00));
            long afterRemove = SstBytes(DbPath);

            db.ReclaimRange(BlockKey(1, 0x00), BlockKey(5, 0x00));
            long afterReclaim = SstBytes(DbPath);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterRemove, Is.GreaterThanOrEqualTo(before),
                    "a range tombstone is a write: on its own it frees nothing, which is the whole reason this method exists");
                Assert.That(afterReclaim, Is.LessThan(before * 2 / 3),
                    "half the heights were reclaimed, so the disk has to come back now rather than whenever compaction next happens to run");
                Assert.That(GetValue(db, BlockKey(5, 0x00)), Is.Not.Null,
                    "the first retained height must survive: the upper bound is exclusive for the unlink too");
                Assert.That(GetValue(db, BlockKey(8, 31)), Is.Not.Null);
                Assert.That(GetValue(db, BlockKey(1, 0x00)), Is.Null);
            }
        }

        [Test]
        public void CompactRange_DropsReplacedValuesOfTheRangeUnlessInterrupted([Values] bool interrupted)
        {
            IDbConfig config = new DbConfig { AdditionalRocksDbOptions = "disable_auto_compactions=true;compression=kNoCompression;target_file_size_base=65536;" };
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            WriteAll(0x01);
            db.Compact();
            long before = SstBytes(DbPath);
            WriteAll(0x02);

            if (interrupted) db.InterruptCompactions();
            db.CompactRange(BlockKey(33, 0x00), BlockKey(65, 0x00));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(SstBytes(DbPath), interrupted ? Is.GreaterThan(before * 7 / 4) : Is.LessThan(before * 7 / 4));
                Assert.That(GetValue(db, BlockKey(1, 0xAA))?[0], Is.EqualTo(0x02));
                Assert.That(GetValue(db, BlockKey(64, 0xAA))?[0], Is.EqualTo(0x02));
            }

            void WriteAll(byte fill)
            {
                byte[] value = new byte[16384];
                value.AsSpan().Fill(fill);
                for (ulong number = 1; number <= 64; number++) db.PutSpan(BlockKey(number, 0xAA), value, WriteFlags.None);
                db.Flush();
            }
        }

        [Test]
        public void ReclaimRange_WithAnExclusiveBoundEndingInZero_StillGivesTheDiskBack()
        {
            // The bound is lowered before the inclusive native call, and lowering it by truncating trailing zeroes
            // rather than borrowing through them drops it below every key sharing the removed bytes. At a bound of
            // 512 that is all 256 heights below it - a pass that publishes a boundary and returns nothing.
            IDbConfig config = new DbConfig { AdditionalRocksDbOptions = "disable_auto_compactions=true;" };
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            byte[] value = new byte[4096];
            for (ulong number = 256; number < 512; number++)
            {
                db.PutSpan(BlockKey(number, 0xAA), value, WriteFlags.None);
                db.Flush();
            }

            long before = SstBytes(DbPath);
            Assert.That(before, Is.GreaterThan(0), "the data has to be in SST files for there to be anything to give back");

            db.RemoveRange(BlockKey(256, 0x00), BlockKey(512, 0x00));
            db.ReclaimRange(BlockKey(256, 0x00), BlockKey(512, 0x00));

            Assert.That(SstBytes(DbPath), Is.LessThan(before / 4),
                "every height covered sits below a bound ending in a zero byte, so truncating instead of borrowing keeps all of them");
        }

        [Test]
        public void ReclaimRange_LeavesAKeySittingOnTheExclusiveBound()
        {
            // The native call's include_end would reach a file whose largest key is the exclusive bound itself, so
            // this pins the half-open contract for an arbitrary key rather than for the block-numbered callers, whose
            // exclusive bound happens to be unreachable.
            // Small target files and an explicit compaction so the two keys land in separate files. One flush puts
            // both in the same SST, and a file straddling the bound is never entirely inside the range - the test
            // would then pass without exercising the bound at all.
            IDbConfig config = new DbConfig { AdditionalRocksDbOptions = "target_file_size_base=1024;" };
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, _rocksdbConfigFactory, LimboLogs.Instance);

            byte[] value = new byte[4096];
            byte[] bound = [0x02];
            db.PutSpan([0x01], value, WriteFlags.None);
            db.PutSpan(bound, value, WriteFlags.None);
            db.Flush();
            db.Compact();

            db.RemoveRange([0x01], bound);
            db.ReclaimRange([0x01], bound);

            Assert.That(GetValue(db, bound), Is.Not.Null,
                "the exclusive bound is not in the range, so neither the tombstone nor the unlink may take it");
        }

        [Test]
        public void CompactReclaimingBlobFiles_RetiresBlobFilesAPinnedKeyKeptAlive_WithoutInliningTheRetainedValuesIntoSst()
        {
            // Blob mode with tiny thresholds, auto-compaction off so a ranged reclaim cannot free what a forced
            // bottommost compaction with blob GC must. The factory must be built over the SAME config, or the
            // options never reach the database and the test silently runs without blob files.
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = "enable_blob_files=true;min_blob_size=256;blob_file_size=262144;blob_compression_type=kNoCompression;disable_auto_compactions=true;"
            };
            RocksDbConfigFactory factory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, factory, LimboLogs.Instance);

            const int heights = 500;
            const int retained = 50; // the pinned bottom region; height 1 references the oldest blob file
            SeedBlobValues(db, heights);

            long sstBefore = SstBytes(DbPath);
            long blobBefore = BlobBytes(DbPath);

            db.RemoveRange(BlockKey((ulong)retained, 0x00), BlockKey(heights, 0x00));
            db.ReclaimRange(BlockKey((ulong)retained, 0x00), BlockKey(heights, 0x00));
            long blobAfterReclaim = BlobBytes(DbPath);

            bool compacted = db.CompactReclaimingBlobFiles();
            long sstAfter = SstBytes(DbPath);
            long blobAfter = BlobBytes(DbPath);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(blobAfterReclaim, Is.GreaterThan(blobBefore / 2),
                    "a ranged reclaim cannot retire the newer blob files while a surviving key still references the oldest one");
                Assert.That(sstAfter + blobAfter, Is.LessThan((sstBefore + blobBefore) / 2),
                    "the one-shot blob-GC compaction must give the disk back now that only the pinned region survives");
                // The retained values must be relocated into fresh blob files, never inlined into SST.
                Assert.That(blobAfter, Is.GreaterThan(sstAfter),
                    "the retained values stay in blob files - inlining them into SST would bloat SST by the whole retained dataset");
                Assert.That(sstAfter, Is.LessThan(blobBefore / 2),
                    "SST must not balloon with the retained values the blob GC relocated");
                Assert.That(GetValue(db, BlockKey(1, 0x00)), Is.Not.Null, "the pinned bottom key must still read back");
                Assert.That(GetValue(db, BlockKey(heights / 2, 0x00)), Is.Null, "a removed key must be gone");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_RestoresConfiguredBlobAndCompactionOptions_NotTheStandardTuneDefaults(
            [Values("kNoCompression", "kZSTD")] string compression)
        {
            // A blocks database that runs with blob files and auto-compaction disabled: the one-shot must put both
            // back exactly as configured, not reset them to the standard tune defaults.
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = $"enable_blob_files=true;min_blob_size=256;blob_file_size=262144;blob_compression_type={compression};disable_auto_compactions=true;"
            };
            using RocksDbInstance instance = OpenBlocksInstance(config, out IRocksDbConfig tableConfig);
            using OptionsCapturingDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance);

            const int heights = 100;
            byte[] value = SeedBlobValues(db, heights);

            bool compacted = db.CompactReclaimingBlobFiles();

            // A large value written and flushed after the restore must still land in a blob file: that only happens
            // while enable_blob_files is the configured true, not the standard default false.
            long blobBeforeWrite = BlobBytes(DbPath);
            db.PutSpan(BlockKey(heights + 1, 0x00), value, WriteFlags.None);
            db.Flush();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(BlobBytes(DbPath), Is.GreaterThan(blobBeforeWrite),
                    "a post-restore write must still produce blob files - resetting enable_blob_files to the standard default would send it to SST");
                Assert.That(db.AppliedOptions, Is.Not.Empty, "the compaction must have applied and then restored options");
                Assert.That(db.AppliedOptions[0]["blob_compression_type"], Is.EqualTo(compression == "kNoCompression" ? "kSnappyCompression" : compression));
                Assert.That(db.AppliedOptions[^1]["blob_compression_type"], Is.EqualTo(compression));
                Assert.That(db.AppliedOptions[^1].TryGetValue("enable_blob_files", out string? restoredBlobFiles) ? restoredBlobFiles : null, Is.EqualTo("true"),
                    "the restore must put enable_blob_files back to the configured value");
                Assert.That(db.AppliedOptions.Any(static options => options.TryGetValue("disable_auto_compactions", out string? flag) && flag == "false"), Is.False,
                    "the restore must not re-enable auto-compaction the node disabled - the standard tune defaults would");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_RestoresRuntimeTunedBlobFiles_WhenConfigurationDoesNotEnableThem()
        {
            // A blocks database whose configuration does not enable blob files: they are on only because the sync
            // tuner's runtime Tune(EnableBlobFiles) turned them on. The one-shot must restore that live value, not
            // the configured/default false: otherwise _currentTune stays EnableBlobFiles while the options say
            // false, and the next Tune(EnableBlobFiles) short-circuits on its no-op guard and never turns blob
            // files back on. Auto-compaction is pinned off (not a blob option) so the before/after blob sizes are
            // the write's own, not a background compaction consolidating files between the measurements.
            DbConfig config = new() { AdditionalRocksDbOptions = "disable_auto_compactions=true;" };
            using RocksDbInstance instance = OpenBlocksInstance(config, out IRocksDbConfig tableConfig);
            using OptionsCapturingDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance);

            db.Tune(ITunableDb.TuneType.EnableBlobFiles);

            const int heights = 100;
            byte[] value = SeedBlobValues(db, heights);

            bool compacted = db.CompactReclaimingBlobFiles();

            // Re-apply the tune exactly as the sync tuner does when the bodies feed goes Active again. The guard
            // makes it a no-op because _currentTune is still EnableBlobFiles, so blob files stay on only if the
            // one-shot restored the live true rather than the configured false.
            db.Tune(ITunableDb.TuneType.EnableBlobFiles);

            long blobBeforeWrite = BlobBytes(DbPath);
            db.PutSpan(BlockKey(heights + 1, 0x00), value, WriteFlags.None);
            db.Flush();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(db.AppliedOptions[^1].TryGetValue("enable_blob_files", out string? restoredBlobFiles) ? restoredBlobFiles : null, Is.EqualTo("true"),
                    "the restore must put back the runtime-tuned enable_blob_files, not the configured/default false");
                Assert.That(BlobBytes(DbPath), Is.GreaterThan(blobBeforeWrite),
                    "a post-restore write must still produce blob files - a config-only restore would send it to SST and leave the tune desynced");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_RestoresBlobFilesOff_WhenARuntimeTuneDisabledThemDespiteConfiguredEnable()
        {
            // The inverse of the runtime-tuned case: configuration enables blob files, but the sync tuner's
            // Tune(Default) (bodies feed Finished) has since forced them off, so the live value is false while
            // configuration still says true. The restore must reproduce the live false, not re-infer the configured
            // true: re-enabling blob writing contradicts the live options, and because _currentTune stays Default a
            // later Tune(Default) short-circuits on its no-op guard and never corrects it.
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = "enable_blob_files=true;min_blob_size=256;blob_file_size=262144;blob_compression_type=kNoCompression;disable_auto_compactions=true;"
            };
            using RocksDbInstance instance = OpenBlocksInstance(config, out IRocksDbConfig tableConfig);
            using OptionsCapturingDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance);

            SeedBlobValues(db, 100);

            db.Tune(ITunableDb.TuneType.EnableBlobFiles);
            db.Tune(ITunableDb.TuneType.Default);

            bool compacted = db.CompactReclaimingBlobFiles();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(db.AppliedOptions, Is.Not.Empty, "the compaction must have applied and then restored options");
                Assert.That(db.AppliedOptions[^1].TryGetValue("enable_blob_files", out string? restoredBlobFiles) ? restoredBlobFiles : null, Is.EqualTo("false"),
                    "the restore must reproduce the live post-Tune(Default) false, not re-enable the configured true");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_RestoresTheTuneThatLandedDuringCompaction_NotThePreCompactionOptions([Values] bool disableAutoCompactions)
        {
            // The concurrency case: the sync tuner's Tune(Default) (bodies feed Finished) lands while the forced
            // compaction is running - the window the lock is deliberately not held. The live database must not have
            // blob files flipped off under the running reclaim pass (the Tune is deferred), while the restore must
            // still re-derive from the effective options that Tune left, turning blob files off afterwards, rather
            // than blindly re-applying the pre-compaction snapshot that still had them on. Blob files start on via a
            // runtime tune, exactly as the tuner turns them on while bodies sync.
            DbConfig config = new() { AdditionalRocksDbOptions = $"disable_auto_compactions={disableAutoCompactions.ToString().ToLowerInvariant()};" };
            using RocksDbInstance instance = OpenBlocksInstance(config, out IRocksDbConfig tableConfig);
            using TuneDuringCompactionDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance, ITunableDb.TuneType.Default);

            db.Tune(ITunableDb.TuneType.EnableBlobFiles);

            SeedBlobValues(db, 100);

            bool compacted = db.CompactReclaimingBlobFiles();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(db.TuneInjected, Is.True, "the test must have injected the mid-compaction Tune for the assertion to mean anything");
                Assert.That(db.LiveForceThresholdWhenTuneInjected, Is.EqualTo("1.0"),
                    "the explicit rewrite must not schedule competing background blob GC compactions");
                Assert.That(db.LiveBlobFilesWhenTuneInjected, Is.EqualTo("true"),
                    "the mid-compaction Tune(Default) must be deferred: the live database must still have blob files on while the reclaim pass runs, not flipped off under it");
                Assert.That(db.AppliedOptions, Is.Not.Empty, "the compaction must have applied and then restored options");
                Assert.That(db.AppliedOptions[^1].TryGetValue("enable_blob_files", out string? restoredBlobFiles) ? restoredBlobFiles : null, Is.EqualTo("false"),
                    "the restore must honor the Tune(Default) that landed during the compaction, not re-apply the pre-compaction blob-files-on snapshot");
                Assert.That(db.LatestLiveBlobFiles(), Is.EqualTo("false"),
                    "after the restore the live database must end with blob files off, matching the Tune(Default) that landed during the compaction");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_RestoresSteadyState_WhenApplyingTheBlobGarbageCollectionOptionsFails()
        {
            // RocksDB can take the options and still fail the call (it could not persist its OPTIONS file). That
            // happens in the prologue, before the try that guards the compaction, so nothing but the prologue's own
            // handling can switch blob GC back off and keep the tracked options at the steady state. A later run
            // proves the tracked options too: a poisoned map would have it restore the GC values as steady state.
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = "enable_blob_files=true;min_blob_size=256;blob_file_size=262144;disable_auto_compactions=true;"
            };
            using RocksDbInstance instance = OpenBlocksInstance(config, out IRocksDbConfig tableConfig);
            using FailingBlobGcApplyDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance);

            SeedBlobValues(db, 100);

            Assert.That(db.CompactReclaimingBlobFiles, Throws.InstanceOf<RocksDbException>());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.LatestLiveOption("enable_blob_garbage_collection"), Is.EqualTo("false"),
                    "a failed prologue must not leave blob garbage collection on in the live database");
                Assert.That(db.LatestLiveOption("blob_garbage_collection_force_threshold"), Is.EqualTo("1.0"));
            }

            bool compacted = db.CompactReclaimingBlobFiles();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(db.LatestLiveOption("enable_blob_garbage_collection"), Is.EqualTo("false"),
                    "the later run must restore the steady state, not the GC values a failed prologue left in the tracked options");
                Assert.That(db.LatestLiveBlobFiles(), Is.EqualTo("true"));
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_ReclaimsPartiallyReferencedBlobFiles_ThatAPlainCompactionCannot([Values] bool disableAutoCompactions)
        {
            // The sliced-history shape a realistic retention prune leaves behind: scattered survivors across the
            // whole range, so (nearly) every blob file still holds a live key and none is fully unreferenced. A
            // plain forced-bottommost compaction runs with blob garbage collection off, so it rewrites the SST
            // pointers but cannot retire a blob file any survivor still pins - it gives next to nothing back.
            // CompactReclaimingBlobFiles relocates the survivors into fresh blob files and drops the stale ones,
            // reclaiming the great majority. A contiguous prune would not show this: its pruned blob files become
            // fully unreferenced, so a plain compaction reclaims them too.
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = $"enable_blob_files=true;min_blob_size=256;blob_file_size=262144;blob_compression_type=kNoCompression;disable_auto_compactions={disableAutoCompactions.ToString().ToLowerInvariant()};"
            };
            RocksDbConfigFactory factory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);

            string plainPath = Path.Combine(DbPath, "plain");
            string blobGcPath = Path.Combine(DbPath, "blobgc");
            using DbOnTheRocks plain = TestRocksDbFactory.OpenDb(plainPath, GetRocksDbSettings(plainPath, "Blocks"), config, factory, LimboLogs.Instance);
            using DbOnTheRocks blobGc = TestRocksDbFactory.OpenDb(blobGcPath, GetRocksDbSettings(blobGcPath, "Blocks"), config, factory, LimboLogs.Instance);

            const int heights = 500;
            const int retainEvery = 50; // 1-in-50 scattered survivors, so every ~64-height blob file keeps a live key
            byte[] value = new byte[4096];
            Random.Shared.NextBytes(value);
            long plainBefore = SeedSlicedRetention(plain, plainPath, heights, retainEvery, value);
            long blobGcBefore = SeedSlicedRetention(blobGc, blobGcPath, heights, retainEvery, value);

            plain.CompactOpenRange(cf: null, forceBottommost: true);
            long plainAfter = SstBytes(plainPath) + BlobBytes(plainPath);

            bool compacted = blobGc.CompactReclaimingBlobFiles();
            long blobGcAfter = SstBytes(blobGcPath) + BlobBytes(blobGcPath);

            double plainReclaimed = 1.0 - (double)plainAfter / plainBefore;
            double blobGcReclaimed = 1.0 - (double)blobGcAfter / blobGcBefore;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(plainBefore, Is.EqualTo(blobGcBefore), "the two databases must be seeded identically for the comparison to be fair");
                Assert.That(plainReclaimed, Is.LessThan(0.15),
                    "a plain forced-bottommost compaction cannot retire a blob file a scattered survivor still pins, so it gives almost nothing back");
                Assert.That(blobGcReclaimed, Is.GreaterThanOrEqualTo(0.80),
                    "blob garbage collection relocates the scattered survivors into fresh blob files and retires the stale ones, reclaiming the great majority");
                for (ulong number = 1; number <= heights; number++)
                {
                    bool survivor = number == 1 || number % retainEvery == 0;
                    Assert.That(GetValue(blobGc, BlockKey(number, 0x00)), survivor ? Is.Not.Null : Is.Null,
                        $"height {number} must {(survivor ? "survive" : "be pruned")} after the blob-GC compaction");
                }
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_CompressesRetainedValues_WhenTheNodeNeverTunedBlobCompression()
        {
            // The restart that enables blob files never runs Tune(EnableBlobFiles), so the live blob compression is
            // RocksDB's default (none). The rewrite must still compress what it retains, or the retained bodies
            // grow on disk. Compressible values are required: random ones cannot expose a missing codec.
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = "enable_blob_files=true;min_blob_size=256;blob_file_size=262144;disable_auto_compactions=true;"
            };
            RocksDbConfigFactory factory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);

            const int heights = 500;
            const int retainEvery = 50;
            byte[] compressibleValue = new byte[4096];
            long sizeBefore;
            using (DbOnTheRocks seeding = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, factory, LimboLogs.Instance))
            {
                sizeBefore = SeedSlicedRetention(seeding, DbPath, heights, retainEvery, compressibleValue);
            }

            using DbOnTheRocks db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, factory, LimboLogs.Instance);
            bool compacted = db.CompactReclaimingBlobFiles();
            long sizeAfter = SstBytes(DbPath) + BlobBytes(DbPath);
            long retainedRawBytes = (heights / retainEvery + 1) * (long)compressibleValue.Length;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(compacted, Is.True);
                Assert.That(sizeAfter, Is.LessThan(sizeBefore));
                Assert.That(sizeAfter, Is.LessThan(retainedRawBytes / 2),
                    "the retained values must be rewritten compressed, not at their raw size");
                Assert.That(GetValue(db, BlockKey(1, 0x00)), Is.Not.Null, "the pinned bottom key must still read back");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_DoesNotReportCompletionAfterNativeFailure()
        {
            DbConfig config = new()
            {
                AdditionalRocksDbOptions = "enable_blob_files=true;min_blob_size=256;blob_file_size=262144;disable_auto_compactions=true;"
            };
            using (RocksDbInstance instance = OpenBlocksInstance(config, out IRocksDbConfig tableConfig))
            using (OptionsCapturingDbOnTheRocks seeding = new(instance, tableConfig, LimboLogs.Instance))
            {
                SeedBlobValues(seeding, 100);
            }

            string blob = Directory.EnumerateFiles(DbPath, "*.blob", SearchOption.AllDirectories).First();
            File.WriteAllBytes(blob, new byte[new FileInfo(blob).Length]);

            using RocksDbInstance reopened = OpenBlocksInstance(config, out IRocksDbConfig reopenedConfig);
            using OptionsCapturingDbOnTheRocks db = new(reopened, reopenedConfig, LimboLogs.Instance);
            Assert.That(db.GatherProperty("rocksdb.background-errors"), Is.EqualTo("0"));

            bool completed = db.CompactReclaimingBlobFiles();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed, Is.False);
                Assert.That(ulong.Parse(db.GatherProperty("rocksdb.background-errors")!), Is.GreaterThan(0));
                Assert.That(db.LatestLiveOption("enable_blob_garbage_collection"), Is.EqualTo("false"));
            }

            db.AppliedOptions.Clear();
            bool retried = db.CompactReclaimingBlobFiles();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retried, Is.False);
                Assert.That(db.AppliedOptions, Is.Empty, "an existing background error must prevent another rewrite");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_ReportsCompletionOnlyWhenTheRewriteWasNotInterrupted([Values] bool duringRewrite)
        {
            using RocksDbInstance instance = OpenBlocksInstance(new DbConfig(), out IRocksDbConfig tableConfig);
            using TuneDuringCompactionDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance, ITunableDb.TuneType.Default,
                interrupt: duringRewrite, interruptAfterRewrite: !duringRewrite);
            db.Tune(ITunableDb.TuneType.EnableBlobFiles);
            SeedBlobValues(db, 100);

            bool completed = db.CompactReclaimingBlobFiles();
            bool retried = db.CompactReclaimingBlobFiles();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed, Is.EqualTo(!duringRewrite), "a shutdown after the rewrite finished must not make the next start repeat it");
                Assert.That(retried, Is.False);
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_RunsOneRewriteAtATime()
        {
            using RocksDbInstance instance = OpenBlocksInstance(new DbConfig(), out IRocksDbConfig tableConfig);
            using SecondRewriteDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance);
            db.Tune(ITunableDb.TuneType.EnableBlobFiles);
            SeedBlobValues(db, 100);

            bool completed = db.CompactReclaimingBlobFiles();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed, Is.True);
                Assert.That(db.SecondRewrite!.Result, Is.True);
                Assert.That(db.Overlapped, Is.False, "the first rewrite to end would restore the options under the other one");
            }
        }

        [Test]
        public void CompactReclaimingBlobFiles_WithholdsAnyBlobOptionUntilTheRewriteEnds()
        {
            using RocksDbInstance instance = OpenBlocksInstance(new DbConfig(), out IRocksDbConfig tableConfig);
            using TuneDuringCompactionDbOnTheRocks db = new(instance, tableConfig, LimboLogs.Instance, ITunableDb.TuneType.EnableBlobFiles,
                optionToInject: new("min_blob_size", "8192"));
            db.Tune(ITunableDb.TuneType.EnableBlobFiles);
            SeedBlobValues(db, 100);

            bool completed = db.CompactReclaimingBlobFiles();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(completed, Is.True);
                Assert.That(db.LiveInjectedOptionWhenTuneInjected, Is.Null, "a blob option must not go live under the running rewrite");
                Assert.That(db.LatestLiveOption("min_blob_size"), Is.EqualTo("8192"), "the withheld blob option must go live with the restore");
            }
        }

        private byte[] SeedBlobValues(DbOnTheRocks db, int heights)
        {
            byte[] value = new byte[4096];
            Random.Shared.NextBytes(value);
            for (ulong number = 1; number <= (ulong)heights; number++) db.PutSpan(BlockKey(number, 0x00), value, WriteFlags.None);
            db.Flush();
            Assert.That(BlobBytes(DbPath), Is.GreaterThan(0), "blob mode must be engaged before compaction");
            return value;
        }

        // Seeds block-ordered blob-sized values, then prunes everything except a scattered 1-in-retainEvery
        // survivor (plus height 1) as a sliced-history retention prune does, leaving partially-referenced blob
        // files. Returns the on-disk size just before compaction, which is the denominator for the reclaim ratio.
        private static long SeedSlicedRetention(DbOnTheRocks db, string dbPath, int heights, int retainEvery, byte[] value)
        {
            for (ulong number = 1; number <= (ulong)heights; number++) db.PutSpan(BlockKey(number, 0x00), value, WriteFlags.None);
            db.Flush();

            ulong gapStart = 2;
            for (ulong survivor = (ulong)retainEvery; survivor <= (ulong)heights; survivor += (ulong)retainEvery)
            {
                if (survivor > gapStart) db.RemoveRange(BlockKey(gapStart, 0x00), BlockKey(survivor, 0x00));
                gapStart = survivor + 1;
            }
            if ((ulong)heights >= gapStart) db.RemoveRange(BlockKey(gapStart, 0x00), BlockKey((ulong)heights + 1, 0x00));
            db.Flush();

            return SstBytes(dbPath) + BlobBytes(dbPath);
        }

        // Opens a blocks-database RocksDB instance over the given test config, for the option-capturing subclasses
        // below. The caller owns both the returned instance and the subclass it builds over it, and must dispose both;
        // the subclass holds its own lease, so disposing it before the instance closes the native database.
        private RocksDbInstance OpenBlocksInstance(DbConfig config, out IRocksDbConfig tableConfig)
        {
            RocksDbConfigFactory factory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            tableConfig = factory.GetForDatabase("Blocks", null);
            return new TestRocksDbFactory(factory, config, LimboLogs.Instance, DbPath, new RealFileSystem())
                .Open(GetRocksDbSettings(DbPath, "Blocks"), tableConfig, null);
        }

        private static int SstFileCount(string dbPath) => Directory
            .EnumerateFiles(dbPath, "*.sst", SearchOption.AllDirectories)
            .Count();

        private static long SstBytes(string dbPath) => Directory
            .EnumerateFiles(dbPath, "*.sst", SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length);

        private static long BlobBytes(string dbPath) => Directory
            .EnumerateFiles(dbPath, "*.blob", SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length);

        private static byte[] BlockKey(ulong blockNumber, byte hashTag)
        {
            byte[] key = new byte[40];
            KeyValueStoreExtensions.GetBlockNumPrefixedKey(blockNumber, new ValueHash256(), key);
            key[8] = hashTag;
            return key;
        }

        // The column-family overload, which is the one every production receipt reclaim takes.
        [Test]
        public void RemoveRange_OnAColumn_HoldsTheBoundsAndLeavesOtherColumnsAlone()
        {
            IDbConfig config = new DbConfig();
            using ColumnsDb<ReceiptsColumns> columnsDb = TestRocksDbFactory.OpenColumnsDb<ReceiptsColumns>(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config,
                _rocksdbConfigFactory);

            IDb target = columnsDb.GetColumnDb(ReceiptsColumns.Blocks);
            IDb bystander = columnsDb.GetColumnDb(ReceiptsColumns.Transactions);

            for (ulong number = 1; number <= 5; number++)
            {
                target.PutSpan(BlockKey(number, 0xAA), [(byte)number], WriteFlags.None);
                bystander.PutSpan(BlockKey(number, 0xAA), [(byte)number], WriteFlags.None);
            }

            ((IRangeRemovableKeyValueStore)target).RemoveRange(BlockKey(2, 0x00), BlockKey(4, 0x00));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(target.Get(BlockKey(1, 0xAA)), Is.Not.Null);
                Assert.That(target.Get(BlockKey(2, 0xAA)), Is.Null);
                Assert.That(target.Get(BlockKey(3, 0xAA)), Is.Null);
                Assert.That(target.Get(BlockKey(4, 0xAA)), Is.Not.Null, "the upper bound is exclusive on a column too");

                for (ulong number = 1; number <= 5; number++)
                {
                    Assert.That(bystander.Get(BlockKey(number, 0xAA)), Is.Not.Null,
                        $"height {number} of another column must be untouched - the tombstone has to be scoped to its column family");
                }
            }
        }

        // History pruning drops receipt ranges with a range tombstone, which compaction later moves into a level above
        // the receipts it covers. A tailing iterator reading such a file fails with "Range tombstones unsupported with
        // ForwardIterator", and the receipt storage reads the first key of its column when it opens, also through the
        // wrappers the read-only and RPC diagnostic modes put around the column.
        [Test]
        public void Receipt_storage_reopens_over_a_pruned_range_compacted_above_the_receipts(
            [Values(DiagnosticMode.None, DiagnosticMode.ReadOnlyDb, DiagnosticMode.RpcDb)] DiagnosticMode diagnosticMode)
        {
            IDbConfig config = new DbConfig { ReceiptsBlocksDbAdditionalRocksDbOptions = SmallBaseLevelOptions };
            RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            using ColumnsDb<ReceiptsColumns> receiptsDb = TestRocksDbFactory.OpenColumnsDb<ReceiptsColumns>(DbPath, GetRocksDbSettings(DbPath, "Receipts"), config, configFactory);
            ColumnDb blocks = (ColumnDb)receiptsDb.GetColumnDb(ReceiptsColumns.Blocks);

            TestSpecProvider specProvider = new(Byzantium.Instance);
            ReceiptsRecovery recovery = new(new EthereumEcdsa(specProvider.ChainId), specProvider);
            PersistentReceiptStorage Open(IColumnsDb<ReceiptsColumns> db) => new(db, TestTieredBlockDataStore.DatabaseOnly(db.GetColumnDb(ReceiptsColumns.Blocks)), specProvider, recovery, Substitute.For<IBlockTree>(), Substitute.For<IBlockStore>(), new ReceiptConfig(), logManager: LimboLogs.Instance);

            Block retained = Build.A.Block.WithNumber(200).WithTransactions(Build.A.Transaction.SignedAndResolved().TestObject).WithReceiptsRoot(TestItem.KeccakA).TestObject;
            Open(receiptsDb).Insert(retained, [Build.A.Receipt.WithCalculatedBloom().TestObject], ensureCanonical: false);

            byte[] receipts = new byte[16384];
            for (ulong number = 1; number <= 128; number++)
            {
                blocks.PutSpan(BlockKey(number, 0xAA), receipts, WriteFlags.None);
            }

            SettleBelowL1(blocks);
            CompactRemovedRangeIntoL1(blocks, () => blocks.DeleteBlockNumberRange(1, 33));

            TxReceipt[] read = Open(WrapForDiagnosticMode(receiptsDb, diagnosticMode)).Get(retained);
            Assert.That(read.Select(static receipt => receipt.TxHash), Is.EqualTo(retained.Transactions.Select(static tx => tx.Hash)),
                "a restart has to open the storage and serve the receipts history pruning kept");
        }

        // A resync wipe drops each flat column with a range tombstone and gives back only the files it can, so the
        // files it could not give back may lie below that tombstone once compaction moves it out of L0.
        [Test]
        public void Flat_activation_reads_the_columns_over_a_wipe_tombstone_compacted_above_their_data()
        {
            DbSettings settings = GetRocksDbSettings(DbPath, nameof(DbNames.Flat));
            ColumnsDb<FlatDbColumns> OpenFlat(string accountOptions)
            {
                IDbConfig config = new DbConfig { FlatAccountDbAdditionalRocksDbOptions = accountOptions };
                RocksDbConfigFactory configFactory = new(config, new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
                return TestRocksDbFactory.OpenColumnsDb<FlatDbColumns>(DbPath, settings, config, configFactory);
            }

            using (ColumnsDb<FlatDbColumns> filled = OpenFlat(SmallBaseLevelOptions))
            {
                ColumnDb filledAccounts = (ColumnDb)filled.GetColumnDb(FlatDbColumns.Account);
                byte[] value = new byte[16384];
                foreach (byte[] key in CreateAccountKeys()[..128])
                {
                    filledAccounts.PutSpan(key, value, WriteFlags.None);
                }

                SettleBelowL1(filledAccounts);
            }

            // Range deletions count the data they cover towards their level's size, so a tombstone covering more than
            // the base level is compacted down with that data. A base level larger than the data, as on a node whose
            // wipe left less than that behind, keeps it in L1.
            using ColumnsDb<FlatDbColumns> flatDb = OpenFlat("level0_file_num_compaction_trigger=1;");
            ColumnDb accounts = (ColumnDb)flatDb.GetColumnDb(FlatDbColumns.Account);
            CompactRemovedRangeIntoL1(accounts, () => accounts.RemoveRange([], Enumerable.Repeat((byte)0xFF, 64).ToArray()));

            MemDb patriciaState = new();
            patriciaState.Set([1], [1]);
            FlatStateActivationPolicy policy = new(new FlatDbConfig { MigrateFromPruningTrieState = true }, new TestHardwareInfo(32.GiB),
                new Lazy<IColumnsDb<FlatDbColumns>>(flatDb), new Lazy<IDb>(patriciaState), new SyncConfig(), new InitConfig { BaseDbPath = DbPath },
                new RealFileSystem(), LimboLogs.Instance, NoFlatTreeSyncSupport.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(policy.ShouldTurnOnFlatDb(), Is.True);
                Assert.That(BasePersistence.ReadMigrationCursor(flatDb.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(MigrationCursor.Start),
                    "a flat DB whose data was all removed holds no leftover data to refuse the migration over");
            }
        }

        // A base level far smaller than the data pushes it below L1, so the tombstone's own L0 file compacts into L1
        // above it, rather than into the last level, where it would be dropped with the data it covers.
        private const string SmallBaseLevelOptions = "max_bytes_for_level_base=1048576;level0_file_num_compaction_trigger=1;compression=kNoCompression;";

        private static void SettleBelowL1(ColumnDb column)
        {
            column.Flush();
            Assert.That(() => column.GatherProperty("rocksdb.num-files-at-level0") + column.GatherProperty("rocksdb.num-files-at-level1"), Is.EqualTo("00").After(10_000, 50),
                "the data has to settle below L1");
        }

        private static void CompactRemovedRangeIntoL1(ColumnDb column, Action removeRange)
        {
            removeRange();
            column.Flush();
            Assert.That(() => column.GatherProperty("rocksdb.num-files-at-level0") + column.GatherProperty("rocksdb.num-files-at-level1"), Is.EqualTo("01").After(10_000, 50),
                "the tombstone's L0 file has to be compacted into L1, above the data it covers");
        }

        /// <summary>Wraps the receipts DB as the diagnostic mode does, with an RPC node serving the same receipts.</summary>
        private static IColumnsDb<ReceiptsColumns> WrapForDiagnosticMode(IColumnsDb<ReceiptsColumns> receiptsDb, DiagnosticMode diagnosticMode)
        {
            if (diagnosticMode == DiagnosticMode.ReadOnlyDb) return new ReadOnlyColumnsDb<ReceiptsColumns>(receiptsDb, true);
            if (diagnosticMode != DiagnosticMode.RpcDb) return receiptsDb;

            const string dbName = "Receipts";
            IJsonRpcClient rpcClient = Substitute.For<IJsonRpcClient>();
            rpcClient.Post("debug_getFromDb", Arg.Any<object?[]>()).Returns(call =>
            {
                object?[] parameters = call.ArgAt<object?[]>(1);
                ReceiptsColumns column = Enum.Parse<ReceiptsColumns>(((string)parameters[0]!)[dbName.Length..]);
                return Task.FromResult<string?>(receiptsDb.GetColumnDb(column).Get(Bytes.FromHexString((string)parameters[1]!))?.ToHexString(true) ?? string.Empty);
            });
            IJsonSerializer serializer = Substitute.For<IJsonSerializer>();
            serializer.Deserialize<JsonRpcSuccessResponse>(Arg.Any<string>())
                .Returns(static call => new JsonRpcSuccessResponse { Result = call.Arg<string>() is { Length: > 0 } hex ? hex : null });
            return new ReadOnlyColumnsDb<ReceiptsColumns>(new RpcColumnsDb<ReceiptsColumns>(dbName, serializer, rpcClient, LimboLogs.Instance, receiptsDb), true);
        }

        [Test]
        public void CompactReclaimingBlobFiles_OnAColumn_IsANoOp()
        {
            using ColumnsDb<ReceiptsColumns> columnsDb = TestRocksDbFactory.OpenColumnsDb<ReceiptsColumns>(
                DbPath, GetRocksDbSettings(DbPath, "Blocks"), _dbConfig, _rocksdbConfigFactory);

            Assert.That(columnsDb.GetColumnDb(ReceiptsColumns.Blocks).CompactReclaimingBlobFiles(), Is.False);
        }

        private IContainer CreateRocksDbContainer(DbConfig config)
        {
            InitConfig initConfig = new() { BaseDbPath = DbPath };
            return new ContainerBuilder()
                .AddModule(new DbModule(initConfig, new ReceiptConfig(), new SyncConfig()))
                .AddSingleton<IDbConfig>(config)
                .AddSingleton<IInitConfig>(initConfig)
                .AddSingleton<IPruningConfig>(new PruningConfig())
                .AddSingleton<IHardwareInfo>(new TestHardwareInfo(1.GiB))
                .AddSingleton<IFileSystem>(new RealFileSystem())
                .AddSingleton<ILogManager>(LimboLogs.Instance)
                .Build();
        }

        private static byte[]? GetValue(IReadOnlyKeyValueStore db, ReadOnlySpan<byte> key) => db.Get(key);

        private static DbSettings GetRocksDbSettings(string dbPath, string dbName) => new(dbName, dbPath)
        {
        };

        private DbOnTheRocks CreateFreshDb(string dbName)
        {
            string dbPath = Path.Combine("testdb", TestContext.CurrentContext.Test.ID);
            if (Directory.Exists(dbPath)) Directory.Delete(dbPath, true);
            Directory.CreateDirectory(dbPath);
            return TestRocksDbFactory.OpenDb(dbPath, GetRocksDbSettings(dbPath, dbName), new DbConfig(), _rocksdbConfigFactory, LimboLogs.Instance);
        }

        private static string ReadOptionsFile(string dbPath)
        {
            string fullPath = DbOnTheRocks.GetFullDbPath(dbPath, dbPath);
            string? latestOptionsPath = null;
            ulong latestOptionsNumber = 0;
            // RocksDB writes a new OPTIONS file on every open, and deferred purge can retain older files.
            foreach (string optionsPath in Directory.EnumerateFiles(fullPath, "OPTIONS-*"))
            {
                string fileName = Path.GetFileName(optionsPath);
                if (!fileName.StartsWith("OPTIONS-", StringComparison.Ordinal) ||
                    !ulong.TryParse(fileName.AsSpan("OPTIONS-".Length), out ulong optionsNumber))
                {
                    continue;
                }

                if (latestOptionsPath is null || optionsNumber > latestOptionsNumber)
                {
                    latestOptionsPath = optionsPath;
                    latestOptionsNumber = optionsNumber;
                }
            }

            if (latestOptionsPath is null)
                throw new AssertionException($"No persisted RocksDB options file found in '{fullPath}'.");

            return File.ReadAllText(latestOptionsPath).Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        [Test]
        public void GetViewBetween_on_a_prefix_extractor_database_honours_a_bound_that_crosses_prefixes()
        {
            using DbOnTheRocks db = CreateFreshDb("Code");

            for (int i = 0; i < 16; i++)
            {
                byte[] key = new byte[32];
                key[0] = (byte)i;
                key[1] = (byte)i;
                db.PutSpan(key, new byte[] { (byte)i }, WriteFlags.None);
            }

            db.Flush();

            // A one-byte lower bound and a 128-byte upper bound, so the two bounds fall in different capped:8
            // prefix buckets.
            byte[] upperBound = new byte[128];
            upperBound[0] = 0x0F;
            upperBound.AsSpan(1).Fill(0xFF);

            int seen = 0;
            using (ISortedView view = ((ISortedKeyValueStore)db).GetViewBetween([0x00], upperBound))
            {
                while (view.MoveNext()) seen++;
            }

            Assert.That(seen, Is.EqualTo(16),
                "every key from 0x00 to 0x0F is inside the requested range, so a prefix-configured database must still walk all of them rather than stopping inside the lower bound's prefix bucket");
        }

        [Test]
        public void SnapshotCeiling_WhenBoundsCrossPrefixBuckets_FindsTheNextBucket([Values] bool flush, [Values] bool snapshot)
        {
            using DbOnTheRocks db = CreateFreshDb("Code");
            byte[] key = new byte[32];
            key[0] = 1;
            db.PutSpan(key, new byte[] { 0x11, 0x22 }, WriteFlags.None);
            if (flush) db.Flush();
            using IKeyValueStoreSnapshot? captured = snapshot ? db.CreateSnapshot() : null;
            ISnapshotSortedKeyValueStore store = captured is null ? db : (ISnapshotSortedKeyValueStore)captured;
            db.PutSpan(key, new byte[] { 0x33, 0x44 }, WriteFlags.None);
            if (flush) db.Flush();
            byte[] lower = new byte[32];
            byte[] upper = new byte[32];
            upper[0] = 2;
            byte[] found = new byte[32];
            byte[] value = new byte[2];

            Assert.That(store.TryGetCeilingInSnapshot(lower, upper, found, out int keyLength, value, out int valueLength), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(keyLength, Is.EqualTo(32));
                Assert.That(valueLength, Is.EqualTo(2));
                Assert.That(found, Is.EqualTo(key));
                Assert.That(value, Is.EqualTo(snapshot ? new byte[] { 0x11, 0x22 } : new byte[] { 0x33, 0x44 }));
            }
            db.Remove(key);
            Assert.That(store.TryGetCeilingInSnapshot(lower, upper, found, out _, value, out _), Is.EqualTo(snapshot));
        }

        [Test]
        public void ResetBounds_WhenNewRangeCrossesPrefixBuckets_RequiresANewView()
        {
            using DbOnTheRocks db = CreateFreshDb("Code");
            byte[] lower = new byte[32];
            byte[] upper = new byte[32];
            upper[8] = 1;
            using IRebindableSortedView view = (IRebindableSortedView)((ISortedKeyValueStore)db).GetViewBetween(lower, upper, ReadFlags.HintRepeatedReads);
            upper[0] = 1;
            Assert.That(view.TryResetBounds(lower, upper), Is.False);
        }

        [Test]
        public void GetViewBetween_on_a_prefix_extractor_database_returns_a_range_that_stays_inside_one_prefix()
        {
            using DbOnTheRocks db = CreateFreshDb("Code");

            for (int i = 0; i < 16; i++)
            {
                byte[] key = new byte[32];
                key[8] = (byte)i;
                db.PutSpan(key, new byte[] { (byte)i }, WriteFlags.None);
            }

            db.Flush();

            byte[] lowerBound = new byte[32];
            byte[] upperBound = new byte[32];
            upperBound[8] = 0x10;

            int seen = 0;
            using (ISortedView view = ((ISortedKeyValueStore)db).GetViewBetween(lowerBound, upperBound))
            {
                while (view.MoveNext()) seen++;
            }

            Assert.That(seen, Is.EqualTo(16),
                "the bounds share their capped:8 prefix, so this range keeps the prefix index and must still yield every key in it");
        }

        [Test]
        public void GetAll_on_a_prefix_extractor_database_returns_every_key(
            [Values] bool flush,
            [Values] bool ordered,
            [Values(0, 16, DbOnTheRocks.FullEnumerationBatchSize, DbOnTheRocks.FullEnumerationBatchSize + 16)] int count)
        {
            using DbOnTheRocks db = CreateFreshDb("Code");

            for (int i = 0; i < count; i++)
            {
                db.PutSpan(Keccak.Compute(i.ToBigEndianByteArray()).Bytes, [(byte)i], WriteFlags.None);
            }

            if (flush) db.Flush();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.GetAll(ordered).Count(), Is.EqualTo(count));
                Assert.That(db.GetAllKeys(ordered).Count(), Is.EqualTo(count));
                Assert.That(db.GetAllValues(ordered).Count(), Is.EqualTo(count));
            }
        }

        [Test]
        public void FirstKey_and_LastKey_on_a_prefix_extractor_database_see_every_key([Values] bool flush)
        {
            using DbOnTheRocks db = CreateFreshDb("Code");

            byte[][] keys = [.. Enumerable.Range(0, 16).Select(static i => Keccak.Compute(i.ToBigEndianByteArray()).BytesToArray())];
            foreach (byte[] key in keys) db.PutSpan(key, [1], WriteFlags.None);
            if (flush) db.Flush();

            byte[][] sorted = [.. keys.Order(Bytes.Comparer)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.FirstKey, Is.EqualTo(sorted[0]));
                Assert.That(db.LastKey, Is.EqualTo(sorted[^1]));
            }
        }

        [TestCase(0, 0, ExpectedResult = false, TestName = "CrossesPrefixBucket_OnADatabaseWithoutAnExtractor_IsFalse")]
        [TestCase(8, 3, ExpectedResult = true, TestName = "CrossesPrefixBucket_OnBoundsShorterThanThePrefix_IsTrue")]
        [TestCase(8, 8, ExpectedResult = false, TestName = "CrossesPrefixBucket_OnBoundsSharingThePrefix_IsFalse")]
        public bool CrossesPrefixBucket_classifies_bounds(int prefixLength, int sharedBytes)
        {
            using DbOnTheRocks db = CreateFreshDb(prefixLength == 0 ? "Blocks" : "Code");

            byte[] first = new byte[sharedBytes == 3 ? 3 : 32];
            byte[] last = new byte[first.Length];
            if (first.Length > sharedBytes) last[sharedBytes] = 0xFF;

            return db.CrossesPrefixBucket(first, last);
        }
        private IDisposable CreateBatchDatabase(string backend) => backend switch
        {
            "memory" => new MemDb(),
            "default" => CreateFreshDb("Blocks"),
            _ => TestRocksDbFactory.OpenColumnsDb<ReceiptsColumns>(DbPath, GetRocksDbSettings(DbPath, "Blocks"), _dbConfig, _rocksdbConfigFactory)
        };

        private readonly struct ReplacementValueDecoder(byte[]?[] output, byte[] previous) : IValueDecoder<byte[]?>
        {
            public byte[]? Decode(ReadOnlySpan<byte> buffer)
            {
                if (!ReferenceEquals(output[0], previous))
                    throw new InvalidOperationException("The previous result must stay in place until decoding completes.");
                return buffer.ToArray();
            }
        }

        private struct CountingValueDecoder : IValueDecoder<long?>
        {
            private int _calls;

            public long? Decode(ReadOnlySpan<byte> buffer)
            {
                long result = ++_calls * 1000;
                foreach (byte value in buffer) result += value;
                return result;
            }
        }

        private struct ThrowingValueDecoder : IValueDecoder<long?>
        {
            private int _calls;

            public long? Decode(ReadOnlySpan<byte> buffer) =>
                ++_calls == 2 ? throw new InvalidOperationException("Decoder failure") : _calls;
        }

    }

    [TestFixture(true)]
    [TestFixture(false)]
    [Parallelizable(ParallelScope.None)]
    public class DbOnTheRocksDbTests(bool useColumnDb)
    {
        string DbPath => Path.Combine("testdb", TestContext.CurrentContext.Test.ID);
        private IDb _db = null!;
        IDisposable? _dbDisposable = null!;

        private readonly bool _useColumnDb = useColumnDb;

        [SetUp]
        public void Setup()
        {
            RocksDbConfigFactory rocksdbConfigFactory = new(new DbConfig(), new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);

            if (Directory.Exists(DbPath))
            {
                Directory.Delete(DbPath, true);
            }

            Directory.CreateDirectory(DbPath);
            if (_useColumnDb)
            {
                IDbConfig config = new DbConfig();
                ColumnsDb<ReceiptsColumns> columnsDb = TestRocksDbFactory.OpenColumnsDb<ReceiptsColumns>(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config,
                    rocksdbConfigFactory);
                _dbDisposable = columnsDb;

                _db = (ColumnDb)columnsDb.GetColumnDb(ReceiptsColumns.Blocks);
            }
            else
            {
                IDbConfig config = new DbConfig();
                _db = TestRocksDbFactory.OpenDb(DbPath, GetRocksDbSettings(DbPath, "Blocks"), config, rocksdbConfigFactory, LimboLogs.Instance);
                _dbDisposable = _db;
            }
        }

        private long AllocatedSpan
        {
            get
            {
                return ((DbOnTheRocks)_db)._allocatedSpan.Sum;
            }
        }

        [TearDown]
        public void TearDown()
        {
            _db?.Dispose();
            _dbDisposable?.Dispose();
        }

        [Test]
        public void Smoke_test()
        {
            _db[[1, 2, 3]] = [4, 5, 6];
            AssertCanGetViaAllMethod(_db, [1, 2, 3], [4, 5, 6]);

            _db.Set([2, 3, 4], [5, 6, 7], WriteFlags.LowPriority);
            AssertCanGetViaAllMethod(_db, [2, 3, 4], [5, 6, 7]);
        }

        [Test]
        public void Smoke_test_value_sizes([Values(1, 1024, 8192)] int valueSize)
        {
            byte[] value = new byte[valueSize];
            new Random(valueSize).NextBytes(value);

            _db[[1, 2, 3]] = value;
            AssertCanGetViaAllMethod(_db, [1, 2, 3], value);
        }

        [Test]
        public void Missing_value_uses_existing_get_semantics()
        {
            byte[] output = [0xA5, 0xA5, 0xA5];
            byte[]? value = _db.Get([1, 2, 3]);
            int length = _db.Get([1, 2, 3], output);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(value, Is.Null);
                Assert.That(length, Is.Zero);
                Assert.That(output, Is.EqualTo(new byte[] { 0xA5, 0xA5, 0xA5 }));
            }
        }

        [Test]
        public void C_style_get_rejects_undersized_output_without_modifying_it([Values(0, 3)] int outputSize)
        {
            byte[] key = [1, 2, 3];
            _db[key] = [4, 5, 6, 7];
            byte[] output = new byte[outputSize];
            Array.Fill(output, (byte)0xA5);
            byte[] expectedOutput = (byte[])output.Clone();

            Assert.That(() => _db.Get(key, output), Throws.ArgumentException);
            Assert.That(output, Is.EqualTo(expectedOutput));
        }

        [Test]
        public void Empty_value_round_trips_without_modifying_output()
        {
            byte[] key = [1, 2, 3];
            _db[key] = [];
            byte[] output = [0xA5];
            byte[]? value = _db.Get(key);
            int length = _db.Get(key, output);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(value, Is.Empty);
                Assert.That(length, Is.Zero);
                Assert.That(output, Is.EqualTo(new byte[] { 0xA5 }));
            }
        }

        [Test(Description = "Different kind of ceiling seeks using pooled iterators on a mutable db")]
        public void TryGetCeiling_sees_writes_made_after_the_pooled_iterator_was_created([Values] bool midFlush, [Values] bool postFlush)
        {
            const int keyCount = 50, flushCount = 5;

            ISortedKeyValueStore sorted = (ISortedKeyValueStore)_db;

            // Odd suffixes only, so every even one is a gap a seek has to walk over, shuffled so about half the seeks go backwards
            byte[] suffixes = [.. Enumerable.Range(0, keyCount).Select(static i => (byte)(2 * i + 1))];
            Random rng = new(42);
            rng.Shuffle(suffixes);

            // Spreads the writes over that many L0 files rather than one, so a seek can trim the files it misses
            int flushEvery = Math.Max(1, keyCount / flushCount);

            // Keep updating the DB and checking that iterator sees the latest value
            for (int written = 0; written < suffixes.Length; written++)
            {
                byte i = suffixes[written];
                _db[[1, i]] = [i];
                AssertSeesLatest(i);

                if (midFlush && written % flushEvery == flushEvery - 1) _db.Flush();
            }

            if (postFlush) _db.Flush();

            foreach (byte i in suffixes)
                AssertSeesLatest(i);

            const byte pastLast = 2 * keyCount + 1;
            AssertFindsNothing([1, pastLast], [1, pastLast + 1], "past the last key");

            void AssertSeesLatest(byte i)
            {
                byte below = (byte)(i - 1);
                byte above = (byte)(i + 1);

                AssertFinds(i, [1, i], [1, above], "exact hit");
                AssertFinds(i, [1, below], [1, above], "ceiling walk");
                AssertFindsNothing([1, below], [1, i], $"gap below {i}");
            }

            void AssertFinds(byte i, ReadOnlySpan<byte> lowerBoundIncl, ReadOnlySpan<byte> upperBoundExcl, string because)
            {
                Span<byte> key = stackalloc byte[2];
                Span<byte> value = stackalloc byte[1];

                bool found = sorted.TryGetCeiling(lowerBoundIncl, upperBoundExcl, key, out int keyLength, value, out int valueLength);

                Assert.That(found, Is.True, $"write {i} must be visible to the pooled iterator ({because})");
                Assert.That(key[..keyLength], Is.SequenceEqualTo<byte>([1, i]), $"key of {i} ({because})");
                Assert.That(value[..valueLength], Is.SequenceEqualTo([i]), $"value of {i} ({because})");
            }

            void AssertFindsNothing(ReadOnlySpan<byte> lowerBoundIncl, ReadOnlySpan<byte> upperBoundExcl, string because)
            {
                Span<byte> key = stackalloc byte[2];
                Span<byte> value = stackalloc byte[1];

                bool found = sorted.TryGetCeiling(lowerBoundIncl, upperBoundExcl, key, out _, value, out _);
                Assert.That(found, Is.False, $"the pooled iterator must not report a stale hit ({because})");
            }
        }

        [Test]
        public void SnapshotCeiling_WhenValuesChange_PreservesVisibilityAndBufferLengths(
            [Values] bool snapshot, [Values(0, 1, 2, 4)] int bufferSize, [Values(0, 4)] int initialLength)
        {
            byte[] initial = Enumerable.Repeat((byte)0x11, initialLength).ToArray();
            _db[[1, 1]] = [0x77];
            _db[[1, 3]] = initial;
            _db[[1, 4]] = [0x88];
            using IKeyValueStoreSnapshot? captured = snapshot ? ((IKeyValueStoreWithSnapshot)_db).CreateSnapshot() : null;
            ISnapshotSortedKeyValueStore store = captured is null ? (ISnapshotSortedKeyValueStore)_db : (ISnapshotSortedKeyValueStore)captured;
            byte[] changed = [0x22, 0x33, 0x44, 0x55];
            _db[[1, 3]] = changed;
            byte[] key = Enumerable.Repeat((byte)0xA5, bufferSize).ToArray();
            byte[] value = Enumerable.Repeat((byte)0xA5, bufferSize).ToArray();
            byte[] expectedKey = (byte[])key.Clone();
            byte[] expectedValue = (byte[])value.Clone();
            byte[] visible = snapshot ? initial : changed;
            if (bufferSize >= 2) new byte[] { 1, 3 }.CopyTo(expectedKey, 0);
            if (bufferSize >= visible.Length) visible.CopyTo(expectedValue, 0);

            Assert.That(store.TryGetCeilingInSnapshot([1, 2], [1, 4], key, out int keyLength, value, out int valueLength), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(keyLength, Is.EqualTo(2));
                Assert.That(valueLength, Is.EqualTo(visible.Length));
                Assert.That(key, Is.EqualTo(expectedKey), "a short key buffer stays unchanged");
                Assert.That(value, Is.EqualTo(expectedValue), "a short value buffer stays unchanged");
            }

            Assert.That(store.TryGetCeilingInSnapshot([1, 2], [1, 3], key, out keyLength, value, out valueLength), Is.False);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(keyLength, Is.Zero);
                Assert.That(valueLength, Is.Zero);
                Assert.That(key, Is.EqualTo(expectedKey), "a miss leaves the key buffer unchanged");
                Assert.That(value, Is.EqualTo(expectedValue), "a miss leaves the value buffer unchanged");
            }
            _db[[1, 3]] = null;
            Assert.That(store.TryGetCeilingInSnapshot([1, 2], [1, 4], key, out _, value, out _), Is.EqualTo(snapshot),
                "a fresh call sees deletion while a pinned snapshot keeps its original row");
        }

        [Test]
        public void Can_read_back_empty_value()
        {
            byte[] key = [1, 2, 3];
            _db.Set(key, []);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_db.KeyExists(key), Is.True);
                Assert.That(_db.Get(key), Is.Empty);
                Assert.That(_db.Get(key, []), Is.Zero);
                Assert.That(KeyValueStoreReads.Read(_db, key, ReadFlags.None, spanAction: true), Is.Empty);
                Assert.That(KeyValueStoreReads.Read(_db, key, ReadFlags.HintReadAhead, spanAction: true), Is.Empty);
            }

            Span<byte> span = _db.GetSpan(key);
            Assert.That(span.IsEmpty, Is.True);
            _db.DangerousReleaseMemory(span);

            if (_db is IReadOnlyNativeKeyValueStore nativeStore)
            {
                ReadOnlySpan<byte> slice = nativeStore.GetNativeSlice(key, out nint handle);
                Assert.That(slice.IsEmpty, Is.True);
                nativeStore.DangerousReleaseHandle(handle);
            }

            Assert.That(AllocatedSpan, Is.Zero);
        }

        [Test]
        public void Get_into_output_buffer_reports_missing_key_and_rejects_undersized_buffer()
        {
            byte[] key = [1, 2, 3];
            _db.Set(key, [4, 5, 6]);

            Assert.That(_db.Get([9, 9, 9], new byte[3]), Is.Zero);
            Assert.That(() => _db.Get(key, new byte[2]), Throws.ArgumentException);
        }

        [Test]
        public void Snapshot_test()
        {
            IKeyValueStoreWithSnapshot withSnapshot = (IKeyValueStoreWithSnapshot)_db;

            byte[] key = new byte[] { 1, 2, 3 };

            _db[key] = new byte[] { 4, 5, 6 };
            AssertCanGetViaAllMethod(_db, key, new byte[] { 4, 5, 6 });

            using IKeyValueStoreSnapshot snapshot = withSnapshot.CreateSnapshot();
            AssertCanGetViaAllMethod(snapshot, key, new byte[] { 4, 5, 6 });

            _db.Set(key, new byte[] { 5, 6, 7 });
            AssertCanGetViaAllMethod(_db, key, new byte[] { 5, 6, 7 });

            AssertCanGetViaAllMethod(snapshot, key, new byte[] { 4, 5, 6 });

            Assert.That(_db.KeyExists(new byte[] { 99, 99, 99 }), Is.False);
        }

        [Test]
        public void SnapshotDisposeCleansUp()
        {
            IKeyValueStoreWithSnapshot withSnapshot = (IKeyValueStoreWithSnapshot)_db;

            _db[[1, 2, 3]] = [4, 5, 6];

            IKeyValueStoreSnapshot snapshot = withSnapshot.CreateSnapshot();
            AssertCanGetViaAllMethod(snapshot, [1, 2, 3], [4, 5, 6]);

            // Dispose should clean up owned ReadOptions without throwing
            snapshot.Dispose();

            // Double dispose must be safe
            snapshot.Dispose();
        }

        [Test]
        public void Smoke_test_large_writes_with_nowal([Values] bool bulk)
        {
            WriteFlags flags = bulk ? WriteFlags.DisableWAL | WriteFlags.Bulk : WriteFlags.DisableWAL;
            // A plain no-WAL batch is written every 256 writes, a bulk one every 65536.
            int split = bulk ? 65536 : 256;
            int count = split + 1000;
            IWriteBatch writeBatch = _db.StartWriteBatch();

            void SetRange(int from, int to)
            {
                for (int i = from; i < to; i++)
                {
                    writeBatch.Set(i.ToBigEndianByteArray(), i.ToBigEndianByteArray(), flags);
                }
            }

            SetRange(0, split - 1);
            Assert.That(_db.Get(0.ToBigEndianByteArray()), Is.Null, "no write before the split");

            SetRange(split - 1, split);
            Assert.That(_db.Get(0.ToBigEndianByteArray()), Is.EqualTo(0.ToBigEndianByteArray()), "the split write is written");

            SetRange(split, count);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(_db.Get((split - 1).ToBigEndianByteArray()), Is.EqualTo((split - 1).ToBigEndianByteArray()), "the first split is written");
                Assert.That(_db.Get((count - 1).ToBigEndianByteArray()), Is.Null, "the rest waits for disposal");
            }

            writeBatch.Dispose();

            for (int i = 0; i < count; i++)
            {
                Assert.That(_db.Get(i.ToBigEndianByteArray()), Is.EqualTo(i.ToBigEndianByteArray()));
            }

            foreach (int i in (int[])[0, split - 1, split, count - 1])
            {
                AssertCanGetViaAllMethod(_db, i.ToBigEndianByteArray(), i.ToBigEndianByteArray());
            }
        }

        [Test]
        public void Smoke_test_readahead()
        {
            _db[new byte[] { 1, 2, 3 }] = new byte[] { 4, 5, 6 };
            Assert.That(_db.Get(new byte[] { 1, 2, 3 }, ReadFlags.HintReadAhead), Is.EqualTo(new byte[] { 4, 5, 6 }));
        }

        [Test]
        public void Smoke_test_many_readahead()
        {
            _db[new byte[] { 1, 2, 3 }] = new byte[] { 4, 5, 6 };
            // Attempt to trigger auto dispose iterator on many usage
            for (int i = 0; i < 1200000; i++)
            {
                Assert.That(_db.Get(new byte[] { 1, 2, 3 }, ReadFlags.HintReadAhead), Is.EqualTo(new byte[] { 4, 5, 6 }));
            }
        }

        [Test]
        public void Smoke_test_span()
        {
            byte[] key = new byte[] { 1, 2, 3 };
            byte[] value = new byte[] { 4, 5, 6 };
            _db.PutSpan(key, value);
            Span<byte> readSpan = _db.GetSpan(key);
            Assert.That(readSpan, Is.SequenceEqualTo(new byte[] { 4, 5, 6 }));

            Assert.That(AllocatedSpan, Is.EqualTo(1));
            _db.DangerousReleaseMemory(readSpan);
            Assert.That(AllocatedSpan, Is.EqualTo(0));
        }

        [Test]
        public void Smoke_test_span_with_memory_manager()
        {
            byte[] key = new byte[] { 1, 2, 3 };
            byte[] value = new byte[] { 4, 5, 6 };
            _db.PutSpan(key, value);
            Span<byte> readSpan = _db.GetSpan(key);
            Assert.That(readSpan, Is.SequenceEqualTo(new byte[] { 4, 5, 6 }));

            IMemoryOwner<byte> manager = new DbSpanMemoryManager(_db, readSpan);
            Memory<byte> theMemory = manager.Memory;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(theMemory, Is.SequenceEqualTo(new byte[] { 4, 5, 6 }));

                Assert.That(AllocatedSpan, Is.EqualTo(1));
            }
            manager.Dispose();
            Assert.That(AllocatedSpan, Is.EqualTo(0));
        }

        private static DbSettings GetRocksDbSettings(string dbPath, string dbName) => new(dbName, dbPath)
        {
        };

        [Test]
        public void Can_get_all_on_empty() => Assert.That(_db.GetAll(), Is.Empty);

        [Test]
        public void Smoke_test_iterator()
        {
            _db[new byte[] { 1, 2, 3 }] = new byte[] { 4, 5, 6 };

            KeyValuePair<byte[], byte[]>[] allValues = _db.GetAll().ToArray()!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(allValues[0].Key, Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That(allValues[0].Value, Is.EqualTo(new byte[] { 4, 5, 6 }));
            }
        }

        [Test]
        public void Full_enumerations_can_be_repeated_across_batches()
        {
            (byte[][] expectedKeys, byte[][] expectedValues) = SeedFullEnumerationBatches();
            IEnumerable<KeyValuePair<byte[], byte[]>> all = _db.GetAll(ordered: true);
            IEnumerable<byte[]> keys = _db.GetAllKeys(ordered: true);
            IEnumerable<byte[]> values = _db.GetAllValues(ordered: true);

            _ = all.Take(1).Single();
            _ = keys.Take(1).Single();
            _ = values.Take(1).Single();

            KeyValuePair<byte[], byte[]>[] firstAll = all.ToArray();
            KeyValuePair<byte[], byte[]>[] secondAll = all.ToArray();
            byte[][] firstKeys = keys.ToArray();
            byte[][] secondKeys = keys.ToArray();
            byte[][] firstValues = values.ToArray();
            byte[][] secondValues = values.ToArray();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstAll.Select(static item => item.Key), Is.EqualTo(expectedKeys));
                Assert.That(firstAll.Select(static item => item.Value), Is.EqualTo(expectedValues));
                Assert.That(secondAll.Select(static item => item.Key), Is.EqualTo(expectedKeys));
                Assert.That(secondAll.Select(static item => item.Value), Is.EqualTo(expectedValues));
                Assert.That(firstKeys, Is.EqualTo(expectedKeys));
                Assert.That(secondKeys, Is.EqualTo(expectedKeys));
                Assert.That(firstValues, Is.EqualTo(expectedValues));
                Assert.That(secondValues, Is.EqualTo(expectedValues));
            }
        }

        [Test]
        public void Full_enumerations_resume_after_deleted_boundary()
        {
            (byte[][] expectedKeys, byte[][] expectedValues) = SeedFullEnumerationBatches();
            int boundaryIndex = DbOnTheRocks.FullEnumerationBatchSize - 1;

            AssertResumesAfterDeletedBoundary(
                _db.GetAll(ordered: true).Select(static item => item.Key),
                expectedKeys[boundaryIndex],
                expectedValues[boundaryIndex],
                expectedKeys[boundaryIndex + 1]);
            AssertResumesAfterDeletedBoundary(
                _db.GetAllKeys(ordered: true),
                expectedKeys[boundaryIndex],
                expectedValues[boundaryIndex],
                expectedKeys[boundaryIndex + 1]);
            AssertResumesAfterDeletedBoundary(
                _db.GetAllValues(ordered: true),
                expectedKeys[boundaryIndex],
                expectedValues[boundaryIndex],
                expectedValues[boundaryIndex + 1]);
        }

        // History pruning removes block ranges with a range tombstone, which a tailing iterator does not apply. An ordered
        // full enumeration is not tailing, so it has to list exactly the keys outside the removed range.
        [Test]
        public void Ordered_full_enumerations_skip_a_removed_range(
            [Values] bool flushData,
            [Values] bool flushTombstone,
            [Values] bool removeEverything)
        {
            byte[][] keys = [.. Enumerable.Range(0, 8).Select(static i => new[] { (byte)i })];
            foreach (byte[] key in keys) _db.PutSpan(key, key, WriteFlags.None);
            if (flushData) _db.Flush();

            ((IRangeRemovableKeyValueStore)_db).RemoveRange(removeEverything ? [0] : [2], removeEverything ? [8] : [5]);
            if (flushTombstone) _db.Flush();

            byte[][] expected = removeEverything ? [] : [.. keys.Where(static key => key[0] is < 2 or >= 5)];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(_db.GetAll(ordered: true).Select(static item => item.Key), Is.EqualTo(expected));
                Assert.That(_db.GetAll(ordered: true).Select(static item => item.Value), Is.EqualTo(expected));
                Assert.That(_db.GetAllKeys(ordered: true), Is.EqualTo(expected));
                Assert.That(_db.GetAllValues(ordered: true), Is.EqualTo(expected));
            }
        }

        private (byte[][] Keys, byte[][] Values) SeedFullEnumerationBatches()
        {
            int count = DbOnTheRocks.FullEnumerationBatchSize + 1;
            byte[][] keys = new byte[count][];
            byte[][] values = new byte[count][];

            using IWriteBatch batch = _db.StartWriteBatch();
            for (int i = 0; i < count; i++)
            {
                keys[i] = i.ToBigEndianByteArray();
                values[i] = (i + count).ToBigEndianByteArray();
                batch.Set(keys[i], values[i]);
            }

            return (keys, values);
        }

        private void AssertResumesAfterDeletedBoundary(
            IEnumerable<byte[]> items,
            byte[] boundaryKey,
            byte[] boundaryValue,
            byte[] expectedNext)
        {
            using IEnumerator<byte[]> enumerator = items.GetEnumerator();
            for (int i = 0; i < DbOnTheRocks.FullEnumerationBatchSize; i++)
            {
                if (!enumerator.MoveNext())
                {
                    Assert.Fail($"Enumeration stopped at item {i} before reaching the batch boundary.");
                }
            }

            _db.Remove(boundaryKey);
            try
            {
#pragma warning disable NUnit2045 // The enumerator must advance before Current is accessed.
                Assert.That(enumerator.MoveNext(), Is.True);
#pragma warning restore NUnit2045
                Assert.That(enumerator.Current, Is.EqualTo(expectedNext));
            }
            finally
            {
                _db.Set(boundaryKey, boundaryValue);
            }
        }

        [Test]
        public void IteratorWorks()
        {
            Assert.That(_db, Is.AssignableTo<ISortedKeyValueStore>());
            ISortedKeyValueStore sortedKeyValue = (ISortedKeyValueStore)_db;

            int entryCount = 3;
            byte i;
            for (i = 0; i < entryCount; i++)
            {
                _db[[i, i, i]] = [i, i, i];
            }

            i--;

            void CheckView(ISortedKeyValueStore sortedKeyValueStore)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(sortedKeyValue.FirstKey, Is.EqualTo(new byte[] { 0, 0, 0 }));
                    Assert.That(sortedKeyValue.LastKey, Is.EqualTo(new byte[] { (byte)(entryCount - 1), (byte)(entryCount - 1), (byte)(entryCount - 1) }));
                }
                using ISortedView view = sortedKeyValueStore.GetViewBetween([0], [9]);

                i = 0;
                while (view.MoveNext())
                {
                    Assert.That(view.CurrentKey, Is.SequenceEqualTo([i, i, i]));
                    Assert.That(view.CurrentValue, Is.SequenceEqualTo([i, i, i]));
                    i++;
                }

                Assert.That(i, Is.EqualTo((byte)entryCount));
            }

            CheckView(sortedKeyValue);

            using IKeyValueStoreSnapshot snapshot = ((IKeyValueStoreWithSnapshot)_db).CreateSnapshot();
            for (i = 0; i < entryCount; i++)
            {
                _db[[i, i, i]] = [(byte)(i + 1), (byte)(i + 1), (byte)(i + 1)];
            }

            CheckView((ISortedKeyValueStore)snapshot);
        }

        [Test]
        public void SeekTo_MidIteration_LandsOnTheFirstKeyAtOrAfterTheTargetWithinTheViewBounds()
        {
            foreach (byte b in new byte[] { 0, 1, 2, 3, 5, 7 })
            {
                _db[[b]] = [b];
            }

            using ISeekableSortedView view = (ISeekableSortedView)((ISortedKeyValueStore)_db).GetViewBetween([1], [7]);

#pragma warning disable NUnit2045 // Positioning and seeking must succeed before CurrentKey is accessed.
            Assert.That(view.MoveNext(), Is.True, "precondition: the view starts on its first key");
#pragma warning restore NUnit2045
            Assert.That(view.SeekTo([4]), Is.True, "a key at or after 4 remains below the upper bound");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }), "4 is absent, so the seek lands on the next key");
            Assert.That(view.MoveNext(), Is.False, "7 is the exclusive upper bound, so 5 is the last key of the view");
            Assert.That(view.SeekTo([6]), Is.False, "the only key at or after 6 is the excluded upper bound itself");
            Assert.That(view.SeekTo([0]), Is.True, "a target below the lower bound is clamped to it");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }), "0 sits outside the view, so the seek lands on the lower bound");
        }

        [Test]
        public void SeekBefore_MidIteration_LandsOnTheLastKeyAtOrBeforeTheTargetWithinTheViewBounds()
        {
            foreach (byte b in new byte[] { 0, 1, 2, 3, 5, 7 })
            {
                _db[[b]] = [b];
            }

            using IBackwardSeekableSortedView view = (IBackwardSeekableSortedView)((ISortedKeyValueStore)_db).GetViewBetween([1], [7]);

#pragma warning disable NUnit2045 // Positioning and seeking must succeed before CurrentKey is accessed.
            Assert.That(view.MoveNext(), Is.True, "precondition: the view starts on its first key");
            Assert.That(view.SeekBefore([4]), Is.True, "3 is the last key at or before 4 within the view");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 3 }));
            Assert.That(view.MoveNext(), Is.True, "MoveNext continues from the seeked key");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }));
            Assert.That(view.MoveNext(), Is.False, "7 is the exclusive upper bound");

            Assert.That(view.SeekBefore([3]), Is.True, "exact match lands on the key itself");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 3 }));
            Assert.That(view.SeekBefore([7]), Is.True, "target at or above the exclusive upper bound lands on the last key in bounds");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }));
            Assert.That(view.MoveNext(), Is.False);
            Assert.That(view.SeekBefore([1]), Is.True, "exact lower bound matches");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }));
            Assert.That(view.SeekBefore([0]), Is.False, "no key at or before 0 exists within the view bounds");
            Assert.That(view.MoveNext(), Is.True, "MoveNext after a below-bound SeekBefore starts at the first key in bounds");
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }));
#pragma warning restore NUnit2045
        }

        [Test]
        public void ResetBounds_WhenReused_PreservesSnapshotAndBounds(
            [Values] bool snapshot,
            [Values(ReadFlags.None, ReadFlags.HintCacheMiss, ReadFlags.HintReadAhead,
                ReadFlags.HintCacheMiss | ReadFlags.HintReadAhead)] ReadFlags flags)
        {
            foreach (byte key in new byte[] { 1, 2, 3, 4, 5 }) _db[[key]] = [key];
            using IKeyValueStoreSnapshot? captured = snapshot ? ((IKeyValueStoreWithSnapshot)_db).CreateSnapshot() : null;
            ISortedKeyValueStore store = captured is null ? (ISortedKeyValueStore)_db : (ISortedKeyValueStore)captured;
            using (ISortedView ordinary = store.GetViewBetween([0, 0], [9, 9], flags))
            {
                Assert.That(ordinary, Is.Not.InstanceOf<IRebindableSortedView>(), "ordinary reads do not retain bound-reset state");
#pragma warning disable NUnit2045 // The enumerator must advance before CurrentKey is accessed.
                Assert.That(ordinary.MoveNext(), Is.True, "the ordinary view reads the same range");
#pragma warning restore NUnit2045
                Assert.That(ordinary.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 1 }));
            }
            using IRebindableSortedView view = (IRebindableSortedView)store.GetViewBetween([0, 0], [9, 9], flags | ReadFlags.HintRepeatedReads);
            Assert.That(view.MoveNext(), Is.True);
            _db[[6]] = [6];

#pragma warning disable NUnit2045 // Bounds and positioning must succeed before CurrentKey is accessed.
            Assert.That(view.TryResetBounds([3], [5]), Is.True);
#pragma warning restore NUnit2045
            Assert.That(view.MoveNext(), Is.True);
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 3 }));
            Assert.That(view.MoveNext(), Is.True);
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 4 }));
            Assert.That(view.MoveNext(), Is.False);

            Assert.That(view.TryResetBounds([5], [7]), Is.True);
            Assert.That(view.MoveNext(), Is.True);
            Assert.That(view.CurrentKey.ToArray(), Is.EqualTo(new byte[] { 5 }));
            Assert.That(view.MoveNext(), Is.False);
            Assert.That(view.TryResetBounds([0, 0, 0], [8]), Is.False);
            Assert.That(view.TryResetBounds([0], [8, 0, 0]), Is.False);
        }

        [Test]
        public void Can_GetMetric_AfterDispose()
        {
            _db.Dispose();
            Assert.That(_db.GatherMetric().Size, Is.EqualTo(0));
        }

        private void AssertCanGetViaAllMethod(IReadOnlyKeyValueStore kv, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(kv[key], Is.EqualTo(value.ToArray()));
                Assert.That(kv.KeyExists(key), Is.True);
            }

            ReadFlags[] flags = [ReadFlags.None, ReadFlags.HintReadAhead, ReadFlags.HintCacheMiss];
            Span<byte> outBuffer = stackalloc byte[value.Length];
            foreach (ReadFlags flag in flags)
            {
                Assert.That(kv.Get(key, flags: flag), Is.EqualTo(value.ToArray()));

                Span<byte> buffer = kv.GetSpan(key, flag);
                Assert.That(buffer, Is.SequenceEqualTo(value));
                kv.DangerousReleaseMemory(buffer);

                int length = kv.Get(key, outBuffer);
                Assert.That(outBuffer[..length], Is.SequenceEqualTo(value));
            }

            using ISortedView iterator = ((ISortedKeyValueStore)kv).GetViewBetween(key, CreateNextKey(key));
            if (iterator.MoveNext())
            {
                Assert.That(iterator.CurrentKey, Is.SequenceEqualTo(key));
                Assert.That(iterator.CurrentValue, Is.SequenceEqualTo(value));
            }

            Assert.That(iterator.MoveNext(), Is.False);

            // Ai generated
            static byte[] CreateNextKey(ReadOnlySpan<byte> key)
            {
                // 1. Create a copy of the key to modify
                byte[] nextKey = key.ToArray();

                // 2. Iterate backwards (from the last byte to the first)
                for (int i = nextKey.Length - 1; i >= 0; i--)
                {
                    // If the byte is NOT 0xFF (255), we can just increment it and we are done.
                    if (nextKey[i] < 0xFF)
                    {
                        nextKey[i]++;
                        return nextKey;
                    }

                    // If the byte IS 0xFF, it rolls over to 0x00, and we "carry" the 1 to the next byte loop.
                    nextKey[i] = 0x00;
                }

                // 3. Handle Overflow (Edge Case: All bytes were 0xFF)
                // If we are here, the key was something like [FF, FF, FF].
                // The loop turned it into [00, 00, 00].
                // The "Next" lexicographical key is mathematically [01, 00, 00, 00].

                // Resize array to fit the new leading '1'
                byte[] overflowKey = new byte[nextKey.Length + 1];
                overflowKey[0] = 1;
                // The rest are already 0 from default initialization, so we return.
                return overflowKey;
            }
        }

        [Test]
        public void DeadWeight_AgainstARealDatabase_TheAggregatedPropertiesParseAndTheOpenRangeCompactionDigestsTombstones()
        {
            RocksDbConfigFactory configFactory = new(new DbConfig(), new PruningConfig(), new TestHardwareInfo(1.GiB), LimboLogs.Instance, validateConfig: false);
            using DbOnTheRocks db = TestRocksDbFactory.OpenDb("testDeadWeight", GetRocksDbSettings("testDeadWeight", "DeadWeightTest"), new DbConfig(), configFactory, LimboLogs.Instance);
            IDb store = db;
            byte[] value = new byte[64];
            for (int i = 0; i < 2000; i++) store[Keccak.Compute(i.ToBigEndianByteArray()).BytesToArray()] = value;
            db.Flush();
            for (int i = 0; i < 2000; i++) store.Remove(Keccak.Compute(i.ToBigEndianByteArray()).Bytes);
            db.Flush();

            string? aggregated = db.GatherProperty("rocksdb.aggregated-table-properties");

            Assert.That(DbOnTheRocks.ExceedsDeadWeight(aggregated, long.MaxValue.ToString(), 0.5), Is.True,
                "the real property string of the shipped RocksDB version must parse and report the tombstones");

            db.Compact();

            string? afterwards = db.GatherProperty("rocksdb.aggregated-table-properties");
            Assert.That(DbOnTheRocks.ExceedsDeadWeight(afterwards, long.MaxValue.ToString(), 0.5), Is.False,
                "the open-range compaction must digest the tombstones, after which the trigger stands down");
        }

        [TestCase("# entries=6250000000; # deletions=3050000000;", "1000000000000", 0.5, true, TestName = "DeadWeight_TombstonesShadowMostPuts_Compacts")]
        [TestCase("# entries=3300000000; # deletions=100000000;", "1000000000000", 0.5, false, TestName = "DeadWeight_MostlyLivePuts_Declines")]
        [TestCase("# entries=100; # deletions=100;", "1000000000000", 0.5, true, TestName = "DeadWeight_OnlyTombstonesLeft_Compacts")]
        [TestCase("# entries=0; # deletions=0;", "1000000000000", 0.5, false, TestName = "DeadWeight_EmptyStore_Declines")]
        [TestCase("# entries=6250000000; # deletions=3050000000;", "999999999", 0.5, false, TestName = "DeadWeight_SmallStore_Declines")]
        [TestCase(null, "1000000000000", 0.5, false, TestName = "DeadWeight_NoTableProperties_Declines")]
        [TestCase("# entries=garbage; # deletions=1;", "1000000000000", 0.5, false, TestName = "DeadWeight_UnparsableEntries_Declines")]
        [TestCase("# entries=6250000000; # deletions=3050000000;", null, 0.5, false, TestName = "DeadWeight_NoTotalSize_Declines")]
        public void ExceedsDeadWeight_DecidesFromTheAggregatedTombstoneCounts(string? aggregated, string? total, double ratio, bool expected) =>
            Assert.That(DbOnTheRocks.ExceedsDeadWeight(aggregated, total, ratio), Is.EqualTo(expected));
    }

    file sealed class ReadOnlyRocksDbFactory(IRocksDbConfigFactory rocksDbConfigFactory, IDbConfig config, string basePath)
        : TestRocksDbFactory(rocksDbConfigFactory, config, LimboLogs.Instance, basePath, new RealFileSystem())
    {
        protected override RocksDb DoOpen(string path, DbOptions options, ColumnFamilies? families) =>
            RocksDb.OpenReadOnly(options, path, errorIfLogFileExists: false);
    }

    class NativeCloseTrackingDbOnTheRocks(
        RocksDbInstance instance,
        IRocksDbConfig config,
        ILogManager logManager
        ) : DbOnTheRocks(instance, null, "Blocks", config, logManager)
    {
        private int _nativeCloses;
        public int NativeCloses => Volatile.Read(ref _nativeCloses);

        protected override void ReleaseUnmanagedResources()
        {
            Interlocked.Increment(ref _nativeCloses);
            base.ReleaseUnmanagedResources();
        }
    }

    class OptionsCapturingDbOnTheRocks(
        RocksDbInstance instance,
        IRocksDbConfig config,
        ILogManager logManager
        ) : DbOnTheRocks(instance, null, "Blocks", config, logManager)
    {
        public List<IDictionary<string, string>> AppliedOptions { get; } = [];

        // What actually reached the live database, after ApplyOptions withholds the blob-GC keys during a
        // compaction - distinct from AppliedOptions, which records every requested change including a withheld one.
        public List<IDictionary<string, string>> LiveAppliedOptions { get; } = [];

        internal override void ApplyOptions(IEnumerable<KeyValuePair<string, string>> options)
        {
            AppliedOptions.Add(new Dictionary<string, string>(options));
            base.ApplyOptions(options);
        }

        internal override void SetLiveOptions(IEnumerable<KeyValuePair<string, string>> options)
        {
            LiveAppliedOptions.Add(new Dictionary<string, string>(options));
            base.SetLiveOptions(options);
        }

        /// <summary>The most recent value of <c>enable_blob_files</c> the live database was actually told to use,
        /// or null if none was ever pushed.</summary>
        public string? LatestLiveBlobFiles() => LatestLiveOption("enable_blob_files");

        /// <summary>The most recent value of <paramref name="key"/> the live database was actually told to use,
        /// or null if none was ever pushed.</summary>
        public string? LatestLiveOption(string key)
        {
            for (int i = LiveAppliedOptions.Count - 1; i >= 0; i--)
            {
                if (LiveAppliedOptions[i].TryGetValue(key, out string? value)) return value;
            }

            return null;
        }
    }

    // Fails the first live push of the blob-GC options after RocksDB has already taken them, as it does when it
    // applies an option but cannot persist its OPTIONS file (e.g. a full disk).
    class FailingBlobGcApplyDbOnTheRocks(
        RocksDbInstance instance,
        IRocksDbConfig config,
        ILogManager logManager
        ) : OptionsCapturingDbOnTheRocks(instance, config, logManager)
    {
        private bool _failed;

        internal override void SetLiveOptions(IEnumerable<KeyValuePair<string, string>> options)
        {
            base.SetLiveOptions(options);
            if (_failed || !options.Any(static option => option is { Key: "enable_blob_garbage_collection", Value: "true" })) return;

            _failed = true;
            throw new RocksDbException("simulated failure to persist the options");
        }
    }

    // Starts a second rewrite in the middle of the first one.
    class SecondRewriteDbOnTheRocks(RocksDbInstance instance, IRocksDbConfig config, ILogManager logManager) : DbOnTheRocks(instance, null, "Blocks", config, logManager)
    {
        private int _running;
        private bool _started;

        public Task<bool>? SecondRewrite { get; private set; }
        public bool Overlapped { get; private set; }

        internal override void CompactOpenRange(IColumnFamilyHandle? cf, bool forceBottommost)
        {
            if (Interlocked.Increment(ref _running) > 1) Overlapped = true;
            if (!_started)
            {
                _started = true;
                SecondRewrite = Task.Run(CompactReclaimingBlobFiles);
                // It has started long before this ends, and must still be waiting.
                SecondRewrite.Wait(TimeSpan.FromMilliseconds(300));
            }

            base.CompactOpenRange(cf, forceBottommost);
            Interlocked.Decrement(ref _running);
        }
    }

    // Injects a Tune mid-compaction - in the unlocked window CompactReclaimingBlobFiles leaves between its snapshot
    // and its restore - to deterministically reproduce the sync tuner firing from a feed thread during the rewrite,
    // without a real thread race.
    class TuneDuringCompactionDbOnTheRocks(
        RocksDbInstance instance,
        IRocksDbConfig config,
        ILogManager logManager,
        ITunableDb.TuneType tuneToInject,
        bool interrupt = false,
        bool interruptAfterRewrite = false,
        KeyValuePair<string, string>? optionToInject = null
        ) : OptionsCapturingDbOnTheRocks(instance, config, logManager)
    {
        private bool _rewriteReturned;

        public bool TuneInjected { get; private set; }

        public string? LiveInjectedOptionWhenTuneInjected { get; private set; }

        // The live enable_blob_files value right after the mid-compaction Tune returned, before the real
        // compaction and the epilogue restore - "true" proves the Tune's attempt to flip blob files off was
        // withheld from the live database for the duration of the reclaim pass.
        public string? LiveBlobFilesWhenTuneInjected { get; private set; }

        public string? LiveForceThresholdWhenTuneInjected { get; private set; }

        internal override void CompactOpenRange(IColumnFamilyHandle? cf, bool forceBottommost)
        {
            if (!TuneInjected)
            {
                if (interrupt) InterruptCompactions();
                Tune(tuneToInject);
                if (optionToInject is { } option)
                {
                    ApplyOptions([option]);
                    LiveInjectedOptionWhenTuneInjected = LatestLiveOption(option.Key);
                }

                TuneInjected = true;
                LiveBlobFilesWhenTuneInjected = LatestLiveBlobFiles();
                LiveForceThresholdWhenTuneInjected = LatestLiveOption("blob_garbage_collection_force_threshold");
            }

            base.CompactOpenRange(cf, forceBottommost);
            _rewriteReturned = true;
        }

        // The restore after the rewrite is the window where a shutdown lands on a rewrite that already finished.
        internal override void ApplyOptions(IEnumerable<KeyValuePair<string, string>> options)
        {
            if (interruptAfterRewrite && _rewriteReturned) InterruptCompactions();
            base.ApplyOptions(options);
        }
    }
}
