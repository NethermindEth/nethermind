// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;

namespace Nethermind.BeaconChain.Api;

/// <summary>The values <c>/eth/v1/config/spec</c> serves over those it derives from <see cref="BeaconChainSpec"/>.</summary>
/// <remarks>
/// A <c>BeaconChain.NetworkConfigFile</c> is checked only on the keys this node runs with (<see cref="BeaconNetworkConfig.ThrowIfContradicts"/>),
/// so of its values only those of <see cref="NetworkKeys"/> are served: the keys that describe the network but that this node does not run with,
/// and <c>MAX_BLOBS_PER_BLOCK_ELECTRA</c>, which the file agrees with only by effect while validator clients compare the value it sets.
/// Every other key keeps the value this node runs with.
/// </remarks>
/// <param name="Values">The single-valued keys to serve in place of the derived values.</param>
/// <param name="BlobSchedule">The <c>BLOB_SCHEDULE</c> to serve.</param>
public sealed record ConfigSpecOverrides(IReadOnlyDictionary<string, string> Values, BlobScheduleEntry[] BlobSchedule)
{
    /// <summary>The values of the network config file <paramref name="config"/> names, or none beyond <paramref name="spec"/>'s blob schedule for a built-in network.</summary>
    public static ConfigSpecOverrides For(BeaconChainSpec spec, IBeaconChainConfig config)
    {
        if (config.NetworkConfigFile is not { } networkConfigFile) return new(new Dictionary<string, string>(), spec.BlobSchedule);

        BeaconNetworkConfig networkConfig = BeaconNetworkConfig.Load(networkConfigFile, spec.ChainId);
        Dictionary<string, string> values = [];
        foreach (string key in NetworkKeys)
        {
            if (networkConfig.Scalars.TryGetValue(key, out string? value)) values[key] = value;
        }

        return new(values, networkConfig.BlobSchedule);
    }

    private static readonly string[] NetworkKeys =
    [
        "CONFIG_NAME", "MIN_GENESIS_ACTIVE_VALIDATOR_COUNT", "MIN_GENESIS_TIME", "GENESIS_DELAY",
        "TERMINAL_TOTAL_DIFFICULTY", "TERMINAL_BLOCK_HASH", "TERMINAL_BLOCK_HASH_ACTIVATION_EPOCH",
        "SECONDS_PER_ETH1_BLOCK", "ETH1_FOLLOW_DISTANCE", "DEPOSIT_NETWORK_ID", "MAX_BLOBS_PER_BLOCK_ELECTRA",
    ];
}
