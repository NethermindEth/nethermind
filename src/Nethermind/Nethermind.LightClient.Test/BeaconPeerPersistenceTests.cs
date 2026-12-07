// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using Nethermind.BeaconChain;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.BeaconChain.P2P.Gossip;

namespace Nethermind.LightClient.Test;

public class BeaconPeerPersistenceTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Path.Combine(OperatingSystem.IsWindows() ? "C:/Temp" : Path.GetTempPath(),
        "NethermindBeaconPeerPersistenceTests", Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void A_relative_data_directory_contains_the_beacon_network_database()
    {
        string relativePath = Path.GetFileName(_directory);
        _directory = Path.GetFullPath(relativePath);
        using ColumnsDb<BeaconChainDbColumns> db = BeaconPeerTransport.OpenPeerDb(relativePath, BeaconChainSpec.Mainnet, LimboLogs.Instance);
        Assert.That(File.Exists(Path.Combine(_directory, "cl", "1", "network", "CURRENT")), Is.True);
    }

    [Test]
    public void Unix_beacon_network_database_is_private([Values] bool existingDatabase)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix directory modes only.");
            return;
        }

        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        string path = Path.Combine(_directory, "cl", "1", "network");
        if (existingDatabase)
        {
            using (ColumnsDb<BeaconChainDbColumns> initial = Open(BeaconChainSpec.Mainnet))
                new BeaconChainStore(initial, BeaconChainSpec.Mainnet).PutMetadata("network-marker", [0x42]);
            File.SetUnixFileMode(path, privateMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        using ColumnsDb<BeaconChainDbColumns> db = Open(BeaconChainSpec.Mainnet);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.GetUnixFileMode(path), Is.EqualTo(privateMode));
            Assert.That(new BeaconChainStore(db, BeaconChainSpec.Mainnet).GetMetadata("network-marker"), Is.EqualTo(existingDatabase ? new byte[] { 0x42 } : null));
        }
    }

    [Test]
    public void Unix_beacon_network_database_refuses_a_symbolic_link()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix directory permissions only.");
            return;
        }

        string target = Path.Combine(_directory, "shared");
        Directory.CreateDirectory(target);
        UnixFileMode mode = File.GetUnixFileMode(target);
        string chain = Path.Combine(_directory, "cl", "1");
        Directory.CreateDirectory(chain);
        Directory.CreateSymbolicLink(Path.Combine(chain, "network"), target);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => { using ColumnsDb<BeaconChainDbColumns> db = Open(BeaconChainSpec.Mainnet); },
                Throws.TypeOf<IOException>().With.Message.Contains("symbolic link"));
            Assert.That(File.GetUnixFileMode(target), Is.EqualTo(mode));
        }
    }

    [Test]
    [CancelAfter(45_000)]
    public async Task Restart_keeps_the_identity_and_advances_the_enr_sequence(CancellationToken token)
    {
        (string identity, ulong sequence) first = await StartHostAsync(token);
        (string identity, ulong sequence) second = await StartHostAsync(token);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(second.identity, Is.EqualTo(first.identity));
        Assert.That(second.sequence, Is.EqualTo(first.sequence + 1));
    }

    [Test]
    [CancelAfter(45_000)]
    public async Task A_sequence_persisted_before_publication_is_not_reused(CancellationToken token)
    {
        (string identity, ulong sequence) first = await StartHostAsync(token);
        using (ColumnsDb<BeaconChainDbColumns> db = Open(BeaconChainSpec.Mainnet))
        {
            byte[] value = new byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64BigEndian(value, first.sequence + 10);
            new BeaconChainStore(db, BeaconChainSpec.Mainnet).PutMetadata("p2pEnrSequence", value);
        }

        (string identity, ulong sequence) second = await StartHostAsync(token);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(second.identity, Is.EqualTo(first.identity));
        Assert.That(second.sequence, Is.EqualTo(first.sequence + 11));
    }

    [Test]
    public void Networking_storage_is_separate_for_each_chain()
    {
        using (ColumnsDb<BeaconChainDbColumns> db = Open(BeaconChainSpec.Mainnet))
            new BeaconChainStore(db, BeaconChainSpec.Mainnet).PutMetadata("network-marker", [1]);
        using ColumnsDb<BeaconChainDbColumns> sepolia = Open(BeaconChainSpec.Sepolia);
        Assert.That(new BeaconChainStore(sepolia, BeaconChainSpec.Mainnet).GetMetadata("network-marker"), Is.Null);
    }

    [Test]
    public void A_repaired_database_does_not_silently_reset_identity_or_sequence()
    {
        using (ColumnsDb<BeaconChainDbColumns> db = Open(BeaconChainSpec.Mainnet))
            new BeaconChainStore(db, BeaconChainSpec.Mainnet).PutMetadata("network-marker", [1]);
        File.WriteAllText(Path.Combine(_directory, "cl", "1", "network", "repaired.marker"), "repaired");

        Assert.That(() => Open(BeaconChainSpec.Mainnet), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void Signed_peer_records_survive_restart_with_a_bounded_snapshot([Values(511, 512, 513)] int count)
    {
        string path = Path.Combine(_directory, "discovery");
        NetworkNode[] peers = Enumerable.Range(1, count).Select(SignedPeer).ToArray();
        using (IFullDb db = BoundedEnrStorage.OpenDb(path, LimboLogs.Instance, beacon: true))
        {
            BoundedEnrStorage storage = new(new NetworkStorage(db, LimboLogs.Instance));
            storage.StartBatch();
            storage.UpdateNodes(peers);
            storage.Commit();
        }

        using IFullDb reopened = BoundedEnrStorage.OpenDb(path, LimboLogs.Instance, beacon: true);
        NetworkNode[] saved = new BoundedEnrStorage(new NetworkStorage(reopened, LimboLogs.Instance)).GetPersistedNodes();
        Assert.That(saved.Select(static peer => peer.ToString()), Is.EquivalentTo(peers.Take(BoundedEnrStorage.Capacity).Select(static peer => peer.ToString())));
    }

    [Test]
    public void An_invalid_peer_file_does_not_prevent_fresh_discovery([Values] bool oversized)
    {
        Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, SimpleFilePublicKeyDb.DbFileName);
        if (oversized)
        {
            using FileStream file = File.Create(path);
            file.SetLength(2 * 1024 * 1024 + 1);
        }
        else
            File.WriteAllText(path, "zz,zz\n");

        using IFullDb db = BoundedEnrStorage.OpenDb(_directory, LimboLogs.Instance, beacon: true);
        BoundedEnrStorage storage = new(new NetworkStorage(db, LimboLogs.Instance));
        Assert.That(storage.GetPersistedNodes(), Is.Empty);
        NetworkNode peer = SignedPeer(1);
        storage.StartBatch();
        storage.UpdateNode(peer);
        storage.Commit();
        Assert.That(storage.GetPersistedNodes().Single().ToString(), Is.EqualTo(peer.ToString()));
        if (oversized)
            Assert.That(new FileInfo(Directory.GetFiles(_directory, "*.invalid-*").Single()).Length, Is.EqualTo(2 * 1024 * 1024 + 1));
    }

    private static NetworkNode SignedPeer(int seed)
    {
        byte[] bytes = new byte[32];
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(28), seed);
        using PrivateKey key = new(bytes);
        EnrForkId fork = EnrForkId.Compute(BeaconChainSpec.Mainnet, 412_671);
        return new NetworkNode(new BeaconNodeRecordProvider(key, IPAddress.Parse("8.8.8.8"), 9000, 9001, fork, custodyGroupCount: 4).Current.ToString());
    }

    [Test]
    public void Truncated_peer_cache_lines_do_not_prevent_startup([Values("00,\n", "\n")] string line)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, SimpleFilePublicKeyDb.DbFileName), line);
        using IFullDb db = BoundedEnrStorage.OpenDb(_directory, LimboLogs.Instance, beacon: true);
        BoundedEnrStorage storage = new(new NetworkStorage(db, LimboLogs.Instance));
        Assert.That(storage.GetPersistedNodes(), Is.Empty);
    }

    private ColumnsDb<BeaconChainDbColumns> Open(BeaconChainSpec spec) => BeaconPeerTransport.OpenPeerDb(_directory, spec, LimboLogs.Instance);

    private async Task<(string identity, ulong sequence)> StartHostAsync(CancellationToken token)
    {
        using ColumnsDb<BeaconChainDbColumns> db = Open(BeaconChainSpec.Mainnet);
        BeaconChainConfig config = new() { P2PPort = 0, Discv5Port = 0, Bootnodes = "," };
        BeaconChainStore store = new(db, BeaconChainSpec.Mainnet);
        await using BeaconP2P host = new(config, BeaconChainSpec.Mainnet, store,
            new BeaconChainStatusHolder(BeaconChainSpec.Mainnet, Timestamper.Default),
            new LocalMetadataSource(new BeaconChainConfig { ValidateStoreSchema = false }, store),
            new DataColumnSidecarPool(store: null, clock: null, status: null, logManager: null, storeWriter: null, new BeaconChainConfig()),
            new ExecutionPayloadEnvelopePool(new BeaconChainConfig(), store: null, status: null, logManager: null), LimboLogs.Instance,
            messageValidator: null, new SlotClock(BeaconChainSpec.Mainnet, Timestamper.Default), peerPool: null, NoGossipRouterConfigurer.Instance);
        await host.StartAsync(token);
        await using BeaconDiscovery discovery = new(config, BeaconChainSpec.Mainnet, store, new FixedIpResolver(), Timestamper.Default, LimboLogs.Instance, new NetworkStorage(new MemDb(), LimboLogs.Instance));
        await discovery.Start(token);

        return (host.LocalPeerId!.ToString(), discovery.LocalNodeRecord.EnrSequence);
    }

    private sealed class FixedIpResolver : IIPResolver
    {
        public ValueTask<IIPResolver.NethermindIp> Resolve(CancellationToken token) => ValueTask.FromResult(new IIPResolver.NethermindIp(IPAddress.Loopback, IPAddress.Loopback));
    }
}
