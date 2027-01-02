// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Network.Enr;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>Admits validated TopDisc advertisements and samples live records for TOPICQUERY.</summary>
/// <remarks>See discv5-theory, Registrar Behaviour. All times are monotonic TimeSpan ticks until wire conversion.</remarks>
internal sealed class TopicRegistrar(TimeProvider timeProvider) : IDisposable
{
    internal const int MaxAdvertisementsPerReply = 16;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private const int Capacity = 1_000;
    private const long TicketWindow = 5 * TimeSpan.TicksPerSecond;
    private const long TicketValidity = TicketWindow + 10 * TimeSpan.TicksPerSecond;
    private const int UsedTicketLimit = 16_384;
    private const int TicketBodyLength = 3 * sizeof(long);
    private const int TicketLength = TicketBodyLength + SHA256.HashSizeInBytes;
    private static readonly Decision Admitted = new([], (long)Lifetime.TotalMilliseconds, false);

    private readonly Lock _lock = new();
    private readonly long _origin = timeProvider.GetTimestamp();
    private readonly Dictionary<Hash256, Service> _services = [];
    private readonly LinkedList<Advertisement> _advertisements = [];
    private readonly Prefix _ipv4 = new(null);
    private readonly Prefix _ipv6 = new(null);
    private readonly byte[] _ticketKey = RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes);
    private readonly HashSet<ValueHash256> _used = [];
    private readonly Queue<(ValueHash256 Id, long Expiry)> _usedExpiries = [];

    internal readonly record struct Decision(byte[] Ticket, long WaitTimeMilliseconds, bool IsEarly);
    private readonly record struct Ticket(ValueHash256 Id, long Initial, long Start);
    private readonly record struct Advertisement(Hash256 Topic, ValueHash256 NodeId, long Expiry, Prefix? First, Prefix? Second);

    private sealed class Service
    {
        internal readonly Dictionary<ValueHash256, NodeRecord> Records = [];
        internal long BoundUntil;
    }

    internal Decision Register(Hash256 topic, in ValueHash256 nodeId, NodeRecord record, ReadOnlySpan<byte> ticket)
    {
        Ticket? previous = Authenticate(topic, nodeId, ticket);
        long now, waited, wait;
        lock (_lock)
        {
            now = timeProvider.GetElapsedTime(_origin).Ticks;
            if (previous is { } early && early.Start > now)
                return new Decision(ticket.ToArray(), Milliseconds(early.Start - now), true);

            waited = previous is { } attempt ? Credit(attempt, now) : 0;
            Expire(now);
            _services.TryGetValue(topic, out Service? service);
            if (service?.Records.ContainsKey(nodeId) == true)
                return Admitted;

            IPAddress? first = record.GetObj<IPAddress>(EnrContentKey.Ip);
            IPAddress? second = record.GetObj<IPAddress>(EnrContentKey.Ip6);
            if (second is not null)
            {
                second = TopicAddress.Normalize(second);
                if (second.Equals(first)) second = null;
            }

            wait = RemainingWait(service, first, second, now, waited);
            if (wait == 0)
            {
                if (service is null)
                    _services.Add(topic, service = new Service());

                service.Records.Add(nodeId, record);
                _advertisements.AddLast(new Advertisement(topic, nodeId, now + Lifetime.Ticks, Insert(first), Insert(second)));
                return Admitted;
            }
        }

        return new Decision(Issue(topic, nodeId, now, waited, wait), Milliseconds(wait), false);
    }

    internal NodeRecord[] Query(Hash256 topic, IPAddress requester)
    {
        lock (_lock)
        {
            Expire(timeProvider.GetElapsedTime(_origin).Ticks);
            if (!_services.TryGetValue(topic, out Service? service))
                return [];

            using ArrayPoolListRef<NodeRecord> result = new(MaxAdvertisementsPerReply);
            int eligible = 0;
            foreach (NodeRecord record in service.Records.Values)
            {
                if (!TopicAddress.CanRelay(record, requester))
                    continue;

                // Reservoir sampling gives every eligible ad the same chance without shuffling the cache.
                if (++eligible <= MaxAdvertisementsPerReply)
                    result.Add(record);
                else
                {
                    int index = Random.Shared.Next(eligible);
                    if (index < MaxAdvertisementsPerReply) result.GetRef(index) = record;
                }
            }
            return result.ToArray();
        }
    }

    internal void Remove(in ValueHash256 nodeId)
    {
        lock (_lock)
        {
            LinkedListNode<Advertisement>? current = _advertisements.First;
            while (current is not null)
            {
                LinkedListNode<Advertisement>? next = current.Next;
                if (current.Value.NodeId == nodeId) Remove(current);
                current = next;
            }
        }
    }

    private void Expire(long now)
    {
        while (_advertisements.First is { } oldest && oldest.Value.Expiry <= now)
            Remove(oldest);
    }

    private void Remove(LinkedListNode<Advertisement> item)
    {
        Advertisement ad = item.Value;
        _advertisements.Remove(item);
        Service service = _services[ad.Topic];
        service.Records.Remove(ad.NodeId);
        if (service.Records.Count == 0)
            _services.Remove(ad.Topic);

        ad.First?.Remove();
        ad.Second?.Remove();
    }

    private long RemainingWait(Service? service, IPAddress? first, IPAddress? second, long now, long waited)
    {
        int count = _advertisements.Count;
        double basis = 0.1 * Lifetime.TotalSeconds / Math.Pow(1 - (double)count / Capacity, 10);
        double topicSeconds = service is null ? 0 : basis * service.Records.Count / (count + 1);
        Score a = Evaluate(first);
        Score b = Evaluate(second);
        double score = Math.Max(a.Value, b.Value);
        double ipSeconds = score == 0 ? 0 : basis * score;
        double required = Math.Max(topicSeconds, SecondsLeft(service?.BoundUntil ?? 0, now))
            + Math.Max(ipSeconds, SecondsLeft(Math.Max(a.BoundUntil, b.BoundUntil), now))
            + basis * 1e-7;
        long remaining = CappedTicks(required) - waited;
        if (remaining <= TimeSpan.TicksPerSecond)
            return count == Capacity && _advertisements.First is { } oldest ? oldest.Value.Expiry - now : 0;

        if (service is not null)
            service.BoundUntil = Math.Max(service.BoundUntil, now + CappedTicks(topicSeconds));

        long until = now + CappedTicks(ipSeconds);
        a.Match?.RaiseBound(until);
        b.Match?.RaiseBound(until);
        return remaining;
    }

    private static double SecondsLeft(long until, long now) => (double)(until - now) / TimeSpan.TicksPerSecond;
    private static long CappedTicks(double seconds) => (long)Math.Ceiling(Math.Min(TimeSpan.TicksPerDay, seconds * TimeSpan.TicksPerSecond));
    private static long Milliseconds(long ticks) => (ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;

    private Prefix Tree(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork ? _ipv4 : _ipv6;
    private Prefix? Insert(IPAddress? ip) => ip is null ? null : Tree(ip).Insert(ip);
    private Score Evaluate(IPAddress? ip) => ip is null || TopicAddress.IsLan(ip) ? default : Tree(ip).Evaluate(ip);

    private readonly record struct Score(double Value, long BoundUntil, Prefix? Match);

    private sealed class Prefix(Prefix? parent)
    {
        private Prefix? _zero, _one;
        private int _count;
        private long _boundUntil;

        internal void RaiseBound(long until) => _boundUntil = Math.Max(_boundUntil, until);

        internal Prefix Insert(IPAddress ip)
        {
            Span<byte> bytes = stackalloc byte[16];
            ip.TryWriteBytes(bytes, out _);
            int levels = BitOperations.Log2((uint)_count);
            _count++;
            Prefix node = this;
            for (int i = 0; i < levels; i++)
            {
                ref Prefix? child = ref node.Child(bytes, i);
                node = child ??= new Prefix(node);
                node._count++;
            }
            return node;
        }

        // The last vertex reached at insertion records exactly which counters to decrement as the tree shrinks.
        internal void Remove()
        {
            if (--_count == 0 && parent is not null)
            {
                if (parent._zero == this) parent._zero = null;
                else parent._one = null;
            }
            parent?.Remove();
        }

        internal Score Evaluate(IPAddress ip)
        {
            Span<byte> bytes = stackalloc byte[16];
            ip.TryWriteBytes(bytes, out _);
            int levels = BitOperations.Log2((uint)_count);
            int points = 0;
            long boundUntil = 0;
            Prefix? match = null;
            Prefix node = this;
            for (int i = 0; node.Child(bytes, i) is { } child; i++)
            {
                node = child;
                boundUntil = Math.Max(boundUntil, node._boundUntil);
                if (i < levels)
                {
                    match = node;
                    if (node._count > (_count >> (i + 1))) points++;
                }
            }

            return new Score(levels == 0 ? 0 : (double)points / levels, boundUntil, match);
        }

        private ref Prefix? Child(scoped ReadOnlySpan<byte> bytes, int bit)
            => ref ((bytes[bit / 8] & (0x80 >> (bit % 8))) == 0 ? ref _zero : ref _one);
    }

    private long Credit(in Ticket ticket, long now)
    {
        long delay = now - ticket.Start;
        if (delay >= TicketValidity)
            return 0;

        while (_usedExpiries.TryPeek(out (ValueHash256 Id, long Expiry) oldest) && oldest.Expiry <= now)
            _used.Remove(_usedExpiries.Dequeue().Id);

        if (!_used.Add(ticket.Id))
            return 0;

        if (_usedExpiries.Count == UsedTicketLimit)
            _used.Remove(_usedExpiries.Dequeue().Id);

        _usedExpiries.Enqueue((ticket.Id, now + TicketValidity));
        return (delay < TicketWindow ? now : ticket.Start) - ticket.Initial;
    }

    private byte[] Issue(Hash256 topic, in ValueHash256 nodeId, long now, long waited, long wait)
    {
        byte[] ticket = new byte[TicketLength];
        BinaryPrimitives.WriteInt64BigEndian(ticket, now - waited);
        BinaryPrimitives.WriteInt64BigEndian(ticket.AsSpan(sizeof(long)), now);
        BinaryPrimitives.WriteInt64BigEndian(ticket.AsSpan(2 * sizeof(long)), wait);
        ComputeMac(topic, nodeId, ticket.AsSpan(0, TicketBodyLength), ticket.AsSpan(TicketBodyLength));
        return ticket;
    }

    private Ticket? Authenticate(Hash256 topic, in ValueHash256 nodeId, ReadOnlySpan<byte> ticket)
    {
        if (ticket.Length != TicketLength)
            return null;

        Span<byte> mac = stackalloc byte[SHA256.HashSizeInBytes];
        ComputeMac(topic, nodeId, ticket[..TicketBodyLength], mac);
        if (!CryptographicOperations.FixedTimeEquals(mac, ticket[TicketBodyLength..]))
            return null;

        long initial = BinaryPrimitives.ReadInt64BigEndian(ticket);
        long issued = BinaryPrimitives.ReadInt64BigEndian(ticket[sizeof(long)..]);
        long wait = BinaryPrimitives.ReadInt64BigEndian(ticket[(2 * sizeof(long))..]);
        return new Ticket(new ValueHash256(mac), initial, issued + wait);
    }

    private void ComputeMac(Hash256 topic, in ValueHash256 nodeId, ReadOnlySpan<byte> body, Span<byte> mac)
    {
        Span<byte> data = stackalloc byte[2 * Hash256.Size + TicketBodyLength];
        topic.Bytes.CopyTo(data);
        nodeId.Bytes.CopyTo(data[Hash256.Size..]);
        body.CopyTo(data[(2 * Hash256.Size)..]);
        HMACSHA256.HashData(_ticketKey, data, mac);
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_ticketKey);
}
