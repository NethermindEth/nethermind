// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autofac;
using Autofac.Features.AttributeFilters;
using Collections.Pooled;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using Discv5KademliaModule = Nethermind.Network.Discovery.Discv5.Kademlia.KademliaModule;

[assembly: InternalsVisibleTo("Nethermind.Network.Discovery.Test")]
[assembly: InternalsVisibleTo("Nethermind.Network.Benchmark")]

namespace Nethermind.Network.Discovery.Discv5;

public sealed class DiscoveryV5App : KademliaDiscoveryApp
{
    private readonly PeerAddressPolicy _addressPolicy;
    private readonly NetworkListenerState _listenerState;
    private readonly List<Node> _bootNodes;
    private readonly DiscoveryPersistenceManager _persistenceManager;
    private readonly IKademliaAdapter _discv5Adapter;
    private readonly TopicDiscoveryService _topicDiscovery;
    private readonly DiscoveryV5Transport _transport;
    private readonly ILifetimeScope _discv5Services;

    /// <summary>
    /// Creates discovery services using the address policy registered in <paramref name="rootScope"/>,
    /// or the policy shared for <paramref name="ipResolver"/> when none is registered.
    /// </summary>
    public DiscoveryV5App(
        ILifetimeScope rootScope,
        [KeyFilter(IProtectedPrivateKey.NodeKey)] IProtectedPrivateKey nodeKey,
        IEnode enode,
        IIPResolver ipResolver,
        INetworkConfig networkConfig,
        IDiscoveryConfig discoveryConfig,
        IProcessExitSource processExitSource,
        ILogManager logManager,
        NetworkListenerState listenerState,
        Action<ContainerBuilder>? configureDiscv5Services = null)
        : this(
            rootScope.ResolveOptional<PeerAddressPolicy>() ?? PeerAddressPolicy.GetShared(ipResolver, logManager),
            rootScope,
            nodeKey,
            enode,
            ipResolver,
            networkConfig,
            discoveryConfig,
            processExitSource,
            logManager,
            listenerState,
            configureDiscv5Services)
    {
    }

    /// <summary>Creates discovery services using the shared peer address policy.</summary>
    public DiscoveryV5App(
        PeerAddressPolicy addressPolicy,
        ILifetimeScope rootScope,
        [KeyFilter(IProtectedPrivateKey.NodeKey)] IProtectedPrivateKey nodeKey,
        IEnode enode,
        IIPResolver ipResolver,
        INetworkConfig networkConfig,
        IDiscoveryConfig discoveryConfig,
        IProcessExitSource processExitSource,
        ILogManager logManager,
        NetworkListenerState listenerState,
        Action<ContainerBuilder>? configureDiscv5Services = null)
        : base("discv5", networkConfig, ipResolver, processExitSource, logManager.GetClassLogger<DiscoveryV5App>())
    {
        ArgumentNullException.ThrowIfNull(addressPolicy);
        _addressPolicy = addressPolicy;
        IPAddress externalIp = enode.HostIp;
        _listenerState = listenerState;

        bool useDefaultBootnodes = ShouldUseDefaultDiscv5Bootnodes(externalIp, discoveryConfig);
        _bootNodes = CreateBootNodes(networkConfig, discoveryConfig, useDefaultBootnodes);
        ITimestamper timestamper = rootScope.ResolveOptional<ITimestamper>() ?? Timestamper.Default;

        _discv5Services = rootScope.BeginLifetimeScope(builder =>
        {
            // The caller owns the policy; it may be shared with other services.
            builder.RegisterInstance(_addressPolicy).ExternallyOwned();
            builder.RegisterInstance(discoveryConfig).As<IDiscoveryConfig>();
            builder.RegisterInstance(timestamper).As<ITimestamper>();
            Node currentNode = new(nodeKey.PublicKey, externalIp.ToString(), networkConfig.P2PPort, networkConfig.DiscoveryPort, true);
            builder
                .AddModule(new Discv5KademliaModule(currentNode, _bootNodes, StoppingToken))
                .AddSingleton<DiscV5Services>();

            configureDiscv5Services?.Invoke(builder);
        });

        DiscV5Services services = _discv5Services.Resolve<DiscV5Services>();
        _persistenceManager = services.PersistenceManager;
        _discv5Adapter = services.Discv5Adapter;
        _topicDiscovery = services.TopicDiscoveryService;
        _transport = services.Transport;
        UseKademliaServices(services.NodeSource, services.Kademlia);
    }

