// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal static class DistanceListSerializer
{
    private const int MaxTopicDistances = 256;

    public static int GetLength(Distances distances) => Rlp.LengthOfSequence(GetContentLength(distances));

    private static int GetContentLength(Distances distances)
    {
        int contentLength = 0;
        for (int i = 0; i < distances.Count; i++)
        {
            contentLength += Rlp.LengthOf(distances[i]);
        }

        return contentLength;
    }

    public static void Encode(ref RlpWriter writer, Distances distances)
    {
        RlpSequence sequence = writer.StartSequence(GetContentLength(distances));
        for (int i = 0; i < distances.Count; i++)
        {
            writer.Encode(distances[i]);
        }

        writer.EndSequence(sequence);
    }

    public static Distances Decode(ref RlpReader reader, MessageType type)
    {
        RlpReader ctx = reader.EnterSequence(out int itemLength);
        int count = ctx.CountItems();
        int limit = type == MessageType.FindNode ? Distances.MaxCount : MaxTopicDistances;
        if (count > limit)
        {
            throw new RlpReaderException($"discv5 {type} distance count {count} exceeds {limit}.");
        }

        Distances distances = new(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                // Out-of-range topic hints still occupy a slot in the registrar's priority order.
                distances.Set(i, type == MessageType.FindNode ? ctx.DecodePositiveInt() : TopicMessageSerializer.DecodeSaturating<int>(ref ctx));
            }

            reader.ExitSequence(ctx, itemLength);
            return distances;
        }
        catch
        {
            distances.Dispose();
            throw;
        }
    }
}
