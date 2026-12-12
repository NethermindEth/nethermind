// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Eez.Config;

public static class EezConfigExtensions
{
    /// <summary>The multiaddresses of <see cref="IEezConfig.P2PStaticPeers"/>, a comma-separated list as in <c>Network.StaticPeers</c>.</summary>
    public static string[] StaticPeerAddresses(this IEezConfig config) =>
        config.P2PStaticPeers?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}
