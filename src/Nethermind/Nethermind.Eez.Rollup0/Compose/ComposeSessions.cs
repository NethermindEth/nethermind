// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Grpc.Core;

namespace Nethermind.Eez.Compose;

/// <summary>Where a composer's blocks rank against the others', best first.</summary>
internal enum ComposerStanding
{
    /// <summary>Its session joined over <see cref="ComposeSessions.NewlyJoinedTickets"/> tickets ago and has no strike.</summary>
    Established,

    /// <summary>Its session joined within the last <see cref="ComposeSessions.NewlyJoinedTickets"/> tickets and has no strike.</summary>
    NewlyJoined,

    /// <summary>A strike ranks its blocks last.</summary>
    Struck,
}

/// <summary>The composer processes a sequencer serves, one session each, oldest first. Not thread-safe: the caller locks.</summary>
/// <remarks>
/// A process is known by the instance of its secret, so a reconnect keeps its session, with its standing, and ends its older
/// subscription. A new process takes the place of the oldest disconnected session when all <see cref="MaxComposers"/> are taken.
/// </remarks>
internal sealed class ComposeSessions
{
    public const int MaxComposers = 8;
    internal const int MaxConnectionsPerCertificate = MaxComposers / 2;

    /// <summary>Tickets after a strike for which its composer's blocks rank last.</summary>
    public const ulong StrikeTickets = 32;

    /// <summary>Tickets, from a session's first, for which its composer's blocks rank behind those of established sessions.</summary>
    public const ulong NewlyJoinedTickets = 32;

    private const int MaxNameChars = 64;

    private readonly List<ComposeSession> _table = [];
    private long _nextSubscription;
    private ulong _lastSession;

    /// <summary>Serves <paramref name="instance"/> on a new subscription in its own session, or in a new one whose first ticket is <paramref name="nextTicket"/>.</summary>
    /// <exception cref="RpcException"><c>RESOURCE_EXHAUSTED</c> when every one of <see cref="MaxComposers"/> sessions is connected.</exception>
    public Joined Subscribe(UInt128 instance, string name, ulong nextTicket, string? certificateOwner)
    {
        int existing = _table.FindIndex(s => s.Instance == instance);
        ComposeSession? current = existing < 0 ? null : _table[existing];
        if (current is not null && current.CertificateOwner != certificateOwner)
            throw new RpcException(new Status(StatusCode.PermissionDenied, "this composer session belongs to another certificate"));
        if (certificateOwner is not null && current?.Connected is not true)
        {
            int connected = 0;
            foreach (ComposeSession other in _table)
            {
                if (other.Connected && other.CertificateOwner == certificateOwner && ++connected == MaxConnectionsPerCertificate)
                    throw new RpcException(new Status(StatusCode.ResourceExhausted, "the composer's certificate reached its connection limit"));
            }
        }

        ComposeSession? evicted = null;
        if (existing < 0 && _table.Count >= MaxComposers)
        {
            int index = _table.FindIndex(static s => !s.Connected);
            if (index < 0)
            {
                throw new RpcException(new Status(StatusCode.ResourceExhausted, $"the table of composers is full: {MaxComposers} are connected"));
            }

            evicted = _table[index];
            _table.RemoveAt(index);
        }

        string logName = LogName(name, instance);
        ComposeSubscription subscription;
        ComposeSubscription? replaced = null;
        ComposeSession session;
        if (existing >= 0)
        {
            session = _table[existing];
            session.Name = logName;
            subscription = new ComposeSubscription(_nextSubscription++, session);
            replaced = session.Subscription;
            session.Subscription = subscription;
        }
        else
        {
            session = new ComposeSession(instance, ++_lastSession, logName, nextTicket, certificateOwner);
            subscription = new ComposeSubscription(_nextSubscription++, session);
            session.Subscription = subscription;
            _table.Add(session);
        }

        return new Joined(subscription, existing < 0, replaced, evicted);
    }

    public ComposeSession? Get(UInt128 instance) => _table.Find(s => s.Instance == instance);

    /// <summary>The session whose open subscription is <paramref name="subscription"/>.</summary>
    public ComposeSession? Current(ComposeSubscription subscription) => _table.Find(s => ReferenceEquals(s.Subscription, subscription));

    /// <summary>The subscription ended; its session stays, disconnected.</summary>
    public void Unsubscribe(ComposeSubscription subscription)
    {
        if (Current(subscription) is { } session) session.Subscription = null;
    }

    /// <summary>The connected sessions, oldest first.</summary>
    public IEnumerable<ComposeSession> Connected()
    {
        foreach (ComposeSession session in _table)
        {
            if (session.Connected) yield return session;
        }
    }

    public int ConnectedCount
    {
        get
        {
            int count = 0;
            foreach (ComposeSession session in _table)
            {
                if (session.Connected) count++;
            }

            return count;
        }
    }

    /// <summary>The composer gave a usable answer in time to <paramref name="ticket"/>: it is no longer behind, unless a newer ticket set its pace.</summary>
    public void KeptUp(UInt128 instance, ulong ticket)
    {
        if (Get(instance) is { } session && session.Pace(ticket)) session.Behind = false;
    }

    /// <summary>The composer gave no usable answer in time to <paramref name="ticket"/>: it is behind, unless a newer ticket set its pace.</summary>
    /// <returns>Its name when it was not behind until now.</returns>
    public string? FellBehind(UInt128 instance, ulong ticket)
    {
        if (Get(instance) is not { } session || !session.Pace(ticket) || session.Behind) return null;
        session.Behind = true;
        return session.Name;
    }

