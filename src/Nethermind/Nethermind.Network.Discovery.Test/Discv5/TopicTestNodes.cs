// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Net;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Test.Discv5;

internal static class TopicTestNodes
{
    internal static int[] Keys(int bucket, int count) => Enumerable.Range(1, TestItem.PrivateKeys.Length - 1)
        .Where(i => ValueHash256KademliaDistance.Instance.CalculateLogDistance(Hash256.Zero.ValueHash256, TestItem.PrivateKeys[i].PublicKey.Hash.ValueHash256) == 256 - bucket)
        .Take(count).ToArray();

    internal static Node[] Nodes(int bucket, int count) => Keys(bucket, count).Select(i => CreateNode(i)).ToArray();

    internal static Node CreateNode(int index, string ip = "10.1.1.1", ulong seq = 1)
    {
        PrivateKey key = TestItem.PrivateKeys[index];
        Node node = new(key.PublicKey, ip, 30303, 30303);
        node.SetVerifiedEnr(TestEnrBuilder.BuildSigned(key, IPAddress.Parse(ip), enrSequence: seq,
                configureExtras: static record => record.SetEntry(TopicDiscoveryEntry.Current)));
        return node;
    }
}
