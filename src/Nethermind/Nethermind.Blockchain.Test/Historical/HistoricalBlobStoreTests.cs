// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Historical;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Historical;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class HistoricalBlobStoreTests
{
    private const ulong EraSize = 8192;
    private const ulong LastBlock = 3 * EraSize;

    private readonly TempPath _directory = TempPath.GetTempDirectory();

    [TearDown]
    public void TearDown() => _directory.Dispose();

    [Test]
    public void Stores_blobs_across_eras_in_any_order([Values] HistoricalBlobCodec codec, [Values] bool descending, [Values] bool reopen)
    {
        ulong[] blockNumbers = [0, 1, EraSize - 1, EraSize, EraSize + 1, 2 * EraSize, LastBlock];
        HistoricalBlobStore store = CreateStore(codec);
        foreach (ulong blockNumber in descending ? blockNumbers.Reverse() : blockNumbers) Write(store, blockNumber, HashOf(blockNumber), PayloadOf(blockNumber));

        if (reopen)
        {
            store.Dispose();
            store = CreateStore(codec);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(EraFiles(), Is.EqualTo(new[] { "000000.era", "000001.era", "000002.era", "000003.era" }));
            foreach (ulong blockNumber in blockNumbers)
            {
                Assert.That(Read(store, blockNumber, HashOf(blockNumber)), Is.EqualTo(PayloadOf(blockNumber)), $"block {blockNumber}");
                Assert.That(store.Contains(blockNumber, HashOf(blockNumber)), Is.True);
                Assert.That(Read(store, blockNumber, TestItem.KeccakA), Is.Null, "another block at the same height");
                Assert.That(store.Contains(blockNumber, TestItem.KeccakA), Is.False);
            }

            Assert.That(Read(store, 2, HashOf(2)), Is.Null, "an empty slot");
            Assert.That(Read(store, 10 * EraSize, HashOf(2)), Is.Null, "an era without a file");
        }

        store.Dispose();
    }

    [Test]
    public void Takes_a_block_only_into_its_own_slot()
    {
        using HistoricalBlobStore store = CreateStore();
        Write(store, 5, TestItem.KeccakA, [1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TryWrite(store, LastBlock, TestItem.KeccakA, [1]), Is.True);
            Assert.That(TryWrite(store, 5, TestItem.KeccakB, [2]), Is.False);
            Assert.That(TryWrite(store, 5, TestItem.KeccakA, [3]), Is.True);
            Assert.That(Read(store, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 3 }));
        }

        Write(store, 5, TestItem.KeccakB, [4]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(store, 5, TestItem.KeccakA), Is.Null);
            Assert.That(Read(store, 5, TestItem.KeccakB), Is.EqualTo(new byte[] { 4 }));
        }
    }

    [Test]
    public void Drops_an_uncommitted_blob_and_reuses_its_space([Values] HistoricalBlobCodec codec)
    {
        using HistoricalBlobStore store = CreateStore(codec);
        Write(store, 1, HashOf(1), PayloadOf(1));
        long lengthBefore = EraLength(0);

        using (IHistoricalBlobWriter dropped = store.BeginWrite(2)) dropped.Write(PayloadOf(2));
        Assert.That(store.Contains(2, HashOf(2)), Is.False);

        Write(store, 3, HashOf(3), PayloadOf(3));
        Write(store, 4, HashOf(4), PayloadOf(4));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(store, 1, HashOf(1)), Is.EqualTo(PayloadOf(1)));
            Assert.That(Read(store, 3, HashOf(3)), Is.EqualTo(PayloadOf(3)));
            Assert.That(EraLength(0) - lengthBefore, Is.LessThan(3 * PayloadOf(2).Length));
        }
    }

    [Test]
    public void Writes_an_offset_only_when_flushed()
    {
        using HistoricalBlobStore store = CreateStore();
        Write(store, 7, HashOf(7), PayloadOf(7));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(OffsetOnDisk(7), Is.Zero);
            Assert.That(Read(store, 7, HashOf(7)), Is.EqualTo(PayloadOf(7)));
            store.Flush();
            Assert.That(OffsetOnDisk(7), Is.Not.Zero);
            Assert.That(Read(store, 7, HashOf(7)), Is.EqualTo(PayloadOf(7)));
        }
    }

    [Test]
    public void Reads_a_file_written_with_both_codecs([Values] HistoricalBlobCodec first)
    {
        HistoricalBlobCodec second = first == HistoricalBlobCodec.None ? HistoricalBlobCodec.Lz4 : HistoricalBlobCodec.None;
        using (HistoricalBlobStore store = CreateStore(first)) Write(store, 1, HashOf(1), PayloadOf(1));

        using HistoricalBlobStore reopened = CreateStore(second);
        Write(reopened, 2, HashOf(2), PayloadOf(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(reopened, 1, HashOf(1)), Is.EqualTo(PayloadOf(1)));
            Assert.That(Read(reopened, 2, HashOf(2)), Is.EqualTo(PayloadOf(2)));
        }
    }

    [Test]
    public void Deletes_the_file_with_its_last_blob([Values] bool byRange, [Values] bool flushed, [Values] bool reopen)
    {
        HistoricalBlobStore store = CreateStore();
        Write(store, 1, HashOf(1), PayloadOf(1));
        Write(store, 1, HashOf(1), PayloadOf(1));
        Write(store, 3, HashOf(3), PayloadOf(3));
        Write(store, EraSize, HashOf(EraSize), PayloadOf(EraSize));
        if (flushed) store.Flush();
        if (reopen)
        {
            store.Dispose();
            store = CreateStore();
        }

        store.Delete(1, TestItem.KeccakA);
        Assert.That(store.Contains(1, HashOf(1)), Is.True, "deleting another block at the same height");

        store.DeleteRange(0, 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Contains(1, HashOf(1)), Is.False);
            Assert.That(store.Contains(3, HashOf(3)), Is.True);
            Assert.That(EraFiles(), Has.Length.EqualTo(2));
        }

        if (byRange) store.DeleteRange(2, EraSize);
        else store.Delete(3, HashOf(3));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Contains(3, HashOf(3)), Is.False);
            Assert.That(store.Contains(EraSize, HashOf(EraSize)), Is.True);
            Assert.That(EraFiles(), Is.EqualTo(new[] { "000001.era" }));
        }

        Write(store, 3, HashOf(3), PayloadOf(3));
        Assert.That(Read(store, 3, HashOf(3)), Is.EqualTo(PayloadOf(3)), "written again after the file was deleted");
        store.Dispose();
    }

    [Test]
    [Platform(Include = "Linux")]
    [SupportedOSPlatform("linux")]
    public void Keeps_a_file_whose_unlink_failed_usable_and_deletes_it_on_the_next_prune()
    {
        Assume.That(Environment.IsPrivilegedProcess, Is.False, "root ignores the directory permissions");
        HistoricalBlobStore store = CreateStore();
        Write(store, 1, HashOf(1), PayloadOf(1));
        store.Flush();

        UnixFileMode mode = File.GetUnixFileMode(_directory.Path);
        File.SetUnixFileMode(_directory.Path, mode & ~UnixFileMode.UserWrite);
        try
        {
            Assert.That(() => store.DeleteRange(0, EraSize), Throws.InstanceOf<UnauthorizedAccessException>());
        }
        finally
        {
            File.SetUnixFileMode(_directory.Path, mode);
        }

        Write(store, 2, HashOf(2), PayloadOf(2));
        Assert.That(Read(store, 2, HashOf(2)), Is.EqualTo(PayloadOf(2)));

        store.DeleteRange(0, EraSize);
        Assert.That(EraFiles(), Is.Empty);
        store.Dispose();
    }

    [Test]
    public void Starts_over_when_a_crash_left_a_file_without_a_magic_but_rejects_an_unknown_one([Values] bool unknownMagic, [Values(0, 100, 70_000)] int length)
    {
        byte[] content = new byte[length];
        if (unknownMagic) content.AsSpan().Fill(1);
        Directory.CreateDirectory(_directory.Path);
        File.WriteAllBytes(Path.Combine(_directory.Path, "000000.era"), content);

        using HistoricalBlobStore store = CreateStore();
        if (unknownMagic && length == 70_000)
        {
            Assert.That(() => store.Contains(1, HashOf(1)), Throws.InstanceOf<InvalidDataException>());
            return;
        }

        Assert.That(store.Contains(1, HashOf(1)), Is.False);
        Write(store, 1, HashOf(1), PayloadOf(1));
        Assert.That(Read(store, 1, HashOf(1)), Is.EqualTo(PayloadOf(1)));
    }

    [Test]
    public void Locks_only_the_era_being_written()
    {
        using HistoricalBlobStore store = CreateStore();
        Task sameEra;
        using (IHistoricalBlobWriter writer = store.BeginWrite(1))
        {
            sameEra = Task.Run(() => Write(store, 2, HashOf(2), PayloadOf(2)));
            Task otherEra = Task.Run(() => Write(store, EraSize, HashOf(EraSize), PayloadOf(EraSize)));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(otherEra.Wait(TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(sameEra.Wait(TimeSpan.FromMilliseconds(100)), Is.False);
            }

            WriteInParts(writer, HashOf(1), PayloadOf(1));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sameEra.Wait(TimeSpan.FromSeconds(10)), Is.True);
            foreach (ulong blockNumber in new ulong[] { 1, 2, EraSize }) Assert.That(Read(store, blockNumber, HashOf(blockNumber)), Is.EqualTo(PayloadOf(blockNumber)));
        }
    }

    [Test]
    public void Reads_are_consistent_while_blobs_are_written_flushed_and_deleted([Values] HistoricalBlobCodec codec)
    {
        const int blockCount = 64;
        using HistoricalBlobStore store = CreateStore(codec);
        using CancellationTokenSource finished = new();
        Task[] readers = Enumerable.Range(0, 4).Select(reader => Task.Run(() =>
        {
            while (!finished.IsCancellationRequested)
            {
                for (ulong blockNumber = 0; blockNumber < blockCount; blockNumber++)
                {
                    byte[]? payload = Read(store, blockNumber, HashOf(blockNumber));
                    if (payload is not null && !payload.AsSpan().SequenceEqual(PayloadOf(blockNumber))) throw new InvalidDataException($"block {blockNumber}");
                }
            }
        })).ToArray();

        for (int round = 0; round < 20; round++)
        {
            for (ulong blockNumber = 0; blockNumber < blockCount; blockNumber++) Write(store, blockNumber, HashOf(blockNumber), PayloadOf(blockNumber));
            store.Flush();
            store.DeleteRange(0, blockCount);
        }

        finished.Cancel();
        Assert.That(() => Task.WaitAll(readers), Throws.Nothing);
    }

    private HistoricalBlobStore CreateStore(HistoricalBlobCodec codec = HistoricalBlobCodec.None) => new(_directory.Path, codec);

    private static ValueHash256 HashOf(ulong blockNumber)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, blockNumber);
        return ValueKeccak.Compute(buffer);
    }

    // Over 64 KiB, so that a compressed one takes several chunks.
    private static byte[] PayloadOf(ulong blockNumber) => Enumerable.Repeat(HashOf(blockNumber).ToByteArray(), 2200).SelectMany(static hash => hash).ToArray();

    private static void Write(HistoricalBlobStore store, ulong blockNumber, in ValueHash256 blockHash, byte[] payload)
    {
        using IHistoricalBlobWriter writer = store.BeginWrite(blockNumber);
        WriteInParts(writer, blockHash, payload);
    }

    private static bool TryWrite(HistoricalBlobStore store, ulong blockNumber, in ValueHash256 blockHash, byte[] payload)
    {
        if (!store.TryBeginWrite(blockNumber, blockHash, out IHistoricalBlobWriter? writer)) return false;
        using (writer) WriteInParts(writer, blockHash, payload);
        return true;
    }

    private static void WriteInParts(IHistoricalBlobWriter writer, in ValueHash256 blockHash, byte[] payload)
    {
        writer.Write(payload.AsSpan(0, payload.Length / 3));
        writer.Write(payload.AsSpan(payload.Length / 3));
        writer.Commit(blockHash);
    }

    private static byte[]? Read(HistoricalBlobStore store, ulong blockNumber, in ValueHash256 blockHash)
    {
        using IMemoryOwner<byte>? payload = store.Get(blockNumber, blockHash);
        return payload?.Memory.ToArray();
    }

    private string[] EraFiles() => Directory.GetFiles(_directory.Path).Select(Path.GetFileName).Order().ToArray()!;

    private long EraLength(int era) => new FileInfo(Path.Combine(_directory.Path, $"{era:D6}.era")).Length;

    private ulong OffsetOnDisk(int slot)
    {
        using FileStream file = new(Path.Combine(_directory.Path, "000000.era"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = 8 + slot * 8;
        byte[] offset = new byte[8];
        file.ReadExactly(offset);
        return BinaryPrimitives.ReadUInt64LittleEndian(offset);
    }
}
