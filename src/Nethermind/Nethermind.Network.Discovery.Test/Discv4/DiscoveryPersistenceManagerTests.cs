// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Logging;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv4.Kademlia;
using Discv5Kademlia = Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv4
{
    [Parallelizable(ParallelScope.Self)]
    public class DiscoveryPersistenceManagerTests
    {
        private static readonly NetworkNode NodeA = new(TestItem.PublicKeyA, "192.168.1.1", 30303, 0);
        private static readonly NetworkNode NodeB = new(TestItem.PublicKeyB, "192.168.1.2", 30303, 0);

        private MemDb _discoveryDb = null!;
        private INetworkStorage _networkStorage = null!;
        private INodeStatsManager _nodeStatsManager = null!;
        private IKademliaAdapter _discv4Adapter = null!;
        private IDiscoveryConfig _discoveryConfig = null!;
        private ILogManager _logManager = null!;
        private IKademlia<PublicKey, Node> _kademlia = null!;
        private DiscoveryPersistenceManager _persistenceManager = null!;

        [SetUp]
        public void Setup()
        {
            _discoveryDb = new MemDb();
            _networkStorage = new NetworkStorage(_discoveryDb, LimboLogs.Instance);
            _nodeStatsManager = Substitute.For<INodeStatsManager>();
            _discv4Adapter = Substitute.For<IKademliaAdapter>();
            _discoveryConfig = new DiscoveryConfig()
            {
                DiscoveryPersistenceInterval = 100,
            };
            _logManager = LimboLogs.Instance;
            _kademlia = Substitute.For<IKademlia<PublicKey, Node>>();

            _persistenceManager = CreateManager(_networkStorage);
        }

        [TearDown]
        public async Task Teardown()
        {
            await _discv4Adapter.DisposeAsync();
            _discoveryDb.Dispose();
        }

        private DiscoveryPersistenceManager CreateManager(
            INetworkStorage storage,
            IDiscoveryEndpointSelector? selector = null,
            IPAddress? localIp = null) => new(
            storage,
            _nodeStatsManager,
            _discv4Adapter,
            _kademlia,
            _discoveryConfig,
            selector ?? new Discv4DiscoveryEndpointSelector(
                new NetworkListenerState(IPAddress.IPv6Any, localIp ?? IPAddress.IPv6Any, LimboLogs.Instance)),
            _logManager);

        private static Discv5Kademlia.Discv5DiscoveryEndpointSelector CreateV5Selector(IPAddress localIp, bool allowNonRoutable = false) =>
            new(new NetworkListenerState(IPAddress.IPv6Any, localIp, LimboLogs.Instance), allowNonRoutable);

        private static Task PingReceived(IKademliaAdapter adapter, NetworkNode node, int times = 1) =>
            adapter.Received(times).Ping(
                Arg.Is<Node>(n => n.Id.Equals(node.NodeId)),
                Arg.Any<CancellationToken>());

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Ping_Each_Valid_Node(CancellationToken cancellationToken)
        {
            NetworkNode[] nodes = [NodeA, NodeB];
            _networkStorage.UpdateNodes(nodes);

            await _persistenceManager.LoadPersistedNodes(cancellationToken);

            await _discv4Adapter.Received(nodes.Length).Ping(
                Arg.Is<Node>(n => nodes.Any(nn => nn.NodeId.Equals(n.Id) && nn.Host == n.Host && nn.Port == n.Port)),
                Arg.Any<CancellationToken>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Skip_Nodes_That_Fail_Node_Construction(CancellationToken cancellationToken)
        {
            INetworkStorage storageMock = Substitute.For<INetworkStorage>();
            NetworkNode badNode = new(TestItem.PublicKeyB, "192.168.1.2", -1, 0);
            storageMock.GetPersistedNodes().Returns([badNode, NodeA]);

            await CreateManager(storageMock).LoadPersistedNodes(cancellationToken);

            await PingReceived(_discv4Adapter, NodeA);
            await _discv4Adapter.DidNotReceive().Ping(
                Arg.Is<Node>(n => n.Id.Equals(badNode.NodeId)),
                Arg.Any<CancellationToken>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Handle_Ping_Exceptions(CancellationToken cancellationToken)
        {
            _networkStorage.UpdateNodes([NodeA, NodeB]);

            _discv4Adapter.Ping(Arg.Is<Node>(n => n.Id.Equals(NodeA.NodeId)), Arg.Any<CancellationToken>())
                .Returns(true);
            _discv4Adapter.Ping(Arg.Is<Node>(n => n.Id.Equals(NodeB.NodeId)), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<bool>(new Exception("Test exception")));

            await _persistenceManager.LoadPersistedNodes(cancellationToken);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Propagate_Cancellation(CancellationToken cancellationToken)
        {
            // A non-cancellation exception is swallowed (above), but a cancelled ping is lifecycle
            // shutdown and must stop the load promptly rather than be swallowed.
            _networkStorage.UpdateNodes([NodeA]);
            _discv4Adapter.Ping(Arg.Is<Node>(n => n.Id.Equals(NodeA.NodeId)), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<bool>(new OperationCanceledException()));

            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await _persistenceManager.LoadPersistedNodes(cancellationToken));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Restore_Reputation(CancellationToken cancellationToken)
        {
            const int reputation = 123;
            NetworkNode networkNode = new(TestItem.PublicKeyA, "192.168.1.1", 30303, reputation);
            INodeStats nodeStats = Substitute.For<INodeStats>();

            _networkStorage.UpdateNodes([networkNode]);
            _nodeStatsManager.GetOrAdd(Arg.Any<Node>()).Returns(nodeStats);

            await _persistenceManager.LoadPersistedNodes(cancellationToken);

            _nodeStatsManager.Received(1).GetOrAdd(Arg.Is<Node>(n =>
                n.Id.Equals(networkNode.NodeId) &&
                n.Host == networkNode.Host &&
                n.Port == networkNode.Port));
            nodeStats.Received(1).CurrentPersistedNodeReputation = reputation;
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Preserve_Tcp_And_Discovery_Ports(CancellationToken cancellationToken)
        {
            NetworkNode networkNode = new(new Enode(TestItem.PublicKeyA, IPAddress.Parse("192.168.1.1"), 30303, 30304));
            _networkStorage.UpdateNodes([networkNode]);

            await _persistenceManager.LoadPersistedNodes(cancellationToken);

            await _discv4Adapter.Received(1).Ping(
                Arg.Is<Node>(n =>
                    n.Id.Equals(networkNode.NodeId) &&
                    n.Host == networkNode.Host &&
                    n.Port == 30303 &&
                    n.DiscoveryPort == 30304),
                Arg.Any<CancellationToken>());
        }

        [Test]
        [CancelAfter(10000)]
        public async Task AddPersistedNodes_Should_Use_Protocol_Node_Factory(CancellationToken cancellationToken)
        {
            NetworkNode persistedNode = new(new Enode(TestItem.PublicKeyA, IPAddress.Parse("192.168.1.1"), 30303, 30304));
            Node restoredNode = new(TestItem.PublicKeyA, IPAddress.Parse("2001:db8::1").ToString(), 30305, 30306);
            _networkStorage.UpdateNodes([persistedNode]);

            await _persistenceManager.LoadPersistedNodes(
                cancellationToken,
                node => node.NodeId.Equals(persistedNode.NodeId) ? restoredNode : null);

            await _discv4Adapter.Received(1).Ping(restoredNode, Arg.Any<CancellationToken>());
        }

        [Test]
        public async Task RunDiscoveryPersistenceCommit_Should_Update_Nodes_In_Storage()
        {
            Node[] nodes =
            [
                new Node(TestItem.PublicKeyA, "192.168.1.1", 30303),
                new Node(TestItem.PublicKeyB, "192.168.1.2", 30303)
            ];

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

            _kademlia.IterateNodes().Returns(nodes);

            _ = _persistenceManager.RunDiscoveryPersistenceCommit(cts.Token);

            while (_discoveryDb.Count < nodes.Length)
            {
                cts.Token.ThrowIfCancellationRequested();
                await Task.Delay(10, cts.Token);
            }

            await cts.CancelAsync();

            Assert.That(_discoveryDb.Count, Is.EqualTo(nodes.Length));
        }

        [TestCase(30303, 30304)]
        [TestCase(0, 30304)]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Should_Preserve_Tcp_And_Discovery_Ports(
            int tcpPort,
            int discoveryPort,
            CancellationToken cancellationToken)
        {
            Node node = tcpPort == 0
                ? Node.FromDiscoveryEndpoint(TestItem.PublicKeyA, new IPEndPoint(IPAddress.Parse("192.168.1.1"), discoveryPort))
                : new Node(TestItem.PublicKeyA, "192.168.1.1", tcpPort, discoveryPort);
            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(persistedNodes[0].Port, Is.EqualTo(tcpPort));
                Assert.That(persistedNodes[0].DiscoveryPort, Is.EqualTo(discoveryPort));
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Should_Preserve_Enr_In_Common_Storage(CancellationToken cancellationToken)
        {
            NodeRecord enr = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyA, IPAddress.Parse("8.8.8.8"), tcpPort: 30303, udpPort: 30304);
            Node node = new(TestItem.PrivateKeyA.PublicKey, "8.8.8.8", 30304)
            {
                Enr = enr
            };

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            NetworkNode persistedNode = persistedNodes[0];
            NodeRecord persistedEnr = persistedNode.Enr
                ?? throw new AssertionException("Expected the persisted entry to keep its record.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(persistedNode.IsEnr, Is.True);
                Assert.That(persistedEnr.ToString(), Is.EqualTo(enr.ToString()));
                Assert.That(persistedNode.NodeId, Is.EqualTo(TestItem.PrivateKeyA.PublicKey));
                Assert.That(persistedNode.Host, Is.EqualTo("8.8.8.8"));
                Assert.That(persistedNode.Port, Is.EqualTo(30303));
                Assert.That(persistedNode.DiscoveryPort, Is.EqualTo(30304));
            }
        }

        [TestCase("9.9.9.9", 30305, false)]
        [TestCase("192.168.1.1", 30304, true)]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Should_Persist_Enr_Only_When_It_Advertises_The_Admitted_Endpoint(
            string recordIp,
            int recordDiscoveryPort,
            bool expectEnrForm,
            CancellationToken cancellationToken)
        {
            // A cross-version ENR merge can leave a node's shared ENR state advertising an endpoint the table
            // refused; persistence must restore the endpoint the table admitted, not the one the record advertises.
            Node node = new(TestItem.PrivateKeyA.PublicKey, "192.168.1.1", 30303, 30304);
            NodeRecord record = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA, IPAddress.Parse(recordIp), udpPort: recordDiscoveryPort);
            node.SetVerifiedEnr(record);

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            NetworkNode persistedNode = persistedNodes[0];
            if (expectEnrForm)
            {
                AssertPersistedEnrForm(persistedNode, record);
            }
            else
            {
                AssertPersistedEnodeForm(persistedNode, "192.168.1.1", 30303, 30304);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Should_Persist_Admitted_Endpoint_When_Enr_Has_No_Discovery_Endpoint(
            CancellationToken cancellationToken)
        {
            Node node = new(TestItem.PrivateKeyA.PublicKey, "192.168.1.1", 30303, 30304);
            node.SetVerifiedEnr(TestEnrBuilder.BuildSignedWithoutEndpoint(TestItem.PrivateKeyA));

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            AssertPersistedEnodeForm(persistedNodes[0], "192.168.1.1", 30303, 30304);
        }

        private static NodeRecord BuildDualStackRecord(IPAddress ipv6, int udp6Port, IPAddress ipv4, int udp4Port) =>
            TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA,
                ipv6,
                tcpPort: 30303,
                udpPort: udp6Port,
                useUdp6: true,
                configureExtras: (NodeRecord record) =>
                {
                    record.SetEntry(new IpEntry(ipv4));
                    record.SetEntry(new UdpEntry(udp4Port));
                });

        [TestCase("2001:db8::1", 30304, false, TestName = "RestoreSelectsIpv4First_SeatedAtIpv6_PersistsEnodeForm")]
        [TestCase("192.168.1.1", 30305, true, TestName = "RestoreSelectsIpv4First_SeatedAtIpv4_PersistsEnrForm")]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_MirrorsRestoreFamilyOrder_WhenRecordAdvertisesBothFamilies(
            string seatedHost,
            int seatedDiscoveryPort,
            bool expectEnrForm,
            CancellationToken cancellationToken)
        {
            // A dual-stack listener restores the first extractable family (IPv4 before IPv6), so the
            // guard must persist the ENR form only when that first choice is the seated endpoint.
            Node node = new(TestItem.PrivateKeyA.PublicKey, seatedHost, 30303, seatedDiscoveryPort);
            NodeRecord record = BuildDualStackRecord(
                IPAddress.Parse("2001:db8::1"), 30304, IPAddress.Parse("192.168.1.1"), 30305);
            node.SetVerifiedEnr(record);

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken, IPAddress.IPv6Any);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            NetworkNode persistedNode = persistedNodes[0];
            if (expectEnrForm)
            {
                AssertPersistedEnrForm(persistedNode, record);
            }
            else
            {
                AssertPersistedEnodeForm(persistedNode, seatedHost, 30303, seatedDiscoveryPort);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_ScopedLinkLocalSeatedEndpoint_KeepsEnrForm(
            [Values] bool useV5Selector,
            CancellationToken cancellationToken)
        {
            // The socket carries an IPv6 scope for a link-local source while a record never does.
            // The selectors compare address bytes plus port so the scoped seated endpoint still matches
            // the scope-less advertised endpoint instead of degrading to the enode form.
            IPAddress scoped = IPAddress.Parse("fe80::2%3");
            IPAddress unscoped = IPAddress.Parse("fe80::2");
            Node node = new(TestItem.PrivateKeyA.PublicKey, new IPEndPoint(scoped, 30303), 30304);
            NodeRecord record = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA, unscoped, tcpPort: 30303, udpPort: 30304);
            node.SetVerifiedEnr(record);

            IDiscoveryEndpointSelector selector = useV5Selector
                ? CreateV5Selector(IPAddress.IPv6Any, allowNonRoutable: true)
                : new Discv4DiscoveryEndpointSelector(
                    new NetworkListenerState(IPAddress.IPv6Any, IPAddress.IPv6Any, LimboLogs.Instance));
            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken, selector: selector);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            AssertPersistedEnrForm(persistedNodes[0], record);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_V5RestoreFiltersNonRoutableIpv4_PersistsEnrForm(
            CancellationToken cancellationToken)
        {
            // Dual-stack peer seated at a routable IPv6 endpoint; the newer signed ENR retains it and
            // adds a non-routable (private) IPv4 endpoint. The discv5 selector filters the private
            // address and chooses IPv6 — the same endpoint its restore would seat — so persistence
            // must keep the ENR form instead of degrading to the enode form.
            Node node = new(TestItem.PrivateKeyA.PublicKey, "2001:4860:4860::8888", 30303, 30304);
            NodeRecord record = BuildDualStackRecord(
                IPAddress.Parse("2001:4860:4860::8888"), 30304, IPAddress.Parse("192.168.1.1"), 30305);
            node.SetVerifiedEnr(record);

            Discv5Kademlia.Discv5DiscoveryEndpointSelector selector = CreateV5Selector(IPAddress.IPv6Any);
            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken, selector: selector);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            NodeRecord persistedEnr = AssertPersistedEnrForm(persistedNodes[0], record);

            // The persisted ENR form round-trips through the real discv5 restore core back to
            // the seated endpoint.
#pragma warning disable NUnit2045 // The restore precondition is asserted before dereferencing its result.
            Assert.That(
                Discv5Kademlia.KademliaAdapter.TryGetAcceptableNode(
                    persistedEnr, allowNonRoutable: false, IPAddress.IPv6Any, out Node? restored),
                Is.True);
#pragma warning restore NUnit2045
            Assert.That(
                (restored ?? throw new AssertionException("Expected the restore core to seat the persisted record.")).DiscoveryAddress,
                Is.EqualTo(node.DiscoveryAddress));
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_V5DualStackRecord_KeepsEnrOnlyWhenItAdvertisesTheSeatedEndpoint(
            [Values] bool advertisesSeatedEndpoint,
            CancellationToken cancellationToken)
        {
            // On a dual-stack listener discv5 can seat a verified IPv6 handshake whose signed record also
            // advertises a routable IPv4 endpoint. Its ENR-only restart store drops enode rows, so a record
            // that still advertises the seated endpoint must keep the ENR form even though restore prefers IPv4.
            const string seatedHost = "2001:4860:4860::8888";
            const int seatedDiscoveryPort = 30304;
            Node node = new(TestItem.PrivateKeyA.PublicKey, seatedHost, 30303, seatedDiscoveryPort);
            NodeRecord record = BuildDualStackRecord(
                IPAddress.Parse(advertisesSeatedEndpoint ? seatedHost : "2606:4700:4700::1111"),
                seatedDiscoveryPort,
                IPAddress.Parse("8.8.8.8"),
                30305);
            node.SetVerifiedEnr(record);

            Discv5Kademlia.Discv5DiscoveryEndpointSelector selector = CreateV5Selector(IPAddress.IPv6Any);
            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken, selector: selector);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            if (advertisesSeatedEndpoint)
            {
                AssertPersistedEnrForm(persistedNodes[0], record);
            }
            else
            {
                AssertPersistedEnodeForm(persistedNodes[0], seatedHost, 30303, seatedDiscoveryPort);
            }
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Discv4RestoreHasNoRoutabilityFilter_PersistsEnodeForm(
            CancellationToken cancellationToken)
        {
            // Control for the same dual-stack record on the discv4 manager: the filterless discv4
            // restore seats the first extractable family (IPv4), which is not the seated IPv6
            // endpoint, so the enode form stays the congruent outcome and the v5 fix must not
            // change the v4 side.
            Node node = new(TestItem.PrivateKeyA.PublicKey, "2001:4860:4860::8888", 30303, 30304);
            NodeRecord record = BuildDualStackRecord(
                IPAddress.Parse("2001:4860:4860::8888"), 30304, IPAddress.Parse("192.168.1.1"), 30305);
            node.SetVerifiedEnr(record);

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken, IPAddress.IPv6Any);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            AssertPersistedEnodeForm(persistedNodes[0], "2001:4860:4860::8888", 30303, 30304);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_PersistsEnrForm_WhenOnlyAdvertisedFamilyMatchesSeatedEndpoint(
            CancellationToken cancellationToken)
        {
            // A v6-only record leaves the restore selector nothing to extract for IPv4, so it falls
            // through to IPv6 and chooses the seated endpoint.
            Node node = new(TestItem.PrivateKeyA.PublicKey, "2001:db8::1", 30303, 30304);
            NodeRecord record = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA, IPAddress.Parse("2001:db8::1"), tcpPort: 30303, udpPort: 30304);
            node.SetVerifiedEnr(record);

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken, IPAddress.IPv6Any);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            AssertPersistedEnrForm(persistedNodes[0], record);
        }

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Should_Persist_Enode_Form_When_Node_Has_No_Discovery_Endpoint(
            CancellationToken cancellationToken)
        {
            // A node built from a TCP-only ENR has no seated discovery endpoint, so its TCP endpoint is only a
            // stand-in; a record advertising that stand-in must not make persistence claim a discovery endpoint
            // was ever admitted.
            NodeRecord tcpOnlyRecord = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA, IPAddress.Parse("192.168.1.1"), tcpPort: 30303, udpPort: null);
            Node node = new(new NetworkNode(tcpOnlyRecord.ToString()));
            node.SetVerifiedEnr(TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA, IPAddress.Parse("192.168.1.1"), udpPort: 30303, enrSequence: 2));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Enr, Is.Not.Null);
                Assert.That(node.HasDiscoveryEndpoint, Is.False);
            }

            NetworkNode[] persistedNodes = await RunSinglePersistenceCommit(node, cancellationToken);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            AssertPersistedEnodeForm(persistedNodes[0], "192.168.1.1", 30303, 30303);
        }

        private static NodeRecord AssertPersistedEnrForm(NetworkNode persistedNode, NodeRecord expectedRecord)
        {
            NodeRecord persistedEnr = persistedNode.Enr
                ?? throw new AssertionException("Expected the persisted entry to keep its record.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(persistedNode.IsEnr, Is.True);
                Assert.That(persistedNode.NodeId, Is.EqualTo(TestItem.PublicKeyA));
                Assert.That(persistedEnr.ToString(), Is.EqualTo(expectedRecord.ToString()));
            }

            return persistedEnr;
        }

        private static void AssertPersistedEnodeForm(PublicKey expectedId, NetworkNode persistedNode, string host, int port, int discoveryPort)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(persistedNode.IsEnr, Is.False);
                Assert.That(persistedNode.NodeId, Is.EqualTo(expectedId));
                Assert.That(persistedNode.Host, Is.EqualTo(host));
                Assert.That(persistedNode.Port, Is.EqualTo(port));
                Assert.That(persistedNode.DiscoveryPort, Is.EqualTo(discoveryPort));
            }
        }

        private static void AssertPersistedEnodeForm(NetworkNode persistedNode, string host, int port, int discoveryPort) =>
            AssertPersistedEnodeForm(TestItem.PublicKeyA, persistedNode, host, port, discoveryPort);

        [Test]
        [CancelAfter(10000)]
        public async Task RunDiscoveryPersistenceCommit_Should_Contain_CorruptRecord_Without_Aborting_Batch(
            CancellationToken cancellationToken)
        {
            // Every production writer of node.Enr validates the identity key before storing, so a non-curve
            // secp256k1 entry is unreachable in production. The endpoint-only guard matches the endpoint without
            // decompressing the key, but NetworkNode construction still decompress-gates it, so the corrupt row
            // is skipped with a log while per-node containment lets the batch commit the healthy row instead of
            // aborting the whole tick.
            Node corruptNode = new(TestItem.PrivateKeyA.PublicKey, "192.168.1.1", 30303, 30304);
            NodeRecord corruptRecord = BuildCorruptKeyRecord();
            corruptNode.SetVerifiedEnr(corruptRecord);
            Node healthyNode = new(TestItem.PublicKeyB, "192.168.1.2", 30303);

            NetworkNode[] persistedNodes = await RunPersistenceCommit(
                [corruptNode, healthyNode], cancellationToken);

            Assert.That(persistedNodes, Has.Length.EqualTo(1));
            AssertPersistedEnodeForm(TestItem.PublicKeyB, persistedNodes[0], "192.168.1.2", 30303, 30303);

            // Key validation stays in the Node-building path used by the restore, and the string round-trip
            // gates before that: the signature binds the replaced key, so re-parsing rejects the record.
            Assert.Throws<CryptographicException>(
                () => Node.TryFromDiscoveryEnr(corruptRecord, AddressFamily.InterNetwork, out _));
            Assert.Throws<RlpReaderException>(() => _ = new NetworkNode(corruptRecord.ToString()));
        }

        private static NodeRecord BuildCorruptKeyRecord()
        {
            byte[] garbageKey = new byte[CompressedPublicKey.LengthInBytes];
            garbageKey[0] = 0x05;
            garbageKey[32] = 0xff;
            NodeRecord record = TestEnrBuilder.BuildSigned(
                TestItem.PrivateKeyA, IPAddress.Parse("192.168.1.1"), udpPort: 30304);
            record.SetEntry(new SecP256k1Entry(new CompressedPublicKey(garbageKey)));
            new NodeRecordSigner(new EthereumEcdsa(0), TestItem.PrivateKeyA).Sign(record);
            return record;
        }

        private async Task<NetworkNode[]> RunSinglePersistenceCommit(
            Node node,
            CancellationToken cancellationToken,
            IPAddress? localIp = null,
            IDiscoveryEndpointSelector? selector = null) =>
            await RunPersistenceCommit([node], cancellationToken, localIp, selector);

        private async Task<NetworkNode[]> RunPersistenceCommit(
            Node[] nodes,
            CancellationToken cancellationToken,
            IPAddress? localIp = null,
            IDiscoveryEndpointSelector? selector = null)
        {
            TaskCompletionSource commitSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            INetworkStorage storage = new SignallingNetworkStorage(_networkStorage, commitSource);
            using CancellationTokenSource cts = new();
            DiscoveryPersistenceManager persistenceManager = CreateManager(storage, selector, localIp);

            _kademlia.IterateNodes().Returns(nodes);

            Task persistenceTask = persistenceManager.RunDiscoveryPersistenceCommit(cts.Token);
            await commitSource.Task.WaitAsync(cancellationToken);
            await StopPersistenceCommit(persistenceTask, cts);

            NetworkStorage reloadedStorage = new(_discoveryDb, LimboLogs.Instance);
            return reloadedStorage.GetPersistedNodes();
        }

        private static async Task StopPersistenceCommit(Task persistenceTask, CancellationTokenSource cts)
        {
            await cts.CancelAsync();
            try
            {
                await persistenceTask;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
        }

        private sealed class SignallingNetworkStorage(INetworkStorage storage, TaskCompletionSource commitSource) : INetworkStorage
        {
            public NetworkNode[] GetPersistedNodes() => storage.GetPersistedNodes();

            public int PersistedNodesCount => storage.PersistedNodesCount;

            public void UpdateNode(NetworkNode node) => storage.UpdateNode(node);

            public void UpdateNodes(IEnumerable<NetworkNode> nodes) => storage.UpdateNodes(nodes);

            public void RemoveNode(PublicKey nodeId) => storage.RemoveNode(nodeId);

            public void StartBatch() => storage.StartBatch();

            public void Commit()
            {
                storage.Commit();
                commitSource.TrySetResult();
            }

            public bool AnyPendingChange() => storage.AnyPendingChange();
        }
    }
}
