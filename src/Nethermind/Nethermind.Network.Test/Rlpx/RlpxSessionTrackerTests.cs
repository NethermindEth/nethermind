// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Network.Test.RlpxHostIntegrationTests;

namespace Nethermind.Network.Test.Rlpx;

[Parallelizable(ParallelScope.All)]
public class RlpxSessionTrackerTests
{
    [Test]
    public void TrackSessionActivity_RefreshesFilterOnReceivedAndDeliveredMessages()
    {
        RlpxDialPolicy dialPolicy = RlpxDialPolicyTests.CreatePolicy(subnetBucketing: true);
        RlpxSessionTracker tracker = CreateTracker(dialPolicy);
        IPAddress receivedIp = IPAddress.Parse("203.0.113.1");
        Session receivedSession = CreateInitializedSession(receivedIp);

        tracker.Track(receivedSession);
        receivedSession.ReceiveMessage(new Packet("p2p", P2PMessageCode.Ping, []));
        // An open session is filtered even without traffic.
        receivedSession.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "remote closed");

        Assert.That(dialPolicy.ShouldContact(receivedIp, exactOnly: false, tracker), Is.False, "received traffic should refresh the filter");

        IPAddress deliveredIp = IPAddress.Parse("198.51.100.1");
        Session deliveredSession = CreateInitializedSession(deliveredIp);

        tracker.Track(deliveredSession);
        deliveredSession.DeliverMessage(PingMessage.Instance);
        deliveredSession.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "remote closed");

        Assert.That(dialPolicy.ShouldContact(deliveredIp, exactOnly: false, tracker), Is.False, "sent traffic should refresh the filter");
    }

    [Test]
    public async Task Shutdown_preserves_cleanup_of_a_disconnect_already_in_progress()
    {
        RlpxSessionTracker tracker = CreateTracker(RlpxDialPolicyTests.CreatePolicy(subnetBucketing: false));
        Session session = CreateInitializedSession(IPAddress.Loopback);
        tracker.Track(session);
        int notifications = 0;
        tracker.SessionDisconnected += (_, _, _) => Interlocked.Increment(ref notifications);

        TaskCompletionSource disconnecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim finish = new();
        session.Disconnecting += (_, _) =>
        {
            disconnecting.SetResult();
            finish.Wait();
        };
        Task disconnect = Task.Run(() => session.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "remote closed"));
        try
        {
            await disconnecting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            tracker.DisconnectRemaining();
        }
        finally
        {
            finish.Set();
            await disconnect;
        }

        Assert.That(notifications, Is.EqualTo(1));
    }

    [Test]
    public void Live_session_source_survives_filter_rotation([Values(ConnectionDirection.In, ConnectionDirection.Out)] ConnectionDirection direction)
    {
        RlpxDialPolicy dialPolicy = RlpxDialPolicyTests.CreatePolicy(subnetBucketing: true);
        RlpxSessionTracker tracker = CreateTracker(dialPolicy);
        IPAddress source = IPAddress.Parse("2001:db8:ffff::1");
        Session session = direction == ConnectionDirection.Out ? CreateInitializedSession(source) : CreateHandshakeCompletedInboundSession(source);

        Assert.That(ShouldContact(source), Is.True);
        tracker.Track(session);
        for (int i = 0; i < 1000; i++)
            Assert.That(ShouldContact(IPAddress.Parse($"2001:db8:{i:x}::1")), Is.True);
        Assert.That(ShouldContact(IPAddress.Parse("2001:db8:ffff::2")), Is.False);
        session.MarkDisconnected(DisconnectReason.ConnectionClosed, DisconnectType.Remote, "remote closed");
        Assert.That(ShouldContact(source), Is.True, "the live-session guard must release after the underlying cache entry was evicted");

        bool ShouldContact(IPAddress address) => dialPolicy.ShouldContact(address, exactOnly: false, tracker);
    }

    internal static RlpxSessionTracker CreateTracker(RlpxDialPolicy dialPolicy) =>
        new(new object(), Substitute.For<ISessionMonitor>(), dialPolicy, LimboLogs.Instance.GetClassLogger<RlpxSessionTrackerTests>(), static () => CancellationToken.None);
}
