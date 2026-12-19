// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.RocksDbBindings;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

[TestFixture]
public class SstIngestionTests
{
    private static readonly Address Addr = TestItem.AddressA;
    private static readonly UInt256 Slot1 = 1, Slot2 = 2, Slot3 = 3;

    private string _dbPath = null!;
    private ColumnsDb<FlatDbColumns> _db = null!;
    private ObservablePersistence _persistence = null!;
    private HyperClockCacheWrapper _cache = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "flat-sst-ingest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dbPath);
        _cache = new HyperClockCacheWrapper();
        _db = OpenDb(deleteOnStart: true);
        _persistence = new ObservablePersistence(_db, LimboLogs.Instance, new FlatDbConfig { PersistViaSstIngestion = true });
    }

    [TearDown]
    public void TearDown()
    {
        _persistence.Dispose();
        _db.Dispose();
        _cache.Dispose();
        try { Directory.Delete(_dbPath, true); }
        catch (Exception e) { TestContext.Out.WriteLine($"Failed to delete {_dbPath}: {e}"); }
    }

    [Test]
    public void Unrepairable_torn_base_is_fatal_and_keeps_the_marker_for_roll_forward()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        FaultingColumnsDb faulting = WrapWithFaults();
        int ingestAttempts = 0;
        faulting.FailIngest(FlatDbColumns.Storage, _ => throw (++ingestAttempts == 1
            ? new IOException("injected SST ingest failure")
            : new InvalidOperationException("injected repair failure")));

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot2, Slot(0x22));
        }, Throws.InstanceOf<IOException>().With.Message.EqualTo("injected SST ingest failure"));

        faulting.FailIngest(FlatDbColumns.Storage, null);

        using (Assert.EnterMultipleScope())
        {
            // The account column went live at s2 while the pointer stayed at s1: releasing the gate would publish
            // that torn base to every later reader snapshot, so the commit must stop the node instead.
            Assert.That(_persistence.FatalShutdownCount, Is.EqualTo(1));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata))?.To, Is.EqualTo(s2));
            Assert.That(StagedSstFiles(), Is.Not.Empty);
        }
    }

    [Test]
    public void Pending_marker_is_not_overwritten_by_the_next_persist()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        StateId s3 = State(3, 3);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        FaultingColumnsDb faulting = WrapWithFaults();
        faulting.FailIngest(FlatDbColumns.Storage, static _ => throw new IOException("injected SST ingest failure"));

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot2, Slot(0x22));
        }, Throws.InstanceOf<IOException>());

        faulting.FailIngest(FlatDbColumns.Storage, null);

        (StateId To, (FlatDbColumns Column, string Name)[] Files)? pending = BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata));
        Assert.That(pending, Is.Not.Null);
        string[] pendingFiles = StagedSstFiles();

        // The marker is a single slot. Taking it here would orphan the files above and strand the account column
        // ahead of the pointer with nothing left to roll it forward.
        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s3, WriteFlags.None);
            batch.SetAccount(Addr, new Account(300));
        }, Throws.InstanceOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata))?.To, Is.EqualTo(pending!.Value.To));
            Assert.That(StagedSstFiles(), Is.SupersetOf(pendingFiles));
        }

        Reopen();

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            // Roll forward completes the interrupted commit, not the one that was refused.
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)200));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
        }
    }

    [Test]
    public void Empty_pointer_bump_does_not_clobber_a_pending_marker()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        StateId s3 = State(3, 3);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        FaultingColumnsDb faulting = WrapWithFaults();
        faulting.FailIngest(FlatDbColumns.Storage, static _ => throw new IOException("injected SST ingest failure"));

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot2, Slot(0x22));
        }, Throws.InstanceOf<IOException>());

        faulting.FailIngest(FlatDbColumns.Storage, null);

        // The shape Importer and FlatTreeSyncStore use: a write-free batch purely to advance the pointer. Without
        // the pending-marker check it would clear the marker and advance having written nothing, stranding the
        // already-live account column at s2 forever.
        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s3, WriteFlags.None);
        }, Throws.InstanceOf<InvalidOperationException>());

        Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata))?.To, Is.EqualTo(s2));

        Reopen();

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        Assert.That(reader.CurrentState, Is.EqualTo(s2));
    }

    [Test]
    public void Marker_committed_by_a_failing_batch_is_cleared_with_its_staged_files()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        // The marker batch commits on Dispose and only then reports a failure, so the marker is durable even
        // though the persist threw: the rollback must clear it, not delete the files it still references.
        WrapWithFaults().FailWriteBatchAfter(1, commitBeforeFailing: true);

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
        }, Throws.InstanceOf<IOException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }

        Reopen();

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            // A marker outliving its deleted files would advance the pointer here over data never ingested.
            Assert.That(reader.CurrentState, Is.EqualTo(s1));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)100));
        }
    }

    [Test]
    public void Failed_pointer_advance_after_every_ingest_is_completed_inline()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        // Every column goes live at s2 and only the pointer write fails. Releasing the gate there would publish a
        // base ahead of its pointer, so the commit must be rolled forward inline instead.
        WrapWithFaults().FailWriteBatchAfter(0);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot1, Slot(0x11));
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_persistence.FatalShutdownCount, Is.Zero);
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)200));
            AssertSlot(reader, Slot1, Slot(0x11));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }
    }

    [Test]
    public void Unclearable_marker_after_a_failed_persist_is_fatal_and_rolls_forward()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        FaultingColumnsDb faulting = WrapWithFaults();
        faulting.FailIngest(FlatDbColumns.Account, static _ => throw new IOException("injected SST ingest failure"));

        // Nothing is ingested, so the rollback owns the marker - but its clearing batch fails too. The marker then
        // outlives the persist and every later one refuses to start, so the node must stop instead of stalling.
        faulting.FailWriteBatchAfter(2);

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
        }, Throws.InstanceOf<IOException>());

        faulting.FailIngest(FlatDbColumns.Account, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_persistence.FatalShutdownCount, Is.EqualTo(1));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata))?.To, Is.EqualTo(s2));
            Assert.That(StagedSstFiles(), Is.Not.Empty);
        }

        Reopen();

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)200));
        }
    }

    [Test]
    public void Failed_wal_flush_after_the_commit_propagates_without_claiming_the_marker_was_kept()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        TestErrorLogManager logManager = new();
        FaultingColumnsDb faulting = WrapWithFaults(logManager: logManager);
        faulting.FailWalFlush = true;

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
        }, Throws.InstanceOf<IOException>().With.Message.EqualTo("injected WAL flush failure"));

        faulting.FailWalFlush = false;

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(logManager.Errors.Select(static e => e.Text), Is.Empty);
        }
    }

    /// <summary>Observes the fatal-exit decision instead of taking it, which a test process cannot survive.</summary>
    private sealed class ObservablePersistence(IColumnsDb<FlatDbColumns> db, ILogManager logManager, IFlatDbConfig config, IProcessExitSource? exitSource = null)
        : RocksDbPersistence(db, logManager, NullTrieNodeLog.Instance, config, exitSource)
    {
        public int FatalShutdownCount { get; private set; }

        protected override void FatalShutdown() => FatalShutdownCount++;
    }

    /// <summary>Re-points <see cref="_persistence"/> at the same DB through a fault injector.</summary>
    private FaultingColumnsDb WrapWithFaults(IProcessExitSource? exitSource = null, ILogManager? logManager = null)
    {
        FaultingColumnsDb faulting = new(_db);
        _persistence.Dispose();
        _persistence = new ObservablePersistence(faulting, logManager ?? LimboLogs.Instance, new FlatDbConfig { PersistViaSstIngestion = true }, exitSource);
        return faulting;
    }

    /// <summary>Fails one chosen write batch, column ingest or WAL flush of the real DB, and records the headroom waits.</summary>
    /// <remarks>Forwards only what the SST-ingest persist path uses.</remarks>
    private sealed class FaultingColumnsDb(IColumnsDb<FlatDbColumns> inner) : IColumnsDb<FlatDbColumns>
    {
        private readonly ConcurrentDictionary<FlatDbColumns, Action<IReadOnlyList<string>>> _ingestFaults = [];
        private int _skipBatches = -1;
        private bool _commitBeforeFailing;

        public ConcurrentQueue<CancellationToken> HeadroomWaitTokens { get; } = [];

        /// <summary>The headroom waits and batch ingests, by method name, in the order the persist made them.</summary>
        public ConcurrentQueue<string> IngestCalls { get; } = [];

        public bool FailWalFlush { get; set; }

        /// <summary>Runs <paramref name="fault"/> with the staged files before every ingest into <paramref name="column"/>;
        /// <c>null</c> removes it.</summary>
        public void FailIngest(FlatDbColumns column, Action<IReadOnlyList<string>>? fault)
        {
            if (fault is null) _ingestFaults.TryRemove(column, out _);
            else _ingestFaults[column] = fault;
        }

        /// <summary>Fails the write batch started after <paramref name="skip"/> further ones, once.</summary>
        /// <param name="commitBeforeFailing">Whether the failing batch commits before throwing, the shape a
        /// throw from <c>Dispose</c> leaves behind.</param>
        public void FailWriteBatchAfter(int skip, bool commitBeforeFailing = false)
        {
            _skipBatches = skip;
            _commitBeforeFailing = commitBeforeFailing;
        }

        public IColumnsWriteBatch<FlatDbColumns> StartWriteBatch()
        {
            IColumnsWriteBatch<FlatDbColumns> batch = inner.StartWriteBatch();
            if (_skipBatches < 0) return batch;
            if (_skipBatches > 0)
            {
                _skipBatches--;
                return batch;
            }

            _skipBatches = -1;
            return new FaultingWriteBatch(batch, _commitBeforeFailing);
        }

        public IDb GetColumnDb(FlatDbColumns key) => new FaultingColumn(this, key, inner.GetColumnDb(key));
        public IEnumerable<FlatDbColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<FlatDbColumns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false)
        {
            if (onlyWal && FailWalFlush) throw new IOException("injected WAL flush failure");
            inner.Flush(onlyWal);
        }

        public void SyncWal() => inner.SyncWal();
        public void Dispose() => inner.Dispose();

        private sealed class FaultingWriteBatch(IColumnsWriteBatch<FlatDbColumns> inner, bool commitBeforeFailing)
            : IColumnsWriteBatch<FlatDbColumns>
        {
            public IWriteBatch GetColumnBatch(FlatDbColumns key) => inner.GetColumnBatch(key);
            public void Clear() => inner.Clear();

            public void Dispose()
            {
                // Disposing the batch is what commits it, so dropping the writes means clearing them first.
                if (!commitBeforeFailing) inner.Clear();
                inner.Dispose();
                throw new IOException("injected write batch failure");
            }
        }

        private sealed class FaultingColumn(FaultingColumnsDb owner, FlatDbColumns column, IDb inner) : IDb, ISortedKeyValueStore, ISstIngestible
        {
            private ISortedKeyValueStore Sorted => (ISortedKeyValueStore)inner;
            private ISstIngestible Ingestible => (ISstIngestible)inner;

            public string IngestStagingDir => Ingestible.IngestStagingDir;

            public ISstIngestWriteBatch StartSstIngestBatch() => new FaultingIngestBatch(this, Ingestible.StartSstIngestBatch());

            public void IngestStagedFiles(IReadOnlyList<string> files)
            {
                RunFault(files);
                Ingestible.IngestStagedFiles(files);
            }

            public void WaitForIngestCompactionHeadroom(CancellationToken cancellationToken)
            {
                owner.HeadroomWaitTokens.Enqueue(cancellationToken);
                owner.IngestCalls.Enqueue(nameof(WaitForIngestCompactionHeadroom));
                Ingestible.WaitForIngestCompactionHeadroom(cancellationToken);
            }

            private void RecordBatchIngest() => owner.IngestCalls.Enqueue(nameof(IngestStagedFiles));

            private void RunFault(IReadOnlyList<string> files)
            {
                if (owner._ingestFaults.TryGetValue(column, out Action<IReadOnlyList<string>>? fault)) fault(files);
            }

            public byte[]? FirstKey => Sorted.FirstKey;
            public byte[]? LastKey => Sorted.LastKey;

            public ISortedView GetViewBetween(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive, ReadFlags flags = ReadFlags.None) =>
                Sorted.GetViewBetween(firstKeyInclusive, lastKeyExclusive, flags);

            public byte[]? Get(scoped ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) => inner.Get(key, flags);
            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => inner.Set(key, value, flags);
            public string Name => inner.Name;
            public IEnumerable<KeyValuePair<byte[], byte[]>> GetAll(bool ordered = false) => inner.GetAll(ordered);
            public IEnumerable<byte[]> GetAllKeys(bool ordered = false) => inner.GetAllKeys(ordered);
            public IEnumerable<byte[]> GetAllValues(bool ordered = false) => inner.GetAllValues(ordered);
            public IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
            public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
            public void SetWriteBuffer(long sizeBytes) => inner.SetWriteBuffer(sizeBytes);
            public void Dispose() { }

            private sealed class FaultingIngestBatch(FaultingColumn column, ISstIngestWriteBatch inner) : ISstIngestWriteBatch
            {
                private IReadOnlyList<string> _stagedFiles = [];

                public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) => inner.Set(key, value, flags);
                public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.PutSpan(key, value, flags);
                public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);
                public void Clear() => inner.Clear();
                public IReadOnlyList<string> SealToStagedFiles() => _stagedFiles = inner.SealToStagedFiles();
                public void DeleteStagedFiles() => inner.DeleteStagedFiles();
                public void Dispose() => inner.Dispose();

                public void IngestStagedFiles()
                {
                    column.RecordBatchIngest();
                    if (_stagedFiles.Count > 0) column.RunFault(_stagedFiles);
                    inner.IngestStagedFiles();
                }
            }
        }
    }

    private static UInt256 Slot(byte v) => v;
    private static StateId State(ulong number, byte seed) => new(number, ValueKeccak.Compute(new byte[] { seed }));

    private ColumnsDb<FlatDbColumns> OpenDb(bool deleteOnStart, ObservableRocksDbFactory? factory = null) =>
        (ColumnsDb<FlatDbColumns>)(factory ?? CreateFactory())
            .CreateColumnsDb<FlatDbColumns>(new DbSettings("State", _dbPath) { DeleteOnStart = deleteOnStart });

    private ObservableRocksDbFactory CreateFactory() => new(
        new RocksDbConfigFactory(new DbConfig(), new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false),
        new DbConfig(), _cache, new Testably.Abstractions.RealFileSystem(), LimboLogs.Instance, _dbPath);

    private void Reopen(bool persistViaSstIngestion = true)
    {
        _persistence.Dispose();
        _db.Dispose();
        _db = OpenDb(deleteOnStart: false);
        _persistence = new ObservablePersistence(_db, LimboLogs.Instance, new FlatDbConfig { PersistViaSstIngestion = persistViaSstIngestion });
    }

    private string[] StagedSstFiles()
    {
        string stagingDir = Path.Combine(_dbPath, "sst_ingest");
        return Directory.Exists(stagingDir) ? Directory.GetFiles(stagingDir, "*.sst") : [];
    }

    private static IEnumerable<(FlatDbColumns Column, string Name)> WithColumn(FlatDbColumns column, IEnumerable<string> files) =>
        files.Select(file => (column, file));

    private static void AssertSlot(IPersistence.IPersistenceReader reader, in UInt256 slot, in UInt256 expected)
    {
        UInt256 read = default;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetSlot(Addr, slot, ref read), Is.True);
            Assert.That(read, Is.EqualTo(expected));
        }
    }

    private static void AssertSlotAbsent(IPersistence.IPersistenceReader reader, in UInt256 slot)
    {
        UInt256 read = default;
        Assert.That(reader.TryGetSlot(Addr, slot, ref read), Is.False);
    }

    [Test]
    public void Ingest_duplicate_and_delete_across_chunk_boundary_last_write_wins()
    {
        IDb accountDb = _db.GetColumnDb(FlatDbColumns.Account);
        byte[] overwrittenKey = ValueKeccak.Compute("overwritten"u8).ToByteArray();
        byte[] deletedKey = ValueKeccak.Compute("deleted"u8).ToByteArray();
        byte[] dedupedKey = ValueKeccak.Compute("deduped"u8).ToByteArray();

        using (ISstIngestWriteBatch batch = ((ISstIngestible)accountDb).StartSstIngestBatch())
        {
            batch.Set(overwrittenKey, [0x01]);
            batch.Set(deletedKey, [0x0d]);
            batch.Set(dedupedKey, [0x0a]);
            batch.Set(dedupedKey, [0x0b]);

            WriteMoreThanOneChunk(batch);

            batch.Set(overwrittenKey, [0x02]);
            batch.Set(deletedKey, null);

            batch.SealToStagedFiles();
            batch.IngestStagedFiles();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accountDb.Get(overwrittenKey), Is.EqualTo(new byte[] { 0x02 }));
            Assert.That(accountDb.Get(deletedKey), Is.Null);
            Assert.That(accountDb.Get(dedupedKey), Is.EqualTo(new byte[] { 0x0b }));
        }
    }

    private static void WriteMoreThanOneChunk(ISstIngestWriteBatch batch)
    {
        byte[] filler = new byte[64 * 1024];
        Span<byte> key = stackalloc byte[32];
        for (int i = 0; i < 2100; i++)
        {
            BitConverter.TryWriteBytes(key, i);
            key[8] = 0xff;
            batch.Set(key, filler);
        }
    }

    [Test]
    public void Batch_larger_than_the_chunk_cap_seals_into_files_that_ingest_below_L0()
    {
        string scratchPath = Path.Combine(_dbPath, "scratch-db");
        using ISstIngestWriteBatch batch = ((ISstIngestible)_db.GetColumnDb(FlatDbColumns.Account)).StartSstIngestBatch();
        WriteMoreThanOneChunk(batch);
        string[] files = [.. batch.SealToStagedFiles()];

        using RocksDb scratch = RocksDb.Open(new DbOptions().SetCreateIfMissing(true), scratchPath, new ColumnFamilies());
        scratch.IngestExternalFiles(files, new IngestExternalFileOptions().SetMoveFiles(true), scratch.GetDefaultColumnFamily());
        List<LiveFileMetadata> live = scratch.GetLiveFilesMetadata()!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(files, Has.Length.GreaterThan(1));
            Assert.That(live, Has.Count.EqualTo(files.Length));
            Assert.That(live.Select(static f => f.FileMetadata.FileLevel), Has.All.GreaterThan(0));
            Assert.That(Directory.GetFiles(Path.Combine(_dbPath, "sst_ingest")), Is.Empty);
        }
    }

    [Test]
    public void Spilled_run_overwrites_a_leftover_file_holding_its_name()
    {
        ISstIngestible accountColumn = (ISstIngestible)_db.GetColumnDb(FlatDbColumns.Account);
        string probe;
        using (ISstIngestWriteBatch batch = accountColumn.StartSstIngestBatch())
        {
            batch.Set(new byte[32], [0x01]);
            probe = Path.GetFileNameWithoutExtension(batch.SealToStagedFiles()[0]);
            batch.DeleteStagedFiles();
        }

        // Staging names restart with every process, so a file an earlier process left behind can hold the next names.
        int separator = probe.LastIndexOf('_');
        long next = long.Parse(probe[(separator + 1)..]) + 1;
        for (long seq = next; seq < next + 4; seq++)
            File.WriteAllBytes(Path.Combine(accountColumn.IngestStagingDir, $"{probe[..separator]}_{seq}.run"), [1, 2, 3]);

        using ISstIngestWriteBatch spilling = accountColumn.StartSstIngestBatch();
        WriteMoreThanOneChunk(spilling);

        Assert.That(spilling.SealToStagedFiles(), Has.Count.GreaterThan(1));
        spilling.DeleteStagedFiles();
    }

    [Test]
    public void Ingest_zero_length_write_at_exact_slab_boundary_round_trips()
    {
        const int slabSize = 1 << 20;
        const int entrySize = 1024;
        const int keySize = 32;
        IDb accountDb = _db.GetColumnDb(FlatDbColumns.Account);
        byte[] probeKey = ValueKeccak.Compute("probe"u8).ToByteArray();
        byte[] probeValue = new byte[entrySize - keySize];
        probeValue[0] = 0x42;

        using (ISstIngestWriteBatch batch = ((ISstIngestible)accountDb).StartSstIngestBatch())
        {
            byte[] filler = new byte[entrySize - keySize];
            Span<byte> key = stackalloc byte[keySize];
            for (int i = 0; i < slabSize / entrySize - 1; i++)
            {
                BitConverter.TryWriteBytes(key, i);
                key[8] = 0xee;
                batch.Set(key, filler);
            }

            batch.Set(probeKey, probeValue);
            batch.PutSpan(default, default);

            batch.SealToStagedFiles();
            batch.IngestStagedFiles();
        }

        Assert.That(accountDb.Get(probeKey), Is.EqualTo(probeValue));
    }

    [Test]
    public void Ingest_round_trips_and_advances_pointer()
    {
        StateId s1 = State(1, 1);
        UInt256 v1 = Slot(0x11), v2 = Slot(0x22);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
            batch.SetStorage(Addr, Slot1, v1);
            batch.SetStorage(Addr, Slot2, v2);
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            AssertSlot(reader, Slot1, v1);
            AssertSlot(reader, Slot2, v2);
            Assert.That(reader.GetAccount(Addr), Is.Not.Null);
            Assert.That(reader.CurrentState, Is.EqualTo(s1));
        }
    }

    [Test]
    public void Ingest_self_destruct_then_recreate_keeps_last_write_and_tombstones_the_rest()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        UInt256 v1 = Slot(0x11), v2 = Slot(0x22), v1b = Slot(0x1b), v3 = Slot(0x33);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
            batch.SetStorage(Addr, Slot1, v1);
            batch.SetStorage(Addr, Slot2, v2);
        }

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None))
        {
            batch.SelfDestruct(Addr);
            batch.SetStorage(Addr, Slot1, v1b);
            batch.SetStorage(Addr, Slot3, v3);
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        AssertSlot(reader, Slot1, v1b);
        AssertSlot(reader, Slot3, v3);
        AssertSlotAbsent(reader, Slot2);
        Assert.That(reader.CurrentState, Is.EqualTo(s2));
    }

    [Test]
    public void Failed_ingest_leaves_pointer_and_staging_dir_untouched()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        UInt256 v1 = Slot(0x11), v2 = Slot(0x22);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
            batch.SetStorage(Addr, Slot1, v1);
        }

        FaultingColumnsDb faulting = WrapWithFaults();
        faulting.FailIngest(FlatDbColumns.Account, static _ => throw new IOException("injected SST ingest failure"));

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot2, v2);
        }, Throws.InstanceOf<IOException>());

        faulting.FailIngest(FlatDbColumns.Account, null);

        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s1));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StagedSstFiles(), Is.Empty);
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
        }
    }

    [Test]
    public void Failed_ingest_after_first_column_keeps_marker_and_rolls_forward_on_reopen()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        TreePath topPath = new(Keccak.Compute("top"), 4);
        TreePath deepPath = new(Keccak.Compute("deep"), 10);
        TreePath fallbackPath = new(Keccak.Compute("fallback"), 20);
        Hash256 storageAccount = TestItem.KeccakA;
        TreePath storagePath = new(Keccak.Compute("storage"), 8);
        byte[] payload = [0x02, 0x02];
        UInt256 v2 = Slot(0x22);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        FaultingColumnsDb faulting = WrapWithFaults();
        faulting.FailIngest(FlatDbColumns.Storage, static _ => throw new IOException("injected SST ingest failure"));

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot2, v2);
            batch.SetStateTrieNode(topPath, payload);
            batch.SetStateTrieNode(deepPath, payload);
            batch.SetStateTrieNode(fallbackPath, payload);
            batch.SetStorageTrieNode(storageAccount, storagePath, payload);
        }, Throws.InstanceOf<IOException>());

        faulting.FailIngest(FlatDbColumns.Storage, null);

        (StateId To, (FlatDbColumns Column, string Name)[] Files)? marker = BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(marker, Is.Not.Null);
            Assert.That(marker!.Value.To, Is.EqualTo(s2));
            Assert.That(StagedSstFiles(), Is.Not.Empty);
            Assert.That(_persistence.FatalShutdownCount, Is.EqualTo(1),
                "an unrepairable torn base must stop the node rather than serve it to readers");
        }

        Reopen();

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)200));
            AssertSlot(reader, Slot2, v2);
            Assert.That(reader.LoadStateRlp(topPath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(reader.LoadStateRlp(deepPath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(reader.LoadStateRlp(fallbackPath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(reader.LoadStorageRlp(storageAccount, storagePath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }
    }

    [Test]
    public void Failed_ingest_after_first_column_completes_inline_when_the_retry_succeeds()
    {
        // Torn-live-state fix: when a later column ingest fails after an earlier one already went live, the commit
        // is completed inline (still under the write lock) so no reader ever observes a torn base. A transient
        // failure (one-shot here) is rolled forward inline - the pointer advances to `to` with no reopen and no
        // leftover marker, and the batch dispose does not surface an error.
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        TreePath topPath = new(Keccak.Compute("top"), 4);
        TreePath deepPath = new(Keccak.Compute("deep"), 10);
        TreePath fallbackPath = new(Keccak.Compute("fallback"), 20);
        Hash256 storageAccount = TestItem.KeccakA;
        TreePath storagePath = new(Keccak.Compute("storage"), 8);
        byte[] payload = [0x02, 0x02];
        UInt256 v2 = Slot(0x22);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        int storageIngestAttempts = 0;
        WrapWithFaults().FailIngest(FlatDbColumns.Storage, _ =>
        {
            if (++storageIngestAttempts == 1) throw new IOException("injected transient SST ingest failure");
        });

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot2, v2);
            batch.SetStateTrieNode(topPath, payload);
            batch.SetStateTrieNode(deepPath, payload);
            batch.SetStateTrieNode(fallbackPath, payload);
            batch.SetStorageTrieNode(storageAccount, storagePath, payload);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storageIngestAttempts, Is.EqualTo(2), "the injected failure should have fired once and the inline roll-forward retried it");
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null, "the marker is cleared by the inline completion");
            Assert.That(StagedSstFiles(), Is.Empty);
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)200));
            AssertSlot(reader, Slot2, v2);
            Assert.That(reader.LoadStateRlp(topPath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(reader.LoadStateRlp(deepPath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(reader.LoadStateRlp(fallbackPath, ReadFlags.None), Is.EqualTo(payload));
            Assert.That(reader.LoadStorageRlp(storageAccount, storagePath, ReadFlags.None), Is.EqualTo(payload));
        }
    }

    [Test]
    public void Crash_between_column_ingests_rolls_forward_on_reopen([Values] bool persistViaSstIngestion, [Values] bool neutralStagedFileName)
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        byte[] accountKey = ValueKeccak.Compute("crash-account"u8).ToByteArray();
        byte[] storageKey = ValueKeccak.Compute("crash-storage"u8).ToByteArray();

        ISstIngestWriteBatch accountBatch = ((ISstIngestible)_db.GetColumnDb(FlatDbColumns.Account)).StartSstIngestBatch();
        ISstIngestWriteBatch storageBatch = ((ISstIngestible)_db.GetColumnDb(FlatDbColumns.Storage)).StartSstIngestBatch();
        try
        {
            accountBatch.Set(accountKey, [0xa2]);
            storageBatch.Set(storageKey, [0xb2]);
            string storageFile = storageBatch.SealToStagedFiles().Single();
            if (neutralStagedFileName)
            {
                string renamed = Path.Combine(Path.GetDirectoryName(storageFile)!, "pending.sst");
                File.Move(storageFile, renamed);
                storageFile = renamed;
            }
            List<(FlatDbColumns Column, string Name)> stagedFiles =
                [.. WithColumn(FlatDbColumns.Account, accountBatch.SealToStagedFiles()), (FlatDbColumns.Storage, storageFile)];

            using (IColumnsWriteBatch<FlatDbColumns> markerBatch = _db.StartWriteBatch())
                BasePersistence.SetIngestMarker(markerBatch.GetColumnBatch(FlatDbColumns.Metadata), s2, stagedFiles);
            _db.Flush(onlyWal: true);

            // The "crash": Account already ingested, Storage still staged, pointer never advanced.
            accountBatch.IngestStagedFiles();
        }
        finally
        {
            accountBatch.Dispose();
            storageBatch.Dispose();
        }

        Reopen(persistViaSstIngestion);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_db.GetColumnDb(FlatDbColumns.Account).Get(accountKey), Is.EqualTo(new byte[] { 0xa2 }));
            Assert.That(_db.GetColumnDb(FlatDbColumns.Storage).Get(storageKey), Is.EqualTo(new byte[] { 0xb2 }));
        }
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }
    }

    [Test]
    public void Crash_after_all_ingests_completes_pointer_on_reopen()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        byte[] accountKey = ValueKeccak.Compute("crash-account"u8).ToByteArray();

        ISstIngestWriteBatch accountBatch = ((ISstIngestible)_db.GetColumnDb(FlatDbColumns.Account)).StartSstIngestBatch();
        try
        {
            accountBatch.Set(accountKey, [0xa3]);
            List<(FlatDbColumns Column, string Name)> stagedFiles = [.. WithColumn(FlatDbColumns.Account, accountBatch.SealToStagedFiles())];

            using (IColumnsWriteBatch<FlatDbColumns> markerBatch = _db.StartWriteBatch())
                BasePersistence.SetIngestMarker(markerBatch.GetColumnBatch(FlatDbColumns.Metadata), s2, stagedFiles);
            _db.Flush(onlyWal: true);

            // The "crash": everything ingested, only the pointer advance is missing.
            accountBatch.IngestStagedFiles();
        }
        finally
        {
            accountBatch.Dispose();
        }

        Reopen();

        Assert.That(_db.GetColumnDb(FlatDbColumns.Account).Get(accountKey), Is.EqualTo(new byte[] { 0xa3 }));
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s2));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }
    }

    [Test]
    public void Roll_forward_skips_an_ingested_column_whose_earlier_file_was_not_unlinked()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        byte[] accountKey = ValueKeccak.Compute("rewritten-by-the-later-file"u8).ToByteArray();
        ISstIngestible accountColumn = (ISstIngestible)_db.GetColumnDb(FlatDbColumns.Account);

        using (ISstIngestWriteBatch firstBatch = accountColumn.StartSstIngestBatch())
        using (ISstIngestWriteBatch secondBatch = accountColumn.StartSstIngestBatch())
        {
            firstBatch.Set(accountKey, [0x01]);
            secondBatch.Set(accountKey, [0x02]);
            string firstFile = firstBatch.SealToStagedFiles().Single();
            string secondFile = secondBatch.SealToStagedFiles().Single();

            using (IColumnsWriteBatch<FlatDbColumns> markerBatch = _db.StartWriteBatch())
                BasePersistence.SetIngestMarker(markerBatch.GetColumnBatch(FlatDbColumns.Metadata), s2, [.. WithColumn(FlatDbColumns.Account, [firstFile, secondFile])]);
            _db.Flush(onlyWal: true);

            string firstFileCopy = firstFile + ".copy";
            File.Copy(firstFile, firstFileCopy);
            firstBatch.IngestStagedFiles();
            secondBatch.IngestStagedFiles();
            File.Move(firstFileCopy, firstFile);
        }

        Reopen();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_db.GetColumnDb(FlatDbColumns.Account).Get(accountKey), Is.EqualTo(new byte[] { 0x02 }));
            using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
            {
                Assert.That(reader.CurrentState, Is.EqualTo(s2));
            }
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }
    }

    [Test]
    public void Roll_forward_rejects_a_marker_recording_a_column_that_cannot_be_ingested(
        [Values(FlatDbColumns.Metadata, (FlatDbColumns)0xee)] FlatDbColumns column)
    {
        using (IColumnsWriteBatch<FlatDbColumns> markerBatch = _db.StartWriteBatch())
            BasePersistence.SetIngestMarker(markerBatch.GetColumnBatch(FlatDbColumns.Metadata), State(1, 1), [(column, "Account_1.sst")]);
        _db.Flush(onlyWal: true);

        Assert.That(() => Reopen(), Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public void Startup_sweep_deletes_orphaned_staged_files_without_marker()
    {
        StateId s1 = State(1, 1);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        string stagingDir = Path.Combine(_dbPath, "sst_ingest");
        Directory.CreateDirectory(stagingDir);
        File.WriteAllBytes(Path.Combine(stagingDir, "Account_9999.sst"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(stagingDir, "StorageNodes_10000.sst"), [4, 5, 6]);

        Reopen();

        Assert.That(StagedSstFiles(), Is.Empty);
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s1));
            Assert.That(reader.GetAccount(Addr), Is.Not.Null);
        }
    }

    [Test]
    public void Concurrent_readers_never_observe_torn_cross_column_state()
    {
        const int PersistCount = 25;
        TreePath topPath = new(Keccak.Compute("top"), 4);
        TreePath deepPath = new(Keccak.Compute("deep"), 10);
        TreePath fallbackPath = new(Keccak.Compute("fallback"), 20);
        Hash256 storageAccount = TestItem.KeccakA;
        TreePath storagePath = new(Keccak.Compute("storage"), 8);

        StateId[] states = new StateId[PersistCount + 1];
        for (int i = 1; i <= PersistCount; i++) states[i] = State((ulong)i, (byte)i);

        void Persist(int i)
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(
                i == 1 ? StateId.PreGenesis : states[i - 1], states[i], WriteFlags.None);
            byte[] payload = [0x01, (byte)i];
            batch.SetAccount(Addr, new Account((ulong)i, (UInt256)i));
            batch.SetStorage(Addr, Slot1, Slot((byte)i));
            batch.SetStateTrieNode(topPath, payload);
            batch.SetStateTrieNode(deepPath, payload);
            batch.SetStateTrieNode(fallbackPath, payload);
            batch.SetStorageTrieNode(storageAccount, storagePath, payload);
        }

        Persist(1);

        using CancellationTokenSource done = new();
        Task[] readers = [.. Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
                ulong n = reader.CurrentState.BlockNumber;
                Assert.That(n, Is.InRange(1UL, (ulong)PersistCount));
                byte[] expected = [0x01, (byte)n];

                Account? account = reader.GetAccount(Addr);
                Assert.That(account, Is.Not.Null);
                Assert.That(account!.Nonce, Is.EqualTo(n), "Account column is torn relative to the pointer");

                UInt256 slotValue = default;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(reader.TryGetSlot(Addr, Slot1, ref slotValue), Is.True);
                    Assert.That(slotValue, Is.EqualTo(Slot((byte)n)), "Storage column is torn relative to the pointer");

                    Assert.That(reader.LoadStateRlp(topPath, ReadFlags.None), Is.EqualTo(expected), "StateTopNodes column is torn relative to the pointer");
                    Assert.That(reader.LoadStateRlp(deepPath, ReadFlags.None), Is.EqualTo(expected), "StateNodes column is torn relative to the pointer");
                    Assert.That(reader.LoadStateRlp(fallbackPath, ReadFlags.None), Is.EqualTo(expected), "FallbackNodes column is torn relative to the pointer");
                    Assert.That(reader.LoadStorageRlp(storageAccount, storagePath, ReadFlags.None), Is.EqualTo(expected), "StorageNodes column is torn relative to the pointer");
                }
            }
        }))];

        for (int i = 2; i <= PersistCount; i++) Persist(i);
        done.Cancel();
        Task.WaitAll(readers);
    }

    [Test]
    public void PersistViaSstIngestion_on_MemDb_falls_back_and_round_trips()
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> memDb = new();
        using RocksDbPersistence persistence = new(memDb, LimboLogs.Instance, NullTrieNodeLog.Instance, new FlatDbConfig { PersistViaSstIngestion = true });
        StateId s1 = State(1, 1);
        UInt256 v1 = Slot(0x11);

        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetStorage(Addr, Slot1, v1);
        }

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        AssertSlot(reader, Slot1, v1);
        Assert.That(reader.CurrentState, Is.EqualTo(s1));
    }

    [Test]
    public void Same_state_and_disable_wal_batches_bypass_the_ingest_path()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        // A successful ingest consumes its staged files and clears its marker, so only the ingest calls show the path.
        FaultingColumnsDb faulting = WrapWithFaults();
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s1, WriteFlags.None))
        {
            batch.SetStorage(Addr, Slot1, Slot(0x11));
        }

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.DisableWAL))
        {
            batch.SetStorage(Addr, Slot2, Slot(0x22));
        }

        Assert.That(faulting.IngestCalls, Is.Empty);
    }

    [Test]
    public void Trie_node_log_keeps_persists_on_the_write_batch_path()
    {
        FaultingColumnsDb faulting = new(_db);
        using RocksDbPersistence persistence = new(faulting, LimboLogs.Instance, Substitute.For<ITrieNodeLog>(), new FlatDbConfig { PersistViaSstIngestion = true });

        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, State(1, 1), WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        Assert.That(faulting.IngestCalls, Is.Empty);
    }

    [Test]
    public void Ingest_batch_commits_its_migration_cursor_with_the_pointer_and_nothing_when_aborted([Values] bool aborted)
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(200));
            batch.SetMigrationCursor(MigrationCursor.Start);
            if (aborted) batch.Abort();
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(aborted ? s1 : s2));
            Assert.That(reader.GetAccount(Addr)!.Balance, Is.EqualTo((UInt256)(aborted ? 100 : 200)));
            Assert.That(BasePersistence.ReadMigrationCursor(_db.GetColumnDb(FlatDbColumns.Metadata)), aborted ? Is.Null : Is.EqualTo(MigrationCursor.Start));
            Assert.That(BasePersistence.ReadIngestMarker(_db.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
            Assert.That(StagedSstFiles(), Is.Empty);
        }
    }

    [Test]
    public void Write_batch_started_inside_an_ingest_commit_sees_the_committed_state()
    {
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        StateId s3 = State(3, 3);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        using ManualResetEventSlim ingesting = new();
        using ManualResetEventSlim release = new();
        WrapWithFaults().FailIngest(FlatDbColumns.Storage, _ =>
        {
            ingesting.Set();
            release.Wait();
        });

        Task commit = Task.Run(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot1, Slot(0x11));
        });
        Assert.That(ingesting.Wait(TimeSpan.FromSeconds(30)), Is.True);

        Task<IPersistence.IWriteBatch> next = Task.Run(() => _persistence.CreateWriteBatch(s2, s3, WriteFlags.None));
        Assert.That(next.Wait(TimeSpan.FromMilliseconds(500)), Is.False);

        release.Set();
        commit.Wait();
        using (IPersistence.IWriteBatch batch = next.Result)
        {
            batch.SetStorage(Addr, Slot2, Slot(0x22));
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(s3));
            AssertSlot(reader, Slot1, Slot(0x11));
            AssertSlot(reader, Slot2, Slot(0x22));
        }
    }

    [Test]
    public void Process_exit_cancels_the_headroom_wait()
    {
        IProcessExitSource exitSource = Substitute.For<IProcessExitSource>();
        exitSource.Token.Returns(new CancellationToken(canceled: true));
        FaultingColumnsDb faulting = WrapWithFaults(exitSource);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, State(1, 1), WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        Assert.That(faulting.HeadroomWaitTokens, Is.Not.Empty);
        Assert.That(faulting.HeadroomWaitTokens.All(static t => t.IsCancellationRequested), Is.True);
    }

    [Test]
    public void Headroom_wait_runs_before_the_ingests_of_a_persist_and_not_after_its_commit()
    {
        const int ColumnCount = 6;
        FaultingColumnsDb faulting = WrapWithFaults();
        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(200));
        }

        IEnumerable<string> persist = Enumerable.Repeat("WaitForIngestCompactionHeadroom", ColumnCount)
            .Concat(Enumerable.Repeat("IngestStagedFiles", ColumnCount));
        Assert.That(faulting.IngestCalls, Is.EqualTo(persist.Concat(persist)));
    }

    [Test]
    public void Ingest_corruption_fast_shuts_down_and_schedules_a_repair_only_for_the_live_db(
        [Values] bool corruptionNamesStagedFile)
    {
        _db.Dispose();
        ObservableRocksDbFactory observable = CreateFactory();
        _db = OpenDb(deleteOnStart: true, observable);
        _persistence.Dispose();
        _persistence = new ObservablePersistence(_db, LimboLogs.Instance, new FlatDbConfig { PersistViaSstIngestion = true });
        _db.GetColumnDb(FlatDbColumns.Account).Set(ValueKeccak.Compute("db-generated"u8).ToByteArray(), [0x01]);
        _db.Flush();
        string dbGeneratedSst = Path.Combine(_dbPath, "db-generated-sst-copy");
        File.Copy(Directory.GetFiles(_dbPath, "*.sst")[0], dbGeneratedSst);

        StateId s1 = State(1, 1);
        StateId s2 = State(2, 2);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.PreGenesis, s1, WriteFlags.None))
        {
            batch.SetAccount(Addr, new Account(100));
        }

        WrapWithFaults().FailIngest(FlatDbColumns.Account, files =>
        {
            foreach (string file in files)
            {
                if (corruptionNamesStagedFile) File.WriteAllBytes(file, [1, 2, 3]);
                else File.Copy(dbGeneratedSst, file, overwrite: true);
            }
        });

        Assert.That(() =>
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(s1, s2, WriteFlags.None);
            batch.SetAccount(Addr, new Account(200));
            batch.SetStorage(Addr, Slot1, Slot(0x11));
        }, Throws.InstanceOf<RocksDbException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observable.FatalShutdownCount, Is.EqualTo(1));
            // Ingestion also flushes the memtable and reads live SST metadata, so corruption raised there is the
            // live DB's unless the message names a staged file - and only the live DB's is worth repairing.
            Assert.That(
                Directory.GetFiles(_dbPath, "corrupt.marker", SearchOption.AllDirectories),
                corruptionNamesStagedFile ? Is.Empty : Is.Not.Empty);
        }
    }

    /// <summary>Counts the fatal shutdowns of the databases it opens instead of exiting the test process.</summary>
    private sealed class ObservableRocksDbFactory(
        IRocksDbConfigFactory rocksDbConfigFactory,
        IDbConfig dbConfig,
        HyperClockCacheWrapper sharedCache,
        System.IO.Abstractions.IFileSystem fileSystem,
        ILogManager logManager,
        string basePath)
        : RocksDbFactory(rocksDbConfigFactory, dbConfig, sharedCache, fileSystem, logManager, basePath)
    {
        public int FatalShutdownCount { get; private set; }

        protected override void FatalShutdown() => FatalShutdownCount++;
    }
}
