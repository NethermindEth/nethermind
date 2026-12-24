// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.P2P.SyncCommittee;
using System.Collections;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Autofac;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Libp2p.Core;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Enr;
using NSubstitute;
using KeyType = Nethermind.Libp2p.Core.Dto.KeyType;

namespace Nethermind.BeaconChain.Test.P2P.Discovery;

public class BeaconDiscoveryTests
{
    [Test]
    public void Resolving_metadata_leaves_a_fresh_database_empty_until_schema_validation([Values] bool readBeforeStartup)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        LocalMetadataSource metadata = new(store: store);

        Assert.That(store.GetMetadata("p2pMetadata"), Is.Null);
        if (readBeforeStartup) _ = metadata.Current;
        Assert.DoesNotThrow(store.EnsureSchemaVersion);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.Current.SeqNumber, Is.EqualTo(2UL));
            Assert.That(store.GetMetadata("p2pMetadata"), Is.Not.Null);
        }
    }

    [Test]
    public void Metadata_sequence_survives_restart_and_increments_when_custody_changes([Values(4UL, 128UL)] ulong initialCount)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        LocalMetadataSource first = new(new BeaconChainConfig { CustodyGroupCount = initialCount }, BeaconTestServices.CreateBeaconChainStore(db));
        LocalMetadataSource same = new(new BeaconChainConfig { CustodyGroupCount = initialCount }, BeaconTestServices.CreateBeaconChainStore(db));
        ulong nextCount = initialCount == 4 ? 128UL : 4UL;
        LocalMetadataSource changed = new(new BeaconChainConfig { CustodyGroupCount = nextCount }, BeaconTestServices.CreateBeaconChainStore(db));
        LocalMetadataSource restarted = new(new BeaconChainConfig { CustodyGroupCount = nextCount }, BeaconTestServices.CreateBeaconChainStore(db));

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(first.Current.SeqNumber, Is.GreaterThan(1UL), "supersede the formerly fixed metadata sequence");
        Assert.That(same.Current.SeqNumber, Is.EqualTo(first.Current.SeqNumber));
        Assert.That(changed.Current.SeqNumber, Is.EqualTo(first.Current.SeqNumber + 1));
        Assert.That(changed.Current.CustodyGroupCount, Is.EqualTo(nextCount));
        Assert.That(restarted.Current.SeqNumber, Is.EqualTo(changed.Current.SeqNumber));
    }

    [Test]
    public void Attnets_take_the_next_metadata_sequence_and_a_restart_starts_past_it_with_none()
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        LocalMetadataSource running = new(new BeaconChainConfig(), new BeaconChainStore(db, BeaconChainSpec.Mainnet));
        ulong startSequence = running.Current.SeqNumber;
        Attnets attnets = Attnets.None.With(0).With(63);

        running.SetAttnets(attnets);
        LocalMetadataSource restarted = new(new BeaconChainConfig(), new BeaconChainStore(db, BeaconChainSpec.Mainnet));

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(running.Current.SeqNumber, Is.EqualTo(startSequence + 1));
        Assert.That(running.Current.Attnets, Is.EqualTo(new BitArray(Bytes.FromHexString("0x0100000000000080"))));
        Assert.That(running.Current.CustodyGroupCount, Is.EqualTo(restarted.Current.CustodyGroupCount));
        Assert.That(restarted.Current.SeqNumber, Is.GreaterThan(running.Current.SeqNumber), "a restarted node advertises no subnet, so it must not reuse a sequence that did");
        Assert.That(restarted.Current.Attnets, Is.EqualTo(new BitArray(64)));
    }

    [Test]
    public void Metadata_only_networking_storage_preserves_its_records_without_claiming_the_beacon_schema([Values] bool validateStoreSchema)
    {
        using MemColumnsDb<BeaconChainDbColumns> db = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(db);
        byte[] identity = TestItem.PrivateKeyA.KeyBytes;
        byte[] previous = new byte[2 * sizeof(ulong)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(previous, 41);
        store.PutMetadata("p2pIdentityKey", identity);
        store.PutMetadata("p2pMetadata", previous);
        IBeaconChainConfig config = Substitute.For<IBeaconChainConfig>();
        config.CustodyGroupCount.Returns(0UL);
        LocalMetadataSource metadata = validateStoreSchema ? new(config, store) : new(config, store, validateStoreSchema: false);
        if (validateStoreSchema)
        {
            Assert.Throws<InvalidOperationException>(() => _ = metadata.Current);
            return;
        }

        LocalMetadataSource restarted = new(config, store, validateStoreSchema: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.Current.CustodyGroupCount, Is.Zero);
            Assert.That(metadata.Current.SeqNumber, Is.EqualTo(41UL));
            Assert.That(restarted.Current.SeqNumber, Is.EqualTo(41UL));
            Assert.That(store.GetMetadata("p2pIdentityKey"), Is.EqualTo(identity));
            Assert.That(store.GetMetadata("p2pMetadata"), Is.EqualTo(previous));
            Assert.That(store.TryGetSchemaVersion(out _), Is.False);
        }
    }

    [Test]
    public async Task Configured_custody_is_used_for_discovery_metadata_and_sampling(
        [Values(4UL, 64UL, 128UL)] ulong groups, [Values(0, 9051)] int quicPort)
    {
        await using IContainer container = BeaconChainTestContainer.Builder(config: new BeaconChainConfig { CustodyGroupCount = groups, QuicPort = quicPort }).Build();
        container.Resolve<BeaconChainStore>().EnsureSchemaVersion();
        BeaconDiscovery discovery = container.Resolve<BeaconDiscovery>();
        discovery.CreateDiscv5Services(IPAddress.Loopback);
        NodeColumnCustody custody = container.Resolve<INodeColumnCustodySource>().Current!;

        using IDisposable assertions = Assert.EnterMultipleScope();
        Assert.That(discovery.LocalCustody!.CustodyGroupCount, Is.EqualTo(groups));
        Assert.That(discovery.LocalNodeRecord.GetValue<ulong>("cgc"), Is.EqualTo(groups));
        Assert.That(discovery.LocalNodeRecord.GetValue<int>(EnrContentKey.Quic), Is.EqualTo(quicPort == 0 ? (int?)null : quicPort));
        Assert.That(container.Resolve<LocalMetadataSource>().Current.CustodyGroupCount, Is.EqualTo(groups));
        Assert.That(custody.CustodyColumns, Has.Count.EqualTo(groups));
        Assert.That(custody.SampledColumns, Has.Count.EqualTo(Math.Max(8UL, groups)));
    }

    [Test]
    public async Task A_discovery_bind_failure_is_retried_until_the_port_is_available()
    {
        using Socket occupied = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupied.ExclusiveAddressUse = true;
        occupied.Bind(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)occupied.LocalEndPoint!).Port;
        InterfaceLogger logger = Substitute.For<InterfaceLogger>();
        logger.IsWarn.Returns(true);
        logger.IsError.Returns(true);
        CaptureLogManager logs = new(logger);
        await using IContainer container = BeaconChainTestContainer.Builder(logManager: logs, config: new BeaconChainConfig { Discv5Port = port, Bootnodes = " " }).Build();
        BeaconDiscovery discovery = container.Resolve<BeaconDiscovery>();
        BeaconSyncOrchestrator orchestrator = container.Resolve<BeaconSyncOrchestrator>();
        orchestrator.ComponentStartRetryDelay = TimeSpan.Zero;
        int attempts = 0;
        NodeRecord? failedRecord = null;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));

        await orchestrator.StartComponentAsync(async token =>
        {
            attempts++;
            try
            {
                await discovery.Start(token);
            }
            catch
            {
                failedRecord = discovery.LocalNodeRecord;
                occupied.Close();
                throw;
            }
        }, timeout.Token);

        Assert.That(attempts, Is.EqualTo(2));
        logger.DidNotReceive().Error(Arg.Any<string>(), Arg.Any<Exception?>());
        logger.Received(1).Warn(Arg.Is<string>(message => message.StartsWith("Beacon networking startup failed:") && !message.Contains('\n')));
        Assert.That(failedRecord, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(discovery.LocalNodeRecord.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1), Is.EqualTo(failedRecord!.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1)));
            Assert.That(discovery.LocalNodeRecord.EnrSequence, Is.GreaterThan(failedRecord.EnrSequence));
        }
        await discovery.Stop();
        using Socket rebound = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rebound.ExclusiveAddressUse = true;
        Assert.DoesNotThrow(() => rebound.Bind(new IPEndPoint(IPAddress.Any, port)));
    }

    [Test]
    public async Task Discovery_binds_ipv4_independently_of_the_execution_listener(
        [Values("0.0.0.0", "::", "::1", "127.0.0.1")] string localAddress)
    {
        using Socket reservation = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        reservation.Bind(new IPEndPoint(IPAddress.Any, 0));
        int port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
        reservation.Close();
        IIPResolver resolver = Substitute.For<IIPResolver>();
        resolver.Resolve(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(
            new IIPResolver.NethermindIp(IPAddress.Parse(localAddress), PublicIp)));
        ContainerBuilder builder = BeaconChainTestContainer.Builder(config: new BeaconChainConfig { Discv5Port = port, Bootnodes = " " });
        builder.AddSingleton(resolver);
        await using IContainer container = builder.Build();
        BeaconDiscovery discovery = container.Resolve<BeaconDiscovery>();
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        await discovery.Start(timeout.Token);

        using Socket competing = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        competing.ExclusiveAddressUse = true;
        Assert.Throws<SocketException>(() => competing.Bind(new IPEndPoint(IPAddress.Any, port)));
        await discovery.Stop();
    }

    [Test]
    public void Bind_retry_logging_preserves_unrelated_errors([Values] bool portConflict, [Values] bool binding)
    {
        TestErrorLogManager logs = new();
        BeaconDiscovery.BindRetryLogger logger = new(logs.GetClassLogger<BeaconDiscovery>());
        Exception error = portConflict ? new PortInUseException(new SocketException(), 9000) : new InvalidOperationException();
        logger.Error(binding ? "Error when establishing discovery connection on port 9000" : "Exception when processing discovery messages", error);
        Assert.That(logs.Errors.Count, Is.EqualTo(portConflict && binding ? 0 : 1));
    }

    private sealed class CaptureLogManager(InterfaceLogger logger) : ILogManager
    {
        public ILogger GetClassLogger<T>() => new(logger);
        public ILogger GetLogger(string loggerName) => new(logger);
    }

    private static readonly IPAddress PublicIp = IPAddress.Parse("8.8.8.8");
    private static readonly byte[] CurrentDigest = Bytes.FromHexString("0x8c9f62fe"); // mainnet BPO2 digest
    private static readonly byte[] NextDigest = Bytes.FromHexString("0xcb0d1acc");
    private static readonly byte[] ForeignDigest = Bytes.FromHexString("0xdeadbeef");
    private static readonly byte[] FuluVersion = Bytes.FromHexString("0x06000000");

    private static readonly EnrForkId TestForkId = new(CurrentDigest, FuluVersion, Presets.FarFutureEpoch);

    [Test]
    [CancelAfter(10_000)]
    public async Task Saved_signed_peers_do_not_bypass_live_discovery_or_delay_configured_bootnodes(CancellationToken token)
    {
        const ulong epoch = 412_671;
        ulong seconds = BeaconChainSpec.Mainnet.GenesisTime + epoch * BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot + 1;
        ManualTimestamper clock = new(DateTime.UnixEpoch.AddSeconds(seconds));
        EnrForkId fork = EnrForkId.Compute(BeaconChainSpec.Mainnet, epoch);
        NetworkNode valid = Saved(TestItem.PrivateKeyA, PublicIp, fork);
        NetworkNode bootnode = Saved(TestItem.PrivateKeyE, PublicIp, fork);
        NetworkNode wrongFork = Saved(TestItem.PrivateKeyB, PublicIp, new EnrForkId(ForeignDigest, FuluVersion, Presets.FarFutureEpoch));
        NetworkNode invalidEndpoint = Saved(TestItem.PrivateKeyC, IPAddress.Any, fork);
        NetworkNode forged = Saved(TestItem.PrivateKeyD, PublicIp, fork);
        forged.Enr!.EnrSequence++;
        NodeRecord dualStackRecord = new BeaconNodeRecordProvider(TestItem.PrivateKeyF, PublicIp, tcpPort: 9000, udpPort: 9001,
            fork, custodyGroupCount: 4, quicPort: 9051).Current;
        dualStackRecord.SetEntry(new Ip6Entry(IPAddress.IPv6Any));
        dualStackRecord.SetEntry(new Quic6Entry(9052));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyF).Sign(dualStackRecord);
        NetworkNode dualStack = new(dualStackRecord.ToString());
        INetworkStorage peerStorage = Substitute.For<INetworkStorage>();
        peerStorage.GetPersistedNodes().Returns([wrongFork, invalidEndpoint, forged, valid, valid, dualStack]);
        using MemColumnsDb<BeaconChainDbColumns> columns = new();
        await using BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0, QuicPort = 9051, Bootnodes = bootnode.ToString() }, BeaconChainSpec.Mainnet,
            BeaconTestServices.CreateBeaconChainStore(columns), new RangeSyncTests.FixedIPResolver(PublicIp), clock, LimboLogs.Instance, peerStorage);
        discovery.CreateDiscv5Services(PublicIp);

        Assert.That(discovery.CachedPeerCount, Is.EqualTo(2));
        bool accepted = BeaconDiscovery.TryCreateCandidate(dualStack.Enr!, fork.ForkDigest, null, out BeaconPeerCandidate? dualCandidate, quicEnabled: true);
        Assert.That(accepted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dualCandidate!.Addresses, Has.All.StartWith("/ip4/"), "the unusable IPv6 endpoint must not hide a valid IPv4 QUIC address");
            Assert.That(discovery.CreateBootNodes().Select(static node => node.Id), Is.EqualTo(new[] { bootnode.NodeId }),
                "saved peers must not enter the ordinary bootnode bootstrap");
        }

        // Snapshot the seeded table before live lookups can evict the unresponsive bootnode.
        discovery.PersistPeers();
        peerStorage.Received(1).StartBatch();
        peerStorage.Received(1).Commit();
        peerStorage.Received(1).UpdateNodes(Arg.Is<IEnumerable<NetworkNode>>(records =>
            records.Count() == 3 && records.Any(record => record.NodeId == TestItem.PrivateKeyA.PublicKey) &&
            records.Any(record => record.NodeId == TestItem.PrivateKeyE.PublicKey) &&
            records.Any(record => record.NodeId == TestItem.PrivateKeyF.PublicKey)));

        using CancellationTokenSource stopCandidates = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using IAsyncEnumerator<BeaconPeerCandidate> candidates = discovery.DiscoverPeers(stopCandidates.Token).GetAsyncEnumerator(stopCandidates.Token);
        // Configured bootnodes are dial candidates without liveness proof; only saved hints must wait for live admission.
        string bootnodePeerId = BeaconDiscovery.DerivePeerId(bootnode.Enr!.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1)!);
        Task<bool> nextCandidate = candidates.MoveNextAsync().AsTask();
        while (nextCandidate is { IsCompletedSuccessfully: true, Result: true } && candidates.Current.PeerId == bootnodePeerId)
            nextCandidate = candidates.MoveNextAsync().AsTask();
        bool offeredWithoutLiveAdmission = nextCandidate.IsCompleted;
        await stopCandidates.CancelAsync();
        try { await nextCandidate; }
        catch (OperationCanceledException) when (stopCandidates.IsCancellationRequested) { }
        Assert.That(offeredWithoutLiveAdmission, Is.False,
            "unresponsive cached hints must not enter the dialing queue before live discovery admission");

        static NetworkNode Saved(PrivateKey key, IPAddress ip, EnrForkId fork) =>
            new(new BeaconNodeRecordProvider(key, ip, tcpPort: 9000, udpPort: 9001, fork, custodyGroupCount: 4).Current.ToString());
    }

    [Test]
    public async Task Invalid_saved_enr_sequence_does_not_publish_a_new_record([Values] bool overflow)
    {
        using MemColumnsDb<BeaconChainDbColumns> columns = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(columns);
        store.PutMetadata(BeaconDiscovery.EnrSequenceMetadataKey, overflow ? Enumerable.Repeat((byte)0xff, sizeof(ulong)).ToArray() : new byte[sizeof(ulong) - 1]);
        await using BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, store,
            new RangeSyncTests.FixedIPResolver(PublicIp), Timestamper.Default, LimboLogs.Instance);

        if (overflow)
            Assert.Throws<OverflowException>(() => discovery.CreateDiscv5Services(PublicIp));
        else
            Assert.Throws<InvalidDataException>(() => discovery.CreateDiscv5Services(PublicIp));
    }

    [Test]
    public async Task Subnets_set_before_the_record_is_built_are_advertised_once_it_is()
    {
        using MemColumnsDb<BeaconChainDbColumns> columns = new();
        BeaconChainStore store = new(columns, BeaconChainSpec.Mainnet);
        await using BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, store,
            new RangeSyncTests.FixedIPResolver(PublicIp), Timestamper.Default, LimboLogs.Instance);
        Attnets attnets = Attnets.None.With(5);

        discovery.UpdateLocalAttnets(attnets);
        discovery.UpdateLocalSyncnets(Syncnets.None.With(1).With(3));
        discovery.CreateDiscv5Services(PublicIp);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(discovery.LocalNodeRecord.GetObj<Attnets>("attnets"), Is.EqualTo(attnets));
        Assert.That(discovery.LocalNodeRecord.GetObj<Syncnets>("syncnets")?.ToBytes(), Is.EqualTo(new byte[] { 0b1010 }));
    }

    [Test]
    public async Task Pending_attnets_that_fail_to_persist_leave_the_discv5_resources_to_dispose()
    {
        int sequenceWrites = 0;
        using GatedEnrMetadata metadata = new(() =>
        {
            if (++sequenceWrites == 2) throw new IOException("sequence write failed");
        });
        using MemColumnsDb<BeaconChainDbColumns> memory = new();
        IColumnsDb<BeaconChainDbColumns> columns = Substitute.For<IColumnsDb<BeaconChainDbColumns>>();
        columns.GetColumnDb(Arg.Any<BeaconChainDbColumns>()).Returns(call => memory.GetColumnDb(call.Arg<BeaconChainDbColumns>()));
        columns.GetColumnDb(BeaconChainDbColumns.Metadata).Returns(metadata);
        BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, BeaconTestServices.CreateBeaconChainStore(columns),
            new RangeSyncTests.FixedIPResolver(PublicIp), Timestamper.Default, LimboLogs.Instance);
        discovery.UpdateLocalAttnets(Attnets.None.With(5));

        Assert.Throws<IOException>(() => discovery.CreateDiscv5Services(PublicIp));
        await discovery.DisposeAsync();

        Assert.Throws<ArgumentException>(() => discovery.UpdateLocalAttnets(Attnets.None.With(6)), "disposal must zero the node key the record is signed with");
    }

    [Test]
    [CancelAfter(15_000)]
    public async Task Concurrent_enr_updates_wait_for_the_earlier_sequence_to_be_persisted(CancellationToken token)
    {
        using ManualResetEventSlim release = new(false);
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        bool hold = false;
        using GatedEnrMetadata metadata = new(() =>
        {
            if (Volatile.Read(ref hold) && Interlocked.Increment(ref writes) == 1)
            {
                entered.TrySetResult();
                release.Wait();
            }
        });
        using MemColumnsDb<BeaconChainDbColumns> memory = new();
        IColumnsDb<BeaconChainDbColumns> columns = Substitute.For<IColumnsDb<BeaconChainDbColumns>>();
        columns.GetColumnDb(Arg.Any<BeaconChainDbColumns>()).Returns(call => memory.GetColumnDb(call.Arg<BeaconChainDbColumns>()));
        columns.GetColumnDb(BeaconChainDbColumns.Metadata).Returns(metadata);
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(columns);
        ulong beforeBpo1 = BeaconChainSpec.Mainnet.GenesisTime + 412_671UL * BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot + 1;
        ManualTimestamper clock = new(DateTime.UnixEpoch.AddSeconds(beforeBpo1));
        await using BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, store, new RangeSyncTests.FixedIPResolver(PublicIp), clock, LimboLogs.Instance);
        discovery.CreateDiscv5Services(PublicIp);
        clock.Add(TimeSpan.FromSeconds(BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot));
        Volatile.Write(ref hold, true);
        Task<bool> first = Task.Run(discovery.UpdateLocalEnr, token);
        Task<bool>? second = null;
        bool overtook = false;
        try
        {
            await entered.Task.WaitAsync(token);
            second = Task.Run(() =>
            {
                secondStarted.TrySetResult();
                return discovery.UpdateLocalEnr();
            }, token);
            await secondStarted.Task.WaitAsync(token);
            overtook = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(1), token)) == second;
        }
        finally
        {
            release.Set();
            await first;
            if (second is not null) await second;
        }

        Assert.That(overtook, Is.False, "a later update published while the preceding sequence write was blocked");
    }

    private sealed class GatedEnrMetadata(Action beforeSequenceWrite) : MemDb
    {
        public override void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None)
        {
            if (key.SequenceEqual("p2pEnrSequence"u8)) beforeSequenceWrite();
            base.Set(key, value, flags);
        }
    }

    [Test]
    public void An_ipv4_mapped_address_is_encoded_as_ipv4()
    {
        NodeRecord record = new BeaconNodeRecordProvider(TestItem.PrivateKeyA, PublicIp.MapToIPv6(), 9000, 9001, TestForkId, 4).Current;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(record.TryGetTcpEndpoint(AddressFamily.InterNetwork, out IPEndPoint? endpoint), Is.True);
            Assert.That(endpoint!.Address, Is.EqualTo(PublicIp));
        }
    }

    [Test]
    public void A_dual_address_record_preserves_both_tcp_targets([Values] bool ipv4)
    {
        NodeRecord record = new();
        if (ipv4)
        {
            record.SetEntry(new IpEntry(PublicIp));
            record.SetEntry(new TcpEntry(9000));
        }

        record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:4860:4860::8888")));
        record.SetEntry(new Tcp6Entry(9002));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null, out BeaconPeerCandidate? candidate), Is.True);
            Assert.That(candidate!.Addresses.Count, Is.EqualTo(ipv4 ? 2 : 1));
            Assert.That(candidate.Addresses[^1], Does.StartWith("/ip6/2001:4860:4860::8888/tcp/9002/"));
        }
    }

    [TestCase("8.8.8.8", EnrContentKey.Quic)]
    [TestCase("2001:4860:4860::8888", EnrContentKey.Quic6)]
    public void The_local_enr_advertises_quic_on_a_distinct_port_when_enabled(string address, string key)
    {
        IPAddress ip = IPAddress.Parse(address);
        NodeRecord record = NodeRecord.FromEnrString(new BeaconNodeRecordProvider(
            TestItem.PrivateKeyA, ip, 9000, 9001, TestForkId, 4, quicPort: 9002).Current.ToString());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(record.GetValue<int>(key), Is.EqualTo(9002));
        Assert.That(record.TryGetQuicEndpoint(ip.AddressFamily, out IPEndPoint? endpoint), Is.True);
        Assert.That(endpoint, Is.EqualTo(new IPEndPoint(ip, 9002)));
        Assert.That(record.DiscoveryPort, Is.EqualTo(9001));
        Assert.That(record.TcpPort, Is.EqualTo(9000));
    }

    [Test]
    public void The_default_local_enr_does_not_advertise_quic()
    {
        NodeRecord record = new BeaconNodeRecordProvider(TestItem.PrivateKeyA, PublicIp, 9000, 9001, TestForkId, 4).Current;
        Assert.That(record.HasEntry(EnrContentKey.Quic), Is.False);
    }

    [Test]
    public void The_local_enr_rejects_an_invalid_quic_port([Values(-1, 65536)] int port)
        => Assert.That(() => new BeaconNodeRecordProvider(TestItem.PrivateKeyA, PublicIp, 9000, 9001, TestForkId, 4, quicPort: port),
            Throws.TypeOf<ArgumentOutOfRangeException>());

    [Test]
    public void A_dual_stack_candidate_prefers_quic_and_keeps_tcp_fallbacks()
    {
        NodeRecord record = new();
        record.SetEntry(new IpEntry(PublicIp));
        record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:4860:4860::8888")));
        record.SetEntry(new QuicEntry(9002));
        record.SetEntry(new Quic6Entry(9003));
        record.SetEntry(new TcpEntry(9000));
        record.SetEntry(new Tcp6Entry(9004));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null,
            out BeaconPeerCandidate? candidate, quicEnabled: true), Is.True);
        string peerId = candidate!.PeerId;
        Assert.That(candidate.Addresses, Is.EqualTo(new[]
        {
            $"/ip4/8.8.8.8/udp/9002/quic-v1/p2p/{peerId}",
            $"/ip6/2001:4860:4860::8888/udp/9003/quic-v1/p2p/{peerId}",
            $"/ip4/8.8.8.8/tcp/9000/p2p/{peerId}",
            $"/ip6/2001:4860:4860::8888/tcp/9004/p2p/{peerId}",
        }));
    }

    [Test]
    public void A_quic_only_candidate_requires_local_quic_support([Values] bool quicEnabled, [Values] bool tcp)
    {
        NodeRecord record = new();
        record.SetEntry(new IpEntry(PublicIp));
        record.SetEntry(new QuicEntry(9002));
        if (tcp) record.SetEntry(new TcpEntry(9000));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        bool result = BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null,
            out BeaconPeerCandidate? candidate, quicEnabled: quicEnabled);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(result, Is.EqualTo(quicEnabled || tcp));
        if (result) Assert.That(candidate!.Multiaddress, Does.Contain(quicEnabled ? "/quic-v1/" : "/tcp/"));
    }

    [Test]
    public async Task A_failed_quic_dial_falls_back_to_the_advertised_tcp_address()
    {
        NodeRecord record = NodeRecord.FromEnrString(new BeaconNodeRecordProvider(
            TestItem.PrivateKeyA, PublicIp, 9000, 9001, TestForkId, 4, quicPort: 9002).Current.ToString());
        Assert.That(BeaconDiscovery.TryCreateCandidate(record, CurrentDigest, null,
            out BeaconPeerCandidate? candidate, quicEnabled: true), Is.True);

        await using BeaconDiscovery discovery = new(new BeaconChainConfig { QuicPort = 9002 }, BeaconChainSpec.Mainnet,
            BeaconTestServices.CreateBeaconChainStore(), new RangeSyncTests.FixedIPResolver(PublicIp),
            Timestamper.Default, LimboLogs.Instance);
        discovery.DialHistory.Record(candidate!.Addresses[0], connected: false);

        Assert.That(discovery.SelectDialableAddress(candidate)?.Multiaddress, Is.EqualTo(candidate.Addresses[1]));
    }

    [Test]
    public void A_quic_port_must_be_in_range([Values(0, 65536)] int port)
    {
        NodeRecord record = new();
        record.SetEntry(new IpEntry(PublicIp));
        record.SetEntry(new QuicEntry(port));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null,
            out _, quicEnabled: true), Is.False);
    }

    [Test]
    public void An_ipv4_quic_port_is_not_used_with_an_ipv6_only_address()
    {
        NodeRecord record = new();
        record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:4860:4860::8888")));
        record.SetEntry(new QuicEntry(9002));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null,
            out _, quicEnabled: true), Is.False);
    }

    [Test]
    public void An_invalid_ipv6_quic_port_does_not_fall_back_to_the_ipv4_quic_port([Values(0, 65536)] int port)
    {
        NodeRecord record = new();
        record.SetEntry(new IpEntry(PublicIp));
        record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:4860:4860::8888")));
        record.SetEntry(new QuicEntry(9002));
        record.SetEntry(new Quic6Entry(port));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null,
            out BeaconPeerCandidate? candidate, quicEnabled: true), Is.True);
        string expectedAddress = $"/ip4/8.8.8.8/udp/9002/quic-v1/p2p/{candidate!.PeerId}";
        Assert.That(candidate.Addresses, Is.EqualTo(new[] { expectedAddress }));
    }

    [Test]
    public void Discovery_does_not_dial_private_ipv6_addresses([Values("::1", "fd00::1", "fe80::1", "::", "ff02::1")] string address,
        [Values] bool primaryIsPublic, [Values] bool quicEnabled)
    {
        NodeRecord record = new();
        if (primaryIsPublic)
        {
            record.SetEntry(new IpEntry(PublicIp));
            record.SetEntry(new TcpEntry(9000));
            if (quicEnabled) record.SetEntry(new QuicEntry(9002));
        }
        record.SetEntry(new Ip6Entry(IPAddress.Parse(address)));
        record.SetEntry(new Tcp6Entry(8551));
        if (quicEnabled) record.SetEntry(new Quic6Entry(8552));
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);
        bool accepted = BeaconDiscovery.TryCreateCandidate(record, CurrentDigest, null, out BeaconPeerCandidate? candidate, quicEnabled: quicEnabled);
        Assert.That(accepted, Is.EqualTo(primaryIsPublic));
        if (accepted) Assert.That(candidate!.Addresses, Is.EqualTo(quicEnabled
            ? new[] { $"/ip4/8.8.8.8/udp/9002/quic-v1/p2p/{candidate.PeerId}", $"/ip4/8.8.8.8/tcp/9000/p2p/{candidate.PeerId}" }
            : new[] { $"/ip4/8.8.8.8/tcp/9000/p2p/{candidate.PeerId}" }));
    }

    [Test]
    public void Discovery_filters_unspecified_and_broadcast_addresses_even_when_private_peers_are_allowed(
        [Values("0.0.0.0", "255.255.255.255", "::", "::ffff:0.0.0.0")] string address)
    {
        IPAddress ip = IPAddress.Parse(address);
        NodeRecord record = new();
        record.SetEntry(new SecP256k1Entry(TestItem.PrivateKeyA.CompressedPublicKey));
        record.SetEntry(new Eth2Entry(TestForkId.Encode()));
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            record.SetEntry(new Ip6Entry(ip));
            record.SetEntry(new Tcp6Entry(9000));
        }
        else
        {
            record.SetEntry(new IpEntry(ip));
            record.SetEntry(new TcpEntry(9000));
        }
        new NodeRecordSigner(new Ecdsa(), TestItem.PrivateKeyA).Sign(record);

        Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(record.ToString()), CurrentDigest, null,
            out _, allowNonRoutable: true), Is.False);
    }

    [Test]
    public void Next_fork_mismatch_changes_preference_without_rejecting_a_current_peer([Values] bool matching)
    {
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, 9000, 9001, TestForkId, 4, matching ? NextDigest : ForeignDigest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(provider.Current.ToString()), CurrentDigest, NextDigest, out BeaconPeerCandidate? candidate), Is.True);
            Assert.That(candidate!.ForkPreference, Is.EqualTo(matching ? 3 : 2));
        }
    }

    [Test]
    public void Next_fork_version_and_epoch_are_evaluated_alongside_nfd([Values] bool matching)
    {
        EnrForkId advertised = matching ? TestForkId : new EnrForkId(CurrentDigest, FuluVersion, 10);
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, 9000, 9001, advertised, 4, NextDigest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeaconDiscovery.TryCreateCandidate(NodeRecord.FromEnrString(provider.Current.ToString()), CurrentDigest, NextDigest,
                    out BeaconPeerCandidate? candidate, TestForkId), Is.True);
            Assert.That(candidate!.ForkPreference, Is.EqualTo(matching ? 4 : 3));
        }
    }

    [Test]
    public void An_ipv6_address_is_advertised_under_ip6_and_never_as_an_ipv4_ip_entry()
    {
        IPAddress ipv6 = IPAddress.Parse("2001:4860:4860::8888");
        NodeRecord decoded = NodeRecord.FromEnrString(new BeaconNodeRecordProvider(TestItem.PrivateKeyA, ipv6, 9000, 9001, TestForkId, 4).Current.ToString());

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(decoded.HasEntry(EnrContentKey.Ip), Is.False, "an IPv6 address was encoded as an IPv4 ip entry");
        Assert.That(decoded.TryGetTcpEndpoint(AddressFamily.InterNetworkV6, out IPEndPoint? tcp6), Is.True);
        Assert.That(tcp6?.Address, Is.EqualTo(ipv6));
        Assert.That(tcp6?.Port, Is.EqualTo(9000));
        Assert.That(decoded.TryGetDiscoveryEndpoint(AddressFamily.InterNetworkV6, out IPEndPoint? udp6) ? udp6.Port : 0, Is.EqualTo(9001));
    }

    [TestCase("8.8.8.8", "8.8.8.8", TestName = "The external IPv4 address is advertised")]
    [TestCase("2001:4860:4860::8888", null, TestName = "An IPv6-only external address is not advertised while the listeners are IPv4 only")]
    public async Task The_local_enr_advertises_only_an_endpoint_this_node_listens_on(string external, string? advertised)
    {
        IPAddress? address = BeaconDiscovery.AdvertisedAddress(new IIPResolver.NethermindIp(IPAddress.Any, IPAddress.Parse(external)));
        Assert.That(address, Is.EqualTo(advertised is null ? null : IPAddress.Parse(advertised)));

        await using BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, BeaconTestServices.CreateBeaconChainStore(),
            new RangeSyncTests.FixedIPResolver(PublicIp), Timestamper.Default, LimboLogs.Instance);
        discovery.CreateDiscv5Services(address);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(discovery.LocalNodeRecord.HasEntry(EnrContentKey.Ip), Is.EqualTo(advertised is not null));
        Assert.That(discovery.LocalNodeRecord.HasEntry(EnrContentKey.Ip6), Is.False);
    }

    [Test]
    public async Task The_enr_sequence_keeps_growing_across_restarts_and_updates()
    {
        // One second into the last epoch before mainnet BPO1 (412672), so the next epoch republishes the record.
        ulong beforeBpo1 = BeaconChainSpec.Mainnet.GenesisTime + 412_671UL * BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot + 1;
        ManualTimestamper clock = new(DateTime.UnixEpoch.AddSeconds(beforeBpo1));
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore();
        ulong updated;
        await using (BeaconDiscovery discovery = CreateDiscovery(store, clock))
        {
            discovery.CreateDiscv5Services(PublicIp);
            ulong first = discovery.LocalNodeRecord.EnrSequence;
            clock.Add(TimeSpan.FromSeconds(BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot));
            Task<bool>[] updates = new Task<bool>[8];
            for (int i = 0; i < updates.Length; i++) updates[i] = Task.Run(discovery.UpdateLocalEnr);
            bool[] changed = await Task.WhenAll(updates);
            Assert.That(Array.FindAll(changed, static value => value).Length, Is.EqualTo(1), "crossing BPO1 must republish once");
            updated = discovery.LocalNodeRecord.EnrSequence;
            Assert.That(updated, Is.GreaterThan(first));
        }

        await using BeaconDiscovery restarted = CreateDiscovery(store, clock);
        restarted.CreateDiscv5Services(PublicIp);
        Assert.That(restarted.LocalNodeRecord.EnrSequence, Is.GreaterThan(updated), "EIP-778: a restart must not publish a sequence peers already hold");

        static BeaconDiscovery CreateDiscovery(BeaconChainStore store, ITimestamper clock) =>
            new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, store, new RangeSyncTests.FixedIPResolver(PublicIp), clock, LimboLogs.Instance);
    }

    [Test]
    public async Task Live_enr_update_at_max_sequence_preserves_metadata_and_record()
    {
        ulong beforeBpo1 = BeaconChainSpec.Mainnet.GenesisTime + 412_671UL * BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot + 1;
        ManualTimestamper clock = new(DateTime.UnixEpoch.AddSeconds(beforeBpo1));
        using MemColumnsDb<BeaconChainDbColumns> columns = new();
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore(columns);
        byte[] previousSequence = Enumerable.Repeat((byte)0xff, sizeof(ulong)).ToArray();
        previousSequence[^1]--;
        store.PutMetadata(BeaconDiscovery.EnrSequenceMetadataKey, previousSequence);
        await using BeaconDiscovery discovery = new(new BeaconChainConfig { Discv5Port = 0 }, BeaconChainSpec.Mainnet, store,
            new RangeSyncTests.FixedIPResolver(PublicIp), clock, LimboLogs.Instance);
        discovery.CreateDiscv5Services(PublicIp);
        NodeRecord record = discovery.LocalNodeRecord;
        byte[] persistedSequence = store.GetMetadata(BeaconDiscovery.EnrSequenceMetadataKey)!.ToArray();
        Assert.That(record.EnrSequence, Is.EqualTo(ulong.MaxValue));

        clock.Add(TimeSpan.FromSeconds(BeaconChainSpec.Mainnet.SlotsPerEpoch * BeaconChainSpec.Mainnet.SecondsPerSlot));
        Assert.Throws<OverflowException>(() => discovery.UpdateLocalEnr());
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(discovery.LocalNodeRecord, Is.SameAs(record));
        Assert.That(store.GetMetadata(BeaconDiscovery.EnrSequenceMetadataKey), Is.EqualTo(persistedSequence));
    }

    [Test]
    public void Local_enr_round_trips_and_update_bumps_sequence()
    {
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, tcpPort: 9000, udpPort: 9001, TestForkId, custodyGroupCount: 4);
        NodeRecord decoded = NodeRecord.FromEnrString(provider.Current.ToString());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.EnrSequence, Is.EqualTo(1ul));
            Assert.That(decoded.Ip, Is.EqualTo(PublicIp));
            Assert.That(decoded.TcpPort, Is.EqualTo(9000));
            Assert.That(decoded.DiscoveryPort, Is.EqualTo(9001));
            Assert.That(decoded.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1), Is.EqualTo(TestItem.PrivateKeyA.CompressedPublicKey));
            Assert.That(BeaconDiscovery.TryGetForkId(decoded, out EnrForkId? forkId), Is.True);
            Assert.That(forkId, Is.EqualTo(TestForkId));
        }

        Assert.That(provider.Update(TestForkId), Is.False, "republishing an unchanged fork id should be a no-op");

        EnrForkId rotated = new(NextDigest, FuluVersion, 419072);
        Assert.That(provider.Update(rotated), Is.True);
        NodeRecord updated = NodeRecord.FromEnrString(provider.Current.ToString());
        Assert.That(BeaconDiscovery.TryGetForkId(updated, out EnrForkId? updatedForkId), Is.True);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(updated.EnrSequence, Is.EqualTo(2ul));
        Assert.That(updatedForkId, Is.EqualTo(rotated));
    }

    [Test]
    public void Failed_enr_update_preserves_provider_state([Values] bool rotateFork)
    {
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, 9000, 9001, TestForkId, 4, NextDigest, ulong.MaxValue);
        NodeRecord record = provider.Current;
        EnrForkId nextFork = rotateFork ? new EnrForkId(ForeignDigest, FuluVersion, 419072) : TestForkId;
        byte[] nextDigest = rotateFork ? NextDigest : ForeignDigest;

        Assert.Throws<OverflowException>(() => provider.Update(nextFork, nextDigest));
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(provider.Current, Is.SameAs(record));
        Assert.That(provider.ForkId, Is.EqualTo(TestForkId));
        Assert.That(provider.NextForkDigest, Is.EqualTo(NextDigest));
    }

    [Test]
    public void Local_enr_carries_the_nfd_entry_and_rotates_it_across_a_real_mainnet_bpo_boundary()
    {
        EnrForkId preBpo1 = EnrForkId.Compute(BeaconChainSpec.Mainnet, 412671ul);
        byte[]? nextBeforeBpo1 = EnrForkId.NextForkDigest(BeaconChainSpec.Mainnet, 412671ul);
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, tcpPort: 9000, udpPort: 9001, preBpo1, custodyGroupCount: 4, nextBeforeBpo1);

        NodeRecord initial = NodeRecord.FromEnrString(provider.Current.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeaconDiscovery.TryGetNextForkDigest(initial, out byte[]? decodedNext), Is.True);
            Assert.That(decodedNext, Is.EqualTo(nextBeforeBpo1));
        }

        EnrForkId atBpo1 = EnrForkId.Compute(BeaconChainSpec.Mainnet, 412672ul);
        byte[]? nextAtBpo1 = EnrForkId.NextForkDigest(BeaconChainSpec.Mainnet, 412672ul);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Update(atBpo1, nextAtBpo1), Is.True, "crossing the BPO1 boundary must republish");
            Assert.That(nextAtBpo1, Is.Not.EqualTo(nextBeforeBpo1), "the boundary should actually rotate nfd in this fixture");
        }

        NodeRecord updated = NodeRecord.FromEnrString(provider.Current.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.EnrSequence, Is.EqualTo(2ul));
            Assert.That(BeaconDiscovery.TryGetNextForkDigest(updated, out byte[]? decodedRotated), Is.True);
            Assert.That(decodedRotated, Is.EqualTo(nextAtBpo1));
        }

        Assert.That(provider.Update(atBpo1, nextAtBpo1), Is.False, "republishing an unchanged nfd should be a no-op");
    }

    [Test]
    public void Local_enr_advertises_the_zero_nfd_default_once_nothing_is_scheduled()
    {
        EnrForkId forkId = EnrForkId.Compute(BeaconChainSpec.Mainnet, 505600ul);
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, tcpPort: 9000, udpPort: 9001, forkId, custodyGroupCount: 4,
            EnrForkId.NextForkDigest(BeaconChainSpec.Mainnet, 505600ul));

        Assert.That(provider.Current.GetObj<byte[]>("nfd"), Is.EqualTo(NfdEntry.NoneScheduled));

        NodeRecord parsed = NodeRecord.FromEnrString(provider.Current.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeaconDiscovery.TryGetNextForkDigest(parsed, out byte[]? decoded), Is.True);
            Assert.That(decoded, Is.Null, "the zero default means no next fork is scheduled");
        }
    }

    [Test]
    public void Local_enr_carries_the_cgc_entry_at_the_configured_custody_group_count([Values(0ul, 4ul, 128ul)] ulong custodyGroupCount)
    {
        BeaconNodeRecordProvider provider = new(TestItem.PrivateKeyA, PublicIp, tcpPort: 9000, udpPort: 9001, TestForkId, custodyGroupCount);

        Assert.That(provider.Current.GetValue<ulong>("cgc"), Is.EqualTo(custodyGroupCount));
    }

    [TestCase("current", true, ExpectedResult = true)]
    [TestCase("next", true, ExpectedResult = true)]
    [TestCase("nextWhenNoRotationScheduled", true, ExpectedResult = false)]
    [TestCase("foreign", true, ExpectedResult = false)]
    [TestCase("missing", true, ExpectedResult = false)]
    [TestCase("current", false, ExpectedResult = false)]
    public bool Candidate_filter_requires_matching_digest_and_tcp_endpoint(string eth2, bool includeTcp)
    {
        byte[]? ssz = eth2 switch
        {
            "current" => new EnrForkId(CurrentDigest, FuluVersion, Presets.FarFutureEpoch).Encode(),
            "next" or "nextWhenNoRotationScheduled" => new EnrForkId(NextDigest, FuluVersion, Presets.FarFutureEpoch).Encode(),
            "foreign" => new EnrForkId(ForeignDigest, FuluVersion, Presets.FarFutureEpoch).Encode(),
            _ => null,
        };
        byte[]? nextDigest = eth2 == "nextWhenNoRotationScheduled" ? null : NextDigest;
        NodeRecord record = ParsedEnr(TestItem.PrivateKeyA, ssz, includeTcp);

        return BeaconDiscovery.TryCreateCandidate(record, CurrentDigest, nextDigest, out _);
    }

    [Test]
    public void Derives_peer_id_and_multiaddr_matching_libp2p_identity_and_carries_the_source_enr()
    {
        PrivateKey key = TestItem.PrivateKeyA;
        // The libp2p library itself is the reference for the expected peer id.
        string expectedPeerId = new Identity(key.KeyBytes, KeyType.Secp256K1).PeerId.ToString();
        NodeRecord record = ParsedEnr(key, TestForkId.Encode(), includeTcp: true);

        Assert.That(BeaconDiscovery.TryCreateCandidate(record, CurrentDigest, null, out BeaconPeerCandidate? candidate), Is.True);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(candidate!.PeerId, Is.EqualTo(expectedPeerId));
        Assert.That(candidate.Multiaddress, Is.EqualTo($"/ip4/8.8.8.8/tcp/9000/p2p/{expectedPeerId}"));
        Assert.That(candidate.ForkDigest, Is.EqualTo(CurrentDigest));
        Assert.That(candidate.EnrSequence, Is.EqualTo(1ul));
        Assert.That(candidate.Enr, Is.EqualTo(record.ToString()));
    }

    [TestCase(364031ul, "0x05000000", 364032ul)] // deneb: next hard fork is electra
    [TestCase(364032ul, "0x06000000", 411392ul)] // electra: next is fulu; BPO schedule not yet in effect
    [TestCase(411392ul, "0x06000000", 412672ul)] // fulu: next digest change is BPO1, version stays fulu
    [TestCase(412672ul, "0x06000000", 419072ul)] // BPO1: next digest change is BPO2
    [TestCase(419072ul, "0x07000000", 505600ul)] // BPO2: next is gloas
    [TestCase(505600ul, "0x07000000", ulong.MaxValue)] // beyond gloas nothing is scheduled
    [TestCase(272640ul, "0x90000075", 274176ul, true)]
    [TestCase(274176ul, "0x90000075", 275712ul, true)]
    [TestCase(275712ul, "0x90000076", 353024ul, true)]
    [TestCase(353024ul, "0x90000076", ulong.MaxValue, true)]
    public void Computes_enr_fork_id(ulong epoch, string expectedNextVersion, ulong expectedNextEpoch, bool sepolia = false)
    {
        BeaconChainSpec spec = sepolia ? BeaconChainSpec.Sepolia : BeaconChainSpec.Mainnet;
        EnrForkId forkId = EnrForkId.Compute(spec, epoch);

        Assert.That(EnrForkId.TryDecode(forkId.Encode(), out EnrForkId? decoded), Is.True);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(forkId.ForkDigest, Is.EqualTo(ForkDigest.Compute(spec, epoch).ToArray()));
        Assert.That(forkId.NextForkVersion, Is.EqualTo(Bytes.FromHexString(expectedNextVersion)));
        Assert.That(forkId.NextForkEpoch, Is.EqualTo(expectedNextEpoch));
        Assert.That(decoded, Is.EqualTo(forkId));
    }

    [Test]
    public void Built_in_mainnet_bootnodes_decode_with_discovery_endpoints()
    {
        Assert.That(MainnetBootnodes.Enrs, Is.Not.Empty);
        foreach (string enr in MainnetBootnodes.Enrs)
        {
            NodeRecord record = NodeRecord.FromEnrString(enr);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(record.TryGetDiscoveryEndpoint(out IPEndPoint? discoveryEndpoint), Is.True, enr);
                Assert.That(discoveryEndpoint!.Port, Is.GreaterThan(0), enr);
            }
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Discv5_service_graph_resolves_without_binding_a_socket()
    {
        BeaconChainConfig config = new() { Discv5Port = 0 };
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore();
        await using BeaconDiscovery discovery = new(config, BeaconChainSpec.Mainnet, store, new RangeSyncTests.FixedIPResolver(PublicIp), Timestamper.Default, LimboLogs.Instance);

        DiscoveryV5Transport transport = discovery.CreateDiscv5Services(PublicIp);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(transport, Is.Not.Null);
        Assert.That(discovery.LocalNodeRecord, Is.Not.Null);
    }

    [Test]
    [Explicit("live mainnet discovery")]
    [CancelAfter(180_000)]
    public async Task Discovers_live_mainnet_peers_with_current_fork_digest(CancellationToken token)
    {
        const int targetCandidates = 15;
        BeaconChainConfig config = new() { Discv5Port = 0 };
        BeaconChainStore store = BeaconTestServices.CreateBeaconChainStore();
        await using BeaconDiscovery discovery = new(config, BeaconChainSpec.Mainnet, store, new RangeSyncTests.FixedIPResolver(IPAddress.Loopback), Timestamper.Default, LimboLogs.Instance);

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(120));
        await discovery.Start(cts.Token);
        TestContext.Progress.WriteLine($"Local ENR: {discovery.LocalNodeRecord}");

        ulong currentEpoch = BeaconChainSpec.Mainnet.GetEpoch(BeaconChainSpec.Mainnet.GetSlotAtTime(Timestamper.Default.UnixTime.Seconds));
        byte[] currentDigest = ForkDigest.Compute(BeaconChainSpec.Mainnet, currentEpoch).ToArray();
        List<BeaconPeerCandidate> candidates = [];
        try
        {
            await foreach (BeaconPeerCandidate candidate in discovery.DiscoverPeers(cts.Token))
            {
                candidates.Add(candidate);
                TestContext.Progress.WriteLine($"{candidate.Multiaddress} eth2 digest: {candidate.ForkDigest.ToHexString()}, seq: {candidate.EnrSequence}");
                if (candidates.Count >= targetCandidates)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        int matching = candidates.Count(candidate => Bytes.AreEqual(candidate.ForkDigest, currentDigest));

        TestContext.Progress.WriteLine($"Discovered {candidates.Count} candidates, {matching} with the current fork digest {currentDigest.ToHexString()}");
        Assert.That(matching, Is.GreaterThanOrEqualTo(5));
    }

    private static NodeRecord ParsedEnr(PrivateKey key, byte[]? eth2Ssz, bool includeTcp)
    {
        NodeRecord record = new();
        record.SetEntry(new IpEntry(PublicIp));
        if (includeTcp)
        {
            record.SetEntry(new TcpEntry(9000));
        }

        record.SetEntry(new UdpEntry(9001));
        record.SetEntry(new SecP256k1Entry(key.CompressedPublicKey));
        if (eth2Ssz is not null)
        {
            record.SetEntry(new Eth2Entry(eth2Ssz));
        }

        record.EnrSequence = 1;
        new NodeRecordSigner(new Ecdsa(), key).Sign(record);
        // Parse back from the string form so entries take the same unknown-entry path as wire records.
        return NodeRecord.FromEnrString(record.ToString());
    }
}
