// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Api.Monitoring;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Scheduler;
using Nethermind.Consensus.Tracing;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.State.OverridableEnv;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Logging;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;
using Nethermind.Wallet;

namespace Nethermind.Init.Modules;

public class BlockProcessingModule(IInitConfig initConfig, IBlocksConfig blocksConfig) : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        builder
            // Validators
            .AddSingleton<TxValidator, ISpecProvider>((spec) => new TxValidator(spec.ChainId))
            .Bind<ITxValidator, TxValidator>()
            .AddKeyedSingleton<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey,
                static ctx => new SpecChangeTxValidator(ctx.Resolve<ISpecProvider>().ChainId))
            .AddSingleton<IBlockValidator, BlockValidator>()
            .AddSingleton<IHeaderValidator, HeaderValidator>()
            .AddSingleton<IUnclesValidator, UnclesValidator>()

            .AddLast<ITxGossipPolicy, SpecDrivenTxGossipPolicy>()

            // Block preprocessor steps, injected as an ordered IReadOnlyList<IBlockPreprocessorStep>.
            // Consensus plugins prepend/append their own steps via the same DSL.
            // Single instance: the engine handler starts a recovery that this step must see in flight.
            .AddSingleton<RecoverSignatures>()
            .AddFirst<IBlockPreprocessorStep>(static ctx => ctx.Resolve<RecoverSignatures>())
            // The prewarmer waits on the recovery this instance has in flight rather than polling the transactions.
            .Bind<ISenderRecoveryTracker, RecoverSignatures>()
            .AddLast<IBlockPreprocessorStep, BlockAccessListRecoveryStep>()

            // Block processing components common between rpc, validation and production
            .AddModule(new TransactionProcessingModule())
            .AddScoped<IBeaconBlockRootHandler, BeaconBlockRootHandler>()
            .AddScoped<IBlockhashStore, BlockhashStore>()
            .AddScoped<IBranchProcessor, BranchProcessor>()
            .AddScoped<IInclusionListSatisfactionChecker, InclusionListSatisfactionChecker>()
            .AddScoped<IBlockProcessor, StandardBlockProcessor>()
            .AddScoped<IWithdrawalProcessor, WithdrawalProcessor>()
            .AddSingleton<IWithdrawalProcessorFactory, WithdrawalProcessorFactory>()
            .AddScoped<IExecutionRequestsProcessor, ExecutionRequestsProcessor>()

            .AddScoped<CodeInfoRepositoryFactory, IPrecompileProvider, ICodeCache>((precompileProvider, codeCache) =>
                worldState => new CacheCodeInfoRepository(worldState, precompileProvider, codeCache))
            .AddScoped<TransactionProcessorAdapterFactory>(CreateExecuteAdapter)
            .AddScoped<ITransactionProcessorAdapter, ITransactionProcessor, TransactionProcessorAdapterFactory>(
                static (transactionProcessor, adapterFactory) => adapterFactory(transactionProcessor))
            .AddScoped<BalTxProcessorFactory>()
            .AddScoped<ZeroNonceStorageAccountsTransition>()
            .AddScoped<IBlockAccessListManager, BlockAccessListManager>()

            .AddScoped<IProcessingStats, ProcessingStats>()
            .AddScoped<BlockProcessor.IBlockProductionTransactionPicker, ISpecProvider, IBlocksConfig>((specProvider, blocksConfig) =>
                new BlockProcessor.BlockProductionTransactionPicker(specProvider, blocksConfig.BlockProductionMaxTxKilobytes))
            .AddSingleton<IReadOnlyTxProcessingEnvFactory, AutoReadOnlyTxProcessingEnvFactory>()
            .AddSingleton<IShareableTxProcessorSource, ShareableTxProcessingSource>()

            // Its own env with its own code cache: a deploy frame in a validation prefix deposits code, nothing
            // journals the process-wide cache, and the prefix is rolled back — including when it is rejected.
            .AddSingleton<IFrameTxPrefixSimulator, ILifetimeScope, IWorldStateManager, ISpecProvider, IBlockFinder, ITxPoolConfig, ILogManager>(
                (lifetime, worldStateManager, specProvider, blockFinder, txPoolConfig, logManager) => new FrameTxPrefixSimulator(
                    new AutoReadOnlyTxProcessingEnvFactory(lifetime, worldStateManager, shareCodeCache: false),
                    blockFinder, specProvider, txPoolConfig, logManager))
            // Its own code cache for the same reason: the replay materialises code the access list deploys.
            .AddSingleton<IProfile2EligibilityReplayer, ILifetimeScope, IWorldStateManager, ISpecProvider, IEthereumEcdsa, ILogManager>(
                (lifetime, worldStateManager, specProvider, ecdsa, logManager) => new Profile2EligibilityReplayer(
                    new AutoReadOnlyTxProcessingEnvFactory(lifetime, worldStateManager, shareCodeCache: false),
                    ecdsa, logManager))
            .Add<BlockchainProcessorFacade>()

            .AddSingleton<OverridableEnvFactory>()
                .Bind<IOverridableEnvFactory, OverridableEnvFactory>()
                .Bind<ITraceEnvFactory, OverridableEnvFactory>()
            .AddScopedOpenGeneric(typeof(IOverridableEnv<>), typeof(DisposableScopeOverridableEnv<>))
            .AddSingleton<InvalidBlockDiagnostics>()

            // The main block processing pipeline, anything that requires the use of the main IWorldState is wrapped
            // in a `IMainProcessingContext`.
            .AddSingleton<IMainProcessingContext, MainProcessingContext>()
            // Then component that has no ambiguity is extracted back out.
            .Map<IBlockProcessingQueue, MainProcessingContext>(ctx => (IBlockProcessingQueue)ctx.BlockchainProcessor)
            .Map<IBlockProcessingPauseControl, MainProcessingContext>(ctx => (IBlockProcessingPauseControl)ctx.BlockchainProcessor)
            .Bind<IMainProcessingContext, MainProcessingContext>()

            .AddSingleton<INonceManager, IChainHeadInfoProvider, IStateHeaderProvider, IStateReader>((chainHeadInfoProvider, stateHeaderProvider, stateReader) =>
                new NonceManager(chainHeadInfoProvider, stateHeaderProvider, stateReader))
            .AddSingleton<ITransactionComparerProvider, ISpecProvider, IBlockTree>((specProvider, blockTree) =>
                new TransactionComparerProvider(specProvider, blockTree.AsReadOnly()))
            .AddSingleton<ITxPool>(static ctx => new TxPool.TxPool(
                ctx.Resolve<IEthereumEcdsa>(),
                ctx.Resolve<IBlobTxStorage>(),
                ctx.Resolve<IChainHeadInfoProvider>(),
                ctx.Resolve<ITxPoolConfig>(),
                ctx.Resolve<ITxValidator>(),
                ctx.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey),
                ctx.Resolve<ILogManager>(),
                ctx.Resolve<ITransactionComparerProvider>().GetDefaultComparer(),
                ctx.Resolve<FrameTxWidthLedger>(),
                ctx.Resolve<ITxGossipPolicy>(),
                incomingTxFilters: [.. ctx.Resolve<IEnumerable<IIncomingTxFilter>>()],
                frameTxPrefixSimulator: ctx.ResolveOptional<IFrameTxPrefixSimulator>(),
                stateHeaderProvider: ctx.Resolve<IStateHeaderProvider>()))
            .AddSingleton<ITxSender, ITxPool, IWallet, IChainHeadSpecProvider, ITimestamper, INonceManager, IEthereumEcdsa>((txPool, wallet, specProvider, timestamper, nonceManager, ecdsa) =>
                new TxPoolSender(txPool, new TxSealer(new WalletTxSigner(wallet, specProvider.ChainId), timestamper), nonceManager, ecdsa, specProvider))
            .AddSingleton<IBackgroundTaskScheduler, IMainProcessingContext, IChainHeadInfoProvider, ILogManager>((mainProcessingContext, chainHeadInfoProvider, logManager) => new BackgroundTaskScheduler(
                mainProcessingContext.BranchProcessor,
                chainHeadInfoProvider,
                initConfig.BackgroundTaskConcurrency,
                initConfig.BackgroundTaskMaxNumber,
                logManager))

            // Some configuration that applies to validation and rpc but not to block producer. Plugins can add
            // modules in case they have special case where it only apply to validation and rpc but not block producer.
            .AddSingleton<IBlockValidationModule, StandardBlockValidationModule>()

            // Block production components
            .AddSingleton<IRewardCalculator>(NoBlockRewards.Instance)
            .AddSingleton<ISealValidator>(NullSealEngine.Instance)
            .AddSingleton<ISealer>(NullSealEngine.Instance)
            .AddSingleton<ISealEngine, SealEngine>()
            .AddSingleton<IBlockProducerTxSourceFactory, TxPoolTxSourceFactory>()
            .AddSingleton<FrameTxWidthLedger>()
                .Bind<IFrameTxWidthLedger, FrameTxWidthLedger>()
            .AddSingleton<IBlockProductionPolicy, BlockProductionPolicy>()
            .AddSingleton<IManualBlockProductionTrigger, BuildBlocksWhenRequested>()
            .AddSingleton<InitializedBlockProducer>(static ctx => new(ResolveBlockProductionFactory<IBlockProducerFactory>(ctx).InitBlockProducer()))
            .AddSingleton<IBlockProducerRunner>(CreateBlockProducerRunner)

            .AddSingleton<IGasPriceOracle, IBlockFinder, ISpecProvider, ILogManager, IBlocksConfig>((blockTree, specProvider, logManager, blocksConfig) =>
                new GasPriceOracle(
                    blockTree,
                    specProvider,
                    logManager,
                    blocksConfig.MinGasPrice
                ))

            // Genesis
            .AddSingleton<GenesisLoader.Config>((ctx) => new GenesisLoader.Config(
                string.IsNullOrWhiteSpace(initConfig?.GenesisHash) ? null : new Hash256(initConfig.GenesisHash),
                TimeSpan.FromMilliseconds(ctx.Resolve<IBlocksConfig>().GenesisTimeoutMs)))
            .AddScoped<IGenesisBuilder, GenesisBuilder>()
            .AddScoped<IGenesisLoader, GenesisLoader>()
            ;

        // InitializedBlockProducer owns the factory-created producer, so a plugin that overrides IBlockProducer
        // does not leak it and the default producer is not disposed twice.
        builder.Register(static ctx => ctx.Resolve<InitializedBlockProducer>().Producer
                ?? throw new NotSupportedException($"Mining in {ctx.Resolve<ChainSpec>().SealEngineType} mode is not supported"))
            .As<IBlockProducer>()
            .WithMetadata(FactoryProducerMetadata, true)
            .SingleInstance()
            .ExternallyOwned();

        // Metering costs a virtual dispatch and an atomic per precompile call, so it is only installed
        // when something is there to scrape it.
        builder.AddDecorator<IPrecompileProvider>(static (ctx, inner) =>
        {
            IMetricsConfig metricsConfig = ctx.Resolve<IMetricsConfig>();
            if (!metricsConfig.IsMonitoringEnabled()) return inner;

            MeteredPrecompileProvider metered = new(inner);
            ctx.Resolve<IMonitoringService>().AddMetricsUpdateAction(metered.PublishMetrics);
            return metered;
        });

        builder.AddSingleton<IMainStateBlockProducerEnvFactory, GlobalWorldStateBlockProducerEnvFactory>();

        if (blocksConfig.BuildBlocksOnMainState)
        {
            builder.Bind<IBlockProducerEnvFactory, IMainStateBlockProducerEnvFactory>()
                .AddScoped<IProducedBlockSuggester, NonProcessingProducedBlockSuggester>();
        }
        else
        {
            builder.AddSingleton<IBlockProducerEnvFactory, BlockProducerEnvFactory>()
                .AddScoped<IProducedBlockSuggester, ProducedBlockSuggester>();
        }
    }

    private const string FactoryProducerMetadata = "FactoryProducer";

    private static IBlockProducerRunner CreateBlockProducerRunner(IComponentContext ctx) =>
        ctx.Resolve<IBlockProductionPolicy>().ShouldStartBlockProduction() && HasBlockProducer(ctx)
            ? ResolveBlockProductionFactory<IBlockProducerRunnerFactory>(ctx).InitBlockProducerRunner(ctx.Resolve<IBlockProducer>())
            : new NoBlockProducerRunner();

    // Only the factory-backed default can lack a producer; a plugin override always provides one.
    private static bool HasBlockProducer(IComponentContext ctx) =>
        !ctx.ComponentRegistry.TryGetRegistration(new TypedService(typeof(IBlockProducer)), out IComponentRegistration? registration)
        || !registration.Metadata.ContainsKey(FactoryProducerMetadata)
        || ctx.Resolve<InitializedBlockProducer>().Producer is not null;

    // Autofac rejects null from a delegate registration, and a factory may return no producer (e.g. Ethash).
    private sealed record InitializedBlockProducer(IBlockProducer? Producer) : IDisposable, IAsyncDisposable
    {
        public void Dispose() => Producer.TryDispose();
        public ValueTask DisposeAsync() => Producer.TryDisposeAsync();
    }

    // An engine with no factory registered has no producer (e.g. Taiko).
    private static T ResolveBlockProductionFactory<T>(IComponentContext ctx) where T : class =>
        ctx.ResolveOptional<T>()
        ?? throw new NotSupportedException($"Mining in {ctx.Resolve<ChainSpec>().SealEngineType} mode is not supported");

    private static ITransactionProcessorAdapter CreateExecuteAdapter(ITransactionProcessor transactionProcessor)
        => new ExecuteTransactionProcessorAdapter(transactionProcessor);

    private class StandardBlockValidationModule : Module, IBlockValidationModule
    {
        public bool SupportsTransactionTracePrefix => true;

        protected override void Load(ContainerBuilder builder) => builder
            .AddScoped<IBlockProcessor.IBlockTransactionsExecutor, BlockProcessor.BlockValidationTransactionsExecutor>()
            .AddDecorator<IBlockProcessor.IBlockTransactionsExecutor, BlockProcessor.ParallelBlockValidationTransactionsExecutor>();
    }
}
