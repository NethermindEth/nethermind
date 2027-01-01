// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Core;
using Autofac.Features.AttributeFilters;
using Microsoft.Extensions.Logging;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Logging.Microsoft;
using Nethermind.Stats;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Kademlia;

public abstract class DiscoveryKademliaModuleBase(Node currentNode, IReadOnlyList<Node> bootNodes, string discoveryStorageKey, bool publishQueriedNodesOnly = false) : Module
{
    protected DiscoveryKademliaModuleBase(Node currentNode, IReadOnlyList<Node> bootNodes, string discoveryStorageKey)
        : this(currentNode, bootNodes, discoveryStorageKey, publishQueriedNodesOnly: false)
    {
    }

    protected override void Load(ContainerBuilder builder)
    {
        builder.RegisterInstance(new DiscoveryRequestActivity());
        RegisterProtocolServices(builder);

        builder
            .AddModule(new KademliaModule<PublicKey, Node, ValueHash256>())
            .AddSingleton<ILoggerFactory, ILogManager>(static logManager => new NethermindLoggerFactory(logManager))
            .AddSingleton<IKademliaDistance<ValueHash256>>(ValueHash256KademliaDistance.Instance)
            .AddSingleton<IKeyOperator<PublicKey, Node, ValueHash256>, PublicKeyKeyOperator>()
            .AddSingleton<KademliaConfig<Node>>(ctx =>
            {
                KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(
                    currentNode,
                    bootNodes,
                    ctx.Resolve<IDiscoveryConfig>(),
                    ctx.ResolveOptional<IDiscoveryNodeExemptions>() ?? NullDiscoveryNodeExemptions.Instance);
                config.PublishQueriedNodesOnly = publishQueriedNodesOnly;
                return config;
            })
            .AddSingleton<DiscoveryExemptionRevocation>();

        builder.RegisterBuildCallback(scope =>
        {
            if (scope.ResolveOptional<IDiscoveryNodeExemptions>() is not null)
            {
                scope.Resolve<DiscoveryExemptionRevocation>();
            }
        });

        builder.RegisterType<DiscoveryPersistenceManager>()
            .UsingConstructor(typeof(INetworkStorage), typeof(INodeStatsManager), typeof(IKademliaMessageSender<PublicKey, Node>),
                typeof(IKademlia<PublicKey, Node>), typeof(IDiscoveryConfig), typeof(ILogManager), typeof(PeerAddressPolicy))
            .AsSelf()
            .WithAttributeFiltering()
            .WithParameter(ResolvedParameter.ForKeyed<INetworkStorage>(discoveryStorageKey))
            .SingleInstance()
            .OnActivated(activation => activation.Instance.RequestActivity = activation.Context.Resolve<DiscoveryRequestActivity>());
    }

    protected abstract void RegisterProtocolServices(ContainerBuilder builder);
}
