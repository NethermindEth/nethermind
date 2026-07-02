// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal static class TopicMessageSerializer
{
    public static Hash256 DecodeTopic(ref RlpReader ctx, string messageName)
    {
        ReadOnlySpan<byte> topic = ctx.DecodeByteArraySpan();
        if (topic.Length != Hash256.Size)
        {
            throw new RlpException($"discv5 {messageName} topic length {topic.Length} must be {Hash256.Size}.");
        }

        return new Hash256(topic);
    }
}
