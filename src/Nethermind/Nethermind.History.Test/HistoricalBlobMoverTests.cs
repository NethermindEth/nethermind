// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Historical;
using Nethermind.Blockchain.Receipts;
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

#nullable enable

namespace Nethermind.History.Test;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class HistoricalBlobMoverTests
{
    private const ulong Pivot = 10;
    private static readonly string[] DataNames = [DbNames.Blocks, DbNames.Receipts, DbNames.BlockAccessLists];

    private readonly TempPath _directory = TempPath.GetTempDirectory();
    private readonly ISyncPivotStore _syncPivotStore = Substitute.For<ISyncPivotStore>();
    private readonly IHistoryPruner _historyPruner = Substitute.For<IHistoryPruner>();
    private readonly ChainLevelInfoRepository _chainLevels = new(new MemDb());
    private readonly Dictionary<string, RecordingDb> _databases = DataNames.ToDictionary(static name => name, static _ => new RecordingDb());
    private Dictionary<string, FailingFlushStore> _files = null!;
    private HistoricalBlobMover _mover = null!;

    [SetUp]
    public void SetUp()
    {
        _syncPivotStore.SyncPivot.Returns((Pivot, TestItem.KeccakA));
        _historyPruner.CutoffBlockNumber.Returns((ulong?)null);
        _historyPruner.BalCutoffBlockNumber.Returns((ulong?)null);
        _files = DataNames.ToDictionary(static name => name, name =>
            new FailingFlushStore(new HistoricalBlobStore(Path.Combine(_directory.Path, name), HistoricalBlobCodec.None, _syncPivotStore)));
        TestMemColumnsDb<ReceiptsColumns> receiptsDb = new();
        receiptsDb.SetColumnDb(ReceiptsColumns.Blocks, _databases[DbNames.Receipts]);
        _mover = new HistoricalBlobMover(_syncPivotStore, _historyPruner, _chainLevels,
            _databases[DbNames.Blocks], receiptsDb, _databases[DbNames.BlockAccessLists],
            _files[DbNames.Blocks], _files[DbNames.Receipts], _files[DbNames.BlockAccessLists], LimboLogs.Instance);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _mover.DisposeAsync();
        foreach (FailingFlushStore files in _files.Values) files.Dispose();
        _directory.Dispose();
    }

