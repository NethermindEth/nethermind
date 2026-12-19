// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.State.Flat.Test.Persistence;

[TestFixture]
public class SplitStorageInstanceTests
{
    private static readonly FlatDbColumns[] HeavyColumns = [FlatDbColumns.Storage, FlatDbColumns.StorageNodes];

    [Test]
    public void Persistence_over_a_split_db_reads_back_a_block_and_a_sync_batch_after_a_restart()
    {
        using TempPath directory = TempPath.GetTempDirectory();
        StateId block1 = new(1, Keccak.Compute("1"));
        using (IColumnsDb<FlatDbColumns> db = OpenSplit(directory.Path))
        {
            RocksDbPersistence persistence = new(db, LimboLogs.Instance, NullTrieNodeLog.Instance);
            using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
                batch.SetStorage(TestItem.AddressB, 1, 11);
            persistence.Flush();

            using (IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.PreGenesis, block1, WriteFlags.None))
            {
                batch.SetAccount(TestItem.AddressA, new Account(1, 100));
                batch.SetStorage(TestItem.AddressA, 1, 7);
            }
        }

        using IColumnsDb<FlatDbColumns> reopened = OpenSplit(directory.Path);
        RocksDbPersistence reopenedPersistence = new(reopened, LimboLogs.Instance, NullTrieNodeLog.Instance);
        using IPersistence.IPersistenceReader reader = reopenedPersistence.CreateReader();
        UInt256 slotA = 0, slotB = 0;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.CurrentState, Is.EqualTo(block1));
            Assert.That(reader.GetAccount(TestItem.AddressA)!.Balance, Is.EqualTo((UInt256)100));
            Assert.That(reader.TryGetSlot(TestItem.AddressA, 1, ref slotA) && slotA == 7, Is.True);
            Assert.That(reader.TryGetSlot(TestItem.AddressB, 1, ref slotB) && slotB == 11, Is.True);
        }
    }

    private static IColumnsDb<FlatDbColumns> OpenSplit(string directory) =>
        SplitColumnsDb<FlatDbColumns>.Open(Open(directory, "main"), Open(directory, "heavy"), HeavyColumns, FlatDbColumns.Metadata);

    private static IColumnsDb<FlatDbColumns> Open(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        DbConfig dbConfig = new();
        return new RocksDbFactory(
                new RocksDbConfigFactory(dbConfig, new PruningConfig(), new TestHardwareInfo(), LimboLogs.Instance, validateConfig: false),
                dbConfig, new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, path)
            .CreateColumnsDb<FlatDbColumns>(new DbSettings("Flat", path));
    }
}
