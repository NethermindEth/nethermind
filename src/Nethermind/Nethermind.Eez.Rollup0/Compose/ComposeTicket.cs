// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Google.Protobuf;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Compose;

internal enum ComposeTicketKind
{
    Live,
    Future,

    /// <summary>A Sync block without cross-chain effects.</summary>
    SyncPlain,

    /// <summary>A Sync block with the held cross-chain transactions the composer can settle.</summary>
    Sync,
}

/// <summary>A sequencer's request for the <see cref="Kind"/> child of a block at <see cref="Timestamp"/>.</summary>
/// <param name="SequencerInstance">The sequencer process that issued it, as its welcome names it.</param>
/// <param name="Id">Unique within one sequencer process.</param>
internal sealed record ComposeTicket(ByteString SequencerInstance, ulong Id, ComposeTicketKind Kind, ulong ParentNumber, Hash256 ParentHash, ulong Timestamp)
{
    public string KindName => Kind switch
    {
        ComposeTicketKind.Live => "live",
        ComposeTicketKind.Future => "future",
        ComposeTicketKind.SyncPlain => "sync_plain",
        _ => "sync",
    };

    /// <summary>The ticket as sent with <paramref name="timeLeftMs"/> to answer it.</summary>
    /// <remarks>Only block tickets are issued here: a rich Sync ticket carries terms this sequencer does not compose.</remarks>
    public Ticket ToWire(ulong timeLeftMs)
    {
        Ticket ticket = new()
        {
            Id = Id,
            Parent = new BlockRef { Number = ParentNumber, Hash = ByteString.CopyFrom(ParentHash.Bytes) },
            Timestamp = Timestamp,
            TimeLeftMs = timeLeftMs,
        };
        switch (Kind)
        {
            case ComposeTicketKind.Live:
                ticket.Live = new Unit();
                break;
            case ComposeTicketKind.Future:
                ticket.Future = new Unit();
                break;
            case ComposeTicketKind.SyncPlain:
                ticket.SyncPlain = new Unit();
                break;
            default:
                throw new InvalidOperationException("Rich Sync tickets are not issued.");
        }

        return ticket;
    }

    /// <summary>The ticket that sequencer process <paramref name="sequencerInstance"/> sent, and the time left to answer it.</summary>
    /// <exception cref="Grpc.Core.RpcException">A field is absent or malformed.</exception>
    public static (ComposeTicket Ticket, ulong TimeLeftMs) FromWire(ByteString sequencerInstance, Ticket ticket)
    {
        BlockRef parent = ticket.Parent ?? throw Wire.Malformed("parent is absent");
        ComposeTicketKind kind = ticket.KindCase switch
        {
            Ticket.KindOneofCase.Live => ComposeTicketKind.Live,
            Ticket.KindOneofCase.Future => ComposeTicketKind.Future,
            Ticket.KindOneofCase.SyncPlain => ComposeTicketKind.SyncPlain,
            Ticket.KindOneofCase.Sync => ComposeTicketKind.Sync,
            _ => throw Wire.Malformed("kind is absent"),
        };
        ulong timeLeft = Wire.Required(ticket.HasTimeLeftMs, ticket.TimeLeftMs, "time_left_ms");
        ulong parentNumber = Wire.Required(parent.HasNumber, parent.Number, "parent.number");
        if (parentNumber == ulong.MaxValue) throw Wire.Malformed("parent.number is the last block number, which has no child");

        return (new ComposeTicket(sequencerInstance, Wire.Required(ticket.HasId, ticket.Id, "id"), kind, parentNumber,
            Wire.Hash(parent.Hash, "parent.hash"), Wire.Required(ticket.HasTimestamp, ticket.Timestamp, "timestamp")), timeLeft);
    }
}
