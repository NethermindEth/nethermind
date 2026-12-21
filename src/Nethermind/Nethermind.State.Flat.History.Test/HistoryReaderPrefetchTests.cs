// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Int256;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.State.Flat.History.Test;

public class HistoryReaderPrefetchTests
{
    private const ulong Watermark = 20;
    private const int AddressCount = 300;
    private const int SlotsPerAddress = 3;

    // Rows at blocks 1..15, every key with its own mix of changes, deletions and gaps; some keys never change.
    [Test]
    public void Prefetched_answers_match_single_reads([Values] bool windowed, [Values] bool rocks)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        using SnapshotableMemColumnsDb<FlatHistoryColumns> memHistory = new();
        using ColumnsDb<FlatHistoryColumns>? rocksHistory = rocks ? RocksHistoryTestDb.CreateColumns(directory.Path) : null;
        IColumnsDb<FlatHistoryColumns> history = rocksHistory is null ? memHistory : rocksHistory;
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(history, CreateConfig(windowed));

        Address[] addresses = new Address[AddressCount];
        StorageCell[] slots = new StorageCell[AddressCount * SlotsPerAddress];
        Random random = new(42);
        for (int i = 0; i < addresses.Length; i++)
        {
            addresses[i] = new Address(Keccak.Compute(BitConverter.GetBytes(i)).Bytes[..Address.Size]);
            for (int s = 0; s < SlotsPerAddress; s++) slots[i * SlotsPerAddress + s] = new StorageCell(addresses[i], (UInt256)s);
            Record(history, db, windowed, random, addresses[i]);
        }

        if (windowed) HistoryColumnsWriter.SetWatermarkV3(history, Watermark);
        else HistoryColumnsWriter.SetWatermark(history, Watermark);

        HistoryReader single = new(db, history, availability, rowFormat, LimboLogs.Instance);
        HistoryReader prefetched = new(db, history, availability, rowFormat, LimboLogs.Instance);
        for (ulong block = 0; block <= Watermark; block++)
        {
            prefetched.Prefetch(block, addresses, slots, clearsCache: null, useAsyncIo: false, CancellationToken.None);
            foreach (Address address in addresses)
            {
                bool expected = single.TryGetAccount(block, address, out AccountStruct expectedAccount);
                bool actual = prefetched.TryGetAccount(block, address, out AccountStruct actualAccount);
                Assert.That((actual, actualAccount.Nonce, actualAccount.Balance), Is.EqualTo((expected, expectedAccount.Nonce, expectedAccount.Balance)),
                    $"account {address} at {block}");
            }

            foreach (StorageCell cell in slots)
            {
                bool expected = single.TryGetStorage(block, cell.Address, cell.Index, out UInt256 expectedValue);
                bool actual = prefetched.TryGetStorage(block, cell.Address, cell.Index, out UInt256 actualValue);
                Assert.That((actual, actualValue), Is.EqualTo((expected, expectedValue)), $"slot {cell} at {block}");
            }
        }
    }

    [Test]
    public void Prefetched_answers_are_served_from_the_read_cache([Values] bool windowed, [Values] bool rocks)
    {
        using TempPath directory = TempPath.GetTempDirectory();
        using SnapshotableMemColumnsDb<FlatDbColumns> db = new();
        using SnapshotableMemColumnsDb<FlatHistoryColumns> memHistory = new();
        using ColumnsDb<FlatHistoryColumns>? rocksHistory = rocks ? RocksHistoryTestDb.CreateColumns(directory.Path) : null;
        IColumnsDb<FlatHistoryColumns> history = rocksHistory is null ? memHistory : rocksHistory;
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(history, CreateConfig(windowed));
        Address address = new("0x0000000000000000000000000000000000000abc");
        RecordAccount(history, windowed, address, 5UL, new Account(5, 500));
        RecordStorage(history, windowed, address, 1, 5UL, [0x55]);
        if (windowed) HistoryColumnsWriter.SetWatermarkV3(history, Watermark);
        else HistoryColumnsWriter.SetWatermark(history, Watermark);

        HistoryReader reader = new(db, history, availability, rowFormat, LimboLogs.Instance);
        reader.Prefetch(windowed ? 4UL : 6UL, [address], [new StorageCell(address, 1)], clearsCache: null, useAsyncIo: false, CancellationToken.None);
        // A row the prefetch did not see; a read that went to the store would return it.
        RecordAccount(history, windowed, address, windowed ? 5UL : 6UL, new Account(9, 900));
        RecordStorage(history, windowed, address, 1, windowed ? 5UL : 6UL, [0x99]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetAccount(windowed ? 4UL : 6UL, address, out AccountStruct account) ? account.Nonce : 0, Is.EqualTo(5UL));
            Assert.That(reader.TryGetStorage(windowed ? 4UL : 6UL, address, 1, out UInt256 value) ? value : default, Is.EqualTo((UInt256)0x55));
        }
    }

    private static FlatDbConfig CreateConfig(bool windowed) => windowed
        ? new FlatDbConfig { Layout = FlatLayout.Flat, HistoryEnabled = true, HistoryRetention = HistoryRetentionMode.Rolling, HistoryRetentionBlocks = 100 }
        : new FlatDbConfig { Layout = FlatLayout.Flat, HistoryEnabled = true };

    private static void Record(IColumnsDb<FlatHistoryColumns> history, IColumnsDb<FlatDbColumns> db, bool windowed, Random random, Address address)
    {
        for (ulong block = 1; block <= 15; block++)
        {
            if (random.Next(4) == 0)
                RecordAccount(history, windowed, address, block, random.Next(5) == 0 ? null : new Account((ulong)random.Next(1000), (UInt256)random.Next()));

            for (int s = 0; s < SlotsPerAddress; s++)
            {
                if (random.Next(4) != 0) continue;
                RecordStorage(history, windowed, address, (UInt256)s, block, random.Next(5) == 0 ? [] : [(byte)random.Next(1, 256), (byte)random.Next(256)]);
            }
        }

        // An account unchanged above a block reads its live value under the windowed format.
        if (windowed && random.Next(2) == 0) HistoryColumnsWriter.SetPersistedAccount(db, address, new Account(7, 700));

        // A destruct kills earlier slot values without per-slot tombstones under the unwindowed format.
        if (!windowed && random.Next(5) == 0)
        {
            using IColumnsWriteBatch<FlatHistoryColumns> batch = history.StartWriteBatch();
            new StorageClearStore(history.GetColumnDb(FlatHistoryColumns.StorageClears))
                .RecordClear((ulong)random.Next(1, 16), address.ToAccountPath.Bytes, batch.GetColumnBatch(FlatHistoryColumns.StorageClears));
        }
    }

    private static void RecordAccount(IColumnsDb<FlatHistoryColumns> history, bool windowed, Address address, ulong block, Account? account)
    {
        if (windowed) HistoryColumnsWriter.RecordAccountV3(history, address, block, account);
        else HistoryColumnsWriter.RecordAccount(history, address, block, account);
    }

    private static void RecordStorage(IColumnsDb<FlatHistoryColumns> history, bool windowed, Address address, in UInt256 slot, ulong block, byte[] value)
    {
        if (windowed) HistoryColumnsWriter.RecordStorageV3(history, address, slot, block, value);
        else HistoryColumnsWriter.RecordStorage(history, address, slot, block, value);
    }
}
