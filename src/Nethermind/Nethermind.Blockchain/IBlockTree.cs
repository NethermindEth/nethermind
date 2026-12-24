// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Visitors;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Blockchain
{
    public interface IBlockTree : IBlockFinder
    {
        /// <summary>
        /// Network ID that identifies the chain among the public and private chains (different IDs for mainnet, ETH classic, etc.)
        /// </summary>
        ulong NetworkId { get; }

        /// <summary>
        /// Additional identifier of the chain to mitigate risks described in 155
        /// </summary>
        ulong ChainId { get; }

        /// <summary>
        /// Genesis block or <value>null</value> if genesis has not been processed yet
        /// </summary>
        BlockHeader? Genesis { get; }

        /// <summary>
        /// Best header that has been suggested for processing
        /// </summary>
        BlockHeader? BestSuggestedHeader { get; }

        /// <summary>
        /// Best block that has been suggested for processing
        /// </summary>
        Block? BestSuggestedBody { get; }

        BlockHeader? BestSuggestedBeaconHeader { get; }

        /// <summary>
        /// Lowest header added in reverse fast sync insert
        /// </summary>
        BlockHeader? LowestInsertedHeader { get; set; }

        /// <summary>Whether a sync pivot stored by an earlier run was loaded and turned the enabled pivot updater off.</summary>
        bool StoredPivotDisabledUpdater => false;

        /// <summary>
        /// Lowest header number added in reverse beacon sync insert. Used to determine if BeaconHeaderSync is completed.
        /// </summary>
        BlockHeader? LowestInsertedBeaconHeader { get; set; }

        /// <summary>
        /// Best downloaded block number (highest number of chain level on the chain)
        /// </summary>
        ulong BestKnownNumber { get; }

        ulong BestKnownBeaconNumber { get; }

        /// <summary>
        /// Inserts a disconnected block header (without body)
        /// </summary>
        /// <param name="header">Header to add</param>
        /// <param name="totalDifficulty">The header's total difficulty when known; <c>null</c> to calculate it from the
        /// parent unless <see cref="BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded"/> is set.</param>
        /// <param name="headerOptions"></param>
        /// <returns>Result of the operation, eg. Added, AlreadyKnown, etc.</returns>
        AddBlockResult Insert(BlockHeader header, UInt256? totalDifficulty, BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None);

        /// <summary>
        /// Inserts a disconnected batched block header (without body)
        /// </summary>
        /// <param name="headers">Header batch to add</param>
        /// <param name="totalDifficulties">The total difficulty of each header in <paramref name="headers"/>; <c>null</c> when unknown.</param>
        /// <param name="headerOptions"></param>
        /// <returns>Result of the operation, eg. Added, AlreadyKnown, etc.</returns>
        /// <exception cref="BlockTreeNotReadyException">The tree temporarily cannot accept headers; retry after it becomes available.</exception>
        /// <remarks>
        /// Headers sync inserts headers from the pivot downwards, before their parents are known, so the tree cannot
        /// calculate their total difficulty. The caller derives each one from the pivot's total difficulty with its
        /// <c>ITotalDifficultyStrategy</c>, which the block tree does not have.
        /// </remarks>
        void BulkInsertHeader(IReadOnlyList<BlockHeader> headers, ReadOnlySpan<UInt256?> totalDifficulties, BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None);

        /// <summary>
        /// Inserts a disconnected block body (not for processing).
        /// </summary>
        /// <param name="block">Block to add</param>
        /// <returns>Result of the operation, eg. Added, AlreadyKnown, etc.</returns>
        AddBlockResult Insert(Block block, BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None,
            BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None, WriteFlags bodiesWriteFlags = WriteFlags.None);

        /// <summary>
        /// Inserts a disconnected block (not for processing) made of <paramref name="header"/> and an encoded body,
        /// as <see cref="Insert(Block, BlockTreeInsertBlockOptions, BlockTreeInsertHeaderOptions, WriteFlags)"/> does.
        /// </summary>
        /// <param name="body">The encoded body with its sequence prefix, as a block bodies message carries it.</param>
        /// <remarks>The body is stored as it is. No block access list is stored, as a block body does not carry one.</remarks>
        AddBlockResult Insert(BlockHeader header, ReadOnlySpan<byte> body, BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None,
            BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None, WriteFlags bodiesWriteFlags = WriteFlags.None);

        /// <summary>Writes the persisted head pointer without moving the live head.</summary>
        void UpdateHeadBlock(Hash256 blockHash);

        /// <summary>
        /// Rewinds the canonical head to <paramref name="blockHash"/>.
        /// </summary>
        /// <remarks>
        /// Requires a canonical target at or below the current head. Retains block bodies and state,
        /// clears canonical markers above the target, and resets the best-suggested pointers.
        /// The caller must check state availability before rewinding.
        /// The default implementation returns false.
        /// </remarks>
        /// <returns>Whether the head could be rewound.</returns>
        bool TryRewindHead(Hash256 blockHash) => false;

        void NewOldestBlock(ulong oldestBlock);

        /// <summary>
        /// Suggests block for inclusion in the block tree.
        /// </summary>
        /// <param name="block">Block to be included</param>
        /// <param name="options">Options for suggesting block, whether a block should be processed or just added to the store.</param>
        /// <returns>Result of the operation, eg. Added, AlreadyKnown, etc.</returns>
        AddBlockResult SuggestBlock(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess);

        /// <summary>
        /// Suggests block for inclusion in the block tree. Wait for DB unlock if needed.
        /// </summary>
        /// <param name="block">Block to be included</param>
        /// <param name="options">Options for suggesting block, whether a block should be processed or just added to the store.</param>
        /// <returns>Result of the operation, eg. Added, AlreadyKnown, etc.</returns>
        ValueTask<AddBlockResult> SuggestBlockAsync(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess);

        /// <summary>
        /// Suggests a block header (without body)
        /// </summary>
        /// <param name="header">Header to add</param>
        /// <returns>Result of the operation, eg. Added, AlreadyKnown, etc.</returns>
        AddBlockResult SuggestHeader(BlockHeader header);

        /// <summary>
        /// Checks if the block was downloaded and the block RLP is in the DB
        /// </summary>
        /// <param name="number">Number of the block to check (needed for faster lookup)</param>
        /// <param name="blockHash">Hash of the block to check</param>
        /// <returns><value>True</value> if known, otherwise <value>False</value></returns>
        bool IsKnownBlock(ulong number, Hash256 blockHash);

        /// <summary>
        /// Checks if beacon block was inserted and the block RLP is in the DB
        /// </summary>
        /// <param name="number">Number of the block to check (needed for faster lookup)</param>
        /// <param name="blockHash">Hash of the block to check</param>
        /// <returns><value>True</value> if known, otherwise <value>False</value></returns>
        bool IsKnownBeaconBlock(ulong number, Hash256 blockHash);

        /// <summary>
        /// Checks if the state changes of the block can be found in the state tree.
        /// </summary>
        /// <param name="number">Number of the block to check (needed for faster lookup)</param>
        /// <param name="blockHash">Hash of the block to check</param>
        /// <returns><value>True</value> if processed, otherwise <value>False</value></returns>
        bool WasProcessed(ulong number, Hash256 blockHash);

        /// <summary>
        /// Reorgs the main chain to <paramref name="newHead"/>: walks back from it to the current main chain
        /// building the branch of headers, marks them as processed, moves the head, and updates all chain levels.
        /// </summary>
        /// <remarks>
        /// Only headers are walked, and the full blocks needed for events/storage are loaded one at a time, so peak
        /// memory stays bounded regardless of reorg depth. Callers that already hold the blocks (e.g. just processed
        /// or downloaded them) should pass them via <paramref name="preloadedBlocks"/> to avoid re-reading from the
        /// store; callers that would only re-read from the store (e.g. FCU) should leave it null.
        /// </remarks>
        /// <param name="newHead">The block header that will become the new chain head.</param>
        /// <param name="wereProcessed">Whether the branch blocks have been processed (full sync) or not (fast sync).</param>
        /// <param name="forceUpdateHeadBlock">Force updating <seealso cref="IBlockFinder.Head"/> regardless of <see cref="Block.TotalDifficulty"/>.</param>
        /// <param name="preloadedBlocks">Optional blocks the caller already holds, used as a hash→block cache during the walk.</param>
        /// <returns><value>True</value> if the chain was updated; <value>False</value> if a predecessor is missing or debug maintenance overlaps the update; neither refusal mutates the chain.</returns>
        bool TryUpdateMainChain(BlockHeader newHead, bool wereProcessed, bool forceUpdateHeadBlock = false, params ReadOnlySpan<Block> preloadedBlocks);

        void MarkChainAsProcessed(IReadOnlyList<Block> blocks);

        bool CanAcceptNewBlocks { get; }

        Task Accept(IBlockTreeVisitor blockTreeVisitor, CancellationToken cancellationToken);

        ChainLevelInfo? FindLevel(ulong number);

        BlockInfo? FindCanonicalBlockInfo(ulong blockNumber);

        Hash256? FindHash(ulong blockNumber);

        IOwnedReadOnlyList<BlockHeader> FindHeaders(Hash256 hash, int numberOfBlocks, int skip, bool reverse);

        void DeleteInvalidBlock(Block invalidBlock);

        void DeleteBranchWithoutBadBlockReport(BlockHeader branchRoot);

        /// <summary>
        /// Records <paramref name="badBlock"/> as invalid without altering the canonical chain.
        /// </summary>
        /// <remarks>
        /// Stores the block in the bad-block store (surfaced by <c>debug_getBadBlocks</c>) and the
        /// in-memory invalid-block cache. Use for blocks rejected in stages that run before block
        /// insertion (e.g. hash, orphan, or suggested-block validation in <c>NewPayloadHandler</c>),
        /// where <see cref="DeleteInvalidBlock"/> is inappropriate because it would also reset
        /// <c>BestSuggested*</c> and delete from the block store.
        /// </remarks>
        void ReportBadBlock(Block badBlock);

        /// <summary>Deletes every stored block in <c>[fromInclusive, toExclusive)</c> in one operation, whatever
        /// their hashes and whether or not a chain level lists them.</summary>
        void DeleteOldBlockRange(ulong fromInclusive, ulong toExclusive);

        /// <summary>Drops many ranges in one call, so the block store can invalidate its hash-keyed cache once
        /// instead of once per range. The default loops <see cref="DeleteOldBlockRange"/>.</summary>
        void DeleteOldBlockRanges(IReadOnlyList<(ulong FromInclusive, ulong ToExclusive)> ranges)
        {
            foreach ((ulong fromInclusive, ulong toExclusive) in ranges) DeleteOldBlockRange(fromInclusive, toExclusive);
        }

        /// <summary>Drops one old block's body, for a caller keeping some of the heights in a range it is reclaiming.
        /// </summary>
        void DeleteOldBlock(ulong blockNumber, Hash256 blockHash);

        void ForkChoiceUpdated(Hash256? finalizedBlockHash, Hash256? safeBlockBlockHash);

        /// <summary>
        /// Block number of the most recent finalized block; 0 if none.
        /// </summary>
        ulong LastFinalizedBlockLevel { get; }

        /// <summary>
        /// Fires when <see cref="ForkChoiceUpdated"/> advances <see cref="IBlockFinder.FinalizedHash"/>
        /// to a new block (and the corresponding header is locally available).
        /// </summary>
        event EventHandler<FinalizeEventArgs> BlocksFinalized;

        event EventHandler<BlockEventArgs> NewBestSuggestedBlock;
        event EventHandler<BlockEventArgs> NewSuggestedBlock;

        /// <summary>
        /// A block is marked as canon
        /// </summary>
        event EventHandler<BlockReplacementEventArgs> BlockAddedToMain;

        /// <summary>
        /// A block left the canonical chain without a block at its number replacing it, because the head moved
        /// to a lower block (a rewind or a reorg onto a shorter branch).
        /// </summary>
        /// <remarks>Raised from the tip down, before the <see cref="BlockAddedToMain"/> events of the same update.</remarks>
        event EventHandler<BlockHeaderEventArgs> BlockRemovedFromMain { add { } remove { } }

        /// <summary>
        /// A block is now set as head
        /// </summary>
        event EventHandler<BlockEventArgs> NewHeadBlock;

        /// <summary>
        /// A branch is now set as canon. This is different from `BlockAddedToMain` as it is fired only once for the
        /// the whole branch.
        /// </summary>
        event EventHandler<OnUpdateMainChainArgs> OnUpdateMainChain;
        event EventHandler<ForkChoiceUpdateEventArgs> OnForkChoiceUpdated;

        /// <summary>Maximum difference between the last and first levels in a deletion slice; the inclusive level count is this value plus one.</summary>
        const ulong MaxDeletionSpan = 50_000;

        /// <summary>Deletes the requested chain levels and updates the head if necessary.</summary>
        /// <remarks>
        /// Callers must coordinate synchronization and preserve external body, receipt and block-access-list progress;
        /// this operation clears only deleted execution and beacon header pointers.
        /// </remarks>
        /// <exception cref="ArgumentException">The range does not satisfy the slice position rules.</exception>
        /// <exception cref="InvalidOperationException">Chain maintenance overlaps the deletion or the replacement head block is unavailable.</exception>
        int DeleteChainSlice(in ulong startNumber, ulong? endNumber = null, bool force = false);

        bool IsBetterThanHead(BlockHeader? header);

        void UpdateBeaconMainChain(IReadOnlyList<BlockInfo>? blockInfos, ulong clearBeaconMainChainStartPoint);

        void RecalculateTreeLevels();

        /// <summary>
        /// Sync pivot is mainly concerned with old blocks and receipts.
        /// After sync pivot, blocks and headers should be continuous.
        /// Sync pivot should be guaranteed to be a finalized block, code should not need to be concerned of consensus
        /// for blocks before sync pivot.
        /// Before sync pivot, there is no guarantee that blocks and receipts are available or continuous.
        /// </summary>
        (ulong BlockNumber, Hash256? BlockHash) SyncPivot { get; set; }

        /// <summary>
        /// Replaces <see cref="SyncPivot"/> and discards the header sync progress of the old pivot: the pivot and the
        /// cleared <see cref="LowestInsertedHeader"/> are written in one metadata batch, and the best suggested and best
        /// known pointers move back to the head.
        /// </summary>
        /// <exception cref="NotSupportedException">The implementation does not support atomic pivot replacement.</exception>
        void ReplaceSyncPivot((ulong BlockNumber, Hash256 BlockHash) pivot) =>
            throw new NotSupportedException("This block tree does not support atomic pivot replacement.");

        /// <summary>Publishes the served-history floor surfaced by <see cref="IBlockFinder.LowestServedBlock"/>.
        /// A no-op everywhere except the live tree - read-only and overlay trees never own the floor.</summary>
        void UpdateLowestServedBlock(ulong lowestServed) { }

        public readonly struct ForkChoiceUpdateEventArgs(Block? head, ulong safe, ulong finalized)
        {
            public Block? Head => head;
            public ulong Safe => safe;
            public ulong Finalized => finalized;
        }
    }
}
