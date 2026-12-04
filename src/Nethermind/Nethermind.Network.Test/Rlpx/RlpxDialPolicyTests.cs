// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Network.Test.RlpxHostIntegrationTests;

namespace Nethermind.Network.Test.Rlpx;

[Parallelizable(ParallelScope.All)]
public class RlpxDialPolicyTests
{
    [Test]
    public async Task ConnectAsync_DoesNotDialFilteredAlternate()
    {
        RequireIpv6();
        RlpxDialPolicy policy = CreatePolicy();
        Node node = CreateDualStackNode(30303, 30304);
        Assert.That(policy.ShouldContact(IPAddress.IPv6Loopback), Is.True);

        List<IPEndPoint> dialed = [];
        bool connected = await policy.ConnectAsync(node, Dial(dialed, connects: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.False);
            Assert.That(dialed, Is.EqualTo(new[] { node.Address }), "a filtered fallback endpoint must not be dialed");
        }
    }

    [Test]
    public async Task ConnectAsync_FailedAlternateDoesNotConsumeInboundFilterCapacity()
    {
        RequireIpv6();
        RlpxDialPolicy policy = CreatePolicy();
        List<IPEndPoint> dialed = [];

        bool connected = await policy.ConnectAsync(CreateDualStackNode(30303, 30304), Dial(dialed, connects: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.False);
            Assert.That(dialed, Has.Count.EqualTo(2), "the fallback was dialed");
            Assert.That(policy.ShouldContact(IPAddress.IPv6Loopback), Is.True,
                "a failed speculative fallback must not suppress inbound peers from the same filter bucket");
        }
    }

    [Test]
    public async Task ConnectAsync_PrimarySuccessDoesNotDialAlternate()
    {
        RequireIpv6();
        RlpxDialPolicy policy = CreatePolicy();
        Node node = CreateDualStackNode(30303, 30304);
        List<IPEndPoint> dialed = [];

        bool connected = await policy.ConnectAsync(node, Dial(dialed, connects: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.True);
            Assert.That(dialed, Is.EqualTo(new[] { node.Address }));
        }
    }

    [Test]
    public void ConnectAsync_CancellationDoesNotStartFallback()
    {
        RequireIpv6();
        RlpxDialPolicy policy = CreatePolicy();
        using CancellationTokenSource cancellation = new();
        int dials = 0;

        Assert.That(
            async () => await policy.ConnectAsync(CreateDualStackNode(30303, 30304), (_, _) =>
            {
                dials++;
                cancellation.Cancel();
                return Task.FromResult(false);
            }, cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(dials, Is.EqualTo(1), "cancellation must not start the alternate family");
    }

    [Test]
    public async Task ConnectAsync_SkipsRejectedPrimaryAndDialsVerifiedAlternate()
    {
        RequireIpv6();
        RlpxDialPolicy policy = CreatePolicy();
        Node node = CreateNode(CreateDualStackRecord(
            IPAddress.Any,
            30303,
            IPAddress.Parse("2606:4700:4700::1111"),
            30304,
            sequence: 0), verified: true);
        List<IPEndPoint> dialed = [];

        bool connected = await policy.ConnectAsync(node, Dial(dialed, connects: true), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.True);
            Assert.That(node.Address.Address, Is.EqualTo(IPAddress.Any));
            Assert.That(dialed, Is.EqualTo(new[] { new IPEndPoint(IPAddress.Parse("2606:4700:4700::1111"), 30304) }));
        }
    }

    [TestCase("127.0.0.1", "::1", 2, TestName = "ConnectAsync attempts each family at most once")]
    [TestCase("8.8.8.8", "fc00::1", 1, TestName = "ConnectAsync does not fall back from a public primary to a private alternate")]
    public async Task ConnectAsync_AttemptsEachFamilyAtMostOnce(string primary, string alternate, int expectedDials)
    {
        RequireIpv6();
        RlpxDialPolicy policy = CreatePolicy();
        List<IPEndPoint> dialed = [];

        bool connected = await policy.ConnectAsync(CreateDualStackNode(
            IPAddress.Parse(primary), 30303,
            IPAddress.Parse(alternate), 30304,
            verified: true), Dial(dialed, connects: false), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connected, Is.False);
            Assert.That(dialed, Has.Count.EqualTo(expectedDials));
        }
    }

    [Test]
    public void ShouldContact_AlwaysAcceptsPrivilegedIp()
    {
        IPAddress privilegedIp = IPAddress.Parse("203.0.113.1");
        IPrivilegedIpProvider privilegedIpProvider = Substitute.For<IPrivilegedIpProvider>();
        privilegedIpProvider.IsPrivileged(privilegedIp).Returns(true);

        // Exact-match filtering would otherwise block the second attempt from the same IP.
        RlpxDialPolicy policy = CreatePolicy(subnetBucketing: false, privilegedIpProvider);

        Assert.That(policy.ShouldContact(privilegedIp), Is.True, "first attempt accepted");
        Assert.That(policy.ShouldContact(privilegedIp), Is.True, "privileged IP is never rate-limited");
    }

    private static void RequireIpv6()
    {
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Ignore("IPv6 is not supported on this host.");
        }
    }

    internal static RlpxDialPolicy CreatePolicy(bool subnetBucketing = true, IPrivilegedIpProvider? privilegedIpProvider = null) =>
        new(NodeFilter.Create(50, filterEnabled: true, subnetBucketing, currentIp: null),
            privilegedIpProvider ?? Substitute.For<IPrivilegedIpProvider>(),
            LimboLogs.Instance.GetClassLogger<RlpxDialPolicyTests>());

    private static Func<Node, CancellationToken, Task<bool>> Dial(List<IPEndPoint> dialed, bool connects) => (node, _) =>
    {
        dialed.Add(node.Address);
        return Task.FromResult(connects);
    };
}
