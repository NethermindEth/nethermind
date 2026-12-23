// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Stats.Model;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Kademlia;

public class KademliaTests
{
    private readonly IKademliaMessageSender<ValueHash256, ValueHash256> _kademliaMessageSender = Substitute.For<IKademliaMessageSender<ValueHash256, ValueHash256>>();

    private IContainer CreateKadContainer(KademliaConfig<ValueHash256> config) =>
        new ContainerBuilder()
            .AddModule(new KademliaModule<ValueHash256, ValueHash256, ValueHash256>())
            .AddSingleton<ITimestamper>(new ManualTimestamper(new System.DateTime(2025, 5, 13, 21, 0, 0, System.DateTimeKind.Utc)))
            .AddSingleton<IKademliaDistance<ValueHash256>>(ValueHash256KademliaDistance.Instance)
            .AddSingleton<IKeyOperator<ValueHash256, ValueHash256, ValueHash256>>(new ValueHashKeyOperator<ValueHash256>(static node => node))
            .AddSingleton(config)
            .AddSingleton(_kademliaMessageSender)
            .AddSingleton<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>()
            .Build();

    [Test]
    public void TestNewNodeAdded()
    {
        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            KSize = 5,
            Beta = 0,
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        int nodeAddedTriggered = 0;
        kad.OnNodeAdded += (sender, hash256) => nodeAddedTriggered++;

        ValueHash256 testHash = new("0x1111111111111111111111111111111111111111111111111111111111111111");
        kad.AddOrRefresh(testHash);
        kad.AddOrRefresh(testHash);
        kad.AddOrRefresh(testHash);

        Assert.That(nodeAddedTriggered, Is.EqualTo(1));
    }

    [Test]
    public void TestNodeRemoved()
    {
        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            KSize = 5,
            Beta = 0,
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        int nodeRemovedTriggered = 0;
        ValueHash256 testHash = new("0x1111111111111111111111111111111111111111111111111111111111111111");
        kad.AddOrRefresh(testHash);
        kad.OnNodeRemoved += (sender, hash256) =>
        {
            nodeRemovedTriggered++;
            Assert.That(hash256, Is.EqualTo(testHash));
        };

        kad.Remove(testHash);

        Assert.That(nodeRemovedTriggered, Is.EqualTo(1));
    }

    [Test]
    public void AddOrRefresh_MovesAnEntryToAConfirmedEndpointWithoutAnEndpointCheck()
    {
        IKademliaMessageSender<PublicKey, Node> sender = Substitute.For<IKademliaMessageSender<PublicKey, Node>>();
        using IContainer container = new ContainerBuilder()
            .AddModule(new KademliaModule<PublicKey, Node, ValueHash256>())
            .AddSingleton<ITimestamper>(new ManualTimestamper(new System.DateTime(2025, 5, 13, 21, 0, 0, System.DateTimeKind.Utc)))
            .AddSingleton<IKademliaDistance<ValueHash256>>(ValueHash256KademliaDistance.Instance)
            .AddSingleton<IKeyOperator<PublicKey, Node, ValueHash256>>(new PublicKeyKeyOperator())
            .AddSingleton(new KademliaConfig<Node>
            {
                CurrentNodeId = new Node(TestItem.PublicKeyA, "192.168.1.1", 30303),
                KSize = 5,
                Beta = 0,
                AreSameEndpoint = static (first, second) => first.DiscoveryAddress.Equals(second.DiscoveryAddress),
                MergeOnRefresh = static (incoming, _) => incoming,
            })
            .AddSingleton(sender)
            .AddSingleton<Nethermind.Kademlia.Kademlia<PublicKey, Node, ValueHash256>>()
            .Build();
        Nethermind.Kademlia.Kademlia<PublicKey, Node, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<PublicKey, Node, ValueHash256>>();
        Node confirmed = new(TestItem.PublicKeyB, "192.168.1.7", 30303);

        kad.AddOrRefresh(new Node(TestItem.PublicKeyB, "192.168.1.2", 30303));
        kad.AddOrRefresh(confirmed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(kad.IterateNodes().Single(node => node.Id.Equals(TestItem.PublicKeyB)).DiscoveryAddress, Is.EqualTo(confirmed.DiscoveryAddress));
            Assert.That(sender.ReceivedCalls(), Is.Empty);
        }
    }

