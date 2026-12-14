// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>Mixes each pass in registrar order and suppresses repeat delivery across passes.</summary>
internal sealed class TopicResults(TimeProvider clock)
{
    private const int Capacity = 4096;
    private const int MixRegistrars = 10;
    private static readonly TimeSpan MixWait = TimeSpan.FromSeconds(5);
    private readonly long _origin = clock.GetTimestamp();
    private readonly Dictionary<Hash256, LinkedListNode<Delivery>> _delivered = [];
    private readonly LinkedList<Delivery> _expiry = [];
    private readonly HashSet<Hash256> _pass = [];
    private readonly Dictionary<Hash256, Node> _pending = [];
    private readonly List<(Queue<Hash256> Nodes, TimeSpan Since)> _queues = [];
    private int _contributors;
    private bool _mixing;

    internal void Enqueue(Node[] nodes)
    {
        TimeSpan now = clock.GetElapsedTime(_origin);
        Prune(now);
        Queue<Hash256>? queue = null;
        foreach (Node node in nodes)
        {
            Hash256 id = node.Id.Hash;
            if (node.Enr is not { } record || _pass.Contains(id) ||
                (_delivered.TryGetValue(id, out LinkedListNode<Delivery>? prior) &&
                 (prior.Value.Repeated || prior.Value.Sequence >= record.EnrSequence))) continue;
            if (!_pending.TryGetValue(id, out Node? previous) || previous.Enr?.EnrSequence < record.EnrSequence)
                _pending[id] = node;
            (queue ??= new()).Enqueue(id);
        }

        if (queue is not null)
        {
            _queues.Add((queue, now));
            _contributors++;
        }
    }

    internal IEnumerable<Node> Release(bool flush)
    {
        if (_pending.Count == 0) yield break;
        TimeSpan now = clock.GetElapsedTime(_origin);
        _mixing |= flush || _contributors >= MixRegistrars || now - _queues[0].Since >= MixWait;
        if (!_mixing) yield break;

        while (_pending.Count != 0)
        {
            _queues.RemoveAll(static q => q.Nodes.Count == 0);
            if (!flush && _queues.Count == 1 && now - _queues[0].Since < MixWait) yield break;
            foreach ((Queue<Hash256> queue, _) in _queues)
            {
                Hash256 id = queue.Dequeue();
                if (!_pending.Remove(id, out Node? node)) continue;
                _pass.Add(id);
                Prune(now);
                if (_delivered.Remove(id, out LinkedListNode<Delivery>? prior)) _expiry.Remove(prior);
                else if (_delivered.Count == Capacity) EvictOldest();
                _delivered[id] = _expiry.AddLast(new Delivery(id, node.HighestObservedEnrSequence, prior is not null, now + TopicRegistrar.Lifetime));
                yield return node;
                now = clock.GetElapsedTime(_origin);
            }
        }
    }

    internal void EndPass()
    {
        _pass.Clear();
        _queues.Clear();
        _contributors = 0;
        _mixing = false;
    }

    private void Prune(TimeSpan now)
    {
        while (_expiry.First is { } oldest && oldest.Value.Expiry <= now) EvictOldest();
    }

    private void EvictOldest()
    {
        if (_expiry.First is not { } oldest) return;
        _delivered.Remove(oldest.Value.Id);
        _expiry.RemoveFirst();
    }

    private readonly record struct Delivery(Hash256 Id, ulong Sequence, bool Repeated, TimeSpan Expiry);
}
