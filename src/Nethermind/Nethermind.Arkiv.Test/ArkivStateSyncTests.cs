// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Api;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.Sync;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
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
    public void Peer_database_exchange_requires_operator_opt_in()
    {
        ArkivConfig config = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.AllowUnverifiedStateSync, Is.False);
            Assert.That(config.ServeState, Is.False);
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
        ArkivStateSyncRunner runner = new(
            node,
            new ArkivConfig { Enabled = true, AllowUnverifiedStateSync = true },
            new StaticSelector(SyncMode.StateNodes),
            Substitute.For<ISyncProgressResolver>(),
            peers,
            trustedNodes,
            RabdiFixture.BlockTreeOver(_tree),
            new NodeStorage(new MemDb()),
            Substitute.For<ITreeSyncStore>(),
            Roomy(),
            LimboLogs.Instance);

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

        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(3));
        await runner.Run(stop.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.Head.Number, Is.Zero, "nothing installed");
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreManifest)), Is.Positive);
            Assert.That(Calls(peer, nameof(IArkivSyncPeer.GetStoreChunk)), Is.Zero);
        }
    }

    private ArkivStateSyncRunner Runner(ArkivChain node, ArkivConfig config, ISyncPeerPool peers, ITrustedNodesManager trustedNodes) => new(
        node,
        config,
        new StaticSelector(SyncMode.StateNodes),
        Substitute.For<ISyncProgressResolver>(),
        peers,
        trustedNodes,
        RabdiFixture.BlockTreeOver(_tree),
        new NodeStorage(new MemDb()),
        Substitute.For<ITreeSyncStore>(),
        Roomy(),
        LimboLogs.Instance);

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
