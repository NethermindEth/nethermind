// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Discovery.Discv5.Packets;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

public sealed partial class KademliaAdapter
{
    private static readonly NodeRecordSigner TopicRecordVerifier = new(new Ecdsa());
    private readonly TopicRegistrar? _registrar = discoveryConfig.IsTopicDiscoveryEnabled() ? new(timeProvider) : null;

    private void RemoveAdvertisements(object? sender, Node node) => _registrar?.Remove(node.Id.Hash.ValueHash256);

    /// <inheritdoc/>
    public async Task<TopicQueryResult?> FindTopicNodes(Node receiver, Hash256 topic, ReadOnlyMemory<int> distances, CancellationToken token)
    {
        ValidateTopicRequest(topic, distances.Span);
        if (_registrar is null || !IsTopicCandidate(receiver)) return null;

        using TopicQueryMsg request = new(CreateRequestId(), topic, new Distances(distances.Span));
        TopicResponseHandler response = new(MessageType.TopicNodes, receiver, LocalIp, _currentNodeHash, AllowsNonRoutableTargets, RecordSigner);
        bool completed = await SendRequest(receiver, request, response, TopicResponseHandler.ResponseTimeout, token);
        token.ThrowIfCancellationRequested();
        TopicQueryResult? result = response.GetQuery();
        UpdateTopicLiveness(receiver, result is not null, completed);
        return result;
    }

    /// <inheritdoc/>
    public async Task<TopicRegistrationResult?> RegisterTopic(Node registrar, Hash256 topic, ReadOnlyMemory<int> distances, ReadOnlyMemory<byte> ticket, CancellationToken token)
    {
        ValidateTopicRequest(topic, distances.Span);
        if (_registrar is null || !IsTopicCandidate(registrar)) return null;

        ArgumentOutOfRangeException.ThrowIfGreaterThan(ticket.Length, PacketCodec.MaxPacketSize, nameof(ticket));
        NodeRecord record = await nodeRecordProvider.GetCurrentAsync(token);
        using RegTopicMsg request = new(CreateRequestId(), topic, record, ticket.ToArray(), new Distances(distances.Span));
        TopicResponseHandler response = new(MessageType.RegConfirmation, registrar, LocalIp, _currentNodeHash, AllowsNonRoutableTargets, RecordSigner);
        bool completed = await SendRequest(registrar, request, response, TopicResponseHandler.ResponseTimeout, token);
        token.ThrowIfCancellationRequested();
        TopicRegistrationResult? result = response.GetRegistration();
        UpdateTopicLiveness(registrar, result is not null, completed);
        return result;
    }

    private void UpdateTopicLiveness(Node registrar, bool answered, bool completed)
    {
        if (answered)
        {
            registrar.ValidatedProtocol = true;
            RecordProof(registrar, refreshRoutingEntry: true);
        }
        else if (!completed) healthTracker.Value.OnRequestFailed(registrar);
    }

    private static void ValidateTopicRequest(Hash256 topic, ReadOnlySpan<int> distances)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(distances.Length, 256, nameof(distances));
        foreach (int distance in distances)
        {
            if (distance is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(distances));
        }
    }

    internal static bool IsTopicCandidate(Node node) =>
        node.Enr is { Signature: not null } record && record.EnrSequence >= node.HighestObservedEnrSequence &&
        TopicDiscoveryEntry.IsSupported(record) &&
        (node.IsVerifiedEnr(record) || (TopicRecordVerifier.Verify(record) && HasExpectedNodeId(record, node.Id.Hash)));

    private async Task HandleRegistration(Node remote, RegTopicMsg request, TopicRegistrar registrar, CancellationToken token)
    {
        IPAddress source = remote.DiscoveryAddress.Address;
        NodeRecord record = request.Record;
        if (!TopicAddress.MatchesSource(record, source) || !TopicRecordVerifier.Verify(record) || !HasExpectedNodeId(record, remote.Id.Hash))
        {
            using RegConfirmationMsg rejection = new(request.RequestId, 1, ReadOnlyMemory<byte>.Empty, 0);
            await SendResponse(remote, rejection, token);
            return;
        }

        TopicRegistrar.Decision decision = registrar.Register(request.Topic, remote.Id.Hash.ValueHash256, record, request.Ticket);
        NodeRecord[] auxiliary = decision.IsEarly ? [] : GetAuxiliaryRecords(request.Topic, request.Distances, remote);
        int total = 1 + PacketCount(auxiliary);
        using RegConfirmationMsg confirmation = new(request.RequestId, total, decision.Ticket, decision.WaitTimeMilliseconds);
        await SendResponse(remote, confirmation, token);
        await SendNodes(remote, request.RequestId, auxiliary, total, token);
    }

    private async Task HandleTopicQuery(Node remote, TopicQueryMsg request, TopicRegistrar registrar, CancellationToken token)
    {
        NodeRecord[] records = registrar.Query(request.Topic, remote.DiscoveryAddress.Address);
        NodeRecord[] auxiliary = GetAuxiliaryRecords(request.Topic, request.Distances, remote);
        int total = PacketCount(records) + PacketCount(auxiliary);
        if (total == 0)
        {
            using TopicNodesMsg empty = new(request.RequestId, 1, []);
            await SendResponse(remote, empty, token);
            return;
        }

        for (int i = 0; i < records.Length; i += MaxEnrsPerNodesMessage)
        {
            ArraySegment<NodeRecord> chunk = new(records, i, Math.Min(MaxEnrsPerNodesMessage, records.Length - i));
            using TopicNodesMsg response = new(request.RequestId, total, chunk);
            await SendResponse(remote, response, token);
        }
        await SendNodes(remote, request.RequestId, auxiliary, total, token);
    }

    internal NodeRecord[] GetAuxiliaryRecords(Hash256 topic, Distances distances, Node requester)
    {
        if (distances.Count == 0) return [];
        const int limit = TopicResponseHandler.AuxiliaryLimit;
        Span<int> hints = stackalloc int[limit];
        int count = 0;
        for (int i = 0; i < Math.Min(distances.Count, limit); i++)
        {
            int hint = distances[i];
            if (hint is >= 1 and <= 256 && !hints[..count].Contains(hint)) hints[count++] = hint;
        }
        if (count == 0) return [];

        PeerAddressPermissions relays = AllowsNonRoutableTargets & PeerAddressPolicy.GetPermissions(requester.DiscoveryAddress.Address);
        Span<int> seen = stackalloc int[limit];
        seen.Clear();
        NodeRecord[] selected = new NodeRecord[count];
        foreach (Node node in kademlia.Value.IterateNodes())
        {
            if (node.Id.Equals(requester.Id) || node.Id.Hash == _currentNodeHash ||
                node.Enr is not { } record || !TopicDiscoveryEntry.IsSupported(record)) continue;
            int slot = hints[..count].IndexOf(_distance.CalculateLogDistance(topic.ValueHash256, node.Id.Hash.ValueHash256));
            if (slot < 0 || !TopicAddress.CanRelay(record, requester.DiscoveryAddress.Address) ||
                !IsTopicCandidate(node) || !TryGetAcceptableDiscoveryEndpoint(record, relays, null, null, out _)) continue;

            // Reservoir sampling gives every eligible node at this distance the same chance.
            if (Random.Shared.Next(++seen[slot]) == 0) selected[slot] = record;
        }

        int used = 0;
        for (int i = 0; i < count; i++)
        {
            if (seen[i] != 0) selected[used++] = selected[i];
        }
        if (used != count) Array.Resize(ref selected, used);
        return selected;
    }
}
