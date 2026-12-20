// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Config;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie;

namespace Nethermind.Init.Modules;

public class PrewarmerModule(IBlocksConfig blocksConfig) : Module
{
    protected override void Load(ContainerBuilder builder)
    {
        if (blocksConfig.PreWarming != PreWarmMode.None)
        {
            builder

                // Note: There is a special logic for this in `PruningTrieStateFactory`.
                .AddSingleton<NodeStorageCache>()

                // Parent scope so test modules can override; child scope's PreBlockCaches falls through here.
                .AddSingleton<PreBlockCachesConfig>()

                // Note: Need a small modification to have this work on all branch processor due to the shared
                // NodeStorageCache and the FrozenDictionary and the fact that some processing does not have
                // branch processor, and use block processor instead.
                .AddSingleton<IMainProcessingModule, PrewarmerMainProcessingModule>();
        }
    }

    public class PrewarmerMainProcessingModule(IBlocksConfig blocksConfig, ICodeCache codeCache) : Module, IMainProcessingModule
    {
        protected override void Load(ContainerBuilder builder)
        {
            builder
                // Singleton so that all child env share the same caches. Note: this module is applied per-processing
                // module, so singleton here is like scoped but exclude inner prewarmer lifetime.
                .AddSingleton<PreBlockCaches>()
                .AddSingleton<PrecompileCaches>()
                .AddSingleton<IPrewarmerState, PreBlockCaches>(static caches => new PrewarmerState(caches, isPrewarmer: false))
                .AddScoped<IBlockCachePreWarmer, BlockCachePreWarmer>()
                // System-contract access-list hints the prewarmer warms alongside tx addresses.
                .AddScoped<IHasAccessList>(ctx => ctx.Resolve<IBeaconBlockRootHandler>())
                // Chains may bind their own IBlockhashStore; only hint-capable stores contribute.
                .AddScoped<IHasAccessList>(ctx => ctx.Resolve<IBlockhashStore>() as IHasAccessList ?? NoAccessList.Instance)
                // Taiko binds its own IExecutionRequestsProcessor; only hint-capable processors contribute.
                .AddScoped<IHasAccessList>(ctx => ctx.Resolve<IExecutionRequestsProcessor>() as IHasAccessList ?? NoAccessList.Instance)

                .Add<PrewarmerEnvFactory>()

                .AddDecorator<IWorldStateScopeProvider>((ctx, worldStateScopeProvider) =>
                {
                    if (worldStateScopeProvider is PrewarmerScopeProvider) return worldStateScopeProvider; // Inner world state
                    return new PrewarmerScopeProvider(
                        worldStateScopeProvider,
                        ctx.Resolve<IPrewarmerState>(),
                        ctx.Resolve<ILogManager>(),
                        ctx.ResolveOptional<ICodeCache>(),
                        blocksConfig.PrefetchBlockAccessListCode
                    );
                })
                .AddDecorator<ITransactionProcessorAdapter, PrewarmerTxAdapter>()

                // Envs that must send every lookup to the world state, as witness generation does, register their own.
                .AddSingleton<BlockCodeCache>(_ => new BlockCodeCache(codeCache))
                .Bind<ICodeCache, BlockCodeCache>()
                // On the factory rather than the adapter, as parallel execution builds its adapters from it.
                .AddDecorator<TransactionProcessorAdapterFactory>(static (ctx, inner) =>
                {
                    if (ctx.Resolve<IPrewarmerState>().IsPrewarmer) return inner;
                    BlockCodeCache blockCodeCache = ctx.Resolve<BlockCodeCache>();
                    return transactionProcessor => new BlockCodeCacheTxAdapter(inner(transactionProcessor), blockCodeCache);
                });

            if (blocksConfig.BalFootprintReuse && blocksConfig.ParallelExecution && blocksConfig.PreWarmHandoff
                && blocksConfig.PreWarming == PreWarmMode.BlockAndMempool)
            {
                builder.AddDecorator<ITransactionProcessorFactory>(static (ctx, inner) =>
                {
                    // A plugin factory or subclass can enforce extra validation that replay would skip.
                    if (inner.GetType() != typeof(TransactionProcessorFactory<EthereumGasPolicy>)
                        || ctx.Resolve<IPrewarmerState>().IsPrewarmer
                        || ctx.Resolve<IBlockCachePreWarmer>() is not BlockCachePreWarmer preWarmer) return inner;
                    return new BalFootprintTransactionProcessorFactory(inner, preWarmer);
                });
            }

            if (blocksConfig.PrecompileCacheMaxKilobytes > 0)
            {
                builder.AddDecorator<ICodeInfoRepository>((ctx, originalCodeInfoRepository) =>
                {
                    PrecompileCaches precompileCaches = ctx.Resolve<PrecompileCaches>();
                    IPrecompileProvider precompileProvider = ctx.Resolve<IPrecompileProvider>();
                    IWorldState worldState = ctx.Resolve<IWorldState>();
                    // Note: The use of FrozenDictionary means that this cannot be used for other processing env also due to risk of memory leak.
                    return new PrecompileCachedCodeInfoRepository(worldState, precompileProvider, originalCodeInfoRepository, precompileCaches);
                });
            }

            if (blocksConfig.PreWarming == PreWarmMode.BlockAndMempool)
            {
                // Shares the scoped IBlockCachePreWarmer / PreBlockCaches with the main processor. Eagerly resolved
                // when the prewarmer is activated so it subscribes to head updates as soon as processing is wired up.
                builder
                    .AddScoped<MempoolStatePrewarmer>()
                    .ResolveOnServiceActivation<MempoolStatePrewarmer, IBlockCachePreWarmer>();
            }
        }

        private sealed class NoAccessList : IHasAccessList
        {
            public static readonly NoAccessList Instance = new();

            public AccessList? GetAccessList(Block block, IReleaseSpec spec) => null;
        }
    }
}
