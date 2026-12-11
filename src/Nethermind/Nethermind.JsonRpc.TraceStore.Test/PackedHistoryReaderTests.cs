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
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.JsonRpc.TraceStore.Ots;
using Nethermind.Logging;
using Nethermind.State;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.JsonRpc.TraceStore.Test;

public class PackedHistoryReaderTests
{
    [Test]
    public void Whole_blocks_and_lookahead_survive_chunk_boundaries([Values] bool backwards)
    {
        ulong[] first = Enumerable.Range(0, 4096).Select(i => (3ul << 16) | (uint)i).ToArray();
        ulong[] second = Enumerable.Range(4096, 904).Select(i => (3ul << 16) | (uint)i).ToArray();
        (int Block, int[] Positions)[] groups = PackedHistoryReader.SelectBlocks(backwards ? [second, first] : [first, second],
            1ul << 16, 4ul << 16, backwards, 1, new(1, 3, TestItem.KeccakA, TestItem.KeccakB), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(groups.Select(g => g.Block), Is.EqualTo(new[] { 3 }));
            Assert.That(groups[0].Positions, Is.EqualTo(backwards ? Enumerable.Range(0, 5000).Reverse() : Enumerable.Range(0, 5000)));
        }
    }

    [Test]
    public void Native_codec_roundtrips_and_rejects_truncation([Values(1, 127, 128, 129, 4096)] int count)
    {
        ulong[] ids = Enumerable.Range(0, count).Select(i => (1ul << 16) + (ulong)i * (uint)(int.MaxValue / count)).ToArray();
        byte[] encoded = PackedHistoryFixture.Encode(ids);
        ulong[] decoded = PackedHistoryReader.Decode(encoded);
        ulong[] otherIds = ids.Select(id => id + (1ul << 32)).ToArray();
        ulong[] otherDecoded = PackedHistoryReader.Decode(PackedHistoryFixture.Encode(otherIds));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded, Is.EqualTo(ids));
            Assert.That(otherDecoded, Is.EqualTo(otherIds));
        }
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode(encoded[..^1]));
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode([.. encoded, 0]));
        Assert.That(PackedHistoryReader.Decode(encoded), Is.EqualTo(ids));
        ulong[] destination = new ulong[count + 8];
        Array.Fill(destination, ulong.MaxValue);
        int written = PackedHistoryReader.Decode(encoded, destination);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(written, Is.EqualTo(count));
            Assert.That(destination[..count], Is.EqualTo(ids));
            Assert.That(destination[count..], Is.All.EqualTo(ulong.MaxValue));
        }
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode(encoded, new ulong[count - 1]));
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode(encoded[..^1], destination));
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.Decode([.. encoded, 0], destination));
        int shortCount = PackedHistoryReader.Decode(PackedHistoryFixture.Encode([otherIds[0]]), destination);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(shortCount, Is.EqualTo(1));
            Assert.That(destination[0], Is.EqualTo(otherIds[0]));
            Assert.That(decoded, Is.EqualTo(ids), "Caller scratch reuse must not alias owned reader outputs");
            Assert.That(otherDecoded, Is.EqualTo(otherIds));
        }
    }

    [Test]
    public void Native_codec_decode_reuses_bounded_scratch_after_warmup()
    {
        const int iterations = 32;
        ulong[] ids = Enumerable.Range(0, PackedHistoryReader.ChunkCount).Select(i => (1ul << 16) | (uint)i).ToArray();
        byte[] encoded = PackedHistoryFixture.Encode(ids);
        PackedHistoryReader.Decode(encoded);
        PackedHistoryReader.Decode(encoded);
        long before = GC.GetAllocatedBytesForCurrentThread();
        ulong[] decoded = [];
        for (int i = 0; i < iterations; i++) decoded = PackedHistoryReader.Decode(encoded);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded, Is.EqualTo(ids));
            Assert.That(allocated, Is.LessThan(iterations * (ids.Length * sizeof(ulong) + 128L) + 65536));
        }
    }

    [Test]
    public void Invalid_chunks_fail_closed([Values("order", "overlap", "nonmaximal", "span", "coverage", "empty")] string corruption)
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
        Assert.Throws<InvalidDataException>(() => PackedHistoryReader.SelectBlocks(chunks, 0, ulong.MaxValue, false, 26,
            new(1, 100000, TestItem.KeccakA, TestItem.KeccakB), CancellationToken.None));
    }

    [Test]
    public void Native_read_only_open_preserves_snapshot_files()
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block block = Build.A.Block.WithParent(genesis).TestObject;
        using PackedHistoryFixture fixture = new([genesis, block], [65536, 65537]);
        Dictionary<string, string> Files() => Directory.GetFiles(fixture.Path, "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, file => $"{new FileInfo(file).Length}:{File.GetLastWriteTimeUtc(file).Ticks}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}");
        Dictionary<string, string> before = Files();
        using (PackedHistoryReader reader = new(fixture.Path)) Assert.That(reader.Coverage.To, Is.EqualTo(1));
        Assert.That(Files(), Is.EquivalentTo(before));
    }

    [Test]
    public void Native_metadata_corruption_is_rejected([Values("schema", "complete", "identity", "default", "canonical", "next")] string corruption)
    {
        Block genesis = Build.A.Block.Genesis.TestObject;
        Block block = Build.A.Block.WithParent(genesis).TestObject;
        using PackedHistoryFixture fixture = new([genesis, block], [65536], (meta, _, defaultDb) =>
        {
            if (corruption == "default") defaultDb.Set([1], [1]);
            else if (corruption == "identity") meta.Set(PackedHistoryFixture.BlockKey(1), new byte[63]);
            else meta.PutSpan(System.Text.Encoding.UTF8.GetBytes(corruption switch
            {
                "canonical" => "pk64/v1/canonical-copied",
                "next" => "pk64/v1/canonical-next",
                _ => $"pk64/v1/{corruption}"
            }), "{}"u8);
        });
        Assert.That(() => { using PackedHistoryReader reader = new(fixture.Path); }, Throws.Exception);
    }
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
            byte[] value = Encode(ids[start..end]);
            packed.Set(PackedKey(ids[start]), value);
            chunks++; encodedBytes += value.Length; start = end;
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
        for (int i = 1; i <= through; i++) meta.Set(BlockKey(i), [.. blocks[i].Hash!.Bytes, .. blocks[i].ParentHash!.Bytes]);
        mutate?.Invoke(meta, packed, db.GetColumnDb(Columns.Default));
        db.Flush();
    }
    internal static Transaction[] Transactions(int count, Hash256 parent, byte fork = 0)
    {
        Transaction[] transactions = new Transaction[count];
        Span<byte> identity = stackalloc byte[Hash256.Size + 5];
        parent.Bytes.CopyTo(identity);
        identity[Hash256.Size] = fork;
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(identity[(Hash256.Size + 1)..], i);
            Transaction transaction = Build.A.Transaction.WithNonce((ulong)i).WithSenderAddress(TestItem.AddressA)
                .WithTo(TestItem.AddressB).WithData(identity.ToArray()).TestObject;
            transaction.Signature = new Signature([1], [1], 27);
            transaction.Hash = transaction.CalculateHash();
            transactions[i] = transaction;
        }
        return transactions;
    }

    internal static byte[] PackedKey(ulong id)
    {
        byte[] key = new byte[28]; TestItem.AddressA.Bytes.CopyTo(key);
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(20), id); return key;
    }
    internal static byte[] BlockKey(int block)
    {
        byte[] key = new byte[5]; key[0] = (byte)'b';
        BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(1), block); return key;
    }
    internal static byte[] Encode(ulong[] ids)
    {
        int[] residuals = Array.ConvertAll(ids, id => checked((int)(id - ids[0])));
        byte[] value = new byte[12 + PackedHistoryReader.CompressionCapacity(ids.Length)];
        BinaryPrimitives.WriteUInt64LittleEndian(value, ids[0]);
        BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(8), ids.Length);
        nuint length = LogIndexStorage.CompressionAlgorithm.Supported["p4nd1enc128v32"].Compress(residuals, (nuint)ids.Length, value.AsSpan(12));
        return value.AsSpan(0, checked(12 + (int)length)).ToArray();
    }
    public void Dispose() => _path.Dispose();
}
