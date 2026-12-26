// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Enr;
using Nethermind.Network.P2P;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Rlpx;

/// <summary>
/// Decides which peers an RLPx host contacts or accepts, and on which endpoints it dials them.
/// </summary>
/// <remarks>Shared by the RLPx hosts, so that each one owns only its transport.</remarks>
internal sealed class RlpxDialPolicy
{
    private readonly NodeFilter _nodeFilter;
    private readonly InboundNodeFilter? _inboundNodeFilter;
    private readonly IPrivilegedIpProvider _privilegedIpProvider;
    private readonly PeerAddressPolicy _addressPolicy;
    private readonly IIPResolver.NethermindIp _localAddresses;
    private readonly NetworkListenerState _listenerState;
    private readonly int _localPort;
    private readonly int _maxPendingInboundConnections;
    private readonly int _maxPendingInboundConnectionsPerSource;
    private readonly PendingInboundSlots _pendingSlots;
    private readonly ILogger _logger;

    public RlpxDialPolicy(
        INetworkConfig networkConfig,
        IIPResolver.NethermindIp localAddresses,
        IPrivilegedIpProvider privilegedIpProvider,
        PeerAddressPolicy addressPolicy,
        NetworkListenerState listenerState,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(addressPolicy);
        _maxPendingInboundConnections = NetworkConfig.ValidateMaxPendingInboundConnections(networkConfig.MaxPendingInboundConnections);
        _maxPendingInboundConnectionsPerSource = NetworkConfig.ValidateMaxPendingInboundConnectionsPerSource(networkConfig.MaxPendingInboundConnectionsPerSource);
        _pendingSlots = new(_maxPendingInboundConnections, _maxPendingInboundConnectionsPerSource);
        _nodeFilter = NodeFilter.Create(networkConfig.MaxActivePeers, networkConfig.FilterPeersByRecentIp, networkConfig.FilterPeersBySameSubnet, localAddresses.ExternalIp);
        if (networkConfig.FilterPeersByRecentIp)
            _inboundNodeFilter = new(InboundNodeFilter.DefaultCapacity, !networkConfig.FilterPeersBySameSubnet, localAddresses.ExternalIp);
        _privilegedIpProvider = privilegedIpProvider;
        _addressPolicy = addressPolicy;
        _localAddresses = localAddresses;
        _listenerState = listenerState;
        _localPort = networkConfig.P2PPort;
        _logger = logger;
    }

    /// <summary>Gets the number of inbound connections holding a pending slot until their peer authenticates.</summary>
    public int PendingInboundConnections => _pendingSlots.Count;

    /// <summary>Privileged addresses (static and trusted nodes) bypass the recent-IP filter so they can always connect.</summary>
    public bool ShouldContact(IPAddress ip, bool exactOnly, RlpxSessionTracker sessions)
        => _privilegedIpProvider.IsPrivileged(ip) || (!HasLiveConnection(ip, exactOnly, sessions) && _nodeFilter.TryAccept(ip, exactOnly));

    private bool HasLiveConnection(IPAddress address, bool exactOnly, RlpxSessionTracker sessions)
        => _inboundNodeFilter is not null && sessions.HasLiveSource(_nodeFilter, _nodeFilter.GetKey(address, exactOnly), exactOnly);

    /// <summary>Reserves a pending slot for an inbound connection whose peer has not authenticated yet.</summary>
    /// <returns>The admission that returns the slot, or <see langword="null"/> if the connection is to be closed.</returns>
    public PendingInboundAdmission? TryAdmitInbound(Session session, Task connectionClosed, IPAddress remoteIp, RlpxSessionTracker sessions)
    {
        bool privileged = _privilegedIpProvider.IsPrivileged(remoteIp);
        if (!privileged && _inboundNodeFilter is not null &&
            (_inboundNodeFilter.WasRecentlyAccepted(remoteIp) || HasLiveConnection(remoteIp, false, sessions)))
        {
            if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| Rejecting inbound connection from filtered IP {remoteIp:hide}");
            return null;
        }

        PendingInboundSlots.Source source = PendingInboundSlots.Source.From(remoteIp);
        if (!_pendingSlots.TryReserve(source, privileged, out bool sourceLimitReached))
        {
            int limit = _maxPendingInboundConnections == 0 ? 0 : privileged ? PendingInboundSlots.PrivilegedLimit : _maxPendingInboundConnections;
            if (_logger.IsTrace) _logger.Trace($"Rejecting inbound connection from {remoteIp:hide}: pending {(sourceLimitReached ? "source" : "lane")} limit {(sourceLimitReached ? _maxPendingInboundConnectionsPerSource : limit)}, privileged {privileged}");
            return null;
        }

        return new PendingInboundAdmission(_pendingSlots, session, connectionClosed, privileged, source);
    }

