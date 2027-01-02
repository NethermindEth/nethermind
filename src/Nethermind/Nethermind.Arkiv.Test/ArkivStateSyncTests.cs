// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.State;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// State sync over <c>arkiv/1</c>: a node serves a copy of its GolemDB store, a fresh node installs it only at the block
/// it was taken at, and the wire messages round-trip.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ArkivStateSyncTests
{
    // The install record's key in the arkiv database (ArkivChain.PublishedInstall).
    private static readonly byte[] InstallKey = [0x05, (byte)'S'];

    private string _directory = null!;
    private Dictionary<Hash256, Block> _tree = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-sync-tests-" + Guid.NewGuid().ToString("N"));
        _tree = RabdiFixture.Blocks.ToDictionary(b => b.Hash!);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private ArkivChain Open(string name) => Open(name, new MemDb());

    private ArkivChain Open(string name, IDb db)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        return RabdiFixture.OpenChain(Path.Combine(_directory, name), db, tree).FollowedBy(tree, _tree);
    }

    private static Block B(int number) => RabdiFixture.Blocks[number - 1];

    private static ArkivStoreCopy WaitForCopy(ArkivChain chain, ulong minNumber)
    {
        for (int i = 0; i < 600; i++)
        {
            if (chain.ServedCopy(minNumber) is { } copy) return copy;
            Thread.Sleep(50);
        }
        throw new TimeoutException("no store copy was made");
    }

    /// <summary>What <see cref="ArkivStateSyncRunner"/> does over the wire, read straight from the serving node.</summary>
    private static string Fetch(ArkivChain server, ArkivStoreCopy copy, string directory)
    {
        for (int file = 0; file < copy.Files.Count; file++)
        {
            (string path, long size) = copy.Files[file];
            string target = Path.Combine(directory, path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using FileStream stream = new(target, FileMode.Create);
            for (long offset = 0; offset < size; offset += ArkivSyncProtocol.MaxChunk)
            {
                byte[] chunk = server.ReadServedChunk(copy.Hash, file, offset, ArkivSyncProtocol.MaxChunk)!;
                Assert.That(chunk.Length, Is.EqualTo((int)Math.Min(ArkivSyncProtocol.MaxChunk, size - offset)));
                stream.Write(chunk);
            }
        }
        return directory;
    }

    [Test]
    public void State_sync_from_peers_and_serving_state_are_off_by_default()
    {
        ArkivConfig config = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.AllowUnverifiedStateSync, Is.False);
            Assert.That(config.ServeState, Is.False);
        }
    }

    /// <summary>
    /// Without <see cref="IArkivConfig.AllowUnverifiedStateSync"/> the runner does nothing, even in state sync mode with
    /// no state reported and a trusted peer serving a copy: it ends without asking any peer, fetching or installing.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task Without_the_opt_in_the_runner_asks_no_peer_and_installs_nothing()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        using ArkivChain node = Joiner("node", new MemDb());
        (ulong, Hash256) before = node.Head;
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(node, new ArkivConfig { Enabled = true }, Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store)
            .Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner ended");
            Assert.That(peer.ReceivedCalls(), Is.Empty, "no peer asked");
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing synced");
            Assert.That(node.Head, Is.EqualTo(before), "nothing installed");
        }
    }

    [Test]
    public async Task Unverified_state_sync_trusts_the_authenticated_public_key_not_the_endpoint()
    {
        TrustedNodesManager trustedNodes = new(Path.Combine(_directory, "trusted-nodes.json"), LimboLogs.Instance);
        Enode trusted = new(TestItem.PublicKeyA, IPAddress.Loopback, 30303);
        await trustedNodes.AddAsync(trusted, updateFile: false);

        ISyncPeer sameIdentity = Substitute.For<ISyncPeer>();
        sameIdentity.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30304));
        ISyncPeer sameEndpoint = Substitute.For<ISyncPeer>();
        sameEndpoint.Node.Returns(new Node(TestItem.PublicKeyB, "127.0.0.1", 30303));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ArkivStateSyncRunner.IsTrustedPeer(trustedNodes, sameIdentity), Is.True);
            Assert.That(ArkivStateSyncRunner.IsTrustedPeer(trustedNodes, sameEndpoint), Is.False);
        }
    }

    /// <summary>
    /// The runner's own peer loop. Two arkiv/1 peers on the same endpoint serve the same valid copy and differ only
    /// in their authenticated key; the untrusted one comes first. Only the trusted one is asked for a manifest or a
    /// chunk, and its copy is installed.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_sync_asks_only_the_trusted_peer_and_installs_its_copy()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);

        using ArkivChain node = Open("node");
        // A node records its genesis account trie as its genesis loads; this one has no trie, so an empty one.
        if (node.TrieRootOf(node.GenesisHash) is null) node.MapRoot(node.GenesisHash, Keccak.EmptyTreeHash);
        TrustedNodesManager trustedNodes = new(Path.Combine(_directory, "trusted-nodes.json"), LimboLogs.Instance);
        await trustedNodes.AddAsync(new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303), updateFile: false);
        IArkivSyncPeer untrusted = Serving(server, copy);
        IArkivSyncPeer trusted = Serving(server, copy);
        PeerInfo[] connected = [new(SyncPeer(TestItem.PublicKeyB, untrusted)), new(SyncPeer(TestItem.PublicKeyA, trusted))];
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.InitializedPeers.Returns(connected);
        NodeStorage nodes = new(new MemDb());
        ArkivStateSyncRunner runner = new(
            node,
            new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true },
            new StaticSelector(SyncMode.StateNodes),
            Substitute.For<ISyncProgressResolver>(),
            peers,
            trustedNodes,
            RabdiFixture.BlockTreeOver(_tree),
            nodes,
            Substitute.For<ITreeSyncStore>(),
            Roomy(),
            LimboLogs.Instance,
            Recorded(),
            StateIn(nodes));

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await runner.Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "the trusted peer's copy is installed");
            Assert.That(untrusted.ReceivedCalls(), Is.Empty, "the untrusted peer is never asked");
            Assert.That(trusted.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1));
            Assert.That(trusted.ReceivedCalls().Count(static c => c.GetMethodInfo().Name == nameof(IArkivSyncPeer.GetStoreChunk)), Is.Positive);
        }
    }

    /// <summary>
    /// A copy that cannot be installed is not fetched again from the peer that served it while the copy is unchanged:
    /// peer A offers block 20's copy as block 19's (refused at every install), peer B has no copy on the first poll and
    /// block 20's from the second on. A is downloaded once, and B's copy is installed on the second poll.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_that_failed_is_not_fetched_again_from_its_peer_while_another_trusted_peer_serves_one()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);

        using ArkivChain node = Open("node");
        if (node.TrieRootOf(node.GenesisHash) is null) node.MapRoot(node.GenesisHash, Keccak.EmptyTreeHash);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA, TestItem.PublicKeyB);
        IArkivSyncPeer failing = Substitute.For<IArkivSyncPeer>();
        failing.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StoreManifestMessage { Number = 19, Hash = B(19).Hash!, Files = copy.Files });
        failing.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(c => server.ReadServedChunk(copy.Hash, c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? []);
        IArkivSyncPeer late = Substitute.For<IArkivSyncPeer>();
        late.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StoreManifestMessage(), _ => new StoreManifestMessage { Number = copy.Number, Hash = copy.Hash, Files = copy.Files });
        late.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(c => server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? []);
        ArkivStateSyncRunner runner = Runner(node, new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true },
            Pool(SyncPeer(TestItem.PublicKeyA, failing), SyncPeer(TestItem.PublicKeyB, late)), trustedNodes);

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await runner.Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "the second peer's copy is installed");
            Assert.That(Calls(failing, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(2), "the failing peer is asked at both polls");
            Assert.That(Calls(failing, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)), "and its copy is downloaded once");
        }
    }

    /// <summary>
    /// When a failed copy may be fetched from its peer again: after the retry delay, when the peer names another copy, or
    /// from another peer; only the newest failures are kept.
    /// </summary>
    [Test]
    public void A_failed_copy_waits_out_its_retry_delay_unless_the_peer_or_the_copy_differ()
    {
        ArkivStateSyncRunner.FailedCopies failed = new(TimeSpan.FromMinutes(5), capacity: 2);
        DateTime start = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        StoreManifestMessage copy = Manifest(19, "19", 4096);
        failed.Record(TestItem.PublicKeyA, copy, start);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(19, "19", 4096), start.AddMinutes(4)), Is.True, "the same copy from the same peer");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(19, "19", 8192), start.AddMinutes(4)), Is.False, "the same block with other files");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(19, "other", 4096), start.AddMinutes(4)), Is.False, "another hash");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(20, "19", 4096), start.AddMinutes(4)), Is.False, "another block");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyB, copy, start.AddMinutes(4)), Is.False, "another peer");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, copy, start.AddMinutes(5)), Is.False, "the retry delay has passed");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, copy, start.AddMinutes(4)), Is.False, "and the failure is forgotten");
        }

        failed.Record(TestItem.PublicKeyA, Manifest(1, "1", 1), start);
        failed.Record(TestItem.PublicKeyA, Manifest(2, "2", 1), start);
        failed.Record(TestItem.PublicKeyA, Manifest(1, "1", 1), start.AddSeconds(1));
        failed.Record(TestItem.PublicKeyA, Manifest(3, "3", 1), start.AddSeconds(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(2, "2", 1), start.AddSeconds(3)), Is.False, "the oldest failure is dropped at capacity");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(1, "1", 1), start.AddSeconds(3)), Is.True, "a failure recorded again counts from then");
            Assert.That(failed.IsWaiting(TestItem.PublicKeyA, Manifest(3, "3", 1), start.AddSeconds(3)), Is.True);
        }
    }

    /// <summary>
    /// An empty chunk is what a serving node sends for a request it gave up on (it waited past its deadline while the node
    /// processed a block): the chunk is asked for again, and the copy completes in the same download.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_empty_chunk_is_asked_for_again_within_the_same_download()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);

        using ArkivChain node = Open("node");
        if (node.TrieRootOf(node.GenesisHash) is null) node.MapRoot(node.GenesisHash, Keccak.EmptyTreeHash);
        int file = copy.Files.ToList().FindIndex(static f => f.Size > 0);
        int emptied = 0;
        IArkivSyncPeer peer = Serving(server, copy);
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(c => c.ArgAt<int>(1) == file && c.ArgAt<long>(2) == 0 && Interlocked.Increment(ref emptied) <= 2
                ? []
                : server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? []);
        ArkivStateSyncRunner runner = Runner(node, new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true },
            Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA));

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await runner.Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "one download");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy) + 2), "the emptied chunk asked three times");
        }
    }

    /// <summary>
    /// A transfer given up asks its peer for nothing more: the first peer's copy is two chunks, the first always empty,
    /// the second served or failing. The copy is given up at its third empty reply, or as the second chunk fails while the
    /// first waits to be asked again. That re-ask is dropped, and the unchanged copy is not fetched from the peer at the
    /// next polls (it waits out the retry delay), while both peers are still polled.
    /// </summary>
    [TestCase(false, 3, TestName = "A_transfer_given_up_asks_its_peer_for_nothing_more(three empty replies)")]
    [TestCase(true, 1, TestName = "A_transfer_given_up_asks_its_peer_for_nothing_more(a chunk fails while one waits to be asked again)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_transfer_given_up_asks_its_peer_for_nothing_more(bool secondChunkFails, int firstChunkAsked)
    {
        using ArkivChain node = Open("node");
        int firstChunk = 0;
        IArkivSyncPeer first = Substitute.For<IArkivSyncPeer>();
        first.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(new StoreManifestMessage { Number = 20, Hash = B(20).Hash!, Files = [("mdbx.dat", ArkivSyncProtocol.MaxChunk + 1L)] });
        first.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(c =>
            {
                if (c.ArgAt<long>(2) != 0)
                    return secondChunkFails ? Task.FromException<byte[]>(new IOException("the transfer broke off")) : Task.FromResult(new byte[c.ArgAt<int>(3)]);
                Interlocked.Increment(ref firstChunk);
                return Task.FromResult(Array.Empty<byte>());
            });
        IArkivSyncPeer second = Substitute.For<IArkivSyncPeer>();
        second.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(new StoreManifestMessage());
        ArkivStateSyncRunner runner = Runner(node, Joining(),
            Pool(SyncPeer(TestItem.PublicKeyA, first), SyncPeer(TestItem.PublicKeyB, second)), await Trusting(TestItem.PublicKeyA, TestItem.PublicKeyB));

        // Two polls after the one that gave the copy up: past a pending re-ask (two seconds) and into the next poll.
        await RunUntil(runner, () => Calls(second, nameof(IArkivSyncPeer.GetStoreManifest)) >= 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Volatile.Read(ref firstChunk), Is.EqualTo(firstChunkAsked), "the first chunk is asked for only within the transfer that gave it up");
            Assert.That(Calls(first, nameof(IArkivSyncPeer.GetStoreManifest)), Is.GreaterThanOrEqualTo(3), "the first peer is still polled");
        }
    }

    [TestCase(0L)]
    [TestCase(-1L)]
    public void A_state_sync_limit_that_admits_no_copy_is_refused_before_any_peer_is_asked(long limit)
    {
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        // Refused as the runner is made: no chain, peer or file is touched.
        InvalidConfigurationException refused = Assert.Throws<InvalidConfigurationException>(() => Runner(null!,
            new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true, MaxStateSyncBytes = limit }, peers, Substitute.For<ITrustedNodesManager>()))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.ExitCode, Is.EqualTo(ExitCodes.ForbiddenOptionValue));
            Assert.That(refused.Message, Does.Contain($"Arkiv.MaxStateSyncBytes={limit}").And.Contain("Arkiv.AllowUnverifiedStateSync=true"));
            Assert.That(peers.ReceivedCalls(), Is.Empty);
            // Without state sync from peers the limit is never used.
            Assert.That(() => Runner(null!, new ArkivConfig { Enabled = true, MaxStateSyncBytes = limit }, peers, Substitute.For<ITrustedNodesManager>()), Throws.Nothing);
        }
    }

    /// <summary>A positive limit starts the runner, and a copy larger than it is still refused before any chunk is asked for.</summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_positive_state_sync_limit_starts_and_still_refuses_a_larger_copy()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);

        using ArkivChain node = Open("node");
        IArkivSyncPeer peer = Serving(server, copy);
        ArkivStateSyncRunner runner = Runner(node, new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true, MaxStateSyncBytes = 1 },
            Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA));

        // The runner is stopped once it has asked for a manifest again: the round that refused the copy has ended, and
        // any chunk it asked for has been asked.
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(1));
        Task run = runner.Run(stop.Token);
        while (!run.IsCompleted && !stop.IsCancellationRequested && Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) < 2) await Task.Delay(10);
        stop.Cancel();
        await run;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.GreaterThanOrEqualTo(2), "asked again after the refusal");
            Assert.That(node.Head.Number, Is.Zero, "nothing installed");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Positive);
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero);
        }
    }

    /// <summary>
    /// A copy of a block the node knows but does not follow (a sibling of the block it follows at that height) is not
    /// fetched; once the chain the node follows moves to that block, the same copy is fetched and installed, and the node
    /// finishes syncing from it.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_of_a_block_the_node_does_not_follow_is_fetched_only_once_the_node_follows_it()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 tip = sibling.Hash!;
        using ArkivChain node = Joiner("node", new MemDb(), () => tip);
        IArkivSyncPeer peer = Serving(server, copy);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store);

        await RunUntil(runner, () => Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) >= 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "the copy of the sibling the node does not follow is not fetched");
            Assert.That(node.Head.Number, Is.Zero);
        }

        tip = B(20).Hash!;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        await runner.Run(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)));
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            Assert.That(node.PublishedInstall, Is.Null, "finished");
        }
    }

    /// <summary>
    /// The chain the node follows moves off the copy's block while the copy downloads: the install refuses it and the
    /// store is not replaced. That is not held against the copy: once the node follows its block again, the same peer's
    /// copy is fetched again and installed.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_forkchoice_change_during_the_download_keeps_the_copy_from_being_installed()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 tip = B(20).Hash!;
        using ArkivChain node = Joiner("node", new MemDb(), () => tip);
        IArkivSyncPeer peer = Serving(server, copy);
        bool switched = false;
        peer.When(static p => p.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()))
            .Do(_ =>
            {
                if (switched) return;
                switched = true;
                tip = sibling.Hash!;
            });
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store);

        await RunUntil(runner, () => Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) >= 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)), "downloaded once");
            Assert.That(node.Head.Number, Is.Zero, "not installed");
            Assert.That(node.TrieRootOf(B(20).Hash), Is.Null);
            Assert.That(node.PublishedInstall, Is.Null);
            Assert.That(store.ReceivedCalls(), Is.Empty);
        }

        tip = B(20).Hash!;
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        await runner.Run(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished: the copy was not held against its peer");
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(2 * Chunks(copy)));
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
        }
    }

    /// <summary>
    /// The chain the node follows moves off the copy's block after the install published it: the store stays, but the
    /// node does not finish syncing from it, and asks its peers for a copy of a block on the chain it now follows. Once
    /// the block is followed again, the node finishes syncing from the published store without fetching it again.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_forkchoice_change_after_publication_keeps_the_node_from_finishing_on_the_store()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        MemDb db = new();
        bool leaveOncePublished = true;
        // The forkchoice change lands as soon as the install is published (its record written), before anything else runs.
        using ArkivChain node = Joiner("node", db, () => leaveOncePublished && db[InstallKey] is not null ? sibling.Hash : B(20).Hash);
        IArkivSyncPeer peer = Serving(server, copy);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store);

        await RunUntil(runner, () => Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) >= 2);
        (ulong, Hash256, Hash256)? published = (20UL, B(20).Hash!, node.TrieRootOf(B(20).Hash)!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "the published store stays");
            Assert.That(node.PublishedInstall, Is.EqualTo(published), "not finished");
            Assert.That(store.ReceivedCalls(), Is.Empty, "the sync store is not finalized");
        }

        leaveOncePublished = false;
        int manifests = Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest));
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        await runner.Run(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            Assert.That(node.PublishedInstall, Is.Null, "finished");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(manifests), "without asking a peer");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)), "or fetching the copy again");
        }
    }

    /// <summary>
    /// The node stops after the install was published, before it finished syncing from it (the stop point: the sync
    /// store's finalization). At the next start the runner finishes it without asking any peer: it finalizes the sync
    /// store at the installed block and drops the install record, also when the node already reports full state at the
    /// installed block. When the block's header is not known yet at that start, nothing is fetched until it is, and the
    /// install is still finished then: when the node reports full state at an earlier block, and outside state sync mode.
    /// </summary>
    [TestCase(true, 0UL, SyncMode.StateNodes, TestName = "An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(header known)")]
    [TestCase(false, 0UL, SyncMode.StateNodes, TestName = "An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(header known later)")]
    [TestCase(true, 20UL, SyncMode.StateNodes, TestName = "An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(full state reported)")]
    [TestCase(false, 1UL, SyncMode.StateNodes, TestName = "An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(header known later, earlier full state reported)")]
    [TestCase(false, 0UL, SyncMode.Full, TestName = "An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(header known later, outside state sync mode)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(bool headerKnownAtStart, ulong fullState, SyncMode mode)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(peer, trustedNodes);

        using ArkivChain restarted = Open("node", db);
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        bool headerKnown = headerKnownAtStart;
        int headerAsks = 0;
        tree.FindHeader(Arg.Is<Hash256>(static h => h == B(20).Hash), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(_ =>
        {
            Interlocked.Increment(ref headerAsks);
            return Volatile.Read(ref headerKnown) ? B(20).Header : null;
        });
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        // The local trie's root is mapped at the installed block, so the node can report full state there, or at an
        // earlier block it holds the trie of.
        progress.FindBestFullState().Returns(fullState);
        ArkivStateSyncRunner runner = Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, tree, store, progress, mode);

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        Task run = runner.Run(timeout.Token);
        if (!headerKnownAtStart)
        {
            // The runner has looked for the header three times: twice it went round its wait, and anything it does
            // instead of waiting in a round it has done.
            while (!run.IsCompleted && !timeout.IsCancellationRequested && Volatile.Read(ref headerAsks) < 3) await Task.Delay(10);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Volatile.Read(ref headerAsks), Is.GreaterThanOrEqualTo(3), "looks for the header again");
                Assert.That(run.IsCompleted, Is.False, "waits for the header");
                Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "and asks no peer meanwhile");
                Assert.That(store.ReceivedCalls(), Is.Empty);
            }
            Volatile.Write(ref headerKnown, true);
        }
        await run;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            Assert.That(restarted.PublishedInstall, Is.Null, "finished");
            Assert.That(restarted.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "no peer asked after the stop");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)), "and nothing fetched again");
        }
    }

    /// <summary>The form with a flag for full state reported at the installed block, in state sync mode, kept for its callers.</summary>
    public Task An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(bool headerKnownAtStart, bool fullStateReported) =>
        An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download(headerKnownAtStart, fullStateReported ? 20UL : 0UL, SyncMode.StateNodes);

    /// <summary>
    /// The node stops after the install was published, and the block is not on the chain the node follows when it starts
    /// again: it does not finish syncing from that store, and asks its peers for a copy of a block on that chain, also
    /// when it reports full state at an earlier block (that state is not the store's).
    /// </summary>
    [TestCase(false, TestName = "An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished(no earlier state)")]
    [TestCase(true, TestName = "An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished(earlier full state reported)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished(bool earlierState)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(peer, trustedNodes);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;

        using ArkivChain restarted = Joiner("node", db, () => sibling.Hash);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(earlierState ? 1UL : 0UL);
        ArkivStateSyncRunner runner = Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, progress);
        await RunUntil(runner, () => Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) >= 3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.ReceivedCalls(), Is.Empty, "not finished on a block the node does not follow");
            Assert.That(restarted.Head, Is.EqualTo((20UL, B(20).Hash)), "the store stays until a copy replaces it");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)), "the peer's copy of that block is not fetched again");
        }
    }

    /// <summary>The form that reports no earlier full state, kept for its callers.</summary>
    public Task An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished() =>
        An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished(earlierState: false);

    /// <summary>The forms of the two resume tests above that their callers knew stay callable.</summary>
    [Test]
    public void The_earlier_forms_of_the_resume_tests_stay_callable()
    {
        Func<bool, bool, Task> fullStateFlag = An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download;
        Func<Task> noEarlierState = An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished;
        // Checked as values: Assert.That runs a delegate without parameters it is given as the code under test.
        Delegate[] forms = [fullStateFlag, noEarlierState];
        Assert.That(forms, Has.All.Not.Null);
    }

    /// <summary>
    /// The node stops after the install was published; at the next start the block is not on the chain the node follows,
    /// and the node is not in state sync mode, where a copy would replace the store. The block comes back to that chain
    /// while the node waits for the mode: the install is finished then, outside that mode and without a download.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_install_whose_block_returns_while_the_node_waits_for_state_sync_mode_is_finished()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(peer, trustedNodes);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = sibling.Hash!;

        using ArkivChain restarted = Joiner("node", db, () => followed);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(1UL);
        ArkivStateSyncRunner runner = Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, progress, SyncMode.Full);

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        Task run = runner.Run(timeout.Token);
        Assert.That(run.IsCompleted, Is.False, "waits for state sync mode to replace the store");
        followed = B(20).Hash!;
        await run;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            Assert.That(restarted.PublishedInstall, Is.Null, "finished");
            Assert.That(restarted.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "no peer asked after the stop");
        }
    }

    /// <summary>
    /// The node stops after the install was published; at the next start the block is not on the chain the node follows,
    /// and a peer serves a copy of an earlier block, on both chains. The installed block comes back to the followed chain
    /// as that copy downloads: the copy is abandoned part-way and the install finished, its store kept.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_replacement_is_abandoned_and_the_install_finished_when_its_block_is_followed_again()
    {
        using ArkivChain first = ServingAt(20, out ArkivStoreCopy published);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(Serving(first, published), trustedNodes);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = sibling.Hash!;
        using ArkivChain restarted = Joiner("node", db, () => followed);

        using ArkivChain second = Open("another-server");
        for (int n = 1; n <= 10; n++) second.Execute(B(n), commit: true);
        ArkivStoreCopy replacement = WaitForCopy(second, 10);
        IArkivSyncPeer peer = Serving(second, replacement);
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            followed = B(20).Hash!;
            return second.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? [];
        });
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store);

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        await runner.Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            store.DidNotReceive().FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
            Assert.That(restarted.Head, Is.EqualTo((20UL, B(20).Hash)), "the installed store kept");
            Assert.That(restarted.PublishedInstall, Is.Null, "finished");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.LessThan(Chunks(replacement)), "the copy abandoned part-way");
        }
    }

    /// <summary>
    /// A node replacing an install published before a stop leaves state sync mode before a peer offers a copy: nothing is
    /// asked for, fetched or installed while it is out of that mode, and the copy is installed once it is back in it.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task No_copy_is_fetched_or_installed_outside_state_sync_mode()
    {
        using ArkivChain first = ServingAt(20, out ArkivStoreCopy published);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(Serving(first, published), trustedNodes);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        using ArkivChain restarted = Joiner("node", db, () => sibling.Hash);

        using ArkivChain second = Open("another-server");
        for (int n = 1; n <= 10; n++) second.Execute(B(n), commit: true);
        ArkivStoreCopy replacement = WaitForCopy(second, 10);
        IArkivSyncPeer peer = Serving(second, replacement);
        TaskCompletionSource waitingForMode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SettableSelector selector = new(SyncMode.StateNodes, () => waitingForMode.TrySetResult());
        int manifests = 0;
        // The first poll finds no copy, and the node leaves state sync mode meanwhile.
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (++manifests > 1) return new StoreManifestMessage { Number = replacement.Number, Hash = replacement.Hash, Files = replacement.Files };
            selector.Set(SyncMode.Full);
            return new StoreManifestMessage();
        });
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector);

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        Task run = runner.Run(timeout.Token);
        try
        {
            await waitingForMode.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(run.IsCompleted, Is.False, "waits for state sync mode");
                Assert.That(manifests, Is.EqualTo(1), "no peer asked outside it");
                Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing fetched");
                Assert.That(restarted.Head, Is.EqualTo((20UL, B(20).Hash)), "the store stays");
                Assert.That(store.ReceivedCalls(), Is.Empty);
            }

            selector.Set(SyncMode.StateNodes);
            await run;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
                store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
                Assert.That(restarted.Head, Is.EqualTo((10UL, B(10).Hash)), "the copy replaced the store back in state sync mode");
            }
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    /// <summary>
    /// The node leaves state sync mode as a copy downloads, whether it replaces an install published before a stop or the
    /// node is joining: the copy is abandoned part-way and nothing is installed, and it is fetched and installed once the
    /// node is back in that mode.
    /// </summary>
    [TestCase(true, TestName = "A_copy_being_fetched_is_abandoned_when_the_node_leaves_state_sync_mode(replacing an install)")]
    [TestCase(false, TestName = "A_copy_being_fetched_is_abandoned_when_the_node_leaves_state_sync_mode(joining)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_being_fetched_is_abandoned_when_the_node_leaves_state_sync_mode(bool replacing)
    {
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = new();
        if (replacing)
        {
            using ArkivChain first = ServingAt(20, out ArkivStoreCopy published);
            db = await InstallAndStop(Serving(first, published), trustedNodes);
        }
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        using ArkivChain node = Joiner("node", db, () => sibling.Hash);
        (ulong, Hash256) before = node.Head;

        using ArkivChain server = Open("another-server");
        for (int n = 1; n <= 10; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 10);
        IArkivSyncPeer peer = Serving(server, copy);
        TaskCompletionSource waitingForMode = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SettableSelector selector = new(SyncMode.StateNodes, () => waitingForMode.TrySetResult());
        int chunks = 0;
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            if (Interlocked.Increment(ref chunks) == 1) selector.Set(SyncMode.Full);
            return server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? [];
        });
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector);

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        Task run = runner.Run(timeout.Token);
        try
        {
            await waitingForMode.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(run.IsCompleted, Is.False, "waits for state sync mode");
                Assert.That(Volatile.Read(ref chunks), Is.LessThan(Chunks(copy)), "the copy abandoned part-way");
                Assert.That(node.Head, Is.EqualTo(before), "nothing installed");
                Assert.That(store.ReceivedCalls(), Is.Empty);
            }

            selector.Set(SyncMode.StateNodes);
            await run;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
                store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
                Assert.That(node.Head, Is.EqualTo((10UL, B(10).Hash)), "installed back in state sync mode");
            }
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    /// <summary>
    /// A joining node installs a peer's copy of block 20 while its headers move on. The full-state finder the node is
    /// composed with, which sync mode selection, the block downloader and the runner ask, reports the installed block
    /// however far past it the best known header is, so the node leaves state sync and executes from the next block; a
    /// cold search of Nethermind's own finder checks 128 headers down from the head and from the best known header. The
    /// block is not reported once the node follows another block at its height, or when the node does not hold its local
    /// trie.
    /// </summary>
    [TestCase(127, true, true, 20UL, TestName = "An_installed_store_is_full_state_however_far_past_it_the_headers_are(127 blocks)")]
    [TestCase(300, true, true, 20UL, TestName = "An_installed_store_is_full_state_however_far_past_it_the_headers_are(300 blocks)")]
    [TestCase(300, false, true, 0UL, TestName = "An_installed_store_is_full_state_however_far_past_it_the_headers_are(300 blocks, its block no longer followed)")]
    [TestCase(300, true, false, 0UL, TestName = "An_installed_store_is_full_state_however_far_past_it_the_headers_are(300 blocks, no local trie)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_installed_store_is_full_state_however_far_past_it_the_headers_are(int distance, bool followed, bool trieHeld, ulong expected)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 tip = B(20 + distance).Hash!;
        using ArkivChain node = Joiner("node", new MemDb(), () => tip);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), trustedNodes).Run(timeout.Token);
        Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "installed");
        if (!followed) tip = sibling.Hash!;

        using IContainer composed = Composed(node, LocalTrie(node, trieHeld), B(20 + distance));
        Assert.That(composed.Resolve<IFullStateFinder>().FindBestFullState(), Is.EqualTo(expected));
    }

    /// <summary>
    /// A node that installed a peer's copy of block 20 and finished syncing from it starts again with its best known
    /// header 300 blocks past that block. The runner, asking the full-state finder the node is composed with, finds the
    /// store's state and fetches nothing; a finder that does not see the store would have every start fetch the same copy
    /// again.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_start_far_past_an_installed_store_fetches_no_copy_again()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = new();
        using (ArkivChain node = Joiner("node", db))
        {
            using CancellationTokenSource first = new(TimeSpan.FromMinutes(2));
            await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes).Run(first.Token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "installed");
                Assert.That(node.PublishedInstall, Is.Null, "finished");
            }
        }
        int manifests = Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest));

        using ArkivChain restarted = Joiner("node", db);
        using IContainer composed = Composed(restarted, LocalTrie(restarted, held: true), B(320));
        IFullStateFinder finder = composed.Resolve<IFullStateFinder>();
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(_ => finder.FindBestFullState());
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, progress).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(manifests), "no peer asked after the start");
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing synced again");
            Assert.That(restarted.Head, Is.EqualTo((20UL, B(20).Hash)));
        }
    }

    /// <summary>
    /// The node stops after the install of block 20 was published, and at the next start follows block 20's sibling, so
    /// a peer's copy of block 10, on both chains, replaces the store. As the replacement publishes, after the stores were
    /// swapped and as the followed chain is looked up a last time, the installed block is followed again, or the node
    /// leaves state sync mode: the swap is rolled back, and the install is finished, or kept while the node waits for
    /// that mode. Unchanged, the replacement is published and finished. A full-state lookup made meanwhile gets the stock
    /// answer, not the block of the store being replaced, which it reports again once the swap is rolled back.
    /// </summary>
    [TestCase("returns", TestName = "A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted(installed block followed again)")]
    [TestCase("leaves", TestName = "A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted(node leaves state sync mode)")]
    [TestCase("unchanged", TestName = "A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted(unchanged)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted(string change)
    {
        using ArkivChain first = ServingAt(20, out ArkivStoreCopy published);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(Serving(first, published), trustedNodes);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = sibling.Hash!;
        SettableSelector selector = new(SyncMode.StateNodes);
        ArkivChain? swapping = null;
        IFullStateFinder? finder = null;
        bool swapped = false;
        Hash256? openAtLookup = null;
        ulong? foundAtLookup = null;
        using ArkivChain node = Joiner("node", db, () =>
        {
            // The first lookup of the followed chain once the stores are swapped is the publication's last.
            if (!swapped && swapping is not null && Directory.Exists(swapping.StoreDirectory + ".restore-backup"))
            {
                swapped = true;
                if (change == "returns") followed = B(20).Hash!;
                if (change == "leaves") selector.Set(SyncMode.Full);
                openAtLookup = NativeTag(swapping);
                Task<ulong> lookup = Task.Run(() => finder!.FindBestFullState());
                foundAtLookup = lookup.Wait(TimeSpan.FromSeconds(5)) ? lookup.Result : null;
            }
            return followed;
        });
        finder = Finder(node);
        Assert.That(finder.FindBestFullState(), Is.Zero, "the installed block is not followed");
        swapping = node;

        using ArkivChain second = Open("another-server");
        for (int n = 1; n <= 10; n++) second.Execute(B(n), commit: true);
        IArkivSyncPeer peer = Serving(second, WaitForCopy(second, 10));
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector);

        string backup = node.StoreDirectory + ".restore-backup";
        if (change == "leaves")
        {
            // Out of state sync mode the runner waits for it: stopped once the swap is rolled back or published.
            await RunUntil(runner, () => swapped && !Directory.Exists(backup));
            // The installed block followed again, for the finder to show whether the installed store is reported.
            followed = B(20).Hash!;
        }
        else
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
            await runner.Run(timeout.Token);
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(swapped, Is.True, "the followed chain looked up after the swap");
            Assert.That(openAtLookup, Is.EqualTo(B(10).Hash), "the replacement was the open store then");
            Assert.That(foundAtLookup, Is.Zero, "the stock answer while the stores are swapped");
            if (change == "unchanged")
            {
                store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
                Assert.That(node.Head, Is.EqualTo((10UL, B(10).Hash)), "the replacement published");
                Assert.That(NativeTag(node), Is.EqualTo(B(10).Hash));
            }
            else
            {
                Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "the swap rolled back");
                Assert.That(NativeTag(node), Is.EqualTo(B(20).Hash));
                Assert.That(finder.FindBestFullState(), Is.EqualTo(20UL), "the installed store reported again, its block followed");
                store.DidNotReceive().FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
            }
            if (change == "returns")
            {
                store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
                Assert.That(node.PublishedInstall, Is.Null, "the install finished");
            }
            if (change == "leaves")
            {
                Assert.That(store.ReceivedCalls(), Is.Empty, "nothing finished outside state sync mode");
                Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install kept for the mode to come back");
            }
        }
    }

    /// <summary>
    /// As <see cref="A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted"/>, with the change made while
    /// the publication scans the entity archive, after the stores were swapped and before the followed chain is looked
    /// up a last time. The replacement's own block leaving the followed chain then rolls the swap back too, and the
    /// install is kept, unfinished.
    /// </summary>
    [TestCase("returns", TestName = "A_change_during_a_replacement_s_archive_scan_is_seen_by_its_publication(installed block followed again)")]
    [TestCase("leaves", TestName = "A_change_during_a_replacement_s_archive_scan_is_seen_by_its_publication(node leaves state sync mode)")]
    [TestCase("left", TestName = "A_change_during_a_replacement_s_archive_scan_is_seen_by_its_publication(replacement's block no longer followed)")]
    [TestCase("unchanged", TestName = "A_change_during_a_replacement_s_archive_scan_is_seen_by_its_publication(unchanged)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_change_during_a_replacement_s_archive_scan_is_seen_by_its_publication(string change)
    {
        using ArkivChain first = ServingAt(20, out ArkivStoreCopy published);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        ScannedDb db = new();
        await InstallAndStop(Serving(first, published), trustedNodes, db);
        Block sibling = RabdiFixture.Sibling(B(20));
        Block offChain = RabdiFixture.Sibling(B(9));
        _tree[sibling.Hash!] = sibling;
        _tree[offChain.Hash!] = offChain;
        Hash256 followed = sibling.Hash!;
        SettableSelector selector = new(SyncMode.StateNodes);
        using ArkivChain node = Joiner("node", db, () => Volatile.Read(ref followed));
        IFullStateFinder finder = Finder(node);

        using ArkivChain second = Open("another-server");
        for (int n = 1; n <= 10; n++) second.Execute(B(n), commit: true);
        IArkivSyncPeer peer = Serving(second, WaitForCopy(second, 10));
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector);
        TaskCompletionSource scanning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim resume = new();
        db.AtScan = () =>
        {
            if (!Directory.Exists(node.StoreDirectory + ".restore-backup")) return;
            db.AtScan = null;
            scanning.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("the test did not resume the archive scan");
        };

        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(1));
        Task run = Task.Run(() => runner.Run(stop.Token));
        try
        {
            await scanning.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Hash256 open = NativeTag(node);
            if (change == "returns") Volatile.Write(ref followed, B(20).Hash!);
            if (change == "left") Volatile.Write(ref followed, offChain.Hash!);
            if (change == "leaves") selector.Set(SyncMode.Full);
            ulong found = finder.FindBestFullState();
            resume.Set();
            if (change is "leaves" or "left")
            {
                // The runner waits for state sync mode, or for a copy of a block on the chain: stopped once the swap is
                // rolled back or published.
                Assert.That(() => !Directory.Exists(node.StoreDirectory + ".restore-backup") || run.IsCompleted, Is.True.After(60_000, 50));
                await stop.CancelAsync();
            }
            await run;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(open, Is.EqualTo(B(10).Hash), "the replacement was the open store during the scan");
                Assert.That(found, Is.Zero, "the stock answer while the stores are swapped");
                if (change == "unchanged")
                {
                    Assert.That(stop.IsCancellationRequested, Is.False, "the runner finished");
                    store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
                    Assert.That(node.Head, Is.EqualTo((10UL, B(10).Hash)), "the replacement published");
                }
                else
                {
                    Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "the swap rolled back");
                    Assert.That(NativeTag(node), Is.EqualTo(B(20).Hash));
                    store.DidNotReceive().FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(10).Hash));
                }
                if (change == "returns")
                {
                    Assert.That(stop.IsCancellationRequested, Is.False, "the runner finished");
                    store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
                    Assert.That(node.PublishedInstall, Is.Null, "the install finished");
                }
                if (change is "leaves" or "left")
                {
                    Assert.That(store.ReceivedCalls(), Is.Empty, "nothing finished");
                    Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install kept");
                }
            }
        }
        finally
        {
            resume.Set();
            await stop.CancelAsync();
            await run;
        }
    }

    /// <summary>
    /// A node that installed a peer's copy of block 20 and finished syncing from it starts again, its best known header
    /// 300 blocks past that block, on the installed store or on another store an operator put at that location (one at a
    /// sibling of block 10). The installed store is reported as full state, and nothing is fetched; the other store is
    /// not, though the arkiv database and the local trie are the install's: the stock answer stands, and the peer's copy
    /// is fetched and installed again.
    /// </summary>
    [TestCase(true, TestName = "A_start_on_another_store_than_the_installed_copy_does_not_report_its_block(installed store)")]
    [TestCase(false, TestName = "A_start_on_another_store_than_the_installed_copy_does_not_report_its_block(another store)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_start_on_another_store_than_the_installed_copy_does_not_report_its_block(bool installedStore)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = new();
        using (ArkivChain node = Joiner("node", db))
        {
            using CancellationTokenSource first = new(TimeSpan.FromMinutes(2));
            await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes).Run(first.Token);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "installed");
                Assert.That(node.PublishedInstall, Is.Null, "finished");
            }
        }
        Block other = RabdiFixture.Sibling(B(10));
        _tree[other.Hash!] = other;
        using (ArkivChain elsewhere = Open("other"))
        {
            for (int n = 1; n < 10; n++) elsewhere.Execute(B(n), commit: true);
            elsewhere.Execute(other, commit: true);
            Assert.That(NativeTag(elsewhere), Is.EqualTo(other.Hash));
        }
        int manifests = Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest));

        using ArkivChain restarted = Joiner(installedStore ? "node" : "other", db, () => B(20).Hash);
        using IContainer composed = Composed(restarted, LocalTrie(restarted, held: true), B(320));
        IFullStateFinder finder = composed.Resolve<IFullStateFinder>();
        ulong found = finder.FindBestFullState();
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(_ => finder.FindBestFullState());
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, progress).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            Assert.That(found, Is.EqualTo(installedStore ? 20UL : 0UL));
            if (installedStore)
            {
                Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(manifests), "no peer asked after the start");
                Assert.That(store.ReceivedCalls(), Is.Empty, "nothing synced again");
            }
            else
            {
                Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.GreaterThan(manifests), "the peer asked again");
                store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            }
            Assert.That(NativeTag(restarted), Is.EqualTo(B(20).Hash), "the installed copy is the store");
            Assert.That(finder.FindBestFullState(), Is.EqualTo(20UL));
        }
    }

    /// <summary>
    /// A node that executed blocks 1 to 20 itself, its head block 0 and its best known header 300 blocks past block 20,
    /// gets the stock finder's answer from the plugin's: only a peer's installed copy is reported past it.
    /// </summary>
    [Test]
    public void A_store_the_node_executed_itself_is_left_to_the_stock_finder()
    {
        using ArkivChain node = Joiner("node", new MemDb());
        for (int n = 1; n <= 20; n++) node.Execute(B(n), commit: true);
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        BlockHeader genesis = tree.FindHeader(RabdiFixture.GenesisHash, BlockTreeLookupOptions.None)!;
        tree.Head.Returns(new Block(genesis));
        tree.BestSuggestedHeader.Returns(B(320).Header);
        IStateReader reader = Substitute.For<IStateReader>();
        reader.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(c => c.Arg<BlockHeader?>()?.Hash == B(20).Hash);
        FullStateFinder stock = new(tree, reader);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(new ArkivFullStateFinder(stock, node, tree, reader).FindBestFullState(), Is.EqualTo(stock.FindBestFullState()).And.Zero);
        }
    }

    /// <summary>
    /// When the stock answer is the store's block, the plugin's finder returns it without allocating, whether the node
    /// executed that block itself or installed a peer's copy of it.
    /// </summary>
    [TestCase(false, TestName = "The_full_state_finder_allocates_nothing_when_the_stock_answer_is_current(executed store)")]
    [TestCase(true, TestName = "The_full_state_finder_allocates_nothing_when_the_stock_answer_is_current(installed store)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task The_full_state_finder_allocates_nothing_when_the_stock_answer_is_current(bool installed)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        using ArkivChain node = Joiner("node", new MemDb());
        if (installed)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
            await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
        }
        else
        {
            for (int n = 1; n <= 20; n++) node.Execute(B(n), commit: true);
        }
        Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)));

        ArkivFullStateFinder finder = new(new FixedAnswer(20), node, RabdiFixture.BlockTreeOver(_tree), Substitute.For<IStateReader>());
        ulong found = 0;
        for (int i = 0; i < 1_000; i++) found += finder.FindBestFullState();
        ulong other = 0;
        long allocated = AllocationWindows.Fewest(() =>
        {
            for (int i = 0; i < 10_000; i++)
            {
                if (finder.FindBestFullState() != 20) other++;
            }
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(1_000UL * 20));
            Assert.That(other, Is.Zero, "every measured answer is block 20");
            Assert.That(allocated, Is.Zero);
        }
    }

    /// <summary>
    /// Once a node that installed a peer's copy of block 20 executes block 21 on it, the plugin's finder leaves the answer
    /// to the stock finder, here none: block 20 is no longer the store's.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_installed_block_the_node_executed_past_is_left_to_the_stock_finder()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        using ArkivChain node = Joiner("node", new MemDb());
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
        IFullStateFinder finder = Finder(node);
        Assert.That(finder.FindBestFullState(), Is.EqualTo(20UL), "the installed store");

        node.Execute(B(21), commit: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head, Is.EqualTo((21UL, B(21).Hash)));
            Assert.That(finder.FindBestFullState(), Is.Zero);
        }
    }

    /// <summary>
    /// The installed store closes while the plugin's finder looks at its block, here as the node's state for it is looked
    /// up: the block is not reported, as its store is no longer the open one.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_installed_store_closed_while_the_finder_looks_is_not_reported()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        using ArkivChain node = Joiner("node", new MemDb());
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
        bool close = false;
        Hash256 installedRoot = node.TrieRootOf(B(20).Hash)!;
        IStateReader trie = Substitute.For<IStateReader>();
        trie.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(c =>
        {
            if (close) node.Dispose();
            return c.Arg<BlockHeader?>()?.StateRoot == installedRoot;
        });
        IStateReader reader = new ArkivStateReader(trie, new ArkivRoots(node));
        ArkivFullStateFinder finder = new(new FixedAnswer(0), node, RabdiFixture.BlockTreeOver(_tree), reader);
        Assert.That(finder.FindBestFullState(), Is.EqualTo(20UL), "the installed store");

        close = true;
        Assert.That(finder.FindBestFullState(), Is.Zero);
    }

    /// <summary>
    /// A copy is asked for, and while its chunks arrive the node leaves state sync mode, processes a block on its store,
    /// and comes back to that mode before the next check. With an install published at block 20 whose block left the
    /// chain (a copy of block 10 replaces it), the chain returns to block 20 and the node processes block 21; without an
    /// install, the node processes block 1 instead of a copy of block 20. The copy is not taken: the node keeps the head
    /// it processed, which the finder now reports as state, and state sync ends without asking again. Where the finder
    /// reports no state, the node asks again, and the older copy is not taken back along the chain it follows either.
    /// </summary>
    [TestCase(true, true, TestName = "A_copy_is_not_taken_once_the_store_it_would_replace_moved_on(install replaced, its chain returned)")]
    [TestCase(false, true, TestName = "A_copy_is_not_taken_once_the_store_it_would_replace_moved_on(no install)")]
    [TestCase(true, false, TestName = "A_copy_is_not_taken_once_the_store_it_would_replace_moved_on(install replaced, its chain returned, no state reported)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_is_not_taken_once_the_store_it_would_replace_moved_on(bool replacing, bool stateReported)
    {
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = sibling.Hash!;
        MemDb db = new();
        if (replacing)
        {
            using ArkivChain first = ServingAt(20, out ArkivStoreCopy published);
            db = await InstallAndStop(Serving(first, published), trustedNodes);
        }
        else
        {
            followed = B(20).Hash!;
        }
        SettableSelector selector = new(SyncMode.StateNodes);
        using ArkivChain node = Joiner("node", db, () => Volatile.Read(ref followed));
        Block processed = replacing ? B(21) : B(1);
        using ArkivChain second = Open("another-server");
        ulong offered = replacing ? 10UL : 20UL;
        for (int n = 1; n <= (int)offered; n++) second.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(second, offered);
        IArkivSyncPeer peer = Serving(second, copy);
        bool moved = false;
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            if (!moved)
            {
                moved = true;
                selector.Set(SyncMode.Full);
                Volatile.Write(ref followed, B(21).Hash!);
                node.Execute(processed, commit: true);
                selector.Set(SyncMode.StateNodes);
            }
            return second.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? [];
        });
        // Nethermind's finder reports the state of a block the node processed.
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(_ => stateReported && node.Head.Hash == processed.Hash ? processed.Number : 0UL);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(stateReported ? 30 : 4));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector, progress).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(moved, Is.True, "the node processed a block as the copy arrived");
            Assert.That(timeout.IsCancellationRequested, Is.Not.EqualTo(stateReported), "the runner ended on its own only with state reported");
            Assert.That(node.Head, Is.EqualTo((processed.Number, processed.Hash)), "the processed block kept");
            Assert.That(NativeTag(node), Is.EqualTo(processed.Hash));
            if (stateReported) Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "not asked again");
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing finished from a copy");
        }
    }

    /// <summary>
    /// The node's store is at block 20, executed by the node or installed from a copy and finished, while the node follows
    /// a sibling of block 20: a copy of block 10 is asked for. The node then follows block 20 again, as the copy's first
    /// chunk arrives or as its manifest does. The copy is not taken back along that chain: the store stays at block 20
    /// and nothing is finished from a copy. With block 20 reported as state, state sync ends without asking again;
    /// without it, the node asks again, and the copy is not taken either.
    /// </summary>
    [TestCase("executed", "chunk", true, TestName = "A_copy_below_a_store_followed_again_is_not_taken(executed store, as a chunk arrives)")]
    [TestCase("installed", "chunk", true, TestName = "A_copy_below_a_store_followed_again_is_not_taken(finished install, as a chunk arrives)")]
    [TestCase("installed", "chunk", false, TestName = "A_copy_below_a_store_followed_again_is_not_taken(finished install, as a chunk arrives, no state reported)")]
    [TestCase("executed", "manifest", true, TestName = "A_copy_below_a_store_followed_again_is_not_taken(executed store, as the manifest arrives)")]
    [TestCase("installed", "manifest", true, TestName = "A_copy_below_a_store_followed_again_is_not_taken(finished install, as the manifest arrives)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_below_a_store_followed_again_is_not_taken(string kept, string when, bool stateReported)
    {
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        MemDb db = new();
        if (kept == "installed")
        {
            using (ArkivChain first = ServingAt(20, out ArkivStoreCopy published)) db = await InstallAndStop(Serving(first, published), trustedNodes);
            using ArkivChain restarted = Joiner("node", db, () => B(20).Hash);
            using CancellationTokenSource finish = new(TimeSpan.FromSeconds(30));
            await Runner(restarted, Joining(), Pool(), trustedNodes).Run(finish.Token);
            Assert.That(restarted.PublishedInstall, Is.Null, "the install finished");
        }
        Hash256 followed = B(20).Hash!;
        using ArkivChain node = Joiner("node", db, () => Volatile.Read(ref followed));
        if (kept == "executed")
        {
            for (int n = 1; n <= 20; n++) node.Execute(B(n), commit: true);
        }
        Volatile.Write(ref followed, sibling.Hash!);
        using ArkivChain second = Open("another-server");
        for (int n = 1; n <= 10; n++) second.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(second, 10);
        IArkivSyncPeer peer = Serving(second, copy);
        bool returned = false;
        void FollowBlock20Again()
        {
            if (returned) return;
            returned = true;
            Volatile.Write(ref followed, B(20).Hash!);
        }
        if (when == "chunk")
        {
            peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(c =>
            {
                FollowBlock20Again();
                return second.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? [];
            });
        }
        else
        {
            peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                FollowBlock20Again();
                return new StoreManifestMessage { Number = copy.Number, Hash = copy.Hash, Files = copy.Files };
            });
        }
        // Nethermind's finder, or Arkiv's for the installed store, reports block 20 while it is followed.
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(_ => stateReported && node.Head.Hash == B(20).Hash && node.IsCanonical(20, B(20).Hash!) ? 20UL : 0UL);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(stateReported ? 30 : 5));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, progress).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(returned, Is.True, "block 20 followed again as the copy arrived");
            Assert.That(timeout.IsCancellationRequested, Is.Not.EqualTo(stateReported), "the runner ended on its own only with state reported");
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "the store kept at block 20");
            Assert.That(NativeTag(node), Is.EqualTo(B(20).Hash));
            if (stateReported) Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "not asked again");
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing finished from a copy");
        }
    }

    /// <summary>
    /// The node stopped before finishing the install of block 20, and starts with that arkiv database on another store,
    /// put at its location, at block 10. The install's block is followed from the start, or comes back to the chain as
    /// the first chunk of a copy arrives. The only copy offered is of block 15, behind the install's block, or of block
    /// 22, past it. The head recorded for the install names the install, not the open store: the copy replaces that store
    /// and is finished on the first offer, as it is on a store at block 10 with no install recorded.
    /// </summary>
    [TestCase("followed", 15, TestName = "A_copy_below_an_install_that_is_not_the_open_store_replaces_that_store(install followed from the start)")]
    [TestCase("returns", 15, TestName = "A_copy_below_an_install_that_is_not_the_open_store_replaces_that_store(install followed again as a chunk arrives)")]
    [TestCase("followed", 22, TestName = "A_copy_below_an_install_that_is_not_the_open_store_replaces_that_store(copy past the install)")]
    [TestCase("none", 15, TestName = "A_copy_below_an_install_that_is_not_the_open_store_replaces_that_store(no install recorded)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_below_an_install_that_is_not_the_open_store_replaces_that_store(string install, int offer)
    {
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db;
        using (ArkivChain first = ServingAt(20, out ArkivStoreCopy published)) db = await InstallAndStop(Serving(first, published), trustedNodes);
        using (ArkivChain other = Open("another-store"))
        {
            for (int n = 1; n <= 10; n++) other.Execute(B(n), commit: true);
        }
        using ArkivChain server = Open("offering-server");
        for (int n = 1; n <= offer; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, (ulong)offer);
        IArkivSyncPeer peer = Serving(server, copy);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = install == "returns" ? sibling.Hash! : B(22).Hash!;
        if (install == "none") db = new MemDb();
        using ArkivChain node = Joiner(install == "none" ? "store-without-install" : "another-store", db, () => Volatile.Read(ref followed));
        if (install == "none")
        {
            for (int n = 1; n <= 10; n++) node.Execute(B(n), commit: true);
        }
        Assert.That(NativeTag(node), Is.EqualTo(B(10).Hash), "the open store at block 10");
        bool returned = false;
        if (install == "returns")
        {
            peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(c =>
            {
                returned = true;
                Volatile.Write(ref followed, B(22).Hash!);
                return server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? [];
            });
        }
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner ended on its own");
            if (install == "returns") Assert.That(returned, Is.True, "block 20 followed again as the copy arrived");
            Assert.That(node.Head, Is.EqualTo(((ulong)offer, B(offer).Hash)), "the copy installed");
            Assert.That(NativeTag(node), Is.EqualTo(B(offer).Hash));
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "on the first offer");
            Assert.That(store.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(ITreeSyncStore.FinalizeSync) && ((BlockHeader)c.GetArguments()[0]!).Number == (ulong)offer),
                Is.EqualTo(1), "finished at the copy's block");
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and not finished, on the chain this node follows, and the only copy offered is
    /// of block 15. The open store is the install's own, but not checked to be it: closed since a later copy was refused
    /// as it published and putting the install's store back failed on a transient read; closed since the install's own
    /// publication failed to sync and the next read failed; or open with no record of being the installed store (as a
    /// build that kept none leaves it; the install's own store, whose own head is block 20). A closed store is reopened
    /// and checked by the next round, and the install, which still reads as it did, is finished without asking for a
    /// copy; the store with no record keeps block 20 while that block is followed, and the copy of block 15 is not taken.
    /// Another store, whose own head is block 18, is replaced by the copy of block 15.
    /// </summary>
    [TestCase("closed after a refused copy", TestName = "A_copy_below_an_install_replaces_only_a_store_known_to_be_another(closed after a refused copy)")]
    [TestCase("closed after a failed publication", TestName = "A_copy_below_an_install_replaces_only_a_store_known_to_be_another(closed after a failed publication)")]
    [TestCase("no record", TestName = "A_copy_below_an_install_replaces_only_a_store_known_to_be_another(no record of the installed store)")]
    [TestCase("another store", TestName = "A_copy_below_an_install_replaces_only_a_store_known_to_be_another(another store at block 18)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_below_an_install_replaces_only_a_store_known_to_be_another(string open)
    {
        ArkivRootMapTests.RootWriteFailingDb db = new();
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        Hash256 installRoot = Keccak.Compute("the install's trie");
        if (open != "closed after a failed publication")
        {
            using ArkivChain setup = Joiner("installed", db);
            ArkivChain.CopyDirectory(saved.Directory, setup.IncomingStoreDirectory);
            setup.InstallStore(B(20).Header, _ => installRoot);
        }
        if (open == "no record") db.Set([0x05, (byte)'C'], null);
        if (open == "another store")
        {
            using ArkivChain other = Open("another-store");
            for (int n = 1; n <= 18; n++) other.Execute(B(n), commit: true);
        }
        using ArkivChain node = Joiner(open == "another store" ? "another-store" : "installed", db);
        if (open == "closed after a refused copy")
        {
            ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
            Assert.That(() => node.InstallStore(B(20).Header, _ => Keccak.Compute("a refused copy's trie"), ensureWanted: () =>
            {
                db.InsideNextRootRead(() => throw new IOException("transient read"));
                throw new IOException("copy no longer wanted");
            }), Throws.TypeOf<IOException>().With.Message.EqualTo("copy no longer wanted"));
        }
        else if (open == "closed after a failed publication")
        {
            node.StageRoot(B(20).Hash!, Keccak.Compute("an import's trie"));
            ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
            Assert.That(() => node.InstallStore(B(20).Header, _ => installRoot, () => db.InsideNextWalSync(() =>
            {
                db.InsideNextRootRead(() => throw new IOException("transient read"));
                throw new IOException("publication sync");
            })), Throws.TypeOf<IOException>().With.Message.EqualTo("publication sync"));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
            Assert.That(node.InstalledPeerStore, Is.Null, "the open store not checked to be the install's");
            if (open.StartsWith("closed", StringComparison.Ordinal)) Assert.That(node.Handle, Is.Zero, "the store closed");
        }
        using ArkivChain server = Open("offering-server");
        for (int n = 1; n <= 15; n++) server.Execute(B(n), commit: true);
        IArkivSyncPeer peer = Serving(server, WaitForCopy(server, 15));
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        bool kept = open == "no record";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(kept ? 5 : 30));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store).Run(timeout.Token);

        ulong[] finished = store.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ITreeSyncStore.FinalizeSync))
            .Select(c => ((BlockHeader)c.GetArguments()[0]!).Number).ToArray();
        ulong at = open == "another store" ? 15UL : 20UL;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.EqualTo(kept), "the runner ended on its own unless the copy is refused");
            Assert.That(node.Head.Number, Is.EqualTo(at), "the recorded head");
            Assert.That(node.Handle != 0 && NativeTag(node) == B((int)at).Hash, Is.True, "the open store");
            Assert.That(finished, Is.EqualTo(kept ? Array.Empty<ulong>() : new[] { at }), "finished");
            if (open.StartsWith("closed", StringComparison.Ordinal)) Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Zero, "no copy asked for");
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and not finished, on the chain this node follows. A later copy was refused as it
    /// published, and putting the install's store back failed: the store stays closed, and reopening it keeps failing
    /// while the record of the installed store cannot be read. The round cannot tell the store, and asks for a copy of
    /// block 22, past the install. The fault clears as the first chunk arrives, and the install reopens the store and
    /// checks it to be the install's before the stores are swapped: the copy is not installed, the install is decided
    /// again, and the install of block 20, which still reads as it did, is finished.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_asked_for_while_the_store_is_closed_is_not_installed_once_the_store_is_checked_to_be_the_install()
    {
        InstalledStoreReadFailingDb db = new();
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        using (ArkivChain setup = Joiner("installed", db))
        {
            ArkivChain.CopyDirectory(saved.Directory, setup.IncomingStoreDirectory);
            setup.InstallStore(B(20).Header, _ => Keccak.Compute("the install's trie"));
        }
        using ArkivChain node = Joiner("installed", db, () => B(22).Hash!);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        db.Failing = true;
        Assert.That(() => node.InstallStore(B(20).Header, _ => Keccak.Compute("a refused copy's trie"), ensureWanted: () => throw new IOException("copy no longer wanted")),
            Throws.TypeOf<IOException>().With.Message.EqualTo("copy no longer wanted"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Handle, Is.Zero, "the store closed");
            Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
        }
        using ArkivChain server = Open("offering-server");
        for (int n = 1; n <= 22; n++) server.Execute(B(n), commit: true);
        IArkivSyncPeer peer = Serving(server, WaitForCopy(server, 22));
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(c =>
        {
            db.Failing = false;
            return server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? [];
        });
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner ended on its own");
            Assert.That(db.Failing, Is.False, "the copy's chunks fetched");
            Assert.That(node.Head.Number, Is.EqualTo(20UL), "the install kept");
            Assert.That(node.Handle != 0 && NativeTag(node) == B(20).Hash, Is.True, "the install's store open");
            Assert.That(store.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ITreeSyncStore.FinalizeSync)).Select(c => ((BlockHeader)c.GetArguments()[0]!).Number),
                Is.EqualTo(new[] { 20UL }), "the install finished");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "one copy asked for");
        }
    }

    /// <summary>
    /// A database whose reads of the installed store's record fail while <see cref="Failing"/> is set, and for the next
    /// <see cref="FailingReads"/> such reads, and whose next such read that succeeds first runs <see cref="BeforeNextRead"/>.
    /// </summary>
    private sealed class InstalledStoreReadFailingDb : MemDb
    {
        private static readonly byte[] InstalledStoreKey = [0x05, (byte)'C'];
        private volatile bool _failing;
        private int _failingReads;

        public bool Failing { get => _failing; set => _failing = value; }

        public int FailingReads { get => Volatile.Read(ref _failingReads); set => Volatile.Write(ref _failingReads, value); }

        public Action? BeforeNextRead { get; set; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (!key.SequenceEqual(InstalledStoreKey)) return base.Get(key, flags);
            if (_failing) throw new IOException("the installed store's record could not be read");
            if (Interlocked.Decrement(ref _failingReads) >= 0) throw new IOException("the installed store's record could not be read, this time");
            Volatile.Write(ref _failingReads, 0);
            Action? before = BeforeNextRead;
            BeforeNextRead = null;
            before?.Invoke();
            return base.Get(key, flags);
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and published, then a second install of block 20 was refused and its swap rolled
    /// back, and the store could not be reopened (its installed-store record could not be read): the store is closed. An
    /// import has staged another root for block 20. At the next start the runner reopens the store as it checks it, and
    /// as the reopen reads the installed-store record the chain moves: the staged root is accepted (with an oldest block
    /// with state, 10, on record, or with none), or the node follows a sibling of block 20. The install no longer reads
    /// as it did before the check: it is not finished, its record and the oldest block on record are kept, and the node
    /// keeps syncing. When the staged root is accepted only as the sync store is finalized, the finalization stands, but
    /// the record, hidden by then, is kept. When the block's header would be found before the reopen, but is missing or
    /// of another height after it, the runner, which looks it up only after the reopen, waits for it: nothing is
    /// finalized. With nothing changed, the install is finished without a download.
    /// </summary>
    [TestCase("steady", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(nothing changed)")]
    [TestCase("accepted", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(another root accepted, oldest block 10)")]
    [TestCase("accepted, none", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(another root accepted, no oldest block)")]
    [TestCase("not followed", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(block no longer followed, oldest block 10)")]
    [TestCase("accepted as finalized", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(another root accepted as the sync store is finalized)")]
    [TestCase("header missing", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(header missing after the reopen)")]
    [TestCase("header wrong height", TestName = "A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(header of another height after the reopen)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened(string change)
    {
        InstalledStoreReadFailingDb db = new();
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        Hash256 hash = B(20).Hash!;
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = hash;
        Hash256 installRoot = Keccak.Compute("the install's account trie"), acceptedRoot = Keccak.Compute("a later import's account trie");
        using ArkivChain node = Joiner("node", db, () => followed);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        node.InstallStore(B(20).Header, _ => installRoot);
        node.StageRoot(hash, acceptedRoot);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        db.Failing = true;
        Assert.That(() => node.InstallStore(B(20).Header, _ => installRoot, () => throw new IOException("copy no longer wanted")),
            Throws.TypeOf<IOException>().With.Message.EqualTo("copy no longer wanted"));
        db.Failing = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Handle, Is.Zero, "the store closed");
            Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
        }

        int reads = 0;
        db.BeforeNextRead = () =>
        {
            reads++;
            if (change is "accepted" or "accepted, none") node.AcceptRoot(hash);
            if (change == "not followed") followed = sibling.Hash!;
        };
        IArkivSyncPeer peer = Substitute.For<IArkivSyncPeer>();
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<StoreManifestMessage>(new TimeoutException("no copy offered")));
        ulong? earlier = change is "accepted" or "not followed" ? 10UL : null;
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        if (earlier is { } oldest) boundary.OldestStateBlock = oldest;
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(new NodeStorage(new MemDb())), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        if (change.StartsWith("header", StringComparison.Ordinal))
        {
            // The block's header would be found before the reopen, and is missing, or of another height, once it ran; the
            // runner looks it up only after the reopen.
            tree.FindHeader(Arg.Is<Hash256>(h => h == hash), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
                .Returns(_ => reads == 0 ? B(20).Header : change == "header missing" ? null : B(21).Header);
        }
        ITreeSyncStore real = composed.Resolve<ITreeSyncStore>();
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        int finalized = 0;
        store.When(s => s.FinalizeSync(Arg.Any<BlockHeader>())).Do(c =>
        {
            finalized++;
            if (change == "accepted as finalized") node.AcceptRoot(hash);
            real.FinalizeSync(c.Arg<BlockHeader>());
        });
        bool finishes = change is "steady" or "accepted as finalized";
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(finishes ? 30 : 4));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), tree, store,
            composed.Resolve<ISyncProgressResolver>(), boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reads, Is.EqualTo(1), "the store reopened once, as the runner checked it");
            Assert.That(node.Handle, Is.Not.Zero, "the store open");
            Assert.That(timeout.IsCancellationRequested, Is.EqualTo(!finishes), "state sync ended only with the install finished");
            Assert.That(finalized, Is.EqualTo(finishes ? 1 : 0), "the sync store finalized");
            Assert.That(db.Get(InstallKey) is not null, Is.EqualTo(change != "steady"), "the record kept unless the install read as it did");
            Assert.That(boundary.OldestStateBlock, Is.EqualTo(finishes ? 20UL : earlier), "the oldest block with state");
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and published, then a second install of block 20 was refused and its swap rolled
    /// back, and the store could not be reopened: the store is closed. Either a valid genesis store is at the store's
    /// location, whose reopen rewinds the node to block 0 and leaves state readable at block 10, or the store is the
    /// install's at an older layout (no installed-store record), and an import's root for block 20 is accepted as the
    /// reopen reads that record. The store is reopened first by a registered read or by the state sync runner itself.
    /// Either way the install no longer reads, the runner finds the node's own state, and state sync ends without a
    /// manifest request.
    /// </summary>
    [TestCase(true, true, TestName = "A_published_install_is_settled_alike_whichever_use_reopens_its_store(genesis store, read first)")]
    [TestCase(true, false, TestName = "A_published_install_is_settled_alike_whichever_use_reopens_its_store(genesis store, runner first)")]
    [TestCase(false, true, TestName = "A_published_install_is_settled_alike_whichever_use_reopens_its_store(older layout, another root accepted, read first)")]
    [TestCase(false, false, TestName = "A_published_install_is_settled_alike_whichever_use_reopens_its_store(older layout, another root accepted, runner first)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_published_install_is_settled_alike_whichever_use_reopens_its_store(bool genesis, bool readFirst)
    {
        InstalledStoreReadFailingDb db = new();
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        Hash256 hash = B(20).Hash!;
        Hash256 installRoot = Keccak.Compute("the install's account trie");
        using ArkivChain node = Joiner("node", db, () => hash);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        node.InstallStore(B(20).Header, _ => installRoot);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        db.Failing = true;
        Assert.That(() => node.InstallStore(B(20).Header, _ => installRoot, () => throw new IOException("copy no longer wanted")),
            Throws.TypeOf<IOException>().With.Message.EqualTo("copy no longer wanted"));
        db.Failing = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Handle, Is.Zero, "the store closed");
            Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
        }

        NodeStorage nodes = new(new MemDb());
        if (genesis)
        {
            string fresh;
            using (ArkivChain other = Joiner("genesis-store", new MemDb())) fresh = other.StoreDirectory;
            Directory.Move(node.StoreDirectory, node.StoreDirectory + ".saved");
            Directory.Move(fresh, node.StoreDirectory);
            node.MapRoot(B(10).Hash!, TrieWith(nodes, 6));
        }
        else
        {
            db.Set([0x05, (byte)'C'], null);
            node.StageRoot(hash, TrieWith(nodes, 8));
            db.BeforeNextRead = () => Assert.That(node.AcceptRoot(hash), Is.True, "accepted as the reopen reads the record");
        }
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(nodes), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        if (readFirst) _ = new Nethermind.Arkiv.Rpc.ArkivRpcModule(node, tree).arkiv_getEntityCount();
        IArkivSyncPeer peer = Substitute.For<IArkivSyncPeer>();
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<StoreManifestMessage>(new TimeoutException("no copy offered")));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), tree,
            composed.Resolve<ITreeSyncStore>(), progress, nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head.Number, Is.EqualTo(genesis ? 0UL : 20UL), "the store's head after the reopen");
            Assert.That(node.PublishedInstall, Is.Null, "the install no longer reads");
            Assert.That(progress.FindBestFullState(), Is.EqualTo(genesis ? 10UL : 20UL), "the node's own state");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Zero, "no manifest asked for");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// As above, with the install's store at the older layout: reopening it fails once or twice more (the installed-store
    /// record cannot be read), and the reopen that succeeds has an import's root for block 20 accepted as it reads that
    /// record, which hides the install. The store is reopened first by registered reads, failing as often, or by the
    /// state sync runner, which cannot tell the closed store and decides at first to have a copy replace it, and reopens
    /// it in a later decision or as it checks the store for its round. A peer offers a copy of block 20, or none. Either
    /// way the runner finds the node's own state at block 20 once the install no longer reads, asks for no manifest, and
    /// keeps the accepted root.
    /// </summary>
    [TestCase(1, true, true, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(1 failed reopen, read first, copy offered)")]
    [TestCase(1, false, true, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(1 failed reopen, runner first, copy offered)")]
    [TestCase(1, true, false, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(1 failed reopen, read first, no copy offered)")]
    [TestCase(1, false, false, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(1 failed reopen, runner first, no copy offered)")]
    [TestCase(2, true, true, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(2 failed reopens, read first, copy offered)")]
    [TestCase(2, false, true, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(2 failed reopens, runner first, copy offered)")]
    [TestCase(2, true, false, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(2 failed reopens, read first, no copy offered)")]
    [TestCase(2, false, false, TestName = "A_published_install_is_settled_alike_after_reopens_that_fail(2 failed reopens, runner first, no copy offered)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_published_install_is_settled_alike_after_reopens_that_fail(int failures, bool readFirst, bool offered)
    {
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        ArkivChainCopyTests.ManualClock clock = new();
        using ArkivChain node = ClosedOlderLayoutInstall(saved, failures, out InstalledStoreReadFailingDb db, out NodeStorage nodes, out Hash256 accepted, clock);
        Hash256 hash = B(20).Hash!;
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(nodes), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        if (readFirst)
        {
            Nethermind.Arkiv.Rpc.ArkivRpcModule rpc = new(node, tree);
            for (int i = 0; i < failures; i++)
            {
                Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>(), "a registered read fails");
                // The next read comes after the pause between tries.
                clock.Advance(ArkivChain.RollbackRetryInterval);
            }
            Assert.That(rpc.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(Nethermind.Core.ResultType.Success), "a registered read reopens the store");
        }
        IArkivSyncPeer peer = offered ? Serving(source, saved) : Substitute.For<IArkivSyncPeer>();
        if (!offered) peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<StoreManifestMessage>(new TimeoutException("no copy offered")));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), tree,
            composed.Resolve<ITreeSyncStore>(), progress, nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.FailingReads, Is.Zero, "every failing reopen tried");
            Assert.That(node.Handle, Is.Not.Zero, "the store open");
            Assert.That(node.Head.Number, Is.EqualTo(20UL), "the store's head");
            Assert.That(node.PublishedInstall, Is.Null, "the install no longer reads");
            Assert.That(node.TrieRootOf(hash), Is.EqualTo(accepted), "the accepted root kept");
            Assert.That(progress.FindBestFullState(), Is.EqualTo(20UL), "the node's own state");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Zero, "no manifest asked for");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing fetched");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// As above, with the reopen failing three times more: the runner, which cannot tell the closed store, decides to
    /// have a copy replace it, checks the store again for its round with the same result, and fetches the copy of block
    /// 20 a peer offers. The install reopens the store as it starts, and an import's root for block 20 is accepted as
    /// that reopen reads the installed-store record, which hides the install: the copy is not installed, the accepted
    /// root is kept, and the runner finds the node's own state at block 20.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_is_not_installed_once_the_install_it_replaces_no_longer_reads_as_its_store_reopens()
    {
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        using ArkivChain node = ClosedOlderLayoutInstall(saved, 3, out InstalledStoreReadFailingDb db, out NodeStorage nodes, out Hash256 accepted);
        Hash256 hash = B(20).Hash!;
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(nodes), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        IArkivSyncPeer peer = Serving(source, saved);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), tree,
            composed.Resolve<ITreeSyncStore>(), progress, nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.FailingReads, Is.Zero, "every failing reopen tried");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "one copy asked for");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(saved)), "the copy fetched");
            Assert.That(node.Handle, Is.Not.Zero, "the store open");
            Assert.That(node.Head.Number, Is.EqualTo(20UL), "the store's head");
            Assert.That(node.PublishedInstall, Is.Null, "the install no longer reads");
            Assert.That(node.TrieRootOf(hash), Is.EqualTo(accepted), "the accepted root kept");
            Assert.That(progress.FindBestFullState(), Is.EqualTo(20UL), "the node's own state");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// As above, with two failing reopens, and the reopen that succeeds made by a registered read on another thread while
    /// the runner looks up block 20's header in its second decision, after that decision read the install's record: the
    /// decision still has a copy replace the store, but the round checks the install again before it asks a peer for a
    /// manifest, finds that it no longer reads, and finds the node's own state at block 20. A peer offers a copy of block
    /// 20, or none: no manifest is asked for, and the accepted root is kept. With the registered reads first, the same.
    /// </summary>
    [TestCase(false, true, TestName = "A_published_install_hidden_as_its_header_is_looked_up_is_not_replaced(read first, copy offered)")]
    [TestCase(false, false, TestName = "A_published_install_hidden_as_its_header_is_looked_up_is_not_replaced(read first, no copy offered)")]
    [TestCase(true, true, TestName = "A_published_install_hidden_as_its_header_is_looked_up_is_not_replaced(read as the header is looked up, copy offered)")]
    [TestCase(true, false, TestName = "A_published_install_hidden_as_its_header_is_looked_up_is_not_replaced(read as the header is looked up, no copy offered)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_published_install_hidden_as_its_header_is_looked_up_is_not_replaced(bool inLookup, bool offered)
    {
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        ArkivChainCopyTests.ManualClock clock = new();
        using ArkivChain node = ClosedOlderLayoutInstall(saved, 2, out InstalledStoreReadFailingDb db, out NodeStorage nodes, out Hash256 accepted, clock);
        Hash256 hash = B(20).Hash!;
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(nodes), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        Nethermind.Arkiv.Rpc.ArkivRpcModule rpc = new(node, tree);
        int lookups = 0;
        bool reopenedInLookup = false;
        if (inLookup)
        {
            tree.FindHeader(Arg.Is<Hash256>(h => h == hash), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(_ =>
            {
                // The second decision's lookup: the read is served on another thread, as a registered read is.
                if (++lookups == 2)
                {
                    reopenedInLookup = Task.Run(() => rpc.arkiv_getEntityCount()).GetAwaiter().GetResult().Result.ResultType == Nethermind.Core.ResultType.Success
                        && node.PublishedInstall is null;
                }
                return B(20).Header;
            });
        }
        else
        {
            for (int i = 0; i < 2; i++)
            {
                Assert.That(() => rpc.arkiv_getEntityCount(), Throws.TypeOf<IOException>(), "a registered read fails");
                // The next read comes after the pause between tries.
                clock.Advance(ArkivChain.RollbackRetryInterval);
            }
            Assert.That(rpc.arkiv_getEntityCount().Result.ResultType, Is.EqualTo(Nethermind.Core.ResultType.Success), "a registered read reopens the store");
        }
        IArkivSyncPeer peer = offered ? Serving(source, saved) : Substitute.For<IArkivSyncPeer>();
        if (!offered) peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<StoreManifestMessage>(new TimeoutException("no copy offered")));
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), tree,
            composed.Resolve<ITreeSyncStore>(), progress, nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopenedInLookup, Is.EqualTo(inLookup), "the read reopened the store, and hid the install, as the header was looked up");
            Assert.That(db.FailingReads, Is.Zero, "every failing reopen tried");
            Assert.That(node.Handle, Is.Not.Zero, "the store open");
            Assert.That(node.Head.Number, Is.EqualTo(20UL), "the store's head");
            Assert.That(node.PublishedInstall, Is.Null, "the install no longer reads");
            Assert.That(node.TrieRootOf(hash), Is.EqualTo(accepted), "the accepted root kept");
            Assert.That(progress.FindBestFullState(), Is.EqualTo(20UL), "the node's own state");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Zero, "no manifest asked for");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing fetched");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// As above, with three failing reopens: neither of the runner's decisions nor its check before it asks the first
    /// peer for a manifest can tell the closed store. As that peer is asked, a registered read on another thread reopens
    /// the store, which hides the install. When that peer offers no copy, the round checks the install again before it
    /// asks the next peer, which offers a copy of block 20, and that peer is not asked. When that peer offers a copy of
    /// block 20, the copy is refused before it is downloaded, and the next peer is not asked either. Either way nothing
    /// is fetched, the accepted root is kept, and the runner finds the node's own state at block 20.
    /// </summary>
    [TestCase(false, TestName = "A_peer_is_not_asked_for_a_copy_once_the_install_no_longer_reads_as_the_round_decided(the first peer offers none)")]
    [TestCase(true, TestName = "A_peer_is_not_asked_for_a_copy_once_the_install_no_longer_reads_as_the_round_decided(the first peer offers one)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_peer_is_not_asked_for_a_copy_once_the_install_no_longer_reads_as_the_round_decided(bool firstOffers)
    {
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        using ArkivChain node = ClosedOlderLayoutInstall(saved, 3, out InstalledStoreReadFailingDb db, out NodeStorage nodes, out Hash256 accepted);
        Hash256 hash = B(20).Hash!;
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(nodes), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        Nethermind.Arkiv.Rpc.ArkivRpcModule rpc = new(node, tree);
        bool reopened = false;
        IArkivSyncPeer first = Substitute.For<IArkivSyncPeer>();
        first.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            reopened = Task.Run(() => rpc.arkiv_getEntityCount()).GetAwaiter().GetResult().Result.ResultType == Nethermind.Core.ResultType.Success
                && node.PublishedInstall is null;
            return firstOffers
                ? Task.FromResult(new StoreManifestMessage { Number = saved.Number, Hash = saved.Hash, Files = saved.Files })
                : Task.FromException<StoreManifestMessage>(new TimeoutException("no copy offered"));
        });
        IArkivSyncPeer second = Serving(source, saved);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, first), SyncPeer(TestItem.PublicKeyB, second)),
            await Trusting(TestItem.PublicKeyA, TestItem.PublicKeyB), tree, composed.Resolve<ITreeSyncStore>(), progress, nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened, Is.True, "the read reopened the store, and hid the install, as the first peer was asked");
            Assert.That(db.FailingReads, Is.Zero, "every failing reopen tried");
            Assert.That(Calls(first, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(1), "the first peer asked");
            Assert.That(Calls(first, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing fetched from the first peer");
            Assert.That(Calls(second, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Zero, "the next peer not asked");
            Assert.That(Calls(second, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing fetched");
            Assert.That(node.PublishedInstall, Is.Null, "the install no longer reads");
            Assert.That(node.TrieRootOf(hash), Is.EqualTo(accepted), "the accepted root kept");
            Assert.That(progress.FindBestFullState(), Is.EqualTo(20UL), "the node's own state");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and published, then a second install of block 20 was refused and its swap
    /// rolled back, with the store's reopen failing: the store is closed, with its installed-store record. Reopening it
    /// fails twice more, so neither of the runner's decisions can tell the store, and both have a copy replace it; the
    /// round's check before it asks for a manifest reopens the store and finds it to be the install's. The install is
    /// decided again and finished, and no manifest is asked for.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_peer_is_not_asked_for_a_copy_once_the_store_is_told_to_be_the_install()
    {
        InstalledStoreReadFailingDb db = new();
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        Hash256 hash = B(20).Hash!;
        Hash256 installRoot = Keccak.Compute("the install's account trie");
        using ArkivChain node = Joiner("node", db, () => hash);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        node.InstallStore(B(20).Header, _ => installRoot);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        db.Failing = true;
        Assert.That(() => node.InstallStore(B(20).Header, _ => installRoot, () => throw new IOException("copy no longer wanted")),
            Throws.TypeOf<IOException>().With.Message.EqualTo("copy no longer wanted"));
        db.Failing = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Handle, Is.Zero, "the store closed");
            Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
        }
        db.FailingReads = 2;
        IArkivSyncPeer peer = Serving(source, saved);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store)
            .Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(db.FailingReads, Is.Zero, "every failing reopen tried");
            Assert.That(node.Handle != 0 && NativeTag(node) == hash, Is.True, "the install's store open");
            Assert.That(store.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ITreeSyncStore.FinalizeSync)).Select(c => ((BlockHeader)c.GetArguments()[0]!).Number),
                Is.EqualTo(new[] { 20UL }), "the install finished");
            Assert.That(node.PublishedInstall, Is.Null, "the install record dropped");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Zero, "no manifest asked for");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and published, and not finished: installed by the runner from a peer's copy, or
    /// with a trie of its own (one account of balance 7, a root no copy builds). An import's root for block 20 that is not
    /// in the node's trie storage was then accepted, which hides the install, and the node has no state of its own: the
    /// round decides that there is no install and looks for a peer copy. As the peer is asked for its manifest, an
    /// acceptance of block 20 with the install's own root lets the install read again. The copy the peer offers is not
    /// fetched: the install is decided again and finished on the open store, its root kept.
    /// </summary>
    [TestCase(true, TestName = "An_install_that_reads_again_as_a_manifest_is_asked_for_is_not_replaced(installed from a copy)")]
    [TestCase(false, TestName = "An_install_that_reads_again_as_a_manifest_is_asked_for_is_not_replaced(with a trie of its own)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public Task An_install_that_reads_again_as_a_manifest_is_asked_for_is_not_replaced(bool fromCopy) =>
        AnInstallReadingAgainIsNotReplaced(fromCopy, asPeersAreListed: false);

    /// <summary>
    /// As above: the round decides that there is no install and looks for a peer copy. If the record reappears during
    /// peer listing, no manifest is requested: the round's check before the request sees the install, which is decided
    /// again and finished on the open store, its root kept.
    /// </summary>
    [TestCase(true, TestName = "An_install_that_reads_again_as_peers_are_listed_prevents_the_manifest_request(installed from a copy)")]
    [TestCase(false, TestName = "An_install_that_reads_again_as_peers_are_listed_prevents_the_manifest_request(with a trie of its own)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public Task An_install_that_reads_again_as_peers_are_listed_prevents_the_manifest_request(bool fromCopy) =>
        AnInstallReadingAgainIsNotReplaced(fromCopy, asPeersAreListed: true);

    /// <summary>
    /// The two tests above: the hidden install reads again as the round lists its peers (<paramref name="asPeersAreListed"/>)
    /// or as the peer is asked for its manifest.
    /// </summary>
    private async Task AnInstallReadingAgainIsNotReplaced(bool fromCopy, bool asPeersAreListed)
    {
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        Hash256 hash = B(20).Hash!;
        NodeStorage nodes = new(new MemDb());
        using ArkivChain node = Joiner("node", new MemDb(), () => hash);
        Hash256 installRoot;
        if (fromCopy)
        {
            // The runner installs the copy and stops as it finishes the install.
            using CancellationTokenSource installing = new(TimeSpan.FromSeconds(15));
            ITreeSyncStore interrupted = Substitute.For<ITreeSyncStore>();
            interrupted.When(static s => s.FinalizeSync(Arg.Any<BlockHeader>())).Do(_ =>
            {
                installing.Cancel();
                throw new OperationCanceledException(installing.Token);
            });
            await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(source, saved))), await Trusting(TestItem.PublicKeyA),
                RabdiFixture.BlockTreeOver(_tree), interrupted, nodes: nodes).Run(installing.Token);
            Assert.That(node.PublishedInstall, Is.Not.Null, "the install published, not finished");
            installRoot = node.PublishedInstall!.Value.TrieRoot;
        }
        else
        {
            installRoot = TrieWith(nodes, 7);
            ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
            node.InstallStore(B(20).Header, _ => installRoot);
        }
        Assert.That(nodes.KeyExists(null, TreePath.Empty, installRoot.ValueHash256), Is.True, "the install's trie in the node's storage");
        node.StageRoot(hash, Keccak.Compute("an import's root, not in the node's storage"));
        bool hidden = node.AcceptRoot(hash) && node.PublishedInstall is null;
        Assert.That(hidden, Is.True, "the import's root accepted, which hides the install");
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(nodes), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
        StateBoundaryStore boundary = new(new MemDb(), new MemDb(), null);
        using IContainer composed = Composed(node, reader, B(20), boundary);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        Assert.That(progress.FindBestFullState(), Is.Zero, "no state of the node's own");
        bool readsAgain = false;
        void ReadAgain()
        {
            if (readsAgain) return;
            node.StageRoot(hash, installRoot);
            readsAgain = node.AcceptRoot(hash) && node.PublishedInstall?.TrieRoot == installRoot;
        }
        IArkivSyncPeer peer = Serving(source, saved);
        ISyncPeerPool pool = Pool(SyncPeer(TestItem.PublicKeyA, peer));
        if (asPeersAreListed)
        {
            PeerInfo[] listed = pool.InitializedPeers.ToArray();
            pool.InitializedPeers.Returns(_ =>
            {
                ReadAgain();
                return listed;
            });
        }
        else
        {
            peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ =>
            {
                ReadAgain();
                return new StoreManifestMessage { Number = saved.Number, Hash = saved.Hash, Files = saved.Files };
            });
        }
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        await Runner(node, Joining(), pool, await Trusting(TestItem.PublicKeyA), tree,
            composed.Resolve<ITreeSyncStore>(), progress, nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readsAgain, Is.True, asPeersAreListed ? "the install read again as the peers were listed" : "the install read again as the manifest was asked for");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(asPeersAreListed ? 0 : 1), asPeersAreListed ? "no manifest asked for" : "one manifest asked for");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing fetched");
            Assert.That(node.TrieRootOf(hash), Is.EqualTo(installRoot), "the install's root kept");
            Assert.That(node.PublishedInstall, Is.Null, "the install finished");
            Assert.That(boundary.OldestStateBlock, Is.EqualTo(20UL), "the oldest block with state");
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
        }
    }

    /// <summary>
    /// A node on which <paramref name="saved"/>, a copy of block 20, was installed and published, then a second install
    /// of block 20 refused and its swap rolled back, with the store's reopen failing: the store is closed, at the older
    /// layout (no installed-store record). An import has staged the root of a trie in <paramref name="nodes"/>,
    /// <paramref name="accepted"/>, for block 20; it is accepted as the reopen that follows <paramref name="failures"/>
    /// failing ones reads the installed-store record in <paramref name="db"/>. The node's clock between tries to reopen
    /// the store is <paramref name="clock"/>, or the system's.
    /// </summary>
    private ArkivChain ClosedOlderLayoutInstall(ArkivStoreCopy saved, int failures, out InstalledStoreReadFailingDb db, out NodeStorage nodes, out Hash256 accepted,
        TimeProvider? clock = null)
    {
        db = new InstalledStoreReadFailingDb();
        Hash256 hash = B(20).Hash!;
        Hash256 installRoot = Keccak.Compute("the install's account trie");
        ArkivChain node = Joiner("node", db, () => hash, clock);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        node.InstallStore(B(20).Header, _ => installRoot);
        ArkivChain.CopyDirectory(saved.Directory, node.IncomingStoreDirectory);
        db.Failing = true;
        Assert.That(() => node.InstallStore(B(20).Header, _ => installRoot, () => throw new IOException("copy no longer wanted")),
            Throws.TypeOf<IOException>().With.Message.EqualTo("copy no longer wanted"));
        db.Failing = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Handle, Is.Zero, "the store closed");
            Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
        }
        db.Set([0x05, (byte)'C'], null);
        nodes = new NodeStorage(new MemDb());
        accepted = TrieWith(nodes, 8);
        node.StageRoot(hash, accepted);
        db.BeforeNextRead = () => Assert.That(node.AcceptRoot(hash), Is.True, "accepted as the reopen reads the record");
        db.FailingReads = failures;
        return node;
    }

    /// <summary>
    /// A copy of block 20 was installed and published; the node stops and starts again on the same store. An account
    /// trie is committed for block 20 in the node's trie store, and an import accepts block 20 with its root, which hides
    /// the install record. The trie is in the trie store's cache only, or also in the node storage. The node's own
    /// state sync runner, as Nethermind composes it, finds the node's state at block 20, has the trie persisted, records
    /// block 20 as the oldest with state, and ends state sync; the node serves the block's balance and its proof.
    /// </summary>
    [TestCase(false, TestName = "State_served_from_the_trie_cache_at_a_hidden_install_is_persisted_and_recorded(cache only)")]
    [TestCase(true, TestName = "State_served_from_the_trie_cache_at_a_hidden_install_is_persisted_and_recorded(also in the node storage)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_served_from_the_trie_cache_at_a_hidden_install_is_persisted_and_recorded(bool persisted)
    {
        using ArkivChain source = ServingAt(20, out ArkivStoreCopy saved);
        MemDb db = new();
        Hash256 hash = B(20).Hash!;
        using (ArkivChain original = Joiner("node", db))
        {
            ArkivChain.CopyDirectory(saved.Directory, original.IncomingStoreDirectory);
            original.InstallStore(B(20).Header, _ => Keccak.Compute("the install's account trie"));
        }
        using ArkivChain node = Joiner("node", db);
        Assert.That(node.PublishedInstall?.Number, Is.EqualTo(20UL), "the install published");
        using IContainer composed = Composed(node, null, B(20));
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        Nethermind.Trie.Pruning.IPruningTrieStore trieStore = composed.Resolve<Nethermind.Trie.PruningTrieStore.MainPruningTrieStoreFactory>().PruningTrieStore;
        INodeStorage storage = composed.Resolve<INodeStorage>();
        StateTree state = new(trieStore, LimboLogs.Instance);
        using (trieStore.BeginBlockCommit(20))
        {
            state.Set(TestItem.AddressA, new Account(1, 8));
            state.Commit();
        }
        Hash256 accepted = state.RootHash;
        if (persisted)
        {
            StateTree raw = new(new Nethermind.Trie.Pruning.RawScopedTrieStore(storage, null), LimboLogs.Instance);
            raw.Set(TestItem.AddressA, new Account(1, 8));
            raw.Commit();
            Assert.That(raw.RootHash, Is.EqualTo(accepted), "the same trie in the node storage");
        }
        node.StageRoot(hash, accepted);
        bool acceptedNow = node.AcceptRoot(hash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(acceptedNow, Is.True, "accepted");
            Assert.That(node.PublishedInstall, Is.Null, "the install record hidden");
            Assert.That(storage.KeyExists(null, TreePath.Empty, accepted.ValueHash256), Is.EqualTo(persisted), "the trie in the node storage before");
        }

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await composed.Resolve<IStateSyncRunner>().Run(timeout.Token);

        Nethermind.JsonRpc.Modules.Eth.IEthRpcModule rpc = composed.Resolve<Nethermind.JsonRpc.Modules.IRpcModuleFactory<Nethermind.JsonRpc.Modules.Eth.IEthRpcModule>>().Create();
        Nethermind.JsonRpc.Modules.Eth.EthCapabilities capabilities = rpc.eth_capabilities().Data!;
        Nethermind.JsonRpc.ResultWrapper<UInt256?> balance = rpc.eth_getBalance(TestItem.AddressA, new Nethermind.Blockchain.Find.BlockParameter(hash));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
            Assert.That(balance.Data, Is.EqualTo((UInt256)8), "the accepted trie's account");
            Assert.That(storage.KeyExists(null, TreePath.Empty, accepted.ValueHash256), Is.True, "the trie in the node storage after");
            Assert.That(composed.Resolve<IStateBoundary>().OldestStateBlock, Is.EqualTo(20UL), "state recorded as available from block 20");
            Assert.That(capabilities.State.Disabled, Is.False, "state");
            Assert.That(capabilities.Stateproofs.Disabled, Is.False, "state proofs");
            Assert.That(db.Get(InstallKey), Is.Not.Null, "the hidden record kept");
        }
    }

    /// <summary>
    /// As above at block 120, with memory pruning that persists after each block: pruning has picked the state to
    /// persist and holds the trie store while the account trie of block 120 is committed, which then goes to the trie
    /// store's commit buffer, and the next block's processing scope is open as the node's runner persists the cache. The
    /// node serves block 120's state, but the persisted cache did not hold its trie. Once that scope ends and the next
    /// one starts, the buffer is emptied into the cache, the runner persists it again, and block 120 is recorded as the
    /// oldest with state: state and its proofs are advertised as available.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_served_from_the_trie_stores_commit_buffer_at_a_hidden_install_is_recorded_once_persisted()
    {
        using ArkivChain source = ServingAt(120, out ArkivStoreCopy saved);
        MemDb db = new();
        Hash256 hash = B(120).Hash!;
        using (ArkivChain original = Joiner("node", db))
        {
            ArkivChain.CopyDirectory(saved.Directory, original.IncomingStoreDirectory);
            original.InstallStore(B(120).Header, _ => Keccak.Compute("the install's account trie"));
        }
        using ArkivChain node = Joiner("node", db);
        LogHook log = new();
        using IContainer composed = Composed(node, null, B(120), pruningEveryBlock: log.Manager);
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(120));
        Nethermind.Trie.Pruning.IPruningTrieStore trieStore = composed.Resolve<Nethermind.Trie.PruningTrieStore.MainPruningTrieStoreFactory>().PruningTrieStore;
        INodeStorage storage = composed.Resolve<INodeStorage>();
        IStateReader reader = composed.Resolve<IStateReader>();
        using ManualResetEventSlim picked = new(), resumePruning = new(), cachePersisted = new();
        int persists = 0;
        log.OnInfo = message =>
        {
            if (message.StartsWith("Elevated pruning for candidate", StringComparison.Ordinal) && !picked.IsSet)
            {
                picked.Set();
                resumePruning.Wait(TimeSpan.FromSeconds(15));
            }
            if (message.StartsWith("Full Pruning Persist Cache started", StringComparison.Ordinal)) Interlocked.Increment(ref persists);
            if (message.StartsWith("Clear cache took", StringComparison.Ordinal)) cachePersisted.Set();
        };
        StateTree state = new(trieStore, LimboLogs.Instance);
        try
        {
            for (ulong i = 1; i < 120 && !picked.IsSet; i++)
            {
                using (trieStore.BeginScope(null))
                using (trieStore.BeginBlockCommit(i))
                {
                    state.Set(TestItem.AddressB, new Account(i, 2));
                    state.Commit();
                }
            }
            Assert.That(picked.Wait(TimeSpan.FromSeconds(5)), Is.True, "pruning picked the state to persist");
            using (trieStore.BeginScope(null))
            using (trieStore.BeginBlockCommit(120))
            {
                state.Set(TestItem.AddressA, new Account(1, 8));
                state.Commit();
            }
            Hash256 accepted = state.RootHash;
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            Task run;
            using (trieStore.BeginScope(null))
            {
                node.StageRoot(hash, accepted);
                Assert.That(node.AcceptRoot(hash), Is.True, "accepted");
                BlockHeader lookup = B(120).Header.Clone();
                lookup.StateRoot = accepted;
                lookup.Hash = null;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(reader.HasStateForBlock(lookup), Is.True, "served");
                    Assert.That(storage.KeyExists(null, TreePath.Empty, accepted.ValueHash256), Is.False, "not in the node storage before");
                }
                resumePruning.Set();
                run = Task.Run(() => composed.Resolve<IStateSyncRunner>().Run(timeout.Token));
                bool persisted = cachePersisted.Wait(TimeSpan.FromSeconds(15));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(persisted, Is.True, "the cache persisted while the scope is open");
                    Assert.That(storage.KeyExists(null, TreePath.Empty, accepted.ValueHash256), Is.False, "not written from the commit buffer");
                }
            }
            using (trieStore.BeginScope(null))
            {
                // The next block's scope: the commit buffer is emptied into the cache.
            }
            await run;

            Nethermind.JsonRpc.Modules.Eth.IEthRpcModule rpc = composed.Resolve<Nethermind.JsonRpc.Modules.IRpcModuleFactory<Nethermind.JsonRpc.Modules.Eth.IEthRpcModule>>().Create();
            Nethermind.JsonRpc.Modules.Eth.EthCapabilities capabilities = rpc.eth_capabilities().Data!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(timeout.IsCancellationRequested, Is.False, "the run ended");
                Assert.That(persists, Is.EqualTo(2), "the cache persisted again once the buffer was emptied");
                Assert.That(storage.KeyExists(null, TreePath.Empty, accepted.ValueHash256), Is.True, "the trie in the node storage after");
                Assert.That(composed.Resolve<IStateBoundary>().OldestStateBlock, Is.EqualTo(120UL), "state recorded as available from block 120");
                Assert.That(capabilities.State.Disabled, Is.False, "state");
                Assert.That(capabilities.Stateproofs.Disabled, Is.False, "state proofs");
                Assert.That(db.Get(InstallKey), Is.Not.Null, "the hidden record kept");
            }
        }
        finally
        {
            resumePruning.Set();
            log.OnInfo = null;
        }
    }

    /// <summary>A log whose info and debug messages go to <see cref="OnInfo"/>.</summary>
    private sealed class LogHook : InterfaceLogger
    {
        public Action<string>? OnInfo { get; set; }
        public ILogManager Manager => new OneLoggerLogManager(new ILogger(this));
        public void Info(string text) => OnInfo?.Invoke(text);
        public void Warn(string text) { }
        public void Debug(string text) => OnInfo?.Invoke(text);
        public void Trace(string text) { }
        public void Error(string text, Exception? ex = null) { }
        public bool IsInfo => true;
        public bool IsWarn => false;
        public bool IsDebug => true;
        public bool IsTrace => false;
        public bool IsError => false;
    }

    /// <summary>
    /// The install of block 20 is hidden by a later acceptance, and the node reports state at block 20 with no oldest
    /// block with state on record; the node storage the runner is given does not hold the trie of the root written for
    /// block 20. The trie is looked up as the node serves it, by the block's header with that root and no hash. When the
    /// node does not serve it, the trie store's cache is not persisted, nothing is recorded and state sync ends. When it
    /// serves it but persisting the cache leaves it out of the node storage (as for a trie in the trie store's commit
    /// buffer), state sync ends and the block is looked for again, with every check, after pauses of 2, 4, 8, 16, 30 and
    /// 30 s on the runner's clock (here one that does not wait): it is recorded once a later persistence writes the trie;
    /// not once another writer has recorded an oldest block before the next attempt, nor once the block has left the
    /// chain the node follows, before the next attempt (which then persists nothing), during the first lookup (nothing
    /// persisted, no further attempt) or during the first persistence (no further attempt); while the trie is never
    /// written, the cache is persisted on the first attempt and again on each of the six later ones, and nothing is
    /// recorded. Shutdown as an attempt looks the trie up ends the run before that attempt persists anything; shutdown
    /// during a persistence that writes the trie ends it before the sync store is finalized. Each persistence is given
    /// the run's cancellation.
    /// </summary>
    [TestCase("not served", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(not served)")]
    [TestCase("persisted later", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, persisted by a later attempt)")]
    [TestCase("recorded meanwhile", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, an oldest block recorded before the next attempt)")]
    [TestCase("never persisted", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, never persisted)")]
    [TestCase("left before the next attempt", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, the block left the chain before the next attempt)")]
    [TestCase("left during the lookup", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, the block left the chain during the lookup)")]
    [TestCase("left during the persistence", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, the block left the chain during the persistence)")]
    [TestCase("shutdown", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, shutdown as the next attempt looks the trie up)")]
    [TestCase("shutdown during the persistence", TestName = "State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(served, shutdown during a persistence that writes it)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage(string trie)
    {
        MemDb db = InstallHiddenByAnAcceptance(anotherRoot: true, out _);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = B(20).Hash!;
        using ArkivChain restarted = Joiner("node", db, () => followed);
        Hash256 written = restarted.InstalledPeerStore!.Value.TrieRoot;
        NodeStorage nodes = new(new MemDb());
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        IStateReader reader = Substitute.For<IStateReader>();
        int lookups = 0;
        reader.HasStateForBlock(Arg.Any<BlockHeader>()).Returns(_ =>
        {
            if (++lookups == 2 && trie == "shutdown") timeout.Cancel();
            if (trie == "left during the lookup") followed = sibling.Hash!;
            return trie != "not served";
        });
        IWorldStateManager state = Substitute.For<IWorldStateManager>();
        state.GlobalStateReader.Returns(reader);
        int flushes = 0;
        bool cancellable = true;
        state.When(s => s.FlushCache(Arg.Any<CancellationToken>())).Do(c =>
        {
            cancellable &= c.Arg<CancellationToken>().CanBeCanceled;
            if (++flushes == 2 && trie == "persisted later") nodes.Set(null, TreePath.Empty, written.ValueHash256, new byte[] { 0xc0 });
            if (trie == "left during the persistence") followed = sibling.Hash!;
            if (trie == "shutdown during the persistence")
            {
                nodes.Set(null, TreePath.Empty, written.ValueHash256, new byte[] { 0xc0 });
                timeout.Cancel();
            }
        });
        IStateBoundary boundary = Substitute.For<IStateBoundary>();
        // Read twice by each attempt: before the lookup and before the block is recorded.
        if (trie == "recorded meanwhile") boundary.OldestStateBlock.Returns(null, null, 10UL);
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(20UL);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        ImmediateClock clock = new();
        if (trie == "left before the next attempt") clock.OnPause = () => followed = sibling.Hash!;
        await Runner(restarted, Joining(), Pool(), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store, progress,
            nodes: nodes, boundary: boundary, state: state, time: clock).Run(timeout.Token);

        TimeSpan[] schedule = [.. new[] { 2, 4, 8, 16, 30, 30 }.Select(static s => TimeSpan.FromSeconds(s))];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.EqualTo(trie is "shutdown" or "shutdown during the persistence"), "the run ended on its own");
            Assert.That(reader.ReceivedCalls().Select(c => (BlockHeader)c.GetArguments()[0]!).Select(h => (h.Number, h.Hash, h.StateRoot)).Distinct(),
                Is.EqualTo(new[] { (20UL, (Hash256?)null, (Hash256?)written) }), "looked up by the written root and no hash");
            Assert.That(clock.Pauses, Is.EqualTo(trie switch
            {
                "not served" or "left during the lookup" or "left during the persistence" or "shutdown during the persistence" => Array.Empty<TimeSpan>(),
                "never persisted" => schedule,
                _ => schedule[..1],
            }), "the pauses before later attempts");
            Assert.That(flushes, Is.EqualTo(trie switch
            {
                "not served" or "left during the lookup" => 0,
                "persisted later" => 2,
                "never persisted" => 7,
                _ => 1,
            }), "the cache persisted");
            Assert.That(lookups, Is.EqualTo(trie switch
            {
                "not served" or "recorded meanwhile" or "left before the next attempt" or "left during the lookup" or "left during the persistence"
                    or "shutdown during the persistence" => 1,
                "never persisted" => 7,
                _ => 2,
            }), "lookups");
            Assert.That(cancellable, Is.True, "each persistence given the run's cancellation");
            Assert.That(store.ReceivedCalls().Select(c => ((BlockHeader)c.GetArguments()[0]!).Number),
                Is.EqualTo(trie == "persisted later" ? new[] { 20UL } : Array.Empty<ulong>()), "recorded");
        }
    }

    /// <summary>
    /// The install of block 20 is hidden by a later acceptance, and the node reports state at block 20 with no oldest
    /// block with state on record. While the trie is looked up, another writer records an oldest block, 10 or 30. That
    /// block stays, and nothing is finalized.
    /// </summary>
    [TestCase(10UL, TestName = "State_at_a_hidden_install_is_not_recorded_over_an_oldest_block_recorded_during_the_lookup(10)")]
    [TestCase(30UL, TestName = "State_at_a_hidden_install_is_not_recorded_over_an_oldest_block_recorded_during_the_lookup(30)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_at_a_hidden_install_is_not_recorded_over_an_oldest_block_recorded_during_the_lookup(ulong recorded)
    {
        MemDb db = InstallHiddenByAnAcceptance(anotherRoot: true, out NodeStorage accepted);
        using ArkivChain restarted = Joiner("node", db);
        MemDb boundaryDb = new(), blockInfos = new();
        StateBoundaryStore boundary = new(boundaryDb, blockInfos, null);
        INodeStorage nodes = new NodeStorageWithLookupHook(accepted, () => boundary.OldestStateBlock = recorded);
        ITreeSyncStore real = new PatriciaTreeSyncStore(nodes, boundary, LimboLogs.Instance);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        int finalized = 0;
        store.When(s => s.FinalizeSync(Arg.Any<BlockHeader>())).Do(c =>
        {
            finalized++;
            real.FinalizeSync(c.Arg<BlockHeader>());
        });
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(20UL);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(restarted, Joining(), Pool(), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store, progress,
            nodes: nodes, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
            Assert.That(finalized, Is.Zero, "nothing finalized");
            Assert.That(new StateBoundaryStore(boundaryDb, blockInfos, null).OldestStateBlock, Is.EqualTo(recorded), "the other writer's oldest block");
            Assert.That(db.Get(InstallKey), Is.Not.Null, "the record kept");
        }
    }

    /// <summary>
    /// An install published at block 20 whose block left the chain waits to be replaced, and a copy is asked for. While
    /// the manifest is awaited, the chain returns to block 20 and the node processes block 21, which is reported as
    /// state. The manifest offers a copy of block 10 (behind the store), of a block whose header the node does not have,
    /// or of block 22, which the peer offers from then on; or none comes, as the request is canceled (a timeout, a peer
    /// that went away) or fails, from the only peer. Whatever the offer, or without one, the round's decision is retired
    /// and taken again: state sync ends without asking again, and the node keeps block 21.
    /// </summary>
    [TestCase("older", TestName = "A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported(older offer)")]
    [TestCase("unknown", TestName = "A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported(offer of an unknown block)")]
    [TestCase("newer", TestName = "A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported(newer offer)")]
    [TestCase("canceled", TestName = "A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported(request canceled)")]
    [TestCase("failed", TestName = "A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported(request failed)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported(string offer)
    {
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db;
        using (ArkivChain first = ServingAt(20, out ArkivStoreCopy published)) db = await InstallAndStop(Serving(first, published), trustedNodes);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = sibling.Hash!;
        using ArkivChain node = Joiner("node", db, () => Volatile.Read(ref followed));
        using ArkivChain older = Open("older-server");
        for (int n = 1; n <= 10; n++) older.Execute(B(n), commit: true);
        ArkivStoreCopy earlier = WaitForCopy(older, 10);
        using ArkivChain newer = Open("newer-server");
        for (int n = 1; n <= 22; n++) newer.Execute(B(n), commit: true);
        ArkivStoreCopy later = WaitForCopy(newer, 22);
        IArkivSyncPeer peer = Serving(newer, later);
        SettableSelector selector = new(SyncMode.StateNodes);
        int manifests = 0;
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref manifests) > 1) return Task.FromResult(new StoreManifestMessage { Number = later.Number, Hash = later.Hash, Files = later.Files });
            selector.Set(SyncMode.Full);
            Volatile.Write(ref followed, B(22).Hash!);
            node.Execute(B(21), commit: true);
            selector.Set(SyncMode.StateNodes);
            return offer switch
            {
                "older" => Task.FromResult(new StoreManifestMessage { Number = earlier.Number, Hash = earlier.Hash, Files = earlier.Files }),
                "unknown" => Task.FromResult(new StoreManifestMessage { Number = later.Number, Hash = Keccak.Compute("a block this node has no header of"), Files = later.Files }),
                "canceled" => Task.FromCanceled<StoreManifestMessage>(new CancellationToken(canceled: true)),
                "failed" => Task.FromException<StoreManifestMessage>(new TimeoutException("no manifest in time")),
                _ => Task.FromResult(new StoreManifestMessage { Number = later.Number, Hash = later.Hash, Files = later.Files }),
            };
        });
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(_ => node.Head.Hash == B(21).Hash ? 21UL : 0UL);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector, progress).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner ended on its own");
            Assert.That(Volatile.Read(ref manifests), Is.EqualTo(1), "not asked again");
            Assert.That(node.Head, Is.EqualTo((21UL, B(21).Hash)), "the processed block kept");
            Assert.That(NativeTag(node), Is.EqualTo(B(21).Hash));
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing finished from a copy");
        }
    }

    /// <summary>
    /// An import stages block 20's root before a copy of block 20 is installed, and accepts it after: the root written
    /// last for the block is the import's. The finder looks the installed block up by that root, as block processing
    /// reads it and as a start finds it: with only the install's trie held it reports no state, with only the import's
    /// it reports block 20, while the node runs and after a restart.
    /// </summary>
    [TestCase(true, TestName = "The_finder_follows_an_acceptance_of_the_installed_block_after_the_install(only the install's trie held)")]
    [TestCase(false, TestName = "The_finder_follows_an_acceptance_of_the_installed_block_after_the_install(only the accepted trie held)")]
    public void The_finder_follows_an_acceptance_of_the_installed_block_after_the_install(bool installHeld)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        MemDb db = new();
        Hash256 hash = B(20).Hash!;
        NodeStorage installTrie = new(new MemDb()), importTrie = new(new MemDb());
        Hash256 installRoot = TrieWith(installTrie, 7), importRoot = TrieWith(importTrie, 8);
        IStateReader trie = new StateReader(new RawTrieStore(installHeld ? installTrie : importTrie), new MemDb(), LimboLogs.Instance);
        ulong expected = installHeld ? 0UL : 20UL;
        using (ArkivChain node = Joiner("node", db))
        {
            object import = new();
            node.StageRoot(hash, importRoot, import);
            ArkivChain.CopyDirectory(copy.Directory, node.IncomingStoreDirectory);
            node.InstallStore(B(20).Header, _ => installRoot);
            Assert.That(node.AcceptRoot(hash, import), Is.True);
            ArkivStateReader reader = new(trie, new ArkivRoots(node));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.TrieRootOf(hash), Is.EqualTo(importRoot), "the root written last");
                Assert.That(reader.HasStateForBlock(B(20).Header), Is.EqualTo(!installHeld), "block processing");
                Assert.That(node.InstalledPeerStore?.TrieRoot, Is.EqualTo(importRoot), "the installed store's identity");
                Assert.That(new ArkivFullStateFinder(new FixedAnswer(0), node, RabdiFixture.BlockTreeOver(_tree), reader).FindBestFullState(), Is.EqualTo(expected), "while the node runs");
            }
        }
        using ArkivChain restarted = Joiner("node", db);
        ArkivStateReader after = new(trie, new ArkivRoots(restarted));
        Assert.That(new ArkivFullStateFinder(new FixedAnswer(0), restarted, RabdiFixture.BlockTreeOver(_tree), after).FindBestFullState(), Is.EqualTo(expected), "after a restart");
    }

    /// <summary>
    /// The node stopped before finishing the install of block 20, after an import staged its own root for block 20
    /// before the install and accepted it after: the root written last for the block is the import's, which hides the
    /// install record, and the install is not finished. A start with fast sync on and no earlier state floor finds the
    /// import's trie at block 20, in the node storage the runner is given, and ends state sync. The node reports state as available from block 20 and answers for
    /// it, and the install record stays. When the import's root is the install's, the record is read and the install
    /// finished, as before.
    /// </summary>
    [TestCase(true, TestName = "State_found_at_an_install_hidden_by_a_later_acceptance_is_reported_available(another root accepted)")]
    [TestCase(false, TestName = "State_found_at_an_install_hidden_by_a_later_acceptance_is_reported_available(the install's root accepted)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_found_at_an_install_hidden_by_a_later_acceptance_is_reported_available(bool anotherRoot)
    {
        MemDb db = InstallHiddenByAnAcceptance(anotherRoot, out NodeStorage accepted);
        using ArkivChain restarted = Joiner("node", db);
        ArkivStateReader reader = new(new StateReader(new RawTrieStore(accepted), new MemDb(), LimboLogs.Instance), new ArkivRoots(restarted));
        using IContainer composed = Composed(restarted, reader, B(320));
        IBlockTree tree = composed.Resolve<IBlockTree>();
        tree.Head.Returns(B(20));
        ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
        Assert.That(progress.FindBestFullState(), Is.EqualTo(20UL), "the accepted trie found");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(restarted, Joining(), Pool(), await Trusting(TestItem.PublicKeyA), tree, composed.Resolve<ITreeSyncStore>(), progress,
            nodes: accepted, boundary: composed.Resolve<IStateBoundary>()).Run(timeout.Token);

        Nethermind.JsonRpc.Modules.Eth.IEthRpcModule rpc = composed.Resolve<Nethermind.JsonRpc.Modules.IRpcModuleFactory<Nethermind.JsonRpc.Modules.Eth.IEthRpcModule>>().Create();
        Nethermind.JsonRpc.Modules.Eth.EthCapabilities capabilities = rpc.eth_capabilities().Data!;
        Nethermind.JsonRpc.ResultWrapper<UInt256?> balance = rpc.eth_getBalance(TestItem.AddressA, new Nethermind.Blockchain.Find.BlockParameter(B(20).Hash!));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
            Assert.That(composed.Resolve<IStateBoundary>().OldestStateBlock, Is.EqualTo(20UL), "state recorded as available from block 20");
            Assert.That(capabilities.State.Disabled, Is.False, "state");
            Assert.That(capabilities.Stateproofs.Disabled, Is.False, "state proofs");
            Assert.That(balance.Data, Is.EqualTo((UInt256)(anotherRoot ? 8 : 7)), "the accepted trie's account");
            Assert.That(db.Get(InstallKey) is not null, Is.EqualTo(anotherRoot), "a hidden record kept, a read one finished");
        }
    }

    /// <summary>
    /// The install of block 20 is hidden by a later acceptance, as above, and the node reports state at another block
    /// (block 10), or at block 20 while it follows a sibling of block 20. State sync ends, and block 20 is not recorded
    /// as the oldest with state: its install's state is not what the node found.
    /// </summary>
    [TestCase("another block", TestName = "State_found_elsewhere_is_not_recorded_for_an_install_hidden_by_a_later_acceptance(another block found)")]
    [TestCase("not followed", TestName = "State_found_elsewhere_is_not_recorded_for_an_install_hidden_by_a_later_acceptance(install's block not followed)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_found_elsewhere_is_not_recorded_for_an_install_hidden_by_a_later_acceptance(string found)
    {
        MemDb db = InstallHiddenByAnAcceptance(anotherRoot: true, out NodeStorage accepted);
        Block sibling = RabdiFixture.Sibling(B(20));
        _tree[sibling.Hash!] = sibling;
        Hash256 followed = found == "not followed" ? sibling.Hash! : B(20).Hash!;
        using ArkivChain restarted = Joiner("node", db, () => followed);
        Assert.That(restarted.InstalledPeerStore?.Number, Is.EqualTo(20UL), "the open store is the install's");
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(found == "another block" ? 10UL : 20UL);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        IStateBoundary boundary = Substitute.For<IStateBoundary>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        await Runner(restarted, Joining(), Pool(), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store, progress,
            nodes: accepted, boundary: boundary).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing recorded");
            Assert.That(db.Get(InstallKey), Is.Not.Null, "the record kept");
        }
    }

    /// <summary>
    /// The install of block 20 is hidden by a later acceptance, as above, and the node reports state at block 20. While
    /// the trie of the root written for block 20 is looked up, an import accepts block 20 with yet another root. The
    /// lookup finds the trie it was asked for, but that root is no longer the one written for the block: block 20 is
    /// not recorded as the oldest with state, and state sync ends.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_at_a_hidden_install_is_not_recorded_once_another_root_is_written_for_its_block_during_the_lookup()
    {
        MemDb db = InstallHiddenByAnAcceptance(anotherRoot: true, out NodeStorage accepted);
        Hash256 hash = B(20).Hash!;
        using ArkivChain restarted = Joiner("node", db);
        (ulong Number, Hash256 Hash, Hash256 TrieRoot)? before = restarted.InstalledPeerStore;
        Assert.That(before?.Number, Is.EqualTo(20UL), "the open store is the install's");
        int lookups = 0;
        bool acceptedLater = false;
        INodeStorage nodes = new NodeStorageWithLookupHook(accepted, () =>
        {
            if (lookups++ != 0) return;
            restarted.StageRoot(hash, Keccak.Compute("a later import's account trie"));
            acceptedLater = restarted.AcceptRoot(hash);
        });
        ISyncProgressResolver progress = Substitute.For<ISyncProgressResolver>();
        progress.FindBestFullState().Returns(20UL);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        // The node's state reads the node storage beneath the hook, which counts the runner's own lookups.
        await Runner(restarted, Joining(), Pool(), await Trusting(TestItem.PublicKeyA), RabdiFixture.BlockTreeOver(_tree), store, progress,
            nodes: nodes, boundary: Substitute.For<IStateBoundary>(), state: StateIn(accepted)).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "state sync ended");
            Assert.That(lookups, Is.EqualTo(1), "the trie looked up once");
            Assert.That(acceptedLater, Is.True, "the later import accepted");
            Assert.That(restarted.InstalledPeerStore?.TrieRoot, Is.Not.EqualTo(before?.TrieRoot), "another root written for block 20");
            Assert.That(store.ReceivedCalls(), Is.Empty, "nothing recorded");
            Assert.That(db.Get(InstallKey), Is.Not.Null, "the record kept");
        }
    }

    /// <summary>A node storage that runs an action before each lookup of whether a node is stored.</summary>
    private sealed class NodeStorageWithLookupHook(INodeStorage inner, Action beforeLookup) : INodeStorage
    {
        public INodeStorage.KeyScheme Scheme { get => inner.Scheme; set => inner.Scheme = value; }
        public bool RequirePath => inner.RequirePath;
        public byte[]? Get(Hash256? address, in TreePath path, in ValueHash256 keccak, ReadFlags readFlags = ReadFlags.None) => inner.Get(address, path, keccak, readFlags);
        public void Set(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data, WriteFlags writeFlags = WriteFlags.None) => inner.Set(address, path, hash, data, writeFlags);
        public INodeStorage.IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public void Flush(bool onlyWal) => inner.Flush(onlyWal);
        public void Compact() => inner.Compact();

        public bool KeyExists(in ValueHash256? address, in TreePath path, in ValueHash256 hash)
        {
            beforeLookup();
            return inner.KeyExists(address, path, hash);
        }
    }

    /// <summary>
    /// A copy of block 20 was installed and not finished; an import then accepted block 20 with its own trie root, which
    /// hides the install record. The node starts over the same databases with fast sync on, and Nethermind's finder
    /// reports block 20. With the accepted trie in the node storage the runner is given and no oldest block with state on
    /// record, the first start records block 20 and a second start records nothing again. With only the install's trie
    /// held, and the install's root
    /// staged again for block 20 (the finder reports block 20 through it), nothing is recorded, and once that root is
    /// discarded the node reports no state, as it has none for the block. With state from block 10 on and block 10 on
    /// record as the oldest, block 10 stays, over two starts. The install record stays throughout.
    /// </summary>
    [TestCase("accepted trie", TestName = "State_at_a_hidden_install_is_recorded_once_for_its_written_trie(accepted trie held)")]
    [TestCase("staged trie", TestName = "State_at_a_hidden_install_is_recorded_once_for_its_written_trie(only a staged trie held)")]
    [TestCase("earlier floor", TestName = "State_at_a_hidden_install_is_recorded_once_for_its_written_trie(an earlier oldest block on record)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_at_a_hidden_install_is_recorded_once_for_its_written_trie(string held)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        MemDb db = new(), stateDb = new(), blockInfos = new();
        NodeStorage installNodes = new(new MemDb()), acceptedNodes = new(new MemDb());
        Hash256 hash = B(20).Hash!;
        Hash256 installRoot = TrieWith(installNodes, 7), acceptedRoot = TrieWith(acceptedNodes, 8);
        NodeStorage physical = held == "staged trie" ? installNodes : acceptedNodes;
        Hash256 earlierRoot = TrieWith(physical, 6);
        using (ArkivChain setup = Joiner("node", db))
        {
            if (held == "earlier floor")
            {
                for (int n = 10; n < 20; n++) setup.MapRoot(B(n).Hash!, earlierRoot);
            }
            ArkivChain.CopyDirectory(copy.Directory, setup.IncomingStoreDirectory);
            setup.InstallStore(B(20).Header, _ => installRoot);
            setup.StageRoot(hash, acceptedRoot);
            Assert.That(setup.AcceptRoot(hash), Is.True, "accepted");
        }
        if (held == "earlier floor") new StateBoundaryStore(stateDb, blockInfos, null).OldestStateBlock = 10;
        ulong? oldest = held switch { "accepted trie" => 20UL, "earlier floor" => 10UL, _ => null };
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        for (int start = 1; start <= (held == "staged trie" ? 1 : 2); start++)
        {
            using ArkivChain node = Joiner("node", db);
            ArkivStateReader reader = new(new StateReader(new RawTrieStore(physical), new MemDb(), LimboLogs.Instance), new ArkivRoots(node));
            StateBoundaryStore boundary = new(stateDb, blockInfos, null);
            using IContainer composed = Composed(node, reader, B(20), boundary);
            IBlockTree tree = composed.Resolve<IBlockTree>();
            tree.Head.Returns(B(20));
            ITreeSyncStore real = composed.Resolve<ITreeSyncStore>();
            ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
            int recorded = 0;
            store.When(s => s.FinalizeSync(Arg.Any<BlockHeader>())).Do(c =>
            {
                recorded++;
                real.FinalizeSync(c.Arg<BlockHeader>());
            });
            ISyncProgressResolver progress = composed.Resolve<ISyncProgressResolver>();
            if (held == "staged trie") node.StageRoot(hash, installRoot);
            ulong found = progress.FindBestFullState();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            await Runner(node, Joining(), Pool(), trustedNodes, tree, store, progress, nodes: physical, boundary: boundary).Run(timeout.Token);
            if (held == "staged trie") node.DiscardRoot(hash);

            Nethermind.JsonRpc.Modules.Eth.IEthRpcModule rpc = composed.Resolve<Nethermind.JsonRpc.Modules.IRpcModuleFactory<Nethermind.JsonRpc.Modules.Eth.IEthRpcModule>>().Create();
            Nethermind.JsonRpc.Modules.Eth.EthCapabilities capabilities = rpc.eth_capabilities().Data!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.EqualTo(20UL), $"start {start}: Nethermind's finder reports block 20");
                Assert.That(timeout.IsCancellationRequested, Is.False, $"start {start}: state sync ended");
                Assert.That(recorded, Is.EqualTo(held == "accepted trie" && start == 1 ? 1 : 0), $"start {start}: recorded");
                Assert.That(boundary.OldestStateBlock, Is.EqualTo(oldest), $"start {start}: the oldest block with state");
                Assert.That(capabilities.State.Disabled, Is.EqualTo(oldest is null), $"start {start}: state reported");
                Assert.That(capabilities.Stateproofs.Disabled, Is.EqualTo(oldest is null), $"start {start}: state proofs reported");
                if (held == "staged trie") Assert.That(progress.FindBestFullState(), Is.Zero, "no state once the staged root is discarded");
                Assert.That(db.Get(InstallKey), Is.Not.Null, $"start {start}: the record kept");
            }
        }
    }

    /// <summary>
    /// An arkiv database in which a copy of block 20 was installed and not finished, after an import staged a root for
    /// block 20 and before it accepted it: <paramref name="anotherRoot"/> chooses the import's root over the install's,
    /// which hides the install record. The accepted root's trie, with one account of balance 8 (7 for the install's own
    /// root), is in <paramref name="accepted"/>.
    /// </summary>
    private MemDb InstallHiddenByAnAcceptance(bool anotherRoot, out NodeStorage accepted)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        MemDb db = new();
        Hash256 hash = B(20).Hash!;
        NodeStorage installTrie = new(new MemDb()), importTrie = new(new MemDb());
        Hash256 installRoot = TrieWith(installTrie, 7), importRoot = TrieWith(importTrie, 8);
        using (ArkivChain node = Joiner("node", db))
        {
            object import = new();
            node.StageRoot(hash, anotherRoot ? importRoot : installRoot, import);
            ArkivChain.CopyDirectory(copy.Directory, node.IncomingStoreDirectory);
            node.InstallStore(B(20).Header, _ => installRoot);
            Assert.That(node.AcceptRoot(hash, import), Is.True, "accepted");
        }
        Assert.That(db.Get(InstallKey), Is.Not.Null, "the install not finished");
        accepted = anotherRoot ? importTrie : installTrie;
        return db;
    }

    /// <summary>
    /// An import accepts block 20's mapping while a copy of block 20 publishes, just as the installed store's identity
    /// reads the mapping the install wrote: the acceptance is written after the install's, so its root is the one written
    /// last, and the identity names it once both are done.
    /// </summary>
    [Test]
    public void An_acceptance_as_the_installed_store_is_checked_is_followed()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        ArkivRootMapTests.RootWriteFailingDb db = new();
        Hash256 hash = B(20).Hash!;
        Hash256 installRoot = Keccak.Compute("the install's trie"), importRoot = Keccak.Compute("the import's trie");
        using ArkivChain node = Joiner("node", db);
        object import = new();
        node.StageRoot(hash, importRoot, import);
        ArkivChain.CopyDirectory(copy.Directory, node.IncomingStoreDirectory);
        Task<bool>? acceptance = null;
        // Armed as the publication's batch opens: the next mapping read is the installed store's check, after its value.
        node.InstallStore(B(20).Header, _ => installRoot, ensureWanted: () => db.InsideNextRootRead(() =>
        {
            acceptance = Task.Run(() => node.AcceptRoot(hash, import));
            // Time to land inside the check, which it must not.
            acceptance.Wait(TimeSpan.FromSeconds(1));
        }));

        Assert.That(acceptance, Is.Not.Null, "accepted as the installed store was checked");
        Assert.That(acceptance!.Wait(TimeSpan.FromSeconds(30)) && acceptance.Result, Is.True, "accepted");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.TrieRootOf(hash), Is.EqualTo(importRoot), "the root written last");
            Assert.That(node.InstalledPeerStore?.TrieRoot, Is.EqualTo(importRoot), "the installed store's identity");
        }
    }

    /// <summary>A trie in <paramref name="nodes"/> holding one account with <paramref name="balance"/>; returns its root.</summary>
    private static Hash256 TrieWith(NodeStorage nodes, ulong balance)
    {
        StateTree state = new(new Nethermind.Trie.Pruning.RawScopedTrieStore(nodes), LimboLogs.Instance);
        state.Set(TestItem.AddressA, new Account(1, balance));
        state.Commit();
        return state.RootHash;
    }

    /// <summary>
    /// The node stopped before finishing the install of block 20, and starts on that store or on another one put at its
    /// location (a store at a sibling of block 10), with the install's arkiv database. Out of state sync mode, only the
    /// installed store is finished as the install. In state sync mode, the install whose store is not open does not stop
    /// a copy of its own block, which is fetched and installed, and then finished.
    /// </summary>
    [TestCase("installed", TestName = "Only_the_installed_store_is_finished_as_the_install(installed store)")]
    [TestCase("other", TestName = "Only_the_installed_store_is_finished_as_the_install(another store)")]
    [TestCase("other, state sync", TestName = "Only_the_installed_store_is_finished_as_the_install(another store, in state sync mode)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task Only_the_installed_store_is_finished_as_the_install(string start)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy offered);
        IArkivSyncPeer peer = Serving(server, offered);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        MemDb db = await InstallAndStop(peer, trustedNodes);
        Block other = RabdiFixture.Sibling(B(10));
        _tree[other.Hash!] = other;
        using (ArkivChain elsewhere = Open("other"))
        {
            for (int n = 1; n < 10; n++) elsewhere.Execute(B(n), commit: true);
            elsewhere.Execute(other, commit: true);
        }
        int manifests = Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest));

        using ArkivChain restarted = Joiner(start == "installed" ? "node" : "other", db, () => B(20).Hash);
        bool pending = restarted.PublishedInstall?.Number == 20;
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();
        SettableSelector selector = new(start == "other, state sync" ? SyncMode.StateNodes : SyncMode.Full);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(start == "other, state sync" ? 60 : 3));
        await Runner(restarted, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), store, selector).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending, Is.True, "the install waited to be finished");
            if (start == "other")
            {
                Assert.That(store.ReceivedCalls(), Is.Empty, "not finished");
                Assert.That(restarted.PublishedInstall?.Number, Is.EqualTo(20UL), "the install kept");
                Assert.That(NativeTag(restarted), Is.EqualTo(other.Hash), "the store as it was");
            }
            else
            {
                Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
                store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
                Assert.That(restarted.PublishedInstall, Is.Null, "the install finished");
                Assert.That(NativeTag(restarted), Is.EqualTo(B(20).Hash));
            }
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) > manifests, Is.EqualTo(start == "other, state sync"), "a copy asked for");
        }
    }

    /// <summary>
    /// After the install of block 20, the node processes block 21 on the store. While the head record is written (the
    /// store's native head is already block 21), the installed block is not reported; nor after a failure of that write,
    /// which leaves the store at block 21 natively.
    /// </summary>
    [TestCase(false, TestName = "An_installed_store_is_not_reported_once_a_block_is_adopted_on_it(head recorded)")]
    [TestCase(true, TestName = "An_installed_store_is_not_reported_once_a_block_is_adopted_on_it(head record fails)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_installed_store_is_not_reported_once_a_block_is_adopted_on_it(bool fault)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        WatchedDb db = new();
        using ArkivChain node = Joiner("node", db);
        using (CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2)))
        {
            await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
        }
        ArkivFullStateFinder finder = new(new FixedAnswer(0), node, RabdiFixture.BlockTreeOver(_tree), LocalTrie(node, held: true));
        Assert.That(finder.FindBestFullState(), Is.EqualTo(20UL), "the installed store");
        Hash256? nativeThen = null;
        ulong? reportedThen = null;
        db.AtHeadWrite = () =>
        {
            nativeThen = NativeTag(node);
            reportedThen = finder.FindBestFullState();
            if (fault) throw new IOException("the head record is not written");
        };

        if (fault) Assert.Throws<IOException>(() => node.Execute(B(21), commit: true));
        else node.Execute(B(21), commit: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nativeThen, Is.EqualTo(B(21).Hash), "the native head moved first");
            Assert.That(reportedThen, Is.Zero, "not reported while the head is recorded");
            Assert.That(finder.FindBestFullState(), Is.Zero, "not reported after");
        }
    }

    /// <summary>
    /// The installed block's local trie is looked up by the root written for the install. After a start, a root staged
    /// for block 20 (an unrelated trie the node holds, or the empty one) is what block processing reads for it, and does
    /// not make a missing installed trie count; with the installed trie there, the block is reported whatever is staged.
    /// </summary>
    [TestCase("unrelated", false, TestName = "The_installed_trie_is_looked_up_by_the_root_written_for_the_install(unrelated trie staged)")]
    [TestCase("empty", false, TestName = "The_installed_trie_is_looked_up_by_the_root_written_for_the_install(empty trie staged)")]
    [TestCase("unrelated", true, TestName = "The_installed_trie_is_looked_up_by_the_root_written_for_the_install(installed trie held)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task The_installed_trie_is_looked_up_by_the_root_written_for_the_install(string staged, bool installedHeld)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        MemDb db = new();
        Hash256 installedRoot;
        using (ArkivChain installing = Joiner("node", db))
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
            await Runner(installing, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
            installedRoot = installing.TrieRootOf(B(20).Hash)!;
        }
        // Started again, so that no mapping of block 20 is cached before one is staged.
        using ArkivChain node = Joiner("node", db);
        Hash256 stagedRoot = staged == "empty" ? Keccak.EmptyTreeHash : Keccak.Compute("an unrelated account trie");
        IStateReader trie = Substitute.For<IStateReader>();
        trie.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(c =>
            c.Arg<BlockHeader?>()?.StateRoot is { } root && (root == stagedRoot || installedHeld && root == installedRoot));
        ArkivFullStateFinder finder = new(new FixedAnswer(0), node, RabdiFixture.BlockTreeOver(_tree), new ArkivStateReader(trie, new ArkivRoots(node)));

        node.StageRoot(B(20).Hash!, stagedRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.TrieRootOf(B(20).Hash), Is.EqualTo(stagedRoot), "block processing reads the staged root");
            Assert.That(finder.FindBestFullState(), Is.EqualTo(installedHeld ? 20UL : 0UL));
        }
    }

    /// <summary>
    /// The installed block's answer reads no head record (the installed store's identity is checked as it opens and as
    /// it publishes), and the identity is read without allocating.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task The_installed_block_s_answer_reads_no_head_record()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        WatchedDb db = new();
        using ArkivChain node = Joiner("node", db);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
        ArkivFullStateFinder finder = new(new FixedAnswer(0), node, RabdiFixture.BlockTreeOver(_tree), LocalTrie(node, held: true));

        int headReads = db.HeadReads;
        ulong found = 0;
        for (int i = 0; i < 1_000; i++) found += finder.FindBestFullState();
        headReads = db.HeadReads - headReads;
        for (int i = 0; i < 1_000; i++) _ = node.InstalledPeerStore;
        long allocated = AllocationWindows.Fewest(() =>
        {
            for (int i = 0; i < 10_000; i++) _ = node.InstalledPeerStore;
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(1_000UL * 20));
            Assert.That(headReads, Is.Zero);
            Assert.That(allocated, Is.Zero);
        }
    }

    /// <summary>
    /// After the install of block 20 the node stops with its recorded head at block 21, past the store's commit, as a
    /// block that changed nothing the store keeps durably leaves it. At the next start the installed block is not
    /// reported: it is not the recorded head.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task An_installed_block_behind_the_recorded_head_is_not_reported_after_a_start()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        MemDb db = new();
        using (ArkivChain node = Joiner("node", db))
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
            await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, Serving(server, copy))), await Trusting(TestItem.PublicKeyA)).Run(timeout.Token);
        }
        byte[] head = new byte[sizeof(ulong) + Hash256.Size];
        BinaryPrimitives.WriteUInt64BigEndian(head, 21);
        B(21).Hash!.Bytes.CopyTo(head.AsSpan(sizeof(ulong)));
        db.Set([0x05, (byte)'H'], head);

        using ArkivChain restarted = Joiner("node", db);
        Hash256 installedRoot = restarted.TrieRootOf(B(20).Hash)!;
        IStateReader trie = Substitute.For<IStateReader>();
        trie.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(c => c.Arg<BlockHeader?>()?.StateRoot == installedRoot);
        ArkivFullStateFinder finder = new(new FixedAnswer(0), restarted, RabdiFixture.BlockTreeOver(_tree), new ArkivStateReader(trie, new ArkivRoots(restarted)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(NativeTag(restarted), Is.EqualTo(B(20).Hash), "the store reopens at the installed block");
            Assert.That(restarted.Head, Is.EqualTo((21UL, B(21).Hash)), "the recorded head");
            Assert.That(finder.FindBestFullState(), Is.Zero);
        }
    }

    /// <summary>A database that runs <see cref="AtHeadWrite"/> as the head record is written, and counts its reads.</summary>
    private sealed class WatchedDb : MemDb
    {
        private static readonly byte[] HeadKey = [0x05, (byte)'H'];

        public Action? AtHeadWrite { get; set; }
        public int HeadReads { get; private set; }

        public override byte[]? Get(ReadOnlySpan<byte> key, ReadFlags flags = ReadFlags.None)
        {
            if (key.SequenceEqual(HeadKey)) HeadReads++;
            return base.Get(key, flags);
        }

        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (key.SequenceEqual(HeadKey) && AtHeadWrite is { } hook)
            {
                AtHeadWrite = null;
                hook();
            }
            base.Set(key, value, flags);
        }
    }

    /// <summary>A full-state finder with a fixed answer.</summary>
    private sealed class FixedAnswer(ulong found) : IFullStateFinder
    {
        public ulong FindBestFullState() => found;
    }

    /// <summary>A database that runs <see cref="AtScan"/> as each scan of all its entries starts.</summary>
    private sealed class ScannedDb : MemDb, IDb
    {
        public Action? AtScan { get; set; }

        IEnumerable<KeyValuePair<byte[], byte[]>> IDb.GetAll(bool ordered)
        {
            AtScan?.Invoke();
            return base.GetAll(ordered);
        }
    }

    /// <summary>
    /// The plugin's full-state finder over <paramref name="node"/> and the stock one, for a node whose head is block 0
    /// and whose best known header is 300 blocks past block 20, with the local trie of the installed block 20.
    /// </summary>
    private IFullStateFinder Finder(ArkivChain node)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        BlockHeader genesis = tree.FindHeader(RabdiFixture.GenesisHash, BlockTreeLookupOptions.None)!;
        tree.Head.Returns(new Block(genesis));
        tree.BestSuggestedHeader.Returns(B(320).Header);
        IStateReader reader = LocalTrie(node, held: true);
        return new ArkivFullStateFinder(new FullStateFinder(tree, reader), node, tree, reader);
    }

    /// <summary>
    /// A failure outside the handling of the copy at hand, here a read of the block tree as the copy's header is looked
    /// up, does not end state sync, which nothing would start again before the node restarts: the runner starts over after
    /// a pause, asks the peer again and installs its copy.
    /// </summary>
    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task State_sync_starts_over_after_a_failure_outside_a_copy_and_installs_it()
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        using ArkivChain node = Joiner("node", new MemDb());
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        int lookups = 0;
        tree.FindHeader(Arg.Is<Hash256>(static h => h == B(20).Hash), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>())
            .Returns(_ => ++lookups == 1 ? throw new IOException("the block tree could not be read") : B(20).Header);
        ITreeSyncStore store = Substitute.For<ITreeSyncStore>();

        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, tree, store).Run(timeout.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
            Assert.That(lookups, Is.GreaterThan(1), "the header looked up again after the failure");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.EqualTo(2), "the peer asked again");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(Chunks(copy)), "its copy downloaded once");
            store.Received(1).FinalizeSync(Arg.Is<BlockHeader>(h => h.Hash == B(20).Hash));
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "installed");
        }
    }

    /// <summary>
    /// A trusted peer names the files of its copy. The runner refuses a manifest when it reaches a file that would land
    /// outside the download directory, by a path that climbs out of it or by a rooted one, and goes on polling. In these
    /// two cases that file is the first one named, so no chunk is asked for and no file is written from the manifest.
    /// </summary>
    [TestCase(true, TestName = "A_copy_naming_a_file_outside_the_download_directory_is_refused(a path that climbs out)")]
    [TestCase(false, TestName = "A_copy_naming_a_file_outside_the_download_directory_is_refused(a rooted path)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_naming_a_file_outside_the_download_directory_is_refused(bool climbsOut)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        using ArkivChain node = Joiner("node", new MemDb());
        (ulong, Hash256) before = node.Head;
        string outside = climbsOut
            ? Path.Combine(Path.GetDirectoryName(node.IncomingStoreDirectory)!, "outside")
            : Path.Combine(_directory, "outside");
        string named = climbsOut ? Path.Combine("..", "outside") : outside;
        IArkivSyncPeer peer = Serving(server, copy);
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StoreManifestMessage { Number = copy.Number, Hash = copy.Hash, Files = [(named, copy.Files[0].Size), .. copy.Files.Skip(1)] });

        await RunUntil(Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes), () => Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) >= 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero, "nothing asked for");
            Assert.That(File.Exists(outside), Is.False, "nothing written outside the download directory");
            Assert.That(node.Head, Is.EqualTo(before), "nothing installed");
        }
    }

    /// <summary>
    /// Nethermind's forward sync starts after its sync pivot, so a copy is taken only of a block past it: a copy of the
    /// block after the pivot is installed, and a copy of the pivot itself is asked for nothing.
    /// </summary>
    [TestCase(19UL, true, TestName = "A_copy_is_taken_only_past_the_sync_pivot(the block after it)")]
    [TestCase(20UL, false, TestName = "A_copy_is_taken_only_past_the_sync_pivot(the pivot itself)")]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public async Task A_copy_is_taken_only_past_the_sync_pivot(ulong pivot, bool taken)
    {
        using ArkivChain server = ServingAt(20, out ArkivStoreCopy copy);
        IArkivSyncPeer peer = Serving(server, copy);
        TrustedNodesManager trustedNodes = await Trusting(TestItem.PublicKeyA);
        using ArkivChain node = Joiner("node", new MemDb());
        (ulong, Hash256) before = node.Head;
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.SyncPivot.Returns((pivot, B((int)pivot).Hash!));
        ArkivStateSyncRunner runner = Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, tree, Substitute.For<ITreeSyncStore>());

        if (taken)
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(1));
            await runner.Run(timeout.Token);
            Assert.That(timeout.IsCancellationRequested, Is.False, "the runner finished");
        }
        else
        {
            await RunUntil(runner, () => Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)) >= 2);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.EqualTo(taken ? Chunks(copy) : 0));
            Assert.That(node.Head, Is.EqualTo(taken ? (20UL, B(20).Hash!) : before));
        }
    }

    /// <summary>A sync mode selector whose mode a test sets; each change is announced as the node's selector announces it.</summary>
    private sealed class SettableSelector(SyncMode mode, Action? onWaitForMode = null) : ISyncModeSelector
    {
        public SyncMode Current { get; private set; } = mode;

        private event EventHandler<SyncModeChangedEventArgs>? ModeChanged;

        event EventHandler<SyncModeChangedEventArgs> ISyncModeSelector.Changed
        {
            add
            {
                ModeChanged += value;
                onWaitForMode?.Invoke();
            }
            remove
            {
                ModeChanged -= value;
            }
        }

        public void Set(SyncMode value)
        {
            SyncMode previous = Current;
            Current = value;
            ModeChanged?.Invoke(this, new SyncModeChangedEventArgs(previous, value));
        }

        public Task StartAsync() => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public void Update() { }

        public void Dispose() { }
    }

    /// <summary>
    /// A node that installs <paramref name="peer"/>'s copy and stops as it would finish syncing from it: the sync store's
    /// finalization is where the stop lands. Returns the node's database, <paramref name="into"/> when given.
    /// </summary>
    private async Task<MemDb> InstallAndStop(IArkivSyncPeer peer, TrustedNodesManager trustedNodes, MemDb? into = null)
    {
        MemDb db = into ?? new();
        using CancellationTokenSource stop = new(TimeSpan.FromMinutes(1));
        ITreeSyncStore stopping = Substitute.For<ITreeSyncStore>();
        stopping.When(static s => s.FinalizeSync(Arg.Any<BlockHeader>())).Do(_ =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        });
        using ArkivChain node = Joiner("node", db);
        await Runner(node, Joining(), Pool(SyncPeer(TestItem.PublicKeyA, peer)), trustedNodes, RabdiFixture.BlockTreeOver(_tree), stopping).Run(stop.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stop.IsCancellationRequested, Is.True, "stopped at the finalization");
            Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)), "published");
            Assert.That(node.PublishedInstall, Is.EqualTo((20UL, B(20).Hash!, node.TrieRootOf(B(20).Hash)!)), "not finished");
        }
        return db;
    }

    /// <summary>Runs <paramref name="runner"/> until <paramref name="condition"/> holds, then stops it; the runner must not end first.</summary>
    private static async Task RunUntil(ArkivStateSyncRunner runner, Func<bool> condition)
    {
        using CancellationTokenSource stop = new();
        Task run = runner.Run(stop.Token);
        try
        {
            Assert.That(() => condition() || run.IsCompleted, Is.True.After(60_000, 50));
            Assert.That(condition(), Is.True, "the runner ended before the condition held");
        }
        finally
        {
            await stop.CancelAsync();
            await run;
        }
    }

    /// <summary>A node that serves a copy of its store at block <paramref name="number"/>.</summary>
    private ArkivChain ServingAt(int number, out ArkivStoreCopy copy)
    {
        ArkivChain server = Open("server");
        for (int n = 1; n <= number; n++) server.Execute(B(n), commit: true);
        copy = WaitForCopy(server, (ulong)number);
        return server;
    }

    /// <summary>
    /// A node joining by state sync, with its genesis trie recorded, that follows the chain ending at the block
    /// <paramref name="tip"/> names (every block when none is given).
    /// </summary>
    private ArkivChain Joiner(string name, IDb db, Func<Hash256?>? tip = null, TimeProvider? clock = null)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        if (tip is not null) tree.WithCanonicalTip(_tree, tip);
        ArkivChain node = RabdiFixture.OpenChain(Path.Combine(_directory, name), db, tree, rollbackRetryClock: clock).FollowedBy(tree, _tree);
        // A node records its genesis account trie as its genesis loads; this one has no trie, so an empty one.
        if (node.TrieRootOf(node.GenesisHash) is null) node.MapRoot(node.GenesisHash, Keccak.EmptyTreeHash);
        return node;
    }

    private static ArkivConfig Joining() => new() { Enabled = true, AllowUnverifiedStateSync = true };

    /// <summary>
    /// A joining node composed as Nethermind composes one with Arkiv's module (the rabdi preset with state sync from peers
    /// on) over <paramref name="node"/>, with <paramref name="stateReader"/> for its state (without one, the state reader
    /// the composition registers) and a block tree whose head is still block 0 and whose best known header is
    /// <paramref name="bestKnown"/>'s.
    /// </summary>
    private IContainer Composed(ArkivChain node, IStateReader? stateReader, Block bestKnown, StateBoundaryStore? boundary = null,
        ILogManager? pruningEveryBlock = null)
    {
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        BlockHeader genesis = tree.FindHeader(RabdiFixture.GenesisHash, BlockTreeLookupOptions.None)!;
        tree.Head.Returns(new Block(genesis));
        tree.BestSuggestedHeader.Returns(bestKnown.Header);
        ConfigProvider config = new();
        Dictionary<string, string> settings = new()
        {
            ["Init.BaseDbPath"] = Path.Combine(_directory, "db"),
            ["Arkiv.GenesisFile"] = RabdiFixture.GenesisFile,
            ["Arkiv.AllowUnverifiedStateSync"] = "true",
            ["Sync.FastSync"] = "true",
            ["Sync.SnapSync"] = "true",
        };
        if (pruningEveryBlock is not null)
        {
            // Memory pruning that persists a block's state after each block, its log read through pruningEveryBlock.
            settings["Sync.SnapServingEnabled"] = "false";
            settings["Pruning.PruningBoundary"] = "64";
            settings["Pruning.MinUnpersistedBlockCount"] = "1";
            settings["Pruning.MaxUnpersistedBlockCount"] = "1";
        }
        config.AddSource(new ArgsConfigSource(settings));
        using (Stream preset = BuiltInConfigs.Open("rabdi") ?? throw new InvalidOperationException("no built-in rabdi configuration"))
            config.AddSource(new JsonConfigSource(preset));
        config.Initialize();
        ChainSpec spec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(RabdiFixture.GenesisFile);
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new PseudoNethermindModule(spec, config, LimboLogs.Instance))
            .AddModule(new TestEnvironmentModule(TestItem.PrivateKeyA, _directory))
            .AddModule(new ArkivModule(spec))
            .AddSingleton(node)
            .AddSingleton(tree);
        if (pruningEveryBlock is not null) builder.AddSingleton(pruningEveryBlock);
        if (stateReader is not null) builder.AddSingleton(stateReader);
        // A boundary over databases a test keeps across starts.
        if (boundary is not null) builder.AddSingleton<IStateBoundary>(boundary).AddSingleton<IStateBoundaryWriter>(boundary);
        return builder.Build();
    }

    /// <summary>
    /// <paramref name="node"/>'s state reader as Arkiv maps it (<see cref="ArkivStateReader"/>), over a local trie that
    /// holds only the root built as block 20's store was installed, or nothing when <paramref name="held"/> is false.
    /// </summary>
    private static IStateReader LocalTrie(ArkivChain node, bool held)
    {
        Hash256 installed = node.TrieRootOf(B(20).Hash) ?? throw new InvalidOperationException("no local trie root recorded at the install");
        IStateReader trie = Substitute.For<IStateReader>();
        trie.HasStateForBlock(Arg.Any<BlockHeader?>()).Returns(c => held && c.Arg<BlockHeader?>()?.StateRoot == installed);
        return new ArkivStateReader(trie, new ArkivRoots(node));
    }

    private ArkivStateSyncRunner Runner(ArkivChain node, ArkivConfig config, ISyncPeerPool peers, ITrustedNodesManager trustedNodes) =>
        Runner(node, config, peers, trustedNodes, RabdiFixture.BlockTreeOver(_tree), Substitute.For<ITreeSyncStore>());

    private static ArkivStateSyncRunner Runner(ArkivChain node, ArkivConfig config, ISyncPeerPool peers, ITrustedNodesManager trustedNodes,
        IBlockTree blockTree, ITreeSyncStore treeSyncStore, ISyncProgressResolver? progress = null, SyncMode mode = SyncMode.StateNodes,
        INodeStorage? nodes = null, IStateBoundary? boundary = null, IWorldStateManager? state = null, TimeProvider? time = null) =>
        Runner(node, config, peers, trustedNodes, blockTree, treeSyncStore, new StaticSelector(mode), progress, nodes, boundary, state, time);

    /// <summary>
    /// A runner over <paramref name="node"/>. Without <paramref name="boundary"/>, the oldest block with state is already
    /// recorded (<see cref="Recorded"/>), so the runner records none; without <paramref name="state"/>, the node serves a
    /// trie only once its root node is in the node storage (<see cref="StateIn"/>).
    /// </summary>
    private static ArkivStateSyncRunner Runner(ArkivChain node, ArkivConfig config, ISyncPeerPool peers, ITrustedNodesManager trustedNodes,
        IBlockTree blockTree, ITreeSyncStore treeSyncStore, ISyncModeSelector selector, ISyncProgressResolver? progress = null,
        INodeStorage? nodes = null, IStateBoundary? boundary = null, IWorldStateManager? state = null, TimeProvider? time = null)
    {
        INodeStorage storage = nodes ?? new NodeStorage(new MemDb());
        return new(
            node,
            config,
            selector,
            progress ?? Substitute.For<ISyncProgressResolver>(),
            peers,
            trustedNodes,
            blockTree,
            storage,
            treeSyncStore,
            Roomy(),
            LimboLogs.Instance,
            boundary ?? Recorded(),
            state ?? StateIn(storage))
        {
            StateRecordClock = time ?? TimeProvider.System,
        };
    }

    /// <summary>A boundary on which the oldest block with state is already recorded, at genesis: the runner records none.</summary>
    internal static IStateBoundary Recorded()
    {
        IStateBoundary boundary = Substitute.For<IStateBoundary>();
        boundary.OldestStateBlock.Returns((ulong?)0);
        return boundary;
    }

    /// <summary>
    /// The node's state as far as <paramref name="nodes"/> holds it: a trie is served only once its root node is there,
    /// and persisting the trie store's cache writes nothing.
    /// </summary>
    internal static IWorldStateManager StateIn(INodeStorage nodes)
    {
        IStateReader reader = Substitute.For<IStateReader>();
        reader.HasStateForBlock(Arg.Any<BlockHeader?>())
            .Returns(c => c.Arg<BlockHeader?>()?.StateRoot is { } root && nodes.KeyExists(null, TreePath.Empty, root.ValueHash256));
        IWorldStateManager state = Substitute.For<IWorldStateManager>();
        state.GlobalStateReader.Returns(reader);
        return state;
    }

    /// <summary>A clock whose timers fire at once, keeping each pause asked for.</summary>
    private sealed class ImmediateClock : TimeProvider
    {
        private readonly List<TimeSpan> _pauses = [];

        public TimeSpan[] Pauses
        {
            get
            {
                lock (_pauses) return [.. _pauses];
            }
        }

        /// <summary>Runs as each pause is asked for, before it ends.</summary>
        public Action? OnPause { get; set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_pauses) _pauses.Add(dueTime);
            OnPause?.Invoke();
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Fired();
        }

        private sealed class Fired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private async Task<TrustedNodesManager> Trusting(params PublicKey[] keys)
    {
        TrustedNodesManager trustedNodes = new(Path.Combine(_directory, "trusted-nodes.json"), LimboLogs.Instance);
        foreach (PublicKey key in keys) await trustedNodes.AddAsync(new Enode(key, IPAddress.Loopback, 30303), updateFile: false);
        return trustedNodes;
    }

    private static ISyncPeerPool Pool(params ISyncPeer[] connected)
    {
        ISyncPeerPool peers = Substitute.For<ISyncPeerPool>();
        peers.InitializedPeers.Returns(connected.Select(static p => new PeerInfo(p)).ToArray());
        return peers;
    }

    private static int Calls(IArkivSyncPeer peer, string method) => peer.ReceivedCalls().Count(c => c.GetMethodInfo().Name == method);

    private static long Chunks(ArkivStoreCopy copy) => copy.Files.Sum(static f => (f.Size + ArkivSyncProtocol.MaxChunk - 1) / ArkivSyncProtocol.MaxChunk);

    private static StoreManifestMessage Manifest(ulong number, string hash, long size) =>
        new() { Number = number, Hash = Keccak.Compute(hash), Files = [("mdbx.dat", size)] };

    /// <summary>An arkiv/1 peer serving <paramref name="copy"/> straight from <paramref name="server"/>.</summary>
    private static IArkivSyncPeer Serving(ArkivChain server, ArkivStoreCopy copy)
    {
        IArkivSyncPeer peer = Substitute.For<IArkivSyncPeer>();
        peer.GetStoreManifest(Arg.Any<ulong>(), Arg.Any<CancellationToken>())
            .Returns(_ => new StoreManifestMessage { Number = copy.Number, Hash = copy.Hash, Files = copy.Files });
        peer.GetStoreChunk(Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(c => server.ReadServedChunk(c.ArgAt<Hash256>(0), c.ArgAt<int>(1), c.ArgAt<long>(2), c.ArgAt<int>(3)) ?? []);
        return peer;
    }

    /// <summary>A file system whose every directory is a plain one on a single drive with room to spare.</summary>
    private static IFileSystem Roomy()
    {
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        fileSystem.DirectoryInfo.New(Arg.Any<string>()).Returns(static c =>
        {
            IDirectoryInfo directory = Substitute.For<IDirectoryInfo>();
            directory.FullName.Returns(c.Arg<string>());
            directory.Exists.Returns(true);
            directory.LinkTarget.Returns((string?)null);
            directory.EnumerateDirectories().Returns(Array.Empty<IDirectoryInfo>());
            directory.ResolveLinkTarget(returnFinalTarget: true).Returns((IFileSystemInfo?)null);
            return directory;
        });
        IDriveInfo drive = Drive(Path.GetPathRoot(Path.GetTempPath())!, long.MaxValue);
        fileSystem.DriveInfo.GetDrives().Returns([drive]);
        return fileSystem;
    }

    /// <summary>A connected peer whose authenticated key is <paramref name="key"/>, speaking arkiv/1 as <paramref name="arkiv"/>.</summary>
    private static ISyncPeer SyncPeer(PublicKey key, IArkivSyncPeer arkiv)
    {
        ISyncPeer peer = Substitute.For<ISyncPeer>();
        peer.Node.Returns(new Node(key, "127.0.0.1", 30303));
        peer.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out Arg.Any<IArkivSyncPeer>()!)
            .Returns(c =>
            {
                c[1] = arkiv;
                return true;
            });
        return peer;
    }

    [Test]
    [Platform(Exclude = "MacOsX")] // GetDriveInfos lists no drives on macOS
    public void State_sync_free_space_uses_the_incoming_directory_drive()
    {
        const long MainDriveFreeSpace = 1;
        const long IncomingDriveFreeSpace = 2;
        string mainRoot = Path.GetPathRoot(Path.GetTempPath())!;
        string incomingRoot = Path.Combine(mainRoot, "mounted") + Path.DirectorySeparatorChar;
        string incoming = Path.Combine(incomingRoot, "arkiv.incoming");
        IDirectoryInfo directory = Substitute.For<IDirectoryInfo>();
        directory.FullName.Returns(incoming);
        directory.Exists.Returns(true);
        directory.LinkTarget.Returns((string?)null);
        directory.EnumerateDirectories().Returns(Array.Empty<IDirectoryInfo>());
        directory.ResolveLinkTarget(returnFinalTarget: true).Returns((IFileSystemInfo?)null);
        IDirectoryInfo ordinaryDirectory = Substitute.For<IDirectoryInfo>();
        ordinaryDirectory.FullName.Returns(mainRoot);
        ordinaryDirectory.Exists.Returns(true);
        ordinaryDirectory.LinkTarget.Returns((string?)null);

        IDriveInfo mainDrive = Drive(mainRoot, MainDriveFreeSpace);
        IDriveInfo incomingDrive = Drive(incomingRoot, IncomingDriveFreeSpace);
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        fileSystem.DirectoryInfo.New(Arg.Any<string>()).Returns(ordinaryDirectory);
        fileSystem.DirectoryInfo.New(incoming).Returns(directory);
        fileSystem.DriveInfo.GetDrives().Returns([incomingDrive, mainDrive]);

        Assert.That(ArkivStateSyncRunner.GetAvailableFreeSpace(fileSystem, incoming), Is.EqualTo(IncomingDriveFreeSpace));
    }

    private static IDriveInfo Drive(string root, long availableFreeSpace)
    {
        IDriveInfo drive = Substitute.For<IDriveInfo>();
        drive.RootDirectory.FullName.Returns(root);
        drive.AvailableFreeSpace.Returns(availableFreeSpace);
        return drive;
    }

    [TestCase(-1L)]
    [TestCase(long.MaxValue)]
    [TestCase(1025L)]
    public void Manifest_rejects_unbounded_file_size(long size) =>
        Assert.Throws<InvalidDataException>(() => ArkivStateSyncRunner.ValidateManifest(
            new StoreManifestMessage { Files = [("data", size)] }, 1024));

    [Test]
    public void Manifest_limits_the_total_and_rejects_repeated_paths()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<InvalidDataException>(() => ArkivStateSyncRunner.ValidateManifest(
                new StoreManifestMessage { Files = [("a", 600), ("b", 600)] }, 1024));
            Assert.Throws<InvalidDataException>(() => ArkivStateSyncRunner.ValidateManifest(
                new StoreManifestMessage { Files = [("a", 1), ("a", 1)] }, 1024));
            Assert.That(ArkivStateSyncRunner.ValidateManifest(
                new StoreManifestMessage { Files = [("a", 512), ("b", 512)] }, 1024), Is.EqualTo(1024));
        }
    }

    [Test]
    public void A_served_copy_installs_on_a_fresh_node_and_the_chain_continues_from_it()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 409; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 409);
        Assert.That((copy.Number, copy.Hash), Is.EqualTo((409UL, B(409).Hash)));

        using ArkivChain node = Open("node");
        _ = Fetch(server, copy, node.IncomingStoreDirectory);
        IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> accounts =
            node.InstallStore(B(409).Header, static _ => Keccak.Zero);

        Assert.That(node.Head, Is.EqualTo((409UL, B(409).Hash)));
        // Block 409's transfer: both sides are accounts, with the serving node's values.
        Transaction transfer = B(409).Transactions[1];
        foreach (Address address in new[] { transfer.SenderAddress!, transfer.To! })
        {
            (bool exists, UInt256 balance, ulong nonce) = server.Account(address);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exists, Is.True);
                Assert.That(accounts, Does.Contain((address, balance, nonce)));
                Assert.That(node.Account(address), Is.EqualTo((true, balance, nonce)));
            }
        }
        // Every account of the genesis allocation (283 on Rabdi) is in the store, and so listed.
        Assert.That(accounts.Count, Is.GreaterThanOrEqualTo(283));

        // The node goes on from the installed state: each next block reaches its header's root.
        for (int n = 410; n <= 450; n++)
        {
            Assert.That(node.Execute(B(n), commit: true).StateRoot, Is.EqualTo(B(n).StateRoot), $"block {n}");
        }
    }

    [Test]
    public void A_copy_of_another_block_is_refused_and_the_nodes_store_is_kept()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);

        using ArkivChain node = Open("node");
        node.Execute(B(1), commit: true);
        Hash256 oldNativeTag = NativeTag(node);
        // Offered as block 19's state: its head commit is block 20's.
        _ = Fetch(server, copy, node.IncomingStoreDirectory);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => node.InstallStore(B(19).Header, static _ => Keccak.Zero), Throws.TypeOf<InvalidDataException>());
            Assert.That(node.Head, Is.EqualTo((1UL, B(1).Hash)));
            Assert.That(NativeTag(node), Is.EqualTo(oldNativeTag));
            Assert.That(node.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot));
        }
    }

    /// <summary>
    /// The install compares the copy's head commit with the header on each count alone, before the store is swapped. Block
    /// 20's copy offered as its sibling (the same GolemDB root under another hash) matches the root and not the tag; offered
    /// under block 20's hash with another root in the header, it matches the tag and not the root. Each is refused, and the
    /// node keeps its store and head.
    /// </summary>
    [TestCase(true, TestName = "A_copy_is_refused_unless_both_its_tag_and_its_root_are_the_headers(the root matches, the tag is another block's)")]
    [TestCase(false, TestName = "A_copy_is_refused_unless_both_its_tag_and_its_root_are_the_headers(the tag matches, the root does not)")]
    public void A_copy_is_refused_unless_both_its_tag_and_its_root_are_the_headers(bool rootMatches)
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);
        BlockHeader offered;
        if (rootMatches)
        {
            Block sibling = RabdiFixture.Sibling(B(20));
            _tree[sibling.Hash!] = sibling;
            offered = sibling.Header;
        }
        else
        {
            offered = B(20).Header.Clone();
            offered.StateRoot = Keccak.Compute("another GolemDB root");
        }

        using ArkivChain node = Open("node");
        node.Execute(B(1), commit: true);
        Hash256 oldNativeTag = NativeTag(node);
        _ = Fetch(server, copy, node.IncomingStoreDirectory);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((offered.StateRoot == B(20).StateRoot, offered.Hash == B(20).Hash), Is.EqualTo((rootMatches, !rootMatches)), "one count matches");
            Assert.That(() => node.InstallStore(offered, static _ => Keccak.Zero),
                Throws.TypeOf<InvalidDataException>().With.Message.StartsWith("Arkiv: state-sync store's head is block"), "refused before the swap");
            Assert.That(node.Head, Is.EqualTo((1UL, B(1).Hash)));
            Assert.That(NativeTag(node), Is.EqualTo(oldNativeTag));
            Assert.That(node.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot));
        }
    }

    [Test]
    public void Failed_account_trie_preparation_keeps_the_old_store_and_head()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);

        using ArkivChain node = Open("node");
        node.Execute(B(1), commit: true);
        Hash256 oldNativeTag = NativeTag(node);
        _ = Fetch(server, copy, node.IncomingStoreDirectory);

        Assert.That(
            () => node.InstallStore(B(20).Header, static _ => throw new InvalidOperationException("prepare")),
            Throws.TypeOf<InvalidOperationException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head, Is.EqualTo((1UL, B(1).Hash)));
            Assert.That(NativeTag(node), Is.EqualTo(oldNativeTag));
            Assert.That(node.TrieRootOf(B(20).Hash), Is.Null);
            Assert.That(node.Execute(B(2), commit: true).StateRoot, Is.EqualTo(B(2).StateRoot));
        }
    }

    [Test]
    public void Installed_head_and_local_root_are_durable_together()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 20; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 20);
        MemDb db = new();
        Hash256 trieRoot = Keccak.Compute("state-sync-root");

        using (ArkivChain node = Open("node", db))
        {
            _ = Fetch(server, copy, node.IncomingStoreDirectory);
            node.InstallStore(B(20).Header, _ => trieRoot);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Head, Is.EqualTo((20UL, B(20).Hash)));
                Assert.That(NativeTag(node), Is.EqualTo(B(20).Hash));
                Assert.That(node.TrieRootOf(B(20).Hash), Is.EqualTo(trieRoot));
            }
        }

        using ArkivChain reopened = Open("node", db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo((20UL, B(20).Hash)));
            Assert.That(NativeTag(reopened), Is.EqualTo(B(20).Hash));
            Assert.That(reopened.TrieRootOf(B(20).Hash), Is.EqualTo(trieRoot));
        }
    }

    [Test]
    public void Installed_snapshot_marks_unknown_history_and_keeps_the_proven_prefix_after_restart()
    {
        int prefixHeight = RabdiFixture.EntityBlockIndexes.First() + 1;
        int snapshotHeight = Enumerable.Range(prefixHeight + 1, RabdiFixture.Blocks.Count - prefixHeight)
            .First(number => B(number).StateRoot != B(number - 1).StateRoot);

        using ArkivChain server = Open("server");
        for (int n = 1; n <= snapshotHeight; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, (ulong)snapshotHeight);

        MemDb db = new();
        ArkivEntitySnapshot prefixSnapshot;
        string? expected;
        using (ArkivChain node = Open("node", db))
        {
            ArkivBlockResult prefixResult = null!;
            for (int n = 1; n <= prefixHeight; n++) prefixResult = node.Execute(B(n), commit: true);
            Assert.That(prefixResult.Entities, Is.Not.Empty);
            prefixSnapshot = prefixResult.Entities[0];
            expected = prefixSnapshot.Json is null ? null : System.Text.Encoding.UTF8.GetString(prefixSnapshot.Json);

            _ = Fetch(server, copy, node.IncomingStoreDirectory);
            node.InstallStore(B(snapshotHeight).Header, static _ => Keccak.Zero);

            (bool found, JsonElement? entity) = node.EntityAt(prefixSnapshot.Key, (ulong)prefixHeight);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(found, Is.True);
                Assert.That(entity?.GetRawText(), Is.EqualTo(expected));
                Assert.That(node.IsEntityHistoryUnavailable((ulong)prefixHeight), Is.False);
                Assert.That(node.IsEntityHistoryUnavailable((ulong)prefixHeight + 1), Is.True);
                Assert.That(node.IsEntityHistoryUnavailable((ulong)snapshotHeight), Is.True);
            }
        }

        using ArkivChain reopened = Open("node", db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopened.Head, Is.EqualTo(((ulong)snapshotHeight, B(snapshotHeight).Hash)));
            Assert.That(reopened.IsEntityHistoryUnavailable((ulong)prefixHeight), Is.False);
            Assert.That(reopened.IsEntityHistoryUnavailable((ulong)prefixHeight + 1), Is.True);
            Assert.That(reopened.IsEntityHistoryUnavailable((ulong)snapshotHeight), Is.True);
        }
        (bool reopenedFound, JsonElement? reopenedEntity) = reopened.EntityAt(prefixSnapshot.Key, (ulong)prefixHeight);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reopenedFound, Is.True);
            Assert.That(reopenedEntity?.GetRawText(), Is.EqualTo(expected));
        }
    }

    [TestCase(true, "Warn", TestName = "An_installed_copy_logs_the_history_it_skips(history on: Warn)")]
    [TestCase(false, "Info", TestName = "An_installed_copy_logs_the_history_it_skips(history off: Info)")]
    public void An_installed_copy_logs_the_history_it_skips(bool entityHistory, string level)
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 2; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy copy = WaitForCopy(server, 2);

        LevelLogger logger = new();
        string node = Path.Combine(_directory, "node");
        using ArkivChain receiver = RabdiFixture.OpenChain(RabdiFixture.Config(node, entityHistory: entityHistory), new InitConfig { BaseDbPath = node },
            new MemDb(), RabdiFixture.BlockTreeOver(_tree), logger.Manager);
        _ = Fetch(server, copy, receiver.IncomingStoreDirectory);
        receiver.InstallStore(B(2).Header, static _ => Keccak.Zero);

        (string Level, string Text)[] messages = logger.Containing("entity history is unknown from block");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receiver.Head, Is.EqualTo((2UL, B(2).Hash)));
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Text, Does.Contain("unknown from block 1:").And.Contain("the state-sync store installed at block 2"));
            Assert.That(messages[0].Level, Is.EqualTo(level), entityHistory ? "history the node keeps is lost" : "the operator turned history off");
        }
    }

    [Test]
    public void A_newer_copy_is_made_for_an_asker_that_needs_one_but_no_sooner_than_ServedCopyAge_blocks()
    {
        using ArkivChain server = Open("server");
        for (int n = 1; n <= 10; n++) server.Execute(B(n), commit: true);
        ArkivStoreCopy first = WaitForCopy(server, 10);

        // An asker past the copy waits while the node is within ServedCopyAge (64) blocks of it.
        for (int n = 11; n <= 73; n++) server.Execute(B(n), commit: true);
        Assert.That(server.ServedCopy(12), Is.Null);
        Thread.Sleep(200);
        Assert.That(server.ServedCopy(12), Is.Null, "no copy is made inside ServedCopyAge");

        server.Execute(B(74), commit: true);
        ArkivStoreCopy second = WaitForCopy(server, 12);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Number, Is.EqualTo(74UL));
            // The one before stays readable for peers still fetching it.
            Assert.That(server.ReadServedChunk(first.Hash, 0, 0, 16), Is.Not.Null);
        }
    }

    [Test]
    public void Messages_round_trip()
    {
        StoreManifestMessage manifest = RoundTrip(new StoreManifestMessageSerializer(), new StoreManifestMessage
        {
            Number = 766_650,
            Hash = Keccak.Compute("block"),
            Files = [("mdbx.dat", 4_129_000_000L), ("immutable-data/segment-0", 0L)],
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manifest.Number, Is.EqualTo(766_650UL));
            Assert.That(manifest.Hash, Is.EqualTo(Keccak.Compute("block")));
            Assert.That(manifest.Files, Is.EqualTo(new[] { ("mdbx.dat", 4_129_000_000L), ("immutable-data/segment-0", 0L) }));
        }

        Assert.That(RoundTrip(new GetStoreManifestMessageSerializer(), new GetStoreManifestMessage { MinNumber = 42 }).MinNumber, Is.EqualTo(42UL));

        GetStoreChunkMessage get = RoundTrip(new GetStoreChunkMessageSerializer(), new GetStoreChunkMessage { Hash = Keccak.Compute("block"), File = 3, Offset = 1L << 33, Length = ArkivSyncProtocol.MaxChunk });
        Assert.That((get.Hash, get.File, get.Offset, get.Length), Is.EqualTo((Keccak.Compute("block"), 3, 1L << 33, ArkivSyncProtocol.MaxChunk)));

        byte[] data = Enumerable.Range(0, 70_000).Select(i => (byte)i).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RoundTrip(new StoreChunkMessageSerializer(), new StoreChunkMessage { Data = data }).Data, Is.EqualTo(data));
            Assert.That(RoundTrip(new StoreChunkMessageSerializer(), new StoreChunkMessage()).Data, Is.Empty);
        }
    }

    private static T RoundTrip<T>(ArkivSyncSerializer<T> serializer, T message) where T : ArkivSyncMessage
    {
        message.RequestId = 0x1234_5678_9abc;
        byte[] bytes = new byte[serializer.GetLength(message)];
        Assert.That(serializer.Serialize(bytes, message), Is.EqualTo(bytes.Length));
        T read = serializer.Deserialize(bytes);
        Assert.That(read.RequestId, Is.EqualTo(message.RequestId));
        return read;
    }

    private static Hash256 NativeTag(ArkivChain chain) =>
        new(ArkivNative.Head(chain.Handle).AsSpan(sizeof(ulong), Hash256.Size));
}
