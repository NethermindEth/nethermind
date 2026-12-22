// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.Enr
{
    /// <summary>
    /// A string identifying an ENR entry type.
    /// </summary>
    public static class EnrContentKey
    {
        /// <summary>
        /// ETH info
        /// </summary>
        public const string Eth = "eth";
        public static ReadOnlySpan<byte> EthU8 => "eth"u8;

        /// <summary>
        /// Consensus-layer information.
        /// </summary>
        public const string Eth2 = "eth2";
        public static ReadOnlySpan<byte> Eth2U8 => "eth2"u8;

        /// <summary>
        /// Name of identity scheme, e.g. "v4"
        /// </summary>
        public const string Id = "id";
        public static ReadOnlySpan<byte> IdU8 => "id"u8;

        /// <summary>
        /// IPv4 address, 4 bytes
        /// </summary>
        public const string Ip = "ip";
        public static ReadOnlySpan<byte> IpU8 => "ip"u8;

        /// <summary>
        /// IPv6 address, 16 bytes
        /// </summary>
        public const string Ip6 = "ip6";
        public static ReadOnlySpan<byte> Ip6U8 => "ip6"u8;

        /// <summary>
        /// Compressed secp256k1 public key, 33 bytes
        /// </summary>
        public const string SecP256k1 = "secp256k1";
        public static ReadOnlySpan<byte> SecP256k1U8 => "secp256k1"u8;

        /// <summary>
        /// Snap protocol support, a list of served snap versions; empty means snap/1 only
        /// </summary>
        public const string Snap = "snap";
        public static ReadOnlySpan<byte> SnapU8 => "snap"u8;

        /// <summary>
        /// TCP port, big endian integer
        /// </summary>
        public const string Tcp = "tcp";
        public static ReadOnlySpan<byte> TcpU8 => "tcp"u8;

        /// <summary>
        /// IPv6-specific TCP port, big endian integer
        /// </summary>
        public const string Tcp6 = "tcp6";
        public static ReadOnlySpan<byte> Tcp6U8 => "tcp6"u8;

        /// <summary>
        /// IPv4 libp2p QUIC port, big endian integer
        /// </summary>
        public const string Quic = "quic";
        public static ReadOnlySpan<byte> QuicU8 => "quic"u8;

        /// <summary>
        /// IPv6-specific libp2p QUIC port, big endian integer
        /// </summary>
        public const string Quic6 = "quic6";
        public static ReadOnlySpan<byte> Quic6U8 => "quic6"u8;

        /// <summary>
        /// UDP port, big endian integer
        /// </summary>
        public const string Udp = "udp";
        public static ReadOnlySpan<byte> UdpU8 => "udp"u8;

        /// <summary>
        /// Topic discovery protocol version.
        /// </summary>
        public const string TopicDiscovery = "td";
        public static ReadOnlySpan<byte> TopicDiscoveryU8 => "td"u8;

        /// <summary>
        /// IPv6-specific UDP port, big endian integer
        /// </summary>
        public const string Udp6 = "udp6";
        public static ReadOnlySpan<byte> Udp6U8 => "udp6"u8;
    }
}
