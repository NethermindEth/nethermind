// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Encoding;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.P2P.Subprotocols.Eth.V62
{
    [TestFixture, Parallelizable(ParallelScope.All)]
    public class StatusMessageSerializerTests
    {
        [Test]
        public void Roundtrip()
        {
            using StatusMessage statusMessage = new();
            statusMessage.ProtocolVersion = 63;
            statusMessage.BestHash = Keccak.Compute("1");
            statusMessage.GenesisHash = Keccak.Compute("0");
            statusMessage.TotalDifficulty = 131200;
            statusMessage.NetworkId = 1;

            StatusMessageSerializer serializer = new();
            SerializerTester.Test(serializer, statusMessage, "f8483f0183020080a0c89efdaa54c0f20c7adf612882df0950f5a951637e0307cdcb4c672f298b8bc6a0044852b2a670ade5407e78fb2863c51de9fcb96542a07186fe3aeda6bb8a116d");
        }

        [Test]
        public void Serialize_throws_on_null_required_hash([Values] bool nullBestHash)
        {
            using StatusMessage statusMessage = new()
            {
                BestHash = nullBestHash ? null : Keccak.Zero,
                GenesisHash = nullBestHash ? Keccak.Zero : null
            };
            StatusMessageSerializer serializer = new();
            Assert.That(() => serializer.SerializeToArray(statusMessage), Throws.InstanceOf<RlpReaderException>());
        }

        [Test]
        public void Deserialize_throws_on_null_required_hash([Values] bool nullBestHash)
        {
            byte[] bestHash = nullBestHash ? RlpTestHelper.OfEmptyByteArray : Rlp.Encode(Keccak.Zero);
            byte[] genesisHash = nullBestHash ? Rlp.Encode(Keccak.Zero) : RlpTestHelper.OfEmptyByteArray;
            byte[] payload = RlpTestHelper.EncodeSequence(
                RlpTestHelper.OfEmptyByteArray,
                RlpTestHelper.OfEmptyByteArray,
                RlpTestHelper.OfEmptyByteArray,
                bestHash,
                genesisHash);
            StatusMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(payload), Throws.InstanceOf<RlpReaderException>());
        }

        [TestCase("e83f018302008080a0044852b2a670ade5407e78fb2863c51de9fcb96542a07186fe3aeda6bb8a116d")]
        [TestCase("e83f0183020080a0c89efdaa54c0f20c7adf612882df0950f5a951637e0307cdcb4c672f298b8bc680")]
        public void Rejects_empty_hash(string message)
        {
            StatusMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(Bytes.FromHexString(message)), Throws.InstanceOf<RlpReaderException>());
        }

        [Test]
        public void Deserialize_rejects_oversized_or_list_total_difficulty([Values] bool scalarIsList)
        {
            byte[] oversizedScalar = new byte[33];
            oversizedScalar.AsSpan().Fill(1);
            byte[] payload = RlpTestHelper.EncodeSequence(
                Rlp.Encode(68),
                Rlp.Encode(1UL),
                scalarIsList ? RlpTestHelper.OfEmptyList : Rlp.Encode(oversizedScalar),
                Rlp.Encode(Keccak.Zero),
                Rlp.Encode(Keccak.Zero));
            StatusMessageSerializer serializer = new();

            Assert.That(() => serializer.Deserialize(payload), scalarIsList
                ? Throws.InstanceOf<RlpReaderException>().And.Not.InstanceOf<RlpLimitException>()
                : Throws.TypeOf<RlpLimitException>());
        }

        [Test]
        public void Roundtrip_with_fork_id_next_is_zero()
        {
            using StatusMessage statusMessage = new();
            statusMessage.ProtocolVersion = 63;
            statusMessage.BestHash = Keccak.Compute("1");
            statusMessage.GenesisHash = Keccak.Compute("0");
            statusMessage.TotalDifficulty = 131200;
            statusMessage.NetworkId = 1;
            statusMessage.ForkId = new ForkId(12345678, 0);

            StatusMessageSerializer serializer = new();
            SerializerTester.Test(serializer, statusMessage);
        }

        [Test]
        public void Roundtrip_with_fork_id_next_is_max()
        {
            using StatusMessage statusMessage = new();
            statusMessage.ProtocolVersion = 63;
            statusMessage.BestHash = Keccak.Compute("1");
            statusMessage.GenesisHash = Keccak.Compute("0");
            statusMessage.TotalDifficulty = 131200;
            statusMessage.NetworkId = 1;
            statusMessage.ForkId = new ForkId(12345678, long.MaxValue);

            StatusMessageSerializer serializer = new();
            SerializerTester.Test(serializer, statusMessage);
        }

        [TestCase("0x00000000", 0UL, "c6840000000080")]
        [TestCase("0xdeadbeef", null, "ca84deadbeef84baddcafe")]
        [TestCase("0xffffffff", ulong.MaxValue, "ce84ffffffff88ffffffffffffffff")]
        public void Can_serialize_fork_id_properly(string forkHash, ulong? next, string expected)
        {
            next ??= BinaryPrimitives.ReadUInt32BigEndian(Bytes.FromHexString("baddcafe"));
            StatusMessageSerializer serializer = new();
            using StatusMessage message = new() { BestHash = Keccak.Zero, GenesisHash = Keccak.Zero };
            message.ForkId = new ForkId(Bytes.ReadEthUInt32(Bytes.FromHexString(forkHash)), next.Value);
            Assert.That(serializer.SerializeToArray(message).ToHexString(), Does.EndWith(expected));
        }

        [TestCase("f857408314095a8825a025ab40783547a0a161191097c73a00cc6ff0942d3827695241727a5939782d130b0138914211dea070cefc67ff52eb3e1ea9fc9e721d0458a952632927d2d7cb435b250c0c32e653c684e615830180")]
        [TestCase("f84f40058335880ca045a2036c39b7a7ae0113594ba92573c4f9762d874b918238e8aa0bf359abb57ba0bf7e331f7f7c1dd2e05159666b3bf8bc7a8a3a9eb1d518969eab529dd9b88c1ac684c25efa5c80")]
        [TestCase("f8524005830f0ea3a01f895b10d62bf1b07c3aadb61d20d2568ba4617108e47435a0a911d1c5011614a0bf7e331f7f7c1dd2e05159666b3bf8bc7a8a3a9eb1d518969eab529dd9b88c1ac984a3f5ab088317d433")]
        [TestCase("f857408314095a88265e1ba765f911cca0154d890e264e75b2c5b1ef06bc81a71e0d615539ef6f77b13e37c3e09da68345a070cefc67ff52eb3e1ea9fc9e721d0458a952632927d2d7cb435b250c0c32e653c684e615830180")]
        [TestCase("f84f40058335880ca065c57060a8af10e007e1c45fb1f70cd4a9a61388da4d4c09ce29b69e2d5430d9a0bf7e331f7f7c1dd2e05159666b3bf8bc7a8a3a9eb1d518969eab529dd9b88c1ac684c25efa5c80")]
        [TestCase("f84f40058330fcc1a0b43dac825c7ef05ddf371e9e73bbad2aca1421752f411611fdb0de309d471a99a0bf7e331f7f7c1dd2e05159666b3bf8bc7a8a3a9eb1d518969eab529dd9b88c1ac684c25efa5c80")]
        [TestCase("f8524064863a0c5a2bccdaa0fb10500b905315227ab5309d7ecc4d3d89309628d8a36b91766a985ecb082ffaa0a62acdd14c72501b3bde21f1e0de7ab0830e1ecb24d5538d13096ad5f1c457d8c684116eb41380")]
        public void Can_deserialize_eth_64(string msgHex)
        {
            byte[] bytes = Bytes.FromHexString(msgHex);
            StatusMessageSerializer serializer = new();
            using StatusMessage message = serializer.Deserialize(bytes);
            byte[] serialized = serializer.SerializeToArray(message);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Is.EqualTo(bytes));
                Assert.That(message.ProtocolVersion, Is.EqualTo(64), "ProtocolVersion");
            }
        }

        [Test]
        public void Can_deserialize_example_from_ethereumJ()
        {
            byte[] bytes = Bytes.FromHexString("f84927808425c60144a0832056d3c93ff2739ace7199952e5365aa29f18805be05634c4db125c5340216a0955f36d073ccb026b78ab3424c15cf966a7563aa270413859f78702b9e8e22cb");
            StatusMessageSerializer serializer = new();
            using StatusMessage message = serializer.Deserialize(bytes);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(message.ProtocolVersion, Is.EqualTo(39), "ProtocolVersion");

                Assert.That((int)message.TotalDifficulty, Is.EqualTo(0x25c60144), "Difficulty");
                Assert.That(message.BestHash, Is.EqualTo(new Hash256("832056d3c93ff2739ace7199952e5365aa29f18805be05634c4db125c5340216")), "BestHash");
                Assert.That(message.GenesisHash, Is.EqualTo(new Hash256("0x955f36d073ccb026b78ab3424c15cf966a7563aa270413859f78702b9e8e22cb")), "GenesisHash");
            }

            byte[] serialized = serializer.SerializeToArray(message);
            Assert.That(serialized, Is.EqualTo(bytes), "serializing to same format");
        }

        [Test]
        public void To_string()
        {
            using StatusMessage statusMessage = new();
            Assert.That(statusMessage.ToString(), Does.StartWith($"{Protocol.Eth}."));
        }
    }
}
