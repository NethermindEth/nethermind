// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Rpc;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.JsonRpc;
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
    private static readonly byte[] HistoryTrackingKey = [0x05, (byte)'T'];
    private static readonly byte[] InstalledStoreKey = [0x05, (byte)'C'];
    private static readonly byte[] HeadKey = [0x05, (byte)'H'];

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

    [Test]
    public void A_served_copy_made_before_a_newer_one_at_a_lower_block_is_still_offered()
    {
        Block lower = RabdiFixture.Sibling(B(7));
        _tree[lower.Hash!] = lower;
        Hash256 tip = B(10).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree);
        for (int n = 1; n <= 10; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy atTen = WaitForCopy(server, 10);
        for (int n = 11; n <= 12; n++) server.Execute(B(n), commit: true);

        // A copy queued at 12 waits for the execution lock while a reorg to a sibling of 7 lands: it is made at 7, after
        // the copy at 10.
        tip = lower.Hash!;
        lock (ExecutionLock(server))
        {
            Assert.That(server.ServedCopy(5), Is.Null, "the copy at 10 is off the followed chain");
            server.Execute(lower, commit: true);
        }
        AwaitWorker(server);
        ArkivStoreCopy? atSeven = server.ServedCopy(5);

        // The branch of 10 is followed again.
        tip = B(10).Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(atSeven?.Hash, Is.EqualTo(lower.Hash), "the newest copy, at 7");
            Assert.That(server.ServedCopy(10), Is.SameAs(atTen), "the copy before it, at the block asked for");
            Assert.That(server.ServedCopy(8), Is.SameAs(atTen), "and above the newest");
            Assert.That(server.ServedCopy(5), Is.SameAs(atTen), "the newest is off the followed chain again");
            Assert.That(Directory.Exists(atTen.Directory) && Directory.Exists(atSeven!.Directory), Is.True, "both kept");
        }
    }

    [Test]
    public void A_served_file_that_cannot_be_read_is_answered_with_no_data_and_a_warning()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        LevelLogger logger = new();
        using ArkivChain server = RabdiFixture.OpenChain(RabdiFixture.Config(_directory), new InitConfig { BaseDbPath = _directory }, new MemDb(), tree, logger.Manager).FollowedBy(tree, _tree);
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 5);
        int data = copy.Files.Select(file => file.Path).ToList().IndexOf("mdbx.dat");
        int other = data == 0 ? 1 : 0;

        // A directory in the data file's place: opening it is refused as opening an unreadable file is for a node that
        // does not run as root.
        string path = Path.Combine(copy.Directory, "mdbx.dat");
        File.Delete(path);
        Directory.CreateDirectory(path);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.ReadServedChunk(copy.Hash, data, 0, 16), Is.Null, "no data, as for a copy no longer served");
            Assert.That(logger.LevelsOf("cannot read mdbx.dat of the served store copy"), Is.EqualTo(new[] { "Warn" }));
            Assert.That(server.ReadServedChunk(copy.Hash, other, 0, 16), Is.Not.Null, "the other files are still read");
        }
    }

    private const string BeforeTheInstall = "before the install", WhileItsTrieIsBuilt = "while its trie is built",
        DuringItsPublicationScan = "during its publication scan";

    [TestCase(BeforeTheInstall, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(before the install)")]
    [TestCase(WhileItsTrieIsBuilt, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(while its trie is built)")]
    [TestCase(DuringItsPublicationScan, TestName = "An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(during its publication scan)")]
    public void An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(string when)
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 tip = B(20).Hash!;
        ScanFaultingDb db = new();
        string node = Path.Combine(_directory, "node");
        using ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip));
        chain.Execute(B(1), commit: true);
        Hash256 nativeTag = NativeTag(chain);
        ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
        if (when == BeforeTheInstall) tip = sibling.Hash!;

        // During the install, a forkchoice change lands while the local trie is built, after the first check, or as the
        // publication scans the managed database for the entity history it rewrites, after every other step.
        bool scanned = false;
        Assert.That(() => chain.InstallStore(B(20).Header, _ =>
        {
            if (when == WhileItsTrieIsBuilt) tip = sibling.Hash!;
            if (when == DuringItsPublicationScan)
            {
                db.OnScan = () =>
                {
                    (tip, scanned) = (sibling.Hash!, true);
                    db.OnScan = null;
                };
            }
            return Keccak.Compute("trie root");
        }), Throws.InvalidOperationException.With.Message.Contains("is no longer on the chain this node follows"));

        string store = Path.Combine(node, "store");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scanned, Is.EqualTo(when == DuringItsPublicationScan), "the change landed during the scan");
            Assert.That(chain.Head, Is.EqualTo((1UL, B(1).Hash!)));
            Assert.That(NativeTag(chain), Is.EqualTo(nativeTag));
            Assert.That(chain.TrieRootOf(B(20).Hash), Is.Null);
            Assert.That(db[InstallKey], Is.Null);
            Assert.That(Directory.Exists(store + ".restore-backup") || Directory.Exists(store + ".restore-staging"), Is.False);
            Assert.That(Directory.Exists(chain.IncomingStoreDirectory), Is.EqualTo(when == BeforeTheInstall), "refused before it was moved, or moved and removed with the rolled-back swap");
            Assert.That(chain.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot!));
        }
    }

    /// <summary>
    /// The earlier form of the case above, for callers that pass whether the change lands during the install, while
    /// its trie is built, rather than before it.
    /// </summary>
    public void An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(bool duringInstall) =>
        An_install_of_a_block_the_node_no_longer_follows_is_refused_and_the_store_kept(duringInstall ? WhileItsTrieIsBuilt : BeforeTheInstall);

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

    /// <summary>
    /// An install whose batch is written but whose sync of the write-ahead log then fails is kept, as the journal it
    /// wrote reads as published when the failure is recovered. An earlier mapping of its block, written and cached before
    /// the install (settled, no import of the block holding one staged), is no longer read live: the chain, its
    /// database, the install waiting to be finished and the native store all name the install, as a chain opened again
    /// over them does.
    /// </summary>
    [Test]
    public void An_install_whose_sync_fails_after_its_batch_leaves_no_older_mapping_of_its_block_read()
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        ArkivRootMapTests.RootWriteFailingDb db = new();
        string node = Path.Combine(_directory, "node");
        Hash256 hash = B(20).Hash!;
        Hash256 earlier = Keccak.Compute("an earlier mapping of the block"), installedRoot = Keccak.Compute("the install's root");
        // The managed database's key of the block's root mapping.
        byte[] rootKey = [0x02, .. hash.Bytes];
        Hash256? cachedBefore, live, written;
        (ulong, Hash256, Hash256)? published, installedStore;
        Hash256 nativeTag;
        using (ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree)))
        {
            chain.MapRoot(hash, earlier);
            cachedBefore = chain.TrieRootOf(hash);
            ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
            // Armed as the install passes its last check, so the sync that fails is its publication's.
            Assert.That(() => chain.InstallStore(B(20).Header, _ => installedRoot,
                    ensureWanted: () => db.InsideNextWalSync(static () => throw new IOException("injected failure of the publication's sync"))),
                Throws.TypeOf<IOException>().With.Message.Contains("injected failure"));
            live = chain.TrieRootOf(hash);
            written = db.Get(rootKey) is { } stored ? new Hash256(stored) : null;
            published = chain.PublishedInstall;
            installedStore = chain.InstalledPeerStore;
            nativeTag = NativeTag(chain);
        }

        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cachedBefore, Is.EqualTo(earlier), "the earlier mapping was read live");
            Assert.That(written, Is.EqualTo(installedRoot), "the batch was written");
            Assert.That(nativeTag, Is.EqualTo(hash), "the journal read as published: the new store kept");
            Assert.That(published, Is.EqualTo((20UL, hash, installedRoot)), "the install waits to be finished");
            Assert.That(installedStore, Is.EqualTo((20UL, hash, installedRoot)), "the open store is the install, with the root written for it");
            Assert.That(live, Is.EqualTo(written), "read live as written");
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(written));
        }
    }

    private const string ItsImportDiscarded = "its import then discarded", ItsImportAccepted = "its import then accepted",
        AcceptedWhileRecovered = "its import accepted while the failure is recovered",
        ReadsFailingUntilRecovered = "reads of its mapping failing until the failure is recovered, its import then discarded";

    /// <summary>
    /// An install whose batch is written but whose sync of the write-ahead log then fails, while an import of the same
    /// block holds it and has staged its own mapping without accepting it yet. The install is kept, as its journal reads
    /// as published, and its mapping, the one the database holds, is read live in place of the import's, as after an
    /// install that succeeded, while the cache keeps it (these lookups come right after it, with nothing evicted).
    /// That holds with the database failing reads of the mapping until the failure's recovery opens the store again:
    /// the failed step reads nothing back. Discarding the import leaves it read. Accepting the import afterwards writes
    /// the import's mapping over it, as any later writer of the block's mapping does; so does an acceptance that comes
    /// while the failure is recovered, which is then the mapping read.
    /// </summary>
    [TestCase(ItsImportDiscarded)]
    [TestCase(ItsImportAccepted)]
    [TestCase(AcceptedWhileRecovered)]
    [TestCase(ReadsFailingUntilRecovered)]
    public void An_install_whose_sync_fails_after_its_batch_is_read_over_an_import_of_its_block_not_accepted_yet(string then)
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        ArkivRootMapTests.RootWriteFailingDb db = new();
        string node = Path.Combine(_directory, "node");
        Hash256 hash = B(20).Hash!;
        Hash256 importedRoot = Keccak.Compute("the import's root"), installedRoot = Keccak.Compute("the install's root");
        // The managed database's key of the block's root mapping.
        byte[] rootKey = [0x02, .. hash.Bytes];
        HookLogger logger = new();
        bool recovering = false;
        Hash256? liveAfterFailure, writtenAfterFailure, live, written;
        (ulong, Hash256, Hash256)? published;
        Hash256 nativeTag;
        using (ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(node), new InitConfig { BaseDbPath = node }, db, RabdiFixture.BlockTreeOver(_tree), logger.Manager))
        {
            for (int n = 1; n < 20; n++) chain.Execute(B(n), commit: true);
            // Block processing's import of block 20: it holds the block and stages the block's mapping, not accepted yet.
            using ArkivImport import = chain.BeginImport(B(20), commit: true);
            import.MapRoot(hash, importedRoot);
            ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
            // The store is reopened as the failure is recovered; an acceptance of the import's mapping lands there, or the
            // reads of the mapping stop failing there.
            logger.OnInfo = text =>
            {
                if (!recovering || !text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
                if (then == AcceptedWhileRecovered) chain.AcceptRoot(hash, import);
                if (then == ReadsFailingUntilRecovered) db.InsideNextRootRead(static () => { });
            };
            // Armed as the install passes its last check, so the sync that fails is its publication's.
            Assert.That(() => chain.InstallStore(B(20).Header, _ => installedRoot,
                    ensureWanted: () => db.InsideNextWalSync(() =>
                    {
                        recovering = true;
                        if (then == ReadsFailingUntilRecovered) db.InsideNextRootRead(static () => throw new IOException("injected failure of a read"));
                        throw new IOException("injected failure of the publication's sync");
                    })),
                Throws.TypeOf<IOException>().With.Message.Contains("injected failure of the publication's sync"));
            liveAfterFailure = chain.TrieRootOf(hash);
            writtenAfterFailure = db.Get(rootKey) is { } storedAfterFailure ? new Hash256(storedAfterFailure) : null;
            published = chain.PublishedInstall;
            nativeTag = NativeTag(chain);

            if (then == ItsImportAccepted) import.Accept();
            else import.Dispose();
            live = chain.TrieRootOf(hash);
            written = db.Get(rootKey) is { } stored ? new Hash256(stored) : null;
        }

        Hash256 writtenLast = then is ItsImportDiscarded or ReadsFailingUntilRecovered ? installedRoot : importedRoot;
        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nativeTag, Is.EqualTo(hash), "the journal read as published: the new store kept");
            Assert.That(writtenAfterFailure, Is.EqualTo(then == AcceptedWhileRecovered ? importedRoot : installedRoot), "the mapping written last after the failure");
            Assert.That(liveAfterFailure, Is.EqualTo(writtenAfterFailure), "read live as written, not as the import staged it");
            Assert.That(published, then == AcceptedWhileRecovered ? Is.Null : Is.EqualTo((20UL, hash, installedRoot)), "the install waits to be finished while its mapping is the one written");
            Assert.That(written, Is.EqualTo(writtenLast));
            Assert.That(live, Is.EqualTo(writtenLast), "the import discarded or accepted: read live as written");
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(writtenLast));
        }
    }

    private const string ADifferentMappingCached = "a different mapping of its block cached",
        TheSameRootWrittenAndAnotherStaged = "the same root written for its block, not cached, and another staged",
        TheSameRootCachedAndAnotherStaged = "the same root cached for its block, and another staged";

    /// <summary>
    /// An install whose publication fails as it writes its block's mapping writes none and keeps the store it was to
    /// replace, and the block is looked up as before, whatever mapping of it the database already holds: a mapping cached
    /// before it stays read; with none cached, a mapping staged for the block (an import of it not accepted yet) is read
    /// before the written one, even when the written one is the root the install would have written, as after an install
    /// of the block finished by an earlier run of the node, retried here.
    /// </summary>
    [TestCase(ADifferentMappingCached)]
    [TestCase(TheSameRootWrittenAndAnotherStaged)]
    [TestCase(TheSameRootCachedAndAnotherStaged)]
    public void An_install_whose_publication_fails_writing_its_mapping_leaves_the_lookup_of_its_block_as_it_was(string before)
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        ArkivRootMapTests.RootWriteFailingDb db = new();
        string node = Path.Combine(_directory, "node");
        Hash256 hash = B(20).Hash!;
        Hash256 other = Keccak.Compute("another mapping of the block"), installedRoot = Keccak.Compute("the install's root");
        // The managed database's key of the block's root mapping.
        byte[] rootKey = [0x02, .. hash.Bytes];
        using (ArkivChain earlier = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree)))
        {
            // An earlier run of the node installed the store at the block and finished syncing from it.
            ArkivChain.CopyDirectory(copy.Directory, earlier.IncomingStoreDirectory);
            earlier.InstallStore(B(20).Header, _ => installedRoot);
            earlier.FinishInstall(hash);
        }

        // Opened again: nothing cached.
        using ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree));
        if (before == ADifferentMappingCached) chain.MapRoot(hash, other);
        else
        {
            if (before == TheSameRootCachedAndAnotherStaged) Assert.That(chain.TrieRootOf(hash), Is.EqualTo(installedRoot), "read and cached");
            chain.StageRoot(hash, other);
        }
        Hash256? readBefore = chain.TrieRootOf(hash), writtenBefore = db.Get(rootKey) is { } storedBefore ? new Hash256(storedBefore) : null;
        Hash256 tagBefore = NativeTag(chain);
        ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);

        // Armed as the install passes its last check, so the write that fails is its publication's.
        Assert.That(() => chain.InstallStore(B(20).Header, _ => installedRoot, ensureWanted: () => db.FailNextRootWrite = true),
            Throws.TypeOf<IOException>().With.Message.Contains("injected failure of a root mapping write"));

        Hash256? written = db.Get(rootKey) is { } stored ? new Hash256(stored) : null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(readBefore, Is.EqualTo(before == TheSameRootCachedAndAnotherStaged ? installedRoot : other), "read before");
            Assert.That(writtenBefore, Is.EqualTo(before == ADifferentMappingCached ? other : installedRoot), "written before");
            Assert.That(written, Is.EqualTo(writtenBefore), "no mapping written");
            Assert.That(NativeTag(chain), Is.EqualTo(tagBefore), "the store it was to replace kept");
            Assert.That(chain.TrieRootOf(hash), Is.EqualTo(readBefore), "looked up as before");
        }
    }

    private const string WhileAnAcceptanceWrites = "while an acceptance of its block writes its mapping",
        WhileTheInstallSyncs = "while the install makes its publication durable";

    /// <summary>
    /// An install and an acceptance of its block's mapping that overlap leave the mapping read live the one written,
    /// which a chain opened again reads too. An install that publishes while the acceptance is between writing its
    /// mapping and caching it writes after it; an acceptance that comes while the install makes its publication durable
    /// writes after the install, and the install, its root differing from the acceptance's, is then no longer recorded
    /// as published.
    /// </summary>
    [TestCase(WhileAnAcceptanceWrites)]
    [TestCase(WhileTheInstallSyncs)]
    public async Task An_install_and_an_acceptance_of_its_block_that_overlap_leave_the_mapping_read_as_written(string when)
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        ArkivRootMapTests.RootWriteFailingDb db = new();
        string node = Path.Combine(_directory, "node");
        Hash256 hash = B(20).Hash!;
        Hash256 acceptedRoot = Keccak.Compute("the acceptance's root"), installedRoot = Keccak.Compute("the install's root");
        // The managed database's key of the block's root mapping.
        byte[] rootKey = [0x02, .. hash.Bytes];
        object owner = new();
        bool accepted;
        Hash256? live, written;
        (ulong, Hash256, Hash256)? published;
        using (ArkivChain chain = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree)))
        {
            ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
            chain.StageRoot(hash, acceptedRoot, owner);
            using ManualResetEventSlim paused = new(), resume = new(), publishing = new();
            void Pause()
            {
                paused.Set();
                resume.Wait(TimeSpan.FromSeconds(30));
            }

            Task<bool> acceptance;
            Task install;
            if (when == WhileAnAcceptanceWrites)
            {
                db.InsideNextRootWrite(Pause);
                acceptance = Task.Run(() => chain.AcceptRoot(hash, owner));
                Assert.That(paused.Wait(TimeSpan.FromSeconds(30)), Is.True, "the acceptance wrote its mapping");
                install = Task.Run(() => chain.InstallStore(B(20).Header, _ => installedRoot, ensureWanted: publishing.Set));
                Assert.That(publishing.Wait(TimeSpan.FromSeconds(60)), Is.True, "the install passed its last check");
            }
            else
            {
                // Armed as the install passes its last check, so the sync it stops in is its publication's.
                install = Task.Run(() => chain.InstallStore(B(20).Header, _ => installedRoot, ensureWanted: () => db.InsideNextWalSync(Pause)));
                Assert.That(paused.Wait(TimeSpan.FromSeconds(60)), Is.True, "the install wrote its publication");
                acceptance = Task.Run(() => chain.AcceptRoot(hash, owner));
            }

            // Time for the call that came second to finish, unless it waits for the first.
            await Task.WhenAny(when == WhileAnAcceptanceWrites ? install : acceptance, Task.Delay(TimeSpan.FromSeconds(1)));
            resume.Set();
            accepted = await acceptance;
            await install;
            live = chain.TrieRootOf(hash);
            written = db.Get(rootKey) is { } stored ? new Hash256(stored) : null;
            published = chain.PublishedInstall;
        }

        using ArkivChain reopened = RabdiFixture.OpenChain(node, db, RabdiFixture.BlockTreeOver(_tree));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(accepted, Is.True, "the acceptance");
            Assert.That(written, Is.EqualTo(when == WhileAnAcceptanceWrites ? installedRoot : acceptedRoot), "the call that came second wrote last");
            Assert.That(live, Is.EqualTo(written), "read live as written");
            Assert.That(reopened.TrieRootOf(hash), Is.EqualTo(written));
            Assert.That(published, when == WhileAnAcceptanceWrites ? Is.EqualTo((20UL, hash, installedRoot)) : Is.Null,
                "recorded as published while its mapping is the one written");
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

    private const string ItsReopen = "its reopen", ItsRecovery = "its recovery";

    [TestCase(ItsReopen, TestName = "A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import(its reopen)")]
    [TestCase(ItsRecovery, TestName = "A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import(its recovery)")]
    public void A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import(string failing)
    {
        HookLogger logger = new();
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager);
        string staging = chain.StoreDirectory + ".restore-staging";
        bool faulty = true;
        // The restored store fails to open as the swap reopens it, and the rollback fails too: in its own reopen, or in
        // its recovery, which a directory left at the staging's name refuses.
        logger.OnInfo = text =>
        {
            if (!faulty || !text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            if (failing == ItsRecovery) Directory.CreateDirectory(staging);
            throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            string cause = failing == ItsReopen ? "injected open failure" : "has both an installed candidate and a staging directory";
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back").And.Message.Contains(cause),
                "tried again while the fault lasts, with an error that names the failed rollback");

            // Once the fault has cleared, the next import puts the old store back, reopens it, and restores the copy again.
            faulty = false;
            if (failing == ItsRecovery) Directory.Delete(staging, recursive: true);
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
                Assert.That(db[RestoreJournalKey], Is.Null);
                Assert.That(Directory.Exists(staging) || Directory.Exists(chain.StoreDirectory + ".restore-backup"), Is.False);
            }
        }
    }

    private const string ARead = "a read", AnRpc = "an RPC", ACall = "a call", TheServingWorker = "the serving worker",
        AnAcceptance = "a block's acceptance", ABuildsPreparation = "a build's preparation", APurgeKeyQuery = "a purge-key query",
        ABuild = "a build", ABuildSession = "a build session", AnInstall = "an install", ARegisteredRead = "a registered read";

    /// <summary>
    /// A rollback that failed after a failed swap leaves the store closed, and each operation that needs the native store,
    /// not only an import, tries it again first: once the fault has cleared, the first of them reopens the store and goes
    /// on over it. A call and an install then refuse their own inputs (an incomplete call, no downloaded copy of the
    /// block), past the reopen.
    /// </summary>
    [TestCase(ARead)]
    [TestCase(AnRpc)]
    [TestCase(ACall)]
    [TestCase(TheServingWorker)]
    [TestCase(AnAcceptance)]
    [TestCase(ABuildsPreparation)]
    [TestCase(APurgeKeyQuery)]
    [TestCase(ABuild)]
    [TestCase(ABuildSession)]
    [TestCase(AnInstall)]
    public void A_rollback_that_fails_after_a_failed_swap_is_tried_again_by_the_first_operation_that_needs_the_store(string first)
    {
        HookLogger logger = new();
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager);
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            logger.OnInfo = null;

            switch (first)
            {
                case ARead: _ = chain.Account(Address.Zero); break;
                case AnRpc: _ = chain.Rpc("arkiv_getEntityCount", "[]"); break;
                case ACall:
                    Assert.That(() => chain.Call(B(120).Header, new { }), Throws.Exception.With.Message.Contains("missing field"));
                    break;
                case TheServingWorker:
                    _ = chain.ServedCopy(120);
                    AwaitWorker(chain);
                    break;
                case AnAcceptance: chain.AcceptImport(B(121)); break;
                case ABuildsPreparation: chain.PrepareBuild(B(121).Header); break;
                case APurgeKeyQuery: _ = chain.PurgeKeys(121); break;
                case ABuild: chain.BeginBuild(B(121).Header).Dispose(); break;
                case ABuildSession: chain.OpenBuildSession(B(121).Header).Dispose(); break;
                case AnInstall:
                    Assert.That(() => chain.InstallStore(B(120).Header, _ => Keccak.Zero), Throws.Exception.With.Message.Contains("state-sync store's head is block"));
                    break;
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Not.Zero, "reopened by the operation");
                Assert.That(chain.Head.Number, Is.EqualTo(first == AnAcceptance ? 121UL : 120UL));
                Assert.That(db[RestoreJournalKey], Is.Null);
            }
        }
    }

    private const string ClosedSinceAFailedSwap = "Arkiv: the store has been closed since a failed swap could not be rolled back";

    private const string Paused = "reads for requests and the serving worker can try it again on their next use once 5 s have passed since that try";

    /// <summary>The reads for requests that need the native store (<see cref="ClosedBySwap.Read"/>).</summary>
    private static readonly string[] ReadsForRequests = [ARead, AnRpc, ARegisteredRead];

    /// <summary>
    /// A rollback that failed after a failed swap, and keeps failing, tried again by reads for requests: the first read
    /// tries at once; a read within <see cref="ArkivChain.RollbackRetryInterval"/> of a failed try does not try, and
    /// throws that try's failure again, saying when reads can try again; once the interval has passed, the next read
    /// tries once. An import tries even within the interval, and its failed try does not hold the reads back. A fault
    /// that has cleared within the interval is found by the first read after it, which reopens the store.
    /// </summary>
    [Test]
    public void A_rollback_retried_by_reads_is_tried_at_most_once_per_interval([ValueSource(nameof(ReadsForRequests))] string read)
    {
        MemDb db = new();
        using ClosedBySwap closed = CloseBySwap(db);
        ArkivChain chain = closed.Chain;
        TimeSpan almost = ArkivChain.RollbackRetryInterval - TimeSpan.FromMilliseconds(1);

        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "the first read tries at once");

        closed.Clock.Advance(almost);
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "a read within the interval does not try");

        Assert.That(() => chain.Execute(closed.Fork, commit: true), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(2), "an import within the interval tries");

        // The interval runs from the read's try: the import's failed try just before does not hold the next read back.
        closed.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>()
            .With.Message.StartsWith(ClosedSinceAFailedSwap).And.Message.Contains("injected open failure").And.Message.Not.Contains(Paused));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(3), "one try once the interval has passed");

        // The fault clears within the interval: the store stays closed until the first read after it.
        closed.Fault = null;
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That((chain.Handle, closed.Opens), Is.EqualTo((0UL, 3)), "still closed within the interval");
        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        closed.Read(read);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(closed.Opens, Is.EqualTo(4), "reopened by one try");
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the first read after the interval");
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), B(120).Hash!)));
            Assert.That(db[RestoreJournalKey], Is.Null);
        }
    }

    /// <summary>
    /// Reads for requests and the serving worker share the pause: once the worker alone has failed its try, a read
    /// within <see cref="ArkivChain.RollbackRetryInterval"/> does not try, although the fault has cleared, and throws
    /// the worker's failure, under the swap's; the first read after the interval reopens the store.
    /// </summary>
    [Test]
    public void A_read_within_the_interval_after_the_serving_workers_failed_try_throws_its_failure([ValueSource(nameof(ReadsForRequests))] string read)
    {
        using ClosedBySwap closed = CloseBySwap(new MemDb());
        closed.Fault = "the serving worker's open failure";
        _ = closed.Chain.ServedCopy(120);
        AwaitWorker(closed.Chain);
        Assert.That(closed.Opens, Is.EqualTo(1), "the serving worker tries");

        closed.Fault = null;
        IOException? paused = Assert.Throws<IOException>(() => closed.Read(read));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paused?.Message, Does.StartWith($"{ClosedSinceAFailedSwap} (injected open failure)").And.Contains(Paused));
            Assert.That(paused?.InnerException, Is.TypeOf<IOException>().With.Message.EqualTo("the serving worker's open failure"));
            Assert.That((closed.Chain.Handle, closed.Opens), Is.EqualTo((0UL, 1)), "no try within the interval");
        }

        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        closed.Read(read);
        Assert.That((closed.Chain.Handle != 0, closed.Opens), Is.EqualTo((true, 2)), "reopened by the first read after the interval");
    }

    /// <summary>
    /// The pause between tries is elapsed time, not the wall clock's: a wall clock stepped a day ahead, with no time
    /// elapsed, keeps a read within <see cref="ArkivChain.RollbackRetryInterval"/> from trying, and one stepped back a
    /// day keeps no read from trying once the interval has elapsed.
    /// </summary>
    [Test]
    public void A_rollback_retried_by_reads_is_paced_by_elapsed_time_not_by_the_wall_clock([ValueSource(nameof(ReadsForRequests))] string read)
    {
        using ClosedBySwap closed = CloseBySwap(new MemDb());
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "the first read tries at once");

        closed.Clock.StepWall(TimeSpan.FromDays(1));
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(1), "a wall clock a day ahead does not end the pause");

        closed.Clock.StepWall(-TimeSpan.FromDays(2));
        closed.Clock.Advance(ArkivChain.RollbackRetryInterval);
        Assert.That(() => closed.Read(read), Throws.TypeOf<IOException>().With.Message.Not.Contains(Paused));
        Assert.That(closed.Opens, Is.EqualTo(2), "a wall clock a day behind does not hold a read back once the interval has elapsed");
    }

    /// <summary>
    /// A node whose store a failed swap left closed, from <see cref="CloseBySwap"/>: it follows a block tree whose head
    /// is block 120, on <see cref="Clock"/>. Each open of the store after the swap's is counted in <see cref="Opens"/>,
    /// and fails with <see cref="Fault"/> while that is set.
    /// </summary>
    private sealed class ClosedBySwap(ArkivChain chain, Block fork, ArkivRpcModule module, ManualClock clock) : IDisposable
    {
        public ArkivChain Chain => chain;
        public Block Fork => fork;
        public ManualClock Clock => clock;
        public string? Fault { get; set; } = "injected open failure";
        public int Opens { get; set; }

        /// <summary>
        /// A read for a request that needs the native store: an account read (<see cref="ARead"/>), a direct RPC
        /// (<see cref="AnRpc"/>), or a registered module's read (<see cref="ARegisteredRead"/>), which must answer.
        /// </summary>
        public void Read(string read)
        {
            switch (read)
            {
                case ARead: _ = chain.Account(Address.Zero); break;
                case AnRpc: _ = chain.Rpc("arkiv_getEntityCount", "[]"); break;
                case ARegisteredRead:
                    Assert.That(module.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(ResultType.Success));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(read), read, null);
            }
        }

        public void Dispose() => chain.Dispose();
    }

    /// <summary>
    /// Imports blocks 1-120 over <paramref name="db"/> on a test clock, then the fork that restores the copy at 100:
    /// the restored store fails to open as the swap reopens it, and the rollback's reopen fails too, so the store stays
    /// closed.
    /// </summary>
    private ClosedBySwap CloseBySwap(MemDb db)
    {
        HookLogger logger = new();
        ManualClock clock = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(120));
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager, tree: tree, clock: clock);
        ClosedBySwap closed = new(chain, fork, new ArkivRpcModule(chain, tree), clock);
        logger.OnInfo = text =>
        {
            if (!text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            closed.Opens++;
            if (closed.Fault is { } fault) throw new IOException(fault);
        };
        try
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
        }
        catch
        {
            chain.Dispose();
            throw;
        }
        closed.Opens = 0;
        return closed;
    }

    /// <summary>
    /// A rollback that failed after a failed swap, tried again by a read or an RPC once the store's files are missing (a
    /// detached volume, say) while the arkiv database records the node's progress, is refused as a start is: no genesis
    /// store is made over the progress. The store stays closed, the arkiv database (its head, its entity history) is left
    /// as it was, and the error names the refusal. Once the files are back, the next use after the pause between tries
    /// (<see cref="ArkivChain.RollbackRetryInterval"/>) reopens the store at the head the node had.
    /// </summary>
    [TestCase(ARead)]
    [TestCase(AnRpc)]
    public void A_rollback_tried_again_over_a_missing_store_is_refused_as_a_start_is(string first)
    {
        HookLogger logger = new();
        MemDb db = new();
        ManualClock clock = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager, clock: clock);
        string detached = chain.StoreDirectory + ".detached";
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            logger.OnInfo = null;
            Assert.That(chain.Handle, Is.Zero, "the store is closed");
            Directory.Move(chain.StoreDirectory, detached);
            string[] before = Contents(db);
            void Use()
            {
                if (first == ARead) _ = chain.Account(Address.Zero);
                else _ = chain.Rpc("arkiv_getEntityCount", "[]");
            }

            Assert.That(() => Use(), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
                .And.Message.Contains("refusing to create a new genesis store"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Zero, "still closed");
                Assert.That(Directory.Exists(chain.StoreDirectory), Is.False, "no store made");
                Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)), "the head kept");
                Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            }

            // Once the files are back, the next use after the pause between tries reopens the store at the head the node had.
            Directory.Move(detached, chain.StoreDirectory);
            clock.Advance(ArkivChain.RollbackRetryInterval);
            Use();
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), B(120).Hash!)));
        }
    }

    /// <summary>
    /// A registered read over a database kept before the history-tracking stamp existed, while a rollback that failed
    /// after a failed swap leaves the store closed and its files are missing (a detached volume, say), with no restore's
    /// journal left. A read that needs the native store (a count, an existence read at the recorded head itself) tries
    /// the store's reopen again, or within the pause after a failed try throws its failure, before the one-time rebuild
    /// of the entity history, so its refusal runs no rebuild and leaves every row of the arkiv database as it was, with
    /// no stamp. A past entity, read from the arkiv database alone, is still answered while the store is closed, after
    /// the rebuild. Once the files are back, the next read that needs the store after the pause between tries
    /// (<see cref="ArkivChain.RollbackRetryInterval"/>) reopens it at the head the node had.
    /// </summary>
    [Test]
    public void A_registered_read_refused_by_the_reopen_after_a_failed_swap_writes_nothing_over_an_older_database()
    {
        HookLogger logger = new();
        MemDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(120));
        using (ArkivChain seed = OpenNode(db, tree: tree))
        {
            for (int n = 1; n <= 120; n++) seed.Execute(B(n), commit: true);
        }
        // As an earlier version left the database: no history-tracking stamp, so the next start arms the rebuild.
        db[HistoryTrackingKey] = null;

        ManualClock clock = new();
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree, clock: clock);
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(101));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        string detached = chain.StoreDirectory + ".detached";
        Directory.Move(chain.StoreDirectory, detached);
        string[] before = Contents(db);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
                .And.Message.Contains("refusing to create a new genesis store"));
            // An existence read at the recorded head itself needs the store too, as one that names no block does.
            Assert.That(() => rpc.arkiv_debugEntityExists(Keccak.Zero, "120"), Throws.TypeOf<IOException>()
                .With.Message.Contains("refusing to create a new genesis store"));
            Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            Assert.That(db[HistoryTrackingKey], Is.Null, "no stamp");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(chain.Head, Is.EqualTo((120UL, B(120).Hash!)), "the head kept");
        }

        // The fixture's first entity comes after block 120, so the past read finds none, from the arkiv database alone.
        ResultWrapper<JsonElement?> past = rpc.arkiv_debugEntityExists(Keccak.Zero, "60");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(past.Data?.GetBoolean(), Is.False);
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }), "the rebuild certified the archive");
            Assert.That(chain.Handle, Is.Zero, "still closed");
        }

        Directory.Move(detached, chain.StoreDirectory);
        clock.Advance(ArkivChain.RollbackRetryInterval);
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(count.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((120UL, B(120).Hash!), B(120).Hash!)));
        }
    }

    /// <summary>
    /// A registered read that reopens the store after a failed swap is admitted again over the head the reopen's
    /// recovery leaves: a genesis store found in the store directory takes the recorded head back to genesis, so the
    /// read is refused as one whose head is not the canonical tip, not answered at genesis.
    /// </summary>
    [Test]
    public void A_registered_read_that_reopens_the_store_after_a_failed_swap_is_admitted_over_the_head_the_reopen_leaves()
    {
        HookLogger logger = new();
        MemDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(120));
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager, tree: tree);
        ArkivRpcModule rpc = new(chain, tree);
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
            logger.OnInfo = null;
            // A genesis store takes the store's place.
            string other = Path.Combine(_directory, "other");
            using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
            Directory.Delete(chain.StoreDirectory, recursive: true);
            Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);

            ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Not.Zero, "reopened by the read");
                Assert.That(chain.Head.Number, Is.Zero, "the head the reopen left");
                Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused, not answered at genesis");
                Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
            }
        }
    }

    /// <summary>
    /// A reopen after a failed swap that finds a genesis store in the store directory (a new volume, say) and then fails
    /// to read the last install's record. The check comes before the rewind to genesis, so the head, the entity history
    /// and every other row of the arkiv database are left as they were, with the store closed and the retry kept. Once
    /// the read works again, the next read after the pause between tries (<see cref="ArkivChain.RollbackRetryInterval"/>)
    /// reopens the genesis store as a start would open it: the head goes back to genesis, and the read is refused as one
    /// whose head is not the canonical tip.
    /// </summary>
    [Test]
    public void A_reopen_that_fails_after_finding_a_genesis_store_leaves_the_head_and_the_history_as_they_were()
    {
        HookLogger logger = new();
        InstallRecordFailingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(560));
        ManualClock clock = new();
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree, clock: clock);
        for (int n = 1; n <= 560; n++) chain.Execute(B(n), commit: true);
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(551));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        // A genesis store takes the store's place, and the read of the last install's record fails.
        string other = Path.Combine(_directory, "other");
        using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
        Directory.Move(chain.StoreDirectory, chain.StoreDirectory + ".kept");
        Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);
        string[] before = Contents(db);
        db.FailsInstallRecord = true;

        Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
            .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
            .And.Message.Contains("injected install record failure"));
        db.FailsInstallRecord = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.GreaterThan(0), "entity snapshots to keep");
            Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            Assert.That(chain.Head, Is.EqualTo((560UL, B(560).Hash!)), "the head kept");
            Assert.That(chain.Handle, Is.Zero, "still closed");
        }

        clock.Advance(ArkivChain.RollbackRetryInterval);
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the read");
            Assert.That(chain.Head.Number, Is.Zero, "the head the reopen left");
            Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused, not answered at genesis");
            Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
        }
    }

    /// <summary>
    /// A registered read over a healthy store is admitted once: a canonical tip that moves on while the read runs (a
    /// forkchoice update between two looks at it) does not refuse the read already admitted.
    /// </summary>
    [Test]
    public void A_registered_read_over_a_healthy_store_is_admitted_once()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(3));
        using ArkivChain chain = OpenNode(new MemDb(), tree: tree);
        for (int n = 1; n <= 3; n++) chain.Execute(B(n), commit: true);
        ArkivRpcModule rpc = new(chain, tree);
        // The recorded head is the tip at the first look, and the next block is from then on.
        int looks = 0;
        tree.Head.Returns(_ => looks++ == 0 ? B(3) : B(4));

        Assert.That(rpc.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    /// <summary>
    /// A reopen after a failed swap that finds a genesis store in the store directory (a new volume, say) and fails
    /// during its rewind to genesis: in the scan of the entity history, in the read of the history-tracking stamp, or
    /// in a write to a batch that, as the production database's does, applies its writes only when it is disposed. The
    /// rewind reads everything first and writes the head, the history's removal and the stamp in one batch, so the head,
    /// the entity history and every other row are left as they were, and a past entity is answered as before, from the
    /// arkiv database alone. Once the fault clears, the next read that needs the store after the pause between tries
    /// (<see cref="ArkivChain.RollbackRetryInterval"/>) reopens it and completes the rewind, and is refused as one whose
    /// head is not the canonical tip.
    /// </summary>
    [TestCase("its history scan")]
    [TestCase("its stamp's read")]
    [TestCase("its batch")]
    public void A_reopen_whose_rewind_to_genesis_fails_writes_none_of_it(string fault)
    {
        HookLogger logger = new();
        RewindFaultingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(560));
        ManualClock clock = new();
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree, clock: clock);
        for (int n = 1; n <= 560; n++) chain.Execute(B(n), commit: true);
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(551));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        // A genesis store takes the store's place.
        string other = Path.Combine(_directory, "other");
        using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
        Directory.Move(chain.StoreDirectory, chain.StoreDirectory + ".kept");
        Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);
        // An entity the archive holds at a past block, which the rewind would remove.
        KeyValuePair<byte[], byte[]> index = db.GetAll().First(row => row.Key.Length == 1 + Hash256.Size && row.Key[0] == 0x03
            && BinaryPrimitives.ReadUInt64BigEndian(row.Value) < 560
            && chain.EntityAt(new Hash256(row.Key.AsSpan(1)), BinaryPrimitives.ReadUInt64BigEndian(row.Value)).Entity is not null);
        Hash256 entity = new(index.Key.AsSpan(1));
        string past = BinaryPrimitives.ReadUInt64BigEndian(index.Value).ToString();
        Assert.That(rpc.arkiv_debugEntityExists(entity, past).Data?.GetBoolean(), Is.True);
        string[] before = Contents(db);

        string failure;
        switch (fault)
        {
            case "its history scan": (db.FailScanAfter, failure) = (index.Key, "injected scan failure"); break;
            case "its stamp's read": (db.FailsStampRead, failure) = (true, "injected stamp read failure"); break;
            default: (db.FailsHeadWrite, failure) = (true, "injected head write failure"); break;
        }
        Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
            .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
            .And.Message.Contains(failure));
        (db.FailScanAfter, db.FailsStampRead, db.FailsHeadWrite) = (null, false, false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before.Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.GreaterThan(0), "entity snapshots to keep");
            Assert.That(Contents(db), Is.EqualTo(before), "the arkiv database left as it was");
            Assert.That(chain.Head, Is.EqualTo((560UL, B(560).Hash!)), "the head kept");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(rpc.arkiv_debugEntityExists(entity, past).Data?.GetBoolean(), Is.True, "the past entity answered as before");
        }

        clock.Advance(ArkivChain.RollbackRetryInterval);
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.Handle, Is.Not.Zero, "reopened by the read");
            Assert.That(chain.Head.Number, Is.Zero, "the rewind completed");
            Assert.That(Contents(db).Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.Zero, "the history above genesis removed");
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }));
            Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused, not answered at genesis");
            Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
        }
    }

    /// <summary>
    /// A reopen after a failed swap that finds a genesis store in the store directory, over an arkiv database whose
    /// history-tracking stamp is missing (as an earlier version leaves it), and fails after its rewind, at the open's
    /// next read of the stamp. The rewind writes the stamp in its own batch, so the head at genesis, the entity history
    /// removed above it and the stamp are all written, as a completed open leaves them, and the next read is refused as
    /// one whose head is not the canonical tip.
    /// </summary>
    [Test]
    public void A_reopen_that_fails_after_its_rewind_to_genesis_keeps_the_rewind_with_its_stamp()
    {
        HookLogger logger = new();
        RewindFaultingDb db = new();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(B(560));
        using ArkivChain chain = OpenNode(db, logs: logger.Manager, tree: tree);
        for (int n = 1; n <= 560; n++) chain.Execute(B(n), commit: true);
        ArkivRpcModule rpc = new(chain, tree);
        Block fork = RabdiFixture.Sibling(B(551));
        _tree[fork.Hash!] = fork;
        // The restored store fails to open as the swap reopens it, and the rollback's reopen fails too.
        logger.OnInfo = text =>
        {
            if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) throw new IOException("injected open failure");
        };
        Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected open failure"));
        logger.OnInfo = null;
        // A genesis store takes the store's place, and the stamp is missing.
        string other = Path.Combine(_directory, "other");
        using (RabdiFixture.OpenChain(other, new MemDb(), RabdiFixture.BlockTreeOver(_tree))) { }
        Directory.Move(chain.StoreDirectory, chain.StoreDirectory + ".kept");
        Directory.Move(Path.Combine(other, "store"), chain.StoreDirectory);
        db[HistoryTrackingKey] = null;
        int snapshots = Contents(db).Count(row => row.StartsWith("04", StringComparison.Ordinal));

        // The rewind reads the stamp once; the open's next read of it fails.
        db.StampReadsBeforeFailure = 1;
        Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>()
            .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
            .And.Message.Contains("injected stamp read failure"));
        db.StampReadsBeforeFailure = null;
        ResultWrapper<JsonElement?> count = rpc.arkiv_getEntityCount();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots, Is.GreaterThan(0), "entity snapshots to remove");
            Assert.That(chain.Head.Number, Is.Zero, "the rewind written");
            Assert.That(Contents(db).Count(row => row.StartsWith("04", StringComparison.Ordinal)), Is.Zero, "the history above genesis removed");
            Assert.That(db[HistoryTrackingKey], Is.EqualTo(new byte[] { 1 }), "the stamp written with the rewind");
            Assert.That(chain.Handle, Is.Zero, "still closed");
            Assert.That(count.ErrorCode, Is.EqualTo(-32006), "refused at its admission");
            Assert.That(count.Data?.GetProperty("latest").GetUInt64(), Is.Zero);
        }
    }

    /// <summary>
    /// A restore whose last step fails after its publication, with its journal already cleared and the store's files
    /// missing by then (a detached volume, say): the reopen after the failure checks the store directory as a start
    /// does, and refuses to make a genesis store over the progress the arkiv database records. The store stays closed
    /// with the restored head kept, and the next operation that needs the store names the refusal. Once the files are
    /// back, the import that restored the copy goes on over it.
    /// </summary>
    [Test]
    public void A_restore_that_fails_after_its_publication_with_its_store_missing_makes_no_genesis_store()
    {
        HookLogger logger = new();
        ArkivRootMapTests.RootWriteFailingDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, logs: logger.Manager);
        string detached = chain.StoreDirectory + ".detached";
        bool armed = true;
        // Armed as the swap reopens the restored copy: the publication's sync passes, and the sync after the journal is
        // cleared fails, with the store's files moved away first.
        logger.OnInfo = text =>
        {
            if (!armed || !text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
            armed = false;
            db.InsideNextWalSync(() => db.InsideNextWalSync(() =>
            {
                Directory.Move(chain.StoreDirectory, detached);
                throw new IOException("injected failure after the journal was cleared");
            }));
        };
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.TypeOf<IOException>().With.Message.EqualTo("injected failure after the journal was cleared"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chain.Handle, Is.Zero, "the store is closed");
                Assert.That(Directory.Exists(chain.StoreDirectory), Is.False, "no store made");
                Assert.That(db[RestoreJournalKey], Is.Null, "the journal cleared");
                Assert.That(chain.Head, Is.EqualTo((100UL, B(100).Hash!)), "the restored head kept");
            }
            Assert.That(() => chain.Account(Address.Zero), Throws.TypeOf<IOException>()
                .With.Message.StartsWith("Arkiv: the store has been closed since a failed swap could not be rolled back")
                .And.Message.Contains("refusing to create a new genesis store"));

            Directory.Move(detached, chain.StoreDirectory);
            Hash256? imported = chain.Execute(fork, commit: true).StateRoot;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(imported, Is.EqualTo(B(101).StateRoot!));
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
            }
        }
    }

    [Test]
    public void A_store_copy_holding_another_block_is_refused_before_the_live_store_changes()
    {
        MemDb db = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db);
        // The only copy on the fork's ancestry holds block 50's store under block 100's label: no older copy can serve.
        string copy = CheckpointAt(100);
        Directory.Delete(copy, recursive: true);
        Directory.Move(CheckpointAt(50), copy);
        Hash256 nativeTag = NativeTag(chain);
        string[] managed = Contents(db);
        using (chain)
        {
            Assert.That(() => chain.Execute(fork, commit: true), Throws.Exception.With.Message.EqualTo($"Arkiv: checkpoint store at {copy} could not be prepared or validated")
                .And.InnerException.TypeOf<InvalidDataException>());
        }

        using ArkivChain reopened = OpenNode(db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((reopened.Head, NativeTag(reopened)), Is.EqualTo(((120UL, B(120).Hash!), nativeTag)));
            Assert.That(Contents(db), Is.EqualTo(managed), "the managed head, entity history and journal as they were");
            Assert.That(Directory.Exists(reopened.StoreDirectory + ".restore-staging") || Directory.Exists(reopened.StoreDirectory + ".restore-backup"), Is.False);
        }
        Assert.That(reopened.Execute(B(121), commit: true).StateRoot, Is.EqualTo(B(121).StateRoot!));
    }

    [Test]
    public void A_store_copy_holding_a_sibling_of_its_block_is_refused_and_an_older_copy_restored()
    {
        LevelLogger logger = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(new MemDb(), logs: logger.Manager);
        using (chain)
        {
            // A sibling of block 100 (the same contents under another hash, so the same state root), followed from the
            // copy at 50, leaves the copy at 100 holding it. That copy is then put under block 100's name.
            Block sibling = RabdiFixture.Sibling(B(100));
            _tree[sibling.Hash!] = sibling;
            chain.Execute(sibling, commit: true);
            string copy = Path.Combine(_directory, "store.checkpoints", $"{100:D12}-{B(100).Hash}");
            Directory.Move(CheckpointAt(100), copy);

            // A fork off block 100 finds the copy by its name, and its root is block 100's; but the block its store holds
            // is not block 100, so it is refused, and the copy at 50 is restored and replayed instead.
            Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((chain.Head, NativeTag(chain)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)));
                Assert.That(logger.LevelsOf($"checkpoint store at {copy} could not be prepared or validated; trying an older store copy"), Is.EqualTo(new[] { "Warn" }));
                Assert.That(logger.LevelsOf($"checkpoint store head {sibling.Hash} is not the persisted head of checkpoint {B(100).Hash}"), Is.EqualTo(new[] { "Warn" }));
            }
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
    public void Of_two_older_copies_at_one_height_the_one_on_the_new_copy_branch_is_kept()
    {
        using ArkivChain chain = OpenNode(new MemDb());
        for (int n = 1; n <= 149; n++) chain.Execute(B(n), commit: true);
        // A copy at 100 of another branch, as earlier versions kept, whose name sorts after the copy of block 100. The
        // copy at 50 goes, so two copies are there before the next one, and the rotation after it makes the choice
        // (with a third, the one before the next copy does).
        Directory.Delete(CheckpointAt(50), recursive: true);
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
    public void A_copy_refused_off_the_canonical_tip_is_made_once_the_tip_moves_and_that_view_is_checked_once()
    {
        Hash256 tip = B(1).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 3;
        SpaceProbe probe = new();
        int refusals = 0;
        HookLogger log = new() { OnInfo = text => { if (text.Contains("is not the canonical tip", StringComparison.Ordinal)) Interlocked.Increment(ref refusals); } };
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree, log.Manager, probe.Probe);
        server.Execute(B(1), commit: true);
        server.Execute(B(2), commit: true);

        // The store records block 2 before the consensus client selects it: the canonical tip is still 1.
        for (int request = 0; request < 3; request++)
        {
            Assert.That(server.ServedCopy(2), Is.Null);
            AwaitWorker(server);
        }
        int refusedWhileBehind = Volatile.Read(ref refusals);

        // Selected now, and the chain stops there: the same request gets its copy, not one ServedCopyAge blocks later.
        tip = B(2).Hash!;
        Assert.That(server.ServedCopy(2), Is.Null);
        AwaitWorker(server);
        ArkivStoreCopy? copy = server.ServedCopy(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusedWhileBehind, Is.EqualTo(1), "one check for the three requests at the same view");
            Assert.That((copy?.Number, copy?.Hash), Is.EqualTo(((ulong?)2, B(2).Hash)));
            Assert.That(probe.Calls, Is.EqualTo(1));
        }
    }

    [Test]
    public void A_copy_refused_off_the_canonical_tip_leaves_the_charge_of_the_attempt_before_it()
    {
        Hash256? tip = null;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 5;
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree);
        // The canonical tip is the recorded head unless the test names another.
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip ?? server.Head.Hash));
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
        WaitForCopy(server, 5);
        for (int n = 6; n <= 12; n++) server.Execute(B(n), commit: true);

        // The tip is one block behind the recorded head 12: that attempt is refused and charges nothing.
        tip = B(11).Hash!;
        Assert.That(server.ServedCopy(12), Is.Null);
        AwaitWorker(server);

        // A reorg to a sibling of 7, followed by the tip: two blocks past the copy at 5, which still charges the interval.
        tip = null;
        Block parent = RabdiFixture.Sibling(B(7));
        _tree[parent.Hash!] = parent;
        server.Execute(parent, commit: true);
        Assert.That(server.ServedCopy(7), Is.Null);
        AwaitWorker(server);
        ArkivStoreCopy? atSeven = server.ServedCopy(7);

        // Five blocks past it a copy is made; charged at 12, where the refused attempt was queued, none would before 17.
        for (int n = 8; n <= 10; n++)
        {
            parent = RabdiFixture.OnParent(B(n), parent);
            _tree[parent.Hash!] = parent;
            server.Execute(parent, commit: true);
        }
        Assert.That(server.ServedCopy(10), Is.Null);
        AwaitWorker(server);
        ArkivStoreCopy? atTen = server.ServedCopy(10);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(atSeven, Is.Null, "no copy two blocks past the one at 5");
            Assert.That((atTen?.Number, atTen?.Hash), Is.EqualTo(((ulong?)10, parent.Hash)));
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
        File.WriteAllText(Path.Combine(served, $"{10:D12}-{B(10).Hash}.label.partial"), $"{B(10).Hash}\n");
        File.WriteAllText(Path.Combine(served, "notes"), "operator");
        Assert.That(Directory.GetFileSystemEntries(served), Has.Length.EqualTo(7),
            "two copies with their labels, an unfinished one, a new label a stop left before it took its place, and the notes");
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

    [Test]
    public void A_rotation_removes_an_unfinished_copy_and_keeps_a_label_beside_it_the_node_did_not_write()
    {
        string served = Path.Combine(_directory, "store.served");
        string unfinished = Path.Combine(served, $"{3:D12}-{B(3).Hash}.partial");
        string label = unfinished + ".label";
        Directory.CreateDirectory(served);
        File.WriteAllText(label, "operator");
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree).FollowedBy(tree, _tree);
        for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
        WaitForCopy(server, 5);

        // Once the first request has looked at the directory, an unfinished copy appears under the label's name.
        Directory.CreateDirectory(unfinished);
        server.Execute(B(6), commit: true);
        WaitForCopy(server, 6);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(unfinished), Is.False, "the rotation removes the unfinished copy");
            Assert.That(File.Exists(label) ? File.ReadAllText(label) : null, Is.EqualTo("operator"), "and keeps the file the node did not write");
            Assert.That(Directory.GetFileSystemEntries(served).Select(Path.GetFileName), Is.EquivalentTo(new[]
            {
                $"{5:D12}-{B(5).Hash}", $"{5:D12}-{B(5).Hash}.label", $"{6:D12}-{B(6).Hash}", $"{6:D12}-{B(6).Hash}.label", Path.GetFileName(label),
            }));
        }
    }

    private const string NoStop = "no stop", StopBeforeRotation = "a stop before the rotation",
        StopWithAnotherBranchOnTop = "a stop before the rotation, with a copy of another branch on top";

    [TestCase(NoStop, TestName = "Checkpoint_copies_a_stop_left_beyond_the_two_kept_are_removed_before_the_next_copy(no stop)")]
    [TestCase(StopBeforeRotation, TestName = "Checkpoint_copies_a_stop_left_beyond_the_two_kept_are_removed_before_the_next_copy(a stop before the rotation)")]
    [TestCase(StopWithAnotherBranchOnTop, TestName = "Checkpoint_copies_a_stop_left_beyond_the_two_kept_are_removed_before_the_next_copy(with another branch on top)")]
    public void Checkpoint_copies_a_stop_left_beyond_the_two_kept_are_removed_before_the_next_copy(string stop)
    {
        MemDb db = new();
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        InitConfig init = new() { BaseDbPath = _directory };
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        string saved = Path.Combine(_directory, "copy-at-5");
        using (ArkivChain chain = RabdiFixture.OpenChain(config, init, db, tree))
        {
            for (int n = 1; n <= 10; n++) chain.Execute(B(n), commit: true);
            ArkivChain.CopyDirectory(CheckpointAt(5), saved);
            for (int n = 11; n <= 15; n++) chain.Execute(B(n), commit: true);
        }

        // A stop after the copy at 15 took its name and before the rotation removed the one at 5; with a copy at 15 of a
        // block on a branch the node left, whose name sorts above the followed one's.
        string checkpoints = Path.Combine(_directory, "store.checkpoints");
        if (stop != NoStop) Directory.Move(saved, Path.Combine(checkpoints, $"{5:D12}-{B(5).Hash}"));
        if (stop == StopWithAnotherBranchOnTop) ArkivChain.CopyDirectory(CheckpointAt(15), Path.Combine(checkpoints, $"{15:D12}-0x{new string('f', 64)}"));

        // Room for three copies: the two kept and the next one.
        List<string> seen = [];
        long? RoomForThree(string root)
        {
            string[] names = CheckpointNames();
            seen.Add(string.Join(",", names.Select(Label)));
            return names.Length < 3 ? long.MaxValue : 0;
        }
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree, availableSpace: RoomForThree);
        for (int n = 16; n <= 25; n++) reopened.Execute(B(n), commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seen, Is.EqualTo(new[] { "10,15", "15,20" }), "the copies there at the space checks of the copies at 20 and 25");
            Assert.That(CheckpointNames().Select(Label), Is.EqualTo(new[] { "20", "25" }));
        }

        // A copy's height, marked when it is not of the block the followed chain has there.
        static string Label(string name)
        {
            int height = int.Parse(name[..12]);
            return name == $"{height:D12}-{B(height).Hash}" ? height.ToString() : height + "'";
        }
    }

    [Test]
    public void A_served_copy_a_stop_left_beyond_the_two_kept_is_removed_at_the_first_request()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = ServedThreeAfterAStop(config, init, db, tree);
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree).FollowedBy(tree, _tree);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.ServedCopy(5)?.Number, Is.EqualTo(7UL));
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(6), B(7))));
        }
    }

    [Test]
    public void A_start_offers_the_served_copy_published_last_though_it_is_at_a_lower_block_and_charges_there()
    {
        Block lower = RabdiFixture.Sibling(B(7)), next = RabdiFixture.OnParent(B(8), lower);
        _tree[lower.Hash!] = lower;
        _tree[next.Hash!] = next;
        Hash256 tip = B(9).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = Path.Combine(_directory, "store.served"), saved = Path.Combine(_directory, "saved");
        using (ArkivChain server = RabdiFixture.OpenChain(config, init, db, tree))
        {
            for (int n = 1; n <= 9; n++) server.Execute(B(n), commit: true);
            SaveCopy(WaitForCopy(server, 9), saved);
            tip = B(10).Hash!;
            server.Execute(B(10), commit: true);
            WaitForCopy(server, 10);
            for (int n = 11; n <= 12; n++) server.Execute(B(n), commit: true);

            // A copy queued at 12 waits for the execution lock while a reorg to a sibling of 7 lands: it is published at
            // 7, after the copies at 9 and 10.
            tip = lower.Hash!;
            lock (ExecutionLock(server))
            {
                Assert.That(server.ServedCopy(7), Is.Null);
                server.Execute(lower, commit: true);
            }
            AwaitWorker(server);
            Assert.That(server.ServedCopy(7)?.Hash, Is.EqualTo(lower.Hash));
        }

        // A stop after the copy at 7 was labelled and before the rotation removed the one at 9.
        RestoreCopy(saved, served);
        ArkivStoreCopy? offered, atEight;
        string[] kept;
        using (ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree))
        {
            offered = reopened.ServedCopy(7);
            kept = ServedNames(served);

            // Charged at the copy published last: with ServedCopyAge 0, a request at the next block starts a copy there.
            tip = next.Hash!;
            reopened.Execute(next, commit: true);
            Assert.That(reopened.ServedCopy(8), Is.Null);
            AwaitWorker(reopened);
            atEight = reopened.ServedCopy(8);
        }

        using ArkivChain again = RabdiFixture.OpenChain(config, init, db, tree);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offered?.Hash, Is.EqualTo(lower.Hash), "the copy published last");
            Assert.That(kept, Is.EquivalentTo(CopyNames(lower, B(10))), "it and the one published before it are kept");
            Assert.That(atEight?.Hash, Is.EqualTo(next.Hash), "a copy at 8, as charged at 7");
            Assert.That(again.ServedCopy(7)?.Hash, Is.EqualTo(next.Hash), "after another start, the copy at 8 is the newest");
        }
    }

    [Test]
    public void A_start_keeps_the_two_served_copies_published_last_of_three_at_one_height()
    {
        // Three branches at 10, followed in turn, each copied: published from the greatest name down, so that the names
        // alone would keep the two published first.
        Block[] published = [B(10), RabdiFixture.Sibling(B(10)), RabdiFixture.Sibling(RabdiFixture.Sibling(B(10)))];
        published = published.OrderByDescending(block => block.Hash!.ToString(), StringComparer.Ordinal).ToArray();
        foreach (Block block in published) _tree[block.Hash!] = block;
        Hash256 tip = B(9).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = Path.Combine(_directory, "store.served"), saved = Path.Combine(_directory, "saved");
        using (ArkivChain server = RabdiFixture.OpenChain(config, init, db, tree))
        {
            for (int n = 1; n <= 9; n++) server.Execute(B(n), commit: true);
            foreach (Block block in published)
            {
                tip = block.Hash!;
                server.Execute(block, commit: true);
                ArkivStoreCopy copy = WaitForCopy(server, 10);
                Assert.That(copy.Hash, Is.EqualTo(block.Hash));
                if (block == published[0]) SaveCopy(copy, saved);
            }
        }

        // A stop after the third copy was labelled and before the rotation removed the first.
        RestoreCopy(saved, served);
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree);
        ArkivStoreCopy? offered = reopened.ServedCopy(10);
        tip = published[1].Hash!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offered?.Hash, Is.EqualTo(published[2].Hash), "the copy published last");
            Assert.That(reopened.ServedCopy(10)?.Hash, Is.EqualTo(published[1].Hash), "and the one before it, once its branch is followed");
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(published[1], published[2])));
        }
    }

    [Test]
    public void A_start_removes_no_served_copy_while_a_label_holds_no_publication_number()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = ServedThreeAfterAStop(config, init, db, tree);
        // Labels as an earlier build wrote them, with the block hash alone: which copy was published last is not known.
        foreach (Block block in (Block[])[B(5), B(6), B(7)])
        {
            File.WriteAllText(Path.Combine(served, $"{block.Number:D12}-{block.Hash}.label"), $"{block.Hash}\n");
        }
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree).FollowedBy(tree, _tree);
        ArkivStoreCopy? offered = reopened.ServedCopy(5);
        string[] kept = ServedNames(served);
        reopened.Execute(B(8), commit: true);
        WaitForCopy(reopened, 8);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offered?.Number, Is.EqualTo(7UL), "by name, as before");
            Assert.That(kept, Is.EquivalentTo(CopyNames(B(5), B(6), B(7))), "none removed at the start");
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(7), B(8))), "the next copy removes the extra one");
        }
    }

    private const string StopBeforeTheNewLabel = "before the new label takes the old one's place",
        StopAfterTheNewLabel = "after the new label took the old one's place";

    [TestCase(StopBeforeTheNewLabel, TestName = "A_stop_while_a_served_copy_is_labelled_again_leaves_the_old_label_and_order_or_the_new_ones(before the new label takes the old one's place)")]
    [TestCase(StopAfterTheNewLabel, TestName = "A_stop_while_a_served_copy_is_labelled_again_leaves_the_old_label_and_order_or_the_new_ones(after the new label took the old one's place)")]
    [Platform(Include = "Linux")] // a file held open keeps its contents once another file takes its name
    public void A_stop_while_a_served_copy_is_labelled_again_leaves_the_old_label_and_order_or_the_new_ones(string stop)
    {
        Hash256 tip = B(9).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = Path.Combine(_directory, "store.served");
        string label = Path.Combine(served, $"{9:D12}-{B(9).Hash}.label");
        string replaced;
        using (ArkivChain server = RabdiFixture.OpenChain(config, init, db, tree))
        {
            PublishNineThenTen(server, hash => tip = hash);

            // The file the copy at 9 is labelled in, held open while that copy is published again: what it holds then is
            // what a stop at any point before the new label takes its place leaves under the label's name.
            using StreamReader old = new(new FileStream(label, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            PublishNineAgain(server, hash => tip = hash);
            Assert.That(server.ServedCopy(9)?.Number, Is.EqualTo(9UL), "published again");
            replaced = old.ReadToEnd();
        }

        // A stop before the new label took the old one's place left the old one under its name and the new one in full
        // beside it; a stop after left what a finished publication leaves.
        string written = File.ReadAllText(label);
        if (stop == StopBeforeTheNewLabel)
        {
            File.WriteAllText(label + ".partial", written);
            File.WriteAllText(label, replaced);
        }

        tip = B(10).Hash!;
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree);
        ArkivStoreCopy? offered = reopened.ServedCopy(9);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replaced, Is.EqualTo($"{B(9).Hash}\n1\n"), "the old label is never written into: the new one takes its place whole");
            Assert.That(written, Is.EqualTo($"{B(9).Hash}\n3\n"));
            Assert.That(offered?.Number, Is.EqualTo(stop == StopBeforeTheNewLabel ? 10UL : 9UL), "the copy published last");
            Assert.That(File.ReadAllText(label), Is.EqualTo(stop == StopBeforeTheNewLabel ? replaced : written));
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(9), B(10))), "the new label a stop left beside the old one is removed");
        }
    }

    /// <summary>
    /// Publishes copies at blocks 9 and 10, in that order, on <paramref name="server"/>, a node that follows the tip
    /// <paramref name="follow"/> sets, then takes its store on to block 12.
    /// </summary>
    private static void PublishNineThenTen(ArkivChain server, Action<Hash256> follow)
    {
        follow(B(9).Hash!);
        for (int n = 1; n <= 9; n++) server.Execute(B(n), commit: true);
        WaitForCopy(server, 9);
        follow(B(10).Hash!);
        server.Execute(B(10), commit: true);
        WaitForCopy(server, 10);
        for (int n = 11; n <= 12; n++) server.Execute(B(n), commit: true);
    }

    /// <summary>
    /// After <see cref="PublishNineThenTen"/>, asks for a copy while the chain followed is a branch off block 6, on which
    /// neither copy is, and before that copy starts takes the store back to block 9, followed again: the copy at 9 already
    /// on disk is published again, if it can be.
    /// </summary>
    private void PublishNineAgain(ArkivChain server, Action<Hash256> follow)
    {
        Block off = RabdiFixture.Sibling(B(7));
        _tree[off.Hash!] = off;
        follow(off.Hash!);
        lock (ExecutionLock(server))
        {
            Assert.That(server.ServedCopy(9), Is.Null);
            server.PrepareBuild(B(10).Header);
            follow(B(9).Hash!);
        }
        AwaitWorker(server);
    }

    [Test]
    public void A_served_copy_published_again_is_labelled_with_that_publication_and_a_start_finds_it_published_last()
    {
        Block other = RabdiFixture.Sibling(B(10)), off = RabdiFixture.Sibling(B(9));
        _tree[other.Hash!] = other;
        _tree[off.Hash!] = off;
        Hash256 tip = B(10).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = Path.Combine(_directory, "store.served");
        using (ArkivChain server = RabdiFixture.OpenChain(config, init, db, tree))
        {
            for (int n = 1; n <= 10; n++) server.Execute(B(n), commit: true);
            WaitForCopy(server, 10);
            tip = other.Hash!;
            server.Execute(other, commit: true);
            Assert.That(WaitForCopy(server, 10).Hash, Is.EqualTo(other.Hash));

            // A copy is asked for while neither copy is on the chain followed. Before it starts, the store is brought back
            // to block 10, followed again, which already has a copy: that copy is published again.
            tip = off.Hash!;
            lock (ExecutionLock(server))
            {
                Assert.That(server.ServedCopy(10), Is.Null);
                server.PrepareBuild(B(11).Header);
                tip = B(10).Hash!;
            }
            AwaitWorker(server);
            Assert.That(server.ServedCopy(10)?.Hash, Is.EqualTo(B(10).Hash));
        }
        string republished = File.ReadAllText(Path.Combine(served, $"{10:D12}-{B(10).Hash}.label"));
        string before = File.ReadAllText(Path.Combine(served, $"{10:D12}-{other.Hash}.label"));

        // After a start, the copy published again is the one published last: the next copy keeps it and removes the other.
        tip = B(11).Hash!;
        using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree);
        reopened.Execute(B(11), commit: true);
        Assert.That(reopened.ServedCopy(11), Is.Null);
        AwaitWorker(reopened);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(republished, Is.EqualTo($"{B(10).Hash}\n3\n"), "its block, and the number of the publication that made it the newest again");
            Assert.That(before, Is.EqualTo($"{other.Hash}\n2\n"));
            Assert.That(reopened.ServedCopy(11)?.Hash, Is.EqualTo(B(11).Hash));
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(10), B(11))), "the next copy keeps the one published last before it");
            Assert.That(File.ReadAllText(Path.Combine(served, $"{11:D12}-{B(11).Hash}.label")), Is.EqualTo($"{B(11).Hash}\n4\n"));
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_served_copy_a_start_cannot_remove_leaves_the_others_offered_and_goes_before_the_next_copy()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = ServedThreeAfterAStop(config, init, db, tree);
        // The copy at 5 holds files its owner may not remove, root included once the test thread gives up the
        // capabilities that override file modes.
        string atFive = Path.Combine(served, $"{5:D12}-{B(5).Hash}");
        File.SetUnixFileMode(atFive, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        LevelLogger logger = new();
        List<bool> atFiveAtSpaceCheck = [];
        long? Probe(string root)
        {
            atFiveAtSpaceCheck.Add(Directory.Exists(atFive));
            return long.MaxValue;
        }
        try
        {
            using ArkivChain reopened = RabdiFixture.OpenChain(config, init, db, tree, logger.Manager, Probe).FollowedBy(tree, _tree);
            ArkivStoreCopy? offered;
            using (new WithoutFileOverride()) offered = reopened.ServedCopy(6);
            bool labelLeft = File.Exists(atFive + ".label");

            // Removable again, as once the operator has fixed it: the next copy removes it before its space check.
            File.SetUnixFileMode(atFive, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            reopened.Execute(B(8), commit: true);
            WaitForCopy(reopened, 8);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(offered?.Number, Is.EqualTo(7UL), "the copies kept are offered");
                Assert.That(logger.LevelsOf($"could not remove the served store copy {atFive}"), Is.EqualTo(new[] { "Warn" }));
                Assert.That(labelLeft, Is.False, "its label goes first, so a start would not offer what is left of it");
                Assert.That(atFiveAtSpaceCheck, Is.EqualTo(new[] { false }), "removed before the next copy's space check");
                Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(7), B(8))));
            }
        }
        finally
        {
            if (Directory.Exists(atFive)) File.SetUnixFileMode(atFive, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_label_a_start_cannot_remove_goes_before_the_next_copy_and_keeps_no_copy_from_being_made_at_its_block()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        ArkivConfig config = RabdiFixture.Config(_directory);
        config.ServedCopyAge = 0;
        InitConfig init = new() { BaseDbPath = _directory };
        MemDb db = new();
        string served = ServedThreeAfterAStop(config, init, db, tree);
        // The label of a copy at 8 whose directory is gone, which a start may not remove while the copies' directory is
        // read-only, root included once the test thread gives up the capabilities that override file modes.
        string atEight = Path.Combine(served, $"{8:D12}-{B(8).Hash}");
        File.WriteAllText(atEight + ".label", $"{B(8).Hash}\n9\n");
        LevelLogger logger = new();
        List<bool> labelAtSpaceCheck = [];
        long? Probe(string root)
        {
            labelAtSpaceCheck.Add(File.Exists(atEight + ".label"));
            return long.MaxValue;
        }
        using ArkivChain node = RabdiFixture.OpenChain(config, init, db, tree, logger.Manager, Probe).FollowedBy(tree, _tree);
        UnixFileMode mode = File.GetUnixFileMode(served);
        ArkivStoreCopy? offered;
        try
        {
            File.SetUnixFileMode(served, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            using (new WithoutFileOverride()) offered = node.ServedCopy(6);
        }
        finally
        {
            File.SetUnixFileMode(served, mode);
        }
        bool labelLeft = File.Exists(atEight + ".label");

        // Writable again, as once the operator has fixed it: the next copy is at 8.
        node.Execute(B(8), commit: true);
        Assert.That(node.ServedCopy(8), Is.Null);
        AwaitWorker(node);
        ArkivStoreCopy? made = node.ServedCopy(8);
        AwaitWorker(node);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(offered?.Number, Is.EqualTo(7UL), "the copies kept are offered");
            Assert.That(labelLeft, Is.True);
            Assert.That(logger.LevelsOf($"could not remove {atEight}.label"), Is.EqualTo(new[] { "Warn" }));
            Assert.That(labelAtSpaceCheck, Is.EqualTo(new[] { false }), "removed before the next copy's space check");
            Assert.That(made?.Directory, Is.EqualTo(atEight), "the copy at 8 is made");
            Assert.That(Directory.Exists(atEight) ? File.ReadAllText(atEight + ".label") : null, Is.EqualTo($"{B(8).Hash}\n4\n"));
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(7), B(8))));
        }
    }

    [Test]
    public void A_kept_served_copy_whose_directory_is_gone_is_made_again_when_it_is_published_again()
    {
        Hash256 tip = B(9).Hash!;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => tip);
        tree.Head.Returns(_ => _tree.GetValueOrDefault(tip));
        ArkivConfig config = RabdiFixture.Config(_directory, checkpointInterval: 5);
        config.ServedCopyAge = 0;
        string served = Path.Combine(_directory, "store.served");
        string nine = Path.Combine(served, $"{9:D12}-{B(9).Hash}");
        using ArkivChain server = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, new MemDb(), tree);
        PublishNineThenTen(server, hash => tip = hash);

        // The directory of the copy kept before the newest goes, say by hand; its label stays.
        Directory.Delete(nine, recursive: true);
        PublishNineAgain(server, hash => tip = hash);
        ArkivStoreCopy? copy = server.ServedCopy(9);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy?.Directory, Is.EqualTo(nine));
            Assert.That(Directory.Exists(nine) ? copy!.Files.Count : 0, Is.GreaterThan(0), "made again, with its files");
            Assert.That(File.ReadAllText(nine + ".label"), Is.EqualTo($"{B(9).Hash}\n3\n"));
            Assert.That(ServedNames(served), Is.EquivalentTo(CopyNames(B(9), B(10))));
        }
    }

    /// <summary>
    /// Served copies at 5, 6 and 7, as a node over <paramref name="db"/> leaves them when it stops after the copy at 7
    /// was labelled and before the rotation removed the one at 5; returns the copies' directory.
    /// </summary>
    private string ServedThreeAfterAStop(ArkivConfig config, InitConfig init, IDb db, IBlockTree tree)
    {
        string saved = Path.Combine(_directory, "saved");
        using (ArkivChain server = RabdiFixture.OpenChain(config, init, db, tree).FollowedBy(tree, _tree))
        {
            for (int n = 1; n <= 5; n++) server.Execute(B(n), commit: true);
            SaveCopy(WaitForCopy(server, 5), saved);
            for (int n = 6; n <= 7; n++)
            {
                server.Execute(B(n), commit: true);
                WaitForCopy(server, (ulong)n);
            }
        }
        string served = Path.Combine(_directory, "store.served");
        RestoreCopy(saved, served);
        return served;
    }

    /// <summary>Saves a served copy and its label under <paramref name="saved"/>, the copy's name inside.</summary>
    private static void SaveCopy(ArkivStoreCopy copy, string saved)
    {
        string name = Path.GetFileName(copy.Directory);
        ArkivChain.CopyDirectory(copy.Directory, Path.Combine(saved, name));
        File.Copy(copy.Directory + ".label", Path.Combine(saved, name + ".label"));
    }

    /// <summary>Puts a copy <see cref="SaveCopy"/> saved back under <paramref name="served"/>, with its label.</summary>
    private static void RestoreCopy(string saved, string served)
    {
        string name = Path.GetFileName(Directory.GetDirectories(saved).Single());
        Directory.Move(Path.Combine(saved, name), Path.Combine(served, name));
        File.Move(Path.Combine(saved, name + ".label"), Path.Combine(served, name + ".label"));
    }

    private static string[] ServedNames(string served) => new DirectoryInfo(served).GetFileSystemInfos().Select(entry => entry.Name).ToArray();

    /// <summary>The names of the served copies of <paramref name="blocks"/> and of their labels.</summary>
    private static string[] CopyNames(params Block[] blocks) =>
        blocks.SelectMany(block => (string[])[$"{block.Number:D12}-{block.Hash}", $"{block.Number:D12}-{block.Hash}.label"]).ToArray();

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

    [Test]
    public void A_peer_install_stopped_at_any_step_reopens_on_the_old_or_the_installed_store()
    {
        ArkivStoreCopy copy = ServedCopyAt(20);
        Hash256 trieRoot = Keccak.Compute("trie root");
        List<(string Step, string Directory, MemDb Db, string Names)> images = [];
        int thread = Environment.CurrentManagedThreadId;
        bool armed = false;
        WalFaultingDb db = null!;
        string node = null!;

        // The installer's directories and database as a stop at this point leaves them, without the lock files and,
        // in the first install, without the directory set at the backup's name.
        void Image(string step, bool trapped)
        {
            string image = Path.Combine(_directory, "images", images.Count.ToString());
            List<string> names = [];
            foreach (string name in (string[])["store", "store.incoming", "store.restore-backup", "store.restore-staging"])
            {
                string source = Path.Combine(node, name);
                if (!Directory.Exists(source) || (trapped && name == "store.restore-backup")) continue;
                names.Add(name);
                ArkivChain.CopyDirectory(source, Path.Combine(image, name));
            }
            MemDb contents = new();
            foreach (KeyValuePair<byte[], byte[]> entry in db.GetAll()) contents[entry.Key] = entry.Value;
            images.Add((step, image, contents, string.Join(' ', names)));
        }

        // The first install is stopped where the old store moves aside: a directory set at the backup's name fails that
        // rename, and the state is imaged as the failure is thrown, before any catch or finally of the installer runs.
        EventHandler<FirstChanceExceptionEventArgs> atThrow = (_, e) =>
        {
            if (!armed || e.Exception is not IOException || Environment.CurrentManagedThreadId != thread) return;
            (armed, db.OnWalSync) = (false, null);
            Image("incoming moved to staging", trapped: true);
        };
        AppDomain.CurrentDomain.FirstChanceException += atThrow;
        try
        {
            for (int run = 0; run < 2; run++)
            {
                bool trap = run == 0;
                (db, node) = (new WalFaultingDb(), Path.Combine(_directory, $"node{run}"));
                HookLogger logger = new();
                using ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(node), new InitConfig { BaseDbPath = node }, db, RabdiFixture.BlockTreeOver(_tree), logger.Manager);
                chain.Execute(B(1), commit: true);
                ArkivChain.CopyDirectory(copy.Directory, chain.IncomingStoreDirectory);
                Action install = () => chain.InstallStore(B(20).Header, _ =>
                {
                    if (!trap) return trieRoot;
                    Image("before the journal", trapped: false);
                    Directory.CreateDirectory(Path.Combine(node, "store.restore-backup"));
                    (armed, db.OnWalSync) = (true, () => Image("journal written", trapped: true));
                    return trieRoot;
                });
                if (trap)
                {
                    Assert.That(() => install(), Throws.TypeOf<IOException>());
                    continue;
                }

                // The second install runs to the end, imaged as the installed store opens and at each WAL sync after.
                logger.OnInfo = text =>
                {
                    if (!text.StartsWith("Arkiv store at", StringComparison.Ordinal)) return;
                    Image("installed store opened", trapped: false);
                    db.OnWalSync = () => Image(db[RestoreJournalKey] is null ? "backup removed" : "published", trapped: false);
                };
                install();
                db.OnWalSync = null;
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= atThrow;
        }

        // A stop between the two renames of the live store: the first install's last image, with the old store moved
        // to the backup's name as that rename does.
        (_, string staged, MemDb stagedDb, _) = images.Single(i => i.Step == "incoming moved to staging");
        string movedAside = Path.Combine(_directory, "images", "moved-aside");
        ArkivChain.CopyDirectory(staged, movedAside);
        Directory.Move(Path.Combine(movedAside, "store"), Path.Combine(movedAside, "store.restore-backup"));
        MemDb movedDb = new();
        foreach (KeyValuePair<byte[], byte[]> entry in stagedDb.GetAll()) movedDb[entry.Key] = entry.Value;
        images.Add(("old store moved aside", movedAside, movedDb, "store.restore-backup store.restore-staging"));

        Assert.That(images.Select(i => (i.Step, i.Names)), Is.EqualTo(new[]
        {
            ("before the journal", "store store.incoming"),
            ("journal written", "store store.incoming"),
            ("incoming moved to staging", "store store.restore-staging"),
            ("installed store opened", "store store.restore-backup"),
            ("published", "store store.restore-backup"),
            ("backup removed", "store"),
            ("old store moved aside", "store.restore-backup store.restore-staging"),
        }), "each step where it was taken; the journal is durable before any rename");
        foreach ((string step, string directory, MemDb contents, _) in images)
        {
            bool installed = step is "published" or "backup removed";
            Block head = installed ? B(20) : B(1), next = installed ? B(21) : B(2);
            using ArkivChain reopened = RabdiFixture.OpenChain(directory, contents, RabdiFixture.BlockTreeOver(_tree));
            using (Assert.EnterMultipleScope())
            {
                Assert.That((reopened.Head, NativeTag(reopened)), Is.EqualTo(((head.Number, head.Hash!), head.Hash!)), step);
                Assert.That(reopened.TrieRootOf(B(20).Hash), Is.EqualTo(installed ? trieRoot : null), step);
                Assert.That(reopened.PublishedInstall, Is.EqualTo(installed ? (20UL, B(20).Hash!, trieRoot) : ((ulong, Hash256, Hash256)?)null), step);
                Assert.That(reopened.Execute(next, commit: true).StateRoot, Is.EqualTo(next.StateRoot!), step);
            }
        }
    }

    [Test]
    [Platform(Include = "Linux")] // Unix permissions and capabilities
    [SupportedOSPlatform("linux")]
    public void A_backup_a_restore_cannot_remove_is_kept_and_refuses_the_next_swap_until_it_is_removed()
    {
        MemDb db = new();
        SpaceProbe probe = new();
        LevelLogger logger = new();
        (ArkivChain chain, Block fork) = ImportWithCopies(db, probe, logger.Manager);
        // A directory of the live store its owner may not change: once the store is the restore's backup, its removal
        // is denied, to root as well, as the test thread gives up the capabilities that override file modes.
        string held = Path.Combine(chain.StoreDirectory, "held");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(held).FullName, "file"), "kept");
        string backup = chain.StoreDirectory + ".restore-backup";
        string heldInBackup = Path.Combine(backup, "held");
        File.SetUnixFileMode(held, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using (chain)
            {
                using (new WithoutFileOverride()) Assert.That(chain.Execute(fork, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(logger.LevelsOf($"could not remove old store backup {backup}"), Is.EqualTo(new[] { "Warn" }));
                    Assert.That(db[RestoreJournalKey], Is.Null);
                    Assert.That(File.ReadAllText(Path.Combine(heldInBackup, "file")), Is.EqualTo("kept"));
                }
            }

            Block next = RabdiFixture.Sibling(fork);
            _tree[next.Hash!] = next;
            for (int start = 1; start <= 2; start++)
            {
                using ArkivChain reopened = OpenNode(db, probe);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That((reopened.Head, NativeTag(reopened)), Is.EqualTo(((101UL, fork.Hash!), fork.Hash!)), $"start {start}");
                    Assert.That(File.Exists(Path.Combine(heldInBackup, "file")), Is.True, $"the backup is kept at start {start}");
                }
                if (start == 1) continue;

                // The next swap is refused before it copies anything until the operator removes the backup.
                int calls = probe.Calls;
                Assert.That(() => reopened.Execute(next, commit: true), Throws.TypeOf<IOException>().With.Message.Contains($"restore backup already exists at {backup}"));
                Assert.That(probe.Calls, Is.EqualTo(calls));
                File.SetUnixFileMode(heldInBackup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(backup, recursive: true);
                Assert.That(reopened.Execute(next, commit: true).StateRoot, Is.EqualTo(B(101).StateRoot!));
            }
        }
        finally
        {
            foreach (string directory in (string[])[held, heldInBackup])
            {
                if (Directory.Exists(directory)) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    /// <summary>
    /// Opens a node over <paramref name="db"/> with the store in <c>store</c>, copies every 50 blocks and
    /// <paramref name="probe"/> as its free-space probe, following <paramref name="tree"/>, or a block tree over the test's
    /// blocks with no tip set when null, with <paramref name="clock"/> as its clock between tries to reopen a store a
    /// failed swap left closed, or the system's.
    /// </summary>
    private ArkivChain OpenNode(IDb db, SpaceProbe? probe = null, ILogManager? logs = null, IBlockTree? tree = null, TimeProvider? clock = null) =>
        RabdiFixture.OpenChain(RabdiFixture.Config(_directory, checkpointInterval: 50), new InitConfig { BaseDbPath = _directory }, db,
            tree ?? RabdiFixture.BlockTreeOver(_tree), logs, (probe ?? new SpaceProbe()).Probe, clock);

    /// <summary>
    /// A clock that stands still until a test moves it on, its timestamps in ticks: <see cref="Advance"/> moves its
    /// time and its timestamps alike, as time passing does; <see cref="StepWall"/> moves its time alone, as a step of
    /// the system's clock does.
    /// </summary>
    internal sealed class ManualClock : TimeProvider
    {
        private long _elapsed;
        private long _wall;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_wall);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _elapsed;

        public void Advance(TimeSpan by)
        {
            _elapsed += by.Ticks;
            _wall += by.Ticks;
        }

        public void StepWall(TimeSpan by) => _wall += by.Ticks;
    }

    /// <summary>Imports blocks 1-120 (copies at 50 and 100) and adds a sibling of 101, whose import restores the copy at 100.</summary>
    private (ArkivChain Chain, Block Fork) ImportWithCopies(IDb db, SpaceProbe? probe = null, ILogManager? logs = null, IBlockTree? tree = null,
        TimeProvider? clock = null)
    {
        ArkivChain chain = OpenNode(db, probe, logs, tree, clock);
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

    /// <summary>An arkiv database whose reads of the last install's record fail while <see cref="FailsInstallRecord"/> is set.</summary>
    private sealed class InstallRecordFailingDb : MemDb
    {
        public bool FailsInstallRecord { get; set; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None) =>
            FailsInstallRecord && key.SequenceEqual(InstalledStoreKey) ? throw new IOException("injected install record failure") : base.Get(key, flags);
    }

    /// <summary>
    /// An arkiv database whose scans can fail just after they return the row <see cref="FailScanAfter"/>, whose reads of
    /// the history-tracking stamp can fail (each, or the one after <see cref="StampReadsBeforeFailure"/> reads), and
    /// whose batches write each change at once, as MemDb's do, or, while <see cref="FailsHeadWrite"/> is set, hold their
    /// writes until they are disposed, as the production database's do, and fail the write of the recorded head.
    /// </summary>
    private sealed class RewindFaultingDb : MemDb, IDb
    {
        public byte[]? FailScanAfter { get; set; }
        public bool FailsStampRead { get; set; }
        public int? StampReadsBeforeFailure { get; set; }
        public bool FailsHeadWrite { get; set; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (key.SequenceEqual(HistoryTrackingKey))
            {
                if (FailsStampRead || StampReadsBeforeFailure == 0) throw new IOException("injected stamp read failure");
                if (StampReadsBeforeFailure is { } left) StampReadsBeforeFailure = left - 1;
            }
            return base.Get(key, flags);
        }

        public override IWriteBatch StartWriteBatch() => FailsHeadWrite ? new HeadFailingBatch(new InMemoryWriteBatch(this)) : base.StartWriteBatch();

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            byte[]? failAfter = FailScanAfter;
            foreach (KeyValuePair<byte[], byte[]> entry in GetAll(ordered))
            {
                yield return entry;
                if (failAfter is not null && entry.Key.AsSpan().SequenceEqual(failAfter)) throw new IOException("injected scan failure");
            }
        }

        private sealed class HeadFailingBatch(IWriteBatch inner) : IWriteBatch
        {
            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
            {
                if (key.SequenceEqual(HeadKey)) throw new IOException("injected head write failure");
                inner.Set(key, value, flags);
            }

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) => inner.Merge(key, value, flags);

            public void Clear() => inner.Clear();

            public void Dispose() => inner.Dispose();
        }
    }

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

    /// <summary>A log that runs a step at each Info message.</summary>
    private sealed class HookLogger : InterfaceLogger
    {
        public Action<string>? OnInfo { get; set; }
        public ILogManager Manager => new OneLoggerLogManager(new ILogger(this));
        public void Info(string text) => OnInfo?.Invoke(text);
        public void Warn(string text) { }
        public void Debug(string text) { }
        public void Trace(string text) { }
        public void Error(string text, Exception? ex = null) { }
        public bool IsInfo => true;
        public bool IsWarn => false;
        public bool IsDebug => false;
        public bool IsTrace => false;
        public bool IsError => false;
    }

    /// <summary>
    /// A database whose batches write each change at once, as MemDb's do, whose next scan can fail just after it
    /// returns one entity's history index, and that can run a step as a scan starts.
    /// </summary>
    private sealed class ScanFaultingDb : MemDb, IDb
    {
        public Hash256? FailScanAfterEntityIndex { get; set; }
        public Action? OnScan { get; set; }

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            OnScan?.Invoke();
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

    /// <summary>The lock every store operation takes; a test holding it keeps a queued copy from starting.</summary>
    private static object ExecutionLock(ArkivChain chain) =>
        typeof(ArkivChain).GetField("_lock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(chain)!;

    private static Hash256 NativeTag(ArkivChain chain) => new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));
}
