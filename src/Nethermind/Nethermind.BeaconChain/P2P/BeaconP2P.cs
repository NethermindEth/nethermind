// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Multiformats.Address;
using Multiformats.Address.Net;
using Multiformats.Address.Protocols;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.P2P.ReqResp;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Crypto;
using Nethermind.Core.Metric;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.Exceptions;
using Nethermind.Libp2p.Core.Dto;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Logging.Microsoft;
using Nethermind.Network.Libp2p;
using ILogger = Nethermind.Logging.ILogger;
using ILoggerFactory = Microsoft.Extensions.Logging.ILoggerFactory;

namespace Nethermind.BeaconChain.P2P;

/// <summary>Hosts beacon libp2p TCP/Noise with yamux or mplex, optional QUIC, eth2 req/resp and gossipsub, exposing typed requests and topics.</summary>
/// <remarks>Persisted secp256k1 identity survives restarts and supplies the discv5 ENR key. Uses eth2 StrictNoSign, Eth2MessageId,
/// D=8/D_low=6/D_high=12/D_lazy=6, 700 ms heartbeat and two-epoch seen TTL (p2p-interface.md).</remarks>
public sealed class BeaconP2P : IAsyncDisposable, IBeaconP2P
{
    internal static readonly TimeSpan IdentifyTimeout = TimeSpan.FromSeconds(5);
    internal const int MaxIdentifyProtocols = 64;
    private const string IdentityMetadataKey = "p2pIdentityKey";

    private readonly IBeaconChainConfig _config;
    private readonly int? _quicListenPort;
    private readonly LocalMetadataSource _metadataSource;
    private readonly IBeaconChainStatusSource _statusSource;
    private readonly BeaconChainStore _store;
    private readonly ILogger _logger;
    private readonly BeaconPeerStore _peerStore = new();
    private readonly ServiceProvider _serviceProvider;
    private readonly GossipMessageValidator? _messageValidator;
    private readonly Action<PubsubRouter, PubsubSettings>? _configureGossip;
    // Lazy because the pool's implementation is built from this host.
    private readonly Lazy<IBeaconPeerManager>? _peerPool;

    // Identify starts before a simultaneous-dial replacement can appear in the session snapshot.
    private readonly ConditionalWeakTable<ISession, TaskCompletionSource<SessionInfo>> _sessionInfo = [];

    private readonly ConcurrentDictionary<SessionWatch, byte> _sessionWatches = new();
    private int _identifyTimeouts;

    private ILocalPeer? _localPeer;
    private IReadOnlyList<Multiaddress> _listenAddresses = [];
    private CancellationTokenSource? _startCts;
    private PubsubRouter? _router;
    private DeferredGossipValidation? _deferredValidation;

    /// <summary>The per-session facts <see cref="BeaconPeerManager"/> cannot read off an <see cref="ISession"/>.
    /// <paramref name="AgentVersion"/> is <c>null</c> only when the peer's identify answer carries none
    /// (see <see cref="IdentifyResult"/>), never as a stand-in for "not wired".</summary>
    /// <param name="Identify">The session's verified identify answer, which reaches the peer store only through <see cref="RecordIdentify"/>.</param>
    public readonly record struct SessionInfo(PeerDirection Direction, string? AgentVersion, IdentifyResult? Identify = null);

    /// <summary>Raised once a session is fully established (identify done) in either direction. This is
    /// the only way a session the remote side opened, which no local dial will ever return, reaches the
    /// peer manager's admission gate.</summary>
    public event Action<ISession, SessionInfo>? SessionEstablished;

    public BeaconP2P(
        IBeaconChainConfig config,
        BeaconChainSpec spec,
        BeaconChainStore store,
        IBeaconChainStatusSource statusSource,
        LocalMetadataSource metadataSource,
        DataColumnSidecarPool dataColumnSidecarPool,
        IExecutionPayloadEnvelopePool executionPayloadEnvelopePool,
        ILogManager logManager,
        GossipMessageValidator? messageValidator = null,
        SlotClock? clock = null,
        Lazy<IBeaconPeerManager>? peerPool = null,
        Action<PubsubRouter, PubsubSettings>? configureGossip = null,
        bool lightClientRequests = false)
        : this(config, spec, store, statusSource, metadataSource, dataColumnSidecarPool, executionPayloadEnvelopePool, logManager,
            config.QuicPort == 0 ? null : config.QuicPort, messageValidator, clock, peerPool, configureGossip, lightClientRequests)
    { }

    // A null port disables QUIC; an explicit zero lets the OS select a port for loopback tests.
    internal BeaconP2P(
        IBeaconChainConfig config,
        BeaconChainSpec spec,
        BeaconChainStore store,
        IBeaconChainStatusSource statusSource,
        LocalMetadataSource metadataSource,
        DataColumnSidecarPool dataColumnSidecarPool,
        IExecutionPayloadEnvelopePool executionPayloadEnvelopePool,
        ILogManager logManager,
        int? quicListenPort,
        GossipMessageValidator? messageValidator = null,
        SlotClock? clock = null,
        Lazy<IBeaconPeerManager>? peerPool = null,
        Action<PubsubRouter, PubsubSettings>? configureGossip = null,
        bool lightClientRequests = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(quicListenPort.GetValueOrDefault(), nameof(IBeaconChainConfig.QuicPort));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quicListenPort.GetValueOrDefault(), ushort.MaxValue, nameof(IBeaconChainConfig.QuicPort));
        if (quicListenPort is > 0 && quicListenPort == config.Discv5Port)
            throw new ArgumentException("QUIC and discovery require different UDP ports.", nameof(IBeaconChainConfig.QuicPort));
        ArgumentOutOfRangeException.ThrowIfLessThan(config.GossipMaxPendingValidations, 1, nameof(IBeaconChainConfig.GossipMaxPendingValidations));
        ArgumentOutOfRangeException.ThrowIfLessThan(config.GossipMaxPendingValidationBytes, 1, nameof(IBeaconChainConfig.GossipMaxPendingValidationBytes));
        _config = config;
        _quicListenPort = quicListenPort;
        _peerPool = peerPool;
        _messageValidator = messageValidator;
        _configureGossip = configureGossip;
        _store = store;
        _statusSource = statusSource;
        _metadataSource = metadataSource;
        _logger = logManager.GetClassLogger<BeaconP2P>();

