// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv5.Packets;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;

namespace Nethermind.Network.Discovery.Discv5.Kademlia;

/// <summary>
/// Specifies the protocol-specific Kademlia services used by discv5.
/// </summary>
public sealed class KademliaModule(Node currentNode, IReadOnlyList<Node> bootNodes, CancellationToken stoppingToken = default) : DiscoveryKademliaModuleBase(currentNode, bootNodes, DiscoveryStorageKeys.V5, publishQueriedNodesOnly: true)
{
    protected override void RegisterProtocolServices(ContainerBuilder builder)
    {
        builder.RegisterType<TopicDiscoveryService>()
            .WithParameter(TypedParameter.From(stoppingToken))
            .As<ITopicDiscoveryService>()
            .AsSelf()
            .SingleInstance();
        builder.RegisterType<KademliaAdapter>()
            .WithAttributeFiltering()
            .As<IKademliaAdapter>()
            .AsSelf()
            .SingleInstance()
            .OnActivated(activation => activation.Instance.RequestActivity = activation.Context.Resolve<DiscoveryRequestActivity>());
        builder
            .AddSingleton<IDiscv5RecordFilter>(ExecutionLayerDiscv5RecordFilter.Instance)
            .AddSingleton<IKademliaNodeSource, NodeSource>()
            .Bind<IKademliaMessageSender<PublicKey, Node>, IKademliaAdapter>()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<DiscoveryV5Transport>()
            .AddSingleton<PacketCodec>();
    }
}
