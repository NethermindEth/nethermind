// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Kademlia;

/// <summary>
/// Manages persistence operations for the discovery process, including loading nodes from storage
/// and periodic saving of discovered nodes.
/// </summary>
/// <remarks>
/// Rows are not pruned before a complete startup load. Afterwards, unproven rows retain priority within the shared
/// 4096-row limit while offline. The first answered request begun after load ends this temporary protection
/// at the next persistence commit. Policy-blocked rows keep their slots; a full blocked store cannot persist new identities.
/// Rows of routing-table members keep their slots without a recent proof. While no routing-table member has a recent
/// proof, for example after a network outage, every acceptable row is kept.
/// Factory-rejected rows survive startup load only until the first post-load commit if still rejected,
/// independently of online activity.
/// </remarks>
/// <param name="discoveryStorage">The network storage for persisting discovery nodes.</param>
/// <param name="nodeStatsManager">Manager for node statistics.</param>
/// <param name="messageSender">Protocol-specific Kademlia message sender.</param>
/// <param name="kademlia">Kademlia table whose live nodes should be persisted.</param>
/// <param name="discoveryConfig">Configuration for the discovery process.</param>
/// <param name="logManager">Log manager for logging events.</param>
/// <exception cref="ArgumentNullException">Thrown if any required parameter is null.</exception>
public sealed class DiscoveryPersistenceManager(
    INetworkStorage discoveryStorage,
    INodeStatsManager nodeStatsManager,
    IKademliaMessageSender<PublicKey, Node> messageSender,
    IKademlia<PublicKey, Node> kademlia,
    IDiscoveryConfig discoveryConfig,
    ILogManager logManager,
    PeerAddressPolicy addressPolicy)
{
    /// <summary>
    /// Creates a manager with a policy that has no resolver, so it keeps private addresses only when a local interface
    /// is private.
    /// </summary>
    public DiscoveryPersistenceManager(
        INetworkStorage discoveryStorage,
        INodeStatsManager nodeStatsManager,
        IKademliaMessageSender<PublicKey, Node> messageSender,
        IKademlia<PublicKey, Node> kademlia,
        IDiscoveryConfig discoveryConfig,
        ILogManager logManager)
        : this(discoveryStorage, nodeStatsManager, messageSender, kademlia, discoveryConfig, logManager,
            PeerAddressPolicy.CreateUnresolved(logManager))
    {
    }

    private readonly INetworkStorage _discoveryStorage = discoveryStorage;
    private readonly INodeStatsManager _nodeStatsManager = nodeStatsManager;
    private readonly IKademliaMessageSender<PublicKey, Node> _messageSender = messageSender;
    private readonly IKademlia<PublicKey, Node> _kademlia = kademlia;
    private readonly ILogger _logger = logManager.GetClassLogger<DiscoveryPersistenceManager>();
    private readonly int _persistenceInterval = discoveryConfig.DiscoveryPersistenceInterval;
    private readonly int _loadConcurrency = Math.Clamp(discoveryConfig.Concurrency, 1, MaximumPersistedNodes);
    private readonly Lock _storageLock = new();
    internal const int MaximumPersistedNodes = 4096;
    private readonly HashSet<PublicKey> _neutralStoredNodes = [];
    private bool _loadCompleted;
    private Func<NetworkNode, PeerAddressPermissions, Node?>? _nodeFactory;
    internal DiscoveryRequestActivity RequestActivity { get; set; } = new();
    internal TimeProvider PersistenceTimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Loads persisted nodes from storage with a conversion that does not take the address permissions.
    /// </summary>
    /// <remarks>The address policy still applies to the converted nodes.</remarks>
    /// <param name="cancellationToken">Cancellation token to stop the operation.</param>
    /// <param name="nodeFactory">Optional protocol-specific conversion for persisted nodes; null uses the default conversion.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task LoadPersistedNodes(CancellationToken cancellationToken, Func<NetworkNode, Node?>? nodeFactory)
        => LoadPersistedNodes(cancellationToken, nodeFactory is null ? null : (networkNode, _) => nodeFactory(networkNode));

    /// <summary>
    /// Loads persisted nodes from storage and pings them to verify their availability.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to stop the operation.</param>
    /// <param name="nodeFactory">Converts using supplied permissions; All is used only to classify retained rows.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    [OverloadResolutionPriority(1)]
    public async Task LoadPersistedNodes(
        CancellationToken cancellationToken,
        Func<NetworkNode, PeerAddressPermissions, Node?>? nodeFactory = null)
    {
        lock (_storageLock)
        {
            _loadCompleted = false;
            RequestActivity.BeginLoad();
            _nodeFactory = nodeFactory;
        }
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        Node? self = _kademlia.GetAllAtDistance(0).FirstOrDefault();
        NetworkNode[] stored;
        lock (_storageLock)
        {
            stored = _discoveryStorage.GetPersistedNodes();
        }
        List<(NetworkNode Stored, Node Node)> candidates = [with(Math.Min(stored.Length, MaximumPersistedNodes))];
        HashSet<PublicKey> retained = [];
        HashSet<PublicKey> deferred = [];
        for (int index = 0; index < Math.Min(stored.Length, MaximumPersistedNodes); index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NetworkNode networkNode = stored[index];
            if (networkNode.IsEnode && ((uint)networkNode.Port > IPEndPoint.MaxPort || (uint)networkNode.DiscoveryPort > IPEndPoint.MaxPort))
            {
                _logger.DebugError($"Peer could not be loaded for persisted node {networkNode:hide}: invalid endpoint port.");
                continue;
            }
            Node? node;
            try
            {
                node = nodeFactory is null ? new Node(networkNode) : nodeFactory(networkNode, addressPolicy.AllowedAddresses);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                _logger.DebugError($"Peer could not be loaded for persisted identity {networkNode.NodeId:hide}. {e:hide}");
                continue;
            }
            if (node is not null && IsAcceptable(node, self))
            {
                if (retained.Add(node.Id)) candidates.Add((networkNode, node));
            }
            else if (nodeFactory is not null && node is null || IsPolicyRejectedStored(networkNode, node, self))
            {
                if (retained.Add(networkNode.NodeId)) deferred.Add(networkNode.NodeId);
            }
        }

        lock (_storageLock)
        {
            _neutralStoredNodes.Clear();
            _neutralStoredNodes.UnionWith(deferred);
            _discoveryStorage.StartBatch();
            foreach (NetworkNode node in stored)
            {
                if (!retained.Contains(node.NodeId)) _discoveryStorage.RemoveNode(node.NodeId);
            }
            _discoveryStorage.Commit();
        }

        int answered = 0;
        ConcurrentQueue<PublicKey> failed = new();
        ConcurrentQueue<PublicKey> neutral = new();
        try
        {
            await Parallel.ForEachAsync(candidates, new ParallelOptions
            {
                MaxDegreeOfParallelism = _loadConcurrency,
                CancellationToken = cancellationToken
            }, async (candidate, token) =>
            {
                Node node = candidate.Node;
                try
                {
                    if (await _messageSender.Ping(node, token))
                    {
                        Interlocked.Exchange(ref answered, 1);
                        if (_nodeStatsManager.TryGetStats(node, out INodeStats? stats))
                            stats.CurrentPersistedNodeReputation = candidate.Stored.Reputation;
                        DiscoveryLiveness.Mark(node);
                    }
                    else if (!token.IsCancellationRequested) failed.Enqueue(node.Id);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (KademliaRequestNotSentException)
                {
                    neutral.Enqueue(node.Id);
                }
                catch (Exception e)
                {
                    neutral.Enqueue(node.Id);
                    if (_logger.IsDebug) _logger.Debug($"Error when pinging persisted node {node.ToString("s"):hide}. {e:hide}");
                }
            });
        }
        finally
        {
            if (!failed.IsEmpty || !neutral.IsEmpty)
            {
                lock (_storageLock)
                {
                    _discoveryStorage.StartBatch();
                    while (neutral.TryDequeue(out PublicKey? neutralId))
                    {
                        if (_neutralStoredNodes.Count < MaximumPersistedNodes) _neutralStoredNodes.Add(neutralId);
                    }
                    // Without any answer a failed probe may mean an outage, so it stays neutral; the live set is needed only to remove rows.
                    HashSet<PublicKey>? live = null;
                    if (answered != 0 && !failed.IsEmpty)
                    {
                        live = [];
                        foreach (Node node in _kademlia.IterateNodes())
                        {
                            if (live.Count == MaximumPersistedNodes) break;
                            if (DiscoveryLiveness.IsRecent(node) && IsAcceptable(node, self)) live.Add(node.Id);
                        }
                    }
                    while (failed.TryDequeue(out PublicKey? id))
                    {
                        if (live is null)
                        {
                            if (_neutralStoredNodes.Count < MaximumPersistedNodes) _neutralStoredNodes.Add(id);
                        }
                        else
                        {
                            _neutralStoredNodes.Remove(id);
                            if (!live.Contains(id)) _discoveryStorage.RemoveNode(id);
                        }
                    }
                    _discoveryStorage.Commit();
                }
            }
        }
        lock (_storageLock)
        {
            _loadCompleted = true;
            RequestActivity.CompleteLoad();
        }
    }

    internal async Task LoadPersistedNodesInBackground(CancellationToken token, Func<NetworkNode, PeerAddressPermissions, Node?>? nodeFactory = null)
    {
        try
        {
            await LoadPersistedNodes(token, nodeFactory);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.Error("Error loading persisted discovery nodes", exception);
        }
    }

    internal async Task RunDiscoveryPersistenceCommit(Task startupLoad, CancellationToken cancellationToken)
    {
        await startupLoad;
        cancellationToken.ThrowIfCancellationRequested();
        await RunDiscoveryPersistenceCommit(cancellationToken);
    }

    /// <summary>
    /// Periodically commits discovered nodes to persistent storage.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to stop the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task RunDiscoveryPersistenceCommit(CancellationToken cancellationToken)
    {
        if (_logger.IsDebug) _logger.Debug("Starting discovery persistence timer");
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(_persistenceInterval), PersistenceTimeProvider);

        while (!cancellationToken.IsCancellationRequested && await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                CommitLiveNodes();
            }
            catch (Exception ex)
            {
                _logger.Error($"Error during discovery commit: {ex}");
            }
        }
    }

    internal void CommitLiveNodes()
    {
        Node? self = _kademlia.GetAllAtDistance(0).FirstOrDefault();
        List<NetworkNode> nodes = [];
        HashSet<PublicKey> retained = [];
        HashSet<PublicKey> members = [];
        foreach (Node node in _kademlia.IterateNodes())
        {
            members.Add(node.Id);
            if (nodes.Count == MaximumPersistedNodes || node.LastDiscoveryProof is not { } proof || !DiscoveryLiveness.IsRecent(node)
                || !IsAcceptable(node, self) || !retained.Add(node.Id)) continue;
            nodes.Add(CreatePersistedNode(node, _nodeStatsManager.GetNewPersistedReputation(node), proof));
        }

        lock (_storageLock)
        {
            NetworkNode[] storedNodes = _discoveryStorage.GetPersistedNodes();
            HashSet<PublicKey> storedIds = [];
            for (int i = 0; i < Math.Min(storedNodes.Length, MaximumPersistedNodes); i++) storedIds.Add(storedNodes[i].NodeId);
            if (_loadCompleted)
            {
                if (RequestActivity.IsOnline) _neutralStoredNodes.Clear();
                _neutralStoredNodes.IntersectWith(storedIds);
                // Without any recent proof the node cannot tell an outage from dead peers, so it removes nothing it could still use.
                bool keepAll = nodes.Count == 0;
                HashSet<PublicKey> kept = [];
                foreach (NetworkNode stored in storedNodes)
                {
                    Node? current = RestoreStored(stored, addressPolicy.AllowedAddresses);
                    if (current is not null && IsAcceptable(current, self))
                    {
                        if (keepAll || members.Contains(stored.NodeId)) kept.Add(stored.NodeId);
                    }
                    else if (IsPolicyRejectedStored(stored, current, self))
                    {
                        if (_neutralStoredNodes.Count < MaximumPersistedNodes) _neutralStoredNodes.Add(stored.NodeId);
                    }
                    else _neutralStoredNodes.Remove(stored.NodeId);
                }
                _neutralStoredNodes.ExceptWith(retained);
                kept.UnionWith(_neutralStoredNodes);
                kept.ExceptWith(retained);
                int available = Math.Max(0, MaximumPersistedNodes - kept.Count);
                if (nodes.Count > available) nodes.RemoveRange(available, nodes.Count - available);
                retained.Clear();
                foreach (NetworkNode node in nodes) retained.Add(node.NodeId);
                retained.UnionWith(kept);
            }
            else
            {
                int available = Math.Max(0, MaximumPersistedNodes - storedNodes.Length);
                List<NetworkNode> updates = [with(nodes.Count)];
                foreach (NetworkNode node in nodes)
                {
                    if (!storedIds.Contains(node.NodeId))
                    {
                        if (available == 0) continue;
                        available--;
                    }
                    updates.Add(node);
                }
                nodes = updates;
            }
            _discoveryStorage.StartBatch();
            if (_loadCompleted)
            {
                foreach (NetworkNode stored in storedNodes)
                {
                    if (!retained.Contains(stored.NodeId)) _discoveryStorage.RemoveNode(stored.NodeId);
                }
            }
            _discoveryStorage.UpdateNodes(nodes);
            _discoveryStorage.Commit();
        }
    }

    private bool IsAcceptable(Node node, Node? self)
        => IsAcceptable(node, self, addressPolicy.AllowedAddresses);

    private static bool IsAcceptable(Node node, Node? self, PeerAddressPermissions permissions)
        => node.HasDiscoveryEndpoint && (self is null || (!node.Id.Equals(self.Id)
            && !PeerAddressPolicy.IsSelfEndpoint(node.DiscoveryAddress, self.DiscoveryAddress.Address, self.DiscoveryPort)))
            && PeerAddressPolicy.IsAcceptable(node.DiscoveryAddress.Address,
                permissions);

    /// <summary>
    /// Whether only the current address policy rejects a row whose restoration with the current permissions,
    /// <paramref name="current"/>, is missing or not acceptable.
    /// </summary>
    /// <remarks>
    /// A factory restores again with every permission, since a dual-stack record can name an endpoint of the other family
    /// once the policy allows it. Without a factory the permissions do not change the restored node.
    /// </remarks>
    private bool IsPolicyRejectedStored(NetworkNode stored, Node? current, Node? self)
    {
        Node? node = _nodeFactory is null ? current : RestoreStored(stored, PeerAddressPermissions.All);
        return node is not null && IsAcceptable(node, self, PeerAddressPermissions.All)
            && !PeerAddressPolicy.IsAcceptable(node.DiscoveryAddress.Address, addressPolicy.AllowedAddresses);
    }

    private Node? RestoreStored(NetworkNode stored, PeerAddressPermissions permissions)
    {
        if (_nodeFactory is { } factory) return factory(stored, permissions);
        try { return new Node(stored); }
        catch (Exception exception)
        {
            _logger.DebugError($"Peer could not be loaded for persisted node {stored:hide}. {exception:hide}");
            return null;
        }
    }

    private static NetworkNode CreatePersistedNode(Node node, long reputation, Node.DiscoveryProof proof)
    {
        IPEndPoint endpoint = new(proof.Address, proof.Port);
        if (node.Enr is { } record && node.IsVerifiedEnr(record)
            && CompositeDiscoveryApp.TryCreateReachableDiscoveryNode(record, proof.Address, endpoint, out Node? recorded, allowNonRoutable: PeerAddressPermissions.All)
            && recorded.DiscoveryAddress.Equals(endpoint))
        {
            return new NetworkNode(node.Enr.ToString()) { Reputation = reputation };
        }

        return new NetworkNode(new Enode(node.Id, proof.Address, node.Port, proof.Port)) { Reputation = reputation };
    }
}
