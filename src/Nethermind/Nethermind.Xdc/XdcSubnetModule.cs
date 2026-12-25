// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Consensus;
using Nethermind.Consensus.Rewards;
using Nethermind.Core;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.RLP;
using Nethermind.Xdc.RPC;
using Nethermind.Xdc.Spec;

namespace Nethermind.Xdc;

public class XdcSubnetModule : XdcModule
{
    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);
        builder
            .Map<XdcChainSpecEngineParameters, ChainSpec>(chainSpec =>
                chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcSubnetChainSpecEngineParameters>())
            .Add<StartXdcSubnetBlockProducer>()
            .AddSingleton<XdcSubnetBlockProducerFactory>()
            .Bind<IBlockProducerFactory, XdcSubnetBlockProducerFactory>() // overrides the base producer binding; runner stays XdcBlockProducerFactory
            .AddModule(new XdcHeaderModule(new XdcSubnetHeaderDecoder())) // overrides the mainnet decoders registered by XdcModule.Load above
            .AddSingleton<IEpochSwitchManager, SubnetEpochSwitchManager>()
            .AddSingleton<ISubnetMasternodesCalculator, SubnetMasternodesCalculator>()
            .Bind<IMasternodesCalculator, ISubnetMasternodesCalculator>()
            .AddSingleton<ISealValidator, XdcSubnetSealValidator>()
            .Bind<ISnapshotManager, ISubnetSnapshotManager>()
            .AddDecorator<IXdcStateSyncSnapshotManager, SubnetStateSyncSnapshotManager>()
            .AddSingleton<IPenaltyHandler, SubnetPenaltyHandler>()
            .AddSingleton<IMasternodeRpcEpochs, SubnetMasternodeRpcEpochs>();

        builder.RegisterType<SubnetSnapshotManager>().As<ISubnetSnapshotManager>().WithAttributeFiltering().SingleInstance();
    }

    protected override XdcChainSpecLoader CreateChainSpecLoader() => new XdcSubnetChainSpecLoader();

    protected override void RegisterRewardCalculator(ContainerBuilder builder) =>
        builder.AddScoped<IRewardCalculator, XdcSubnetRewardCalculator>();

    protected override ulong VotingContractCandidatesSlot => MasternodeVotingContract.SubnetCandidatesSlot;
}
