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
using Nethermind.Blockchain.FlatFiles;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.FlatFiles;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class FlatFileStoreTests
{
    private const ulong BlocksPerFile = 8192;
    private const ulong LastBlock = 3 * BlocksPerFile;

    private readonly TempPath _directory = TempPath.GetTempDirectory();

    [TearDown]
    public void TearDown() => _directory.Dispose();

    [Test]
    public void Stores_blobs_across_eras_in_any_order([Values] FlatFileCodec codec, [Values] bool descending, [Values] bool reopen)
    {
        ulong[] blockNumbers = [0, 1, BlocksPerFile - 1, BlocksPerFile, BlocksPerFile + 1, 2 * BlocksPerFile, LastBlock];
        FlatFileStore store = CreateStore(codec);
        foreach (ulong blockNumber in descending ? blockNumbers.Reverse() : blockNumbers) Write(store, blockNumber, HashOf(blockNumber), PayloadOf(blockNumber));

        if (reopen)
        {
            store.Dispose();
            store = CreateStore(codec);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StoredFiles(), Is.EqualTo(new[] { "000000.flat", "000001.flat", "000002.flat", "000003.flat" }));
            foreach (ulong blockNumber in blockNumbers)
            {
                Assert.That(Read(store, blockNumber, HashOf(blockNumber)), Is.EqualTo(PayloadOf(blockNumber)), $"block {blockNumber}");
                Assert.That(store.Contains(blockNumber, HashOf(blockNumber)), Is.True);
                Assert.That(Read(store, blockNumber, TestItem.KeccakA), Is.Null, "another block at the same height");
                Assert.That(store.Contains(blockNumber, TestItem.KeccakA), Is.False);
            }

            Assert.That(Read(store, 2, HashOf(2)), Is.Null, "an empty slot");
            Assert.That(Read(store, 10 * BlocksPerFile, HashOf(2)), Is.Null, "a missing file");
        }

        store.Dispose();
    }

    [Test]
    public void Writes_a_stored_block_again_only_when_its_value_differs()
    {
        using FlatFileStore store = CreateStore();
        store.TryWrite(5, TestItem.KeccakA, [], WriteFlags.None);
        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
        store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
        long length = FileLength(0);

        store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
        Assert.That(FileLength(0), Is.EqualTo(length));

        store.TryWrite(5, TestItem.KeccakA, [3], WriteFlags.None);
        AssertReplaced(store);
        store.TryWrite(5, TestItem.KeccakB, [4], WriteFlags.None);
        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
        AssertReplaced(store);
        store.Dispose();
        using FlatFileStore reopened = CreateStore();
        AssertReplaced(reopened);

        static void AssertReplaced(FlatFileStore store)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read(store, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 3 }));
                Assert.That(Read(store, 5, TestItem.KeccakB), Is.EqualTo(new byte[] { 2 }));
            }
        }
    }

    [Test]
    public void Replaces_a_value_whose_payload_is_damaged([Values] FlatFileCodec codec, [Values] bool truncated)
    {
        using (FlatFileStore store = CreateStore(codec))
        {
            Write(store, 5, HashOf(5), PayloadOf(5));
            store.Flush();
        }

        using (FileStream file = new(Path.Combine(_directory.Path, "000000.flat"), FileMode.Open))
        {
            if (truncated)
            {
                file.SetLength(file.Length - 1);
            }
            else
            {
                // The first byte of the payload, after the slots and the header of the blob.
                file.Position = 64 + (long)BlocksPerFile * 64 + 41;
                int first = file.ReadByte();
                file.Position--;
                file.WriteByte((byte)~first);
            }
        }

        using (FlatFileStore repaired = CreateStore(codec))
        {
            repaired.TryWrite(5, HashOf(5), PayloadOf(5), WriteFlags.None);
            repaired.Flush();
        }

        using FlatFileStore reopened = CreateStore(codec);
        Assert.That(Read(reopened, 5, HashOf(5)), Is.EqualTo(PayloadOf(5)));
    }

    [Test]
    public void Keeps_the_blocks_of_a_reorg_until_one_is_final([Values(0, 1, 2)] int canonical, [Values] bool reopen)
    {
        ValueHash256[] hashes = [TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC];
        FlatFileStore store = CreateStore();
        WriteAll(5);
        WriteAll(BlocksPerFile);
        store.Flush();
        Reopen();

        store.DropForks(4, _ => hashes[canonical]);
        store.DropForks(5, static _ => null);
        store.DropForks(5, static _ => TestItem.KeccakD);
        AssertStored(5, all: true, "nothing final is stored");

        store.DropForks(5, _ => hashes[canonical]);
        AssertStored(5, all: false, "final");
        store.Flush();
        Reopen();
        AssertStored(5, all: false, "final and flushed");
        AssertStored(BlocksPerFile, all: true, "not final yet");
        Assert.That(File.Exists(ReorgLogPath(_directory.Path)), Is.True);

        store.DropForks(BlocksPerFile, _ => hashes[canonical]);
        store.Flush();
        AssertStored(BlocksPerFile, all: false, "all final");
        Assert.That(File.Exists(ReorgLogPath(_directory.Path)), Is.False);
        store.Dispose();

        void WriteAll(ulong blockNumber)
        {
            foreach (ValueHash256 hash in hashes) store.TryWrite(blockNumber, hash, hash.Bytes, WriteFlags.None);
        }

        void Reopen()
        {
            if (!reopen) return;
            store.Dispose();
            store = CreateStore();
        }

        void AssertStored(ulong blockNumber, bool all, string when)
        {
            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < hashes.Length; i++)
                {
                    Assert.That(Read(store, blockNumber, hashes[i]), Is.EqualTo(all || i == canonical ? hashes[i].ToByteArray() : null), $"{when}, {i}");
                }
            }
        }
    }

    [Test]
    public void Has_every_block_of_a_reorg_after_a_crash()
    {
        using FlatFileStore store = CreateStore();
        store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
        store.Flush();
        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
        AssertAfterCrash("replaced but not flushed", [1], [2]);

        store.Delete(5, TestItem.KeccakB);
        AssertAfterCrash("the replacement deleted before a flush", [1], null);
        Assert.That(Read(store, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 1 }));
        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);

        store.Flush();
        AssertAfterCrash("replaced", [1], [2]);
        AssertAfterCrash("a torn record", [1], [2], static log => [.. log, .. new byte[70]]);
        AssertAfterCrash("a record of a deleted blob", null, [2], static log => [.. log[..8], .. BitConverter.GetBytes(1L << 40), .. log[16..]]);

        store.DropForks(5, static _ => TestItem.KeccakA);
        AssertAfterCrash("final but not flushed", [1], [2]);

        store.Flush();
        AssertAfterCrash("final", [1], null);

        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
        store.Flush();
        store.TryWrite(6, TestItem.KeccakC, [3], WriteFlags.None);
        store.DeleteRange(0, 6, static () => { });
        AssertAfterCrash("pruned without a flush", null, null);

        // Opens a copy of the files, as the process would find them after it was killed.
        void AssertAfterCrash(string when, byte[]? first, byte[]? second, Func<byte[], byte[]>? changeLog = null)
        {
            using TempPath copy = TempPath.GetTempDirectory();
            Directory.CreateDirectory(copy.Path);
            foreach (string file in Directory.GetFiles(_directory.Path)) File.Copy(file, Path.Combine(copy.Path, Path.GetFileName(file)));
            if (changeLog is not null) File.WriteAllBytes(ReorgLogPath(copy.Path), changeLog(File.ReadAllBytes(ReorgLogPath(copy.Path))));

            using FlatFileStore recovered = new(copy.Path, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read(recovered, 5, TestItem.KeccakA), Is.EqualTo(first), when);
                Assert.That(Read(recovered, 5, TestItem.KeccakB), Is.EqualTo(second), when);
            }
        }
    }

    [Test]
    public void Has_the_blocks_that_were_not_flushed_when_the_process_was_killed([Values] FlatFileCodec codec)
    {
        FlatFileStore killed = CreateStore(codec);
        Write(killed, 4, HashOf(4), PayloadOf(4));
        killed.Flush();
        Assert.That(File.Exists(SlotLogPath), Is.False, "flushed");
        Write(killed, 5, TestItem.KeccakA, PayloadOf(5));
        Write(killed, 5, TestItem.KeccakB, PayloadOf(6));
        Write(killed, 7, HashOf(7), PayloadOf(7));
        byte[] log = File.ReadAllBytes(SlotLogPath);

        // The killed store is left as it is, and its files are taken over.
        FlatFileStore recovered = CreateStore(codec);
        AssertStored("killed");
        Write(recovered, 8, HashOf(8), PayloadOf(8));
        recovered = CreateStore(codec);
        AssertStored("killed again", 8);

        recovered.Flush();
        Assert.That(File.Exists(SlotLogPath), Is.False);
        File.WriteAllBytes(SlotLogPath, [.. log, .. new byte[30]]);
        recovered = CreateStore(codec);
        AssertStored("killed before the log was deleted", 8);

        recovered.DropForks(5, static _ => TestItem.KeccakB);
        recovered.Flush();
        recovered.Delete(7, HashOf(7));
        recovered = CreateStore(codec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovered.Contains(5, TestItem.KeccakA), Is.False, "not final");
            Assert.That(Read(recovered, 5, TestItem.KeccakB), Is.EqualTo(PayloadOf(6)));
            Assert.That(recovered.Contains(7, HashOf(7)), Is.False, "deleted");
        }

        recovered.DeleteRange(0, BlocksPerFile, static () => { });
        Assert.That(Directory.GetFiles(_directory.Path), Is.Empty);

        void AssertStored(string when, params ulong[] more)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read(recovered, 5, TestItem.KeccakA), Is.EqualTo(PayloadOf(5)), when);
                Assert.That(Read(recovered, 5, TestItem.KeccakB), Is.EqualTo(PayloadOf(6)), when);
                foreach (ulong blockNumber in (ulong[])[4, 7, .. more]) Assert.That(Read(recovered, blockNumber, HashOf(blockNumber)), Is.EqualTo(PayloadOf(blockNumber)), $"{when}, {blockNumber}");
            }
        }
    }

    [Test]
    public void Forgets_deleted_blocks_after_the_process_was_killed_without_flushing_the_others([Values] bool flushedBefore)
    {
        FlatFileStore killed = CreateStore();
        Write(killed, 4, TestItem.KeccakA, PayloadOf(4));
        Write(killed, 5, TestItem.KeccakA, PayloadOf(5));
        Write(killed, 5, TestItem.KeccakB, PayloadOf(6));
        Write(killed, 6, TestItem.KeccakA, PayloadOf(7));
        if (flushedBefore) killed.Flush();
        Write(killed, 7, TestItem.KeccakA, PayloadOf(8));
        killed.Delete(4, TestItem.KeccakA);
        killed.Delete(5, TestItem.KeccakA);
        Write(killed, 6, TestItem.KeccakB, PayloadOf(9));
        killed.Delete(6, TestItem.KeccakB);
        AssertStored(killed);
        Assert.That(SlotOnDisk(7).Offset, Is.Zero, "not flushed");

        // The killed store is left as it is, and its files are taken over.
        AssertStored(CreateStore());
        FlatFileStore flushed = CreateStore();
        flushed.Flush();
        AssertStored(flushed);
        AssertStored(CreateStore());

        static void AssertStored(FlatFileStore store)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.Contains(4, TestItem.KeccakA), Is.False);
                Assert.That(store.Contains(5, TestItem.KeccakA), Is.False);
                Assert.That(Read(store, 5, TestItem.KeccakB), Is.EqualTo(PayloadOf(6)));
                Assert.That(Read(store, 6, TestItem.KeccakA), Is.EqualTo(PayloadOf(7)));
                Assert.That(store.Contains(6, TestItem.KeccakB), Is.False);
                Assert.That(Read(store, 7, TestItem.KeccakA), Is.EqualTo(PayloadOf(8)));
            }
        }
    }

    [Test]
    public void Keeps_a_replaced_and_deleted_block_deleted_over_several_restarts_without_a_flush()
    {
        using (FlatFileStore store = CreateStore())
        {
            store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            store.TryWrite(6, TestItem.KeccakB, [2], WriteFlags.None);
            store.TryWrite(5, TestItem.KeccakA, [3], WriteFlags.None);
            store.Delete(5, TestItem.KeccakA);
        }

        using (FlatFileStore reopened = CreateStore()) reopened.TryWrite(7, TestItem.KeccakC, [4], WriteFlags.None);
        using FlatFileStore reopenedAgain = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SlotOnDisk(6).Offset, Is.Zero, "closing the store does not flush it");
            Assert.That(reopenedAgain.Contains(5, TestItem.KeccakA), Is.False);
            Assert.That(Read(reopenedAgain, 6, TestItem.KeccakB), Is.EqualTo(new byte[] { 2 }));
            Assert.That(Read(reopenedAgain, 7, TestItem.KeccakC), Is.EqualTo(new byte[] { 4 }));
        }
    }

    [Test]
    public void Empties_a_slot_again_whose_clearing_may_not_have_been_synced_before_the_restart([Values] bool writtenAfter)
    {
        using (FlatFileStore store = CreateStore())
        {
            store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            store.TryWrite(6, TestItem.KeccakA, [1], WriteFlags.None);
            store.Flush();
        }

        byte[] slot = new byte[64];
        using (FlatFileStore store = CreateStore())
        {
            using (FileStream file = OpenFirstFile())
            {
                file.Position = 64 + 5 * 64;
                file.ReadExactly(slot);
            }

            store.Delete(5, TestItem.KeccakA);
            if (writtenAfter) store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
        }

        using (FlatFileStore recovered = CreateStore())
        {
            // The cleared page is dropped, as it never reached the disk.
            using (FileStream file = OpenFirstFile())
            {
                file.Position = 64 + 5 * 64;
                file.Write(slot);
            }

            Assert.That(recovered.Contains(5, TestItem.KeccakA), Is.False);
            recovered.Flush();
        }

        using FlatFileStore reopened = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Contains(5, TestItem.KeccakA), Is.False);
            Assert.That(reopened.Contains(5, TestItem.KeccakB), Is.EqualTo(writtenAfter));
            Assert.That(reopened.Contains(6, TestItem.KeccakA), Is.True);
        }

        reopened.Delete(5, TestItem.KeccakB);
        reopened.Delete(6, TestItem.KeccakA);
        Assert.That(StoredFiles(), Is.Empty, "the count of its blocks is right");

        FileStream OpenFirstFile() => new(Path.Combine(_directory.Path, "000000.flat"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    }

    [Test]
    public void Syncs_the_database_before_a_range_deletion_makes_other_blocks_durable([Values] bool syncFails)
    {
        using FlatFileStore store = CreateStore();
        Write(store, 5, HashOf(5), PayloadOf(5));
        Write(store, 6, HashOf(6), PayloadOf(6));
        ulong? slotAtSync = null;

        Action deletion = () => store.DeleteRange(0, 6, () =>
        {
            slotAtSync = SlotOnDisk(6).Offset;
            if (syncFails) throw new IOException("Test failure");
        });

        Assert.That(deletion, syncFails ? Throws.TypeOf<IOException>() : Throws.Nothing);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slotAtSync, Is.Zero);
            Assert.That(store.Contains(5, HashOf(5)), Is.EqualTo(syncFails));
            Assert.That(SlotOnDisk(6).Offset, syncFails ? Is.Zero : Is.Not.Zero);
        }
    }

    [Test]
    public void Writes_a_slot_again_that_a_flush_before_the_restart_may_not_have_synced()
    {
        FlatFileStore killed = CreateStore();
        Write(killed, 5, HashOf(5), PayloadOf(5));
        byte[] log = File.ReadAllBytes(SlotLogPath);
        killed.Flush();
        (ulong, ValueHash256) slot = SlotOnDisk(5);
        File.WriteAllBytes(SlotLogPath, log);

        using FlatFileStore recovered = CreateStore();
        // The page with the slot is dropped, as it never reached the disk.
        using (FileStream file = new(Path.Combine(_directory.Path, "000000.flat"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = 64 + 5 * 64;
            file.Write(new byte[64]);
        }

        recovered.Flush();
        Assert.That(SlotOnDisk(5), Is.EqualTo(slot));
    }

    [Test]
    public void Ignores_records_older_than_what_was_flushed([Values(1, 2, 3)] int recordsKept, [Values] bool replacedByFork)
    {
        FlatFileStore killed = CreateStore();
        // Keeps the file from being deleted with its last block.
        killed.TryWrite(4, TestItem.KeccakC, [0], WriteFlags.None);
        killed.Flush();
        killed.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
        killed.Delete(5, TestItem.KeccakA);
        killed.TryWrite(5, TestItem.KeccakA, [2], WriteFlags.None);
        if (replacedByFork) killed.TryWrite(5, TestItem.KeccakB, [3], WriteFlags.None);
        byte[] log = File.ReadAllBytes(SlotLogPath);
        killed.Flush();
        // A power loss undid the deletion of the log, of which only a part had reached the disk.
        File.WriteAllBytes(SlotLogPath, log[..(recordsKept * 24)]);

        using (FlatFileStore recovered = CreateStore())
        {
            AssertStored(recovered);
            recovered.Flush();
        }

        using FlatFileStore reopened = CreateStore();
        AssertStored(reopened);

        void AssertStored(FlatFileStore store)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read(store, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 2 }));
                Assert.That(store.Contains(5, TestItem.KeccakB), Is.EqualTo(replacedByFork));
            }
        }
    }

    [Test]
    public void Keeps_the_newer_value_of_a_replaced_block_when_a_flush_stopped_before_it_wrote_the_slot([Values] bool forkLogged)
    {
        string path = Path.Combine(_directory.Path, "000000.flat");
        FlatFileStore killed = CreateStore();
        killed.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
        killed.Flush();
        killed.TryWrite(5, TestItem.KeccakA, [2], WriteFlags.None);
        killed.TryWrite(5, TestItem.KeccakB, [3], WriteFlags.None);
        byte[] log = File.ReadAllBytes(SlotLogPath);
        byte[] slotBefore = ReadSlotBytes();
        killed.Flush();
        // As the flush left it once it had written the reorg log.
        using (FileStream file = new(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = 64 + 5 * 64;
            file.Write(slotBefore);
        }

        File.WriteAllBytes(SlotLogPath, forkLogged ? log : log[..24]);

        using (FlatFileStore recovered = CreateStore())
        {
            AssertStored(recovered);
            recovered.Flush();
        }

        using FlatFileStore reopened = CreateStore();
        AssertStored(reopened);

        byte[] ReadSlotBytes()
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Position = 64 + 5 * 64;
            byte[] slot = new byte[64];
            file.ReadExactly(slot);
            return slot;
        }

        void AssertStored(FlatFileStore store)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read(store, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 2 }));
                Assert.That(store.Contains(5, TestItem.KeccakB), Is.EqualTo(forkLogged));
            }
        }
    }

    [Test]
    public void Keeps_the_logged_value_of_a_replaced_block_until_its_newer_one_is_flushed([Values] bool slotLogLost)
    {
        using (FlatFileStore store = CreateStore())
        {
            store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
            store.Flush();
            store.TryWrite(5, TestItem.KeccakA, [3], WriteFlags.None);
        }

        using (FlatFileStore recovered = CreateStore()) recovered.TryWrite(6, TestItem.KeccakC, [4], WriteFlags.None);
        if (slotLogLost) File.Delete(SlotLogPath);

        using (FlatFileStore recoveredAgain = CreateStore())
        {
            AssertStored(recoveredAgain);
            recoveredAgain.Flush();
        }

        using FlatFileStore reopened = CreateStore();
        AssertStored(reopened);

        void AssertStored(FlatFileStore store)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Read(store, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { slotLogLost ? (byte)1 : (byte)3 }));
                Assert.That(Read(store, 5, TestItem.KeccakB), Is.EqualTo(new byte[] { 2 }));
            }
        }
    }

    [Test]
    public void Reads_files_it_may_not_write_and_changes_nothing_with_read_access([Values] bool flushed)
    {
        using (FlatFileStore killed = CreateStore())
        {
            Write(killed, 5, HashOf(5), PayloadOf(5));
            if (flushed) killed.Flush();
        }

        string[] files = Directory.GetFiles(_directory.Path);
        byte[][] contents = files.Select(File.ReadAllBytes).ToArray();
        foreach (string file in files) File.SetAttributes(file, FileAttributes.ReadOnly);

        using (FlatFileStore store = new(_directory.Path, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.Read))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.Contains(5, HashOf(5)), Is.True);
                Assert.That(Read(store, 5, HashOf(5)), Is.EqualTo(PayloadOf(5)));
                Assert.That(store.Contains(BlocksPerFile, HashOf(BlocksPerFile)), Is.False);
            }
        }

        string missing = Path.Combine(_directory.Path, "missing");
        using (FlatFileStore store = new(missing, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.Read))
        {
            Assert.That(store.Contains(5, HashOf(5)), Is.False);
        }

        foreach (string file in files) File.SetAttributes(file, FileAttributes.Normal);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(missing), Is.False);
            Assert.That(Directory.GetFiles(_directory.Path), Is.EquivalentTo(files));
            Assert.That(files.Select(File.ReadAllBytes), Is.EqualTo(contents));
        }
    }

    [Test]
    [Platform(Include = "Linux")]
    [SupportedOSPlatform("linux")]
    public void Syncs_the_names_of_directories_that_are_there_already([Values("", "history")] string synced)
    {
        Assume.That(Environment.IsPrivilegedProcess, Is.False, "root ignores the directory permissions");
        string directory = Path.Combine(_directory.Path, "history", "blocks");
        Directory.CreateDirectory(directory);

        // A sync of a directory cannot open it without the permission to read it.
        string unreadable = Path.Combine(_directory.Path, synced);
        UnixFileMode mode = File.GetUnixFileMode(unreadable);
        File.SetUnixFileMode(unreadable, mode & ~UnixFileMode.UserRead);
        try
        {
            Assert.That(() => new FlatFileStore(directory, FlatFileCodec.None, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite), Throws.TypeOf<IOException>());
        }
        finally
        {
            File.SetUnixFileMode(unreadable, mode);
        }
    }

    [Test]
    public void Skips_a_logged_block_whose_blob_is_torn()
    {
        using FlatFileStore killed = CreateStore();
        Write(killed, 5, HashOf(5), PayloadOf(5));
        Write(killed, 6, HashOf(6), PayloadOf(6));
        using (FileStream file = new(Path.Combine(_directory.Path, "000000.flat"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = file.Length - 1;
            file.WriteByte((byte)~PayloadOf(6)[^1]);
        }

        using FlatFileStore recovered = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(recovered, 5, HashOf(5)), Is.EqualTo(PayloadOf(5)));
            Assert.That(recovered.Contains(6, HashOf(6)), Is.False);
        }
    }

    [Test]
    public void Deletes_one_block_of_a_reorg_and_the_file_only_with_the_last([Values] bool deleteReplaced)
    {
        (ValueHash256 deleted, ValueHash256 kept) = deleteReplaced ? (TestItem.KeccakA, TestItem.KeccakB) : (TestItem.KeccakB, TestItem.KeccakA);
        FlatFileStore store = CreateStore();
        Write(store, 5, TestItem.KeccakA, PayloadOf(1));
        Write(store, 5, TestItem.KeccakB, PayloadOf(1));
        store.Flush();
        store.Delete(5, deleted);
        store.Dispose();

        store = CreateStore();
        // Must not land on the blob that is kept, which only the log may point at.
        Write(store, 6, HashOf(6), PayloadOf(6));
        store.Delete(6, HashOf(6));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Contains(5, deleted), Is.False);
            Assert.That(Read(store, 5, kept), Is.EqualTo(PayloadOf(1)));
        }

        store.Delete(5, kept);
        Assert.That(Directory.GetFiles(_directory.Path), Is.Empty);
        store.Dispose();
    }

    [Test]
    public void Keeps_the_slot_of_a_replaced_block_when_the_reorg_log_cannot_be_written()
    {
        using (FlatFileStore store = CreateStore())
        {
            store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            store.Flush();
            (ulong, ValueHash256) slot = SlotOnDisk(5);
            store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);

            // A directory at its path makes the log unwritable.
            Directory.CreateDirectory(ReorgLogPath(_directory.Path));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.Flush, Throws.Exception);
                Assert.That(SlotOnDisk(5), Is.EqualTo(slot));
            }

            Directory.Delete(ReorgLogPath(_directory.Path));
        }

        using FlatFileStore reopened = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(reopened, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 1 }));
            Assert.That(Read(reopened, 5, TestItem.KeccakB), Is.EqualTo(new byte[] { 2 }));
        }
    }

    [Test]
    [Platform(Include = "Linux")]
    [SupportedOSPlatform("linux")]
    public void Forgets_a_deleted_block_whose_logging_failed()
    {
        Assume.That(Environment.IsPrivilegedProcess, Is.False, "root ignores the directory permissions");
        FlatFileStore store = CreateStore();
        store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
        store.Flush();
        store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);

        // Lets the log be written, but not the directory be opened to sync it.
        UnixFileMode mode = File.GetUnixFileMode(_directory.Path);
        File.SetUnixFileMode(_directory.Path, mode & ~UnixFileMode.UserRead);
        try
        {
            Assert.That(store.Flush, Throws.Exception);
        }
        finally
        {
            File.SetUnixFileMode(_directory.Path, mode);
        }

        Assert.That(File.Exists(ReorgLogPath(_directory.Path)), Is.True);
        store.Delete(5, TestItem.KeccakA);
        store.Dispose();

        using FlatFileStore reopened = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Contains(5, TestItem.KeccakA), Is.False);
            Assert.That(Read(reopened, 5, TestItem.KeccakB), Is.EqualTo(new byte[] { 2 }));
        }
    }

    [Test]
    public void Does_not_reuse_the_space_of_a_deleted_block_that_a_read_may_still_use()
    {
        using (FlatFileStore store = CreateStore())
        {
            Write(store, 4, HashOf(4), PayloadOf(4));
            Write(store, 5, TestItem.KeccakA, PayloadOf(5));
            Write(store, 5, TestItem.KeccakB, []);
            store.Flush();
            store.Delete(5, TestItem.KeccakB);
        }

        using FlatFileStore reopened = CreateStore();
        long length = FileLength(0);
        reopened.Delete(5, TestItem.KeccakA);
        Write(reopened, 6, HashOf(6), PayloadOf(6));

        Assert.That(FileLength(0) - length, Is.GreaterThan(PayloadOf(6).Length - 100));
    }

    [Test]
    public void Syncs_the_log_it_read_back_before_the_first_write_only()
    {
        using (FlatFileStore store = CreateStore())
        {
            store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            store.TryWrite(5, TestItem.KeccakB, [2], WriteFlags.None);
            store.Flush();
        }

        // Seen as synced when the log is written anew, as whether the old one ever was cannot be told.
        DateTime old = DateTime.UnixEpoch.AddDays(1);
        string log = ReorgLogPath(_directory.Path);
        byte[] records = File.ReadAllBytes(log);
        File.SetLastWriteTimeUtc(log, old);
        using FlatFileStore reopened = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(reopened, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 1 }));
            Assert.That(File.GetLastWriteTimeUtc(log), Is.EqualTo(old), "only read");
        }

        reopened.TryWrite(6, TestItem.KeccakC, [3], WriteFlags.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.GetLastWriteTimeUtc(log), Is.Not.EqualTo(old));
            Assert.That(File.ReadAllBytes(log), Is.EqualTo(records));
        }
    }

    [Test]
    [Platform(Include = "Linux")]
    [SupportedOSPlatform("linux")]
    public void Syncs_a_reopened_file_and_its_directory_once_a_block_was_found_there([Values("write", "read", "contains")] string how)
    {
        Assume.That(Environment.IsPrivilegedProcess, Is.False, "root ignores the directory permissions");
        using (FlatFileStore store = CreateStore())
        {
            store.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            store.Flush();
        }

        using FlatFileStore reopened = CreateStore();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FlushFails(), Is.False, "nothing relied on the file");
            if (how == "write") reopened.TryWrite(5, TestItem.KeccakA, [1], WriteFlags.None);
            else if (how == "read") Assert.That(Read(reopened, 5, TestItem.KeccakA), Is.EqualTo(new byte[] { 1 }));
            else Assert.That(reopened.Contains(5, TestItem.KeccakA), Is.True);
            Assert.That(FlushFails(), Is.True, "found");
            Assert.That(FlushFails(), Is.True, "not synced yet");
            reopened.Flush();
            Assert.That(reopened.Contains(5, TestItem.KeccakA), Is.True);
            Assert.That(FlushFails(), Is.False, "synced");

            reopened.TryWrite(6, TestItem.KeccakB, [2], WriteFlags.None);
            Assert.That(FlushFails(), Is.True, "deleted the slot log");
            Assert.That(FlushFails(), Is.True, "not synced yet");
            reopened.Flush();
            Assert.That(FlushFails(), Is.False, "synced");
        }

        // A sync of the directory cannot open it without the permission to read it.
        bool FlushFails()
        {
            UnixFileMode mode = File.GetUnixFileMode(_directory.Path);
            File.SetUnixFileMode(_directory.Path, mode & ~UnixFileMode.UserRead);
            try
            {
                reopened.Flush();
                return false;
            }
            catch (Exception)
            {
                return true;
            }
            finally
            {
                File.SetUnixFileMode(_directory.Path, mode);
            }
        }
    }

    [Test]
    public void Never_misses_a_block_that_is_replaced_and_then_final()
    {
        const ulong blockCount = 2000;
        using FlatFileStore store = CreateStore();
        ulong written = 0;
        Task<int> reader = Task.Run(() =>
        {
            int missed = 0;
            ulong latest;
            while ((latest = Volatile.Read(ref written)) < blockCount)
            {
                if (latest > 0 && (!store.Contains(latest, HashOf(latest)) || Read(store, latest, HashOf(latest)) is not [1])) missed++;
            }

            return missed;
        });

        for (ulong blockNumber = 1; blockNumber <= blockCount; blockNumber++)
        {
            store.TryWrite(blockNumber, HashOf(blockNumber), [1], WriteFlags.None);
            Volatile.Write(ref written, blockNumber);
            store.TryWrite(blockNumber, TestItem.KeccakA, [2], WriteFlags.None);
            if (blockNumber % 20 == 0) store.Flush();
            store.DropForks(blockNumber, static number => HashOf(number));
            if (blockNumber % 20 == 10) store.Flush();
        }

        Assert.That(reader.Result, Is.Zero);
    }

    [Test]
    public void Drops_an_uncommitted_blob_and_reuses_its_space([Values] FlatFileCodec codec)
    {
        using FlatFileStore store = CreateStore(codec);
        Write(store, 1, HashOf(1), PayloadOf(1));
        long lengthBefore = FileLength(0);

        using (IFlatFileWriter dropped = store.BeginWrite(2)) dropped.Write(PayloadOf(2));
        Assert.That(store.Contains(2, HashOf(2)), Is.False);

        Write(store, 3, HashOf(3), PayloadOf(3));
        Write(store, 4, HashOf(4), PayloadOf(4));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read(store, 1, HashOf(1)), Is.EqualTo(PayloadOf(1)));
            Assert.That(Read(store, 3, HashOf(3)), Is.EqualTo(PayloadOf(3)));
            Assert.That(FileLength(0) - lengthBefore, Is.LessThan(3 * PayloadOf(2).Length));
        }
    }

    [Test]
    public void Writes_a_slot_only_when_flushed()
    {
        using FlatFileStore store = CreateStore();
        Write(store, 7, HashOf(7), PayloadOf(7));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SlotOnDisk(7), Is.EqualTo((0UL, default(ValueHash256))));
            Assert.That(Read(store, 7, HashOf(7)), Is.EqualTo(PayloadOf(7)));
            store.Flush();
            Assert.That(SlotOnDisk(7), Is.EqualTo((64UL + 8192 * 64, HashOf(7))));
            Assert.That(Read(store, 7, HashOf(7)), Is.EqualTo(PayloadOf(7)));
        }
    }

    [Test]
    public void Reads_a_file_written_with_both_codecs([Values] FlatFileCodec first)
    {
        FlatFileCodec second = first == FlatFileCodec.None ? FlatFileCodec.Lz4 : FlatFileCodec.None;
        using (FlatFileStore store = CreateStore(first)) Write(store, 1, HashOf(1), PayloadOf(1));

        using FlatFileStore reopened = CreateStore(second);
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
        FlatFileStore store = CreateStore();
        Write(store, 1, HashOf(1), PayloadOf(1));
        Write(store, 1, HashOf(1), PayloadOf(1));
        Write(store, 3, HashOf(3), PayloadOf(3));
        Write(store, BlocksPerFile, HashOf(BlocksPerFile), PayloadOf(BlocksPerFile));
        if (flushed) store.Flush();
        if (reopen)
        {
            store.Dispose();
            store = CreateStore();
        }

        store.Delete(1, TestItem.KeccakA);
        Assert.That(store.Contains(1, HashOf(1)), Is.True, "deleting another block at the same height");

        store.DeleteRange(0, 3, static () => { });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Contains(1, HashOf(1)), Is.False);
            Assert.That(store.Contains(3, HashOf(3)), Is.True);
            Assert.That(StoredFiles(), Has.Length.EqualTo(2));
        }

        if (byRange) store.DeleteRange(2, BlocksPerFile, static () => { });
        else store.Delete(3, HashOf(3));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.Contains(3, HashOf(3)), Is.False);
            Assert.That(store.Contains(BlocksPerFile, HashOf(BlocksPerFile)), Is.True);
            Assert.That(StoredFiles(), Is.EqualTo(new[] { "000001.flat" }));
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
        FlatFileStore store = CreateStore();
        Write(store, 1, HashOf(1), PayloadOf(1));
        store.Flush();

        UnixFileMode mode = File.GetUnixFileMode(_directory.Path);
        File.SetUnixFileMode(_directory.Path, mode & ~UnixFileMode.UserWrite);
        try
        {
            Assert.That(() => store.DeleteRange(0, BlocksPerFile, static () => { }), Throws.InstanceOf<UnauthorizedAccessException>());
        }
        finally
        {
            File.SetUnixFileMode(_directory.Path, mode);
        }

        Write(store, 2, HashOf(2), PayloadOf(2));
        Assert.That(Read(store, 2, HashOf(2)), Is.EqualTo(PayloadOf(2)));

        store.DeleteRange(0, BlocksPerFile, static () => { });
        Assert.That(StoredFiles(), Is.Empty);
        store.Dispose();
    }

    [Test]
    public void Starts_over_when_a_crash_left_a_file_without_a_magic_but_rejects_an_unknown_one([Values] bool unknownMagic, [Values(0, 100, 600_000)] int length)
    {
        byte[] content = new byte[length];
        if (unknownMagic) content.AsSpan().Fill(1);
        Directory.CreateDirectory(_directory.Path);
        File.WriteAllBytes(Path.Combine(_directory.Path, "000000.flat"), content);

        using FlatFileStore store = CreateStore();
        if (unknownMagic && length > 0)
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
        using FlatFileStore store = CreateStore();
        Task sameEra;
        using (IFlatFileWriter writer = store.BeginWrite(1))
        {
            sameEra = Task.Run(() => Write(store, 2, HashOf(2), PayloadOf(2)));
            Task otherFile = Task.Run(() => Write(store, BlocksPerFile, HashOf(BlocksPerFile), PayloadOf(BlocksPerFile)));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(otherFile.Wait(TimeSpan.FromSeconds(10)), Is.True);
                Assert.That(sameEra.Wait(TimeSpan.FromMilliseconds(100)), Is.False);
            }

            WriteInParts(writer, HashOf(1), PayloadOf(1));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sameEra.Wait(TimeSpan.FromSeconds(10)), Is.True);
            foreach (ulong blockNumber in new ulong[] { 1, 2, BlocksPerFile }) Assert.That(Read(store, blockNumber, HashOf(blockNumber)), Is.EqualTo(PayloadOf(blockNumber)));
        }
    }

    [Test]
    public void Reads_are_consistent_while_blobs_are_written_flushed_and_deleted([Values] FlatFileCodec codec, [Values(1, FlatFileStore.MaxOpenFiles)] int maxOpenFiles)
    {
        const int blockCount = 64;
        // Over four files, so that a limit of one file closes the handles that readers use.
        const ulong blockSpacing = BlocksPerFile / 16;
        using FlatFileStore store = new(_directory.Path, codec, maxOpenFiles, FileAccess.ReadWrite);
        using CancellationTokenSource finished = new();
        Task[] readers = Enumerable.Range(0, 4).Select(reader => Task.Run(() =>
        {
            while (!finished.IsCancellationRequested)
            {
                for (ulong blockNumber = 0; blockNumber < blockCount * blockSpacing; blockNumber += blockSpacing)
                {
                    byte[]? payload = Read(store, blockNumber, HashOf(blockNumber));
                    if (payload is not null && !payload.AsSpan().SequenceEqual(PayloadOf(blockNumber))) throw new InvalidDataException($"block {blockNumber}");
                }
            }
        })).ToArray();

        for (int round = 0; round < 20; round++)
        {
            for (ulong blockNumber = 0; blockNumber < blockCount * blockSpacing; blockNumber += blockSpacing) Write(store, blockNumber, HashOf(blockNumber), PayloadOf(blockNumber));
            store.Flush();
            store.DeleteRange(0, blockCount * blockSpacing, static () => { });
        }

        finished.Cancel();
        Assert.That(() => Task.WaitAll(readers), Throws.Nothing);
    }

    [Test]
    [Platform(Include = "Linux")]
    [SupportedOSPlatform("linux")]
    public void Keeps_at_most_the_limit_of_idle_files_open_and_reopens_a_closed_one_for_reads_writes_and_flushes([Values] FlatFileCodec codec)
    {
        const int maxOpenFiles = 2;
        const ulong fileCount = 6;
        using (FlatFileStore store = new(_directory.Path, codec, maxOpenFiles, FileAccess.ReadWrite))
        {
            for (ulong fileNumber = 0; fileNumber < fileCount; fileNumber++) Write(store, fileNumber * BlocksPerFile, HashOf(fileNumber * BlocksPerFile), PayloadOf(fileNumber * BlocksPerFile));
            Assert.That(OpenEraFiles(), Is.LessThanOrEqualTo(maxOpenFiles));

            // The blobs of the files closed before this flush are synced through a handle opened for it.
            store.Flush();
            for (ulong fileNumber = 0; fileNumber < fileCount; fileNumber++) Write(store, fileNumber * BlocksPerFile + 1, HashOf(fileNumber * BlocksPerFile + 1), PayloadOf(fileNumber * BlocksPerFile + 1));
            store.Flush();
            using (Assert.EnterMultipleScope())
            {
                for (ulong fileNumber = 0; fileNumber < fileCount; fileNumber++) Assert.That(Read(store, fileNumber * BlocksPerFile + 1, HashOf(fileNumber * BlocksPerFile + 1)), Is.EqualTo(PayloadOf(fileNumber * BlocksPerFile + 1)));
                Assert.That(OpenEraFiles(), Is.LessThanOrEqualTo(maxOpenFiles));
            }
        }

        using FlatFileStore reopened = new(_directory.Path, codec, maxOpenFiles, FileAccess.ReadWrite);
        using (Assert.EnterMultipleScope())
        {
            for (ulong blockNumber = 0; blockNumber < fileCount * BlocksPerFile; blockNumber += BlocksPerFile)
            {
                Assert.That(Read(reopened, blockNumber, HashOf(blockNumber)), Is.EqualTo(PayloadOf(blockNumber)));
                Assert.That(Read(reopened, blockNumber + 1, HashOf(blockNumber + 1)), Is.EqualTo(PayloadOf(blockNumber + 1)));
            }
        }
    }

    private FlatFileStore CreateStore(FlatFileCodec codec = FlatFileCodec.None) => new(_directory.Path, codec, FlatFileStore.MaxOpenFiles, FileAccess.ReadWrite);

    [SupportedOSPlatform("linux")]
    private int OpenEraFiles() => new DirectoryInfo("/proc/self/fd").EnumerateFileSystemInfos()
        .Count(descriptor => LinkTargetOf(descriptor)?.StartsWith(_directory.Path, StringComparison.Ordinal) == true);

    // A descriptor can close between the listing and the read of its target.
    private static string? LinkTargetOf(FileSystemInfo descriptor)
    {
        try
        {
            return descriptor.LinkTarget;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static ValueHash256 HashOf(ulong blockNumber)
    {
        Span<byte> buffer = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(buffer, blockNumber);
        return ValueKeccak.Compute(buffer);
    }

    // Over 64 KiB, so that a compressed one takes several chunks.
    private static byte[] PayloadOf(ulong blockNumber) => Enumerable.Repeat(HashOf(blockNumber).ToByteArray(), 2200).SelectMany(static hash => hash).ToArray();

    private static void Write(FlatFileStore store, ulong blockNumber, in ValueHash256 blockHash, byte[] payload)
    {
        using IFlatFileWriter writer = store.BeginWrite(blockNumber);
        WriteInParts(writer, blockHash, payload);
    }

    private static void WriteInParts(IFlatFileWriter writer, in ValueHash256 blockHash, byte[] payload)
    {
        writer.Write(payload.AsSpan(0, payload.Length / 3));
        writer.Write(payload.AsSpan(payload.Length / 3));
        writer.Commit(blockHash);
    }

    private static byte[]? Read(FlatFileStore store, ulong blockNumber, in ValueHash256 blockHash)
    {
        using IMemoryOwner<byte>? payload = store.Get(blockNumber, blockHash);
        return payload?.Memory.ToArray();
    }

    private string SlotLogPath => Path.Combine(_directory.Path, "000000.flat.log");

    private static string ReorgLogPath(string directory) => Path.Combine(directory, "reorg.log");

    private string[] StoredFiles() => Directory.GetFiles(_directory.Path, "*" + FlatFileStore.FileExtension).Select(Path.GetFileName).Order().ToArray()!;

    private long FileLength(int fileNumber) => new FileInfo(Path.Combine(_directory.Path, $"{fileNumber:D6}.flat")).Length;

    private (ulong Offset, ValueHash256 BlockHash) SlotOnDisk(int slot)
    {
        using FileStream file = new(Path.Combine(_directory.Path, "000000.flat"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = 64 + slot * 64;
        byte[] bytes = new byte[40];
        file.ReadExactly(bytes);
        return (BinaryPrimitives.ReadUInt64LittleEndian(bytes), new ValueHash256(bytes.AsSpan(8)));
    }
}
