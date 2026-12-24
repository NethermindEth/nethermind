// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Persistence;

[TestFixture]
public class ClearColumnsTests
{
    // Regression: the flat snap-sync clear (FlatSnapTrieFactory.EnsureInitialize -> Clear) must keep the
    // on-disk format markers, otherwise a re-synced RLP DB is later misread as legacy raw, leading to a
    // 33-byte slot value being read as raw and overflowing the slot buffer. Only the state metadata resets.
    [Test]
    public void ClearAllColumns_PreservesFormatMarkers_ResetsStateMetadata_AndWipesData()
    {
        using MemColumnsDb<FlatDbColumns> db = new();
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);

        BasePersistence.SetLayout(metadata, FlatLayout.Flat); // writes Layout + SlotEncoding=Rlp
        BasePersistence.SetCurrentState(metadata,
            new StateId(123, new ValueHash256("0x1111111111111111111111111111111111111111111111111111111111111111")));

        byte[] slotKey = Bytes.FromHexString("0x0102");
        db.GetColumnDb(FlatDbColumns.Storage)[slotKey] = Bytes.FromHexString("0xabcdef");
        BasePersistence.WriteSnapCheckpoint(db, [0x01]);
        BasePersistence.WriteTrieLayoutConversion(metadata, FlatTrieLayout.Full);
        Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.False);

        BasePersistence.ClearAllColumns(db);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadLayout(metadata), Is.EqualTo(FlatLayout.Flat));
            Assert.That(BasePersistence.ReadSlotEncoding(metadata), Is.EqualTo(BasePersistence.SlotEncodingRlp));
            Assert.That(BasePersistence.ReadCurrentState(metadata),
                Is.EqualTo(new StateId(ulong.MaxValue, ValueKeccak.EmptyTreeHash)));
            Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.True);
            Assert.That(BasePersistence.ReadSnapCheckpoint(metadata), Is.Null, "a wipe leaves nothing for a snap checkpoint to resume");
            Assert.That(BasePersistence.ReadTrieLayoutConversion(metadata), Is.Null, "a resync writes the recorded layout, leaving nothing to convert");
            Assert.That(db.GetColumnDb(FlatDbColumns.Storage).Get(slotKey), Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> WipeMarkerLifecycleCases()
    {
        foreach ((string name, Func<IColumnsDb<FlatDbColumns>, IPersistence> create) in PersistenceFactories())
        {
            yield return new TestCaseData(create, true, true).SetName($"{name}: sync batch keeps the wipe marker");
            yield return new TestCaseData(create, false, false).SetName($"{name}: persisted state clears the wipe marker");
        }
    }

    private static IEnumerable<(string, Func<IColumnsDb<FlatDbColumns>, IPersistence>)> PersistenceFactories()
    {
        yield return (nameof(RocksDbPersistence), static db => new RocksDbPersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance));
        yield return (nameof(PreimageRocksdbPersistence), static db => new PreimageRocksdbPersistence(db, LimboLogs.Instance, FlatLayout.PreimageFlat, NullTrieNodeLog.Instance));
        yield return (nameof(FlatInTriePersistence), static db => new FlatInTriePersistence(db, LimboLogs.Instance, NullTrieNodeLog.Instance));
    }

    // The sync that follows a wipe never advances the state pointer, so on a restart mid-sync only the wipe marker
    // keeps FlatStateActivationPolicy on flat when a migrated node still holds leftover patricia state. Once a
    // completed sync persists a state pointer, the DB is no longer awaiting its resync.
    [TestCaseSource(nameof(WipeMarkerLifecycleCases))]
    public void Wipe_marker_lasts_until_a_state_pointer_is_persisted(
        Func<IColumnsDb<FlatDbColumns>, IPersistence> create, bool syncBatch, bool expectedWiped)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IPersistence persistence = create(db);
        persistence.Clear();

        StateId to = syncBatch ? StateId.Sync : new StateId(1, ValueKeccak.EmptyTreeHash);
        using (persistence.CreateWriteBatch(syncBatch ? StateId.Sync : StateId.PreGenesis, to)) { }

        using IPersistence.IPersistenceReader reader = persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BasePersistence.ReadWipedForSync(db.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(expectedWiped));
            Assert.That(reader.CurrentState, Is.EqualTo(syncBatch ? StateId.PreGenesis : to));
        }
    }

    private static IEnumerable<TestCaseData> PersistenceCases()
    {
        foreach ((string name, Func<IColumnsDb<FlatDbColumns>, IPersistence> create) in PersistenceFactories())
            yield return new TestCaseData(create).SetArgDisplayNames(name);
    }

    // The format markers are recorded by the first batch a persistence commits, so an aborted first batch must leave
    // them for the next one, along with the wipe marker and the state pointer.
    [TestCaseSource(nameof(PersistenceCases))]
    public void An_aborted_first_batch_records_nothing_and_the_next_batch_records_it_all(Func<IColumnsDb<FlatDbColumns>, IPersistence> create)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        IPersistence persistence = create(db);
        persistence.Clear();
        StateId to = new(1, ValueKeccak.EmptyTreeHash);
        Account account = new(1, 100);

        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, to))
        {
            batch.SetAccount(TestItem.AddressA, account);
            batch.Abort();
        }

        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(StateId.PreGenesis));
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.Null);
            Assert.That(BasePersistence.ReadLayout(metadata), Is.Null);
            Assert.That(BasePersistence.ReadSlotEncoding(metadata), Is.Null);
            Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.True);
        }

        using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, to))
            batch.SetAccount(TestItem.AddressA, account);

        using (IPersistence.IPersistenceReader reader = persistence.CreateReader())
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(to));
            Assert.That(reader.GetAccount(TestItem.AddressA), Is.EqualTo(account));
            Assert.That(BasePersistence.ReadLayout(metadata), Is.Not.Null);
            Assert.That(BasePersistence.ReadSlotEncoding(metadata), Is.EqualTo(BasePersistence.SlotEncodingRlp));
            Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.False);
        }
    }

    // FlatStateActivationPolicy reads "state pointer and wipe marker both present" as an interrupted wipe, so the
    // marker must be the first write, committed before any data column is touched, and the pointer reset the last.
    [Test]
    public void ClearAllColumns_marks_the_wipe_in_the_first_batch_and_resets_current_state_in_the_last()
    {
        // Columns that cannot remove a key range, so the wipe goes key by key.
        using IColumnsDb<FlatDbColumns> inner = new MemColumnsDb<FlatDbColumns>().CreateReadOnly(true);
        BasePersistence.SetCurrentState(inner.GetColumnDb(FlatDbColumns.Metadata),
            new StateId(123, new ValueHash256("0x1111111111111111111111111111111111111111111111111111111111111111")));
        BasePersistence.WriteMigrationCursor(inner.GetColumnDb(FlatDbColumns.Metadata), MigrationCursor.Start);
        // More keys than one batch holds, so several chunks are committed before the pointer reset.
        const int keysPerColumn = 6_000;
        foreach (FlatDbColumns column in new[] { FlatDbColumns.Account, FlatDbColumns.Storage })
        {
            IDb columnDb = inner.GetColumnDb(column);
            for (int i = 0; i < keysPerColumn; i++)
            {
                columnDb[BitConverter.GetBytes(i)] = [1];
            }
        }

        WriteOrderSpyColumnsDb db = new(inner);
        BasePersistence.ClearAllColumns(db);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Events.Count(static e => e == WriteOrderSpyColumnsDb.CommitEvent), Is.GreaterThan(1));
            Assert.That(db.Events.Count(static e => e == nameof(FlatDbColumns.Metadata)), Is.EqualTo(5), "the wipe marker and the snap checkpoint, migration cursor and pending conversion deletions, then the pointer reset");
            Assert.That(db.Events[0], Is.EqualTo(nameof(FlatDbColumns.Metadata)));
            Assert.That(db.Events.IndexOf(WriteOrderSpyColumnsDb.CommitEvent), Is.LessThan(db.Events.LastIndexOf(nameof(FlatDbColumns.Metadata))));
            Assert.That(db.Events.TakeLast(2), Is.EqualTo(new[] { nameof(FlatDbColumns.Metadata), WriteOrderSpyColumnsDb.CommitEvent }));
            Assert.That(BasePersistence.ReadCurrentState(inner.GetColumnDb(FlatDbColumns.Metadata)), Is.EqualTo(StateId.PreGenesis));
            Assert.That(BasePersistence.ReadWipedForSync(inner.GetColumnDb(FlatDbColumns.Metadata)), Is.True);
            Assert.That(BasePersistence.ReadMigrationCursor(inner.GetColumnDb(FlatDbColumns.Metadata)), Is.Null);
        }
    }

    // #13601: deleting key by key takes many minutes on a large DB and leaves its space taken until compaction. The files
    // may only be given back once the wipe is durable, and the keys a tailing iterator still returns are deleted one by one.
    [Test]
    public void ClearAllColumns_drops_each_data_column_in_one_range_and_gives_its_files_back_once_the_wipe_is_durable()
    {
        RangeRemovalSpyColumnsDb db = new();
        IDb metadata = db.GetColumnDb(FlatDbColumns.Metadata);
        BasePersistence.SetLayout(metadata, FlatLayout.Flat);
        BasePersistence.SetCurrentState(metadata,
            new StateId(123, new ValueHash256("0x1111111111111111111111111111111111111111111111111111111111111111")));
        BasePersistence.WriteSnapCheckpoint(db, [0x01]);
        FlatDbColumns[] dataColumns = Enum.GetValues<FlatDbColumns>().Where(static c => c != FlatDbColumns.Metadata).ToArray();
        foreach (FlatDbColumns column in dataColumns)
        {
            db.GetColumnDb(column)[RangeRemovalSpyColumnsDb.LeftoverKey] = [1];
            // As long as the longest flat key, a full storage trie node key.
            db.GetColumnDb(column)[Enumerable.Repeat((byte)0xFF, 54).ToArray()] = [1];
        }

        db.Events.Clear();

        BasePersistence.ClearAllColumns(db);

        string[] expected =
        [
            nameof(FlatDbColumns.Metadata), nameof(FlatDbColumns.Metadata), nameof(FlatDbColumns.Metadata), nameof(FlatDbColumns.Metadata), WriteOrderSpyColumnsDb.CommitEvent,
            .. dataColumns.Select(static c => $"{nameof(IRangeRemovableKeyValueStore.RemoveRange)} {c}"),
            RangeRemovalSpyColumnsDb.SyncWalEvent,
            .. dataColumns.Select(static c => $"{nameof(IRangeRemovableKeyValueStore.ReclaimRange)} {c}"),
            .. dataColumns.Select(static c => c.ToString()),
            nameof(FlatDbColumns.Metadata), WriteOrderSpyColumnsDb.CommitEvent,
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.Events, Is.EqualTo(expected));
            foreach (FlatDbColumns column in dataColumns)
                Assert.That(db.GetColumnDb(column).GetAllKeys(), Is.Empty, column.ToString());
            Assert.That(BasePersistence.ReadLayout(metadata), Is.EqualTo(FlatLayout.Flat));
            Assert.That(BasePersistence.ReadCurrentState(metadata), Is.EqualTo(StateId.PreGenesis));
            Assert.That(BasePersistence.ReadWipedForSync(metadata), Is.True);
            Assert.That(BasePersistence.ReadSnapCheckpoint(metadata), Is.Null);
        }
    }

    /// <summary>
    /// Columns that can remove a key range, recording each range removal, reclaim and WAL sync along with the writes and
    /// commits of its batches. A range removal leaves <see cref="LeftoverKey"/> behind, as a tailing iterator still
    /// returns the keys of a file that could not be given back.
    /// </summary>
    private sealed class RangeRemovalSpyColumnsDb : IColumnsDb<FlatDbColumns>
    {
        public const string SyncWalEvent = "sync WAL";
        public static readonly byte[] LeftoverKey = [0x01];

        private readonly Dictionary<FlatDbColumns, RecordingMemDb> _columns;

        public RangeRemovalSpyColumnsDb() => _columns = Enum.GetValues<FlatDbColumns>().ToDictionary(static c => c, c => new RecordingMemDb(c, Events));

        public List<string> Events { get; } = [];

        public IDb GetColumnDb(FlatDbColumns key) => _columns[key];
        public IEnumerable<FlatDbColumns> ColumnKeys => _columns.Keys;
        public IColumnsWriteBatch<FlatDbColumns> StartWriteBatch() => new RecordingColumnsWriteBatch(new InMemoryColumnWriteBatch<FlatDbColumns>(this), Events);
        public IColumnDbSnapshot<FlatDbColumns> CreateSnapshot() => throw new NotSupportedException();
        public void Flush(bool onlyWal = false) { }
        public void Dispose() { }

        private sealed class RecordingMemDb(FlatDbColumns column, List<string> events) : MemDb, IRangeRemovableKeyValueStore
        {
            void IRangeRemovableKeyValueStore.RemoveRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive)
            {
                events.Add($"{nameof(IRangeRemovableKeyValueStore.RemoveRange)} {column}");
                byte[]? leftover = Get(LeftoverKey);
                RemoveRange(firstKeyInclusive, lastKeyExclusive);
                if (leftover is not null) Set(LeftoverKey, leftover);
            }

            void IRangeRemovableKeyValueStore.ReclaimRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive) =>
                events.Add($"{nameof(IRangeRemovableKeyValueStore.ReclaimRange)} {column}");

            public override void Flush(bool onlyWal = false)
            {
                if (onlyWal) events.Add(SyncWalEvent);
            }
        }
    }

    /// <summary>Records, in order, the column of every write staged through its batches and each batch commit.</summary>
    private sealed class WriteOrderSpyColumnsDb(IColumnsDb<FlatDbColumns> inner) : IColumnsDb<FlatDbColumns>
    {
        public const string CommitEvent = "commit";

        public List<string> Events { get; } = [];

        public IDb GetColumnDb(FlatDbColumns key) => inner.GetColumnDb(key);
        public IEnumerable<FlatDbColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnsWriteBatch<FlatDbColumns> StartWriteBatch() => new RecordingColumnsWriteBatch(inner.StartWriteBatch(), Events);
        public IColumnDbSnapshot<FlatDbColumns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Dispose() => inner.Dispose();
    }

    private sealed class RecordingColumnsWriteBatch(IColumnsWriteBatch<FlatDbColumns> inner, List<string> events) : IColumnsWriteBatch<FlatDbColumns>
    {
        public IWriteBatch GetColumnBatch(FlatDbColumns key) => new RecordingWriteBatch(inner.GetColumnBatch(key), key, events);
        public void Clear() => inner.Clear();

        public void Dispose()
        {
            inner.Dispose();
            events.Add(WriteOrderSpyColumnsDb.CommitEvent);
        }
    }

    private sealed class RecordingWriteBatch(IWriteBatch inner, FlatDbColumns column, List<string> events) : IWriteBatch
    {
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            events.Add(column.ToString());
            inner.Set(key, value, flags);
        }

        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);
        public void Clear() => inner.Clear();

        // The column batches are owned and committed by the columns batch this view was taken from.
        public void Dispose() { }
    }
}
