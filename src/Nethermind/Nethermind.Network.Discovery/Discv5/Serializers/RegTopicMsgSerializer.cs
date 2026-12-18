// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Enr;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal sealed class RegTopicMsgSerializer() : MsgSerializerBase<RegTopicMsg>(MessageType.RegTopic, requiresOwnedMemory: true)
{
    private readonly NodeRecordSigner _signer = new(new Ecdsa());

    protected override int GetContentLengthCore(RegTopicMsg msg)
        => Rlp.LengthOf(msg.Topic) + Rlp.LengthOf(msg.Ticket) + msg.Record.GetRlpLengthWithSignature() + DistanceListSerializer.GetLength(msg.Distances);

    protected override void SerializeCore(ref RlpWriter writer, RegTopicMsg msg)
    {
        writer.Encode(msg.Topic);
        writer.Encode(msg.Ticket);
        msg.Record.Encode(ref writer);
        DistanceListSerializer.Encode(ref writer, msg.Distances);
    }

    protected override RegTopicMsg DeserializeCore(in RequestId requestId, ref RlpReader ctx, ReadOnlyMemory<byte> ownedMessage, ArrayPoolSpan<byte>? owner)
    {
        Hash256 topic = ctx.DecodeKeccak();
        ReadOnlyMemory<byte> ticket = DecodeByteMemory(ref ctx, ownedMessage);
        // The registrar must send a rejection when a decodable record has an invalid signature.
        NodeRecord record = _signer.Deserialize(ref ctx);
        Distances distances = DistanceListSerializer.Decode(ref ctx, MessageType.RegTopic);
        return new RegTopicMsg(requestId, topic, record, ticket, distances, owner);
    }
}
