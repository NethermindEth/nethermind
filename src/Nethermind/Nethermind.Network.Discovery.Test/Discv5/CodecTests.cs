// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Test.Encoding;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Discovery.Discv5.Packets;
using Nethermind.Network.Enr;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class CodecTests
{
    private delegate void MaskingTransform(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> input, Span<byte> output);

    [Test]
    public void Masking_rejects_invalid_iv_length([Values(0, 15, 17)] int length)
    {
        MaskingTransform transform = typeof(PacketCodec).GetMethod(
            "AesCtrTransform",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
            [typeof(ReadOnlySpan<byte>), typeof(ReadOnlySpan<byte>), typeof(ReadOnlySpan<byte>), typeof(Span<byte>)])!
            .CreateDelegate<MaskingTransform>();

        Assert.That(() => transform(new byte[16], new byte[length], new byte[16], new byte[16]),
            Throws.ArgumentException.With.Property("ParamName").EqualTo("iv"));
    }

    private static readonly byte[] NodeAId = Bytes.FromHexString("0xaaaa8419e9f49d0083561b48287df592939a8d19947d8c0ef88f2a4856a69fbb");
    private static readonly byte[] NodeBId = Bytes.FromHexString("0xbbbb9d047f0488c0b5a93c1c3f2d8bafc7c8ff337024a55434a0d0555de64db9");
    private static readonly byte[] Devp2pPingRequestId = [0, 0, 0, 1];
    private const string GethNodeAPrivateKey = "0xeef77acb6c6a6eebc5b363a475ac583ec7eccdb42b6481424c60f59aa326547f";
    private const string GethNodeBPrivateKey = "0x66fb62bfbd66b9177a138c1e5cddbe4f7c30c343e94e68df8769459cb1cde628";

    [Test]
    public void CompressedAgreement_Matches_Devp2p_Vector()
    {
        CompressedPublicKey publicKey = new("0x039961e4c2356d61bedb83052c115d311acb3a96f5777296dcf297351130266231");
        PrivateKey privateKey = new("0xfb757dc581730490a1d7a00deea65e9b1936924caaea8f44d476014856b68736");

        byte[] sharedPoint = privateKey.GetCompressedSharedPoint(publicKey);

        Assert.That(sharedPoint.ToHexString(true), Is.EqualTo("0x033b11a2a1f214567e1537ce5e509ffd9b21373247f2a3ff6841f4976f53165e7e"));
    }

    [Test]
    public void KeyDerivation_Matches_Devp2p_Vector()
    {
        CompressedPublicKey destinationPublicKey = new("0x0317931e6e0840220642f230037d285d122bc59063221ef3226b1f403ddc69ca91");
        PrivateKey ephemeralPrivateKey = new("0xfb757dc581730490a1d7a00deea65e9b1936924caaea8f44d476014856b68736");
        byte[] secret = ephemeralPrivateKey.GetCompressedSharedPoint(destinationPublicKey);
        byte[] challengeData = Bytes.FromHexString("0x000000000000000000000000000000006469736376350001010102030405060708090a0b0c00180102030405060708090a0b0c0d0e0f100000000000000000");

        (byte[] initiatorKey, byte[] recipientKey) = PacketCodec.DeriveKeysForTest(secret, NodeAId, NodeBId, challengeData);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(initiatorKey.ToHexString(true), Is.EqualTo("0xdccc82d81bd610f4f76d3ebe97a40571"));
            Assert.That(recipientKey.ToHexString(true), Is.EqualTo("0xac74bb8773749920b0d3a8881c173ec5"));
        }
    }

    [Test]
    public void IdNonceSignature_Matches_Devp2p_Vector()
    {
        PrivateKey staticKey = new("0xfb757dc581730490a1d7a00deea65e9b1936924caaea8f44d476014856b68736");
        byte[] challengeData = Bytes.FromHexString("0x000000000000000000000000000000006469736376350001010102030405060708090a0b0c00180102030405060708090a0b0c0d0e0f100000000000000000");
        byte[] ephemeralPublicKey = Bytes.FromHexString("0x039961e4c2356d61bedb83052c115d311acb3a96f5777296dcf297351130266231");
        byte[] signingHash = PacketCodec.CalculateIdSignatureHashForTest(challengeData, ephemeralPublicKey, NodeBId);

        Signature signature = new Ecdsa().Sign(staticKey, new ValueHash256(signingHash));

        Assert.That(signature.Bytes.ToArray().ToHexString(true), Is.EqualTo("0x94852a1e2318c4e5e9d422c98eaf19d1d90d876b29cd06ca7cb7546d0fff7b484fe86c09a064fe72bdbef73ba8e9c34df0cd2b53e9d65528c2c7f336d5dfc6e6"));
    }

    [Test]
    public void PacketCodec_Decodes_PingPacket_Devp2p_Vector()
    {
        byte[] packetBytes = CreateDevp2pPingPacketBytes();

        bool decoded = PacketCodec.TryDecode(packetBytes, NodeBId, out Packet packet);
        using (packet)
        {
            bool decrypted = PacketCodec.TryDecryptMessage(in packet, new byte[16], out Discv5Message message);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True);
                Assert.That(packet.Flag, Is.EqualTo(PacketFlag.Ordinary));
                Assert.That(packet.AuthData, Is.SequenceEqualTo(NodeAId));
                Assert.That(decrypted, Is.True);
                Assert.That(message, Is.InstanceOf<PingMsg>());
            }
            PingMsg ping = (PingMsg)message;
            AssertRequestId(ping.RequestId, Devp2pPingRequestId);
            Assert.That(ping.EnrSequence, Is.EqualTo(2));
            message.Dispose();
        }
    }

    [Test]
    public void PacketCodec_unmasks_headers_using_independent_ctr_cipher(
        [Values(23, 24, 55, 511, 512, 513, 1264)] int headerLength, [Values] bool counterOverflow)
    {
        byte[] header = new byte[headerLength];
        "discv5"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(21), (ushort)(headerLength - 23));
        for (int i = 23; i < header.Length; i++) header[i] = (byte)i;
        byte[] iv = new byte[16];
        if (counterOverflow) Array.Fill(iv, byte.MaxValue);
        BufferedBlockCipher cipher = new(new SicBlockCipher(AesUtilities.CreateEngine()));
        cipher.Init(true, new ParametersWithIV(new KeyParameter(NodeBId[..16]), iv));
        byte[] packetBytes = new byte[16 + headerLength];
        iv.CopyTo(packetBytes, 0);
        cipher.DoFinal(header).CopyTo(packetBytes, 16);

        bool decoded = PacketCodec.TryDecode(packetBytes, NodeBId, out Packet packet);
        using (packet)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True);
                Assert.That(packet.MessageAd.Span[16..], Is.SequenceEqualTo(header));
                Assert.That(packet.AuthData.Length, Is.EqualTo(headerLength - 23));
            }
        }
    }

    [Test]
    public void PacketCodec_Rejects_Packets_Larger_Than_Spec()
    {
        byte[] packetBytes = new byte[PacketCodec.MaxPacketSize + 1];

        bool decoded = PacketCodec.TryDecode(packetBytes, NodeBId, out Packet packet);
        using (packet)
        {
            Assert.That(decoded, Is.False);
        }
    }

    [Test]
    public void Registration_ticket_cannot_exceed_the_packet_limit([Values] bool handshake)
    {
        using PrivateKey key = new(GethNodeAPrivateKey);
        using PrivateKey remote = new(GethNodeBPrivateKey);
        using PacketCodec codec = CreateCodec(key);
        NodeRecord record = TestEnrBuilder.BuildSigned(key);
        using RegTopicMsg request = new([1], Hash256.Zero, record, new byte[handshake ? 900 : 1100], [256]);
        using Challenge challenge = new(0, new byte[63]);
        if (handshake)
        {
            byte[] packet = codec.EncodeHandshake(remote.PublicKey, challenge, request, record, out Session session);
            using (session) Assert.That(packet, Is.Empty);
        }
        else
        {
            Assert.That(codec.EncodeOrdinary(remote.PublicKey, new byte[16], request, new byte[PacketCodec.NonceSize]), Is.Empty);
        }
    }

    [Test]
    public void Wide_unknown_topic_version_preserves_the_signed_enr()
    {
        using PrivateKey key = new(GethNodeAPrivateKey);
        NodeRecord record = TestEnrBuilder.BuildSigned(key, configureExtras: enr =>
            enr.SetEntry(new TopicDiscoveryEntry(new byte[] { 0x80, 0, 0, 0 })));
        byte[] encoded = record.ToRlpBytes();
        RlpReader reader = new(encoded);
        NodeRecordSigner signer = new(new Ecdsa());
        NodeRecord decoded = signer.Deserialize(ref reader);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(signer.Verify(decoded), Is.True);
        Assert.That(decoded.ToRlpBytes(), Is.EqualTo(encoded));
        Assert.That(TopicDiscoveryEntry.IsSupported(decoded), Is.False);
    }

    [Test]
    public void PacketCodec_Decodes_Packets_Concurrently()
    {
        byte[] packetBytes = CreateDevp2pPingPacketBytes();
        using PacketCodec codec = CreateCodec(new PrivateKey(GethNodeBPrivateKey));

        Parallel.For(0, 128, (int _) =>
        {
            bool decoded = codec.TryDecode(packetBytes, out Packet packet);
            using (packet)
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(decoded, Is.True);
                    Assert.That(packet.Flag, Is.EqualTo(PacketFlag.Ordinary));
                    Assert.That(packet.AuthData, Is.SequenceEqualTo(NodeAId));
                }
            }
        });
    }

    [Test]
    public void PacketCodec_Decodes_WhoAreYou_GoEthereum_Vector()
    {
        byte[] packetBytes = Bytes.FromHexString(
            "0x00000000000000000000000000000000088b3d434277464933a1ccc59f5967ad" +
            "1d6035f15e528627dde75cd68292f9e6c27d6b66c8100a873fcbaed4e16b8d");
        byte[] challengeData = Bytes.FromHexString("0x000000000000000000000000000000006469736376350001010102030405060708090a0b0c00180102030405060708090a0b0c0d0e0f100000000000000000");

        bool decoded = PacketCodec.TryDecode(packetBytes, NodeBId, out Packet packet);
        using (packet)
        {
            using PacketCodec codec = CreateCodec(new PrivateKey(GethNodeBPrivateKey));
            using Challenge challenge = codec.DecodeWhoAreYou(in packet);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True);
                Assert.That(packet.Flag, Is.EqualTo(PacketFlag.WhoAreYou));
                Assert.That(packet.Nonce.Span.SequenceEqual(Bytes.FromHexString("0x0102030405060708090a0b0c")), Is.True);
                Assert.That(packet.AuthData.Span[..16].SequenceEqual(Bytes.FromHexString("0x0102030405060708090a0b0c0d0e0f10")), Is.True);
                Assert.That(challenge.EnrSequence, Is.Zero);
                Assert.That(challenge.ChallengeData.SequenceEqual(challengeData), Is.True);
            }
        }
    }

    [TestCase(
        "0x00000000000000000000000000000000088b3d4342774649305f313964a39e55" +
        "ea96c005ad521d8c7560413a7008f16c9e6d2f43bbea8814a546b7409ce783d3" +
        "4c4f53245d08da4bb252012b2cba3f4f374a90a75cff91f142fa9be3e0a5f3ef" +
        "268ccb9065aeecfd67a999e7fdc137e062b2ec4a0eb92947f0d9a74bfbf44dfb" +
        "a776b21301f8b65efd5796706adff216ab862a9186875f9494150c4ae06fa4d1" +
        "f0396c93f215fa4ef524f1eadf5f0f4126b79336671cbcf7a885b1f8bd2a5d83" +
        "9cf8",
        1UL,
        "0x4f9fac6de7567d1e3b1241dffe90f662",
        "0x000000000000000000000000000000006469736376350001010102030405060708090a0b0c00180102030405060708090a0b0c0d0e0f100000000000000001",
        false)]
    [TestCase(
        "0x00000000000000000000000000000000088b3d4342774649305f313964a39e55" +
        "ea96c005ad539c8c7560413a7008f16c9e6d2f43bbea8814a546b7409ce783d3" +
        "4c4f53245d08da4bb23698868350aaad22e3ab8dd034f548a1c43cd246be9856" +
        "2fafa0a1fa86d8e7a3b95ae78cc2b988ded6a5b59eb83ad58097252188b902b2" +
        "1481e30e5e285f19735796706adff216ab862a9186875f9494150c4ae06fa4d1" +
        "f0396c93f215fa4ef524e0ed04c3c21e39b1868e1ca8105e585ec17315e755e6" +
        "cfc4dd6cb7fd8e1a1f55e49b4b5eb024221482105346f3c82b15fdaae36a3bb1" +
        "2a494683b4a3c7f2ae41306252fed84785e2bbff3b022812d0882f06978df84a" +
        "80d443972213342d04b9048fc3b1d5fcb1df0f822152eced6da4d3f6df27e70e" +
        "4539717307a0208cd208d65093ccab5aa596a34d7511401987662d8cf62b1394" +
        "71",
        0UL,
        "0x53b1c075f41876423154e157470c2f48",
        "0x000000000000000000000000000000006469736376350001010102030405060708090a0b0c00180102030405060708090a0b0c0d0e0f100000000000000000",
        true)]
    public void PacketCodec_Decodes_PingHandshake_GoEthereum_Vectors(
        string packetHex,
        ulong challengeEnrSequence,
        string expectedReadKeyHex,
        string challengeDataHex,
        bool includesRecord)
    {
        byte[] packetBytes = Bytes.FromHexString(packetHex);
        using Challenge challenge = new(challengeEnrSequence, Bytes.FromHexString(challengeDataHex));
        using PacketCodec codec = CreateCodec(new PrivateKey(GethNodeBPrivateKey));
        NodeRecord? knownRecord = includesRecord ? null : CreateNodeRecord(new PrivateKey(GethNodeAPrivateKey));

        bool decoded = PacketCodec.TryDecode(packetBytes, NodeBId, out Packet packet);
        using (packet)
        {
            bool decrypted = codec.TryDecryptHandshake(in packet, challenge, knownRecord, out Session session, out Discv5Message message, out NodeRecord? nodeRecord);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decoded, Is.True);
                Assert.That(packet.Flag, Is.EqualTo(PacketFlag.Handshake));
                Assert.That(decrypted, Is.True);
                Assert.That(session.ReadKey.ToHexString(true), Is.EqualTo(expectedReadKeyHex));
                Assert.That(message, Is.InstanceOf<PingMsg>());
            }
            PingMsg ping = (PingMsg)message;
            AssertRequestId(ping.RequestId, Devp2pPingRequestId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ping.EnrSequence, Is.EqualTo(1));
                Assert.That(nodeRecord is not null, Is.EqualTo(includesRecord));
            }
            message.Dispose();
        }
    }

    [Test]
    public void MessageCodec_Roundtrips_FindNode()
    {
        using FindNodeMsg message = new([0, 0, 0, 1], [255, 254, 256]);

        using ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);
        using Discv5Message decoded = MessageCodec.Decode(encoded);

        Assert.That(decoded, Is.InstanceOf<FindNodeMsg>());
        FindNodeMsg decodedFindNode = (FindNodeMsg)decoded;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decodedFindNode.RequestId, Is.EqualTo(message.RequestId));
            Assert.That(decodedFindNode.Distances, Is.EqualTo(message.Distances));
        }
    }

    [TestCase(new byte[] { }, 1)]
    [TestCase(new byte[] { 0x7f }, 1)]
    [TestCase(new byte[] { 0x80 }, 2)]
    [TestCase(new byte[] { 0x00, 0x01 }, 3)]
    [TestCase(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08 }, 9)]
    public void RequestId_GetRlpLength_ShouldMatchByteStringRules(byte[] requestId, int expectedLength)
    {
        RequestId value = RequestId.From(requestId);

        Assert.That(value.GetRlpLength(), Is.EqualTo(expectedLength));
    }

    [TestCase("192.0.2.1")]
    [TestCase("2001:db8::1")]
    [TestCase("::ffff:192.0.2.1", "192.0.2.1")]
    public void MessageCodec_Roundtrips_Pong(string recipientIp, string? expectedIp = null)
    {
        using PongMsg message = new([0, 0, 0, 2], 3, IPAddress.Parse(recipientIp), 30303);

        using ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);
        using Discv5Message decoded = MessageCodec.Decode(encoded);

        Assert.That(decoded, Is.InstanceOf<PongMsg>());
        PongMsg decodedPong = (PongMsg)decoded;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decodedPong.RequestId, Is.EqualTo(message.RequestId));
            Assert.That(decodedPong.EnrSequence, Is.EqualTo(message.EnrSequence));
            Assert.That(decodedPong.RecipientIp, Is.EqualTo(IPAddress.Parse(expectedIp ?? recipientIp)));
            Assert.That(decodedPong.RecipientPort, Is.EqualTo(message.RecipientPort));
        }
    }

    [Test]
    public void MessageCodec_Rejects_Oversized_Pong_Ip()
    {
        byte[] message = CreateMessage(MessageType.Pong, RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[] { 1 }),
            Rlp.Encode(1),
            Rlp.Encode(new byte[17]),
            Rlp.Encode(30303)));

        Assert.That(() => MessageCodec.Decode(message), Throws.InstanceOf<RlpReaderException>());
    }

    [Test]
    public void MessageCodec_Roundtrips_TalkReq()
    {
        using TalkReqMsg message = new([0, 0, 0, 3], "eth"u8.ToArray(), new byte[] { 1, 2, 3, 4 });

        ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);
        using Discv5Message decoded = MessageCodec.DecodeOwned(encoded.AsReadOnlyMemory(), encoded);

        Assert.That(decoded, Is.InstanceOf<TalkReqMsg>());
        TalkReqMsg decodedTalkReq = (TalkReqMsg)decoded;
        Assert.That(decodedTalkReq.RequestId, Is.EqualTo(message.RequestId));
        Assert.That(decodedTalkReq.Protocol, Is.SequenceEqualTo(message.Protocol));
        Assert.That(decodedTalkReq.Request, Is.SequenceEqualTo(message.Request));
    }

    [Test]
    public void MessageCodec_Roundtrips_TalkResp()
    {
        using TalkRespMsg message = new([0, 0, 0, 4], new byte[] { 5, 6, 7, 8 });

        ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);
        using Discv5Message decoded = MessageCodec.DecodeOwned(encoded.AsReadOnlyMemory(), encoded);

        Assert.That(decoded, Is.InstanceOf<TalkRespMsg>());
        TalkRespMsg decodedTalkResp = (TalkRespMsg)decoded;
        Assert.That(decodedTalkResp.RequestId, Is.EqualTo(message.RequestId));
        Assert.That(decodedTalkResp.Response, Is.SequenceEqualTo(message.Response));
    }

    // https://github.com/ethereum/network-specs/blob/4ffa143c5c8ed851dfa411e2e6f13e5a69b66758/discovery/discv5/discv5-wire-test-vectors.md#topdisc-message-encodings
    [Test]
    public void Outbound_topic_hints_remain_available_to_a_late_handshake()
    {
        int[] distances = [256, 255, 254, 253];
        Distances hints = new(distances);
        hints.Dispose();
        Assert.That(hints, Is.EqualTo(distances));
    }

    [Test]
    public void Legacy_td_record_remains_valid_without_signalling_topic_support()
    {
        const string legacyRecord =
            "f888b840f36f7d2609019afe961991302e5269e47d9401f33faf6e56ba1b81f9" +
            "a827de5778c20038bcf71e98ed832aec61ff7ed9454b1893ad41ff20d3bf9d63" +
            "ca65c04901826964827634826970847f00000189736563703235366b31a10313" +
            "d14211e0287b2361a1615890a9b5212080546d0a257ae4cff96cf534992cb982" +
            "7464018375647082765f";
        byte[] encoded = Bytes.FromHexString(legacyRecord);
        RlpReader reader = new(encoded);
        NodeRecordSigner signer = new(new Ecdsa());
        NodeRecord record = signer.Deserialize(ref reader);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(signer.Verify(record), Is.True);
        Assert.That(record.ToRlpBytes(), Is.EqualTo(encoded));
        Assert.That(TopicDiscoveryEntry.IsSupported(record), Is.False);
    }

    private const string TopicHex = "acac0a3cfc659b9392c42a643065965e71cae5229afeade460788cca53315f89";
    private const string TicketHex = "0102030405060708090a0b0c0d0e0f10";
    private const string RecordHex =
        "f888b84013c714ff5e0c1a966248f77dd04c447e1ea38889785327626e214dd5" +
        "23fe3a52778c58a4cd104802ac56ca7df3bdb5b9b3c428d5976beb119957c397" +
        "084a0b2e01826964827634826970847f000001826e670189736563703235366b" +
        "31a10313d14211e0287b2361a1615890a9b5212080546d0a257ae4cff96cf534" +
        "992cb98375647082765f";

    [TestCase("07f8b98400000001a0" + TopicHex + "80" + RecordHex + "c782010081ff81fe", 1, "")]
    [TestCase("07f8c98400000002a0" + TopicHex + "90" + TicketHex + RecordHex + "c782010081ff81fe", 2, TicketHex)]
    public void MessageCodec_RegTopic_Matches_TopDisc_Vector(string hex, byte id, string ticket)
    {
        using RegTopicMsg message = (RegTopicMsg)DecodeOwned(Bytes.FromHexString(hex));
        AssertEncoding(message, hex);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.RequestId, Is.EqualTo(RequestId.From([0, 0, 0, id])));
            Assert.That(message.Topic, Is.EqualTo(new Hash256(TopicHex)));
            Assert.That(message.Ticket, Is.SequenceEqualTo(Bytes.FromHexString(ticket)));
            Assert.That(message.Record.ToRlpBytes(), Is.EqualTo(Bytes.FromHexString(RecordHex)));
            Assert.That(TopicDiscoveryEntry.IsSupported(message.Record), Is.True);
            Assert.That(message.Distances, Is.EqualTo(new[] { 256, 255, 254 }));
        }
    }

    [TestCase("08cb84000000010180830dbba0", 1, "", 900_000)]
    [TestCase("08da84000000010290" + TicketHex + "823039", 2, TicketHex, 12_345)]
    [TestCase("08c88400000001018080", 1, "", 0)]
    public void MessageCodec_RegConfirmation_Matches_TopDisc_Vector(string hex, int total, string ticket, long wait)
    {
        using RegConfirmationMsg message = (RegConfirmationMsg)DecodeOwned(Bytes.FromHexString(hex));
        AssertEncoding(message, hex);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.RequestId, Is.EqualTo(RequestId.From(Devp2pPingRequestId)));
            Assert.That(message.Total, Is.EqualTo(total));
            Assert.That(message.Ticket, Is.SequenceEqualTo(Bytes.FromHexString(ticket)));
            Assert.That(message.WaitTimeMilliseconds, Is.EqualTo(wait));
        }
    }

    [Test]
    public void MessageCodec_TopicQuery_Matches_TopDisc_Vector()
    {
        const string hex = "09ec8400000003a0" + TopicHex + "c582010081ff";
        using TopicQueryMsg message = (TopicQueryMsg)MessageCodec.Decode(Bytes.FromHexString(hex));
        AssertEncoding(message, hex);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.RequestId, Is.EqualTo(RequestId.From([0, 0, 0, 3])));
            Assert.That(message.Topic, Is.EqualTo(new Hash256(TopicHex)));
            Assert.That(message.Distances, Is.EqualTo(new[] { 256, 255 }));
        }
    }

    [TestCase("0af892840000000301f88a" + RecordHex, 1)]
    [TestCase("0ac7840000000301c0", 0)]
    public void MessageCodec_TopicNodes_Matches_TopDisc_Vector(string hex, int count)
    {
        using TopicNodesMsg message = (TopicNodesMsg)MessageCodec.Decode(Bytes.FromHexString(hex));
        AssertEncoding(message, hex);
        Assert.That(message.Records, Has.Count.EqualTo(count));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.RequestId, Is.EqualTo(RequestId.From([0, 0, 0, 3])));
            Assert.That(message.Total, Is.EqualTo(1));
            if (count != 0) Assert.That(message.Records[0].ToRlpBytes(), Is.EqualTo(Bytes.FromHexString(RecordHex)));
        }
    }

    private static void AssertEncoding(Discv5Message message, string hex)
    {
        using ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);
        Assert.That(encoded.AsReadOnlyMemory().Span, Is.SequenceEqualTo(Bytes.FromHexString(hex)));
    }

    [Test]
    public void MessageCodec_Requires_Owned_Memory_For_Talk_Messages()
    {
        using TalkRespMsg message = new([0, 0, 0, 4], new byte[] { 5, 6, 7, 8 });
        using ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);

        Assert.That(() => MessageCodec.Decode(encoded), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void MessageCodec_Requires_Owned_Memory_For_Tickets([Values] bool registration)
    {
        byte[] encoded = registration ? CreateTopicRequest(true, Hash256.Size) : Bytes.FromHexString("08c88400000001018080");

        Assert.That(() => MessageCodec.Decode(encoded), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void MessageCodec_Roundtrips_Nodes_From_NonZero_ArraySegment()
    {
        NodeRecord skippedRecord = CreateNodeRecord(new PrivateKey(GethNodeAPrivateKey));
        NodeRecord expectedRecord = CreateNodeRecord(new PrivateKey(GethNodeBPrivateKey));
        NodeRecord[] records = [skippedRecord, expectedRecord];
        using NodesMsg message = new([0, 0, 0, 5], 1, new ArraySegment<NodeRecord>(records, 1, 1));

        using ArrayPoolSpan<byte> encoded = MessageCodec.Encode(message);
        using Discv5Message decoded = MessageCodec.Decode(encoded);

        Assert.That(decoded, Is.InstanceOf<NodesMsg>());
        NodesMsg decodedNodes = (NodesMsg)decoded;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decodedNodes.RequestId, Is.EqualTo(message.RequestId));
            Assert.That(decodedNodes.Total, Is.EqualTo(message.Total));
            Assert.That(decodedNodes.Records.Count, Is.EqualTo(1));
        }
        Assert.That(decodedNodes.Records[0].ToString(), Is.EqualTo(expectedRecord.ToString()));
    }

    private static string[] InvalidEnrKinds =>
        ["oversized", "scalar", "empty-record", "missing-sequence", "missing-value", "eth-scalar", "eth-flat", "eth-empty",
            "truncated-sequence", "truncated-port", "truncated-fork-id", "truncated-long-prefix", "truncated-long-value", "truncated-large-length",
            "truncated-five-byte-length"];

    [Test]
    public void MessageCodec_Skips_Invalid_Enrs_In_Nodes([ValueSource(nameof(InvalidEnrKinds))] string invalidKind)
    {
        NodeRecord expectedRecord = CreateNodeRecord(new PrivateKey(GethNodeBPrivateKey));
        byte[] invalidRecord = new byte[304];
        invalidRecord[0] = 0xf9;
        invalidRecord[1] = 0x01;
        invalidRecord[2] = 0x2d;

        if (invalidKind == "scalar") invalidRecord = Rlp.Encode(new byte[] { 1, 2, 3 });
        if (invalidKind == "empty-record") invalidRecord = RlpTestHelper.EncodeSequence();
        if (invalidKind == "missing-sequence") invalidRecord = RlpTestHelper.EncodeSequence([Rlp.Encode(new byte[64])]);
        if (invalidKind == "missing-value") invalidRecord = RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[64]), Rlp.Encode(1), Rlp.Encode("eth"u8));
        if (invalidKind.StartsWith("eth-", StringComparison.Ordinal))
        {
            byte[] eth = invalidKind switch
            {
                "eth-scalar" => Rlp.Encode(new byte[] { 1, 2, 3 }),
                "eth-flat" => RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[] { 1, 2, 3, 4 }), Rlp.Encode(0)),
                _ => RlpTestHelper.EncodeSequence()
            };
            invalidRecord = RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[64]), Rlp.Encode(1), Rlp.Encode("eth"u8), eth);
        }
        if (invalidKind.StartsWith("truncated-", StringComparison.Ordinal))
        {
            // The last value declares more bytes than the record holds.
            byte[] tail = invalidKind switch
            {
                "truncated-sequence" => [0x84, 0x75, 0x69],
                "truncated-port" => [0x01, .. Rlp.Encode("udp"u8), 0x83, 0x23, 0x28],
                "truncated-long-prefix" => [0xb9, 0x01],
                "truncated-long-value" => [0xb8, 0x38, 0x01],
                "truncated-large-length" => [0xbb, 0xff, 0xff, 0xff, 0xff],
                "truncated-five-byte-length" => [0xbc, 0x01, 0x00, 0x00, 0x00, 0x00],
                _ => [0x01, .. Rlp.Encode("eth"u8), 0xc6, 0xc5, .. Rlp.Encode(new byte[] { 1, 2, 3, 4 })]
            };
            invalidRecord = RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[64]), tail);
        }

        byte[] data = RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[] { 1 }),
            Rlp.Encode(1),
            RlpTestHelper.EncodeSequence(invalidRecord, expectedRecord.ToRlpBytes(), invalidRecord));
        byte[] message = new byte[data.Length + 1];
        message[0] = (byte)MessageType.Nodes;
        data.CopyTo(message.AsSpan(1));

        int exceptions = 0;
        int threadId = Environment.CurrentManagedThreadId;
        void OnException(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == threadId) exceptions++;
        }

        Discv5Message decoded;
        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            decoded = MessageCodec.Decode(message);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnException;
        }
        using Discv5Message ownedDecoded = decoded;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exceptions, Is.Zero);
            Assert.That(decoded, Is.InstanceOf<NodesMsg>());
        }
        NodesMsg nodes = (NodesMsg)decoded;
        Assert.That(nodes.Records.Count, Is.EqualTo(1));
        Assert.That(nodes.Records[0].ToString(), Is.EqualTo(expectedRecord.ToString()));
    }

    [Test]
    public void MessageCodec_Rejects_Too_Many_FindNode_Distances()
    {
        byte[][] distances = new byte[Distances.MaxCount + 1][];
        Array.Fill(distances, Rlp.Encode(1));
        byte[] message = CreateMessage(MessageType.FindNode, RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[] { 1 }), RlpTestHelper.EncodeSequence(distances)));

        Assert.That(() => MessageCodec.Decode(message), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void MessageCodec_Enforces_Nodes_Record_Count_Before_Validation([Values] bool topic, [Range(15, 17)] int count)
    {
        byte[][] records = new byte[count][];
        Array.Fill(records, RlpTestHelper.OfEmptyByteArray);
        records[^1] = Bytes.FromHexString(RecordHex);
        byte[] message = CreateNodes(topic, records);

        if (count > 16)
        {
            AssertDecodeOwnedThrows(message);
            return;
        }

        using Discv5Message decoded = MessageCodec.Decode(message);
        IReadOnlyList<NodeRecord> valid = topic ? ((TopicNodesMsg)decoded).Records : ((NodesMsg)decoded).Records;
        Assert.That(valid, Has.Count.EqualTo(1));
        Assert.That(valid[0].ToRlpBytes(), Is.EqualTo(records[^1]));
    }

    [Test]
    public void MessageCodec_Skips_Invalid_Enrs_Between_Valid_Records([Values] bool topic, [Values("tcp", "tcp6", "udp", "udp6")] string key)
    {
        NodeRecord WithPort(int port) => TestEnrBuilder.BuildSigned(new PrivateKey(GethNodeAPrivateKey),
            tcpPort: null, udpPort: null, configureExtras: record => record.SetEntry(key switch
            {
                "tcp" => new TcpEntry(port),
                "tcp6" => new Tcp6Entry(port),
                "udp" => new UdpEntry(port),
                _ => new Udp6Entry(port)
            }));

        byte[] first = WithPort(0).ToRlpBytes();
        byte[] last = WithPort(ushort.MaxValue).ToRlpBytes();
        byte[] invalidPort = WithPort(ushort.MaxValue + 1).ToRlpBytes();
        byte[] invalidIdentity = RlpTestHelper.EncodeSequence(Rlp.Encode(new byte[64]), Rlp.Encode(1), Rlp.Encode("id"u8), Rlp.Encode("v5"u8));
        using Discv5Message decoded = MessageCodec.Decode(CreateNodes(topic, first, invalidPort, invalidIdentity, last));

        IReadOnlyList<NodeRecord> records = topic ? ((TopicNodesMsg)decoded).Records : ((NodesMsg)decoded).Records;
        Assert.That(records, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(records[0].ToRlpBytes(), Is.EqualTo(first));
            Assert.That(records[1].ToRlpBytes(), Is.EqualTo(last));
        }
    }

    private static byte[] CreateNodes(bool topic, params byte[][] records)
        => CreateMessage(topic ? MessageType.TopicNodes : MessageType.Nodes,
            RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(1), RlpTestHelper.EncodeSequence(records)));

    [Test]
    public void MessageCodec_Enforces_Topic_Distance_Count([Values] bool registration, [Range(255, 257)] int count)
    {
        byte[][] distances = new byte[count][];
        Array.Fill(distances, Rlp.Encode(1));
        byte[] message = CreateTopicRequest(registration, Hash256.Size, distances);

        if (count > 256)
        {
            AssertDecodeOwnedThrows(message);
            return;
        }

        using Discv5Message decoded = DecodeOwned(message);
        Distances hints = registration ? ((RegTopicMsg)decoded).Distances : ((TopicQueryMsg)decoded).Distances;
        Assert.That(hints, Has.Count.EqualTo(count));
    }

    [Test]
    public void MessageCodec_Rejects_Invalid_Topic_Length([Values] bool registration, [Values(31, 33)] int length)
        => AssertDecodeOwnedThrows(CreateTopicRequest(registration, length));

    [Test]
    public void MessageCodec_Preserves_Ignored_Topic_Hint_Positions([Values] bool registration)
    {
        byte[] message = CreateTopicRequest(registration, Hash256.Size, Rlp.Encode(0), Rlp.Encode(257), Rlp.Encode(ulong.MaxValue), Rlp.Encode(254));
        using Discv5Message decoded = DecodeOwned(message);

        Distances hints = registration ? ((RegTopicMsg)decoded).Distances : ((TopicQueryMsg)decoded).Distances;
        Assert.That(hints, Is.EqualTo(new[] { 0, 257, int.MaxValue, 254 }));
    }

    private static byte[] CreateTopicRequest(bool registration, int topicLength, params byte[][] distances)
    {
        byte[] topic = Rlp.Encode(new byte[topicLength]);
        byte[] hints = RlpTestHelper.EncodeSequence(distances);
        return registration
            ? CreateMessage(MessageType.RegTopic, RlpTestHelper.EncodeSequence(Rlp.Encode(1), topic,
                RlpTestHelper.OfEmptyByteArray, Bytes.FromHexString(RecordHex), hints))
            : CreateMessage(MessageType.TopicQuery, RlpTestHelper.EncodeSequence(Rlp.Encode(1), topic, hints));
    }

    [Test]
    public void MessageCodec_RegTopic_With_Invalid_Signature_Reaches_Registrar()
    {
        byte[] record = Bytes.FromHexString(RecordHex);
        record[5] ^= 1;
        byte[] message = CreateMessage(MessageType.RegTopic, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(Hash256.Zero),
            RlpTestHelper.OfEmptyByteArray, record, RlpTestHelper.OfEmptyList));

        using RegTopicMsg decoded = (RegTopicMsg)DecodeOwned(message);
        Assert.That(new NodeRecordSigner(new Ecdsa()).Verify(decoded.Record), Is.False);
    }

    [Test]
    public void MessageCodec_Rejects_Undecodable_RegTopic_Enr()
        => AssertDecodeOwnedThrows(CreateMessage(MessageType.RegTopic, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(Hash256.Zero),
            RlpTestHelper.OfEmptyByteArray, RlpTestHelper.OfEmptyList, RlpTestHelper.OfEmptyList)));

    [Test]
    public void MessageCodec_Rejects_RegTopic_With_Oversized_Signed_Record()
    {
        using PrivateKey key = new(GethNodeAPrivateKey);
        byte[] version = new byte[200];
        version[0] = 1;
        NodeRecord record = TestEnrBuilder.BuildSigned(key, configureExtras: enr =>
            enr.SetEntry(new TopicDiscoveryEntry(version)));
        byte[] encoded = record.ToRlpBytes();
        Assert.That(encoded, Has.Length.GreaterThan(300));
        AssertDecodeOwnedThrows(CreateMessage(MessageType.RegTopic, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(Hash256.Zero),
            RlpTestHelper.OfEmptyByteArray, encoded, RlpTestHelper.OfEmptyList)));
    }

    [Test]
    public void MessageCodec_Rejects_RegTopic_With_Record_Before_Ticket()
        => AssertDecodeOwnedThrows(CreateMessage(MessageType.RegTopic, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(Hash256.Zero),
            Bytes.FromHexString(RecordHex), RlpTestHelper.OfEmptyByteArray, RlpTestHelper.OfEmptyList)));

    [Test]
    public void MessageCodec_Rejects_Extra_Data_After_Topic_Distances([Values] bool registration, [Values] bool insideSequence)
    {
        byte[] message = CreateTopicRequest(registration, Hash256.Size, Rlp.Encode(1), Rlp.Encode(2), Rlp.Encode(3), Rlp.Encode(4));
        byte[] malformed = insideSequence
            ? [message[0], .. RlpTestHelper.WithTrailingItem(message.AsSpan(1))]
            : [.. message, 0x80];
        AssertDecodeOwnedThrows(malformed);
    }

    [Test]
    public void MessageCodec_Rejects_Total_Greater_Than_255([Values] bool confirmation)
    {
        byte[] message = confirmation
            ? CreateMessage(MessageType.RegConfirmation, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(256), RlpTestHelper.OfEmptyByteArray, Rlp.Encode(0)))
            : CreateMessage(MessageType.TopicNodes, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(256), RlpTestHelper.OfEmptyList));

        AssertDecodeOwnedThrows(message);
    }

    [TestCase("887ffffffffffffffe", long.MaxValue - 1)]
    [TestCase("887fffffffffffffff", long.MaxValue)]
    [TestCase("888000000000000000", long.MaxValue)]
    [TestCase("89010000000000000000", long.MaxValue)]
    public void MessageCodec_Saturates_RegConfirmation_Wait_Time(string wait, long expected)
    {
        byte[] message = CreateMessage(MessageType.RegConfirmation, RlpTestHelper.EncodeSequence(Rlp.Encode(1), Rlp.Encode(255),
            RlpTestHelper.OfEmptyByteArray, Bytes.FromHexString(wait)));
        using RegConfirmationMsg decoded = (RegConfirmationMsg)DecodeOwned(message);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Total, Is.EqualTo(255));
            Assert.That(decoded.WaitTimeMilliseconds, Is.EqualTo(expected));
        }
    }

    [Test]
    public void MessageCodec_Rejects_Noncanonical_RegConfirmation_Wait_Time()
        => AssertDecodeOwnedThrows(Bytes.FromHexString("08c401018000"));

    private static PacketCodec CreateCodec(PrivateKey privateKey)
        => new(
            new InsecureProtectedPrivateKey(privateKey),
            new CryptoRandom(),
            new EthereumEcdsa(0));

    private static byte[] CreateDevp2pPingPacketBytes()
        => Bytes.FromHexString(
            "0x00000000000000000000000000000000088b3d4342774649325f313964a39e55" +
            "ea96c005ad52be8c7560413a7008f16c9e6d2f43bbea8814a546b7409ce783d3" +
            "4c4f53245d08dab84102ed931f66d1492acb308fa1c6715b9d139b81acbdcc");

    private static NodeRecord CreateNodeRecord(PrivateKey privateKey) =>
        TestEnrBuilder.BuildSigned(privateKey, tcpPort: null, udpPort: null);

    private static byte[] CreateMessage(MessageType messageType, byte[] payload)
    {
        byte[] message = new byte[payload.Length + 1];
        message[0] = (byte)messageType;
        payload.CopyTo(message.AsSpan(1));
        return message;
    }

    private static Discv5Message DecodeOwned(byte[] message)
    {
        ArrayPoolSpan<byte> owner = new(message.Length);
        message.CopyTo(owner);
        return MessageCodec.DecodeOwned(owner.AsReadOnlyMemory(), owner);
    }

    private static void AssertDecodeOwnedThrows(byte[] message)
        => Assert.That(() => { using Discv5Message decoded = DecodeOwned(message); }, Throws.InstanceOf<RlpReaderException>());

    private static void AssertRequestId(RequestId requestId, ReadOnlySpan<byte> expected)
    {
        Assert.That(requestId.Length, Is.EqualTo(expected.Length));

        Span<byte> actual = stackalloc byte[RequestId.MaxLength];
        requestId.CopyTo(actual);
        Assert.That(actual[..requestId.Length].SequenceEqual(expected), Is.True);
    }
}
