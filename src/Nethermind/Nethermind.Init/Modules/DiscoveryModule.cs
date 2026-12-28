// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Config;
using Nethermind.Network.Discovery;
using Nethermind.Network.Discovery.Discv4;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Network.Discovery.Discv4.Serializers;
using Nethermind.Network.Dns;
using Nethermind.Network.Enr;
using Nethermind.Network.StaticNodes;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Stats;

namespace Nethermind.Init.Modules;

public class DiscoveryModule(IInitConfig initConfig, INetworkConfig networkConfig) : Module
{
    /// <summary>
    /// The public key that signs the ethdisco.net node lists, as published by the Ethereum Foundation and used by geth.
    /// </summary>
    private const string EthDiscoTreeSigner = "AKA3AM6LPBYEUDMVNU3BSVQJ5AD45Y7YPOHJLEF6W26QOE4VTUDPE";

    protected override void Load(ContainerBuilder builder)
    {
        builder.Register(static context => new NodesLoaderOptions(
                LoadBootnodesAsPeerCandidates: (context.Resolve<IDiscoveryConfig>().DiscoveryVersion & DiscoveryVersion.V4) != 0))
            .SingleInstance();

        builder.RegisterType<NodesLoader>()
            .UsingConstructor(typeof(INetworkConfig), typeof(INodeStatsManager), typeof(INetworkStorage), typeof(IEnode),
                typeof(ILogManager), typeof(NodesLoaderOptions), typeof(PeerAddressPolicy))
            .AsSelf()
            .WithAttributeFiltering()
            .SingleInstance();

        builder
            // Enr discovery uses DNS to get some bootnodes.
            .AddSingleton<EnrDiscovery, IEthereumEcdsa, IForkInfo, ILogManager>((ethereumEcdsa, forkInfo, logManager) =>
                CreateEnrDiscovery(ethereumEcdsa, forkInfo, logManager))

            // Allow feeding discovery app bootnodes from enr. Need `Run` to be called.
            .AddAdvance<NodeSourceToDiscV4Feeder>(registration => registration
                .UsingConstructor(typeof(INodeSource), typeof(IDiscoveryApp), typeof(IProcessExitSource),
                    typeof(NetworkListenerState), typeof(ILogManager), typeof(PeerAddressPolicy), typeof(int))
                .SingleInstance())
            .AddKeyedSingleton<INodeSource>(NodeSourceToDiscV4Feeder.SourceKey, ctx => ctx.Resolve<EnrDiscovery>())

            // Uses by RPC also.
            .AddSingleton<IStaticNodesManager, ILogManager>(logManager =>
                new StaticNodesManager(initConfig.StaticNodesPath.GetApplicationResourcePath(initConfig.DataDir), logManager))
            // This load from file.
            .AddSingleton<ITrustedNodesManager, ILogManager>((logManager) =>
                new TrustedNodesManager(initConfig.TrustedNodesPath.GetApplicationResourcePath(initConfig.DataDir), logManager))

            .Bind<INodeSource, IStaticNodesManager>()
            .Bind<INodeSource, ITrustedNodesManager>()

            // Used by NodesLoader, and ProtocolsManager which add entry on sync peer connected
            .AddNetworkStorage(DbNames.PeersDb, DbNames.PeersDb)
            .Bind<INodeSource, NodesLoader>()
            .AddComposite<INodeSource, CompositeNodeSource>()

            // The actual thing that uses the INodeSource(s)
            .AddAdvance<PeerPool>(registration => registration
                .UsingConstructor(typeof(INodeSource), typeof(INodeStatsManager), typeof(INetworkStorage),
                    typeof(INetworkConfig), typeof(ILogManager), typeof(ITrustedNodesManager), typeof(TimeProvider), typeof(PeerAddressPolicy))
                .WithParameter(new TypedParameter(typeof(TimeProvider), TimeProvider.System))
                .As<IPeerPool>().AsSelf().SingleInstance())
            .AddSingleton<IPeerManager, PeerManager>()

            // Some config migration
            .AddDecorator<INetworkConfig>((ctx, networkConfig) =>
            {
                ChainSpec chainSpec = ctx.Resolve<ChainSpec>();

                if (networkConfig.DiscoveryDns == null)
                {
                    string chainName = BlockchainIds.GetBlockchainName(chainSpec!.NetworkId).ToLowerInvariant();
                    networkConfig.DiscoveryDns = $"enrtree://{EthDiscoTreeSigner}@all.{chainName}.ethdisco.net";
                }

                IDiscoveryConfig discoveryConfig = ctx.Resolve<IDiscoveryConfig>();
                if (discoveryConfig.Bootnodes.Length > 0)
                {
                    ILogger logger = ctx.Resolve<ILogManager>().GetClassLogger<DiscoveryModule>();
                    if (logger.IsWarn) logger.Warn($"Discovery.{nameof(IDiscoveryConfig.Bootnodes)} is deprecated and will be removed. Use Network.{nameof(INetworkConfig.Bootnodes)} instead.");
                }

                networkConfig.Bootnodes = [.. networkConfig.Bootnodes, .. discoveryConfig.Bootnodes, .. chainSpec.Bootnodes];

                return networkConfig;
            })

            // Serializers
            // The `IPrivateKeyGenerator` here is not exactly a `generator`. It is used to pass the exact same
            // private key to the discovery message serializer to sign the message.
            .AddKeyedSingleton<IPrivateKeyGenerator>(IProtectedPrivateKey.NodeKey, ctx => new SameKeyGenerator(ctx.ResolveKeyed<IProtectedPrivateKey>(IProtectedPrivateKey.NodeKey).Unprotect()))
            .AddSingleton<INodeIdResolver, NodeIdResolver>()
            .AddMessageSerializer<PingMsg, PingMsgSerializer>()
            .AddMessageSerializer<PongMsg, PongMsgSerializer>()
            .AddMessageSerializer<FindNodeMsg, FindNodeMsgSerializer>()
            .AddMessageSerializer<NeighborsMsg, NeighborsMsgSerializer>()
            .AddMessageSerializer<EnrRequestMsg, EnrRequestMsgSerializer>()
            .AddMessageSerializer<EnrResponseMsg, EnrResponseMsgSerializer>()

            ;


        // Discovery app
        // Needed regardless if used or not because of StopAsync in runner.
        // The DiscV4/5 is in CompositeDiscoveryApp.
        if (!initConfig.DiscoveryEnabled)
            builder
                .AddSingleton<IDiscoveryApp, NullDiscoveryApp>()
                .AddSingleton<INodeRecordProvider>(NullNodeRecordProvider.Instance);
        else
        {
            builder
                .AddSingleton<IDiscoveryApp, CompositeDiscoveryApp>()
                .AddSingleton<INodeRecordProvider, NodeRecordProvider>()
                .AddSingleton<EnrContentEntry[], IDiscoveryConfig>(static config => config.GetAdditionalEnrEntries())
                .AddSingleton<DiscoveryTopic, IBlockTree>(static tree =>
                    DiscoveryTopic.Eth(tree.ChainId, tree.GenesisHash ?? throw new InvalidOperationException("Genesis hash is unavailable.")))
                .AddSingleton<SnapEnrAdvertisement>()

                .AddNetworkStorage(DbNames.DiscoveryNodes, DbNames.DiscoveryNodes)
                .AddNetworkStorage(DbNames.DiscoveryV5Nodes, DbNames.DiscoveryV5Nodes)

                ;

            // DiscoveryApp and DiscoveryV5App implement IStoppableService via IDiscoveryApp,
            // but their lifecycle is owned by CompositeDiscoveryApp. Mark ExternallyOwned so
            // ServiceStopperMiddleware does not double-stop them.
            builder.RegisterType<DiscoveryV5App>()
                .UsingConstructor(typeof(PeerAddressPolicy), typeof(ILifetimeScope), typeof(IProtectedPrivateKey), typeof(IEnode),
                    typeof(IIPResolver), typeof(INetworkConfig), typeof(IDiscoveryConfig), typeof(IProcessExitSource),
                    typeof(ILogManager), typeof(NetworkListenerState), typeof(Action<ContainerBuilder>))
                .AsSelf().WithAttributeFiltering().SingleInstance().ExternallyOwned();
            builder.RegisterType<DiscoveryApp>()
                .UsingConstructor(typeof(PeerAddressPolicy), typeof(ILifetimeScope), typeof(IEnode), typeof(INetworkConfig),
                    typeof(IDiscoveryConfig), typeof(IIPResolver), typeof(IProcessExitSource), typeof(ILogManager),
                    typeof(NetworkListenerState), typeof(Action<ContainerBuilder>))
                .AsSelf().WithAttributeFiltering().SingleInstance().ExternallyOwned();
        }


        if (!networkConfig.OnlyStaticPeers)
        {
            // These are INodeSource only if `OnlyStaticPeers` is false.
            builder.Bind<INodeSource, IDiscoveryApp>();
            if (networkConfig.EnableEnrDiscovery) builder.Bind<INodeSource, EnrDiscovery>();
        }
    }

    private EnrDiscovery CreateEnrDiscovery(IEthereumEcdsa ethereumEcdsa, IForkInfo forkInfo, ILogManager logManager)
    {
        NodeRecordSigner nodeRecordSigner = new(ethereumEcdsa, new PrivateKeyGenerator().Generate());
        EnrRecordParser enrRecordParser = new(nodeRecordSigner);
        return new EnrDiscovery(enrRecordParser, networkConfig, forkInfo, logManager);
    }
}
