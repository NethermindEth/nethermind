// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FastEnumUtility;
using Nethermind.Config;
using Nethermind.Consensus.Scheduler;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.ProtocolHandlers;

public class P2PProtocolHandler(
    ISession session,
    IEnode enode,
    INodeStatsManager nodeStatsManager,
    IMessageSerializationService serializer,
    IBackgroundTaskScheduler backgroundTaskScheduler,
    ILogManager logManager,
    INetworkConfig networkConfig,
    TimeProvider? timeProvider = null)
    : ProtocolHandlerBase(session, nodeStatsManager, serializer, backgroundTaskScheduler, logManager, timeProvider), IPingSender, IP2PProtocolHandler
{
    /// <summary>Signature kept for handlers built against the earlier contract; uses the default network settings and the system clock.</summary>
    public P2PProtocolHandler(
        ISession session,
        IEnode enode,
        INodeStatsManager nodeStatsManager,
        IMessageSerializationService serializer,
        IBackgroundTaskScheduler backgroundTaskScheduler,
        ILogManager logManager)
        : this(session, enode, nodeStatsManager, serializer, backgroundTaskScheduler, logManager, new NetworkConfig(), TimeProvider.System)
    {
    }

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _pingInterval = TimeSpan.FromMilliseconds(networkConfig.P2PPingInterval);

    private const int MaxCapabilityCount = 64;
    /// <summary>
    /// Maximum size of a base protocol (p2p) message in bytes (2 KiB).
    /// </summary>
    public static readonly long BaseProtocolMaxMsgSize = 2.KiB;

    private TaskCompletionSource? _pongCompletionSource;
    private RecentPing? _recentPing;

    private sealed record RecentPing(TaskCompletionSource Source, long SentAt);
    private readonly INodeStatsManager _nodeStatsManager = nodeStatsManager ?? throw new ArgumentNullException(nameof(nodeStatsManager));
    private bool _sentHello;
    private bool _receivedHello;
    private bool _acceptedHello;
    private readonly List<Capability> _agreedCapabilities = [];
    private List<Capability> _availableCapabilities = [];

    private byte _protocolVersion = 5;

    public override byte ProtocolVersion => _protocolVersion;

    public override string ProtocolCode => Protocol.P2P;

    public override int MessageIdSpaceSize => 0x10;

    protected override TimeSpan InitTimeout => Session.Direction == ConnectionDirection.In ? Timeouts.P2PHello * (2d / 3d) : Timeouts.P2PHello;

    public IReadOnlyList<Capability> AgreedCapabilities { get { return _agreedCapabilities; } }
    public IReadOnlyList<Capability> AvailableCapabilities { get { return _availableCapabilities; } }
    private readonly List<Capability> _supportedCapabilities = [];

    public int ListenPort { get; } = session.LocalPort;
    private readonly PublicKey _localNodeId = enode.PublicKey;
    private string? RemoteClientId { get; set; }

    public void AddSupportedCapability(Capability capability)
    {
        if (_supportedCapabilities.Contains(capability))
        {
            return;
        }

        _supportedCapabilities.Add(capability);
    }

    public override void Init()
    {
        SendHello();

        // We are expecting to receive Hello message anytime from the handshake completion,
        // irrespective of sending Hello from our side
        _ = CheckProtocolInitTimeout(_timeProvider);
    }

    /// <inheritdoc/>
    public bool TryRejectMessage(int packetType, int size)
    {
        if (size > BaseProtocolMaxMsgSize)
        {
            DisconnectMessageTooLarge(size);
            return true;
        }

        if (packetType > P2PMessageCode.AddCapability)
        {
            DisconnectBreachOfProtocol($"Unknown P2P message type {packetType}");
            return true;
        }

        if (packetType == P2PMessageCode.Hello && _receivedHello)
        {
            DisconnectBreachOfProtocol("Repeated Hello message");
            return true;
        }

        return false;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void DisconnectMessageTooLarge(int size)
            => Session.InitiateDisconnect(DisconnectReason.MessageLimitsBreached, $"P2P message too large: {size} bytes, max {BaseProtocolMaxMsgSize} bytes");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DisconnectBreachOfProtocol(string details)
    {
        if (Logger.IsDebug) Logger.Debug($"{Session.RemoteNodeId:hide} {details:hide}");
        Session.InitiateDisconnect(DisconnectReason.BreachOfProtocol, details);
    }

    public override void HandleMessage(ZeroPacket msg)
    {
        int size = msg.Content.Length;

        if (TryRejectMessage(msg.PacketType, size))
        {
            return;
        }

        switch (msg.PacketType)
        {
            case P2PMessageCode.Hello:
                {
                    _receivedHello = true;
                    using HelloMessage helloMessage = Deserialize<HelloMessage>(msg);
                    _acceptedHello = HandleHello(helloMessage);
                    ReportIn(helloMessage, size);
                    if (!_acceptedHello) break;

                    // We need to initialize subprotocols in alphabetical order. Protocols are using AdaptiveId,
                    // which should be constant for the whole session. Some protocols (like Eth) are sending messages
                    // on initialization and we need to avoid changing theirs AdaptiveId by initializing protocols,
                    // which are alphabetically before already initialized ones.
                    string? previousProtocolCode = null;
                    while (TryGetNextAgreedCapability(previousProtocolCode, out Capability? capability))
                    {
                        previousProtocolCode = capability.ProtocolCode;
                        if (Logger.IsTrace) TraceStartingProtocolHandler(capability);
                        NotifySubprotocolRequested(capability.ProtocolCode, capability.Version);
                    }

                    break;
                }
            case P2PMessageCode.Disconnect:
                {
                    DisconnectMessage disconnectMessage;
                    try
                    {
                        disconnectMessage = Deserialize<DisconnectMessage>(msg);
                    }
                    catch (RlpReaderException)
                    {
                        // Even an unreadable reason means the remote peer requests immediate closure.
                        Close(EthDisconnectReason.Other);
                        break;
                    }
                    using (disconnectMessage)
                    {
                        ReportIn(disconnectMessage, size);

                        EthDisconnectReason disconnectReason =
                            (uint)disconnectMessage.Reason <= byte.MaxValue && FastEnum.IsDefined((EthDisconnectReason)disconnectMessage.Reason)
                                ? (EthDisconnectReason)disconnectMessage.Reason
                                : EthDisconnectReason.Other;

                        if (Logger.IsTrace) TraceDisconnect(disconnectMessage.Reason, disconnectReason);

                        Close(disconnectReason);
                    }
                    break;
                }
            case P2PMessageCode.Ping:
                {
                    if (Logger.IsTrace) TracePing();
                    HandlePing();
                    ReportIn("Ping", size);
                    break;
                }
            case P2PMessageCode.Pong:
                {
                    if (Logger.IsTrace) TracePong();
                    HandlePong();
                    ReportIn("Pong", size);
                    break;
                }
            case P2PMessageCode.AddCapability:
                {
                    if (!_acceptedHello || Session.IsClosing)
                    {
                        DisconnectBreachOfProtocol("AddCapability before accepted Hello");
                        break;
                    }

                    using AddCapabilityMessage message = Deserialize<AddCapabilityMessage>(msg);
                    Capability capability = message.Capability;
                    if (_availableCapabilities.Contains(capability))
                    {
                        if (Logger.IsTrace) TraceDuplicateCapability(capability);
                        break;
                    }

                    if (_availableCapabilities.Count >= MaxCapabilityCount)
                    {
                        DisconnectTooManyCapabilities();
                        break;
                    }

                    _availableCapabilities.Add(capability);
                    if (!_supportedCapabilities.Contains(capability))
                    {
                        if (Logger.IsTrace) TraceUnsupportedCapability(capability);
                        break;
                    }

                    _agreedCapabilities.Add(capability);
                    if (Logger.IsTrace) TraceStartingHandler(capability);
                    NotifySubprotocolRequested(capability.ProtocolCode, capability.Version);
                    break;
                }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceStartingProtocolHandler(Capability capability)
            => Logger.Trace($"{Session:hide} Starting protocolHandler for {capability.ProtocolCode} v{capability.Version} on {Session.RemotePort:hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceDisconnect(int reason, EthDisconnectReason disconnectReason)
        {
            if (reason != (int)disconnectReason)
                Logger.Trace($"{Session:hide} unknown disconnect reason ({reason}) on {Session.RemotePort:hide}");
            else
                Logger.Trace($"{Session:hide} Received disconnect ({disconnectReason}) on {Session.RemotePort:hide}");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TracePing()
            => Logger.Trace($"{Session:hide} Received PING on {Session.RemotePort:hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TracePong()
            => Logger.Trace($"{Session:hide} Received PONG on {Session.RemotePort:hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceDuplicateCapability(Capability capability)
            => Logger.Trace($"{Session.RemoteNodeId:hide} duplicate capability {capability} ignored on {Session.RemotePort:hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void DisconnectTooManyCapabilities()
            => Session.InitiateDisconnect(DisconnectReason.MessageLimitsBreached, $"Too many capabilities advertised: {_availableCapabilities.Count + 1}, max {MaxCapabilityCount}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceUnsupportedCapability(Capability capability)
            => Logger.Trace($"{Session.RemoteNodeId:hide} advertised unsupported capability {capability} on {Session.RemotePort:hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceStartingHandler(Capability capability)
            => Logger.Trace($"{Session.RemoteNodeId:hide} Starting handler for {capability} on {Session.RemotePort:hide}");
    }

    private bool TryGetNextAgreedCapability(string? previousProtocolCode, [NotNullWhen(true)] out Capability? nextCapability)
    {
        nextCapability = null;
        for (int i = 0; i < _agreedCapabilities.Count; i++)
        {
            Capability candidate = _agreedCapabilities[i];
            string candidateProtocolCode = candidate.ProtocolCode;
            if (previousProtocolCode is not null && string.CompareOrdinal(candidateProtocolCode, previousProtocolCode) <= 0)
            {
                continue;
            }

            if (nextCapability is null)
            {
                nextCapability = candidate;
                continue;
            }

            int protocolComparison = string.CompareOrdinal(candidateProtocolCode, nextCapability.ProtocolCode);
            if (protocolComparison < 0 || (protocolComparison == 0 && candidate.Version > nextCapability.Version))
            {
                nextCapability = candidate;
            }
        }

        return nextCapability is not null;
    }

    private bool HandleHello(HelloMessage hello)
    {
        bool isInbound = !_sentHello;

        if (Logger.IsTrace) TraceReceivedHello();

        // Snappy applies to every message once both sides have sent a v5+ Hello, so it must be on before
        // any check below, or later admission, can send a Disconnect. ProtocolVersion is still ours here.
        if (ProtocolVersion >= 5 && hello.P2PVersion >= 5)
        {
            Session.EnableSnappy();
        }

        if (hello.NodeId == _localNodeId || Session.RemoteNodeId == _localNodeId)
        {
            if (Logger.IsDebug) Logger.Debug($"Disconnecting {Session:hide}: remote identity is this node's own identity");
            Session.InitiateDisconnect(DisconnectReason.IdentitySameAsSelf, "connection to self");
            return false;
        }

        // Nothing from the Hello may be applied until the identity it claims agrees with the authenticated one.
        if (!hello.NodeId.Equals(Session.RemoteNodeId))
        {
            if (Logger.IsDebug) DebugInconsistentNodeId(hello, isInbound);
            Session.InitiateDisconnect(DisconnectReason.UnexpectedIdentity,
                $"expected {Session.RemoteNodeId}, received hello with {hello.NodeId}");
            return false;
        }

        RemoteClientId = hello.ClientId;
        Session.Node.ClientId = hello.ClientId;

        if (Logger.IsTrace) TraceInitiating(hello);

        // https://github.com/ethereum/EIPs/blob/master/EIPS/eip-8.md
        // Clients implementing a newer version simply send a packet with higher version and possibly additional list elements.
        // * If such a packet is received by a node with lower version,
        //   it will blindly assume that the remote end is backwards-compatible and respond with the old handshake.
        // * If the packet is received by a node with equal version,
        //   new features of the protocol can be used.
        // * If the packet is received by a node with higher version,
        //   it can enable backwards-compatibility logic or drop the connection.

        _protocolVersion = Math.Min(ProtocolVersion, hello.P2PVersion);

        IOwnedReadOnlyList<Capability>? capabilities = hello.Capabilities;
        ReadOnlySpan<Capability> capabilitiesSpan = capabilities.AsSpan();
        _availableCapabilities = [with(capabilitiesSpan.Length)];
        foreach (Capability theirCapability in capabilitiesSpan)
        {
            _availableCapabilities.Add(theirCapability);
            if (_supportedCapabilities.Contains(theirCapability))
            {
                if (Logger.IsTrace) TraceAgreedCapability(theirCapability);
                _agreedCapabilities.Add(theirCapability);
            }
            else
            {
                if (Logger.IsTrace) TraceCapabilityNotSupported(theirCapability);
            }
        }

        if (_agreedCapabilities.TrueForAll(static capability => capability.ProtocolCode == Protocol.Snap))
        {
            _nodeStatsManager.ReportFailedValidation(Session.Node, CompatibilityValidationType.Capabilities);
            DisconnectNoCapabilityMatched(capabilities);
            return false;
        }

        ReceivedProtocolInitMsg(hello);

        P2PProtocolInitializedEventArgs eventArgs = new(this)
        {
            P2PVersion = ProtocolVersion,
            ClientId = RemoteClientId,
            Capabilities = _availableCapabilities,
            ListenPort = hello.ListenPort
        };

        NotifyProtocolInitialized(eventArgs);
        if (!Session.IsClosing) Session.MarkAuthenticated();
        return !Session.IsClosing;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceReceivedHello()
            => Logger.Trace($"{Session:hide} P2P received hello.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void DebugInconsistentNodeId(HelloMessage hello, bool isInbound)
            => Logger.Debug($"Inconsistent Node ID details - expected {Session.RemoteNodeId:hide}, received hello with {hello.NodeId:hide} on {(isInbound ? "IN connection" : "OUT connection")}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceInitiating(HelloMessage hello)
            => Logger.Trace($"{Session.RemoteNodeId:hide} P2P initiating {(isInbound ? "inbound" : "outbound")} {hello.Protocol}.{hello.P2PVersion} on {hello.ListenPort:hide} ({hello.ClientId:hide})");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceAgreedCapability(Capability capability)
            => Logger.Trace($"{Session.RemoteNodeId:hide} Agreed on {capability.ProtocolCode} v{capability.Version}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceCapabilityNotSupported(Capability capability)
            => Logger.Trace($"{Session.RemoteNodeId:hide} Capability not supported {capability.ProtocolCode} v{capability.Version}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void DisconnectNoCapabilityMatched(IOwnedReadOnlyList<Capability> capabilities)
            => Session.InitiateDisconnect(DisconnectReason.NoCapabilityMatched, $"capabilities: {string.Join(", ", capabilities)}");
    }

    public async Task<bool> SendPing()
    {
        TaskCompletionSource newSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource? previousSource =
            Interlocked.CompareExchange(ref _pongCompletionSource, newSource, null);

        if (previousSource is not null)
        {
            if (Logger.IsWarn) WarnDuplicatePing();
            return previousSource.Task.IsCompletedSuccessfully;
        }

        Task pongTask = newSource.Task;

        if (Logger.IsTrace) TraceSendingPing();

        Volatile.Write(ref _recentPing, new RecentPing(newSource, _timeProvider.GetTimestamp()));
        Send(PingMessage.Instance);

        _nodeStatsManager.ReportEvent(Session.Node, NodeStatsEventType.P2PPingOut);
        long startTime = _timeProvider.GetTimestamp();

        using CancellationTokenSource delayCancellation = new();
        try
        {
            Task firstTask = await Task.WhenAny(pongTask, Task.Delay(Timeouts.P2PPing, _timeProvider, delayCancellation.Token));
            if (firstTask != pongTask)
            {
                _nodeStatsManager.ReportTransferSpeedEvent(
                    Session.Node,
                    TransferSpeedType.Latency,
                    (long)Timeouts.P2PPing.TotalMilliseconds);
                return false;
            }

            long latency = (long)_timeProvider.GetElapsedTime(startTime).TotalMilliseconds;
            _nodeStatsManager.ReportTransferSpeedEvent(Session.Node, TransferSpeedType.Latency, latency);
            return true;
        }
        finally
        {
            delayCancellation.Cancel();
            Interlocked.CompareExchange(ref _pongCompletionSource, null, newSource);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void WarnDuplicatePing()
            => Logger.Warn($"Another ping request in process: {Session.Node?.ToString("c"):hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceSendingPing()
            => Logger.Trace($"{Session:hide} P2P sending ping on {Session.RemotePort:hide} ({RemoteClientId:hide})");
    }

    public override void DisconnectProtocol(DisconnectReason disconnectReason, string details)
    {
        if (Logger.IsTrace) TraceSendingDisconnect(disconnectReason, details);
        if (NetworkDiagTracer.IsEnabled) ReportDisconnect(disconnectReason, details);

        DisconnectMessage message = new(disconnectReason.ToEthDisconnectReason());
        Send(message);
        Dispose();

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceSendingDisconnect(DisconnectReason reason, string details)
            => Logger.Trace($"Sending disconnect {reason} ({details:hide}) to {Session.Node.ToString("s"):hide}");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void ReportDisconnect(DisconnectReason reason, string details)
            => NetworkDiagTracer.ReportDisconnect(Session.Node.Address, $"Local {reason} {details}");
    }

    private void SendHello()
    {
        if (Logger.IsTrace) TraceSendingHello();

        HelloMessage helloMessage = new()
        {
            Capabilities = _supportedCapabilities.ToPooledList(),
            ClientId = ProductInfo.PublicClientId,
            NodeId = _localNodeId,
            ListenPort = ListenPort,
            P2PVersion = ProtocolVersion
        };

        _sentHello = true;
        Send(helloMessage);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceSendingHello()
            => Logger.Trace($"{Session:hide} {Name} sending hello with Client ID {ProductInfo.PublicClientId}, protocol {Name}, listen port {ListenPort}");
    }

    private void HandlePing()
    {
        if (Logger.IsTrace) TraceRespondingToPing();
        Send(PongMessage.Instance);

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceRespondingToPing()
            => Logger.Trace($"{Session:hide} P2P responding to ping");
    }

    private void Close(EthDisconnectReason ethDisconnectReason)
    {
        Dispose();
        if (Logger.IsTrace) TraceReceivedDisconnect(ethDisconnectReason);

        // Received disconnect message, triggering direct TCP disconnection
        Session.MarkDisconnected(ethDisconnectReason.ToDisconnectReason(), DisconnectType.Remote, "message");

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceReceivedDisconnect(EthDisconnectReason reason)
            => Logger.Trace($"{Session:hide} P2P received disconnect [{reason}]");
    }

    public override string Name => Protocol.P2P;

    private void HandlePong()
    {
        TaskCompletionSource? source = Volatile.Read(ref _pongCompletionSource);
        if (source is null)
        {
            RecentPing? recent = Volatile.Read(ref _recentPing);
            if (recent is null || _timeProvider.GetElapsedTime(recent.SentAt) >= _pingInterval) return;
            source = recent.Source;
        }
        if (!source.TrySetResult()) return;

        if (Logger.IsTrace) TraceHandlingPong();
        _nodeStatsManager.ReportEvent(Session.Node, NodeStatsEventType.P2PPingIn);
        // A pong after the per-ping timeout still proves the peer answers (#12811). Credit a recent ping
        // so the session monitor does not reap slow peers, while unsolicited and duplicate pongs stay ignored.
        Session.LastPongUtc = _timeProvider.GetUtcNow().UtcDateTime;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceHandlingPong()
            => Logger.Trace($"{Session:hide} sending P2P pong");
    }

    public override void Dispose() { }

    public IReadOnlyList<Capability> GetCapabilities() =>
        _agreedCapabilities.Count > 0 ? _agreedCapabilities : _supportedCapabilities;
}
