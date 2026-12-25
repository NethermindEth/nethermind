// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Synchronization;

public class SyncPivotStoreTests
{
    private static SyncConfig CreateSyncConfig() => new()
    {
        FastSync = true,
        PivotNumber = 999,
        PivotHash = TestItem.KeccakA.ToString(),
    };

    [Test]
    public void Loads_pivot_from_db_unless_its_hash_is_zero([Values] bool storedHashIsZero)
    {
        MemDb metadataDb = new();
        Hash256 storedHash = storedHashIsZero ? Hash256.Zero : TestItem.KeccakB;
        new SyncPivotStore(metadataDb, CreateSyncConfig(), LimboLogs.Instance).SyncPivot = (1000, storedHash);

        SyncConfig syncConfig = CreateSyncConfig();
        SyncPivotStore reloaded = new(metadataDb, syncConfig, LimboLogs.Instance);

        (ulong, Hash256?) expectedPivot = storedHashIsZero ? (999UL, TestItem.KeccakA) : (1000UL, TestItem.KeccakB);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reloaded.SyncPivot, Is.EqualTo(expectedPivot));
            Assert.That(syncConfig.MaxAttemptsToUpdatePivot, Is.EqualTo(storedHashIsZero ? ISyncConfig.InfiniteAttempts : 0));
        }
    }

    [Test]
    public void Raises_event_only_when_pivot_changes()
    {
        SyncPivotStore store = new(new MemDb(), CreateSyncConfig(), LimboLogs.Instance);
        List<((ulong, Hash256?) Previous, (ulong, Hash256?) Current)> changes = [];
        store.SyncPivotChanged += (_, args) => changes.Add((args.Previous, args.Current));

        store.SyncPivot = (999, TestItem.KeccakA);
        store.SyncPivot = (1000, TestItem.KeccakB);
        store.SyncPivot = (1000, TestItem.KeccakB);
        store.SyncPivot = (1000, TestItem.KeccakC);

        Assert.That(changes, Is.EqualTo(new ((ulong, Hash256?), (ulong, Hash256?))[]
        {
            ((999, TestItem.KeccakA), (1000, TestItem.KeccakB)),
            ((1000, TestItem.KeccakB), (1000, TestItem.KeccakC)),
        }));
    }
}
