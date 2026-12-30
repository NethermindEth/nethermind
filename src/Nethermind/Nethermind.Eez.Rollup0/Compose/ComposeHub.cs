// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Network;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez.Compose;

/// <summary>
/// The sequencer's side of compose.v1: the composer sessions, the latest signed head they follow, and the ticket that asks them
/// for each Live and Future block, of whose answers the sequencer takes the best block its node accepts.
/// </summary>
/// <remarks>
/// <para>
/// One ticket is open at a time, until its deadline or until no composer it waits for may still answer: a composer that is
/// behind is waited for only while no block has arrived. A composer it was not queued for, or that gave no answer by the
/// deadline, falls behind; one whose answer is usable catches up.
/// </para>
/// <para>
/// The blocks that pass <see cref="ComposedBlockCheck"/> rank: those of composers with a strike last, those of sessions within
/// their first <see cref="ComposeSessions.NewlyJoinedTickets"/> tickets before them, then the most gas used, then the earlier
/// answer. They are imported in that order with no forkchoice update until the node accepts one: the first always, each other
/// only before the deadline. A block the node refuses strikes its composer. Ported from upstream eez-rollup0's
/// <c>RemoteComposers</c>, without its rich Sync tickets: this sequencer composes its Sync blocks itself.
/// </para>
/// </remarks>
internal sealed class ComposeHub(ComposedBlockCheck check, IEezL2Engine engine, IBlockTree blockTree, TimeSpan ticketTimeout, ulong l2BlockSeconds,
    ILogManager logManager, Func<long>? monotonicClock = null) : ISequencerHeadSink
{
    internal const int MaxReasonChars = 512;
    private const int ClosedMax = 1024;

    private readonly ILogger _logger = logManager.GetClassLogger<ComposeHub>();
    private readonly Lock _lock = new();
    private readonly ComposeSessions _sessions = new();
    private readonly Queue<ClosedTicket> _closed = new();
    private OpenTicket? _open;
    private ulong _lastTicket;
    private long _headVersion;
    private ByteString? _head;
    private volatile bool _composerHasJoined;

    /// <summary>This sequencer process, chosen at random when it starts: answers that name another are refused.</summary>
    public ByteString Instance { get; } = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(Wire.InstanceSize));

    /// <summary>Set once a composer process has subscribed to this sequencer process.</summary>
    public bool ComposerHasJoined => _composerHasJoined;

    private long Now => monotonicClock?.Invoke() ?? Environment.TickCount64;

    public void Publish(byte[] message)
    {
        ByteString head = ByteString.CopyFrom(message);
        ComposeSubscription[] subscriptions;
        lock (_lock)
        {
            _head = head;
            _headVersion++;
            subscriptions = new ComposeSubscription[_sessions.ConnectedCount];
            int index = 0;
            foreach (ComposeSession session in _sessions.Connected()) subscriptions[index++] = session.Subscription!;
        }

        foreach (ComposeSubscription subscription in subscriptions) subscription.Wake.Set();
    }

    /// <summary>The latest signed head and its version, which grows with each head; version 0 has no head.</summary>
    public (long Version, ByteString? Message) Head
    {
        get
        {
            lock (_lock) return (_headVersion, _head);
        }
    }

    /// <summary>Serves composer process <paramref name="instance"/> on a new subscription in its own session, ending its older one.</summary>
    /// <exception cref="RpcException"><c>RESOURCE_EXHAUSTED</c> when the table of sessions is full.</exception>
    public ComposeSubscription Subscribe(UInt128 instance, string name, string? certificateOwner = null)
    {
        ComposeSessions.Joined joined;
        int connected;
        lock (_lock)
        {
            joined = _sessions.Subscribe(instance, name, _lastTicket + 1, certificateOwner);
            connected = _sessions.ConnectedCount;
        }

        _composerHasJoined = true;
        ComposeSession session = joined.Subscription.Session;
        if (joined.Replaced is { } previous)
        {
            if (_logger.IsWarn) _logger.Warn($"Composer process {Wire.Describe(instance)} ({session.Name}) subscribed again; ended its older subscription.");
            previous.End($"composer process {Wire.Describe(instance)} subscribed again on another connection");
        }

        if (joined.Evicted is { } evicted && _logger.IsWarn)
            _logger.Warn($"Dropped the session of the disconnected composer {evicted.Name} to make room for another.");

        if (joined.New && _logger.IsInfo)
        {
            _logger.Info($"Composer {session.Name} joined at its first ticket, {session.FirstTicket}; its blocks rank behind those of established " +
                $"composers until ticket {session.FirstTicket + ComposeSessions.NewlyJoinedTickets}; {connected} composers are connected.");
        }

        return joined.Subscription;
    }

    /// <summary>The subscription ended; its session stays, disconnected.</summary>
    public void Unsubscribe(ComposeSubscription subscription)
    {
        lock (_lock) _sessions.Unsubscribe(subscription);
    }

    /// <summary>Whether <paramref name="subscription"/> is its session's latest and open.</summary>
    public bool IsCurrent(ComposeSubscription subscription)
    {
        lock (_lock) return _sessions.Current(subscription) is not null;
    }

    /// <summary>Whether ticket <paramref name="id"/> is open for answers.</summary>
    public bool IsOpen(ulong id)
    {
        lock (_lock) return _open?.Ticket.Id == id;
    }

    /// <summary>
    /// Asks every connected composer for the child of <paramref name="parent"/> that <paramref name="ask"/> names, within the ticket
    /// timeout or the ask's share when that is shorter, and imports the best block they give.
    /// </summary>
    /// <returns>The block the node accepted, or why no composer gave one.</returns>
    public async Task<(Block? Block, string Reason)> Build(BlockHeader parent, BlockAsk ask, CancellationToken token)
    {
        TimeSpan allowed = ask.Within is { } within && within < ticketTimeout ? within : ticketTimeout;
        long asked = Now;
        ComposeTicket asking = new(Instance, 0, ask.Future ? ComposeTicketKind.Future : ComposeTicketKind.Live, (ulong)parent.Number, parent.Hash!,
            parent.Timestamp + l2BlockSeconds);
        (OpenTicket? open, string? unissued) = Issue(asking, asked + (long)allowed.TotalMilliseconds, (long)allowed.TotalMilliseconds);
        if (open is null) return (null, unissued!);

        Collected collected;
        try
        {
            collected = await Gather(open, token);
        }
        catch
        {
            Close(open);
            throw;
        }

        return await TakeBest(open.Ticket, Sort(open.Ticket, collected), open.DeadlineMs, asked);
    }

    /// <summary>
    /// Takes a composer's answer: checks it and records it for its ticket's collector. The cheap refusals come first, under the
    /// lock; the block checks run outside it, and the ticket stays open for them until its deadline.
    /// </summary>
    public async Task<SubmitReply> Submit(Answer answer, string? certificateOwner = null)
    {
        (Arrived? arrived, SubmitReply? refusal) = Arrive(answer, certificateOwner);
        SubmitReply reply;
        if (arrived is null)
        {
            reply = refusal!;
        }
        else
        {
            (SubmitReply checkedReply, CheckedAnswer checkedAnswer) = await Task.Run(() => Check(arrived, answer));
            reply = Record(arrived, checkedReply, checkedAnswer);
        }

        if (reply.OutcomeCase == SubmitReply.OutcomeOneofCase.Refused && _logger.IsWarn)
            _logger.Warn($"Refused a composer's answer to ticket {(answer.HasTicketId ? answer.TicketId : 0)}: {reply.Refused}: {reply.Detail}");
        return reply;
    }

    /// <summary>Queues <paramref name="ticket"/> for every connected composer and opens it under the next id.</summary>
    /// <returns>The open ticket, or why it went to no one.</returns>
    private (OpenTicket?, string?) Issue(ComposeTicket ticket, long deadlineMs, long allowedMs)
    {
        OpenTicket? abandoned;
        OpenTicket open;
        lock (_lock)
        {
            ComposeTicket issued = ticket with { Id = _lastTicket + 1 };
            List<Target> targets = [];
            foreach (ComposeSession session in _sessions.Connected())
            {
                string? unqueued = session.Subscription!.Queue(new TicketOut(issued, deadlineMs, _headVersion));
                targets.Add(new Target(session.Instance, session.Name, !session.Behind, unqueued));
            }

            if (targets.Count == 0) return (null, "no composer is connected");
            if (!targets.Exists(static target => target.Unqueued is null))
            {
                List<(string, string)> reasons = [with(targets.Count)];
                foreach (Target target in targets) reasons.Add((target.Name, target.Unqueued!));
                return (null, Describe(reasons));
            }

            _lastTicket = issued.Id;
            abandoned = _open;
            if (abandoned is not null) Remember(abandoned.Closed(abandoned.DeadlineMs));
            open = new OpenTicket(issued, deadlineMs, allowedMs, targets);
            _open = open;
        }

        if (abandoned is not null && _logger.IsWarn)
            _logger.Warn($"Ticket {abandoned.Ticket.Id} was still open when ticket {open.Ticket.Id} was issued: its caller stopped waiting for it; closed it.");
        return (open, null);
    }

    private async Task<Collected> Gather(OpenTicket open, CancellationToken token)
    {
        while (true)
        {
            lock (_lock)
            {
                if (_open != open || !open.Awaits()) break;
            }

            long left = open.DeadlineMs - Now;
            if (left <= 0) break;
            await open.Wake.Wait(TimeSpan.FromMilliseconds(left), token);
        }

        return Close(open);
    }

    /// <summary>
    /// Closes <paramref name="open"/>: returns the answers recorded and why each other composer gave none. A composer it was not
    /// queued for, or that gave no answer by the deadline, falls behind; one whose answer is still being checked is judged by its check.
    /// </summary>
    private Collected Close(OpenTicket open)
    {
        List<(string Name, string Reason)> silent = [];
        List<(string Name, string Reason)> fell = [];
        bool expired = Now >= open.DeadlineMs;
        lock (_lock)
        {
            if (_open != open) return new Collected([], silent, expired);
            _open = null;
            Remember(open.Closed(open.DeadlineMs));
            foreach (Target target in open.Targets)
            {
                string reason;
                switch (target.Answering)
                {
                    case Answering.Recorded:
                        continue;
                    case Answering.Checking:
                        reason = "its answer was still being checked at the deadline";
                        break;
                    case Answering.SessionEnded:
                        reason = "its session ended while its answer was checked";
                        break;
                    default:
                        reason = target.Unqueued ?? (expired ? $"no answer within {open.AllowedMs} ms" : "the ticket closed early, on another composer's block");
                        if ((expired || target.Unqueued is not null) && _sessions.FellBehind(target.Composer, open.Ticket.Id) is { } name)
                            fell.Add((name, reason));
                        break;
                }

                silent.Add((target.Name, reason));
            }
        }

        foreach ((string name, string reason) in fell) LogFellBehind(open.Ticket, name, reason);
        return new Collected(open.Answers, silent, expired);
    }

    /// <summary>Takes the arrival of an answer to a ticket that went to its composer and is open, or closed early before its deadline.</summary>
    /// <returns>The arrival to check, or the reply that refuses it.</returns>
    private (Arrived?, SubmitReply?) Arrive(Answer answer, string? certificateOwner)
    {
        if (!answer.HasTicketId) return (null, Refused(SubmitRefusal.Malformed, "ticket_id is absent"));
        ulong id = answer.TicketId;
        if (answer.KindCase == Answer.KindOneofCase.None) return (null, Refused(SubmitRefusal.Malformed, "the answer has no kind"));
        if (answer.SequencerInstance.Length != Wire.InstanceSize)
            return (null, Refused(SubmitRefusal.Malformed, $"sequencer_instance has {answer.SequencerInstance.Length} bytes, not {Wire.InstanceSize}"));
        if (answer.SequencerInstance != Instance)
            return (null, Refused(SubmitRefusal.WrongSequencer, $"a ticket of sequencer process 0x{Convert.ToHexStringLower(answer.SequencerInstance.Span)}; this is 0x{Convert.ToHexStringLower(Instance.Span)}"));

        UInt128 composer;
        try
        {
            composer = Wire.ComposerInstance(answer.Secret);
        }
        catch (RpcException e)
        {
            return (null, Refused(SubmitRefusal.Malformed, e.Status.Detail));
        }

        const string notATarget = "the ticket did not go to this composer";
        const string duplicate = "this composer already answered the ticket";
        lock (_lock)
        {
            if (_sessions.Get(composer) is not { } session || session.CertificateOwner != certificateOwner)
                return (null, Refused(SubmitRefusal.UnknownSession, "no session of this sequencer process belongs to the secret"));

            long now = Now;
            if (_open is not { } open || open.Ticket.Id != id)
            {
                if (id == 0 || id > _lastTicket) return (null, Refused(SubmitRefusal.UnknownTicket, "no such ticket was issued"));
                ClosedTicket? closed = null;
                foreach (ClosedTicket candidate in _closed)
                {
                    if (candidate.Ticket.Id != id) continue;
                    closed = candidate;
                    break;
                }
                if (closed is null) return (null, Refused(SubmitRefusal.Late, "the ticket closed"));
                if (!closed.Targets.Contains(composer)) return (null, Refused(SubmitRefusal.UnknownTicket, notATarget));
                if (closed.Answered.Contains(composer)) return (null, Refused(SubmitRefusal.Duplicate, duplicate));
                if (now >= closed.DeadlineMs) return (null, Refused(SubmitRefusal.Late, "after the deadline"));
                closed.Answered.Add(composer);
                return (new Arrived(closed.Ticket, composer, session.Id, session.Name, 0, "the ticket closed early, on another composer's block"), null);
            }

            Target? target = open.Targets.Find(t => t.Composer == composer);
            if (target is null) return (null, Refused(SubmitRefusal.UnknownTicket, notATarget));
            if (target.Answering != Answering.Awaited) return (null, Refused(SubmitRefusal.Duplicate, duplicate));
            if (now >= open.DeadlineMs) return (null, Refused(SubmitRefusal.Late, "after the deadline"));
            target.Answering = Answering.Checking;
            return (new Arrived(open.Ticket, composer, session.Id, session.Name, open.Arrived++, null), null);
        }
    }

    private (SubmitReply, CheckedAnswer) Check(Arrived arrived, Answer answer)
    {
        try
        {
            return answer.KindCase switch
            {
                Answer.KindOneofCase.NotReady => (Accepted(), new CheckedAnswer(AnswerKind.NotReady, null, 0, Text(answer.NotReady))),
                Answer.KindOneofCase.Failed => (Accepted(), new CheckedAnswer(AnswerKind.Failed, null, 0, Text(answer.Failed))),
                Answer.KindOneofCase.Block => CheckBlock(arrived.Ticket, answer.Block),
                _ => Refuse(SubmitRefusal.Invalid, $"the answer does not fit a {arrived.Ticket.KindName} ticket"),
            };
        }
        catch (Exception e)
        {
            return Refuse(SubmitRefusal.Invalid, $"its checks failed: {e.Message}");
        }

        static string Text(string text) => ComposeSessions.Printable(text, MaxReasonChars);
    }

    private (SubmitReply, CheckedAnswer) CheckBlock(ComposeTicket ticket, ByteString rlp)
    {
        CheckedBlock block = check.Check(rlp, ticket);
        return block.Block is null
            ? Refuse(block.Refusal, block.Detail!)
            : (Accepted(), new CheckedAnswer(AnswerKind.Block, block.Block, block.Bytes, null));
    }

    private static (SubmitReply, CheckedAnswer) Refuse(SubmitRefusal refusal, string detail) =>
        (Refused(refusal, detail), new CheckedAnswer(AnswerKind.Refused, null, 0, $"the composer's answer was refused, {refusal}: {detail}"));

    /// <summary>
    /// Records an arrival, checked into <paramref name="reply"/> and <paramref name="answer"/>, and what it says of its composer's
    /// pace. An answer whose ticket closed before it or during its checks is not taken: refused <c>LATE</c> if it passed them.
    /// One whose composer's session ended, or gave way to a new one, during its checks is refused <c>UNKNOWN_SESSION</c>.
    /// </summary>
    private SubmitReply Record(Arrived arrived, SubmitReply reply, CheckedAnswer answer)
    {
        string? fell;
        lock (_lock)
        {
            OpenTicket? open = arrived.ClosedEarly is null && _open?.Ticket.Id == arrived.Ticket.Id ? _open : null;
            if (_sessions.Get(arrived.Composer)?.Id != arrived.Session)
            {
                if (open?.Targets.Find(t => t.Composer == arrived.Composer) is { } ended) ended.Answering = Answering.SessionEnded;
                open?.Wake.Set();
                return Refused(SubmitRefusal.UnknownSession, "the composer's session ended while its answer was checked");
            }

            if (answer.Usable)
            {
                _sessions.KeptUp(arrived.Composer, arrived.Ticket.Id);
                fell = null;
            }
            else
            {
                fell = _sessions.FellBehind(arrived.Composer, arrived.Ticket.Id);
            }

            if (open is not null && Now < open.DeadlineMs)
            {
                if (open.Targets.Find(t => t.Composer == arrived.Composer) is { } target) target.Answering = Answering.Recorded;
                open.Answers.Add(new Received(arrived.Composer, arrived.Name, arrived.Arrival, answer.Block?.GasUsed ?? 0, answer));
                open.Wake.Set();
            }
            else if (reply.OutcomeCase == SubmitReply.OutcomeOneofCase.Accepted)
            {
                reply = Refused(SubmitRefusal.Late, arrived.ClosedEarly ?? "the deadline passed during the checks");
            }
        }

        if (fell is not null) LogFellBehind(arrived.Ticket, fell, "it gave no usable answer");
        return reply;
    }

    /// <summary>The answers that carry a block, ranked, and why each other composer gave none.</summary>
    private Sorted Sort(ComposeTicket ticket, Collected collected)
    {
        List<Received> blocks = [];
        List<(string, string)> reasons = [];
        foreach (Received received in collected.Answers)
        {
            switch (received.Answer.Kind)
            {
                case AnswerKind.Block:
                    blocks.Add(received);
                    break;
                case AnswerKind.NotReady:
                    reasons.Add((received.Name, $"the composer was not ready: {received.Answer.Reason}"));
                    break;
                case AnswerKind.Failed:
                    reasons.Add((received.Name, $"the composer could not build the block: {received.Answer.Reason}"));
                    break;
                default:
                    reasons.Add((received.Name, received.Answer.Reason!));
                    break;
            }
        }

        reasons.AddRange(collected.Silent);
        Dictionary<UInt128, ComposerStanding> standings = [];
        standings.EnsureCapacity(blocks.Count);
        lock (_lock)
        {
            foreach (Received block in blocks)
                standings.Add(block.Composer, _sessions.Standing(block.Composer, ticket.Id));
        }
        blocks.Sort((left, right) =>
        {
            int order = ((int)standings[left.Composer]).CompareTo((int)standings[right.Composer]);
            if (order != 0) return order;
            order = right.GasUsed.CompareTo(left.GasUsed);
            return order != 0 ? order : left.Arrival.CompareTo(right.Arrival);
        });
        return new Sorted(blocks, reasons, collected.RanToDeadline);
    }

    /// <summary>
    /// Imports the ranked blocks until the node accepts one: the first always, each other only before <paramref name="deadlineMs"/>.
    /// A block the node refuses strikes the composer of each answer that carries it, and is imported once.
    /// </summary>
    private async Task<(Block?, string)> TakeBest(ComposeTicket ticket, Sorted sorted, long deadlineMs, long askedMs)
    {
        List<(string, string)> reasons = sorted.Reasons;
        Dictionary<Hash256AsKey, string> refused = [];
        for (int i = 0; i < sorted.Blocks.Count; i++)
        {
            Received received = sorted.Blocks[i];
            if (i > 0 && Now >= deadlineMs)
            {
                if (_logger.IsInfo) _logger.Info($"The {ticket.KindName} ticket {ticket.Id} is past its deadline; none of the {sorted.Blocks.Count - i} blocks left is imported.");
                for (int j = i; j < sorted.Blocks.Count; j++)
                    reasons.Add((sorted.Blocks[j].Name, "the ticket's deadline passed before it was imported"));
                break;
            }

            Block block = received.Answer.Block!;
            if (!refused.TryGetValue(block.Hash!, out string? refusal))
            {
                try
                {
                    await engine.Insert(block);
                    if (_logger.IsInfo)
                    {
                        _logger.Info($"Composer {received.Name} answered the {ticket.KindName} ticket {ticket.Id} with block {block.ToString(Block.Format.Short)}, " +
                            $"which the sequencer took {Now - askedMs} ms after it asked{(sorted.RanToDeadline ? ", at the deadline" : "")}; {received.Answer.Bytes} bytes.");
                    }

                    return (blockTree.FindBlock(block.Hash!, BlockTreeLookupOptions.None) ?? block, "");
                }
                catch (EezFollowerException e)
                {
                    refusal = $"this sequencer's node refused block {block.Hash}: {e.Message}";
                    refused[block.Hash!] = refusal;
                }
                catch (EezEngineUnavailableException e)
                {
                    return (null, $"this sequencer's node could not import block {block.Hash} of composer {received.Name}: {e.Message}");
                }
            }

            lock (_lock) _sessions.Strike(received.Composer, ticket.Id);
            if (_logger.IsWarn)
            {
                _logger.Warn($"Composer {received.Name} sent block {block.ToString(Block.Format.Short)}, which is at fault; its blocks rank last for " +
                    $"{ComposeSessions.StrikeTickets} tickets: {refusal}");
            }

            reasons.Add((received.Name, refusal));
        }

        return (null, reasons.Count == 0 ? "no composer answered" : Describe(reasons));
    }

    /// <summary>Remembers a closed ticket until its deadline, the newest <see cref="ClosedMax"/> at most. The caller locks.</summary>
    private void Remember(ClosedTicket closed)
    {
        long now = Now;
        while (_closed.TryPeek(out ClosedTicket? oldest) && (oldest.DeadlineMs < now || _closed.Count >= ClosedMax)) _closed.Dequeue();
        _closed.Enqueue(closed);
    }

    private void LogFellBehind(ComposeTicket ticket, string name, string reason)
    {
        if (_logger.IsWarn)
        {
            _logger.Warn($"Composer {name} fell behind at ticket {ticket.Id}: {reason}; until it answers a ticket in time with a block, a ticket " +
                "waits for it only while no block has arrived.");
        }
    }

    /// <summary>One line of the composers' reasons.</summary>
    internal static string Describe(IReadOnlyList<(string Name, string Reason)> reasons)
    {
        if (reasons.Count == 1) return reasons[0].Reason;
        StringBuilder text = new();
        foreach ((string name, string reason) in reasons)
        {
            if (text.Length != 0) text.Append("; ");
            text.Append(name).Append(": ").Append(reason);
        }
        return text.ToString();
    }

    internal static SubmitReply Accepted() => new() { Accepted = new Unit() };

    internal static SubmitReply Refused(SubmitRefusal refusal, string detail) => new() { Refused = refusal, Detail = detail };

    private enum Answering
    {
        Awaited,

        /// <summary>Its answer arrived in time and is being checked.</summary>
        Checking,
        Recorded,

        /// <summary>Its session ended during the checks of its answer: it gives none.</summary>
        SessionEnded,
    }

    internal enum AnswerKind
    {
        Block,
        NotReady,
        Failed,
        Refused,
    }

    /// <param name="Reason">Why there is no block: the composer's reason, or the refusal.</param>
    internal sealed record CheckedAnswer(AnswerKind Kind, Block? Block, int Bytes, string? Reason)
    {
        /// <summary>A block that passed the checks.</summary>
        public bool Usable => Kind == AnswerKind.Block;
    }

    /// <param name="Arrival">Its place among the ticket's answers, from 0.</param>
    internal sealed record Received(UInt128 Composer, string Name, int Arrival, ulong GasUsed, CheckedAnswer Answer);

    /// <param name="ClosedEarly">Why it is late: its ticket closed early, so it only says whether its composer keeps up.</param>
    private sealed record Arrived(ComposeTicket Ticket, UInt128 Composer, ulong Session, string Name, int Arrival, string? ClosedEarly);

    private sealed record Collected(List<Received> Answers, List<(string Name, string Reason)> Silent, bool RanToDeadline);

    private sealed record Sorted(List<Received> Blocks, List<(string Name, string Reason)> Reasons, bool RanToDeadline);

    /// <summary>One composer a ticket went to.</summary>
    /// <param name="Waited">It was not behind at the issue: the ticket waits for its answer.</param>
    /// <param name="Unqueued">Why the ticket was not queued for its writer.</param>
    private sealed record Target(UInt128 Composer, string Name, bool Waited, string? Unqueued)
    {
        public Answering Answering { get; set; }

        public bool MayAnswer => Answering == Answering.Awaited && Unqueued is null;
    }

    private sealed class OpenTicket(ComposeTicket ticket, long deadlineMs, long allowedMs, List<Target> targets)
    {
        public ComposeTicket Ticket { get; } = ticket;
        public long DeadlineMs { get; } = deadlineMs;
        public long AllowedMs { get; } = allowedMs;
        public List<Target> Targets { get; } = targets;
        public List<Received> Answers { get; } = [];
        public int Arrived { get; set; }
        public Wakeup Wake { get; } = new();

        /// <summary>
        /// Whether the ticket stays open: an answer is being checked, or a composer it reached may still answer and either the
        /// ticket waits for that one or no block has arrived.
        /// </summary>
        public bool Awaits()
        {
            bool mayAnswer = false;
            foreach (Target target in Targets)
            {
                if (target.Answering == Answering.Checking || (target.Waited && target.MayAnswer)) return true;
                mayAnswer |= target.MayAnswer;
            }
            return mayAnswer && !Answers.Exists(static answer => answer.Answer.Kind == AnswerKind.Block);
        }

        public ClosedTicket Closed(long deadlineMs)
        {
            HashSet<UInt128> targeted = [with(Targets.Count)];
            HashSet<UInt128> answered = [with(Targets.Count)];
            foreach (Target target in Targets)
            {
                targeted.Add(target.Composer);
                if (target.Answering != Answering.Awaited) answered.Add(target.Composer);
            }
            return new ClosedTicket(Ticket, deadlineMs, targeted, answered);
        }
    }

    /// <summary>A closed ticket, the composers it went to and those that answered it.</summary>
    private sealed record ClosedTicket(ComposeTicket Ticket, long DeadlineMs, HashSet<UInt128> Targets, HashSet<UInt128> Answered);
}
