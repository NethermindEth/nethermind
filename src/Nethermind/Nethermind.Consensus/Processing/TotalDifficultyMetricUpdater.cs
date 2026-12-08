// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.SkipList;
using Nethermind.Int256;
using Metrics = Nethermind.Blockchain.Metrics;

namespace Nethermind.Consensus.Processing;

/// <summary>Publishes the total difficulty of each block the branch processor processes.</summary>
public sealed class TotalDifficultyMetricUpdater : IDisposable
{
    private readonly IBranchProcessor _branchProcessor;
    private readonly IBlockInfoSkipList _blockInfoSkipList;

    public TotalDifficultyMetricUpdater(IBranchProcessor branchProcessor, IBlockInfoSkipList blockInfoSkipList)
    {
        _branchProcessor = branchProcessor;
        _blockInfoSkipList = blockInfoSkipList;
        _branchProcessor.BlockProcessed += OnBlockProcessed;
    }

    private void OnBlockProcessed(object? sender, BlockProcessedEventArgs e) =>
        Metrics.TotalDifficulty = _blockInfoSkipList.GetTotalDifficulty(e.Block.Header) ?? UInt256.Zero;

    public void Dispose() => _branchProcessor.BlockProcessed -= OnBlockProcessed;
}
