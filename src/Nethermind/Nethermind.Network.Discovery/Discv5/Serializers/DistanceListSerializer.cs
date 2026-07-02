// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Network.Discovery.Discv5.Serializers;

internal static class DistanceListSerializer
{
    public static int GetLength(Distances distances)
    {
        int contentLength = 0;
        for (int i = 0; i < distances.Count; i++)
        {
            contentLength += Rlp.LengthOf(distances[i]);
        }

        return Rlp.LengthOfSequence(contentLength);
    }

    public static void Encode<TWriter>(ref TWriter writer, Distances distances)
        where TWriter : struct, IRlpWriteBackend, allows ref struct
    {
        int contentLength = 0;
        for (int i = 0; i < distances.Count; i++)
        {
            contentLength += Rlp.LengthOf(distances[i]);
        }

        writer.StartSequence(contentLength);
        for (int i = 0; i < distances.Count; i++)
        {
            writer.Encode(distances[i]);
        }
    }

    public static Distances Decode(ref RlpReader ctx, string messageName, int minDistance = int.MinValue, int maxDistance = int.MaxValue)
    {
        int checkPosition = ctx.ReadSequenceLength() + ctx.Position;
        int count = ctx.PeekNumberOfItemsRemaining(checkPosition);
        if (count > Distances.MaxCount)
        {
            throw new RlpException($"discv5 {messageName} distance count {count} exceeds {Distances.MaxCount}.");
        }

        Distances distances = new(count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                int distance = ctx.DecodePositiveInt();
                if (distance < minDistance || distance > maxDistance)
                {
                    throw new RlpException($"discv5 {messageName} distance {distance} must be between {minDistance} and {maxDistance}.");
                }

                distances.Set(i, distance);
            }

            ctx.Check(checkPosition);
            return distances;
        }
        catch
        {
            distances.Dispose();
            throw;
        }
    }
}
