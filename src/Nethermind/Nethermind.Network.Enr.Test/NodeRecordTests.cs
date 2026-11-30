// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Net.Sockets;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using NUnit.Framework;

namespace Nethermind.Network.Enr.Test;

[TestFixture]
public class NodeRecordTests
{
    [Test]
    public void Entry_order_and_replacement_preserve_canonical_content([Values] bool reverse)
    {
        EnrContentEntry[] entries = [new UdpEntry(1), new IpEntry(IPAddress.Loopback), new TcpEntry(2)];
        if (reverse) Array.Reverse(entries);
        NodeRecord record = new();
        foreach (EnrContentEntry entry in entries) record.SetEntry(entry);
        record.Signature = new Signature(new byte[64], 0);
        Assert.That(record.ContentHash, Is.EqualTo(Keccak.Compute(Convert.FromHexString(
            "d980826964827634826970847f00000183746370028375647001"))));

        record.SetEntry(new UdpEntry(3));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(record.EnrSequence, Is.EqualTo(1));
            Assert.That(record.Signature, Is.Null);
            Assert.That(record.GetValue<int>(EnrContentKey.Udp), Is.EqualTo(3));
            Assert.That(record.ContentHash, Is.EqualTo(Keccak.Compute(Convert.FromHexString(
                "d901826964827634826970847f00000183746370028375647003"))));
        }
    }

    [Test]
    public void Get_value_or_obj_can_return_when_not_null()
    {
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new UdpEntry(12345));
        nodeRecord.SetEntry(new SecP256k1Entry(
            new CompressedPublicKey(new byte[33])));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeRecord.GetValue<int>(EnrContentKey.Udp), Is.EqualTo(12345));
            Assert.That(nodeRecord.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1), Is.EqualTo(new CompressedPublicKey(new byte[33])));
        }
    }

    [Test]
    public void Get_value_or_obj_can_handle_missing_values()
    {
        NodeRecord nodeRecord = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeRecord.GetValue<int>(EnrContentKey.Udp), Is.Null);
            Assert.That(nodeRecord.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1), Is.Null);
        }
    }

    [Test]
    public void Cannot_encode_to_string_when_signature_missing()
    {
        NodeRecord nodeRecord = new();
        Assert.Throws<Exception>(() => _ = nodeRecord.ToString());
    }

    [TestCase("192.0.2.1", "", -1, 30304, "192.0.2.1", -1)]
    [TestCase("192.0.2.1", "2001:db8::1", -1, 30304, "2001:db8::1", 30304)]
    [TestCase("", "2001:db8::1", 30303, -1, "2001:db8::1", 30303)]
    public void Ip_is_common_and_discovery_port_uses_matching_family(string ip, string ip6, int udp, int udp6, string expectedIp, int expectedPort)
    {
        NodeRecord nodeRecord = new();

        if (!string.IsNullOrEmpty(ip))
        {
            nodeRecord.SetEntry(new IpEntry(IPAddress.Parse(ip)));
        }

        if (!string.IsNullOrEmpty(ip6))
        {
            nodeRecord.SetEntry(new Ip6Entry(IPAddress.Parse(ip6)));
        }

        if (udp >= 0)
        {
            nodeRecord.SetEntry(new UdpEntry(udp));
        }

        if (udp6 >= 0)
        {
            nodeRecord.SetEntry(new Udp6Entry(udp6));
        }

        if (expectedPort < 0)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeRecord.Ip, Is.EqualTo(IPAddress.Parse(expectedIp)));
                Assert.That(nodeRecord.DiscoveryPort, Is.Null);
            }
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeRecord.Ip, Is.EqualTo(IPAddress.Parse(expectedIp)));
                Assert.That(nodeRecord.DiscoveryPort, Is.EqualTo(expectedPort));
            }
        }
    }

    [Test]
    public void Can_select_endpoints_by_address_family()
    {
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new IpEntry(IPAddress.Parse("192.0.2.1")));
        nodeRecord.SetEntry(new Ip6Entry(IPAddress.Parse("2001:db8::1")));
        nodeRecord.SetEntry(new TcpEntry(30303));
        nodeRecord.SetEntry(new UdpEntry(30304));
        nodeRecord.SetEntry(new Tcp6Entry(30305));
        nodeRecord.SetEntry(new Udp6Entry(30306));

        bool hasIpV4Udp = nodeRecord.TryGetDiscoveryEndpoint(AddressFamily.InterNetwork, out IPEndPoint? ipV4Udp);
        bool hasIpV4Tcp = nodeRecord.TryGetTcpEndpoint(AddressFamily.InterNetwork, out IPEndPoint? ipV4Tcp);
        bool hasIpV6Udp = nodeRecord.TryGetDiscoveryEndpoint(AddressFamily.InterNetworkV6, out IPEndPoint? ipV6Udp);
        bool hasIpV6Tcp = nodeRecord.TryGetTcpEndpoint(AddressFamily.InterNetworkV6, out IPEndPoint? ipV6Tcp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasIpV4Udp, Is.True);
            Assert.That(ipV4Udp, Is.EqualTo(IPEndPoint.Parse("192.0.2.1:30304")));
            Assert.That(hasIpV4Tcp, Is.True);
            Assert.That(ipV4Tcp, Is.EqualTo(IPEndPoint.Parse("192.0.2.1:30303")));
            Assert.That(hasIpV6Udp, Is.True);
            Assert.That(ipV6Udp, Is.EqualTo(IPEndPoint.Parse("[2001:db8::1]:30306")));
            Assert.That(hasIpV6Tcp, Is.True);
            Assert.That(ipV6Tcp, Is.EqualTo(IPEndPoint.Parse("[2001:db8::1]:30305")));
            Assert.That(nodeRecord.TryGetDiscoveryEndpoint(AddressFamily.Unspecified, out _), Is.False);
        }
    }

    [Test]
    public void Cannot_select_ipv4_mapped_address_from_ip6_entry()
    {
        NodeRecord nodeRecord = new();
        nodeRecord.SetEntry(new Ip6Entry(IPAddress.Parse("::ffff:192.0.2.1")));
        nodeRecord.SetEntry(new Tcp6Entry(30303));
        nodeRecord.SetEntry(new Udp6Entry(30304));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodeRecord.TryGetDiscoveryEndpoint(AddressFamily.InterNetworkV6, out _), Is.False);
            Assert.That(nodeRecord.TryGetTcpEndpoint(AddressFamily.InterNetworkV6, out _), Is.False);
            Assert.That(nodeRecord.TryGetDiscoveryEndpoint(out _), Is.False);
            Assert.That(nodeRecord.TryGetTcpEndpoint(out _), Is.False);
        }
    }

    [Test]
    public void Enr_content_entry_has_hash_code()
    {
        EnrContentEntry a = IdEntry.Instance;
        _ = a.GetHashCode();
    }

    [Test]
    public void Enr_content_entry_has_to_string()
    {
        EnrContentEntry a = IdEntry.Instance;
        _ = a.ToString();
    }

    [Test]
    public void FromEnrString_decodes_eip778_test_vector_and_round_trips()
    {
        const string eip778Enr = "enr:-IS4QHCYrYZbAKWCBRlAy5zzaDZXJBGkcnh4MHcBFZntXNFrdvJjX04jRzjzCBOo" +
                                 "nrkTfj499SZuOh8R33Ls8RRcy5wBgmlkgnY0gmlwhH8AAAGJc2VjcDI1NmsxoQPK" +
                                 "Y0yuDUmstAHYpMa2_oxVtw0RW_QAdpzBQA8yWM0xOIN1ZHCCdl8";

        NodeRecord parsed = NodeRecord.FromEnrString(eip778Enr);

        using PrivateKey privateKey = new("b71c71a67e1177ad4e901695e1b4b9ee17ae16c6668d313eac2f96dbcda3f291");
        NodeRecordSigner signer = new(new Ecdsa(), privateKey);
        NodeRecord created = new();
        created.SetEntry(new IpEntry(IPAddress.Loopback));
        created.SetEntry(new UdpEntry(30303));
        created.SetEntry(new SecP256k1Entry(privateKey.CompressedPublicKey));
        created.EnrSequence = 1;
        signer.Sign(created);
        string createdEnr = created.ToString();
        NodeRecord roundTripped = NodeRecord.FromEnrString(createdEnr);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.EnrSequence, Is.EqualTo(1UL));
            Assert.That(parsed.Ip, Is.EqualTo(IPAddress.Loopback));
            Assert.That(parsed.DiscoveryPort, Is.EqualTo(30303));
            Assert.That(parsed.ToString(), Is.EqualTo(eip778Enr));
            Assert.That(createdEnr, Is.EqualTo(eip778Enr));
            Assert.That(roundTripped.ToString(), Is.EqualTo(createdEnr));
        }
    }

    [TestCase("not-an-enr", typeof(ArgumentException))]
    [TestCase("enr:", typeof(RlpReaderException))]
    [TestCase("enr:A", typeof(FormatException))]
    [TestCase("enr:not+valid/base64!", typeof(FormatException))]
    public void FromEnrString_rejects_invalid_input(string input, Type expectedException) =>
        Assert.That(() => NodeRecord.FromEnrString(input), Throws.TypeOf(expectedException));

    [Test]
    public void FromEnrString_rejects_null_and_oversized_payload()
    {
        string oversized = "enr:" + new string('A', 404);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => NodeRecord.FromEnrString(null!), Throws.TypeOf<ArgumentNullException>());
            Assert.That(() => NodeRecord.FromEnrString(oversized), Throws.TypeOf<RlpReaderException>());
        }
    }
}