    /// <summary>
    /// Gets the discv5 service for topic advertisement and lookup.
    /// </summary>
    public ITopicDiscoveryService TopicDiscovery => _topicDiscovery;

    /// <summary>
    /// Just a small class to make resolve easier
    /// </summary>
    private record DiscV5Services(
        IKademliaNodeSource NodeSource,
        DiscoveryPersistenceManager PersistenceManager,
        IKademliaAdapter Discv5Adapter,
        TopicDiscoveryService TopicDiscoveryService,
        IKademlia<PublicKey, Node> Kademlia,
        DiscoveryV5Transport Transport
    )
    {
    }

    internal List<Node> CreateBootNodes(INetworkConfig networkConfig, IDiscoveryConfig discoveryConfig)
        => CreateBootNodes(networkConfig, discoveryConfig, discoveryConfig.UseDefaultDiscv5Bootnodes);

    private List<Node> CreateBootNodes(INetworkConfig networkConfig, IDiscoveryConfig discoveryConfig, bool useDefaultBootnodes)
    {
        List<Node> bootNodes = [];
        using PooledSet<Hash256> seen = new(networkConfig.Bootnodes.Length);
        BootNodeStats configuredStats = new();
        BootNodeStats defaultStats = new();

        NetworkNode[] configuredBootnodes = networkConfig.Bootnodes;
        for (int i = 0; i < configuredBootnodes.Length; i++)
        {
            configuredStats.Record(AddBootNode(bootNodes, seen, configuredBootnodes[i]));
        }

        if (useDefaultBootnodes)
        {
            string[] defaultBootnodes = GetDefaultBootnodes();
            for (int i = 0; i < defaultBootnodes.Length; i++)
            {
                defaultStats.Record(AddBootNode(bootNodes, seen, NodeRecord.FromEnrString(defaultBootnodes[i])));
            }
        }

        if (Logger.IsInfo)
        {
            Logger.Info($"Discv5 bootnodes accepted: {bootNodes.Count} ({configuredStats.Added}/{configuredStats.Total} configured, {defaultStats.Added}/{defaultStats.Total} default, duplicates: {configuredStats.Duplicates + defaultStats.Duplicates}, skipped: {configuredStats.Skipped + defaultStats.Skipped}, use default discv5 bootnodes: {useDefaultBootnodes}).");
        }

        if (bootNodes.Count == 0 && Logger.IsWarn)
        {
            Logger.Warn("No discv5 bootnodes specified in configuration");
        }

        return bootNodes;
    }

    public override void AddNodeToDiscovery(Node node)
    {
        if (node.Enr is not { Signature: not null } record)
        {
            return;
        }

        try
        {
            if (record.EnrSequence < node.HighestObservedEnrSequence)
            {
                if (Logger.IsTrace) Logger.Trace($"Skipping stale discv5 discovery ENR for {node.ToString("s"):hide}.");
                return;
            }

            if (!TryGetAcceptableNodeFromEnr(record, out Node? enrNode))
            {
                return;
            }

            if (!enrNode.IdHash.Equals(node.IdHash))
            {
                if (Logger.IsTrace) Logger.Trace($"Skipping discv5 discovery node {node.ToString("s"):hide} with mismatched ENR identity.");
                return;
            }

            PreserveDiscoveryState(enrNode, node);
            Kademlia.AddOrRefresh(enrNode);
        }
        catch (Exception e)
        {
            if (Logger.IsTrace) Logger.Trace($"Unable to parse discv5 discovery ENR for {node:hide}: {e:hide}");
        }
    }

