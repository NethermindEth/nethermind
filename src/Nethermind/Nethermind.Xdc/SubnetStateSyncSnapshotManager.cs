// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc;

/// <summary>
/// Stores subnet gap block snapshots during state sync from the header that follows the gap block, and downloads a
/// gap block's state only when the order of its candidates decides the masternodes.
/// </summary>
/// <remarks>
/// A subnet snapshot also holds the next epoch's penalties, which recomputing would take the signing transactions of
/// blocks below the sync pivot, whose bodies are not downloaded yet. The gap+1 header carries the snapshot's
/// candidates and penalties verbatim, as XDC-Subnet's <c>Prepare</c> and <see cref="XdcSubnetBlockProducer"/> copy
/// them, and <see cref="XdcSubnetSealValidator"/> checks it against the snapshot, so it holds the agreed values.
/// The seal validator compares the candidates only as a set, as XDC-Subnet does, but the masternodes are the first
/// <c>MaxMasternodes</c> of them after penalties. When more than that remain, the header's order is not trusted: the
/// gap block becomes a state target, and its candidates are read in stake order from its state.
/// </remarks>
internal sealed class SubnetStateSyncSnapshotManager(
    IXdcStateSyncSnapshotManager stateSyncSnapshotManager,
    IBlockTree blockTree,
    ISnapshotManager snapshotManager,
    ISpecProvider specProvider,
    IMasternodeVotingContract masternodeVotingContract) : IXdcStateSyncSnapshotManager
{
    /// <inheritdoc/>
    /// <remarks>
    /// Stores each gap block's snapshot from the headers as soon as they are available, and returns only the gap
    /// blocks with more candidates after penalties than the masternode limit. Returns <c>null</c> while a gap+1
    /// header is missing, so the caller retries until it arrives.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The sync pivot is itself a gap block, so the header its snapshot is built from is above the pivot.
    /// </exception>
    public XdcBlockHeader[]? GetGapBlocks(XdcBlockHeader pivotHeader)
    {
        if (stateSyncSnapshotManager.GetGapBlocks(pivotHeader) is not { } gapBlockHeaders)
            return null;

        List<XdcBlockHeader> stateTargets = [];
        foreach (XdcBlockHeader gapBlockHeader in gapBlockHeaders)
        {
            if (gapBlockHeader.Number == pivotHeader.Number)
                throw new InvalidOperationException(
                    $"Sync pivot {pivotHeader.Number} is a subnet gap block, whose snapshot needs the header after it. Use a sync pivot that is not a gap block.");

            if (blockTree.FindHeader(gapBlockHeader.Number + 1) is not { } gapPlusOneHeader)
                return null;

            SubnetSnapshot headerSnapshot = CreateSnapshotFromHeader(gapBlockHeader, gapPlusOneHeader);
            if (headerSnapshot.NextEpochCandidates.Except(headerSnapshot.NextEpochPenalties).Count() > GetLowestMasternodeLimit(gapBlockHeader))
                stateTargets.Add(gapBlockHeader);
            else
                snapshotManager.StoreSnapshot(headerSnapshot);
        }

        return [.. stateTargets];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Reads the candidates in stake order from the gap block's state, and takes the penalties from the gap+1 header.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The gap+1 header is not in the block tree, does not follow the gap block, holds candidates or penalties that
    /// are not a list of addresses, or holds other candidates than the gap block's state.
    /// </exception>
    public void StoreSnapshot(XdcBlockHeader gapBlockHeader)
    {
        SubnetSnapshot headerSnapshot = CreateSnapshotFromHeader(gapBlockHeader, blockTree.FindHeader(gapBlockHeader.Number + 1));
        Address[] candidates = masternodeVotingContract.GetCandidatesByStake(gapBlockHeader);
        if (!candidates.ListsAreEqual(headerSnapshot.NextEpochCandidates))
            throw new InvalidOperationException(
                $"Cannot store the subnet snapshot for gap block {gapBlockHeader.Number}: the candidates in its state differ from the header after it.");

        snapshotManager.StoreSnapshot(new SubnetSnapshot(headerSnapshot.BlockNumber, headerSnapshot.HeaderHash, candidates, headerSnapshot.NextEpochPenalties));
    }

    private static SubnetSnapshot CreateSnapshotFromHeader(XdcBlockHeader gapBlockHeader, BlockHeader? gapPlusOneHeader)
    {
        if (gapBlockHeader.Hash is not { } gapBlockHash
            || gapPlusOneHeader is not XdcSubnetBlockHeader subnetGapPlusOneHeader
            || subnetGapPlusOneHeader.ParentHash != gapBlockHash
            || subnetGapPlusOneHeader.NextValidatorsAddress is not { } candidates
            || subnetGapPlusOneHeader.PenaltiesAddress is not { } penalties)
            throw new InvalidOperationException(
                $"Cannot store the subnet snapshot for gap block {gapBlockHeader.Number}: the header after it is missing or malformed.");

        return new SubnetSnapshot(gapBlockHeader.Number, gapBlockHash, [.. candidates], [.. penalties]);
    }

    /// <remarks>
    /// The limit that applies is the epoch switch block's, whose round is not known yet, so the lowest limit of any
    /// round decides whether the order can matter.
    /// </remarks>
    private int GetLowestMasternodeLimit(XdcBlockHeader gapBlockHeader) =>
        specProvider.GetXdcSpec(gapBlockHeader).V2Configs.Min(static config => config.MaxMasternodes);
}
