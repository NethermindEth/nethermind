// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using static Nethermind.Network.Discovery.Discv5.Kademlia.TopicDiscoveryService;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>A single TopDisc lookup. Its history survives passes, but not the caller closing the stream.</summary>
internal sealed class TopicLookup(
    IKademlia<PublicKey, Node> kademlia,
    IKademliaAdapter adapter,
    Hash256 topic,
    TimeProvider clock,
    ValueHash256 self,
    ILogManager logManager)
{
    private const int PassLimit = 32;
    private const int BucketSize = 8;
    private const int PrefixLimit = 10;
    private const int YieldFloor = 8;
    private const int Last = Depth - 1;
    private static readonly TimeSpan PassGap = TimeSpan.FromSeconds(2);
    private readonly ILogger _logger = logManager.GetClassLogger<TopicLookup>();
    private readonly Dictionary<Hash256, TimeSpan> _asked = [];
    private readonly HashSet<Hash256> _failed = [];
    private readonly Dictionary<int, HashSet<Hash256>> _prefixes = [];
    private readonly Queue<Expiry> _expiry = [];
    private readonly long _origin = clock.GetTimestamp();
    private readonly TopicResults _results = new(clock);
    private int _active;
    private bool _retry;

    private TimeSpan Now => clock.GetElapsedTime(_origin);

    internal async IAsyncEnumerable<Node> RunAsync([EnumeratorCancellation] CancellationToken token)
    {
        int idle = 0;
        while (!token.IsCancellationRequested)
        {
            TimeSpan start = Now;
            int first = _active;
            bool delivered = false;
            Pass pass = new();
            Prune(start);
            foreach (Node node in kademlia.IterateNodes()) Offer(pass, node);

            while (pass.Queries < PassLimit)
            {
                token.ThrowIfCancellationRequested();
                Prune(Now);
                if (!Select(pass, out Candidate target)) break;
                SearchBucket bucket = pass.Buckets[target.Index];
                bucket.Candidates.Remove(target);
                if (!KademliaAdapter.IsTopicCandidate(target.Node)) continue;
                pass.Queries++;
                TopicQueryResult? reply;
                try
                {
                    reply = await adapter.FindTopicNodes(target.Node, topic, Hints(pass), token);
                }
                catch (KademliaRequestNotSentException)
                {
                    continue;
                }
                catch (Exception e) when (e is SocketException or IOException or TimeoutException)
                {
                    if (_logger.IsTrace) _logger.Trace($"Discv5 topic query failed: {e:hide}");
                    reply = null;
                }

                RecordSelection(target, Now);
                Hash256 id = target.Node.Id.Hash;
                bucket.Queries++;
                if (reply is null)
                {
                    bucket.Failures++;
                    if (_failed.Add(id)) _expiry.Enqueue(new(id, null, true, Now + TopicRegistrar.Lifetime));
                }
                else
                {
                    if (!_asked.ContainsKey(id)) _expiry.Enqueue(new(id, null, false, Now + TopicRegistrar.Lifetime));
                    _asked[id] = Now;
                    if (target.Prefix is { } prefix) bucket.Answered.Add(prefix);
                    if (reply.IsComplete || reply.AdvertisementCount >= YieldFloor)
                    {
                        if (bucket.Sample(reply.AdvertisementCount, target.Index, ref _active)) pass.Placed = true;
                    }

                    uint added = 0;
                    foreach (Node node in reply.AuxiliaryNodes)
                    {
                        uint bit = 1u << Bucket(topic, node);
                        if ((added & bit) == 0 && Offer(pass, node)) added |= bit;
                    }

                    pass.Usable |= reply.Advertisers.Length != 0;
                    _results.Enqueue(reply.Advertisers);
                }

                foreach (Node node in _results.Release(flush: false))
                {
                    delivered = true;
                    yield return node;
                }
            }

            foreach (Node node in _results.Release(flush: true))
            {
                delivered = true;
                yield return node;
            }
            _results.EndPass();

            Advance(pass, first);
            idle = !delivered && (!pass.Usable || first == _active) ? Math.Min(idle + 1, 5) : 0;
            TimeSpan delay = TimeSpan.FromSeconds(Math.Min(60, PassGap.TotalSeconds * (1 << idle))) - (Now - start);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock, token);
        }
    }

    private bool Offer(Pass pass, Node node)
    {
        Hash256 id = node.Id.Hash;
        if (id == self || pass.Queried.Contains(id) || node.Enr is not { } record ||
            !TopicDiscoveryEntry.IsSupported(record)) return false;

        int index = Bucket(topic, node);
        SearchBucket bucket = pass.Buckets[index];
        int? prefix = TopicAddress.Prefix(record);
        if (_failed.Contains(id) || FullPrefix(prefix, id)) return false;
        if (_asked.TryGetValue(id, out TimeSpan lastQuery))
        {
            if (lastQuery < pass.Oldest && KademliaAdapter.IsTopicCandidate(node))
            {
                pass.Oldest = lastQuery;
                pass.Spare = new(node, index, prefix);
            }
            return false;
        }
        if (bucket.Candidates.Count >= BucketSize) return false;
        int samePrefix = 0;
        foreach (int answered in bucket.Answered)
        {
            if (answered == prefix && ++samePrefix >= 2) return false;
        }
        foreach (Candidate existing in bucket.Candidates)
        {
            if (existing.Node.Id.Hash == id || (prefix.HasValue && prefix == existing.Prefix && ++samePrefix >= 2)) return false;
        }

        if (!KademliaAdapter.IsTopicCandidate(node) || !KademliaAdapter.TryGetAcceptableDiscoveryEndpoint(record, PeerAddressPermissions.All, null, null, out _)) return false;
        bucket.Candidates.Add(new(node, index, prefix));
        return true;
    }

    private bool FullPrefix(int? prefix, Hash256 id) =>
        prefix is { } p && _prefixes.TryGetValue(p, out HashSet<Hash256>? ids) && ids.Count >= PrefixLimit && !ids.Contains(id);

    private bool Select(Pass pass, out Candidate selected)
    {
        selected = default;
        for (int step = 0; step < 2 * Depth - 1; step++)
        {
            int index = _active + (step % 2 == 0 ? step / 2 : -(step + 1) / 2);
            if ((uint)index >= Depth) continue;
            SearchBucket bucket = pass.Buckets[index];
            int eligible = 0;
            for (int i = bucket.Candidates.Count - 1; i >= 0; i--)
            {
                Candidate candidate = bucket.Candidates[i];
                Hash256 id = candidate.Node.Id.Hash;
                if (FullPrefix(candidate.Prefix, id))
                {
                    bucket.Candidates.RemoveAt(i);
                    continue;
                }

                if (Random.Shared.Next(++eligible) == 0) selected = candidate;
            }
            if (eligible > 0) return pass.Queried.Add(selected.Node.Id.Hash);
            if (step == 0 && bucket.HasSamples) return false;
        }

        if (pass.Spare is not { } spare || pass.UsedSpare || FullPrefix(spare.Prefix, spare.Node.Id.Hash)) return false;
        pass.UsedSpare = true;
        selected = spare;
        return pass.Queried.Add(selected.Node.Id.Hash);
    }

    private int[] Hints(Pass pass)
    {
        Span<int> hints = stackalloc int[3];
        int count = 0;
        for (int i = Math.Max(0, _active - 1); i <= Math.Min(Last, _active + 1); i++)
        {
            if (pass.Buckets[i].Candidates.Count < BucketSize) hints[count++] = 256 - i;
        }
        return hints[..count].ToArray();
    }

    private void Advance(Pass pass, int first)
    {
        SearchBucket active = pass.Buckets[_active];
        bool retry = false;
        if (first == Last && _active == Last && !pass.Usable) _active = 0;
        else if (!pass.Placed && active.Queries > 0 && active.Failures == active.Queries)
        {
            if (_retry) _active = Math.Min(Last, _active + 1);
            else retry = true;
        }
        else if (!pass.Placed && pass.Queries < PassLimit && !active.HasSamples)
        {
            _active = Math.Min(Last, _active + 1);
        }
        _retry = retry;
    }

    // At most 32 visits per pass, at least two seconds between passes, and a 15 minute TTL.
    private void RecordSelection(Candidate candidate, TimeSpan now)
    {
        if (candidate.Prefix is not { } prefix) return;
        if (!_prefixes.TryGetValue(prefix, out HashSet<Hash256>? ids)) _prefixes.Add(prefix, ids = []);
        Hash256 id = candidate.Node.Id.Hash;
        if (ids.Add(id)) _expiry.Enqueue(new(id, prefix, false, now + TopicRegistrar.Lifetime));
    }

    private void Prune(TimeSpan now)
    {
        while (_expiry.TryPeek(out Expiry entry) && entry.Due <= now)
        {
            _expiry.Dequeue();
            if (entry.Prefix is { } prefix)
            {
                HashSet<Hash256> ids = _prefixes[prefix];
                ids.Remove(entry.Id);
                if (ids.Count == 0) _prefixes.Remove(prefix);
            }
            else if (entry.Failed) _failed.Remove(entry.Id);
            else _asked.Remove(entry.Id);
        }
    }

    private readonly record struct Expiry(Hash256 Id, int? Prefix, bool Failed, TimeSpan Due);
    internal readonly record struct Candidate(Node Node, int Index, int? Prefix);

    private sealed class Pass
    {
        internal readonly SearchBucket[] Buckets = new SearchBucket[Depth];
        internal readonly HashSet<Hash256> Queried = [];
        internal Candidate? Spare;
        internal TimeSpan Oldest = TimeSpan.MaxValue;
        internal bool UsedSpare;
        internal int Queries;
        internal bool Placed;
        internal bool Usable;

        internal Pass()
        {
            for (int i = 0; i < Depth; i++) Buckets[i] = new();
        }
    }

    internal sealed class SearchBucket
    {
        private readonly int[] _samples = new int[4];
        private int _count;
        internal bool HasSamples => _count >= 2;
        internal int Queries;
        internal int Failures;
        internal readonly List<Candidate> Candidates = [];
        internal readonly List<int> Answered = [];

        // discv5-theory, Advertisement Yield. Even windows use both middle values independently.
        internal bool Sample(int value, int bucket, ref int active)
        {
            _samples[_count++ % _samples.Length] = value;
            if (!HasSamples) return false;
            Span<int> sorted = stackalloc int[Math.Min(_count, _samples.Length)];
            _samples.AsSpan(0, sorted.Length).CopyTo(sorted);
            sorted.Sort();
            int lower = sorted[(sorted.Length - 1) / 2];
            int upper = sorted[sorted.Length / 2];
            int next = lower >= TopicRegistrar.MaxAdvertisementsPerReply ? Math.Max(0, bucket - 1)
                : upper >= YieldFloor ? bucket
                : Math.Min(Last, bucket + (upper == 0 ? 4 : (int)Math.Ceiling(Math.Log2((double)YieldFloor / upper))));
            if (Math.Abs(bucket - active) <= 1 || (bucket < active ? next <= bucket : next > bucket))
            {
                active = next;
                return true;
            }
            return false;
        }
    }
}
