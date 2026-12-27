// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Autofac.Features.AttributeFilters;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv4.Serializers;

public sealed class PongMsgSerializer(IEcdsa ecdsa, [KeyFilter(IProtectedPrivateKey.NodeKey)] IPrivateKeyGenerator nodeKey, INodeIdResolver nodeIdResolver) : DiscoveryMsgSerializerBase(ecdsa, nodeKey, nodeIdResolver), IMessageSerializer<PongMsg>
{
    public int Serialize(Span<byte> destination, PongMsg msg)
    {
        if (msg.FarAddress is null)
        {
            throw new NetworkingException($"Sending discovery message without {nameof(msg.FarAddress)} set.", NetworkExceptionType.Discovery);
        }

        (_, int contentLength, int farAddressLength) = GetDataLength(msg);

        RlpWriter writer = StartPacket(destination, (byte)msg.MsgType);
        RlpSequence sequence = writer.StartSequence(contentLength);
        Encode(ref writer, msg.FarAddress, farAddressLength);
        ValueHash256? pingMdc = msg.PingMdc;
        writer.Encode(in pingMdc);
        writer.Encode(msg.ExpirationTime);
        if (msg.EnrSequence.HasValue)
        {
            writer.Encode(msg.EnrSequence.Value);
        }

        writer.EndSequence(sequence);
        return CompletePacket(destination, in writer, out _);
    }

    public PongMsg Deserialize(ReadOnlySpan<byte> msgBytes)
    {
        (PublicKey farPublicKey, _) = PrepareForDeserialization(msgBytes, out ReadOnlySpan<byte> data);

        RlpReader ctx = new RlpReader(data).EnterSequence(out _);

        RlpReader address = ctx.EnterSequence(out int addressLength);

        ReadOnlySpan<byte> recipientIp = address.DecodeByteArraySpan(IpAddressRlpLimit);
        address.DecodeInt(); // UDP port (we ignore and take it from Netty)
        address.DecodeInt(); // TCP port
        ctx.ExitSequence(address, addressLength);
        ReadOnlySpan<byte> token = ctx.DecodeByteArraySpan(RlpLimit.L32);
        if (token.Length != Hash256.Size)
        {
            throw new NetworkingException($"PONG ping MDC must be {Hash256.Size} bytes.", NetworkExceptionType.Validation);
        }

        long expirationTime = ctx.DecodeLong();

        ulong? enrSequence = null;
        if (ctx.HasNext && IsNextEnrSequence(ctx))
        {
            enrSequence = ctx.DecodeULong();
        }

        while (ctx.HasNext)
        {
            ctx.SkipItem();
        }

        PongMsg msg = new(farPublicKey, expirationTime, new ValueHash256(token), enrSequence)
        {
            RecipientAddress = recipientIp.Length is 4 or 16 ? new IPAddress(recipientIp) : null
        };
        return msg;
    }

    public int GetLength(PongMsg message) => GetPacketLength(GetDataLength(message).totalLength);

    private static (int totalLength, int contentLength, int farAddressLength) GetDataLength(PongMsg message)
    {
        if (message.FarAddress is null)
        {
            throw new NetworkingException($"Sending discovery message without {nameof(message.FarAddress)} set.",
                NetworkExceptionType.Discovery);
        }

        int farAddressLength = GetIPEndPointLength(message.FarAddress);
        int contentLength = Rlp.LengthOfSequence(farAddressLength);
        ValueHash256? pingMdc = message.PingMdc;
        contentLength += Rlp.LengthOf(in pingMdc);
        contentLength += Rlp.LengthOf(message.ExpirationTime);
        if (message.EnrSequence.HasValue)
        {
            contentLength += Rlp.LengthOf(message.EnrSequence.Value);
        }

        return (Rlp.LengthOfSequence(contentLength), contentLength, farAddressLength);
    }
}
