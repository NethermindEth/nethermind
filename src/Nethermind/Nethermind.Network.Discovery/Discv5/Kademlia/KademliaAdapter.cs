// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Collections.Pooled;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Discovery.Discv5.Packets;
using Nethermind.Network.Enr;
using Nethermind.Logging;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Maps discv5 FINDNODE distance requests onto the protocol-specific Kademlia table.
/// </summary>
public sealed class KademliaAdapter(
    Lazy<IKademlia<PublicKey, Node>> kademlia, // Cyclic dependency: Kademlia uses this adapter as its message sender.
    NettyDiscoveryV5Handler discoveryHandler,
    PacketCodec packetCodec,
    INodeRecordProvider nodeRecordProvider,
    IDiscoveryConfig discoveryConfig,
    ICryptoRandom cryptoRandom,
    IKademliaDistance<Hash256> distance,
    IDiscv5RecordFilter recordFilter,
    ILogManager logManager) : IKademliaAdapter
{
    private const int MaxFindNodeRecords = 16;
    private const int MaxEnrsPerNodesMessage = 3;
    private const int MaxTopicAdvertisements = 1_000;
    private const int MaxTopicAdvertisementsPerResponse = 10;
    private const int MaxEnrsPerTopicNodesMessage = 3;
    private const int MaxTopicAuxiliaryRecords = 10;
    private const int MaxTopicServiceNodes = 4_096;
    private const int TopicRegistrationOccupancyExponent = 10;
    private const int TopicRegistrationTicketVersion = 1;
    private const int TopicRegistrationTicketBodyLength = 1 + Hash256.Size + Hash256.Size + Hash256.Size + sizeof(long) + sizeof(long);
    private const int TopicRegistrationTicketMacLength = 32;
    private const int TopicRegistrationTicketLength = TopicRegistrationTicketBodyLength + TopicRegistrationTicketMacLength;
    private const int TopicRegistrationTicketKeyLength = 32;
    private const int MaxSessions = 4_096;
    private const int MaxSentChallenges = 4_096;
    private const int MaxPendingRequests = 4_096;
    private const int MaxResponseHandlers = 1_024;
    private const int MaxKnownRecords = 16_384;
    private const int MaxEndpointChecks = 4_096;
    private const int PacketWorkerCount = 4;
    private const long SentChallengeTtlMilliseconds = 60_000;
    private const long EndpointCheckTtlMilliseconds = 60_000;
    private const long TopicAdvertisementLifetimeMilliseconds = 15 * 60 * 1_000;
    private const double TopicRegistrationSafetyConstant = 0.0000001d;
    private const long TopicRegistrationRetryWaitMilliseconds = 1_000;
    private const long TopicRegistrationTicketValidityMilliseconds = 2 * TopicAdvertisementLifetimeMilliseconds;
    private const long TopicServiceNodeLifetimeMilliseconds = 30 * 60 * 1_000;
    private static readonly TimeSpan ChallengeRateLimitWindow = TimeSpan.FromMilliseconds(100);
    private const int ChallengeRateLimitBurstPerIp = 16;
    private const int ChallengeRateLimitFilterSize = 8_192;

    private readonly TimeSpan _pingTimeout = TimeSpan.FromMilliseconds(discoveryConfig.PingTimeout);
    private readonly TimeSpan _findNodeTimeout = TimeSpan.FromMilliseconds(discoveryConfig.SendNodeTimeout);
    private readonly TimeSpan _topicQueryTimeout = TimeSpan.FromMilliseconds(discoveryConfig.SendNodeTimeout);
    private readonly IKademliaDistance<Hash256> _distance = distance;
    private readonly ILogger _logger = logManager.GetClassLogger<KademliaAdapter>();
    private readonly DisposingLruCache<SessionKey, Session> _sessions = new(MaxSessions, "discv5 sessions");
    private readonly LruCache<ChallengeKey, SentChallenge> _sentChallenges = new(MaxSentChallenges, "discv5 sent challenges");
    private readonly Queue<SentChallengeExpiry> _sentChallengeExpiries = new();
    private readonly Lock _sentChallengeExpiriesLock = new();
    private long _lastSentChallengeTrimMilliseconds;
    private readonly LruCache<PendingNonceKey, PendingRequest> _pendingByNonce = new(MaxPendingRequests, "discv5 pending requests");
    private readonly LruCache<ResponseKey, IResponseHandler> _responseHandlers = new(MaxResponseHandlers, "discv5 response handlers");
    private readonly LruCache<ValueHash256, NodeRecord> _knownRecords = new(MaxKnownRecords, "discv5 known records");
    private readonly Lock _knownRecordsLock = new();
    private readonly LruCache<SessionKey, long> _endpointChecks = new(MaxEndpointChecks, "discv5 endpoint checks");
    private readonly AddressBurstLimiter _challengeRateLimiter = new(ChallengeRateLimitBurstPerIp, ChallengeRateLimitFilterSize, ChallengeRateLimitWindow);
    private readonly Dictionary<Hash256, List<TopicAdvertisement>> _topicAdvertisements = [];
    private readonly Lock _topicAdvertisementsLock = new();
    private readonly Dictionary<Hash256, List<TopicServiceNode>> _topicServiceTables = [];
    private readonly Lock _topicServiceTablesLock = new();
    private readonly byte[] _topicRegistrationTicketKey = CreateTopicRegistrationTicketKey(cryptoRandom);

    /// <inheritdoc/>
    public Node[] GetNodesAtDistances(IEnumerable<int> distances, Node? excluding = null)
    {
        ArgumentNullException.ThrowIfNull(distances);

        using PooledSet<Hash256> seen = new(MaxFindNodeRecords);
        using ArrayPoolListRef<Node> result = new(MaxFindNodeRecords);
        Hash256? excludedHash = excluding?.IdHash;

        foreach (int distance in distances)
        {
            if (distance < 0 || distance > _distance.MaxDistance)
            {
                throw new ArgumentOutOfRangeException(nameof(distances), distance, $"Distance must be between 0 and {_distance.MaxDistance}.");
            }

            Node[] nodes = kademlia.Value.GetAllAtDistance(distance);
            for (int i = 0; i < nodes.Length; i++)
            {
                Node node = nodes[i];

                if (excludedHash is not null && node.IdHash.Equals(excludedHash))
                {
                    continue;
                }

                if (seen.Add(node.IdHash))
                {
                    result.Add(node);
                }
            }
        }

        return result.Count == 0 ? [] : result.ToArray();
    }

    /// <inheritdoc/>
    public async Task<bool> Ping(Node receiver, CancellationToken token)
    {
        RegisterKnownRecord(receiver);
        ReserveEndpointCheck(receiver);
        using PingMsg ping = new(CreateRequestId(), (await nodeRecordProvider.GetCurrentAsync(token)).EnrSequence);
        PongResponseHandler responseHandler = new(receiver);

        if (_logger.IsTrace) _logger.Trace($"Sending discv5 PING {ping.RequestId} to {receiver:s}.");
        if (!await SendRequest(receiver, ping, responseHandler, _pingTimeout, token))
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 PING {ping.RequestId} to {receiver:s} timed out.");
            return false;
        }

        if (_logger.IsTrace) _logger.Trace($"Discv5 PING {ping.RequestId} to {receiver:s} succeeded.");
        kademlia.Value.AddOrRefresh(receiver);
        return true;
    }

    /// <inheritdoc/>
    public async Task<Node[]?> FindNeighbours(Node receiver, PublicKey target, CancellationToken token)
    {
        RegisterKnownRecord(receiver);
        Distances distances = GetLookupDistances(receiver, target);
        using FindNodeMsg findNode = new(CreateRequestId(), distances);
        using NodesResponseHandler responseHandler = new(receiver, distances, _distance, recordFilter);

        if (_logger.IsTrace) _logger.Trace($"Sending discv5 FINDNODE {findNode.RequestId} to {receiver:s}, distances: {FormatDistances(distances)}.");
        if (!await SendRequest(receiver, findNode, responseHandler, _findNodeTimeout, token))
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 FINDNODE {findNode.RequestId} to {receiver:s} timed out.");
            return null;
        }

        Node[] nodes = responseHandler.GetNodes();
        for (int i = 0; i < nodes.Length; i++)
        {
            kademlia.Value.AddOrRefresh(nodes[i]);
        }

        if (_logger.IsTrace) _logger.Trace($"Discv5 FINDNODE {findNode.RequestId} to {receiver:s} returned {nodes.Length} nodes.");
        return nodes;
    }

    /// <inheritdoc/>
    public async Task<Node[]?> FindTopicNodes(Node receiver, Hash256 topic, IEnumerable<int> distances, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentNullException.ThrowIfNull(distances);

        Distances topicDistances = CreateTopicDistances(distances);
        RegisterKnownRecord(receiver);
        if (!HasSupportedTopicDiscovery(receiver))
        {
            topicDistances.Dispose();
            if (_logger.IsTrace) _logger.Trace($"Skipping discv5 TOPICQUERY to {receiver:s}; receiver does not advertise topic discovery support.");
            return null;
        }

        using TopicQueryMsg topicQuery = new(CreateRequestId(), topic, topicDistances);
        using TopicQueryResponseHandler responseHandler = new(receiver, topic, topicQuery.Distances, _distance, recordFilter);

        if (_logger.IsTrace) _logger.Trace($"Sending discv5 TOPICQUERY {topicQuery.RequestId} to {receiver:s}, topic: {topic}, distances: {FormatDistances(topicQuery.Distances)}.");
        if (!await SendRequest(receiver, topicQuery, responseHandler, _topicQueryTimeout, token, MessageType.Nodes))
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 TOPICQUERY {topicQuery.RequestId} to {receiver:s} timed out.");
            return null;
        }

        Node[] advertisers = responseHandler.GetAdvertisers();
        Node[] auxiliaryNodes = responseHandler.GetAuxiliaryNodes();
        AddTopicServiceNodes(topic, auxiliaryNodes);

        if (_logger.IsTrace) _logger.Trace($"Discv5 TOPICQUERY {topicQuery.RequestId} to {receiver:s} returned {advertisers.Length} advertisers and {auxiliaryNodes.Length} auxiliary nodes.");
        return advertisers;
    }

    /// <inheritdoc/>
    public Node[] GetTopicServiceNodes(Hash256 topic)
    {
        ArgumentNullException.ThrowIfNull(topic);

        TopicServiceNode[] serviceNodes = GetTopicServiceNodeEntries(topic);
        if (serviceNodes.Length == 0)
        {
            return [];
        }

        using ArrayPoolListRef<Node> result = new(serviceNodes.Length);
        for (int i = 0; i < serviceNodes.Length; i++)
        {
            NodeRecord record = serviceNodes[i].Record;
            if (Node.TryFromDiscoveryEnr(record, out Node? node))
            {
                node.Enr = record.EnrString;
                result.Add(node);
            }
        }

        return result.Count == 0 ? [] : result.ToArray();
    }

    /// <inheritdoc/>
    public async Task<TopicRegistrationResult?> RegisterTopic(Node registrar, Hash256 topic, IEnumerable<int> distances, ReadOnlyMemory<byte> ticket, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(registrar);
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentNullException.ThrowIfNull(distances);

        Distances topicDistances = CreateTopicDistances(distances);
        RegisterKnownRecord(registrar);
        if (!HasSupportedTopicDiscovery(registrar))
        {
            topicDistances.Dispose();
            if (_logger.IsTrace) _logger.Trace($"Skipping discv5 REGTOPIC to {registrar:s}; registrar does not advertise topic discovery support.");
            return null;
        }

        NodeRecord record = await nodeRecordProvider.GetCurrentAsync(token);
        using RegTopicMsg regTopic = new(CreateRequestId(), topic, record, ticket, topicDistances);
        using RegTopicResponseHandler responseHandler = new(registrar, topic, regTopic.Distances, _distance, recordFilter);

        if (_logger.IsTrace) _logger.Trace($"Sending discv5 REGTOPIC {regTopic.RequestId} to {registrar:s}, topic: {topic}, distances: {FormatDistances(regTopic.Distances)}.");
        bool completed = await SendRequest(registrar, regTopic, responseHandler, _topicQueryTimeout, token, MessageType.Nodes);
        if (!completed && !responseHandler.TryGetResult(out _))
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 REGTOPIC {regTopic.RequestId} to {registrar:s} timed out.");
            return null;
        }

        TopicRegistrationResult? result = completed ? responseHandler.GetResult() : responseHandler.GetResultOrDefault();
        if (result is null)
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 REGTOPIC {regTopic.RequestId} to {registrar:s} completed without REGCONFIRMATION.");
            return null;
        }

        Node[] auxiliaryNodes = result.IsAdmitted
            ? (completed ? responseHandler.GetAuxiliaryNodes() : responseHandler.GetAuxiliaryNodesOrEmpty())
            : [];
        if (auxiliaryNodes.Length != 0)
        {
            AddTopicServiceNodes(topic, auxiliaryNodes);
        }

        if (_logger.IsTrace) _logger.Trace($"Discv5 REGTOPIC {regTopic.RequestId} to {registrar:s} returned {(result.IsAdmitted ? "admission" : "ticket")} and {auxiliaryNodes.Length} auxiliary nodes.");
        return result;
    }

    public async Task RunAsync(CancellationToken token)
    {
        Task[] workers = new Task[PacketWorkerCount];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = RunPacketWorkerAsync(token);
        }

        await Task.WhenAll(workers);
    }

    private async Task RunPacketWorkerAsync(CancellationToken token)
    {
        try
        {
            await foreach (PooledUdpReceiveResult result in discoveryHandler.ReadMessagesAsync(token))
            {
                try
                {
                    await HandlePacket(result, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    if (_logger.IsTrace) _logger.Trace($"Error handling discv5 packet from {result.RemoteEndPoint}: {e}");
                }
                finally
                {
                    result.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Error in discv5 packet loop", e);
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        _sessions.Clear();
        return ValueTask.CompletedTask;
    }

    private async Task<bool> SendRequest<TResponse>(
        Node receiver,
        Discv5Message request,
        IResponseHandler<TResponse> responseHandler,
        TimeSpan timeout,
        CancellationToken token)
        where TResponse : Discv5Message
        => await SendRequest(receiver, request, responseHandler, timeout, token, null);

    private async Task<bool> SendRequest(
        Node receiver,
        Discv5Message request,
        IResponseHandler responseHandler,
        TimeSpan timeout,
        CancellationToken token,
        MessageType? secondaryResponseType)
    {
        ResponseKey responseKey = new(receiver.Id.Hash.ValueHash256, request.RequestId, responseHandler.MessageType);
        ResponseKey? secondaryResponseKey = secondaryResponseType is null
            ? null
            : new ResponseKey(receiver.Id.Hash.ValueHash256, request.RequestId, secondaryResponseType.Value);
        _responseHandlers.Set(responseKey, responseHandler);
        if (secondaryResponseKey is { } secondaryKey)
        {
            _responseHandlers.Set(secondaryKey, responseHandler);
        }

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);

        PendingNonceKey? pendingNonceKey = null;
        try
        {
            pendingNonceKey = await SendMessage(receiver, request, timeoutCts.Token);
            await responseHandler.Task.WaitAsync(timeoutCts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 request {request.MessageType} {request.RequestId} to {receiver:s} timed out after {timeout}.");
            return false;
        }
        finally
        {
            _responseHandlers.TryRemove(responseKey, out _);
            if (secondaryResponseKey is { } cleanupSecondaryKey)
            {
                _responseHandlers.TryRemove(cleanupSecondaryKey, out _);
            }

            if (pendingNonceKey is not null)
            {
                _pendingByNonce.TryRemove(pendingNonceKey.Value, out _);
            }
        }
    }

    private async Task<PendingNonceKey?> SendMessage(Node receiver, Discv5Message message, CancellationToken token)
    {
        if (TryEncodeWithExistingSession(receiver, message, out PendingNonceKey pendingNonceKey, out byte[]? packet))
        {
            return await SendPendingPacket(receiver, message, pendingNonceKey, packet, hasSession: true, token);
        }

        pendingNonceKey = EncodeMessageWithoutSession(receiver, message, out byte[] initialPacket);
        return await SendPendingPacket(receiver, message, pendingNonceKey, initialPacket, hasSession: false, token);
    }

    [SkipLocalsInit]
    private bool TryEncodeWithExistingSession(
        Node receiver,
        Discv5Message message,
        out PendingNonceKey pendingNonceKey,
        [NotNullWhen(true)] out byte[]? packet)
    {
        SessionKey sessionKey = new(receiver.Id.Hash.ValueHash256, receiver.Address);
        if (TryGetSession(sessionKey, out Session? session))
        {
            Span<byte> writeKey = stackalloc byte[Session.KeySize];
            if (session.TryCopyWriteKey(writeKey))
            {
                Span<byte> sessionNonce = stackalloc byte[PacketCodec.NonceSize];
                session.WriteNextNonce(cryptoRandom, sessionNonce);
                pendingNonceKey = new PendingNonceKey(receiver.Address, NonceKey.From(sessionNonce));
                packet = packetCodec.EncodeOrdinary(receiver.Id, writeKey, message, sessionNonce);
                return true;
            }
        }

        pendingNonceKey = default;
        packet = null;
        return false;
    }

    [SkipLocalsInit]
    private PendingNonceKey EncodeMessageWithoutSession(Node receiver, Discv5Message message, out byte[] initialPacket)
    {
        Span<byte> nonce = stackalloc byte[PacketCodec.NonceSize];
        cryptoRandom.GenerateRandomBytes(nonce);
        Span<byte> encryptionKey = stackalloc byte[Session.KeySize];
        cryptoRandom.GenerateRandomBytes(encryptionKey);
        PendingNonceKey pendingNonceKey = new(receiver.Address, NonceKey.From(nonce));
        initialPacket = packetCodec.EncodeOrdinary(receiver.Id, encryptionKey, message, nonce);
        return pendingNonceKey;
    }

    private async Task<PendingNonceKey> SendPendingPacket(
        Node receiver,
        Discv5Message message,
        PendingNonceKey pendingNonceKey,
        byte[] packet,
        bool hasSession,
        CancellationToken token)
    {
        _pendingByNonce.Set(pendingNonceKey, new PendingRequest(receiver, message));
        try
        {
            if (_logger.IsTrace) _logger.Trace($"Sending discv5 ordinary {message.MessageType} {message.RequestId} to {receiver:s} {(hasSession ? "with existing session" : "without session")}, bytes: {packet.Length}.");
            await discoveryHandler.SendAsync(packet, receiver.Address, token);
            return pendingNonceKey;
        }
        catch
        {
            _pendingByNonce.TryRemove(pendingNonceKey, out _);
            throw;
        }
    }

    private async Task SendResponse(Node receiver, Discv5Message message, CancellationToken token)
    {
        if (!TryEncodeResponse(receiver, message, out byte[]? packet))
        {
            return;
        }

        if (_logger.IsTrace) _logger.Trace($"Sending discv5 response {message.MessageType} {message.RequestId} to {receiver:s}, bytes: {packet.Length}.");
        await discoveryHandler.SendAsync(packet, receiver.Address, token);
    }

    [SkipLocalsInit]
    private bool TryEncodeResponse(Node receiver, Discv5Message message, [NotNullWhen(true)] out byte[]? packet)
    {
        SessionKey sessionKey = new(receiver.Id.Hash.ValueHash256, receiver.Address);
        if (!TryGetSession(sessionKey, out Session? session))
        {
            packet = null;
            return false;
        }

        Span<byte> writeKey = stackalloc byte[Session.KeySize];
        if (!session.TryCopyWriteKey(writeKey))
        {
            packet = null;
            return false;
        }

        Span<byte> nonce = stackalloc byte[PacketCodec.NonceSize];
        session.WriteNextNonce(cryptoRandom, nonce);
        packet = packetCodec.EncodeOrdinary(receiver.Id, writeKey, message, nonce);
        return true;
    }

    private async Task HandlePacket(PooledUdpReceiveResult udpPacket, CancellationToken token)
    {
        if (!packetCodec.TryDecode(udpPacket.Buffer, out Packet packet))
        {
            if (_logger.IsTrace) _logger.Trace($"Dropping undecodable discv5 packet from {udpPacket.RemoteEndPoint}, bytes: {udpPacket.Buffer.Length}.");
            return;
        }

        using (packet)
        {
            if (_logger.IsTrace) _logger.Trace($"Received discv5 {packet.Flag} packet from {udpPacket.RemoteEndPoint}, bytes: {udpPacket.Buffer.Length}.");
            try
            {
                switch (packet.Flag)
                {
                    case PacketFlag.WhoAreYou:
                        await HandleWhoAreYou(udpPacket.RemoteEndPoint, packet, token);
                        break;
                    case PacketFlag.Ordinary:
                        await HandleOrdinary(udpPacket.RemoteEndPoint, packet, token);
                        break;
                    case PacketFlag.Handshake:
                        await HandleHandshake(udpPacket.RemoteEndPoint, packet, token);
                        break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                if (_logger.IsDebug) _logger.Debug($"Error handling discv5 packet from {udpPacket.RemoteEndPoint}: {e}");
            }
        }
    }

    private async Task HandleWhoAreYou(IPEndPoint endpoint, Packet packet, CancellationToken token)
    {
        PendingNonceKey pendingNonceKey = new(endpoint, NonceKey.From(packet.Nonce.Span));
        if (!_pendingByNonce.TryRemove(pendingNonceKey, out PendingRequest? pendingRequest))
        {
            if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 WHOAREYOU from {endpoint}; no pending request for nonce.");
            return;
        }

        byte[] handshakePacket;
        Session session;
        ulong requestedEnrSequence;
        using (Challenge challenge = packetCodec.DecodeWhoAreYou(in packet))
        {
            NodeRecord currentNodeRecord = await nodeRecordProvider.GetCurrentAsync(token);
            handshakePacket = packetCodec.EncodeHandshake(pendingRequest.Receiver.Id, challenge, pendingRequest.Message, currentNodeRecord, out session);
            requestedEnrSequence = challenge.EnrSequence;
        }

        SetSession(new SessionKey(pendingRequest.Receiver.Id.Hash.ValueHash256, endpoint), session);
        if (_logger.IsTrace) _logger.Trace($"Sending discv5 HANDSHAKE for {pendingRequest.Message.MessageType} {pendingRequest.Message.RequestId} to {endpoint}, bytes: {handshakePacket.Length}, requested ENR seq: {requestedEnrSequence}.");
        await discoveryHandler.SendAsync(handshakePacket, endpoint, token);
    }

    private async Task HandleOrdinary(IPEndPoint endpoint, Packet packet, CancellationToken token)
    {
        if (!PacketCodec.TryGetSourceNodeId(in packet, out ValueHash256 nodeId))
        {
            if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 ordinary packet from {endpoint}; source node id missing.");
            return;
        }

        SessionKey sessionKey = new(nodeId, endpoint);
        if (!TryDecryptOrdinaryMessage(in packet, sessionKey, out Session? session, out Discv5Message? message))
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 ordinary packet from {endpoint} could not be decrypted with an existing session; sending WHOAREYOU.");
            await SendWhoAreYou(endpoint, packet, nodeId, token);
            return;
        }

        try
        {
            if (_logger.IsTrace) _logger.Trace($"Received discv5 message {message.MessageType} {message.RequestId} from {endpoint}.");
            await HandleMessage(session.RemotePublicKey, endpoint, message, token);
        }
        finally
        {
            message.Dispose();
        }
    }

    [SkipLocalsInit]
    private bool TryDecryptOrdinaryMessage(scoped in Packet packet, SessionKey sessionKey, [NotNullWhen(true)] out Session? session, [NotNullWhen(true)] out Discv5Message? message)
    {
        Span<byte> readKey = stackalloc byte[Session.KeySize];
        if (TryGetSession(sessionKey, out session) &&
            session.TryCopyReadKey(readKey) &&
            packetCodec.TryDecryptMessage(in packet, readKey, out Discv5Message decodedMessage))
        {
            message = decodedMessage;
            return true;
        }

        message = null;
        return false;
    }

    private async Task HandleHandshake(IPEndPoint endpoint, Packet packet, CancellationToken token)
    {
        if (!PacketCodec.TryGetSourceNodeId(in packet, out ValueHash256 nodeId))
        {
            if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 handshake packet from {endpoint}; source node id missing.");
            return;
        }

        ChallengeKey challengeKey = new(nodeId, endpoint);
        if (!_sentChallenges.TryRemove(challengeKey, out SentChallenge sentChallenge))
        {
            if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 handshake packet from {endpoint}; matching challenge missing.");
            return;
        }

        if (IsExpired(sentChallenge, Environment.TickCount64))
        {
            if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 handshake packet from {endpoint}; matching challenge expired.");
            return;
        }

        TryGetKnownRecord(nodeId, out NodeRecord? knownRecord);
        if (!PacketCodec.TryDecode(sentChallenge.Packet, nodeId.Bytes, out Packet challengePacket))
        {
            if (_logger.IsTrace) _logger.Trace($"Unable to decode matching discv5 WHOAREYOU challenge for {endpoint}.");
            return;
        }

        Session session;
        Discv5Message message;
        NodeRecord? nodeRecord;
        using (challengePacket)
        using (Challenge challenge = packetCodec.DecodeWhoAreYou(in challengePacket))
        {
            if (!packetCodec.TryDecryptHandshake(in packet, challenge, knownRecord, out session, out message, out nodeRecord))
            {
                if (_logger.IsTrace) _logger.Trace($"Unable to decrypt discv5 handshake packet from {endpoint}.");
                return;
            }
        }

        await HandleHandshakeMessage(endpoint, nodeId, session, message, nodeRecord, knownRecord, token);
    }

    private async Task SendWhoAreYou(IPEndPoint endpoint, Packet requestPacket, ValueHash256 nodeId, CancellationToken token)
    {
        ChallengeKey challengeKey = new(nodeId, endpoint);
        long now = Environment.TickCount64;
        if (_sentChallenges.TryGet(challengeKey, out SentChallenge existingChallenge) && !IsExpired(existingChallenge, now))
        {
            if (_logger.IsTrace) _logger.Trace($"Resending discv5 WHOAREYOU challenge to {endpoint}.");
            await discoveryHandler.SendAsync(existingChallenge.Packet, endpoint, token);
            return;
        }

        if (!TryAcceptChallenge(endpoint))
        {
            if (_logger.IsDebug) _logger.Debug($"Rate limiting discv5 WHOAREYOU challenge to {endpoint}.");
            return;
        }

        ulong enrSequence = TryGetKnownRecord(nodeId, out NodeRecord? record) ? record.EnrSequence : 0UL;
        byte[] packet = packetCodec.EncodeWhoAreYou(nodeId.Bytes, requestPacket.Nonce.Span, enrSequence);
        SetSentChallenge(challengeKey, packet);
        if (_logger.IsTrace) _logger.Trace($"Sending discv5 WHOAREYOU challenge to {endpoint}, known ENR seq: {enrSequence}, bytes: {packet.Length}.");
        await discoveryHandler.SendAsync(packet, endpoint, token);
    }

    private async Task HandleHandshakeMessage(
        IPEndPoint endpoint,
        ValueHash256 nodeId,
        Session session,
        Discv5Message message,
        NodeRecord? nodeRecord,
        NodeRecord? knownRecord,
        CancellationToken token)
    {
        bool sessionStored = false;
        try
        {
            NodeRecord? messageRecord = knownRecord;
            if (nodeRecord is not null)
            {
                if (!HasExpectedNodeId(nodeRecord, nodeId))
                {
                    if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 handshake ENR from {endpoint}; ENR node id does not match packet source.");
                    return;
                }

                if (IsAcceptableNodeRecord(nodeRecord, nodeId, endpoint.Address.IsLoopbackOrPrivateOrLinkLocal, recordFilter))
                {
                    TrySetKnownRecord(nodeId, nodeRecord, out NodeRecord currentRecord);
                    messageRecord = currentRecord;
                }
            }

            SetSession(new SessionKey(nodeId, endpoint), session);
            sessionStored = true;
            if (_logger.IsTrace) _logger.Trace($"Received discv5 handshake message {message.MessageType} {message.RequestId} from {endpoint}, ENR included: {nodeRecord is not null}.");
            await HandleMessage(session.RemotePublicKey, endpoint, message, token, messageRecord);
        }
        finally
        {
            if (!sessionStored)
            {
                session.Dispose();
            }

            message.Dispose();
        }
    }

    private async Task HandleMessage(PublicKey remotePublicKey, IPEndPoint endpoint, Discv5Message message, CancellationToken token, NodeRecord? nodeRecord = null)
    {
        ValueHash256 remoteNodeId = remotePublicKey.Hash.ValueHash256;
        Node remoteNode = new(remotePublicKey, endpoint)
        {
            Enr = GetKnownEnr(remoteNodeId, nodeRecord)
        };
        if (HandleResponse(remoteNodeId, message))
        {
            if (_logger.IsTrace) _logger.Trace($"Handled discv5 response {message.MessageType} {message.RequestId} from {endpoint}.");
            kademlia.Value.AddOrRefresh(remoteNode);
            return;
        }

        if (_logger.IsTrace) _logger.Trace($"Handling discv5 request {message.MessageType} {message.RequestId} from {endpoint}.");
        switch (message)
        {
            case PingMsg ping:
                using (PongMsg pong = new(ping.RequestId, (await nodeRecordProvider.GetCurrentAsync(token)).EnrSequence, endpoint.Address, endpoint.Port))
                {
                    await SendResponse(remoteNode, pong, token);
                }

                kademlia.Value.AddOrRefresh(remoteNode);
                if (!string.IsNullOrEmpty(remoteNode.Enr))
                {
                    StartEndpointCheck(remoteNode, token);
                }
                break;
            case FindNodeMsg findNode:
                await HandleFindNode(remoteNode, findNode, token);
                kademlia.Value.AddOrRefresh(remoteNode);
                break;
            case TopicQueryMsg topicQuery:
                await HandleTopicQuery(remoteNode, topicQuery, token);
                kademlia.Value.AddOrRefresh(remoteNode);
                break;
            case RegTopicMsg regTopic:
                await HandleRegTopic(remoteNode, regTopic, token);
                kademlia.Value.AddOrRefresh(remoteNode);
                break;
            case TalkReqMsg talkReq:
                using (TalkRespMsg talkResp = new(talkReq.RequestId, ReadOnlyMemory<byte>.Empty))
                {
                    await SendResponse(remoteNode, talkResp, token);
                }

                break;
        }
    }

    private async Task HandleTopicQuery(Node remoteNode, TopicQueryMsg topicQuery, CancellationToken token)
    {
        NodeRecord selfRecord = await nodeRecordProvider.GetCurrentAsync(token);
        NodeRecord[] advertiserRecords = GetTopicAdvertisementRecords(topicQuery.Topic, remoteNode);
        NodeRecord[] auxiliaryRecords = GetTopicAuxiliaryRecords(topicQuery.Topic, topicQuery.Distances, remoteNode, selfRecord);
        int topicNodesMessages = Math.Max(1, GetMessageCount(advertiserRecords.Length, MaxEnrsPerTopicNodesMessage));
        int total = topicNodesMessages + GetMessageCount(auxiliaryRecords.Length, MaxEnrsPerNodesMessage);

        if (advertiserRecords.Length == 0)
        {
            using TopicNodesMsg emptyResponse = new(topicQuery.RequestId, total, []);
            await SendResponse(remoteNode, emptyResponse, token);
        }
        else
        {
            for (int i = 0; i < advertiserRecords.Length; i += MaxEnrsPerTopicNodesMessage)
            {
                int count = Math.Min(MaxEnrsPerTopicNodesMessage, advertiserRecords.Length - i);
                ArraySegment<NodeRecord> chunk = new(advertiserRecords, i, count);
                using TopicNodesMsg topicNodes = new(topicQuery.RequestId, total, chunk);
                await SendResponse(remoteNode, topicNodes, token);
            }
        }

        await SendNodesMessages(remoteNode, topicQuery.RequestId, total, auxiliaryRecords, token);
    }

    private async Task HandleRegTopic(Node remoteNode, RegTopicMsg regTopic, CancellationToken token)
    {
        if (!HasExpectedNodeId(regTopic.Record, remoteNode.Id.Hash) ||
            !HasSupportedTopicDiscovery(regTopic.Record) ||
            !IsAcceptableTopicAdvertiserRecord(regTopic.Record, remoteNode.Id.Hash, remoteNode.Address.Address.IsLoopbackOrPrivateOrLinkLocal, recordFilter))
        {
            if (_logger.IsTrace) _logger.Trace($"Ignoring discv5 REGTOPIC {regTopic.RequestId} from {remoteNode:s}; advertised ENR is not acceptable.");
            using RegConfirmationMsg retryConfirmation = new(regTopic.RequestId, 1, CreateTopicRegistrationTicket(regTopic.Topic, remoteNode.Id.Hash, regTopic.Record, Environment.TickCount64), TopicRegistrationRetryWaitMilliseconds);
            await SendResponse(remoteNode, retryConfirmation, token);
            return;
        }

        long now = Environment.TickCount64;
        TopicRegistrationDecision decision = ProcessTopicRegistration(regTopic.Topic, remoteNode.Id.Hash, regTopic.Record, regTopic.Ticket, now);
        NodeRecord[] auxiliaryRecords = [];
        int total = 1;
        if (decision.IsAdmitted)
        {
            NodeRecord selfRecord = await nodeRecordProvider.GetCurrentAsync(token);
            auxiliaryRecords = GetTopicAuxiliaryRecords(regTopic.Topic, regTopic.Distances, remoteNode, selfRecord);
            total += GetMessageCount(auxiliaryRecords.Length, MaxEnrsPerNodesMessage);
        }

        ReadOnlyMemory<byte> ticket = decision.IsAdmitted ? ReadOnlyMemory<byte>.Empty : CreateTopicRegistrationTicket(regTopic.Topic, remoteNode.Id.Hash, regTopic.Record, decision.TicketCreatedAtMilliseconds);
        if (!decision.IsAdmitted && _logger.IsTrace) _logger.Trace($"Deferring discv5 REGTOPIC {regTopic.RequestId} from {remoteNode:s} for {decision.WaitTimeMilliseconds}ms.");

        using RegConfirmationMsg regConfirmation = new(regTopic.RequestId, decision.IsAdmitted ? total : 1, ticket, decision.WaitTimeMilliseconds);
        await SendResponse(remoteNode, regConfirmation, token);
        if (decision.IsAdmitted)
        {
            await SendNodesMessages(remoteNode, regTopic.RequestId, total, auxiliaryRecords, token);
        }
    }

    private async Task SendNodesMessages(Node receiver, RequestId requestId, int total, NodeRecord[] records, CancellationToken token)
    {
        for (int i = 0; i < records.Length; i += MaxEnrsPerNodesMessage)
        {
            int count = Math.Min(MaxEnrsPerNodesMessage, records.Length - i);
            ArraySegment<NodeRecord> chunk = new(records, i, count);
            using NodesMsg nodes = new(requestId, total, chunk);
            await SendResponse(receiver, nodes, token);
        }
    }

    private string? GetKnownEnr(ValueHash256 nodeId, NodeRecord? nodeRecord)
        => nodeRecord?.EnrString ?? (_knownRecords.TryGet(nodeId, out NodeRecord? knownRecord) ? knownRecord.EnrString : null);

    private bool HandleResponse(ValueHash256 nodeId, Discv5Message message)
    {
        ResponseKey responseKey = new(nodeId, message.RequestId, message.MessageType);
        return _responseHandlers.TryGet(responseKey, out IResponseHandler? handler) && handler.Handle(message);
    }

    private async Task HandleFindNode(Node remoteNode, FindNodeMsg findNode, CancellationToken token)
    {
        NodeRecord selfRecord = await nodeRecordProvider.GetCurrentAsync(token);
        NodeRecord[] records = GetFindNodeRecords(findNode.Distances, remoteNode, selfRecord);
        if (records.Length == 0)
        {
            using NodesMsg emptyResponse = new(findNode.RequestId, 1, []);
            await SendResponse(remoteNode, emptyResponse, token);
            return;
        }

        int total = (records.Length + MaxEnrsPerNodesMessage - 1) / MaxEnrsPerNodesMessage;
        for (int i = 0; i < records.Length; i += MaxEnrsPerNodesMessage)
        {
            int count = Math.Min(MaxEnrsPerNodesMessage, records.Length - i);
            ArraySegment<NodeRecord> chunk = new(records, i, count);
            using NodesMsg nodes = new(findNode.RequestId, total, chunk);
            await SendResponse(remoteNode, nodes, token);
        }
    }

    private NodeRecord[] GetFindNodeRecords(Distances distances, Node requester, NodeRecord selfRecord)
    {
        using PooledSet<Hash256> seen = new(MaxFindNodeRecords);
        ArrayPoolListRef<NodeRecord> result = new(MaxFindNodeRecords);
        try
        {
            bool allowNonRoutableRelays = requester.Address.Address.IsLoopbackOrPrivateOrLinkLocal;
            bool includedSelf = false;
            for (int i = 0; i < distances.Count && result.Count < MaxFindNodeRecords; i++)
            {
                int distance = distances[i];
                if (distance < 0 || distance > _distance.MaxDistance)
                {
                    continue;
                }

                if (distance == 0)
                {
                    if (!includedSelf)
                    {
                        result.Add(selfRecord);
                        includedSelf = true;
                    }

                    continue;
                }

                AddFindNodeRecordsAtDistance(distance, requester, allowNonRoutableRelays, seen, ref result);
            }

            return result.Count == 0 ? [] : result.ToArray();
        }
        finally
        {
            result.Dispose();
        }
    }

    private void AddFindNodeRecordsAtDistance(
        int distance,
        Node requester,
        bool allowNonRoutableRelays,
        PooledSet<Hash256> seen,
        ref ArrayPoolListRef<NodeRecord> result)
    {
        Node[] nodes = kademlia.Value.GetAllAtDistance(distance);
        Hash256 requesterHash = requester.IdHash;
        for (int i = 0; i < nodes.Length && result.Count < MaxFindNodeRecords; i++)
        {
            Node node = nodes[i];

            if (node.IdHash.Equals(requesterHash) || string.IsNullOrEmpty(node.Enr) || !seen.Add(node.Id.Hash))
            {
                continue;
            }

            NodeRecord? record = GetFindNodeRecord(node, allowNonRoutableRelays);
            if (record is not null)
            {
                result.Add(record);
            }
        }
    }

    private NodeRecord? GetFindNodeRecord(Node node, bool allowNonRoutableRelays)
    {
        if (TryGetKnownRecord(node.Id.Hash, out NodeRecord? knownRecord))
        {
            return IsAcceptableNodeRecord(knownRecord, node.Id.Hash, allowNonRoutableRelays, recordFilter) ? knownRecord : null;
        }

        try
        {
            NodeRecord record = NodeRecord.FromEnrString(node.Enr);
            return IsAcceptableNodeRecord(record, node.Id.Hash, allowNonRoutableRelays, recordFilter) ? record : null;
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Unable to parse discv5 FINDNODE ENR for {node}: {e}");
            return null;
        }
    }

    private TopicRegistrationDecision ProcessTopicRegistration(Hash256 topic, ValueHash256 nodeId, NodeRecord record, ReadOnlySpan<byte> ticket, long now)
    {
        lock (_topicAdvertisementsLock)
        {
            RemoveExpiredTopicAdvertisements(now);
            if (TryRefreshTopicAdvertisement(topic, nodeId, record, now))
            {
                return new TopicRegistrationDecision(true, TopicAdvertisementLifetimeMilliseconds, now);
            }

            bool hasValidTicket = TryReadTopicRegistrationTicket(ticket, topic, nodeId, record, now, out long ticketCreatedAtMilliseconds);
            long nextTicketCreatedAtMilliseconds = hasValidTicket ? ticketCreatedAtMilliseconds : now;
            long waitedMilliseconds = hasValidTicket ? Math.Max(0, now - ticketCreatedAtMilliseconds) : 0;
            long requiredWaitMilliseconds = CalculateTopicRegistrationWaitMilliseconds(topic, record);
            long remainingWaitMilliseconds = Math.Max(0, requiredWaitMilliseconds - waitedMilliseconds);
            if (hasValidTicket &&
                remainingWaitMilliseconds == 0 &&
                AddTopicAdvertisement(topic, nodeId, record, allowEviction: true, now))
            {
                return new TopicRegistrationDecision(true, TopicAdvertisementLifetimeMilliseconds, nextTicketCreatedAtMilliseconds);
            }

            long retryWaitMilliseconds = Math.Min(
                TopicAdvertisementLifetimeMilliseconds,
                Math.Max(remainingWaitMilliseconds, TopicRegistrationRetryWaitMilliseconds));
            return new TopicRegistrationDecision(false, retryWaitMilliseconds, nextTicketCreatedAtMilliseconds);
        }
    }

    private bool TryRefreshTopicAdvertisement(Hash256 topic, ValueHash256 nodeId, NodeRecord record, long now)
    {
        if (!_topicAdvertisements.TryGetValue(topic, out List<TopicAdvertisement>? advertisements))
        {
            return false;
        }

        long expiresAt = now + TopicAdvertisementLifetimeMilliseconds;
        for (int i = 0; i < advertisements.Count; i++)
        {
            if (advertisements[i].NodeId == nodeId)
            {
                advertisements[i] = new TopicAdvertisement(nodeId, record, expiresAt);
                return true;
            }
        }

        return false;
    }

    private bool AddTopicAdvertisement(Hash256 topic, ValueHash256 nodeId, NodeRecord record, bool allowEviction, long now)
    {
        long expiresAt = now + TopicAdvertisementLifetimeMilliseconds;
        if (!_topicAdvertisements.TryGetValue(topic, out List<TopicAdvertisement>? advertisements))
        {
            if (GetTopicAdvertisementCount() >= MaxTopicAdvertisements)
            {
                if (!allowEviction || !RemoveOldestTopicAdvertisement())
                {
                    return false;
                }
            }

            advertisements = [];
            _topicAdvertisements.Add(topic, advertisements);
        }

        if (GetTopicAdvertisementCount() >= MaxTopicAdvertisements)
        {
            if (!allowEviction || !RemoveOldestTopicAdvertisement())
            {
                return false;
            }

            _topicAdvertisements.TryAdd(topic, advertisements);
        }

        advertisements.Add(new TopicAdvertisement(nodeId, record, expiresAt));
        return true;
    }

    private long CalculateTopicRegistrationWaitMilliseconds(Hash256 topic, NodeRecord record)
    {
        int advertisementCount = GetTopicAdvertisementCount();
        if (advertisementCount >= MaxTopicAdvertisements)
        {
            return TopicAdvertisementLifetimeMilliseconds;
        }

        double occupancyRatio = (double)advertisementCount / MaxTopicAdvertisements;
        double occupancyFactor = 1d / Math.Pow(1d - occupancyRatio, TopicRegistrationOccupancyExponent);
        double serviceShare = advertisementCount == 0 || !_topicAdvertisements.TryGetValue(topic, out List<TopicAdvertisement>? sameTopicAdvertisements)
            ? 0d
            : (double)sameTopicAdvertisements.Count / advertisementCount;
        double ipSimilarityScore = CalculateIpSimilarityScore(record, advertisementCount);
        double waitMilliseconds = TopicAdvertisementLifetimeMilliseconds * occupancyFactor * (serviceShare + ipSimilarityScore + TopicRegistrationSafetyConstant);
        if (!double.IsFinite(waitMilliseconds))
        {
            return TopicAdvertisementLifetimeMilliseconds;
        }

        return Math.Clamp((long)Math.Ceiling(waitMilliseconds), 1, TopicAdvertisementLifetimeMilliseconds);
    }

    private double CalculateIpSimilarityScore(NodeRecord record, int advertisementCount)
    {
        if (advertisementCount == 0 ||
            !TryGetDiscoveryAddress(record, out IPAddress? address))
        {
            return 0d;
        }

        int bitCount = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        Span<byte> addressBytes = stackalloc byte[16];
        if (!address.TryWriteBytes(addressBytes, out int addressLength))
        {
            return 0d;
        }

        double score = 0d;
        int comparableAddresses = 0;
        Span<byte> existingBytes = stackalloc byte[16];
        foreach (List<TopicAdvertisement> advertisements in _topicAdvertisements.Values)
        {
            for (int i = 0; i < advertisements.Count; i++)
            {
                if (!TryGetDiscoveryAddress(advertisements[i].Record, out IPAddress? existingAddress) ||
                    existingAddress.AddressFamily != address.AddressFamily)
                {
                    continue;
                }

                if (!existingAddress.TryWriteBytes(existingBytes, out int existingLength) ||
                    existingLength != addressLength)
                {
                    continue;
                }

                comparableAddresses++;
                score += (double)CountCommonPrefixBits(addressBytes[..addressLength], existingBytes[..existingLength]) / bitCount;
            }
        }

        return comparableAddresses == 0 ? 0d : Math.Min(score / comparableAddresses, 1d);
    }

    private static bool TryGetDiscoveryAddress(NodeRecord record, [NotNullWhen(true)] out IPAddress? address)
    {
        address = record.GetObj<IPAddress>(EnrContentKey.Ip) ?? record.GetObj<IPAddress>(EnrContentKey.Ip6);
        return address is not null;
    }

    private static int CountCommonPrefixBits(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int length = Math.Min(left.Length, right.Length);
        int commonBits = 0;
        for (int i = 0; i < length; i++)
        {
            int diff = left[i] ^ right[i];
            if (diff == 0)
            {
                commonBits += 8;
                continue;
            }

            return commonBits + BitOperations.LeadingZeroCount((uint)diff) - 24;
        }

        return commonBits;
    }

    private bool RemoveOldestTopicAdvertisement()
    {
        Hash256? oldestTopic = null;
        int oldestIndex = -1;
        long oldestExpiresAt = long.MaxValue;
        foreach ((Hash256 topic, List<TopicAdvertisement> advertisements) in _topicAdvertisements)
        {
            for (int i = 0; i < advertisements.Count; i++)
            {
                if (advertisements[i].ExpiresAtMilliseconds < oldestExpiresAt)
                {
                    oldestTopic = topic;
                    oldestIndex = i;
                    oldestExpiresAt = advertisements[i].ExpiresAtMilliseconds;
                }
            }
        }

        if (oldestTopic is not { } topicToRemove || oldestIndex < 0)
        {
            return false;
        }

        List<TopicAdvertisement> advertisementsToRemove = _topicAdvertisements[topicToRemove];
        advertisementsToRemove.RemoveAt(oldestIndex);
        if (advertisementsToRemove.Count == 0)
        {
            _topicAdvertisements.Remove(topicToRemove);
        }

        return true;
    }

    private NodeRecord[] GetTopicAdvertisementRecords(Hash256 topic, Node requester)
    {
        lock (_topicAdvertisementsLock)
        {
            RemoveExpiredTopicAdvertisements(Environment.TickCount64);
            if (!_topicAdvertisements.TryGetValue(topic, out List<TopicAdvertisement>? advertisements) || advertisements.Count == 0)
            {
                return [];
            }

            bool allowNonRoutableRelays = requester.Address.Address.IsLoopbackOrPrivateOrLinkLocal;
            ArrayPoolListRef<NodeRecord> result = new(MaxTopicAdvertisementsPerResponse);
            try
            {
                int eligibleCount = 0;
                for (int i = 0; i < advertisements.Count; i++)
                {
                    TopicAdvertisement advertisement = advertisements[i];
                    if (IsAcceptableTopicAdvertiserRecord(advertisement.Record, advertisement.NodeId, allowNonRoutableRelays, recordFilter))
                    {
                        eligibleCount++;
                        if (result.Count < MaxTopicAdvertisementsPerResponse)
                        {
                            result.Add(advertisement.Record);
                            continue;
                        }

                        int replacementIndex = cryptoRandom.NextInt(eligibleCount);
                        if (replacementIndex < MaxTopicAdvertisementsPerResponse)
                        {
                            result[replacementIndex] = advertisement.Record;
                        }
                    }
                }

                return result.Count == 0 ? [] : result.ToArray();
            }
            finally
            {
                result.Dispose();
            }
        }
    }

    private NodeRecord[] GetTopicAuxiliaryRecords(Hash256 topic, Distances distances, Node requester, NodeRecord selfRecord)
    {
        if (distances.Count == 0)
        {
            return [];
        }

        Span<bool> requestedDistances = stackalloc bool[_distance.MaxDistance + 1];
        int requestedDistanceCount = 0;
        for (int i = 0; i < distances.Count; i++)
        {
            int distance = distances[i];
            if (distance <= 0 || distance > _distance.MaxDistance || requestedDistances[distance])
            {
                continue;
            }

            requestedDistances[distance] = true;
            requestedDistanceCount++;
        }

        if (requestedDistanceCount == 0)
        {
            return [];
        }

        NodeRecord?[] recordsByDistance = new NodeRecord?[_distance.MaxDistance + 1];
        int[] candidateCountsByDistance = new int[_distance.MaxDistance + 1];
        using PooledSet<Hash256> seen = new(MaxTopicAuxiliaryRecords);
        bool allowNonRoutableRelays = requester.Address.Address.IsLoopbackOrPrivateOrLinkLocal;
        int selectedDistanceCount = 0;

        TrySelectTopicAuxiliaryRecord(selfRecord, topic, requestedDistances, requester.Id.Hash, allowNonRoutableRelays, seen, recordsByDistance, candidateCountsByDistance, ref selectedDistanceCount);

        TopicServiceNode[] serviceNodes = GetTopicServiceNodeEntries(topic);
        for (int i = 0; i < serviceNodes.Length; i++)
        {
            TrySelectTopicAuxiliaryRecord(serviceNodes[i].Record, topic, requestedDistances, requester.Id.Hash, allowNonRoutableRelays, seen, recordsByDistance, candidateCountsByDistance, ref selectedDistanceCount);
        }

        foreach (Node node in kademlia.Value.IterateNodes())
        {
            NodeRecord? record = GetFindNodeRecord(node, allowNonRoutableRelays);
            if (record is not null)
            {
                TrySelectTopicAuxiliaryRecord(record, topic, requestedDistances, requester.Id.Hash, allowNonRoutableRelays, seen, recordsByDistance, candidateCountsByDistance, ref selectedDistanceCount);
            }
        }

        if (selectedDistanceCount == 0)
        {
            return [];
        }

        ArrayPoolListRef<NodeRecord> result = new(Math.Min(MaxTopicAuxiliaryRecords, selectedDistanceCount));
        try
        {
            for (int i = 1; i < recordsByDistance.Length && result.Count < MaxTopicAuxiliaryRecords; i++)
            {
                if (recordsByDistance[i] is { } record)
                {
                    result.Add(record);
                }
            }

            return result.Count == 0 ? [] : result.ToArray();
        }
        finally
        {
            result.Dispose();
        }
    }

    private bool TrySelectTopicAuxiliaryRecord(
        NodeRecord record,
        Hash256 topic,
        ReadOnlySpan<bool> requestedDistances,
        Hash256 requesterHash,
        bool allowNonRoutableRelays,
        PooledSet<Hash256> seen,
        NodeRecord?[] recordsByDistance,
        int[] candidateCountsByDistance,
        ref int selectedDistanceCount)
    {
        if (!HasSupportedTopicDiscovery(record) ||
            recordFilter.Excludes(record) ||
            !Node.TryFromDiscoveryEnr(record, out Node? node) ||
            node.Id.Hash == requesterHash ||
            !DiscoveryV5App.IsDiscoveryAddressAcceptable(node.Address.Address, allowNonRoutableRelays) ||
            !seen.Add(node.Id.Hash))
        {
            return false;
        }

        int distance = _distance.CalculateLogDistance(topic, node.Id.Hash);
        if (distance <= 0 ||
            distance >= requestedDistances.Length ||
            !requestedDistances[distance])
        {
            return false;
        }

        int candidateCount = ++candidateCountsByDistance[distance];
        if (recordsByDistance[distance] is null)
        {
            selectedDistanceCount++;
            recordsByDistance[distance] = record;
            return true;
        }

        if (cryptoRandom.NextInt(candidateCount) == 0)
        {
            recordsByDistance[distance] = record;
        }

        return true;
    }

    private void AddTopicServiceNodes(Hash256 topic, Node[] nodes)
    {
        if (nodes.Length == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        long expiresAt = now + TopicServiceNodeLifetimeMilliseconds;
        lock (_topicServiceTablesLock)
        {
            RemoveExpiredTopicServiceNodes(now);
            if (!_topicServiceTables.TryGetValue(topic, out List<TopicServiceNode>? serviceNodes))
            {
                serviceNodes = [];
                _topicServiceTables.Add(topic, serviceNodes);
            }

            for (int i = 0; i < nodes.Length; i++)
            {
                Node node = nodes[i];
                if (string.IsNullOrEmpty(node.Enr))
                {
                    continue;
                }

                try
                {
                    NodeRecord record = NodeRecord.FromEnrString(node.Enr);
                    if (!HasSupportedTopicDiscovery(record) ||
                        !IsAcceptableNodeRecord(record, node.Id.Hash, node.Address.Address.IsLoopbackOrPrivateOrLinkLocal, recordFilter))
                    {
                        continue;
                    }

                    AddTopicServiceNode(topic, serviceNodes, node.Id.Hash, record, expiresAt);
                }
                catch (Exception e)
                {
                    if (_logger.IsTrace) _logger.Trace($"Unable to parse discv5 topic auxiliary ENR for {node}: {e}");
                }
            }
        }
    }

    private void AddTopicServiceNode(Hash256 topic, List<TopicServiceNode> serviceNodes, ValueHash256 nodeId, NodeRecord record, long expiresAt)
    {
        for (int i = 0; i < serviceNodes.Count; i++)
        {
            if (serviceNodes[i].NodeId == nodeId)
            {
                serviceNodes[i] = new TopicServiceNode(nodeId, record, expiresAt);
                return;
            }
        }

        if (GetTopicServiceNodeCount() >= MaxTopicServiceNodes)
        {
            RemoveOldestTopicServiceNode();
            _topicServiceTables.TryAdd(topic, serviceNodes);
        }

        serviceNodes.Add(new TopicServiceNode(nodeId, record, expiresAt));
    }

    private TopicServiceNode[] GetTopicServiceNodeEntries(Hash256 topic)
    {
        lock (_topicServiceTablesLock)
        {
            RemoveExpiredTopicServiceNodes(Environment.TickCount64);
            return _topicServiceTables.TryGetValue(topic, out List<TopicServiceNode>? serviceNodes) && serviceNodes.Count != 0
                ? serviceNodes.ToArray()
                : [];
        }
    }

    private int GetTopicServiceNodeCount()
    {
        int count = 0;
        foreach (List<TopicServiceNode> serviceNodes in _topicServiceTables.Values)
        {
            count += serviceNodes.Count;
        }

        return count;
    }

    private void RemoveExpiredTopicServiceNodes(long now)
    {
        foreach (Hash256 topic in _topicServiceTables.Keys.ToArray())
        {
            List<TopicServiceNode> serviceNodes = _topicServiceTables[topic];
            for (int i = serviceNodes.Count - 1; i >= 0; i--)
            {
                if (serviceNodes[i].ExpiresAtMilliseconds - now <= 0)
                {
                    serviceNodes.RemoveAt(i);
                }
            }

            if (serviceNodes.Count == 0)
            {
                _topicServiceTables.Remove(topic);
            }
        }
    }

    private void RemoveOldestTopicServiceNode()
    {
        Hash256? oldestTopic = null;
        int oldestIndex = -1;
        long oldestExpiresAt = long.MaxValue;
        foreach ((Hash256 topic, List<TopicServiceNode> serviceNodes) in _topicServiceTables)
        {
            for (int i = 0; i < serviceNodes.Count; i++)
            {
                if (serviceNodes[i].ExpiresAtMilliseconds < oldestExpiresAt)
                {
                    oldestTopic = topic;
                    oldestIndex = i;
                    oldestExpiresAt = serviceNodes[i].ExpiresAtMilliseconds;
                }
            }
        }

        if (oldestTopic is { } topicToRemove && oldestIndex >= 0)
        {
            List<TopicServiceNode> serviceNodes = _topicServiceTables[topicToRemove];
            serviceNodes.RemoveAt(oldestIndex);
            if (serviceNodes.Count == 0)
            {
                _topicServiceTables.Remove(topicToRemove);
            }
        }
    }

    private int GetTopicAdvertisementCount()
    {
        int count = 0;
        foreach (List<TopicAdvertisement> advertisements in _topicAdvertisements.Values)
        {
            count += advertisements.Count;
        }

        return count;
    }

    private void RemoveExpiredTopicAdvertisements(long now)
    {
        foreach (Hash256 topic in _topicAdvertisements.Keys.ToArray())
        {
            List<TopicAdvertisement> advertisements = _topicAdvertisements[topic];
            for (int i = advertisements.Count - 1; i >= 0; i--)
            {
                if (advertisements[i].ExpiresAtMilliseconds - now <= 0)
                {
                    advertisements.RemoveAt(i);
                }
            }

            if (advertisements.Count == 0)
            {
                _topicAdvertisements.Remove(topic);
            }
        }
    }

    private void RegisterKnownRecord(Node node)
    {
        if (string.IsNullOrEmpty(node.Enr))
        {
            return;
        }

        ValueHash256 nodeId = node.Id.Hash.ValueHash256;
        if (TryGetKnownRecord(nodeId, out NodeRecord? knownRecord) &&
            knownRecord.EnrString == node.Enr)
        {
            return;
        }

        try
        {
            NodeRecord record = NodeRecord.FromEnrString(node.Enr);
            if (IsAcceptableNodeRecord(record, node.Id.Hash, node.Address.Address.IsLoopbackOrPrivateOrLinkLocal, recordFilter))
            {
                TrySetKnownRecord(node.Id.Hash, record, out _);
            }
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Unable to parse known discv5 ENR for {node}: {e}");
        }
    }

    [SkipLocalsInit]
    internal Distances GetLookupDistances(Node receiver, PublicKey target)
    {
        int distance = _distance.CalculateLogDistance(receiver.Id.Hash, target.Hash);

        Span<int> distances = stackalloc int[3];
        distances[0] = distance;
        int count = 1;
        if (distance > 0)
        {
            distances[count++] = distance - 1;
        }

        if (distance < _distance.MaxDistance)
        {
            distances[count++] = distance + 1;
        }

        return new Distances(distances[..count]);
    }

    [SkipLocalsInit]
    private Distances CreateTopicDistances(IEnumerable<int> distances)
    {
        Span<int> validatedDistances = stackalloc int[Distances.MaxCount];
        int count = 0;

        foreach (int distance in distances)
        {
            if (distance <= 0 || distance > _distance.MaxDistance)
            {
                throw new ArgumentOutOfRangeException(nameof(distances), distance, $"Topic distance must be between 1 and {_distance.MaxDistance}.");
            }

            if (count >= Distances.MaxCount)
            {
                throw new ArgumentOutOfRangeException(nameof(distances), count + 1, $"Topic distance count must be between 0 and {Distances.MaxCount}.");
            }

            validatedDistances[count++] = distance;
        }

        return new Distances(validatedDistances[..count]);
    }

    [SkipLocalsInit]
    private static string FormatDistances(Distances distances)
    {
        if (distances.Count > 3)
        {
            return string.Join(",", distances);
        }

        Span<char> chars = stackalloc char[16];
        int position = 0;
        for (int i = 0; i < distances.Count; i++)
        {
            if (i > 0)
            {
                chars[position++] = ',';
            }

            if (!distances[i].TryFormat(chars[position..], out int written))
            {
                return string.Join(",", distances);
            }

            position += written;
        }

        return chars[..position].ToString();
    }

    [SkipLocalsInit]
    private RequestId CreateRequestId()
    {
        Span<byte> requestId = stackalloc byte[sizeof(ulong)];
        cryptoRandom.GenerateRandomBytes(requestId);
        int start = 0;
        while (start < requestId.Length && requestId[start] == 0)
        {
            start++;
        }

        return RequestId.From(requestId[start..]);
    }

    private bool TryGetSession(SessionKey sessionKey, [NotNullWhen(true)] out Session? session) => _sessions.TryGet(sessionKey, out session);

    private void SetSession(SessionKey sessionKey, Session session)
        => _sessions.Set(sessionKey, session);

    private bool TryGetKnownRecord(ValueHash256 nodeId, [NotNullWhen(true)] out NodeRecord? record) => _knownRecords.TryGet(nodeId, out record);

    internal bool TrySetKnownRecord(ValueHash256 nodeId, NodeRecord record, out NodeRecord currentRecord)
    {
        lock (_knownRecordsLock)
        {
            if (_knownRecords.TryGet(nodeId, out NodeRecord? knownRecord) && knownRecord.EnrSequence >= record.EnrSequence)
            {
                currentRecord = knownRecord;
                return false;
            }

            _knownRecords.Set(nodeId, record);
            currentRecord = record;
            return true;
        }
    }

    internal static bool IsAcceptableNodeRecord(NodeRecord record, ValueHash256 expectedNodeId, bool allowNonRoutable, IDiscv5RecordFilter recordFilter)
        => !recordFilter.Excludes(record) &&
            Node.TryFromDiscoveryEnr(record, out Node? node) &&
            node.Id.Hash == expectedNodeId &&
            DiscoveryV5App.IsDiscoveryAddressAcceptable(node.Address.Address, allowNonRoutable);

    private static bool IsAcceptableTopicAdvertiserRecord(NodeRecord record, ValueHash256 expectedNodeId, bool allowNonRoutable, IDiscv5RecordFilter recordFilter)
        => !recordFilter.Excludes(record) &&
            Node.TryFromEnr(record, out Node? node) &&
            node.Id.Hash == expectedNodeId &&
            DiscoveryV5App.IsDiscoveryAddressAcceptable(node.Address.Address, allowNonRoutable);

    internal static bool HasExpectedNodeId(NodeRecord record, ValueHash256 expectedNodeId)
        => record.GetObj<CompressedPublicKey>(EnrContentKey.SecP256k1)?.Decompress().Hash == expectedNodeId;

    internal static bool HasSupportedTopicDiscovery(NodeRecord record)
        => record.GetValue<int>(EnrContentKey.TopicDiscovery) == TopicDiscoveryEntry.SupportedVersion;

    private bool HasSupportedTopicDiscovery(Node node)
        => TryGetKnownRecord(node.Id.Hash, out NodeRecord? record) && HasSupportedTopicDiscovery(record);

    private void SetSentChallenge(ChallengeKey challengeKey, byte[] packet)
    {
        long now = Environment.TickCount64;
        TryTrimExpiredChallenges(now);
        _sentChallenges.Set(challengeKey, new SentChallenge(packet, now));
        lock (_sentChallengeExpiriesLock)
        {
            _sentChallengeExpiries.Enqueue(new SentChallengeExpiry(challengeKey, now));
        }
    }

    private void TryTrimExpiredChallenges(long now)
    {
        long lastTrim = Volatile.Read(ref _lastSentChallengeTrimMilliseconds);
        if (now - lastTrim <= SentChallengeTtlMilliseconds ||
            Interlocked.CompareExchange(ref _lastSentChallengeTrimMilliseconds, now, lastTrim) != lastTrim)
        {
            return;
        }

        TrimExpiredChallenges(now);
    }

    private void TrimExpiredChallenges(long now)
    {
        lock (_sentChallengeExpiriesLock)
        {
            while (_sentChallengeExpiries.TryPeek(out SentChallengeExpiry expiry) &&
                   now - expiry.CreatedAtMilliseconds > SentChallengeTtlMilliseconds)
            {
                _sentChallengeExpiries.Dequeue();
                if (_sentChallenges.TryGet(expiry.Key, out SentChallenge challenge) &&
                    challenge.CreatedAtMilliseconds == expiry.CreatedAtMilliseconds)
                {
                    _sentChallenges.TryRemove(expiry.Key, out _);
                }
            }
        }
    }

    private static bool IsExpired(SentChallenge challenge, long now)
        => now - challenge.CreatedAtMilliseconds > SentChallengeTtlMilliseconds;

    private static int GetMessageCount(int recordCount, int maxRecordsPerMessage)
        => recordCount == 0 ? 0 : (recordCount + maxRecordsPerMessage - 1) / maxRecordsPerMessage;

    private static byte[] CreateTopicRegistrationTicketKey(ICryptoRandom random)
    {
        byte[] key = new byte[TopicRegistrationTicketKeyLength];
        random.GenerateRandomBytes(key);
        return key;
    }

    private byte[] CreateTopicRegistrationTicket(Hash256 topic, ValueHash256 nodeId, NodeRecord record, long now)
    {
        byte[] ticket = new byte[TopicRegistrationTicketLength];
        Span<byte> ticketSpan = ticket;
        ticketSpan[0] = TopicRegistrationTicketVersion;
        topic.Bytes.CopyTo(ticketSpan[1..]);
        nodeId.Bytes.CopyTo(ticketSpan[(1 + Hash256.Size)..]);
        ValueHash256 recordHash = Keccak.Compute(record.ToRlpBytes());
        recordHash.Bytes.CopyTo(ticketSpan[(1 + Hash256.Size + Hash256.Size)..]);
        BinaryPrimitives.WriteInt64BigEndian(ticketSpan[(1 + Hash256.Size + Hash256.Size + Hash256.Size)..], now);
        BinaryPrimitives.WriteInt64BigEndian(ticketSpan[(1 + Hash256.Size + Hash256.Size + Hash256.Size + sizeof(long))..], now + TopicRegistrationTicketValidityMilliseconds);

        if (!HMACSHA256.TryHashData(_topicRegistrationTicketKey, ticketSpan[..TopicRegistrationTicketBodyLength], ticketSpan[TopicRegistrationTicketBodyLength..], out int bytesWritten) ||
            bytesWritten != TopicRegistrationTicketMacLength)
        {
            throw new CryptographicException("Unable to create discv5 topic registration ticket.");
        }

        return ticket;
    }

    private bool TryReadTopicRegistrationTicket(ReadOnlySpan<byte> ticket, Hash256 topic, ValueHash256 nodeId, NodeRecord record, long now, out long createdAtMilliseconds)
    {
        createdAtMilliseconds = 0;
        ValueHash256 recordHash = Keccak.Compute(record.ToRlpBytes());
        if (ticket.Length != TopicRegistrationTicketLength ||
            ticket[0] != TopicRegistrationTicketVersion ||
            !ticket.Slice(1, Hash256.Size).SequenceEqual(topic.Bytes) ||
            !ticket.Slice(1 + Hash256.Size, Hash256.Size).SequenceEqual(nodeId.Bytes) ||
            !ticket.Slice(1 + Hash256.Size + Hash256.Size, Hash256.Size).SequenceEqual(recordHash.Bytes))
        {
            return false;
        }

        Span<byte> expectedMac = stackalloc byte[TopicRegistrationTicketMacLength];
        if (!HMACSHA256.TryHashData(_topicRegistrationTicketKey, ticket[..TopicRegistrationTicketBodyLength], expectedMac, out int bytesWritten) ||
            bytesWritten != TopicRegistrationTicketMacLength ||
            !CryptographicOperations.FixedTimeEquals(expectedMac, ticket[TopicRegistrationTicketBodyLength..]))
        {
            return false;
        }

        long ticketCreatedAtMilliseconds = BinaryPrimitives.ReadInt64BigEndian(ticket.Slice(1 + Hash256.Size + Hash256.Size + Hash256.Size, sizeof(long)));
        long expiresAtMilliseconds = BinaryPrimitives.ReadInt64BigEndian(ticket.Slice(1 + Hash256.Size + Hash256.Size + Hash256.Size + sizeof(long), sizeof(long)));
        if (ticketCreatedAtMilliseconds > now || now > expiresAtMilliseconds)
        {
            return false;
        }

        createdAtMilliseconds = ticketCreatedAtMilliseconds;
        return true;
    }

    internal bool TryAcceptChallenge(IPEndPoint endpoint)
        => _challengeRateLimiter.TryAccept(endpoint.Address);

    private void StartEndpointCheck(Node remoteNode, CancellationToken token)
    {
        if (!TryReserveEndpointCheck(remoteNode))
        {
            return;
        }

        _ = RunEndpointCheck(remoteNode, token);
    }

    private async Task RunEndpointCheck(Node remoteNode, CancellationToken token)
    {
        try
        {
            _ = await Ping(remoteNode, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Discv5 endpoint check failed for {remoteNode}: {e}");
        }
    }

    private void ReserveEndpointCheck(Node remoteNode)
        => _endpointChecks.Set(new SessionKey(remoteNode.Id.Hash.ValueHash256, remoteNode.Address), Environment.TickCount64);

    private bool TryReserveEndpointCheck(Node remoteNode)
    {
        SessionKey sessionKey = new(remoteNode.Id.Hash.ValueHash256, remoteNode.Address);
        long now = Environment.TickCount64;
        if (_endpointChecks.TryGet(sessionKey, out long startedAt) &&
            now - startedAt <= EndpointCheckTtlMilliseconds)
        {
            return false;
        }

        _endpointChecks.Set(sessionKey, now);
        return true;
    }

    private readonly record struct TopicAdvertisement(ValueHash256 NodeId, NodeRecord Record, long ExpiresAtMilliseconds);

    private readonly record struct TopicServiceNode(ValueHash256 NodeId, NodeRecord Record, long ExpiresAtMilliseconds);

    private readonly record struct TopicRegistrationDecision(bool IsAdmitted, long WaitTimeMilliseconds, long TicketCreatedAtMilliseconds);
}
