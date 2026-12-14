// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.ForkChoice;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.TotalDifficulty;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.OverridableEnv;
using Nethermind.State.Repositories;

namespace Nethermind.Facade.Simulate;

public class SimulateReadOnlyBlocksProcessingEnvFactory(
    IOverridableEnvFactory overridableEnvFactory,
    ILifetimeScope rootLifetimeScope,
    IReadOnlyBlockTree baseBlockTree,
    IBlockStore baseBlockStore,
    IHeaderStore baseHeaderStore,
    IDbProvider dbProvider,
    ISpecProvider specProvider,
    IReadOnlyList<IBlockValidationModule> validationModules,
    ILogManager? logManager = null) : ISimulateReadOnlyBlocksProcessingEnvFactory
{
    // Read once: the root scope's registrations do not change after it is built.
    private IReadOnlyQueryModule[]? _readOnlyQueryModules;

    public ISimulateReadOnlyBlocksProcessingEnv Create()
    {
        IReadOnlyQueryModule[] readOnlyQueryModules = _readOnlyQueryModules ??= rootLifetimeScope.Resolve<IReadOnlyQueryModule[]>();
        IReadOnlyDbProvider editableDbProvider = new ReadOnlyDbProvider(dbProvider, true);
        IOverridableEnv overridableEnv = overridableEnvFactory.Create();

        // Over the node's own store, as bodies are: it reads headers still queued for a deferred write.
        SimulateDictionaryHeaderStore tmpHeaderStore = new(baseHeaderStore);
        SimulateDictionaryBlockStore tmpBlockStore = new(baseBlockStore);
        ChainLevelInfoRepository tmpChainLevelInfoRepository = new(editableDbProvider.BlockInfosDb);

        IBlockAccessListStore mainBalStore = new BlockAccessListStore(editableDbProvider.BlockAccessListDb);

        BlockInfoSkipList tmpBlockInfoSkipList = new(editableDbProvider.GetDb<IDb>(DbNames.BlockInfoSkipList), tmpHeaderStore,
            tmpChainLevelInfoRepository, rootLifetimeScope.Resolve<ITotalDifficultyStrategy>(), specProvider);

        BlockTree tempBlockTree = CreateTempBlockTree(specProvider, logManager, editableDbProvider,
            tmpHeaderStore, tmpBlockStore, tmpChainLevelInfoRepository, mainBalStore, tmpBlockInfoSkipList);
        BlockTreeOverlay overrideBlockTree = new(baseBlockTree, tempBlockTree);

        ILifetimeScope envLifetimeScope = rootLifetimeScope.BeginLifetimeScope((builder) => builder
            .AddModule(overridableEnv) // worldstate related override here
            .AddSingleton<IReadOnlyDbProvider>(editableDbProvider)
            .AddSingleton<IBlockTree>(overrideBlockTree)
            .AddSingleton<IBlockInfoSkipList>(tmpBlockInfoSkipList)
            .AddSingleton<BlockTreeOverlay>(overrideBlockTree)
            .AddSingleton<IHeaderStore>(tmpHeaderStore)
            .AddSingleton(tmpHeaderStore)
            .AddSingleton(tmpBlockStore)
            .AddSingleton(tmpChainLevelInfoRepository)
            .AddSingleton<IHeaderFinder>(c => c.Resolve<IHeaderStore>())
            .AddSingleton<IBlockhashCache, BlockhashCache>()
            .AddModule(validationModules)
            .AddSingleton<IUnresolvedBlockhashPolicy, NullUnresolvedBlockhashPolicy>()
            .AddDecorator<IBlockhashProvider, SimulateBlockhashProvider>()
            .AddDecorator<IBlockValidator, SimulateBlockValidatorProxy>()
            .AddDecorator<ITransactionProcessor.IBlobBaseFeeCalculator, BlobBaseFeeOverrideCalculatorDecorator>()
            .AddDecorator<IBlockProcessor.IBlockTransactionsExecutor, SimulateBlockValidationTransactionsExecutor>()
            .Intercept<ITransactionProcessor>(SkipSenderChecksTransactionProcessorFactory.Apply)
            .AddDecorator<ITransactionProcessorFactory>(static (_, inner) => new SkipSenderChecksTransactionProcessorFactory(inner))
            .AddDecorator<CodeInfoRepositoryFactory>(static (ctx, inner) =>
            {
                CodeOverrideStore overrides = ctx.Resolve<CodeOverrideStore>();
                return worldState => new MovedPrecompileCodeInfoRepository(inner(worldState), worldState, overrides);
            })
            .AddScoped<TransactionProcessorAdapterFactory, SimulateRequestState, IWorldState>(static (state, worldState) =>
                txProcessor => new SimulateTransactionProcessorAdapter(txProcessor, state, worldState))
            .AddSingleton<IReceiptStorage>(NullReceiptStorage.Instance)
            .AddScoped<SimulateRequestState>()
            .BindScoped<IBlobBaseFeeOverrideProvider, SimulateRequestState>()
            .AddScoped<SimulateReadOnlyBlocksProcessingEnv>()
            // Last, so nothing above overrides what a module registers; the simulate decorators above still wrap it.
            .AddReadOnlyQueryModules(readOnlyQueryModules, ReadOnlyQueryKind.Simulate));

        envLifetimeScope.Disposer.AddInstanceForDisposal(editableDbProvider);

        SimulateReadOnlyBlocksProcessingEnv env = envLifetimeScope.Resolve<SimulateReadOnlyBlocksProcessingEnv>();
        return new DisposableSimulateReadOnlyBlocksProcessingEnv(env, envLifetimeScope);
    }

    private sealed class DisposableSimulateReadOnlyBlocksProcessingEnv(
        SimulateReadOnlyBlocksProcessingEnv inner,
        ILifetimeScope scope) : ISimulateReadOnlyBlocksProcessingEnv, IDisposable
    {
        public SimulateReadOnlyBlocksProcessingScope Begin(BlockHeader? baseBlock) => inner.Begin(baseBlock);

        public void Dispose() => scope.Dispose();
    }

    private static BlockTree CreateTempBlockTree(
        ISpecProvider? specProvider,
        ILogManager logManager,
        IReadOnlyDbProvider editableDbProvider,
        SimulateDictionaryHeaderStore tmpHeaderStore,
        SimulateDictionaryBlockStore tmpBlockStore,
        ChainLevelInfoRepository tmpChainLevelInfoRepository,
        IBlockAccessListStore tmpBalStore,
        IBlockInfoSkipList tmpBlockInfoSkipList)
    {
        IHeaderDecoder headerDecoder = (IHeaderDecoder)Rlp.GetDecoderOrThrow<BlockHeader>();
        const int badBlocksStored = 1;

        IBadBlockStore badBlockStore = new BadBlockStore(editableDbProvider.BadBlocksDb, badBlocksStored, headerDecoder);

        return new(tmpBlockStore,
            tmpHeaderStore,
            editableDbProvider.BlockInfosDb,
            editableDbProvider.MetadataDb,
            badBlockStore,
            tmpBalStore,
            tmpChainLevelInfoRepository,
            specProvider,
            new SyncConfig(),
            NullStateBoundary.Instance,
            tmpBlockInfoSkipList,
            new TotalDifficultySuggestedBlockComparer(tmpBlockInfoSkipList, specProvider),
            new BlockTreeLogHider(logManager),
            new BlockTreeMutationLock())
        {
            // Resetting the overlay head must not rewrite the base tree's levels above it into the in-memory write store.
            ClearStaleMarkersOnForcedHeadUpdate = false
        };
    }

    private class BlockTreeLogHider(ILogManager baseLogManager) : ILogManager
    {
        public ILogger GetClassLogger<T>()
        {
            if (typeof(T) != typeof(BlockTree))
            {
                return baseLogManager.GetClassLogger<T>();
            }

            // If not debug, hide all log
            ILogger baseLogger = baseLogManager.GetClassLogger<T>();
            return !baseLogger.IsDebug ? NullLogger.Instance : baseLogger;
        }

        public ILogger GetLogger(string loggerName) => baseLogManager.GetLogger(loggerName);
    }
}