    private BootNodeAddResult AddBootNode(List<Node> bootNodes, ISet<Hash256> seen, NetworkNode networkNode)
    {
        if (networkNode.IsEnr)
        {
            return AddBootNode(bootNodes, seen, networkNode.Enr);
        }

        Node node = new(networkNode.NodeId, networkNode.Host, networkNode.Port, networkNode.DiscoveryPort);
        return AddBootNode(bootNodes, seen, node);
    }

    private BootNodeAddResult AddBootNode(List<Node> bootNodes, ISet<Hash256> seen, NodeRecord nodeRecord)
    {
        if (!TryGetAcceptableNodeFromEnr(nodeRecord, out Node? node))
        {
            return BootNodeAddResult.Skipped;
        }

        node.SetVerifiedEnr(nodeRecord);
        return AddReachableBootNode(bootNodes, seen, node);
    }

    private BootNodeAddResult AddBootNode(List<Node> bootNodes, ISet<Hash256> seen, Node node)
    {
        if (!DiscoveryAddressSupport.Supports(LocalIp, node.DiscoveryAddress.Address))
        {
            if (Logger.IsTrace) Logger.Trace($"Skipping unreachable discv5 bootnode address family {node.ToString("s"):hide}.");
            return BootNodeAddResult.Skipped;
        }

        return AddReachableBootNode(bootNodes, seen, node);
    }

    private BootNodeAddResult AddReachableBootNode(List<Node> bootNodes, ISet<Hash256> seen, Node node)
    {
        if (!seen.Add(node.IdHash))
        {
            if (Logger.IsTrace) Logger.Trace($"Skipping duplicate discv5 bootnode {node.ToString("s"):hide}.");
            return BootNodeAddResult.Duplicate;
        }

        node.IsBootnode = true;
        bootNodes.Add(node);
        if (Logger.IsDebug) Logger.Debug($"Accepted discv5 bootnode {node.ToString("s"):hide}, has ENR: {node.Enr is not null}.");
        return BootNodeAddResult.Added;
    }

    private static string[] GetDefaultBootnodes() =>
        JsonSerializer.Deserialize(typeof(DiscoveryV5App).Assembly.GetManifestResourceStream("Nethermind.Network.Discovery.Discv5.discv5-bootnodes.json")!, BootnodesJsonContext.Default.StringArray) ?? [];

    internal bool TryGetAcceptableNodeFromEnr(NodeRecord enr, [NotNullWhen(true)] out Node? node)
    {
        if (KademliaAdapter.TryGetAcceptableNode(enr, _addressPolicy.AllowedAddresses, LocalIp, out Node? enrNode))
        {
            node = enrNode;
            return true;
        }

        node = null;
        if (Logger.IsTrace) Logger.Trace("Enr declined, unable to extract a usable discv5 node endpoint.");
        return false;
    }

    internal Node? RestorePersistedNode(NetworkNode networkNode)
        => RestorePersistedNode(networkNode, _addressPolicy.AllowedAddresses);

    private Node? RestorePersistedNode(NetworkNode networkNode, PeerAddressPermissions permissions)
    {
        if (networkNode.IsEnr)
        {
            if (KademliaAdapter.TryGetAcceptableNode(networkNode.Enr, permissions, LocalIp, out Node? node))
            {
                node.SetVerifiedEnr(networkNode.Enr);
                return node;
            }

            return null;
        }

        Node enode = new(networkNode);
        return enode.HasDiscoveryEndpoint && DiscoveryAddressSupport.Supports(LocalIp, enode.DiscoveryAddress.Address) &&
            PeerAddressPolicy.IsAcceptable(enode.DiscoveryAddress.Address, permissions) ? enode : null;
    }

    internal static bool IsDiscoveryAddressAcceptable(IPAddress ipAddress, PeerAddressPermissions allowNonRoutable)
        => PeerAddressPolicy.IsAcceptable(ipAddress, allowNonRoutable);

