// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using NetworkForkId = Nethermind.Network.ForkId;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

internal static class ForkIdTopic
{
    public static Hash256 Compute(in NetworkForkId forkId)
    {
        Span<byte> forkHash = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(forkHash, forkId.ForkHash);

        int contentLength = Rlp.LengthOf(forkHash) + Rlp.LengthOf(forkId.Next);
        KeccakRlpWriter writer = new();
        writer.StartSequence(contentLength);
        writer.Encode(forkHash);
        writer.Encode(forkId.Next);
        return writer.GetHash();
    }
}
