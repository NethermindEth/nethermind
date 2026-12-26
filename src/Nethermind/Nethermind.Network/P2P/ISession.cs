// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core.Crypto;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.Rlpx;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P
{
    public interface ISession : IDisposable
    {
        byte P2PVersion { get; }
        SessionState State { get; }
        SessionState BestStateReached { get; }
        bool IsClosing { get; }

        /// <summary>Gets whether outbound packets can currently be queued.</summary>
        /// <remarks>Session decorators must forward transport writability; the default refuses cell requests.</remarks>
        bool IsChannelWritable => false;

        /// <summary>Gets the inbound packet tracker shared with the transport pipeline.</summary>
        /// <remarks>Decorators must forward the tracker. The closed default disables correlated cell requests.</remarks>
        PacketReceiptTracker InboundReceipts => PacketReceiptTracker.Closed;

        /// <summary>
        /// Gets whether the transport channel has closed before delayed disconnect bookkeeping completes.
        /// </summary>
        bool IsChannelClosed { get; }

        /// <summary>
        /// Gets whether the transport channel cannot take new messages: its outgoing buffer is above the high watermark, or the channel is closed.
        /// </summary>
        bool IsOutboundBufferFull { get; }

        PublicKey? RemoteNodeId { get; }
        PublicKey? ObsoleteRemoteNodeId { get; }
        string? RemoteHost { get; set; }
        int RemotePort { get; set; }
        int LocalPort { get; }
        bool IsNetworkIdMatched { get; set; }
        ConnectionDirection Direction { get; }
        Guid SessionId { get; }
        Node Node { get; }
        DateTime LastPingUtc { get; set; }
        DateTime LastPongUtc { get; set; }
        void ReceiveMessage(ZeroPacket zeroPacket);

        /// <summary>
        /// Rejects an inbound message whose ID and size alone make it unacceptable, so that a transport can skip decoding its payload.
        /// </summary>
        /// <param name="packetType">The adaptive message ID.</param>
        /// <param name="size">The size of the uncompressed payload in bytes.</param>
        /// <returns>
        /// <see langword="true"/> when the message must be dropped: no protocol handles its ID, the session is closing,
        /// or its handler rejected it and started a disconnect.
        /// </returns>
        bool TryRejectMessage(int packetType, int size);

        int DeliverMessage<T>(T message) where T : P2PMessage;
        void EnableSnappy();

        IPingSender? PingSender { get; set; }

        void AddProtocolHandler(IProtocolHandler handler);

        bool TryGetProtocolHandler(string protocolCode, [NotNullWhen(true)] out IProtocolHandler? handler);

        void Init(byte p2PVersion, IPacketSender packetSender);

        /// <summary>
        /// Starts local disconnect (triggers disconnect on each protocolHandler, down to tcp disconnect)
        /// </summary>
        void InitiateDisconnect(DisconnectReason disconnectReason, string details);

        /// <summary>
        ///  Drop tcp connection after a delay
        /// </summary>
        void MarkDisconnected(DisconnectReason disconnectReason, DisconnectType disconnectType, string details);

        void Handshake(PublicKey handshakeRemoteNodeId);

        /// <summary>
        /// Marks an accepted Hello so pending inbound admission can be released.
        /// </summary>
        /// <remarks>The default does not release pending inbound admission after Hello; slots remain held until disconnect. Sessions owning admission slots must override it, and decorators must forward it.</remarks>
        void MarkAuthenticated() { }

        event EventHandler<DisconnectEventArgs> Disconnecting;
        event EventHandler<DisconnectEventArgs> Disconnected;
        event EventHandler<EventArgs> Initialized;
        event EventHandler<EventArgs> HandshakeComplete;
        event EventHandler<PeerEventArgs> MsgReceived;
        event EventHandler<PeerEventArgs> MsgDelivered;
    }
}
