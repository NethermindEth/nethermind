// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Config;
using Nethermind.Core;

namespace Nethermind.Network.Config;

public interface INetworkConfig : IConfig
{
    public const int DefaultNettyArenaOrder = 11;
    public const int DefaultMaxNettyArenaCount = 8;

    /// <remarks>
    /// User-facing override only. Code that needs the actual external IP must resolve it through
    /// <c>IIPResolver.Resolve</c> instead of reading this property, which is only set when the user
    /// supplies an override.
    /// </remarks>
    [ConfigItem(Description = $"The primary external IP address used for the legacy enode string, discovery, and peer filtering. Missing IPv4 or IPv6 addresses are resolved independently when `{nameof(EnableExternalIpResolution)}` is enabled; use this only to override the preferred primary address. An address family is advertised in the ENR only when every currently bound inbound transport serves it; only bound transports get port entries. Public external addresses (configured or resolved) refuse discovered private targets; configure them as static or trusted peers if required.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? ExternalIp { get; set; }

    /// <summary>
    /// Gets or sets the external IPv4 address to advertise.
    /// </summary>
    /// <remarks>
    /// When unset and <see cref="EnableExternalIpResolution"/> is enabled, the external IPv4 address is resolved automatically.
    /// This address is advertised only when every currently bound inbound transport serves IPv4.
    /// On platforms with dual-mode wildcard support, leave <see cref="LocalIp"/> unset or set it to
    /// <c>::</c> to advertise both automatically resolved families.
    /// </remarks>
    [ConfigItem(Description = $"The external IPv4 address to advertise. When unset and `{nameof(EnableExternalIpResolution)}` is enabled, it is resolved automatically. Its ENR entry is published only when every currently bound inbound transport serves IPv4; only bound transports get port entries.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? ExternalIpV4 { get; set; }

    /// <remarks>
    /// User-facing override only. Code that needs the actual external IPv6 address must resolve it
    /// through <c>IIPResolver.Resolve</c>. When unset and <see cref="EnableExternalIpResolution"/> is enabled,
    /// the external IPv6 address is resolved automatically.
    /// </remarks>
    [ConfigItem(Description = $"The external IPv6 address to advertise in the ENR. When unset and `{nameof(EnableExternalIpResolution)}` is enabled, it is resolved automatically. Its entry is published only when every currently bound inbound transport serves IPv6; only bound transports get port entries.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? ExternalIpV6 { get; set; }

    /// <summary>
    /// Gets or sets whether missing external IPv4 and IPv6 addresses available on active local interfaces are
    /// resolved through public HTTPS services.
    /// </summary>
    [ConfigItem(Description = "Whether to resolve missing external IPv4 and IPv6 addresses available on active local interfaces through public HTTPS services. Disable this for restricted networks; explicit external IP overrides are still used.", DefaultValue = "true")]
    bool EnableExternalIpResolution { get; set; }

    /// <remarks>
    /// User-facing override only. Code that needs the actual local IP must resolve it through
    /// <c>IIPResolver.Resolve</c> instead of reading this property, which is only set when the user
    /// supplies an override.
    /// </remarks>
    [ConfigItem(Description = "The local IP for inbound listeners. When unset, listeners try a dual-stack wildcard on supported platforms and fall back to IPv4 if it cannot bind; macOS uses IPv4 by default. Set to `0.0.0.0` for IPv4-only, `::` for a dual-stack wildcard, or a specific address to restrict listeners to that address and family. A private listener does not permit discovered private targets when the configured or resolved external address is public; configure them as static or trusted peers if required.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? LocalIp { get; set; }

    [ConfigItem(Description = $"A list of peers to keep connection for. Static peers are affected by `{nameof(MaxActivePeers)}`.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? StaticPeers { get; set; }

    [ConfigItem(Description = "The EIP-1459 node list to discover peers from, as `enrtree://<signer public key>@<domain>`. A bare domain is also accepted, but then the list signature is not verified. For the default of `all.<chain name>.ethdisco.net`, leave unspecified.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? DiscoveryDns { get; set; }

    [ConfigItem(Description = "Whether to use static peers only.", DefaultValue = "false")]
    bool OnlyStaticPeers { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, Description = "If 'false' then discovered node list will be cleared on each restart.", DefaultValue = "true")]
    bool IsPeersPersistenceOn { get; set; }

    [ConfigItem(Description = $"Deprecated. Use `{nameof(MaxActivePeers)}` instead. The max number of connected peers.", DefaultValue = "50", HiddenFromDocs = true)]
    int ActivePeersMaxCount { get; set; }

    [ConfigItem(Description = "The max number of priority peers. Can be overridden by a plugin.", DefaultValue = "0")]
    int PriorityPeersMaxCount { get; set; }

    [ConfigItem(Description = "The max allowed number of connected peers. One third is reserved for outbound connections. After a dialable candidate has been selected and five minutes pass without dialable candidates, the reserve falls to at most two slots. Each accepted outbound Hello restores the reserve by disconnecting at most one newest excess ordinary inbound peer. Static and trusted peers are exempt.", DefaultValue = "50")]
    int MaxActivePeers { get; set; }

    /// <summary>Maximum ordinary inbound connections awaiting an authenticated Hello. Privileged IPs have eight additional slots; zero disables all inbound connections.</summary>
    [ConfigItem(Description = "The maximum number of ordinary inbound connections awaiting an authenticated Hello. Privileged IPs have eight additional slots. Zero disables all inbound connections.", DefaultValue = "50")]
    int MaxPendingInboundConnections { get; set; }

    /// <remarks>
    /// Default 4 allows three NAT peers plus one spare. Slots last 3 s without AUTH or 5 s with AUTH (one Ack).
    /// Thirteen sources fill the 50-slot ordinary lane; IPv6 sources are /64, so one /60 or routed /56 suffices.
    /// Privileged slots are separate; filtered subnets still cost one Ack.
    /// </remarks>
    [ConfigItem(Description = "Maximum pending ordinary inbound connections per IPv4 address or IPv6 /64. Zero disables ordinary inbound connections.", DefaultValue = "4")]
    int MaxPendingInboundConnectionsPerSource { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "5000")]
    int PeersPersistenceInterval { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "250")]
    int PeersUpdateInterval { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "10000")]
    int P2PPingInterval { get; }

    [ConfigItem(Description = $"The UDP port number for incoming discovery connections. It's recommended to keep it the same as the TCP port (`{nameof(P2PPort)}`) because other values have not been tested yet.", DefaultValue = "30303", IsPortOption = true)]
    int DiscoveryPort { get; set; }

    [ConfigItem(Description = "The TCP port for incoming P2P connections.", DefaultValue = "30303", IsPortOption = true)]
    int P2PPort { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "2000")]
    int MaxPersistedPeerCount { get; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "2200")]
    int PersistedPeerCountCleanupThreshold { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "10000")]
    int MaxCandidatePeerCount { get; set; }

    [ConfigItem(DisabledForCli = true, HiddenFromDocs = true, DefaultValue = "11000")]
    int CandidatePeerCountCleanupThreshold { get; set; }

    [ConfigItem(DefaultValue = "false", Description = "Whether to enable a verbose diagnostic tracing.")]
    bool DiagTracerEnabled { get; set; }

    [Obsolete("Has no effect. The DotNetty RLPx transport has been removed.")]
    [ConfigItem(Description = "Deprecated. Has no effect. The DotNetty RLPx transport has been removed.", DefaultValue = "11", HiddenFromDocs = true)]
    int NettyArenaOrder { get; set; }

    [Obsolete("Has no effect. The DotNetty RLPx transport has been removed.")]
    [ConfigItem(Description = "Deprecated. Has no effect. The DotNetty RLPx transport has been removed.", DefaultValue = "8", HiddenFromDocs = true)]
    uint MaxNettyArenaCount { get; set; }

    [ConfigItem(DefaultValue = "[]", Description = "A comma-separated enode list to be used as boot nodes.", IsSensitiveWhenMasked = true)]
    NetworkNode[] Bootnodes { get; set; }

    [ConfigItem(DefaultValue = "false", Description = "Whether to enable automatic port forwarding via UPnP.")]
    bool EnableUPnP { get; set; }

    [ConfigItem(DefaultValue = "0", HiddenFromDocs = true, Description = "[TECHNICAL] Introduce a fixed latency for all p2p message send. Useful for testing higher latency network or simulate slower network for testing purpose.")]
    long SimulateSendLatencyMs { get; set; }

    [ConfigItem(DefaultValue = "0", HiddenFromDocs = true, Description = "[TECHNICAL] Number of concurrent outgoing connections. Reduce this if your ISP throttles from having open too many connections. Default is 0 which means same as processor count.")]
    int NumConcurrentOutgoingConnects { get; set; }

    [ConfigItem(DefaultValue = "20", HiddenFromDocs = true, Description = "[TECHNICAL] Max number of new outgoing connections per second. Default is 20.")]
    int MaxOutgoingConnectPerSec { get; set; }

    [ConfigItem(DefaultValue = "2000", HiddenFromDocs = true, Description = "[TECHNICAL] Outgoing connection timeout in ms. Default is 2 seconds.")]
    int ConnectTimeoutMs { get; set; }

    [ConfigItem(DefaultValue = "1", HiddenFromDocs = true, Description = "[TECHNICAL] Num of thread in final processing of network packet. Set to more than 1 if you have very fast internet.")]
    int ProcessingThreadCount { get; set; }

    [Obsolete("Has no effect. The DotNetty RLPx transport has been removed.")]
    [ConfigItem(Description = "Deprecated. Has no effect. The DotNetty RLPx transport has been removed.", DefaultValue = "Sockets", HiddenFromDocs = true)]
    RlpxTransport RlpxTransport { get; set; }

    [ConfigItem(DefaultValue = null, HiddenFromDocs = true, Description = "[TECHNICAL] Only allow peer with clientId matching this regex. Useful for testing. eg: 'besu' to only connect to BeSU")]
    string? ClientIdMatcher { get; set; }

    [ConfigItem(DefaultValue = "false", HiddenFromDocs = true, Description = "[TECHNICAL] Disable feeding ENR DNS records to discv4 table")]
    bool DisableDiscV4DnsFeeder { get; set; }

    [ConfigItem(DefaultValue = "1000", HiddenFromDocs = true, Description = "[TECHNICAL] Shutdown timeout when closing TCP port.")]
    long RlpxHostShutdownCloseTimeoutMs { get; set; }

    [ConfigItem(DefaultValue = ProductInfo.DefaultPublicClientIdFormat, Description = "A template string for the public client id provided to external clients. Allowed placeholders: `{name}` `{version}` `{versionPostfix}` `{os}` `{runtime}`.")]
    string PublicClientIdFormat { get; set; }

    [ConfigItem(DefaultValue = "true", Description = "Enable Enr discovery", HiddenFromDocs = true)]
    bool EnableEnrDiscovery { get; set; }

    [ConfigItem(DefaultValue = "true", Description = "Reject peers whose IP key was seen recently (time-windowed), using the peer IP filter.")]
    bool FilterPeersByRecentIp { get; set; }

    [ConfigItem(DefaultValue = "true", Description = "When filtering by recent IP, bucket peers by subnet (e.g., IPv4 /24, IPv6 /64) so multiple IPs in the same subnet share a single entry. If false, use exact IP addresses only.")]
    bool FilterPeersBySameSubnet { get; set; }

    [ConfigItem(DefaultValue = "true", Description = "Reject discovery nodes whose IP key was seen recently (time-windowed), using the peer IP filter.")]
    bool FilterDiscoveryNodesByRecentIp { get; set; }

    [ConfigItem(DefaultValue = "true", Description = "When filtering discovery nodes by recent IP, bucket discovery node IPs by subnet (e.g., IPv4 /24, IPv6 /64) so multiple discovery node IPs in the same subnet share a single entry. If false, use exact IP addresses only.")]
    bool FilterDiscoveryNodesBySameSubnet { get; set; }
}