        _serviceProvider = new ServiceCollection()
            .AddSingleton<IPeerStore>(_peerStore)
            .AddPubsub()
            .AddSingleton(new StatusProtocolV1(statusSource) { RequestViolationSink = ReportRequestViolation, RequestServed = OnStatusServed })
            .AddSingleton(new StatusProtocolV2(statusSource) { RequestViolationSink = ReportRequestViolation, RequestServed = OnStatusServed })
            .AddSingleton(new GoodbyeProtocol { RequestViolationSink = ReportRequestViolation, RequestServed = OnGoodbyeServed })
            .AddSingleton(new Eth2PingProtocol(metadataSource) { RequestViolationSink = ReportRequestViolation })
            .AddSingleton(new MetaDataProtocolV2(metadataSource) { RequestViolationSink = ReportRequestViolation })
            .AddSingleton(new MetaDataProtocolV3(metadataSource) { RequestViolationSink = ReportRequestViolation })
            .AddSingleton(new LightClientBootstrapProtocol(spec) { RequestViolationSink = ReportRequestViolation })
            .AddSingleton(new LightClientUpdatesByRangeProtocol(spec) { RequestViolationSink = ReportRequestViolation })
            .AddSingleton(new LightClientFinalityUpdateProtocol(spec) { RequestViolationSink = ReportRequestViolation })
            .AddSingleton(new LightClientOptimisticUpdateProtocol(spec) { RequestViolationSink = ReportRequestViolation })
            // The global request budget covers one peer above the ceiling, which admission allows a static peer.
            .AddSingleton(new BeaconBlocksByRangeProtocolV2(spec, store) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddSingleton(new BeaconBlocksByHeadProtocolV1(spec, store, clock) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddSingleton(new BeaconBlocksByRootProtocolV2(spec, store) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddSingleton(new DataColumnSidecarsByRangeProtocol(spec, dataColumnSidecarPool, store, clock) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddSingleton(new DataColumnSidecarsByRootProtocol(spec, dataColumnSidecarPool) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddSingleton(new ExecutionPayloadEnvelopesByRangeProtocol(spec, executionPayloadEnvelopePool) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddSingleton(new ExecutionPayloadEnvelopesByRootProtocol(spec, executionPayloadEnvelopePool) { RequestViolationSink = ReportRequestViolation, MaxPeerCount = config.MaxPeerCount + 1, IsAdmitted = IsAdmittedPeer })
            .AddLibp2p(builder =>
            {
                builder.WithMplex();
                if (quicListenPort is not null) builder.WithQuic();
                if (lightClientRequests)
                    builder.AddProtocol<LightClientBootstrapProtocol>(isExposed: false)
                        .AddProtocol<LightClientUpdatesByRangeProtocol>(isExposed: false)
                        .AddProtocol<LightClientFinalityUpdateProtocol>(isExposed: false)
                        .AddProtocol<LightClientOptimisticUpdateProtocol>(isExposed: false);
                // Use metadata v2 for zero-custody light clients because peers can reject a v3 custody count below the network minimum.
                builder.AddProtocolFactory(sp => new ProtocolRef(sp.GetRequiredService<MetaDataProtocolV2>(), isExposed: lightClientRequests)
                {
                    AcceptInbound = lightClientRequests,
                });
                builder.AddProtocolFactory(sp => new ProtocolRef(sp.GetRequiredService<MetaDataProtocolV3>(), isExposed: !lightClientRequests)
                {
                    AcceptInbound = !lightClientRequests,
                });
                return builder.WithPubsub()
                .AddProtocol<StatusProtocolV1>()
                .AddProtocol<StatusProtocolV2>()
                .AddProtocol<GoodbyeProtocol>()
                .AddProtocol<Eth2PingProtocol>()
                .AddProtocol<BeaconBlocksByRangeProtocolV2>()
                .AddProtocol<BeaconBlocksByRootProtocolV2>()
                .AddProtocol<BeaconBlocksByHeadProtocolV1>()
                .AddProtocol<DataColumnSidecarsByRangeProtocol>()
                .AddProtocol<DataColumnSidecarsByRootProtocol>()
                .AddProtocol<ExecutionPayloadEnvelopesByRangeProtocol>()
                .AddProtocol<ExecutionPayloadEnvelopesByRootProtocol>();
            })
            .AddSingleton(sp => new IdentifyProtocol(sp.GetRequiredService<IProtocolStackSettings>(), sp.GetRequiredService<IdentifyProtocolSettings>(),
                loggerFactory: sp.GetService<ILoggerFactory>(), timeProvider: sp.GetService<TimeProvider>()))
            .AddSingleton<IdentifyPushProtocol>(sp => new AdmittedIdentifyPushProtocol(sp.GetRequiredService<IProtocolStackSettings>(),
                sp.GetRequiredService<IdentifyProtocolSettings>(), _peerStore, CanAcceptIdentifyPush))
            // Keep verified metadata out of discovery until the peer passes admission.
            .AddSingleton<Libp2pStackPeerFactory>(sp =>
            {
                IProtocolStackSettings settings = sp.GetRequiredService<IProtocolStackSettings>();
                IPeerStore peerStore = sp.GetRequiredService<IPeerStore>();
                IdentifyNotifier notifier = sp.GetRequiredService<IdentifyNotifier>();
                ILoggerFactory? loggerFactory = sp.GetService<ILoggerFactory>();
                PeerResourceLimits resourceLimits = sp.GetService<PeerResourceLimits>() ?? PeerResourceLimits.Default;
                TimeProvider timeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System;
                return new BeaconPeerFactory(settings, peerStore, notifier, loggerFactory,
                    identity => new BeaconLocalPeer(identity, peerStore, settings, notifier, loggerFactory, this, resourceLimits, timeProvider));
            })
            .AddSingleton(new IdentifyProtocolSettings
            {
                ProtocolVersion = "eth2/1.0.0",
                AgentVersion = ClientAgentVersion,
            })
            // The eth2 gossipsub parameters (consensus-specs p2p-interface "The gossip domain: gossipsub").
            .AddSingleton(GossipScoring.Configure(WithBeaconQueueLimits(new PubsubSettings
            {
                DefaultSignaturePolicy = PubsubSettings.SignaturePolicy.StrictNoSign,
                GetMessageId = static message => new MessageId(Eth2MessageId.Compute(message.Topic, message.Data)),
                Degree = 8, // D
                LowestDegree = 6, // D_low
                HighestDegree = GossipHighestDegree, // D_high
                LazyDegree = 6, // D_lazy
                HeartbeatInterval = 700, // heartbeat_interval: 0.7 s
                FanoutTtl = 60_000, // fanout_ttl: 60 s
                mcache_len = 6,
                mcache_gossip = 3,
                MessageCacheTtl = checked((int)(spec.SecondsPerSlot * 1000 * spec.SlotsPerEpoch * 2)), // seen_ttl: two epochs, in ms
                MaxSeenMessageIds = MaxSeenMessageIds(spec),
                // phase0 p2p "Gossipsub size limits": an encoded RPC, an IWANT answer included, may reach max_message_size().
                MaxRpcBytes = Eth2MessageId.MaxMessageSize,
                MaxOutboundRpcBytesPerPeer = 2L * Eth2MessageId.MaxMessageSize,
                MaxIwantResponseBytes = Eth2MessageId.MaxMessageSize,
                // BeaconPeerManager owns transport dialing so new and returning peers pass its admission and backoff rules.
                AutoConnect = false,
                // fulu/das-core.md "Reconstruction and cross-seeding": this node publishes only reconstructed columns, which go to the topic mesh neighbors.
                FloodPublish = false,
                // The sum of DeferredGossipValidation's bounds, which reserve every message they defer, so the router dispatches each of them.
                MaxPendingValidationMessages = PendingValidationMessagesBackstop(config),
                MaxPendingValidationBytes = PendingValidationBytesBackstop(config, spec),
                // gossipsub v1.2 IDONTWANT: announce each accepted or published message of at least 1 KiB to the v1.2 mesh peers, and keep a
                // peer's announcement for three heartbeats.
                IdontwantMessageThreshold = 1024,
                IdontwantTtlHeartbeats = 3,
                MaxIdontwantLength = IdontwantIdsPerControl,
                MaxIdontwantMessages = MaxIdontwantControlsPerHeartbeat,
            }, config, lightClientRequests), ScheduledTopics(spec), spec))
            .AddSingleton(CreateLibp2pLoggerFactory(logManager))
            .BuildServiceProvider();
    }

    /// <summary>The router's own bound on messages awaiting a verdict: the node's bound and the vote queue, each reserved by DeferredGossipValidation, twice over.</summary>
    /// <remarks>The margin covers a message the router still holds for a moment after the node released its reservation.</remarks>
    internal static int PendingValidationMessagesBackstop(IBeaconChainConfig config) =>
        checked(2 * (2 * config.GossipMaxPendingValidations + BeaconSyncOrchestrator.VoteQueueCapacity));

    /// <summary>The router's own bound on bytes awaiting a verdict: the node's bound, a full vote queue of the largest votes and a full set of parked Gloas sidecars, which hold no reservation, twice over.</summary>
    /// <remarks>A parked sidecar arrived by gossip, so it is at most <see cref="Eth2MessageId.MaxGossipSize"/> whatever the blob schedule; the sum saturates at <see cref="int.MaxValue"/>.</remarks>
    internal static int PendingValidationBytesBackstop(IBeaconChainConfig config, BeaconChainSpec spec) =>
        (int)Math.Min(int.MaxValue, 2 * (2L * config.GossipMaxPendingValidationBytes + (long)BeaconSyncOrchestrator.VoteQueueCapacity * DeferredGossipValidation.MaxVoteMessageBytes
            + DataColumnSidecarPool.MaxPendingGloasSidecars * (long)Math.Min(DataColumnSidecarGloasSize.ComputeMax(spec), (ulong)Eth2MessageId.MaxGossipSize)));

    /// <summary>Sizes the router's queues for max-size beacon gossip. The light-client host keeps the library's limits: it gossips only light-client updates and lowers <c>MaxRpcBytes</c> to 1 MiB.</summary>
    private static PubsubSettings WithBeaconQueueLimits(PubsubSettings settings, IBeaconChainConfig config, bool lightClient)
    {
        if (lightClient) return settings;
        // One max-size message for every D_high mesh peer, plus the per-peer 2 × max_message_size() the router keeps for required control (SUBSCRIBE, GRAFT, PRUNE).
        settings.MaxOutboundRpcBytes = (GossipHighestDegree + 2L) * Eth2MessageId.MaxMessageSize;
        // Required control that finds a full peer queue disconnects it; 256 frames cover short normal bursts instead of the library's 32.
        settings.MaxOutboundRpcEntriesPerPeer = GossipOutboundRpcEntriesPerPeer;
        // Room for every configured peer but one to fill its queue, the last share being kept for required control; the byte limit still bounds retained payload memory.
        settings.MaxOutboundRpcEntries = (int)Math.Clamp((long)config.MaxPeerCount * GossipOutboundRpcEntriesPerPeer, 4_096, int.MaxValue);
        // A max-size RPC whose id is being computed leaves room for other gossip; an RPC that does not fit is skipped unchecked.
        settings.MaxIncomingMessageIdRpcBytes = 64L * 1024 * 1024;
        return settings;
    }

    /// <summary>gossipsub D_high: the most mesh peers per topic.</summary>
    private const int GossipHighestDegree = 12;

    /// <summary>Outbound frames queued or being written to one gossip peer before optional ones are dropped and required control disconnects it.</summary>
    private const int GossipOutboundRpcEntriesPerPeer = 256;

    /// <summary>The most message ids in one IDONTWANT control entry.</summary>
    internal const int IdontwantIdsPerControl = 10;

    /// <summary>The most IDONTWANT control entries sent to, or kept from, one peer per heartbeat.</summary>
    /// <remarks>
    /// Room for every large message of two blocks in one heartbeat, a column per subnet plus the block and its envelope, each in its own
    /// entry: the router announces each message as its verdict is given or as it is published. Past it an announcement is neither sent nor
    /// kept, which only costs a duplicate send, so a peer can make this node withhold at most
    /// <c>MaxIdontwantControlsPerHeartbeat * IdontwantIdsPerControl * 3</c> message ids.
    /// </remarks>
    internal const int MaxIdontwantControlsPerHeartbeat = 2 * ((int)Eip7594DasConstants.DataColumnSidecarSubnetCount + 2);

    /// <summary>The seen and limbo cache capacity, sized for the honest traffic of the subscribed topics over the two-epoch seen_ttl.</summary>
    /// <remarks>Per slot: the target aggregators of every committee, one vote per PTC member, one column per subnet and one block, envelope and slashing.
    /// Aggregator selection is probabilistic and invalid traffic is unbounded, so this is an estimate: past it the library evicts the oldest id early
    /// and a late duplicate is validated again (phase0 p2p-interface.md: clients SHOULD bound their queues).</remarks>
    internal static int MaxSeenMessageIds(BeaconChainSpec spec) =>
        checked((int)((Presets.MaxCommitteesPerSlot * Presets.TargetAggregatorsPerCommittee + Presets.PtcSize + Eip7594DasConstants.DataColumnSidecarSubnetCount
            + (ulong)(GossipTopics.SubscribedTopicNames.Length + GossipTopics.GloasTopicNames.Length)) * spec.SlotsPerEpoch * 2));

    /// <summary>Every topic this node can subscribe, of every scheduled fork digest.</summary>
    /// <remarks><see cref="GossipScoring"/> configures the eth2 scoring policy before the router caches topic parameters.</remarks>
    internal static IEnumerable<string> ScheduledTopics(BeaconChainSpec spec)
    {
        string[] names =
        [
            .. GossipTopics.SubscribedTopicNames,
            .. GossipTopics.GloasTopicNames,
            .. GossipTopics.BeaconAttestationTopicNames,
            .. GossipTopics.SyncCommitteeTopicNames,
            GossipTopics.SyncCommitteeContributionAndProof,
            GossipTopics.LightClientFinalityUpdate,
            GossipTopics.LightClientOptimisticUpdate,
            .. Enumerable.Range(0, (int)Eip7594DasConstants.DataColumnSidecarSubnetCount).Select(static subnet => GossipTopics.DataColumnSidecarTopicName((ulong)subnet)),
        ];
        foreach (ulong epoch in GossipTopics.DigestRotationEpochs(spec, 0).Prepend(0UL))
        {
            ForkDigest digest = ForkDigest.Compute(spec, epoch);
            foreach (string name in names)
            {
                yield return GossipTopics.Topic(digest, name);
            }
        }
    }

    /// <summary>Caps library transport logs at Trace.</summary>
    internal static ILoggerFactory CreateLibp2pLoggerFactory(ILogManager logManager) =>
        new NethermindLoggerFactory(logManager, lowerLogLevel: true, maxLogLevel: Microsoft.Extensions.Logging.LogLevel.Trace);

    // Status, Ping, MetaData and Goodbye stay open to every session, as admission needs them; a host without the peer manager admits no one itself.
    private bool IsAdmittedPeer(PeerId peerId) => _peerPool?.Value is not BeaconPeerManager manager || manager.IsAdmitted(peerId);

    private bool CanAcceptIdentifyPush(PeerId peerId, CancellationToken connection) =>
        _peerPool?.Value is not BeaconPeerManager manager || manager.CanAcceptIdentifyPush(peerId, connection);

    private void OnStatusServed(PeerId peerId, StatusMessageV2 status)
    {
        if (_peerPool?.Value is BeaconPeerManager manager) manager.OnInboundStatus(peerId, status);
    }

    private void OnGoodbyeServed(PeerId peerId, Uint64Request request)
    {
        if (_logger.IsDebug) _logger.Debug($"Beacon chain peer {peerId} sent goodbye reason {request.Value}");
        if (_peerPool?.Value is BeaconPeerManager manager) manager.OnGoodbyeReceived(peerId, request.Value);
    }

    /// <summary>Records a protocol violation by an inbound requester against the peer's failure count, when the peer is connected.</summary>
    /// <remarks>The peer manager finds the peer by id; any other pool can only offer the peers selection would hand out.</remarks>
    internal void ReportRequestViolation(PeerId peerId, string detail)
    {
        if (_peerPool?.Value is BeaconPeerManager manager)
        {
            manager.TryReportInboundViolation(peerId, detail);
            return;
        }

        string peerSuffix = $"/p2p/{peerId}";
        foreach (IBeaconSyncPeer peer in _peerPool?.Value.GetBestPeers(0) ?? [])
        {
            if (peer.Id.EndsWith(peerSuffix, StringComparison.Ordinal))
            {
                peer.ReportFailure(PeerFailureReason.ProtocolViolation, detail);
                return;
            }
        }
    }

    /// <summary>The client string this node advertises over libp2p identify and reports from <c>/eth/v1/node/version</c>.</summary>
    internal static string ClientAgentVersion => ProductInfo.ClientId;
    public PeerId? LocalPeerId => _localPeer?.Identity.PeerId;
    public IReadOnlyList<Multiaddress> ListenAddresses => Volatile.Read(ref _listenAddresses);

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken token)
    {
        if (_quicListenPort is not null && !(QuicListener.IsSupported && QuicConnection.IsSupported))
            throw new PlatformNotSupportedException("Beacon QUIC requires an available MsQuic runtime; install it or set QuicPort to 0 for TCP-only operation.");
        _startCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            _localPeer = _serviceProvider.GetRequiredService<IPeerFactory>().Create(LoadOrCreateIdentity());
            _localPeer.OnConnected += OnSessionConnected;
            _localPeer.ListenAddresses.CollectionChanged += OnListenAddressesChanged;
            Multiaddress[] addresses = _quicListenPort is int requestedQuicPort
                ? [$"/ip4/0.0.0.0/tcp/{_config.P2PPort}", $"/ip4/0.0.0.0/udp/{requestedQuicPort}/quic-v1"]
                : [$"/ip4/0.0.0.0/tcp/{_config.P2PPort}"];
            await _localPeer.StartListenAsync(addresses, _startCts.Token);
            token.ThrowIfCancellationRequested();
            IPEndPoint? listenEndpoint = null;
            IPEndPoint? quicEndpoint = null;
            foreach (Multiaddress address in ListenAddresses)
            {
                if (address.Has<TCP>()) listenEndpoint = address.ToEndPoint();
                else if (address.Has<QUICv1>()) quicEndpoint = address.ToEndPoint();
            }
            // The library swallows a failed bind and reports no listen address instead.
            if (listenEndpoint is null || listenEndpoint.Port == 0)
            {
                throw new InvalidOperationException($"Beacon chain P2P failed to bind TCP port {_config.P2PPort}; check whether the port is already in use");
            }
            if (_quicListenPort is int quicPort && (quicEndpoint is null || quicEndpoint.Port == 0 || quicPort != 0 && quicEndpoint.Port != quicPort))
                throw new InvalidOperationException($"Beacon chain P2P failed to bind QUIC UDP port {quicPort}; check whether the port is already in use");

            _router = _serviceProvider.GetRequiredService<PubsubRouter>();
            if (_messageValidator is not null)
            {
                PubsubSettings settings = _serviceProvider.GetRequiredService<PubsubSettings>();
                _deferredValidation = new DeferredGossipValidation(_router, _messageValidator, _config.GossipMaxPendingValidations, _config.GossipMaxPendingValidationBytes,
                    BeaconSyncOrchestrator.VoteQueueCapacity, settings.PendingValidationTimeout, _logger, _startCts.Token)
                {
                    ReportRejectedMessage = (source, detail) =>
                    {
                        if (_peerPool?.Value is BeaconPeerManager manager) manager.ReportRejectedGossip(source, detail);
                    },
                };
                _router.VerifyMessage = _deferredValidation.Verify;
                _router.OnDeferredMessage = _deferredValidation.ValidateAsync;
            }

            _configureGossip?.Invoke(_router, _serviceProvider.GetRequiredService<PubsubSettings>());
            await _router.StartAsync(_localPeer, _startCts.Token);
            if (_logger.IsInfo) _logger.Info($"Beacon chain P2P listening on port {listenEndpoint.Port} as {LocalPeerId}");
            if (quicEndpoint is not null && _logger.IsInfo) _logger.Info($"Beacon chain QUIC listening on UDP port {quicEndpoint.Port}");
        }
        catch
        {
            await _startCts.CancelAsync();
            _startCts.Dispose();
            _startCts = null;
            if (_localPeer is not null)
            {
                await DisposePeerAsync(_localPeer);
                _localPeer = null;
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public ITopic GetTopic(string topicId) =>
        (_router ?? throw new InvalidOperationException($"{nameof(BeaconP2P)} is not started")).GetTopic(topicId);

    /// <inheritdoc/>
    public void Publish(string topicId, byte[] data) =>
        (_router ?? throw new InvalidOperationException($"{nameof(BeaconP2P)} is not started")).Publish(topicId, data);

    /// <summary>The direction and agent string recorded for a live session, waiting for the identify
    /// handshake when the session is that fresh. Throws if the session closes, including while waiting.</summary>
    public async Task<SessionInfo> GetSessionInfoAsync(ISession session, CancellationToken token)
    {
        if (session.Closed.IsCancellationRequested || !_sessionInfo.TryGetValue(session, out TaskCompletionSource<SessionInfo>? slot))
        {
            throw new InvalidOperationException("Session is no longer tracked by the libp2p layer");
        }

        SessionInfo info;
        try
        {
            info = await slot.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("Session closed before identify completed");
        }

        if (session.Closed.IsCancellationRequested)
        {
            throw new InvalidOperationException("Session is no longer tracked by the libp2p layer");
        }

        return info;
    }

    /// <summary>The live session whose handshake established <paramref name="peerId"/>, whichever side opened it.</summary>
    public bool TryGetEstablishedSession(PeerId peerId, [NotNullWhen(true)] out ISession? session)
    {
        ILocalPeer localPeer = _localPeer ?? throw new InvalidOperationException($"{nameof(BeaconP2P)} is not started");
        foreach (ISession candidate in localPeer.Sessions)
        {
            if (peerId.Equals(candidate.RemotePeerId) && !candidate.Closed.IsCancellationRequested &&
                _sessionInfo.TryGetValue(candidate, out _) && RemotePublicKeyOf(candidate) is not null)
            {
                session = candidate;
                return true;
            }
        }

        session = null;
        return false;
    }

    /// <summary>The public key the session's handshake verified, from which the peer's discv5 node id derives.</summary>
    internal static Nethermind.Libp2p.Core.Dto.PublicKey? RemotePublicKeyOf(ISession session) => (session as LocalPeer.Session)?.State.RemotePublicKey;
    /// <summary>Internal so a test can check the container gave the host the pool that request violations are reported to.</summary>
    internal IBeaconPeerManager? PeerPoolForTest => _peerPool?.Value;
    /// <summary>Internal so a test can give one node a distinguishable agent string before it connects.</summary>
    internal IdentifyProtocolSettings IdentifySettingsForTest => _serviceProvider.GetRequiredService<IdentifyProtocolSettings>();
    /// <summary>Internal so a test can read the gossipsub parameters the host was built with.</summary>
    internal PubsubSettings PubsubSettingsForTest => _serviceProvider.GetRequiredService<PubsubSettings>();
    /// <summary>Reads the current metadata for a peer, including updates from Identify Push.</summary>
    internal PeerMetadata? GetPeerMetadata(PeerId peerId) => _peerStore.TryGetPeerInfo(peerId, out PeerMetadata? metadata) ? metadata : null;
    /// <summary>Internal so tests can seed the protocols a peer has advertised.</summary>
    internal void SetSupportedProtocolsForTest(PeerId peerId, IReadOnlyList<string> protocols) => _peerStore.SetSupportedProtocols(peerId, protocols);
    /// <summary>Internal so a test can distinguish recorded peer metadata from an active-session placeholder.</summary>
    internal bool HasRecordedPeerInfoForTest(PeerId peerId) =>
        GetPeerMetadata(peerId) is { } info && (info.SupportedProtocols is not null || info.SignedPeerRecord is not null || info.Addresses is { Count: > 0 });
    /// <summary>Internal so a test can change the listen addresses, which makes the node push its identify to every session.</summary>
    internal ILocalPeer? LocalPeerForTest => _localPeer;
    /// <summary>Internal so a test can observe a refused inbound session being torn down, not just never admitted.</summary>
    internal int SessionCountForTest => _localPeer?.Sessions.Count ?? 0;
    /// <summary>The fixed part of every request's budget; internal so a test need not wait out the production value.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeProvider IdentifyTime { get; init; } = TimeProvider.System;
    /// <summary>Internal so a test can tell a session closed for an unanswered identify from a failure of the code under test.</summary>
    internal int IdentifyTimeoutsForTest => Volatile.Read(ref _identifyTimeouts);
    /// <summary>Whether the pubsub router holds a gossip channel with <paramref name="peerId"/>, opened by either side.</summary>
    internal bool HasGossipChannel(PeerId peerId) => _router is IRoutingStateContainer router && router.ConnectedPeers.Contains(peerId);

    /// <summary>Records the identify answer of <paramref name="session"/> in the peer store.</summary>
    /// <remarks>Recording keeps the advertised addresses out of the discovery path.</remarks>
    internal bool RecordIdentify(ISession session, IdentifyResult answer)
    {
        if (session.RemotePeerId is { } peerId)
        {
            IProtocolStackSettings settings = _serviceProvider.GetRequiredService<IProtocolStackSettings>();
            RecordIdentify(_peerStore, peerId, answer, settings.Protocols is { } stack ? stack.Keys : []);
            return true;
        }
        return false;
    }

    internal static void RecordIdentify(BeaconPeerStore peerStore, PeerId peerId, IdentifyResult answer, IEnumerable<ProtocolRef> localProtocols,
        BeaconPeerStore.PushSource? push = null)
    {
        List<string> protocols = [];
        // Keep the protocols we use even when the advertised list exceeds the cache bound.
        foreach (ProtocolRef local in localProtocols)
        {
            if (protocols.Count == MaxIdentifyProtocols) break;
            if (local.Protocol is ISessionListenerProtocol && answer.Protocols.Contains(local.Id)) AddProtocol(local.Id);
        }
        foreach (string protocol in answer.Protocols)
        {
            if (protocols.Count == MaxIdentifyProtocols) break;
            AddProtocol(protocol);
        }
        peerStore.RecordIdentify(peerId, protocols, answer, push);

        void AddProtocol(string protocol)
        {
            if (protocol.Length <= 128 && Encoding.UTF8.GetByteCount(protocol) <= 128 && !protocols.Contains(protocol))
            {
                protocols.Add(protocol);
            }
        }
    }

    /// <summary>Internal so a test can see which peers the started router holds a gossip connection to.</summary>
    internal IRoutingStateContainer? RoutingStateForTest => _router;
    /// <summary>Internal so a test can see the deferred validation installed on the started router.</summary>
    internal DeferredGossipValidation? DeferredValidationForTest => _deferredValidation;
    /// <summary>Internal so a test can see the validator installed on the started router; without it the node forwards every message unchecked.</summary>
    internal Func<PeerId, Libp2p.Protocols.Pubsub.Dto.Message, MessageValidity>? VerifyMessageForTest => _router?.VerifyMessage;

    /// <summary>Dials the peer, or returns the existing session when one is already established (for example inbound).</summary>
    /// <remarks>
    /// The existing-session check prefers a session whose handshake completed; the library's own check waits for one
    /// still upgrading and fails with it. The same check runs again after a failed dial: when both sides dial at once ours loses the upgrade to
    /// the session the remote opened, and that session is the connection to hand back, not a failure. The caller's own
    /// cancellation is neither: it propagates even when such a session exists.
    /// </remarks>
    public async Task<ISession> DialPeerAsync(Multiaddress address, CancellationToken token)
    {
        ILocalPeer localPeer = _localPeer ?? throw new InvalidOperationException($"{nameof(BeaconP2P)} is not started");
        PeerId? remotePeerId = address.GetPeerId();
        if (remotePeerId is not null && TryGetEstablishedSession(remotePeerId, out ISession? existing))
        {
            token.ThrowIfCancellationRequested();
            return existing;
        }

        try
        {
            return await localPeer.DialAsync(address, token);
        }
        catch (Exception e) when (e is not OperationCanceledException && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("The dial was cancelled by the caller", e, token);
        }
        catch (Exception e) when (!token.IsCancellationRequested && remotePeerId is not null && TryGetEstablishedSession(remotePeerId, out ISession? raced))
        {
            // The candidate can be the session this dial lost, not yet dropped, so it is handed back only once its identify completes.
            if (await WhenIdentifiedAsync(_sessionInfo, raced, token) is { } identified) return identified;
            if (e is OperationCanceledException or ChannelClosedException or AggregateException { InnerExceptions.Count: 0 }) throw new PeerConnectionException($"Session with {address} closed before it was established", e);
            throw;
        }
        // Closing a session cancels the connection independently of the caller's cancellation, or fails its identify negotiation with a closed channel.
        catch (Exception e) when (!token.IsCancellationRequested && e is OperationCanceledException or ChannelClosedException or AggregateException { InnerExceptions.Count: 0 })
        {
            throw new PeerConnectionException($"Session with {address} closed before it was established", e);
        }
    }

    /// <summary>Returns <paramref name="session"/> once its identify completes, or <c>null</c> when its identify fails or the library drops it.</summary>
    /// <remarks>
    /// A closing session or a missing Identify slot means the connection cannot be reused.
    /// </remarks>
    internal static async Task<ISession?> WhenIdentifiedAsync(ConditionalWeakTable<ISession, TaskCompletionSource<SessionInfo>> sessionInfo, ISession session, CancellationToken token)
    {
        if (!sessionInfo.TryGetValue(session, out TaskCompletionSource<SessionInfo>? slot)) return null;
        try
        {
            await slot.Task.WaitAsync(token);
            return session.Closed.IsCancellationRequested ? null : session;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Counts the sessions with <paramref name="peerId"/> the libp2p layer opens in either direction until the watch is disposed.</summary>
    internal SessionWatch WatchSessions(PeerId peerId)
    {
        SessionWatch watch = new(this, peerId);
        _sessionWatches.TryAdd(watch, 0);
        return watch;
    }

    /// <summary>Sessions opened with one peer since <see cref="WatchSessions"/>, including ones closed again.</summary>
    internal sealed class SessionWatch(BeaconP2P owner, PeerId peerId) : IDisposable
    {
        private int _opened;

        public PeerId PeerId => peerId;
        public int Opened => Volatile.Read(ref _opened);
        internal void Count() => Interlocked.Increment(ref _opened);
        public void Dispose() => owner._sessionWatches.TryRemove(this, out _);
    }

    /// <summary>Exchanges <c>status</c> with the peer, preferring v2 and falling back to v1 (with <c>earliest_available_slot</c> of 0).</summary>
    /// <remarks>Falls back when v2 is rejected on a live session, fails as an exchange (<see cref="Eth2ReqRespException"/>) or goes unanswered.
    /// Caller cancellation, a closed session and unrelated local failures propagate.</remarks>
    public async Task<StatusMessageV2> RequestStatusAsync(ISession session, CancellationToken token, RequestTiming? timing = null)
    {
        try
        {
            using CancellationTokenSource cts = Timeout(session, token);
            return await ExchangeAsync<StatusProtocolV2, StatusMessageV2, StatusMessageV2>(session, () => Tracked(timing, CopyOf(_statusSource.CurrentStatus)), cts, token, timing);
        }
        catch (Exception e) when (!token.IsCancellationRequested && (IsExchangeFailure(e) || e is TimeoutException or OperationCanceledException
            || e is EndOfStreamException && !session.Closed.IsCancellationRequested))
        {
            if (_logger.IsTrace) _logger.Trace($"Status v2 with {session.RemoteAddress} failed ({e.Message}), falling back to v1");
            timing?.Restart();
            using CancellationTokenSource cts = Timeout(session, token);
            return await ExchangeAsync<StatusProtocolV1, StatusMessageV2, StatusMessageV2>(session, () => Tracked(timing, CopyOf(_statusSource.CurrentStatus)), cts, token, timing);
        }
    }

    /// <exception cref="PartialBlocksException">The request failed after some blocks arrived; it carries them.</exception>
    public async Task<IReadOnlyList<ForkedSignedBeaconBlock>> RequestBlocksByRangeAsync(ISession session, ulong startSlot, ulong count, CancellationToken token, RequestTiming? timing = null)
    {
        ConcurrentQueue<ForkedSignedBeaconBlock> received = new();
        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(count));
        try
        {
            return await ExchangeAsync<BeaconBlocksByRangeProtocolV2, BeaconBlocksByRangeDial, IReadOnlyList<ForkedSignedBeaconBlock>>(
                session, () => new BeaconBlocksByRangeDial(Tracked(timing, new BeaconBlocksByRangeRequest { StartSlot = startSlot, Count = count, Step = 1 }), received.Enqueue), cts, token, timing);
        }
        catch (Exception e) when (!token.IsCancellationRequested && !received.IsEmpty)
        {
            throw new PartialBlocksException(e, [.. received]);
        }
    }

    public async Task<IReadOnlyList<ForkedSignedBeaconBlock>> RequestBlocksByRootAsync(ISession session, Hash256[] roots, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(roots.Length));
        return await ExchangeAsync<BeaconBlocksByRootProtocolV2, Hash256[], IReadOnlyList<ForkedSignedBeaconBlock>>(session, () => TrackedCopy(timing, roots), cts, token, timing);
    }

    /// <summary>Fetches a fork-decoded light-client bootstrap for the requested beacon block root.</summary>
    /// <remarks>Checks response framing and fork context; the caller must authenticate the root, committee branch and execution header.
    /// Uses the configured request timeout and observes caller cancellation and session closure.</remarks>
    public async Task<LightClientBootstrap> RequestLightClientBootstrapAsync(ISession session, Hash256 root, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token);
        return await ExchangeAsync<LightClientBootstrapProtocol, Hash256, LightClientBootstrap>(session, () => timing is null ? root : timing.Track(new Hash256(root.Bytes)), cts, token, timing);
    }

    /// <summary>Fetches one fork-decoded light-client update for the requested sync-committee period.</summary>
    /// <remarks>Checks response framing and fork context; the caller must authenticate committee signatures and Merkle proofs.
    /// Uses the configured request timeout and observes caller cancellation and session closure.</remarks>
    public async Task<LightClientUpdate> RequestLightClientUpdateAsync(ISession session, ulong period, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token);
        return await ExchangeAsync<LightClientUpdatesByRangeProtocol, Uint64Request, LightClientUpdate>(session, () => Tracked(timing, new Uint64Request(period)), cts, token, timing);
    }

    /// <summary>Fetches the peer's latest fork-decoded light-client finality update.</summary>
    /// <remarks>Checks response framing and fork context; the caller must authenticate the aggregate signature and finality proof.
    /// Uses the configured request timeout and observes caller cancellation and session closure.</remarks>
    public async Task<LightClientFinalityUpdate> RequestLightClientFinalityAsync(ISession session, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token);
        return await ExchangeAsync<LightClientFinalityUpdateProtocol, Uint64Request, LightClientFinalityUpdate>(session, () => Tracked(timing, new Uint64Request(0)), cts, token, timing);
    }

    /// <summary>Fetches the peer's latest fork-decoded light-client optimistic update.</summary>
    /// <remarks>Checks response framing and fork context; the caller must authenticate the aggregate signature and execution header proof.
    /// Uses the configured request timeout and observes caller cancellation and session closure.</remarks>
    public async Task<LightClientOptimisticUpdate> RequestLightClientOptimisticAsync(ISession session, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token);
        return await ExchangeAsync<LightClientOptimisticUpdateProtocol, Uint64Request, LightClientOptimisticUpdate>(session, () => Tracked(timing, new Uint64Request(0)), cts, token, timing);
    }

    public async Task<IReadOnlyList<DataColumnSidecar>> RequestDataColumnSidecarsByRangeAsync(ISession session, ulong startSlot, ulong count, ulong[] columns, CancellationToken token, RequestTiming? timing = null)
    {
        ConcurrentQueue<DataColumnSidecar> received = new();
        // A wedged stream open is cut at the fixed bound; only a peer that has delivered a chunk earns the scaled budget.
        using CancellationTokenSource cts = Timeout(session, token);
        TimeSpan budget = DataColumnSidecarsByRangeProtocol.ResponseBudget(count, columns.Length);
        try
        {
            ForkedDataColumnSidecars sidecars = await ExchangeAsync<DataColumnSidecarsByRangeProtocol, DataColumnSidecarsDial<DataColumnSidecarsByRangeRequest>, ForkedDataColumnSidecars>(
                session, () => new DataColumnSidecarsDial<DataColumnSidecarsByRangeRequest>(Tracked(timing, new DataColumnSidecarsByRangeRequest { StartSlot = startSlot, Count = count, Columns = columns }), Gloas: false, sidecar =>
                {
                    if (received.IsEmpty)
                    {
                        try
                        {
                            cts.CancelAfter(budget);
                        }
                        catch (ObjectDisposedException)
                        {
                            // The request already ended; a late chunk has nothing left to extend.
                        }
                    }

                    received.Enqueue(sidecar);
                }), cts, token, timing);
            return sidecars.Fulu;
        }
        catch (Exception e) when (!token.IsCancellationRequested && !received.IsEmpty)
        {
            throw new PartialSidecarsException(e, [.. received]);
        }
    }

    public async Task<IReadOnlyList<DataColumnSidecar>> RequestDataColumnSidecarsByRootAsync(ISession session, DataColumnsByRootIdentifier[] identifiers, CancellationToken token, RequestTiming? timing = null)
    {
        if (identifiers.Length == 0) return [];

        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(identifiers.Length));
        ForkedDataColumnSidecars sidecars = await ExchangeAsync<DataColumnSidecarsByRootProtocol, DataColumnSidecarsDial<DataColumnsByRootIdentifier[]>, ForkedDataColumnSidecars>(
            session, () => new DataColumnSidecarsDial<DataColumnsByRootIdentifier[]>(TrackedCopy(timing, identifiers), Gloas: false), cts, token, timing);
        return sidecars.Fulu;
    }

    /// <summary>The window must lie wholly in Gloas epochs.</summary>
    public async Task<IReadOnlyList<DataColumnSidecarGloas>> RequestGloasDataColumnSidecarsByRangeAsync(ISession session, ulong startSlot, ulong count, ulong[] columns, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(count));
        ForkedDataColumnSidecars sidecars = await ExchangeAsync<DataColumnSidecarsByRangeProtocol, DataColumnSidecarsDial<DataColumnSidecarsByRangeRequest>, ForkedDataColumnSidecars>(
            session, () => new DataColumnSidecarsDial<DataColumnSidecarsByRangeRequest>(Tracked(timing, new DataColumnSidecarsByRangeRequest { StartSlot = startSlot, Count = count, Columns = columns }), Gloas: true), cts, token, timing);
        return sidecars.Gloas;
    }

