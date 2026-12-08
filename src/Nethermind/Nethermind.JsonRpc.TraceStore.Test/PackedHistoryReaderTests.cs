// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Logging;
using Nethermind.State;
using NUnit.Framework;
using NSubstitute;
using Testably.Abstractions;

namespace Nethermind.JsonRpc.TraceStore.Test;

public class PackedHistoryReaderTests
{
    private static readonly TraceAddressIndex.Checkpoint Coverage = new(1, 100000, TestItem.KeccakA, TestItem.KeccakB);

    [TestCase(false, 0ul, 0ul, new int[0])]
    [TestCase(false, 1ul << 16, (3ul << 16) - 1, new[] { 1 })]
    [TestCase(true, 1ul << 16, (3ul << 16) - 1, new[] { 1 })]
    [TestCase(false, 2ul << 16, (4ul << 16) - 1, new[] { 3 })]
    [TestCase(true, 1ul << 16, (4ul << 16) - 1, new[] { 3, 1 })]
    public void Sparse_ranges_are_exclusive_and_ordered(bool backwards, ulong lower, ulong upper, int[] expected)
    {
        (int Block, int[] Positions)[] groups = PackedHistoryReader.SelectBlocks(
            [new ulong[] { 1ul << 16, (1ul << 16) | 7, (3ul << 16) | 9 }], lower, upper, backwards, 26, Coverage, CancellationToken.None);
        Assert.That(groups.Select(g => g.Block), Is.EqualTo(expected));
    }

