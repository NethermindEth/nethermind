// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Core.Crypto;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;

/// <summary>Collects the two message types of one TopDisc reply, in arrival order.</summary>
internal sealed class TopicResponseHandler(
    MessageType messageType, Node receiver, IPAddress localIp, ValueHash256 self,
    PeerAddressPermissions allowNonRoutable, INodeRecordSigner recordSigner) : IResponseHandler
{
    internal const int AuxiliaryLimit = 8;
    private const int RegistrationPacketLimit = 8;
    private const int QueryPacketLimit = TopicRegistrar.MaxAdvertisementsPerReply + AuxiliaryLimit;
    internal static readonly TimeSpan ResponseTimeout = TimeSpan.FromMilliseconds(700);

    private readonly PeerAddressPermissions _allowedRelays =
        allowNonRoutable & PeerAddressPolicy.GetPermissions(receiver.DiscoveryAddress.Address);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private readonly List<Node> _advertisers = [];
    private readonly List<Node> _auxiliary = [];
    private readonly HashSet<Hash256> _seenAdvertisers = [];
    private readonly HashSet<Hash256> _seenAuxiliary = [];
    private TopicRegistrationResult? _confirmation;
    private CancellationTokenSource? _timeout;
    private int _total;
    private int _received;
    private int _packets;
    private bool _finished;

    public Task Task => _completion.Task;

    public void Fail(Exception exception) => _completion.TrySetException(exception);

    internal bool Answered => messageType == MessageType.RegConfirmation
        ? _confirmation is not null
        : IsComplete || _seenAdvertisers.Count > 0 || _seenAuxiliary.Count > 0;

    private bool IsComplete => _received > 0 && _received >= _total;

    public void Start(CancellationTokenSource timeout)
    {
        lock (_lock) _timeout = timeout;
    }

    internal void OnChallenge()
    {
        lock (_lock)
        {
            if (!_finished) _timeout?.CancelAfter(ResponseTimeout);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _finished = true;
            _timeout = null;
        }
    }

    public bool Handle(Discv5Message message)
    {
        lock (_lock)
        {
            if (_finished) return false;
            int? total = null;
            switch (message)
            {
                case RegConfirmationMsg confirmation when messageType == MessageType.RegConfirmation:
                    total = confirmation.Total;
                    _confirmation ??= ReadConfirmation(confirmation);
                    break;
                case TopicNodesMsg nodes when messageType == MessageType.TopicNodes:
                    total = nodes.Total;
                    AddRecords(nodes.Records, _seenAdvertisers, _advertisers, TopicRegistrar.MaxAdvertisementsPerReply, preferTcp: true);
                    break;
                case NodesMsg nodes:
                    total = nodes.Total;
                    AddRecords(nodes.Records, _seenAuxiliary, _auxiliary, AuxiliaryLimit, preferTcp: false);
                    break;
                case PongMsg or TalkRespMsg or RegConfirmationMsg or TopicNodesMsg:
                    break;
                default:
                    return false;
            }

            // Only the first total applies, even when auxiliary NODES arrive first.
            if (total is { } announced && _received++ == 0) _total = announced;
            bool registration = messageType == MessageType.RegConfirmation;
            if (++_packets >= (registration ? RegistrationPacketLimit : QueryPacketLimit) ||
                (IsComplete && (!registration || _confirmation is not null)))
            {
                _finished = true;
                _completion.TrySetResult();
            }
            else
            {
                _timeout?.CancelAfter(ResponseTimeout);
            }
            return true;
        }
    }

    internal TopicRegistrationResult? GetRegistration() => _confirmation is { } result && _auxiliary.Count != 0
        ? result with { AuxiliaryNodes = _auxiliary.ToArray() }
        : _confirmation;

    internal TopicQueryResult? GetQuery()
    {
        if (!Answered) return null;
        return new(_advertisers.ToArray(), _auxiliary.ToArray(), _seenAdvertisers.Count, IsComplete);
    }

    private static TopicRegistrationResult ReadConfirmation(RegConfirmationMsg message)
    {
        long milliseconds = message.WaitTimeMilliseconds;
        bool admitted = message.Ticket.IsEmpty && milliseconds > 0;
        TimeSpan wait = milliseconds > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond
            ? TimeSpan.MaxValue
            : TimeSpan.FromMilliseconds(milliseconds);
        return new(admitted, message.Ticket.ToArray(), wait, []);
    }

    private void AddRecords(IReadOnlyList<NodeRecord> records, HashSet<Hash256> seen, List<Node> result, int limit, bool preferTcp)
    {
        IPAddress peer = receiver.DiscoveryAddress.Address;
        for (int i = 0; i < records.Count && seen.Count < limit; i++)
        {
            NodeRecord record = records[i];
            if (record.Signature is null || !TopicAddress.CanRelay(record, peer) || !recordSigner.Verify(record) ||
                !KademliaAdapter.TryGetAcceptableNode(record, _allowedRelays, localIp, out Node? node, preferTcp) ||
                !TopicAddress.CanRelay(node.DiscoveryAddress.Address, peer) ||
                !seen.Add(node.Id.Hash) || node.Id.Hash == self || !TopicDiscoveryEntry.IsSupported(record))
            {
                continue;
            }

            node.SetVerifiedEnr(record);
            result.Add(node);
        }
    }
}
