// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Kademlia;

public class TrustedNodeSubnetQuotaTests
{
    private sealed class TestContext : IDisposable
    {
        private readonly DiscoveryExemptionRevocation _revocation;
        public TempPath File { get; } = TempPath.GetTempFile();
        public TrustedNodesManager Manager { get; }
        public PublicKeyKeyOperator KeyOperator { get; } = new();
        public FromKeyNodeHashProvider<PublicKey, Node, ValueHash256> Hashes { get; }
        public KBucketTree<Node, ValueHash256> Table { get; }
        public Enode TrustedEnode { get; } = new(TestItem.PublicKeyB, IPAddress.Parse("8.8.8.1"), 30303);
        public Node Trusted { get; }
        public Node Ordinary { get; } = new(TestItem.PublicKeyC, "8.8.8.2", 30303);
        public Node OtherOrdinary { get; } = new(TestItem.PublicKeyD, "8.8.8.3", 30303);
        public Node NextOrdinary { get; } = new(TestItem.PublicKeyE, "8.8.8.4", 30303);

        public TestContext()
        {
            Node self = new(TestItem.PublicKeyA, "9.9.9.9", 30303);
            Manager = new TrustedNodesManager(File.Path, LimboLogs.Instance);
            Hashes = new(KeyOperator);
            TrustedNodeExemptions exemptions = new(Manager);
            KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
                self,
                [],
                new DiscoveryConfig { BucketSize = 64 },
                exemptions);
            Table = new(config, Hashes, ValueHash256KademliaDistance.Instance);
            _revocation = new DiscoveryExemptionRevocation(exemptions, KeyOperator, Table, LimboLogs.Instance);
            Trusted = new(TrustedEnode.PublicKey, "8.8.8.1", 30303) { IsTrusted = true };
        }

        public Task AddTrustedAsync() => Manager.AddAsync(TrustedEnode, updateFile: false);

        public Task RemoveTrustedAsync() => Manager.RemoveAsync(TrustedEnode, updateFile: false);

        public BucketAddResult Add(Node node) => Table.TryAddOrRefresh(Hashes.GetHash(node), node, out _);

        public bool TryGet(Node node) => Table.TryGet(Hashes.GetHash(node), out _);

        public void Dispose()
        {
            _revocation.Dispose();
            File.Dispose();
        }
    }

    private static BucketAddResult Refresh(TestContext context, Node node)
        => context.Table.TryAddOrRefresh(context.Hashes.GetHash(node), node, out _);

    [Test]
    public async Task Managed_trusted_nodes_bypass_subnet_quota_until_removed_from_manager()
    {
        using TestContext context = new();
        await context.AddTrustedAsync();

        BucketAddResult ordinaryResult = context.Add(context.Ordinary);
        BucketAddResult trustedResult = context.Add(context.Trusted);
        BucketAddResult otherOrdinaryResult = context.Add(context.OtherOrdinary);
        bool removed = context.Table.Remove(context.Hashes.GetHash(context.OtherOrdinary));

        await context.RemoveTrustedAsync();
        BucketAddResult refreshed = Refresh(context, context.Trusted);
        BucketAddResult afterRemoval = context.Add(context.NextOrdinary);

        await context.AddTrustedAsync();
        BucketAddResult afterReAdd = context.Add(context.NextOrdinary);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordinaryResult, Is.EqualTo(BucketAddResult.Added));
            Assert.That(trustedResult, Is.EqualTo(BucketAddResult.Added));
            Assert.That(otherOrdinaryResult, Is.EqualTo(BucketAddResult.Added));
            Assert.That(removed, Is.True);
            Assert.That(refreshed, Is.EqualTo(BucketAddResult.Refreshed));
            Assert.That(context.TryGet(context.Trusted), Is.True);
            Assert.That(afterRemoval, Is.EqualTo(BucketAddResult.Full));
            Assert.That(afterReAdd, Is.EqualTo(BucketAddResult.Added));
        }
    }

    [Test]
    public async Task Revoking_trust_evicts_trusted_contact_when_both_ordinary_contacts_remain()
    {
        using TestContext context = new();
        await context.AddTrustedAsync();
        context.Add(context.Ordinary);
        context.Add(context.Trusted);
        context.Add(context.OtherOrdinary);

        await context.RemoveTrustedAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.TryGet(context.Trusted), Is.False);
            Assert.That(context.TryGet(context.Ordinary), Is.True);
            Assert.That(context.TryGet(context.OtherOrdinary), Is.True);
            Assert.That(context.Table.GetOccupancy().NodeCount, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task Revocation_eviction_failure_does_not_interrupt_manager_removal()
    {
        using TestContext context = new();
        await context.AddTrustedAsync();
        context.Add(context.Ordinary);
        context.Add(context.Trusted);
        context.Add(context.OtherOrdinary);
        bool managerNotified = false;
        context.Table.OnNodeRemoved += (_, _) => throw new InvalidOperationException("subscriber failed");
        context.Manager.NodeRemoved += (_, _) => managerNotified = true;

        await context.RemoveTrustedAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(context.TryGet(context.Trusted), Is.False);
            Assert.That(managerNotified, Is.True);
        }
    }
}
