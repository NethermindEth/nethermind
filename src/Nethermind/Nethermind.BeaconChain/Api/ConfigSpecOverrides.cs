// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;

namespace Nethermind.BeaconChain.Api;

/// <summary>The values <c>/eth/v1/config/spec</c> serves over those it derives from <see cref="BeaconChainSpec"/>.</summary>
/// <remarks>
/// A <c>BeaconChain.NetworkConfigFile</c> agrees with the spec the node runs with (<see cref="BeaconNetworkConfig.ThrowIfContradicts"/>),
/// but on the blob parameters only by effect, while validator clients compare the values it sets; so its values are served as written.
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
        return new(networkConfig.Scalars, networkConfig.BlobSchedule);
    }
}
