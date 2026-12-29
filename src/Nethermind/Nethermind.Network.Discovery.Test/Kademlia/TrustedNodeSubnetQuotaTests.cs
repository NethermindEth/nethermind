// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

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
    [Test]
    public async Task Managed_trusted_nodes_bypass_subnet_quota_until_removed_from_manager()
    {
        Node self = new(TestItem.PublicKeyA, "9.9.9.9", 30303);
        using TempPath file = TempPath.GetTempFile();
        TrustedNodesManager manager = new(file.Path, LimboLogs.Instance);
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
            self,
            [],
            new DiscoveryConfig { BucketSize = 64 },
            new TrustedNodeExemptions(manager));
        FromKeyNodeHashProvider<PublicKey, Node, ValueHash256> hashes = new(new PublicKeyKeyOperator());
        KBucketTree<Node, ValueHash256> table = new(config, hashes, ValueHash256KademliaDistance.Instance);

        Enode trustedEnode = new(TestItem.PublicKeyB, IPAddress.Parse("8.8.8.1"), 30303);
        await manager.AddAsync(trustedEnode, updateFile: false);
        Node trusted = new(trustedEnode.PublicKey, "8.8.8.1", 30303) { IsTrusted = true };
        Node ordinary = new(TestItem.PublicKeyC, "8.8.8.2", 30303);
        Node otherOrdinary = new(TestItem.PublicKeyD, "8.8.8.3", 30303);
        Node nextOrdinary = new(TestItem.PublicKeyE, "8.8.8.4", 30303);

        BucketAddResult ordinaryResult = table.TryAddOrRefresh(hashes.GetHash(ordinary), ordinary, out _);
        BucketAddResult trustedResult = table.TryAddOrRefresh(hashes.GetHash(trusted), trusted, out _);
        BucketAddResult otherOrdinaryResult = table.TryAddOrRefresh(hashes.GetHash(otherOrdinary), otherOrdinary, out _);
        bool removed = table.Remove(hashes.GetHash(otherOrdinary));

        await manager.RemoveAsync(trustedEnode, updateFile: false);
        BucketAddResult afterRemoval = table.TryAddOrRefresh(hashes.GetHash(nextOrdinary), nextOrdinary, out _);

        await manager.AddAsync(trustedEnode, updateFile: false);
        BucketAddResult afterReAdd = table.TryAddOrRefresh(hashes.GetHash(nextOrdinary), nextOrdinary, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ordinaryResult, Is.EqualTo(BucketAddResult.Added));
            Assert.That(trustedResult, Is.EqualTo(BucketAddResult.Added));
            Assert.That(otherOrdinaryResult, Is.EqualTo(BucketAddResult.Added));
            Assert.That(removed, Is.True);
            Assert.That(afterRemoval, Is.EqualTo(BucketAddResult.Full));
            Assert.That(afterReAdd, Is.EqualTo(BucketAddResult.Added));
        }
    }
}
