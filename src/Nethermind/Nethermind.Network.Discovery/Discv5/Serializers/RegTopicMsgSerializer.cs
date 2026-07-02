// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Enr;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal sealed class RegTopicMsgSerializer() : MsgSerializerBase<RegTopicMsg>(MessageType.RegTopic, requiresOwnedMemory: true)
{
    private readonly IEcdsa _ecdsa = new Ecdsa();

    protected override int GetContentLengthCore(RegTopicMsg msg)
        => Rlp.LengthOf(msg.Topic) + msg.Record.GetRlpLengthWithSignature() + Rlp.LengthOf(msg.Ticket) + DistanceListSerializer.GetLength(msg.Distances);

    protected override void SerializeCore<TWriter>(ref TWriter writer, RegTopicMsg msg)
    {
        writer.Encode(msg.Topic);
        msg.Record.Encode(ref writer);
        writer.Encode(msg.Ticket);
        DistanceListSerializer.Encode(ref writer, msg.Distances);
    }

    protected override RegTopicMsg DeserializeCore(in RequestId requestId, ref RlpReader ctx, ReadOnlyMemory<byte> ownedMessage, ArrayPoolSpan<byte>? owner)
    {
        Hash256 topic = TopicMessageSerializer.DecodeTopic(ref ctx, "REGTOPIC");
        ReadOnlySpan<byte> record = ctx.PeekNextItem();
        ctx.SkipItem();
        NodeRecord nodeRecord = NodeRecord.FromBytes(record, _ecdsa);
        ReadOnlyMemory<byte> ticket = DecodeByteMemory(ref ctx, ownedMessage);
        Distances distances = DistanceListSerializer.Decode(ref ctx, "REGTOPIC", 1, Hash256.Size * 8);
        return new RegTopicMsg(requestId, topic, nodeRecord, ticket, distances, owner);
    }
}
