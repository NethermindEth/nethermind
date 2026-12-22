// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Compose;

/// <summary>
/// Serves compose.v1. A subscriber whose config matches gets a welcome, the latest signed head and then the newest head each
/// time it changes, and each ticket of its session after the head of the ticket's parent. A subscriber that misses a head
/// fetches the blocks under the next one with <c>Blocks</c>.
/// </summary>
internal sealed class ComposeService(ComposeHub hub, ComposeConfig config, Address sequencer, IBlockTree blockTree, ILogManager logManager)
    : Compose.ComposeBase
{
    /// <summary>The most blocks one <c>Blocks</c> reply carries.</summary>
    public const ulong MaxBlocksPerReply = 64;

    /// <summary>How long a writer waits for its subscriber to take a frame before it ends the subscription.</summary>
    private static readonly TimeSpan SendWait = TimeSpan.FromSeconds(5);

    /// <summary>Room for a block's field tag and length prefix in a <c>BlocksReply</c>.</summary>
    private const int BlockFieldOverhead = 16;

    private readonly ILogger _logger = logManager.GetClassLogger<ComposeService>();
    private readonly SemaphoreSlim _reads = new(ComposeSessions.MaxComposers);

    public override async Task Subscribe(SubscribeRequest request, IServerStreamWriter<Frame> responseStream, ServerCallContext context)
    {
        ComposeSubscription subscription;
        try
        {
            ComposeConfig composer = ComposeConfig.FromRequest(request);
            UInt128 instance = Wire.ComposerInstance(request.Secret);
            IReadOnlyList<string> mismatches = config.Mismatches(composer);
            if (mismatches.Count != 0) throw ComposeConfig.Refused(mismatches);
            subscription = hub.Subscribe(instance, request.Name, CertificateOwner(context));
        }
        catch (RpcException e)
        {
            if (_logger.IsWarn) _logger.Warn($"Refused a composer's subscription from {context.Peer}: {e.StatusCode}: {e.Status.Detail}");
            throw;
        }

        if (_logger.IsInfo) _logger.Info($"Composer {subscription.Session.Name} subscribed to the signed heads from {context.Peer}.");
        CancellationToken stopping = context.GetHttpContext().RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, stopping);
        try
        {
            await Write(subscription, responseStream, lifetime.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            if (_logger.IsDebug) _logger.Debug($"Closed composer {subscription.Session.Name}'s subscription during shutdown.");
        }
        finally
        {
            hub.Unsubscribe(subscription);
        }
    }

    public override Task<SubmitReply> Submit(Answer request, ServerCallContext context) => hub.Submit(request, CertificateOwner(context));

    private static string? CertificateOwner(ServerCallContext context) =>
        context.GetHttpContext().Connection.ClientCertificate?.GetCertHashString(HashAlgorithmName.SHA256);

    public override async Task<BlocksReply> Blocks(BlocksRequest request, ServerCallContext context)
    {
        Hash256 from = Wire.Hash(request.FromHash, "from_hash");
        ulong count = Wire.Required(request.HasCount, request.Count, "count");
        if (count == 0) throw Wire.Malformed("count is 0");
        if (!_reads.Wait(0))
            throw new RpcException(new Status(StatusCode.ResourceExhausted, $"{ComposeSessions.MaxComposers} Blocks reads are running; ask again"));

        try
        {
            CancellationToken token = context.CancellationToken;
            return await Task.Run(() => BlocksBack(from, Math.Min(count, MaxBlocksPerReply), token), token);
        }
        finally
        {
            _reads.Release();
        }
    }

    /// <summary>
    /// Up to <paramref name="count"/> canonical blocks from <paramref name="from"/> down by hash, newest first, as consensus RLP;
    /// fewer where the walk leaves the canonical chain or the message cap ends it.
    /// </summary>
    private BlocksReply BlocksBack(Hash256 from, ulong count, CancellationToken token)
    {
        BlocksReply reply = new();
        long size = 0;
        Hash256? hash = from;
        while ((ulong)reply.Blocks.Count < count && hash is not null)
        {
            token.ThrowIfCancellationRequested();
            if (blockTree.FindBlock(hash, BlockTreeLookupOptions.RequireCanonical) is not { } block) break;
            byte[] rlp = Rlp.Encode(block);
            size += rlp.Length + BlockFieldOverhead;
            if (size > Wire.MaxMessageBytes)
            {
                if (reply.Blocks.Count == 0)
                {
                    throw new RpcException(new Status(StatusCode.ResourceExhausted,
                        $"block {hash} alone is {rlp.Length} bytes, above the {Wire.MaxMessageBytes}-byte message cap"));
                }

                break;
            }

            reply.Blocks.Add(UnsafeByteOperations.UnsafeWrap(rlp));
            hash = block.ParentHash;
        }

        return reply;
    }

    /// <summary>
    /// The subscription's writer: the welcome, then the newest head each time it changes, and each ticket once the head it was
    /// issued after has gone out. A ticket that cannot go out by its deadline, or that a newer one replaces first, is dropped.
    /// </summary>
    /// <exception cref="RpcException"><c>ABORTED</c> when the subscription is ended, for another of its process or a full queue.</exception>
    private async Task Write(ComposeSubscription subscription, IServerStreamWriter<Frame> stream, CancellationToken token)
    {
        await Send(subscription, stream, new Frame
        {
            RollupId = config.RollupId,
            Welcome = new Welcome { Version = ComposeConfig.Version, Sequencer = ByteString.CopyFrom(sequencer.Bytes), Instance = hub.Instance },
        }, token);

        long sentHead = 0;
        TicketOut? waiting = null;
        while (true)
        {
            if (subscription.Ended.IsCompleted) throw new RpcException(new Status(StatusCode.Aborted, subscription.Ended.Result));

            (long version, ByteString? head) = hub.Head;
            if (version != sentHead && head is not null)
            {
                await Send(subscription, stream, new Frame { RollupId = config.RollupId, Head = head }, token);
                sentHead = version;
            }

            while (subscription.TryTake(out TicketOut? next))
            {
                if (waiting is not null) Withheld(waiting, sentHead);
                waiting = next;
            }

            if (waiting is not null && waiting.HeadVersion <= sentHead)
            {
                long left = waiting.DeadlineMs - Environment.TickCount64;
                if (left > 0) await Send(subscription, stream, new Frame { RollupId = config.RollupId, Ticket = waiting.Ticket.ToWire((ulong)left) }, token);
                else Withheld(waiting, sentHead);
                waiting = null;
            }

            TimeSpan wait = waiting is null ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(Math.Max(waiting.DeadlineMs - Environment.TickCount64, 0));
            Task woken = subscription.Wake.Wait(wait, token);
            await Task.WhenAny(woken, subscription.Ended);
            token.ThrowIfCancellationRequested();
            if (waiting is not null && waiting.DeadlineMs <= Environment.TickCount64)
            {
                Withheld(waiting, sentHead);
                waiting = null;
            }
        }
    }

    private async Task Send(ComposeSubscription subscription, IServerStreamWriter<Frame> stream, Frame frame, CancellationToken token)
    {
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(SendWait);
        try
        {
            await stream.WriteAsync(frame, wait.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            string reason = $"this subscription took no frame for {SendWait.TotalMilliseconds} ms; subscribe again";
            if (_logger.IsWarn) _logger.Warn($"Composer {subscription.Session.Name} took no frame for {SendWait.TotalMilliseconds} ms; ending its subscription.");
            subscription.End(reason);
            throw new RpcException(new Status(StatusCode.Aborted, reason));
        }
    }

    /// <summary>Logs a ticket this writer drops unsent, unless a newer one replaced it before its deadline after it closed.</summary>
    private void Withheld(TicketOut ticket, long sentHead)
    {
        if (Environment.TickCount64 < ticket.DeadlineMs && !hub.IsOpen(ticket.Ticket.Id)) return;
        if (_logger.IsWarn)
        {
            _logger.Warn($"Did not send ticket {ticket.Ticket.Id} on parent {ticket.Ticket.ParentNumber}: the head it follows (version {ticket.HeadVersion}, " +
                $"last sent {sentHead}) had not gone out by its deadline, or a newer ticket came first.");
        }
    }
}
