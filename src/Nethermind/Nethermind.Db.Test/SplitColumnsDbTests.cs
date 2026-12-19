// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Db.Test;

[TestFixture]
public class SplitColumnsDbTests
{
    public enum Columns
    {
        Metadata,
        Light,
        Heavy,
    }

    private static readonly byte[] Key = [0x11, 0x22];
    private static readonly Columns[] HeavyColumns = [Columns.Heavy];

    [Test]
    public void Heavy_columns_live_in_the_heavy_store([Values] bool skipWal)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        IColumnsDb<Columns> main = Open(directory.Path, "main");
        IColumnsDb<Columns> heavy = Open(directory.Path, "heavy");
        using SplitColumnsDb<Columns> db = SplitColumnsDb<Columns>.Open(main, heavy, HeavyColumns, Columns.Metadata);

        Write(db, 1, skipWal ? WriteFlags.DisableWAL : WriteFlags.None);

        using IColumnDbSnapshot<Columns> snapshot = db.CreateSnapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(heavy.GetColumnDb(Columns.Heavy).Get(Key), Is.EqualTo(new byte[] { 1 }));
            Assert.That(main.GetColumnDb(Columns.Heavy).Get(Key), Is.Null);
            Assert.That(main.GetColumnDb(Columns.Light).Get(Key), Is.EqualTo(new byte[] { 1 }));
            Assert.That(snapshot.GetColumn(Columns.Heavy).Get(Key), Is.EqualTo(new byte[] { 1 }));
            Assert.That(snapshot.GetColumn(Columns.Light).Get(Key), Is.EqualTo(new byte[] { 1 }));
        }
    }

    [Test]
    public void Reopen_rolls_forward_a_heavy_half_lost_in_a_crash()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using (IColumnsDb<Columns> main = Open(directory.Path, "main"))
        using (IColumnsDb<Columns> heavy = Open(directory.Path, "heavy"))
        {
            DroppingColumnsDb dropping = new(heavy);
            SplitColumnsDb<Columns> db = SplitColumnsDb<Columns>.Open(main, dropping, HeavyColumns, Columns.Metadata);
            Write(db, 1, WriteFlags.None);
            // The process dies after the main half of the second commit is durable, before the heavy half is written.
            dropping.DropWrites = true;
            Write(db, 2, WriteFlags.None);
            Assert.That(heavy.GetColumnDb(Columns.Heavy).Get(Key), Is.EqualTo(new byte[] { 1 }));
        }

        using SplitColumnsDb<Columns> reopened = SplitColumnsDb<Columns>.Open(Open(directory.Path, "main"), Open(directory.Path, "heavy"), HeavyColumns, Columns.Metadata);
        using IColumnDbSnapshot<Columns> snapshot = reopened.CreateSnapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot.GetColumn(Columns.Heavy).Get(Key), Is.EqualTo(new byte[] { 2 }));
            Assert.That(snapshot.GetColumn(Columns.Light).Get(Key), Is.EqualTo(new byte[] { 2 }));
        }

        // The rolled-forward commit is now the heavy store's, so the next one continues from it.
        Write(reopened, 3, WriteFlags.None);
        Assert.That(reopened.GetColumnDb(Columns.Heavy).Get(Key), Is.EqualTo(new byte[] { 3 }));
    }

    [Test]
    public void Refuses_to_split_off_columns_the_main_store_already_holds()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using IColumnsDb<Columns> main = Open(directory.Path, "main");
        using IColumnsDb<Columns> heavy = Open(directory.Path, "heavy");
        main.GetColumnDb(Columns.Heavy).Set(Key, [1]);

        Assert.That(() => SplitColumnsDb<Columns>.Open(main, heavy, HeavyColumns, Columns.Metadata), Throws.InvalidOperationException);
        Assert.That(SplitColumnsDb<Columns>.IsSplit(main, Columns.Metadata), Is.False);
    }

    [Test]
    public void Snapshots_never_see_half_a_durable_commit()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using SplitColumnsDb<Columns> db = SplitColumnsDb<Columns>.Open(Open(directory.Path, "main"), Open(directory.Path, "heavy"), HeavyColumns, Columns.Metadata);
        Write(db, 0, WriteFlags.None);

        using CancellationTokenSource stop = new();
        Task writer = Task.Run(() =>
        {
            for (byte value = 1; !stop.IsCancellationRequested; value++) Write(db, value, WriteFlags.None);
        });

        int torn = 0;
        for (int i = 0; i < 2000; i++)
        {
            using IColumnDbSnapshot<Columns> snapshot = db.CreateSnapshot();
            if (!snapshot.GetColumn(Columns.Light).Get(Key).AsSpan().SequenceEqual(snapshot.GetColumn(Columns.Heavy).Get(Key))) torn++;
        }

        stop.Cancel();
        writer.Wait();
        Assert.That(torn, Is.Zero);
    }

    private static void Write(IColumnsDb<Columns> db, byte value, WriteFlags flags)
    {
        using IColumnsWriteBatch<Columns> batch = db.StartWriteBatch();
        batch.GetColumnBatch(Columns.Light).Set(Key, [value], flags);
        batch.GetColumnBatch(Columns.Heavy).Set(Key, [value], flags);
    }

    private static IColumnsDb<Columns> Open(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        DbConfig dbConfig = new();
        return new RocksDbFactory(
                new RocksDbConfigFactory(dbConfig, new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false),
                dbConfig, new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, path)
            .CreateColumnsDb<Columns>(new DbSettings("Split", path));
    }

    /// <summary>Forwards to a store, but when told to drops its batches unwritten, as a crash before they are written would.</summary>
    private sealed class DroppingColumnsDb(IColumnsDb<Columns> inner) : IColumnsDb<Columns>
    {
        public bool DropWrites { get; set; }

        public IDb GetColumnDb(Columns key) => inner.GetColumnDb(key);
        public System.Collections.Generic.IEnumerable<Columns> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<Columns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void Dispose() { }

        public IColumnsWriteBatch<Columns> StartWriteBatch()
        {
            IColumnsWriteBatch<Columns> batch = inner.StartWriteBatch();
            return DropWrites ? new DroppedBatch(batch) : batch;
        }

        private sealed class DroppedBatch(IColumnsWriteBatch<Columns> inner) : IColumnsWriteBatch<Columns>
        {
            public IWriteBatch GetColumnBatch(Columns key) => inner.GetColumnBatch(key);
            public void Clear() => inner.Clear();

            public void Dispose()
            {
                inner.Clear();
                inner.Dispose();
            }
        }
    }
}
