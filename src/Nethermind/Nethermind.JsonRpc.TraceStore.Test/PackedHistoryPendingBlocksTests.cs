// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.JsonRpc.TraceStore.Test;

public class PackedHistoryPendingBlocksTests
{
    private static readonly TraceAddressIndex.Checkpoint Anchor = new(0, 0, TestItem.KeccakA, TestItem.KeccakA);
    private static Dictionary<Address, HashSet<int>> Groups() => new() { [TestItem.AddressA] = [0, 1], [TestItem.AddressB] = [1] };
    private static Block Block(int number = 1, byte fork = 0) => Build.A.Block.WithNumber(number).WithParentHash(Anchor.Hash)
        .WithExtraData([fork]).WithTransactions(
            Build.A.Transaction.WithHash(TestItem.KeccakB).TestObject, Build.A.Transaction.WithHash(TestItem.KeccakC).TestObject).TestObject;
    private static byte[] Key(Block block) => [(byte)'p', .. block.Hash!.Bytes];

    [Test]
    public void Reopen_preserves_exact_positions_and_prunes_only_finalized_heights([Values] bool empty)
    {
        using FaultDb db = new();
        Block first = Block(), fork = Block(1, 1), second = Block(2);
        using (PackedHistoryPendingBlocks journal = new(db, Anchor))
            foreach (Block block in new[] { first, fork, second }) journal.Stage(block, empty ? [] : Groups(), CancellationToken.None);
        using PackedHistoryPendingBlocks reopened = new(db, Anchor);
        foreach (Block block in new[] { first, fork, second })
        {
            bool validated = reopened.ContainsValidated(block, CancellationToken.None);
            int[] positions = reopened.FindPositions(block, TestItem.AddressA, CancellationToken.None);
            int[] absent = reopened.FindPositions(block, TestItem.AddressF, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(validated, Is.True);
                Assert.That(positions, Is.EqualTo(empty ? Array.Empty<int>() : new[] { 0, 1 }));
                Assert.That(absent, Is.Empty);
            }
        }
        reopened.Prune(1, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Read(first, CancellationToken.None), Is.Null);
            Assert.That(reopened.Read(fork, CancellationToken.None), Is.Null);
            Assert.That(reopened.ContainsValidated(second, CancellationToken.None), Is.True);
            Assert.That(db.Get(Key(first)), Is.Null);
        }
    }

    [Test]
    public void Read_returns_sorted_owned_positions_without_mutating_the_encoded_record([Values] bool buffered, [Values(2, 8192)] int addressCount)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: buffered);
        Block block = Block();
        Dictionary<Address, HashSet<int>> input = new() { [TestItem.AddressA] = [1, 0], [TestItem.AddressB] = [1] };
        for (int i = 2; i < addressCount; i++)
        {
            byte[] bytes = new byte[Address.Size];
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(Address.Size - sizeof(int)), i);
            input.Add(new(bytes), [1]);
        }
        journal.Stage(block, input, CancellationToken.None);
        Dictionary<Address, int[]> first = journal.Read(block, CancellationToken.None) ?? throw new AssertionException("Missing memberships");
        Assert.That(first[TestItem.AddressA], Is.EqualTo(new[] { 0, 1 }));
        first[TestItem.AddressA][0] = 1;
        first.Remove(TestItem.AddressB);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Dictionary<Address, int[]> second = journal.Read(block, CancellationToken.None) ?? throw new AssertionException("Missing memberships");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Progress.WriteLine($"Pending projection: addresses={addressCount}, allocated bytes={allocated}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocated, Is.LessThan(112L * addressCount + 4096), "Owned address/position outputs remain; avoid geometric dictionary growth");
            Assert.That(second.Count, Is.EqualTo(addressCount));
            Assert.That(second[TestItem.AddressA], Is.EqualTo(new[] { 0, 1 }));
            Assert.That(second[TestItem.AddressA], Is.Not.SameAs(first[TestItem.AddressA]));
            Assert.That(second[TestItem.AddressB], Is.EqualTo(new[] { 1 }));
            Assert.That(journal.FindPositions(block, TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
        }
    }

    [Test]
    public void Repeated_noop_prune_does_not_allocate_or_touch_storage([Values] bool checkpoint)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: true);
        for (int number = 1; number <= 64; number++) journal.Stage(Block(number), Groups(), CancellationToken.None);
        if (checkpoint) journal.Checkpoint(CancellationToken.None);
        journal.Prune(0, CancellationToken.None);
        long bytes = journal.Bytes;
        long reads = db.ReadsCount, writes = db.WritesCount;
        int syncs = db.SyncCalls;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int attempt = 0; attempt < 16; attempt++) journal.Prune(0, CancellationToken.None);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocated, Is.Zero);
            Assert.That(journal.Count, Is.EqualTo(64));
            Assert.That(journal.Bytes, Is.EqualTo(bytes));
            Assert.That(journal.DurableRecords, Is.EqualTo(checkpoint ? 64 : 0));
            Assert.That(journal.UncheckpointedRecords, Is.EqualTo(checkpoint ? 0 : 64));
            Assert.That(db.ReadsCount, Is.EqualTo(reads));
            Assert.That(db.WritesCount, Is.EqualTo(writes));
            Assert.That(db.SyncCalls, Is.EqualTo(syncs));
        }
        journal.Prune(1, CancellationToken.None);
        Assert.That(journal.Count, Is.EqualTo(63));
        journal.Prune(1, CancellationToken.None);
        Assert.That(journal.FindPositions(Block(2), TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public void Ram_retention_beyond_the_old_record_limit_checkpoints_and_reopens_with_fork_identity()
    {
        const int captured = 16_385;
        using FaultDb db = new();
        Block fork = Block(1, 1);
        long retainedBytes;
        using (PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: true))
        {
            long writes = db.WritesCount;
            int syncs = db.SyncCalls;
            for (int number = 1; number <= captured; number++) journal.Stage(Block(number), Groups(), CancellationToken.None);
            journal.Stage(fork, new() { [TestItem.AddressF] = [0] }, CancellationToken.None);
            retainedBytes = journal.Bytes;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(journal.Count, Is.EqualTo(captured + 1));
                Assert.That(journal.UnderPressure, Is.False, "the former record cap must not force an early packed publication");
                Assert.That(db.WritesCount, Is.EqualTo(writes));
                Assert.That(db.SyncCalls, Is.EqualTo(syncs));
                Assert.That(PackedHistoryPendingBlocks.MaxBlocks * 3 / 4 * (10L * 1024), Is.GreaterThan(500L * 1024 * 1024),
                    "10-KiB sparse records can cross the 500-MiB target before record-count pressure");
            }
            journal.Checkpoint(CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.SyncCalls, Is.EqualTo(syncs + 1));
                Assert.That(db.Get("pk64-tail/v2/manifest"u8), Has.Length.EqualTo((captured + 1) * 40));
            }
        }
        using PackedHistoryPendingBlocks reopened = new(db, Anchor, buffered: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Count, Is.EqualTo(captured + 1));
            Assert.That(reopened.Bytes, Is.EqualTo(retainedBytes));
            Assert.That(reopened.DurableRecords, Is.EqualTo(captured + 1));
            Assert.That(reopened.UncheckpointedRecords, Is.Zero);
            Assert.That(reopened.FindPositions(fork, TestItem.AddressF, CancellationToken.None), Is.EqualTo(new[] { 0 }));
            Assert.That(reopened.FindPositions(Block(), TestItem.AddressF, CancellationToken.None), Is.Empty);
        }
        foreach (int number in new[] { 1, 16_384, captured })
            Assert.That(reopened.FindPositions(Block(number), TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public void Manifest_beyond_the_larger_hard_record_bound_is_still_rejected()
    {
        using FaultDb db = new();
        using (PackedHistoryPendingBlocks initialized = new(db, Anchor)) { }
        db.Set("pk64-tail/v2/manifest"u8, new byte[(PackedHistoryPendingBlocks.MaxBlocks + 1) * 40]);
        Assert.Throws<InvalidDataException>(() => new PackedHistoryPendingBlocks(db, Anchor));
    }

    [Test]
    public void Ram_staging_writes_nothing_until_one_batched_checkpoint([Values] bool checkpoint)
    {
        using FaultDb db = new();
        Block first = Block(), fork = Block(1, 1), second = Block(2);
        using (PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: true))
        {
            long writes = db.WritesCount;
            int syncs = db.SyncCalls;
            foreach (Block block in new[] { first, fork, second }) journal.Stage(block, Groups(), CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db.WritesCount, Is.EqualTo(writes));
                Assert.That(db.SyncCalls, Is.EqualTo(syncs));
                Assert.That(journal.FindPositions(fork, TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
            }
            if (checkpoint)
            {
                journal.Checkpoint(CancellationToken.None);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(db.SyncCalls, Is.EqualTo(syncs + 1));
                    Assert.That(db.WritesCount - writes, Is.EqualTo(4), "three records plus one manifest");
                }
                journal.Checkpoint(CancellationToken.None);
                Assert.That(db.SyncCalls, Is.EqualTo(syncs + 1), "an unchanged boundary performs no sync");
            }
        }
        using PackedHistoryPendingBlocks reopened = new(db, Anchor, buffered: true);
        foreach (Block block in new[] { first, fork, second })
            Assert.That(reopened.ContainsValidated(block, CancellationToken.None), Is.EqualTo(checkpoint));
    }

    [Test]
    public void Mixed_durable_tail_and_lost_ram_regenerates_only_the_lost_records()
    {
        using FaultDb db = new();
        Block first = Block(), second = Block(2), third = Block(3);
        using (PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: true))
        {
            journal.Stage(first, Groups(), CancellationToken.None);
            journal.Checkpoint(CancellationToken.None);
            journal.Stage(second, Groups(), CancellationToken.None);
            journal.Stage(third, Groups(), CancellationToken.None);
            journal.Prune(1, CancellationToken.None);
        }
        using PackedHistoryPendingBlocks reopened = new(db, Anchor, buffered: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Count, Is.Zero, "pruning a durable prefix must not certify RAM-only survivors");
            Assert.That(reopened.Read(second, CancellationToken.None), Is.Null);
        }
        reopened.Stage(second, Groups(), CancellationToken.None);
        reopened.Stage(third, Groups(), CancellationToken.None);
        reopened.Checkpoint(CancellationToken.None);
        Assert.That(reopened.Count, Is.EqualTo(2));
    }

    [Test]
    public void Ram_checkpoint_fault_poison_and_cancellation_are_atomic([Values] bool sync)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: true);
        journal.Stage(Block(), Groups(), CancellationToken.None);
        journal.Stage(Block(2), Groups(), CancellationToken.None);
        using CancellationTokenSource cancelled = new(); cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => journal.Checkpoint(cancelled.Token));
        Assert.That(journal.IsPoisoned, Is.False);
        db.FailSync = sync; db.FailBatch = !sync;
        Assert.Throws<IOException>(() => journal.Checkpoint(CancellationToken.None));
        Assert.That(journal.IsPoisoned, Is.True);
        Assert.Throws<InvalidDataException>(() => journal.Checkpoint(CancellationToken.None));
        db.FailSync = db.FailBatch = false;
        using PackedHistoryPendingBlocks reopened = new(db, Anchor, buffered: true);
        Assert.That(reopened.Count, Is.EqualTo(sync ? 2 : 0));
    }

    [Test]
    public void Small_ram_capacity_backpressures_without_eviction([Values] bool bytesBudget)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor, buffered: true,
            maxBytes: bytesBudget ? 400 : 4096, maxBlocks: bytesBudget ? 10 : 1);
        journal.Stage(Block(), Groups(), CancellationToken.None);
        Assert.Throws<PackedHistoryPendingBlocks.CapacityException>(() => journal.Stage(Block(2), Groups(), CancellationToken.None));
        Assert.That(journal.FindPositions(Block(), TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
        journal.Prune(1, CancellationToken.None);
        journal.Stage(Block(2), Groups(), CancellationToken.None);
        Assert.That(journal.Count, Is.EqualTo(1));
    }

    [Test]
    public void Full_transaction_position_width_roundtrips()
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        Transaction[] txs = PackedHistoryFixture.Transactions(65536, Anchor.Hash);
        Block block = Build.A.Block.WithNumber(1).WithParentHash(Anchor.Hash).WithTransactions(txs).TestObject;
        journal.Stage(block, new() { [TestItem.AddressA] = [0, 65535] }, CancellationToken.None);
        Assert.That(journal.FindPositions(block, TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 65535 }));
    }

    [Test]
    public void Serialized_block_roundtrip_preserves_staged_transaction_identity()
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        Block original = Build.A.Block.WithNumber(1).WithParentHash(Anchor.Hash)
            .WithTransactions(PackedHistoryFixture.Transactions(2, Anchor.Hash)).TestObject;
        journal.Stage(original, Groups(), CancellationToken.None);
        BlockDecoder decoder = new();
        RlpReader reader = new(decoder.Encode(original));
        Block restored = decoder.Decode(ref reader) ?? throw new AssertionException("Missing decoded block");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored, Is.Not.SameAs(original));
            Assert.That(restored.Transactions[0], Is.Not.SameAs(original.Transactions[0]));
            Assert.That(restored.Hash, Is.EqualTo(original.Hash));
            Assert.That(Array.ConvertAll(restored.Transactions, tx => tx.Hash),
                Is.EqualTo(Array.ConvertAll(original.Transactions, tx => tx.Hash)));
            Assert.That(journal.FindPositions(restored, TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
        }
    }

    [Test]
    public void Duplicate_hash_is_idempotent_but_cannot_change_memberships()
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        Block block = Block();
        journal.Stage(block, Groups(), CancellationToken.None);
        int syncs = db.SyncCalls;
        journal.Stage(block, Groups(), CancellationToken.None);
        Assert.That(db.SyncCalls, Is.EqualTo(syncs));
        Assert.Throws<InvalidDataException>(() => journal.Stage(block, [], CancellationToken.None));
    }

    [Test]
    public void Changed_transaction_order_or_identity_is_rejected_even_after_cache_hit(
        [Values("parent", "number", "count", "hash", "missing-hash", "order")] string mismatch)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        Block original = Block();
        journal.Stage(original, Groups(), CancellationToken.None);
        Assert.That(journal.ContainsValidated(original, CancellationToken.None), Is.True);
        Block altered = original.WithReplacedHeader(original.Header.Clone());
        if (mismatch == "parent") altered.Header.ParentHash = TestItem.KeccakD;
        if (mismatch == "number") altered.Header.Number++;
        if (mismatch == "count") altered = altered.WithReplacedBody(altered.Body.WithChangedTransactions(original.Transactions[..1]));
        if (mismatch is "hash" or "missing-hash") altered = altered.WithReplacedBody(altered.Body.WithChangedTransactions(
            [new Transaction { Hash = mismatch == "hash" ? TestItem.KeccakD : null }, original.Transactions[1]]));
        if (mismatch == "order") altered = altered.WithReplacedBody(altered.Body.WithChangedTransactions([original.Transactions[1], original.Transactions[0]]));
        Assert.Throws<InvalidDataException>(() => journal.Read(altered, CancellationToken.None));
        Assert.That(journal.FindPositions(original, TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public void Malformed_record_never_certifies_coverage(
        [Values("missing", "length", "digest", "magic", "parent", "proof", "count", "position", "position-order", "offset", "address-order", "trailing")] string corruption)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        Block block = Block();
        journal.Stage(block, Groups(), CancellationToken.None);
        byte[] bytes = db.Get(Key(block)) ?? throw new AssertionException("Missing staged record");
        if (corruption == "missing") db.Set(Key(block), null);
        else if (corruption == "length") db.Set(Key(block), [.. bytes, 0]);
        else
        {
            switch (corruption)
            {
                case "digest": bytes[^1] ^= 1; break;
                case "magic": bytes[0] ^= 1; break;
                case "parent": bytes[40] ^= 1; break;
                case "proof": bytes[84] ^= 1; break;
                case "count": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(76), -1); break;
                case "position":
                    int payload = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(140));
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(payload), 2); break;
                case "position-order":
                    int directory = 116;
                    int groups = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(76));
                    while (directory < 116 + groups * 28 && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directory + 20)) < 2)
                        directory += 28;
                    Assert.That(directory, Is.LessThan(116 + groups * 28), "The fixture needs a group with two positions to corrupt");
                    int start = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directory + 24));
                    ushort first = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(start));
                    ushort secondPosition = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(start + 2));
                    Assert.That(first, Is.LessThan(secondPosition));
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(start), secondPosition);
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(start + 2), first); break;
                case "offset": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(140), int.MaxValue); break;
                case "address-order":
                    int second = 144;
                    bytes.AsSpan(116, 20).CopyTo(bytes.AsSpan(second, 20)); break;
                case "trailing": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(76), 0); break;
            }
            if (corruption != "digest") SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32), bytes.AsSpan(bytes.Length - 32));
            db.Set(Key(block), bytes);
        }
        Assert.Throws<InvalidDataException>(() => journal.ContainsValidated(block, CancellationToken.None));
    }

    [Test]
    public void Anchor_mismatches_fail_closed([Values("genesis", "hash", "from", "to")] string mismatch)
    {
        using FaultDb db = new();
        using (PackedHistoryPendingBlocks journal = new(db, Anchor)) journal.Stage(Block(), Groups(), CancellationToken.None);
        TraceAddressIndex.Checkpoint changed = Anchor with
        {
            Genesis = mismatch == "genesis" ? TestItem.KeccakB : Anchor.Genesis,
            Hash = mismatch == "hash" ? TestItem.KeccakB : Anchor.Hash,
            From = mismatch == "from" ? 1 : 0,
            To = mismatch == "to" || mismatch == "from" ? 1 : 0
        };
        Assert.Throws<InvalidDataException>(() => new PackedHistoryPendingBlocks(db, changed));
    }

    [Test]
    public void Capacity_is_recoverable_and_does_not_poison([Values] bool bytesBudget)
    {
        using FaultDb db = new();
        using (PackedHistoryPendingBlocks initial = new(db, Anchor)) { }
        int count = bytesBudget ? 8 : PackedHistoryPendingBlocks.MaxBlocks;
        byte[] manifest = new byte[count * 40];
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(manifest.AsSpan(i * 40 + 28), i + 1);
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(i * 40 + 32), 1);
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(i * 40 + 36), bytesBudget ? 128 * 1024 * 1024 : 148);
        }
        db.Set("pk64-tail/v2/manifest"u8, manifest);
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        Assert.Throws<PackedHistoryPendingBlocks.CapacityException>(() => journal.Stage(Block(2), Groups(), CancellationToken.None));
        Assert.That(journal.IsPoisoned, Is.False);
        journal.Prune(1, CancellationToken.None);
        journal.Stage(Block(2), Groups(), CancellationToken.None);
        Assert.That(journal.ContainsValidated(Block(2), CancellationToken.None), Is.True);
    }

    [Test]
    public void Cancelled_precommit_is_retryable([Values] bool staged)
    {
        using FaultDb db = new();
        using PackedHistoryPendingBlocks journal = new(db, Anchor);
        if (staged) journal.Stage(Block(), Groups(), CancellationToken.None);
        using CancellationTokenSource cancellation = new(); cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => journal.Stage(Block(), Groups(), cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => journal.Prune(1, cancellation.Token));
        Assert.That(journal.IsPoisoned, Is.False);
        journal.Stage(Block(), Groups(), CancellationToken.None);
        Assert.That(journal.FindPositions(Block(), TestItem.AddressA, CancellationToken.None), Is.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public void Batch_or_sync_failure_poison_until_reopen([Values] bool prune, [Values] bool sync)
    {
        using FaultDb db = new();
        PackedHistoryPendingBlocks journal = new(db, Anchor);
        journal.Stage(Block(), Groups(), CancellationToken.None);
        db.FailBatch = !sync; db.FailSync = sync;
        Assert.Throws<IOException>(() => { if (prune) journal.Prune(1, CancellationToken.None); else journal.Stage(Block(2), Groups(), CancellationToken.None); });
        Assert.Throws<InvalidDataException>(() => journal.Read(Block(), CancellationToken.None));
        db.FailBatch = db.FailSync = false;
        journal.Dispose();
        using PackedHistoryPendingBlocks reopened = new(db, Anchor);
        bool first = reopened.ContainsValidated(Block(), CancellationToken.None);
        bool second = reopened.ContainsValidated(Block(2), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(!prune || !sync));
            Assert.That(second, Is.EqualTo(!prune && sync));
        }
    }

    internal sealed class FaultDb : MemDb, IDb
    {
        internal bool FailBatch, FailSync;
        internal int SyncCalls;
        public void SyncWal() { SyncCalls++; if (FailSync) throw new IOException("Injected pending WAL sync failure"); }
        public override IWriteBatch StartWriteBatch() => new FaultBatch(new InMemoryWriteBatch(this), () => FailBatch);
    }
    private sealed class FaultBatch(IWriteBatch inner, Func<bool> fail) : IWriteBatch
    {
        private int _writes;
        public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (fail() && ++_writes == 2) throw new IOException("Injected pending batch staging failure");
            inner.Set(key, value, flags);
        }
        public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);
        public void Clear() => inner.Clear();
        public void Dispose() => inner.Dispose();
    }
}
