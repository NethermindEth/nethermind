// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Core;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Diagnostics;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.SyncCommittee;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.BeaconChain.ValidatorClient;
using Nethermind.BeaconChain.ValidatorClient.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorClient.AttesterDuties;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Init.Modules;
using Nethermind.Merge.Plugin;
using Nethermind.Specs.ChainSpecStyle;

namespace Nethermind.BeaconChain;

/// <summary>
/// Embedded consensus-layer driver: follows the Ethereum beacon chain and drives block
/// processing through the engine API handlers, removing the need for an external
/// consensus client.
/// </summary>
public class BeaconChainPlugin(IBeaconChainConfig config, IValidatorClientConfig validatorClientConfig) : INethermindPlugin
{
    public string Name => "BeaconChain";
    public string Description => "Embedded Ethereum consensus-layer driver";
    public string Author => "Nethermind";
    public bool Enabled => config.Enabled || (validatorClientConfig.Enabled
        ? throw new InvalidConfigurationException("ValidatorClient.Enabled requires BeaconChain.Enabled; no attester duties are performed.", ExitCodes.ConflictingConfigurations)
        : false);
    public IModule Module => new BeaconChainModule();
}

public class BeaconChainModule : Module
{
    internal static void ValidatePreset(BeaconChainSpec spec)
    {
        if (spec.SlotsPerEpoch != Presets.SlotsPerEpoch || spec.SecondsPerSlot != Presets.SecondsPerSlot)
            throw new InvalidConfigurationException("The beacon chain slot timing does not match the selected consensus preset.", ExitCodes.ConflictingConfigurations);
    }

    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);

        builder
            .AddSingleton<BeaconChainService>()
            .AddSingleton<ProcessStallWatchdog>()
            // The network and its fork timing come from the execution layer's chainspec, so both sides follow the same schedule.
            .AddSingleton<ISignatureVerifier>(BlsSignatureVerifier.Instance)
            // Resolved only for a BeaconChain.NetworkConfigFile, so the spec and the beacon API share one loaded and checked copy.
            .AddSingleton<BeaconNetworkConfig, IBeaconChainConfig, ISpecProvider>(static (chainConfig, specProvider) =>
                BeaconNetworkConfig.Load(chainConfig.NetworkConfigFile ?? throw new InvalidOperationException("BeaconChain.NetworkConfigFile is not set."), specProvider.ChainId))
            .AddSingleton<BeaconChainSpec, ISpecProvider, IBeaconChainConfig, ChainSpec, ISignatureVerifier, Lazy<BeaconNetworkConfig>>((specProvider, chainConfig, chainSpec, signatureVerifier, networkConfig) =>
            {
                BeaconPresetSelection.Initialize(specProvider.ChainId);
                IEnumerable<ulong>? blobScheduleTimestamps = chainSpec.Parameters.BlobSchedule?.Select(static entry => entry.Timestamp);
                BeaconChainSpec spec = chainConfig.NetworkConfigFile is not null
                    ? BeaconChainSpec.ForNetworkConfig(networkConfig.Value, specProvider, chainConfig.GloasForkVersion, blobScheduleTimestamps)
                    : BeaconChainSpec.ForExecution(specProvider, chainConfig.GloasForkVersion, blobScheduleTimestamps);
                spec = spec with { SignatureVerifier = signatureVerifier, EnforceEip8560 = chainConfig.EnforceEip8560 };
                ValidatePreset(spec);
                return spec;
            })
            .AddSingleton<BeaconChainStore>()
            .AddSingleton<CommitteeCacheLru>()
            .AddSingleton<PubkeyCache, BeaconChainSpec>(static spec => new PubkeyCache { SignatureVerifier = spec.SignatureVerifier })
            .AddSingleton<CheckpointSync>()
            .AddSingleton<BeaconChainStatusHolder>()
            .Bind<IBeaconChainStatusSource, BeaconChainStatusHolder>()
            .AddSingleton<LocalMetadataSource>()
            .AddSingleton<SlotClock>()
            .AddSingleton<ColumnStoreWriter>()
            .Bind<IColumnWriteScheduler, ColumnStoreWriter>()
            .AddSingleton<StoredDataColumnSidecars>()
            .Bind<IDataColumnSidecarPersistence, StoredDataColumnSidecars>()
            .AddSingleton<DataColumnSidecarPool>()
            .AddSingleton<ExecutionPayloadEnvelopePool>()
            .Bind<IExecutionPayloadEnvelopePool, ExecutionPayloadEnvelopePool>()
            .AddSingleton<BeaconP2P>()
            .Bind<IBeaconP2P, BeaconP2P>()
            .AddSingleton<BeaconDiscovery>()
            .AddSingleton<GossipSeen>()
            .Bind<IGossipSeen, GossipSeen>()
            .AddSingleton<ExecutionPayloadArrivals>()
            .AddSingleton<GossipRules>()
            .AddSingleton<BeaconBlockGossipHandler>()
            .Bind<IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu>, BeaconBlockGossipHandler>()
            .Bind<IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas>, BeaconBlockGossipHandler>()
            .AddSingleton<AggregateGossipHandler>()
            .Bind<IGossipMessageHandler<SignedAggregateAndProof>, AggregateGossipHandler>()
            .Bind<IGossipMessageHandler<SignedAggregateAndProofGloas>, AggregateGossipHandler>()
            .AddSingleton<AttesterSlashingGossipHandler>()
            .Bind<IGossipMessageHandler<AttesterSlashing>, AttesterSlashingGossipHandler>()
            .Bind<IGossipMessageHandler<AttesterSlashingGloas>, AttesterSlashingGossipHandler>()
            .AddSingleton<ExecutionPayloadEnvelopeGossipHandler>()
            .Bind<IGossipMessageHandler<SignedExecutionPayloadEnvelope>, ExecutionPayloadEnvelopeGossipHandler>()
            .AddSingleton<PayloadAttestationGossipHandler>()
            .Bind<IGossipMessageHandler<PayloadAttestationMessage>, PayloadAttestationGossipHandler>()
            .AddSingleton<AttestationGossipHandler>()
            .Bind<IGossipMessageHandler<GossipAttestation>, AttestationGossipHandler>()
            .AddSingleton<GossipRouter>()
            .Bind<IGossipRouter, GossipRouter>()
            .AddSingleton<AttestationPool>()
            .AddSingleton<SingleAttestationValidator>()
            .AddSingleton<AttestationSubnets>()
            .AddSingleton<SyncCommitteePool>()
            .AddSingleton<SyncCommitteeValidator>()
            .AddSingleton<SyncCommitteeSubnets>()
            .AddSingleton<BlockAttestationPool>()
            .AddSingleton<ProposerPreparations>()
            .AddSingleton<BeaconBlockProducer>()
            .AddSingleton<PayloadAttestationPool>()
            .AddSingleton<GloasBlockProducer>()
            .AddSingleton<GossipMessageValidator>()
            .AddSingleton<ColumnGossipRouter>()
            .AddSingleton<BeaconPeerManager>()
            .Bind<IBeaconPeerManager, BeaconPeerManager>()
            .AddSingleton<RangeSync>()
            .AddSingleton<ColumnBackfill>()
            .AddSingleton<BeaconSyncOrchestrator>()
            .Bind<IGossipConsumer, BeaconSyncOrchestrator>()
            .AddSingleton<ForkChoiceSnapshotHolder>()
            .AddSingleton<ProposerLookaheadHolder>()
            .AddSingleton<ValidatorApiHead>()
            .AddSingleton<IBeaconNodeValidatorApi, BeaconNodeValidatorApi>()
            .AddSingleton<IAttesterApi, AttesterApi>()
            .AddSingleton<IAggregatorApi, AggregatorApi>()
            .AddSingleton<IProposerApi, ProposerApi>()
            .AddSingleton<IGloasProposerApi, GloasProposerApi>()
            .AddSingleton<ISyncCommitteeApi, SyncCommitteeApi>()
            .AddSingleton<GloasCustodySamplingAvailability>()
            .AddSingleton<IPtcApi, PtcApi>()
            .AddSingleton<IValidatorSigner, Web3SignerClient>()
            .AddSingleton<ISlotTimer, SlotTimer>()
            .AddSingleton<Attester>()
            .AddSingleton<Aggregator>()
            .AddSingleton<AttesterDutyRunner>()
            .AddSingleton<SyncCommitteeDutyRunner>()
            .AddSingleton<PtcDutyRunner>()
            .AddSingleton<ProposerDutyRunner>()
            .AddStep(typeof(StartValidatorClient))
            .AddSingleton<FailedBlockRoots>()
            .AddSingleton<IBlockImporterFactory, BlockImporterFactory>()
            .AddSingleton<INodeColumnCustodySource, BeaconDiscovery>(discovery => new DiscoveryNodeCustodySource(discovery))
            .AddSingleton<ExternalClDetector>()
            .AddSingleton<EngineDriver>()
            .Bind<IEngineDriver, EngineDriver>()
            .AddDecorator<IEngineRpcModule, ExternalClInterceptingEngineRpcModule>()
            .AddColumnDatabase<BeaconChainDbColumns>("beaconChain")
            .AddStep(typeof(StartBeaconChain))
            ;

        // Gated separately: the API can be off while the driver runs, but not the reverse.
        builder.RegisterModule(new Api.BeaconApiModule());
    }
}
