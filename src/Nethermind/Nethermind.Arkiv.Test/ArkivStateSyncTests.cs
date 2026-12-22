// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.State;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// The joining side of <c>arkiv/1</c> on real Rabdi blocks: a node at genesis with the headers of the chain takes the state
/// of a recent block from peers (<see cref="ArkivStateSyncRunner"/>), and stays at genesis whatever they serve instead.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ArkivStateSyncTests
{
    private const ulong Pivot = 10;
    private static readonly byte[] RestoreJournalKey = [0x05, (byte)'R'];
    private static readonly byte[] UnknownEntityHistoryKey = [0x05, (byte)'U'];
    private static readonly ConcurrentDictionary<int, byte[]> StateFiles = new();

    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;
    private Hash256? _tip;
    private long? _space;
    private ManualClock _clock = null!;
    private LevelLogger _logger = null!;
    private MemDb _db = null!;
    private MemDb _stateDb = null!;
    private NodeStorage _nodes = null!;
    private ITreeSyncStore _treeSync = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-sync-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
        (_clock, _logger) = (new ManualClock(), new LevelLogger());
        (_tip, _space, _db, _stateDb, _treeSync) = (B(40).Hash, null, new MemDb(), new MemDb(), Substitute.For<ITreeSyncStore>());
        _nodes = new NodeStorage(_stateDb);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    private IBlockTree Tree()
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree).WithCanonicalTip(_tree, () => _tip);
        tree.SyncPivot.Returns((Pivot, B((int)Pivot).Hash));
        return tree;
    }

    /// <summary>A node at genesis whose local account trie there is empty, over <see cref="_db"/>.</summary>
    private ArkivChain Joiner(string name = "node", ILogManager? logs = null)
    {
        string directory = Path.Combine(_directory, name);
        ArkivChain chain = RabdiFixture.OpenChain(RabdiFixture.Config(directory, entityHistory: false), new InitConfig { BaseDbPath = directory }, _db, Tree(), logs, _ => _space);
        if (chain.TrieRootOf(RabdiFixture.GenesisHash) is null) chain.MapRoot(RabdiFixture.GenesisHash, Keccak.EmptyTreeHash);
        return chain;
    }

    private ArkivStateSyncRunner Runner(ArkivChain node, params Peer[] peers) => Runner(node, () => peers);

    private ArkivStateSyncRunner Runner(ArkivChain node, Func<Peer[]> peers, ILogManager? logs = null)
    {
        ISyncPeerPool pool = Substitute.For<ISyncPeerPool>();
        pool.InitializedPeers.Returns(_ => peers().Select(static p => p.Info));
        IFullStateFinder finder = Substitute.For<IFullStateFinder>();
        finder.FindBestFullState().Returns(_ => node.Head.Number);
        return new ArkivStateSyncRunner(node, new ArkivConfig { Enabled = true, StateSync = true, MaxStateSyncBytes = 4 << 20 }, new SyncConfig(), new StaticSelector(SyncMode.StateNodes),
            finder, pool, Tree(), _nodes, _treeSync, logs ?? _logger.Manager)
        { Clock = _clock };
    }

    /// <summary>The state file of block <paramref name="number"/>, as a node that executed blocks 1 to it serves it.</summary>
    private static byte[] StateOf(int number) => StateFiles.GetOrAdd(number, static number =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "arkiv-state-" + Guid.NewGuid().ToString("N"));
        try
        {
            Dictionary<Hash256, Block> blocks = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
            using ArkivChain server = RabdiFixture.OpenChain(directory, new MemDb(), RabdiFixture.BlockTreeOver(blocks));
            for (int n = 1; n <= number; n++) server.Execute(B(n), commit: true);
            _ = server.ServedState((ulong)number);
            server.Serving.Wait();
            return File.ReadAllBytes(server.ServedState((ulong)number)!.File);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    });

    /// <summary>Runs <paramref name="runner"/> until <paramref name="done"/>, or to its end when null, and fails after a minute.</summary>
    private static async Task Run(ArkivStateSyncRunner runner, Func<bool>? done = null)
    {
        using CancellationTokenSource stop = new();
        Task run = runner.Run(stop.Token);
        for (int i = 0; i < 6000 && !run.IsCompleted && done?.Invoke() != true; i++) await Task.Delay(10);
        bool inTime = done is null ? run.IsCompleted : done();
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromMinutes(1));
        Assert.That(inTime, Is.True, done is null ? "the run ended" : "the state waited for was reached");
    }

    private static void AssertAtGenesis(ArkivChain node, string? when = null)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That((node.Head, new Hash256(ArkivNative.Head(node.Handle).AsSpan(sizeof(ulong), Hash256.Size))), Is.EqualTo(((0UL, RabdiFixture.GenesisHash), RabdiFixture.GenesisHash)), when);
            Assert.That(node.InstalledState, Is.Null, when);
            Assert.That(Directory.Exists(node.StoreDirectory + ".incoming"), Is.False, when);
        }
    }

    [Test]
    public void State_sync_and_serving_state_are_off_by_default() =>
        Assert.That((new ArkivConfig().StateSync, new ArkivConfig().ServeState), Is.EqualTo((false, false)));

    /// <summary>
    /// A node at genesis takes a block's state from a peer, tells Nethermind of it once, executes the blocks after it to
    /// their headers' roots, and says it has no entity history before it, also once started again.
    /// </summary>
    [Test]
    public async Task A_node_takes_the_state_of_a_recent_block_and_goes_on_from_it()
    {
        Peer peer = new(TestItem.PublicKeyA, B(20), StateOf(20));
        using (ArkivChain node = Joiner())
        {
            await Run(Runner(node, peer));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash!)));
                Assert.That(node.InstalledState, Is.EqualTo((20UL, B(20).Hash!, true)));
                Assert.That(Directory.GetFileSystemEntries(Path.GetDirectoryName(node.StoreDirectory)!).Select(Path.GetFileName), Is.EqualTo(new[] { Path.GetFileName(node.StoreDirectory) }), "nothing beside the store");
                _treeSync.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Number == 20 && h.StateRoot == node.TrieRootOf(B(20).Hash)));
            }

            for (int n = 21; n <= 30; n++) Assert.That(node.Execute(B(n), commit: true).StateRoot, Is.EqualTo(B(n).StateRoot!));
        }

        using ArkivChain restarted = Joiner();
        await Run(Runner(restarted));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restarted.Head, Is.EqualTo((30UL, B(30).Hash!)));
            Assert.That(restarted.IsEntityHistoryUnavailable(1), Is.True);
            Assert.That(restarted.InstalledState?.Reported, Is.True);
            _treeSync.Received(1).FinalizeSync(Arg.Any<BlockHeader>());
        }
    }

    [TestCase("no state yet")]
    [TestCase("the pivot's own block")]
    [TestCase("an unknown header")]
    [TestCase("another number than its header's")]
    [TestCase("a block off the followed chain")]
    [TestCase("no bytes")]
    [TestCase("more bytes than MaxStateSyncBytes")]
    [TestCase("more bytes than the drive has room for")]
    public async Task An_offer_the_node_cannot_use_is_passed_over(string offer)
    {
        Block sibling = RabdiFixture.Sibling(B(20));
        Peer peer = new(TestItem.PublicKeyA, B(20), new byte[1000]);
        switch (offer)
        {
            case "no state yet": peer.Offer = new StateOfferMessage(); break;
            case "the pivot's own block": peer.Offer = new StateOfferMessage { Number = Pivot, Hash = B((int)Pivot).Hash!, Bytes = 1 }; break;
            case "an unknown header": _tree.Remove(B(20).Hash!); break;
            case "another number than its header's": peer.Offer = new StateOfferMessage { Number = 21, Hash = B(20).Hash!, Bytes = 1 }; break;
            case "a block off the followed chain":
                _tree[sibling.Hash!] = sibling;
                peer.Offer = new StateOfferMessage { Number = 20, Hash = sibling.Hash!, Bytes = 1 };
                break;
            case "no bytes": peer.Offer = new StateOfferMessage { Number = 20, Hash = B(20).Hash! }; break;
            case "more bytes than MaxStateSyncBytes": peer.Offer = new StateOfferMessage { Number = 20, Hash = B(20).Hash!, Bytes = (4 << 20) + 1 }; break;
            case "more bytes than the drive has room for": _space = 1000; break;
        }
        using ArkivChain node = Joiner();
        await Run(Runner(node, peer), () => peer.Offers == 2);
        Assert.That(peer.Chunks, Is.Zero);
        AssertAtGenesis(node);
    }

    /// <summary>
    /// A peer that serves anything but the offered block's state is found out before the node uses any of it, and is not
    /// asked again for an hour; the next peer's file is taken meanwhile.
    /// </summary>
    [TestCase("a changed value")]
    [TestCase("a missing row")]
    [TestCase("another block's state")]
    [TestCase("a short chunk")]
    [TestCase("a long chunk")]
    public async Task A_peer_that_serves_a_false_state_is_not_asked_again_and_the_next_one_is(string served)
    {
        byte[] file = StateOf(20);
        int last = LastRow(file);
        Peer peer = new(TestItem.PublicKeyA, B(20), served switch
        {
            "a changed value" => [.. file[..^1], (byte)(file[^1] ^ 1)],
            "a missing row" => file[..last],
            "another block's state" => StateOf(21),
            _ => file,
        });
        if (served == "a short chunk") peer.OnChunk = (offset, length, _) => Task.FromResult(file.AsSpan((int)offset, length - 1).ToArray());
        if (served == "a long chunk") peer.OnChunk = (offset, length, _) => Task.FromResult<byte[]>([.. file.AsSpan((int)offset, length), 0]);
        Peer honest = new(TestItem.PublicKeyB, B(20), file);
        bool honestConnected = false;

        using ArkivChain node = Joiner();
        ArkivStateSyncRunner runner = Runner(node, () => honestConnected ? [peer, honest] : [peer]);
        await Run(runner, () => _logger.Containing("is not asked again for 60 minutes").Length == 1);
        AssertAtGenesis(node);

        _clock.Advance(ArkivStateSyncRunner.FalsePeerPause - TimeSpan.FromSeconds(1));
        honestConnected = true;
        await Run(runner);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Offers, Is.EqualTo(1));
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash!)));
        }
    }

    [Test]
    public async Task A_peer_that_served_a_false_state_is_asked_again_after_an_hour()
    {
        Peer peer = new(TestItem.PublicKeyA, B(20), [1, 2, 3]);
        using ArkivChain node = Joiner();
        ArkivStateSyncRunner runner = Runner(node, peer);
        await Run(runner, () => _logger.Containing("is not asked again for 60 minutes").Length == 1);
        _clock.Advance(ArkivStateSyncRunner.FalsePeerPause);
        await Run(runner, () => peer.Offers == 2);
        AssertAtGenesis(node);
    }

    /// <summary>Losing a peer, before or during the download, only moves the node on to the next one; the same peer may serve it later.</summary>
    [TestCase("no answer to the request for a state")]
    [TestCase("disconnected during the download")]
    [TestCase("empty chunks")]
    public async Task A_peer_that_stops_serving_is_left_for_the_next_and_asked_again_later(string how)
    {
        byte[] large = new byte[2 * ArkivSyncProtocol.MaxChunk + 5];
        Peer peer = new(TestItem.PublicKeyA, B(20), large);
        switch (how)
        {
            case "no answer to the request for a state": peer.OnOffer = static _ => throw new TimeoutException(); break;
            case "disconnected during the download":
                peer.OnChunk = (offset, length, _) => offset == 0 ? Task.FromResult(new byte[length]) : throw new OperationCanceledException("disconnected");
                break;
            case "empty chunks": peer.OnChunk = static (_, _, _) => Task.FromResult<byte[]>([]); break;
        }
        using ArkivChain node = Joiner();
        await Run(Runner(node, peer), () => peer.Offers == 2);
        AssertAtGenesis(node);
        Assert.That(_logger.Containing("is not asked again"), Is.Empty);

        await Run(Runner(node, peer, new Peer(TestItem.PublicKeyB, B(20), StateOf(20))));
        Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash!)));
    }

    /// <summary>A serving node answers empty while it processes a block: the chunk is asked for again.</summary>
    [Test]
    public async Task An_empty_chunk_is_asked_for_again()
    {
        Peer peer = new(TestItem.PublicKeyA, B(20), StateOf(20));
        int empty = 2;
        peer.OnChunk = (offset, length, _) => Task.FromResult(empty-- > 0 ? [] : StateOf(20).AsSpan((int)offset, length).ToArray());
        using ArkivChain node = Joiner();
        await Run(Runner(node, peer));
        Assert.That((node.Head.Number, peer.Offers), Is.EqualTo((20UL, 1)));
    }

    /// <summary>A file of several chunks, answered out of order, reaches the import as the peer holds it.</summary>
    [Test]
    public async Task The_chunks_of_a_file_are_put_together_in_order()
    {
        byte[] file = new byte[3 * ArkivSyncProtocol.MaxChunk + 7];
        new Random(1).NextBytes(file);
        Peer peer = new(TestItem.PublicKeyA, B(20), file);
        List<long> asked = [];
        peer.OnChunk = async (offset, length, token) =>
        {
            lock (asked) asked.Add(offset);
            if (offset / ArkivSyncProtocol.MaxChunk % 2 == 0) await Task.Delay(50, token);
            return file.AsSpan((int)offset, length).ToArray();
        };
        byte[]? imported = null;
        using ArkivChain node = Joiner();
        // The file is refused, and still there as that is logged.
        HookLogger logger = new() { OnWarn = _ => imported = File.ReadAllBytes(node.IncomingStateFile) };
        await Run(Runner(node, () => [peer], logger.Manager), () => imported is not null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(imported, Is.EqualTo(file));
            Assert.That(asked, Is.EquivalentTo(new[] { 0L, ArkivSyncProtocol.MaxChunk, 2L * ArkivSyncProtocol.MaxChunk, 3L * ArkivSyncProtocol.MaxChunk }));
        }
    }

    [TestCase("waiting for an offer")]
    [TestCase("downloading")]
    [TestCase("importing")]
    public async Task A_node_stopped_in_any_phase_stays_at_genesis_with_nothing_left(string phase)
    {
        Peer peer = new(TestItem.PublicKeyA, B(20), phase == "importing" ? StateOf(20) : new byte[1000]);
        using CancellationTokenSource stop = new();
        if (phase == "waiting for an offer") peer.OnOffer = async token =>
        {
            stop.CancelAfter(50);
            await Task.Delay(Timeout.Infinite, token);
            return new StateOfferMessage();
        };
        if (phase == "downloading") peer.OnChunk = async (_, _, token) =>
        {
            stop.CancelAfter(50);
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };
        // The last chunk: the import starts with the request to stop already there.
        if (phase == "importing") peer.OnChunk = (offset, length, _) =>
        {
            stop.Cancel();
            return Task.FromResult(StateOf(20).AsSpan((int)offset, length).ToArray());
        };
        using ArkivChain node = Joiner();
        await Runner(node, peer).Run(stop.Token).WaitAsync(TimeSpan.FromSeconds(30));
        AssertAtGenesis(node);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateDb.Keys, Is.Empty, "a stopped import goes on to no account trie");
            Assert.That(_logger.LevelsOf("Arkiv state sync"), Has.None.EqualTo("Error").And.None.EqualTo("Warn"));
        }
    }

    /// <summary>A state whose block leaves the followed chain while it is fetched is given up, and the peer is not blamed.</summary>
    [Test]
    public async Task A_block_that_leaves_the_followed_chain_during_the_download_is_not_installed()
    {
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Peer peer = new(TestItem.PublicKeyA, B(20), StateOf(20));
        peer.OnChunk = (offset, length, _) =>
        {
            _tip = sibling.Hash;
            return Task.FromResult(StateOf(20).AsSpan((int)offset, length).ToArray());
        };
        using ArkivChain node = Joiner();
        await Run(Runner(node, peer), () => _logger.Containing("gave up fetching").Length > 0);
        AssertAtGenesis(node);

        (_tip, peer.OnChunk) = (B(40).Hash, null);
        await Run(Runner(node, peer));
        Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash!)));
    }

    /// <summary>
    /// The conditions are checked again as the imported store would take its place: the node may have gone on from genesis by
    /// itself, held a block over it, or left the block's chain since they were checked first.
    /// </summary>
    [TestCase("a block executed")]
    [TestCase("a block accepted and held")]
    [TestCase("the block off the followed chain")]
    public void An_imported_state_is_not_installed_once_it_is_of_no_use(string change)
    {
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        ArkivConfig config = RabdiFixture.Config(_directory, holdHeadBlock: true, entityHistory: false);
        using ArkivChain node = RabdiFixture.OpenChain(config, new InitConfig { BaseDbPath = _directory }, _db, Tree());
        Import(node, 20);
        switch (change)
        {
            case "a block executed": for (int n = 1; n <= 2; n++) node.Execute(B(n), commit: true); break;
            case "a block accepted and held": node.Execute(B(1), commit: true); break;
            case "the block off the followed chain": _tip = sibling.Hash; break;
        }
        (ulong, Hash256) before = node.Head;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.InstallState(B(20).Header, Keccak.EmptyTreeHash), Is.False);
            Assert.That(node.Head, Is.EqualTo(before));
            Assert.That(node.InstalledState, Is.Null);
        }
        int next = change == "a block executed" ? 3 : change == "a block accepted and held" ? 2 : 1;
        Assert.That(node.Execute(B(next), commit: true).StateRoot, Is.EqualTo(B(next).StateRoot!));
    }

    /// <summary>
    /// Every state of the files and the arkiv database a stop can leave while a state is installed, taken as the install runs:
    /// the next start is at genesis with nothing left over, or at the installed block with its record to be reported.
    /// </summary>
    [Test]
    public void A_stop_at_any_step_of_an_install_leaves_genesis_or_the_installed_state()
    {
        List<(string Step, string Directory, MemDb Db, string Names)> images = [];
        WalFaultingDb db = new();
        _db = db;
        HookLogger logger = new();
        Hash256 trieRoot = Keccak.Compute("trie root");
        // The folder with the store and what is made beside it, in a node's directory.
        string within = null!;

        void Image(string step)
        {
            string image = Path.Combine(_directory, "images", images.Count.ToString());
            RabdiFixture.CopyDirectory(Path.Combine(_directory, within), Path.Combine(image, within));
            images.Add((step, image, Copy(db), Names(image)));
        }
        string Names(string root) => string.Join(' ', new DirectoryInfo(Path.Combine(root, within)).GetDirectories().Select(static d => d.Name).Order());
        static MemDb Copy(MemDb from)
        {
            MemDb copy = new();
            foreach (KeyValuePair<byte[], byte[]> entry in from.GetAll()) copy[entry.Key] = entry.Value;
            return copy;
        }

        using (ArkivChain chain = Joiner(logs: logger.Manager))
        {
            within = Path.GetRelativePath(_directory, Path.GetDirectoryName(chain.StoreDirectory)!);
            Import(chain, 20);
            Image("imported");
            db.OnWalSync = () => Image(db[RestoreJournalKey] is not { } journal ? "journal cleared" : journal[0] == 1 ? "journal written" : "published");
            logger.OnInfo = text =>
            {
                if (text.StartsWith("Arkiv store at", StringComparison.Ordinal)) Image("both renamed");
            };
            Assert.That(chain.InstallState(B(20).Header, trieRoot), Is.True);
            db.OnWalSync = null;
        }
        // The two steps between which nothing is synced or logged, made from the images around them.
        foreach ((string step, bool liveMoved) in new[] { ("staged", false), ("live store moved aside", true) })
        {
            (_, string written, MemDb contents, _) = images.Single(static i => i.Step == "journal written");
            string image = Path.Combine(_directory, "images", step), store = Path.Combine(image, within, "store");
            RabdiFixture.CopyDirectory(written, image);
            Directory.Move(Path.Combine(store + ".incoming", "store"), store + ".restore-staging");
            if (liveMoved) Directory.Move(store, store + ".restore-backup");
            images.Add((step, image, Copy(contents), Names(image)));
        }

        Assert.That(images.Select(static i => (i.Step, i.Names)), Is.EqualTo(new[]
        {
            ("imported", "store store.incoming"),
            ("journal written", "store store.incoming"),
            ("both renamed", "store store.incoming store.restore-backup"),
            ("published", "store store.incoming store.restore-backup"),
            ("journal cleared", "store store.incoming"),
            ("staged", "store store.incoming store.restore-staging"),
            ("live store moved aside", "store.incoming store.restore-backup store.restore-staging"),
        }));
        foreach ((string step, string directory, MemDb contents, _) in images)
        {
            (_directory, string directoryBefore, _db) = (directory, _directory, contents);
            try
            {
                using ArkivChain reopened = Joiner();
                bool installed = step is "published" or "journal cleared";
                if (!installed) AssertAtGenesis(reopened, step);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(reopened.InstalledState, Is.EqualTo(installed ? (20UL, B(20).Hash!, false) : ((ulong, Hash256, bool)?)null), step);
                    Assert.That(reopened.TrieRootOf(B(20).Hash), Is.EqualTo(installed ? trieRoot : null), step);
                    Assert.That(contents[UnknownEntityHistoryKey] is not null, Is.EqualTo(installed), step);
                    Assert.That(Names(directory), Is.EqualTo("store"), step);
                    Assert.That(contents[RestoreJournalKey], Is.Null, step);
                    Block next = B(installed ? 21 : 1);
                    Assert.That(reopened.Execute(next, commit: true).StateRoot, Is.EqualTo(next.StateRoot!), step);
                }
            }
            finally
            {
                _directory = directoryBefore;
            }
        }
    }

    /// <summary>A failure while the state is installed puts the genesis store back in the same process, and the next try installs it.</summary>
    [Test]
    public void A_failed_install_leaves_the_node_at_genesis_and_can_be_tried_again()
    {
        WalFaultingDb db = new();
        _db = db;
        using ArkivChain node = Joiner();
        foreach (string failing in (string[])["the journal's write", "the first move", "the swapped store's check"])
        {
            Import(node, failing == "the swapped store's check" ? 21 : 20);
            db.FailNextWal = failing == "the journal's write";
            if (failing == "the first move") node.RemoveIncoming();
            Assert.That(() => node.InstallState(B(20).Header, Keccak.EmptyTreeHash), Throws.InstanceOf<IOException>().Or.InstanceOf<InvalidDataException>(), failing);
            node.RemoveIncoming();
            AssertAtGenesis(node, failing);
            Assert.That(db[RestoreJournalKey], Is.Null, failing);
        }
        Import(node, 20);
        Assert.That(node.InstallState(B(20).Header, Keccak.EmptyTreeHash), Is.True);
    }

    /// <summary>
    /// The report to Nethermind follows the install and has its own record: a stop, or a failure, before it is recorded makes
    /// the next start, or the next round, report again.
    /// </summary>
    [Test]
    public async Task An_installed_state_is_reported_until_that_is_recorded()
    {
        using (ArkivChain stopped = Joiner())
        {
            Import(stopped, 20);
            Assert.That(stopped.InstallState(B(20).Header, Keccak.EmptyTreeHash), Is.True);
            stopped.RemoveIncoming();
        }
        int calls = 0;
        _treeSync.When(static t => t.FinalizeSync(Arg.Any<BlockHeader>())).Do(_ =>
        {
            if (calls++ == 0) throw new IOException("injected failure");
        });

        using ArkivChain node = Joiner();
        Assert.That(node.InstalledState?.Reported, Is.False);
        await Run(Runner(node));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(2), "failed, then done");
            Assert.That(node.InstalledState?.Reported, Is.True);
            Assert.That(_logger.LevelsOf("Arkiv state sync failed, and is tried again"), Is.EqualTo(new[] { "Error" }));
        }
        await Run(Runner(node));
        Assert.That(calls, Is.EqualTo(2), "not again");
    }

    /// <summary>
    /// The store's block is the node's state however far below the best known header it is; when the account tries of the
    /// last blocks were lost with the process, the newest one still there below it is.
    /// </summary>
    [Test]
    public void The_finder_finds_the_stores_block()
    {
        using ArkivChain node = RabdiFixture.OpenChain(Path.Combine(_directory, "node"), _db, Tree(), entityHistory: false);
        for (int n = 1; n <= 200; n++) node.Execute(B(n), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Found(), Is.EqualTo(200), "the best header is at 700");
            Assert.That(Found(newestTrie: 50), Is.EqualTo(50), "the newest account tries are lost");
            Assert.That(Found(newestTrie: 0), Is.Zero, "there is none");
            Assert.That(Found(nethermindFinds: 201), Is.EqualTo(201), "Nethermind finds a later one itself");
            Assert.That(Found(tip: 199), Is.Zero, "the store's block is not on the followed chain");
        }

        ulong Found(ulong newestTrie = 700, ulong nethermindFinds = 0, int tip = 700)
        {
            _tip = B(tip).Hash;
            IFullStateFinder inner = Substitute.For<IFullStateFinder>();
            inner.FindBestFullState().Returns(nethermindFinds);
            IStateReader reader = Substitute.For<IStateReader>();
            reader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(c => c.Arg<BlockHeader>().Number is > 0 and var number && number <= newestTrie);
            return new ArkivFullStateFinder(inner, node, Tree(), reader).FindBestFullState();
        }
    }

    [Test]
    public void Messages_round_trip()
    {
        GetStateOfferMessage offerRequest = RoundTrip(new GetStateOfferMessageSerializer(), new GetStateOfferMessage { RequestId = 1, MinNumber = ulong.MaxValue });
        StateOfferMessage offer = RoundTrip(new StateOfferMessageSerializer(), new StateOfferMessage { RequestId = 2, Number = 3, Hash = TestItem.KeccakA, Bytes = long.MaxValue });
        StateOfferMessage none = RoundTrip(new StateOfferMessageSerializer(), new StateOfferMessage { RequestId = 3 });
        GetStateChunkMessage chunkRequest = RoundTrip(new GetStateChunkMessageSerializer(), new GetStateChunkMessage { RequestId = 4, Hash = TestItem.KeccakB, Offset = 1L << 40, Length = ArkivSyncProtocol.MaxChunk });
        StateChunkMessage chunk = RoundTrip(new StateChunkMessageSerializer(), new StateChunkMessage { RequestId = 5, Data = [1, 2, 3] });
        using (Assert.EnterMultipleScope())
        {
            Assert.That((offerRequest.RequestId, offerRequest.MinNumber), Is.EqualTo((1L, ulong.MaxValue)));
            Assert.That((offer.RequestId, offer.Number, offer.Hash, offer.Bytes), Is.EqualTo((2L, 3UL, TestItem.KeccakA, long.MaxValue)));
            Assert.That((none.RequestId, none.Number, none.Bytes), Is.EqualTo((3L, 0UL, 0L)));
            Assert.That((chunkRequest.RequestId, chunkRequest.Hash, chunkRequest.Offset, chunkRequest.Length), Is.EqualTo((4L, TestItem.KeccakB, 1L << 40, ArkivSyncProtocol.MaxChunk)));
            Assert.That((chunk.RequestId, chunk.Data), Is.EqualTo((5L, new byte[] { 1, 2, 3 })));
            Assert.That(() => RoundTrip(new StateChunkMessageSerializer(), new StateChunkMessage { Data = new byte[ArkivSyncProtocol.MaxChunk + 1] }), Throws.InstanceOf<RlpReaderException>());
        }
    }

    private static T RoundTrip<T>(ArkivSyncSerializer<T> serializer, T message) where T : ArkivSyncMessage
    {
        byte[] bytes = new byte[serializer.GetLength(message)];
        serializer.Serialize(bytes, message);
        return serializer.Deserialize(bytes);
    }

    /// <summary>Builds the store of block <paramref name="number"/>'s state beside <paramref name="node"/>'s, as a run does once it has the file.</summary>
    private static void Import(ArkivChain node, int number)
    {
        node.PrepareIncoming();
        File.WriteAllBytes(node.IncomingStateFile, StateOf(number));
        node.ImportState(B(number).Header, new ArkivNativeControl());
    }

    /// <summary>Where the last row of a state file starts: after its magic and version, rows of key length (2), key, value length (4), value.</summary>
    private static int LastRow(byte[] file)
    {
        int row = 5;
        for (int next = row; next < file.Length;)
        {
            row = next;
            next += 2 + System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(next));
            next += 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(next));
        }
        return row;
    }

    /// <summary>A connected peer that speaks <c>arkiv/1</c> and offers a file as the state of a block, unless told otherwise.</summary>
    private sealed class Peer : IArkivSyncPeer
    {
        private readonly byte[] _file;
        private int _offers, _chunks;

        public Peer(PublicKey key, Block block, byte[] file)
        {
            _file = file;
            Offer = new StateOfferMessage { Number = block.Number, Hash = block.Hash!, Bytes = file.Length };
            ISyncPeer connected = Substitute.For<ISyncPeer>();
            connected.Id.Returns(key);
            connected.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out Arg.Any<IArkivSyncPeer>()!).Returns(c =>
            {
                c[1] = this;
                return true;
            });
            Info = new PeerInfo(connected);
        }

        public PeerInfo Info { get; }
        public StateOfferMessage Offer { get; set; }
        public Func<CancellationToken, Task<StateOfferMessage>>? OnOffer { get; set; }
        public Func<long, int, CancellationToken, Task<byte[]>>? OnChunk { get; set; }
        public int Offers => _offers;
        public int Chunks => _chunks;

        public Task<StateOfferMessage> GetStateOffer(ulong minNumber, CancellationToken token)
        {
            Interlocked.Increment(ref _offers);
            Assert.That(minNumber, Is.EqualTo(Pivot + 1));
            return OnOffer?.Invoke(token) ?? Task.FromResult(Offer);
        }

        public Task<byte[]> GetStateChunk(Hash256 hash, long offset, int length, CancellationToken token)
        {
            Interlocked.Increment(ref _chunks);
            return OnChunk?.Invoke(offset, length, token) ?? Task.FromResult(_file.AsSpan((int)offset, length).ToArray());
        }
    }
}