    /// <summary>
    /// Tells whether to accept an inbound peer that sent its encryption handshake, rejecting sources already connected
    /// or accepted within the filter window.
    /// </summary>
    public bool AcceptsAuthenticatedInbound(ISession session, IPAddress remoteIp, RlpxSessionTracker sessions)
    {
        if (_inboundNodeFilter is null || _privilegedIpProvider.IsPrivileged(remoteIp))
            return true;

        HashSet<NodeFilter.IpSubnetKey> liveSources = [];
        sessions.CollectHandshakeCompletedSources(_nodeFilter, session.SessionId, liveSources);
        if (!liveSources.Contains(_nodeFilter.GetKey(remoteIp, false)) && _inboundNodeFilter.TryAccept(remoteIp, liveSources))
            return true;

        if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| Rejecting authenticated inbound connection from filtered IP {remoteIp:hide}");
        return false;
    }

    /// <summary>Refreshes the filter entry of a peer that sent or received a message.</summary>
    public void OnSessionActivity(Session session)
    {
        Node remoteNode = session.Node;
        if (session.Direction == ConnectionDirection.In)
            _inboundNodeFilter?.Touch(remoteNode.Address.Address);
        else
            _nodeFilter.Touch(remoteNode.Address.Address, remoteNode.IsStatic || remoteNode.IsBootnode);
    }

    /// <summary>Dials a node on its endpoint, then on the other address family its verified ENR advertises.</summary>
    /// <param name="node">The node to dial.</param>
    /// <param name="tryConnect">Dials one endpoint and tells whether the connection was established.</param>
    /// <param name="cancellationToken">Cancels the dial, including the fallback.</param>
    public async Task<bool> ConnectAsync(Node node, Func<Node, CancellationToken, Task<bool>> tryConnect, CancellationToken cancellationToken)
    {
        node = node.GetOutboundNode();
        if (_logger.IsTrace) _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} initiating OUT connection");

        PeerAddressPermissions allowNonRoutable = AllowsNonRoutableDial(node);
        bool primaryAccepted = IsDialEndpointAcceptable(node.Address, allowNonRoutable);
        if (!primaryAccepted)
        {
            if (_logger.IsTrace) TraceRejectedDialEndpoint(node, node.Address);
        }
        else if (await tryConnect(node, cancellationToken))
        {
            return true;
        }

        if (!TryGetEligibleAlternate(node, allowNonRoutable, out Node? alternate))
        {
            return false;
        }

        bool exactOnly = alternate.IsStatic || alternate.IsBootnode;
        bool privileged = _privilegedIpProvider.IsPrivileged(alternate.Address.Address);
        if (!privileged && !_nodeFilter.WouldAccept(alternate.Address.Address, exactOnly))
        {
            if (_logger.IsTrace) TraceFilteredDialEndpoint(alternate);
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_logger.IsDebug)
        {
            string reason = primaryAccepted ? "Failed to connect" : "Rejected dial endpoint";
            _logger.Debug($"{reason} for {node.ToString("s"):hide} on {node.Address:hide}, retrying on {alternate.Address:hide}");
        }

        bool connected = await tryConnect(alternate, cancellationToken);
        if (connected && !privileged)
        {
            _nodeFilter.Touch(alternate.Address.Address, exactOnly);
        }

