// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Init;
using Nethermind.Init.Modules;
using Nethermind.Init.Steps;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.Test;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using System.IO;
using System.IO.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;

namespace Nethermind.State.Flat.History.Test;

[TestFixture]
public class HistoryWriterTests
{
    private const bool RlpWrapSlots = true;

    private static readonly Address AddrA = TestItem.AddressA;
    private static readonly Address AddrB = TestItem.AddressB;
    private static readonly UInt256 Slot1 = 1;
    private static readonly UInt256 Slot2 = 2;

    private SnapshotableMemColumnsDb<FlatDbColumns> _db = null!;
    private SnapshotableMemColumnsDb<FlatHistoryColumns> _historyColumns = null!;
    private ResourcePool _resourcePool = null!;
    private FlatTestContainer _tier = null!;
    private SnapshotRepository _repository = null!;
    private HistoryWriter _writer = null!;
    private HistoryReader _reader = null!;
    private HistoryAvailability _availability = null!;
    private HistoryRowFormat _rowFormat = null!;
    private HistoryStore _accountHistory = null!;
    private HistoryStore _storageHistory = null!;

    [SetUp]
    public void SetUp()
    {
        _db = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _historyColumns = new SnapshotableMemColumnsDb<FlatHistoryColumns>();
        _resourcePool = new ResourcePool(new FlatDbConfig { CompactSize = 16 });
        _tier = new FlatTestContainer(new FlatDbConfig { CompactSize = 16 });
        _repository = _tier.Repository;
        FlatDbConfig config = new() { HistoryEnabled = true };
        (_availability, _rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, config);
        _writer = new HistoryWriter(_db, _historyColumns, config, _availability, _rowFormat, LimboLogs.Instance, commitments: null);
        _reader = new HistoryReader(_db, _historyColumns, _availability, _rowFormat, LimboLogs.Instance);
        _accountHistory = new HistoryStore(_historyColumns.GetColumnDb(FlatHistoryColumns.AccountHistory), LimboLogs.Instance.GetClassLogger<HistoryStore>());
        _storageHistory = new HistoryStore(_historyColumns.GetColumnDb(FlatHistoryColumns.StorageHistory), LimboLogs.Instance.GetClassLogger<HistoryStore>());
    }

    [TearDown]
    public void TearDown()
    {
        _tier.Dispose();
        _db.Dispose();
        _historyColumns.Dispose();
    }

