// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc;

/// <summary>
/// Stores subnet gap block snapshots during state sync from the header that follows the gap block, so no gap block
/// state is downloaded.
/// </summary>
/// <remarks>
/// A subnet snapshot also holds the next epoch's penalties, which recomputing would take the signing transactions of
/// blocks below the sync pivot, whose bodies are not downloaded yet. The gap+1 header carries the snapshot's
/// candidates and penalties verbatim, as XDC-Subnet's <c>Prepare</c> and <see cref="XdcSubnetBlockProducer"/> copy
/// them, and <see cref="XdcSubnetSealValidator"/> checks it against the snapshot, so it holds the agreed values.
/// The seal validator compares the candidates only as a set, so their order, which decides the masternodes when there
/// are more candidates than the limit, is trusted from the header.
/// </remarks>
internal sealed class SubnetStateSyncSnapshotManager(
    IXdcStateSyncSnapshotManager stateSyncSnapshotManager,
    IBlockTree blockTree,
    ISnapshotManager snapshotManager) : IXdcStateSyncSnapshotManager
{
    /// <inheritdoc/>
    /// <remarks>
    /// Stores each gap block's snapshot as soon as its headers are available, so no gap block is returned. Returns
    /// <c>null</c> while a gap+1 header is missing, so the caller retries until it arrives.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The sync pivot is itself a gap block, so the header its snapshot is built from is above the pivot.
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

            if (blockTree.FindHeader(gapBlockHeader.Number + 1) is not { } gapPlusOneHeader)
                return null;

            StoreSnapshot(gapBlockHeader, gapPlusOneHeader);
        }

        return [];
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">
    /// The gap+1 header is not in the block tree, does not follow the gap block, or holds candidates or penalties that
    /// are not a list of addresses.
    /// </exception>
    public void StoreSnapshot(XdcBlockHeader gapBlockHeader) =>
        StoreSnapshot(gapBlockHeader, blockTree.FindHeader(gapBlockHeader.Number + 1));

    private void StoreSnapshot(XdcBlockHeader gapBlockHeader, BlockHeader? gapPlusOneHeader)
    {
        if (gapBlockHeader.Hash is not { } gapBlockHash
            || gapPlusOneHeader is not XdcSubnetBlockHeader subnetGapPlusOneHeader
            || subnetGapPlusOneHeader.ParentHash != gapBlockHash
            || subnetGapPlusOneHeader.NextValidatorsAddress is not { } candidates
            || subnetGapPlusOneHeader.PenaltiesAddress is not { } penalties)
            throw new InvalidOperationException(
                $"Cannot store the subnet snapshot for gap block {gapBlockHeader.Number}: the header after it is missing or malformed.");

        snapshotManager.StoreSnapshot(new SubnetSnapshot(gapBlockHeader.Number, gapBlockHash, [.. candidates], [.. penalties]));
    }
}
