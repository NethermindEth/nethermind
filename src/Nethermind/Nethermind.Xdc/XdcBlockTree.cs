// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Repositories;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc;

internal class XdcBlockTree(
    IXdcConsensusContext xdcConsensus,
    IBlockStore blockStore,
    IHeaderStore headerDb,
    [KeyFilter("blockInfos")] IDb blockInfoDb,
    [KeyFilter("metadata")] IDb metadataDb,
    IBadBlockStore badBlockStore,
    IBlockAccessListStore balStore,
    IChainLevelInfoRepository chainLevelInfoRepository,
    ISpecProvider specProvider,
    ISyncConfig syncConfig,
    ISyncPivotStore syncPivotStore,
    IStateBoundary stateBoundary,
    ILogManager logManager,
    BlockTreeMutationLock mutationLock,
    ulong genesisBlockNumber = 0) : BlockTree(blockStore, headerDb, blockInfoDb, metadataDb, badBlockStore, balStore, chainLevelInfoRepository, specProvider, syncConfig, syncPivotStore, stateBoundary, logManager, mutationLock, genesisBlockNumber), IStackIndependentBlockhashLookup
{
    private readonly IXdcConsensusContext _xdcConsensus = xdcConsensus;

    bool IStackIndependentBlockhashLookup.IsStackIndependent => GetType() == typeof(XdcBlockTree) && LookupDependenciesAreStackIndependent;

    protected override AddBlockResult Suggest(Block? block, BlockHeader header, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess)
    {
        if (!CanAcceptNewBlocks) return AddBlockResult.CannotAccept;

        BlockRoundInfo? finalizedBlockInfo = _xdcConsensus.HighestCommitBlock;
        if (finalizedBlockInfo is null)
            return base.Suggest(block, header, options);

        if (finalizedBlockInfo.BlockNumber >= header.Number)
        {
            // During sync, already-finalized blocks may be re-suggested (e.g. gap filling).
            // Accept them as AlreadyKnown instead of treating them as invalid reorg attempts. The base returns
            // AlreadyKnown from this same predicate, and persists a body arriving for an already-known header.
            return IsKnownBlockAtOrBelowBestSuggestedHeader(header, IsKnownBlock(header.Number, header.Hash!))
                ? base.Suggest(block, header, options)
                : AddBlockResult.InvalidBlock;
        }

        BlockHeader? current = header;
        while (true)
        {
            if (finalizedBlockInfo.BlockNumber >= current.Number)
                return AddBlockResult.InvalidBlock;

            if (finalizedBlockInfo.Hash == current.ParentHash)
                return base.Suggest(block, header, options);

            current = FindHeader(current.ParentHash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
            if (current is null)
                return AddBlockResult.UnknownParent;
        }
    }

    protected override bool HeadImprovementRequirementsSatisfied(BlockHeader header)
    {
        if (base.HeadImprovementRequirementsSatisfied(header))
            return true;

        return header is XdcBlockHeader newBlock && Head?.Header is XdcBlockHeader headBlock &&
            IsSameTdButPreferred(newBlock, FindTotalDifficulty(newBlock), headBlock, FindTotalDifficulty(headBlock));
    }

    protected override bool BestSuggestedImprovementRequirementsSatisfied(BlockHeader header)
    {
        if (base.BestSuggestedImprovementRequirementsSatisfied(header))
            return true;

        return header is XdcBlockHeader newBlock && BestSuggestedBody?.Header is XdcBlockHeader bestBlock &&
            IsSameTdButPreferred(newBlock, FindTotalDifficulty(newBlock), bestBlock, FindTotalDifficulty(bestBlock));
    }

    public override bool IsBetterThanHead(BlockHeader? header)
    {
        // Base falls back to comparing hashes on an equal-TD tie, which is meaningless for XDPoS
        // (every proposal at a height ties on TD) and would let an arbitrary hash ordering override
        // the round-based tie-break below. Decide equal-TD ties between two XDC headers here first.
        if (header is XdcBlockHeader newBlock && Head?.Header is XdcBlockHeader headBlock &&
            FindTotalDifficulty(newBlock) is var newTotalDifficulty && FindTotalDifficulty(headBlock) is var headTotalDifficulty &&
            newTotalDifficulty == headTotalDifficulty)
            return IsSameTdButPreferred(newBlock, newTotalDifficulty, headBlock, headTotalDifficulty);

        return base.IsBetterThanHead(header);
    }

    internal static bool IsSameTdButPreferred(XdcBlockHeader newHeader, UInt256? newTotalDifficulty, XdcBlockHeader oldHeader, UInt256? oldTotalDifficulty)
    {
        if (newTotalDifficulty != oldTotalDifficulty)
            return false;

        ulong? newRound = newHeader.ExtraConsensusData?.BlockRound;
        ulong? oldRound = oldHeader.ExtraConsensusData?.BlockRound;
        if (newRound is null || oldRound is null)
            return false;

        return newRound != oldRound ? newRound > oldRound : newHeader.IsSelfMined;
    }
}
