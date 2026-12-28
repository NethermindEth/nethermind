// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.State.SnapServer;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network.Discovery.Test;

[Parallelizable(ParallelScope.Self)]
[TestFixture]
public class DiscoveryV5AppTests
{
    private readonly List<PeerAddressPolicy> _addressPolicies = [];

    private PeerAddressPolicy OwnPolicy(PeerAddressPolicy policy)
    {
        _addressPolicies.Add(policy);
        return policy;
    }

    private void DisposePolicies()
    {
        foreach (PeerAddressPolicy policy in _addressPolicies) policy.Dispose();
        _addressPolicies.Clear();
    }

    private MemDb _discoveryDb = null!;
    private DiscoveryV5App _discoveryV5App = null!;
    private readonly List<IContainer> _containers = [];

    [SetUp]
    public void Setup()
    {
        _discoveryDb = new MemDb();
        _discoveryV5App = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"), localIp: IPAddress.Any);
    }

    private DiscoveryV5App CreateDiscoveryV5App(
        IPAddress externalIp,
        Action<ContainerBuilder>? configureDiscv5Services = null,
        IPAddress? localIp = null,
        IPAddress? boundDiscoveryIp = null,
        NetworkNode[]? bootnodes = null,
        ILogManager? logManager = null,
        IProcessExitSource? processExitSource = null)
    {
        logManager ??= LimboLogs.Instance;
        NetworkConfig networkConfig = new()
        {
            Bootnodes = bootnodes ?? [],
            ExternalIp = externalIp.ToString(),
            LocalIp = localIp?.ToString()
        };
        IProtectedPrivateKey nodeKey = new InsecureProtectedPrivateKey(TestItem.PrivateKeyF);
        IEnode enode = new Enode(nodeKey.PublicKey, externalIp, networkConfig.P2PPort, networkConfig.DiscoveryPort);
        IIPResolver ipResolver = new FixedIpResolver(networkConfig);
        NetworkListenerState listenerState = boundDiscoveryIp is not null && localIp is not null
            ? new NetworkListenerState(boundDiscoveryIp, localIp, LimboLogs.Instance)
            : new NetworkListenerState(networkConfig, ipResolver, LimboLogs.Instance);
        EthereumEcdsa ecdsa = new(0);
        DiscoveryConfig discoveryConfig = new() { DiscoveryVersion = DiscoveryVersion.V5 };
        IBlockTree blockTree = Substitute.For<IBlockTree>();
        Block head = Build.A.Block.Genesis.TestObject;
        blockTree.Head.Returns(head);
        IForkInfo forkInfo = Substitute.For<IForkInfo>();
        forkInfo.GetForkId(head.Header.Number, head.Header.Timestamp).Returns(new Nethermind.Network.ForkId(0, 0));
        ContainerBuilder builder = new();
        builder.RegisterInstance(logManager).As<ILogManager>();
        builder.RegisterInstance(networkConfig).As<INetworkConfig>();
        builder.RegisterInstance(discoveryConfig).As<IDiscoveryConfig>();
        builder.RegisterInstance(discoveryConfig.GetAdditionalEnrEntries());
        builder.RegisterInstance(enode).As<IEnode>();
        builder.RegisterInstance(ipResolver).As<IIPResolver>();
        builder.RegisterInstance(listenerState);
        builder.RegisterInstance(nodeKey).Keyed<IProtectedPrivateKey>(IProtectedPrivateKey.NodeKey);
        builder.RegisterInstance(ecdsa).As<IEthereumEcdsa>().As<IEcdsa>();
        builder.RegisterInstance(blockTree).As<IBlockTree>();
        builder.RegisterInstance(forkInfo).As<IForkInfo>();
        builder.RegisterInstance(Timestamper.Default).As<ITimestamper>();
        builder.RegisterInstance(new CryptoRandom()).As<ICryptoRandom>();
        builder.RegisterInstance(new NetworkStorage(_discoveryDb, LimboLogs.Instance)).Keyed<INetworkStorage>(DiscoveryStorageKeys.V5);
        builder.RegisterInstance(Substitute.For<INodeStatsManager>()).As<INodeStatsManager>();
        builder.RegisterInstance(new SnapEnrAdvertisement(new SyncConfig(), NoopSnapServer.Instance, []));
        builder.RegisterType<NodeRecordProvider>().As<INodeRecordProvider>().WithAttributeFiltering().SingleInstance();
        IContainer container = builder.Build();
        _containers.Add(container);

        DiscoveryV5App discoveryV5App = new(
            OwnPolicy(new PeerAddressPolicy(ipResolver, new LocalAddressSource(LimboLogs.Instance, () => []))),
            container,
            nodeKey,
            enode,
            ipResolver,
            networkConfig,
            discoveryConfig,
            processExitSource ?? new ProcessExitSource(CancellationToken.None),
            logManager,
            listenerState,
            configureDiscv5Services
        );
        if (boundDiscoveryIp is not null)
        {
            listenerState.SetDiscoveryAddress(boundDiscoveryIp);
        }

        return discoveryV5App;
    }

