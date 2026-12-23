// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Autofac;
using Autofac.Core;
using Nethermind.Api;
using Nethermind.Api.Extensions;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Data;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Services;
using Nethermind.Config;
using Nethermind.Consensus.AuRa.Config;
using Nethermind.Consensus.AuRa.Contracts;
using Nethermind.Consensus.AuRa.Contracts.DataStore;
using Nethermind.Consensus.AuRa.InitializationSteps;
using Nethermind.Consensus.AuRa.Transactions;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.AuRa.Rewards;
using Nethermind.Consensus.AuRa.Services;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Transactions;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State.Repositories;
using Nethermind.Synchronization;
using Nethermind.Synchronization.FastSync;
using Nethermind.TxPool;
using Nethermind.TxPool.Comparison;

[assembly: InternalsVisibleTo("Nethermind.Merge.AuRa")]

namespace Nethermind.Consensus.AuRa
{
    /// <summary>
    /// Consensus plugin for AuRa setup.
    /// </summary>
    public class AuRaPlugin(ChainSpec chainSpec) : IConsensusPlugin
    {
        public string Name => SealEngineType;

        public string Description => $"{SealEngineType} Consensus Engine";

        public string Author => "Nethermind";

        public string SealEngineType => Core.SealEngineType.AuRa;

        public bool Enabled => chainSpec.SealEngineType == SealEngineType;


        public IModule Module => new AuRaModule(chainSpec);

        public Type ApiType => typeof(AuRaNethermindApi);
    }

    public class AuRaModule(ChainSpec chainSpec) : Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            base.Load(builder);
            AuRaChainSpecEngineParameters specParam = chainSpec.EngineChainSpecParametersProvider
                .GetChainSpecParameters<AuRaChainSpecEngineParameters>();

            builder
                .AddModule(new AuRaHeaderModule())
                .Intercept<ChainSpec>(AuRaChainSpecLoader.ProcessChainSpec)
                .AddSingleton<NethermindApi, AuRaNethermindApi>()
                .AddSingleton<AuRaChainSpecEngineParameters>(specParam)
                .AddDecorator<IBetterPeerStrategy, AuRaBetterPeerStrategy>()
                .AddSingleton<AuRaTxPoolTxSourceFactory>()
                .AddSingleton<AuRaBlockProducerEnvFactory>()
                .AddSingleton<AuRaBlockProducerFactory>()
                .Bind<IBlockProducerFactory, AuRaBlockProducerFactory>()
                .Bind<IBlockProducerRunnerFactory, AuRaBlockProducerFactory>()
                .AddSingleton<AuraStatefulComponents>()
                .AddSingleton<TxAuRaFilterBuilders>()
                .AddSingleton<ITxPool>(CreateTxPool)
                .AddSingleton<PermissionBasedTxFilter.Cache>()
                .AddSingleton<IValidatorStore, ValidatorStore>()
                .AddSingleton<AuRaContractGasLimitOverride.Cache, AuRaContractGasLimitOverride.Cache>()
                .AddSingleton<ReportingContractBasedValidator.Cache>()
                .AddSingleton<IReportingValidator, IMainProcessingContext, AuraStatefulComponents>(
                    static (_, statefulComponents) => statefulComponents.MainProcessingReportingValidator)
                .AddSource(new FallbackToFieldFromApi<AuRaNethermindApi>())

                // Steps override
                .AddStep(typeof(InitializeBlockchainAuRa))

                // Block processing components
                .AddSingleton<IBlockValidationModule, AuraValidationModule>()
                .AddSingleton<IMainProcessingModule, AuraMainProcessingModule>()
                .AddScoped<IAuRaValidator, ReplayAuRaValidator>() // Note: for main block processor this is not the case
                .AddScoped<IBlockProcessor, AuRaBlockProcessor>()
                .AddSingleton<IAuRaBlockFinalizationManager, IBlockTree, IChainLevelInfoRepository, IValidatorStore, ILogManager, AuRaChainSpecEngineParameters>(
                    (blockTree, chainLevelInfoRepository, validatorStore, logManager, param) =>
                        new AuRaBlockFinalizationManager(blockTree, chainLevelInfoRepository, validatorStore, logManager, param.TwoThirdsMajorityTransition))