    public async Task<IReadOnlyList<DataColumnSidecarGloas>> RequestGloasDataColumnSidecarsByRootAsync(ISession session, DataColumnsByRootIdentifier[] identifiers, CancellationToken token, RequestTiming? timing = null)
    {
        if (identifiers.Length == 0) return [];

        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(identifiers.Length));
        ForkedDataColumnSidecars sidecars = await ExchangeAsync<DataColumnSidecarsByRootProtocol, DataColumnSidecarsDial<DataColumnsByRootIdentifier[]>, ForkedDataColumnSidecars>(
            session, () => new DataColumnSidecarsDial<DataColumnsByRootIdentifier[]>(TrackedCopy(timing, identifiers), Gloas: true), cts, token, timing);
        return sidecars.Gloas;
    }

    public async Task<IReadOnlyList<SignedExecutionPayloadEnvelope>> RequestExecutionPayloadEnvelopesByRangeAsync(ISession session, ulong startSlot, ulong count, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(count));
        return await ExchangeAsync<ExecutionPayloadEnvelopesByRangeProtocol, ExecutionPayloadEnvelopesByRangeRequest, IReadOnlyList<SignedExecutionPayloadEnvelope>>(
            session, () => Tracked(timing, new ExecutionPayloadEnvelopesByRangeRequest { StartSlot = startSlot, Count = count }), cts, token, timing);
    }

    public async Task<IReadOnlyList<SignedExecutionPayloadEnvelope>> RequestExecutionPayloadEnvelopesByRootAsync(ISession session, Hash256[] roots, CancellationToken token, RequestTiming? timing = null)
    {
        using CancellationTokenSource cts = Timeout(session, token, RequestTimeout + TimeSpan.FromSeconds(roots.Length));
        return await ExchangeAsync<ExecutionPayloadEnvelopesByRootProtocol, Hash256[], IReadOnlyList<SignedExecutionPayloadEnvelope>>(session, () => TrackedCopy(timing, roots), cts, token, timing);
    }

    /// <summary>Pings the peer with our metadata sequence number; returns theirs.</summary>
    public async Task<ulong> PingAsync(ISession session, CancellationToken token)
    {
        using CancellationTokenSource cts = Timeout(session, token);
        return await ExchangeControlAsync<Eth2PingProtocol, ulong>(session, _metadataSource.Current.SeqNumber, cts, token);
    }

    /// <param name="timeout">Bounds the request; the request timeout when omitted.</param>
    public async Task<MetaDataV3> RequestMetaDataAsync(ISession session, CancellationToken token, TimeSpan? timeout = null)
    {
        using CancellationTokenSource cts = Timeout(session, token, timeout);
        return await ExchangeControlAsync<MetaDataProtocolV3, MetaDataV3>(session, 0, cts, token);
    }

    /// <summary>Sends <c>goodbye</c> best-effort; failures are ignored since the peer is being dropped anyway.</summary>
    public async Task GoodbyeAsync(ISession session, ulong reason, CancellationToken token)
    {
        using CancellationTokenSource cts = Timeout(token, RequestTimeout);
        try
        {
            await ExchangeControlAsync<GoodbyeProtocol, ulong>(session, reason, cts, token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
        {
            if (_logger.IsTrace) _logger.Trace($"Goodbye to {session.RemoteAddress} failed: {e.Message}");
        }
    }

    // The pinned session dial faults its task with the protocol's AggregateException rather than the exception itself.
    private static bool IsExchangeFailure(Exception e) =>
        e is Eth2ReqRespException || (e as AggregateException)?.Flatten().InnerException is Eth2ReqRespException;

    private static CancellationTokenSource Timeout(CancellationToken token, TimeSpan timeout)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        return cts;
    }

    /// <summary>The caller's token, the session's end and the budget in one source; the request timeout when <paramref name="timeout"/> is omitted.</summary>
    private CancellationTokenSource Timeout(ISession session, CancellationToken token, TimeSpan? timeout = null)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token, session.Closed);
        cts.CancelAfter(timeout ?? RequestTimeout);
        return cts;
    }

    /// <summary>Runs one exchange under <paramref name="cts"/> (see <see cref="Timeout(ISession, CancellationToken, TimeSpan?)"/>) and names why it failed.</summary>
    /// <remarks>Networking req/resp requesting side distinguishes a local cancellation, a disconnected peer and an unanswered request.</remarks>
    /// <param name="request">Builds and tracks the request for this exchange.</param>
    private async Task<TResponse> ExchangeAsync<TProtocol, TRequest, TResponse>(ISession session, Func<TRequest> request, CancellationTokenSource cts, CancellationToken token, RequestTiming? timing)
        where TProtocol : ISessionProtocol<TRequest, TResponse>
    {
        long startedAt = Stopwatch.GetTimestamp();
        try
        {
            return await session.DialAsync<TProtocol, TRequest, TResponse>(request(), cts.Token);
        }
        catch (Exception e) when (!token.IsCancellationRequested && NameFailure(e, session, cts, timing, Stopwatch.GetElapsedTime(startedAt)) is { } named)
        {
            throw named;
        }
        finally
        {
            if (Metrics.BeaconChainReqRespOutboundMicros is not NoopMetricObserver)
            {
                Metrics.ObserveMicros(Metrics.BeaconChainReqRespOutboundMicros, startedAt, StableStringLabel.Get(typeof(TProtocol).Name));
            }
        }
    }

    private async Task<TResponse> ExchangeControlAsync<TProtocol, TResponse>(ISession session, ulong value, CancellationTokenSource cts, CancellationToken token)
        where TProtocol : ISessionProtocol<Uint64Request, TResponse>
    {
        RequestTiming timing = new();
        try
        {
            return await ExchangeAsync<TProtocol, Uint64Request, TResponse>(session, () => timing.Track(new Uint64Request(value)), cts, token, timing);
        }
        finally
        {
            _ = timing.Settled();
        }
    }

    /// <returns>The failure to throw in place of <paramref name="e"/>, or <c>null</c> when <paramref name="e"/> already says what happened.</returns>
    private Exception? NameFailure(Exception e, ISession session, CancellationTokenSource cts, RequestTiming? timing, TimeSpan elapsed)
    {
        string waitingFor = timing?.WaitingFor is { Length: > 0 } what ? $" {what}" : "";
        string after = $"after {ReqRespProtocolBase.Seconds(elapsed)}";
        if (session.Closed.IsCancellationRequested
            && !IsExchangeFailure(e))
        {
            return new PeerSessionClosedException($"peer disconnected {after}{waitingFor}: its libp2p session closed", e);
        }

        Exception cause = (e as AggregateException)?.Flatten().InnerException ?? e;
        if (cause is ChannelClosedException)
            return new EndOfStreamException($"peer closed the request stream {after}{waitingFor} while its session remained open", e);
        if (cause is EndOfStreamException) return cause;

        if (cause is TimeoutException protocolBound)
        {
            return protocolBound;
        }

        return e is OperationCanceledException
            ? new ReqRespTimeoutException(cts.IsCancellationRequested
                ? $"timed out {after}{waitingFor}: the request budget ran out"
                : $"ended {after}{waitingFor} without an answer: the libp2p layer cancelled the exchange", e)
            {
                ChannelNeverOpened = timing?.ChannelOpened == false,
            }
            : null;
    }

    private static T Tracked<T>(RequestTiming? timing, T request) where T : class => timing?.Track(request) ?? request;

    // The caller may pass the same array to requests running at once, and a timing must follow one request only.
    private static T[] TrackedCopy<T>(RequestTiming? timing, T[] request) => timing is null ? request : timing.Track<T[]>([.. request]);

    // The status source can hand the same object to requests running at once.
    private static StatusMessageV2 CopyOf(StatusMessageV2 status) => new()
    {
        ForkDigest = status.ForkDigest,
        FinalizedRoot = status.FinalizedRoot,
        FinalizedEpoch = status.FinalizedEpoch,
        HeadRoot = status.HeadRoot,
        HeadSlot = status.HeadSlot,
        EarliestAvailableSlot = status.EarliestAvailableSlot,
    };

    /// <summary>Loads a stored secp256k1 private key as the libp2p identity whose public key discovery derives from the same bytes.</summary>
    internal static Identity IdentityFromStoredKey(byte[] privateKey) => new(privateKey, KeyType.Secp256K1);

    private Identity LoadOrCreateIdentity()
    {
        byte[]? privateKey = _store.GetMetadata(IdentityMetadataKey);
        if (privateKey is not null)
        {
            return IdentityFromStoredKey(privateKey);
        }

        Identity identity = new(privateKey: null, KeyType.Secp256K1);
        _store.PutMetadata(IdentityMetadataKey, identity.PrivateKey!.Data.ToByteArray());
        if (_logger.IsInfo) _logger.Info($"Generated new beacon chain P2P identity {identity.PeerId}");
        return identity;
    }

    private void OnSessionConnected(ISession session)
    {
        // Runs on the library's continuation after ConnectedTo completed, so the slot is filled by now;
        // a throwing subscriber must not cost the session.
        try
        {
            if (_sessionInfo.TryGetValue(session, out TaskCompletionSource<SessionInfo>? slot) && slot.Task.IsCompletedSuccessfully)
            {
                SessionEstablished?.Invoke(session, slot.Task.Result);
            }
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Session-established handler failed for {session.RemoteAddress}", e);
        }
    }

    private TaskCompletionSource<SessionInfo> ObserveSession(ISession session)
    {
        TaskCompletionSource<SessionInfo> slot = _sessionInfo.GetValue(session,
            static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        CountSession(session.RemotePeerId);
        // Closure also ends the wait for Identify on unpublished replacement sessions.
        session.Closed.UnsafeRegister((_, token) =>
        {
            if (_sessionInfo.Remove(session, out TaskCompletionSource<SessionInfo>? closed))
            {
                closed.TrySetCanceled(token);
            }
        }, null);
        return slot;
    }

    private void CountSession(PeerId remotePeerId)
    {
        foreach (KeyValuePair<SessionWatch, byte> watch in _sessionWatches)
        {
            if (watch.Key.PeerId.Equals(remotePeerId))
            {
                watch.Key.Count();
            }
        }
    }

    private void OnListenAddressesChanged(object? sender, NotifyCollectionChangedEventArgs _)
    {
        // The library serializes changes to this collection while raising its notification.
        if (sender is ObservableCollection<Multiaddress> addresses)
        {
            Volatile.Write(ref _listenAddresses, [.. addresses]);
        }
    }

    private async ValueTask DisposePeerAsync(ILocalPeer peer)
    {
        peer.OnConnected -= OnSessionConnected;
        try
        {
            await peer.DisposeAsync();
        }
        finally
        {
            peer.ListenAddresses.CollectionChanged -= OnListenAddressesChanged;
            Volatile.Write(ref _listenAddresses, []);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_startCts is not null)
        {
            await _startCts.CancelAsync();
            _startCts.Dispose();
            _startCts = null;
        }

        if (_localPeer is not null)
        {
            await DisposePeerAsync(_localPeer);
        }

        await _serviceProvider.DisposeAsync();
    }

    /// <summary>
    /// Identifies sessions without publishing discovery records before peer admission, and records their direction.
    /// </summary>
    private sealed class BeaconLocalPeer : LocalPeer
    {
        private readonly BeaconP2P _owner;

        public BeaconLocalPeer(Identity identity, IPeerStore peerStore, IProtocolStackSettings settings, IdentifyNotifier notifier, ILoggerFactory? loggerFactory, BeaconP2P owner,
            PeerResourceLimits resourceLimits, TimeProvider timeProvider)
            : base(identity, peerStore, settings, loggerFactory: loggerFactory, resourceLimits: resourceLimits, timeProvider: timeProvider)
        {
            _owner = owner;
            notifier.TrackChanges(this);
        }

        protected override async Task ConnectedTo(ISession session, bool isDialer)
        {
            // One identify exchange verifies the remote identity and reads the agent string.
            TaskCompletionSource<SessionInfo> slot = _owner.ObserveSession(session);
            IdentifyResult answer;
            using CancellationTokenSource cts = new(IdentifyTimeout, _owner.IdentifyTime);
            try
            {
                answer = await session.DialAsync<IdentifyProtocol, IdentifyResult>(cts.Token);
            }
            catch (Exception e)
            {
                slot.TrySetCanceled();
                // Only our negotiation-and-read deadline is a timeout; closing the session cancels its dial too.
                if (cts.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _owner._identifyTimeouts);
                    throw new TimeoutException($"No identify answer from {session.RemoteAddress} within {IdentifyTimeout}", e);
                }

                throw;
            }

            slot.TrySetResult(new SessionInfo(isDialer ? PeerDirection.Outbound : PeerDirection.Inbound, answer.AgentVersion, answer));
        }
    }

    /// <summary>Only the creation delegate is captured: the stack settings and peer store go to the base
    /// class alone, which is what lets this stay a primary constructor without double-capturing them.</summary>
    private sealed class BeaconPeerFactory(IProtocolStackSettings settings, IPeerStore peerStore, IdentifyNotifier notifier, ILoggerFactory? loggerFactory, Func<Identity, ILocalPeer> create)
        : Libp2pStackPeerFactory(settings, peerStore, notifier, loggerFactory)
    {
        public override ILocalPeer Create(Identity? identity = null) => create(identity ?? new Identity(privateKey: null, KeyType.Secp256K1));
    }

    // Identify pushes may publish discovery addresses, so they must not bypass the peer manager's admission gate.
    internal sealed class AdmittedIdentifyPushProtocol(IProtocolStackSettings settings, IdentifyProtocolSettings identifySettings, BeaconPeerStore peerStore,
        Func<PeerId, CancellationToken, bool> canAcceptPush) : IdentifyPushProtocol(settings, identifySettings), ISessionListenerProtocol
    {
        private readonly IProtocolStackSettings _settings = settings;

        public new async Task ListenAsync(IChannel channel, ISessionContext context)
        {
            BeaconPeerStore.PushSource source = new(context, canAcceptPush);
            if (context.State.RemotePeerId is not { } peerId || !source.IsAdmitted(peerId))
            {
                await channel.CloseAsync();
                return;
            }

            // Verify without publishing. The connection may close while the Push is being read.
            if (peerStore.TryGetPeerInfo(peerId, out PeerMetadata? prior) && prior.PeerRecordSequence is { } sequence)
                context.State.RecordVerifiedPeerRecordSequence(sequence);
            IdentifyResult answer = await ReadAndVerifyIdentity(channel, context, isPush: true);
            RecordIdentify(peerStore, peerId, answer, _settings.Protocols is { } stack ? stack.Keys : [], source);
        }
    }
}
