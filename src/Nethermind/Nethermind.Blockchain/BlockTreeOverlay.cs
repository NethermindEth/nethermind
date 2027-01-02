// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Visitors;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;

namespace Nethermind.Blockchain;

public class BlockTreeOverlay(IReadOnlyBlockTree baseTree, IBlockTree overlayTree) : IBlockTree, IStackIndependentBlockhashLookup
{
    bool IStackIndependentBlockhashLookup.IsStackIndependent =>
        GetType() == typeof(BlockTreeOverlay) && IStackIndependentBlockhashLookup.Declares(baseTree) && IStackIndependentBlockhashLookup.Declares(overlayTree);

    private readonly IBlockTree _baseTree = baseTree ?? throw new ArgumentNullException(nameof(baseTree));
    private readonly IBlockTree _overlayTree = overlayTree ?? throw new ArgumentNullException(nameof(overlayTree));

    // Cannot be called until blocktree is ready.
    public void ResetMainChain()
    {
        Block head = _baseTree.Head!;
        // BAL persistence clears fields on the block instance, so do not pass the base tree's live head.
        Block detachedHead = new(head.Header, head.Body);
        _overlayTree.TryUpdateMainChain(head.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [detachedHead]);
    }

    public ulong NetworkId => _baseTree.NetworkId;
    public ulong ChainId => _baseTree.ChainId;
    public BlockHeader? Genesis => _baseTree.Genesis;
    public BlockHeader? BestSuggestedHeader => _overlayTree.BestSuggestedHeader ?? _baseTree.BestSuggestedHeader;
    public Block? BestSuggestedBody => _overlayTree.BestSuggestedBody ?? _baseTree.BestSuggestedBody;
    public BlockHeader? BestSuggestedBeaconHeader => _overlayTree.BestSuggestedBeaconHeader ?? _baseTree.BestSuggestedBeaconHeader;
    public BlockHeader? LowestInsertedHeader
    {
        get => _overlayTree.LowestInsertedHeader ?? _baseTree.LowestInsertedHeader;
        set => _overlayTree.LowestInsertedHeader = value;
    }

    public BlockHeader? LowestInsertedBeaconHeader
    {
        get => _overlayTree.LowestInsertedBeaconHeader ?? _baseTree.LowestInsertedBeaconHeader;
        set => _overlayTree.LowestInsertedBeaconHeader = value;
    }

    public ulong BestKnownNumber => Math.Max(_overlayTree.BestKnownNumber, _baseTree.BestKnownNumber);
    public ulong BestKnownBeaconNumber => Math.Max(_overlayTree.BestKnownBeaconNumber, _baseTree.BestKnownBeaconNumber);
    public Hash256? HeadHash => _overlayTree.HeadHash ?? _baseTree.HeadHash;
    public Hash256? GenesisHash => _baseTree.GenesisHash;
    public Hash256? PendingHash => _overlayTree.PendingHash ?? _baseTree.PendingHash;
    public Hash256? FinalizedHash => _overlayTree.FinalizedHash ?? _baseTree.FinalizedHash;
    public Hash256? SafeHash => _overlayTree.SafeHash ?? _baseTree.SafeHash;

    public ulong LastFinalizedBlockLevel =>
        _overlayTree.LastFinalizedBlockLevel != 0UL ? _overlayTree.LastFinalizedBlockLevel : _baseTree.LastFinalizedBlockLevel;

    public event EventHandler<FinalizeEventArgs> BlocksFinalized
    {
        add
        {
            _baseTree.BlocksFinalized += value;
            _overlayTree.BlocksFinalized += value;
        }

        remove
        {
            _baseTree.BlocksFinalized -= value;
            _overlayTree.BlocksFinalized -= value;
        }
    }
    public Block? Head => _overlayTree.Head ?? _baseTree.Head;

    public AddBlockResult Insert(BlockHeader header, UInt256? totalDifficulty, BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None) =>
        _overlayTree.Insert(header, totalDifficulty, headerOptions);

    public void BulkInsertHeader(IReadOnlyList<BlockHeader> headers, ReadOnlySpan<UInt256?> totalDifficulties,
        BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None) =>
        _overlayTree.BulkInsertHeader(headers, totalDifficulties, headerOptions);

    public AddBlockResult Insert(Block block,
        BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None,
        BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None,
        WriteFlags bodiesWriteFlags = WriteFlags.None) =>
        _overlayTree.Insert(block, insertBlockOptions, insertHeaderOptions, bodiesWriteFlags);

    public AddBlockResult Insert(BlockHeader header, ReadOnlySpan<byte> body,
        BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None,
        BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None,
        WriteFlags bodiesWriteFlags = WriteFlags.None) =>
        _overlayTree.Insert(header, body, insertBlockOptions, insertHeaderOptions, bodiesWriteFlags);

    public void UpdateHeadBlock(Hash256 blockHash) =>
        _overlayTree.UpdateHeadBlock(blockHash);

    /// <inheritdoc/>
    public bool TryRewindHead(Hash256 blockHash) =>
        _overlayTree.TryRewindHead(blockHash);

