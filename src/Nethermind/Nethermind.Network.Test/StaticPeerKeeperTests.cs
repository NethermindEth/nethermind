// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Multiformats.Address;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Test;

public class StaticPeerKeeperTests
{
    [Test]
    public async Task A_stalled_static_peer_dial_times_out_before_the_next_peer()
    {
        Multiaddress first = Multiaddress.Decode($"/ip4/127.0.0.1/tcp/1/p2p/{new Nethermind.Libp2p.Core.Identity().PeerId}");
        Multiaddress second = Multiaddress.Decode($"/ip4/127.0.0.1/tcp/2/p2p/{new Nethermind.Libp2p.Core.Identity().PeerId}");
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.DialAsync(first, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return Substitute.For<ISession>();
        });
        localPeer.DialAsync(second, Arg.Any<CancellationToken>()).Returns(Substitute.For<ISession>());
        IRoutingStateContainer router = Substitute.For<IRoutingStateContainer>();
        router.ConnectedPeers.Returns([]);
        TimeProvider time = Substitute.For<TimeProvider>();
        TimerCallback? callback = null;
        object? state = null;
        time.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>()).Returns(call =>
        {
            callback = call.Arg<TimerCallback>();
            state = call.ArgAt<object>(1);
            return Substitute.For<ITimer>();
        });
        using StaticPeerKeeper keeper = new(localPeer, router, [first, second],
            LimboLogs.Instance.GetClassLogger<StaticPeerKeeperTests>(), static (_, _) => Task.CompletedTask, time);

        Task check = keeper.CheckAsync(CancellationToken.None);
        Assert.That(check.IsCompleted, Is.False);
        callback!(state);
        await check.WaitAsync(TimeSpan.FromSeconds(5));

        await localPeer.Received(1).DialAsync(second, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task A_stalled_gossip_dial_is_cancelled_before_the_next_check_dials_again()
    {
        PeerId peerId = new Nethermind.Libp2p.Core.Identity().PeerId;
        Multiaddress address = Multiaddress.Decode($"/ip4/127.0.0.1/tcp/1/p2p/{peerId}");
        ILocalPeer localPeer = Substitute.For<ILocalPeer>();
        localPeer.DialAsync(Arg.Any<Multiaddress>(), Arg.Any<CancellationToken>()).Returns(Substitute.For<ISession>());
        IRoutingStateContainer router = Substitute.For<IRoutingStateContainer>();
        router.ConnectedPeers.Returns([]);
        List<CancellationToken> dials = [];
        List<bool> earlierCancelledAtStart = [];
        using StaticPeerKeeper keeper = new(localPeer, router, [address],
            LimboLogs.Instance.GetClassLogger<StaticPeerKeeperTests>(),
            openGossip: (_, dialToken) =>
            {
                earlierCancelledAtStart.Add(dials.All(static dial => dial.IsCancellationRequested));
                dials.Add(dialToken);
                return Task.Delay(Timeout.Infinite, dialToken);
            });

        for (int check = 0; check < 3; check++)
        {
            await keeper.CheckAsync(CancellationToken.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(earlierCancelledAtStart, Is.EqualTo(new[] { true, true, true }), "every earlier dial was cancelled before the next started");
            Assert.That(dials.Select(static dial => dial.IsCancellationRequested), Is.EqualTo(new[] { true, true, false }));
        }
    }
}
