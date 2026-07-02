// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal sealed class FindNodeMsgSerializer() : MsgSerializerBase<FindNodeMsg>(MessageType.FindNode)
{
    protected override int GetContentLengthCore(FindNodeMsg msg)
        => DistanceListSerializer.GetLength(msg.Distances);

    protected override void SerializeCore<TWriter>(ref TWriter writer, FindNodeMsg msg) => DistanceListSerializer.Encode(ref writer, msg.Distances);

    protected override FindNodeMsg DeserializeCore(in RequestId requestId, ref RlpReader ctx, ReadOnlyMemory<byte> ownedMessage, ArrayPoolSpan<byte>? owner)
        => new(requestId, DistanceListSerializer.Decode(ref ctx, "FINDNODE"), owner);
}
