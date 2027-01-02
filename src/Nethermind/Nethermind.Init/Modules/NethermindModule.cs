// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;
using Autofac;
using Nethermind.Api;
using Nethermind.Api.Monitoring;
using Nethermind.Api.Steps;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Spec;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Memory;
using Nethermind.Core.ServiceStopper;
using Nethermind.Core.Specs;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Era1;
using Nethermind.EraE.Config;
using Nethermind.History;
using Nethermind.Init.Steps;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.Trie.PruningTrieStore.Modules;
using Nethermind.TxPool;
using Nethermind.Wallet;
using Testably.Abstractions;

namespace Nethermind.Init.Modules;

/// <summary>
/// Full currently on production nethermind module, excluding plugins, and fallback to INethermindApi.
/// Not able to initialize all component without INethermindApi integration and running IStep correctly.
/// For testing without having to run ISteps, see <see cref="PseudoNethermindModule"/>.
/// </summary>
/// <param name="configProvider"></param>
public class NethermindModule(ChainSpec chainSpec, IConfigProvider configProvider, ILogManager logManager) : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        FlatArchiveMode.Apply(
            configProvider.GetConfig<IFlatDbConfig>(),
            configProvider.GetConfig<IPruningConfig>(),
            configProvider.GetConfig<ISyncConfig>(),
            configProvider,
            logManager.GetClassLogger(typeof(FlatArchiveMode)));

        builder
            .AddServiceStopper()
            .AddSingleton<IGCStrategy>(NoGCStrategy.Instance)
            .AddSingleton<GCKeeper>()
            .AddSingleton<GcPacer, IInitConfig, ILogManager>((initConfig, logManager) => new GcPacer(
                initConfig.GcPaceGen0IntervalMs,
                initConfig.GcPaceGen1IntervalMs,
                initConfig.GcPaceGen2IntervalMs,
                initConfig.GcPaceWarmupSeconds,
                logManager))
            .AddModule(new AppInputModule(chainSpec, configProvider, logManager))
            .AddModule(new NetworkModule(configProvider))
            .AddModule(new DiscoveryModule(configProvider.GetConfig<IInitConfig>(), configProvider.GetConfig<INetworkConfig>()))
            .AddModule(new DbModule(
                configProvider.GetConfig<IInitConfig>(),
                configProvider.GetConfig<IReceiptConfig>(),
                configProvider.GetConfig<ISyncConfig>()
            ))
            .AddModule(new DbMonitoringModule())
            .AddModule(new WorldStateModule(configProvider.GetConfig<IInitConfig>()))
            .AddModule(new PruningTrieStoreModule(configProvider.GetConfig<IInitConfig>()))
            .AddModule(new FlatWorldStateModule(configProvider.GetConfig<IFlatDbConfig>()))
            .AddModule(new WorldStateDbDeciderModule())
            .AddModule(new PrewarmerModule(configProvider.GetConfig<IBlocksConfig>()))
            .AddModule(new BuiltInStepsModule())
            .AddModule(new DatabaseMigrationsModule())
            .AddModule(new RpcModules(configProvider.GetConfig<IJsonRpcConfig>()))
            .AddModule(new Era1.EraModule())
            .AddModule(new EraE.EraEModule())
            .AddSource(new ConfigRegistrationSource())
            .AddModule(new BlockProcessingModule(configProvider.GetConfig<IInitConfig>(), configProvider.GetConfig<IBlocksConfig>()))
            .AddModule(new BlockTreeModule(configProvider.GetConfig<IReceiptConfig>(), configProvider.GetConfig<ILogIndexConfig>(), configProvider.GetConfig<IHistoryConfig>(), configProvider.GetConfig<IInitConfig>()))
            .AddModule(new KeyStoreModule())
            .AddSingleton<IMonitoringService, NoopMonitoringService>()
            .AddSingleton<ISpecProvider, ChainSpecBasedSpecProvider>()

            // Sequences deferred block-data flushing before state persistence (see IStatePersistenceBarrier).
            // The state refers to contract code only by its hash, so the code must be durable before it, in every layout.
            .AddSingleton<IStatePersistenceBarrier>(ctx =>
            {
                StatePersistenceBarrier barrier = new(ctx.Resolve<ILogManager>());
                IDb codeDb = ctx.ResolveKeyed<IDb>(DbNames.Code);
                barrier.RegisterFlush(codeDb.SyncWal);
                return barrier;
            })

            .AddKeyedSingleton<IProtectedPrivateKey>(IProtectedPrivateKey.NodeKey, (ctx) => ctx.Resolve<INodeKeyManager>().LoadNodeKey())
            .AddSingleton<IEciesCipher, EciesCipher>()
            .AddSingleton<ICryptoRandom, CryptoRandom>()

            .AddSingleton<IEthereumEcdsa, ISpecProvider>((specProvider) => new EthereumEcdsa(specProvider.ChainId))
            .Bind<IEcdsa, IEthereumEcdsa>()

            .AddSingleton<IChainHeadSpecProvider, ChainHeadSpecProvider>()
            .AddSingleton<IBlockBuildingTracker, BlockBuildingTracker>()
            .AddSingleton<BlockProcessingTracker>()
            .AddSingleton<IChainHeadInfoProvider, IChainHeadSpecProvider, IBlockTree, IStateReader, IBlockBuildingTracker, BlockProcessingTracker>(
                (specProvider, blockTree, stateReader, blockBuildingTracker, blockProcessingTracker) => new ChainHeadInfoProvider(specProvider, blockTree, stateReader, blockProcessingTracker, blockBuildingTracker))
            .Add<IDisposableStack, AutofacDisposableStack>() // Not a singleton so that dispose is registered to correct lifetime

            .AddSingleton<IHardwareInfo, HardwareInfo>()

            .AddSingleton<ITimestamper>(_ => Timestamper.Default)
            .AddSingleton<ITimerFactory>(_ => TimerFactory.Default)
            .AddSingleton<IFileSystem>(_ => new RealFileSystem())
            .AddKeyedSingleton<IDriveInfo[]>(nameof(IInitConfig.BaseDbPath), (ctx) =>
            {
                IFileSystem fileSystem = ctx.Resolve<IFileSystem>();
                IInitConfig initConfig = ctx.Resolve<IInitConfig>();
                return fileSystem.GetDriveInfos(initConfig.BaseDbPath);
            })
            ;

        if (!configProvider.GetConfig<ITxPoolConfig>().BlobsSupport.IsPersistentStorage())
        {
            builder.AddSingleton<IBlobTxStorage>(NullBlobTxStorage.Instance);
        }

        // An era step holds the network back until ReviewBlockTree has processed the blocks left at the last
        // shutdown, so it is registered only when it has a job to do. Keep the conditions in sync with EraCliRunner.Run.
        IEraConfig eraConfig = configProvider.GetConfig<IEraConfig>();
        if (!string.IsNullOrEmpty(eraConfig.ImportDirectory) || !string.IsNullOrEmpty(eraConfig.ExportDirectory))
        {
            builder.AddStep(typeof(EraStep));
        }

        IEraEConfig eraEConfig = configProvider.GetConfig<IEraEConfig>();
        if (!string.IsNullOrEmpty(eraEConfig.ImportDirectory) || !string.IsNullOrEmpty(eraEConfig.ExportDirectory))
        {
            builder.AddStep(typeof(EraEStep));
        }

        if (configProvider.GetConfig<IReceiptConfig>().DeriveFromState)
        {
            ValidateReceiptDerivationConfig(configProvider);
            builder.AddModule(new ReceiptRegenerationModule());
        }
    }

    /// <summary>
    /// Refuses configurations under which receipt derivation would silently lose data.
    /// </summary>
    /// <remarks>
    /// Refused rather than warned: the first derived block stops writing bodies that cannot be reconstructed
    /// afterwards, so a node started on the wrong combination loses receipts permanently.
    /// </remarks>
    internal static void ValidateReceiptDerivationConfig(IConfigProvider configProvider)
    {
        if (!configProvider.GetConfig<IReceiptConfig>().StoreReceipts)
        {
            throw new InvalidConfigurationException(
                $"{nameof(IReceiptConfig.DeriveFromState)} requires Receipt.{nameof(IReceiptConfig.StoreReceipts)}: without the receipt database neither pre-Byzantium bodies nor the transaction index are written, so transaction-addressed queries cannot locate their block.", -1);
        }

        if (!configProvider.GetConfig<IFlatDbConfig>().HistoryEnabled)
        {
            throw new InvalidConfigurationException(
                $"{nameof(IReceiptConfig.DeriveFromState)} requires FlatDb.{nameof(IFlatDbConfig.HistoryEnabled)}: receipt bodies are not written and can only be reproduced by re-executing over state history.", -1);
        }

        if (configProvider.GetConfig<ILogIndexConfig>().Enabled)
        {
            throw new InvalidConfigurationException(
                $"{nameof(IReceiptConfig.DeriveFromState)} cannot be combined with LogIndex.{nameof(ILogIndexConfig.Enabled)}: the index builder reads stored receipt bodies and would stall at the first derived block.", -1);
        }
    }

    // Just a wrapper to make it clear, these three are expected to be available at the time of configurations.
    private class AppInputModule(ChainSpec chainSpec, IConfigProvider configProvider, ILogManager logManager) : Module
    {
        protected override void Load(ContainerBuilder builder)
        {
            base.Load(builder);

            builder
                .AddSingleton(configProvider)
                .AddSingleton(chainSpec)
                .AddSingleton(logManager)
                .AddSingleton<ISpecProvider, ChainSpecBasedSpecProvider>()
                ;
        }
    }
}
