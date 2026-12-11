// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Enr;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Kademlia;

/// <summary>
/// Manages persistence operations for the discovery process, including loading nodes from storage
/// and periodic saving of discovered nodes.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="DiscoveryPersistenceManager"/> class.
/// </remarks>
/// <param name="discoveryStorage">The network storage for persisting discovery nodes.</param>
/// <param name="nodeStatsManager">Manager for node statistics.</param>
/// <param name="messageSender">Protocol-specific Kademlia message sender.</param>
/// <param name="kademlia">Kademlia table whose live nodes should be persisted.</param>
/// <param name="discoveryConfig">Configuration for the discovery process.</param>
/// <param name="endpointSelector">Protocol-specific selector mirroring that protocol's restore-time endpoint choice.</param>
/// <param name="logManager">Log manager for logging events.</param>
/// <exception cref="ArgumentNullException">Thrown if any required parameter is null.</exception>
public sealed class DiscoveryPersistenceManager(
    INetworkStorage discoveryStorage,
    INodeStatsManager nodeStatsManager,
    IKademliaMessageSender<PublicKey, Node> messageSender,
    IKademlia<PublicKey, Node> kademlia,
    IDiscoveryConfig discoveryConfig,
    IDiscoveryEndpointSelector endpointSelector,
    ILogManager logManager)
{
    private readonly INetworkStorage _discoveryStorage = discoveryStorage;
    private readonly INodeStatsManager _nodeStatsManager = nodeStatsManager;
    private readonly IKademliaMessageSender<PublicKey, Node> _messageSender = messageSender;
    private readonly IKademlia<PublicKey, Node> _kademlia = kademlia;
    private readonly IDiscoveryEndpointSelector _endpointSelector = endpointSelector;
    private readonly ILogger _logger = logManager.GetClassLogger<DiscoveryPersistenceManager>();
    private readonly int _persistenceInterval = discoveryConfig.DiscoveryPersistenceInterval;

    /// <summary>
    /// Loads persisted nodes from storage and pings them to verify their availability.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to stop the operation.</param>
    /// <param name="nodeFactory">Optional protocol-specific conversion for persisted nodes.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task LoadPersistedNodes(
        CancellationToken cancellationToken,
        Func<NetworkNode, Node?>? nodeFactory = null)
    {
        NetworkNode[] nodes = _discoveryStorage.GetPersistedNodes();
        foreach (NetworkNode networkNode in nodes)
        {
            if (cancellationToken.IsCancellationRequested) break;

            Node? node;
            try
            {
                node = nodeFactory is null ? new Node(networkNode) : nodeFactory(networkNode);
                if (node is null || !node.HasDiscoveryEndpoint)
                {
                    continue;
                }
            }
            catch (Exception e)
            {
                _logger.DebugError($"Peer could not be loaded for persisted node {networkNode:hide}. {e:hide}");

                continue;
            }

            try
            {
                // Reputation must be set before Ping so the routing table has the correct reputation when the Pong is received.
                _nodeStatsManager.GetOrAdd(node).CurrentPersistedNodeReputation = networkNode.Reputation;
                if (!await _messageSender.Ping(node, cancellationToken))
                {
                    continue;
                }
            }
            catch (OperationCanceledException)
            {
                // Ping returns false on timeout; an OCE here means lifecycle cancellation, so stop promptly.
                throw;
            }
            catch (Exception e)
            {
                if (_logger.IsDebug) _logger.Debug($"Error when pinging persisted node {networkNode.NodeId:hide}@{networkNode.Host:hide}:{networkNode.Port:hide}. {e:hide}");

                continue;
            }

            if (_logger.IsTrace)
                _logger.Trace($"Adding persisted node {networkNode.NodeId:hide}@{networkNode.Host:hide}:{networkNode.Port:hide}");
        }

        if (_logger.IsDebug) _logger.Debug($"Added persisted discovery nodes: {nodes.Length}");
    }

    /// <summary>
    /// Periodically commits discovered nodes to persistent storage.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to stop the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task RunDiscoveryPersistenceCommit(CancellationToken cancellationToken)
    {
        if (_logger.IsDebug) _logger.Debug("Starting discovery persistence timer");
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(_persistenceInterval));

        while (!cancellationToken.IsCancellationRequested && await timer.WaitForNextTickAsync(cancellationToken))
        {
            try
            {
                List<NetworkNode> nodes = [];
                foreach (Node node in _kademlia.IterateNodes())
                {
                    try
                    {
                        long reputation = _nodeStatsManager.GetNewPersistedReputation(node);
                        nodes.Add(CreatePersistedNode(node, reputation));
                    }
                    catch (Exception ex)
                    {
                        _logger.Error($"Skipping persistence of discovery node {node:hide} after a row failure. {ex:hide}");
                    }
                }

                _discoveryStorage.StartBatch();
                _discoveryStorage.UpdateNodes(nodes);
                _discoveryStorage.Commit();
            }
            catch (Exception ex)
            {
                _logger.Error($"Error during discovery commit: {ex}");
            }
        }
    }

    private NetworkNode CreatePersistedNode(Node node, long reputation)
    {
        NodeRecord? enr = node.Enr;
        if (enr is not null && AdvertisesAdmittedEndpoint(node, enr))
        {
            return new NetworkNode(enr.ToString()) { Reputation = reputation };
        }

        return new NetworkNode(new Enode(node.Id, node.Address.Address, node.Port, node.DiscoveryPort)) { Reputation = reputation };
    }

    /// <summary>
    /// Returns whether the protocol's own restore would seat the seated endpoint from <paramref name="enr"/>.
    /// </summary>
    /// <remarks>
    /// Persistence must restore to the endpoint the table admitted, not to whatever a cross-version ENR merge
    /// last wrote into the node's shared ENR state. The ENR form is persisted only when the protocol's own
    /// restore selector — injected per protocol, sharing the restore's code path — chooses the seated endpoint
    /// from the record: the discv4 selector keeps the listener-ordered first extractable choice congruent with
    /// the filterless discv4 restore, while the discv5 selector additionally applies the restore's routability
    /// filter, so a record whose first extractable endpoint is filtered out no longer loses its signed form.
    /// A record without a matching choice, or without a usable discovery endpoint at all, falls back to the
    /// enode form. Selection runs without decompressing the identity key: every production writer of node state
    /// validates the key before storing, so an invalid key is unreachable and previously threw out of the whole
    /// commit batch; such a row is now skipped by the downstream gate instead. A record with a usable endpoint
    /// but no identity key — equally unreachable, every writer stores signed records — is skipped the same way
    /// where it previously fell back to the enode form.
    /// </remarks>
    private bool AdvertisesAdmittedEndpoint(Node node, NodeRecord enr)
    {
        if (!node.HasDiscoveryEndpoint)
        {
            return false;
        }

        if (_endpointSelector.TrySelectEndpoint(enr, out IPEndPoint? advertised))
        {
            return advertised.Equals(node.DiscoveryAddress);
        }

        return false;
    }
}
