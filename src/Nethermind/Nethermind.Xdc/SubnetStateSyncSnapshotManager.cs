// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc;

/// <summary>
/// Stores subnet gap block snapshots during state sync from the gap block's state and the header that follows it.
/// </summary>
/// <remarks>
/// A subnet snapshot also holds the next epoch's penalties, which recomputing would take the signing transactions of
/// blocks below the sync pivot, whose bodies are not downloaded yet. The gap+1 header carries them verbatim, as
/// XDC-Subnet's <c>Prepare</c> and <see cref="XdcSubnetBlockProducer"/> copy them, and <see cref="XdcSubnetSealValidator"/>
/// checks it against the snapshot, so it holds the agreed values.
/// The seal validator compares the header's candidates only as a set, as XDC-Subnet does, but their order picks the
/// masternodes and the epoch switch proposer. The candidates are therefore read in stake order from the gap block's
/// state, as a full sync reads them.
/// </remarks>
internal sealed class SubnetStateSyncSnapshotManager(
    IXdcStateSyncSnapshotManager stateSyncSnapshotManager,
    IBlockTree blockTree,
    ISnapshotManager snapshotManager,
    IMasternodeVotingContract masternodeVotingContract) : IXdcStateSyncSnapshotManager
{
    /// <inheritdoc/>
    /// <remarks>
    /// Returns <c>null</c> while a gap+1 header is missing, so the caller retries until it arrives instead of
    /// <see cref="StoreSnapshot"/> failing after the gap block's state is downloaded.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The sync pivot is itself a gap block, so the header its snapshot needs is above the pivot.
    /// </exception>
    public XdcBlockHeader[]? GetGapBlocks(XdcBlockHeader pivotHeader)
    {
        if (stateSyncSnapshotManager.GetGapBlocks(pivotHeader) is not { } gapBlockHeaders)
            return null;

        foreach (XdcBlockHeader gapBlockHeader in gapBlockHeaders)
        {
            if (gapBlockHeader.Number == pivotHeader.Number)
                throw new InvalidOperationException(
                    $"Sync pivot {pivotHeader.Number} is a subnet gap block, whose snapshot needs the header after it. Use a sync pivot that is not a gap block.");

            if (blockTree.FindHeader(gapBlockHeader.Number + 1) is null)
                return null;
        }

        return gapBlockHeaders;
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
        if (gapBlockHeader.Hash is not { } gapBlockHash
            || blockTree.FindHeader(gapBlockHeader.Number + 1) is not XdcSubnetBlockHeader gapPlusOneHeader
            || gapPlusOneHeader.ParentHash != gapBlockHash
            || gapPlusOneHeader.NextValidatorsAddress is not { } headerCandidates
            || gapPlusOneHeader.PenaltiesAddress is not { } penalties)
            throw new InvalidOperationException(
                $"Cannot store the subnet snapshot for gap block {gapBlockHeader.Number}: the header after it is missing or malformed.");

        Address[] candidates = masternodeVotingContract.GetCandidatesByStake(gapBlockHeader);
        if (!candidates.ListsAreEqual(headerCandidates))
            throw new InvalidOperationException(
                $"Cannot store the subnet snapshot for gap block {gapBlockHeader.Number}: the candidates in its state differ from the header after it.");

        snapshotManager.StoreSnapshot(new SubnetSnapshot(gapBlockHeader.Number, gapBlockHash, candidates, [.. penalties]));
    }
}
