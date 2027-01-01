// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.Rlpx.Sockets;
using NUnit.Framework;

namespace Nethermind.Network.Test.Rlpx.Sockets;

public class OutboundBytesTests
{
    [Test]
    public void Stops_at_the_high_watermark_and_resumes_at_the_low_one()
    {
        OutboundBytes bytes = new();

        bytes.Add(OutboundBytes.HighWaterMark - 1);
        Assert.That(bytes.IsWritable, Is.True, "just under the high watermark");
        bytes.Add(1);
        Assert.That(bytes.IsWritable, Is.False, "at the high watermark");
        bytes.Add(-(OutboundBytes.HighWaterMark - OutboundBytes.LowWaterMark - 1));
        Assert.That(bytes.IsWritable, Is.False, "just over the low watermark");
        bytes.Add(-1);
        Assert.That(bytes.IsWritable, Is.True, "at the low watermark");
    }

    [Test]
    public void Counts_each_return_to_the_low_watermark()
    {
        OutboundBytes bytes = new();

        for (int drained = 1; drained <= 2; drained++)
        {
            bytes.Add(OutboundBytes.HighWaterMark);
            bytes.Add(-(OutboundBytes.HighWaterMark - OutboundBytes.LowWaterMark - 1));
            Assert.That(bytes.WritableTransitions, Is.EqualTo(drained - 1), "above the low watermark");
            bytes.Add(-(OutboundBytes.LowWaterMark + 1));
            Assert.That(bytes.WritableTransitions, Is.EqualTo(drained), "drained");
        }

        bytes.Add(OutboundBytes.HighWaterMark);
        bytes.Close();
        bytes.Add(-OutboundBytes.HighWaterMark);
        Assert.That(bytes.WritableTransitions, Is.EqualTo(2), "closed");
    }

    [Test]
    public void Stays_unwritable_once_closed()
    {
        OutboundBytes bytes = new();

        bytes.Close();
        bytes.Add(-OutboundBytes.HighWaterMark);

        Assert.That(bytes.IsWritable, Is.False);
    }
}
