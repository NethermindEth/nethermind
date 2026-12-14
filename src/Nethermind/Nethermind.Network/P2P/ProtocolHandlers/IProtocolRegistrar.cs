// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.P2P.EventArg;

namespace Nethermind.Network.P2P.ProtocolHandlers;

/// <summary>
/// Receives protocol lifecycle notifications from the handlers it initialized via <see cref="IProtocolHandler.Init"/>.
/// </summary>
public interface IProtocolRegistrar
{
    void OnProtocolInitialized(ISession session, ProtocolHandlerBase handler, ProtocolInitializedEventArgs args);

    void OnSubprotocolRequested(ISession session, ProtocolHandlerBase handler, string protocolCode, int version);
}
