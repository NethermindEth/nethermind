// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Logging;

namespace Nethermind.Merge.Plugin.Synchronization;

public interface IChainLevelHelper
{
    BlockHeader[]? GetNextHeaders(int maxCount, int skipLastBlockCount = 0);
}

public class ChainLevelHelper(
    IBlockTree blockTree,
    IBeaconPivot beaconPivot,
    ISyncConfig syncConfig,
    ILogManager logManager) : IChainLevelHelper
{
    private readonly IBlockTree _blockTree = blockTree;
    private readonly ISyncConfig _syncConfig = syncConfig;
    private readonly ILogger _logger = logManager.GetClassLogger<ChainLevelHelper>();
    private readonly IBeaconPivot _beaconPivot = beaconPivot;

    private void OnMissingBeaconHeader(ulong blockNumber)
    {
        if (_beaconPivot.ProcessDestination?.Number > blockNumber)
        {
            if (_beaconPivot.ShouldForceStartNewSync) return;

            // A gap is expected when forward sync hasn't reached `blockNumber` yet (best beacon header
            // still below it) or when backward beacon sync hasn't reached it yet (lowest beacon header
            // still above it). Trigger a new beacon sync to close the gap.
            bool aboveBeaconCoverage = (_blockTree.BestSuggestedBeaconHeader?.Number ?? 0UL) < blockNumber;
            bool belowBeaconCoverage = (_blockTree.LowestInsertedBeaconHeader?.Number ?? ulong.MaxValue) > blockNumber;
            bool expectedDuringSync = aboveBeaconCoverage || belowBeaconCoverage;

            if (!expectedDuringSync)
            {
                if (_logger.IsWarn) _logger.Warn($"Unable to find beacon header at height {blockNumber}. Forcing a new beacon sync.");
            }
            else if (_logger.IsDebug)
            {
                _logger.Debug($"Beacon header at height {blockNumber} not yet downloaded, requesting a new beacon sync.");
            }

            _beaconPivot.ShouldForceStartNewSync = true;
        }
    }

    public BlockHeader[]? GetNextHeaders(int maxCount, int skipLastBlockCount = 0)
    {
        (ulong? startingPoint, Hash256? startingPointBlockHash) = GetStartingPoint();
        if (startingPoint is null)
        {
            if (_logger.IsTrace)
                _logger.Trace($"ChainLevelHelper.GetNextHeaders - starting point is null");
            return null;
        }

        if (_logger.IsTrace) _logger.Trace($"ChainLevelHelper.GetNextHeaders - starting point is {startingPoint}");

        int effectiveMax = maxCount + skipLastBlockCount;
        List<BlockHeader> headers = [with(effectiveMax)];
        int i = 0;

        while (i < effectiveMax)
        {
            ChainLevelInfo? level = _blockTree.FindLevel(startingPoint!.Value);

            BlockInfo? beaconMainChainBlock = startingPointBlockHash is not null ? level?.FindBlockInfo(startingPointBlockHash) : level?.BeaconMainChainBlock;
            startingPointBlockHash = null;

            if (level is null || beaconMainChainBlock is null)
            {
                OnMissingBeaconHeader(startingPoint.Value);
                if (_logger.IsTrace)
                    _logger.Trace($"ChainLevelHelper.GetNextHeaders - level {startingPoint} not found");
                break;
            }

            BlockHeader? newHeader =
                _blockTree.FindHeader(beaconMainChainBlock.BlockHash, BlockTreeLookupOptions.None);

            if (newHeader is null)
            {
                OnMissingBeaconHeader(startingPoint.Value);
                if (_logger.IsTrace) _logger.Trace($"ChainLevelHelper - header {startingPoint} not found");
                break;
            }

            if (_logger.IsTrace)
            {
                _logger.Trace($"ChainLevelHelper - MainChainBlock: {level.MainChainBlock} TD: {level.MainChainBlock?.TotalDifficulty}");
                foreach (BlockInfo bi in level.BlockInfos)
                {
                    _logger.Trace($"ChainLevelHelper {bi.BlockHash}, {bi.BlockNumber} {bi.TotalDifficulty} {bi.Metadata}");
                }
            }

            // A late sibling of the destination can link to late headers below it, which leaves no parent mismatch to notice.
            BlockHeader? destination = _beaconPivot.ProcessDestination;
            bool replacesDestination = newHeader.Number == destination?.Number && newHeader.Hash != destination.Hash;
            if (replacesDestination || (headers.Count > 0 && headers[^1].Hash != newHeader.ParentHash))
            {
                if (TryRestoreBeaconMainChain(newHeader, headers))
                {
                    i = headers.Count;
                    startingPoint = headers[^1].Number + 1;
                    continue;
                }

                if (_logger.IsDebug && headers.Count > 0) _logger.Debug($"ChainLevelHelper - header {startingPoint} is not canonical descendent of header before it. Hash: {newHeader.Hash}, Expected parent: {newHeader.ParentHash}, Actual parent: {headers[^1].Hash}. Could be a concurrent reorg.");

                break;
            }

            if (beaconMainChainBlock.IsBeaconInfo)
            {
                if (beaconMainChainBlock.TotalDifficulty != 0)
                {
                    newHeader.TotalDifficulty = beaconMainChainBlock.TotalDifficulty;
                }
                else if (headers.Count > 0 && headers[^1].TotalDifficulty is not null)
                {
                    // The beacon header may not have the total difficulty available since it is downloaded
                    // backwards and final total difficulty may not be known early on. But this is still needed
                    // in order to know if a block is a terminal block.
                    // The first header should be a processed header, so the TD should be correct.
                    newHeader.TotalDifficulty = headers[^1].TotalDifficulty + newHeader.Difficulty;
                }
                else
                {
                    if (_logger.IsWarn)
                        _logger.Warn($"ChainLevelHelper - Unable to determine total difficulty. This is not expected. Header: {newHeader.ToString(BlockHeader.Format.FullHashAndNumber)}");
                    newHeader.TotalDifficulty = null;
                }
            }
            if (_logger.IsTrace)
                _logger.Trace(
                    $"ChainLevelHelper - A new block header {newHeader.ToString(BlockHeader.Format.FullHashAndNumber)}, header TD {newHeader.TotalDifficulty}");
            headers.Add(newHeader);
            ++i;
            if (i >= effectiveMax)
                break;

            ++startingPoint;
        }

        int toTake = headers.Count - skipLastBlockCount;
        if (toTake <= 0)
        {
            headers.Clear();
        }
        else
        {
            CollectionsMarshal.SetCount(headers, toTake);
        }

        return headers.ToArray();
    }

    /// <summary>
    /// Marks the ancestors of the process destination as the beacon main chain, down to the one in <paramref name="headers"/>
    /// or to the last downloaded one, and leaves in <paramref name="headers"/> only headers of that chain.
    /// </summary>
    /// <param name="header">The header that does not descend from the last of <paramref name="headers"/>, or is a sibling of the destination.</param>
    /// <remarks>
    /// Headers of a branch that is no longer followed can still arrive and mark their levels after a reorg. No later forkchoice
    /// update corrects them, as its head is already marked, so forward sync would stop or follow that branch. The marks do not
    /// tell which side of the mismatch is stale, so the walk starts from the destination.
    /// </remarks>
    private bool TryRestoreBeaconMainChain(BlockHeader header, List<BlockHeader> headers)
    {
        BlockHeader? destination = _beaconPivot.ProcessDestination;
        if (destination?.Hash is null || header.Number > destination.Number) return false;

        List<BlockInfo> branch = [];
        ulong number = destination.Number;
        Hash256 hash = destination.Hash;
        while (true)
        {
            if (number < header.Number && header.Number - number <= (ulong)headers.Count && headers[^(int)(header.Number - number)].Hash == hash)
            {
                if (!RestoreBranch()) return TryRestoreBeaconMainChain(header, headers);
                CollectionsMarshal.SetCount(headers, headers.Count - (int)(header.Number - number) + 1);
                return true;
            }

            (BlockInfo? info, ChainLevelInfo? level) = _blockTree.GetInfo(number, hash);
            if (info is null) return MissingHeader();
            if (!info.IsBeaconInfo)
            {
                // A downloaded block is no longer a beacon block, and forward sync continues from it.
                if (_blockTree.FindHeader(hash, BlockTreeLookupOptions.None, number) is not { } downloaded) return MissingHeader();
                if (!RestoreBranch()) return TryRestoreBeaconMainChain(header, headers);
                headers.Clear();
                headers.Add(downloaded);
                return true;
            }

            // The split can be below the first of the headers when a block of the other branch is downloaded, so the walk goes on
            // as far as the one in GetStartingPoint.
            if (_syncConfig.FastSync && number < _beaconPivot.PivotDestinationNumber) return false;

            if (level?.BeaconMainChainBlock?.BlockHash != hash)
            {
                info.BlockNumber = number;
                branch.Add(info);
            }

            BlockHeader? current = _blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing, number);
            if (current is null) return MissingHeader();
            hash = current.ParentHash!;
            number--;
        }

        bool MissingHeader()
        {
            OnMissingBeaconHeader(number);
            return false;
        }

        // A concurrent reorg sets the destination before it marks its branch, so when the destination is still the same after the
        // write, that reorg marks its branch over this one. Otherwise the walk has to be repeated from the new destination.
        bool RestoreBranch()
        {
            if (branch.Count > 0)
            {
                branch.Reverse();
                _blockTree.UpdateBeaconMainChain(branch, branch[^1].BlockNumber);
                if (_logger.IsDebug) _logger.Debug($"Restored {branch.Count} beacon main chain blocks around {header.ToString(BlockHeader.Format.FullHashAndNumber)}");
            }

            return _beaconPivot.ProcessDestination?.Hash == destination.Hash;
        }
    }

    /// <summary>
    /// Returns a number BEFORE the lowest beacon info where the forward beacon sync should start, or the latest
    /// block that was processed where we should continue processing.
    /// </summary>
    private (ulong?, Hash256?) GetStartingPoint()
    {
        ulong startingPoint = Math.Min(_blockTree.BestKnownNumber + 1, _beaconPivot.ProcessDestination?.Number ?? ulong.MaxValue);
        bool shouldContinue;

        if (_logger.IsTrace) _logger.Trace($"ChainLevelHelper. starting point's starting point is {startingPoint}. Best known number: {_blockTree.BestKnownNumber}, Process destination: {_beaconPivot.ProcessDestination?.Number}");

        BlockInfo? beaconMainChainBlock = GetBeaconMainChainBlockInfo(startingPoint);
        if (beaconMainChainBlock is null)
        {
            OnMissingBeaconHeader(startingPoint);
            return default;
        }

        if (!beaconMainChainBlock.IsBeaconInfo)
        {
            return (startingPoint, beaconMainChainBlock.BlockHash);
        }

        if (TryAnchorAtForwardFront(startingPoint, out ulong anchorNumber, out Hash256? anchorHash))
        {
            return (anchorNumber, anchorHash);
        }

        BlockInfo? parentBlockInfo = null;
        Hash256 currentHash = beaconMainChainBlock.BlockHash;
        // in normal situation we will have one iteration of this loop, in some cases a few. Thanks to that we don't need to add extra pointer to manage forward syncing
        do
        {
            BlockHeader? header = _blockTree.FindHeader(currentHash!, BlockTreeLookupOptions.None);
            if (header is null)
            {
                if (_logger.IsTrace) _logger.Trace($"Header for number {startingPoint} was not found");
                return default;
            }

            parentBlockInfo = (_blockTree.GetInfo(header.Number - 1, header.ParentHash!)).Info;
            if (parentBlockInfo is null)
            {
                OnMissingBeaconHeader(header.Number);
                return default;
            }

            shouldContinue = parentBlockInfo.IsBeaconInfo;
            if (_logger.IsTrace)
                _logger.Trace(
                    $"Searching for starting point on level {startingPoint}. Header: {header.ToString(BlockHeader.Format.FullHashAndNumber)}, BlockInfo: {parentBlockInfo.IsBeaconBody}, {parentBlockInfo.IsBeaconHeader}");

            // Note: the starting point, points to the non-beacon info block.
            // MergeBlockDownloader does not download the first header so this is deliberate
            --startingPoint;
            currentHash = header.ParentHash!;
            if (_syncConfig.FastSync && startingPoint < _beaconPivot.PivotDestinationNumber)
            {
                if (_logger.IsTrace) _logger.Trace($"Reached syncConfig pivot. Starting point: {startingPoint}");
                break;
            }
        } while (shouldContinue);

        return (startingPoint, parentBlockInfo.BlockHash);
    }

    private bool TryAnchorAtForwardFront(ulong startingPoint, out ulong anchorNumber, out Hash256? anchorHash)
    {
        anchorNumber = 0;
        anchorHash = null;

        Block? head = _blockTree.Head;
        Block? bestSuggested = _blockTree.BestSuggestedBody;
        Block? front = (bestSuggested?.Number ?? 0) >= (head?.Number ?? 0) ? bestSuggested : head;
        if (front?.Hash is null || front.Number + 1 >= startingPoint)
        {
            return false;
        }

        // Parity with the walk's pivot clamp: never anchor below the fast-sync pivot.
        if (_syncConfig.FastSync && front.Number < _beaconPivot.PivotDestinationNumber)
        {
            return false;
        }

        BlockInfo? frontInfo = _blockTree.GetInfo(front.Number, front.Hash).Info;
        if (frontInfo is null || frontInfo.IsBeaconInfo)
        {
            return false;
        }

        BlockInfo? successor = _blockTree.FindLevel(front.Number + 1)?.BeaconMainChainBlock;
        if (successor is null || !successor.IsBeaconInfo)
        {
            return false;
        }

        BlockHeader? successorHeader = _blockTree.FindHeader(successor.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
        if (successorHeader is null || successorHeader.ParentHash != front.Hash)
        {
            return false;
        }

        if (_logger.IsDebug) _logger.Debug($"Anchoring forward sync at front {front.Number} instead of walking down from {startingPoint}");
        anchorNumber = front.Number;
        anchorHash = front.Hash;
        return true;
    }

    private BlockInfo? GetBeaconMainChainBlockInfo(ulong startingPoint)
    {
        ChainLevelInfo? startingLevel = _blockTree.FindLevel(startingPoint);
        BlockInfo? beaconMainChainBlock = startingLevel?.BeaconMainChainBlock;
        if (beaconMainChainBlock is null)
        {
            if (_logger.IsTrace) _logger.Trace($"Beacon main chain block for number {startingPoint} was not found");
            return null;
        }

        return beaconMainChainBlock;
    }
}