        return connected;
    }

    /// <inheritdoc cref="IRlpxHost.IsEndpointRejected"/>
    public bool IsEndpointRejected(Node node)
    {
        node = node.GetOutboundNode();
        PeerAddressPermissions allowNonRoutable = AllowsNonRoutableDial(node);
        return !IsDialEndpointAcceptable(node.Address, allowNonRoutable) &&
            !TryGetEligibleAlternate(node, allowNonRoutable, out _);
    }

    private PeerAddressPermissions AllowsNonRoutableDial(Node node)
        => node.IsStatic || node.IsTrusted || node.IsBootnode ? PeerAddressPermissions.All : _addressPolicy.AllowedAddresses;

    private bool TryGetEligibleAlternate(Node node, PeerAddressPermissions allowNonRoutable, [NotNullWhen(true)] out Node? alternate)
    {
        if (TryCreateAlternateDialNode(node, PeerAddressPolicy.AllowsNonRoutable(node.Address.Address) ? allowNonRoutable : PeerAddressPermissions.None, out alternate) &&
            IsDialEndpointAcceptable(alternate.Address, allowNonRoutable)) return true;
        alternate = null;
        return false;
    }

    internal static bool TryCreateAlternateDialNode(Node node, PeerAddressPermissions allowNonRoutable, [NotNullWhen(true)] out Node? alternate)
    {
        NodeRecord? record = node.Enr;
        AddressFamily alternateFamily = node.Address.AddressFamily switch
        {
            AddressFamily.InterNetwork => AddressFamily.InterNetworkV6,
            AddressFamily.InterNetworkV6 => AddressFamily.InterNetwork,
            _ => AddressFamily.Unknown
        };
        bool familySupported = alternateFamily switch
        {
            AddressFamily.InterNetwork => Socket.OSSupportsIPv4,
            AddressFamily.InterNetworkV6 => Socket.OSSupportsIPv6,
            _ => false
        };
        if (!familySupported || record is null || !node.IsVerifiedEnr(record) ||
            !node.CanDialAlternateEnrAddress ||
            record.EnrSequence < node.HighestObservedEnrSequence ||
            !Node.TryFromEnr(record, alternateFamily, out alternate) ||
            alternate.Id != node.Id || alternate.Address.Equals(node.Address) ||
            (IPAddress.IsLoopback(alternate.Address.Address) && !IPAddress.IsLoopback(node.Address.Address)) ||
            !IsDialAddressAcceptable(alternate.Address.Address, allowNonRoutable))
        {
            alternate = null;
            return false;
        }

        alternate.MergeEnrStateFrom(node);
        alternate.IsStatic = node.IsStatic;
        alternate.IsTrusted = node.IsTrusted;
        alternate.IsBootnode = node.IsBootnode;
        return true;
    }

    internal static bool IsDialAddressAcceptable(IPAddress address, PeerAddressPermissions allowNonRoutable)
        => PeerAddressPolicy.IsAcceptable(address, allowNonRoutable);

    private bool IsDialEndpointAcceptable(IPEndPoint endpoint, PeerAddressPermissions allowNonRoutable)
        => endpoint.Port > 0 && IsDialAddressAcceptable(endpoint.Address, allowNonRoutable) &&
           !PeerAddressPolicy.IsSelfEndpoint(endpoint, _localAddresses.LocalIp, _localPort) &&
           !PeerAddressPolicy.IsSelfEndpoint(endpoint, _localAddresses.ExternalIp, _localPort) &&
           (_localAddresses.ExternalIpV4 is not { } ipv4 || !PeerAddressPolicy.IsSelfEndpoint(endpoint, ipv4, _localPort)) &&
           (_localAddresses.ExternalIpV6 is not { } ipv6 || !PeerAddressPolicy.IsSelfEndpoint(endpoint, ipv6, _localPort)) &&
           !PeerAddressPolicy.IsSelfEndpoint(endpoint, _listenerState.RlpxAddress ?? _listenerState.PreferredAddress, _localPort);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceRejectedDialEndpoint(Node node, IPEndPoint endpoint) =>
        _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} rejected OUT endpoint {endpoint:hide}");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TraceFilteredDialEndpoint(Node node) =>
        _logger.Trace($"|NetworkTrace| {node.ToString("s"):hide} rejected filtered OUT endpoint {node.Address:hide}");
}
