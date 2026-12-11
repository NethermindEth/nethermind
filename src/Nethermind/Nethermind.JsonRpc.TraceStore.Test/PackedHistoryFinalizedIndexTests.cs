// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.JsonRpc.TraceStore.Ots;
using NUnit.Framework;

namespace Nethermind.JsonRpc.TraceStore.Test;

public class PackedHistoryFinalizedIndexTests
{
    private static readonly Block Genesis = Build.A.Block.Genesis.TestObject;
    private static readonly TraceAddressIndex.Checkpoint Anchor = new(0, 0, Genesis.Hash!, Genesis.Hash!);
    private static Block Child(Block parent, int transactions)
    {
        Transaction[] txs = PackedHistoryFixture.Transactions(transactions,
            parent.Hash ?? throw new AssertionException("Synthetic parent must have a hash"));
        return Build.A.Block.WithParent(parent).WithTransactions(txs).TestObject;
    }
    private static Dictionary<Address, int[]> Groups(int count) => count == 0 ? []
        : new() { [TestItem.AddressA] = Enumerable.Range(0, count).ToArray() };

    [Test]
    public void Append_requires_observed_finality_and_reopen_preserves_chunked_positions([Values(1, 5000, 65536)] int count)
    {
        using FaultColumns db = new();
        Block block = Child(Genesis, count), empty = Child(block, 0);
        using (PackedHistoryFinalizedIndex index = new(db, Anchor))
        {
            Assert.Throws<InvalidDataException>(() => index.Append(block, Groups(count), CancellationToken.None));
            index.ObserveFinality(empty.Header, CancellationToken.None);
            index.Append(block, Groups(count), CancellationToken.None);
            index.Append(empty, [], CancellationToken.None);
            Assert.That(index.Current.To, Is.EqualTo(2));
        }
        using PackedHistoryFinalizedIndex reopened = new(db, Anchor);
        ulong[] ids = db.GetColumnDb(PackedHistoryFinalizedColumns.Packed).GetAll()
            .SelectMany(pair => PackedHistoryReader.Decode(pair.Value ?? throw new AssertionException("Missing chunk"))).Order().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ids, Is.EqualTo(Enumerable.Range(0, count).Select(i => (1ul << 16) | (uint)i)));
            Assert.That(reopened.Current.To, Is.EqualTo(2));
            Assert.That(db.GetColumnDb(PackedHistoryFinalizedColumns.Meta).GetAllKeys().Any(key => key.Length == 5 && key[0] == (byte)'u'), Is.False,
                "Finalized history must not retain packed rollback lists");
        }
    }

    [Test]
    public void Batch_merges_an_address_tail_once_and_syncs_once([Values(0, 1, 3000, 4096)] int positions)
    {
        using FaultColumns db = new();
        using PackedHistoryFinalizedIndex index = new(db, Anchor);
        Block first = Child(Genesis, positions), second = Child(first, positions), third = Child(second, positions);
        index.ObserveFinality(third.Header, CancellationToken.None);
        long before = ((MemDb)db.GetColumnDb(PackedHistoryFinalizedColumns.Packed)).WritesCount;
        int syncs = db.SyncCalls;
        index.AppendBatch([(first.Header, first.Transactions.Length, Groups(positions)),
            (second.Header, second.Transactions.Length, Groups(positions)), (third.Header, third.Transactions.Length, Groups(positions))], CancellationToken.None);
        ulong[] actual = db.GetColumnDb(PackedHistoryFinalizedColumns.Packed).GetAll()
            .SelectMany(pair => PackedHistoryReader.Decode(pair.Value ?? throw new AssertionException("Missing chunk"))).Order().ToArray();
        ulong[] expected = Enumerable.Range(1, 3).SelectMany(number => Enumerable.Range(0, positions)
            .Select(position => ((ulong)number << 16) | (uint)position)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(index.Current.To, Is.EqualTo(3));
            Assert.That(db.SyncCalls, Is.EqualTo(syncs + 1));
            Assert.That(((MemDb)db.GetColumnDb(PackedHistoryFinalizedColumns.Packed)).WritesCount - before,
                Is.EqualTo((expected.Length + PackedHistoryReader.ChunkCount - 1) / PackedHistoryReader.ChunkCount), "each resulting chunk is written once, not once per block");
        }
    }

    [Test]
    public void Repeated_address_tail_appends_reuse_bounded_scratch_without_aliasing_published_chunks([Values(4000, 5000)] int positionCount)
    {
        const int addressCount = 64;
        using FaultColumns db = new();
        using PackedHistoryFinalizedIndex index = new(db, Anchor);
        Block first = Child(Genesis, positionCount), second = Child(first, 1);
        Dictionary<Address, int[]> initial = [], appended = [];
        for (int i = 0; i < addressCount; i++)
        {
            byte[] bytes = new byte[20];
            bytes[^1] = (byte)i;
            Address address = new(bytes);
            initial.Add(address, Enumerable.Range(0, positionCount - i).ToArray());
            appended.Add(address, [0]);
        }
        index.ObserveFinality(second.Header, CancellationToken.None);
        index.Append(first, initial, CancellationToken.None);
        IDb packed = db.GetColumnDb(PackedHistoryFinalizedColumns.Packed);
        _ = PackedHistoryReader.Decode(packed.GetAll().First().Value);

        long before = GC.GetAllocatedBytesForCurrentThread();
        index.Append(second, appended, CancellationToken.None);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Progress.WriteLine($"Finalized append: addresses={addressCount}, allocated bytes={allocated}");
        Assert.That(allocated, Is.LessThan(256 * 1024), "Writer-only decode and merge scratch must not allocate owned posting arrays");

        int chunks = 0;
        foreach (IGrouping<byte, KeyValuePair<byte[], byte[]>> address in packed.GetAll().GroupBy(pair => pair.Key[19]))
        {
            ulong[] expected = Enumerable.Range(0, positionCount - address.Key)
                .Select(position => (1ul << 16) | (uint)position).Append(2ul << 16).ToArray();
            ulong[] actual = address.SelectMany(pair => PackedHistoryReader.Decode(pair.Value)).Order().ToArray();
            Assert.That(actual, Is.EqualTo(expected));
            chunks += address.Count();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunks, Is.EqualTo(addressCount * ((positionCount + PackedHistoryReader.ChunkCount) / PackedHistoryReader.ChunkCount)));
            Assert.That(index.Current.To, Is.EqualTo(2));
        }
    }

    [Test]
    public void Prepared_header_count_and_memberships_publish_without_a_block_body([Values(0, 2)] int count)
    {
        using FaultColumns db = new();
        using PackedHistoryFinalizedIndex index = new(db, Anchor);
        BlockHeader header = Child(Genesis, count).Header;
        byte[] identity = [.. (header.Hash ?? throw new AssertionException("Missing header hash")).Bytes, .. Anchor.Hash.Bytes];
        index.ObserveFinality(header, CancellationToken.None);
        index.AppendBatch([(header, count, Groups(count))], CancellationToken.None);
        ulong[] ids = db.GetColumnDb(PackedHistoryFinalizedColumns.Packed).GetAll()
            .SelectMany(pair => PackedHistoryReader.Decode(pair.Value ?? throw new AssertionException("Missing chunk"))).Order().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.Current.To, Is.EqualTo(1));
            Assert.That(index.Current.Hash, Is.EqualTo(header.Hash));
            Assert.That(db.GetColumnDb(PackedHistoryFinalizedColumns.Meta).Get(PackedHistoryFixture.BlockKey(1)),
                Is.EqualTo(identity));
            Assert.That(ids, Is.EqualTo(Enumerable.Range(0, count).Select(position => (1ul << 16) | (uint)position)));
        }
    }

    [TestCase(-1, new int[] { 0 })]
    [TestCase(65537, new int[] { 0 })]
    [TestCase(0, new int[] { 0 })]
    [TestCase(1, new int[] { -1 })]
    [TestCase(1, new int[] { 1 })]
    [TestCase(65536, new int[] { 65536 })]
    [TestCase(2, new int[] { 0, 0 })]
    [TestCase(2, new int[] { 1, 0 })]
    [TestCase(1, new int[0])]
    public void Prepared_metadata_rejects_invalid_transaction_counts_and_positions_before_commit(int count, int[] positions)
    {
        using FaultColumns db = new();
        using PackedHistoryFinalizedIndex index = new(db, Anchor);
        BlockHeader header = Child(Genesis, 1).Header;
        index.ObserveFinality(header, CancellationToken.None);
        int syncs = db.SyncCalls;
        int[] original = (int[])positions.Clone();
        Assert.Throws<InvalidDataException>(() => index.AppendBatch(
            [(header, count, new() { [TestItem.AddressA] = positions })], CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(index.Current, Is.EqualTo(Anchor));
            Assert.That(index.IsPoisoned, Is.False);
            Assert.That(positions, Is.EqualTo(original));
            Assert.That(db.SyncCalls, Is.EqualTo(syncs));
            Assert.That(db.GetColumnDb(PackedHistoryFinalizedColumns.Packed).GetAllKeys(), Is.Empty);
        }
    }

    [Test]
    public void Precommit_cancellation_is_retryable_but_cancellation_inside_atomic_commit_does_not_interrupt_publication([Values] bool duringCommit)
    {
        using FaultColumns db = new();
        using PackedHistoryFinalizedIndex index = new(db, Anchor);
        Block block = Child(Genesis, 1);
        index.ObserveFinality(block.Header, CancellationToken.None);
        using CancellationTokenSource cancellation = new();
        if (duringCommit) db.BeforeBatch = cancellation.Cancel;
        else cancellation.Cancel();
        if (duringCommit)
        {
            index.Append(block, Groups(1), cancellation.Token);
            Assert.That(index.Current.To, Is.EqualTo(1));
        }
        else
        {
            Assert.Throws<OperationCanceledException>(() => index.Append(block, Groups(1), cancellation.Token));
            Assert.That(index.Current.To, Is.Zero);
            index.Append(block, Groups(1), CancellationToken.None);
            Assert.That(index.Current.To, Is.EqualTo(1));
        }
    }

    [Test]
    public void Batch_and_sync_failure_fail_closed_until_reopen([Values] bool sync, [Values(1, 3)] int blockCount)
    {
        using FaultColumns db = new();
        PackedHistoryFinalizedIndex index = new(db, Anchor);
        List<(BlockHeader Header, int TransactionCount, Dictionary<Address, int[]> Groups)> blocks = [];
        Block parent = Genesis;
        for (int i = 0; i < blockCount; i++)
        {
            parent = Child(parent, 1);
            blocks.Add((parent.Header, parent.Transactions.Length, Groups(1)));
        }
        index.ObserveFinality(parent.Header, CancellationToken.None);
        db.FailBatch = !sync; db.FailSync = sync;
        Assert.Throws<IOException>(() => index.AppendBatch(blocks, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => _ = index.Current);
        Assert.That(index.IsPoisoned, Is.True);
        index.Dispose(); db.FailBatch = db.FailSync = false;
        using PackedHistoryFinalizedIndex reopened = new(db, Anchor);
        Assert.That(reopened.Current.To, Is.EqualTo(sync ? blockCount : 0));
        if (!sync) reopened.AppendBatch(blocks, CancellationToken.None);
        Assert.That(reopened.Current.To, Is.EqualTo(blockCount));
    }

    [Test]
    public void Corrupt_or_mismatched_checkpoint_and_watermark_fail_closed(
        [Values("genesis", "anchor", "checkpoint", "watermark", "identity", "repaired")] string corruption)
    {
        using FaultColumns db = new();
        Block block = Child(Genesis, 1);
        using (PackedHistoryFinalizedIndex index = new(db, Anchor))
        {
            index.ObserveFinality(block.Header, CancellationToken.None);
            index.Append(block, Groups(1), CancellationToken.None);
        }
        TraceAddressIndex.Checkpoint anchor = corruption switch
        {
            "genesis" => Anchor with { Genesis = TestItem.KeccakB, Hash = TestItem.KeccakB },
            "anchor" => new(0, 1, Anchor.Genesis, TestItem.KeccakB),
            _ => Anchor
        };
        IDb meta = db.GetColumnDb(PackedHistoryFinalizedColumns.Meta);
        if (corruption == "checkpoint") meta.Set("pk64-finalized/v1/current"u8, [1]);
        if (corruption == "watermark") meta.Set("pk64-finalized/v1/observed-finality"u8, [1]);
        if (corruption == "identity") meta.Set(PackedHistoryFixture.BlockKey(1), new byte[63]);
        db.Repaired = corruption == "repaired";
        Assert.Throws<InvalidDataException>(() => new PackedHistoryFinalizedIndex(db, anchor));
    }

    private sealed class FaultColumns : IColumnsDb<PackedHistoryFinalizedColumns>
    {
        private readonly MemColumnsDb<PackedHistoryFinalizedColumns> _inner = new();
        internal bool FailBatch, FailSync, Repaired;
        internal int SyncCalls;
        internal Action? BeforeBatch;
        public bool WasRepairedOnOpen => Repaired;
        public IEnumerable<PackedHistoryFinalizedColumns> ColumnKeys => _inner.ColumnKeys;
        public IDb GetColumnDb(PackedHistoryFinalizedColumns key) => _inner.GetColumnDb(key);
        public IColumnsWriteBatch<PackedHistoryFinalizedColumns> StartWriteBatch()
        {
            BeforeBatch?.Invoke(); return new FaultBatch(_inner.StartWriteBatch(), FailBatch);
        }
        public IColumnDbSnapshot<PackedHistoryFinalizedColumns> CreateSnapshot() => _inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => _inner.Flush(onlyWal);
        public void SyncWal() { SyncCalls++; if (FailSync) throw new IOException("Injected finalized sync failure"); }
        public void Dispose() => _inner.Dispose();
    }
    private sealed class FaultBatch(IColumnsWriteBatch<PackedHistoryFinalizedColumns> inner, bool fail) : IColumnsWriteBatch<PackedHistoryFinalizedColumns>
    {
        private int _writes;
        public IWriteBatch GetColumnBatch(PackedHistoryFinalizedColumns key)
        {
            if (fail && ++_writes == 2) throw new IOException("Injected finalized batch failure");
            return inner.GetColumnBatch(key);
        }
        public void Clear() => inner.Clear();
        public void Dispose() => inner.Dispose();
    }
}
