// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Snap.V1.Messages
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class GetByteCodesMessageSerializerTests
    {
        [Test]
        public void Roundtrip_Many()
        {
            GetByteCodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                Hashes = TestItem.ValueKeccaks.ToPooledList(),
                Bytes = 10
            };

            GetByteCodesMessageSerializer serializer = new();

            SerializerTester.Test(serializer, msg);
        }

        [Test]
        public void Roundtrip_Empty()
        {
            GetByteCodesMessage msg = new()
            {
                RequestId = SnapSerializerGoldens.RequestId1111,
                Hashes = ArrayPoolList<ValueHash256>.Empty(),
                Bytes = 10
            };

            GetByteCodesMessageSerializer serializer = new();

            // The message encodes as [requestId, hashes, bytes].
            SerializerTester.Test(serializer, msg, "c5" + SnapSerializerGoldens.RequestId1111Rlp + "c0" + "0a");
        }

        [Test]
        public void Deserialize_throws_on_null_code_hash()
        {
            byte[] serialized = EncodeMessageWithNullHash();
            GetByteCodesMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(serialized), Throws.InstanceOf<RlpReaderException>());
        }

        [Test]
        public void Deserialize_Throws_On_TooMany_Hashes()
        {
            GetByteCodesMessage msg = new()
            {
                RequestId = MessageConstants.Random.NextLong(),
                Hashes = Enumerable.Repeat(TestItem.ValueKeccaks[0], SnapMessageLimits.MaxRequestHashes + 1).ToPooledList(SnapMessageLimits.MaxRequestHashes + 1),
                Bytes = 10
            };

            GetByteCodesMessageSerializer serializer = new();
            byte[] serialized = serializer.SerializeToArray(msg);

            Assert.Throws<RlpLimitException>(() => serializer.Deserialize(serialized));
        }

        [TestCase("e401e1a00000000000000000000000000000000000000000000000000000000000000000c0", TestName = "Deserialize_returns_pooled_list_when_bytes_is_a_list")]
        [TestCase("e401e1a000000000000000000000000000000000000000000000000000000000000000000a00", TestName = "Deserialize_returns_pooled_list_when_bytes_follow_the_message")]
        public void Deserialize_returns_pooled_list_on_throw(string hex) =>
            SerializerTester.TestReturnsPooledListOnThrow<GetByteCodesMessage, ValueHash256>(new GetByteCodesMessageSerializer(), hex);

        private static byte[] EncodeMessageWithNullHash()
        {
            int hashesLength = RlpTestHelper.OfEmptyByteArray.Length;
            int contentLength = Rlp.LengthOf(1L)
                + Rlp.LengthOfSequence(hashesLength)
                + Rlp.LengthOf(10L);
            byte[] serialized = new byte[Rlp.LengthOfSequence(contentLength)];
            RlpWriter writer = RlpWriter.ContentWriter(serialized);
            writer.StartSequence(contentLength);
            writer.Encode(1L);
            writer.StartSequence(hashesLength);
            writer.EncodeEmptyByteArray();
            writer.Encode(10L);
            return serialized;
        }
    }
}
