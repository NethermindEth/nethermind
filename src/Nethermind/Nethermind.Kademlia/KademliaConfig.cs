// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Kademlia;

public class KademliaConfig<TNode>
{
    /// <summary>
    /// The current node id
    /// </summary>
    public TNode CurrentNodeId { get; set; } = default!;

    /// <summary>
    /// K, as in the size of the kbucket.
    /// </summary>
    public int KSize { get; set; } = 16;

    /// <summary>
    /// Alpha, as in the parallelism of the lookup algorithm.
    /// </summary>
    public int Alpha { get; set; } = 3;

    /// <summary>
    /// Beta, as in B in kademlia the kademlia paper, 4.2 Accelerated Lookups
    /// </summary>
    public int Beta { get; set; } = 2;

    /// <summary>
    /// The interval on which a table refresh is initiated.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Minimum age before an individual non-empty bucket is refreshed again.
    /// </summary>
    public TimeSpan BucketRefreshInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// The timeout for each find neighbour call lookup
    /// </summary>
    public TimeSpan LookupFindNeighbourHardTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many time a request for a node failed before we remove it from the routing table.
    /// </summary>
    public int NodeRequestFailureThreshold { get; set; } = 5;

    /// <summary>
    /// Maximum time to wait for active refresh pings while disposing the node health tracker.
    /// </summary>
    public TimeSpan RefreshPingTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Delay before pinging the oldest node in a full bucket to give incoming traffic a chance to refresh it first.
    /// </summary>
    public TimeSpan RefreshPingDelay { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Starting boot nodes.
    /// </summary>
    public IReadOnlyList<TNode> BootNodes { get; set; } = [];

    /// <summary>
    /// Merges the previously stored value into an incoming value with the same routing key.
    /// The function returns the value to store and runs while the routing table is locked.
    /// </summary>
    /// <remarks>
    /// The merge must return promptly, must not perform I/O or mutate the routing table that invoked it, and must not
    /// acquire a lock that callers can hold while entering that routing table (which would invert the lock order).
    /// The merge runs only after the node limiter admits the incoming value, so a rejected endpoint change
    /// cannot mutate the stored entry's shared state.
    /// </remarks>
    public Func<TNode, TNode, TNode>? MergeOnRefresh { get; set; }

    /// <summary>
    /// Whether two nodes with the same routing key share the endpoint that request failures are charged to.
    /// </summary>
    /// <remarks>
    /// Defaults to treating every pair of nodes as sharing an endpoint, which charges failures by routing key alone.
    /// The health tracker calls this while serializing routing-table updates, so it must return promptly and must not
    /// call back into the health tracker or mutate the routing table.
    /// </remarks>
    public Func<TNode, TNode, bool> IsSameEndpoint { get; set; } = static (_, _) => true;

    /// <summary>
    /// Admission policy consulted before a node takes a slot in the routing table. Defaults to
    /// <see cref="NullRoutingTableNodeLimiter{TNode}"/>, which admits every node.
    /// </summary>
    /// <remarks>
    /// The routing table calls <see cref="IRoutingTableNodeLimiter{TNode}.TryAdmit"/> while holding its own lock, so an
    /// implementation must not call back into the table; the lock order is routing-table lock, then limiter lock.
    /// </remarks>
    public IRoutingTableNodeLimiter<TNode> NodeLimiter { get; set; } = NullRoutingTableNodeLimiter<TNode>.Instance;
}
