// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.History;
using Nethermind.State;
using Nethermind.Synchronization;

namespace Nethermind.JsonRpc.Modules.Eth;

public sealed class EthCapabilitiesProvider(
    IReadOnlyBlockTree blockTree,
    IStateBoundary stateBoundary,
    ISyncConfig syncConfig,
    IReceiptConfig receiptConfig,
    IReceiptStorage receiptStorage,
    ISyncPointers syncPointers,
    IHistoryConfig historyConfig,
    IHistoryPruner historyPruner) : IEthCapabilitiesProvider
{
    private static readonly ResourceAvailability Disabled = new(true);

    public EthCapabilities GetCapabilities()
    {
        BlockHeader? head = blockTree.Head?.Header;
        if (head is null)
        {
            return new EthCapabilities(new ChainHead(0, Keccak.Zero), Disabled, Disabled, Disabled, Disabled);
        }

        bool fastSyncing = syncConfig.FastSync;
        ulong pivot = syncConfig.PivotNumber;
        ulong bodiesBarrier = pivot == 0ul ? 0ul : Math.Min(pivot, syncConfig.AncientBodiesBarrier);
        ulong receiptsBarrier = pivot == 0ul ? 0ul : Math.Min(pivot, Math.Max(syncConfig.AncientBodiesBarrier, syncConfig.AncientReceiptsBarrier));

        // Barriers are the eventual floor; before the descending pointer is set we have nothing.
        bool bodiesDownloaded = IsDescendingResourceDownloaded(fastSyncing, pivot, syncConfig.DownloadBodiesInFastSync, syncPointers.LowestInsertedBodyNumber);
        bool receiptsDownloaded = bodiesDownloaded && IsDescendingResourceDownloaded(fastSyncing, pivot, syncConfig.DownloadReceiptsInFastSync, syncPointers.LowestInsertedReceiptBlockNumber);

        ulong historyFloor = historyPruner.OldestBlockHeader?.Number ?? 0ul;
        DeleteStrategy? historyWindow = BuildWindow(
            historyConfig.Pruning == PruningModes.Rolling ? historyPruner.GetRetentionBlocks(historyPruner.RetentionEpochs) : 0UL);

        ulong lowestReceipt = Math.Max(syncPointers.LowestInsertedReceiptBlockNumber ?? 0ul, receiptsBarrier);
        ulong lowestBody = Math.Max(syncPointers.LowestInsertedBodyNumber ?? 0ul, bodiesBarrier);
        ulong lowestBlock = Math.Max(blockTree.LowestInsertedHeader?.Number ?? 0ul, lowestBody);

        ResourceAvailability state = BuildState(head, fastSyncing);
        ResourceAvailability storedReceipts = BuildResource(receiptsDownloaded && receiptConfig.StoreReceipts, Math.Max(lowestReceipt, historyFloor), historyWindow);

        return new EthCapabilities(
            Head: new ChainHead(head.Number, head.Hash!),
            State: state,
            Receipts: LimitToTxIndex(storedReceipts, head.Number),
            Blocks: BuildResource(blockTree.BestSuggestedHeader is not null && bodiesDownloaded, Math.Max(lowestBlock, historyFloor), historyWindow),
            Stateproofs: state)
        { Logs = storedReceipts };
    }

    /// <summary>Narrows stored receipts to the blocks whose transactions can still be found by hash.</summary>
    /// <remarks>
    /// A lookup by hash needs the receipt and the index entry, so the result starts at the higher of the two floors
    /// and keeps the shorter of the two windows. The index starts at the higher of what the current
    /// <see cref="IReceiptConfig.TxLookupLimit"/> keeps and what the storage recorded as no longer indexed: entries
    /// removed under an earlier, lower limit are not restored when the limit is raised or set to 0.
    /// </remarks>
    private ResourceAvailability LimitToTxIndex(ResourceAvailability storedReceipts, ulong headNumber)
    {
        if (storedReceipts.Disabled) return storedReceipts;

        ulong txLookupLimit = receiptConfig.TxLookupLimit ?? 0ul;
        // The index is not written at all.
        if (txLookupLimit == ulong.MaxValue) return Disabled;

        ulong oldestIndexed = receiptStorage.LowestIndexedTxBlockNumber;
        if (txLookupLimit != 0ul)
        {
            // Blocks are indexed while within the limit of the best known block, which the head can trail during sync.
            ulong newest = Math.Max(headNumber, blockTree.BestSuggestedHeader?.Number ?? 0ul);
            oldestIndexed = Math.Max(oldestIndexed, newest.SaturatingSub(txLookupLimit - 1));
        }

        if (oldestIndexed > headNumber) return Disabled;

        ulong oldest = Math.Max(oldestIndexed, storedReceipts.OldestBlock ?? 0ul);
        // Without a limit nothing leaves the index, so only the history window applies.
        if (txLookupLimit == 0ul) return storedReceipts with { OldestBlock = oldest };

        // The window is reported even while the other floor is higher: entries start to leave once the head passes it.
        ulong window = storedReceipts.DeleteStrategy is { } history ? Math.Min(history.RetentionBlocks, txLookupLimit) : txLookupLimit;
        return new ResourceAvailability(Disabled: false, oldest, BuildWindow(window));
    }

    private ResourceAvailability BuildState(BlockHeader head, bool fastSyncing)
    {
        ulong? oldestStateBlock = stateBoundary.OldestStateBlock;
        // During fast sync, state isn't queryable until StateSyncRunner writes the pivot floor.
        if (fastSyncing && oldestStateBlock is null) return Disabled;

        ulong stateFloor = oldestStateBlock ?? 0UL;
        if (stateBoundary.RetentionWindowBlocks is not { } retention)
            return new ResourceAvailability(Disabled: false, OldestBlock: stateFloor, DeleteStrategy: null);

        ulong windowOldest = head.Number.SaturatingSub(retention);
        ulong stateOldest = Math.Max(stateFloor, windowOldest);
        // Emit the window only when it's the binding constraint, and report the configured
        // retention so the value stays accurate before head reaches it.
        DeleteStrategy? window = windowOldest >= stateFloor ? BuildWindow(retention) : null;
        return new ResourceAvailability(Disabled: false, OldestBlock: stateOldest, DeleteStrategy: window);
    }

    private static bool IsDescendingResourceDownloaded(bool fastSyncing, ulong pivot, bool downloadInFastSync, ulong? pointer) =>
        !fastSyncing || (downloadInFastSync && (pivot == 0ul || pointer is not null));

    private static ResourceAvailability BuildResource(bool enabled, ulong oldestBlock, DeleteStrategy? deleteStrategy) =>
        enabled ? new ResourceAvailability(false, oldestBlock, deleteStrategy) : Disabled;

    private static DeleteStrategy? BuildWindow(ulong retentionBlocks) =>
        retentionBlocks > 0 ? new DeleteStrategy("window", retentionBlocks) : null;
}
