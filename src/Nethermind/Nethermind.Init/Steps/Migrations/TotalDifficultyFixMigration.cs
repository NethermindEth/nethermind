// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Repositories;

namespace Nethermind.Init.Steps.Migrations;

public class TotalDifficultyFixMigration(IChainLevelInfoRepository? chainLevelInfoRepository, IBlockTree? blockTree, IBlockInfoSkipList blockInfoSkipList, ISyncConfig syncConfig, ILogManager logManager) : IDatabaseMigration
{
    private readonly ILogger _logger = logManager.GetClassLogger<TotalDifficultyFixMigration>();
    private readonly ISyncConfig _syncConfig = syncConfig;
    private readonly IChainLevelInfoRepository _chainLevelInfoRepository = chainLevelInfoRepository ?? throw new ArgumentNullException(nameof(chainLevelInfoRepository));
    private readonly IBlockTree _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
    private readonly ILogManager _logManager = logManager;

    public Task Run(CancellationToken cancellationToken)
    {
        if (_syncConfig.FixTotalDifficulty)
        {
            try
            {
                RunMigration(_syncConfig.FixTotalDifficultyStartingBlock, _syncConfig.FixTotalDifficultyLastBlock, cancellationToken);
            }
            catch (Exception e)
            {
                _logger.Error($"Failed to finish TotalDifficultyFixMigration {e.Message}");
            }
        }

        return Task.CompletedTask;
    }

    private void RunMigration(ulong startingBlock, ulong? lastBlock, CancellationToken cancellationToken)
    {
        lastBlock ??= _blockTree.BestKnownNumber;
        if (lastBlock < startingBlock) return;

        if (_logger.IsInfo) _logger.Info($"Starting TotalDifficultyFixMigration. From block {startingBlock} to block {lastBlock}");

        using ProgressReporter reporter = new("TD Fix", _logManager, lastBlock.Value - startingBlock + 1);
        ulong fixedEntries = 0;

        for (ulong blockNumber = startingBlock; blockNumber <= lastBlock; ++blockNumber)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ChainLevelInfo currentLevel = _chainLevelInfoRepository.LoadLevel(blockNumber)!;

            bool shouldPersist = false;
            foreach (BlockInfo blockInfo in currentLevel.BlockInfos)
            {
                // Zero is the placeholder of a block whose total difficulty is not stored, so there is nothing to fix.
                if (blockInfo.TotalDifficulty.IsZero) continue;

                BlockHeader header = _blockTree.FindHeader(blockInfo.BlockHash)!;
                UInt256? parentTd = FindParentTd(header, blockNumber);

                if (parentTd is null) continue;

                UInt256 expectedTd = parentTd.Value + header.Difficulty;
                UInt256 actualTd = blockInfo.TotalDifficulty;
                if (actualTd != expectedTd)
                {
                    if (_logger.IsWarn)
                        _logger.Warn(
                            $"Found discrepancy in block {header.ToString(BlockHeader.Format.Short)} total difficulty: should be {expectedTd}, was {actualTd}. Fixing.");
                    blockInfo.TotalDifficulty = expectedTd;
                    shouldPersist = true;
                    fixedEntries++;
                }
            }

            if (shouldPersist)
            {
                _chainLevelInfoRepository.PersistLevel(blockNumber, currentLevel);
            }

            reporter.Update(blockNumber - startingBlock + 1);
        }

        if (_logger.IsInfo) _logger.Info($"Ended TotalDifficultyFixMigration. Fixed {fixedEntries} entries.");
    }

    UInt256? FindParentTd(BlockHeader blockHeader, ulong level)
    {
        if (blockHeader.ParentHash is null) return null;
        BlockHeader? parentHeader = _blockTree.FindHeader(blockHeader.ParentHash);
        if (parentHeader?.Hash is not { } parentHash) return null;
        ChainLevelInfo levelInfo = _chainLevelInfoRepository.LoadLevel(level - 1)!;
        foreach (BlockInfo blockInfo in levelInfo.BlockInfos)
        {
            if (parentHash == blockInfo.BlockHash)
            {
                return blockInfo.TotalDifficulty.IsZero ? blockInfoSkipList.GetTotalDifficulty(parentHeader) : blockInfo.TotalDifficulty;
            }
        }

        return null;
    }
}
