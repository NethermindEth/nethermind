// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Config;
using Nethermind.Core.Specs;
using Nethermind.Network;
using Nethermind.Network.Contract.P2P;
using Nethermind.Stats.Model;
using Nethermind.TxPool;

namespace Nethermind.Merge.Plugin;

/// <summary>Advertises EIP-8512 eth/74, which exchanges the EIP-8141 dependency proofs block sync needs, on a chain
/// scheduling EIP-8141, and EIP-8437 eth/75, which exchanges proof wrappers, on a node aggregating its mempool.</summary>
/// <remarks>
/// Runs after <see cref="MergeP2PCapabilityResolver"/>, whose post-merge capabilities it builds on, and changes only with
/// them. It is advertised once EIP-8141 is scheduled, not active: a session keeps its negotiated version, so a peer
/// connected before the fork would otherwise stay on eth/72.
/// </remarks>
public sealed class DependencyProofP2PCapabilityResolver(ITxPoolConfig txPoolConfig, ISpecProvider specProvider, IBlocksConfig blocksConfig)
    : IP2PCapabilityResolver
{
    private static readonly Capability Eth71 = new(Protocol.Eth, EthVersions.Eth71);
    private static readonly Capability Eth72 = new(Protocol.Eth, EthVersions.Eth72);
    private static readonly Capability Eth74 = new(Protocol.Eth, EthVersions.Eth74);
    private static readonly Capability Eth75 = new(Protocol.Eth, EthVersions.Eth75);

    public event Action? Changed { add { } remove { } }

    public void Resolve(ISet<Capability> capabilities)
    {
        if (!capabilities.Contains(Eth71) || !specProvider.GetFinalSpec().IsDependencyProofEnabled) return;

        // A node without blob support exchanges no cells, so before PeerDAS it can still take eth/72 as the base of eth/74;
        // otherwise a chain without EIP-7594 would never exchange dependency proofs.
        if (!txPoolConfig.BlobsSupport.IsEnabled()) capabilities.Add(Eth72);
        if (!capabilities.Contains(Eth72)) return;

        capabilities.Add(Eth74);
        if (blocksConfig.DependencyProofAggregation == DependencyProofAggregation.Mempool) capabilities.Add(Eth75);
    }
}
