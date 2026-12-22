// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.SkipList;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Metrics = Nethermind.Blockchain.Metrics;

namespace Nethermind.Consensus.Processing;

/// <summary>Publishes the total difficulty of each block the branch processor processes.</summary>
public sealed class TotalDifficultyMetricUpdater : IDisposable
{
    private readonly IBranchProcessor _branchProcessor;
    private readonly IBlockInfoSkipList _blockInfoSkipList;
    // The last total difficulty looked up for the metric, and the last block that has it; both null when it was unknown.
    private UInt256? _lastTotalDifficulty;
    private Hash256? _lastTotalDifficultyBlockHash;

    public TotalDifficultyMetricUpdater(IBranchProcessor branchProcessor, IBlockInfoSkipList blockInfoSkipList)
    {
        _branchProcessor = branchProcessor;
        _blockInfoSkipList = blockInfoSkipList;
        _branchProcessor.BlockProcessed += OnBlockProcessed;
    }

    private void OnBlockProcessed(object? sender, BlockProcessedEventArgs e)
    {
        BlockHeader header = e.Block.Header;

        // A zero-difficulty block has the total difficulty of its parent.
        if (!header.Difficulty.IsZero || header.ParentHash != _lastTotalDifficultyBlockHash)
        {
            _lastTotalDifficulty = _blockInfoSkipList.GetTotalDifficulty(header);
        }

        // Set even without a lookup, as another processor, such as the startup warm-up's, may have overwritten it.
        Metrics.TotalDifficulty = _lastTotalDifficulty ?? UInt256.Zero;
        _lastTotalDifficultyBlockHash = _lastTotalDifficulty is null ? null : header.Hash;
    }

    public void Dispose() => _branchProcessor.BlockProcessed -= OnBlockProcessed;
}
