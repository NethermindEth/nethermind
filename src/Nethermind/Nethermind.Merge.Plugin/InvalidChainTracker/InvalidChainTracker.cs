// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Handlers;

namespace Nethermind.Merge.Plugin.InvalidChainTracker;

/// <summary>
/// Tracks if a given hash is on a known invalid chain, as one if it's ancestor have been reported to be invalid.
///
/// </summary>
public class InvalidChainTracker(
    IPoSSwitcher poSSwitcher,
    IBlockFinder blockFinder,
    IBlockCacheService blockCacheService,
    ILogManager logManager) : IInvalidChainTracker
{
    private readonly IPoSSwitcher _poSSwitcher = poSSwitcher;
    private readonly IBlockFinder _blockFinder = blockFinder;
    private readonly IBlockCacheService _blockCacheService = blockCacheService;
    private readonly ILogger _logger = logManager.GetClassLogger<InvalidChainTracker>();
    private readonly LruCache<ValueHash256, Node> _tree = new(1024, nameof(InvalidChainTracker));

    // CompositeDisposable only available on System.Reactive. So this will do for now.
    private readonly List<Action> _disposables = [];

    public void SetupBlockchainProcessorInterceptor(IBlockProcessingQueue processingQueue)
    {
        processingQueue.InvalidBlock += OnBlockchainProcessorInvalidBlock;
        _disposables.Add(() =>
        {
            processingQueue.InvalidBlock -= OnBlockchainProcessorInvalidBlock;
        });
    }

    private void OnBlockchainProcessorInvalidBlock(object? sender, IBlockProcessingQueue.InvalidBlockEventArgs args) => OnInvalidBlock(args.InvalidBlock.Hash!, args.InvalidBlock.ParentHash);

    public void SetChildParent(Hash256 child, Hash256 parent)
    {
        Node parentNode = GetNode(parent);
        bool needPropagate;
        lock (parentNode)
        {
            parentNode.Children.Add(child);
            needPropagate = parentNode.IsInvalid;
        }

        if (needPropagate)
        {
            PropagateLastValidHash(parentNode);
        }
    }

    private Node GetNode(Hash256 hash) => _tree.SetOrGet(hash, 0, static (_, _) => new Node());

    private void PropagateLastValidHash(Node node)
    {
        Queue<Node> bfsQue = new();
        bfsQue.Enqueue(node);
        HashSet<Node> visited = [node];

        while (bfsQue.Count > 0)
        {
            Node current = bfsQue.Dequeue();
            lock (current)
            {
                foreach (Hash256 nodeChild in current.Children)
                {
                    Node childNode = GetNode(nodeChild);
                    if (!childNode.IsInvalid || childNode.LastValidHash != current.LastValidHash)
                    {
                        childNode.IsInvalid = true;
                        childNode.LastValidHash = current.LastValidHash;
                        if (visited.Add(childNode))
                        {
                            bfsQue.Enqueue(childNode);
                        }
                    }
                }
            }
        }

    }

    private BlockHeader? TryGetBlockHeaderIncludingInvalid(Hash256 hash)
    {
        if (_blockCacheService.BlockCache.TryGetValue(hash, out Block? block))
        {
            return block.Header;
        }

        return _blockFinder.FindHeader(hash, BlockTreeLookupOptions.AllowInvalid | BlockTreeLookupOptions.TotalDifficultyNotNeeded | BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
    }

    public void OnInvalidBlock(Hash256 failedBlock, Hash256? parent, bool parentExecuted = true)
    {
        if (_logger.IsDebug) _logger.Debug($"OnInvalidBlock: {failedBlock} {parent}");

        // TODO: This port can now be removed? We should never get null here?
        if (parent is null)
        {
            BlockHeader? failedBlockHeader = TryGetBlockHeaderIncludingInvalid(failedBlock);
            if (failedBlockHeader is null)
            {
                if (_logger.IsWarn) _logger.Warn($"Unable to resolve block to determine parent. Block {failedBlock}");
                return;
            }

            parent = failedBlockHeader.ParentHash!;
        }

        Hash256? effectiveParent = parent;
        if (IsOnKnownInvalidChain(parent, out Hash256? lastValidHash))
        {
            effectiveParent = lastValidHash;
        }
        else
        {
            BlockHeader? parentHeader = TryGetBlockHeaderIncludingInvalid(parent);
            if (parentHeader is null)
            {
                if (_logger.IsTrace) _logger.Trace($"Unable to resolve parent to determine if it is post merge. Assuming post merge. Block {parent}");
            }

            if (parentHeader is not null && !_poSSwitcher.IsPostMerge(parentHeader))
            {
                effectiveParent = Keccak.Zero;
            }
            else if (!parentExecuted)
            {
                // No ancestor is known to be valid until the parent is executed.
                effectiveParent = null;
            }
        }

        Node failedBlockNode = GetNode(failedBlock);
        lock (failedBlockNode)
        {
            failedBlockNode.IsInvalid = true;
            failedBlockNode.LastValidHash = effectiveParent;
        }
        PropagateLastValidHash(failedBlockNode);
    }

    public bool IsOnKnownInvalidChain(Hash256 blockHash, out Hash256? lastValidHash)
    {
        lastValidHash = null;
        if (!_tree.TryGet(blockHash, out Node node))
        {
            return false;
        }

        lock (node)
        {
            lastValidHash = node.LastValidHash;
            return node.IsInvalid;
        }
    }

    class Node
    {
        public HashSet<Hash256> Children { get; } = [];
        public bool IsInvalid { get; set; }

        /// <summary>The last valid ancestor of an invalid block, or <c>null</c> when it is not known.</summary>
        public Hash256? LastValidHash { get; set; }
    }

    public void Dispose()
    {
        foreach (Action action in _disposables)
        {
            action.Invoke();
        }
    }
}
