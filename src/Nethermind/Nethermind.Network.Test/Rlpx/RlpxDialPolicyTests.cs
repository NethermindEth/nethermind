// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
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
        Assert.That(ShouldContact(policy, IPAddress.IPv6Loopback), Is.True);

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
            Assert.That(ShouldContact(policy, IPAddress.IPv6Loopback), Is.True,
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.IsEndpointRejected(node), Is.False);
            Assert.That(policy.IsEndpointRejected(node), Is.False, "eligibility must not consume alternate contact pacing");
        }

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

        Assert.That(ShouldContact(policy, privilegedIp), Is.True, "first attempt accepted");
        Assert.That(ShouldContact(policy, privilegedIp), Is.True, "privileged IP is never rate-limited");
    }

    [Test]
    public void Privileged_address_can_start_a_handshake_when_the_ordinary_lane_is_full()
    {
        IPAddress privileged = IPAddress.Parse("192.0.2.3");
        IPrivilegedIpProvider privileges = Substitute.For<IPrivilegedIpProvider>();
        privileges.IsPrivileged(privileged).Returns(true);
        RlpxDialPolicy policy = CreatePolicy(privilegedIpProvider: privileges, maxPendingInboundConnections: 1);
        RlpxSessionTracker sessions = RlpxSessionTrackerTests.CreateTracker(policy);
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PendingInboundAdmission? Admit(IPAddress address) => policy.TryAdmitInbound(
            new Session(30303, Substitute.For<IRlpxConnection>(), NullDisconnectsAnalyzer.Instance, LimboLogs.Instance), closed.Task, address, sessions);

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Admit(IPAddress.Parse("192.0.2.1")), Is.Not.Null);
                Assert.That(Admit(IPAddress.Parse("192.0.2.2")), Is.Null);
                Assert.That(Admit(privileged), Is.Not.Null);
            }
        }
        finally { closed.SetResult(); }
    }

    private static void RequireIpv6()
    {
        if (!Socket.OSSupportsIPv6)
        {
            Assert.Ignore("IPv6 is not supported on this host.");
        }
    }

    internal static RlpxDialPolicy CreatePolicy(bool subnetBucketing = true, IPrivilegedIpProvider? privilegedIpProvider = null, int maxPendingInboundConnections = 50)
    {
        // The advertised loopback address makes every address class dialable.
        IIPResolver.NethermindIp addresses = new(IPAddress.Loopback, IPAddress.Loopback);
        NetworkConfig networkConfig = new()
        {
            MaxActivePeers = 50,
            P2PPort = 1,
            FilterPeersByRecentIp = true,
            FilterPeersBySameSubnet = subnetBucketing,
            MaxPendingInboundConnections = maxPendingInboundConnections
        };
        return new RlpxDialPolicy(networkConfig, addresses, privilegedIpProvider ?? Substitute.For<IPrivilegedIpProvider>(),
            new PeerAddressPolicy(addresses, new LocalAddressSource(LimboLogs.Instance, static () => [])),
            new NetworkListenerState(IPAddress.Loopback, IPAddress.Loopback, LimboLogs.Instance),
            LimboLogs.Instance.GetClassLogger<RlpxDialPolicyTests>());
    }

    private static bool ShouldContact(RlpxDialPolicy policy, IPAddress address) =>
        policy.ShouldContact(address, exactOnly: false, RlpxSessionTrackerTests.CreateTracker(policy));

    private static Func<Node, CancellationToken, Task<bool>> Dial(List<IPEndPoint> dialed, bool connects) => (node, _) =>
    {
        dialed.Add(node.Address);
        return Task.FromResult(connects);
    };
}
