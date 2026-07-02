// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Discv5.Messages;

internal sealed record RegTopicMsg : Discv5Message
{
    public RegTopicMsg(ReadOnlySpan<byte> requestId, Hash256 topic, NodeRecord record, ReadOnlyMemory<byte> ticket, ReadOnlySpan<int> distances)
        : this(RequestId.From(requestId), topic, record, ticket, new Distances(distances))
    {
    }

    public RegTopicMsg(in RequestId requestId, Hash256 topic, NodeRecord record, ReadOnlyMemory<byte> ticket, Distances distances, ArrayPoolSpan<byte>? owner = null)
        : base(in requestId, owner)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentNullException.ThrowIfNull(record);
        Topic = topic;
        Record = record;
        _ticket = ticket;
        Distances = distances;
    }

    public override MessageType MessageType => MessageType.RegTopic;

    public Hash256 Topic { get; }

    public NodeRecord Record { get; }

    private readonly ReadOnlyMemory<byte> _ticket;

    internal ReadOnlySpan<byte> Ticket => _ticket.Span;

    public Distances Distances { get; }

    protected override void DisposeCore() => Distances.Dispose();
}
