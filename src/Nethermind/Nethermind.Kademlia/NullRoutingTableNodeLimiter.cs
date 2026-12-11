// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Kademlia;

/// <summary>
/// Admission policy that admits every node. It is the default <see cref="KademliaConfig{TNode}.NodeLimiter"/>,
/// so the routing table has a single mode whether or not a protocol configures a policy.
/// </summary>
public sealed class NullRoutingTableNodeLimiter<TNode> : IRoutingTableNodeLimiter<TNode>
{
    /// <summary>The shared instance; the limiter holds no state.</summary>
    public static readonly NullRoutingTableNodeLimiter<TNode> Instance = new();

    private NullRoutingTableNodeLimiter()
    {
    }

    /// <inheritdoc/>
    public bool TryAdmit(TNode node, ReadOnlySpan<TNode> bucketNodes) => true;

    /// <inheritdoc/>
    public void Release(TNode node)
    {
    }

    /// <inheritdoc/>
    public bool WouldAdmit(TNode node) => true;

    /// <inheritdoc/>
    public bool ProbeAdmit(TNode node, ReadOnlySpan<TNode> bucketNodes) => true;
}
