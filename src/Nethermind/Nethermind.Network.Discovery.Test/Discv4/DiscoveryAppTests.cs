// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Init.Modules;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Discv4;
using Nethermind.Network.Enr;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv4;

public class DiscoveryAppTests
{
    [Test]
    public void Should_use_discovery_port_from_configured_enode_bootnode()
    {
        Enode enode = new(TestItem.PrivateKeyA.PublicKey, IPAddress.Parse("8.8.8.8"), 30303, discoveryPort: 9001);

        List<Node> bootNodes = DiscoveryApp.CreateBootNodes(
            [new NetworkNode(enode)],
            LimboLogs.Instance.GetClassLogger<DiscoveryAppTests>(),
            IPAddress.Any);

        Assert.That(bootNodes, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bootNodes[0].Port, Is.EqualTo(30303));
            Assert.That(bootNodes[0].DiscoveryPort, Is.EqualTo(9001));
            Assert.That(bootNodes[0].Host, Is.EqualTo("8.8.8.8"));
        }
    }

    [TestCase("0.0.0.0", "8.8.8.8", 1)]
    [TestCase("0.0.0.0", "2001:4860:4860::8888", 0)]
    [TestCase("2001:4860:4860::8844", "8.8.8.8", 0)]
    [TestCase("::", "8.8.8.8", 1)]
    public void Should_only_use_bootnode_families_reachable_from_listener(
        string localIp,
        string bootnodeIp,
        int expectedCount)
    {
        Enode enode = new(TestItem.PrivateKeyA.PublicKey, IPAddress.Parse(bootnodeIp), 30303);

        List<Node> bootNodes = DiscoveryApp.CreateBootNodes(
            [new NetworkNode(enode)],
            LimboLogs.Instance.GetClassLogger<DiscoveryAppTests>(),
            IPAddress.Parse(localIp));

        Assert.That(bootNodes, Has.Count.EqualTo(expectedCount));
    }

    [Test]
    public void Should_normalize_mapped_bootnode_to_ipv4()
    {
        Enode enode = new(TestItem.PrivateKeyA.PublicKey, IPAddress.Parse("::ffff:192.0.2.1"), 30303);

        List<Node> bootNodes = DiscoveryApp.CreateBootNodes(
            [new NetworkNode(enode)],
            LimboLogs.Instance.GetClassLogger<DiscoveryAppTests>(),
            IPAddress.Any);

        Assert.That(bootNodes, Has.Count.EqualTo(1));
        Assert.That(bootNodes[0].DiscoveryAddress.Address, Is.EqualTo(IPAddress.Parse("192.0.2.1")));
    }

    [Test]
    public void Should_reconstruct_signed_enr_before_rejecting_generic_endpoint()
    {
        NodeRecord record = CreateAsymmetricDualStackRecord();
#pragma warning disable NUnit2045 // Keep prerequisite acquisition outside a grouped scope; its output is used by later assertions or subsequent setup/disposal.
        Assert.That(Node.TryFromEnr(record, out Node? genericNode), Is.True);
#pragma warning restore NUnit2045
        Assert.That(genericNode!.HasDiscoveryEndpoint, Is.False);
        genericNode.IsBootnode = true;
        genericNode.SetVerifiedEnr(record);
        genericNode.ObserveEnrSequence(record.EnrSequence + 1);

        bool result = DiscoveryApp.TryCreateReachableNode(
            genericNode,
            IPAddress.Parse("2001:db8::5"),
            out Node? reachableNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(reachableNode, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reachableNode!.Host, Is.EqualTo("2001:db8::1"));
            Assert.That(reachableNode.Port, Is.EqualTo(30303));
            Assert.That(reachableNode.DiscoveryPort, Is.EqualTo(30304));
            Assert.That(reachableNode.IsBootnode, Is.True);
            Assert.That(reachableNode.IsVerifiedEnr(record), Is.True);
            Assert.That(reachableNode.HighestObservedEnrSequence, Is.EqualTo(record.EnrSequence + 1));
        }
    }

    [Test]
    public void Should_keep_reachable_caller_node_when_signed_enr_matches_identity()
    {
        IPAddress address = IPAddress.Parse("192.0.2.1");
        NodeRecord record = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyA, address, tcpPort: 30303, udpPort: 30304);
        Node callerNode = new(TestItem.PublicKeyA, address.ToString(), 30303, 30304)
        {
            ClientId = "Nethermind/v1.0.0",
            EthDetails = "eth/68",
            Enr = record,
            IsBootnode = true,
            IsStatic = true,
        };
        bool result = DiscoveryApp.TryCreateReachableNode(callerNode, IPAddress.Any, out Node? reachableNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            Assert.That(reachableNode, Is.SameAs(callerNode));
        }
    }

    [Test]
    public void Should_reject_reachable_caller_node_when_signed_enr_has_different_identity()
    {
        IPAddress address = IPAddress.Parse("192.0.2.1");
        Node callerNode = new(TestItem.PublicKeyA, address.ToString(), 30303, 30304)
        {
            Enr = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyB, address, tcpPort: 30303, udpPort: 30304),
        };

        bool result = DiscoveryApp.TryCreateReachableNode(callerNode, IPAddress.Any, out Node? reachableNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.False);
            Assert.That(reachableNode, Is.Null);
        }
    }

    [Test]
    public void Should_use_configured_enr_bootnode()
    {
        NodeRecord enr = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), tcpPort: null, udpPort: 9001);

        List<Node> bootNodes = DiscoveryApp.CreateBootNodes(
            [new NetworkNode(enr.ToString())],
            LimboLogs.Instance.GetClassLogger<DiscoveryAppTests>(),
            IPAddress.Any);

        Assert.That(bootNodes, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bootNodes[0].Id, Is.EqualTo(TestItem.PrivateKeyA.PublicKey));
            Assert.That(bootNodes[0].Port, Is.Zero);
            Assert.That(bootNodes[0].DiscoveryPort, Is.EqualTo(9001));
            Assert.That(bootNodes[0].Host, Is.EqualTo("8.8.8.8"));
            Assert.That(bootNodes[0].Enr?.ToString(), Is.EqualTo(enr.ToString()));
        }
    }

    [Test]
    public void Should_select_listener_family_from_configured_enr_bootnode()
    {
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyA,
            IPAddress.Parse("192.0.2.1"),
            tcpPort: 30303,
            udpPort: 30304,
            configureExtras: record =>
            {
                record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:db8::1")));
                record.SetEntry(new Tcp6Entry(30305));
                record.SetEntry(new Udp6Entry(30306));
            });

        List<Node> bootNodes = DiscoveryApp.CreateBootNodes(
            [new NetworkNode(enr.ToString())],
            LimboLogs.Instance.GetClassLogger<DiscoveryAppTests>(),
            IPAddress.Parse("2001:db8::5"));

        Assert.That(bootNodes, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bootNodes[0].Host, Is.EqualTo("2001:db8::1"));
            Assert.That(bootNodes[0].Port, Is.EqualTo(30305));
            Assert.That(bootNodes[0].DiscoveryPort, Is.EqualTo(30306));
        }
    }

    [Test]
    public void Should_restore_persisted_enr_using_listener_address_family()
    {
        NodeRecord record = CreateAsymmetricDualStackRecord();
        NetworkNode persistedNode = new(record.ToString());

        Node? restoredNode = DiscoveryApp.RestorePersistedNode(
            persistedNode,
            IPAddress.Parse("2001:db8::5"));

        Assert.That(restoredNode, Is.Not.Null);
        NodeRecord restoredEnr = restoredNode!.Enr ?? throw new AssertionException("Expected the restored node to retain its ENR.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restoredNode.Host, Is.EqualTo("2001:db8::1"));
            Assert.That(restoredNode.Port, Is.EqualTo(30303));
            Assert.That(restoredNode.DiscoveryPort, Is.EqualTo(30304));
            Assert.That(restoredEnr.GetHex(), Is.EqualTo(record.GetHex()));
        }
    }

    [Test]
    public void Should_ignore_configured_enr_without_udp_endpoint()
    {
        NodeRecord enr = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), tcpPort: 30303, udpPort: null);

        List<Node> bootNodes = DiscoveryApp.CreateBootNodes(
            [new NetworkNode(enr.ToString())],
            LimboLogs.Instance.GetClassLogger<DiscoveryAppTests>(),
            IPAddress.Any);

        Assert.That(bootNodes, Is.Empty);
    }

    [Test]
    public async Task StartAsync_ShouldRemoveBootnodeOutsideBoundFamilyAfterFallback()
    {
        NodeRecord enr = TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyA,
            IPAddress.Parse("2001:4860:4860::8888"),
            tcpPort: 9001,
            udpPort: 9001);
        NetworkConfig networkConfig = new()
        {
            Bootnodes = [new NetworkNode(enr.ToString())],
            ExternalIp = "8.8.8.8",
            LocalIp = "::"
        };
        DiscoveryConfig discoveryConfig = new();
        IIPResolver ipResolver = new FixedIpResolver(networkConfig);
        NetworkListenerState listenerState = new(IPAddress.Any, IPAddress.IPv6Any, LimboLogs.Instance);
        IProcessExitSource processExitSource = new ProcessExitSource(CancellationToken.None);
        IKademlia<PublicKey, Node> kademlia = Substitute.For<IKademlia<PublicKey, Node>>();

        InitConfig initConfig = new() { DiscoveryEnabled = true, DiagnosticMode = DiagnosticMode.MemDb };
        ContainerBuilder builder = new();
        builder.RegisterModule(new DiscoveryModule(initConfig, networkConfig));
        builder.RegisterInstance(initConfig).As<IInitConfig>();
        builder.RegisterInstance(new ChainSpec());
        builder.RegisterInstance(LimboLogs.Instance).As<ILogManager>();
        builder.RegisterInstance(networkConfig).As<INetworkConfig>();
        builder.RegisterInstance(discoveryConfig).As<IDiscoveryConfig>();
        builder.RegisterInstance(ipResolver).As<IIPResolver>();
        builder.RegisterInstance(listenerState);
        builder.RegisterInstance(processExitSource).As<IProcessExitSource>();
        builder.RegisterInstance<IEcdsa>(new EthereumEcdsa(0));
        builder.RegisterInstance(Timestamper.Default).As<ITimestamper>();
        builder.RegisterInstance(Substitute.For<IForkInfo>());
        builder.RegisterInstance(Substitute.For<INodeRecordProvider>());
        builder.RegisterInstance(Substitute.For<INodeStatsManager>());
        builder.RegisterInstance(new Enode(TestItem.PrivateKeyF.PublicKey, IPAddress.Parse("8.8.8.8"), 30303, 30303)).As<IEnode>();
        await using IContainer container = builder.Build();
        await using DiscoveryApp app = container.Resolve<DiscoveryApp>(TypedParameter.From<Action<ContainerBuilder>>(
            services => services.RegisterInstance(kademlia).As<IKademlia<PublicKey, Node>>()));
        listenerState.SetDiscoveryAddress(IPAddress.Any);

        await app.StartAsync();

        kademlia.Received(1).Remove(Arg.Is<Node>(node =>
            node.DiscoveryAddress.Address.Equals(IPAddress.Parse("2001:4860:4860::8888"))));
        kademlia.DidNotReceive().AddOrRefresh(Arg.Any<Node>());
    }

    [Test]
    public async Task AddNodeToDiscovery_admits_static_and_trusted_nodes_past_a_saturated_subnet()
    {
        NetworkConfig networkConfig = new()
        {
            LocalIp = "127.0.0.1",
            ExternalIp = "127.0.0.1",
            DiscoveryPort = 30303,
            P2PPort = 30303
        };
        DiscoveryConfig discoveryConfig = new() { DiscoveryVersion = DiscoveryVersion.V4 };
        await using IContainer root = CreateDiscoveryRoot(networkConfig, discoveryConfig);
        await using TestDiscoveryApp app = CreateDiscoveryApp(root, networkConfig, discoveryConfig);

        app.AddNodeToDiscovery(new Node(TestItem.PublicKeyB, "192.0.2.1", 30303));
        app.AddNodeToDiscovery(new Node(TestItem.PublicKeyC, "192.0.2.2", 30303));
        app.AddNodeToDiscovery(new Node(TestItem.PublicKeyD, "192.0.2.3", 30303));

        Node staticNode = new(TestItem.PublicKeyE, "192.0.2.4", 30303) { IsStatic = true };
        Node trustedNode = new(TestItem.PublicKeyF, "192.0.2.5", 30303) { IsTrusted = true };
        app.AddNodeToDiscovery(staticNode);
        app.AddNodeToDiscovery(trustedNode);

        PublicKey[] admitted = [.. app.Table.IterateNodes()
            .Where(node => node.Id != root.Resolve<IEnode>().PublicKey)
            .Select(static node => node.Id)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(admitted, Has.Length.EqualTo(4));
            Assert.That(admitted, Is.SupersetOf(new[] { staticNode.Id, trustedNode.Id }));
            Assert.That(admitted, Does.Not.Contain(TestItem.PublicKeyD));
        }
    }

    [Test]
    public async Task AddNodeToDiscovery_reports_only_active_table_admission()
    {
        NetworkConfig networkConfig = new()
        {
            LocalIp = "127.0.0.1",
            ExternalIp = "127.0.0.1",
            DiscoveryPort = 30303,
            P2PPort = 30303
        };
        DiscoveryConfig discoveryConfig = new()
        {
            DiscoveryVersion = DiscoveryVersion.V4,
            BucketSize = 2,
            BitsPerHop = -1000
        };
        await using IContainer root = CreateDiscoveryRoot(networkConfig, discoveryConfig);
        await using TestDiscoveryApp app = CreateDiscoveryApp(root, networkConfig, discoveryConfig);
        Node activeSeed = new(TestItem.PublicKeyB, "192.0.2.1", 30303);
        Node parkedSeedA = new(TestItem.PublicKeyC, "198.51.100.1", 30303);
        Node parkedSeedB = new(TestItem.PublicKeyD, "203.0.113.1", 30303);
        Node discardedSeed = new(TestItem.PublicKeyE, "192.0.2.2", 30303);

        bool addedActive = app.AddNodeToDiscovery(activeSeed);
        bool parkedA = app.AddNodeToDiscovery(parkedSeedA);
        bool parkedB = app.AddNodeToDiscovery(parkedSeedB);
        bool discarded = app.AddNodeToDiscovery(discardedSeed);
        bool refreshedActive = app.AddNodeToDiscovery(activeSeed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(addedActive, Is.True);
            Assert.That(parkedA, Is.False);
            Assert.That(parkedB, Is.False);
            Assert.That(discarded, Is.False);
            Assert.That(refreshedActive, Is.True);
        }
    }

    [Test]
    [CancelAfter(5000)]
    public async Task Feeder_should_not_spend_budget_on_full_table_seeds(CancellationToken token)
    {
        NetworkConfig networkConfig = new()
        {
            LocalIp = "127.0.0.1",
            ExternalIp = "127.0.0.1",
            DiscoveryPort = 30303,
            P2PPort = 30303
        };
        DiscoveryConfig discoveryConfig = new()
        {
            DiscoveryVersion = DiscoveryVersion.V4,
            BucketSize = 2,
            BitsPerHop = -1000
        };
        await using IContainer root = CreateDiscoveryRoot(networkConfig, discoveryConfig);
        await using TestDiscoveryApp app = CreateDiscoveryApp(root, networkConfig, discoveryConfig);
        NetworkListenerState listenerState = root.Resolve<NetworkListenerState>();
        Node activeSeed = new(TestItem.PublicKeyB, "192.0.2.1", 30303);
        Node parkedSeedA = new(TestItem.PublicKeyC, "198.51.100.1", 30303);
        Node parkedSeedB = new(TestItem.PublicKeyD, "203.0.113.1", 30303);
        Node discardedSeed = new(TestItem.PublicKeyE, "192.0.2.2", 30303);
        Node insertableSeed = new(TestItem.PublicKeyF, "203.0.113.2", 30303);
        PublicKey selfId = root.Resolve<IEnode>().PublicKey;
        void ClearTable()
        {
            while (true)
            {
                Node[] others = [.. app.Table.IterateNodes().Where(node => node.Id != selfId)];
                if (others.Length == 0) return;
                foreach (Node node in others)
                {
                    app.Table.Remove(node);
                }
            }
        }

        ScriptedNodeSource source = new(
            (activeSeed, null),
            (parkedSeedA, null),
            (parkedSeedB, null),
            (discardedSeed, null),
            (insertableSeed, ClearTable));
        NodeSourceToDiscV4Feeder feeder = new(
            source,
            app,
            new ProcessExitSource(token),
            listenerState,
            LimboLogs.Instance,
            maxNodes: 2);

        await feeder.Run().WaitAsync(token);

        PublicKey[] activeIds = [.. app.Table.IterateNodes().Select(static node => node.Id)];
        Assert.That(activeIds, Does.Contain(insertableSeed.Id));
    }

    private static IContainer CreateDiscoveryRoot(NetworkConfig networkConfig, DiscoveryConfig discoveryConfig)
    {
        IForkInfo forkInfo = Substitute.For<IForkInfo>();
        forkInfo.IsForkIdCompatible(Arg.Any<ForkId>()).Returns(true);

        ContainerBuilder builder = new();
        builder.AddModule(new TestNethermindModule(networkConfig, discoveryConfig));
        builder.RegisterInstance(forkInfo).As<IForkInfo>();
        IContainer root = builder.Build();

        NetworkListenerState listenerState = root.Resolve<NetworkListenerState>();
        listenerState.SetDiscoveryAddress(IPAddress.Loopback);
        listenerState.SetRlpxAddress(IPAddress.Loopback);
        return root;
    }

    private static TestDiscoveryApp CreateDiscoveryApp(
        IContainer root,
        NetworkConfig networkConfig,
        DiscoveryConfig discoveryConfig)
        => new(
            root,
            root.Resolve<IEnode>(),
            networkConfig,
            discoveryConfig,
            root.Resolve<IIPResolver>(),
            root.Resolve<IProcessExitSource>(),
            LimboLogs.Instance,
            root.Resolve<NetworkListenerState>());

    private sealed class ScriptedNodeSource(params (Node Node, Action? Before)[] steps) : INodeSource
    {
        public async IAsyncEnumerable<Node> DiscoverNodes([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach ((Node node, Action? before) in steps)
            {
                before?.Invoke();
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                yield return node;
            }
        }

        public event EventHandler<NodeEventArgs>? NodeRemoved
        {
            add { }
            remove { }
        }
    }

    private sealed class TestDiscoveryApp(
        ILifetimeScope rootScope,
        IEnode enode,
        INetworkConfig networkConfig,
        IDiscoveryConfig discoveryConfig,
        IIPResolver ipResolver,
        IProcessExitSource processExitSource,
        ILogManager logManager,
        NetworkListenerState listenerState)
        : DiscoveryApp(rootScope, enode, networkConfig, discoveryConfig, ipResolver, processExitSource, logManager, listenerState)
    {
        public IKademlia<PublicKey, Node> Table => Kademlia;
    }

    private static NodeRecord CreateAsymmetricDualStackRecord() =>
        TestEnrBuilder.BuildSigned(
            TestItem.PrivateKeyA,
            IPAddress.Parse("192.0.2.1"),
            tcpPort: 30303,
            udpPort: null,
            configureExtras: record =>
            {
                record.SetEntry(new Ip6Entry(IPAddress.Parse("2001:db8::1")));
                record.SetEntry(new Udp6Entry(30304));
            });
}
