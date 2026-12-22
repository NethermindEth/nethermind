// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Collections;

namespace Nethermind.Network.Discovery.Discv5.Messages;

internal sealed record RegConfirmationMsg : Discv5Message
{
    public RegConfirmationMsg(ReadOnlySpan<byte> requestId, int total, ReadOnlyMemory<byte> ticket, long waitTimeMilliseconds)
        : this(RequestId.From(requestId), total, ticket, waitTimeMilliseconds)
    {
    }

    public RegConfirmationMsg(in RequestId requestId, int total, ReadOnlyMemory<byte> ticket, long waitTimeMilliseconds, ArrayPoolSpan<byte>? owner = null)
        : base(in requestId, owner)
    {
        Total = total;
        _ticket = ticket;
        WaitTimeMilliseconds = waitTimeMilliseconds;
    }

    public override MessageType MessageType => MessageType.RegConfirmation;

    public int Total { get; }

    private readonly ReadOnlyMemory<byte> _ticket;

    internal ReadOnlySpan<byte> Ticket => _ticket.Span;

    public long WaitTimeMilliseconds { get; }
}
