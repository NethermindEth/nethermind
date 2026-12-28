// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Text;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Network.Enr.Test;

public class NodeRecordSignerTests
{
    [Test]
    public void FromBytes_requires_unique_empty_keys([Values] bool duplicate)
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        List<(byte[] Key, byte[] Value)> entries = [([], Rlp.Encode(1))];
        if (duplicate) entries.Add(([], Rlp.Encode(2)));
        entries.Add(("id"u8.ToArray(), EncodeString("v4")));
        entries.Add(("secp256k1"u8.ToArray(), Rlp.Encode(privateKey.CompressedPublicKey.Bytes)));
        byte[] encoded = CreateSignedRawRecord(privateKey, entries.ToArray());

        if (duplicate)
        {
            Assert.That(() => NodeRecord.FromBytes(encoded, new Ecdsa()), Throws.TypeOf<RlpReaderException>());
        }
        else
        {
            NodeRecord record = NodeRecord.FromBytes(encoded, new Ecdsa());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(record.HasEntry(string.Empty), Is.True);
                Assert.That(record.ToRlpBytes(), Is.EqualTo(encoded));
                Assert.That(new NodeRecordSigner(new Ecdsa()).Verify(record), Is.True);
            }
        }
    }

    [Test]
    public void Verify_uses_original_content_order_for_unknown_unicode_keys()
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        byte[] encoded = CreateSignedRawRecord(privateKey,
            ("id"u8.ToArray(), EncodeString("v4")),
            ("secp256k1"u8.ToArray(), Rlp.Encode(privateKey.CompressedPublicKey.Bytes)),
            (Encoding.UTF8.GetBytes("\ue000"), Rlp.Encode(1)),
            (Encoding.UTF8.GetBytes("\U00010000"), Rlp.Encode(2)));

        NodeRecord record = NodeRecord.FromBytes(encoded, new Ecdsa());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(record.ToRlpBytes(), Is.EqualTo(encoded));
            Assert.That(new NodeRecordSigner(new Ecdsa()).Verify(record), Is.True);
        }
        encoded[^1] ^= 1;
        Assert.That(() => NodeRecord.FromBytes(encoded, new Ecdsa()), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void FromBytes_rejects_compressed_key_outside_curve()
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        byte[] publicKey = new byte[CompressedPublicKey.LengthInBytes];
        publicKey.AsSpan().Fill(0xff);
        publicKey[0] = 2;
        byte[] encoded = CreateSignedRawRecord(privateKey,
            ("id"u8.ToArray(), EncodeString("v4")), ("secp256k1"u8.ToArray(), Rlp.Encode(publicKey)));
        Assert.That(() => NodeRecord.FromBytes(encoded, new Ecdsa()), Throws.TypeOf<RlpReaderException>());
    }

    [Test]
    public void Deserialize_rejects_wrong_address_family([Values] bool ipv6)
    {
        byte[] encoded = CreateRecord(("id", EncodeString("v4")),
            (ipv6 ? "ip6" : "ip", Rlp.Encode(new byte[ipv6 ? 4 : 16])));
        NodeRecordSigner signer = new(new Ecdsa());
        RlpReader reader = new(encoded);
        Assert.That(signer.TryDeserialize(ref reader, out _), Is.False);
    }

    [Test]
    public void Signed_record_preserves_binary_keys_when_reencoded()
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        byte[] encoded = CreateSignedRawRecord(privateKey,
            ("id"u8.ToArray(), EncodeString("v4")),
            ("secp256k1"u8.ToArray(), Rlp.Encode(privateKey.CompressedPublicKey.Bytes)),
            ([0xfe], Rlp.Encode(1)), ([0xff], Rlp.Encode(2)));
        NodeRecord record = NodeRecord.FromBytes(encoded, new Ecdsa());
        new NodeRecordSigner(new Ecdsa(), privateKey).Sign(record);
        Assert.That(record.ToRlpBytes(), Is.EqualTo(encoded));
    }

    [Test]
    public void Deserialize_rejects_invalid_compressed_key_prefix([Values(0, 4, 6, 255)] byte prefix)
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        byte[] publicKey = [.. privateKey.CompressedPublicKey.Bytes];
        publicKey[0] = prefix;
        byte[] encoded = CreateRecord(("id", EncodeString("v4")), ("secp256k1", Rlp.Encode(publicKey)));
        NodeRecordSigner signer = new(new Ecdsa());
        RlpReader reader = new(encoded);
        Assert.That(signer.TryDeserialize(ref reader, out _), Is.False);
    }

    private static byte[] CreateSignedRawRecord(PrivateKey privateKey, params (byte[] Key, byte[] Value)[] entries)
    {
        List<byte[]> content = [Rlp.Encode(1UL)];
        foreach ((byte[] key, byte[] value) in entries)
        {
            content.Add(Rlp.Encode(key));
            content.Add(value);
        }
        ValueHash256 hash = Keccak.Compute(EncodeSequence(content));
        Signature signature = new Ecdsa().Sign(privateKey, in hash);
        content.Insert(0, Rlp.Encode(signature.Bytes));
        return EncodeSequence(content);

        static byte[] EncodeSequence(List<byte[]> items)
        {
            int length = 0;
            foreach (byte[] item in items) length += item.Length;
            byte[] encoded = new byte[Rlp.LengthOfSequence(length)];
            RlpWriter writer = RlpWriter.ContentWriter(encoded);
            writer.StartSequence(length);
            foreach (byte[] item in items) writer.WriteEncoded(item);
            return encoded;
        }
    }

    [Test]
    public void TryDeserialize_rejects_truncated_tcp_value()
    {
        byte[] encoded = [0xf8, 0x4f, 0xb8, 0x40, .. new byte[64], .. Convert.FromHexString("01826964827634837463708276")];
        RlpReader reader = new(encoded);
        NodeRecordSigner signer = new(new Ecdsa());
        Assert.That(signer.TryDeserialize(ref reader, out _), Is.False);
    }

    private const string TestPrivateKey = "b71c71a67e1177ad4e901695e1b4b9ee17ae16c6668d313eac2f96dbcda3f291";

    [Test(Description = "https://eips.ethereum.org/EIPS/eip-778")]
    public void Is_correct_on_eip_test_vector()
    {
        const string expectedEnrString = "enr:" +
                                         "-IS4QHCYrYZbAKWCBRlAy5zzaDZXJBGkcnh4MHcBFZntXNFrdvJjX04jRzjzCBOo" +
                                         "nrkTfj499SZuOh8R33Ls8RRcy5wBgmlkgnY0gmlwhH8AAAGJc2VjcDI1NmsxoQPK" +
                                         "Y0yuDUmstAHYpMa2_oxVtw0RW_QAdpzBQA8yWM0xOIN1ZHCCdl8";

        // go back from Base64Url - also added the '=' padding at the end of the previous string
        // just to check how RLP should look (for debugging the test)
        string expectedEnrStringNonRfcBase64 = expectedEnrString
            .Replace("enr:", string.Empty)
            .Replace('-', '+')
            .Replace('_', '/') + /*padding*/ "=";

        byte[] expected = Convert.FromBase64String(expectedEnrStringNonRfcBase64);
        string expectedHexString = expected.ToHexString();
        Console.WriteLine("expected: " + expectedHexString);

        Ecdsa ecdsa = new();
        PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(ecdsa, privateKey);
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new IpEntry(
            new IPAddress(Bytes.FromHexString("7f000001"))));
        nodeRecord.SetEntry(new UdpEntry(
            BinaryPrimitives.ReadInt16BigEndian(Bytes.FromHexString("765f"))));
        nodeRecord.SetEntry(new SecP256k1Entry(
            // new CompressedPublicKey("03a448f24c6d18e575453db13171562b71999873db5b286df957af199ec94617f7")));
            new CompressedPublicKey("03ca634cae0d49acb401d8a4c6b6fe8c55b70d115bf400769cc1400f3258cd3138")));
        nodeRecord.EnrSequence = 1; // override

        signer.Sign(nodeRecord);
        string enrString = nodeRecord.ToString();
        Assert.That(enrString, Is.EqualTo(expectedEnrString));
    }

    [Test(Description = "https://eips.ethereum.org/EIPS/eip-778")]
    public void Can_verify_signature()
    {
        const string expectedEnrString = "enr:" +
                                         "-IS4QHCYrYZbAKWCBRlAy5zzaDZXJBGkcnh4MHcBFZntXNFrdvJjX04jRzjzCBOo" +
                                         "nrkTfj499SZuOh8R33Ls8RRcy5wBgmlkgnY0gmlwhH8AAAGJc2VjcDI1NmsxoQPK" +
                                         "Y0yuDUmstAHYpMa2_oxVtw0RW_QAdpzBQA8yWM0xOIN1ZHCCdl8";

        // go back from Base64Url - also added the '=' padding at the end of the previous string
        // just to check how RLP should look (for debugging the test)
        string expectedEnrStringNonRfcBase64 = expectedEnrString
            .Replace("enr:", string.Empty)
            .Replace('-', '+')
            .Replace('_', '/') + /*padding*/ "=";
        byte[] expected = Convert.FromBase64String(expectedEnrStringNonRfcBase64);
        string expectedHexString = expected.ToHexString();
        Console.WriteLine("expected: " + expectedHexString);

        Ecdsa ecdsa = new();
        PrivateKey privateKey = new(TestPrivateKey);

        NodeRecordSigner signer = new(ecdsa, privateKey);
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new IpEntry(
            new IPAddress(Bytes.FromHexString("7f000001"))));
        nodeRecord.SetEntry(new UdpEntry(
            BinaryPrimitives.ReadInt16BigEndian(Bytes.FromHexString("765f"))));

        CompressedPublicKey compressedPublicKey =
            new("03ca634cae0d49acb401d8a4c6b6fe8c55b70d115bf400769cc1400f3258cd3138");
        nodeRecord.SetEntry(new SecP256k1Entry(
            // new CompressedPublicKey("03a448f24c6d18e575453db13171562b71999873db5b286df957af199ec94617f7")));
            compressedPublicKey));

        nodeRecord.EnrSequence = 1; // override

        signer.Sign(nodeRecord);
        Assert.That(signer.Verify(nodeRecord), Is.True);
    }

    [Test]
    public void Quic_endpoints_roundtrip_with_their_address_family([Values] bool ipv6)
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(new Ecdsa(), privateKey);
        IPAddress address = IPAddress.Parse(ipv6 ? "2001:db8::1" : "192.0.2.1");
        NodeRecord record = new();
        record.SetEntry(ipv6 ? new Ip6Entry(address) : new IpEntry(address));
        record.SetEntry(ipv6 ? new Quic6Entry(9051) : new QuicEntry(9051));
        record.SetEntry(ipv6 ? new Tcp6Entry(9050) : new TcpEntry(9050));
        record.SetEntry(ipv6 ? new Udp6Entry(9000) : new UdpEntry(9000));
        record.SetEntry(new SecP256k1Entry(privateKey.CompressedPublicKey));
        signer.Sign(record);
        byte[] encoded = record.ToRlpBytes();

        RlpReader reader = new(encoded);
        NodeRecord decoded = signer.Deserialize(ref reader);
        bool hasQuic = decoded.TryGetQuicEndpoint(address.AddressFamily, out IPEndPoint? endpoint);
        bool validSignature = signer.Verify(decoded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.Remaining, Is.Zero);
            Assert.That(hasQuic, Is.True);
            Assert.That(endpoint, Is.EqualTo(new IPEndPoint(address, 9051)));
            Assert.That(decoded.GetValue<int>(ipv6 ? EnrContentKey.Tcp6 : EnrContentKey.Tcp), Is.EqualTo(9050));
            Assert.That(decoded.GetValue<int>(ipv6 ? EnrContentKey.Udp6 : EnrContentKey.Udp), Is.EqualTo(9000));
            Assert.That(validSignature, Is.True);
            Assert.That(decoded.ToRlpBytes(), Is.EqualTo(encoded));
        }
    }

    [Test]
    public void Verification_accepts_both_recovery_parities_and_rejects_changed_content([Values(0, 1)] int recoveryId)
    {
        using PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(new Ecdsa(), privateKey);
        NodeRecord record = new();
        record.SetEntry(new SecP256k1Entry(privateKey.CompressedPublicKey));
        for (ulong sequence = 0; ; sequence++)
        {
            Assert.That(sequence, Is.LessThan(100UL), "Could not find a signature with the requested recovery parity");
            record.EnrSequence = sequence;
            signer.Sign(record);
            if (record.Signature!.RecoveryId == recoveryId) break;
        }

        byte[] encoded = record.ToRlpBytes();
        RlpReader reader = new(encoded);
        NodeRecord decoded = signer.Deserialize(ref reader);
        Assert.That(signer.Verify(decoded), Is.True);

        Signature signature = decoded.Signature!;
        decoded.SetEntry(new UdpEntry(30303));
        decoded.Signature = signature;
        Assert.That(signer.Verify(decoded), Is.False);
    }

    [TestCaseSource(nameof(InvalidRecordRlpCases))]
    public void Throws_when_record_is_invalid(Func<byte[]> createRecord, Type exceptionType)
    {
        NodeRecordSigner signer = new(new Ecdsa());
        Assert.That(
            () =>
            {
                RlpReader reader = new(createRecord());
                signer.Deserialize(ref reader);
            },
            Throws.TypeOf(exceptionType));
    }

    [TestCase("f897b840421561b4ed5de28a7100e0a5005ecc0ba6ba6cc18528061e811704c8794fec965cba63831051d134bdc801c0c90d31a30d241074095311ffe6628d5545478b770a83657468c7c68496516d06808269648276348269708436ed0a0a89736563703235366b31a103f5c110132b0374805d4453f55577cc9c58bb1a08f822b9b3722132e3095f69728374637082765f8375647082765f")]
    [TestCase("f897b8406fb9316953b51793ee43316fe14f2d0ac0b356b86815175c6d231840bd6f24e504bfa6492ccc1f4b0853b02ae44fbee861f52044dd08e4a23edf6187ea5e46e71583657468c7c68420c327fc80826964827634826970847f00000189736563703235366b31a102ba4be3a4095b23fe90a850709394476bf23c9788ad124325a6163f342e05a7308374637082765f8375647082765f")]
    [TestCase("f89fb8401d2ab9d1937f7d3524feec8edb45e3abc4e4a01ca227615502bcad2cd68eaf804fc5865f6a5551bd5c39f56ee4d4c005c69be3efc44f2a9ff312d71de13a62de8207ab83657468c7c6843de1adaf808269648276348269708467e4b73289736563703235366b31a102bb8f962e961a1d82dac4bc32b71e491da35bcd69e18bec31aba9b9fadd0e1a1184736e6170c08374637082765f8375647082765f")]
    public void Can_deserialize_and_verify_real_world_cases(string testCase)
    {
        Ecdsa ecdsa = new();
        PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(ecdsa, privateKey);
        RlpReader reader = new(Bytes.FromHexString(testCase));
        NodeRecord nodeRecord = signer.Deserialize(ref reader);
        string hex = nodeRecord.GetHex();
        Console.WriteLine(testCase);
        Console.WriteLine(hex);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signer.Verify(nodeRecord), Is.True);
            Assert.That(nodeRecord.ToRlpBytes(), Is.EqualTo(Bytes.FromHexString(testCase)));
        }
    }

    [Test]
    public void Can_serialize_eth_entry_as_nested_fork_id_list()
    {
        byte[] forkHash = [1, 2, 3, 4];
        const ulong next = 0x0506;
        byte[] expectedEntryBytes = Bytes.FromHexString("83657468c9c88401020304820506");

        Ecdsa ecdsa = new();
        PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(ecdsa, privateKey);
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new EthEntry(forkHash, next));
        nodeRecord.SetEntry(new SecP256k1Entry(privateKey.CompressedPublicKey));
        signer.Sign(nodeRecord);

        byte[] recordBytes = nodeRecord.ToRlpBytes();
        Assert.That(recordBytes.AsSpan().IndexOf(expectedEntryBytes), Is.GreaterThanOrEqualTo(0));

        NodeRecord decoded = NodeRecord.FromBytes(recordBytes, ecdsa);
        ForkId? forkId = decoded.GetValue<ForkId>(EnrContentKey.Eth);

        Assert.That(forkId, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkId.Value.ForkHash, Is.EqualTo(forkHash));
            Assert.That(forkId.Value.Next, Is.EqualTo(next));
        }
    }

    [Test]
    public void Can_deserialize_and_verify_eth_entry_with_future_trailing_values()
    {
        byte[] forkHash = [1, 2, 3, 4];
        const ulong next = ulong.MaxValue;

        Ecdsa ecdsa = new();
        PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(ecdsa, privateKey);
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new FutureEthEntry(forkHash, next));
        nodeRecord.SetEntry(new SecP256k1Entry(privateKey.CompressedPublicKey));
        signer.Sign(nodeRecord);
        byte[] recordBytes = nodeRecord.ToRlpBytes();

        NodeRecord decoded = NodeRecord.FromBytes(recordBytes, ecdsa);
        ForkId? forkId = decoded.GetValue<ForkId>(EnrContentKey.Eth);

        Assert.That(forkId, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkId.Value.ForkHash, Is.EqualTo(forkHash));
            Assert.That(forkId.Value.Next, Is.EqualTo(next));
            Assert.That(decoded.ToRlpBytes(), Is.EqualTo(recordBytes));
        }
    }

    [Test]
    public void Eth_entry_rejects_fork_hash_with_wrong_length([Values(0, 3, 5)] int forkHashLength)
    {
        byte[] forkHash = new byte[forkHashLength];
        Assert.That(() => new EthEntry(forkHash, 0UL), Throws.TypeOf<ArgumentException>());
    }

    [TestCaseSource(nameof(InvalidRecordByteCases))]
    public void FromBytes_throws_when_record_bytes_are_invalid(Func<byte[]> createRecordBytes)
        => Assert.That(() => NodeRecord.FromBytes(createRecordBytes()), Throws.TypeOf<RlpReaderException>());

    [TestCaseSource(nameof(TruncatedValueCases))]
    [TestCaseSource(nameof(MalformedValueCases))]
    public void TryDeserialize_returns_false_when_record_is_malformed(Func<byte[]> createRecord)
    {
        NodeRecordSigner signer = new(new Ecdsa());
        bool deserialized = true;
        Assert.That(() =>
        {
            RlpReader reader = new(createRecord());
            deserialized = signer.TryDeserialize(ref reader, out _);
        }, Throws.Nothing);
        Assert.That(deserialized, Is.False);
    }

    [TestCaseSource(nameof(TruncatedValueCases))]
    [TestCaseSource(nameof(MalformedValueCases))]
    public void FromBytes_throws_rlp_exception_when_record_is_malformed(Func<byte[]> createRecord)
        => Assert.That(() => NodeRecord.FromBytes(createRecord()), Throws.TypeOf<RlpReaderException>());

    [Test]
    public void Cannot_verify_when_signature_missing()
    {
        PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(new Ecdsa(), privateKey);
        NodeRecord nodeRecord = new();
        Assert.Throws<Exception>(() => _ = signer.Verify(nodeRecord));
    }

    private static byte[] CreateRecord(params (string Key, byte[] Value)[] entries)
    {
        byte[] signature = new byte[64];
        int contentLength = Rlp.LengthOf(signature) + Rlp.LengthOf(1UL);
        foreach ((string key, byte[] value) in entries)
        {
            contentLength += Rlp.LengthOf(key) + value.Length;
        }

        byte[] record = new byte[Rlp.LengthOfSequence(contentLength)];
        RlpWriter writer = RlpWriter.ContentWriter(record);
        writer.StartSequence(contentLength);
        writer.Encode(signature);
        writer.Encode(1UL);
        foreach ((string key, byte[] value) in entries)
        {
            writer.Encode(key);
            writer.WriteEncoded(value);
        }

        return record;
    }

    private static IEnumerable<TestCaseData> InvalidRecordRlpCases()
    {
        yield return InvalidRecordCase(
            CreateNonSequenceRecord,
            typeof(RlpReaderException),
            "Throws_when_record_is_not_a_sequence");

        yield return InvalidRecordCase(
            CreateRecordWithDeclaredLengthOverLimit,
            typeof(RlpReaderException),
            "Throws_when_declared_record_payload_is_bigger_than_300_bytes");

        yield return InvalidRecordCase(
            CreateEncodedRecordOverLimit,
            typeof(RlpReaderException),
            "Throws_when_encoded_record_is_bigger_than_300_bytes");

        yield return InvalidRecordCase(
            CreateRecordWithOversizedSignature,
            typeof(RlpLimitException),
            "Throws_when_signature_is_too_long");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                (EnrContentKey.Udp, Rlp.Encode(30303)),
                (EnrContentKey.Id, EncodeString("v4"))),
            typeof(RlpReaderException),
            "Throws_when_keys_are_not_sorted");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                (EnrContentKey.Id, EncodeString("v4")),
                (EnrContentKey.Id, EncodeString("v4"))),
            typeof(RlpReaderException),
            "Throws_when_keys_are_duplicated");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                ("", Rlp.Encode(1)),
                ("", Rlp.Encode(1)),
                (EnrContentKey.Id, EncodeString("v4"))),
            typeof(RlpReaderException),
            "Throws_when_empty_keys_are_duplicated");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                ("z", Rlp.Encode(Array.Empty<byte>()))),
            typeof(RlpReaderException),
            "Throws_when_id_is_missing");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                (EnrContentKey.Id, EncodeString(string.Empty))),
            typeof(RlpReaderException),
            "Throws_when_id_is_empty");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                (EnrContentKey.Id, EncodeString("V4"))),
            typeof(RlpReaderException),
            "Throws_when_id_has_wrong_case");

        yield return InvalidRecordCase(
            static () => CreateRecord(
                (EnrContentKey.Id, EncodeString("v5"))),
            typeof(RlpReaderException),
            "Throws_when_id_is_not_v4");
    }

    private static IEnumerable<TestCaseData> InvalidRecordByteCases()
    {
        yield return new TestCaseData((Func<byte[]>)CreateRecordWithTrailingBytes)
            .SetName("FromBytes_throws_when_record_has_trailing_bytes");

        yield return new TestCaseData((Func<byte[]>)CreateRecordWithUnrecoverableSignature)
            .SetName("FromBytes_throws_when_signature_cannot_recover");

        yield return new TestCaseData((Func<byte[]>)CreateRecordWithInvalidSignature)
            .SetName("FromBytes_throws_when_signature_does_not_match_public_key");
    }

    private static IEnumerable<TestCaseData> TruncatedValueCases()
    {
        // The signature declares 64 bytes and the record ends after 2.
        yield return new TestCaseData((Func<byte[]>)(static () => [0xc4, 0xb8, 0x40, 0x01, 0x02]))
            .SetName("{m}(signature)");

        // The sequence declares 4 bytes and the record ends after 2.
        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordEndingWith(0x84, 0x75, 0x69)))
            .SetName("{m}(sequence)");

        // The key declares 3 bytes and the record ends after 2.
        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordEndingWith([0x01, .. Rlp.Encode("udp"u8)[..^1]])))
            .SetName("{m}(key)");

        // The udp port declares 3 bytes and the record ends after 2.
        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordEndingWith([0x01, .. Rlp.Encode("udp"u8), 0x83, 0x23, 0x28])))
            .SetName("{m}(udp port)");

        // The tcp port declares 2 bytes and the record ends after 1.
        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordEndingWith([0x01, .. Rlp.Encode("tcp"u8), 0x82, 0x76])))
            .SetName("{m}(tcp port)");

        // The fork id is empty and ends the record, so the fork hash is missing.
        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordEndingWith([0x01, .. Rlp.Encode("eth"u8), 0xc1, 0xc0])))
            .SetName("{m}(eth empty fork id)");

        // The fork id ends after its fork hash, at the end of the record, so the next fork is missing.
        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordEndingWith([0x01, .. Rlp.Encode("eth"u8), 0xc6, 0xc5, .. Rlp.Encode(new byte[] { 1, 2, 3, 4 })])))
            .SetName("{m}(eth fork id)");
    }

    private static IEnumerable<TestCaseData> MalformedValueCases()
    {
        yield return new TestCaseData((Func<byte[]>)(static () => [0xf8]))
            .SetName("{m}(list prefix without its length)");

        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecordWithSignatureLength(63, (EnrContentKey.Id, EncodeString("v4")))))
            .SetName("{m}(short signature)");

        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecord(
                (EnrContentKey.Id, EncodeString("v4")),
                (EnrContentKey.Ip, Rlp.Encode(new byte[5])))))
            .SetName("{m}(ip of 5 bytes)");

        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecord(
                (EnrContentKey.Id, EncodeString("v4")),
                (EnrContentKey.SecP256k1, Rlp.Encode(new byte[32])))))
            .SetName("{m}(public key of 32 bytes)");

        yield return new TestCaseData((Func<byte[]>)(static () => CreateRecord(
                (EnrContentKey.Id, EncodeString("v4")),
                (EnrContentKey.Udp, Rlp.Encode(new byte[] { 0x00, 0x50 })))))
            .SetName("{m}(udp port with a leading zero)");
    }

    /// <summary>Creates a record holding a 64-byte signature followed by <paramref name="tail"/>.</summary>
    private static byte[] CreateRecordEndingWith(params byte[] tail)
        => RlpCodec.Write(tail, static (ref RlpWriter writer, byte[] tail) => writer.WriteSequence(tail, static (ref RlpWriter writer, byte[] tail) =>
        {
            writer.Write(new byte[64]);
            writer.WriteEncoded(tail);
        }));

    private static byte[] CreateNonSequenceRecord() => EncodeString(EnrContentKey.Id);

    private static byte[] CreateRecordWithDeclaredLengthOverLimit()
    {
        Span<byte> bytes = Bytes.FromHexString("540b38f8b160f23b1cd30972338a09ba4a296e2f0cb63f76ce0b38201a8dd9aa2a9c306370904877ddab397f7845ff67ea0a1dbf094b86794bb5d739e6bda891a486098717e2fb744e04c4665d307a590c6e4141a3805de15eb1eb62b0c6ff0aa75db9559545e294e158b7dc9e4a118cf0c2c6259af2df7c1742731064df376182b2df2e714df9e87ec6492effb4de8e2a92bdb405bbe3d8ddf96622bbcb11592fdb2600356cb39fd2c36cac66e19cd1b136ac3be993ef0ed07905d95f16cc67cfbe9bc7c180b90023d55d9218bef9e052c9f655a5c2464abe24271cc1dc2f3df7d3abd926f4657b724b0435868a09f7136ec115cbc3ec1c675972315e4cc140907e4772c118d51917b16a00a7809cfa767ea3ae5557c0b972c37f77d85062910e3e15ae4613cac178220deadc6d729da20c85166e8532d8f88cd246e6102f5268cd5e29796d06713d0f684e096e5edfca6b6c7adf9e51e10f5140d92216123eb31984a61d5a9caf904a2e12f3f479b27d75aeafe0d35b8995468aa12ba7d8f17fbb0aeea63b4d2c74e43b60e06a62bed5ee3ae34f5d74465087b5932865a2cb41f1fdaa9b2b9143fe1923d7f0e4b18a3139ee469df8e6cfea46101674e5fde4c84f9f9d77dee3d0545897a69d9eb42ccc48b699baa9d932dc36783da3580a78abc68b20a1f8bda90afb5ed78a9ac46e63792182b7669e4daaf3ca7e9b5690a3bbf0a184b14470f899582d4a0423897a295441b4bf27db3d2e8adf41824538942198a064bc489fd0936e11f5266146432a8efc992e1d304a4ab6bf661fa1ab3b59d1f14155c5e6a8d1e9eed717bee86a9b6bdabde638c0d1");
        byte[] rlp = new byte[600];
        RlpWriter writer = RlpWriter.ContentWriter(rlp);
        writer.StartSequence(500);
        writer.Encode(bytes[..500]);
        return rlp.AsSpan(0, writer.Length).ToArray();
    }

    private static byte[] CreateEncodedRecordOverLimit()
    {
        byte[] filler = FindFillerForOversizedEncodedRecord();
        return CreateRecord(
            (EnrContentKey.Id, EncodeString("v4")),
            ("z", Rlp.Encode(filler)));
    }

    private static byte[] CreateRecordWithOversizedSignature()
        => CreateRecordWithSignatureLength(66,
            (EnrContentKey.Id, EncodeString("v4")));

    private static byte[] CreateRecordWithSignatureLength(
        int signatureLength,
        params (string Key, byte[] Value)[] entries)
    {
        byte[] signature = new byte[signatureLength];
        int contentLength = Rlp.LengthOf(signature) + Rlp.LengthOf(1UL);
        foreach ((string key, byte[] value) in entries)
        {
            contentLength += Rlp.LengthOf(key) + value.Length;
        }

        byte[] record = new byte[Rlp.LengthOfSequence(contentLength)];
        RlpWriter writer = RlpWriter.ContentWriter(record);
        writer.StartSequence(contentLength);
        writer.Encode(signature);
        writer.Encode(1UL);
        foreach ((string key, byte[] value) in entries)
        {
            writer.Encode(key);
            writer.WriteEncoded(value);
        }

        return record;
    }

    private static byte[] CreateRecordWithTrailingBytes()
    {
        byte[] recordBytes = Bytes.FromHexString(
            "f897b840421561b4ed5de28a7100e0a5005ecc0ba6ba6cc18528061e811704c8794fec965cba63831051d134bdc801c0c90d31a30d241074095311ffe6628d5545478b770a83657468c7c68496516d06808269648276348269708436ed0a0a89736563703235366b31a103f5c110132b0374805d4453f55577cc9c58bb1a08f822b9b3722132e3095f69728374637082765f8375647082765f");
        return [.. recordBytes, 0x80];
    }

    private static byte[] CreateRecordWithUnrecoverableSignature()
    {
        byte[] publicKey = new byte[CompressedPublicKey.LengthInBytes];
        byte[] record = CreateRecord(
            (EnrContentKey.Id, EncodeString("v4")),
            (EnrContentKey.SecP256k1, Rlp.Encode(publicKey)));

        return record;
    }

    private static byte[] CreateRecordWithInvalidSignature()
    {
        Ecdsa ecdsa = new();
        PrivateKey privateKey = new(TestPrivateKey);
        NodeRecordSigner signer = new(ecdsa, privateKey);
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new SecP256k1Entry(privateKey.CompressedPublicKey));
        signer.Sign(nodeRecord);

        byte[] recordBytes = nodeRecord.ToRlpBytes().AsSpan().ToArray();
        recordBytes[4] ^= 0x01;
        return recordBytes;
    }

    private static TestCaseData InvalidRecordCase(Func<byte[]> createRecord, Type exceptionType, string name)
        => new TestCaseData(createRecord, exceptionType).SetName(name);

    private static byte[] EncodeString(string value)
    {
        byte[] bytes = new byte[Rlp.LengthOf(value)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        writer.Encode(value);
        return bytes;
    }

    private static byte[] FindFillerForOversizedEncodedRecord()
    {
        for (int i = 0; i <= 300; i++)
        {
            byte[] filler = new byte[i];
            int contentLength =
                Rlp.LengthOf(new byte[64]) +
                Rlp.LengthOf(1UL) +
                Rlp.LengthOf(EnrContentKey.Id) +
                Rlp.LengthOf("v4") +
                Rlp.LengthOf("z") +
                Rlp.LengthOf(filler);
            if (contentLength <= 300 && Rlp.LengthOfSequence(contentLength) > 300)
            {
                return filler;
            }
        }

        throw new InvalidOperationException("Could not create oversized ENR fixture.");
    }

    private sealed class FutureEthEntry(byte[] forkHash, ulong next) : EnrContentEntry<ForkId>(new ForkId(forkHash, next))
    {
        private const string FutureValue = "future";

        public override string Key => EnrContentKey.Eth;

        protected override int GetRlpLengthOfValue()
        {
            int forkIdContentLength = Rlp.LengthOf(Value.ForkHash) + Rlp.LengthOf(Value.Next);
            int contentLength = Rlp.LengthOfSequence(forkIdContentLength) + Rlp.LengthOf(FutureValue);
            return Rlp.LengthOfSequence(contentLength);
        }

        protected override void EncodeValue(ref RlpWriter writer)
        {
            int forkIdContentLength = Rlp.LengthOf(Value.ForkHash) + Rlp.LengthOf(Value.Next);
            int contentLength = Rlp.LengthOfSequence(forkIdContentLength) + Rlp.LengthOf(FutureValue);
            RlpSequence sequence = writer.StartSequence(contentLength);
            RlpSequence forkId = writer.StartSequence(forkIdContentLength);
            writer.Encode(Value.ForkHash);
            writer.Encode(Value.Next);
            writer.EndSequence(forkId);
            writer.Encode(FutureValue);
            writer.EndSequence(sequence);
        }
    }
}
