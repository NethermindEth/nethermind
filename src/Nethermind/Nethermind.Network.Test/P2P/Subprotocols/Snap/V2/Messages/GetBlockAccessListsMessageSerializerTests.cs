// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Network.P2P.Subprotocols.Snap.V2.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Snap.V2.Messages
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class GetBlockAccessListsMessageSerializerTests
    {
        [Test]
        public void Roundtrip_Many()
        {
            GetBlockAccessListsMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                BlockHashes = TestItem.ValueKeccaks.ToPooledList(),
                Bytes = 10
            };

            GetBlockAccessListsMessageSerializer serializer = new();

            SerializerTester.Test(serializer, msg);
        }

        [Test]
        public void Roundtrip_Empty()
        {
            GetBlockAccessListsMessage msg = new()
            {
                RequestId = 1,
                BlockHashes = ArrayPoolList<ValueHash256>.Empty(),
                Bytes = 10
            };

            GetBlockAccessListsMessageSerializer serializer = new();

            SerializerTester.Test(serializer, msg, "c301c00a");
        }

        [Test]
        public void Deserialize_Throws_On_TooMany_BlockHashes()
        {
            GetBlockAccessListsMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                BlockHashes = Enumerable.Repeat(TestItem.ValueKeccaks[0], SnapMessageLimits.MaxRequestHashes + 1)
                    .ToPooledList(SnapMessageLimits.MaxRequestHashes + 1),
                Bytes = 10
            };

            GetBlockAccessListsMessageSerializer serializer = new();
            byte[] serialized = serializer.SerializeToArray(msg);

            Assert.Throws<RlpLimitException>(() => serializer.Deserialize(serialized));
        }

        [Test]
        public void Deserialize_Throws_On_Empty_List_Block_Hash()
        {
            byte[] serialized = RlpTestHelper.EncodeSequence(Rlp.Encode(1L),
                RlpTestHelper.EncodeSequence([RlpTestHelper.OfEmptyList]),
                Rlp.Encode(10L));
            GetBlockAccessListsMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(serialized), Throws.TypeOf<RlpReaderException>());
        }

        [TestCase("e401e1a00000000000000000000000000000000000000000000000000000000000000000c0", TestName = "Deserialize_returns_pooled_list_when_bytes_is_a_list")]
        [TestCase("e401e1a000000000000000000000000000000000000000000000000000000000000000000a00", TestName = "Deserialize_returns_pooled_list_when_bytes_follow_the_message")]
        public void Deserialize_returns_pooled_list_on_throw(string hex) =>
            SerializerTester.TestReturnsPooledListOnThrow<GetBlockAccessListsMessage, ValueHash256>(new GetBlockAccessListsMessageSerializer(), hex);
    }
}
