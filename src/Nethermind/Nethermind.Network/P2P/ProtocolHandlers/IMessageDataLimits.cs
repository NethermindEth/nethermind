// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.P2P.ProtocolHandlers;

/// <summary>Implemented by a protocol handler whose messages have a tighter size cap than the transport's, so a session
/// refuses an oversized message from its advertised uncompressed size, before decompressing it.</summary>
public interface IMessageDataLimits
{
    /// <summary>The largest message data the protocol accepts for <paramref name="messageId"/>.</summary>
    /// <returns><see cref="int.MaxValue"/> when only the transport's bound applies.</returns>
    int GetMaxMessageDataLength(int messageId);
}
