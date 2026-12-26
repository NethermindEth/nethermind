// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test;

[TestFixture(DiscoveryVersion.V4)]
[TestFixture(DiscoveryVersion.V5)]
public class E2EDiscoveryTests(DiscoveryVersion discoveryVersion)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PeerDiscoveryTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PeerDiscoveryPollInterval = TimeSpan.FromMilliseconds(100);

    private IContainer CreateNode(PrivateKey nodeKey, IEnode? bootEnode = null, bool bootnodeTcpPortZero = false)
    {
        ConfigProvider configProvider = new();
        ChainSpecFileLoader loader = new(new EthereumJsonSerializer(), LimboLogs.Instance);
        ChainSpec spec = loader.LoadEmbeddedOrFromFile("chainspec/foundation.json");
        spec.Bootnodes = [];

        if (bootEnode is not null)
        {
            spec.Bootnodes = bootnodeTcpPortZero
                ? [new(new Enode(bootEnode.PublicKey, bootEnode.HostIp, port: 0, discoveryPort: bootEnode.Port))]
                : [new(bootEnode.PublicKey, bootEnode.HostIp.ToString(), bootEnode.Port)];
        }

        INetworkConfig networkConfig = configProvider.GetConfig<INetworkConfig>();
        int port = AssignDiscoveryPort();
        networkConfig.LocalIp = networkConfig.ExternalIp = $"192.168.2.{AssignIp()}";
        networkConfig.DiscoveryPort = port;
        networkConfig.P2PPort = port;
        // The synthetic addresses can't be bound, and the in-memory channel replaces only the DotNetty transport.
        networkConfig.RlpxTransport = RlpxTransport.DotNetty;
        IDiscoveryConfig discoveryConfig = configProvider.GetConfig<IDiscoveryConfig>();
        discoveryConfig.DiscoveryVersion = discoveryVersion;
        discoveryConfig.UseDefaultDiscv5Bootnodes = false;
        // The default 30 s bootstrap cadence leaves a node whose first bootnode exchange was lost isolated for most of the discovery window.
        ((DiscoveryConfig)discoveryConfig).DiscoveryInterval = 2000;

        IForkInfo forkInfo = Substitute.For<IForkInfo>();
        forkInfo.GetForkId(Arg.Any<ulong>(), Arg.Any<ulong>()).Returns(new ForkId(0, 0));
        forkInfo.IsForkIdCompatible(new ForkId(0, 0)).Returns(true);

        ContainerBuilder builder = new();
        builder
            .AddModule(new PseudoNethermindModule(spec, configProvider, new TestLogManager()))
            .AddModule(new TestEnvironmentModule(nodeKey, $"{nameof(E2EDiscoveryTests)}-{discoveryVersion}"));
        builder.RegisterInstance(Substitute.For<IPeerManager>()).As<IPeerManager>();
        builder.RegisterInstance(forkInfo).As<IForkInfo>();
        return builder.Build();
    }

    int _discoveryPort = 0;
    private int AssignDiscoveryPort() => Interlocked.Increment(ref _discoveryPort);
    int _ip = 1;
    private int AssignIp() => Interlocked.Increment(ref _ip);

    [Test]
    [Category("Flaky"), Retry(3)]
    [Parallelizable(ParallelScope.None)]
    public async Task TestDiscovery([Values] bool bootnodeTcpPortZero)
    {
        using CancellationTokenSource cancellationTokenSource = new CancellationTokenSource().ThatCancelAfter(TestTimeout);

        await using IContainer boot = CreateNode(TestItem.PrivateKeys[0]);
        IEnode bootEnode = boot.Resolve<IEnode>();
        await using IContainer node1 = CreateNode(TestItem.PrivateKeys[1], bootEnode, bootnodeTcpPortZero);
        await using IContainer node2 = CreateNode(TestItem.PrivateKeys[2], bootEnode, bootnodeTcpPortZero);
        await using IContainer node3 = CreateNode(TestItem.PrivateKeys[3], bootEnode, bootnodeTcpPortZero);
        await using IContainer node4 = CreateNode(TestItem.PrivateKeys[4], bootEnode, bootnodeTcpPortZero);

        IContainer[] nodes = [boot, node1, node2, node3, node4];

        HashSet<PublicKey> nodeKeys = GetNodeKeys(nodes);

        ConcurrentDictionary<PublicKey, byte>[] discoveredPeers = new ConcurrentDictionary<PublicKey, byte>[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            discoveredPeers[i] = TrackDiscoveredPeers(nodes[i].Resolve<IPeerPool>());
        }

        foreach (IContainer node in nodes)
        {
            await node.Resolve<PseudoNethermindRunner>().StartDiscovery(cancellationTokenSource.Token);
        }

        Task[] waitTasks = new Task[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            waitTasks[i] = AssertDiscoveredExpectedNodes(nodes[i], discoveredPeers[i], nodeKeys, cancellationTokenSource.Token);
        }

        await Task.WhenAll(waitTasks);
    }

    private static HashSet<PublicKey> GetNodeKeys(IContainer[] nodes)
    {
        HashSet<PublicKey> nodeKeys = [];
        for (int i = 0; i < nodes.Length; i++)
        {
            nodeKeys.Add(nodes[i].Resolve<IEnode>().PublicKey);
        }

        return nodeKeys;
    }

    /// <remarks>
    /// Records every peer the pool admits rather than reading its current contents: without a session, a peer
    /// is dropped from the pool whenever discovery evicts it after a missed ping, and discv4 does not
    /// republish a recently published node, so a slow runner can permanently lose an already discovered peer.
    /// </remarks>
    private static ConcurrentDictionary<PublicKey, byte> TrackDiscoveredPeers(IPeerPool pool)
    {
        ConcurrentDictionary<PublicKey, byte> discovered = new();
        pool.PeerAdded += (_, e) => discovered.TryAdd(e.Peer!.Node.Id, 0);
        return discovered;
    }

    private static async Task AssertDiscoveredExpectedNodes(IContainer node, ConcurrentDictionary<PublicKey, byte> discovered, HashSet<PublicKey> nodeKeys, CancellationToken cancellationToken)
    {
        PublicKey localKey = node.Resolve<IEnode>().PublicKey;
        HashSet<PublicKey> expectedKeys = [.. nodeKeys];
        expectedKeys.Remove(localKey);

        using CancellationTokenSource timeoutCts = new(PeerDiscoveryTimeout);
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        CancellationToken linkedToken = linkedCts.Token;

        while (!linkedToken.IsCancellationRequested)
        {
            if (expectedKeys.SetEquals(GetDiscoveredKeys(discovered)))
            {
                return;
            }

            try
            {
                await Task.Delay(PeerDiscoveryPollInterval, linkedToken);
            }
            catch (OperationCanceledException) when (linkedToken.IsCancellationRequested)
            {
                break;
            }
        }

        Assert.That(GetDiscoveredKeys(discovered), Is.EquivalentTo(expectedKeys), $"Node {localKey} did not discover all peers before {PeerDiscoveryTimeout}.");
    }

    private static HashSet<PublicKey> GetDiscoveredKeys(ConcurrentDictionary<PublicKey, byte> discovered)
    {
        HashSet<PublicKey> peerKeys = [];
        foreach (KeyValuePair<PublicKey, byte> entry in discovered)
        {
            peerKeys.Add(entry.Key);
        }

        return peerKeys;
    }
}