    [TearDown]
    public async Task Teardown()
    {
        if (_discoveryV5App is not null)
        {
            await _discoveryV5App.DisposeAsync();
        }
        for (int i = 0; i < _containers.Count; i++)
        {
            _containers[i].Dispose();
        }
        _containers.Clear();
        DisposePolicies();
        _discoveryDb.Dispose();
    }

    private static NodeRecord CreateTestEnr(Nethermind.Crypto.PrivateKey privateKey, IPAddress? ipAddress = null, int port = 30303, int? udpPort = null, bool includeTcp = true, bool includeUdp = true, bool includeEth2 = false) =>
        TestEnrBuilder.BuildSigned(
            privateKey,
            ipAddress ?? IPAddress.Loopback,
            tcpPort: includeTcp ? port : null,
            udpPort: includeUdp ? udpPort ?? port : null,
            configureExtras: includeEth2 ? static enr => enr.SetEntry(new TestEth2Entry()) : null);

    private static NodeRecord CreateTestIpv6Enr(Nethermind.Crypto.PrivateKey privateKey, IPAddress ipAddress, int udpPort, bool useUdp6 = true) =>
        TestEnrBuilder.BuildSigned(privateKey, ipAddress, tcpPort: null, udpPort: udpPort, useUdp6: useUdp6);

    private static NodeRecord CreateEnrForAddress(Nethermind.Crypto.PrivateKey privateKey, IPAddress ipAddress) =>
        ipAddress.AddressFamily == AddressFamily.InterNetworkV6
            ? CreateTestIpv6Enr(privateKey, ipAddress, 30303)
            : CreateTestEnr(privateKey, ipAddress);

