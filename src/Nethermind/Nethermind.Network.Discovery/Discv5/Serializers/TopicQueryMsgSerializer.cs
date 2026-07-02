// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal sealed class TopicQueryMsgSerializer() : MsgSerializerBase<TopicQueryMsg>(MessageType.TopicQuery)
{
    protected override int GetContentLengthCore(TopicQueryMsg msg)
        => Rlp.LengthOf(msg.Topic) + DistanceListSerializer.GetLength(msg.Distances);

    protected override void SerializeCore<TWriter>(ref TWriter writer, TopicQueryMsg msg)
    {
        writer.Encode(msg.Topic);
        DistanceListSerializer.Encode(ref writer, msg.Distances);
    }

    protected override TopicQueryMsg DeserializeCore(in RequestId requestId, ref RlpReader ctx, ReadOnlyMemory<byte> ownedMessage, ArrayPoolSpan<byte>? owner)
        => new(requestId, TopicMessageSerializer.DecodeTopic(ref ctx, "TOPICQUERY"), DistanceListSerializer.Decode(ref ctx, "TOPICQUERY", 1, Hash256.Size * 8), owner);
}
