// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Services;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.JsonRpc.Client;
using Nethermind.JsonRpc.Modules;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Serialization.Rlp;
using Autofac;
using Autofac.Core;
using Nethermind.Init.Modules;
using Nethermind.Core.Container;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Serialization.Json;
using Nethermind.Taiko.BlockTransactionExecutors;
using Nethermind.Taiko.Config;
using Nethermind.Taiko.Rpc;
using Nethermind.Taiko.Tdx;
using Nethermind.Taiko.Precompiles;
using Nethermind.Taiko.TaikoSpec;
using Nethermind.Taiko.ZkGas;
using Nethermind.TxPool;

namespace Nethermind.Taiko;

public class TaikoPlugin(ChainSpec chainSpec) : IConsensusPlugin
{
    public const string Taiko = "Taiko";
    public string Author => "Nethermind";
    public string Name => Taiko;
    public string Description => "Taiko support for Nethermind";

    public bool Enabled => chainSpec.SealEngineType == SealEngineType;

    public string SealEngineType => Core.SealEngineType.Taiko;

    public IModule Module => new TaikoModule();
}

public class TaikoModule : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        base.Load(builder);

        builder
            .AddModule(new BaseMergePluginModule())
            .AddModule(new TaikoSynchronizerModule())

            .AddSingleton<IPrecompileProvider, TaikoPrecompileProvider>()
            .AddScoped<IVirtualMachine, TaikoEthereumVirtualMachine>()
            .Bind<IVirtualMachine<EthereumGasPolicy>, IVirtualMachine>()
            .AddSingleton<ISpecProvider, TaikoChainSpecBasedSpecProvider>()
            .Map<TaikoChainSpecEngineParameters, ChainSpec>(chainSpec =>
                chainSpec.EngineChainSpecParametersProvider.GetChainSpecParameters<TaikoChainSpecEngineParameters>())

            // Steps override
            .AddStep(typeof(InitializeBlockchainTaiko))
            .AddStep(typeof(InitializeTaikoPlugin))

            // L1 origin store
            .AddSingleton<L1OriginDecoder>()
            .AddSingleton<RlpDecoder<L1Origin>>(ctx => ctx.Resolve<L1OriginDecoder>())
            .AddDatabase(L1OriginStore.L1OriginDbName, L1OriginStore.L1OriginDbName, L1OriginStore.L1OriginDbName.ToLower())
            .AddSingleton<IL1OriginStore, L1OriginStore>()

            // Taiko does not use blobs on L2, so blob transactions must be rejected at the mempool boundary.
            .Intercept<ITxPoolConfig>(txPoolConfig => txPoolConfig.BlobsSupport = BlobsSupportMode.Disabled)

            // Taiko's ZkGasBlockTracer traces instructions on every block, so keep detailed tracing tables warm at startup.
            .AddDecorator<IInitConfig>((_, initConfig) =>
            {
                initConfig.EvmWarmupTracedHandlers = true;
                return initConfig;
            })

            // Sync modification
            .AddSingleton<IPoSSwitcher>(AlwaysPoS.Instance)
            .AddSingleton<IGossipPolicy>(ShouldNotGossip.Instance)
            .AddSingleton<StartingSyncPivotUpdater, UnsafeStartingSyncPivotUpdater>()

            // Validators
            .AddSingleton<IBlockValidator, TaikoBlockValidator>()
            .AddSingleton<IHeaderValidator, TaikoHeaderValidator>()
            .AddSingleton<IUnclesValidator>(Always.Valid)
            // TaikoHeaderValidator does not bound the gas limit against the parent's.
            .AddSingleton(PayloadTransactionCountGuard.Disabled)

            // Block processing
            .AddSingleton<IBlockValidationModule, TaikoBlockValidationModule>()
            .AddSingleton<IMainProcessingModule, TaikoMainBlockProcessingModule>()
            .AddScoped<ITransactionProcessor, TaikoTransactionProcessor>()
            .AddScoped<ZkGasMeterHolder>()
            .AddScoped<IBlockProcessor, TaikoBlockProcessor>()
            .AddScoped<IExecutionRequestsProcessor, TaikoExecutionRequestsProcessor>()
            .AddScoped<IBlockProducerEnvFactory, TaikoBlockProductionEnvFactory>()
            .AddSingleton<IBlockProductionPolicy>(NeverStartBlockProductionPolicy.Instance)

            .AddSingleton<IRlpDecoder<Transaction>>((_) => TxDecoder.Instance)
            .AddSingleton<IPayloadPreparationService, IBlockProducerEnvFactory, L1OriginStore, ISpecProvider, IRlpDecoder<Transaction>, ILogManager>(CreatePayloadPreparationService)
            .AddSingleton<IHealthHintService, IBlocksConfig>(blocksConfig =>
                new ManualHealthHintService(blocksConfig.SecondsPerSlot * 6, HealthHintConstants.InfinityHint))

            // Conditionally register SurgeGasPriceOracle if UseSurgeGasPriceOracle is enabled
            .AddDecorator<IGasPriceOracle>((ctx, defaultGasPriceOracle) =>
            {
                ISpecProvider specProvider = ctx.Resolve<ISpecProvider>();
                TaikoReleaseSpec taikoSpec = (TaikoReleaseSpec)specProvider.GenesisSpec;

                if (!taikoSpec.UseSurgeGasPriceOracle)
                    return defaultGasPriceOracle;

                ISurgeConfig surgeConfig = ctx.Resolve<ISurgeConfig>();

                if (string.IsNullOrEmpty(surgeConfig.L1EthApiEndpoint))
                {
                    throw new ArgumentException("L1EthApiEndpoint must be provided in the Surge configuration to compute the gas price");
                }

                if (string.IsNullOrEmpty(surgeConfig.TaikoInboxAddress))
                {
                    throw new ArgumentException("TaikoInboxAddress must be provided in the Surge configuration to compute the gas price");
                }

                BasicJsonRpcClient l1RpcClient = new(
                    new Uri(surgeConfig.L1EthApiEndpoint),
                    ctx.Resolve<IJsonSerializer>(),
                    ctx.Resolve<ILogManager>());

                return new SurgeGasPriceOracle(
                    ctx.Resolve<IBlockFinder>(),
                    ctx.Resolve<ILogManager>(),
                    specProvider,
                    ctx.Resolve<IBlocksConfig>().MinGasPrice,
                    l1RpcClient,
                    surgeConfig);
            })

            // Override GetPayloadV2 to skip fork validation and carry headerDifficulty via blockValue
            .AddSingleton<IAsyncHandler<byte[], GetPayloadV2Result?>, TaikoGetPayloadV2Handler>()

            // Rpc
            .RegisterSingletonJsonRpcModule<ITaikoExtendedEthRpcModule, TaikoExtendedEthModule>()
            .RegisterSingletonJsonRpcModule<ITaikoEngineRpcModule, TaikoEngineRpcModule>()
                // One engine module instance, so SSZ-REST and witness requests share the JSON-RPC request lock.
                .Bind<IEngineRpcModule, ITaikoEngineRpcModule>()
                .AddSingleton<IForkchoiceUpdatedHandler, TaikoForkchoiceUpdatedHandler>()

            // TDX attestation (enabled with Surge.TdxEnabled) 
            .AddModule(new TdxModule())

            // Need to set the rlp globally
            .OnBuild(ctx =>
            {
                Rlp.RegisterDecoder(typeof(L1Origin), ctx.Resolve<RlpDecoder<L1Origin>>());
            })
            ;
    }

    private static IPayloadPreparationService CreatePayloadPreparationService(
        IBlockProducerEnvFactory blockProducerEnvFactory,
        L1OriginStore l1OriginStore,
        ISpecProvider specProvider,
        IRlpDecoder<Transaction> txDecoder,
        ILogManager logManager)
    {
        IBlockProducerEnv blockProducerEnv = blockProducerEnvFactory.CreatePersistent();

        TaikoPayloadPreparationService payloadPreparationService = new(
            blockProducerEnv.ChainProcessor,
            blockProducerEnv.ReadOnlyStateProvider,
            l1OriginStore,
            specProvider,
            logManager,
            txDecoder);

        return payloadPreparationService;
    }

    private class TaikoBlockValidationModule : Module, IBlockValidationModule
    {
        protected override void Load(ContainerBuilder builder) => builder.AddScoped<IBlockProcessor.IBlockTransactionsExecutor, TaikoBlockValidationTransactionExecutor>();
    }

    private class TaikoMainBlockProcessingModule : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder) => builder
            .AddScoped<IBlockProcessor.IBlockTransactionsExecutor, BlockInvalidTxExecutor>()
            // Register GenesisBuilder by its concrete type so TaikoGenesisBuilder can inject
            // it directly without resolving through IGenesisBuilder (which would cause a cycle).
            .AddScoped<GenesisBuilder>()
            .AddScoped<IGenesisBuilder>(static ctx =>
                new TaikoGenesisBuilder(ctx.Resolve<GenesisBuilder>(), ctx.Resolve<ISpecProvider>()));
    }

}
