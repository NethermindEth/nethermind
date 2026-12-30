// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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
    [TestCase("0.0.0.1", "::1", false, TestName = "IPv4 and IPv6 keys do not collide")]
    public void ClientKey_groups_addresses(string first, string second, bool sameClient)
    {
        UInt128? firstKey = HttpContext(first).ClientKey;
        UInt128? secondKey = HttpContext(second).ClientKey;

        Assert.That(firstKey, Is.Not.Null);
        Assert.That(firstKey == secondKey, Is.EqualTo(sameClient));
    }

    [Test]
    public void ClientKey_of_websocket_connections_is_their_address()
    {
        JsonRpcContext first = new(RpcEndpoint.Ws, Substitute.For<IJsonRpcDuplexClient>()) { RemoteAddress = IPAddress.Parse("10.0.0.1") };
        JsonRpcContext second = new(RpcEndpoint.Ws, Substitute.For<IJsonRpcDuplexClient>()) { RemoteAddress = IPAddress.Parse("10.0.0.1") };

        Assert.That(first.ClientKey, Is.EqualTo(second.ClientKey).And.EqualTo(HttpContext("10.0.0.1").ClientKey));
    }

    [TestCase("127.0.0.1", "198.51.100.1", "198.51.100.1", TestName = "Client behind a loopback proxy is the forwarded address")]
    [TestCase("127.0.0.1", null, "127.0.0.1", TestName = "Loopback peer without X-Forwarded-For is the client")]
    [TestCase("203.0.113.8", "198.51.100.1", "203.0.113.8", TestName = "X-Forwarded-For from an untrusted peer is ignored")]
    public void ClientKey_is_the_client_behind_a_trusted_proxy(string peer, string? forwardedFor, string client)
    {
        JsonRpcContext context = new(RpcEndpoint.Ws, Substitute.For<IJsonRpcDuplexClient>())
        {
            RemoteAddress = IPAddress.Parse(peer),
            ForwardedFor = forwardedFor,
            ClientResolver = new ClientAddressResolver([])
        };

        Assert.That(context.ClientKey, Is.EqualTo(HttpContext(client).ClientKey));
    }

    [Test]
    public void ClientKey_is_null_without_remote_address() =>
        Assert.That(new JsonRpcContext(RpcEndpoint.IPC, Substitute.For<IJsonRpcDuplexClient>()).ClientKey, Is.Null);

    private static JsonRpcContext HttpContext(string address) => new(RpcEndpoint.Http) { RemoteAddress = IPAddress.Parse(address) };
}
