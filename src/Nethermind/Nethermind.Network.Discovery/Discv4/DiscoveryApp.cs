// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Net;
using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery.Discv4.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv4;

public class DiscoveryApp : KademliaDiscoveryApp
{
    /// <summary>
    /// Registers a protocol adapter with the scope's persistence activity before interface decoration.
    /// </summary>
    protected internal static void RegisterKademliaAdapter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicProperties)] TAdapter>(ContainerBuilder builder) where TAdapter : KademliaAdapter
        => builder.RegisterType<TAdapter>()
            .WithAttributeFiltering()
            .As<IKademliaAdapter>()
            .AsSelf()
            .SingleInstance()
            .OnActivated(activation => activation.Instance.RequestActivity = activation.Context.Resolve<DiscoveryRequestActivity>());

    private readonly PeerAddressPolicy _addressPolicy;
    private readonly NetworkListenerState _listenerState;
    private readonly List<Node> _bootNodes;
    private readonly DiscoveryPersistenceManager _persistenceManager;
    private readonly IKademliaAdapter _discv4Adapter;
    private readonly Func<DiscoveryHandler> _discoveryHandlerFactory;
    private readonly ILifetimeScope _discv4Services;
    private readonly IPEndPoint _selfEndpoint;
    private readonly PublicKey _selfId;

    private DiscoveryHandler? _discoveryHandler;

    /// <summary>
    /// Creates discovery services using the address policy registered in <paramref name="rootScope"/>,
    /// or the policy shared for <paramref name="ipResolver"/> when none is registered.
    /// </summary>
    public DiscoveryApp(
        ILifetimeScope rootScope,
        IEnode enode,
        INetworkConfig networkConfig,
        IDiscoveryConfig discoveryConfig,
        IIPResolver ipResolver,
        IProcessExitSource processExitSource,
        ILogManager logManager,
        NetworkListenerState listenerState,
        Action<ContainerBuilder>? configureDiscv4Services = null)
        : this(
            rootScope.ResolveOptional<PeerAddressPolicy>() ?? PeerAddressPolicy.GetShared(ipResolver, logManager),
            rootScope,
            enode,
            networkConfig,
            discoveryConfig,
            ipResolver,
            processExitSource,
            logManager,
            listenerState,
            configureDiscv4Services)
    {
    }

    /// <summary>Creates discovery services using the shared peer address policy.</summary>
    public DiscoveryApp(
        PeerAddressPolicy addressPolicy,
        ILifetimeScope rootScope,
        IEnode enode,
        INetworkConfig networkConfig,
        IDiscoveryConfig discoveryConfig,
        IIPResolver ipResolver,
        IProcessExitSource processExitSource,
        ILogManager logManager,
        NetworkListenerState listenerState,
        Action<ContainerBuilder>? configureDiscv4Services = null)
        : base("discv4", networkConfig, ipResolver, processExitSource, logManager.GetClassLogger<DiscoveryApp>())
    {
        ArgumentNullException.ThrowIfNull(addressPolicy);
        _addressPolicy = addressPolicy;
        _listenerState = listenerState;
        _selfEndpoint = new(enode.HostIp, networkConfig.DiscoveryPort);
        _selfId = enode.PublicKey;
        _bootNodes = CreateBootNodes(networkConfig.Bootnodes, Logger, LocalIp);

        _discv4Services = rootScope.BeginLifetimeScope(
            (builder) =>
            {
                // The caller owns the policy; it may be shared with other services.
                builder.RegisterInstance(_addressPolicy).ExternallyOwned();
                Node currentNode = new(enode.PublicKey, enode.HostIp.ToString(), networkConfig.P2PPort, networkConfig.DiscoveryPort, true);

                builder
                    .AddModule(new KademliaModule(currentNode, _bootNodes))
                    .AddSingleton<DiscV4Services>();

                configureDiscv4Services?.Invoke(builder);
            });

        DiscV4Services services = _discv4Services.Resolve<DiscV4Services>();
        _persistenceManager = services.PersistenceManager;
        _discv4Adapter = services.Discv4Adapter;
        _discoveryHandlerFactory = services.DiscoveryHandlerFactory;
        UseKademliaServices(services.NodeSource, services.Kademlia);
    }

    public override void AddNodeToDiscovery(Node node)
    {
        if (!TryCreateReachableNode(node, LocalIp, out Node? reachableNode, _addressPolicy.AllowedAddresses) || node.Id == _selfId ||
            PeerAddressPolicy.IsSelfEndpoint(reachableNode.DiscoveryAddress, _selfEndpoint.Address, _selfEndpoint.Port))
        {
            if (Logger.IsTrace) Logger.Trace($"Skipping discv4 node with no discovery endpoint reachable from the local listener: {node.ToString("s"):hide}.");
            return;
        }

        Kademlia.AddOrRefresh(reachableNode);
    }

    internal static bool TryCreateReachableNode(
        Node node,
        IPAddress localIp,
        [NotNullWhen(true)] out Node? reachableNode,
        PeerAddressPermissions allowNonRoutable)
    {
        NodeRecord? record = node.Enr is { Signature: not null } signedRecord ? signedRecord : null;
        if (record is not null &&
            !KademliaAdapterBase.HasExpectedNodeId(record, node.Id.Hash.ValueHash256))
        {
            reachableNode = null;
            return false;
        }

        PeerAddressPermissions allowPrivate = node.IsStatic || node.IsTrusted || node.IsBootnode ? PeerAddressPermissions.All : allowNonRoutable;
        if (node.HasDiscoveryEndpoint &&
            DiscoveryAddressSupport.Supports(localIp, node.DiscoveryAddress.Address) &&
            PeerAddressPolicy.IsAcceptable(node.DiscoveryAddress.Address, allowPrivate))
        {
            reachableNode = node;
            return true;
        }

        if (record is not null)
        {
            if (!CompositeDiscoveryApp.TryCreateReachableDiscoveryNode(
                record,
                localIp,
                preferredEndpoint: null,
                out reachableNode, allowPrivate))
            {
                return false;
            }

            PreserveDiscoveryState(reachableNode, node);
            return true;
        }

        reachableNode = null;
        return false;
    }

    internal static Node? RestorePersistedNode(NetworkNode networkNode, IPAddress localIp, PeerAddressPermissions allowNonRoutable)
    {
        if (networkNode.IsEnr)
        {
            if (CompositeDiscoveryApp.TryCreateReachableDiscoveryNode(
                networkNode.Enr,
                localIp,
                preferredEndpoint: null,
                out Node? node, allowNonRoutable))
            {
                node.SetVerifiedEnr(networkNode.Enr);
                return node;
            }

            return null;
        }

        Node enode = new(networkNode);
        return enode.HasDiscoveryEndpoint &&
               DiscoveryAddressSupport.Supports(localIp, enode.DiscoveryAddress.Address) &&
               PeerAddressPolicy.IsAcceptable(enode.DiscoveryAddress.Address, allowNonRoutable)
            ? enode
            : null;
    }

    internal static List<Node> CreateBootNodes(NetworkNode[] configuredBootnodes, ILogger logger, IPAddress localIp)
    {
        List<Node> bootNodes = [];
        if (configuredBootnodes.Length == 0)
        {
            if (logger.IsWarn) logger.Warn("No bootnodes specified in configuration");
        }

        for (int i = 0; i < configuredBootnodes.Length; i++)
        {
            NetworkNode bootnode = configuredBootnodes[i];
            Node? node;
            if (bootnode.IsEnr)
            {
                if (!CompositeDiscoveryApp.TryCreateReachableDiscoveryNode(
                    bootnode.Enr,
                    localIp,
                    preferredEndpoint: null,
                    out node, allowNonRoutable: PeerAddressPermissions.All))
                {
                    if (logger.IsDebug) logger.Debug($"ENR bootnode ignored in discv4 because it has no usable discovery endpoint reachable from the local listener: {bootnode:hide}");
                    continue;
                }

                node.SetVerifiedEnr(bootnode.Enr);
            }
            else
            {
                node = new Node(bootnode.NodeId, bootnode.Host, bootnode.Port, bootnode.DiscoveryPort);
                if (!node.HasDiscoveryEndpoint || !DiscoveryAddressSupport.Supports(localIp, node.DiscoveryAddress.Address) ||
                    !PeerAddressPolicy.IsAcceptable(node.DiscoveryAddress.Address, PeerAddressPermissions.All))
                {
                    if (logger.IsTrace) logger.Trace($"Skipping unreachable discv4 bootnode address family {node.ToString("s"):hide}.");
                    continue;
                }
            }

            node.IsBootnode = true;
            bootNodes.Add(node);
        }

        return bootNodes;
    }

    /// <summary>
    /// Just a small class to make resolve easier
    /// </summary>
    private record DiscV4Services(
        IKademliaNodeSource NodeSource,
        DiscoveryPersistenceManager PersistenceManager,
        IKademliaAdapter Discv4Adapter,
        IKademlia<PublicKey, Node> Kademlia,
        Func<DiscoveryHandler> DiscoveryHandlerFactory
    )
    {
    }

    protected virtual DiscoveryHandler CreateDiscoveryHandler()
    {
        DiscoveryHandler discoveryHandler = _discoveryHandlerFactory();
        _discv4Adapter.MsgSender = discoveryHandler;
        return discoveryHandler;
    }

    internal override void InitializeChannel(IDatagramSocket socket, Action<PooledUdpReceiveResult> forward)
    {
        _discoveryHandler = CreateDiscoveryHandler();
        _discoveryHandler.InitializeChannel(socket, forward);
        OnChannelActivated();
    }

    internal override void Receive(PooledUdpReceiveResult datagram)
        => (_discoveryHandler ?? throw new InvalidOperationException("Discovery channel is not initialized.")).Receive(datagram);

    protected override Task StopAsyncCore()
    {
        _discoveryHandler?.CloseInbound();
        return Task.CompletedTask;
    }

    protected override async Task RunDiscoveryAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task loadTask = _persistenceManager.LoadPersistedNodesInBackground(
            lifetime.Token,
            (node, permissions) => RestorePersistedNode(node, LocalIp, permissions));
        Task persistenceTask = _persistenceManager.RunDiscoveryPersistenceCommit(loadTask, lifetime.Token);
        try
        {
            await Kademlia.Run(lifetime.Token);
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(loadTask, persistenceTask);
        }
    }

    protected override ValueTask DisposeAsyncCore() => _discv4Services.DisposeAsync();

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
            if (!TryCreateReachableNode(current, LocalIp, out Node? reachable, _addressPolicy.AllowedAddresses))
            {
                Kademlia.Remove(current);
                _bootNodes.RemoveAt(i);
            }
            else if (!reachable.DiscoveryAddress.Equals(current.DiscoveryAddress))
            {
                Kademlia.Remove(current);
                Kademlia.AddOrRefresh(reachable);
                _bootNodes[i] = reachable;
            }
        }
    }
}
