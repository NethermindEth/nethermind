// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.State.Repositories;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.FlatFiles;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class TieredBlockDataStoreTests
{
    private const ulong Pivot = 10;
    private static readonly ValueHash256[] Hashes = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD];

    private readonly TempPath _directory = TempPath.GetTempDirectory();
    private readonly ISyncPivotStore _syncPivotStore = Substitute.For<ISyncPivotStore>();
    private readonly IHistoryCutoff _historyCutoff = Substitute.For<IHistoryCutoff>();
    private readonly ChainLevelInfoRepository _chainLevels = new(new MemDb());
    private readonly RecordingDb _database = new();
    private FailingFlushStore _files = null!;
    private TieredBlockDataStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _syncPivotStore.SyncPivot.Returns((Pivot, TestItem.KeccakA));
        _historyCutoff.CutoffBlockNumber.Returns((ulong?)null);
        _files = new FailingFlushStore(new FlatFileStore(_directory.Path, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite));
        _store = new TieredBlockDataStore("blocks", _database, bareHashFallback: true, _files, FlatFileValueCopier.Instance, _syncPivotStore, _chainLevels, _historyCutoff, LimboLogs.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _store.DisposeAsync();
        _files.Dispose();
        _directory.Dispose();
    }

    [Test]
    public void Reads_and_deletes_values_under_the_bare_hash_only_when_falling_back([Values] bool bareHashFallback)
    {
        TestMemDb db = new();
        TieredBlockDataStore store = new("blocks", db, bareHashFallback, NullFlatFileStore.Instance, FlatFileValueCopier.Instance, _syncPivotStore, _chainLevels, _historyCutoff, LimboLogs.Instance);
        db.Set(Hashes[0].Bytes, [9]);
        byte[] expected = bareHashFallback ? [9] : [];

        using MemoryManager<byte>? value = store.Get(1, Hashes[0]);
        using MemoryManager<byte>? databaseValue = store.GetForMigration(1, Hashes[0]);
        byte[] pinned = store.GetPinned(1, Hashes[0], out nint handle).ToArray();
        store.ReleasePinned(handle);
        bool contained = store.Contains(1, Hashes[0]);
        store.Delete(1, Hashes[0]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value?.GetSpan().ToArray() ?? [], Is.EqualTo(expected));
            Assert.That(databaseValue?.GetSpan().ToArray() ?? [], Is.EqualTo(expected));
            Assert.That(pinned, Is.EqualTo(expected));
            Assert.That(contained, Is.EqualTo(bareHashFallback));
            Assert.That(db.KeyExists(Hashes[0].Bytes), Is.EqualTo(!bareHashFallback));
        }
    }

    [Test]
    public void Lends_a_flat_file_value_without_copying_it_until_it_is_released()
    {
        CountingMemoryManager stored = new([1, 2, 3]);
        IFlatFileStore flatFiles = Substitute.For<IFlatFileStore>();
        flatFiles.Get(1, Hashes[0]).Returns(stored);
        TieredBlockDataStore store = new("blocks", new TestMemDb(), bareHashFallback: true, flatFiles, FlatFileValueCopier.Instance, _syncPivotStore, _chainLevels, _historyCutoff, LimboLogs.Instance);

        bool sameMemory = store.GetPinned(1, Hashes[0], out nint handle) == stored.GetSpan();
        int disposedWhileLent = stored.DisposeCount;
        store.ReleasePinned(handle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sameMemory, Is.True);
            Assert.That(disposedWhileLent, Is.Zero);
            Assert.That(stored.DisposeCount, Is.EqualTo(1));
        }
    }

    [TestCase(0UL, 2UL)]
    [TestCase(1UL, 4UL)]
    [TestCase(3UL, 3UL)]
    public void Stores_by_number_and_hash(ulong deleteFrom, ulong deleteTo)
    {
        TestMemDb db = new();
        TieredBlockDataStore store = TestTieredBlockDataStore.DatabaseOnly(db);
        for (int i = 0; i < Hashes.Length; i++) Assert.That(store.TryWrite((ulong)i, Hashes[i], [(byte)i, 1], WriteFlags.None), Is.True);
        db.Set(TestItem.KeccakE.Bytes, [9]);

        int?[] firstBytes = new int?[Hashes.Length];
        store.GetMany((ReadOnlySpan<(ulong, ValueHash256)>)[(0, Hashes[0]), (1, Hashes[1]), (2, Hashes[3]), (3, Hashes[3])], firstBytes, new FirstByteDecoder());

        using (MemoryManager<byte>? value = store.Get(2, Hashes[2]))
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value?.GetSpan().ToArray(), Is.EqualTo(new byte[] { 2, 1 }));
            Assert.That(store.Get(2, Hashes[1]), Is.Null, "another hash at the same number");
            Assert.That(store.Contains(3, Hashes[3]), Is.True);
            Assert.That(firstBytes, Is.EqualTo(new int?[] { 0, 1, null, 3 }));
        }

        store.Delete(3, Hashes[3]);
        store.DeleteRange(deleteFrom, deleteTo);
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < 3; i++)
            {
                bool deleted = (ulong)i >= deleteFrom && (ulong)i < deleteTo;
                Assert.That(store.Contains((ulong)i, Hashes[i]), Is.EqualTo(!deleted), $"block {i}");
            }

            Assert.That(store.Contains(3, Hashes[3]), Is.False);
            Assert.That(db.Get(TestItem.KeccakE.Bytes), Is.EqualTo(new byte[] { 9 }), "keys of another form are kept");
        }
    }

    [Test]
    public void Reads_an_empty_flat_file_value_as_missing_without_taking_it_for_one_moved_meanwhile()
    {
        _store.TryWrite(1, HashAt(1), [], WriteFlags.None);
        _store.TryWrite(2, HashAt(2), PayloadAt(2), WriteFlags.None);

        int?[] firstBytes = new int?[2];
        int firstMoved = _store.GetMany((ReadOnlySpan<(ulong, ValueHash256)>)[(1, HashAt(1)), (2, HashAt(2))], firstBytes, new FirstByteDecoder());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_store.Contains(1, HashAt(1)), Is.True);
            Assert.That(firstMoved, Is.EqualTo(firstBytes.Length));
            Assert.That(firstBytes, Is.EqualTo(new int?[] { null, PayloadAt(2)[0] }));
        }
    }

    [Test]
    public void Has_nothing_to_move_over_a_database_it_cannot_iterate()
    {
        TieredBlockDataStore store = TestTieredBlockDataStore.Over(new ReadOnlyDb(new MemDb(), false), _files, _syncPivotStore);
        Assert.That(() => store.MoveToPivot(CancellationToken.None), Throws.Nothing);
    }

    [Test]
    public void Moves_canonical_entries_up_to_the_pivot_and_drops_their_orphans()
    {
        const ulong withoutCanonicalBlock = 5;
        const ulong withoutCanonicalEntry = 7;
        byte[] bareHashKey = HashAt(1, nonce: 1).BytesToArray();
        _database.Set(bareHashKey, [1]);
        for (ulong height = 1; height <= Pivot + 1; height++)
        {
            if (height != withoutCanonicalBlock) SetCanonical(height);
            if (height != withoutCanonicalEntry) Store(height);
            Store(height, nonce: 1);
        }

        _store.MoveToPivot(CancellationToken.None);
        _store.MoveToPivot(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_database.KeyExists(bareHashKey), Is.True);
            for (ulong height = 1; height <= Pivot + 1; height++)
            {
                bool moved = height is <= Pivot and not withoutCanonicalBlock and not withoutCanonicalEntry;
                Assert.That(ReadFile(height), Is.EqualTo(moved ? PayloadAt(height) : null), $"file {height}");
                Assert.That(InDatabase(height), Is.EqualTo(!moved && height != withoutCanonicalEntry), $"database {height}");
                Assert.That(InDatabase(height, nonce: 1), Is.EqualTo(!moved), $"orphan {height}");
            }
        }
    }

    [Test]
    public void Drops_forks_up_to_the_pivot_and_flushes()
    {
        foreach (ulong height in new[] { Pivot, Pivot + 1 })
        {
            SetCanonical(height);
            _store.TryWrite(height, HashAt(height), PayloadAt(height), WriteFlags.None);
            _store.TryWrite(height, HashAt(height, nonce: 1), [1], WriteFlags.None);
        }

        bool flushed = false;
        _files.OnFlush = () => flushed = true;
        _store.DropForks();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flushed, Is.True);
            Assert.That(_store.Contains(Pivot, HashAt(Pivot, nonce: 1)), Is.False);
            Assert.That(_store.Contains(Pivot + 1, HashAt(Pivot + 1, nonce: 1)), Is.True);
            foreach (ulong height in new[] { Pivot, Pivot + 1 }) Assert.That(ReadFile(height), Is.EqualTo(PayloadAt(height)));
        }
    }

    [Test]
    public void Leaves_what_is_to_be_pruned([Values(null, 4UL)] ulong? cutoff)
    {
        _historyCutoff.CutoffBlockNumber.Returns(cutoff);
        StoreCanonicalChain(Pivot);

        _store.MoveToPivot(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            ulong firstMoved = cutoff ?? 0;
            for (ulong height = 1; height <= Pivot; height++)
            {
                Assert.That(_files.Contains(height, HashAt(height)), Is.EqualTo(height >= firstMoved), $"file {height}");
                Assert.That(InDatabase(height), Is.EqualTo(height < firstMoved), $"database {height}");
            }
        }
    }

    [Test]
    public void Deletes_from_the_database_only_after_a_flush()
    {
        StoreCanonicalChain(Pivot);
        _files.FailFlush = true;

        Assert.That(() => _store.MoveToPivot(CancellationToken.None), Throws.TypeOf<IOException>());
        Assert.That(_database.ValueCount, Is.EqualTo(Pivot));

        // The next pass finds the entries in both places.
        _files.FailFlush = false;
        _store.MoveToPivot(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_database.ValueCount, Is.Zero);
            for (ulong height = 1; height <= Pivot; height++) Assert.That(ReadFile(height), Is.EqualTo(PayloadAt(height)));
        }
    }

    [TestCase(nameof(TieredBlockDataStore.Flush))]
    [TestCase(nameof(TieredBlockDataStore.FlushWal))]
    [TestCase(nameof(TieredBlockDataStore.MoveToPivot))]
    public void Flushes_the_files_after_the_database_log_and_not_while_a_write_prevents_it(string flush)
    {
        StoreCanonicalChain(Pivot);
        int databaseFlushesBeforeFiles = 0;
        _files.OnFlush = () => databaseFlushesBeforeFiles = _database.FlushCount;

        _store.PreventFlush();
        Task flushing = Task.Run(() =>
        {
            if (flush == nameof(TieredBlockDataStore.Flush)) _store.Flush();
            else if (flush == nameof(TieredBlockDataStore.FlushWal)) _store.FlushWal();
            else _store.MoveToPivot(CancellationToken.None);
        });
        bool flushedWhilePrevented = flushing.Wait(TimeSpan.FromMilliseconds(200));
        _store.AllowFlush();
        flushing.Wait();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flushedWhilePrevented, Is.False);
            Assert.That(databaseFlushesBeforeFiles, Is.Positive);
        }
    }

    [Test]
    public void Moves_nothing_when_the_database_log_fails_to_sync()
    {
        StoreCanonicalChain(Pivot);
        bool filesFlushed = false;
        _files.OnFlush = () => filesFlushed = true;
        _database.FailWalSync = true;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => _store.MoveToPivot(CancellationToken.None), Throws.TypeOf<IOException>());
            Assert.That(filesFlushed, Is.False);
            Assert.That(_database.ValueCount, Is.EqualTo(Pivot));
        }
    }

    [Test]
    public void Flushes_after_many_writes_before_moving_starts()
    {
        int flushes = 0;
        _files.OnFlush = () => Interlocked.Increment(ref flushes);
        for (ulong number = 1; number < 8192; number++) _store.TryWrite(number, HashAt(number), [1], WriteFlags.None);
        Assert.That(Volatile.Read(ref flushes), Is.Zero);

        // As the writes of receipts, which hold off flushes until their index is written.
        _store.PreventFlush();
        _store.TryWrite(8192, HashAt(8192), [1], WriteFlags.None);
        _store.AllowFlush();

        Assert.That(() => Volatile.Read(ref flushes), Is.EqualTo(1).After(10_000, 10));
    }

    [Test]
    public async Task Waits_for_the_only_background_flush_when_disposed_and_then_flushes_unless_the_database_cannot_be_synced([Values] bool syncFails)
    {
        using ManualResetEventSlim started = new();
        using ManualResetEventSlim finish = new();
        int flushes = 0;
        _files.OnFlush = () =>
        {
            Interlocked.Increment(ref flushes);
            started.Set();
            finish.Wait();
        };
        for (ulong number = 1; number <= 8192; number++) _store.TryWrite(number, HashAt(number), [1], WriteFlags.None);
        Assert.That(started.Wait(10_000), Is.True);
        for (ulong number = 8193; number <= 3 * 8192; number++) _store.TryWrite(number, HashAt(number), [1], WriteFlags.None);

        Task disposing = _store.DisposeAsync().AsTask();
        bool waited = !disposing.IsCompleted;
        _database.FailWalSync = syncFails;
        finish.Set();
        await disposing;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waited, Is.True);
            Assert.That(flushes, Is.EqualTo(syncFails ? 1 : 2));
        }
    }

    [Test]
    public void Deletes_no_range_from_the_files_when_the_database_cannot_be_synced()
    {
        _store.TryWrite(1, HashAt(1), [1], WriteFlags.None);
        _database.FailWalSync = true;

        Assert.That(() => _store.DeleteRange(1, 2), Throws.TypeOf<IOException>());
        Assert.That(_files.Contains(1, HashAt(1)), Is.True);
        _database.FailWalSync = false;
    }

    [Test]
    public void Does_not_bring_back_an_entry_pruned_meanwhile()
    {
        const ulong pruned = 3;
        StoreCanonicalChain(Pivot);
        byte[] prunedKey = KeyAt(pruned);
        // Pruned after the pass found the key, just before it reads the value.
        _database.ReadFunc = key =>
        {
            if (key.AsSpan().SequenceEqual(prunedKey)) _database.Remove(prunedKey);
            return _database.GetAll().FirstOrDefault(entry => entry.Key.AsSpan().SequenceEqual(key)).Value;
        };

        _store.MoveToPivot(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadFile(pruned), Is.Null);
            Assert.That(ReadFile(pruned + 1), Is.EqualTo(PayloadAt(pruned + 1)));
        }
    }

    [Test]
    public void Reclaims_only_ranges_that_moved_as_a_whole()
    {
        const ulong gap = 9000;
        const ulong length = 18000;
        _syncPivotStore.SyncPivot.Returns((length, TestItem.KeccakA));
        for (ulong height = 1; height <= length; height++)
        {
            if (height != gap) SetCanonical(height);
            Store(height);
        }

        _store.MoveToPivot(CancellationToken.None);

        List<(ulong From, ulong To)> reclaimed = _database.Reclaimed;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_database.ValueCount, Is.EqualTo(1));
            Assert.That(InDatabase(gap), Is.True);
            Assert.That(reclaimed, Has.Count.EqualTo(2));
            Assert.That(reclaimed, Has.None.Matches<(ulong From, ulong To)>(static range => range.From <= gap && gap < range.To));
            Assert.That(reclaimed, Has.All.Matches<(ulong From, ulong To)>(static range => range.To - range.From >= 8192));
        }
    }

    [Test]
    public async Task A_reader_never_misses_a_block_that_moves()
    {
        const int length = 1000;
        BlockStore blockStore = new(_database, TestTieredBlockDataStore.DatabaseOnly(_database));
        BlockStore reader = new(_database, _store);
        Block[] blocks = [.. Enumerable.Range(1, length).Select(static number => Build.A.Block.WithNumber((ulong)number).TestObject)];
        foreach (Block block in blocks)
        {
            _chainLevels.PersistLevel(block.Number, new ChainLevelInfo(true, new BlockInfo(block.Hash!, 1)));
            blockStore.Insert(block);
        }

        _syncPivotStore.SyncPivot.Returns(((ulong)length, TestItem.KeccakA));
        Task moving = Task.Run(() => _store.MoveToPivot(CancellationToken.None));
        int missed = 0;
        do
        {
            Parallel.ForEach(blocks, block =>
            {
                using MemoryManager<byte>? rlp = reader.GetOwnedRlp(block.Number, block.Hash!);
                if (rlp is null) Interlocked.Increment(ref missed);
            });
        } while (!moving.IsCompleted);

        await moving;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(missed, Is.Zero);
            Assert.That(_database.ValueCount, Is.Zero);
        }
    }

    [Test]
    public async Task Starts_and_moves_again_on_each_pivot_change()
    {
        StoreCanonicalChain(Pivot + 2);

        _store.StartMoving();
        Assert.That(() => _database.ValueCount, Is.EqualTo(2).After(10_000, 10));

        MovePivot(Pivot + 1);
        Assert.That(() => _database.ValueCount, Is.EqualTo(1).After(10_000, 10));

        await _store.DisposeAsync();
        Assert.That(_database.CountsWhenBlobFilesReclaimed, Is.EqualTo(new[] { 2 }), "once, after the first pass moved everything");
        MovePivot(Pivot + 2);
        await Task.Delay(50);
        Assert.That(_database.ValueCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Reclaims_the_blob_files_after_a_restart_only_until_that_succeeded([Values] bool interrupted)
    {
        StoreCanonicalChain(Pivot);
        // Stopped before it reclaimed.
        _store.MoveToPivot(CancellationToken.None);
        _database.InterruptReclaiming = interrupted;
        await StartAndStop();
        await StartAndStop();

        Assert.That(_database.CountsWhenBlobFilesReclaimed, Has.Count.EqualTo(interrupted ? 2 : 1));

        async Task StartAndStop()
        {
            TieredBlockDataStore store = new("blocks", _database, bareHashFallback: true, _files, FlatFileValueCopier.Instance, _syncPivotStore, _chainLevels, _historyCutoff, LimboLogs.Instance);
            int flushes = 0;
            _files.OnFlush = () => flushes++;
            store.StartMoving();
            Assert.That(() => flushes, Is.Positive.After(10_000, 10));
            // Disposing waits for the pass, which flushes just before it reclaims.
            await store.DisposeAsync();
        }
    }

    [Test]
    public void Keeps_a_value_that_was_written_again_while_it_moves()
    {
        StoreCanonicalChain(1);
        _files.OnBeginWrite = () => _files.TryWrite(1, HashAt(1), [7], WriteFlags.None);

        _store.MoveToPivot(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadFile(1), Is.EqualTo(new byte[] { 7 }));
            Assert.That(_database.ValueCount, Is.Zero);
        }
    }

    private void MovePivot(ulong number)
    {
        _syncPivotStore.SyncPivot.Returns((number, TestItem.KeccakA));
        _syncPivotStore.SyncPivotChanged += Raise.EventWith(new SyncPivotChangedEventArgs((number - 1, TestItem.KeccakA), (number, TestItem.KeccakA)));
    }

    private void StoreCanonicalChain(ulong length)
    {
        for (ulong height = 1; height <= length; height++)
        {
            SetCanonical(height);
            Store(height);
        }
    }

    private void SetCanonical(ulong height) => _chainLevels.PersistLevel(height, new ChainLevelInfo(true, new BlockInfo(HashAt(height), 1)));

    private void Store(ulong height, byte nonce = 0) => _database.Set(KeyAt(height, nonce), PayloadAt(height, nonce));

    private bool InDatabase(ulong height, byte nonce = 0) => _database.KeyExists(KeyAt(height, nonce));

    private byte[]? ReadFile(ulong height)
    {
        using IMemoryOwner<byte>? payload = _files.Get(height, HashAt(height));
        return payload?.Memory.ToArray();
    }

    private static Hash256 HashAt(ulong height, byte nonce = 0) => Keccak.Compute([.. height.ToBigEndianByteArray(), nonce]);

    private static byte[] PayloadAt(ulong height, byte nonce = 0) => [.. height.ToBigEndianByteArray(), nonce, 0xAA];

    private static byte[] KeyAt(ulong height, byte nonce = 0) => [.. height.ToBigEndianByteArray(), .. HashAt(height, nonce).Bytes];

    private readonly struct FirstByteDecoder : IValueDecoder<int?>
    {
        public int? Decode(ReadOnlySpan<byte> buffer) => buffer.IsEmpty ? null : buffer[0];
    }

    private sealed class RecordingDb : TestMemDb, IRangeRemovableKeyValueStore, IDbMeta
    {
        public int ValueCount => Keys.Count(static key => key.Length == TieredBlockDataStore.KeyLength);
        public List<int> CountsWhenBlobFilesReclaimed { get; } = [];

        bool IDbMeta.CompactReclaimingBlobFiles()
        {
            CountsWhenBlobFilesReclaimed.Add(ValueCount);
            return !InterruptReclaiming;
        }

        public List<(ulong From, ulong To)> Reclaimed { get; } = [];
        public bool FailWalSync { get; set; }
        public bool InterruptReclaiming { get; set; }

        void IDbMeta.SyncWal()
        {
            if (FailWalSync) throw new IOException("Test failure");
            Flush(onlyWal: true);
        }

        void IRangeRemovableKeyValueStore.ReclaimRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive) =>
            Reclaimed.Add((BinaryPrimitives.ReadUInt64BigEndian(firstKeyInclusive), BinaryPrimitives.ReadUInt64BigEndian(lastKeyExclusive)));
    }

    private sealed class CountingMemoryManager(byte[] bytes) : MemoryManager<byte>
    {
        public int DisposeCount { get; private set; }
        public override Span<byte> GetSpan() => bytes;
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => DisposeCount++;
    }

    private sealed class FailingFlushStore(FlatFileStore store) : IFlatFileStore, IDisposable
    {
        public bool FailFlush { get; set; }
        public Action? OnFlush { get; set; }
        public Action? OnBeginWrite { get; set; }

        public bool TakesWrites => store.TakesWrites;
        public IFlatFileWriter BeginWrite(ulong blockNumber)
        {
            OnBeginWrite?.Invoke();
            return store.BeginWrite(blockNumber);
        }

        public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) => store.TryWrite(blockNumber, blockHash, value, writeFlags);
        public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => store.Get(blockNumber, blockHash);
        public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => store.Contains(blockNumber, blockHash);
        public void Delete(ulong blockNumber, in ValueHash256 blockHash) => store.Delete(blockNumber, blockHash);
        public void DeleteRange(ulong fromInclusive, ulong toExclusive, Action syncDatabase) => store.DeleteRange(fromInclusive, toExclusive, syncDatabase);
        public void DropForks(ulong upToInclusive, Func<ulong, ValueHash256?> getCanonicalHash) => store.DropForks(upToInclusive, getCanonicalHash);
        public void Dispose() => store.Dispose();

        public void Flush()
        {
            if (FailFlush) throw new IOException("Test failure");
            OnFlush?.Invoke();
            store.Flush();
        }
    }
}
