// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Eez.Sequencer;

namespace Nethermind.Eez.Config;

public static class EezConfigExtensions
{
    /// <summary>The multiaddresses of <see cref="IEezConfig.P2PStaticPeers"/>, a comma-separated list as in <c>Network.StaticPeers</c>.</summary>
    public static string[] StaticPeerAddresses(this IEezConfig config) =>
        config.P2PStaticPeers?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    /// <summary>The most L2 blocks one batch settles, <see cref="RollupTiming.MaxBlocksPerCatchup"/> when unset.</summary>
    public static ulong BlocksPerBatch(this IEezConfig config) => config.MaxBlocksPerBatch ?? RollupTiming.MaxBlocksPerCatchup;
}
