// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Visitors;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain
{
    public partial class BlockTree
    {
        public async Task Accept(IBlockTreeVisitor visitor, CancellationToken cancellationToken)
        {
            if (visitor.PreventsAcceptingNewBlocks)
            {
                BlockAcceptingNewBlocks();
            }

            try
            {
                if (visitor.EndLevelExclusive <= visitor.StartLevelInclusive) return;

                ulong levelNumber = visitor.StartLevelInclusive;
                ulong blocksToVisit = visitor.EndLevelExclusive - visitor.StartLevelInclusive;
                bool suggestedAny = false;
                for (ulong i = 0; i < blocksToVisit; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    ChainLevelInfo? level = LoadLevel(levelNumber);

                    LevelVisitOutcome visitOutcome = await visitor.VisitLevelStart(level, levelNumber, cancellationToken);
                    if ((visitOutcome & LevelVisitOutcome.DeleteLevel) == LevelVisitOutcome.DeleteLevel)
                    {
                        _chainLevelInfoRepository.Delete(levelNumber);
                        level = null;
                    }

                    if ((visitOutcome & LevelVisitOutcome.StopVisiting) == LevelVisitOutcome.StopVisiting)
                    {
                        break;
                    }

                    int numberOfBlocksAtThisLevel = level?.BlockInfos.Length ?? 0;
                    for (int blockIndex = 0; blockIndex < numberOfBlocksAtThisLevel; blockIndex++)
                    {
                        // if we delete blocks during the process then the number of blocks at this level will be falling and we need to adjust the index
                        BlockInfo blockInfo = level!.BlockInfos[blockIndex - (numberOfBlocksAtThisLevel - level.BlockInfos.Length)];
                        Hash256 hash = blockInfo.BlockHash;
                        Block? block = FindBlock(hash, BlockTreeLookupOptions.None);
                        if (block is null)
                        {
                            BlockHeader? header = FindHeader(hash, BlockTreeLookupOptions.None);
                            if (header is null)
                            {
                                if (await VisitMissing(visitor, hash, cancellationToken)) break;
                            }
                            else
                            {
                                if (await VisitHeader(visitor, header, cancellationToken)) break;
                            }
                        }
                        else
                        {
                            BlockVisitOutcome blockVisitOutcome = await visitor.VisitBlock(block, cancellationToken);
                            if ((blockVisitOutcome & BlockVisitOutcome.Suggest) == BlockVisitOutcome.Suggest)
                            {
                                SuggestStoredBlock(block, suggestedAny);
                                suggestedAny = true;
                            }

                            if ((blockVisitOutcome & BlockVisitOutcome.StopVisiting) == BlockVisitOutcome.StopVisiting) break;
                        }
                    }

                    visitOutcome = await visitor.VisitLevelEnd(level, levelNumber, cancellationToken);
                    if ((visitOutcome & LevelVisitOutcome.DeleteLevel) == LevelVisitOutcome.DeleteLevel)
                    {
                        _chainLevelInfoRepository.Delete(levelNumber);
                    }

                    levelNumber++;
                }

                RecalculateTreeLevels();

                string resultWord = cancellationToken.IsCancellationRequested ? "Canceled" : "Completed";

                if (Logger.IsDebug) Logger.Debug($"{resultWord} visiting blocks in DB at level {levelNumber} - best known {BestKnownNumber}");
            }
            finally
            {
                if (visitor.PreventsAcceptingNewBlocks)
                {
                    ReleaseAcceptingNewBlocks();
                }
            }
        }

        private static async Task<bool> VisitMissing(IBlockTreeVisitor visitor, Hash256 hash, CancellationToken cancellationToken)
        {
            bool shouldContinue = await visitor.VisitMissing(hash, cancellationToken);
            if (!shouldContinue)
            {
                return true;
            }

            return false;
        }

        private static async Task<bool> VisitHeader(IBlockTreeVisitor visitor, BlockHeader header, CancellationToken cancellationToken)
        {
            HeaderVisitOutcome outcome = await visitor.VisitHeader(header, cancellationToken);
            if (outcome == HeaderVisitOutcome.StopVisiting)
            {
                return true;
            }

            return false;
        }

        /// <summary>Sends a stored block a visitor suggests to processing, when fork choice prefers it.</summary>
        /// <remarks>
        /// The block skips the standard suggest path, as it is already stored. Processing moves the head to every block it
        /// processes, so a lighter sibling replayed after a heavier one would otherwise replace it. The best suggested body
        /// starts at the highest stored body, above the replayed blocks, so the first replayed block is compared with the head.
        /// </remarks>
        /// <param name="block">The stored block.</param>
        /// <param name="suggestedBefore">Whether this visit already suggested a block.</param>
        private void SuggestStoredBlock(Block block, bool suggestedBefore)
        {
            if (!suggestedBefore) BestSuggestedBody = Head;
            if (!BestSuggestedImprovementRequirementsSatisfied(block.Header)) return;

            BestSuggestedHeader = block.Header;
            BestSuggestedBody = block;
            NewBestSuggestedBlock?.Invoke(this, new BlockEventArgs(block));
        }
    }
}
