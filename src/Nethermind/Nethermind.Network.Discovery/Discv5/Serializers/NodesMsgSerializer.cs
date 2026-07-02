// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal sealed class NodesMsgSerializer() : MsgSerializerBase<NodesMsg>(MessageType.Nodes)
{
    private readonly IEcdsa _ecdsa = new Ecdsa();

    protected override int GetContentLengthCore(NodesMsg msg)
        => Rlp.LengthOf(msg.Total) + NodeRecordListSerializer.GetLength(msg.Records);

    protected override void SerializeCore<TWriter>(ref TWriter writer, NodesMsg msg)
    {
        Encode(ref writer, msg.Total);
        NodeRecordListSerializer.Encode(ref writer, msg.Records);
    }

    protected override NodesMsg DeserializeCore(in RequestId requestId, ref RlpReader ctx, ReadOnlyMemory<byte> ownedMessage, ArrayPoolSpan<byte>? owner)
    {
        int total = ctx.DecodePositiveInt();
        return new NodesMsg(requestId, total, NodeRecordListSerializer.Decode(ref ctx, _ecdsa), owner);
    }
}
