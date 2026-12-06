// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.State;

namespace Nethermind.Consensus.Producers
{
    public class BlockProducerEnvFactory(
        ILifetimeScope rootLifetime,
        IWorldStateManager worldStateManager,
        IBlockProducerTxSourceFactory txSourceFactory
    ) : GlobalWorldStateBlockProducerEnvFactory(rootLifetime, worldStateManager, txSourceFactory)
    {
        private readonly IBlocksConfig _blocksConfig = rootLifetime.Resolve<IBlocksConfig>();

        private readonly Lazy<BlockCachePreWarmer?> _mainWarmer = GetMainWarmer(rootLifetime);

        private static Lazy<BlockCachePreWarmer?> GetMainWarmer(ILifetimeScope root) => new(() =>
            root.ResolveOptional<IMainProcessingContext>()?.LifetimeScope.ResolveOptional<IBlockCachePreWarmer>() as BlockCachePreWarmer);

        protected override ContainerBuilder ConfigureBuilder(ContainerBuilder builder)
        {
            if (_blocksConfig.PreWarming == PreWarmMode.BlockAndMempool && _blocksConfig.PrecompileCacheMaxKilobytes > 0)
            {
                builder.AddDecorator<ICodeInfoRepository>(static (ctx, repo) =>
                {
                    if (repo.GetType() != typeof(CacheCodeInfoRepository) ||
                        ctx.ResolveOptional<IMainProcessingContext>()?.LifetimeScope is not { } main ||
                        main.ResolveOptional<PrecompileCaches>() is not { } caches)
                        return repo;

                    CacheCodeInfoRepository standard = (CacheCodeInfoRepository)repo;
                    IPrecompileProvider provider = standard.PrecompileProvider;
                    return provider.GetType() == typeof(EthereumPrecompileProvider) && ReferenceEquals(provider, main.Resolve<IPrecompileProvider>())
                        ? new PrecompileCachedCodeInfoRepository(ctx.Resolve<IWorldState>(), standard.Precompiles, repo, caches, survivingOnly: true)
                        : repo;
                });
            }

            return base.ConfigureBuilder(builder)
                .AddScoped<IReceiptStorage>(NullReceiptStorage.Instance)
                .AddScoped<IBlockchainProcessor, OneTimeChainProcessor>();
        }

        private PreBlockCaches? GetWarmedAccounts(Hash256? parentHash) =>
            _mainWarmer.Value?.GetWarmedProducerAccounts(parentHash);

        protected override IWorldStateScopeProvider CreateWorldState() =>
            _blocksConfig.BuildPayloadsIncrementally
                ? new PayloadFinalizationScopeProvider(WorldStateManager.CreateResettableWorldState,
                    _blocksConfig.PreWarming == PreWarmMode.BlockAndMempool ? GetWarmedAccounts : null,
                    prefetchEnabled: _blocksConfig.PreWarming != PreWarmMode.None)
                : WorldStateManager.CreateResettableWorldState();
    }
}
