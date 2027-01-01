// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.Rlpx;
using NUnit.Framework;

namespace Nethermind.Network.Test.Rlpx;

[Parallelizable(ParallelScope.All)]
public class PacketReceiptTrackerTests
{
    [Test]
    public void Fixed_receipt_watermark_does_not_wait_for_later_packets()
    {
        PacketReceiptTracker receipts = new();
        receipts.Activate();
        PacketReceiptTracker.ExpiryGuard guard = receipts.CreateExpiryGuard();
        ZeroPacket first = new Packet([]);
        ZeroPacket later = new Packet([]);

        receipts.Stamp(first);
        long watermark = receipts.CaptureWatermark();
        Assert.That(guard.CanExpire(), Is.False);
        receipts.Stamp(later);
        Assert.That(receipts.HasCompleted(watermark), Is.False);
        receipts.Complete(first.ReceiptSequence);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(guard.CanExpire(), Is.True);
            Assert.That(receipts.HasCompleted(watermark), Is.True);
            Assert.That(receipts.HasCompleted(later.ReceiptSequence), Is.False);
        }
    }

    [Test]
    public void Closed_connection_retires_receipt_waits()
    {
        PacketReceiptTracker receipts = new();
        receipts.Activate();
        ZeroPacket packet = new Packet([]);
        receipts.Stamp(packet);
        long watermark = receipts.CaptureWatermark();
        PacketReceiptTracker.ExpiryGuard guard = receipts.CreateExpiryGuard();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts.HasCompleted(watermark), Is.False);
            Assert.That(guard.CanExpire(), Is.False);
        }

        receipts.Close();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts.IsClosed, Is.True);
            Assert.That(guard.CanExpire(), Is.True);
            Assert.That(receipts.HasCompleted(watermark), Is.True);
        }

        receipts.Complete(packet.ReceiptSequence);
        Assert.That(receipts.IsClosed, Is.True);
    }
}
