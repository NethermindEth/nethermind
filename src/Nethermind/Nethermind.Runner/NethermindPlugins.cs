// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;

namespace Nethermind.Runner;

public static class NethermindPlugins
{
    public static readonly IReadOnlyList<Type> EmbeddedPlugins =
    [
        typeof(Nethermind.PortfolioViewer.Plugin.PortfolioViewerPlugin),
        typeof(Nethermind.BalRecorder.BalRecorderPlugin),
        typeof(Nethermind.BeaconChain.BeaconChainPlugin),
        typeof(Nethermind.BlockProfiler.BlockProfilerPlugin),
        typeof(Nethermind.CensorshipDetector.Plugin.CensorshipDetectorPlugin),
        typeof(Nethermind.Consensus.AuRa.AuRaPlugin),
        typeof(Nethermind.Consensus.Clique.CliquePlugin),
        typeof(Nethermind.Consensus.Ethash.EthashPlugin),
        typeof(Nethermind.Consensus.Ethash.NethDevPlugin),
        typeof(Nethermind.Eez.EezRollup0Plugin),
        typeof(Nethermind.Eez.EezRollupXPlugin),
        typeof(Nethermind.EthStats.EthStatsPlugin),
        typeof(Nethermind.Flashbots.Flashbots),
        typeof(Nethermind.HealthChecks.HealthChecksPlugin),
        typeof(Nethermind.Hive.HivePlugin),
        typeof(Nethermind.Init.Snapshot.SnapshotPlugin),
        typeof(Nethermind.Mcp.Plugin.McpPlugin),
        typeof(Nethermind.Merge.AuRa.AuRaMergePlugin),
        typeof(Nethermind.Merge.Plugin.MergePlugin),
        typeof(Nethermind.Monitoring.MonitoringPlugin),
        typeof(Nethermind.Optimism.OptimismPlugin),
        typeof(Nethermind.SendPolicy.Plugin.SendPolicyPlugin),
        typeof(Nethermind.Taiko.TaikoPlugin),
        typeof(Nethermind.UPnP.Plugin.UPnPPlugin),
        typeof(Nethermind.Xdc.XdcPlugin),
        typeof(Nethermind.Xdc.XdcSubnetPlugin),
        typeof(Nethermind.StateDiffsWriter.StateDiffsWriterPlugin),
    ];
}
