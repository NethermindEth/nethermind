// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain;
using Nethermind.Xdc.Types;

namespace Nethermind.Xdc;

/// <summary>
/// Stores subnet gap block snapshots during state sync from the header that follows the gap block.
/// </summary>
/// <remarks>
/// A subnet snapshot also holds the next epoch's penalties, which recomputing would take the signing transactions of
/// blocks below the sync pivot, whose bodies are not downloaded yet. The gap+1 header carries the snapshot's
/// candidates and penalties verbatim, as XDC-Subnet's <c>Prepare</c> and <see cref="XdcSubnetBlockProducer"/> copy
/// them, and <see cref="XdcSubnetSealValidator"/> checks it against the snapshot, so it holds the agreed values.
/// </remarks>
internal sealed class SubnetStateSyncSnapshotManager(
    IXdcStateSyncSnapshotManager stateSyncSnapshotManager,
    IBlockTree blockTree,
    ISnapshotManager snapshotManager) : IXdcStateSyncSnapshotManager
{
    public XdcBlockHeader[]? GetGapBlocks(XdcBlockHeader pivotHeader) => stateSyncSnapshotManager.GetGapBlocks(pivotHeader);

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">
    /// The gap+1 header is not in the block tree, which happens when the sync pivot is itself a gap block.
    /// </exception>
    public void StoreSnapshot(XdcBlockHeader gapBlockHeader)
    {
        if (blockTree.FindHeader(gapBlockHeader.Number + 1) is not XdcSubnetBlockHeader gapPlusOneHeader
            || gapPlusOneHeader.ParentHash != gapBlockHeader.Hash)
            throw new InvalidOperationException(
                $"Cannot store the subnet snapshot for gap block {gapBlockHeader.Number}: the header after it is not available. Use a sync pivot that is not a gap block.");

        snapshotManager.StoreSnapshot(new SubnetSnapshot(
            gapBlockHeader.Number,
            gapBlockHeader.Hash!,
            [.. gapPlusOneHeader.NextValidatorsAddress ?? []],
            [.. gapPlusOneHeader.PenaltiesAddress ?? []]));
    }
}
