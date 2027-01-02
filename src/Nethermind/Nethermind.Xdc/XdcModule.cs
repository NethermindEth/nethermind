// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Db.Rocks.Config;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Init.Modules;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Discovery.Discv4;
using Nethermind.Network.Discovery.Discv4.Messages;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastSync;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.P2P;
using Nethermind.Xdc.P2P.Messages;
using Nethermind.Xdc.RPC;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.TxPool;
using Nethermind.Xdc.Discovery;
using System;

namespace Nethermind.Xdc;

public class XdcModule : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);

        builder
            .AddModule(new XdcHeaderModule())
            .AddDecorator<IRocksDbConfigFactory, XdcRocksDbConfigFactory>() // Register custom RocksDb config factory that handles XdcSnapshots without validation
            .AddDecorator<IReceiptsRootCalculator, XdcReceiptsRootCalculator>()
            .AddProtocolHandler<P2P.XdcProtocolHandler>() // One factory per version; each intercepts the ETH protocol at its own version number
            .AddProtocolHandler<P2P.Xdc164ProtocolHandler>()
            .AddProtocolHandler<P2P.Xdc165ProtocolHandler>()
            .AddSingleton<ITxPool>(CreateTxPool)
            .Intercept<ChainSpec>(CreateChainSpecLoader().ProcessChainSpec)
            .AddSingleton<ISpecProvider, XdcChainSpecBasedSpecProvider>()
            .Map<XdcChainSpecEngineParameters, ChainSpec>(chainSpec =>
                chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<XdcChainSpecEngineParameters>())

            .AddDecorator<IGenesisBuilder, XdcGenesisBuilder>()
            .AddScoped<IBlockProcessor, XdcBlockProcessor>()
            .AddKeyedScoped<BlockProcessor, XdcTransactionTraceBlockProcessor>(TransactionTraceModule.BlockProcessorKey)
            .AddSingleton<IBlockExecutionContextFactory, XdcBlockExecutionContextFactory>()

            .Add<StartXdcBlockProducer>()
            .AddSingleton<XdcBlockProducerFactory>()
            .Bind<IBlockProducerFactory, XdcBlockProducerFactory>()
            .Bind<IBlockProducerRunnerFactory, XdcBlockProducerFactory>()


            // stores
            .AddSingleton<IHeaderStore, XdcHeaderStore>()
            .AddSingleton<IXdcHeaderStore, XdcHeaderStore>()
            .AddSingleton<IBlockStore, XdcBlockStore>()
            .AddSingleton<IBlockTree, XdcBlockTree>()
            .AddDecorator<IBlockhashStore, XdcBlockhashStore>()
            .AddDecorator<IBlockhashStore, XdcMulticall3Installer>()
            .AddDecorator<IPrecompileProvider, XdcPrecompileProvider>()

            // Sys contracts
            //TODO this might not be wired correctly
            .AddSingleton<
                IMasternodeVotingContract,
                ISpecProvider,
                IReadOnlyTxProcessingEnvFactory>(CreateVotingContract)
            .AddSingleton<XdcSyncReadOnlyTxProcessingEnvFactory>()
            .AddSingleton<IMintedRecordContract, MintedRecordContract>()

            // sealer
            .AddSingleton<ISealer, XdcSealer>()

            // signing transactions cache
            .AddSingleton<ISigningTxCache, SigningTxCache>()

            // penalty handler
            .AddSingleton<IPenaltyHandler, PenaltyHandler>()

            // forensics handler
            .AddSingleton<IForensicsProcessor, NullForensicsProcessor>()

            .AddDecorator<ITxSender, XdcTxSender>()

            // Validators
            .AddDecorator<ITxValidator>(static (_, txValidator) => XdcTxValidator.Decorate(txValidator))
            .AddSingleton<IBlockValidator, XdcBlockValidator>()
            .AddSingleton<IHeaderValidator, XdcHeaderValidator>()
            .AddSingleton<ISealValidator, XdcSealValidator>()
            .AddSingleton<IUnclesValidator, MustBeEmptyUnclesValidator>()

            // managers
            .AddSingleton<IMasternodesCalculator, MasternodesCalculator>()
            .AddSingleton<IVotesManager, VotesManager>()
            .AddSingleton<IQuorumCertificateManager, QuorumCertificateManager>()
            .AddSingleton<ITimeoutCertificateManager, TimeoutCertificateManager>()
            .AddSingleton<IEpochSwitchManager, EpochSwitchManager>()
            .AddSingleton<IXdcConsensusContext, XdcConsensusContext>()
            .AddDatabase(XdcRocksDbConfigFactory.XdcSnapshotDbName)
            .AddDatabase(XdcRocksDbConfigFactory.XdcRewardsDbName)
            .AddDatabase(XdcRocksDbConfigFactory.XdcVotesDbName, static settings => settings.PersistRepairMarkerUntilAcknowledged = true)
            .AddSingleton<IPenaltyHandler, PenaltyHandler>()
            .AddSingleton<ITimeoutTimer, TimeoutTimer>()
            .AddSingleton<ISyncInfoManager, SyncInfoManager>()

            // sync
            .AddSingleton<IBeaconSyncStrategy, XdcBeaconSyncStrategy>()
            .AddSingleton<IXdcStateSyncSnapshotManager, XdcStateSyncSnapshotManager>()
            .AddSingleton<IStateSyncPivot, XdcStateSyncPivot>()
            .AddDecorator<IFlatDbManager, SyncStateFlatDbManager>()


            //Network
            .AddSingleton<IProtocolValidator, XdcProtocolValidator>()
            .AddSingleton<IForkInfo, XdcForkInfo>()
            .AddSingleton<XdcConsensusMessageHandler.Factory>()
            .AddMessageSerializer<VoteMsg, VoteMsgSerializer>()
            .AddMessageSerializer<SyncInfoMsg, SyncInfoMsgSerializer>()
            .AddMessageSerializer<TimeoutMsg, TimeoutMsgSerializer>()
            .AddMessageSerializer<PingMsg, XdcPingMsgSerializer>()
            .AddMessageSerializer<XdcGetPooledTransactionsMessage, XdcGetPooledTransactionsMessageSerializer>()

            .AddLast<ITxGossipPolicy, XdcTxGossipPolicy>()
            .AddLast<IP2PCapabilityResolver, XdcP2PCapabilityResolver>()
            .RemoveOrderedComponents<IP2PCapabilityResolver, DefaultP2PCapabilityResolver>()
            .AddSingleton<IBlockProducerTxSourceFactory, XdcTxPoolTxSourceFactory>()

            // block processing
            .AddScoped<ITransactionProcessor, XdcTransactionProcessor>()
            .AddSingleton<IGasLimitCalculator, XdcGasLimitCalculator>()
            .AddSingleton<IDifficultyCalculator, XdcDifficultyCalculator>()
            .AddScoped<IProducedBlockSuggester, XdcBlockSuggester>()

            // Keeps eth_gasPrice from suggesting a price MinGasPriceFilter would then reject
            .AddDecorator<IGasPriceOracle, XdcGasPriceOracle>()

            .RegisterSingletonJsonRpcModule<IXdcRpcModule, XdcRpcModule>()
            .RegisterSingletonJsonRpcModule<IXdcExtendedRpcModule, XdcExtendedRpcModule>()
            .RegisterSingletonJsonRpcModule<IXdcExtendedEthRpcModule, XdcExtendedEthModule>()
            .AddSingleton<IMasternodeRpcEpochs, MasternodeRpcEpochs>()
            .RegisterSingletonJsonRpcModule<IXdcMasternodeEthRpcModule, XdcMasternodeEthModule>()
            .OnBuild(static _ => XdcBlockParameterConverter.Register());

        RegisterRewardCalculator(builder);
        builder.RegisterType<RewardsStore>().As<IRewardsStore>().As<IStartable>().WithAttributeFiltering().SingleInstance();
        builder.RegisterType<SnapshotManager>().As<ISnapshotManager>().WithAttributeFiltering().SingleInstance();
        builder.RegisterType<SignTransactionManager>().As<ISignTransactionManager>().As<IStartable>().SingleInstance();

        // Overrides DiscoveryApp registered in DiscoveryModule (via NethermindModule).
        // Safe: plugins are always loaded after NethermindModule in NethermindRunnerModule, so last-registration-wins is guaranteed.
        builder.RegisterType<XdcDiscoveryApp>().As<DiscoveryApp>().WithAttributeFiltering().SingleInstance().ExternallyOwned();
    }

    protected virtual XdcChainSpecLoader CreateChainSpecLoader() => new();

    protected virtual void RegisterRewardCalculator(ContainerBuilder builder) =>
        builder.AddScoped<IRewardCalculator, XdcRewardCalculator>();

    private static ITxPool CreateTxPool(IComponentContext ctx)
    {
        // Non-trivial cast: ISpecProvider -> XdcChainSpecBasedSpecProvider.
        // Safe in the XDC context because XDC nodes are always configured with
        // XdcChainSpecBasedSpecProvider. Throws early at startup if the DI
        // container is mis-configured rather than silently returning null.
        ISpecProvider registeredSpecProvider = ctx.Resolve<ISpecProvider>();
        XdcChainSpecBasedSpecProvider specProvider = registeredSpecProvider as XdcChainSpecBasedSpecProvider
            ?? throw new InvalidOperationException(
                $"Expected {nameof(XdcChainSpecBasedSpecProvider)} but got {registeredSpecProvider.GetType().Name}. " +
                "Ensure the DI container registers XdcChainSpecBasedSpecProvider for ISpecProvider.");
        IChainHeadInfoProvider chainHeadInfoProvider = ctx.Resolve<IChainHeadInfoProvider>();
        IBlockTree blockTree = ctx.Resolve<IBlockTree>();
        ILogManager logManager = ctx.Resolve<ILogManager>();

        return new Nethermind.TxPool.TxPool(ctx.Resolve<IEthereumEcdsa>(),
            ctx.Resolve<IBlobTxStorage>(),
            chainHeadInfoProvider,
            ctx.Resolve<ITxPoolConfig>(),
            ctx.Resolve<ITxValidator>(),
            ctx.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey),
            logManager,
            new XdcTransactionComparerProvider(specProvider, blockTree).GetDefaultComparer(),
            ctx.Resolve<FrameTxWidthLedger>(),
            ctx.Resolve<ITxGossipPolicy>(),
            CreateIncomingTxFilters(ctx),
            true,
            frameTxPrefixSimulator: ctx.ResolveOptional<IFrameTxPrefixSimulator>(),
            stateHeaderProvider: ctx.Resolve<IStateHeaderProvider>());
    }

    internal static IIncomingTxFilter[] CreateIncomingTxFilters(IComponentContext ctx)
    {
        ISpecProvider specProvider = ctx.Resolve<ISpecProvider>();
        IChainHeadInfoProvider chainHeadInfoProvider = ctx.Resolve<IChainHeadInfoProvider>();
        ILogManager logManager = ctx.Resolve<ILogManager>();

        return
        [
            new FreeSpecialTransactionFilter(),
            new SignTransactionFilter(ctx.Resolve<ISnapshotManager>(), ctx.Resolve<IBlockTree>(), specProvider),
            new BlackListedAddressFilter(chainHeadInfoProvider, specProvider, logManager),
            new MinGasPriceFilter(chainHeadInfoProvider, specProvider, logManager)
        ];
    }

    private IMasternodeVotingContract CreateVotingContract(
        ISpecProvider specProvider,
        IReadOnlyTxProcessingEnvFactory readOnlyTxProcessingEnv)
    {
        IXdcReleaseSpec spec = (XdcReleaseSpec)specProvider.GetFinalSpec();
        return new MasternodeVotingContract(spec.MasternodeVotingContract, readOnlyTxProcessingEnv, VotingContractCandidatesSlot);
    }

    /// <summary>The storage slot of the <c>candidates</c> array in this chain's validator contract.</summary>
    protected virtual ulong VotingContractCandidatesSlot => MasternodeVotingContract.MainnetCandidatesSlot;
}
