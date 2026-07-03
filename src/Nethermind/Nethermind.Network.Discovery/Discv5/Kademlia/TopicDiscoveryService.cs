// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

internal sealed class TopicDiscoveryService(
    IKademlia<PublicKey, Node> kademlia,
    IKademliaAdapter kademliaAdapter,
    IDiscoveryConfig discoveryConfig,
    KademliaConfig<Node> kademliaConfig,
    IKademliaDistance<Hash256> distance,
    IDiscv5RecordFilter recordFilter,
    ILogManager logManager)
    : ITopicDiscoveryService
{
    private const int RegistrationTargetPerBucket = 5;
    private const int LookupRegistrarsPerBucket = 5;
    private const int DefaultLookupTarget = 30;
    private const int MaxTopicDistance = Hash256.Size * 8;
    private static readonly TimeSpan FailedRegistrationBackoff = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RegistrationRenewalMargin = TimeSpan.FromMinutes(1);

    private readonly ILogger _logger = logManager.GetClassLogger<TopicDiscoveryService>();
    private readonly Hash256 _currentNodeHash = kademliaConfig.CurrentNodeId.IdHash;
    private readonly bool _allowNonRoutableNodes = kademliaConfig.CurrentNodeId.Address.Address.IsLoopbackOrPrivateOrLinkLocal;
    private readonly int _serviceTableBucketCapacity = Math.Max(1, kademliaConfig.KSize);
    private readonly Dictionary<Hash256, Dictionary<ValueHash256, TopicRegistrationState>> _registrations = [];
    private readonly Lock _registrationsLock = new();

    public async Task<TopicDiscoveryAdvertisementResult> AdvertiseAsync(Hash256 topic, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(topic);

        if (!discoveryConfig.IsTopicDiscoveryEnabled())
        {
            return new TopicDiscoveryAdvertisementResult(0, 0, 0);
        }

        TopicServiceTable serviceTable = BuildServiceTable(topic);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TopicRegistrationAttempt[] attempts = CreateRegistrationAttempts(topic, serviceTable, now);
        int attemptedRegistrations = 0;

        for (int i = 0; i < attempts.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            TopicRegistrationAttempt attempt = attempts[i];
            TopicRegistrationResult? result = await kademliaAdapter.RegisterTopic(attempt.Registrar, topic, attempt.OpenDistances, attempt.Ticket, token);
            attemptedRegistrations++;
            UpdateRegistration(topic, attempt, result, DateTimeOffset.UtcNow);
        }

        return GetAdvertisementResult(topic, DateTimeOffset.UtcNow, attemptedRegistrations);
    }

    public async Task<Node[]> DiscoverAsync(Hash256 topic, int targetAdvertiserCount, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(topic);
        if (targetAdvertiserCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetAdvertiserCount), targetAdvertiserCount, "Target advertiser count must be positive.");
        }

        if (!discoveryConfig.IsTopicDiscoveryEnabled())
        {
            return [];
        }

        int advertiserTarget = Math.Min(targetAdvertiserCount, DefaultLookupTarget);
        HashSet<ValueHash256> queriedRegistrars = [];
        HashSet<ValueHash256> seenAdvertisers = [];
        List<Node> advertisers = new(advertiserTarget);

        while (advertisers.Count < advertiserTarget)
        {
            TopicServiceTable serviceTable = BuildServiceTable(topic);
            int[] openDistances = serviceTable.GetOpenDistances(_serviceTableBucketCapacity);
            bool queriedAny = false;

            for (int distanceIndex = MaxTopicDistance; distanceIndex > 0 && advertisers.Count < advertiserTarget; distanceIndex--)
            {
                List<Node>? bucket = serviceTable.GetBucket(distanceIndex);
                if (bucket is null)
                {
                    continue;
                }

                int bucketQueries = 0;
                for (int i = 0; i < bucket.Count && bucketQueries < LookupRegistrarsPerBucket && advertisers.Count < advertiserTarget; i++)
                {
                    Node registrar = bucket[i];
                    if (!queriedRegistrars.Add(registrar.Id.Hash.ValueHash256))
                    {
                        continue;
                    }

                    queriedAny = true;
                    bucketQueries++;
                    Node[]? discoveredAdvertisers = await kademliaAdapter.FindTopicNodes(registrar, topic, openDistances, token);
                    if (discoveredAdvertisers is null)
                    {
                        continue;
                    }

                    AddDistinctAdvertisers(discoveredAdvertisers, seenAdvertisers, advertisers, advertiserTarget);
                }
            }

            if (!queriedAny)
            {
                break;
            }
        }

        return advertisers.Count == 0 ? [] : advertisers.ToArray();
    }

    private TopicRegistrationAttempt[] CreateRegistrationAttempts(Hash256 topic, TopicServiceTable serviceTable, DateTimeOffset now)
    {
        List<TopicRegistrationAttempt> attempts = [];
        int[] openDistances = serviceTable.GetOpenDistances(_serviceTableBucketCapacity);

        lock (_registrationsLock)
        {
            Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations = GetTopicRegistrations(topic);
            PruneExpiredRegistrations(topicRegistrations, now);
            PruneUnavailableRegistrations(topicRegistrations, serviceTable);
            AddDueRegistrationAttempts(topicRegistrations, serviceTable, openDistances, now, attempts);
            AddNewRegistrationAttempts(topicRegistrations, serviceTable, openDistances, now, attempts);
        }

        return attempts.Count == 0 ? [] : attempts.ToArray();
    }

    private void AddDueRegistrationAttempts(
        Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations,
        TopicServiceTable serviceTable,
        int[] openDistances,
        DateTimeOffset now,
        List<TopicRegistrationAttempt> attempts)
    {
        foreach ((ValueHash256 registrarId, TopicRegistrationState registration) in topicRegistrations)
        {
            if (registration.NextAttempt > now || !serviceTable.TryGetNode(registrarId, out Node? registrar))
            {
                continue;
            }

            attempts.Add(new TopicRegistrationAttempt(registrar, registration.Bucket, registration.Ticket, openDistances));
            registration.NextAttempt = now + FailedRegistrationBackoff;
        }
    }

    private void AddNewRegistrationAttempts(
        Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations,
        TopicServiceTable serviceTable,
        int[] openDistances,
        DateTimeOffset now,
        List<TopicRegistrationAttempt> attempts)
    {
        for (int distanceIndex = MaxTopicDistance; distanceIndex > 0; distanceIndex--)
        {
            int placements = CountRegistrationsInBucket(topicRegistrations, distanceIndex, now);
            if (placements >= RegistrationTargetPerBucket)
            {
                continue;
            }

            List<Node>? bucket = serviceTable.GetBucket(distanceIndex);
            if (bucket is null)
            {
                continue;
            }

            for (int i = 0; i < bucket.Count && placements < RegistrationTargetPerBucket; i++)
            {
                Node registrar = bucket[i];
                ValueHash256 registrarId = registrar.Id.Hash.ValueHash256;
                if (topicRegistrations.ContainsKey(registrarId))
                {
                    continue;
                }

                TopicRegistrationState registration = new(distanceIndex, [], isAdmitted: false, now + FailedRegistrationBackoff, null);
                topicRegistrations.Add(registrarId, registration);
                attempts.Add(new TopicRegistrationAttempt(registrar, distanceIndex, [], openDistances));
                placements++;
            }
        }
    }

    private void UpdateRegistration(Hash256 topic, TopicRegistrationAttempt attempt, TopicRegistrationResult? result, DateTimeOffset now)
    {
        lock (_registrationsLock)
        {
            Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations = GetTopicRegistrations(topic);
            ValueHash256 registrarId = attempt.Registrar.Id.Hash.ValueHash256;
            if (result is null)
            {
                topicRegistrations.Remove(registrarId);
                return;
            }

            if (result.IsAdmitted)
            {
                TimeSpan lifetime = result.WaitTime > TimeSpan.Zero ? result.WaitTime : FailedRegistrationBackoff;
                DateTimeOffset expiresAt = now + lifetime;
                topicRegistrations[registrarId] = new TopicRegistrationState(
                    attempt.Bucket,
                    [],
                    isAdmitted: true,
                    GetRenewalTime(now, lifetime),
                    expiresAt);
                return;
            }

            TimeSpan retryDelay = result.WaitTime > TimeSpan.Zero ? result.WaitTime : FailedRegistrationBackoff;
            topicRegistrations[registrarId] = new TopicRegistrationState(
                attempt.Bucket,
                result.Ticket,
                isAdmitted: false,
                now + retryDelay,
                null);
        }
    }

    private TopicDiscoveryAdvertisementResult GetAdvertisementResult(Hash256 topic, DateTimeOffset now, int attemptedRegistrations)
    {
        lock (_registrationsLock)
        {
            if (!_registrations.TryGetValue(topic, out Dictionary<ValueHash256, TopicRegistrationState>? topicRegistrations))
            {
                return new TopicDiscoveryAdvertisementResult(0, 0, attemptedRegistrations);
            }

            PruneExpiredRegistrations(topicRegistrations, now);
            int activeRegistrations = 0;
            int pendingRegistrations = 0;
            foreach (TopicRegistrationState registration in topicRegistrations.Values)
            {
                if (registration.IsAdmitted)
                {
                    activeRegistrations++;
                }
                else
                {
                    pendingRegistrations++;
                }
            }

            return new TopicDiscoveryAdvertisementResult(activeRegistrations, pendingRegistrations, attemptedRegistrations);
        }
    }

    private Dictionary<ValueHash256, TopicRegistrationState> GetTopicRegistrations(Hash256 topic)
    {
        if (!_registrations.TryGetValue(topic, out Dictionary<ValueHash256, TopicRegistrationState>? topicRegistrations))
        {
            topicRegistrations = [];
            _registrations.Add(topic, topicRegistrations);
        }

        return topicRegistrations;
    }

    private static void PruneExpiredRegistrations(Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations, DateTimeOffset now)
    {
        List<ValueHash256> expiredRegistrations = [];
        foreach ((ValueHash256 registrarId, TopicRegistrationState registration) in topicRegistrations)
        {
            if (registration.ExpiresAt is not null && registration.ExpiresAt <= now)
            {
                expiredRegistrations.Add(registrarId);
            }
        }

        for (int i = 0; i < expiredRegistrations.Count; i++)
        {
            topicRegistrations.Remove(expiredRegistrations[i]);
        }
    }

    private static void PruneUnavailableRegistrations(Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations, TopicServiceTable serviceTable)
    {
        List<ValueHash256> unavailableRegistrations = [];
        foreach (ValueHash256 registrarId in topicRegistrations.Keys)
        {
            if (!serviceTable.TryGetNode(registrarId, out _))
            {
                unavailableRegistrations.Add(registrarId);
            }
        }

        for (int i = 0; i < unavailableRegistrations.Count; i++)
        {
            topicRegistrations.Remove(unavailableRegistrations[i]);
        }
    }

    private static int CountRegistrationsInBucket(Dictionary<ValueHash256, TopicRegistrationState> topicRegistrations, int bucket, DateTimeOffset now)
    {
        int count = 0;
        foreach (TopicRegistrationState registration in topicRegistrations.Values)
        {
            if (registration.Bucket == bucket && (registration.ExpiresAt is null || registration.ExpiresAt > now))
            {
                count++;
            }
        }

        return count;
    }

    private static DateTimeOffset GetRenewalTime(DateTimeOffset now, TimeSpan lifetime)
    {
        TimeSpan renewalDelay = lifetime > RegistrationRenewalMargin
            ? lifetime - RegistrationRenewalMargin
            : TimeSpan.FromTicks(Math.Max(1, lifetime.Ticks / 2));
        return now + renewalDelay;
    }

    private void AddDistinctAdvertisers(Node[] discoveredAdvertisers, HashSet<ValueHash256> seenAdvertisers, List<Node> advertisers, int advertiserTarget)
    {
        for (int i = 0; i < discoveredAdvertisers.Length && advertisers.Count < advertiserTarget; i++)
        {
            Node advertiser = discoveredAdvertisers[i];
            if (string.IsNullOrEmpty(advertiser.Enr) || !seenAdvertisers.Add(advertiser.Id.Hash.ValueHash256))
            {
                continue;
            }

            advertisers.Add(advertiser);
        }
    }

    private TopicServiceTable BuildServiceTable(Hash256 topic)
    {
        TopicServiceTable table = new(distance);
        HashSet<ValueHash256> seen = [];

        foreach (Node node in kademlia.IterateNodes())
        {
            TryAddServiceTableNode(topic, node, seen, table);
        }

        Node[] auxiliaryNodes = kademliaAdapter.GetTopicServiceNodes(topic);
        for (int i = 0; i < auxiliaryNodes.Length; i++)
        {
            TryAddServiceTableNode(topic, auxiliaryNodes[i], seen, table);
        }

        return table;
    }

    private bool TryAddServiceTableNode(Hash256 topic, Node node, HashSet<ValueHash256> seen, TopicServiceTable table)
    {
        if (node.IdHash.Equals(_currentNodeHash) ||
            string.IsNullOrEmpty(node.Enr))
        {
            return false;
        }

        try
        {
            NodeRecord record = NodeRecord.FromEnrString(node.Enr);
            if (!KademliaAdapter.HasSupportedTopicDiscovery(record) ||
                recordFilter.Excludes(record) ||
                !Node.TryFromDiscoveryEnr(record, out Node? topicNode) ||
                !topicNode.IdHash.Equals(node.IdHash) ||
                !DiscoveryV5App.IsDiscoveryAddressAcceptable(topicNode.Address.Address, _allowNonRoutableNodes) ||
                !seen.Add(topicNode.Id.Hash.ValueHash256))
            {
                return false;
            }

            topicNode.Enr = record.EnrString;
            table.Add(topic, topicNode);
            return true;
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Unable to parse discv5 topic service ENR for {node}: {e}");
            return false;
        }
    }

    private sealed class TopicServiceTable(IKademliaDistance<Hash256> distance)
    {
        private readonly List<Node>?[] _buckets = new List<Node>?[MaxTopicDistance + 1];
        private readonly Dictionary<ValueHash256, Node> _nodes = [];

        public void Add(Hash256 topic, Node node)
        {
            int bucket = GetBucket(topic, node.Id.Hash);
            _nodes[node.Id.Hash.ValueHash256] = node;
            (_buckets[bucket] ??= []).Add(node);
        }

        public List<Node>? GetBucket(int bucket) => _buckets[bucket];

        public bool TryGetNode(ValueHash256 nodeId, [NotNullWhen(true)] out Node? node) => _nodes.TryGetValue(nodeId, out node);

        public int[] GetOpenDistances(int bucketCapacity)
        {
            List<int> openDistances = [];
            for (int i = 1; i <= MaxTopicDistance; i++)
            {
                List<Node>? bucket = _buckets[i];
                if (bucket is null || bucket.Count < bucketCapacity)
                {
                    openDistances.Add(i);
                }
            }

            return openDistances.ToArray();
        }

        private int GetBucket(Hash256 topic, Hash256 nodeId)
        {
            int bucket = distance.CalculateLogDistance(topic, nodeId);
            if (bucket <= 0)
            {
                return 1;
            }

            return bucket > MaxTopicDistance ? MaxTopicDistance : bucket;
        }
    }

    private sealed class TopicRegistrationState(
        int bucket,
        byte[] ticket,
        bool isAdmitted,
        DateTimeOffset nextAttempt,
        DateTimeOffset? expiresAt)
    {
        public int Bucket { get; } = bucket;
        public byte[] Ticket { get; } = ticket;
        public bool IsAdmitted { get; } = isAdmitted;
        public DateTimeOffset NextAttempt { get; set; } = nextAttempt;
        public DateTimeOffset? ExpiresAt { get; } = expiresAt;
    }

    private readonly record struct TopicRegistrationAttempt(Node Registrar, int Bucket, byte[] Ticket, int[] OpenDistances);
}
