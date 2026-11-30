// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.JsonRpc.Modules;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test;

public class JsonRpcContextTests
{
    [TestCase("10.0.0.1", "::ffff:10.0.0.1", true, TestName = "IPv4-mapped IPv6 is the same client as IPv4")]
    [TestCase("10.0.0.1", "10.0.0.2", false, TestName = "Distinct IPv4 addresses are distinct clients")]
    [TestCase("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:ffff", true, TestName = "Addresses of one IPv6 /64 are one client")]
    [TestCase("2001:db8:1:2::1", "2001:db8:1:3::1", false, TestName = "Adjacent IPv6 /64s are distinct clients")]
    public void ClientKey_groups_http_addresses(string first, string second, bool sameClient)
    {
        object? firstKey = HttpContext(first).ClientKey;
        object? secondKey = HttpContext(second).ClientKey;

        Assert.That(firstKey, Is.Not.Null);
        Assert.That(firstKey!.Equals(secondKey), Is.EqualTo(sameClient));
    }

    [Test]
    public void ClientKey_of_duplex_client_is_its_id()
    {
        IJsonRpcDuplexClient client = Substitute.For<IJsonRpcDuplexClient>();
        client.Id.Returns("connection-1");

        Assert.That(new JsonRpcContext(RpcEndpoint.Ws, client).ClientKey, Is.EqualTo("connection-1"));
    }

    private static JsonRpcContext HttpContext(string address) => new(RpcEndpoint.Http) { RemoteAddress = IPAddress.Parse(address) };
}
