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

        Assert.That(dialPolicy.ShouldContact(receivedIp), Is.False, "received traffic should keep the active session filtered");

        IPAddress deliveredIp = IPAddress.Parse("198.51.100.1");
        Session deliveredSession = CreateInitializedSession(deliveredIp);

        tracker.Track(deliveredSession);
        deliveredSession.DeliverMessage(PingMessage.Instance);

        Assert.That(dialPolicy.ShouldContact(deliveredIp), Is.False, "sent traffic should keep the active session filtered");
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

    private static RlpxSessionTracker CreateTracker(RlpxDialPolicy dialPolicy) =>
        new(new object(), Substitute.For<ISessionMonitor>(), dialPolicy, LimboLogs.Instance.GetClassLogger<RlpxSessionTrackerTests>(), static () => CancellationToken.None);
}
