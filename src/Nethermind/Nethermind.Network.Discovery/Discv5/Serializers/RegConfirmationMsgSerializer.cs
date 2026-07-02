// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal sealed class RegConfirmationMsgSerializer() : MsgSerializerBase<RegConfirmationMsg>(MessageType.RegConfirmation, requiresOwnedMemory: true)
{
    protected override int GetContentLengthCore(RegConfirmationMsg msg)
        => Rlp.LengthOf(msg.Total) + Rlp.LengthOf(msg.Ticket) + Rlp.LengthOf(msg.WaitTimeMilliseconds);

    protected override void SerializeCore<TWriter>(ref TWriter writer, RegConfirmationMsg msg)
    {
        Encode(ref writer, msg.Total);
        writer.Encode(msg.Ticket);
        writer.Encode(msg.WaitTimeMilliseconds);
    }

    protected override RegConfirmationMsg DeserializeCore(in RequestId requestId, ref RlpReader ctx, ReadOnlyMemory<byte> ownedMessage, ArrayPoolSpan<byte>? owner)
    {
        int total = ctx.DecodePositiveInt();
        ReadOnlyMemory<byte> ticket = DecodeByteMemory(ref ctx, ownedMessage);
        long waitTimeMilliseconds = ctx.DecodePositiveLong();
        return new RegConfirmationMsg(requestId, total, ticket, waitTimeMilliseconds, owner);
    }
}
