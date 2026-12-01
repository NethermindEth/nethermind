// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V74;

/// <summary>The dependency proof bytes this node serves per second across all <c>eth/74</c> connections, split equally
/// between the nodes requesting proofs.</summary>
/// <remarks>
/// <para>The node-wide rate is a hard cap: every proof served is taken from one bucket refilled at it, up to one second's
/// worth, which may go below zero only by the proof that empties it.</para>
/// <para>On top of it, each node draws from an allowance refilled at an equal split among the nodes that requested within the
/// last second and one more, up to one second's worth, so no node drains the bucket and a newcomer finds room in it. A node
/// starts with one response's worth at most, and its allowance is kept by node ID across reconnections, so reconnecting
/// refreshes nothing. A response may overdraw the allowance by its last proof, which later responses repay, so a proof
/// larger than the share is still served.</para>
/// </remarks>
public sealed class DependencyProofServingBudget
{
    /// <summary>Four peers' worth of the per-peer rate, <see cref="Eth74Protocol.MaxServedUnitsPerSecond"/> units of
    /// <see cref="Eth74Protocol.ServeBudgetUnit"/> (16 MiB/s): a lone peer still gets one maximal proof a second, leaving the
    /// other half for a newcomer.</summary>
    internal const long MaxServedBytesPerSecond = 4L * Eth74Protocol.MaxServedUnitsPerSecond * Eth74Protocol.ServeBudgetUnit;

    /// <summary>Node allowances remembered, beyond the connected peers, as the <c>eth/75</c> node budgets are.</summary>
    private const int NodeCapacity = 4096;

    private readonly Lock _lock = new();
    private readonly HashSet<Allowance> _connections = [];
    private readonly LruCache<PublicKey, NodeAllowance> _nodes = new(NodeCapacity, "dependency proof serving allowances");
    private double _bytes = MaxServedBytesPerSecond;
    private long _refilledAt = Stopwatch.GetTimestamp();

    /// <summary>Whether the node-wide bucket has room, checked before a proof is read.</summary>
    internal bool HasRoom()
    {
        lock (_lock) return Refill(Stopwatch.GetTimestamp()) > 0;
    }

    /// <summary>Takes <paramref name="length"/> served bytes from the node-wide bucket, unless it is spent.</summary>
    internal bool TryTake(long length)
    {
        lock (_lock)
        {
            if (Refill(Stopwatch.GetTimestamp()) <= 0) return false;
            _bytes -= length;
            return true;
        }
    }

    /// <summary>Adds a connection of <paramref name="nodeId"/> to the split, until its allowance is disposed.</summary>
    internal Allowance Join(PublicKey nodeId)
    {
        lock (_lock)
        {
            if (!_nodes.TryGet(nodeId, out NodeAllowance? node))
            {
                node = new NodeAllowance();
                _nodes.Set(nodeId, node);
            }

            Allowance allowance = new(this, node);
            _connections.Add(allowance);
            return allowance;
        }
    }

    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private double Refill(long now)
    {
        _bytes = Math.Min(MaxServedBytesPerSecond, _bytes + (double)(now - _refilledAt) * MaxServedBytesPerSecond / Stopwatch.Frequency);
        _refilledAt = now;
        return _bytes;
    }

    /// <summary>The share of a requesting node: an equal split among the connected nodes that requested within the last
    /// second and one newcomer.</summary>
    /// <remarks>Called under <see cref="_lock"/>.</remarks>
    private double Share(long now)
    {
        int requesting = 1;
        foreach (Allowance connection in _connections)
        {
            long requestedAt = connection.Node.RequestedAt;
            if (requestedAt != 0 && now - requestedAt < Stopwatch.Frequency) requesting++;
        }

        return (double)MaxServedBytesPerSecond / requesting;
    }

    /// <summary>A node's allowance; guarded by the budget's lock.</summary>
    internal sealed class NodeAllowance
    {
        public double Bytes;

        /// <summary>When the node last requested proofs, in timestamp ticks.</summary>
        public long RequestedAt;
    }

    /// <summary>One connection's part of the budget.</summary>
    internal sealed class Allowance(DependencyProofServingBudget budget, NodeAllowance node) : IDisposable
    {
        private bool _left;

        public NodeAllowance Node { get; } = node;

        /// <summary>Takes the bytes one response may serve.</summary>
        /// <returns>The response's byte limit, at most <see cref="Eth74Protocol.SoftResponseLimit"/>; zero once it is spent.</returns>
        public long Reserve()
        {
            long now = Stopwatch.GetTimestamp();
            lock (budget._lock)
            {
                if (_left) return 0;
                bool first = Node.RequestedAt == 0;
                long elapsed = now - Node.RequestedAt;
                Node.RequestedAt = now;
                double share = budget.Share(now);
                Node.Bytes = first
                    ? Math.Min(share, Eth74Protocol.SoftResponseLimit)
                    : Math.Min(share, Node.Bytes + (double)elapsed * share / Stopwatch.Frequency);
                long reserved = (long)Math.Clamp(Node.Bytes, 0, Eth74Protocol.SoftResponseLimit);
                Node.Bytes -= reserved;
                return reserved;
            }
        }

        /// <summary>Returns the unserved part of a reservation, negative when the response overdrew it.</summary>
        public void Return(long unserved)
        {
            lock (budget._lock) Node.Bytes += unserved;
        }

        public void Dispose()
        {
            lock (budget._lock)
            {
                if (_left) return;
                _left = true;
                budget._connections.Remove(this);
            }
        }
    }
}
