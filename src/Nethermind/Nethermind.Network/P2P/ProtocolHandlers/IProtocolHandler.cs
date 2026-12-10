// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Network.Rlpx;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.ProtocolHandlers
{
    public interface IProtocolHandler : IDisposable
    {
        string Name { get; }
        byte ProtocolVersion { get; }
        string ProtocolCode { get; }
        int MessageIdSpaceSize { get; }
        void Init(IProtocolRegistrar registrar);
        void HandleMessage(ZeroPacket message);
        void DisconnectProtocol(DisconnectReason disconnectReason, string details);
    }
}