    /// <summary>Guards the wiring both discv4 and discv5 rely on, as they share this module.</summary>
    [Test]
    public void ShouldResolveRandomWalkDiscovery()
    {
        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>());

        Assert.That(
            container.Resolve<IKademliaDiscovery<ValueHash256, ValueHash256>>(),
            Is.InstanceOf<RandomWalkKademliaDiscovery<ValueHash256, ValueHash256, ValueHash256>>());
    }

    [Test]
    public void ShouldSeedBootnodes()
    {
        ValueHash256 bootNode = ValueKeccak.Compute("bootnode");
        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            KSize = 5,
            Beta = 0,
            BootNodes = [bootNode],
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        Assert.That(kad.IterateNodes(), Does.Contain(bootNode));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TestTooManyNode(CancellationToken token)
    {
        TaskCompletionSource<bool> pingSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource pingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource nodeRemoved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _kademliaMessageSender
            .Ping(Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                pingStarted.TrySetResult();
                return await pingSource.Task.WaitAsync(call.Arg<CancellationToken>());
            });

        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            KSize = 5,
            Beta = 0,
            RefreshPingDelay = TimeSpan.Zero,
            NodeRequestFailureThreshold = 1,
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        ValueHash256[] testHashes = Enumerable.Range(0, 10).Select((k) => RandomValueHashAtDistance(ValueKeccak.Zero, 250)).ToArray();
        kad.OnNodeRemoved += (_, node) =>
        {
            if (node.Equals(testHashes[0]))
            {
                nodeRemoved.TrySetResult();
            }
        };

        foreach (ValueHash256 valueHash256 in testHashes[..10])
        {
            kad.AddOrRefresh(valueHash256);
        }

        Assert.That(kad.GetAllAtDistance(250).ToHashSet(), Is.EquivalentTo(testHashes[..5].ToHashSet()));

        await pingStarted.Task.WaitAsync(token);
        pingSource.SetResult(false);
        await nodeRemoved.Task.WaitAsync(token);

        HashSet<ValueHash256> afterCancelled = (testHashes[1..5].Concat([testHashes[9]])).ToHashSet();
        Assert.That(kad.GetAllAtDistance(250).ToHashSet(), Is.EquivalentTo(afterCancelled));
    }

    [Test]
    public void TestGetKNeighbours()
    {
        TaskCompletionSource<bool> pingSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _kademliaMessageSender
            .Ping(Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>())
            .Returns(pingSource.Task);

        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            CurrentNodeId = ValueKeccak.Compute("something"),
            KSize = 5,
            Beta = 0,
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        try
        {
            ValueHash256[] testHashes = Enumerable.Range(0, 7).Select((k) => ValueKeccak.Compute(k.ToString())).ToArray();
            foreach (ValueHash256 valueHash256 in testHashes)
            {
                kad.AddOrRefresh(valueHash256);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(kad.GetKNeighbour(ValueKeccak.Zero), Has.Length.EqualTo(5));
                Assert.That(kad.GetKNeighbour(kad.CurrentNode), Does.Contain(kad.CurrentNode));
            }
            foreach (ValueHash256 testHash in testHashes)
            {
                // It must return K items exactly, taking from other bucket if necessary.
                Assert.That(kad.GetKNeighbour(testHash), Has.Length.EqualTo(5));

                // It must find the closest one at least.
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(kad.GetKNeighbour(testHash), Does.Contain(testHash));

                    // It must exclude a node when hash is specified
                    Assert.That(kad.GetKNeighbour(testHash, testHash), Has.Length.EqualTo(5));
                    Assert.That(kad.GetKNeighbour(testHash, excludeSelf: true), Does.Not.Contain(kad.CurrentNode));
                }
            }
        }
        finally
        {
            pingSource.TrySetCanceled();
        }
    }

    [Test]
    [CancelAfter(10000)]
    public void TestTooManyNodeWithAcceleratedLookup()
    {
        _kademliaMessageSender
            .Ping(Arg.Any<ValueHash256>(), Arg.Any<CancellationToken>())
            .Returns(true);

        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            KSize = 5,
            Beta = 1,
            RefreshPingDelay = TimeSpan.Zero,
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        ValueHash256[] testHashes = new IEnumerable<ValueHash256>[]
        {
            Enumerable.Range(0, 5).Select((k) =>
                RandomValueHashAtDistance(new("0x0000000000000000000000000000000000000000000000000000000000000000"), 248)
            ),
            Enumerable.Range(0, 5).Select((k) =>
                RandomValueHashAtDistance(new("0x0100000000000000000000000000000000000000000000000000000000000000"), 248)
            ),
            Enumerable.Range(0, 5).Select((k) =>
                RandomValueHashAtDistance(new("0x0200000000000000000000000000000000000000000000000000000000000000"), 248)
            ),
            Enumerable.Range(0, 5).Select((k) =>
                RandomValueHashAtDistance(new("0x0300000000000000000000000000000000000000000000000000000000000000"), 248)
            ),
        }.SelectMany(it => it).ToArray();

        foreach (ValueHash256 valueHash256 in testHashes[..20])
        {
            kad.AddOrRefresh(valueHash256);
        }

        HashSet<ValueHash256> expected248 = testHashes[..5].ToHashSet();
        HashSet<ValueHash256> expected249 = testHashes[5..10].ToHashSet();
        HashSet<ValueHash256> expected250 = testHashes[10..].ToHashSet();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(kad.GetAllAtDistance(248).ToHashSet(), Is.EquivalentTo(expected248));
            Assert.That(kad.GetAllAtDistance(249).ToHashSet(), Is.EquivalentTo(expected249));
            Assert.That(kad.GetAllAtDistance(250).ToHashSet(), Is.EquivalentTo(expected250));
        }
    }

    [Test]
    public void PruneLastBucketRefreshTicks_removes_stale_prefixes_even_when_counts_match()
    {
        using IContainer container = CreateKadContainer(new KademliaConfig<ValueHash256>
        {
            KSize = 5,
            Beta = 0,
        });
        Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad = container.Resolve<Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>>();

        ValueHash256 activePrefix = new("0x1111111111111111111111111111111111111111111111111111111111111111");
        ValueHash256 stalePrefix = new("0x2222222222222222222222222222222222222222222222222222222222222222");
        Dictionary<ValueHash256, long> lastRefreshTicks = GetLastBucketRefreshTicks(kad);
        lastRefreshTicks[activePrefix] = 1;
        lastRefreshTicks[stalePrefix] = 2;

        HashSet<ValueHash256> activePrefixes = [activePrefix, new("0x3333333333333333333333333333333333333333333333333333333333333333")];

        typeof(Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>)
            .GetMethod("PruneLastBucketRefreshTicks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(kad, [activePrefixes]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lastRefreshTicks.ContainsKey(activePrefix), Is.True);
            Assert.That(lastRefreshTicks.ContainsKey(stalePrefix), Is.False);
        }
    }

    private static ValueHash256 RandomValueHashAtDistance(ValueHash256 currentHash, int distance) =>
        ValueHash256TestHelper.CreateRandomHashAtDistance(currentHash, distance, Random.Shared);

    private static Dictionary<ValueHash256, long> GetLastBucketRefreshTicks(Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256> kad)
        => (Dictionary<ValueHash256, long>)typeof(Nethermind.Kademlia.Kademlia<ValueHash256, ValueHash256, ValueHash256>)
            .GetField("_lastBucketRefreshTicks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(kad)!;
}