    private static IPAddress GetMatchingWildcardAddress(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork
            ? IPAddress.Any
            : IPAddress.IPv6Any;

    [Test]
    public async Task Production_discv5_scope_shares_online_activity_and_the_lookup_budget()
    {
        ILifetimeScope? scope = null;
        await using DiscoveryV5App app = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"), builder =>
            builder.RegisterBuildCallback(child => scope = child));
        ILifetimeScope current = scope!;
        DiscoveryPersistenceManager persistence = current.Resolve<DiscoveryPersistenceManager>();
        Nethermind.Network.Discovery.Discv5.Kademlia.KademliaAdapter adapter =
            (Nethermind.Network.Discovery.Discv5.Kademlia.KademliaAdapter)current.Resolve<Nethermind.Network.Discovery.Discv5.Kademlia.IKademliaAdapter>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(current.Resolve<Nethermind.Network.Discovery.Discv5.Kademlia.KademliaAdapter>(), Is.SameAs(adapter));
            Assert.That(adapter.RequestActivity, Is.SameAs(persistence.RequestActivity));
            Assert.That(current.Resolve<KademliaConfig<Node>>().LookupFindNeighbourHardTimeout, Is.EqualTo(TimeSpan.FromMilliseconds(8250)));
            Assert.That(current.Resolve<IRoutingTable<Node, ValueHash256>>(), Is.SameAs(current.Resolve<IHealthRoutingTable<Node, ValueHash256>>()));
        }
    }

    [Test]
    public void Should_Reject_Private_Ip_Enr()
    {
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Loopback);

        bool result = _discoveryV5App.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public async Task Should_Accept_Private_Ip_Enr_On_Private_Deployment()
    {
        await using DiscoveryV5App privateDiscoveryApp = CreateDiscoveryV5App(IPAddress.Loopback);
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Loopback);

        bool result = privateDiscoveryApp.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
        Assert.That(node!.Host, Is.EqualTo(IPAddress.Loopback.ToString()));
    }

    [TestCase("0.1.2.3")]
    [TestCase("192.0.0.1")]
    [TestCase("192.0.2.1")]
    [TestCase("192.31.196.1")]
    [TestCase("192.52.193.1")]
    [TestCase("198.18.0.1")]
    [TestCase("192.175.48.1")]
    [TestCase("198.51.100.1")]
    [TestCase("203.0.113.1")]
    [TestCase("240.0.0.1")]
    [TestCase("::ffff:224.0.0.1")]
    [TestCase("64:ff9b::1")]
    [TestCase("100::1")]
    [TestCase("2001:db8::1")]
    [TestCase("2002::1")]
    [TestCase("3fff::1")]
    public async Task Should_Reject_Special_Use_Ip_Enr(string ip)
    {
        IPAddress address = IPAddress.Parse(ip);
        await using DiscoveryV5App discoveryApp = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            localIp: GetMatchingWildcardAddress(address));
        NodeRecord enr = CreateEnrForAddress(TestItem.PrivateKeyA, address);

        bool result = discoveryApp.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public async Task Should_Reject_Special_Use_Ip_Enr_On_Private_Deployment([Values("192.0.2.1", "2001:db8::1")] string ip)
    {
        IPAddress address = IPAddress.Parse(ip);
        await using DiscoveryV5App privateDiscoveryApp = CreateDiscoveryV5App(
            IPAddress.Loopback,
            localIp: GetMatchingWildcardAddress(address));
        NodeRecord enr = CreateEnrForAddress(TestItem.PrivateKeyA, address);

        bool result = privateDiscoveryApp.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public void Should_Accept_Public_Ip_Enr()
    {
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"));

        bool result = _discoveryV5App.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
        Assert.That(node!.Host, Is.EqualTo("8.8.8.8"));
    }

    [Test]
    public void Should_Accept_Consensus_Only_Enr()
    {
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), includeEth2: true);
        NodeRecord decoded = NodeRecord.FromEnrString(enr.ToString());

        bool result = _discoveryV5App.TryGetAcceptableNodeFromEnr(decoded, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.HasEntry(EnrContentKey.Eth2), Is.True);
            Assert.That(decoded.HasEntry(EnrContentKey.Eth), Is.False);
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task Stopping_discovery_cancels_topic_operations(CancellationToken token)
    {
        ITopicDiscoveryService service = _discoveryV5App.TopicDiscovery;
        Task advertisement = service.AdvertiseAsync(Hash256.Zero, token);
        await using IAsyncEnumerator<Node> lookup = service.DiscoverAsync(Hash256.Zero, token).GetAsyncEnumerator(token);
        Task<bool> next = lookup.MoveNextAsync().AsTask();
        await _discoveryV5App.StopAsync();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(async () => await advertisement, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(async () => await next, Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task AddNodeToDiscovery_ShouldSkipNodeWithoutEnr()
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        DiscoveryV5App discoveryV5App = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>());

        try
        {
            discoveryV5App.AddNodeToDiscovery(new Node(TestItem.PublicKeyA, "8.8.8.8", 30303));

            kademlia.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
        }
        finally
        {
            await discoveryV5App.DisposeAsync();
        }
    }

    [Test]
    public async Task AddNodeToDiscovery_ShouldAddValidatedEnrNode()
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        DiscoveryV5App discoveryV5App = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>());
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), udpPort: 30304);
        Node node = new(TestItem.PrivateKeyA.PublicKey, "1.1.1.1", 30303)
        {
            Enr = enr
        };

        try
        {
            discoveryV5App.AddNodeToDiscovery(node);

            kademlia.Received(1).AddOrRefresh(Arg.Is<Node>(added =>
                added.Id.Equals(TestItem.PrivateKeyA.PublicKey) &&
                added.Host == "8.8.8.8" &&
                added.Port == 30303 &&
                added.DiscoveryPort == 30304 &&
                added.Enr == enr &&
                !added.IsVerifiedEnr(enr)));
        }
        finally
        {
            await discoveryV5App.DisposeAsync();
        }
    }

    [Test]
    public async Task AddNodeToDiscovery_ShouldPreserveProvenanceAndObservedSequence([Values] bool isVerified)
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        DiscoveryV5App discoveryV5App = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>());
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), udpPort: 30304);
        Node node = new(TestItem.PrivateKeyA.PublicKey, "1.1.1.1", 30303);
        if (isVerified)
        {
            node.SetVerifiedEnr(enr);
        }
        else
        {
            node.Enr = enr;
        }

        node.ObserveEnrSequence(enr.EnrSequence);

        try
        {
            discoveryV5App.AddNodeToDiscovery(node);

            kademlia.Received(1).AddOrRefresh(Arg.Is<Node>(added =>
                added.Enr == enr &&
                added.IsVerifiedEnr(enr) == isVerified &&
                added.HighestObservedEnrSequence == enr.EnrSequence));
        }
        finally
        {
            await discoveryV5App.DisposeAsync();
        }
    }

    [Test]
    public async Task AddNodeToDiscovery_ShouldSkipRetainedStaleEnr()
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        DiscoveryV5App discoveryV5App = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>());
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), udpPort: 30304);
        Node node = new(TestItem.PrivateKeyA.PublicKey, "1.1.1.1", 30303)
        {
            Enr = enr
        };
        node.ObserveEnrSequence(enr.EnrSequence + 1);

        try
        {
            discoveryV5App.AddNodeToDiscovery(node);

            kademlia.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
        }
        finally
        {
            await discoveryV5App.DisposeAsync();
        }
    }

    [Test]
    public async Task AddNodeToDiscovery_ShouldSkipMismatchedEnr()
    {
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        DiscoveryV5App discoveryV5App = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>());
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"));
        Node node = new(TestItem.PrivateKeyB.PublicKey, "8.8.8.8", 30303)
        {
            Enr = enr
        };

        try
        {
            discoveryV5App.AddNodeToDiscovery(node);

            kademlia.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
        }
        finally
        {
            await discoveryV5App.DisposeAsync();
        }
    }

    [Test]
    public void Should_Use_Udp_Port_From_Enr()
    {
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), port: 30303, udpPort: 30304);

        bool result = _discoveryV5App.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node!.Port, Is.EqualTo(30303));
            Assert.That(node.DiscoveryPort, Is.EqualTo(30304));
        }
    }

    [Test]
    public void Should_Reject_Tcp_Only_Enr()
    {
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), includeTcp: true, includeUdp: false);

        bool result = _discoveryV5App.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public async Task Should_Accept_Ipv6_Enr([Values] bool useUdp6)
    {
        await using DiscoveryV5App discoveryApp = CreateDiscoveryV5App(
            IPAddress.Parse("2001:4860:4860::8844"),
            localIp: IPAddress.IPv6Any);
        NodeRecord enr = CreateTestIpv6Enr(TestItem.PrivateKeyA, IPAddress.Parse("2001:4860:4860::8888"), 9001, useUdp6);

        bool result = discoveryApp.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(node, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node!.Host, Is.EqualTo("2001:4860:4860::8888"));
            Assert.That(node.Port, Is.Zero);
            Assert.That(node.DiscoveryPort, Is.EqualTo(9001));
        }
    }

    [Test]
    public async Task Should_Reject_Ipv6_Enr_When_Listening_On_Ipv4()
    {
        await using DiscoveryV5App ipv4DiscoveryApp = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"));
        NodeRecord enr = CreateTestIpv6Enr(TestItem.PrivateKeyA, IPAddress.Parse("2001:4860:4860::8888"), 9001);

        bool result = ipv4DiscoveryApp.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public async Task Should_UseBoundDiscoveryFamilyAfterFallback()
    {
        await using DiscoveryV5App fallbackApp = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            localIp: IPAddress.IPv6Any,
            boundDiscoveryIp: IPAddress.Any);
        NodeRecord enr = CreateTestIpv6Enr(TestItem.PrivateKeyA, IPAddress.Parse("2001:4860:4860::8888"), 9001);

        bool result = fallbackApp.TryGetAcceptableNodeFromEnr(enr, out Node? node);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(node, Is.Null);
        }
    }

    [Test]
    public async Task StartAsync_ShouldRemoveBootnodeOutsideBoundFamilyAfterFallback()
    {
        NodeRecord enr = CreateTestIpv6Enr(TestItem.PrivateKeyA, IPAddress.Parse("2001:4860:4860::8888"), 9001);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        await using DiscoveryV5App fallbackApp = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>(),
            localIp: IPAddress.IPv6Any,
            boundDiscoveryIp: IPAddress.Any,
            bootnodes: [new NetworkNode(enr.ToString())]);

        await fallbackApp.StartAsync();

        kademlia.Received(1).Remove(Arg.Is<Node>(node => node.DiscoveryAddress.Address.Equals(IPAddress.Parse("2001:4860:4860::8888"))));
        kademlia.DidNotReceive().AddOrRefresh(Arg.Is<Node>(node =>
            DiscoveryAddressSupport.GetFamily(node.DiscoveryAddress.Address) == AddressFamily.InterNetworkV6));
    }

    [Test]
    public async Task StartAsync_ShouldPreserveBootnodeStateWhenBoundFamilyChanges()
    {
        IPAddress ipv6 = IPAddress.Parse("2001:4860:4860::8888");
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyA,
            IPAddress.Parse("8.8.8.8"),
            tcpPort: null,
            udpPort: 9001,
            configureExtras: record =>
            {
                record.SetEntry(new Ip6Entry(ipv6));
                record.SetEntry(new Udp6Entry(9002));
            });
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();
        await using DiscoveryV5App app = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>(),
            localIp: IPAddress.IPv6Any,
            boundDiscoveryIp: IPAddress.IPv6Loopback,
            bootnodes: [new NetworkNode(enr.ToString())]);

        await app.StartAsync();

        kademlia.Received(1).AddOrRefresh(Arg.Is<Node>(node =>
            DiscoveryAddressSupport.GetFamily(node.DiscoveryAddress.Address) == AddressFamily.InterNetworkV6 &&
            node.IsBootnode &&
            node.Enr != null &&
            node.Enr.GetHex() == enr.GetHex() &&
            node.IsVerifiedEnr(node.Enr) &&
            node.HighestObservedEnrSequence == enr.EnrSequence));
    }

    [Test]
    public async Task Should_Restore_Persisted_Dual_Enr_Through_Acceptable_Address_Family()
    {
        await using DiscoveryV5App discoveryApp = CreateDiscoveryV5App(
            IPAddress.Parse("2001:4860:4860::8844"),
            localIp: IPAddress.IPv6Any);
        IPAddress ip6 = IPAddress.Parse("2606:4700:4700::1111");
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyA,
            IPAddress.Loopback,
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: record =>
            {
                record.SetEntry(new Ip6Entry(ip6));
                record.SetEntry(new Tcp6Entry(30306));
                record.SetEntry(new Udp6Entry(30305));
            });

        Node? node = discoveryApp.RestorePersistedNode(new NetworkNode(enr.ToString()));

        Assert.That(node, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(node!.Host, Is.EqualTo(ip6.ToString()));
            Assert.That(node.Port, Is.EqualTo(30306));
            Assert.That(node.DiscoveryPort, Is.EqualTo(30305));
        }
    }

    [TestCase(false, TestName = "Should_Use_Protocol_Neutral_Configured_Enr_Bootnode")]
    [TestCase(true, TestName = "Should_Use_Consensus_Only_Configured_Enr_Bootnode")]
    public void Should_Use_Configured_Enr_Bootnode(bool includeEth2)
    {
        NodeRecord enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), udpPort: 9001, includeTcp: false, includeEth2: includeEth2);
        NetworkConfig networkConfig = new()
        {
            Bootnodes = [new NetworkNode(enr.ToString())]
        };
        DiscoveryConfig discoveryConfig = new()
        {
            UseDefaultDiscv5Bootnodes = false
        };

        List<Node> bootNodes = _discoveryV5App.CreateBootNodes(networkConfig, discoveryConfig);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bootNodes, Has.Count.EqualTo(1));
            Assert.That(bootNodes[0].Port, Is.Zero);
            Assert.That(bootNodes[0].DiscoveryPort, Is.EqualTo(9001));
            Assert.That(bootNodes[0].Enr?.ToString(), Is.EqualTo(enr.ToString()));
        }
    }

    [Test]
    public async Task Should_Skip_Configured_Enr_Bootnode_Outside_Local_Listener_Address_Family()
    {
        await using DiscoveryV5App ipv4DiscoveryApp = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"));
        NodeRecord enr = CreateTestIpv6Enr(TestItem.PrivateKeyA, IPAddress.Parse("2001:4860:4860::8888"), 9001);
        NetworkConfig networkConfig = new()
        {
            Bootnodes = [new NetworkNode(enr.ToString())]
        };
        DiscoveryConfig discoveryConfig = new()
        {
            UseDefaultDiscv5Bootnodes = false
        };

        List<Node> bootNodes = ipv4DiscoveryApp.CreateBootNodes(networkConfig, discoveryConfig);

        Assert.That(bootNodes, Is.Empty);
    }

    [Test]
    public async Task Should_Skip_Configured_Enode_Bootnode_Outside_Local_Listener_Address_Family()
    {
        await using DiscoveryV5App ipv4DiscoveryApp = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"));
        Enode enode = new(TestItem.PrivateKeyA.PublicKey, IPAddress.Parse("2001:4860:4860::8888"), 30303, discoveryPort: 9001);
        NetworkConfig networkConfig = new()
        {
            Bootnodes = [new NetworkNode(enode)]
        };
        DiscoveryConfig discoveryConfig = new()
        {
            UseDefaultDiscv5Bootnodes = false
        };

        List<Node> bootNodes = ipv4DiscoveryApp.CreateBootNodes(networkConfig, discoveryConfig);

        Assert.That(bootNodes, Is.Empty);
    }

    [Test]
    public void Should_Use_Discovery_Port_From_Configured_Enode_Bootnode()
    {
        Enode enode = new(TestItem.PrivateKeyA.PublicKey, IPAddress.Parse("8.8.8.8"), 30303, discoveryPort: 9001);
        NetworkConfig networkConfig = new()
        {
            Bootnodes = [new NetworkNode(enode)]
        };
        DiscoveryConfig discoveryConfig = new()
        {
            UseDefaultDiscv5Bootnodes = false
        };

        List<Node> bootNodes = _discoveryV5App.CreateBootNodes(networkConfig, discoveryConfig);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bootNodes, Has.Count.EqualTo(1));
            Assert.That(bootNodes[0].Port, Is.EqualTo(30303));
            Assert.That(bootNodes[0].DiscoveryPort, Is.EqualTo(9001));
            Assert.That(bootNodes[0].Host, Is.EqualTo("8.8.8.8"));
        }
    }

    [TestCase("8.8.8.8", true, true)]
    [TestCase("8.8.8.8", false, false)]
    [TestCase("127.0.0.1", true, false)]
    [TestCase("192.168.0.1", true, false)]
    [TestCase("169.254.0.1", true, false)]
    [TestCase("0.0.0.0", true, true)]
    [TestCase("::", true, true)]
    [TestCase("255.255.255.255", true, true)]
    public void Should_Use_Default_Discv5_Bootnodes_Unless_Disabled_Or_Address_Is_Known_Private(string externalIp, bool configured, bool expected)
    {
        DiscoveryConfig discoveryConfig = new()
        {
            UseDefaultDiscv5Bootnodes = configured
        };

        bool result = DiscoveryV5App.ShouldUseDefaultDiscv5Bootnodes(IPAddress.Parse(externalIp), discoveryConfig);

        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Bootstrap_should_run_while_persisted_probes_are_pending_and_shutdown_should_drain_them(CancellationToken token)
    {
        NetworkStorage storage = new(_discoveryDb, LimboLogs.Instance);
        storage.UpdateNodes([
            new NetworkNode(TestItem.PublicKeyA, "8.8.4.1", 30303, 0),
            new NetworkNode(TestItem.PublicKeyB, "8.8.4.2", 30303, 0),
            new NetworkNode(TestItem.PublicKeyC, "8.8.4.3", 30303, 0)]);
        storage.Commit();
        IKademlia<PublicKey, Node> table = Substitute.For<IKademlia<PublicKey, Node>>();
        table.GetAllAtDistance(0).Returns([new Node(TestItem.PublicKeyF, "8.8.8.8", 30303)]);
        TaskCompletionSource bootstrap = new(TaskCreationOptions.RunContinuationsAsynchronously);
        table.Run(Arg.Any<CancellationToken>()).Returns(call =>
        {
            bootstrap.TrySetResult();
            return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
        });
        TaskCompletionSource probes = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<PublicKey, Node> sender = Substitute.For<IKademliaMessageSender<PublicKey, Node>>();
        int active = 0;
        sender.Ping(Arg.Any<Node>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            int count = Interlocked.Increment(ref active);
            Assert.That(count, Is.LessThanOrEqualTo(3));
            if (count == 3) probes.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()); }
            finally { Interlocked.Decrement(ref active); }
            return false;
        });
        await using DiscoveryV5App app = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"), builder =>
        {
            builder.RegisterInstance(table).As<IKademlia<PublicKey, Node>>();
            builder.RegisterInstance(sender).As<IKademliaMessageSender<PublicKey, Node>>();
        });
        app.InitializeChannel(Substitute.For<IDatagramSocket>(), static datagram => datagram.Dispose());
        await app.StartAsync();
        await Task.WhenAll(bootstrap.Task, probes.Task).WaitAsync(token);
        Assert.That(active, Is.EqualTo(3));

        await app.StopAsync();

        Assert.That(active, Is.Zero);
    }

    /// <remarks>
    /// Services stop in parallel, so the consumer of the discovered nodes can still be reading when discovery stops.
    /// </remarks>
    [Test]
    [CancelAfter(30000)]
    public async Task Stop_ends_a_running_lookup_before_closing_the_socket([Values] bool processExits, CancellationToken token)
    {
        TestLogger logger = new() { IsInfo = false, IsDebug = false, IsTrace = false };
        ILogManager logManager = new OneLoggerLogManager(new ILogger(logger));
        ProcessExitSource exitSource = new(CancellationToken.None);
        DiscoveryV5App discoveryV5App = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"), localIp: IPAddress.Any, boundDiscoveryIp: IPAddress.Any, logManager: logManager, processExitSource: exitSource);
        discoveryV5App.AddNodeToDiscovery(new Node(TestItem.PublicKeyA, "8.8.4.4", 30303)
        {
            Enr = CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.4.4"))
        });
        StalledSocket socket = new();
        IChannelFactory channelFactory = Substitute.For<IChannelFactory>();
        channelFactory.CreateDatagramSocket().Returns(socket);
        CompositeDiscoveryApp app = new(
            new NetworkConfig(),
            // No shorter than the test's own limit, so that a slow machine does not end the wait for the lookups.
            new DiscoveryConfig { UdpChannelCloseTimeout = 30000 },
            logManager,
            new NetworkListenerState(IPAddress.Any, IPAddress.Any, logManager),
            [discoveryV5App],
            channelFactory);
        using CancellationTokenSource consumer = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task consumed = Task.CompletedTask;
        try
        {
            await app.StartAsync();
            consumed = ConsumeAsync();
            await socket.ConsumerLookupSending.WaitAsync(token);

            if (processExits) exitSource.Exit(ExitCodes.Ok);
            await app.StopAsync().WaitAsync(token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(socket.LookupStoppedBeforeClose, Is.True);
                Assert.That(async () => await consumed.WaitAsync(TimeSpan.FromSeconds(5), token), Throws.Nothing);
                Assert.That(logger.GetSnapshot(), Is.Empty);
            }
        }
        finally
        {
            await consumer.CancelAsync();
            await consumed.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await app.StopAsync();
        }

        async Task ConsumeAsync()
        {
            // Flows into the lookups this enumeration starts, and not into those of the table bootstrap.
            StalledSocket.IsConsumerLookup.Value = true;
            await foreach (Node _ in app.DiscoverNodes(consumer.Token)) { }
        }
    }

    /// <summary>
    /// Keeps every send pending until it is cancelled, or fails it as a disposed UDP socket does.
    /// </summary>
    private sealed class StalledSocket : IDatagramSocket
    {
        public static readonly AsyncLocal<bool> IsConsumerLookup = new();

        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _consumerLookupSending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _consumerLookupSends;

        public Task ConsumerLookupSending => _consumerLookupSending.Task;

        public bool LookupStoppedBeforeClose { get; private set; }

        public IPEndPoint? LocalEndpoint { get; private set; }

        public void Bind(IPEndPoint localEndpoint) => LocalEndpoint = localEndpoint;

        public async ValueTask SendToAsync(ReadOnlyMemory<byte> datagram, IPEndPoint remoteEndpoint, CancellationToken cancellationToken = default)
        {
            if (IsConsumerLookup.Value)
            {
                Interlocked.Increment(ref _consumerLookupSends);
                _consumerLookupSending.TrySetResult();
                try
                {
                    await _closed.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Time for a stop that only cancels the lookup, without waiting for it, to close the socket.
                    await Task.WhenAny(_closed.Task, Task.Delay(100, CancellationToken.None));
                    throw;
                }
                finally
                {
                    Interlocked.Decrement(ref _consumerLookupSends);
                }
            }

            await _closed.Task.WaitAsync(cancellationToken);
            throw new ObjectDisposedException(nameof(StalledSocket));
        }

        public async ValueTask<int> ReceiveFromAsync(Memory<byte> buffer, SocketAddress receivedAddress, CancellationToken cancellationToken = default)
        {
            await _closed.Task.WaitAsync(cancellationToken);
            throw new ObjectDisposedException(nameof(StalledSocket));
        }

        public void Dispose()
        {
            // The receive loop disposes the socket again when it ends.
            if (_closed.Task.IsCompleted) return;
            LookupStoppedBeforeClose = Volatile.Read(ref _consumerLookupSends) == 0;
            _closed.TrySetResult();
        }
    }

    [Test]
    public async Task Initialized_channel_connects_discv5_transport_to_socket()
    {
        ILifetimeScope? discv5Scope = null;
        await using DiscoveryV5App discoveryApp = CreateDiscoveryV5App(
            IPAddress.Parse("8.8.8.8"),
            builder => builder.RegisterBuildCallback(scope => discv5Scope = scope));
        IDatagramSocket socket = Substitute.For<IDatagramSocket>();
        byte[] data = [1, 2, 3];
        IPEndPoint remote = IPEndPoint.Parse("127.0.0.1:30303");
        using CancellationTokenSource cancellationSource = new(10_000);

        discoveryApp.InitializeChannel(socket, static datagram => datagram.Dispose());
        DiscoveryV5Transport transport = discv5Scope!.Resolve<DiscoveryV5Transport>();
        await transport.SendAsync(data, remote, CancellationToken.None);
        await using IAsyncEnumerator<PooledUdpReceiveResult> enumerator = transport
            .ReadMessagesAsync(DiscoveryV5Transport.GetWorker(remote), cancellationSource.Token)
            .GetAsyncEnumerator(cancellationSource.Token);
        discoveryApp.Receive(PooledUdpReceiveResult.Copy(data, remote));

        _ = socket.Received(1).SendToAsync(
            Arg.Is<ReadOnlyMemory<byte>>(datagram => datagram.ToArray().SequenceEqual(data)),
            remote,
            Arg.Any<CancellationToken>());
        Assert.That(await enumerator.MoveNextAsync(), Is.True);
        PooledUdpReceiveResult received = enumerator.Current;
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(received.Buffer, Is.SequenceEqualTo(data));
                Assert.That(received.RemoteEndPoint, Is.EqualTo(remote));
            }
        }
        finally
        {
            received.Dispose();
        }
    }
    [Test]
    public async Task Factory_failure_does_not_abort_the_remaining_discovery_load()
    {
        NetworkNode malformed = new(CreateTestEnr(TestItem.PrivateKeyA, IPAddress.Parse("8.8.4.4")).ToString());
        malformed.Enr!.SetEntry(new MalformedIpEntry());
        NetworkNode valid = new(TestItem.PublicKeyB, "9.9.9.9", 30303);
        INetworkStorage storage = Substitute.For<INetworkStorage>();
        List<NetworkNode> rows = [malformed, valid];
        storage.GetPersistedNodes().Returns(_ => rows.ToArray());
        storage.When(store => store.RemoveNode(Arg.Any<PublicKey>())).Do(call => rows.RemoveAll(row => row.NodeId.Equals(call.Arg<PublicKey>())));
        IKademlia<PublicKey, Node> table = Substitute.For<IKademlia<PublicKey, Node>>();
        table.GetAllAtDistance(0).Returns([new Node(TestItem.PublicKeyF, "8.8.8.8", 30303)]);
        table.IterateNodes().Returns([]);
        IKademliaMessageSender<PublicKey, Node> sender = Substitute.For<IKademliaMessageSender<PublicKey, Node>>();
        sender.Ping(Arg.Any<Node>(), Arg.Any<CancellationToken>()).Returns(true);
        ILifetimeScope? scope = null;
        await using DiscoveryV5App app = CreateDiscoveryV5App(IPAddress.Parse("8.8.8.8"), builder =>
        {
            builder.RegisterInstance(storage).Keyed<INetworkStorage>(DbNames.DiscoveryV5Nodes);
            builder.RegisterInstance(table).As<IKademlia<PublicKey, Node>>();
            builder.RegisterInstance(sender).As<IKademliaMessageSender<PublicKey, Node>>();
            builder.RegisterBuildCallback(container => scope = container);
        });
        DiscoveryPersistenceManager manager = scope!.Resolve<DiscoveryPersistenceManager>();
        Assert.That(async () => await manager.LoadPersistedNodes(CancellationToken.None, (row, _) => app.RestorePersistedNode(row)), Throws.Nothing);
        await sender.Received(1).Ping(Arg.Is<Node>(node => node.Id.Equals(valid.NodeId)), Arg.Any<CancellationToken>());
        await sender.DidNotReceive().Ping(Arg.Is<Node>(node => node.Id.Equals(malformed.NodeId)), Arg.Any<CancellationToken>());
        storage.Received(1).RemoveNode(malformed.NodeId);
        storage.ClearReceivedCalls();
        Node live = new(TestItem.PublicKeyC, "9.9.9.10", 30303);
        DiscoveryLiveness.Mark(live);
        table.IterateNodes().Returns([live]);
        manager.CommitLiveNodes();
        storage.Received(1).RemoveNode(valid.NodeId);
        storage.Received(1).Commit();
    }

    private sealed class MalformedIpEntry() : TcpEntry(1)
    {
        public override string Key => EnrContentKey.Ip;
    }
}