    public AddBlockResult SuggestBlock(Block block,
        BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) =>
        _overlayTree.SuggestBlock(block, options);

    public ValueTask<AddBlockResult> SuggestBlockAsync(Block block,
        BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess) =>
        _overlayTree.SuggestBlockAsync(block, options);

    public AddBlockResult SuggestHeader(BlockHeader header) => _overlayTree.SuggestHeader(header);

    public bool IsKnownBlock(ulong number, Hash256 blockHash) => _overlayTree.IsKnownBlock(number, blockHash) || _baseTree.IsKnownBlock(number, blockHash);

    public bool IsKnownBeaconBlock(ulong number, Hash256 blockHash) => _overlayTree.IsKnownBeaconBlock(number, blockHash) || _baseTree.IsKnownBeaconBlock(number, blockHash);

    public bool WasProcessed(ulong number, Hash256 blockHash) => _overlayTree.WasProcessed(number, blockHash) || _baseTree.WasProcessed(number, blockHash);

    public bool TryUpdateMainChain(BlockHeader newHead, bool wereProcessed, bool forceUpdateHeadBlock = false, params ReadOnlySpan<Block> preloadedBlocks) =>
        _overlayTree.TryUpdateMainChain(newHead, wereProcessed, forceUpdateHeadBlock, preloadedBlocks);

    public void MarkChainAsProcessed(IReadOnlyList<Block> blocks) => _overlayTree.MarkChainAsProcessed(blocks);

    public bool CanAcceptNewBlocks => _overlayTree.CanAcceptNewBlocks;

    public Task Accept(IBlockTreeVisitor blockTreeVisitor, CancellationToken cancellationToken) => _overlayTree.Accept(blockTreeVisitor, cancellationToken);