    [TestCase(0ul, 0ul, ExpectedKind.Absent)]   // before the first change -> absent at that height
    [TestCase(1ul, 100ul, ExpectedKind.Value)]
    [TestCase(2ul, 200ul, ExpectedKind.Value)]
    [TestCase(3ul, 0ul, ExpectedKind.Tombstone)] // deleted
    [TestCase(4ul, 0ul, ExpectedKind.Tombstone)]
    public void Captures_account_value_as_of_block(ulong readBlock, ulong balance, ExpectedKind kind)
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 200))]);
        CommitBlock(2, 3, accountChanges: [(AddrA, null)]);

        _writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        ReadOnlySpan<byte> flatKey = AccountKey(AddrA);
        Span<byte> buffer = stackalloc byte[256];
        int written = _accountHistory.TryGetAt(readBlock, flatKey, buffer);

        using (Assert.EnterMultipleScope())
        {
            switch (kind)
            {
                case ExpectedKind.Absent:
                    Assert.That(written, Is.EqualTo(-1));
                    break;
                case ExpectedKind.Tombstone:
                    Assert.That(written, Is.EqualTo(0));
                    break;
                default:
                    Assert.That(buffer[..written], Is.SequenceEqualTo(EncodedAccount(new Account(readBlock, balance))));
                    break;
            }
        }
    }

    // A walk records a key's rows in descending block order: visiting a block writes the row for the higher block
    // seen before it, and the lowest row is only resolved once the walk connects. Commit per block and a key's upper
    // row is visible while its lower row does not exist, so a read below the watermark seeks upward, finds the upper
    // row, and answers with a value from after the block it asked about. One batch for the walk forbids that, and
    // since nothing partial is ever observable there is no half-written state to assert on instead - the count is it.
    [Test]
    public void A_capture_walk_publishes_every_row_in_one_batch()
    {
        BatchCountingHistoryColumns counting = new(_historyColumns);
        HistoryWriter writer = new(_db, counting, new FlatDbConfig { HistoryEnabled = true }, _availability, _rowFormat, LimboLogs.Instance, commitments: null);

        // The same key at more than one block of the walk is the shape that goes wrong per batch.
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 200))]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 300))]);

        writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        Assert.That(counting.BatchesStarted, Is.EqualTo(1));
    }

    private sealed class BatchCountingHistoryColumns(IColumnsDb<FlatHistoryColumns> inner) : IColumnsDb<FlatHistoryColumns>
    {
        public int BatchesStarted { get; private set; }

        public IColumnsWriteBatch<FlatHistoryColumns> StartWriteBatch()
        {
            BatchesStarted++;
            return inner.StartWriteBatch();
        }

        public IDb GetColumnDb(FlatHistoryColumns key) => inner.GetColumnDb(key);
        public IEnumerable<FlatHistoryColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<FlatHistoryColumns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void SyncWal() => inner.SyncWal();

        // The fixture owns the wrapped database.
        public void Dispose() { }
    }

    [Test]
    public void A_throw_while_resolving_the_pending_rows_publishes_nothing()
    {
        FlatDbConfig config = new() { HistoryEnabled = true, HistoryRetention = HistoryRetentionMode.Rolling, HistoryRetentionBlocks = 100 };
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, config);
        ThrowingHistoryColumns throwing = new(_historyColumns, throwOnAccountWrite: 3);
        HistoryWriter writer = new(_db, throwing, config, availability, rowFormat, LimboLogs.Instance, commitments: null);
        writer.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 200))]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 300))]);

        Assert.Throws<InvalidOperationException>(() => writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None));

        HistoryStoreV3 accountHistory = new(_historyColumns.GetColumnDb(FlatHistoryColumns.AccountHistory));
        Span<byte> buffer = stackalloc byte[256];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(throwing.AccountWrites, Is.EqualTo(3),
                "the walk has to have written its two rows before the throw, or this exercises the walk rather than the resolve");
            Assert.That(accountHistory.TryGetValueBeforeNextChange(0, AccountKey(AddrA), buffer, out _), Is.EqualTo(-1));
            Assert.That(accountHistory.TryGetValueBeforeNextChange(1, AccountKey(AddrA), buffer, out _), Is.EqualTo(-1));
            Assert.That(accountHistory.TryGetValueBeforeNextChange(2, AccountKey(AddrA), buffer, out _), Is.EqualTo(-1));
            Assert.That(writer.LastCapturedBlock, Is.EqualTo(0UL));
        }
    }

    [Test]
    public void A_walk_whose_batch_fails_to_publish_leaves_nothing_pending_for_the_retry()
    {
        FlatDbConfig config = new() { HistoryEnabled = true, HistoryRetention = HistoryRetentionMode.Rolling, HistoryRetentionBlocks = 100 };
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, config);
        PublishFailsOnceHistoryColumns failing = new(_historyColumns);
        HistoryWriter writer = new(_db, failing, config, availability, rowFormat, LimboLogs.Instance, commitments: null);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        using SnapshotableMemColumnsDb<FlatHistoryColumns> cleanColumns = new();
        (HistoryAvailability cleanAvailability, HistoryRowFormat cleanRowFormat) = HistoryColumnsWriter.CreateSharedFormat(cleanColumns, config);
        HistoryWriter clean = new(_db, cleanColumns, config, cleanAvailability, cleanRowFormat, LimboLogs.Instance, commitments: null);
        clean.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))], storageChanges: [(AddrA, Slot1, 1)]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 200)), (AddrB, new Account(1, 1))], storageChanges: [(AddrA, Slot1, 2), (AddrA, Slot2, 7)]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 300))], storageChanges: [(AddrA, Slot1, 3)]);

        failing.FailNextPublish = true;
        Assert.That(() => writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None), Throws.InstanceOf<IOException>(),
            "precondition: the walk fails while publishing its batch");
        writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);
        clean.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            foreach (FlatHistoryColumns column in (ReadOnlySpan<FlatHistoryColumns>)[FlatHistoryColumns.AccountHistory, FlatHistoryColumns.StorageHistory])
            {
                Assert.That(_historyColumns.GetColumnDb(column).GetAll(ordered: true), Is.Not.Empty, $"precondition: the retry wrote {column} rows");
                Assert.That(_historyColumns.GetColumnDb(column).GetAll(ordered: true), Is.EqualTo(cleanColumns.GetColumnDb(column).GetAll(ordered: true)).Using<KeyValuePair<byte[], byte[]>>(
                        static (left, right) => left.Key.AsSpan().SequenceEqual(right.Key) && left.Value.AsSpan().SequenceEqual(right.Value)),
                    $"{column}: a key the failed walk tracked must not reach the retry's rows");
            }
        }
    }

    private sealed class PublishFailsOnceHistoryColumns(IColumnsDb<FlatHistoryColumns> inner) : IColumnsDb<FlatHistoryColumns>
    {
        public bool FailNextPublish { get; set; }

        public IColumnsWriteBatch<FlatHistoryColumns> StartWriteBatch() => new Batch(this, inner.StartWriteBatch());

        public IDb GetColumnDb(FlatHistoryColumns key) => inner.GetColumnDb(key);
        public IEnumerable<FlatHistoryColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<FlatHistoryColumns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void SyncWal() => inner.SyncWal();
        public void Dispose() { }

        private sealed class Batch(PublishFailsOnceHistoryColumns owner, IColumnsWriteBatch<FlatHistoryColumns> inner) : IColumnsWriteBatch<FlatHistoryColumns>
        {
            public IWriteBatch GetColumnBatch(FlatHistoryColumns key) => inner.GetColumnBatch(key);

            public void Clear() => inner.Clear();

            public void Dispose()
            {
                if (!owner.FailNextPublish)
                {
                    inner.Dispose();
                    return;
                }

                owner.FailNextPublish = false;
                inner.Clear();
                inner.Dispose();
                throw new IOException("the disk is full");
            }
        }
    }

    private sealed class ThrowingHistoryColumns(IColumnsDb<FlatHistoryColumns> inner, int throwOnAccountWrite) : IColumnsDb<FlatHistoryColumns>
    {
        public int AccountWrites { get; private set; }

        public IColumnsWriteBatch<FlatHistoryColumns> StartWriteBatch() => new Batch(this, inner.StartWriteBatch());

        public IDb GetColumnDb(FlatHistoryColumns key) => inner.GetColumnDb(key);
        public IEnumerable<FlatHistoryColumns> ColumnKeys => inner.ColumnKeys;
        public IColumnDbSnapshot<FlatHistoryColumns> CreateSnapshot() => inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => inner.Flush(onlyWal);
        public void SyncWal() => inner.SyncWal();
        public void Dispose() { }

        private void CountAccountWrite()
        {
            if (++AccountWrites == throwOnAccountWrite) throw new InvalidOperationException("account history write failed");
        }

        private sealed class Batch(ThrowingHistoryColumns owner, IColumnsWriteBatch<FlatHistoryColumns> inner) : IColumnsWriteBatch<FlatHistoryColumns>
        {
            public IWriteBatch GetColumnBatch(FlatHistoryColumns key) => key == FlatHistoryColumns.AccountHistory
                ? new CountingBatch(owner, inner.GetColumnBatch(key))
                : inner.GetColumnBatch(key);

            public void Clear() => inner.Clear();
            public void Dispose() => inner.Dispose();
        }

        private sealed class CountingBatch(ThrowingHistoryColumns owner, IWriteBatch inner) : IWriteBatch
        {
            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
            {
                owner.CountAccountWrite();
                inner.Set(key, value, flags);
            }

            public void PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None)
            {
                owner.CountAccountWrite();
                inner.PutSpan(key, value, flags);
            }

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);
            public void Clear() => inner.Clear();
            public void Dispose() => inner.Dispose();
        }
    }

    [TestCase(0ul, null)]
    [TestCase(1ul, "0a")]
    [TestCase(2ul, "0bbb")]
    [TestCase(3ul, "", true)]
    [TestCase(4ul, "", true)]
    public void Captures_storage_value_as_of_block(ulong readBlock, string? expectedHex, bool expectTombstone = false)
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, Slot(0x0a))]);
        CommitBlock(1, 2, storageChanges: [(AddrA, Slot1, Slot(0x0b, 0xbb))]);
        CommitBlock(2, 3, storageChanges: [(AddrA, Slot1, null)]);

        _writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        ReadOnlySpan<byte> flatKey = StorageKey(AddrA, Slot1);
        Span<byte> buffer = stackalloc byte[64];
        int written = _storageHistory.TryGetAt(readBlock, flatKey, buffer);

        using (Assert.EnterMultipleScope())
        {
            if (expectedHex is null)
            {
                Assert.That(written, Is.EqualTo(-1));
            }
            else if (expectTombstone)
            {
                Assert.That(written, Is.EqualTo(0));
            }
            else
            {
                Assert.That(written, Is.GreaterThan(0));
                Assert.That(buffer[..written], Is.SequenceEqualTo(EncodedSlot(Convert.FromHexString(expectedHex))));
            }
        }
    }

    [Test]
    public void Recorded_bytes_match_the_flat_encoders()
    {
        SeedGenesisFloor();
        Account account = new(7, 4242);
        UInt256 slot = Slot(0xde, 0xad, 0xbe, 0xef);
        CommitBlock(0, 1, accountChanges: [(AddrB, account)], storageChanges: [(AddrB, Slot2, slot)]);

        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        Span<byte> buffer = stackalloc byte[256];
        int accountWritten = _accountHistory.TryGetAt(1, AccountKey(AddrB), buffer);
        byte[] accountBytes = buffer[..accountWritten].ToArray();

        int slotWritten = _storageHistory.TryGetAt(1, StorageKey(AddrB, Slot2), buffer);
        byte[] slotBytes = buffer[..slotWritten].ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accountBytes, Is.EqualTo(EncodedAccount(account)));
            Assert.That(slotBytes, Is.EqualTo(EncodedSlot(slot.ToBigEndian().AsSpan())));
        }
    }

    [Test]
    public void CaptureUpTo_is_resumable_and_skips_already_captured_blocks()
    {
        SeedGenesisFloor();
        Account atBlock1 = new(1, 11);
        Account atBlock2 = new(2, 22);
        CommitBlock(0, 1, accountChanges: [(AddrA, atBlock1)]);
        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        CommitBlock(1, 2, accountChanges: [(AddrA, atBlock2)]);
        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Span<byte> buffer = stackalloc byte[256];
        ReadOnlySpan<byte> flatKey = AccountKey(AddrA);
        byte[] read1 = buffer[.._accountHistory.TryGetAt(1, flatKey, buffer)].ToArray();
        byte[] read2 = buffer[.._accountHistory.TryGetAt(2, flatKey, buffer)].ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(2));
            Assert.That(read1, Is.EqualTo(EncodedAccount(atBlock1)));
            Assert.That(read2, Is.EqualTo(EncodedAccount(atBlock2)));
        }
    }

    [TestCase(0ul, 0ul)]   // before any change -> absent
    [TestCase(1ul, 100ul)] // created
    [TestCase(2ul, 0ul)]   // self-destructed -> absent
    [TestCase(3ul, 300ul)] // re-created
    [TestCase(4ul, 300ul)] // still present afterwards
    public void Account_selfdestruct_then_recreate_reads_per_height(ulong readBlock, ulong expectedBalance)
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, null)]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 300))]);

        _writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        bool found = _reader.TryGetAccount(readBlock, AddrA, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            if (expectedBalance == 0)
            {
                Assert.That(found, Is.False);
            }
            else
            {
                Assert.That(found, Is.True);
                Assert.That(account.Balance, Is.EqualTo((UInt256)expectedBalance));
            }
        }
    }

    [TestCase(0ul, null, false, false)]
    [TestCase(1ul, "0a", false, false)]
    [TestCase(2ul, null, false, false)]
    [TestCase(3ul, "0c", false, false)]
    [TestCase(4ul, "0c", false, false)]
    [TestCase(0ul, null, true, false)]
    [TestCase(1ul, "0a", true, false)]
    [TestCase(2ul, null, true, false)]
    [TestCase(3ul, "0c", true, false)]
    [TestCase(4ul, "0c", true, false)]
    [TestCase(0ul, null, true, true)]
    [TestCase(1ul, "0a", true, true)]
    [TestCase(2ul, null, true, true)]
    [TestCase(3ul, "0c", true, true)]
    [TestCase(4ul, "0c", true, true)]
    public void Storage_killed_then_rewritten_reads_per_height(ulong readBlock, string? expectedHex, bool viaSelfDestruct, bool killBlockConverted)
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        if (viaSelfDestruct)
            CommitBlock(1, 2, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        else
            CommitBlock(1, 2, storageChanges: [(AddrA, Slot1, null)]);
        CommitBlock(2, 3, storageChanges: [(AddrA, Slot1, HistorySlot(0x0c))]);
        if (killBlockConverted) ConvertToPersistedTier(2);

        _writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        AssertStorageAt(readBlock, Slot1, expectedHex);
    }

    [Test]
    public void Storage_untouched_after_selfdestruct_reads_empty_while_rewritten_slot_reads_new_value()
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a)), (AddrA, Slot2, HistorySlot(0x0b))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(1, 100))], storageChanges: [(AddrA, Slot1, HistorySlot(0x0c))]);

        _writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            AssertStorageAt(3, Slot1, "0c");
            AssertStorageAt(3, Slot2, null); // never re-written after the destruct -> dead
        }
    }

    [Test]
    public void Storage_destructed_and_rewritten_in_same_block_reads_the_rewrite()
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        CommitBlock(1, 2, storageChanges: [(AddrA, Slot1, HistorySlot(0x0b))], selfDestructs: [(AddrA, false)]);

        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            AssertStorageAt(1, Slot1, "0a");
            AssertStorageAt(2, Slot1, "0b");
            AssertStorageAt(3, Slot1, "0b");
        }
    }

    [Test]
    public void Selfdestruct_of_account_without_persisted_storage_records_no_clear()
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        CommitBlock(1, 2, selfDestructs: [(AddrA, true)]);

        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        AssertStorageAt(3, Slot1, "0a");
    }

    [Test]
    public void Empty_account_round_trips_as_present_not_tombstone()
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(0UL, UInt256.Zero))]);

        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        bool found = _reader.TryGetAccount(1, AddrA, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(account.Nonce, Is.EqualTo(0UL));
            Assert.That(account.Balance, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Genesis_allocations_are_captured_and_readable_at_later_blocks()
    {
        CommitGenesis(
            accountChanges: [(AddrA, new Account(0UL, 1000))],
            storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        CommitBlock(0, 1, accountChanges: [(AddrB, new Account(1, 1))]);
        CommitBlock(1, 2, accountChanges: [(AddrB, new Account(2, 2))]);

        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        bool atGenesis = _reader.TryGetAccount(0, AddrA, out AccountStruct genesisAccount);
        bool atLater = _reader.TryGetAccount(2, AddrA, out AccountStruct laterAccount);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_reader.HasHistoryForBlock(0), Is.True);
            Assert.That(atGenesis, Is.True);
            Assert.That(genesisAccount.Balance, Is.EqualTo((UInt256)1000));
            Assert.That(atLater, Is.True, "a genesis allocation never touched again must resolve at a later block");
            Assert.That(laterAccount.Balance, Is.EqualTo((UInt256)1000));
            AssertStorageAt(2, Slot1, "0a");
        }
    }

    [Test]
    public void Capture_that_cannot_connect_leaves_watermark_unadvanced()
    {
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 2))]);

        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(0UL));
            Assert.That(_reader.HasHistoryForBlock(1), Is.False);
            Assert.That(_reader.HasHistoryForBlock(2), Is.False);
        }
    }

    [Test]
    public void Recapture_after_restart_is_idempotent_and_extends_from_watermark()
    {
        SeedGenesisFloor();
        Account atBlock1 = new(1, 11);
        Account atBlock2 = new(2, 22);
        CommitBlock(0, 1, accountChanges: [(AddrA, atBlock1)]);
        CommitBlock(1, 2, accountChanges: [(AddrA, atBlock2)]);
        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        HistoryWriter restarted = new(_db, _historyColumns, new FlatDbConfig { HistoryEnabled = true }, _availability, _rowFormat, LimboLogs.Instance, commitments: null);
        restarted.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Account atBlock3 = new(3, 33);
        CommitBlock(2, 3, accountChanges: [(AddrA, atBlock3)]);
        restarted.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        Span<byte> buffer = stackalloc byte[256];
        ReadOnlySpan<byte> flatKey = AccountKey(AddrA);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted.LastCapturedBlock, Is.EqualTo(3));
            Assert.That(buffer[.._accountHistory.TryGetAt(1, flatKey, buffer)], Is.SequenceEqualTo(EncodedAccount(atBlock1)));
            Assert.That(buffer[.._accountHistory.TryGetAt(2, flatKey, buffer)], Is.SequenceEqualTo(EncodedAccount(atBlock2)));
            Assert.That(buffer[.._accountHistory.TryGetAt(3, flatKey, buffer)], Is.SequenceEqualTo(EncodedAccount(atBlock3)));
        }
    }

    // A walk that does not connect must leave the column as it found it. Publishing what it accumulated is the row
    // set the single batch exists to prevent: a key's upper row is written while visiting a lower block, its lowest
    // row only once the walk connects, so half a walk answers reads below the watermark with a value from after the
    // block they asked about - and the refusal paths disable capture, so nothing would ever come back to correct it.
    [Test]
    public void An_unconnected_walk_publishes_nothing()
    {
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 2))]);

        // No seed, so the walk can reach neither a watermark nor PreGenesis and refuses to connect.
        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Span<byte> buffer = stackalloc byte[256];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(0UL));
            Assert.That(_accountHistory.TryGetAt(1, AccountKey(AddrA), buffer), Is.EqualTo(-1));
            Assert.That(_accountHistory.TryGetAt(2, AccountKey(AddrA), buffer), Is.EqualTo(-1));
            Assert.DoesNotThrow(() => _ = new HistoryReader(_db, _historyColumns, _availability, _rowFormat, LimboLogs.Instance));
        }
    }

    [Test]
    public void Capture_health_requires_a_proven_capture()
    {
        Assert.That(_writer.CaptureHealthy, Is.False, "no capture has run yet");

        SeedGenesisFloor();
        Assert.That(_writer.CaptureHealthy, Is.False, "the seed alone must not report health");

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        Assert.That(_writer.CaptureHealthy, Is.True, "a completed capture proves the pipeline runs");
    }

    [Test]
    public void Capture_of_an_already_covered_head_proves_health()
    {
        SeedGenesisFloor();

        _writer.CaptureUpTo(StateAt(0), _repository, CancellationToken.None);

        Assert.That(_writer.CaptureHealthy, Is.True, "a persist at a head the watermark already covers is backed by what is on disk");
    }

    [Test]
    public void Capture_of_a_covered_head_at_a_pivot_floor_proves_health()
    {
        (HistoryWriter writer, _) = CreateWindowedPair(retentionBlocks: 1000);
        writer.SeedPivot(100, StateAt(100).StateRoot);

        writer.CaptureUpTo(StateAt(100), _repository, CancellationToken.None);

        Assert.That(writer.CaptureHealthy, Is.True, "at the published floor the persisted flat column backs every read, so the covered head is proof");
    }

    [Test]
    public void Reorged_capture_at_the_connect_point_refuses_to_advance_the_watermark()
    {
        int disabled = 0;
        _writer.CaptureDisabled += () => disabled++;
        SeedGenesisFloor();
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 11))]);
        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        Assert.That(_writer.LastCapturedBlock, Is.EqualTo(1UL));

        Span<byte> reorgedRoot = stackalloc byte[32];
        reorgedRoot[0] = 0xde;
        reorgedRoot[1] = 0xad;
        StateId reorgedParent = new(1, new ValueHash256(reorgedRoot));
        Snapshot snapshot = _resourcePool.CreateSnapshot(reorgedParent, StateAt(2), ResourcePool.Usage.ReadOnlyProcessingEnv);
        snapshot.Content.Accounts[AddrB] = new Account(2, 22);
        Assert.That(_repository.TryAdd(snapshot, SnapshotTier.InMemoryBase), Is.True);
        _repository.AddStateId(StateAt(2));

        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(1UL), "the watermark must not advance over a reorged capture");
            Assert.That(_reader.HasHistoryForBlock(2), Is.False);
            Assert.That(_writer.CaptureHealthy, Is.False, "capture must self-disable so dependants stop relying on it");
            Assert.That(disabled, Is.EqualTo(1), "a reorg refusal must not report an unconnected walk a second time");
        }
    }

    [Test]
    public void CaptureUpTo_WhenSnapshotIsMissing_ReportsObservedGap()
    {
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsError.Returns(true);
        ILogger wrappedLogger = new(logger);
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<HistoryWriter>().Returns(wrappedLogger);
        FlatDbConfig config = new() { HistoryEnabled = true };
        HistoryWriter writer = new(_db, _historyColumns, config, _availability, _rowFormat, logManager, commitments: null);
        SeedGenesisFloor();

        writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        logger.Received(1).Error(Arg.Is<string>(message =>
            message.Contains("a required per-block snapshot was unavailable")
            && !message.Contains("pruned before history was enabled")), Arg.Any<Exception?>());
        Assert.That(writer.CaptureHealthy, Is.False);
    }

    [Test]
    public void CaptureUpTo_WhenTierDiagnosticsThrow_DisablesCaptureOnce()
    {
        SeedGenesisFloor();
        ISnapshotRepository repository = Substitute.For<ISnapshotRepository>();
        repository.GetStatesAtBlockNumber(Arg.Any<ulong>()).Throws(new ObjectDisposedException("repository"));
        int disabled = 0;
        _writer.CaptureDisabled += () => disabled++;

        _writer.CaptureUpTo(StateAt(2), repository, CancellationToken.None);
        _writer.CaptureUpTo(StateAt(2), repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(disabled, Is.EqualTo(1), "diagnostic failures must not prevent one-shot degradation");
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(0UL), "the incomplete walk must not advance history");
            Assert.That(_writer.CaptureHealthy, Is.False, "a missing ancestry must disable capture");
        }
    }

    [Test]
    public void Repeated_capture_failures_trip_the_breaker_and_let_persistence_resume()
    {
        SeedGenesisFloor();
        ISnapshotRepository failing = Substitute.For<ISnapshotRepository>();
        failing.TryLeaseInMemoryState(default, default, out _).ThrowsForAnyArgs(new IOException("disk failure"));

        for (int i = 0; i < 16; i++)
        {
            Assert.Throws<IOException>(() => _writer.CaptureUpTo(StateAt(2), failing, CancellationToken.None),
                $"failure {i + 1} must still abort the persist for a retry");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.DoesNotThrow(() => _writer.CaptureUpTo(StateAt(3), failing, CancellationToken.None),
                "after the breaker trips capture must be skipped so persistence can resume");
            Assert.That(_writer.CaptureHealthy, Is.False);
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(0UL), "reads above the frozen watermark fail closed");
        }
    }

    [Test]
    public void Successful_capture_raises_watermark_advanced()
    {
        SeedGenesisFloor();
        ulong advancedTo = 0;
        _writer.WatermarkAdvanced += w => advancedTo = w;

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        Assert.That(advancedTo, Is.EqualTo(1UL));
    }

    [Test]
    public void Watermark_advanced_handler_failure_is_contained()
    {
        SeedGenesisFloor();
        _writer.WatermarkAdvanced += _ => throw new InvalidOperationException("handler failure");

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);

        Assert.DoesNotThrow(() => _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None));
        Assert.That(_writer.LastCapturedBlock, Is.EqualTo(1UL));
    }

    [Test]
    public void Breaker_trip_raises_capture_disabled_once()
    {
        SeedGenesisFloor();
        ISnapshotRepository failing = Substitute.For<ISnapshotRepository>();
        failing.TryLeaseInMemoryState(default, default, out _).ThrowsForAnyArgs(new IOException("disk failure"));
        int disabled = 0;
        _writer.CaptureDisabled += () => disabled++;

        for (int i = 0; i < 16; i++)
        {
            Assert.Throws<IOException>(() => _writer.CaptureUpTo(StateAt(2), failing, CancellationToken.None));
        }
        Assert.That(disabled, Is.EqualTo(1), "the trip must notify exactly once");

        Assert.DoesNotThrow(() => _writer.CaptureUpTo(StateAt(3), failing, CancellationToken.None));
        Assert.That(disabled, Is.EqualTo(1), "skipped captures after the trip must not re-notify");
    }

    [Test]
    public void Capture_disabled_handler_failure_is_contained()
    {
        SeedGenesisFloor();
        ISnapshotRepository failing = Substitute.For<ISnapshotRepository>();
        failing.TryLeaseInMemoryState(default, default, out _).ThrowsForAnyArgs(new IOException("disk failure"));
        _writer.CaptureDisabled += () => throw new InvalidOperationException("handler failure");

        for (int i = 0; i < 16; i++)
        {
            Assert.Throws<IOException>(() => _writer.CaptureUpTo(StateAt(2), failing, CancellationToken.None),
                "the original capture failure must keep propagating, not the handler's");
        }

        Assert.That(_writer.CaptureHealthy, Is.False);
    }

    [Test]
    public void Permanent_gap_disables_further_capture()
    {
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None); // cannot connect: no genesis floor

        CommitBlock(1, 2, accountChanges: [(AddrB, new Account(2, 2))]);
        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Span<byte> buffer = stackalloc byte[256];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(0UL));
            Assert.That(_accountHistory.TryGetAt(2, AccountKey(AddrB), buffer), Is.EqualTo(-1),
                "no rows may be written above a permanent gap");
        }
    }

    [Test]
    public void Capture_binds_block_state_root_for_availability()
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);

        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_reader.IsAvailable(StateAt(1)), Is.True);
            Assert.That(_reader.IsAvailable(new StateId(1, TestItem.KeccakA)), Is.False,
                "a different state root at the same height must not be available (EIP-1898)");
        }
    }

    [Test]
    public void Capture_with_history_disabled_records_nothing()
    {
        FlatDbConfig disabledConfig = new() { HistoryEnabled = false };
        (HistoryAvailability disabledAvailability, HistoryRowFormat disabledRowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, disabledConfig);
        HistoryWriter disabled = new(_db, _historyColumns, disabledConfig, disabledAvailability, disabledRowFormat, LimboLogs.Instance, commitments: null);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))]);

        disabled.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_reader.HasHistoryForBlock(1), Is.False);
            Assert.That(_reader.TryGetAccount(1, AddrA, out _), Is.False);
        }
    }

    [Test]
    public void Windowed_writer_stamps_windowed_format_version_and_it_survives_further_captures()
    {
        (HistoryWriter windowed, _) = CreateWindowedPair(retentionBlocks: 100);
        windowed.SeedGenesis([], StateAt(0).StateRoot);

        Assert.That(HistoryColumnsWriter.GetStampedFormatVersion(_historyColumns), Is.EqualTo((byte?)HistoryAvailability.WindowedFormatVersion),
            "precondition: a windowed writer's seed must stamp the windowed format version");

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        windowed.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 2))]);
        windowed.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Assert.That(HistoryColumnsWriter.GetStampedFormatVersion(_historyColumns), Is.EqualTo((byte?)HistoryAvailability.WindowedFormatVersion),
            "further captures on a windowed writer must never regress the stamp back to the plain format version");
    }

    [Test]
    public void Since_block_writer_captures_nothing_below_the_floor_and_serves_everything_from_it()
    {
        (HistoryWriter writer, HistoryReader reader) = CreateSinceBlockPair(sinceBlock: 3);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 10))]);
        writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 20))]);
        writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);
        Assert.That(writer.CaptureHealthy, Is.False, "below the floor nothing is captured, so no receipt body may be skipped on the promise of deriving it");
        // Capture runs before the caller persists, so the live column holds the previous head at each capture.
        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(2, 20)));
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 30))]);
        writer.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);
        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(3, 30)));
        CommitBlock(3, 4, accountChanges: [(AddrA, new Account(4, 40))]);
        writer.CaptureUpTo(StateAt(4), _repository, CancellationToken.None);
        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(4, 40)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.IsPrunedBelowFloor(2), Is.True, "heights below the first kept block fail closed");
            Assert.That(reader.IsPrunedBelowFloor(3), Is.False, "the first kept block itself is served");
            Assert.That(writer.LastCapturedBlock, Is.EqualTo(4UL), "the watermark follows every persisted head, rows or not");
            Assert.That(writer.CaptureHealthy, Is.True, "the first walk that writes rows proves the capture");
            Assert.That(reader.TryGetAccount(3, AddrA, out AccountStruct atThree), Is.True);
            Assert.That(atThree.Balance, Is.EqualTo((UInt256)30), "the as-of read at the floor resolves through the rows captured above it");
            Assert.That(reader.TryGetAccount(4, AddrA, out AccountStruct atFour), Is.True);
            Assert.That(atFour.Balance, Is.EqualTo((UInt256)40));
        }
    }

    [Test]
    public void Since_block_raised_over_the_published_floor_is_refused()
    {
        CreateSinceBlockPair(sinceBlock: 3);

        Assert.That(() => CreateSinceBlockPair(sinceBlock: 5), Throws.TypeOf<InvalidConfigurationException>(),
            "the floor never moves in this mode, and nothing would reclaim the rows a raise leaves below it");
    }

    [Test]
    public void Since_block_below_a_pivot_floor_keeps_the_pivot_floor()
    {
        (HistoryWriter first, _) = CreateSinceBlockPair(sinceBlock: 3);
        first.SeedPivot(100, StateAt(100).StateRoot);

        (_, HistoryReader reader) = CreateSinceBlockPair(sinceBlock: 3);

        Assert.That(reader.IsPrunedBelowFloor(99), Is.True, "history starts where the node's state starts, at the pivot");
    }

    [Test]
    public void Since_block_seed_pivot_below_the_configured_block_keeps_the_configured_floor()
    {
        (HistoryWriter writer, HistoryReader reader) = CreateSinceBlockPair(sinceBlock: 5);

        writer.SeedPivot(3, StateAt(3).StateRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writer.LastCapturedBlock, Is.EqualTo(3UL), "the state starts at the pivot, so the watermark does");
            Assert.That(reader.IsBelowGlobalFloor(4), Is.True, "the history starts at the configured block, not at the pivot");
            Assert.That(reader.IsBelowGlobalFloor(5), Is.False);
        }
    }

    [Test]
    public void Since_block_below_floor_persists_keep_only_the_latest_marker()
    {
        (HistoryWriter writer, _) = CreateSinceBlockPair(sinceBlock: 5);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 10))]);
        writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 20))]);
        writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasMarker(0), Is.False, "the seed step keys on the watermark, not on this marker");
            Assert.That(HasMarker(1), Is.False, "nothing connects at a marker below the watermark, and nothing would prune it later");
            Assert.That(HasMarker(2), Is.True, "the first real walk connects here");
        }
    }

    [Test]
    public void Since_block_below_floor_persist_voids_the_matched_root_of_the_removed_marker()
    {
        (HistoryWriter writer, HistoryReader reader) = CreateSinceBlockPair(sinceBlock: 5);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 10))]);
        writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        Assert.That(reader.IsCoveredAndRootMatches(StateAt(1)), Is.True, "precondition: the match at block 1 is remembered");

        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 20))]);
        writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasMarker(1), Is.False, "precondition: the marker at block 1 is removed");
            Assert.That(reader.IsCoveredAndRootMatches(StateAt(1)), Is.False, "a remembered match must not outlive its marker");
        }
    }

    [Test]
    public void Seed_pivot_at_the_watermark_voids_the_matched_root_it_overwrites()
    {
        (HistoryWriter writer, HistoryReader reader) = CreateSinceBlockPair(sinceBlock: 5);
        ValueHash256 replacedRoot = TestItem.KeccakA;
        ValueHash256 pivotRoot = TestItem.KeccakB;
        writer.SeedPivot(3, replacedRoot);
        Assert.That(reader.IsCoveredAndRootMatches(new StateId(3, replacedRoot)), Is.True, "precondition: the match at block 3 is remembered");

        writer.SeedPivot(3, pivotRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.IsCoveredAndRootMatches(new StateId(3, replacedRoot)), Is.False, "the overwritten root");
            Assert.That(reader.IsCoveredAndRootMatches(new StateId(3, pivotRoot)), Is.True);
        }
    }

    [Test]
    public void Since_block_seed_pivot_above_captured_history_moves_the_floor_to_the_pivot()
    {
        (HistoryWriter writer, HistoryReader reader) = CreateSinceBlockPair(sinceBlock: 1);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 10))]);
        writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 20))]);
        writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        writer.SeedPivot(10, StateAt(10).StateRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writer.LastCapturedBlock, Is.EqualTo(10UL), "the sync must complete; a refusal here cannot be retried");
            Assert.That(reader.IsPrunedBelowFloor(2), Is.True, "the rows already captured now sit below the floor");
        }
    }

    [Test]
    public void Seed_pivot_raises_every_slice_floor_with_the_general_floor()
    {
        (HistoryWriter writer, _) = CreateSinceBlockPair(sinceBlock: 1);
        HistoryAvailability scopes = new(_historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks));
        scopes.PublishScope(HistoryColumnsWriter.ScopeKeyOf(AddrA), 1);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 10))]);
        writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 20))]);
        writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        writer.SeedPivot(10, StateAt(10).StateRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(scopes.TryGetScopeFloor(HistoryColumnsWriter.ScopeKeyOf(AddrA), out ulong sliceFloor), Is.True);
            Assert.That(sliceFloor, Is.EqualTo(10UL),
                "a restricted read below the pivot would resolve through the live state the sync replaced, so the slice must fail closed there too");
        }
    }

    [Test]
    public void Since_block_over_history_captured_without_a_floor_is_refused()
    {
        (HistoryWriter windowed, _) = CreateWindowedPair(retentionBlocks: 1000);
        windowed.SeedGenesis([], StateAt(0).StateRoot);

        Assert.That(() => CreateSinceBlockPair(sinceBlock: 3), Throws.TypeOf<InvalidConfigurationException>(),
            "a watermark with no floor is another mode's history; a since-block floor published over it would orphan the rows below");
    }

    [Test]
    public void Unwindowed_writer_stamps_the_plain_format_version()
    {
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1))]);
        _writer.SeedGenesis([], StateAt(0).StateRoot);
        _writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        Assert.That(HistoryColumnsWriter.GetStampedFormatVersion(_historyColumns), Is.EqualTo((byte?)HistoryAvailability.FormatVersion),
            "a writer with no window configured must retain today's shipped format version unchanged");
    }

    [Test]
    public void Seeded_genesis_allocations_read_at_every_height()
    {
        _writer.SeedGenesis([new(AddrA, new Account(0, 1000))], StateAt(0).StateRoot);

        bool atGenesis = _reader.TryGetAccount(0, AddrA, out AccountStruct genesisAccount);
        bool atLater = _reader.TryGetAccount(7, AddrA, out AccountStruct laterAccount);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_reader.HasHistoryForBlock(0), Is.True);
            Assert.That(atGenesis, Is.True);
            Assert.That(genesisAccount.Balance, Is.EqualTo((UInt256)1000));
            Assert.That(atLater, Is.True);
            Assert.That(laterAccount.Balance, Is.EqualTo((UInt256)1000));
        }
    }

    [Test]
    public void SeedPivot_OnAWindowedWriter_PublishesWatermarkAndFloor_AndReadsFallThroughToThePersistedFlatColumns()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(5, 500)));
        Span<byte> slotValueBuffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        int slotValueLength = BaseFlatPersistence.EncodeSlotValue(BaseFlatPersistence.DecodeSlotValue([0xAA]), RlpWrapSlots, slotValueBuffer);
        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), slotValueBuffer[..slotValueLength]);

        StateId pivot = StateAt(100);

        windowedWriter.SeedPivot(100, pivot.StateRoot);

        bool foundAccount = windowedReader.TryGetAccount(100, AddrA, out AccountStruct account);
        bool foundStorage = windowedReader.TryGetStorage(100, AddrA, Slot1, out UInt256 slot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windowedWriter.LastCapturedBlock, Is.EqualTo(100UL));
            Assert.That(foundAccount, Is.True, "the persisted-flat fallback must resolve the account with no captured row");
            Assert.That(account.Balance, Is.EqualTo((UInt256)500));
            Assert.That(foundStorage, Is.True, "the persisted-flat fallback must resolve the slot with no captured row");
            Assert.That(slot.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0xAA }));
            Assert.That(windowedReader.IsAvailable(pivot), Is.True, "the pivot's own state root must be immediately available");
            Assert.That(windowedReader.IsPrunedBelowFloor(99), Is.True, "the floor publishes at the pivot, so anything below it reports pruned rather than absent");
        }
    }

    [Test]
    public void V3_TwoBlocksTouchingTheSameKeyInOneWalk_ResolveTheOlderTouchesPostValueAsTheNewersPreValue()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(0, 100)));
        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 111))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 222))]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(2, 222)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windowedReader.TryGetAccount(0, AddrA, out AccountStruct atZero), Is.True);
            Assert.That(atZero.Balance, Is.EqualTo((UInt256)100));
            Assert.That(windowedReader.TryGetAccount(1, AddrA, out AccountStruct atOne), Is.True);
            Assert.That(atOne.Balance, Is.EqualTo((UInt256)111),
                "block 2's pre-value must be block 1's post-value, resolved by the older touch inside the same walk - not the persisted-column fallback, which already moved on");
            Assert.That(windowedReader.TryGetAccount(2, AddrA, out AccountStruct atTwo), Is.True);
            Assert.That(atTwo.Balance, Is.EqualTo((UInt256)222));
        }
    }

    [Test]
    public void V3_RowsResolvedInsideTheWalk_MatchTheFlatEncoders()
    {
        (HistoryWriter windowedWriter, _) = CreateWindowedPair(retentionBlocks: 1000);
        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        Account account = new(7, 4242, TestItem.KeccakA, TestItem.KeccakB);
        UInt256 slot = Slot(0xde, 0xad, 0xbe, 0xef);
        CommitBlock(0, 1,
            accountChanges: [(AddrA, account), (AddrB, null)],
            storageChanges: [(AddrA, Slot1, slot), (AddrA, Slot2, null)]);
        CommitBlock(1, 2,
            accountChanges: [(AddrA, new Account(8, 1)), (AddrB, new Account(1, 1))],
            storageChanges: [(AddrA, Slot1, Slot(0x02)), (AddrA, Slot2, Slot(0x03))]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        HistoryStoreV3 accountHistory = new(_historyColumns.GetColumnDb(FlatHistoryColumns.AccountHistory));
        HistoryStoreV3 storageHistory = new(_historyColumns.GetColumnDb(FlatHistoryColumns.StorageHistory));
        Span<byte> buffer = stackalloc byte[256];

        int accountWritten = accountHistory.TryGetValueBeforeNextChange(1, AccountKey(AddrA), buffer, out ulong accountRow);
        byte[] accountBytes = buffer[..accountWritten].ToArray();
        int deletedWritten = accountHistory.TryGetValueBeforeNextChange(1, AccountKey(AddrB), buffer, out ulong deletedRow);
        int slotWritten = storageHistory.TryGetValueBeforeNextChange(1, StorageKey(AddrA, Slot1), buffer, out ulong slotRow);
        byte[] slotBytes = buffer[..slotWritten].ToArray();
        int zeroedWritten = storageHistory.TryGetValueBeforeNextChange(1, StorageKey(AddrA, Slot2), buffer, out ulong zeroedRow);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accountRow, Is.EqualTo(2UL));
            Assert.That(accountBytes, Is.EqualTo(EncodedAccount(account)));
            Assert.That(deletedRow, Is.EqualTo(2UL));
            Assert.That(deletedWritten, Is.Zero);
            Assert.That(slotRow, Is.EqualTo(2UL));
            Assert.That(slotBytes, Is.EqualTo(EncodedSlot(slot.ToBigEndian().AsSpan())));
            Assert.That(zeroedRow, Is.EqualTo(2UL));
            Assert.That(zeroedWritten, Is.Zero);
        }
    }

    [Test]
    public void V3Read_AtOrBelowWatermark_ResolvesCorrectly_BeforeAndAfterThePersistCatchesUp()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(0, 100)));
        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 111))]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        bool foundAtZero = windowedReader.TryGetAccount(0, AddrA, out AccountStruct atZero);

        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(1, 111)));

        bool foundAtOne = windowedReader.TryGetAccount(1, AddrA, out AccountStruct atOne);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundAtZero, Is.True);
            Assert.That(atZero.Balance, Is.EqualTo((UInt256)100), "the captured pre-value row must resolve block 0 correctly, independent of whether the persist has caught up yet");
            Assert.That(foundAtOne, Is.True);
            Assert.That(atOne.Balance, Is.EqualTo((UInt256)111), "the persisted-flat fallback must resolve block 1 (no captured change above it) once the persist reflects this round");
        }
    }

    [Test]
    public void V3_PreValuesSpanningSeveralMultiGetChunks_ResolveForEveryKey()
    {
        const int keys = 2500;
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        Address[] addresses = new Address[keys];
        Span<byte> slotValueBuffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        for (int i = 0; i < keys; i++)
        {
            addresses[i] = new Address(Keccak.Compute(BitConverter.GetBytes(i)));
            // Every third key is missing, so chunks mix found and missing pre-values; the hashes make each chunk's
            // found accounts outgrow the initial pre-value buffer.
            if (i % 3 == 0) continue;
            Hash256 hash = Keccak.Compute(BitConverter.GetBytes(-i));
            _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(addresses[i]), EncodedAccount(new Account(0, (UInt256)(i + 1), hash, hash)));
            int slotValueLength = BaseFlatPersistence.EncodeSlotValue((UInt256)(i + 1), RlpWrapSlots, slotValueBuffer);
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, (UInt256)i), slotValueBuffer[..slotValueLength]);
        }

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1,
            accountChanges: [.. addresses.Select(static address => (address, (Account?)new Account(1, 0)))],
            storageChanges: [.. Enumerable.Range(0, keys).Select(static i => (AddrA, (UInt256)i, (UInt256?)9999))]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        UInt256[] expected = [.. Enumerable.Range(0, keys).Select(static i => i % 3 == 0 ? UInt256.Zero : (UInt256)(i + 1))];
        UInt256[] balances = [.. addresses.Select(address => windowedReader.TryGetAccount(0, address, out AccountStruct account) ? account.Balance : UInt256.Zero)];
        UInt256[] slots = [.. Enumerable.Range(0, keys).Select(i => windowedReader.TryGetStorage(0, AddrA, (UInt256)i, out UInt256 slot) ? slot : UInt256.Zero)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(balances, Is.EqualTo(expected));
            Assert.That(slots, Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task SeedPivot_OnAnUnwindowedWriter_WritesThePivotStateAsRows_InTheBackground_AtItsCheckpointWindowStart()
    {
        StateId pivot = StateAt(1000);
        ListStateSource source = new((AddrA, new Account(5, 500)), (AddrB, new Account(1, 7)));
        using PivotFixture fixture = CreatePivotFixture(source);

        Span<byte> slotValueBuffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        int slotValueLength = BaseFlatPersistence.EncodeSlotValue(BaseFlatPersistence.DecodeSlotValue([0xAA]), RlpWrapSlots, slotValueBuffer);
        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), slotValueBuffer[..slotValueLength]);

        fixture.Writer.SeedPivot(1000, pivot.StateRoot);
        // Two reads of the persisted state: the worker found it was not the pivot yet and polled again.
        for (int poll = 0; poll < 2; poll++)
        {
            Assert.That(source.PersistedStateRead.Wait(TimeSpan.FromSeconds(10)), Is.True);
            source.PersistedStateRead.Reset();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Writer.HoldsFlatPersist, Is.True, "the flat persist must stay at the pivot until the image is written");
            Assert.That(fixture.Availability.TryGetWatermark(out _), Is.False, "nothing is readable before the image is complete");
            Assert.That(source.PartitionsRead, Is.Zero, "the rows are read only once the persisted state is the pivot");
        }

        source.PersistedState = pivot;
        await fixture.Image.Released.WaitAsync(TimeSpan.FromSeconds(10));

        // A capture on top connects at the pivot's marker and lands above the image.
        CommitBlock(1000, 1001, accountChanges: [(AddrA, new Account(6, 600))]);
        fixture.Writer.CaptureUpTo(StateAt(1001), _repository, CancellationToken.None);

        bool foundA = fixture.Reader.TryGetAccount(1000, AddrA, out AccountStruct atPivot);
        bool foundB = fixture.Reader.TryGetAccount(1001, AddrB, out AccountStruct untouched);
        fixture.Reader.TryGetAccount(1001, AddrA, out AccountStruct afterPivot);
        bool foundSlot = fixture.Reader.TryGetStorage(1001, AddrA, Slot1, out UInt256 slot);
        (_, HistoryRowFormat reopened) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, fixture.Config);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Writer.HoldsFlatPersist, Is.False);
            Assert.That(source.PartitionsRead, Is.EqualTo(PendingPivotImage.Partitions));
            Assert.That(fixture.Writer.LastCapturedBlock, Is.EqualTo(1001UL));
            Assert.That(foundA && atPivot.Balance == 500, Is.True, "the pivot's account must read from its image row");
            Assert.That(foundB && untouched.Balance == 7, Is.True, "an account untouched since the pivot must still read from its image row");
            Assert.That(afterPivot.Balance, Is.EqualTo((UInt256)600));
            Assert.That(foundSlot, Is.True, "the pivot's slots copy over from the flat storage column");
            Assert.That(slot.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0xAA }));
            Assert.That(fixture.Reader.IsAvailable(pivot), Is.True);
            Assert.That(fixture.Reader.IsPrunedBelowFloor(999), Is.True, "nothing below the pivot may be served, the image included");
            Assert.That(fixture.Availability.TryGetPivotImageBlock(out ulong imageBlock) && imageBlock == 512, Is.True, "the image sits at the start of the pivot's 512-block checkpoint window");
            Assert.That(fixture.Availability.TryGetPendingPivotImage(out _), Is.False, "a complete image leaves no pending record");
            Assert.That(reopened.IsV3, Is.False, "the pivot floor must not stamp the database windowed");
            Assert.That(HasMarker(512) && HasMarker(999) && fixture.Availability.RootMatches(700, pivot.StateRoot), Is.True, "every block from the image to the pivot carries the pivot's root for the walk");
        }
    }

    [Test]
    public void SeedPivot_OnAnUnwindowedWriter_WithHistoryPastGenesis_Throws()
    {
        using PivotFixture fixture = CreatePivotFixture(new ListStateSource());
        fixture.Writer.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100))]);
        fixture.Writer.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => fixture.Writer.SeedPivot(100, StateAt(100).StateRoot),
                Throws.InvalidOperationException.With.Message.Contains("already holds history"));
            Assert.That(fixture.Writer.HoldsFlatPersist, Is.False);
        }
    }

    [Test]
    public async Task SeedPivot_OnAnUnwindowedWriter_DropsTheGenesisCapturedBeforeTheSync()
    {
        StateId pivot = StateAt(100);
        // The image stops at its first partition: once complete it publishes the pivot as the watermark, which covers block 0 again.
        ListStateSource source = new((AddrA, new Account(5, 500))) { PersistedState = pivot, BlockFromPartition = 0 };
        using PivotFixture fixture = CreatePivotFixture(source);

        // Genesis knew AddrB; by the pivot it is gone, so the image has no row for it.
        fixture.Writer.SeedGenesis([new(AddrB, new Account(0, 42))], StateAt(0).StateRoot);
        FlatHistoryColumns[] otherColumns = [FlatHistoryColumns.StorageClears, FlatHistoryColumns.AccountCommitments, FlatHistoryColumns.StorageCommitments, FlatHistoryColumns.TransactionChangesets];
        foreach (FlatHistoryColumns column in otherColumns) _historyColumns.GetColumnDb(column).PutSpan([0x01, 0x02], [0x03]);
        Assert.That(fixture.Reader.TryGetAccount(0, AddrB, out _), Is.True, "precondition: genesis is readable before the sync");

        fixture.Writer.SeedPivot(100, pivot.StateRoot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Blocked.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(fixture.Availability.IsCovered(0), Is.False, "the discarded genesis must not stay covered while the image is written");
        }

        source.Resume.Set();
        await fixture.Image.Released.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Reader.TryGetAccount(100, AddrB, out _), Is.False, "a genesis row must not read through below the pivot image");
            Assert.That(fixture.Reader.TryGetAccount(100, AddrA, out AccountStruct a) && a.Balance == 500, Is.True);
            Assert.That(fixture.Writer.LastCapturedBlock, Is.EqualTo(100UL));
            Assert.That(fixture.Reader.IsPrunedBelowFloor(0), Is.True);
            foreach (FlatHistoryColumns column in otherColumns)
            {
                Assert.That(_historyColumns.GetColumnDb(column).GetAll(), Is.Empty, $"{column} must not keep rows from before the pivot");
            }
        }
    }

    [Test]
    public void SeedPivot_OnAnUnwindowedWriter_OnANonFlatLayout_DisablesCaptureInsteadOfCopyingTheState()
    {
        using PivotFixture fixture = CreatePivotFixture(new ListStateSource((AddrA, new Account(5, 500))), FlatLayout.FlatInTrie);

        fixture.Writer.SeedPivot(100, StateAt(100).StateRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Writer.CaptureHealthy, Is.False);
            Assert.That(fixture.Writer.HoldsFlatPersist, Is.False, "nothing is written, so nothing may hold the flat persist");
            Assert.That(fixture.Availability.TryGetWatermark(out _), Is.False, "nothing may be published over an image that was never written");
        }
    }

    [Test]
    public async Task A_pivot_image_left_unfinished_by_a_restart_holds_from_construction_and_writes_only_the_partitions_not_done()
    {
        StateId pivot = StateAt(1000);
        byte partitionOfA = AddrA.ToAccountPath.Bytes[0];
        byte partitionOfB = AddrB.ToAccountPath.Bytes[0];
        Assume.That(partitionOfA, Is.Not.EqualTo(partitionOfB));

        // AddrB's partition was done before the restart; its row is there, AddrA's is not.
        PendingPivotImage pending = new(pivot.BlockNumber, pivot.StateRoot, 512);
        for (int partition = 0; partition < PendingPivotImage.Partitions; partition++)
        {
            if (partition != partitionOfA) pending.MarkDone(partition);
        }

        _availability.WritePendingPivotImage(pending);
        using (IWriteBatch batch = _historyColumns.GetColumnDb(FlatHistoryColumns.AccountHistory).StartWriteBatch())
        {
            _accountHistory.RecordChange(512, AccountKey(AddrB), EncodedAccount(new Account(1, 7)), batch);
        }

        // After a restart the flat state pointer is at the pivot while no watermark exists yet: the image covers that.
        BasePersistence.SetCurrentState(_db.GetColumnDb(FlatDbColumns.Metadata), pivot);
        ListStateSource source = new((AddrA, new Account(5, 500)), (AddrB, new Account(1, 7))) { PersistedState = pivot, BlockFromPartition = partitionOfA };
        using PivotFixture fixture = CreatePivotFixture(source, start: false, configure: builder => builder
            .AddSingleton<FlatStateActivationPolicy>(ActiveFlatPolicy())
            .AddSingleton<ChainSpec>(new ChainSpec { Allocations = new() { [AddrB] = new ChainSpecAllocation(7) } })
            .AddSingleton<IBlockTree>(BlockTreeWithGenesis()));

        Assert.That(fixture.Writer.HoldsFlatPersist, Is.True, "the hold must stand before any persist can run after the restart");

        fixture.Image.Start();
        Assert.That(source.Blocked.Wait(TimeSpan.FromSeconds(10)), Is.True);

        // The genesis seeding step runs at the same startup, while the image is still being written.
        await fixture.Container.Resolve<SeedFlatHistoryGenesis>().Execute(CancellationToken.None);
        Assert.That(fixture.Availability.TryGetWatermark(out _), Is.False, "a genesis watermark under the image would make its pivot floor fail");

        source.Resume.Set();
        await fixture.Image.Released.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Availability.TryGetWatermark(out ulong watermark) && watermark == 1000, Is.True, "the image publishes the pivot as the watermark");
            Assert.That(fixture.Availability.TryGetPendingPivotImage(out _), Is.False);
            Assert.That(source.PartitionsRead, Is.EqualTo(1), "only the partition that was not done is read again");
            Assert.That(fixture.Availability.TryGetPivotImageBlock(out ulong imageBlock) && imageBlock == 512, Is.True, "the resumed image keeps the block it was recorded at");
            Assert.That(HasMarker(512) && HasMarker(1000), Is.True);
            Assert.That(fixture.Reader.TryGetAccount(1000, AddrA, out AccountStruct a) && a.Balance == 500, Is.True);
            Assert.That(fixture.Reader.TryGetAccount(1000, AddrB, out AccountStruct b) && b.Balance == 7, Is.True);
            Assert.That(fixture.Writer.LastCapturedBlock, Is.EqualTo(1000UL));
        }

        CommitBlock(1000, 1001, accountChanges: [(AddrA, new Account(6, 600))]);
        fixture.Writer.CaptureUpTo(StateAt(1001), _repository, CancellationToken.None);
        Assert.That(fixture.Writer.LastCapturedBlock, Is.EqualTo(1001UL), "capture goes on above the resumed image");
    }

    // The floor is published before the watermark, so a crash between them leaves reads below the pivot refused, and
    // the restart writes the watermark from the pending record that is cleared last.
    [Test]
    public async Task A_crash_after_the_floor_and_before_the_watermark_refuses_old_reads_and_completes_on_restart()
    {
        StateId pivot = StateAt(1000);
        PendingPivotImage pending = new(pivot.BlockNumber, pivot.StateRoot, 512);
        for (int partition = 0; partition < PendingPivotImage.Partitions; partition++) pending.MarkDone(partition);
        _availability.WritePendingPivotImage(pending);
        _availability.PublishUnwindowedPivotFloor(pivot.BlockNumber, 512);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_availability.IsCovered(999), Is.False, "with no watermark yet, no read is served");
            Assert.That(_reader.IsBelowGlobalFloor(999), Is.True, "and the floor already refuses reads below the pivot");
        }

        ListStateSource source = new() { PersistedState = pivot };
        using PivotFixture fixture = CreatePivotFixture(source);
        await fixture.Image.Released.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.PartitionsRead, Is.Zero);
            Assert.That(fixture.Writer.LastCapturedBlock, Is.EqualTo(1000UL));
            Assert.That(fixture.Availability.TryGetGlobalFloor(out ulong floor) && floor == 1000, Is.True);
            Assert.That(fixture.Availability.TryGetPendingPivotImage(out _), Is.False);
        }
    }

    // Capture runs before every flat persist, so a persisted state above the watermark is a gap no walk can fill.
    [TestCase(false, 50UL, true, TestName = "Flat state above a missing history is reported at startup")]
    [TestCase(true, 50UL, true, TestName = "Flat state above the watermark is reported at startup")]
    [TestCase(true, 0UL, false, TestName = "Flat state at the watermark is not reported")]
    [TestCase(false, 0UL, false, TestName = "Flat state at genesis without history is not reported")]
    public void A_flat_state_persisted_above_the_history_is_reported_at_startup(bool genesisHistory, ulong persistedBlock, bool expectReport)
    {
        if (genesisHistory) _writer.SeedGenesis([], StateAt(0).StateRoot);
        BasePersistence.SetCurrentState(_db.GetColumnDb(FlatDbColumns.Metadata), StateAt(persistedBlock));
        TestLogger log = new();
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<HistoryWriter>().Returns(new ILogger(log));

        _ = new HistoryWriter(_db, _historyColumns, new FlatDbConfig { HistoryEnabled = true }, _availability, _rowFormat, logManager, commitments: null);

        Assert.That(log.LogList.Any(static line => line.Contains("Flat history cannot follow this node")), Is.EqualTo(expectReport), string.Join("\n", log.LogList));
    }

    [Test]
    public void A_flat_state_below_a_since_block_floor_is_not_reported()
    {
        BasePersistence.SetCurrentState(_db.GetColumnDb(FlatDbColumns.Metadata), StateAt(50));
        FlatDbConfig config = new() { HistoryEnabled = true, HistoryRetention = HistoryRetentionMode.SinceBlock, HistoryRetentionSinceBlock = 100 };
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, config);
        TestLogger log = new();
        ILogManager logManager = Substitute.For<ILogManager>();
        logManager.GetClassLogger<HistoryWriter>().Returns(new ILogger(log));

        _ = new HistoryWriter(_db, _historyColumns, config, availability, rowFormat, logManager, commitments: null);

        Assert.That(log.LogList.Any(static line => line.Contains("Flat history cannot follow this node")), Is.False, "below the floor the watermark follows the state without rows");
    }

    [Test]
    public void A_pivot_image_left_by_a_sync_that_never_completed_is_dropped_without_a_hold()
    {
        _availability.WritePendingPivotImage(new PendingPivotImage(1000, StateAt(1000).StateRoot, 512));

        // The crash came before the state pointer advanced; the sync runs again from scratch.
        using PivotFixture fixture = CreatePivotFixture(new ListStateSource { PersistedState = StateAt(0) }, start: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Writer.HoldsFlatPersist, Is.False);
            Assert.That(fixture.Image.Released.IsCompleted, Is.True);
            Assert.That(fixture.Availability.TryGetPendingPivotImage(out _), Is.False);
        }
    }

    [Test]
    public async Task A_pivot_image_dropped_at_a_genesis_restart_lets_the_next_sync_image_and_capture_go_on()
    {
        StateId pivot = StateAt(1000);
        _availability.WritePendingPivotImage(new PendingPivotImage(pivot.BlockNumber, pivot.StateRoot, 512));

        // The crash came after the image was recorded and before the state pointer left genesis.
        BasePersistence.SetCurrentState(_db.GetColumnDb(FlatDbColumns.Metadata), StateAt(0));
        ListStateSource source = new((AddrA, new Account(5, 500))) { PersistedState = StateAt(0) };
        using PivotFixture fixture = CreatePivotFixture(source);

        fixture.Writer.SeedPivot(pivot.BlockNumber, pivot.StateRoot);
        source.PersistedState = pivot;
        await fixture.Image.Released.WaitAsync(TimeSpan.FromSeconds(10));

        CommitBlock(1000, 1001, accountChanges: [(AddrA, new Account(6, 600))]);
        fixture.Writer.CaptureUpTo(StateAt(1001), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Writer.LastCapturedBlock, Is.EqualTo(1001UL), "capture goes on above the replacement image");
            Assert.That(fixture.Writer.CaptureHealthy, Is.True, "a flat state at genesis is no gap, so capture must not be disabled at startup");
            Assert.That(fixture.Reader.TryGetAccount(1001, AddrA, out AccountStruct a) && a.Balance == 600, Is.True);
        }
    }

    [Test]
    public async Task A_pivot_image_that_cannot_be_read_releases_the_hold_and_disables_capture()
    {
        StateId pivot = StateAt(100);
        ListStateSource source = new() { PersistedState = pivot, Failure = new InvalidOperationException("missing trie node") };
        using PivotFixture fixture = CreatePivotFixture(source);

        fixture.Writer.SeedPivot(100, pivot.StateRoot);
        await fixture.Image.Released.WaitAsync(TimeSpan.FromSeconds(10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Writer.HoldsFlatPersist, Is.False, "an image that cannot complete must not stall block processing");
            Assert.That(fixture.Writer.CaptureHealthy, Is.False);
            Assert.That(fixture.Availability.TryGetWatermark(out _), Is.False);
            Assert.That(fixture.Availability.TryGetPendingPivotImage(out _), Is.False);
        }
    }

    [Test]
    public void Stopping_while_a_pivot_image_is_written_keeps_its_record_for_the_next_start()
    {
        StateId pivot = StateAt(100);
        // Partition 0 completes, partition 1 is still being read when the node stops.
        ListStateSource source = new((AddrA, new Account(5, 500))) { PersistedState = pivot, BlockFromPartition = 1 };
        PivotFixture fixture = CreatePivotFixture(source);
        try
        {
            fixture.Writer.SeedPivot(100, pivot.StateRoot);
            Assert.That(source.Blocked.Wait(TimeSpan.FromSeconds(10)), Is.True);
        }
        finally
        {
            fixture.Dispose();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Availability.TryGetPendingPivotImage(out PendingPivotImage? pending), Is.True);
            Assert.That(pending!.IsDone(0), Is.True, "a partition finished before the stop is not written again");
            Assert.That(pending.DoneCount, Is.EqualTo(1));
            Assert.That(fixture.Availability.TryGetWatermark(out _), Is.False);
        }
    }

    private PivotFixture CreatePivotFixture(ListStateSource source, FlatLayout layout = FlatLayout.Flat, bool start = true, Action<ContainerBuilder>? configure = null)
    {
        FlatDbConfig config = new() { HistoryEnabled = true, Layout = layout };
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new FlatHistoryModule())
            .AddSingleton<IColumnsDb<FlatDbColumns>>(_db)
            .AddSingleton<IColumnsDb<FlatHistoryColumns>>(_historyColumns)
            .AddSingleton<IFlatDbConfig>(config)
            .AddSingleton<ISyncConfig>(new SyncConfig())
            .AddSingleton<ILogManager>(LimboLogs.Instance)
            .AddSingleton<IPivotStateSource>(source);
        // One partition at a time, so a test that blocks a partition knows that every partition before it is done.
        builder.RegisterType<PivotHistoryImageWriter>().WithParameter("parallelism", 1).SingleInstance();
        configure?.Invoke(builder);

        PivotFixture fixture = new(builder.Build(), source, config);
        if (start) fixture.Image.Start();
        return fixture;
    }

    // Selects flat on the existing flat state of _db, as at a restart; the patricia database is never opened then.
    private FlatStateActivationPolicy ActiveFlatPolicy() =>
        new(
            new Lazy<IFlatDbConfig>(() => new FlatDbConfig { Enabled = true }),
            new InitConfig { BaseDbPath = "/data" },
            new SyncConfig(),
            new TestHardwareInfo(32L * 1024 * 1024 * 1024),
            new Lazy<IColumnsDb<FlatDbColumns>>(_db),
            new Lazy<IDbFactory>(() => Substitute.For<IDbFactory>()),
            Substitute.For<IFileSystem>(),
            LimboLogs.Instance);

    private static IBlockTree BlockTreeWithGenesis()
    {
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        blockTree.Genesis.Returns(Build.A.BlockHeader.WithNumber(0).WithStateRoot(new Hash256(StateAt(0).StateRoot.Bytes)).TestObject);
        return blockTree;
    }

    private sealed record PivotFixture(IContainer Container, ListStateSource Source, FlatDbConfig Config) : IDisposable
    {
        public HistoryAvailability Availability { get; } = Container.Resolve<HistoryAvailability>();
        public PivotHistoryImageWriter Image { get; } = Container.Resolve<PivotHistoryImageWriter>();
        public HistoryWriter Writer { get; } = Container.Resolve<HistoryWriter>();
        public HistoryReader Reader { get; } = Container.Resolve<HistoryReader>();

        public void Dispose()
        {
            Container.Dispose();
            Source.Dispose();
        }
    }

    private sealed class ListStateSource(params (Address Address, Account Account)[] accounts) : IPivotStateSource, IDisposable
    {
        private int _partitionsRead;
        private StateId _persistedState = StateId.PreGenesis;

        public StateId PersistedState
        {
            get
            {
                StateId persisted = _persistedState;
                PersistedStateRead.Set();
                return persisted;
            }
            set => _persistedState = value;
        }

        public Exception? Failure { get; init; }
        public int BlockFromPartition { get; init; } = int.MaxValue;
        public ManualResetEventSlim Blocked { get; } = new();
        public ManualResetEventSlim Resume { get; } = new();
        public ManualResetEventSlim PersistedStateRead { get; } = new();
        public int PartitionsRead => Volatile.Read(ref _partitionsRead);

        public void Dispose()
        {
            Blocked.Dispose();
            Resume.Dispose();
            PersistedStateRead.Dispose();
        }

        public void ForEachAccount(in ValueHash256 stateRoot, byte partition, Action<ValueHash256, Account> sink, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _partitionsRead);
            if (Failure is not null) throw Failure;
            if (partition >= BlockFromPartition)
            {
                Blocked.Set();
                WaitHandle.WaitAny([cancellationToken.WaitHandle, Resume.WaitHandle]);
            }

            cancellationToken.ThrowIfCancellationRequested();

            foreach ((Address address, Account account) in accounts)
            {
                ValueHash256 path = address.ToAccountPath;
                if (path.Bytes[0] == partition) sink(path, account);
            }
        }
    }

    [Test]
    public void V3_SelfDestruct_MaterializesPerSlotPreValue_ReadableBelowDestructBlock()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0a));

        CommitBlock(1, 2, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        bool foundBelow = windowedReader.TryGetStorage(1, AddrA, Slot1, out UInt256 belowDestruct);

        _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, Slot1));

        bool foundAt = windowedReader.TryGetStorage(2, AddrA, Slot1, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundBelow, Is.True, "the slot's pre-destruct value must be readable strictly below the destruct block");
            Assert.That(belowDestruct.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }));
            Assert.That(foundAt, Is.False, "the slot must read empty at/after the destruct once the persist has caught up");
        }
    }

    [Test]
    public void V3_AccountCreatedThenDestructed_AllSlotsResolveCorrectlyAcrossTheWindow()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1,
            accountChanges: [(AddrA, new Account(1, 100))],
            storageChanges: [(AddrA, Slot1, HistorySlot(0x0a)), (AddrA, Slot2, HistorySlot(0x0b))]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(FlatAccountKey(AddrA), EncodedAccount(new Account(1, 100)));
        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0a));
        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot2), EncodedHistorySlot(0x0b));

        CommitBlock(1, 2, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        bool foundAccountBelow = windowedReader.TryGetAccount(1, AddrA, out AccountStruct accountBelow);
        bool foundSlot1Below = windowedReader.TryGetStorage(1, AddrA, Slot1, out UInt256 slot1Below);
        bool foundSlot2Below = windowedReader.TryGetStorage(1, AddrA, Slot2, out UInt256 slot2Below);

        _db.GetColumnDb(FlatDbColumns.Account).Remove(FlatAccountKey(AddrA));
        _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, Slot1));
        _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, Slot2));

        bool foundAccountAt = windowedReader.TryGetAccount(2, AddrA, out _);
        bool foundSlot1At = windowedReader.TryGetStorage(2, AddrA, Slot1, out _);
        bool foundSlot2At = windowedReader.TryGetStorage(2, AddrA, Slot2, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundAccountBelow, Is.True);
            Assert.That(accountBelow.Balance, Is.EqualTo((UInt256)100));
            Assert.That(foundSlot1Below, Is.True);
            Assert.That(slot1Below.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }));
            Assert.That(foundSlot2Below, Is.True);
            Assert.That(slot2Below.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0b }));

            Assert.That(foundAccountAt, Is.False, "the account must be a tombstone at/after its own destruct block");
            Assert.That(foundSlot1At, Is.False, "every persisted slot must be dead at/after the destruct, not just the one explicitly touched");
            Assert.That(foundSlot2At, Is.False);
        }
    }

    [Test]
    public void V3_SlotDestructedAndRewrittenInSameBlock_ReadsPreValueBelowAndResurrectedValueAt()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);
        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0a));

        CommitBlock(1, 2, storageChanges: [(AddrA, Slot1, HistorySlot(0x0b))], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        bool foundBelow = windowedReader.TryGetStorage(1, AddrA, Slot1, out UInt256 belowDestruct);

        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0b));

        bool foundAt = windowedReader.TryGetStorage(2, AddrA, Slot1, out UInt256 atResurrection);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(foundBelow, Is.True);
            Assert.That(belowDestruct.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }),
                "the pre-destruct value must still be readable strictly below the combined destruct+rewrite block");
            Assert.That(foundAt, Is.True);
            Assert.That(atResurrection.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0b }),
                "as of the combined block, the resurrected value must win, not the destruct's wipe");
        }
    }

    [Test]
    public void V3_DestructAndRewriteInSameBlock_WithHigherTouchInSameWalk()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0a));
        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0b))], selfDestructs: [(AddrA, false)]);
        CommitBlock(1, 2, storageChanges: [(AddrA, Slot1, HistorySlot(0x0c))]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0c));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windowedReader.TryGetStorage(0, AddrA, Slot1, out UInt256 at0), Is.True);
            Assert.That(at0.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }));

            Assert.That(windowedReader.TryGetStorage(1, AddrA, Slot1, out UInt256 at1), Is.True,
                "the resurrected value must be readable as of the combined destruct+rewrite block");
            Assert.That(at1.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0b }));

            Assert.That(windowedReader.TryGetStorage(2, AddrA, Slot1, out UInt256 at2), Is.True);
            Assert.That(at2.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0c }));
        }
    }

    [Test]
    public void V3_RewrittenSlotSurvivesUntilNextDestructInSameWalk([Values] bool initiallyEmpty, [Values] bool persisted)
    {
        (HistoryWriter writer, HistoryReader reader) = CreateWindowedPair(retentionBlocks: 1000);
        if (!initiallyEmpty)
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot2), EncodedHistorySlot(0x0b));
        writer.SeedGenesis([], StateAt(0).StateRoot);

        if (initiallyEmpty) CommitBlock(0, 1, storageChanges: [(AddrA, Slot2, HistorySlot(0x0b))]);
        ulong first = initiallyEmpty ? 2UL : 1UL;
        CommitBlock(first - 1, first, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))], selfDestructs: [(AddrA, false)]);
        CommitBlock(first, first + 1, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        CommitBlock(first + 1, first + 2, accountChanges: [(AddrA, new Account(1, 100))], storageChanges: [(AddrA, Slot1, HistorySlot(0x0c))]);
        if (persisted)
        {
            for (ulong height = 1; height <= first + 2; height++) ConvertToPersistedTier(height);
        }

        writer.CaptureUpTo(StateAt(first + 2), _repository, CancellationToken.None);
        _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, Slot2));
        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot1), EncodedHistorySlot(0x0c));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetStorage(first - 1, AddrA, Slot1, out _), Is.False);
            Assert.That(reader.TryGetStorage(first, AddrA, Slot1, out UInt256 value), Is.True);
            Assert.That(value.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }));
            Assert.That(reader.TryGetStorage(first + 1, AddrA, Slot1, out _), Is.False);
        }
    }

    [Test]
    public void V3_SlotFirstWrittenBelowADestructInTheSameWalk_ReadsItsValueBetweenTheTwoBlocks()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, Slot2), EncodedHistorySlot(0x0b));
        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, Slot1));
        _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, Slot2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windowedReader.TryGetStorage(0, AddrA, Slot1, out _), Is.False,
                "the slot did not exist before the block that first wrote it");
            Assert.That(windowedReader.TryGetStorage(1, AddrA, Slot1, out UInt256 between), Is.True,
                "the destruct one block up never enumerated this slot - it was not persisted yet - so its value has to be spliced in from the walk itself");
            Assert.That(between.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }));
            Assert.That(windowedReader.TryGetStorage(2, AddrA, Slot1, out _), Is.False,
                "the destruct block itself must read empty");
            Assert.That(windowedReader.TryGetStorage(1, AddrA, Slot2, out UInt256 persisted), Is.True);
            Assert.That(persisted.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0b }),
                "the persisted slot's own pre-destruct value must survive the splice unchanged");
        }
    }

    [Test]
    public void V3_SelfDestruct_AboveEnumerationCap_PoisonsAccount_ReadFailsClosed()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, slot), EncodedHistorySlot(0x01));
        }

        CommitBlock(0, 1, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        Assert.That(() => windowedReader.TryGetStorage(0, AddrA, 999999, out _),
            Throws.InstanceOf<InvalidOperationException>(),
            "a slot the over-cap destruct wrote no row for must fail closed rather than silently report absent");
    }

    [Test]
    public void V3_ScopeCachedNoPoison_ThenOverCapDestructCaptured_ReadFailsClosed()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, slot), EncodedHistorySlot(0x01));
        }

        StorageClearsScopeCache scopeCache = new();
        Assert.That(windowedReader.TryGetStorage(0, AddrA, Slot1, out _, scopeCache), Is.True);

        CommitBlock(0, 1, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, slot));
        }

        UInt256 missedSlot = 0;
        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            try
            {
                windowedReader.TryGetStorage(0, AddrA, slot, out _);
            }
            catch (StateUnavailableException)
            {
                missedSlot = slot;
                break;
            }
        }

        Assert.That(missedSlot, Is.Not.EqualTo((UInt256)0), "the capped enumeration must have missed a slot for the scenario to exist");
        Assert.That(() => windowedReader.TryGetStorage(0, AddrA, missedSlot, out _, scopeCache),
            Throws.InstanceOf<StateUnavailableException>(),
            "the scope cached \"no poison above block 0\" before the destruct was captured; trusting it reads a slot that held 0x01 as unset");
    }

    [Test]
    public void V3_SelfDestruct_AboveEnumerationCap_ARecordedRowStillAnswers_OnlyTheLiveFallbackFailsClosed()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        CommitBlock(0, 1, storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        CommitBlock(1, 2, storageChanges: [(AddrA, Slot1, HistorySlot(0x0b))]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        for (UInt256 slot = 100; slot <= 100 + HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, slot), EncodedHistorySlot(0x01));
        }

        CommitBlock(2, 3, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(3), _repository, CancellationToken.None);

        bool found = windowedReader.TryGetStorage(1, AddrA, Slot1, out UInt256 belowDestruct);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True, "a recorded pre-value row is authoritative below the destruct - the poison only covers reads that would fall through to live state");
            Assert.That(belowDestruct.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x0a }));
            Assert.That(() => windowedReader.TryGetStorage(1, AddrA, 999999, out _),
                Throws.InstanceOf<InvalidOperationException>(),
                "a slot with no recorded row below an over-cap destruct must still fail closed - absent is indistinguishable from missed by the cap");
        }
    }

    [Test]
    public void V3_OverCapDestruct_ARowWrittenByALaterWalk_DoesNotAnswerReadsBelowTheDestruct()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, slot), EncodedHistorySlot(0x01));
        }

        CommitBlock(0, 1, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        windowedWriter.CaptureUpTo(StateAt(1), _repository, CancellationToken.None);

        UInt256 missedSlot = 0;
        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            try
            {
                windowedReader.TryGetStorage(0, AddrA, slot, out _);
            }
            catch (InvalidOperationException)
            {
                missedSlot = slot;
                break;
            }
        }

        Assert.That(missedSlot, Is.Not.EqualTo((UInt256)0), "the capped enumeration must have missed a slot for the scenario to exist");

        for (UInt256 slot = 1; slot <= HistoryWriter.DestructSlotEnumerationCap + 1; slot++)
        {
            _db.GetColumnDb(FlatDbColumns.Storage).Remove(StorageKey(AddrA, slot));
        }

        CommitBlock(1, 2, storageChanges: [(AddrA, missedSlot, HistorySlot(0x0b))]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Assert.That(() => windowedReader.TryGetStorage(0, AddrA, missedSlot, out _),
            Throws.InstanceOf<InvalidOperationException>(),
            "the rewrite's row resolved its pre-value through a live column the destruct already truncated - believing it reports the slot unset where it held a value");
    }

    [Test]
    public void V3_OverCapDestruct_ASlotRewrittenAboveItInTheSameWalk_ReadsUnsetBetweenThem()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);

        int slotCount = HistoryWriter.DestructSlotEnumerationCap + 1;
        (Address Address, UInt256 Slot, UInt256? Value)[] rewrites = new (Address, UInt256, UInt256?)[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            UInt256 slot = (UInt256)(i + 1);
            _db.GetColumnDb(FlatDbColumns.Storage).PutSpan(StorageKey(AddrA, slot), EncodedHistorySlot(0x01));
            rewrites[i] = (AddrA, slot, HistorySlot(0x0b));
        }

        CommitBlock(0, 1, accountChanges: [(AddrA, null)], selfDestructs: [(AddrA, false)]);
        CommitBlock(1, 2, storageChanges: rewrites);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < slotCount; i++)
            {
                UInt256 slot = (UInt256)(i + 1);
                Assert.That(windowedReader.TryGetStorage(1, AddrA, slot, out _), Is.False,
                    $"slot {slot} was destroyed at block 1 and rewritten at block 2 in the same walk - between them it is unset, not the resurrected pre-destruct value");
                Assert.That(windowedReader.TryGetStorage(0, AddrA, slot, out UInt256 beforeDestruct), Is.True,
                    $"slot {slot} held its persisted value below the destruct");
                Assert.That(beforeDestruct.ToMinimalBigEndian(), Is.EqualTo(new byte[] { 0x01 }));
            }
        }
    }

    [Test]
    public void SeedPivot_InsideTheAlreadyCapturedWindow_Throws_AndWritesNothing()
    {
        (HistoryWriter windowedWriter, HistoryReader windowedReader) = CreateWindowedPair(retentionBlocks: 1000);

        windowedWriter.SeedGenesis([], StateAt(0).StateRoot);
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 111))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 222))]);
        windowedWriter.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        Assert.That(() => windowedWriter.SeedPivot(1, TestItem.KeccakA),
            Throws.InvalidOperationException.With.Message.Contains("watermark"),
            "a pivot inside the captured window replaces the live state its history resolves through - it must refuse, not re-seed");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(windowedWriter.LastCapturedBlock, Is.EqualTo(2UL), "the watermark must be untouched by the refused seed");
            Assert.That(windowedReader.IsAvailable(StateAt(1)), Is.True, "block 1's captured marker must not have been overwritten before the refusal");
            Assert.That(windowedReader.IsPrunedBelowFloor(0), Is.False, "no floor may publish from a refused seed");
        }
    }

    [Test]
    public void Capture_over_converted_range_reads_persisted_bases()
    {
        SeedGenesisFloor();
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1)), (AddrB, new Account(1, 100))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 2)), (AddrB, null)], storageChanges: [(AddrA, Slot1, HistorySlot(0x0a))]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 3))]);
        CommitBlock(3, 4, accountChanges: [(AddrA, new Account(4, 4))]);
        ConvertToPersistedTier(2);
        ConvertToPersistedTier(3);

        _writer.CaptureUpTo(StateAt(4), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            for (ulong block = 1; block <= 4; block++)
            {
                Assert.That(_reader.HasHistoryForBlock(block), Is.True, $"block {block} must be available");
                Assert.That(_reader.TryGetAccount(block, AddrA, out AccountStruct account), Is.True, $"account must resolve at block {block}");
                Assert.That(account.Balance, Is.EqualTo((UInt256)block), $"balance at block {block} must be that block's own value");
            }

            AssertStorageAt(2, Slot1, "0a");
            Assert.That(_reader.TryGetAccount(1, AddrB, out _), Is.True, "AddrB must exist before its deletion");
            Assert.That(_reader.TryGetAccount(2, AddrB, out _), Is.False, "AddrB's deletion must round-trip through the persisted base");
        }
    }

    [Test]
    public void Capture_over_converted_range_writes_the_account_rows_of_in_memory_bases([Values] bool windowed)
    {
        FlatDbConfig config = new()
        {
            HistoryEnabled = true,
            HistoryRetention = windowed ? HistoryRetentionMode.Rolling : HistoryRetentionMode.None,
            HistoryRetentionBlocks = windowed ? 100UL : 0UL
        };
        Account contract = new(1, 100, Keccak.Compute("storage"), Keccak.Compute("code"));
        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 1)), (AddrB, contract)]);
        CommitBlock(1, 2, accountChanges: [(AddrA, new Account(2, 2)), (AddrB, contract.WithChangedBalance(200))]);
        CommitBlock(2, 3, accountChanges: [(AddrA, new Account(3, 3)), (AddrB, null)]);
        CommitBlock(3, 4, accountChanges: [(AddrA, new Account(4, 4)), (AddrB, contract)]);

        using SnapshotableMemColumnsDb<FlatHistoryColumns> fromInMemoryBases = new();
        CaptureUpTo(4, fromInMemoryBases, config);
        ConvertToPersistedTier(2);
        ConvertToPersistedTier(3);
        using SnapshotableMemColumnsDb<FlatHistoryColumns> fromPersistedBases = new();
        CaptureUpTo(4, fromPersistedBases, config);

        IDb expected = fromInMemoryBases.GetColumnDb(FlatHistoryColumns.AccountHistory);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected.GetAll(ordered: true), Is.Not.Empty, "precondition: the capture wrote account rows");
            Assert.That(fromPersistedBases.GetColumnDb(FlatHistoryColumns.AccountHistory).GetAll(ordered: true),
                Is.EqualTo(expected.GetAll(ordered: true)).Using<KeyValuePair<byte[], byte[]>>(
                    static (left, right) => left.Key.AsSpan().SequenceEqual(right.Key) && left.Value.AsSpan().SequenceEqual(right.Value)));
        }
    }

    private void CaptureUpTo(ulong block, IColumnsDb<FlatHistoryColumns> columns, FlatDbConfig config)
    {
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(columns, config);
        HistoryWriter writer = new(_db, columns, config, availability, rowFormat, LimboLogs.Instance, commitments: null);
        writer.SeedGenesis([], StateAt(0).StateRoot);
        writer.CaptureUpTo(StateAt(block), _repository, CancellationToken.None);
    }

    [Test]
    public void Flag_on_keeps_tip_reads_correct_and_populates_history()
    {
        SeedGenesisFloor();
        const int blockCount = 6;
        for (ulong block = 1; block <= blockCount; block++)
        {
            CommitBlock(
                block - 1, block,
                accountChanges: [(AddrA, new Account(block, (UInt256)(block * 10)))],
                storageChanges: [(AddrA, Slot1, RegressionSlotFor(block))]);
        }

        Assert.DoesNotThrow(() => _writer.CaptureUpTo(StateAt(blockCount), _repository, CancellationToken.None));

        Account? tipAccount;
        byte[]? tipSlot;
        using (ReadOnlySnapshotBundle tip = TipBundle(blockCount, blockCount))
        {
            tipAccount = tip.GetAccount(AddrA);
            tip.GetSlot(AddrA, Slot1, tip.DetermineSelfDestructSnapshotIdx(AddrA), out UInt256? stored);
            tipSlot = stored is { } slotValue ? slotValue.ToMinimalBigEndian() : null;
        }

        bool historyHasMidpoint = _reader.TryGetAccount(blockCount / 2, AddrA, out AccountStruct midpoint);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tipAccount, Is.Not.Null);
            Assert.That(tipAccount!.Nonce, Is.EqualTo((ulong)blockCount));
            Assert.That(tipAccount.Balance, Is.EqualTo((UInt256)(blockCount * 10)));
            Assert.That(tipSlot, Is.EqualTo(RegressionSlotBytes(blockCount)));

            Assert.That(_writer.LastCapturedBlock, Is.EqualTo(blockCount));
            Assert.That(historyHasMidpoint, Is.True);
            Assert.That(midpoint.Nonce, Is.EqualTo((ulong)(blockCount / 2)));
        }
    }

    [Test]
    public void Capture_after_real_compaction_has_no_gaps()
    {
        SeedGenesisFloor();
        const int compactSize = 8;
        const int blockCount = 24; // 3 full compaction windows at CompactSize 8.

        FlatDbConfig compactionConfig = new() { CompactSize = compactSize, CompactionOffset = 0 };
        CompactionSchedule schedule = new(new MemDb(), compactionConfig, LimboLogs.Instance);
        SnapshotCompactor compactor = new(compactionConfig, schedule, _resourcePool, _repository, LimboLogs.Instance);

        for (ulong block = 1; block <= blockCount; block++)
        {
            CommitBlock(
                block - 1, block,
                accountChanges: [(AddrA, new Account(block, (UInt256)block))],
                storageChanges: [(AddrA, Slot1, CompactionSlotFor(block))]);

            compactor.DoCompactSnapshot(StateAt(block));
        }

        Assert.That(_repository.CompactedSnapshotCount, Is.GreaterThan(0), "Expected the real compactor to have coalesced at least one window.");

        _writer.CaptureUpTo(StateAt(blockCount), _repository, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            for (ulong block = 1; block <= blockCount; block++)
            {
                bool foundAccount = _reader.TryGetAccount(block, AddrA, out AccountStruct account);
                Assert.That(foundAccount, Is.True, $"Account missing at block {block} (capture gap).");
                Assert.That(account.Nonce, Is.EqualTo((ulong)block), $"Account at block {block} resolved to the wrong (earlier-boundary) value.");
                Assert.That(account.Balance, Is.EqualTo((UInt256)block), $"Account balance at block {block} resolved to the wrong value.");

                bool foundSlot = _reader.TryGetStorage(block, AddrA, Slot1, out UInt256 slot);
                Assert.That(foundSlot, Is.True, $"Storage missing at block {block} (capture gap).");
                Assert.That(slot.ToMinimalBigEndian(), Is.EqualTo(CompactionSlotBytes(block)), $"Storage at block {block} resolved to the wrong value.");
            }
        }
    }

    private ReadOnlySnapshotBundle TipBundle(ulong tip, int estimatedSize)
    {
        AssembledSnapshotResult assembled = _repository.AssembleSnapshots(StateAt(tip), StateAt(0), estimatedSize);
        assembled.Persisted.Dispose(); // in-memory tip bundle: no persisted tier
        return new ReadOnlySnapshotBundle(assembled.InMemory, new NoopPersistenceReader(), recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null);
    }

    private void AssertStorageAt(ulong readBlock, UInt256 slot, string? expectedHex)
    {
        bool found = _reader.TryGetStorage(readBlock, AddrA, slot, out UInt256 value);

        if (expectedHex is null)
        {
            Assert.That(found, Is.False, $"slot {slot} must read empty at block {readBlock}");
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True, $"slot {slot} must be present at block {readBlock}");
                Assert.That(value.ToMinimalBigEndian(), Is.EqualTo(Convert.FromHexString(expectedHex)),
                    $"slot {slot} resolved to the wrong value at block {readBlock}");
            }
        }
    }

    private static byte[] RegressionSlotBytes(ulong block) => [0xAB, (byte)block];

    private static UInt256 RegressionSlotFor(ulong block) => BaseFlatPersistence.DecodeSlotValue(RegressionSlotBytes(block));

    private static byte[] CompactionSlotBytes(ulong block) => [0xAB, (byte)(block >> 8), (byte)block];

    private static UInt256 CompactionSlotFor(ulong block) => BaseFlatPersistence.DecodeSlotValue(CompactionSlotBytes(block));

    [Test]
    public void Accounts_read_back_at_a_height_reproduce_that_height_state_root()
    {
        SeedGenesisFloor();
        Account accountA = new(3, 300);
        Account accountB = new(7, 700);

        CommitBlock(0, 1, accountChanges: [(AddrA, new Account(1, 100)), (AddrB, new Account(1, 100))]);
        CommitBlock(1, 2, accountChanges: [(AddrA, accountA), (AddrB, accountB)]);
        _writer.CaptureUpTo(StateAt(2), _repository, CancellationToken.None);

        StateTree expected = new(new RawScopedTrieStore(new MemoryNodeStorage()), LimboLogs.Instance);
        expected.Set(AddrA, accountA);
        expected.Set(AddrB, accountB);
        expected.UpdateRootHash();

        foreach (KeyValuePair<byte[], byte[]> row in _historyColumns.GetColumnDb(FlatHistoryColumns.AccountHistory).GetAll())
        {
            Assert.That(row.Key.Length - sizeof(ulong), Is.EqualTo(Hash256.Size),
                "an account row has to carry the whole trie path, otherwise a scan of the column cannot place its leaf and no root can be rebuilt from history");
        }

        StateTree rebuilt = new(new RawScopedTrieStore(new MemoryNodeStorage()), LimboLogs.Instance);
        foreach (Address address in new[] { AddrA, AddrB })
        {
            Assert.That(_reader.TryGetAccount(2, address, out AccountStruct account), Is.True,
                $"account {address} must be readable from history at the height whose root is being rebuilt");
            rebuilt.Set(address, new Account(account.Nonce, account.Balance, account.StorageRoot.ToCommitment(), account.CodeHash.ToCommitment()));
        }

        rebuilt.UpdateRootHash();

        Assert.That(rebuilt.RootHash, Is.EqualTo(expected.RootHash),
            "a state root rebuilt from what history returns at a height must equal the root of a trie built directly from the same accounts - if it does not, history cannot be checked against headers whatever shape the key takes");
    }

    private void CommitBlock(
        ulong fromBlock,
        ulong toBlock,
        (Address Address, Account? Account)[]? accountChanges = null,
        (Address Address, UInt256 Slot, UInt256? Value)[]? storageChanges = null,
        (Address Address, bool IsNewAccount)[]? selfDestructs = null)
    {
        Snapshot snapshot = _resourcePool.CreateSnapshot(StateAt(fromBlock), StateAt(toBlock), ResourcePool.Usage.ReadOnlyProcessingEnv);

        if (accountChanges is not null)
            foreach ((Address address, Account? account) in accountChanges)
                snapshot.Content.Accounts[address] = account;

        if (storageChanges is not null)
            foreach ((Address address, UInt256 slot, UInt256? value) in storageChanges)
                snapshot.Content.Storages[(address, slot)] = value;

        if (selfDestructs is not null)
            foreach ((Address address, bool isNewAccount) in selfDestructs)
                snapshot.Content.SelfDestructedStorageAddresses[address] = isNewAccount;

        Assert.That(_repository.TryAdd(snapshot, SnapshotTier.InMemoryBase), Is.True);
        _repository.AddStateId(StateAt(toBlock));
    }

    private void CommitGenesis(
        (Address Address, Account? Account)[]? accountChanges = null,
        (Address Address, UInt256 Slot, UInt256? Value)[]? storageChanges = null)
    {
        Snapshot snapshot = _resourcePool.CreateSnapshot(StateId.PreGenesis, StateAt(0), ResourcePool.Usage.ReadOnlyProcessingEnv);

        if (accountChanges is not null)
            foreach ((Address address, Account? account) in accountChanges)
                snapshot.Content.Accounts[address] = account;

        if (storageChanges is not null)
            foreach ((Address address, UInt256 slot, UInt256? value) in storageChanges)
                snapshot.Content.Storages[(address, slot)] = value;

        Assert.That(_repository.TryAdd(snapshot, SnapshotTier.InMemoryBase), Is.True);
        _repository.AddStateId(StateAt(0));
    }

    private void ConvertToPersistedTier(ulong block)
    {
        Assert.That(_repository.TryLeaseInMemoryState(StateAt(block), SnapshotTier.InMemoryBase, out Snapshot? snapshot), Is.True,
            $"precondition: block {block} base must be in memory to convert");
        using (snapshot)
        {
            _tier.Loader.ConvertAndRegister(snapshot!);
        }

        _repository.RemoveAndReleaseInMemoryKnownState(StateAt(block), SnapshotTier.InMemoryBase);
    }

    [Test]
    public void PendingV3Writes_AfterALongWalk_LetGoOfTheirCapacity_ButStayWarmForAShortOne()
    {
        HistoryWriter.PendingV3Writes pending = new(RlpWrapSlots);
        for (int i = 0; i < 100_000; i++)
        {
            ValueHash256 key = Keccak.Compute(i.ToString()).ValueHash256;
            pending.Storages[new HistoryWriter.PendingV3Writes.SlotKey(key, key)] = 1;
        }

        for (int i = 0; i < 1_000; i++) pending.Accounts[Keccak.Compute(i.ToString()).ValueHash256] = 1;

        pending.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.Storages, Is.Empty);
            Assert.That(pending.Storages.EnsureCapacity(0), Is.LessThan(100_000), "a walk far longer than one persisted chunk must not hold its memory for the life of the process");
            Assert.That(pending.Storages.EnsureCapacity(0), Is.GreaterThanOrEqualTo(1 << 16), "trimmed back to the limit, not to zero, so a chunk near it does not regrow the map from nothing");
            Assert.That(pending.Accounts.EnsureCapacity(0), Is.GreaterThanOrEqualTo(1_000), "what a normal capture tracks stays allocated for the next one");
        }
    }

    private void SeedGenesisFloor() => _writer.SeedGenesis([], StateAt(0).StateRoot);

    private (HistoryWriter Writer, HistoryReader Reader) CreateWindowedPair(ulong retentionBlocks) => CreatePair(new FlatDbConfig
    {
        HistoryEnabled = true,
        HistoryRetention = retentionBlocks > 0 ? HistoryRetentionMode.Rolling : HistoryRetentionMode.None,
        HistoryRetentionBlocks = retentionBlocks
    });

    private (HistoryWriter Writer, HistoryReader Reader) CreateSinceBlockPair(ulong sinceBlock) => CreatePair(new FlatDbConfig
    {
        HistoryEnabled = true,
        HistoryRetention = HistoryRetentionMode.SinceBlock,
        HistoryRetentionSinceBlock = sinceBlock
    });

    private (HistoryWriter Writer, HistoryReader Reader) CreatePair(FlatDbConfig config)
    {
        (HistoryAvailability availability, HistoryRowFormat rowFormat) = HistoryColumnsWriter.CreateSharedFormat(_historyColumns, config);
        HistoryWriter writer = new(_db, _historyColumns, config, availability, rowFormat, LimboLogs.Instance, commitments: null);
        HistoryReader reader = new(_db, _historyColumns, availability, rowFormat, LimboLogs.Instance);
        return (writer, reader);
    }

    private bool HasMarker(ulong block)
    {
        Span<byte> key = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(key, block);
        return _historyColumns.GetColumnDb(FlatHistoryColumns.AvailableBlocks).KeyExists(key);
    }

    private static StateId StateAt(ulong blockNumber)
    {
        Span<byte> root = stackalloc byte[32];
        root[0] = (byte)blockNumber;
        return new StateId(blockNumber, new ValueHash256(root));
    }

    private static byte[] AccountKey(Address address)
    {
        Span<byte> buffer = stackalloc byte[HistoryKeyLayout.AccountKeyLength];
        return address.ToAccountPath.Bytes.ToArray();
    }

    private static byte[] FlatAccountKey(Address address)
    {
        Span<byte> buffer = stackalloc byte[BaseFlatPersistence.AccountKeyLength];
        return BaseFlatPersistence.EncodeAccountKeyHashed(buffer, address.ToAccountPath).ToArray();
    }

    private static byte[] StorageKey(Address address, UInt256 slot)
    {
        ValueHash256 slotHash = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(slot, ref slotHash);
        Span<byte> buffer = stackalloc byte[BaseFlatPersistence.StorageKeyLength];
        return BaseFlatPersistence.EncodeStorageKeyHashedWithShortPrefix(buffer, address.ToAccountPath, slotHash).ToArray();
    }

    private static byte[] EncodedAccount(Account account)
    {
        using ArrayPoolSpan<byte> rlp = AccountDecoder.Slim.EncodeToArrayPoolSpan(account);
        return ((ReadOnlySpan<byte>)rlp).ToArray();
    }

    private static byte[] EncodedSlot(ReadOnlySpan<byte> rawSlotBytes)
    {
        Span<byte> buffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        int written = BaseFlatPersistence.EncodeSlotValue(new UInt256(rawSlotBytes, isBigEndian: true) << ((32 - rawSlotBytes.Length) * 8), RlpWrapSlots, buffer);
        return buffer[..written].ToArray();
    }

    private static UInt256 Slot(params byte[] bytes) => new UInt256(bytes, isBigEndian: true) << ((32 - bytes.Length) * 8);

    private static UInt256 HistorySlot(params byte[] bytes) => BaseFlatPersistence.DecodeSlotValue(bytes);

    private static byte[] EncodedHistorySlot(params byte[] bytes)
    {
        Span<byte> buffer = stackalloc byte[BaseFlatPersistence.RlpSlotValueBufferSize];
        int written = BaseFlatPersistence.EncodeSlotValue(HistorySlot(bytes), RlpWrapSlots, buffer);
        return buffer[..written].ToArray();
    }

    public enum ExpectedKind
    {
        Absent,
        Tombstone,
        Value
    }
}
