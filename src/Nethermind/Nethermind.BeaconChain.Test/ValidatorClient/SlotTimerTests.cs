// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.ValidatorClient;
using Nethermind.Core;
using NSubstitute;

namespace Nethermind.BeaconChain.Test.ValidatorClient;

public class SlotTimerTests
{
    [Test]
    public async Task Waits_again_when_the_delay_ends_before_the_deadline()
    {
        ITimestamper timestamper = Substitute.For<ITimestamper>();
        Queue<long> times = new([1000, 1009, 1010]);
        timestamper.UtcNowOffset.Returns(_ => DateTimeOffset.FromUnixTimeMilliseconds(times.Dequeue()));

        await new SlotTimer(new SlotClock(BeaconChainSpec.Mainnet, timestamper)).WaitUntil(1010, CancellationToken.None);

        Assert.That(times, Is.Empty);
    }
}
