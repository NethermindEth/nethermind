// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.Discovery.Discv4.Messages;

namespace Nethermind.Network.Discovery.Discv4;

public interface IMsgSender
{
    /// <summary>Sends <paramref name="discoveryMsg"/> to its far address.</summary>
    /// <returns><see langword="false"/> when the message could not be serialized or sent.</returns>
    Task<bool> SendMsg(DiscoveryMsg discoveryMsg);
}
