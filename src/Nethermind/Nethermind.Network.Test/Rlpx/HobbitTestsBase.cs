// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core.Extensions;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Network.Test.Rlpx;

public abstract class HobbitTestsBase
{
    private byte[] _frame = null!;

    private IFrameCipher _frameCipherA = null!;
    private FrameMacProcessor _macProcessorA = null!;

    private IFrameCipher _frameCipherB = null!;
    private FrameMacProcessor _macProcessorB = null!;

    [SetUp]
    public void Setup()
    {
        (EncryptionSecrets A, EncryptionSecrets B) = NetTestVectors.GetSecretsPair();

        _frameCipherA = new FrameCipher(A.AesSecret);
        _macProcessorA = new FrameMacProcessor(A);

        _frameCipherB = new FrameCipher(B.AesSecret);
        _macProcessorB = new FrameMacProcessor(B);

        _frame = new byte[16 + 16 + 16 + 16];
        _frame[2] = 16; // size
    }

    [TearDown]
    public void TearDown()
    {
        _macProcessorA?.Dispose();
        _macProcessorB?.Dispose();
    }

    protected Packet Run(Packet packet, StackType inbound, StackType outbound, bool framingEnabled)
    {
        if (inbound != StackType.Zero ||
            outbound != StackType.Zero)
        {
            throw new NotSupportedException();
        }

        FrameEncoder encoder = new(_frameCipherA, _macProcessorA);
        if (!framingEnabled)
        {
            encoder.DisableFraming();
        }

        byte[] rlpPacketType = Rlp.Encode((long)packet.PacketType);
        byte[] encodedPacket = FrameCodec.Encode(encoder, [.. rlpPacketType, .. packet.Data]);
        FrameDecoder decoder = new(_frameCipherB, _macProcessorB, int.MaxValue);
        (byte packetType, byte[] data) = FrameCodec.ReadPackets(decoder, new FrameMerger(), encodedPacket).Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(packetType, Is.EqualTo(packet.PacketType));
            Assert.That(data.ToHexString(), Is.EqualTo(packet.Data.ToHexString()));
        }

        return packet;
    }

    public enum StackType
    {
        Zero
    }
}
