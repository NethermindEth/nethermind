// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Logging;
using Nethermind.Serialization.Ssz;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes the payloads an <see cref="IGossipTopicHandler"/> is given.</summary>
public static class GossipPayload
{
    /// <returns><c>false</c> when <paramref name="payload"/> is malformed, which the topic must reject as <see cref="GossipDropReason.InvalidSsz"/>.</returns>
    public static bool TryDecode<T>(ReadOnlySpan<byte> payload, ILogger logger, [NotNullWhen(true)] out T? message) where T : class, ISszCodec<T>
    {
        try
        {
            T.Decode(payload, out message);
            return true;
        }
        catch (Exception e)
        {
            if (logger.IsTrace) logger.Trace($"Malformed {typeof(T).Name} gossip message: {e.Message}");
            message = null;
            return false;
        }
    }
}
