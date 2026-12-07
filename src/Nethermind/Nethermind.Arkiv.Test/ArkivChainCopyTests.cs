// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// <see cref="ArkivChain"/>'s copies of the store and its swaps, on real Rabdi blocks: the copies served to peers and
/// the chain they must be on, the checkpoint copies kept for reorgs, and the restores and peer installs that swap a copy
/// in, with their journal and backup.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivChainCopyTests
{
    private static readonly byte[] InstallKey = [0x05, (byte)'S'];
    private static readonly byte[] RestoreJournalKey = [0x05, (byte)'R'];

    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-copy-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    [Test]
    public void A_served_copy_is_offered_only_while_its_block_is_on_the_followed_chain()
    {
        Hash256 tip = B(5).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree);
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy atFive = WaitForCopy(server, 5);
        for (int n = 6; n <= 10; n++) server.Execute(B(n), commit: true);
        tip = B(10).Hash!;
        ArkivStoreCopy atTen = WaitForCopy(server, 10);

        // The chain the node follows moves to a branch off block 7: the copy at 10 is on the abandoned branch.
        Block fork = RabdiFixture.Sibling(B(8));
        _tree[fork.Hash!] = fork;
        tip = fork.Hash!;
        (ArkivStoreCopy? forOld, ArkivStoreCopy? forNew) = (server.ServedCopy(3), server.ServedCopy(6));
        AwaitWorker(server);

        tip = B(10).Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forOld, Is.SameAs(atFive), "the copy before it is still on the chain");
            Assert.That(forNew, Is.Null, "no copy at 6 or later is on the chain");
            Assert.That(server.ServedCopy(6), Is.SameAs(atTen), "offered again once its branch is followed again");
        }
    }

    [TestCase(false, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(before the install)")]
    [TestCase(true, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(before its publication)")]
    public void An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(bool duringInstall)
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 tip = B(20).Hash!;
        MemDb db = new();
        string node = Path.Combine(_directory, "node");
        using ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip));
        chain.Execute(B(1), commit: true);
        Hash256 nativeTag = NativeTag(chain);
        ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
        if (!duringInstall) tip = sibling.Hash!;

        // During the install, a forkchoice change lands while the local trie is built, after the first check.
        Assert.That(() => chain.InstallStore(B(20).Header, _ =>
        {
            if (duringInstall) tip = sibling.Hash!;
            return Keccak.Compute("trie root");
        }), Throws.InvalidOperationException.With.Message.Contains("is no longer on the chain this node follows"));

        string store = Path.Combine(node, "store");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((1UL, B(1).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(nativeTag));
            Assert.That(chain.TrieRootOf(B(20).Hash), Is.Null);
            Assert.That(db[InstallKey], Is.Null);
            Assert.That(Directory.Exists(store + ".restore-backup") || Directory.Exists(store + ".restore-staging"), Is.False);
            Assert.That(Directory.Exists(chain.IncomingStoreDirectory), Is.EqualTo(!duringInstall), "refused before it was moved, or moved and removed with the rolled-back swap");
            Assert.That(chain.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot!));
        }
    }

    [Test]
    public void A_published_install_is_recorded_until_the_node_finishes_syncing_from_it()
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        MemDb db = new();
        string node = Path.Combine(_directory, "node");
        Hash256 trieRoot = Keccak.Compute("trie root");
        (ulong, Hash256, Hash256) installed = (20UL, B(20).Hash!, trieRoot);
        using (ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree)))
        {
            Assert.That(chain.PublishedInstall, Is.Null, "nothing installed");
            ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
            chain.InstallStore(B(20).Header, _ => trieRoot);
            Assert.That(chain.PublishedInstall, Is.EqualTo(installed));
        }

        // A restart before the node finished syncing from it: the record is read back with the head and the mapping.
        byte[] record = db[InstallKey]!;
        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree));
        Assert.That(reopened.PublishedInstall, Is.EqualTo(installed));
        reopened.FinishInstall(B(19).Hash!);
        Assert.That(reopened.PublishedInstall, Is.EqualTo(installed), "another block's finish changes nothing");
        reopened.FinishInstall(B(20).Hash!);
        Assert.That(reopened.PublishedInstall, Is.Null, "finished; as for a store an earlier version installed, which has no record");
        reopened.FinishInstall(B(20).Hash!);
        Assert.That(reopened.PublishedInstall, Is.Null, "a second finish is harmless");

        db[InstallKey] = record;
        reopened.Execute(B(21), commit: true);
        Assert.That(reopened.PublishedInstall, Is.Null, "the head has moved on");
    }

    [Test]
    public void A_restored_store_copy_drops_the_install_record()
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        MemDb db = new();
        using ArkivChain chain = RabdiFixture.OpenChain(Path.Combine(_directory, "node"), db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: 10);
        ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
        chain.InstallStore(B(20).Header, _ => Keccak.Compute("trie root"));
        for (int n = 21; n <= 40; n++) chain.Execute(B(n), commit: true);
        Assert.That(db[InstallKey], Is.Not.Null);

        Block fork = RabdiFixture.Sibling(B(35));
        _tree[fork.Hash!] = fork;
        chain.Execute(fork, commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Head, Is.EqualTo((35UL, fork.Hash!)), "restored from the copy at 30");
            Assert.That(db[InstallKey], Is.Null);
        }
    }

    [Test]
    public void A_leftover_restore_backup_refuses_a_restore_before_any_copy_is_staged()
    {
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(new MemDb(), probe);
        using (chain)
        {
            string backup = chain.StoreDirectory + ".restore-backup";
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(backup).FullName, "kept"), "operator");
            (int calls, Hash256 nativeTag) = (probe.Calls, NativeTag(chain));

            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.Contains("restore backup already exists"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(probe.Calls, Is.EqualTo(calls), "no copy was checked, staged or validated");
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), nativeTag)));
                Assert.That(File.ReadAllText(Path.Combine(backup, "kept")), Is.EqualTo("operator"));
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False);
            }
        }
    }

    [Test]
    public void A_restore_that_fails_while_staging_leaves_no_staging_and_a_peer_install_proceeds()
    {
        ArkivStoreCopy served = ServedCopyAt(20);
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(new MemDb(), probe);
        using (chain)
        {
            // Just before the copy starts, a directory takes the place of the store's data file: staging it fails.
            string staging = chain.StoreDirectory + ".restore-staging";
            probe.OnProbe = () => Directory.CreateDirectory(Path.Combine(staging, "mdbx.dat"));
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.Contains("while staging the checkpoint store"));
            probe.OnProbe = null;
            Assert.That(Directory.Exists(staging), Is.False);

            ArkivChain.CopyDirectory(served.Directory, chain.IncomingStoreDirectory);
            chain.InstallStore(B(20).Header, _ => Keccak.Compute("trie root"));
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((20UL, B(20).Hash!), B(20).Hash!)));
        }
    }

    [Test]
    public void A_restore_whose_journal_write_fails_is_undone_by_its_journal_and_can_be_retried()
    {
        WalFaultingDb db = new();
        SpaceProbe probe = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, probe);
        using (chain)
        {
            // The first WAL sync after the copy's space check is the journal's: written, but not known to be durable.
            probe.OnProbe = () => db.FailNextWal = true;
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected WAL failure"));
            probe.OnProbe = null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(db[RestoreJournalKey], Is.Null);
                Assert.That(Directory.Exists(chain.StoreDirectory + ".restore-staging"), Is.False);
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)));
            }
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!), "retried in the same process");
        }
    }

    [Test]
    public void A_copy_at_a_height_copied_on_another_branch_keeps_the_common_older_copy()
    {
        (ArkivChain chain, _) = ImportWithCopies(new MemDb());
        using (chain)
        {
            // A branch off block 99: restored from the copy at 50 and replayed, its block 100 is copied too.
            Block other100 = RabdiFixture.Sibling(B(100));
            _tree[other100.Hash!] = other100;
            chain.Execute(other100, commit: true);
            Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{50:D12}-{B(50).Hash}", $"{100:D12}-{other100.Hash}" }));

            // A branch off block 98 needs the copy at 50.
            Block other99 = RabdiFixture.Sibling(B(99));
            _tree[other99.Hash!] = other99;
            Hash256 root = chain.Execute(other99, commit: true).StateRoot;
            Assert.That((root, chain.Head), Is.EqualTo((B(99).StateRoot!, (99UL, other99.Hash!))));
        }
    }

    [Test]
    public void Of_two_older_copies_at_one_height_the_one_on_the_new_copys_branch_is_kept()
    {
        using ArkivChain chain = OpenNode(new MemDb());
        for (int n = 1; n <= 149; n++) chain.Execute(B(n), commit: true);
        // A copy at 100 of another branch, as earlier versions kept, whose name sorts after the copy of block 100.
        string other = Path.Combine(_directory, "store.checkpoints", $"{100:D12}-0x{new string('f', 2 * Hash256.Size)}");
        ArkivChain.CopyDirectory(CheckpointAt(100), other);

        chain.Execute(B(150), commit: true);
        Assert.That(CheckpointNames(), Is.EqualTo(new[] { $"{100:D12}-{B(100).Hash}", $"{150:D12}-{B(150).Hash}" }));
    }

    [Test]
    public void A_replayed_copy_replaces_an_unusable_one_and_a_start_removes_unfinished_copies()
    {
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db);
        // The copy at 100 holds block 50's store: the restore falls back to 50, and the replay copies block 100 again,
        // beside an operator's directory.
        string atHundred = CheckpointAt(100), atFifty = CheckpointAt(50), checkpoints = Path.GetDirectoryName(atHundred)!;
        Directory.Delete(atHundred, recursive: true);
        ArkivChain.CopyDirectory(atFifty, atHundred);
        Directory.CreateDirectory(Path.Combine(checkpoints, "notes"));
        using (chain) chain.Execute(fork, commit: true);

        // A copy at another height that a stopped process left unfinished.
        string unfinished = Path.Combine(checkpoints, $"{150:D12}-{B(150).Hash}.partial");
        Directory.CreateDirectory(unfinished);
        File.WriteAllBytes(Path.Combine(unfinished, "mdbx.dat"), new byte[1 << 20]);

        using ArkivChain reopened = OpenNode(db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.GetFileSystemEntries(checkpoints).Select(Path.GetFileName), Is.EquivalentTo(new[] { Path.GetFileName(atFifty), Path.GetFileName(atHundred), "notes" }));
            Assert.That((StoreTag(atFifty), StoreTag(atHundred)), Is.EqualTo((B(50).Hash, B(100).Hash)));
        }

        // Both copies restore: a branch off block 100, then one off block 98.
        Block again = RabdiFixture.Sibling(fork), other99 = RabdiFixture.Sibling(B(99));
        _tree[again.Hash!] = again;
        _tree[other99.Hash!] = other99;
        Hash256 restoredAtHundred = reopened.Execute(again, commit: true).StateRoot;
        Assert.That((restoredAtHundred, reopened.Execute(other99, commit: true).StateRoot), Is.EqualTo((B(101).StateRoot!, B(99).StateRoot!)));
    }

    [Test]
    public void After_a_block_that_changed_nothing_a_copy_is_served_under_the_block_its_files_hold()
    {
        Block empty = EmptyAfter(B(10));
        _tree[empty.Hash!] = empty;
        SpaceProbe probe = new();
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree, availableSpace: probe.Probe).FollowedBy(tree, _tree);
        for (int n = 1; n <= 10; n++) server.Execute(B(n), commit: true);
        server.Execute(empty, commit: true);

        // The store's files hold block 10: a request for 11 gets no copy, and none is made; one for 10 gets a copy at 10.
        Assert.That(server.ServedCopy(11), Is.Null);
        AwaitWorker(server);
        Assert.That(probe.Calls, Is.Zero);
        ArkivStoreCopy copy = WaitForCopy(server, 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((copy.Number, copy.Hash, server.Head.Hash), Is.EqualTo((10UL, B(10).Hash, empty.Hash)));
            Assert.That(copy.Files.Select(f => Path.GetFileName(f.Path)), Has.None.EqualTo("mdbx.lck").And.None.EqualTo(".lock"));
            Assert.That(StoreTag(copy.Directory), Is.EqualTo(B(10).Hash), "it reopens at its block");
        }
    }

    [Test]
    public void With_serving_off_a_start_removes_the_served_copies_and_nothing_else()
    {
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        MemDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using (ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, db, tree).FollowedBy(tree, _tree))
        {
            for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
            WaitForCopy(server, 5);
            for (int n = 6; n <= 10; n++) server.Execute(B(n), commit: true);
            WaitForCopy(server, 10);
        }
        string served = Path.Combine(_directory, "store.served");
        Directory.CreateDirectory(Path.Combine(served, $"{12:D12}-{B(12).Hash}.partial"));
        File.WriteAllText(Path.Combine(served, "notes"), "operator");
        Assert.That(Directory.GetFileSystemEntries(served), Has.Length.EqualTo(6), "two copies with their labels, an unfinished one and the notes");
        string[] checkpoints = CheckpointNames();

        config.ServeState = false;
        for (int start = 0; start < 2; start++)
        {
            using ArkivChain node = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, db, tree);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.GetFileSystemEntries(served).Select(Path.GetFileName), Is.EqualTo(new[] { "notes" }));
                Assert.That(CheckpointNames(), Is.EqualTo(checkpoints).And.Length.EqualTo(2));
                Assert.That((node.Head, NativeTag(node)), Is.EqualTo(((10UL, B(10).Hash!), B(10).Hash!)));
            }
        }
    }

    [TestCase(false, TestName = "A_swap_whose_archive_scan_fails_writes_none_of_its_publication(restore)")]
    [TestCase(true, TestName = "A_swap_whose_archive_scan_fails_writes_none_of_its_publication(install)")]
    public void A_swap_whose_archive_scan_fails_writes_none_of_its_publication(bool install)
    {
        // The swap goes back to the block before the first entity's: its publication removes that entity's history,
        // over a database whose batches write each change at once, and the scan of the archive fails just after it.
        int created = RabdiFixture.EntityBlockIndexes.First() + 1;
        ArkivStoreCopy? copy = install ? ServedCopyAt(created - 1) : null;
        ScanFaultingDb db = new();
        string node = Path.Combine(_directory, "node");
        ulong interval = install ? 0 : (ulong)(created - 2);
        Hash256 entity = null!;
        string[] managed;
        (Hash256 Tag, string Json) kept;
        using (ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: interval))
        {
            for (int n = 1; n <= created + 1; n++)
            {
                ArkivBlockResult result = chain.Execute(B(n), commit: true);
                if (n == created) entity = result.Entities[0].Key;
            }
            (managed, kept) = (Contents(db), (NativeTag(chain), chain.EntityAt(entity, (ulong)created).Entity!.Value.GetRawText()));

            db.FailScanAfterEntityIndex = entity;
            Block fork = RabdiFixture.Sibling(B(created - 1));
            _tree[fork.Hash!] = fork;
            if (install) ArkivChain.CopyDirectory(copy!.Directory, chain.IncomingStoreDirectory);
            Action swap = install
                ? () => chain.InstallStore(B(created - 1).Header, _ => Keccak.Compute("trie root"))
                : () => chain.Execute(fork, commit: true);
            Assert.That(() => swap(), Throws.TypeOf<IOException>().With.Message.EqualTo("injected scan failure"));
            AssertKept(chain, "in process");
        }
        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree), checkpointInterval: interval);
        AssertKept(reopened, "after a restart");
        reopened.Execute(B(created + 2), commit: true);
        Assert.That(reopened.EntityAt(entity, (ulong)created).Entity?.GetRawText(), Is.EqualTo(kept.Json), "after the next block");

        void AssertKept(ArkivChain chain, string when)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Contents(db), Is.EqualTo(managed), $"the entity row and index, the unknown-history marker and the head {when}");
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo((((ulong)created + 1, B(created + 1).Hash!), kept.Tag)), when);
                Assert.That(chain.EntityAt(entity, (ulong)created).Entity?.GetRawText(), Is.EqualTo(kept.Json), when);
            }
        }
    }

    /// <summary>
    /// Opens a node over <paramref name="db"/> with the store in <c>store</c>, copies every 50 blocks and
    /// <paramref name="probe"/> as its free-space probe.
    /// </summary>
    private ArkivChain OpenNode(IDb db, SpaceProbe? probe = null, ILogManager? logs = null) =>
        RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 50), new InitConfig { BaseDbPath = _directory }, db,
            RabdiFixture.BlockTreeOver(_tree), logs, (probe ?? new SpaceProbe()).Probe);

    /// <summary>Imports blocks 1-120 (copies at 50 and 100) and adds a sibling of 101, whose import restores the copy at 100.</summary>
    private (ArkivChain Chain, Block Fork) ImportWithCopies(IDb db, SpaceProbe? probe = null, ILogManager? logs = null)
    {
        ArkivChain chain = OpenNode(db, probe, logs);
        for (int n = 1; n <= 120; n++) chain.Execute(B(n), commit: true);
        Block fork = RabdiFixture.Sibling(B(101));
        _tree[fork.Hash!] = fork;
        return (chain, fork);
    }

    private string CheckpointAt(int number) => Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
        .Single(directory => Path.GetFileName(directory).StartsWith($"{number:D12}-", StringComparison.Ordinal));

    /// <summary>The names of the completed checkpoint copies, in order.</summary>
    private string[] CheckpointNames() => Directory.GetDirectories(Path.Combine(_directory, "store.checkpoints"))
        .Select(d => Path.GetFileName(d)).Where(name => !name.EndsWith(".partial", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The block the head commit of the store in <paramref name="directory"/> is tagged with.</summary>
    private static Hash256 StoreTag(string directory)
    {
        ulong handle = 0;
        try
        {
            handle = BinaryPrimitives.ReadUInt64LittleEndian(ArkivNative.Open(RabdiFixture.GenesisFile, directory));
            return new Hash256(ArkivNative.Head(handle).AsSpan(sizeof(ulong), Hash256.Size));
        }
        finally
        {
            if (handle != 0) ArkivNative.arkiv_close(handle);
        }
    }

    /// <summary>A child of <paramref name="parent"/> with no transactions, which changes no state.</summary>
    private static Block EmptyAfter(Block parent)
    {
        BlockHeader header = B((int)parent.Number + 1).Header.Clone();
        header.ParentHash = parent.Hash;
        header.StateRoot = parent.StateRoot;
        header.TxRoot = Keccak.EmptyTreeHash;
        header.ReceiptsRoot = Keccak.EmptyTreeHash;
        header.Bloom = Bloom.Empty;
        header.GasUsed = 0;
        header.Hash = header.CalculateHash();
        return new Block(header, [], [], []);
    }

    private static string[] Contents(IDb db) =>
        db.GetAll().Select(e => $"{Convert.ToHexString(e.Key)}={Convert.ToHexString(e.Value)}").Order(StringComparer.Ordinal).ToArray();

    /// <summary>The free-space probe a copy consults just before it starts: counts its calls and can run a step there.</summary>
    private sealed class SpaceProbe
    {
        private int _calls;
        public Action? OnProbe { get; set; }
        public int Calls => Volatile.Read(ref _calls);

        public long? Probe(string directory)
        {
            Interlocked.Increment(ref _calls);
            OnProbe?.Invoke();
            return long.MaxValue;
        }
    }

    /// <summary>
    /// A database whose batches write each change at once, as MemDb's do, that runs a step at each WAL sync, and whose
    /// next WAL sync fails when asked, after the writes before it have landed.
    /// </summary>
    private sealed class WalFaultingDb : MemDb
    {
        public bool FailNextWal { get; set; }
        public Action? OnWalSync { get; set; }

        public override void Flush(bool onlyWal = false)
        {
            if (!onlyWal) return;
            OnWalSync?.Invoke();
            if (!FailNextWal) return;
            FailNextWal = false;
            throw new IOException("injected WAL failure");
        }
    }

    /// <summary>
    /// A database whose batches write each change at once, as MemDb's do, and whose next scan can fail just after it
    /// returns one entity's history index.
    /// </summary>
    private sealed class ScanFaultingDb : MemDb, IDb
    {
        public Hash256? FailScanAfterEntityIndex { get; set; }

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            Hash256? entity = FailScanAfterEntityIndex;
            foreach (KeyValuePair<byte[], byte[]> entry in GetAll(ordered))
            {
                yield return entry;
                if (entity is not null && entry.Key.Length == 1 + Hash256.Size && entry.Key[0] == 0x03 && new Hash256(entry.Key.AsSpan(1)) == entity)
                {
                    FailScanAfterEntityIndex = null;
                    throw new IOException("injected scan failure");
                }
            }
        }
    }

    /// <summary>A copy of the store at block <paramref name="number"/>, served by a node that imported blocks 1 to it.</summary>
    private ArkivStoreCopy ServedCopyAt(int number)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain server = RabdiFixture.OpenChain(Path.Combine(_directory, "server"), new MemDb(), tree).FollowedBy(tree, _tree);
        for (int n = 1; n <= number; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, (ulong)number);
        Assert.That((copy.Number, copy.Hash), Is.EqualTo(((ulong)number, B(number).Hash)));
        return copy;
    }

    private static ArkivStoreCopy WaitForCopy(ArkivChain chain, ulong minNumber)
    {
        ArkivStoreCopy? copy = null;
        Assert.That(() => copy = chain.ServedCopy(minNumber), Is.Not.Null.After(60_000, 50));
        AwaitWorker(chain);
        return copy!;
    }

    /// <summary>Waits for the served-copy worker started last.</summary>
    private static void AwaitWorker(ArkivChain chain)
    {
        Task worker = (Task)typeof(ArkivChain).GetField("_copying", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(chain)!;
        Assert.That(worker.Wait(TimeSpan.FromMinutes(1)), Is.True, "the copy worker finished");
    }

    private static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));
}
