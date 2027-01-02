// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Visitors;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;

namespace Nethermind.Blockchain
{
    /// <summary>
    /// Safe to be reused for all classes reading the same wrapped block tree.
    /// </summary>
    public class ReadOnlyBlockTree(IBlockTree wrapped) : IReadOnlyBlockTree, IStackIndependentBlockhashLookup
    {
        bool IStackIndependentBlockhashLookup.IsStackIndependent => GetType() == typeof(ReadOnlyBlockTree) && IStackIndependentBlockhashLookup.Declares(_wrapped);

        private readonly IBlockTree _wrapped = wrapped;

        public ulong NetworkId => _wrapped.NetworkId;
        public ulong ChainId => _wrapped.ChainId;
        public BlockHeader? Genesis => _wrapped.Genesis;
        public BlockHeader? BestSuggestedHeader => _wrapped.BestSuggestedHeader;
        public BlockHeader? BestSuggestedBeaconHeader => _wrapped.BestSuggestedBeaconHeader;
        public BlockHeader? LowestInsertedHeader
        {
            get => _wrapped.LowestInsertedHeader;
            set { }
        }

        public BlockHeader? LowestInsertedBeaconHeader
        {
            get => _wrapped.LowestInsertedBeaconHeader;
            set => _wrapped.LowestInsertedBeaconHeader = value;
        }

        public Block? BestSuggestedBody => _wrapped.BestSuggestedBody;
        public ulong BestKnownNumber => _wrapped.BestKnownNumber;
        public ulong BestKnownBeaconNumber => _wrapped.BestKnownBeaconNumber;
        public Block? Head => _wrapped.Head;
        public void MarkChainAsProcessed(IReadOnlyList<Block> blocks) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(MarkChainAsProcessed)} calls");
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => _wrapped.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => _wrapped.GetTotalDifficulty(header);
        public bool CanAcceptNewBlocks { get; } = false;

        public Task Accept(IBlockTreeVisitor blockTreeVisitor, CancellationToken cancellationToken)
            => _wrapped.Accept(blockTreeVisitor, cancellationToken);

        public ChainLevelInfo? FindLevel(ulong number) => _wrapped.FindLevel(number);
        public BlockInfo? FindCanonicalBlockInfo(ulong blockNumber) => _wrapped.FindCanonicalBlockInfo(blockNumber);

