// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using NetworkForkId = Nethermind.Network.ForkId;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Resolves the current execution-layer fork ID into a discv5 TopDisc topic.
/// </summary>
public interface IForkIdTopicProvider
{
    /// <summary>
    /// Tries to get the current fork-ID topic.
    /// </summary>
    /// <param name="topic">The computed TopDisc topic.</param>
    /// <param name="forkId">The fork ID used to compute <paramref name="topic"/>.</param>
    /// <returns><see langword="true"/> when a fork-ID topic is available.</returns>
    bool TryGetCurrentTopic(out Hash256 topic, out NetworkForkId forkId);
}

internal sealed class ForkIdTopicProvider(
    Nethermind.Network.IForkInfo forkInfo,
    IBlockFinder blockFinder)
    : IForkIdTopicProvider
{
    public bool TryGetCurrentTopic(out Hash256 topic, out NetworkForkId forkId)
    {
        BlockHeader? head = blockFinder.Head?.Header;
        ulong headNumber;
        ulong headTimestamp;
        if (head is { Number: > 0 })
        {
            headNumber = head.Number;
            headTimestamp = head.Timestamp;
        }
        else
        {
            headNumber = ulong.MaxValue;
            headTimestamp = GetCurrentUnixTimeSeconds();
        }

        forkId = forkInfo.GetForkId(headNumber, headTimestamp);
        topic = ForkIdTopic.Compute(in forkId);
        return true;
    }

    private static ulong GetCurrentUnixTimeSeconds()
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return timestamp > 0 ? (ulong)timestamp : 0;
    }
}

internal sealed class NullForkIdTopicProvider : IForkIdTopicProvider
{
    public static NullForkIdTopicProvider Instance { get; } = new();

    private NullForkIdTopicProvider()
    {
    }

    public bool TryGetCurrentTopic(out Hash256 topic, out NetworkForkId forkId)
    {
        topic = Hash256.Zero;
        forkId = default;
        return false;
    }
}