                .AddScoped<ITransactionProcessor, AuRaEthereumTransactionProcessor>()
                .AddSingleton<ITransactionProcessorFactory, AuRaTransactionProcessorFactory>()

                .AddScoped<IRewardCalculator, AuRaRewardCalculator>()
                .AddSingleton<IValidSealerStrategy, ValidSealerStrategy>()
                .AddSingleton<IAuRaStepCalculator, AuRaChainSpecEngineParameters, ITimestamper, ILogManager>((param, timestamper, logManager)
                    => new AuRaStepCalculator(param.StepDuration, timestamper, logManager))
                .AddSingleton<AuRaSealValidator>()
                .Bind<ISealValidator, AuRaSealValidator>()
                .Bind<IBlockAdmissionDelay, AuRaSealValidator>()
                .AddSingleton<ISealer, AuRaSealer>()
                .AddSingleton<AuRaGasLimitOverrideFactory>()
                .AddScoped<IGenesisPostProcessor, AuraGenesisPostProcessor>()

                // Rpcs
                .AddSingleton<IHealthHintService, AuraHealthHintService>()

                ;

            if (AuRaStateSyncPivot.IsNeededFor(specParam.ValidatorsJson))
            {
                builder.AddDecorator<IStateSyncPivot>((ctx, inner) => new AuRaStateSyncPivot(
                    inner, ctx.Resolve<IBlockTree>(), ctx.Resolve<ISpecProvider>(), ctx.Resolve<ILogManager>(), ctx.Resolve<IProcessExitSource>()));
            }

            if (specParam.BlockGasLimitContractTransitions?.Any() == true)
            {
                builder.AddSingleton<IHeaderValidator, AuRaHeaderValidator>();
            }

            IDictionary<ulong, IDictionary<Address, byte[]>> rewriteBytecode = specParam.RewriteBytecode ?? new Dictionary<ulong, IDictionary<Address, byte[]>>();
            (ulong, Address, byte[])[] rewriteBytecodeTimestamp = [.. specParam.RewriteBytecodeTimestampParsed];
            if (rewriteBytecode.Count > 0 || rewriteBytecodeTimestamp.Length > 0)
            {
                builder.AddSingleton(new ContractRewriter(rewriteBytecode, rewriteBytecodeTimestamp));
            }

