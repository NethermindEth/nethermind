// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool;

namespace Nethermind.Eez.Compose;

/// <summary>
/// A Rollup0 composer's part in the driver loop: answers the newest ticket of its sequencer once the follower holds the ticket's
/// parent, with a block built from the node's pool for a Live or Future ticket.
/// </summary>
/// <remarks>
/// A ticket whose parent the node does not hold <see cref="NotReadyMarginMs"/> before its deadline is answered "not ready". This
/// composer settles no cross-chain transactions: it answers a rich Sync ticket with "nothing to compose", and a plain Sync ticket
/// as failed, so its sequencer builds the Sync block itself.
/// </remarks>
internal sealed class ComposeTicketAnswerer(ComposeLink link, ILiveBlockSource blocks, IBlockTree blockTree, ITimestamper clock,
    ILogManager logManager, ComposeRefusedTransactions refusals, ITxPool pool)
    : IEezSequencer
{
    private const long NotReadyMarginMs = 50;
    private const long SubmitMarginMs = 50;
    private static readonly TimeSpan ParentPoll = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logManager.GetClassLogger<ComposeTicketAnswerer>();
    private (ComposeTicket Ticket, long DeadlineMs)? _pending;

    public async Task<DateTimeOffset> Advance(FollowerHeads heads, EezL1Block? latestL1, CancellationToken token)
    {
        if (link.TakeTicket() is { } newer)
        {
            if (_pending is { } superseded && _logger.IsDebug) _logger.Debug($"Ticket {superseded.Ticket.Id} gave way to ticket {newer.Ticket.Id} before it was answered.");
            _pending = newer;
        }

        if (_pending is not { } pending) return clock.UtcNowOffset + Idle;

        (ComposeTicket ticket, long deadlineMs) = pending;
        if (Environment.TickCount64 >= deadlineMs)
        {
            _pending = null;
            return clock.UtcNowOffset + Idle;
        }

        (Answer? answer, Block? block) = ticket.Kind switch
        {
            ComposeTicketKind.Sync => (new Answer { Nothing = new Unit() }, null),
            ComposeTicketKind.SyncPlain => (new Answer { Failed = "this composer builds Live and Future blocks only" }, null),
            _ => await Build(ticket, deadlineMs, token),
        };
        if (answer is null) return clock.UtcNowOffset + ParentPoll;

        _pending = null;
        await Submit(ticket, answer, block, deadlineMs, token);
        return clock.UtcNowOffset + Idle;
    }

    /// <returns>The answer, or <see langword="null"/> to wait for the follower to adopt the ticket's parent.</returns>
    internal async Task<(Answer?, Block?)> Build(ComposeTicket ticket, long deadlineMs, CancellationToken token)
    {
        BlockHeader? parent = blockTree.FindHeader(ticket.ParentHash, BlockTreeLookupOptions.None);
        if (parent is null || !blockTree.WasProcessed(ticket.ParentNumber, ticket.ParentHash))
        {
            return (Environment.TickCount64 < deadlineMs - NotReadyMarginMs ? null
                : new Answer { NotReady = $"the parent {ticket.ParentNumber} ({ticket.ParentHash}) is not adopted yet" }, null);
        }

        using CancellationTokenSource build = CancellationTokenSource.CreateLinkedTokenSource(token);
        build.CancelAfter(BuildBudget(deadlineMs - Environment.TickCount64));
        Block? block;
        try
        {
            block = await blocks.Produce(parent, new BlockAsk(ticket.Kind == ComposeTicketKind.Future, null), build.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && build.IsCancellationRequested)
        {
            return (new Answer { Failed = "the ticket's build budget expired" }, null);
        }
        return block switch
        {
            null => (new Answer { Failed = "the node produced no block" }, null),
            _ when block.Timestamp != ticket.Timestamp => (new Answer { Failed = $"the block has timestamp {block.Timestamp}, not the ticket's {ticket.Timestamp}" }, null),
            _ => (new Answer { Block = UnsafeByteOperations.UnsafeWrap(Rlp.Encode(block)) }, block),
        };
    }

    internal static TimeSpan BuildBudget(long remaining)
    {
        remaining = Math.Max(remaining, 0);
        return TimeSpan.FromMilliseconds(remaining - Math.Min(SubmitMarginMs, remaining / 2));
    }

    private async Task Submit(ComposeTicket ticket, Answer answer, Block? block, long deadlineMs, CancellationToken token)
    {
        answer.TicketId = ticket.Id;
        answer.SequencerInstance = ticket.SequencerInstance;
        try
        {
            SubmitReply reply = await link.Submit(answer, deadlineMs, token);
            if (reply.OutcomeCase == SubmitReply.OutcomeOneofCase.Refused)
            {
                if (block is not null) refusals.Apply(reply, block, pool);
                if (_logger.IsWarn) _logger.Warn($"The sequencer refused the {answer.KindCase} answer to {ticket.KindName} ticket {ticket.Id}: {reply.Refused}: {reply.Detail}");
            }
            else if (_logger.IsDebug) _logger.Debug($"Answered {ticket.KindName} ticket {ticket.Id} with {answer.KindCase}.");
        }
        catch (RpcException e)
        {
            token.ThrowIfCancellationRequested();
            if (_logger.IsWarn) _logger.Warn($"The answer to {ticket.KindName} ticket {ticket.Id} did not reach the sequencer: {e.StatusCode}: {e.Status.Detail}");
        }
    }
}
