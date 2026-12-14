// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.ForkChoice;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.InvalidChainTracker;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Blocks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Merge.Plugin.Synchronization
{
    public class MergeBlockDownloader(
        IBeaconPivot beaconPivot,
        IBlockTree blockTree,
        IBlockInfoSkipList blockInfoSkipList,
        ISuggestedBlockComparer suggestedBlockComparer,
        IBlockValidator blockValidator,
        ISyncReport syncReport,
        IReceiptStorage receiptStorage,
        ISpecProvider specProvider,
        IBetterPeerStrategy betterPeerStrategy,
        IFullStateFinder fullStateFinder,
        IForwardHeaderProvider forwardHeaderProvider,
        ISyncPeerPool syncPeerPool,
        IReceiptsRecovery receiptsRecovery,
        IBlockProcessingQueue blockProcessingQueue,
        ISyncConfig syncConfig,
        IBlocksConfig blocksConfig,
        BlockAccessListServingWindow balServingWindow,
        IBlockAccessListStore balStore,
        IInvalidChainTracker invalidChainTracker,
        IBlockAdmissionDelay admissionDelay,
        ILogManager logManager,
        FinalizedBlockAccessListPolicy? finalizedBalPolicy = null)
        : BlockDownloader(
            blockTree,
            blockInfoSkipList,
            suggestedBlockComparer,
            blockValidator,
            syncReport,
            receiptStorage,
            specProvider,
            betterPeerStrategy,
            fullStateFinder,
            forwardHeaderProvider,
            syncPeerPool,
            receiptsRecovery,
            blockProcessingQueue,
            syncConfig,
            balServingWindow,
            admissionDelay,
            logManager)
    {
        private readonly IBlockTree _blockTree = blockTree;
        private readonly IBlockProcessingQueue _blockProcessingQueue = blockProcessingQueue;
        private readonly ILogger _logger = logManager.GetClassLogger<MergeBlockDownloader>();
        private readonly bool _executionUsesAccessLists = BlockAccessListRecoveryStep.ExecutionUsesAccessLists(blocksConfig);
        private readonly BlockAccessListServingWindow _balServingWindow = balServingWindow;

        /// <inheritdoc/>
        /// <remarks>
        /// <c>engine_newPayload</c> stores the bodies of beacon blocks at or above the beacon pivot, while beacon headers sync
        /// fills the levels below it with headers only, so the block store is read only for levels marked as having a beacon body.
        /// </remarks>
        protected override Block? FindLocalBlock(BlockHeader header) =>
            beaconPivot.BeaconPivotExists()
            && header.Number >= beaconPivot.PivotNumber
            && header.Hash is { } hash
            && _blockTree.GetInfo(header.Number, hash).Info is { IsBeaconBody: true }
                ? _blockTree.FindBlock(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing, header.Number)
                : null;

        /// <inheritdoc/>
        protected override bool RecordsInvalidBlockBodies => true;

        /// <inheritdoc/>
        /// <remarks>
        /// Recorded as <c>engine_newPayload</c> records an invalid block, so forkchoice updates to it or its descendants are
        /// answered invalid, and linked to its parent as a suggested block is, so that a parent that fails later moves the
        /// last valid hash back. The parent is the last valid hash only once it is executed or queued for execution; a
        /// parent that sync only inserts leaves the last valid hash unknown until a later pass finds it executed. A block
        /// the tracker already knows as invalid is otherwise left as it is.
        /// </remarks>
        protected override void OnInvalidBlockBody(BlockHeader header)
        {
            Hash256 parent = header.ParentHash!;
            bool parentExecuted = !_blockProcessingQueue.WaitUntilRemovedAsync(parent).ConsumeIsCompleted()
                                  || _blockTree.WasProcessed(header.Number - 1, parent);
            if (invalidChainTracker.IsOnKnownInvalidChain(header.Hash!, out Hash256? lastValidHash)
                && (lastValidHash is not null || !parentExecuted)) return;

            invalidChainTracker.OnInvalidBlock(header.Hash!, parent, parentExecuted);
            invalidChainTracker.SetChildParent(header.Hash!, parent);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A block that executes also takes its list when parallel execution or read warming uses it, as a block from
        /// <c>engine_newPayload</c> does. Such a block executes without the list when peers do not serve it. Below the serving
        /// window of the best known header, peers may have pruned the list, so the block does not wait for retries that fail.
        /// </remarks>
        protected override bool ShouldDownloadAccessList(BlockHeader header, bool shouldProcess) =>
            base.ShouldDownloadAccessList(header, shouldProcess)
            || (shouldProcess && _executionUsesAccessLists && _balServingWindow.Contains(header.Number, ulong.MaxValue))
            || finalizedBalPolicy?.CanReconstruct(header) == true;

        /// <inheritdoc/>
        /// <remarks><c>engine_newPayload</c> stores the list of a beacon body, which full sync then takes from the block store.</remarks>
        protected override bool IsAccessListStored(BlockHeader header) =>
            header.BlockAccessListHash is not null && balStore.Exists(header.Number, header.Hash!);

        protected override bool ShouldDownloadReceipts(BlockHeader header, bool shouldProcess, bool requested) =>
            base.ShouldDownloadReceipts(header, shouldProcess, requested)
            || (shouldProcess && header.HasTransactions && finalizedBalPolicy?.CanReconstruct(header) == true);

        protected override BlockTreeSuggestOptions GetSuggestOption(bool shouldProcess, Block currentBlock)
        {
            BlockTreeSuggestOptions suggestOptions = base.GetSuggestOption(shouldProcess, currentBlock);

            bool isKnownBeaconBlock = _blockTree.IsKnownBeaconBlock(currentBlock.Number, currentBlock.GetOrCalculateHash());
            if (_logger.IsTrace) _logger.Trace($"Current block {currentBlock}, BeaconPivot: {beaconPivot.PivotNumber}, IsKnownBeaconBlock: {isKnownBeaconBlock}");

            if (isKnownBeaconBlock)
            {
                suggestOptions |= BlockTreeSuggestOptions.FillBeaconBlock;
            }

            if (_logger.IsTrace)
                _logger.Trace(
                    $"MergeBlockDownloader - SuggestBlock {currentBlock}, IsKnownBeaconBlock {isKnownBeaconBlock} ShouldProcess: {shouldProcess}");
            return suggestOptions;
        }
    }
}
