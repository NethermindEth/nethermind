// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;

namespace Nethermind.Network.Discovery.Discv5.Messages;

internal sealed record TopicQueryMsg : Discv5Message
{
    public TopicQueryMsg(ReadOnlySpan<byte> requestId, Hash256 topic, ReadOnlySpan<int> distances)
        : this(RequestId.From(requestId), topic, new Distances(distances))
    {
    }

    public TopicQueryMsg(in RequestId requestId, Hash256 topic, Distances distances, ArrayPoolSpan<byte>? owner = null)
        : base(in requestId, owner)
    {
        ArgumentNullException.ThrowIfNull(topic);
        Topic = topic;
        Distances = distances;
    }

    public override MessageType MessageType => MessageType.TopicQuery;

    public Hash256 Topic { get; }

    public Distances Distances { get; }

    protected override void DisposeCore() => Distances.Dispose();
}