    internal static bool IsDiscoveryAddressRoutable(IPAddress ipAddress)
        => IsDiscoveryAddressAcceptable(ipAddress, allowNonRoutable: PeerAddressPermissions.None);

    internal static bool ShouldUseDefaultDiscv5Bootnodes(IPAddress externalIp, IDiscoveryConfig discoveryConfig)
        => discoveryConfig.UseDefaultDiscv5Bootnodes && !IsKnownPrivateDiscoveryAddress(externalIp);

    private static bool IsKnownPrivateDiscoveryAddress(IPAddress externalIp)
        => !IPAddress.Any.Equals(externalIp)
            && !IPAddress.IPv6Any.Equals(externalIp)
            && !IPAddress.None.Equals(externalIp)
            && externalIp.IsLoopbackOrPrivateOrLinkLocal;

    /// <inheritdoc/>
    /// <remarks>discv5 is the last protocol on the socket, so it never forwards datagrams.</remarks>
    internal override void InitializeChannel(IDatagramSocket socket, Action<PooledUdpReceiveResult> forward)
    {
        _transport.BindSocket(socket);
        OnChannelActivated();
    }

    internal override void Receive(PooledUdpReceiveResult datagram) => _transport.Receive(datagram);

    protected override async Task RunDiscoveryAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task adapterTask = _discv5Adapter.RunAsync(lifetime.Token);
        Task loadTask = _persistenceManager.LoadPersistedNodesInBackground(lifetime.Token, RestorePersistedNode);
        Task persistenceTask = _persistenceManager.RunDiscoveryPersistenceCommit(loadTask, lifetime.Token);
        try
        {
            await Kademlia.Run(lifetime.Token);
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(loadTask, persistenceTask, adapterTask);
        }
    }

    protected override async Task StopAsyncCore()
    {
        await _topicDiscovery.WaitForCompletionAsync();
        await _discv5Adapter.DisposeAsync();
        _transport.Close();
    }

    protected override ValueTask DisposeAsyncCore() => _discv5Services.DisposeAsync();

    protected override async Task Initialize(CancellationToken cancellationToken)
    {
        ReconcileBootNodes();
        await base.Initialize(cancellationToken);
    }

    private IPAddress LocalIp => _listenerState.DiscoveryAddress ?? _listenerState.PreferredAddress;

    private void ReconcileBootNodes()
    {
        // Kademlia retains this list by reference, so reconcile it before activation starts enumerating boot nodes.
        for (int i = _bootNodes.Count - 1; i >= 0; i--)
        {
            Node current = _bootNodes[i];
            Node? reachable = current.Enr is { Signature: not null } record
                ? TryGetAcceptableNodeFromEnr(record, out Node? enrNode) ? enrNode : null
                : DiscoveryAddressSupport.Supports(LocalIp, current.DiscoveryAddress.Address) ? current : null;

            if (reachable is null)
            {
                Kademlia.Remove(current);
                _bootNodes.RemoveAt(i);
            }
            else if (!reachable.DiscoveryAddress.Equals(current.DiscoveryAddress))
            {
                PreserveDiscoveryState(reachable, current);
                Kademlia.Remove(current);
                Kademlia.AddOrRefresh(reachable);
                _bootNodes[i] = reachable;
            }
        }
    }

    private enum BootNodeAddResult
    {
        Added,
        Duplicate,
        Skipped
    }

    private struct BootNodeStats
    {
        public int Total { get; private set; }
        public int Added { get; private set; }
        public int Duplicates { get; private set; }
        public int Skipped { get; private set; }

        public void Record(BootNodeAddResult result)
        {
            Total++;
            switch (result)
            {
                case BootNodeAddResult.Added:
                    Added++;
                    break;
                case BootNodeAddResult.Duplicate:
                    Duplicates++;
                    break;
                case BootNodeAddResult.Skipped:
                    Skipped++;
                    break;
            }
        }
    }
}

[JsonSerializable(typeof(string[]))]
internal partial class BootnodesJsonContext : JsonSerializerContext;