    [Test]
    public void Final_block_is_not_cut_at_a_chunk_or_page_boundary([Values] bool backwards)
    {
        ulong[] first = Enumerable.Range(0, 4096).Select(i => (3ul << 16) | (uint)i).ToArray();
        ulong[] second = Enumerable.Range(4096, 904).Select(i => (3ul << 16) | (uint)i).ToArray();
        (int Block, int[] Positions)[] groups = PackedHistoryReader.SelectBlocks(backwards ? [second, first] : [first, second],
            1ul << 16, 4ul << 16, backwards, 1, Coverage, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups.Length, Is.EqualTo(1));
            Assert.That(groups[0].Block, Is.EqualTo(3));
            Assert.That(groups[0].Positions, Is.EqualTo(backwards ? Enumerable.Range(0, 5000).Reverse() : Enumerable.Range(0, 5000)));
        }
    }

    [Test]
    public void Span_split_and_matching_block_lookahead_are_bounded([Values] bool backwards)
    {
        ulong[][] chunks = [[1ul << 16], [40000ul << 16], [80000ul << 16]];
        (int Block, int[] Positions)[] groups = PackedHistoryReader.SelectBlocks(backwards ? chunks.Reverse() : chunks,
            1ul << 16, 100000ul << 16, backwards, 1, Coverage, CancellationToken.None);
        Assert.That(groups.Select(g => g.Block), Is.EqualTo(backwards ? new[] { 80000, 40000 } : new[] { 1, 40000 }));
    }

    [Test]
    public void Lookahead_is_one_matching_block_after_the_transaction_target()
    {
        ulong[] ids = [.. Enumerable.Range(0, 30).Select(i => 65536ul + (uint)i), 2ul << 16, 3ul << 16];
        (int Block, int[] Positions)[] groups = PackedHistoryReader.SelectBlocks([ids], 0, ulong.MaxValue, false, 25, Coverage, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups.Select(g => g.Block), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(groups[0].Positions.Length, Is.EqualTo(30));
        }
    }

    [TestCase("order")]
    [TestCase("overlap")]
    [TestCase("nonmaximal")]
    [TestCase("span")]
    [TestCase("coverage")]
    [TestCase("empty")]
    public void Invalid_chunks_never_become_complete_history(string corruption)
    {
        ulong[][] chunks = corruption switch
        {
            "order" => [[65537, 65536]],
            "overlap" => [[65536, 65537], [65537]],
            "nonmaximal" => [[65536], [65537]],
            "span" => [[65536, 65536ul + int.MaxValue + 1]],
            "coverage" => [[0]],
            _ => [[]]
        };
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.SelectBlocks(chunks, 0, ulong.MaxValue, false, 26, Coverage, CancellationToken.None));
    }

    [Test]
    public void Empty_searches_and_iteration_observe_cancellation([Values] bool empty)
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => PackedHistoryReader.SelectBlocks(empty ? [] : [new ulong[] { 65536 }],
            0, ulong.MaxValue, false, 26, Coverage, cancellation.Token));
    }

    [Test]
    public void Malformed_header_is_rejected_without_native_decode([Values(-1, 0, 4097)] int count)
    {
        byte[] bytes = new byte[13];
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), count);
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode(bytes));
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode(bytes[..12]));
    }

    [Test]
    public void Qualified_native_codec_roundtrips_and_rejects_truncation([Values(1, 128, 4096)] int count)
    {
        ulong[] ids = Enumerable.Range(0, count).Select(i => (1ul << 16) + (ulong)i * (uint)(int.MaxValue / count)).ToArray();
        byte[] encoded = PackedHistoryFixture.Encode(ids);
        Assert.That(PackedHistoryReader.Decode(encoded), Is.EqualTo(ids));
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode(encoded[..^1]));
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode([.. encoded, 0]));
    }

    [Test]
    public void Real_hybrid_variable_byte_exception_vector_roundtrips()
    {
        ulong[] ids = [972887752758, 972894634359, 972894634360, 974174486686, 974178222221, 974178615440,
            974178680921, 974178681021, 974178746503, 974181433549, 974181433599];
        byte[] value = PackedHistoryFixture.Encode(ids);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value.Length - 12, Is.EqualTo(49));
            Assert.That(PackedHistoryReader.Decode(value), Is.EqualTo(ids));
        }
    }

    [Test]
    public void Native_seeks_include_overlapping_chunks_and_absent_addresses([Values] bool backwards)
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block block = Build.A.Block.WithParent(genesis).TestObject;
        ulong[] ids = Enumerable.Range(0, 5000).Select(i => 65536ul + (uint)i).ToArray();
        using PackedHistoryFixture fixture = new([genesis, block], ids);
        using PackedHistoryDb db = new(fixture.Path);
        IEnumerable<ulong[]> chunks = db.Chunks(TestItem.AddressA.Bytes.ToArray(), 65536 + 4000, 65536 + 4500, backwards, CancellationToken.None)
            .Select(row => PackedHistoryReader.Decode(row.Value));
        (int Block, int[] Positions)[] groups = PackedHistoryReader.SelectBlocks(chunks, 65536 + 4000, 65536 + 4500,
            backwards, 1, new(1, 1, genesis.Hash!, block.Hash!), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups.Single().Positions, Is.EqualTo(backwards ? Enumerable.Range(4000, 501).Reverse() : Enumerable.Range(4000, 501)));
            Assert.That(db.Chunks(TestItem.AddressF.Bytes.ToArray(), 65536, 131071, backwards, CancellationToken.None), Is.Empty);
        }
    }

    [Test]
    public void Native_read_only_open_does_not_change_any_snapshot_file()
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block block = Build.A.Block.WithParent(genesis).TestObject;
        using PackedHistoryFixture fixture = new([genesis, block], [65536, 65537]);
        Dictionary<string, string> before = Files(fixture.Path);
        string[] files = Directory.GetFiles(fixture.Path, "*", SearchOption.AllDirectories);
        if (!OperatingSystem.IsWindows())
        {
            foreach (string file in files) File.SetUnixFileMode(file, UnixFileMode.UserRead);
            File.SetUnixFileMode(fixture.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        try
        {
            using PackedHistoryReader reader = new(fixture.Path);
            using PackedHistoryDb db = new(fixture.Path);
            (byte[] _, byte[] value) = db.Chunks(TestItem.AddressA.Bytes.ToArray(), 65536, 131071, false, CancellationToken.None).Single();
            Assert.That(PackedHistoryReader.Decode(value), Is.EqualTo(new ulong[] { 65536, 65537 }));
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fixture.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                foreach (string file in files) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        Assert.That(Files(fixture.Path), Is.EquivalentTo(before));
    }

    [Test, Explicit("Requires a small verified PK64v1 fixture mounted read-only by the test host.")]
    public void Native_open_on_read_only_mount_preserves_snapshot_files()
    {
        string? path = Environment.GetEnvironmentVariable("NETHERMIND_PK64_READONLY_FIXTURE");
        if (path is null) Assert.Ignore("Set NETHERMIND_PK64_READONLY_FIXTURE to the mounted small fixture directory.");
        Dictionary<string, string> before = Files(path!);
        using (PackedHistoryReader reader = new(path!)) Assert.That(reader.Coverage.To, Is.GreaterThanOrEqualTo(reader.Coverage.From));
        Assert.That(Files(path!), Is.EquivalentTo(before));
    }

    [Test]
    public void Native_open_rejects_bad_metadata([Values("schema", "complete", "checkpoint", "genesis", "progress", "canonical", "identity", "default", "missing-complete", "next")] string corruption)
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block block = Build.A.Block.WithParent(genesis).TestObject;
        using PackedHistoryFixture fixture = new([genesis, block], [65536], (meta, packed, defaultDb) =>
        {
            if (corruption == "missing-complete") meta.Set("pk64/v1/complete"u8, null);
            else if (corruption == "next") meta.Set("pk64/v1/canonical-next"u8, [1]);
            else if (corruption == "default") defaultDb.Set([1], [1]);
            else if (corruption == "identity") meta.Set(PackedHistoryFixture.BlockKey(1), new byte[63]);
            else if (corruption == "canonical") meta.Set("pk64/v1/canonical-copied"u8, [1]);
            else if (corruption is "schema" or "complete") meta.PutSpan(System.Text.Encoding.UTF8.GetBytes($"pk64/v1/{corruption}"), "{}"u8);
            else
            {
                byte[] binding = meta.Get("pk64/v1/schema"u8)!;
                Dictionary<string, JsonElement> fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(binding)!;
                string name = corruption switch { "checkpoint" => "checkpointHex", "genesis" => "genesisHex", _ => "progressHex" };
                fields[name] = JsonSerializer.SerializeToElement(new string('0', corruption == "genesis" ? 64 : 80));
                meta.Set("pk64/v1/schema"u8, JsonSerializer.SerializeToUtf8Bytes(fields));
            }
        });
        Assert.That(() => new PackedHistoryReader(fixture.Path).Dispose(), Throws.Exception);
    }

    [Test]
    public void Live_roundtrip_coalesces_across_blocks_and_restarts([Values] bool backwards)
    {
        using LiveFixture f = new();
        Block first = f.Append(3, [2, 0, 2]);
        Block second = f.Append(2, [1, 0]);
        ulong[] expected = [(first.Number << 16), (first.Number << 16) | 2, second.Number << 16, (second.Number << 16) | 1];
        Assert.That(f.Chunks().Single(), Is.EqualTo(expected));
        f.Reopen();
        TraceAddressIndex.Candidates result = f.Find(backwards, 1)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Blocks, Is.EqualTo(backwards ? new[] { 2, 1 } : new[] { 1, 2 }));
            Assert.That(result.Positions![0], Is.EqualTo(backwards ? new[] { 1, 0 } : new[] { 0, 2 }));
            Assert.That(result.FirstParent, Is.EqualTo(f.Genesis.Hash));
            Assert.That(f.Index.Current.To, Is.EqualTo(2));
            Assert.That(f.Index.Coverage!.From, Is.EqualTo(1));
        }
        Assert.Throws<InvalidDataException>(() => f.Index.Append(second, LiveFixture.Groups([0]), CancellationToken.None));
    }

    [Test]
    public void Live_chunk_count_split_preserves_whole_block_and_lookahead([Values] bool backwards)
    {
        using LiveFixture f = new();
        f.Append(5000, Enumerable.Range(0, 5000).ToArray());
        f.Append(1, [0]);
        f.Append(1, [0]);
        ulong[][] chunks = f.Chunks();
        Assert.That(chunks.Select(c => c.Length), Is.EqualTo(new[] { 4096, 906 }));
        TraceAddressIndex.Candidates result = f.Find(backwards, 1)!;
        Assert.That(result.Blocks, Is.EqualTo(backwards ? new[] { 3, 2 } : new[] { 1, 2 }));
        if (!backwards) Assert.That(result.Positions![0], Has.Length.EqualTo(5000));
    }

    [Test]
    public void Live_residual_span_splits_after_empty_blocks()
    {
        using LiveFixture f = new();
        f.Append(1, [0]);
        for (int i = 2; i < 32769; i++) f.Append(0, []);
        f.Append(1, [0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Chunks(), Is.EqualTo(new[] { new ulong[] { 1ul << 16 }, new ulong[] { 32769ul << 16 } }));
            Assert.That(f.Index.Coverage!.To, Is.EqualTo(32769));
        }
    }

    [Test]
    public void Live_real_exception_vector_uses_reader_codec()
    {
        ulong[] ids = [972887752758, 972894634359, 972894634360, 974174486686, 974178222221, 974178615440,
            974178680921, 974178681021, 974178746503, 974181433549, 974181433599];
        int first = (int)(ids[0] >> 16), last = (int)(ids[^1] >> 16);
        using LiveFixture f = new(first - 1);
        for (int number = first; number <= last; number++)
        {
            int[] positions = ids.Where(id => id >> 16 == (ulong)number).Select(id => (int)(id & 65535)).ToArray();
            f.Append(positions.Length == 0 ? 0 : positions.Max() + 1, positions);
        }
        byte[] value = f.Db.GetColumnDb(PackedHistoryLiveColumns.Packed).GetAllValues().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value.Length - 12, Is.EqualTo(49));
            Assert.That(PackedHistoryReader.Decode(value), Is.EqualTo(ids));
        }
    }

    [Test]
    public void Live_query_bounds_do_not_reinclude_cursor_blocks([Values] bool backwards)
    {
        using LiveFixture f = new();
        for (int i = 0; i < 4; i++) f.Append(2, [0, 1]);
        TraceAddressIndex.Candidates result = f.Index.Find(TestItem.AddressA, 2, 3, backwards, 1, f.Blocks, CancellationToken.None)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Blocks, Is.EqualTo(backwards ? new[] { 3, 2 } : new[] { 2, 3 }));
            Assert.That(f.Index.Find(TestItem.AddressA, 5, ulong.MaxValue, backwards, 1, f.Blocks, CancellationToken.None), Is.Null);
            Assert.That(f.Index.Find(TestItem.AddressF, 0, ulong.MaxValue, backwards, 1, f.Blocks, CancellationToken.None)!.Blocks, Is.Empty);
        }
    }

    [TestCase("parent")]
    [TestCase("skipped")]
    [TestCase("negative")]
    [TestCase("transaction-count")]
    [TestCase("position-width")]
    [TestCase("empty-group")]
    public void Live_invalid_input_does_not_advance_checkpoint(string invalid)
    {
        using LiveFixture f = new();
        Block block = f.Next(invalid == "position-width" ? 65537 : 1);
        Dictionary<Address, HashSet<int>> groups = LiveFixture.Groups([0]);
        if (invalid == "parent") block = Build.A.Block.WithParentHash(TestItem.KeccakC).WithNumber(1).TestObject;
        if (invalid == "skipped") block = Build.A.Block.WithParent(f.Tip).WithNumber(2).TestObject;
        if (invalid == "negative") groups = LiveFixture.Groups([-1]);
        if (invalid == "transaction-count") groups = LiveFixture.Groups([1]);
        if (invalid == "position-width") groups = LiveFixture.Groups([65536]);
        if (invalid == "empty-group") groups[TestItem.AddressA] = [];
        Assert.Throws<InvalidDataException>(() => f.Index.Append(block, groups, CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(f.Anchor));
            Assert.That(f.Index.Coverage, Is.Null);
            Assert.That(f.Chunks(), Is.Empty);
        }
    }

    [Test]
    public void Live_empty_blocks_are_checkpointed_and_can_be_rolled_back()
    {
        using LiveFixture f = new();
        Assert.That(f.Index.Coverage, Is.Null);
        f.Append(0, []);
        f.Append(0, []);
        f.Canonical.Remove(2);
        bool rolledBackSecond = f.Index.Reconcile(f.Blocks, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rolledBackSecond, Is.True);
            Assert.That(f.Index.Current.To, Is.EqualTo(1));
        }
        f.Canonical.Remove(1);
        bool rolledBackFirst = f.Index.Reconcile(f.Blocks, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rolledBackFirst, Is.True);
            Assert.That(f.Index.Coverage, Is.Null);
        }
        bool changed = f.Index.Reconcile(f.Blocks, CancellationToken.None);
        Assert.That(changed, Is.False);
    }

    [Test]
    public void Live_short_reorg_truncates_partial_and_later_chunks_then_replaces_postings()
    {
        using LiveFixture f = new();
        Block first = f.Append(2, [0, 1]);
        f.Append(5000, Enumerable.Range(0, 5000).ToArray());
        f.Append(0, []);
        f.Canonical.Remove(2);
        f.Canonical.Remove(3);
        Assert.That(f.Find(false, 1), Is.Null);
        bool reconciled = f.Index.Reconcile(f.Blocks, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reconciled, Is.True);
            Assert.That(f.Chunks().Single(), Is.EqualTo(new ulong[] { 65536, 65537 }));
        }
        f.Tip = first;
        f.Append(3, [2], replacement: true);
        Assert.That(f.Find(false, 1)!.Blocks, Is.EqualTo(new[] { 1, 2 }));
        f.Reopen();
        Assert.That(f.Chunks().Single(), Is.EqualTo(new ulong[] { 65536, 65537, 131074 }));
    }

    [Test]
    public void Live_corrupt_undo_never_advances_the_rollback_checkpoint([Values("missing", "width", "duplicate")] string corruption)
    {
        using LiveFixture f = new();
        f.Append(1, [0]);
        f.Append(1, [0]);
        byte[] key = PackedHistoryFixture.BlockKey(2);
        key[0] = (byte)'u';
        byte[]? value = corruption switch
        {
            "missing" => null,
            "width" => [1],
            _ => [.. TestItem.AddressA.Bytes, .. TestItem.AddressA.Bytes]
        };
        f.Db.GetColumnDb(PackedHistoryLiveColumns.Meta).Set(key, value);
        f.Canonical.Remove(2);
        Assert.Throws<InvalidDataException>(() => f.Index.Reconcile(f.Blocks, CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current.To, Is.EqualTo(2));
            Assert.That(f.Chunks().Single(), Is.EqualTo(new ulong[] { 65536, 131072 }));
        }
    }

    [Test]
    public void Live_deep_reorg_fails_before_any_rollback_and_stays_closed()
    {
        using LiveFixture f = new();
        for (int i = 0; i < 130; i++) f.Append(0, []);
        for (ulong i = 2; i <= 130; i++) f.Canonical.Remove(i);
        Assert.Throws<InvalidDataException>(() => f.Index.Reconcile(f.Blocks, CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current.To, Is.EqualTo(130));
            Assert.That(f.Find(false, 1), Is.Null);
        }
        f.Reopen();
        Assert.Throws<InvalidDataException>(() => f.Index.Reconcile(f.Blocks, CancellationToken.None));
    }

    [Test]
    public void Live_reorg_at_retained_boundary_is_supported()
    {
        using LiveFixture f = new();
        for (int i = 0; i < 130; i++) f.Append(0, []);
        for (ulong i = 3; i <= 130; i++) f.Canonical.Remove(i);
        bool reconciled = f.Index.Reconcile(f.Blocks, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reconciled, Is.True);
            Assert.That(f.Index.Current.To, Is.EqualTo(2));
        }
        f.Reopen();
        Assert.That(f.Index.Current.To, Is.EqualTo(2));
    }

    [TestCase("genesis")]
    [TestCase("anchor")]
    [TestCase("current")]
    [TestCase("returned-block")]
    public void Live_canonical_mismatches_never_return_candidates(string mismatch)
    {
        using LiveFixture f = new();
        f.Append(1, [0]);
        f.Append(1, [0]);
        if (mismatch == "genesis") f.Blocks.GenesisHash.Returns(TestItem.KeccakC);
        else f.Canonical[mismatch == "anchor" ? 0ul : mismatch == "current" ? 2ul : 1ul] = TestItem.KeccakC;
        Assert.That(f.Find(false, 1), Is.Null);
    }

    [TestCase("schema")]
    [TestCase("current")]
    [TestCase("floor")]
    [TestCase("identity")]
    [TestCase("anchor")]
    [TestCase("repaired")]
    public void Live_restart_rejects_corrupt_or_mismatched_metadata(string corruption)
    {
        using LiveFixture f = new();
        f.Append(1, [0]);
        IDb meta = f.Db.GetColumnDb(PackedHistoryLiveColumns.Meta);
        if (corruption == "schema") meta.Set("pk64-live/v1/schema"u8, [1]);
        if (corruption == "current") meta.Set("pk64-live/v1/current"u8, [1]);
        if (corruption == "floor") meta.Set("pk64-live/v1/undo-floor"u8, [1]);
        if (corruption == "identity") meta.Set(PackedHistoryFixture.BlockKey(1), new byte[63]);
        if (corruption == "repaired") f.Db.Repaired = true;
        TraceAddressIndex.Checkpoint anchor = corruption == "anchor" ? f.Anchor with { Hash = TestItem.KeccakC } : f.Anchor;
        Assert.Throws<InvalidDataException>(() => new PackedHistoryLiveIndex(f.Db, anchor));
    }

    [Test]
    public void Live_unknown_nonempty_database_is_not_adopted([Values] bool packed)
    {
        using LiveDb db = new();
        db.GetColumnDb(packed ? PackedHistoryLiveColumns.Packed : PackedHistoryLiveColumns.Meta).Set([1], [2]);
        Assert.Throws<InvalidDataException>(() => new PackedHistoryLiveIndex(db, new(0, 0, TestItem.KeccakA, TestItem.KeccakA)));
    }

    [Test]
    public void Live_manifest_and_chunk_corruption_fail_closed([Values("manifest", "manifest-limit", "chunk")] string corruption)
    {
        using LiveFixture f = new();
        f.Append(1, [0]);
        if (corruption.StartsWith("manifest", StringComparison.Ordinal))
            f.Db.GetColumnDb(PackedHistoryLiveColumns.Meta).Set([(byte)'a', .. TestItem.AddressA.Bytes], corruption == "manifest" ? [1] : new byte[8 * 1_000_001]);
        else f.Db.GetColumnDb(PackedHistoryLiveColumns.Packed).Set(PackedHistoryFixture.PackedKey(65536), [1]);
        Assert.Throws<InvalidDataException>(() => f.Find(false, 1));
    }

    [Test]
    public void Live_custom_reconcile_ignores_unadopted_anchor_number_mapping([Values] bool retainedFloor)
    {
        using LiveFixture f = CustomReconcileFixture(retainedFloor);
        Dictionary<ulong, Hash256> proved = [with(f.Canonical)];
        TraceAddressIndex.Checkpoint current = f.Index.Current;
        Dictionary<string, string> before = LiveSnapshot(f);
        int batches = f.Db.BatchCalls, syncs = f.Db.SyncCalls;
        f.Canonical[(ulong)f.Anchor.To] = TestItem.KeccakC;
        Assert.That(f.Index.Reconcile(f.Blocks, CancellationToken.None, number => proved.GetValueOrDefault(number)), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(current));
            Assert.That(LiveSnapshot(f), Is.EqualTo(before));
            Assert.That(f.Db.BatchCalls, Is.EqualTo(batches));
            Assert.That(f.Db.SyncCalls, Is.EqualTo(syncs));
        }
        f.Canonical[(ulong)f.Anchor.To] = f.Anchor.Hash;
        Assert.That(f.Find(false, 1)!.Blocks, Is.EqualTo(new[] { 11, 12 }));
    }

    [Test]
    public void Live_custom_reconcile_unknown_proof_preserves_payload_and_allows_retry([Values] bool retainedFloor, [Values] bool tipUnknown)
    {
        using LiveFixture f = CustomReconcileFixture(retainedFloor);
        TraceAddressIndex.Checkpoint current = f.Index.Current;
        ulong unknown = (ulong)(tipUnknown ? current.To : Math.Max(f.Anchor.To, current.To - 128));
        Dictionary<string, string> before = LiveSnapshot(f);
        int batches = f.Db.BatchCalls, syncs = f.Db.SyncCalls;
        Assert.That(f.Index.Reconcile(f.Blocks, CancellationToken.None,
            number => number == unknown ? null : f.Canonical.GetValueOrDefault(number)), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(current));
            Assert.That(LiveSnapshot(f), Is.EqualTo(before));
            Assert.That(f.Db.BatchCalls, Is.EqualTo(batches));
            Assert.That(f.Db.SyncCalls, Is.EqualTo(syncs));
        }
        Assert.That(f.Index.Reconcile(f.Blocks, CancellationToken.None, number => f.Canonical.GetValueOrDefault(number)), Is.False);
        f.Append(1, [0]);
        f.Blocks.Head.Returns(f.Tip);
        bool reconciled = f.Index.Reconcile(f.Blocks, CancellationToken.None, number => f.Canonical.GetValueOrDefault(number));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reconciled, Is.False);
            Assert.That(f.Index.Current.To, Is.EqualTo(current.To + 1));
            Assert.That(f.Find(false, 1), Is.Not.Null);
        }
    }

    [Test]
    public void Live_custom_reconcile_proved_boundary_mismatch_fails_closed([Values] bool retainedFloor)
    {
        using LiveFixture f = CustomReconcileFixture(retainedFloor);
        TraceAddressIndex.Checkpoint current = f.Index.Current;
        ulong floor = (ulong)Math.Max(f.Anchor.To, current.To - 128);
        Dictionary<string, string> before = LiveSnapshot(f);
        int batches = f.Db.BatchCalls, syncs = f.Db.SyncCalls;
        f.Canonical[floor] = TestItem.KeccakC;
        f.Canonical[(ulong)current.To] = TestItem.KeccakC;
        Block replacement = f.Tip.WithReplacedHeader(f.Tip.Header.Clone());
        replacement.Header.Hash = TestItem.KeccakC;
        f.Blocks.Head.Returns(replacement);
        Assert.Throws<InvalidDataException>(() => f.Index.Reconcile(f.Blocks, CancellationToken.None, number => f.Canonical.GetValueOrDefault(number)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(current));
            Assert.That(LiveSnapshot(f), Is.EqualTo(before));
            Assert.That(f.Db.BatchCalls, Is.EqualTo(batches));
            Assert.That(f.Db.SyncCalls, Is.EqualTo(syncs));
            Assert.That(f.Find(false, 1), Is.Null);
        }
    }

    private static LiveFixture CustomReconcileFixture(bool retainedFloor)
    {
        LiveFixture fixture = new(anchorNumber: 10);
        for (int i = 0; i < (retainedFloor ? 130 : 2); i++) fixture.Append(1, [0]);
        fixture.Blocks.Head.Returns(fixture.Tip);
        return fixture;
    }

    private static Dictionary<string, string> LiveSnapshot(LiveFixture fixture)
    {
        Dictionary<string, string> result = [];
        foreach (PackedHistoryLiveColumns column in fixture.Db.ColumnKeys)
            foreach (KeyValuePair<byte[], byte[]> row in fixture.Db.GetColumnDb(column).GetAll())
                result.Add($"{column}:{Convert.ToHexString(row.Key)}", Convert.ToHexString(row.Value));
        return result;
    }

    [Test]
    public void Live_full_position_width_is_not_truncated()
    {
        using LiveFixture f = new();
        f.Append(65536, [65535]);
        Assert.That(f.Chunks().Single(), Is.EqualTo(new ulong[] { 131071 }));
    }

    [Test]
    public void Live_canonical_checkpoint_is_rechecked_after_reading()
    {
        using LiveFixture f = new();
        Block block = f.Append(1, [0]);
        int reads = 0;
        f.Blocks.FindBlockHash(1).Returns(_ => ++reads < 3 ? block.Hash : TestItem.KeccakC);
        Assert.That(f.Find(false, 1), Is.Null);
    }

    [Test]
    public void Live_prunes_only_undo_lists_and_retains_canonical_identities()
    {
        using LiveFixture f = new();
        for (int i = 0; i < 130; i++) f.Append(0, []);
        static byte[] UndoKey(int number) { byte[] key = PackedHistoryFixture.BlockKey(number); key[0] = (byte)'u'; return key; }
        IDb meta = f.Db.GetColumnDb(PackedHistoryLiveColumns.Meta);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.Get(UndoKey(2)), Is.Null);
            Assert.That(meta.Get(UndoKey(3)), Is.Empty);
            Assert.That(meta.Get(PackedHistoryFixture.BlockKey(1)), Has.Length.EqualTo(64));
        }
    }

    [Test]
    public void Live_cancellation_once_commit_starts_does_not_interrupt_publication()
    {
        using LiveFixture f = new();
        using CancellationTokenSource cancellation = new();
        f.Db.BeforeBatch = cancellation.Cancel;
        f.Index.Append(f.Next(1), LiveFixture.Groups([0]), cancellation.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current.To, Is.EqualTo(1));
            Assert.That(f.Chunks().Single(), Is.EqualTo(new ulong[] { 65536 }));
        }
    }

    [Test]
    public void Live_cancellation_before_commit_leaves_no_checkpoint_or_postings()
    {
        using LiveFixture f = new();
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => f.Index.Append(f.Next(1), LiveFixture.Groups([0]), cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => f.Index.Reconcile(f.Blocks, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => f.Index.Find(TestItem.AddressA, 0, 100, false, 1, f.Blocks, cancellation.Token));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(f.Anchor));
            Assert.That(f.Chunks(), Is.Empty);
        }
    }

    [Test]
    public void Live_precommit_batch_failure_clears_writes_and_poisoned_instance_cannot_read()
    {
        using LiveFixture f = new();
        f.Db.FailBatch = true;
        Assert.Throws<IOException>(() => f.Index.Append(f.Next(1), LiveFixture.Groups([0]), CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => f.Find(false, 1));
        f.Db.FailBatch = false;
        f.Reopen();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(f.Anchor));
            Assert.That(f.Chunks(), Is.Empty);
        }
    }

    [Test]
    public void Live_reopen_refuses_checkpoint_until_recovered_wal_is_synced([Values] bool hasLiveBlock)
    {
        using LiveFixture f = new();
        if (hasLiveBlock) f.Append(1, [0]);
        TraceAddressIndex.Checkpoint expected = f.Index.Current;
        int disposals = f.Db.Disposals;
        f.Db.FailSync = true;
        Assert.Throws<IOException>(() => f.Reopen());
        Assert.That(f.Db.Disposals, Is.EqualTo(disposals + 2));
        f.Db.FailSync = false;
        f.Reopen();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(f.Index.Current, Is.EqualTo(expected));
            Assert.That(f.Chunks(), Has.Length.EqualTo(hasLiveBlock ? 1 : 0));
        }
    }

    [Test]
    public void Live_durability_failure_poisoned_instance_never_publishes_coverage()
    {
        using LiveFixture f = new();
        f.Db.FailSync = true;
        Assert.Throws<IOException>(() => f.Index.Append(f.Next(1), LiveFixture.Groups([0]), CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => _ = f.Index.Current);
        Assert.Throws<InvalidDataException>(() => _ = f.Index.Coverage);
        Assert.Throws<InvalidDataException>(() => f.Find(false, 1));
    }

    [Test]
    public void Pending_reopen_roundtrips_memberships_and_syncs_before_return([Values] bool empty)
    {
        using PendingFixture f = new();
        Block block = PendingFixture.Block(transactions: empty ? 0 : 2);
        Dictionary<Address, HashSet<int>> groups = empty ? [] : PendingFixture.Groups();
        f.Journal.Stage(block, groups, CancellationToken.None);
        int syncs = f.Db.SyncCalls;
        f.Reopen();
        Assert.That(f.Db.SyncCalls, Is.EqualTo(syncs + 1));
        AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), groups);
    }

    [Test]
    public void Pending_duplicate_is_idempotent_but_different_memberships_are_rejected()
    {
        using PendingFixture f = new();
        Block block = PendingFixture.Block();
        f.Journal.Stage(block, PendingFixture.Groups(), CancellationToken.None);
        Dictionary<string, string> before = PendingSnapshot(f.Db);
        int syncs = f.Db.SyncCalls;
        Dictionary<Address, HashSet<int>> reordered = new() { [TestItem.AddressB] = [1], [TestItem.AddressA] = [1, 0] };
        f.Journal.Stage(block, reordered, CancellationToken.None);
        Assert.That(f.Db.SyncCalls, Is.EqualTo(syncs));
        reordered[TestItem.AddressA].Remove(0);
        Assert.Throws<InvalidDataException>(() => f.Journal.Stage(block, reordered, CancellationToken.None));
        Assert.That(PendingSnapshot(f.Db), Is.EqualTo(before));
        AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), PendingFixture.Groups());
    }

    [Test]
    public void Pending_restart_rejects_mismatched_anchor([Values("genesis", "hash", "from", "to")] string mismatch)
    {
        using PendingFixture f = new();
        TraceAddressIndex.Checkpoint anchor = mismatch switch
        {
            "genesis" => PendingFixture.Anchor with { Genesis = TestItem.KeccakC },
            "hash" => PendingFixture.Anchor with { Hash = TestItem.KeccakC },
            "from" => PendingFixture.Anchor with { From = 1 },
            _ => PendingFixture.Anchor with { To = 1 }
        };
        Assert.Throws<InvalidDataException>(() => new PackedHistoryPendingBlocks(f.Db, anchor));
    }

    [Test]
    public void Pending_unknown_or_repaired_database_is_not_adopted([Values] bool repaired)
    {
        using PendingDb db = new();
        if (repaired) db.Repaired = true;
        else db.Set([1], [2]);
        Assert.Throws<InvalidDataException>(() => new PackedHistoryPendingBlocks(db, PendingFixture.Anchor));
        Assert.That(db.Disposals, Is.EqualTo(1));
    }

    [Test]
    public void Pending_stage_bounds_fail_before_any_write(
        [Values("negative-position", "position-count", "position-width", "transaction-count", "empty-group", "height", "anchor-height", "missing-tx-hash")] string invalid)
    {
        using PendingFixture f = new();
        Block block = PendingFixture.Block(transactions: invalid == "transaction-count" ? 65537 : 2);
        Dictionary<Address, HashSet<int>> groups = PendingFixture.Groups();
        if (invalid == "negative-position") groups[TestItem.AddressA] = [-1];
        if (invalid == "position-count") groups[TestItem.AddressA] = [2];
        if (invalid == "position-width") groups[TestItem.AddressA] = [65536];
        if (invalid == "empty-group") groups[TestItem.AddressA] = [];
        if (invalid == "height") block = PendingFixture.Block(number: int.MaxValue);
        if (invalid == "anchor-height") block = PendingFixture.Block(number: 0);
        if (invalid == "missing-tx-hash") block.Transactions[0].Hash = null;
        Dictionary<string, string> before = PendingSnapshot(f.Db);
        Assert.Throws<InvalidDataException>(() => f.Journal.Stage(block, groups, CancellationToken.None));
        Assert.That(PendingSnapshot(f.Db), Is.EqualTo(before));
    }

    [Test]
    public void Pending_full_position_width_roundtrips()
    {
        using PendingFixture f = new();
        Block block = PendingFixture.Block(transactions: 65536);
        Dictionary<Address, HashSet<int>> groups = new() { [TestItem.AddressA] = [0, 65535] };
        f.Journal.Stage(block, groups, CancellationToken.None);
        f.Reopen();
        AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), groups);
    }

    [Test]
    public void Pending_read_rejects_changed_block_or_transaction_proof([Values("parent", "number", "tx-count", "tx-hash", "tx-order")] string mismatch)
    {
        using PendingFixture f = new();
        Block original = PendingFixture.Block();
        f.Journal.Stage(original, PendingFixture.Groups(), CancellationToken.None);
        Block altered = original.WithReplacedHeader(original.Header.Clone());
        if (mismatch == "parent") altered.Header.ParentHash = TestItem.KeccakC;
        if (mismatch == "number") altered.Header.Number++;
        if (mismatch == "tx-count") altered = altered.WithReplacedBody(altered.Body.WithChangedTransactions(original.Transactions[..1]));
        if (mismatch == "tx-hash") altered = altered.WithReplacedBody(altered.Body.WithChangedTransactions([new Transaction { Hash = TestItem.KeccakC }, original.Transactions[1]]));
        if (mismatch == "tx-order") altered = altered.WithReplacedBody(altered.Body.WithChangedTransactions([original.Transactions[1], original.Transactions[0]]));
        Assert.Throws<InvalidDataException>(() => f.Journal.Read(altered, CancellationToken.None));
        AssertPendingGroups(f.Journal.Read(original, CancellationToken.None), PendingFixture.Groups());
    }

    [Test]
    public void Pending_corrupt_record_is_never_returned(
        [Values("missing", "length", "digest", "magic", "number", "parent", "tx-count", "tx-proof", "group-count", "total-count", "position", "position-order", "group-order", "trailing")] string corruption)
    {
        using PendingFixture f = new();
        Block block = PendingFixture.Block();
        f.Journal.Stage(block, PendingFixture.Groups(), CancellationToken.None);
        byte[] key = PendingKey(block.Hash!);
        byte[] bytes = f.Db.Get(key)!.ToArray();
        if (corruption == "missing") f.Db.Set(key, null);
        else if (corruption == "length") f.Db.Set(key, [.. bytes, 0]);
        else
        {
            int firstPositions = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(136));
            int secondGroup = 140 + firstPositions * 2;
            int twoPositions = firstPositions == 2 ? 140 : secondGroup + 24;
            switch (corruption)
            {
                case "digest": bytes[^1] ^= 1; break;
                case "magic": bytes[0] ^= 1; break;
                case "number": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 2); break;
                case "parent": bytes[40] ^= 1; break;
                case "tx-count": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(72), 1); break;
                case "tx-proof": bytes[84] ^= 1; break;
                case "group-count": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(76), -1); break;
                case "total-count": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(80), 2); break;
                case "position": BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(140), 2); break;
                case "position-order": BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(twoPositions), 1); BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(twoPositions + 2), 0); break;
                case "group-order": bytes.AsSpan(116, 20).CopyTo(bytes.AsSpan(secondGroup, 20)); break;
                case "trailing": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(76), 1); BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(80), firstPositions); break;
            }
            if (corruption != "digest") SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32), bytes.AsSpan(bytes.Length - 32));
            f.Db.Set(key, bytes);
        }
        Assert.Throws<InvalidDataException>(() => f.Journal.Read(block, CancellationToken.None));
    }

    [Test]
    public void Pending_prune_keeps_recent_forks_and_removes_every_expired_fork()
    {
        using PendingFixture f = new();
        Block first = PendingFixture.Block(), second = PendingFixture.Block(number: 2), fork = PendingFixture.Block(number: 2, fork: 1), third = PendingFixture.Block(number: 3);
        foreach (Block block in new[] { first, second, fork, third }) f.Journal.Stage(block, PendingFixture.Groups(), CancellationToken.None);
        f.Journal.Prune(1, CancellationToken.None);
        Assert.That(f.Journal.Read(first, CancellationToken.None), Is.Null);
        foreach (Block block in new[] { second, fork, third }) AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), PendingFixture.Groups());
        f.Reopen();
        f.Journal.Prune(2, CancellationToken.None);
        foreach (Block block in new[] { first, second, fork })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(f.Journal.Read(block, CancellationToken.None), Is.Null);
                Assert.That(f.Db.Get(PendingKey(block.Hash!)), Is.Null);
            }
        }
        AssertPendingGroups(f.Journal.Read(third, CancellationToken.None), PendingFixture.Groups());
        f.Reopen();
        AssertPendingGroups(f.Journal.Read(third, CancellationToken.None), PendingFixture.Groups());
    }

    [Test]
    public void Pending_manifest_bounds_are_checked_without_allocating_record_budgets(
        [Values("missing", "width", "count", "bytes", "duplicate", "height", "max-height", "short-record", "large-record")] string corruption)
    {
        using PendingFixture f = new();
        int count = corruption switch { "count" => PackedHistoryPendingBlocks.MaxBlocks + 1, "bytes" => 9, "duplicate" => 2, _ => 1 };
        byte[] manifest = new byte[count * 40];
        for (int i = 0; i < count; i++)
        {
            PendingFixture.Hash(corruption == "duplicate" ? 1 : i + 1).Bytes.CopyTo(manifest.AsSpan(i * 40));
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(i * 40 + 32), corruption == "height" ? 0 : corruption == "max-height" ? int.MaxValue : 1);
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(i * 40 + 36), corruption switch { "short-record" => 147, "large-record" => 128 * 1024 * 1024 + 1, "bytes" => 128 * 1024 * 1024, _ => 148 });
        }
        f.Db.Set("pk64-pending/v1/manifest"u8, corruption == "missing" ? null : corruption == "width" ? [1] : manifest);
        Assert.Throws<InvalidDataException>(() => new PackedHistoryPendingBlocks(f.Db, PendingFixture.Anchor));
    }

    [Test]
    public void Pending_capacity_refusal_does_not_poison_and_pruning_allows_retry([Values] bool byteBudget)
    {
        using PendingFixture f = new();
        int count = byteBudget ? 8 : PackedHistoryPendingBlocks.MaxBlocks;
        byte[] manifest = new byte[count * 40];
        for (int i = 0; i < count; i++)
        {
            PendingFixture.Hash(i + 1).Bytes.CopyTo(manifest.AsSpan(i * 40));
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(i * 40 + 32), 1);
            BinaryPrimitives.WriteInt32LittleEndian(manifest.AsSpan(i * 40 + 36), byteBudget ? 128 * 1024 * 1024 : 148);
        }
        f.Db.Set("pk64-pending/v1/manifest"u8, manifest);
        f.Reopen();
        Block block = PendingFixture.Block(number: 2);
        Dictionary<string, string> before = PendingSnapshot(f.Db);
        int syncs = f.Db.SyncCalls;
        Assert.Throws<PackedHistoryPendingBlocks.CapacityException>(() => f.Journal.Stage(block, PendingFixture.Groups(), CancellationToken.None));
        Assert.That(f.Journal.Read(block, CancellationToken.None), Is.Null);
        f.Journal.Prune(0, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PendingSnapshot(f.Db), Is.EqualTo(before));
            Assert.That(f.Db.SyncCalls, Is.EqualTo(syncs));
            Assert.That(f.Journal.IsPoisoned, Is.False);
        }
        f.Journal.Prune(1, CancellationToken.None);
        f.Journal.Stage(block, PendingFixture.Groups(), CancellationToken.None);
        AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), PendingFixture.Groups());
        f.Reopen();
        AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), PendingFixture.Groups());
    }

    [Test]
    public void Pending_reopen_refuses_unsynced_recovered_wal()
    {
        using PendingFixture f = new();
        Block block = PendingFixture.Block();
        f.Journal.Stage(block, PendingFixture.Groups(), CancellationToken.None);
        f.Db.FailSync = true;
        int disposals = f.Db.Disposals;
        Assert.Throws<IOException>(() => f.Reopen());
        Assert.That(f.Db.Disposals, Is.EqualTo(disposals + 2));
        f.Db.FailSync = false;
        f.Reopen();
        AssertPendingGroups(f.Journal.Read(block, CancellationToken.None), PendingFixture.Groups());
    }

    [Test]
    public void Pending_batch_and_sync_failures_poison_until_reopen([Values] bool prune, [Values] bool sync)
    {
        using PendingFixture f = new();
        Block first = PendingFixture.Block(), second = PendingFixture.Block(number: 2);
        f.Journal.Stage(first, PendingFixture.Groups(), CancellationToken.None);
        Dictionary<string, string> before = PendingSnapshot(f.Db);
        f.Db.FailBatch = !sync;
        f.Db.FailSync = sync;
        Assert.Throws<IOException>(() =>
        {
            if (prune) f.Journal.Prune(1, CancellationToken.None);
            else f.Journal.Stage(second, PendingFixture.Groups(), CancellationToken.None);
        });
        Assert.Throws<InvalidDataException>(() => f.Journal.Read(first, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => f.Journal.Stage(second, PendingFixture.Groups(), CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => f.Journal.Prune(0, CancellationToken.None));
        if (!sync) Assert.That(PendingSnapshot(f.Db), Is.EqualTo(before));
        f.Db.FailBatch = f.Db.FailSync = false;
        f.Reopen();
        if (prune && sync) Assert.That(f.Journal.Read(first, CancellationToken.None), Is.Null);
        else AssertPendingGroups(f.Journal.Read(first, CancellationToken.None), PendingFixture.Groups());
        if (!prune && sync) AssertPendingGroups(f.Journal.Read(second, CancellationToken.None), PendingFixture.Groups());
        else Assert.That(f.Journal.Read(second, CancellationToken.None), Is.Null);
    }

    [Test]
    public void Pending_empty_operations_observe_cancellation_without_mutation([Values] bool staged)
    {
        using PendingFixture f = new();
        Block empty = PendingFixture.Block(transactions: 0);
        if (staged) f.Journal.Stage(empty, [], CancellationToken.None);
        Dictionary<string, string> before = PendingSnapshot(f.Db);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => f.Journal.Stage(empty, [], cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => f.Journal.Read(empty, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => f.Journal.Prune(0, cancellation.Token));
        Assert.That(PendingSnapshot(f.Db), Is.EqualTo(before));
    }

    private static byte[] PendingKey(Hash256 hash) => [(byte)'p', .. hash.Bytes];
    private static Dictionary<string, string> PendingSnapshot(IDb db) => db.GetAll().ToDictionary(pair => Convert.ToHexString(pair.Key), pair => Convert.ToHexString(pair.Value!));
    private static void AssertPendingGroups(Dictionary<Address, HashSet<int>>? actual, Dictionary<Address, HashSet<int>> expected)
    {
        Assert.That(actual, Is.Not.Null);
        Assert.That(actual!.Keys, Is.EquivalentTo(expected.Keys));
        using (Assert.EnterMultipleScope())
            foreach ((Address address, HashSet<int> positions) in expected) Assert.That(actual[address], Is.EquivalentTo(positions), address.ToString());
    }

    private sealed class PendingFixture : IDisposable
    {
        internal static readonly TraceAddressIndex.Checkpoint Anchor = new(0, 0, TestItem.KeccakA, TestItem.KeccakA);
        internal readonly PendingDb Db = new();
        internal PackedHistoryPendingBlocks Journal;
        internal PendingFixture() => Journal = new(Db, Anchor);
        internal static Dictionary<Address, HashSet<int>> Groups() => new() { [TestItem.AddressA] = [0, 1], [TestItem.AddressB] = [1] };
        internal static Block Block(int number = 1, int transactions = 2, byte fork = 0)
        {
            Transaction[] txs = new Transaction[transactions];
            for (int i = 0; i < txs.Length; i++) txs[i] = new() { Hash = Hash(i + 1) };
            Block block = Build.A.Block.WithNumber(number).WithParentHash(number <= 1 ? Anchor.Hash : Hash(number - 1)).WithExtraData([fork]).TestObject;
            return block.WithReplacedBody(block.Body.WithChangedTransactions(txs));
        }
        internal static Hash256 Hash(int number)
        {
            byte[] hash = new byte[32]; hash[0] = 42;
            BinaryPrimitives.WriteInt32BigEndian(hash.AsSpan(28), number);
            return new(hash);
        }
        internal void Reopen() { Journal.Dispose(); Journal = new(Db, Anchor); }
        public void Dispose() => Journal.Dispose();
    }

    private sealed class PendingDb : MemDb, IDb
    {
        internal bool Repaired, FailBatch, FailSync;
        internal int SyncCalls, Disposals;
        public bool WasRepairedOnOpen => Repaired;
        public void SyncWal() { SyncCalls++; if (FailSync) throw new IOException("Injected pending WAL sync failure"); }
        // MemDb's default batch writes immediately; injected failures need discardable staged writes.
        public override IWriteBatch StartWriteBatch() => new PendingBatch(new InMemoryWriteBatch(this), () => FailBatch);
        public new void Dispose() { Disposals++; base.Dispose(); }
    }

    private sealed class PendingBatch(IWriteBatch inner, Func<bool> fail) : IWriteBatch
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

    private sealed class LiveFixture : IDisposable
    {
        internal readonly LiveDb Db = new();
        internal readonly IBlockFinder Blocks = Substitute.For<IBlockFinder>();
        internal readonly Dictionary<ulong, Hash256> Canonical = [];
        internal readonly Block Genesis = Build.A.Block.Genesis.TestObject;
        internal readonly TraceAddressIndex.Checkpoint Anchor;
        internal Block Tip;
        internal PackedHistoryLiveIndex Index;

        internal LiveFixture(int anchorNumber = 0)
        {
            Tip = anchorNumber == 0 ? Genesis : Build.A.Block.WithNumber(anchorNumber).TestObject;
            Anchor = new(0, anchorNumber, Genesis.Hash!, Tip.Hash!);
            Canonical[(ulong)anchorNumber] = Tip.Hash!;
            Blocks.GenesisHash.Returns(Genesis.Hash!);
            Blocks.FindBlockHash(Arg.Any<ulong>()).Returns(call => Canonical.GetValueOrDefault(call.Arg<ulong>()));
            Index = new(Db, Anchor);
        }
        internal Block Next(int transactions, bool replacement = false)
        {
            Transaction tx = Build.A.Transaction.TestObject;
            Transaction[] txs = new Transaction[transactions];
            Array.Fill(txs, tx);
            Block block = Build.A.Block.WithParent(Tip).WithExtraData(replacement ? [1] : []).TestObject;
            return block.WithReplacedBody(block.Body.WithChangedTransactions(txs));
        }
        internal Block Append(int transactions, int[] positions, bool replacement = false)
        {
            Block next = Next(transactions, replacement);
            Index.Append(next, Groups(positions), CancellationToken.None);
            Tip = next;
            Canonical[next.Number] = next.Hash!;
            return next;
        }
        internal static Dictionary<Address, HashSet<int>> Groups(int[] positions) => positions.Length == 0 ? [] : new() { [TestItem.AddressA] = new(positions) };
        internal ulong[][] Chunks() => Db.GetColumnDb(PackedHistoryLiveColumns.Packed).GetAll(true).Where(row => row.Value is not null)
            .Select(row => PackedHistoryReader.Decode(row.Value!)).OrderBy(ids => ids[0]).ToArray();
        internal TraceAddressIndex.Candidates? Find(bool backwards, int pageSize) => Index.Find(TestItem.AddressA, 0, ulong.MaxValue, backwards, pageSize, Blocks, CancellationToken.None);
        internal void Reopen() { Index.Dispose(); Index = new(Db, Anchor); }
        public void Dispose() => Index.Dispose();
    }

    private sealed class LiveDb : IColumnsDb<PackedHistoryLiveColumns>
    {
        private readonly MemColumnsDb<PackedHistoryLiveColumns> _inner = new();
        internal bool Repaired, FailBatch, FailSync;
        internal int Disposals, BatchCalls, SyncCalls;
        internal Action? BeforeBatch;
        public bool WasRepairedOnOpen => Repaired;
        public IDb GetColumnDb(PackedHistoryLiveColumns key) => _inner.GetColumnDb(key);
        public IEnumerable<PackedHistoryLiveColumns> ColumnKeys => _inner.ColumnKeys;
        public IColumnsWriteBatch<PackedHistoryLiveColumns> StartWriteBatch()
        {
            BatchCalls++;
            BeforeBatch?.Invoke();
            return new FailingLiveBatch(_inner.StartWriteBatch(), FailBatch);
        }
        public IColumnDbSnapshot<PackedHistoryLiveColumns> CreateSnapshot() => _inner.CreateSnapshot();
        public void Flush(bool onlyWal = false) => _inner.Flush(onlyWal);
        public void SyncWal() { SyncCalls++; if (FailSync) throw new IOException("Injected durability failure"); }
        public void Dispose() { Disposals++; _inner.Dispose(); }
    }

    private sealed class FailingLiveBatch(IColumnsWriteBatch<PackedHistoryLiveColumns> inner, bool fail) : IColumnsWriteBatch<PackedHistoryLiveColumns>
    {
        private int _columns;
        public IWriteBatch GetColumnBatch(PackedHistoryLiveColumns key)
        {
            if (fail && ++_columns == 2) throw new IOException("Injected batch staging failure");
            return inner.GetColumnBatch(key);
        }
        public void Clear() => inner.Clear();
        public void Dispose() => inner.Dispose();
    }

    private static Dictionary<string, string> Files(string path) => Directory.GetFiles(path, "*", SearchOption.AllDirectories)
        .ToDictionary(file => System.IO.Path.GetRelativePath(path, file), file => $"{new FileInfo(file).Length}:{File.GetLastWriteTimeUtc(file).Ticks}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}");
}

internal sealed class PackedHistoryFixture : IDisposable
{
    private enum Columns { Default, Meta, Packed }
    private readonly TempPath _path = TempPath.GetTempDirectory();
    internal string Path => System.IO.Path.Combine(_path.Path, "packed");

    internal PackedHistoryFixture(IReadOnlyList<Block> blocks, ulong[] ids, Action<IDb, IDb, IDb>? mutate = null)
    {
        using HyperClockCacheWrapper cache = new(4_000_000);
        DbConfig config = new();
        RocksDbConfigFactory rocksConfig = new(config, new PruningConfig(), new TestHardwareInfo(0), LimboLogs.Instance);
        RocksDbFactory factory = new(rocksConfig, config, cache, new RealFileSystem(), LimboLogs.Instance, _path.Path);
        using IColumnsDb<Columns> db = factory.CreateColumnsDb<Columns>(new("PackedFixture", "packed"));
        IDb meta = db.GetColumnDb(Columns.Meta), packed = db.GetColumnDb(Columns.Packed);
        int through = blocks.Count - 1;
        byte[] checkpoint = new byte[72], sourceSchema = new byte[52], progress = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(checkpoint, 1);
        BinaryPrimitives.WriteInt32LittleEndian(checkpoint.AsSpan(4), through);
        blocks[0].Hash!.Bytes.CopyTo(checkpoint.AsSpan(8));
        blocks[through].Hash!.Bytes.CopyTo(checkpoint.AsSpan(40));
        "OTP1"u8.CopyTo(sourceSchema);
        BinaryPrimitives.WriteInt32LittleEndian(sourceSchema.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(sourceSchema.AsSpan(8), 1);
        blocks[0].Hash!.Bytes.CopyTo(sourceSchema.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(sourceSchema.AsSpan(44), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(progress, (ulong)through + 1);
        blocks[through].Hash!.Bytes.CopyTo(progress.AsSpan(8));
        byte[] binding = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "PK64v1",
            scope = "fixture",
            sourcePath = System.IO.Path.Combine(_path.Path, "source"),
            checkpointHex = Convert.ToHexString(checkpoint),
            schemaHex = Convert.ToHexString(sourceSchema),
            progressHex = Convert.ToHexString(progress),
            from = 1,
            through,
            genesisHex = Convert.ToHexString(blocks[0].Hash!.Bytes),
            terminalHex = Convert.ToHexString(blocks[through].Hash!.Bytes),
            codec = "p4nd1enc128v32",
            chunkCount = 4096,
            residualMax = int.MaxValue,
            expectedR = through,
            expectedG = ids.Length,
            expectedP = ids.Length,
            sourceFilesMetaSha256 = ""
        });
        meta.Set("pk64/v1/schema"u8, binding);
        meta.Set("pk64/v1/canonical-copied"u8, binding);
        meta.Set("pk64/v1/canonical-next"u8, progress[..8]);
        int chunks = 0, encodedBytes = 0;
        for (int start = 0; start < ids.Length;)
        {
            int end = start + 1;
            while (end < ids.Length && end - start < 4096 && ids[end] - ids[start] <= int.MaxValue) end++;
            byte[] key = PackedKey(ids[start]);
            byte[] value = Encode(ids[start..end]);
            packed.Set(key, value);
            chunks++;
            encodedBytes += value.Length;
            start = end;
        }
        meta.Set("pk64/v1/complete"u8, JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "PK64v1",
            bindingSha256 = Convert.ToHexString(SHA256.HashData(binding)),
            records = through,
            groups = ids.Length,
            postings = ids.Length,
            chunks,
            rawEncodedBytes = encodedBytes
        }));
        for (int i = 1; i <= through; i++)
        {
            byte[] identity = new byte[64];
            blocks[i].Hash!.Bytes.CopyTo(identity);
            blocks[i].ParentHash!.Bytes.CopyTo(identity.AsSpan(32));
            meta.Set(BlockKey(i), identity);
        }
        mutate?.Invoke(meta, packed, db.GetColumnDb(Columns.Default));
        db.Flush();
    }

    internal static byte[] PackedKey(ulong id)
    {
        byte[] key = new byte[28];
        TestItem.AddressA.Bytes.CopyTo(key);
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(20), id);
        return key;
    }

    internal static byte[] BlockKey(int block)
    {
        byte[] key = new byte[5];
        key[0] = (byte)'b';
        BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(1), block);
        return key;
    }

    internal static byte[] Encode(ulong[] ids)
    {
        int[] residuals = Array.ConvertAll(ids, id => checked((int)(id - ids[0])));
        byte[] value = new byte[12 + PackedHistoryReader.CompressionCapacity(ids.Length)];
        BinaryPrimitives.WriteUInt64LittleEndian(value, ids[0]);
        BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(8), ids.Length);
        nuint length = LogIndexStorage.CompressionAlgorithm.Supported["p4nd1enc128v32"].Compress(residuals, (nuint)ids.Length, value.AsSpan(12));
        Assert.That(length, Is.InRange((nuint)1, (nuint)(value.Length - 12 - LogIndexStorage.CompressionAlgorithm.CompressedDataOverwrite)));
        return value[..checked(12 + (int)length)];
    }

    public void Dispose() => _path.Dispose();
}
