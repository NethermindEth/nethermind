// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;

namespace Nethermind.Network.Discovery;

public class DiscoveryConfig : IDiscoveryConfig
{
    public int BucketSize { get; set; } = 16;

    public int BucketsCount { get; set; } = 256;

    public int Concurrency { get; set; } = 3;

    public int BitsPerHop { get; set; } = 2;

    public int MaxDiscoveryRounds { get; set; } = 8;

    public int EvictionCheckInterval { get; set; } = 75;

    public int SendNodeTimeout { get; set; } = 500;
    public long EnrTimeout { get; set; } = 1000;
    public long PingTimeout { get; set; } = 1000;
    public long MessageExpiryTime { get; set; } = 30000;
    public int BondWaitTime { get; set; } = 500;

    public int BootnodePongTimeout { get; set; } = 1000 * 100;

    public int PingRetryCount { get; set; } = 3;

    public int DiscoveryInterval { get; set; } = 1000 * 30;

    public int DiscoveryPersistenceInterval { get; set; } = 1000 * 180;

    public int DiscoveryNewCycleWaitTime { get; set; } = 50;

    public int UdpChannelCloseTimeout { get; set; } = 1000 * 5;

    public int MaxNodeLifecycleManagersCount { get; set; } = 8000;

    public int NodeLifecycleManagersCleanupCount { get; set; } = 4000;

    public float DropFullBucketNodeProbability { get; set; } = 0.05f;

    public int MaxOutgoingMessagePerSecond { get; set; } = 100;

    public NetworkNode[] Bootnodes { get; set; } = [];

    public bool UseDefaultDiscv5Bootnodes { get; set; } = true;

    public DiscoveryVersion DiscoveryVersion { get; set; } = DiscoveryVersion.V4;

    public bool EnableTopicDiscovery { get; set; } = true;

    public int ConcurrentDiscoveryJob { get; set; } = 10;
}

internal static class DiscoveryConfigExtensions
{
    public static bool IsTopicDiscoveryEnabled(this IDiscoveryConfig discoveryConfig)
        => discoveryConfig.EnableTopicDiscovery && (discoveryConfig.DiscoveryVersion & DiscoveryVersion.V5) != 0;
}