            if (Rlp.GetDecoder<ValidatorInfo>() is null) Rlp.RegisterDecoder(typeof(ValidatorInfo), new ValidatorInfoDecoder());
        }

        private static ITxPool CreateTxPool(IComponentContext ctx)
        {
            TxAuRaFilterBuilders txAuRaFilterBuilders = ctx.Resolve<TxAuRaFilterBuilders>();
            IBlockTree blockTree = ctx.Resolve<IBlockTree>();
            ISpecProvider specProvider = ctx.Resolve<ISpecProvider>();
            ILogManager logManager = ctx.Resolve<ILogManager>();

            // This has to be different object than the _processingReadOnlyTransactionProcessorSource as this is in separate thread
            TxPriorityContract? txPriorityContract = txAuRaFilterBuilders.CreateTxPrioritySources();
            TxPriorityContract.LocalDataSource? localDataSource = ctx.Resolve<AuraStatefulComponents>().TxPriorityContractLocalDataSource;

            ReportTxPriorityRules(logManager, txPriorityContract, localDataSource);

            DictionaryContractDataStore<TxPriorityContract.Destination>? minGasPricesContractDataStore
                = txAuRaFilterBuilders.CreateMinGasPricesDataStore(txPriorityContract, localDataSource);

            ITxFilter txPoolFilter = txAuRaFilterBuilders.CreateAuRaTxFilterForProducer(minGasPricesContractDataStore);

            return new TxPool.TxPool(
                ctx.Resolve<IEthereumEcdsa>(),
                ctx.Resolve<IBlobTxStorage>(),
                ctx.Resolve<IChainHeadInfoProvider>(),
                ctx.Resolve<ITxPoolConfig>(),
                ctx.Resolve<ITxValidator>(),
                ctx.ResolveKeyed<ITxValidator>(ITxValidator.SpecChangeTxValidatorKey),
                logManager,
                CreateTxPoolTxComparer(ctx, txPriorityContract, localDataSource),
                ctx.Resolve<FrameTxWidthLedger>(),
                ctx.Resolve<ITxGossipPolicy>(),
                [new TxFilterAdapter(blockTree, txPoolFilter, logManager, specProvider)],
                txPriorityContract is not null || localDataSource is not null,
                frameTxPrefixSimulator: ctx.ResolveOptional<IFrameTxPrefixSimulator>(),
                stateHeaderProvider: ctx.Resolve<IStateHeaderProvider>());
        }

        private static IComparer<MempoolTransaction> CreateTxPoolTxComparer(IComponentContext ctx, TxPriorityContract? txPriorityContract, TxPriorityContract.LocalDataSource? localDataSource)
        {
            if (txPriorityContract is not null || localDataSource is not null)
            {
                IBlockTree blockTree = ctx.Resolve<IBlockTree>();
                IReceiptFinder receiptFinder = ctx.Resolve<IReceiptFinder>();
                ILogManager logManager = ctx.Resolve<ILogManager>();
                IDisposableStack disposeStack = ctx.Resolve<IDisposableStack>();

                ContractDataStore<Address> whitelistContractDataStore = new ContractDataStoreWithLocalData<Address>(
                    new HashSetContractDataStoreCollection<Address>(),
                    txPriorityContract?.SendersWhitelist,
                    blockTree,
                    receiptFinder,
                    logManager,
                    localDataSource?.GetWhitelistLocalDataSource() ?? new EmptyLocalDataSource<IEnumerable<Address>>());

                DictionaryContractDataStore<TxPriorityContract.Destination> prioritiesContractDataStore =
                    new(
                        new TxPriorityContract.DestinationSortedListContractDataStoreCollection(),
                        txPriorityContract?.Priorities,
                        blockTree,
                        receiptFinder,
                        logManager,
                        localDataSource?.GetPrioritiesLocalDataSource());

                disposeStack.Push(whitelistContractDataStore);
                disposeStack.Push(prioritiesContractDataStore);
                IComparer<Transaction> txByPriorityComparer = new CompareTxByPriorityOnHead(whitelistContractDataStore, prioritiesContractDataStore, blockTree);
                IComparer<MempoolTransaction> sameSenderNonceComparer = new CompareTxSameSenderNonce(new GasPriceTxComparer(blockTree, ctx.Resolve<ISpecProvider>()), txByPriorityComparer.ForMempool());

                return sameSenderNonceComparer
                    .ThenBy(CompareTxByTimestamp.Instance)
                    .ThenBy(CompareTxByPoolIndex.Instance)
                    .ThenBy(CompareTxByGasLimit.Instance.ForMempool());
            }

            return ctx.Resolve<ITransactionComparerProvider>().GetDefaultComparer();
        }

        private static void ReportTxPriorityRules(ILogManager logManager, TxPriorityContract? txPriorityContract, TxPriorityContract.LocalDataSource? localDataSource)
        {
            ILogger logger = logManager.GetClassLogger<AuRaModule>();

            if (localDataSource?.FilePath is not null)
            {
                if (logger.IsInfo) logger.Info($"Using TxPriority rules from local file: {localDataSource.FilePath}.");
            }

            if (txPriorityContract is not null)
            {
                if (logger.IsInfo) logger.Info($"Using TxPriority rules from contract at address: {txPriorityContract.ContractAddress}.");
            }
        }

        /// <summary>
        /// Some validation component that is active in RPC and validation but not in block producer.
        /// </summary>
        /// <param name="specProvider"></param>
        /// <param name="txAuRaFilterBuilders"></param>
        /// <param name="gasLimitOverrideFactory"></param>
        private class AuraValidationModule(
            TxAuRaFilterBuilders txAuRaFilterBuilders,
            AuRaGasLimitOverrideFactory gasLimitOverrideFactory
        ) : Module, IBlockValidationModule
        {
            protected override void Load(ContainerBuilder builder)
            {
                ITxFilter txFilter = txAuRaFilterBuilders.CreateAuRaTxFilter(new ServiceTxFilter());

                AuRaContractGasLimitOverride? gasLimitOverride = gasLimitOverrideFactory.GetGasLimitCalculator();

                builder.AddSingleton(txFilter);
                if (gasLimitOverride is not null) builder.AddSingleton(gasLimitOverride);
            }
        }
    }
}