    [Test]
    public void Moves_canonical_entries_up_to_the_pivot_and_drops_their_orphans([ValueSource(nameof(DataNames))] string name)
    {
        const ulong withoutCanonicalBlock = 5;
        const ulong withoutCanonicalEntry = 7;
        byte[] bareHashKey = HashAt(1, nonce: 1).BytesToArray();
        _databases[name].Set(bareHashKey, [1]);
        for (ulong height = 1; height <= Pivot + 1; height++)
        {
            if (height != withoutCanonicalBlock) SetCanonical(height);
            if (height != withoutCanonicalEntry) Store(name, height);
            Store(name, height, nonce: 1);
        }

        _mover.MoveToPivot(CancellationToken.None);
        _mover.MoveToPivot(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_databases[name].KeyExists(bareHashKey), Is.True);
            for (ulong height = 1; height <= Pivot + 1; height++)
            {
                bool moved = height is <= Pivot and not withoutCanonicalBlock and not withoutCanonicalEntry;
                Assert.That(ReadFile(name, height), Is.EqualTo(moved ? PayloadAt(height) : null), $"file {height}");
                Assert.That(InDatabase(name, height), Is.EqualTo(!moved && height != withoutCanonicalEntry), $"database {height}");
                Assert.That(InDatabase(name, height, nonce: 1), Is.EqualTo(!moved), $"orphan {height}");
            }
        }
    }

    [Test]
    public void Leaves_what_is_to_be_pruned([Values(null, 4UL)] ulong? cutoff, [Values(null, 6UL)] ulong? balCutoff)
    {
        _historyPruner.CutoffBlockNumber.Returns(cutoff);
        _historyPruner.BalCutoffBlockNumber.Returns(balCutoff);
        foreach (string name in DataNames) StoreCanonicalChain(name, Pivot);

        _mover.MoveToPivot(CancellationToken.None);

        _historyPruner.Received(cutoff is null && balCutoff is null ? 0 : 1).SchedulePruneHistory();
        using (Assert.EnterMultipleScope())
        {
            foreach (string name in DataNames)
            {
                ulong firstMoved = (name == DbNames.BlockAccessLists ? balCutoff : cutoff) ?? 0;
                for (ulong height = 1; height <= Pivot; height++)
                {
                    Assert.That(_files[name].Contains(height, HashAt(height)), Is.EqualTo(height >= firstMoved), $"{name} {height}");
                    Assert.That(InDatabase(name, height), Is.EqualTo(height < firstMoved), $"{name} {height}");
                }
            }
        }
    }

    [Test]
    public void Deletes_from_the_database_only_after_a_flush([ValueSource(nameof(DataNames))] string name)
    {
        StoreCanonicalChain(name, Pivot);
        _files[name].FailFlush = true;

        Assert.That(() => _mover.MoveToPivot(CancellationToken.None), Throws.TypeOf<IOException>());
        Assert.That(_databases[name].Count, Is.EqualTo(Pivot));

        // The next pass finds the entries in both places.
        _files[name].FailFlush = false;
        _mover.MoveToPivot(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_databases[name].Count, Is.Zero);
            for (ulong height = 1; height <= Pivot; height++) Assert.That(ReadFile(name, height), Is.EqualTo(PayloadAt(height)));
        }
    }

    [Test]
    public void Does_not_bring_back_an_entry_pruned_meanwhile([ValueSource(nameof(DataNames))] string name)
    {
        const ulong pruned = 3;
        StoreCanonicalChain(name, Pivot);
        RecordingDb database = _databases[name];
        byte[] prunedKey = KeyAt(pruned);
        // Pruned after the pass found the key, just before it reads the value.
        database.ReadFunc = key =>
        {
            if (key.AsSpan().SequenceEqual(prunedKey)) database.Remove(prunedKey);
            return database.GetAll().FirstOrDefault(entry => entry.Key.AsSpan().SequenceEqual(key)).Value;
        };

        _mover.MoveToPivot(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadFile(name, pruned), Is.Null);
            Assert.That(ReadFile(name, pruned + 1), Is.EqualTo(PayloadAt(pruned + 1)));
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
            Store(DbNames.Blocks, height);
        }

        _mover.MoveToPivot(CancellationToken.None);

        List<(ulong From, ulong To)> reclaimed = _databases[DbNames.Blocks].Reclaimed;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_databases[DbNames.Blocks].Count, Is.EqualTo(1));
            Assert.That(InDatabase(DbNames.Blocks, gap), Is.True);
            Assert.That(reclaimed, Has.Count.EqualTo(2));
            Assert.That(reclaimed, Has.None.Matches<(ulong From, ulong To)>(static range => range.From <= gap && gap < range.To));
            Assert.That(reclaimed, Has.All.Matches<(ulong From, ulong To)>(static range => range.To - range.From >= 8192));
        }
    }

    [Test]
    public async Task A_reader_never_misses_a_block_that_moves()
    {
        const int length = 1000;
        _syncPivotStore.SyncPivot.Returns(((ulong)length, TestItem.KeccakA));
        BlockStore blockStore = new(_databases[DbNames.Blocks], NullHistoricalBlobStore.Instance);
        BlockStore reader = new(_databases[DbNames.Blocks], _files[DbNames.Blocks]);
        Block[] blocks = [.. Enumerable.Range(1, length).Select(static number => Build.A.Block.WithNumber((ulong)number).TestObject)];
        foreach (Block block in blocks)
        {
            _chainLevels.PersistLevel(block.Number, new ChainLevelInfo(true, new BlockInfo(block.Hash!, 1)));
            blockStore.Insert(block);
        }

        Task moving = Task.Run(() => _mover.MoveToPivot(CancellationToken.None));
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
            Assert.That(_databases[DbNames.Blocks].Count, Is.Zero);
        }
    }

    [Test]
    public async Task Starts_after_the_migrations_and_again_on_each_pivot_change()
    {
        StoreCanonicalChain(DbNames.BlockAccessLists, Pivot + 2);
        RecordingDb database = _databases[DbNames.BlockAccessLists];
        TaskCompletionSource migrations = new(TaskCreationOptions.RunContinuationsAsynchronously);

        _mover.Start(migrations.Task);
        await Task.Delay(50);
        Assert.That(database.Count, Is.EqualTo(Pivot + 2));

        migrations.SetResult();
        Assert.That(() => database.Count, Is.EqualTo(2).After(10_000, 10));

        MovePivot(Pivot + 1);
        Assert.That(() => database.Count, Is.EqualTo(1).After(10_000, 10));

        await _mover.DisposeAsync();
        MovePivot(Pivot + 2);
        await Task.Delay(50);
        Assert.That(database.Count, Is.EqualTo(1));
    }

    private void MovePivot(ulong number)
    {
        _syncPivotStore.SyncPivot.Returns((number, TestItem.KeccakA));
        _syncPivotStore.SyncPivotChanged += Raise.EventWith(new SyncPivotChangedEventArgs((number - 1, TestItem.KeccakA), (number, TestItem.KeccakA)));
    }

    private void StoreCanonicalChain(string name, ulong length)
    {
        for (ulong height = 1; height <= length; height++)
        {
            SetCanonical(height);
            Store(name, height);
        }
    }

    private void SetCanonical(ulong height) => _chainLevels.PersistLevel(height, new ChainLevelInfo(true, new BlockInfo(HashAt(height), 1)));

    private void Store(string name, ulong height, byte nonce = 0) => _databases[name].Set(KeyAt(height, nonce), PayloadAt(height, nonce));

    private bool InDatabase(string name, ulong height, byte nonce = 0) => _databases[name].KeyExists(KeyAt(height, nonce));

    private byte[]? ReadFile(string name, ulong height)
    {
        using IMemoryOwner<byte>? payload = _files[name].Get(height, HashAt(height));
        return payload?.Memory.ToArray();
    }

    private static Hash256 HashAt(ulong height, byte nonce = 0) => Keccak.Compute([.. height.ToBigEndianByteArray(), nonce]);

    private static byte[] PayloadAt(ulong height, byte nonce = 0) => [.. height.ToBigEndianByteArray(), nonce, 0xAA];

    private static byte[] KeyAt(ulong height, byte nonce = 0) => [.. height.ToBigEndianByteArray(), .. HashAt(height, nonce).Bytes];

    private sealed class RecordingDb : TestMemDb, IRangeRemovableKeyValueStore
    {
        public List<(ulong From, ulong To)> Reclaimed { get; } = [];

        void IRangeRemovableKeyValueStore.ReclaimRange(ReadOnlySpan<byte> firstKeyInclusive, ReadOnlySpan<byte> lastKeyExclusive) =>
            Reclaimed.Add((firstKeyInclusive[..8].ReadEthUInt64(), lastKeyExclusive[..8].ReadEthUInt64()));
    }

    private sealed class FailingFlushStore(HistoricalBlobStore store) : IHistoricalBlobStore, IDisposable
    {
        public bool FailFlush { get; set; }

        public IHistoricalBlobWriter BeginWrite(ulong blockNumber) => store.BeginWrite(blockNumber);
        public bool TryBeginWrite(ulong blockNumber, in ValueHash256 blockHash, [NotNullWhen(true)] out IHistoricalBlobWriter? writer) => store.TryBeginWrite(blockNumber, blockHash, out writer);
        public bool TryWrite(ulong blockNumber, in ValueHash256 blockHash, ReadOnlySpan<byte> value, WriteFlags writeFlags) => store.TryWrite(blockNumber, blockHash, value, writeFlags);
        public MemoryManager<byte>? Get(ulong blockNumber, in ValueHash256 blockHash) => store.Get(blockNumber, blockHash);
        public bool Contains(ulong blockNumber, in ValueHash256 blockHash) => store.Contains(blockNumber, blockHash);
        public void Delete(ulong blockNumber, in ValueHash256 blockHash) => store.Delete(blockNumber, blockHash);
        public void DeleteRange(ulong fromInclusive, ulong toExclusive) => store.DeleteRange(fromInclusive, toExclusive);
        public void Dispose() => store.Dispose();

        public void Flush()
        {
            if (FailFlush) throw new IOException("Test failure");
            store.Flush();
        }
    }
}
