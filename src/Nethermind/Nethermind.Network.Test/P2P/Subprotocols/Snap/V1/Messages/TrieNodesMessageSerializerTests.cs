// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Snap.V1.Messages
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class TrieNodesMessageSerializerTests
    {
        [Test]
        public void Roundtrip()
        {
            using ArrayPoolList<byte[]> data = new(2) { new byte[] { 0xde, 0xad, 0xc0, 0xde }, new byte[] { 0xfe, 0xed } };

            TrieNodesMessage message = new(new ByteArrayListAdapter(data));

            TrieNodesMessageSerializer serializer = new();

            SerializerTester.Test(serializer, message);
        }

        [Test]
        public void Empty_and_nonempty_byte_strings_remain_valid()
        {
            using ArrayPoolList<byte[]> data = new(2);
            data.Add([]);
            data.Add([0x42]);
            TrieNodesMessageSerializer serializer = new();
            TrieNodesMessage message = new(new ByteArrayListAdapter(data)) { RequestId = 1 };

            byte[] encoded = serializer.SerializeToArray(message);
            using TrieNodesMessage decoded = serializer.Deserialize(encoded);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded.Nodes.Count, Is.EqualTo(2));
                Assert.That(decoded.Nodes[0].Length, Is.Zero);
                Assert.That(decoded.Nodes[1].ToArray(), Is.EqualTo(new byte[] { 0x42 }));
                Assert.That(serializer.SerializeToArray(decoded), Is.EqualTo(encoded));
            }
        }

        [Test]
        public void RoundtripWithCorrectLength()
        {
            using ArrayPoolList<byte[]> data = new(2) { new byte[] { 0xde, 0xad, 0xc0, 0xde }, new byte[] { 0xfe, 0xed } };

            TrieNodesMessage message = new(new ByteArrayListAdapter(data));
            message.RequestId = 1;
            TrieNodesMessageSerializer serializer = new();
            Assert.That(serializer.SerializeToArray(message).ToHexString(), Is.EqualTo("ca01c884deadc0de82feed"));
        }

        private static IEnumerable<TestCaseData> NodesLimitCases() =>
            ByteArrayListLimitTester.BoundaryCases(SnapMessageLimits.TrieNodesRlpLimit);

        [TestCaseSource(nameof(NodesLimitCases))]
        public void Deserialize_EnforcesNodesCountLimit(int nodeCount, bool shouldThrow) =>
            ByteArrayListLimitTester.AssertLimitEnforced(
                new TrieNodesMessageSerializer(),
                static nodes => new TrieNodesMessage(nodes) { RequestId = 1 },
                static message => message.Nodes.Count,
                nodeCount,
                shouldThrow);

        [TestCase("c401c2c101", TestName = "Deserialize_rejects_a_list_as_trie_node")]
        public void Deserialize_rejects_a_nested_list_entry(string hex)
        {
            TrieNodesMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(Bytes.FromHexString(hex)), Throws.InstanceOf<RlpReaderException>());
        }
    }
}