    /// <summary>Ranks the blocks of <paramref name="instance"/> last for the <see cref="StrikeTickets"/> tickets after <paramref name="ticket"/>.</summary>
    public void Strike(UInt128 instance, ulong ticket)
    {
        if (Get(instance) is { } session) session.StrikeUntil = ticket + StrikeTickets;
    }

    /// <summary>Where the blocks of <paramref name="instance"/> rank for <paramref name="ticket"/>.</summary>
    /// <remarks>A composer whose session was dropped after it answered ranks as newly joined: nothing records how long it was served.</remarks>
    public ComposerStanding Standing(UInt128 instance, ulong ticket) => Get(instance) switch
    {
        null => ComposerStanding.NewlyJoined,
        { } session when ticket <= session.StrikeUntil => ComposerStanding.Struck,
        { } session when ticket < session.FirstTicket + NewlyJoinedTickets => ComposerStanding.NewlyJoined,
        _ => ComposerStanding.Established,
    };

    /// <summary>The name the logs show: the composer's, printable and at most <see cref="MaxNameChars"/> long, else its instance.</summary>
    private static string LogName(string name, UInt128 instance)
    {
        string printable = Printable(name, MaxNameChars);
        return printable.Length == 0 ? Wire.Describe(instance) : printable;
    }

    /// <summary><paramref name="text"/> without control characters, cut to <paramref name="maxChars"/>.</summary>
    public static string Printable(string text, int maxChars)
    {
        Span<char> kept = stackalloc char[Math.Min(text.Length, maxChars)];
        int length = 0;
        foreach (char c in text)
        {
            if (length == kept.Length) break;
            if (!char.IsControl(c)) kept[length++] = c;
        }

        return new string(kept[..length]);
    }

    public readonly record struct Joined(ComposeSubscription Subscription, bool New, ComposeSubscription? Replaced, ComposeSession? Evicted);
}

/// <summary>One composer process the sequencer serves.</summary>
/// <param name="Id">Unique within this sequencer process: a process whose session was dropped comes back in a new one.</param>
/// <param name="FirstTicket">The id of the next ticket when the session was created; a reconnect keeps it.</param>
internal sealed class ComposeSession(UInt128 instance, ulong id, string name, ulong firstTicket, string? certificateOwner)
{
    private ulong _paceSetBy;

    public UInt128 Instance { get; } = instance;
    public ulong Id { get; } = id;
    public string Name { get; set; } = name;
    public ulong FirstTicket { get; } = firstTicket;
    public string? CertificateOwner { get; } = certificateOwner;
    public ulong StrikeUntil { get; set; }

    /// <summary>
    /// It gave no usable answer in time to the ticket that last set its pace; a ticket waits for it only while no block has
    /// arrived.
    /// </summary>
    public bool Behind { get; set; }

    /// <summary>The latest subscription, while it is open.</summary>
    public ComposeSubscription? Subscription { get; set; }

    public bool Connected => Subscription is not null;

    /// <summary>Whether <paramref name="ticket"/> sets its pace: no newer ticket did.</summary>
    public bool Pace(ulong ticket)
    {
        if (ticket < _paceSetBy) return false;
        _paceSetBy = ticket;
        return true;
    }
}

/// <summary>A ticket on its way to one subscription's writer, which sends it after the head the ticket's parent was published in.</summary>
/// <param name="DeadlineMs">The ticket's deadline on <see cref="Environment.TickCount64"/>.</param>
/// <param name="HeadVersion">The version of the latest signed head when the ticket was issued: the head of its parent.</param>
internal sealed record TicketOut(ComposeTicket Ticket, long DeadlineMs, long HeadVersion);

/// <summary>An open subscription: the tickets queued for its writer, and what wakes it.</summary>
internal sealed class ComposeSubscription(long id, ComposeSession session)
{
    private const int TicketQueue = 4;

    private readonly Channel<TicketOut> _tickets = Channel.CreateBounded<TicketOut>(new BoundedChannelOptions(TicketQueue) { SingleReader = true });
    private readonly TaskCompletionSource<string> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long Id { get; } = id;
    public ComposeSession Session { get; } = session;
    public Wakeup Wake { get; } = new();

    /// <summary>Completes with the reason once the subscription is ended for another, or for a writer that could not keep up.</summary>
    public Task<string> Ended => _ended.Task;

    /// <returns>Why the ticket was not queued, or <see langword="null"/> when it was.</returns>
    public string? Queue(TicketOut ticket)
    {
        if (_ended.Task.IsCompleted) return "the composer's subscription ended";
        if (!_tickets.Writer.TryWrite(ticket)) return "the composer's ticket queue is full";
        Wake.Set();
        return null;
    }

    public bool TryTake(out TicketOut? ticket) => _tickets.Reader.TryRead(out ticket);

    public void End(string reason) => _ended.TrySetResult(reason);
}

/// <summary>Wakes one waiter; a wake with no one waiting is kept for the next wait.</summary>
internal sealed class Wakeup
{
    private readonly Channel<byte> _signal = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Set() => _signal.Writer.TryWrite(0);

    /// <summary>Waits for a wake, at most <paramref name="timeout"/>.</summary>
    public async Task Wait(TimeSpan timeout, CancellationToken token)
    {
        if (_signal.Reader.TryRead(out _)) return;
        using CancellationTokenSource timer = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout != Timeout.InfiniteTimeSpan) timer.CancelAfter(timeout);
        try
        {
            await _signal.Reader.ReadAsync(timer.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
        }
    }
}