    public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash)
    {
        (BlockInfo? Info, ChainLevelInfo? Level) overlayInfo = _overlayTree.GetInfo(number, blockHash);
        return overlayInfo.Info is not null || overlayInfo.Level is not null ? overlayInfo : _baseTree.GetInfo(number, blockHash);
    }

    public UInt256? GetTotalDifficulty(BlockHeader header) => _overlayTree.GetTotalDifficulty(header) ?? _baseTree.GetTotalDifficulty(header);

    public ChainLevelInfo? FindLevel(ulong number) => _overlayTree.FindLevel(number) ?? _baseTree.FindLevel(number);

    public BlockInfo? FindCanonicalBlockInfo(ulong blockNumber) => _overlayTree.FindCanonicalBlockInfo(blockNumber) ?? _baseTree.FindCanonicalBlockInfo(blockNumber);

    public Hash256? FindHash(ulong blockNumber) => _overlayTree.FindHash(blockNumber) ?? _baseTree.FindHash(blockNumber);

    public IOwnedReadOnlyList<BlockHeader> FindHeaders(Hash256 hash, int numberOfBlocks, int skip, bool reverse)
    {
        IOwnedReadOnlyList<BlockHeader> overlayHeaders = _overlayTree.FindHeaders(hash, numberOfBlocks, skip, reverse);
        return overlayHeaders.Count > 0 ? overlayHeaders : _baseTree.FindHeaders(hash, numberOfBlocks, skip, reverse);
    }

    public void DeleteInvalidBlock(Block invalidBlock) =>
        _overlayTree.DeleteInvalidBlock(invalidBlock);

    public void DeleteBranchWithoutBadBlockReport(BlockHeader branchRoot) =>
        _overlayTree.DeleteBranchWithoutBadBlockReport(branchRoot);

    public void ReportBadBlock(Block badBlock) =>
        _overlayTree.ReportBadBlock(badBlock);

    public void ForkChoiceUpdated(Hash256? finalizedBlockHash, Hash256? safeBlockBlockHash) =>
        _overlayTree.ForkChoiceUpdated(finalizedBlockHash, safeBlockBlockHash);

    public event EventHandler<BlockEventArgs>? NewBestSuggestedBlock
    {
        add
        {
            if (value is not null)
            {
                _baseTree.NewBestSuggestedBlock += value;
                _overlayTree.NewBestSuggestedBlock += value;
            }
        }
        remove
        {
            if (value is not null)
            {
                _baseTree.NewBestSuggestedBlock -= value;
                _overlayTree.NewBestSuggestedBlock -= value;
            }
        }
    }

    public event EventHandler<BlockEventArgs>? NewSuggestedBlock
    {
        add
        {
            if (value is not null)
            {
                _baseTree.NewSuggestedBlock += value;
                _overlayTree.NewSuggestedBlock += value;
            }
        }
        remove
        {
            if (value is not null)
            {
                _baseTree.NewSuggestedBlock -= value;
                _overlayTree.NewSuggestedBlock -= value;
            }
        }
    }

    public event EventHandler<BlockReplacementEventArgs>? BlockAddedToMain
    {
        add
        {
            if (value is not null)
            {
                _baseTree.BlockAddedToMain += value;
                _overlayTree.BlockAddedToMain += value;
            }
        }
        remove
        {
            if (value is not null)
            {
                _baseTree.BlockAddedToMain -= value;
                _overlayTree.BlockAddedToMain -= value;
            }
        }
    }

    public event EventHandler<BlockHeaderEventArgs>? BlockRemovedFromMain
    {
        add
        {
            if (value is not null)
            {
                _baseTree.BlockRemovedFromMain += value;
                _overlayTree.BlockRemovedFromMain += value;
            }
        }
        remove
        {
            if (value is not null)
            {
                _baseTree.BlockRemovedFromMain -= value;
                _overlayTree.BlockRemovedFromMain -= value;
            }
        }
    }

    public event EventHandler<BlockEventArgs>? NewHeadBlock
    {
        add
        {
            if (value is not null)
            {
                _baseTree.NewHeadBlock += value;
                _overlayTree.NewHeadBlock += value;
            }
        }
        remove
        {
            if (value is not null)
            {
                _baseTree.NewHeadBlock -= value;
                _overlayTree.NewHeadBlock -= value;
            }
        }
    }

    public event EventHandler<OnUpdateMainChainArgs>? OnUpdateMainChain
    {
        add
        {
            if (value is not null)
            {
                _baseTree.OnUpdateMainChain += value;
                _overlayTree.OnUpdateMainChain += value;
            }
        }
        remove
        {
            if (value is not null)
            {
                _baseTree.OnUpdateMainChain -= value;
                _overlayTree.OnUpdateMainChain -= value;
            }
        }
    }

    public event EventHandler<IBlockTree.ForkChoiceUpdateEventArgs> OnForkChoiceUpdated
    {
        add
        {
            _baseTree.OnForkChoiceUpdated += value;
            _overlayTree.OnForkChoiceUpdated += value;
        }

        remove
        {
            _baseTree.OnForkChoiceUpdated -= value;
            _overlayTree.OnForkChoiceUpdated -= value;
        }
    }

    public int DeleteChainSlice(in ulong startNumber, ulong? endNumber = null, bool force = false) =>
        _overlayTree.DeleteChainSlice(startNumber, endNumber, force);

    public bool IsBetterThanHead(BlockHeader? header) => _overlayTree.IsBetterThanHead(header) || _baseTree.IsBetterThanHead(header);

    public void UpdateBeaconMainChain(IReadOnlyList<BlockInfo>? blockInfos, ulong clearBeaconMainChainStartPoint) =>
        _overlayTree.UpdateBeaconMainChain(blockInfos, clearBeaconMainChainStartPoint);

    public void RecalculateTreeLevels() => _overlayTree.RecalculateTreeLevels();

    public (ulong BlockNumber, Hash256? BlockHash) SyncPivot
    {
        get => _baseTree.SyncPivot;
        set => _baseTree.SyncPivot = value;
    }

    /// <inheritdoc/>
    public void ReplaceSyncPivot((ulong BlockNumber, Hash256 BlockHash) pivot) => _baseTree.ReplaceSyncPivot(pivot);

    public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
        _overlayTree.FindBlock(blockHash, options, blockNumber) ?? _baseTree.FindBlock(blockHash, options, blockNumber);

    public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) =>
        _overlayTree.FindBlock(blockNumber, options) ?? _baseTree.FindBlock(blockNumber, options);

    public bool HasBlock(ulong blockNumber, Hash256 blockHash) =>
        _overlayTree.HasBlock(blockNumber, blockHash) || _baseTree.HasBlock(blockNumber, blockHash);

    public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) =>
        _overlayTree.FindHeader(blockHash, options, blockNumber) ?? _baseTree.FindHeader(blockHash, options, blockNumber);

    public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) =>
        _overlayTree.FindHeader(blockNumber, options) ?? _baseTree.FindHeader(blockNumber, options);

    public Hash256? FindBlockHash(ulong blockNumber) =>
        _overlayTree.FindBlockHash(blockNumber) ?? _baseTree.FindBlockHash(blockNumber);

    public bool IsMainChain(BlockHeader blockHeader) =>
        _baseTree.IsMainChain(blockHeader) || _overlayTree.IsMainChain(blockHeader);

    public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) =>
        _baseTree.IsMainChain(blockHash, false) || _overlayTree.IsMainChain(blockHash, throwOnMissingHash);

    public long CanonicalChainVersion
    {
        get
        {
            long baseVersion = _baseTree.CanonicalChainVersion;
            long overlayVersion = _overlayTree.CanonicalChainVersion;
            return baseVersion < 0 || overlayVersion < 0 ? -1 : baseVersion + overlayVersion;
        }
    }

    public BlockHeader? FindBestSuggestedHeader() =>
        _overlayTree.FindBestSuggestedHeader() ?? _baseTree.FindBestSuggestedHeader();


    public ulong GetLowestBlock() => _baseTree.GetLowestBlock();

    public void NewOldestBlock(ulong oldestBlock) => _baseTree.NewOldestBlock(oldestBlock);

    public void DeleteOldBlockRange(ulong fromInclusive, ulong toExclusive)
        => _baseTree.DeleteOldBlockRange(fromInclusive, toExclusive);

    public void DeleteOldBlock(ulong blockNumber, Hash256 blockHash)
        => _baseTree.DeleteOldBlock(blockNumber, blockHash);
}