        public void BulkInsertHeader(IReadOnlyList<BlockHeader> headers, ReadOnlySpan<UInt256?> totalDifficulties,
            BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None) =>
            throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(Insert)} calls");

        public AddBlockResult Insert(Block block, BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None, BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None, WriteFlags blockWriteFlags = WriteFlags.None) =>
            throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(Insert)} calls");

        public AddBlockResult Insert(BlockHeader header, ReadOnlySpan<byte> body, BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None, BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None, WriteFlags bodiesWriteFlags = WriteFlags.None) =>
            throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(Insert)} calls");

        public void Insert(IEnumerable<Block> blocks) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(Insert)} calls");

        // hacky while there is not special tree for RPC
        public void UpdateHeadBlock(Hash256 blockHash) =>
            _wrapped.UpdateHeadBlock(blockHash);

        /// <inheritdoc/>
        public bool TryRewindHead(Hash256 blockHash) =>
            throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(TryRewindHead)} calls");

        public AddBlockResult SuggestBlock(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(SuggestBlock)} calls");

        public ValueTask<AddBlockResult> SuggestBlockAsync(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(SuggestBlockAsync)} calls");

        public AddBlockResult Insert(BlockHeader header, UInt256? totalDifficulty, BlockTreeInsertHeaderOptions headerOptions) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(Insert)} calls");

        public AddBlockResult SuggestHeader(BlockHeader header) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(SuggestHeader)} calls");

        public Hash256? HeadHash => _wrapped.HeadHash;
        public Hash256? GenesisHash => _wrapped.GenesisHash;
        public Hash256? PendingHash => _wrapped.PendingHash;
        public Hash256? FinalizedHash => _wrapped.FinalizedHash;
        public Hash256? SafeHash => _wrapped.SafeHash;
        public ulong LastFinalizedBlockLevel => _wrapped.LastFinalizedBlockLevel;

        public event EventHandler<FinalizeEventArgs> BlocksFinalized
        {
            add { }
            remove { }
        }

        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => _wrapped.FindBlock(blockHash, options, blockNumber);

        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => _wrapped.HasBlock(blockNumber, blockHash);

        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => _wrapped.FindHeader(blockHash, options, blockNumber: blockNumber);

        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => _wrapped.FindHeader(blockNumber, options);

        public BlockHeader? FindCanonicalHeaderIfBloomMatches(ulong blockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, out bool found) =>
            _wrapped.FindCanonicalHeaderIfBloomMatches(blockNumber, bloomMatches, out found);

        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            _wrapped.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);

        public void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            _wrapped.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => _wrapped.FindBlockHash(blockNumber);

        public bool IsMainChain(BlockHeader blockHeader) => _wrapped.IsMainChain(blockHeader);

        public Hash256? FindHash(ulong blockNumber) => _wrapped.FindHash(blockNumber);

        public IOwnedReadOnlyList<BlockHeader> FindHeaders(Hash256 hash, int numberOfBlocks, int skip, bool reverse) => _wrapped.FindHeaders(hash, numberOfBlocks, skip, reverse);

        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) => _wrapped.FindBlock(blockNumber, options);

        public void DeleteInvalidBlock(Block invalidBlock) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(DeleteInvalidBlock)} calls");

        public void DeleteBranchWithoutBadBlockReport(BlockHeader branchRoot) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(DeleteBranchWithoutBadBlockReport)} calls");

        public void ReportBadBlock(Block badBlock) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(ReportBadBlock)} calls");

        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => _wrapped.IsMainChain(blockHash, throwOnMissingHash);

        public long CanonicalChainVersion => _wrapped.CanonicalChainVersion;

        public BlockHeader? FindBestSuggestedHeader() => _wrapped.FindBestSuggestedHeader();

        public bool IsKnownBlock(ulong number, Hash256 blockHash) => _wrapped.IsKnownBlock(number, blockHash);

        public bool IsKnownBeaconBlock(ulong number, Hash256 blockHash) => _wrapped.IsKnownBeaconBlock(number, blockHash);

        public bool WasProcessed(ulong number, Hash256 blockHash) => _wrapped.WasProcessed(number, blockHash);

        public event EventHandler<BlockEventArgs> NewBestSuggestedBlock
        {
            add { }
            remove { }
        }

        public event EventHandler<BlockEventArgs> NewSuggestedBlock
        {
            add { }
            remove { }
        }

        public event EventHandler<BlockReplacementEventArgs> BlockAddedToMain
        {
            add { }
            remove { }
        }

        public event EventHandler<BlockEventArgs> NewHeadBlock
        {
            add { }
            remove { }
        }

        public event EventHandler<OnUpdateMainChainArgs>? OnUpdateMainChain
        {
            add { }
            remove { }
        }

        event EventHandler<IBlockTree.ForkChoiceUpdateEventArgs> IBlockTree.OnForkChoiceUpdated
        {
            add { }
            remove { }
        }

        public int DeleteChainSlice(in ulong startNumber, ulong? endNumber = null, bool force = false)
        {
            ulong bestKnownNumber = BestKnownNumber;
            if (endNumber is null || endNumber == bestKnownNumber)
            {
                if (Head?.Number > 0)
                {
                    if (Head.Number < startNumber)
                    {
                        const ulong searchLimit = 2;
                        ulong endSearch = Math.Min(bestKnownNumber, startNumber + searchLimit - 1);

                        IEnumerable<BlockHeader?> GetPotentiallyCorruptedBlocks(ulong start)
                        {
                            for (ulong i = start; i <= endSearch; i++)
                            {
                                yield return _wrapped.FindHeader(i, BlockTreeLookupOptions.None);
                            }
                        }

                        if (force || GetPotentiallyCorruptedBlocks(startNumber).Any(b => b is null))
                        {
                            return _wrapped.DeleteChainSlice(startNumber, endNumber, force);
                        }

                        throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} cannot {nameof(DeleteChainSlice)} if searched blocks [{startNumber}, {endSearch}] are not corrupted.");
                    }

                    throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} cannot {nameof(DeleteChainSlice)} if {nameof(startNumber)} is not past {nameof(Head)}.");
                }

                throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} cannot {nameof(DeleteChainSlice)} if {nameof(Head)} is not past Genesis.");
            }

            throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(DeleteChainSlice)} calls with {nameof(endNumber)} other than {nameof(BestKnownNumber)} specified.");

        }

        public bool IsBetterThanHead(BlockHeader? header) => _wrapped.IsBetterThanHead(header);
        public void UpdateBeaconMainChain(IReadOnlyList<BlockInfo>? blockInfos, ulong clearBeaconMainChainStartPoint) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(UpdateBeaconMainChain)} calls");
        public void RecalculateTreeLevels() => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(RecalculateTreeLevels)} calls");
        public (ulong BlockNumber, Hash256? BlockHash) SyncPivot
        {
            get => _wrapped.SyncPivot;
            set { }
        }

        /// <inheritdoc/>
        public void ReplaceSyncPivot((ulong BlockNumber, Hash256 BlockHash) pivot) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(ReplaceSyncPivot)} calls");

        public bool TryUpdateMainChain(BlockHeader newHead, bool wereProcessed, bool forceUpdateHeadBlock = false, params ReadOnlySpan<Block> preloadedBlocks) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(TryUpdateMainChain)} calls");

        public void ForkChoiceUpdated(Hash256? finalizedBlockHash, Hash256? safeBlockBlockHash) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(ForkChoiceUpdated)} calls");

        public ulong GetLowestBlock() => _wrapped.GetLowestBlock();

        public ulong LowestServedBlock => _wrapped.LowestServedBlock;

        public void NewOldestBlock(ulong oldestBlock) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(NewOldestBlock)} calls");

        public void DeleteOldBlockRange(ulong fromInclusive, ulong toExclusive) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(DeleteOldBlockRange)} calls");

        public void DeleteOldBlock(ulong blockNumber, Hash256 blockHash) => throw new InvalidOperationException($"{nameof(ReadOnlyBlockTree)} does not expect {nameof(DeleteOldBlock)} calls");
    }
}
