// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Channels;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using static Nethermind.Network.Discovery.Discv5.Kademlia.TopicDiscoveryService;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>Maintains one topic's registration table until the advertiser stops or switches topic.</summary>
internal sealed class TopicAdvertisement(
    IKademlia<PublicKey, Node> kademlia,
    IKademliaAdapter adapter,
    Hash256 topic,
    TimeProvider timeProvider,
    ValueHash256 self,
    ILogManager logManager)
{
    private const int Target = 10;
    private const int StandbyLimit = 20;
    private const int Concurrency = 4;
    private const int MaxUpdates = Depth * (Target + StandbyLimit);
    private static readonly TimeSpan RefillInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AttemptBudget = TopicRegistrar.Lifetime * 1.5;
    private static readonly TimeSpan MinWait = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logManager.GetClassLogger<TopicAdvertisement>();
    private readonly long _origin = timeProvider.GetTimestamp();
    private readonly LruCache<Hash256, TimeSpan> _failed = new(4096, "TopDisc failed registrations");
    private readonly LruCache<Hash256, TimeSpan> _overloaded = new(4096, "TopDisc overloaded registrars");
    private readonly Channel<Update> _updates = Channel.CreateBounded<Update>(MaxUpdates);
    private readonly List<Task> _requests = [with(Concurrency)];
    private readonly List<Registration>?[] _buckets = new List<Registration>?[Depth];
    private int _nextBucket;

    private TimeSpan Now => timeProvider.GetElapsedTime(_origin);

    // The first Target entries in each bucket are waiting or registered. Removing one promotes the oldest standby.
    private sealed class Registration(Node node, ulong sequence, int? prefix, TimeSpan now)
    {
        internal Node Node = node;
        internal ulong Sequence = sequence;
        internal int? Prefix = prefix;
        internal int FilledBuckets;
        internal Task? Request;
        internal bool Registered;
        internal TimeSpan Due = now;
        internal TimeSpan TotalWait;
        internal byte[] Ticket = [];
    }

    private readonly record struct Update(Node? Node = null, bool Removed = false, Registration? Sender = null, TopicRegistrationResult? Response = null, bool NotSent = false);

    internal async Task RunAsync(CancellationToken token)
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using ITimer timer = timeProvider.CreateTimer(_ => _updates.Writer.TryWrite(default), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        TimeSpan refill = TimeSpan.Zero;
        kademlia.OnNodeAdded += Added;
        kademlia.OnNodeRemoved += Removed;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < MaxUpdates && _updates.Reader.TryRead(out Update update); i++)
                {
                    if (update.Sender is { Request: { } request } sender)
                    {
                        await request;
                        _requests.Remove(request);
                        sender.Request = null;
                        if (update.NotSent) sender.Due = Now + MinWait;
                        else Complete(sender, update.Response, Now);
                    }
                    else if (update.Node is { } node)
                    {
                        if (update.Removed) Remove(node);
                        else Offer(node, Now);
                    }
                }

                TimeSpan now = Now;
                Expire(now);
                if (now >= refill)
                {
                    foreach (Node node in kademlia.IterateNodes())
                        Offer(node, now);
                    refill = Now + RefillInterval;
                }

                int[]? distances = null;
                while (_requests.Count < Concurrency && NextDue(Now) is { } attempt)
                {
                    token.ThrowIfCancellationRequested();
                    if (!KademliaAdapter.IsTopicCandidate(attempt.Node))
                    {
                        Remove(attempt.Node);
                        continue;
                    }
                    attempt.Request = RequestAsync(attempt, distances ??= OpenDistances(), stop.Token);
                    _requests.Add(attempt.Request);
                }

                if (_updates.Reader.TryPeek(out _)) continue;
                TimeSpan delay = NextWake(refill) - Now;
                if (delay <= TimeSpan.Zero) continue;
                timer.Change(delay, Timeout.InfiniteTimeSpan);
                await _updates.Reader.WaitToReadAsync(token);
            }
        }
        finally
        {
            kademlia.OnNodeAdded -= Added;
            kademlia.OnNodeRemoved -= Removed;
            try
            {
                await stop.CancelAsync();
            }
            finally
            {
                await Task.WhenAll(_requests);
            }
        }
    }

    private void Added(object? sender, Node node) => _updates.Writer.TryWrite(new Update(node));
    private void Removed(object? sender, Node node) => _updates.Writer.TryWrite(new Update(node, Removed: true));

    private async Task RequestAsync(Registration attempt, int[] distances, CancellationToken token)
    {
        TopicRegistrationResult? result = null;
        try
        {
            result = await adapter.RegisterTopic(attempt.Node, topic, distances, attempt.Ticket, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (KademliaRequestNotSentException)
        {
            await _updates.Writer.WriteAsync(new Update(Sender: attempt, NotSent: true), token);
            return;
        }
        catch (Exception ex)
        {
            if (_logger.IsDebug) _logger.Debug($"TopDisc registration failed: {ex:hide}");
        }

        await _updates.Writer.WriteAsync(new Update(Sender: attempt, Response: result), token);
    }

    private void Complete(Registration attempt, TopicRegistrationResult? result, TimeSpan now)
    {
        if (result is not null)
        {
            foreach (Node node in result.AuxiliaryNodes)
                Offer(node, now, attempt);
        }

        if (result is null || (!result.IsAdmitted && result.Ticket.Length == 0))
        {
            _failed.Set(attempt.Node.Id.Hash, now + TopicRegistrar.Lifetime);
            Remove(attempt.Node);
        }
        else if (result.IsAdmitted)
        {
            attempt.Registered = true;
            attempt.Ticket = [];
            attempt.Due = now + (result.WaitTime < TopicRegistrar.Lifetime ? result.WaitTime : TopicRegistrar.Lifetime);
        }
        else
        {
            TimeSpan wait = result.WaitTime < MinWait ? MinWait : result.WaitTime;
            if (wait > AttemptBudget - attempt.TotalWait)
            {
                _overloaded.Set(attempt.Node.Id.Hash, now + TopicRegistrar.Lifetime);
                Remove(attempt.Node);
                return;
            }

            attempt.TotalWait += wait;
            attempt.Due = now + wait;
            attempt.Ticket = result.Ticket;
        }
    }

    private void Offer(Node node, TimeSpan now, Registration? source = null)
    {
        Hash256 id = node.Id.Hash;
        if (id == self || node.Enr is not { } record || !TopicDiscoveryEntry.IsSupported(record) ||
            _failed.Get(id) > now || _overloaded.Get(id) > now)
            return;

        int index = Bucket(topic, node);
        List<Registration> bucket = _buckets[index] ??= [];
        Registration? existing = null;
        int? prefix = TopicAddress.Prefix(record);
        bool conflict = false;
        foreach (Registration entry in bucket)
        {
            if (entry.Node.Id.Hash == id)
                existing = entry;
            else if (prefix.HasValue && entry.Prefix == prefix)
                conflict = true;
        }

        int bit = 1 << index;
        if (existing is null && (conflict || bucket.Count == Target + StandbyLimit ||
            (source is not null && (source.FilledBuckets & bit) != 0)))
            return;

        if (existing is not null && (existing.Request is not null || existing.Sequence >= record.EnrSequence))
            return;

        if (!KademliaAdapter.IsTopicCandidate(node) || !KademliaAdapter.TryGetAcceptableDiscoveryEndpoint(record, PeerAddressPermissions.All, null, null, out _))
            return;

        if (existing is not null)
        {
            if (conflict)
            {
                bucket.Remove(existing);
                return;
            }

            existing.Node = node;
            existing.Sequence = record.EnrSequence;
            existing.Prefix = prefix;
            return;
        }

        bucket.Add(new Registration(node, record.EnrSequence, prefix, now));
        if (source is not null) source.FilledBuckets |= bit;
    }

    private void Remove(Node node)
    {
        if (_buckets[Bucket(topic, node)] is not { } bucket) return;
        for (int i = 0; i < bucket.Count; i++)
        {
            if (bucket[i].Request is null && bucket[i].Node.Id == node.Id)
            {
                bucket.RemoveAt(i);
                return;
            }
        }
    }

    private void Expire(TimeSpan now)
    {
        foreach (List<Registration>? bucket in _buckets)
        {
            if (bucket is null) continue;
            for (int i = Math.Min(bucket.Count, Target) - 1; i >= 0; i--)
            {
                if (bucket[i].Registered && bucket[i].Due <= now)
                    bucket.RemoveAt(i);
            }
        }
    }

    private Registration? NextDue(TimeSpan now)
    {
        for (int offset = 0; offset < Depth; offset++)
        {
            int index = (_nextBucket + offset) % Depth;
            if (_buckets[index] is not { } bucket) continue;
            Registration? best = null;
            for (int i = 0; i < Math.Min(bucket.Count, Target); i++)
            {
                Registration candidate = bucket[i];
                if (candidate.Registered || candidate.Request is not null || candidate.Due > now) continue;
                if (best is null || (candidate.Ticket.Length != 0 && best.Ticket.Length == 0) ||
                    ((candidate.Ticket.Length == 0) == (best.Ticket.Length == 0) && candidate.Due < best.Due))
                    best = candidate;
            }
            if (best is null) continue;
            _nextBucket = (index + 1) % Depth;
            return best;
        }
        return null;
    }

    private TimeSpan NextWake(TimeSpan refill)
    {
        TimeSpan next = refill;
        foreach (List<Registration>? bucket in _buckets)
        {
            if (bucket is null) continue;
            for (int i = 0; i < Math.Min(bucket.Count, Target); i++)
            {
                Registration entry = bucket[i];
                if (entry.Request is null && (entry.Registered || _requests.Count < Concurrency) && entry.Due < next)
                    next = entry.Due;
            }
        }
        return next;
    }

    private int[] OpenDistances()
    {
        Span<int> distances = stackalloc int[Depth];
        int count = 0;
        for (int i = 0; i < Depth; i++)
        {
            if ((_buckets[i]?.Count ?? 0) < Target + StandbyLimit)
                distances[count++] = 256 - i;
        }
        return distances[..count].ToArray();
    }
}
