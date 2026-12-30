// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using Nethermind.Xdc.Contracts;
using System;
using System.Collections.Generic;

namespace Nethermind.Xdc;

/// <summary>
/// In XDC, header verification requires snapshots from previous blocks;
/// however, these are not loaded during fast sync because previous headers are not processed normally.
/// This class calculates the required gap block numbers and stores their snapshots.
/// </summary>
public class XdcStateSyncSnapshotManager(
    ISpecProvider specProvider,
    IEpochSwitchManager epochSwitchManager,
    IBlockTree blockTree,
    ISnapshotManager snapshotManager,
    IMasternodeVotingContract masternodeVotingContract
    ) : IXdcStateSyncSnapshotManager
{
    private readonly ISpecProvider _specProvider = specProvider;
    private readonly IEpochSwitchManager _epochSwitchManager = epochSwitchManager;
    private readonly IBlockTree _blockTree = blockTree;
    private readonly ISnapshotManager _snapshotManager = snapshotManager;
    private readonly IMasternodeVotingContract _masternodeVotingContract = masternodeVotingContract;

    public XdcBlockHeader[]? GetGapBlocks(XdcBlockHeader pivotHeader)
    {
        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(pivotHeader);

        if (FindEpochSwitchAtOrBelow(pivotHeader) is not XdcBlockHeader epochSwitchHeader)
            return null;

        // The first checkpoint after the pivot rewards the epoch before the pivot's, so it needs that epoch's snapshot too.
        if (epochSwitchHeader.Number > 0)
        {
            if (_blockTree.FindHeader(epochSwitchHeader.ParentHash!) is not XdcBlockHeader parentHeader
                || FindEpochSwitchAtOrBelow(parentHeader) is not XdcBlockHeader previousEpochSwitchHeader)
                return null;

            epochSwitchHeader = previousEpochSwitchHeader;
        }

        ulong gapBlockNum = Math.Max(
            epochSwitchHeader.Number - epochSwitchHeader.Number % spec.EpochLength,
            spec.EpochLength
         ) - spec.Gap;

        List<XdcBlockHeader> gapBlockHeaders = [];

        for (; gapBlockNum <= pivotHeader.Number; gapBlockNum += spec.EpochLength)
        {
            if (_blockTree.FindHeader(gapBlockNum) is not XdcBlockHeader gapBlockHeader)
                return null;

            if (_snapshotManager.HasSnapshot(gapBlockHeader.Hash!)) continue;

            // The V2 switch gap's snapshot holds the V1 checkpoint's masternodes, not candidates read from state.
            if (gapBlockNum + spec.Gap == spec.SwitchBlock)
            {
                if (_blockTree.FindHeader(spec.SwitchBlock) is not XdcBlockHeader checkpointHeader)
                    return null;

                _snapshotManager.StoreSnapshot(new Snapshot(gapBlockHeader.Number, gapBlockHeader.Hash!, checkpointHeader.ExtraData.ParseV1Masternodes()));
                continue;
            }

            gapBlockHeaders.Add(gapBlockHeader);
        }

        return [.. gapBlockHeaders];
    }

    private XdcBlockHeader? FindEpochSwitchAtOrBelow(XdcBlockHeader header)
    {
        while (header.Number > 0 && !_epochSwitchManager.IsEpochSwitchAtBlock(header))
        {
            if (_blockTree.FindHeader(header.ParentHash!) is not XdcBlockHeader parentHeader)
                return null;

            header = parentHeader;
        }

        return header;
    }


    public void StoreSnapshot(XdcBlockHeader gapBlockHeader)
    {
        Address[] candidates = _masternodeVotingContract.GetCandidatesByStake(gapBlockHeader);
        Snapshot snapshot = new(gapBlockHeader.Number, gapBlockHeader.Hash!, candidates);
        _snapshotManager.StoreSnapshot(snapshot);
    }
}
