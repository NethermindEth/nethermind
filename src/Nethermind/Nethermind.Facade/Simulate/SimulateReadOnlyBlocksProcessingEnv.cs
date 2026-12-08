// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.State.OverridableEnv;
using Nethermind.State.Repositories;

namespace Nethermind.Facade.Simulate;

/// <summary>
/// This is an env for eth simulator. It is constructed by <see cref="SimulateReadOnlyBlocksProcessingEnvFactory"/>.
/// It is not thread safe and is meant to be reused. <see cref="Begin"/> must be called and the returned
/// <see cref="SimulateReadOnlyBlocksProcessingScope"/> must be disposed once done or there may be some memory leak.
/// </summary>
public class SimulateReadOnlyBlocksProcessingEnv(
    IWorldState worldState,
    ISpecProvider specProvider,
    IBlockTree blockTree,
    IBlockInfoSkipList blockInfoSkipList,
    IOverridableCodeInfoRepository codeInfoRepository,
    SimulateRequestState simulateState,
    IBlockProcessor blockProcessor,
    BlockTreeOverlay blockTreeOverlay,
    IOverridableEnv overridableEnv,
    IReadOnlyDbProvider readOnlyDbProvider,
    IBlockhashCache blockhashCache,
    SimulateDictionaryHeaderStore headerStore,
    SimulateDictionaryBlockStore blockStore,
    ChainLevelInfoRepository chainLevelInfoRepository
) : ISimulateReadOnlyBlocksProcessingEnv
{
    private readonly IClearableCache[] _requestStores = [headerStore, blockStore, chainLevelInfoRepository];

    public SimulateReadOnlyBlocksProcessingScope Begin(BlockHeader? baseBlock)
    {
        blockTreeOverlay.ResetMainChain();
        IDisposable envDisposer = overridableEnv.BuildAndOverride(baseBlock);
        return new SimulateReadOnlyBlocksProcessingScope(
            worldState, specProvider, blockTree, blockInfoSkipList, codeInfoRepository, simulateState, blockProcessor, readOnlyDbProvider, blockhashCache, envDisposer, _requestStores
        );
    }
}

public class SimulateReadOnlyBlocksProcessingScope(
    IWorldState worldState,
    ISpecProvider specProvider,
    IBlockTree blockTree,
    IBlockInfoSkipList blockInfoSkipList,
    IOverridableCodeInfoRepository codeInfoRepository,
    SimulateRequestState simulateState,
    IBlockProcessor blockProcessor,
    IReadOnlyDbProvider readOnlyDbProvider,
    IBlockhashCache blockhashCache,
    IDisposable overridableWorldStateCloser,
    IClearableCache[] requestStores
) : IDisposable
{
    public IWorldState WorldState => worldState;
    public ISpecProvider SpecProvider => specProvider;
    public IBlockTree BlockTree => blockTree;
    public IBlockInfoSkipList BlockInfoSkipList => blockInfoSkipList;
    public IOverridableCodeInfoRepository CodeInfoRepository => codeInfoRepository;
    public SimulateRequestState SimulateRequestState => simulateState;
    public IBlockProcessor BlockProcessor => blockProcessor;

    public void Dispose()
    {
        blockhashCache.Clear();
        foreach (IClearableCache store in requestStores)
        {
            store.ClearCache();
        }

        simulateState.Calls = [];
        overridableWorldStateCloser.Dispose();
        readOnlyDbProvider.ClearTempChanges(); // For blocktree. The read only db has a buffer that need to be cleared.
    }
}
