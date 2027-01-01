// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V63.Messages;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Network.Test.Builders;
using Nethermind.Network.Test.Rlpx.Sockets;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V63
{
    [Parallelizable(ParallelScope.All)]
    public class NodeDataMessageSerializerTests
    {
        private static void Test(IOwnedReadOnlyList<byte[]>? data, string? expected = null)
        {
            using NodeDataMessage message = new(data is not null ? new ByteArrayListAdapter(data) : null);

            NodeDataMessageSerializer serializer = new();
            SerializerTester.Test(serializer, message, expected);
        }

        [Test]
        public void Roundtrip()
        {
            using ArrayPoolList<byte[]> data = new(3) { TestItem.KeccakA.BytesToArray(), TestItem.KeccakB.BytesToArray(), TestItem.KeccakC.BytesToArray() };
            Test(data, EthSerializerGoldens.KeccakAbcListRlp);
        }

        [Test]
        public void Roundtrip_with_null_top_level() => Test(null, EthSerializerGoldens.EmptyListRlp);

        private static IEnumerable<TestCaseData> DataLimitCases() =>
            ByteArrayListLimitTester.BoundaryCases(NodeDataMessageSerializer.RlpLimit);

        [TestCaseSource(nameof(DataLimitCases))]
        public void Deserialize_EnforcesDataCountLimit(int dataCount, bool shouldThrow) =>
            ByteArrayListLimitTester.AssertLimitEnforced(
                new NodeDataMessageSerializer(),
                static data => new NodeDataMessage(data),
                static message => message.Data.Count,
                dataCount,
                shouldThrow);

        [Test]
        public void Deserializing_from_a_packet_keeps_the_entries_in_it([Values] bool eth66, [Values] bool trailingByte)
        {
            byte[] entry = TestItem.KeccakA.BytesToArray();
            IMessageSerializationService service = new SerializationBuilder()
                .With(new NodeDataMessageSerializer())
                .With(new Network.P2P.Subprotocols.Eth.V66.Messages.NodeDataMessageSerializer())
                .TestObject;
            byte[] content = eth66
                ? Serialize(new Network.P2P.Subprotocols.Eth.V66.Messages.NodeDataMessage(1, NodeData(entry)))
                : Serialize(NodeData(entry));
            if (trailingByte) content = [.. content, 0];

            TrackingArrayPool pool = new();
            byte[] buffer = pool.Rent(content.Length);
            content.CopyTo(buffer, 0);
            PooledPacket packet = new(pool, buffer, 0, content.Length);

            if (trailingByte)
            {
                Assert.Throws<RlpReaderException>(() => Deserialize());
                packet.Release();
                Assert.That(pool.Outstanding, Is.Empty, "packet released with the rejected message");
                return;
            }

            NodeDataMessage deserialized = Deserialize();
            packet.Release();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(deserialized.Data[0].ToArray(), Is.EqualTo(entry));
                Assert.That(deserialized.Data[0].Overlaps(buffer), Is.True, "entry points into the packet");
                Assert.That(pool.Outstanding, Is.Not.Empty, "packet held by the message");
            }

            deserialized.Dispose();
            Assert.That(pool.Outstanding, Is.Empty, "packet released with the message");

            static NodeDataMessage NodeData(byte[] entry) => new(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { entry }));

            NodeDataMessage Deserialize() => eth66
                ? service.Deserialize<Network.P2P.Subprotocols.Eth.V66.Messages.NodeDataMessage>(packet).EthMessage
                : service.Deserialize<NodeDataMessage>(packet);

            byte[] Serialize<T>(T message) where T : P2PMessage
            {
                using (message)
                {
                    return service.SerializeToArray(message);
                }
            }
        }

        [Test]
        public void Roundtrip_with_empty_entry()
        {
            using ArrayPoolList<byte[]> data = new(3) { TestItem.KeccakA.BytesToArray(), Array.Empty<byte>(), TestItem.KeccakC.BytesToArray() };
            // Three items: 0xa0 + 32 bytes, 0x80 (empty), 0xa0 + 32 bytes - a 67-byte list payload (0xf8 0x43).
            Test(data, "f843a003783fac2efed8fbc9ad443e592ee30e61d65f471140c10ca155e937b435b76080a0017e667f4b8c174291d1543c466717566e206df1bfd6f30271055ddafdb18f72");
        }

        [TestCase("c2c101", TestName = "Deserialize_rejects_a_list_as_node_data")]
        public void Deserialize_rejects_a_nested_list_entry(string hex)
        {
            NodeDataMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(Bytes.FromHexString(hex)), Throws.InstanceOf<RlpReaderException>());
        }
    }
}
