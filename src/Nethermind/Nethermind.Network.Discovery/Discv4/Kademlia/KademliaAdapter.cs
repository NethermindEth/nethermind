// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Network.Enr;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using NonBlocking;
using TaskExtensions = Nethermind.Core.Extensions.TaskExtensions;

namespace Nethermind.Network.Discovery.Discv4.Kademlia;

public class KademliaAdapter(
    Lazy<IKademlia<PublicKey, Node>> kademlia, // Cyclic dependency
    IRoutingTable<Node, ValueHash256> routingTable,
    Lazy<INodeHealthTracker<Node>> nodeHealthTracker,
    IDiscoveryConfig discoveryConfig,
    KademliaConfig<Node> kademliaConfig,
    INodeRecordProvider nodeRecordProvider,
    IIPResolver ipResolver,
    INodeStatsManager nodeStatsManager,
    ITimestamper timestamper,
    IProcessExitSource processExitSource,
    IEcdsa ecdsa,
    ILogManager logManager,
    NetworkListenerState listenerState
) : KademliaAdapterBase("discv4", logManager.GetClassLogger<KademliaAdapter>(), listenerState), IKademliaAdapter
{
    private const int MaxNodesPerNeighborsMsg = 12;
    private const int PeerCandidateChannelCapacity = 64;

    private readonly TimeSpan _requestEnrTimeout = TimeSpan.FromMilliseconds(discoveryConfig.EnrTimeout);
    private readonly TimeSpan _findNeighbourTimeout = TimeSpan.FromMilliseconds(discoveryConfig.SendNodeTimeout);
    private readonly TimeSpan _pingTimeout = TimeSpan.FromMilliseconds(discoveryConfig.PingTimeout);
    private readonly TimeSpan _expirationTime = TimeSpan.FromMilliseconds(discoveryConfig.MessageExpiryTime);
    private readonly TimeSpan _waitAfterPongDelay = TimeSpan.FromMilliseconds(discoveryConfig.BondWaitTime);

    private readonly RateLimiter _outboundRateLimiter = new(Math.Max(1, discoveryConfig.MaxOutgoingMessagePerSecond / 2));
    private readonly RateLimiter _responseRateLimiter = new(Math.Max(1, discoveryConfig.MaxOutgoingMessagePerSecond / 2));
    private readonly NodeRecordSigner _nodeRecordSigner = new(ecdsa);
    private readonly RecentNodeFilter<Hash256> _recentPeerCandidates = new(
        RecentNodeFilter.GetLimit(kademliaConfig.KSize, ValueHash256KademliaDistance.Instance.MaxDistance, PeerCandidateChannelCapacity));
    private readonly Channel<Node> _peerCandidates = Channel.CreateBounded<Node>(new BoundedChannelOptions(PeerCandidateChannelCapacity)
    {
        SingleReader = true,
        SingleWriter = false
    });
    private readonly ConcurrentDictionary<(ValueHash256, MsgType), IMessageHandler[]> _incomingMessageHandlers = new();
    private readonly LruCache<ValueHash256, NodeSession> _sessions = new(discoveryConfig.MaxNodeLifecycleManagersCount, "node_sessions");
    private readonly IIPResolver _ipResolver = ipResolver;

    public IMsgSender? MsgSender { get; set; }

    /// <inheritdoc/>
    public IAsyncEnumerable<Node> ReadPeerCandidates(CancellationToken token)
        => _peerCandidates.Reader.ReadAllAsync(token);

    public NodeSession GetSession(Node node) => _sessions.SetOrGet(
        node.IdHash.ValueHash256,
        (node, nodeStatsManager, timestamper),
        static (_, state) => new NodeSession(state.nodeStatsManager.GetOrAdd(state.node), state.timestamper));

    private enum BondResult { Bonded, Failed, NotSent }

    /// <summary><see cref="NotSent"/>: the message did not leave the outbound queue. <see cref="Failed"/>: the sender could not serialize or send it.</summary>
    private enum SendResult { Sent, NotSent, Failed }

    private async Task<BondResult> EnsureOutgoingMessageBondedPeer(Node node, NodeSession nodeSession, CancellationToken token)
    {
        if (token.IsCancellationRequested) return BondResult.Failed;
        IPEndPoint endpoint = node.DiscoveryAddress;
        if (nodeSession.NotTooManyFailure && nodeSession.HasReceivedPingFrom(endpoint)) return BondResult.Bonded;

        if (Logger.IsTrace) TraceEnsureSession(node);
        DiscoveryResponse<PongMsg> bond = await TryBond(node, nodeSession, token);
        if (!bond.HasResponse) return bond.NotSent ? BondResult.NotSent : BondResult.Failed;
        // Allow the remote peer's reciprocal ping/pong before sending an authenticated request.
        if (!await TaskExtensions.DelaySafe(_waitAfterPongDelay, token)) return BondResult.Failed;

        // The ENR refresh can need another bond and an ENR request, so it must not delay the request that needed this bond.
        _ = RefreshRecordAndPublishNode(node, nodeSession, bond.Value.EnrSequence, bond.AdmissionVerdict);

        if (Logger.IsTrace) TracePongSent(node);
        return BondResult.Bonded;
    }

    private async Task RefreshRecordAndPublishNode(Node node, NodeSession session, ulong? advertisedSequence, BucketAddResult? admissionVerdict)
    {
        CancellationToken token = processExitSource.Token;
        try
        {
            await RefreshRemoteRecordIfNewer(node, advertisedSequence, token);
            if (token.IsCancellationRequested) return;
            // A missing verdict fail-closes on purpose: recording liveness again after this wait
            // would clear a refresh generation armed in between. Consume the verdict carried by the
            // matched response, not the session-wide field a later bond may have overwritten.
            if (ShouldPublishCandidate(admissionVerdict))
            {
                PublishNode(node, session, signedPing: null, advertisedSequence);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (Logger.IsDebug) Logger.Debug($"Error while refreshing the ENR of {node:hide}: {e}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceEnsureSession(Node node) => Logger.Trace($"Ensure session for node {node:hide}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TracePongSent(Node node) => Logger.Trace($"Node {node:hide} pong sent.");

    private async Task<DiscoveryResponse<T>> RunAuthenticatedRequest<T, TState>(Node node, NodeSession session, TState state, Func<TState, CancellationToken, Task<DiscoveryResponse<T>>> callRequest, CancellationToken token)
    {
        // A request that was not sent says nothing about the peer, so it does not count as a failure.
        switch (await EnsureOutgoingMessageBondedPeer(node, session, token))
        {
            case BondResult.NotSent:
                return DiscoveryResponse<T>.Unsent;
            case BondResult.Failed:
                if (!token.IsCancellationRequested) session.OnAuthenticatedRequestFailure();
                return DiscoveryResponse<T>.None;
        }

        DiscoveryResponse<T> resp = await callRequest(state, token);
        if (resp.HasResponse)
        {
            session.ResetAuthenticatedRequestFailure();
        }
        else if (!resp.NotSent && !token.IsCancellationRequested)
        {
            session.OnAuthenticatedRequestFailure();
        }

        return resp;
    }

    private void AddMessageHandler(
        MsgType msgType, ValueHash256 nodeId, IMessageHandler handler) => _incomingMessageHandlers.AddOrUpdate(
            (nodeId, msgType),
            static (_, handler) => [handler],
            static (_, currentHandler, handler) => [.. currentHandler, handler],
            handler
        );

    private void RemoveMessageHandler(
        MsgType msgType, ValueHash256 nodeId, IMessageHandler handler)
    {
        (ValueHash256 nodeId, MsgType msgType) key = (nodeId, msgType);

        while (true)
        {
            if (!_incomingMessageHandlers.TryGetValue(key, out IMessageHandler[]? current)) return;

            int newLength = 0;
            for (int i = 0; i < current.Length; i++)
            {
                if (!ReferenceEquals(current[i], handler)) newLength++;
            }

            if (newLength == current.Length) return;

            if (newLength == 0)
            {
                if (_incomingMessageHandlers.TryRemove(new KeyValuePair<(ValueHash256, MsgType), IMessageHandler[]>(key, current))) return;
                continue;
            }

            IMessageHandler[] newValue = new IMessageHandler[newLength];
            int newIndex = 0;
            for (int i = 0; i < current.Length; i++)
            {
                IMessageHandler currentHandler = current[i];
                if (!ReferenceEquals(currentHandler, handler))
                {
                    newValue[newIndex++] = currentHandler;
                }
            }

            if (_incomingMessageHandlers.TryUpdate(key, newValue, current)) return;
        }
    }

    private async Task<DiscoveryResponse<T>> CallAndWaitForResponse<T>(
        MsgType msgType,
        ITaskCompleter<T> messageHandler,
        Node receiver,
        NodeSession session,
        DiscoveryMsg msg,
        TimeSpan timeout,
        CancellationToken token,
        bool chargeTimeoutFailure = true
    )
    {
        // The limiter keeps the slot of a cancelled wait, so a request that cannot get a slot in time must not wait for one.
        // Otherwise unsent requests, which do not count as failures, could grow the backlog without limit.
        if (_outboundRateLimiter.Backlog >= timeout) return DiscoveryResponse<T>.Unsent;

        using CancellationTokenSource sendCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        sendCts.CancelAfter(timeout);

        // Settle the handler as soon as the caller cancels, including while SendMessage is still in flight, so a
        // cancelled request cannot claim an incoming reply before the response wait begins.
        using CancellationTokenRegistration cancellationRegistration = token.Register(
            static state => ((ITaskCompleter<T>)state!).TryComplete(DiscoveryResponse<T>.None),
            messageHandler);
        AddMessageHandler(msgType, receiver.IdHash, messageHandler);
        try
        {
            SendResult sent;
            try
            {
                sent = await SendMessage(session, msg, sendCts.Token);
            }
            catch (OperationCanceledException) when (sendCts.IsCancellationRequested)
            {
                sent = SendResult.NotSent;
            }

            if (sent is SendResult.NotSent) return DiscoveryResponse<T>.Unsent;
            // A failed send gets no answer, so it counts as a missed answer now, without the wait for the response timeout.
            // Otherwise an entry whose sends always fail could not be removed.
            if (sent is SendResult.Failed) messageHandler.TryComplete(DiscoveryResponse<T>.None);

            // Start the response timeout after the send: time in the outbound queue must not reduce the peer's time to answer.
            using CancellationTokenSource responseCts = new();
            responseCts.CancelAfter(timeout);
            using CancellationTokenRegistration responseRegistration = responseCts.Token.Register(
                static state => ((ITaskCompleter<T>)state!).TryComplete(DiscoveryResponse<T>.None),
                messageHandler);

            DiscoveryResponse<T> response = await messageHandler.TaskCompletionSource.Task;
            if (!response.HasResponse && !token.IsCancellationRequested && chargeTimeoutFailure)
            {
                nodeHealthTracker.Value.OnRequestFailed(receiver);
            }

            return response;
        }
        finally
        {
            RemoveMessageHandler(msgType, receiver.IdHash, messageHandler);
        }
    }


    private async Task<SendResult> SendMessage(NodeSession session, DiscoveryMsg msg, CancellationToken token, bool isResponse = false)
    {
        if (MsgSender is { } sender)
        {
            if (token.IsCancellationRequested) return SendResult.NotSent;
            RateLimiter limiter = isResponse ? _responseRateLimiter : _outboundRateLimiter;
            // A response sent after the requester's timeout is wasted, and queueing it would let an inbound flood
            // push every later response further out. Drop it instead and let the backlog drain.
            // The requester's timeout is unknown (geth waits 500 ms for any reply), so PingTimeout is a deliberately
            // loose upper bound shared by all response types. The check is not atomic with WaitAsync, so concurrent
            // senders can overshoot it slightly, and the second Neighbors batch of a FindNode reply may be dropped.
            if (isResponse && limiter.Backlog > _pingTimeout)
            {
                if (Logger.IsTrace) Logger.Trace($"Dropping {msg.MsgType} response, outbound backlog {limiter.Backlog}");
                return SendResult.NotSent;
            }
            Task ready = limiter.WaitAsync(token);
            await ready.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (token.IsCancellationRequested) return SendResult.NotSent;
            await ready;

            session.RecordStatsForOutgoingMsg(msg);
            return await sender.SendMsg(msg) ? SendResult.Sent : SendResult.Failed;
        }

        return SendResult.NotSent;
    }

    private long CalculateExpirationTime() => (long)(_expirationTime.TotalSeconds + timestamper.UnixTime.SecondsLong);

    public async Task<bool> Ping(Node receiver, CancellationToken token)
    {
        bool result = await PingCore(receiver, token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The refresh tracker accounts for this probe's timeout against its own registration, so the
    /// generic by-hash timeout charge is suppressed: a superseded probe timing out after the identity
    /// was revalidated must not charge the revalidated entry.
    /// </remarks>
    public async Task<bool> PingForRefresh(Node receiver, CancellationToken token)
    {
        bool result = await PingCore(receiver, token, chargeTimeoutFailure: false);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task<bool> PingCore(Node receiver, CancellationToken token, bool chargeTimeoutFailure = true)
    {
        if (token.IsCancellationRequested) return false;
        NodeSession session = GetSession(receiver);
        DiscoveryResponse<PongMsg> bond = await TryBond(receiver, session, token, chargeTimeoutFailure);
        if (!bond.HasResponse)
        {
            // A ping that was not sent says nothing about the receiver, so do not report it as a missed pong.
            if (bond.NotSent && !token.IsCancellationRequested) throw new TimeoutException("The ping was not sent.");
            return false;
        }

        await RefreshRemoteRecordIfNewer(receiver, bond.Value.EnrSequence, token);
        if (token.IsCancellationRequested) return false;
        // A missing verdict fail-closes on purpose: recording liveness again after this wait
        // would clear a refresh generation armed in between. Consume the verdict carried by the
        // matched response, not the session-wide field a later bond may have overwritten.
        if (ShouldPublishCandidate(bond.AdmissionVerdict))
        {
            PublishNode(receiver, session, signedPing: null, bond.Value.EnrSequence);
        }
        return true;
    }

    private async Task<DiscoveryResponse<PongMsg>> TryBond(Node receiver, NodeSession session, CancellationToken token, bool chargeTimeoutFailure = true)
    {
        IPEndPoint endpoint = receiver.DiscoveryAddress;
        AddressFamily family = DiscoveryAddressSupport.GetFamily(endpoint.Address);
        IIPResolver.NethermindIp resolvedIp = await _ipResolver.Resolve(token);
        if (!TryGetSourceAddress(family, resolvedIp, out IPEndPoint? sourceAddress))
        {
            return DiscoveryResponse<PongMsg>.Unsent;
        }

        PingMsg msg = new(endpoint, CalculateExpirationTime(), sourceAddress, GetSourceTcpPort(family), 0)
        {
            EnrSequence = (await nodeRecordProvider.GetCurrentAsync(token)).EnrSequence // optional and does not seem to be used anywhere.
        };
        long pingToken = session.OnPingSent(endpoint);
        try
        {
            DiscoveryResponse<PongMsg> response = await CallAndWaitForResponse(MsgType.Pong, new PongMsgHandler(msg), receiver, session, msg, _pingTimeout, token, chargeTimeoutFailure);
            if (response.HasResponse) session.OnPongReceived(endpoint);
            return response;
        }
        finally
        {
            session.OnPingCompleted(endpoint, pingToken);
        }
    }

    private bool TryGetSourceAddress(
        AddressFamily family,
        IIPResolver.NethermindIp resolvedIp,
        [NotNullWhen(true)] out IPEndPoint? sourceAddress)
    {
        Node currentNode = kademliaConfig.CurrentNodeId;
        if (ListenerState.DiscoveryAddress is not { } listenerAddress ||
            !DiscoveryAddressSupport.SupportsFamily(listenerAddress, family))
        {
            sourceAddress = null;
            return false;
        }

        IPAddress? sourceIp = family switch
        {
            AddressFamily.InterNetwork => resolvedIp.ExternalIpV4,
            AddressFamily.InterNetworkV6 => resolvedIp.ExternalIpV6,
            _ => null
        };

        if (sourceIp is null &&
            !listenerAddress.IsWildcardOrNone &&
            DiscoveryAddressSupport.GetFamily(listenerAddress) == family)
        {
            sourceIp = listenerAddress.NormalizeMappedIPv4();
        }

        // Discv4 recipients use the UDP envelope source; retain the bound family when no advertised address is known.
        sourceIp ??= family == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any;
        sourceAddress = new IPEndPoint(sourceIp, currentNode.DiscoveryPort);
        return true;
    }

    private int GetSourceTcpPort(AddressFamily family)
        => ListenerState.RlpxAddress is { } rlpxAddress && DiscoveryAddressSupport.SupportsFamily(rlpxAddress, family)
            ? kademliaConfig.CurrentNodeId.Port
            : 0;

    public async Task<Node[]?> FindNeighbours(Node receiver, PublicKey target, CancellationToken token)
    {
        NodeSession session = GetSession(receiver);
        DiscoveryResponse<Node[]> response = await RunAuthenticatedRequest(receiver, session,
            (Adapter: this, Receiver: receiver, Session: session, Target: target, BucketSize: discoveryConfig.BucketSize), static (state, token) =>
        {
            KademliaAdapter adapter = state.Adapter;
            FindNodeMsg msg = new(state.Receiver.DiscoveryAddress, adapter.CalculateExpirationTime(), state.Target.Bytes);

            return adapter.CallAndWaitForResponse(MsgType.Neighbors, new NeighbourMsgHandler(state.BucketSize, adapter.LocalIp), state.Receiver, state.Session, msg, adapter._findNeighbourTimeout, token);
        }, token);

        token.ThrowIfCancellationRequested();
        return response.HasResponse ? response.Value : null;
    }

    protected virtual Task RefreshRemoteRecordIfNewer(Node node, ulong? advertisedSequence, CancellationToken token)
        => advertisedSequence is { } sequence
            ? base.RefreshRemoteRecordIfNewer(node, sequence, token)
            : Task.CompletedTask;

    protected override async ValueTask<NodeRecord?> RequestRemoteRecord(Node node, ulong requestedSequence, CancellationToken token)
    {
        EnrResponseMsg? response = await SendEnrRequestCore(node, token);
        return response?.NodeRecord;
    }

    protected override bool IsEnrValidForNode(Node node, NodeRecord record)
        => HasExpectedNodeId(record, node.Id.Hash.ValueHash256);

    /// <remarks>
    /// A signed record proves the node identity, not its endpoint, and every refresh follows a bond with the node's
    /// current endpoint. The record is kept, and the node stays at that endpoint, so that a refresh never moves the
    /// routing entry to an endpoint that did not answer a ping. When the record lists that endpoint (the same address
    /// bytes and UDP port; a record carries no IPv6 scope), the node takes the record's TCP port and keeps the bonded
    /// address, including its scope. Otherwise it keeps its current TCP address.
    /// </remarks>
    protected override bool TryCreateNodeFromEnr(Node currentNode, NodeRecord record, [NotNullWhen(true)] out Node? refreshedNode)
    {
        if (!base.TryCreateNodeFromEnr(currentNode, record, out Node? recordNode))
        {
            refreshedNode = null;
            return false;
        }

        IPEndPoint bondedEndpoint = currentNode.DiscoveryAddress;
        IPEndPoint recordEndpoint = recordNode.DiscoveryAddress;
        bool listsBondedEndpoint = recordEndpoint.Port == bondedEndpoint.Port &&
                                   HasSameAddressBytes(recordEndpoint.Address, bondedEndpoint.Address);
        IPEndPoint tcpAddress = listsBondedEndpoint
            ? new IPEndPoint(currentNode.Address.Address, recordNode.Port)
            : currentNode.Address;
        refreshedNode = new Node(currentNode.Id, tcpAddress, currentNode.DiscoveryPort);
        return true;
    }

    protected override void AddOrRefreshRemoteNode(Node node)
        => kademlia.Value.AddOrRefresh(node);

    private void MergeKnownEnrState(Node node)
    {
        if (routingTable.TryGet(node.Id.Hash.ValueHash256, out Node? knownNode))
        {
            node.MergeEnrStateFrom(knownNode);
        }
    }

    public async Task<EnrResponseMsg?> SendEnrRequest(Node receiver, CancellationToken token)
    {
        EnrResponseMsg? response = await SendEnrRequestCore(receiver, token);
        token.ThrowIfCancellationRequested();
        return response;
    }

    private async Task<EnrResponseMsg?> SendEnrRequestCore(Node receiver, CancellationToken token)
    {
        NodeSession session = GetSession(receiver);
        DiscoveryResponse<EnrResponseMsg> response = await RunAuthenticatedRequest(receiver, session,
            (Adapter: this, Receiver: receiver, Session: session), static (state, token) =>
        {
            KademliaAdapter adapter = state.Adapter;
            EnrRequestMsg msg = new(state.Receiver.DiscoveryAddress, adapter.CalculateExpirationTime());

            return adapter.CallAndWaitForResponse(MsgType.EnrResponse, new EnrResponseHandler(msg), state.Receiver, state.Session, msg, adapter._requestEnrTimeout, token);
        }, token);

        return response.HasResponse ? response.Value : null;
    }

    private async Task<bool> HandleEnrRequest(Node node, NodeSession session, EnrRequestMsg msg, CancellationToken token)
    {
        IPEndPoint endpoint = node.DiscoveryAddress;
        await WaitForPendingEndpointBond(endpoint, session, token);

        if (!session.HasEndpointBond(endpoint))
        {
            if (Logger.IsTrace) TraceUnbondedEnrRequest(endpoint, node);
            return false;
        }

        if (msg.Hash is not { } requestHash)
        {
            if (Logger.IsTrace) TraceEnrRequestWithoutHash(node);
            return false;
        }

        await SendMessage(session, new EnrResponseMsg(endpoint, await nodeRecordProvider.GetCurrentAsync(token), new Hash256(requestHash)), token, isResponse: true);
        return true;
    }

    private async Task<bool> HandleFindNode(Node node, NodeSession session, FindNodeMsg msg, CancellationToken token)
    {
        IPEndPoint endpoint = node.DiscoveryAddress;
        await WaitForPendingEndpointBond(endpoint, session, token);

        if (!session.HasEndpointBond(endpoint))
        {
            if (Logger.IsTrace) TraceUnbondedFindNodeRequest(endpoint, node);
            return false;
        }

        PublicKey publicKey = new(msg.SearchedNodeId);
        Node[] nodes = kademlia.Value.GetKNeighbour(publicKey, node, false);
        if (nodes.Length == 0)
        {
            await SendMessage(session, new NeighborsMsg(endpoint, CalculateExpirationTime(), nodes), token, isResponse: true);
            return true;
        }

        for (int i = 0; i < nodes.Length; i += MaxNodesPerNeighborsMsg)
        {
            int batchEnd = Math.Min(i + MaxNodesPerNeighborsMsg, nodes.Length);
            await SendMessage(session, new NeighborsMsg(endpoint, CalculateExpirationTime(), new ArraySegment<Node>(nodes, i, batchEnd - i)), token, isResponse: true);
        }

        return true;
    }

    private async ValueTask WaitForPendingEndpointBond(IPEndPoint endpoint, NodeSession session, CancellationToken token)
    {
        if (!session.HasEndpointBond(endpoint) && session.HasReceivedPingFrom(endpoint) && session.HasPendingBondingPing(endpoint))
        {
            await session.WaitForEndpointBond(endpoint, _pingTimeout, token);
        }
    }

    private async Task<bool> HandlePing(Node node, NodeSession session, PingMsg ping, CancellationToken token)
    {
        if (Logger.IsTrace) Logger.Trace($"Receive ping from {node:hide}");
        if (ping.Mdc is not { } pingMdc)
        {
            if (Logger.IsTrace) TracePingWithoutHash(node);
            return false;
        }

        PongMsg msg = new(ping.FarAddress!, CalculateExpirationTime(), pingMdc, (await nodeRecordProvider.GetCurrentAsync(token)).EnrSequence);
        IPEndPoint endpoint = node.DiscoveryAddress;
        session.OnPingReceived(endpoint);
        await SendMessage(session, msg, token, isResponse: true);
        PongMsg? bondingPong = null;
        if (!session.HasEndpointBond(endpoint))
        {
            DiscoveryResponse<PongMsg> bond = await TryBond(node, session, token);
            if (!bond.HasResponse)
            {
                return false;
            }

            bondingPong = bond.Value;
        }

        ulong? advertisedSequence = HighestSequence(ping.EnrSequence, bondingPong?.EnrSequence);
        await RefreshRemoteRecordIfNewer(node, advertisedSequence, token);
        if (ShouldPublishCandidate(node))
        {
            PublishNode(node, session, ping, advertisedSequence);
        }
        return true;
    }

    /// <summary>Checks whether the freshly bonded peer may be offered as a peer candidate.</summary>
    /// <param name="verdict">The routing-table verdict carried by the matched pong response.</param>
    /// <returns>Whether the carried verdict admits the peer; missing verdicts never admit.</returns>
    /// <remarks>
    /// The table owns the only bucket-aware subnet verdict, so a bucket-rejected endpoint must not
    /// reach the candidate stream even though the table-wide probe in NodeSource would still admit it.
    /// The gate consumes the verdict carried when the bonding pong arrived and never records liveness
    /// itself, as recording receipt-time evidence again after the ENR wait would clear a refresh
    /// generation armed in between. Carrying it on the response keeps the decision with the ping that
    /// produced the waiter, so a later bond for the same peer cannot replace it. The inbound-ping gate
    /// below instead records once at handling time.
    /// </remarks>
    private static bool ShouldPublishCandidate(BucketAddResult? verdict) =>
        verdict is { } v && v != BucketAddResult.Rejected;

    private bool ShouldPublishCandidate(Node node) =>
        // The table owns the only bucket-aware subnet verdict, so a bucket-rejected endpoint must not
        // reach the candidate stream even though the table-wide probe in NodeSource would still admit it.
        nodeHealthTracker.Value.OnIncomingMessageFrom(node) != BucketAddResult.Rejected;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceUnbondedEnrRequest(IPEndPoint endpoint, Node node) =>
        Logger.Trace($"Rejecting enr request from unbonded endpoint {endpoint:hide} for peer {node.Id:hide}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceEnrRequestWithoutHash(Node node) =>
        Logger.Trace($"Rejecting enr request without packet hash from {node:hide}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceUnbondedFindNodeRequest(IPEndPoint endpoint, Node node) =>
        Logger.Trace($"Rejecting findNode request from unbonded endpoint {endpoint:hide} for peer {node.Id:hide}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TracePingWithoutHash(Node node) =>
        Logger.Trace($"Rejecting ping without packet hash from {node:hide}");

    private void PublishNode(Node node, NodeSession session, PingMsg? signedPing, ulong? advertisedEnrSequence)
    {
        IPEndPoint discoveryEndpoint = node.DiscoveryAddress;
        if (_recentPeerCandidates.Contains(node.IdHash) || !session.HasEndpointBond(discoveryEndpoint))
        {
            return;
        }

        bool hasUsableSignedPing = signedPing is
        {
            Mdc: not null,
            FarPublicKey: not null,
            FarAddress: not null,
            SourceTcpPort: > 0
        } ping &&
            ping.FarPublicKey.Equals(node.Id) &&
            ping.FarAddress.Equals(discoveryEndpoint);

        Node? enrNode = null;
        Node? verifiedEnrNode = null;
        NodeRecord? record = node.Enr;
        if (record is { Signature: not null } &&
            record.EnrSequence >= node.HighestObservedEnrSequence &&
            (advertisedEnrSequence is null || record.EnrSequence >= advertisedEnrSequence) &&
            _nodeRecordSigner.Verify(record) &&
            Node.TryFromEnr(
                record,
                DiscoveryAddressSupport.GetFamily(discoveryEndpoint.Address),
                out Node? candidate) &&
            candidate.Id.Equals(node.Id))
        {
            bool endpointMatchesEnr = candidate.HasDiscoveryEndpoint && candidate.DiscoveryAddress.Equals(discoveryEndpoint);
            if (endpointMatchesEnr || hasUsableSignedPing)
            {
                candidate.SetVerifiedEnr(record);
                if (endpointMatchesEnr)
                {
                    enrNode = candidate;
                }
                else
                {
                    verifiedEnrNode = candidate;
                }
            }
        }

        bool useSignedPing = hasUsableSignedPing && enrNode is null;
        Node peerCandidate;
        if (useSignedPing)
        {
            peerCandidate = new Node(node.Id, node.Address, node.DiscoveryPort);
            peerCandidate.ObserveEnrSequence(node.HighestObservedEnrSequence);
            if (verifiedEnrNode is not null)
            {
                peerCandidate.MergeEnrStateFrom(verifiedEnrNode);
            }
        }
        else if (enrNode is not null)
        {
            peerCandidate = enrNode;
        }
        else
        {
            return;
        }

        PublishPeerCandidate(peerCandidate);
    }

    private void PublishPeerCandidate(Node node)
    {
        Hash256 nodeId = node.IdHash;
        if (!_recentPeerCandidates.TryReserve(nodeId))
        {
            return;
        }

        if (!_peerCandidates.Writer.TryWrite(node))
        {
            _recentPeerCandidates.Release(nodeId);
        }
    }

    private static ulong? HighestSequence(ulong? first, ulong? second)
        => first is null ? second : second is null ? first : Math.Max(first.Value, second.Value);

    public async Task OnIncomingMsg(DiscoveryMsg msg)
    {
        try
        {
            if (Logger.IsTrace) Logger.Trace($"Received msg: {msg:hide}");
            MsgType msgType = msg.MsgType;
            if (msg.FarPublicKey is null || msg.FarAddress is null)
            {
                if (Logger.IsDebug) Logger.Debug($"Discovery message without a valid remote endpoint or signature, message: {msg:hide}");
                return;
            }

            Node node = CreateNode(msg);
            MergeKnownEnrState(node);

            if (IsResponse(msgType))
            {
                if (msgType is MsgType.Pong && msg is PongMsg pong)
                {
                    HandlePongResponse(node, pong);
                    return;
                }

                if (msgType is MsgType.EnrResponse && msg is EnrResponseMsg enrResponse)
                {
                    if (!HandleEnrResponse(node, enrResponse)) return;
                }
                else if (!HandleViaMessageHandlers(node, msg))
                {
                    return;
                }

                NodeSession responseSession = GetSession(node);
                responseSession.RecordStatsForIncomingMsg(msg);
                nodeHealthTracker.Value.OnIncomingMessageFrom(node);
                return;
            }

            NodeSession session = GetSession(node);
            session.RecordStatsForIncomingMsg(msg);

            CancellationToken token = processExitSource.Token;
            switch (msgType)
            {
                case MsgType.Ping:
                    PingMsg ping = (PingMsg)msg;
                    if (!ValidatePingAddress(ping)) return;
                    // HandlePing records the routing-table verdict itself before publishing a candidate.
                    await HandlePing(node, session, ping, token);
                    break;
                case MsgType.FindNode:
                    if (await HandleFindNode(node, session, (FindNodeMsg)msg, token))
                    {
                        nodeHealthTracker.Value.OnIncomingMessageFrom(node);
                    }
                    break;
                case MsgType.EnrRequest:
                    if (await HandleEnrRequest(node, session, (EnrRequestMsg)msg, token))
                    {
                        nodeHealthTracker.Value.OnIncomingMessageFrom(node);
                    }
                    break;
                default:
                    if (Logger.IsError) Logger.Error($"Unsupported msgType: {msgType}");
                    return;
            }
        }
        catch (TaskCanceledException e)
        {
            if (Logger.IsDebug) Logger.Debug($"Error during msg handling. {e}");
        }
        catch (Exception e)
        {
            if (Logger.IsError) Logger.Error("Error during msg handling", e);
        }
    }

    private static bool IsResponse(MsgType msgType) => msgType is MsgType.Neighbors or MsgType.Pong or MsgType.EnrResponse;

    private static Node CreateNode(DiscoveryMsg msg)
    {
        PublicKey farPublicKey = msg.FarPublicKey
            ?? throw new ArgumentException("Discovery message is missing a remote public key.", nameof(msg));
        IPEndPoint farAddress = msg.FarAddress
            ?? throw new ArgumentException("Discovery message is missing a remote endpoint.", nameof(msg));

        return msg is PingMsg { SourceTcpPort: > 0 } ping
            ? new Node(farPublicKey, new IPEndPoint(farAddress.Address, ping.SourceTcpPort), farAddress.Port)
            : Node.FromDiscoveryEndpoint(farPublicKey, farAddress);
    }

    private bool ValidatePingAddress(PingMsg msg)
    {
        if (msg.DestinationAddress is null || msg.FarAddress is null)
        {
            if (Logger.IsError) Logger.Error($"Received a ping message with empty address, message: {msg:hide}");
            return false;
        }

        return true;
    }

    private bool HandleViaMessageHandlers(Node node, DiscoveryMsg msg)
    {
        (ValueHash256 IdHash, MsgType MsgType) key = (node.IdHash.ValueHash256, msg.MsgType);
        if (!_incomingMessageHandlers.TryGetValue(key, out IMessageHandler[]? handlers) || handlers is null) return false;
        foreach (IMessageHandler messageHandler in handlers)
        {
            if (messageHandler.Handle(msg))
            {
                // Note: We dont remove the handler as in case of neighbour, a handler may need multiple message.
                return true;
            }
        }

        return false;
    }

    /// <summary>Claims a pending bond for a pong and completes it with its receipt-time verdict.</summary>
    /// <param name="node">The sender the pong was attributed to.</param>
    /// <param name="pong">The pong to match against the pending bond.</param>
    /// <remarks>
    /// The claim is atomic with timeout and cancellation, and is taken before liveness is recorded, so a
    /// pong that loses the race records nothing and scans the next matching waiter. The verdict is
    /// recorded and carried into completion of the claimed waiter, so the outbound publish gate consumes
    /// exactly this pong's decision. An unmatched pong records nothing.
    /// </remarks>
    private void HandlePongResponse(Node node, PongMsg pong)
    {
        (ValueHash256 IdHash, MsgType MsgType) key = (node.IdHash.ValueHash256, pong.MsgType);
        if (!_incomingMessageHandlers.TryGetValue(key, out IMessageHandler[]? handlers) || handlers is null) return;

        foreach (IMessageHandler messageHandler in handlers)
        {
            if (messageHandler is not PongMsgHandler pongHandler || !pongHandler.TryClaim(pong)) continue;

            BucketAddResult? verdict = null;
            try
            {
                GetSession(node).RecordStatsForIncomingMsg(pong);
                verdict = nodeHealthTracker.Value.OnIncomingMessageFrom(node);
            }
            finally
            {
                pongHandler.CompleteClaimed(pong, verdict);
            }

            return;
        }
    }

    /// <summary>Completes every pending ENR request that the response answers.</summary>
    /// <remarks>
    /// Identical concurrent requests share one handler list keyed by identity and message type. Completing
    /// only the first waiter would leave the duplicate to time out and charge a spurious request failure
    /// against the same endpoint. A single reply therefore satisfies all waiters whose request hash it
    /// echoes; liveness is still recorded once for the reply itself.
    /// </remarks>
    /// <returns>Whether any pending request was satisfied.</returns>
    private bool HandleEnrResponse(Node node, EnrResponseMsg response)
    {
        (ValueHash256 IdHash, MsgType MsgType) key = (node.IdHash.ValueHash256, response.MsgType);
        if (!_incomingMessageHandlers.TryGetValue(key, out IMessageHandler[]? handlers) || handlers is null) return false;

        bool any = false;
        foreach (IMessageHandler messageHandler in handlers)
        {
            if (messageHandler is EnrResponseHandler enrHandler && enrHandler.Handle(response))
            {
                any = true;
            }
        }

        return any;
    }

    public ValueTask DisposeAsync()
    {
        _peerCandidates.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
