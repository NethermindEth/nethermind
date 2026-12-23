// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.AuRa.Validators;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Logging;
using Nethermind.State.Repositories;
using Nito.Collections;

namespace Nethermind.Consensus.AuRa
{
    /// <param name="loadLastFinalizedBlockLevel">
    /// When <c>false</c>, <see cref="LastFinalizedBlockLevel"/> starts at 0 instead of being loaded by walking
    /// <see cref="ChainLevelInfo"/> back from the head. Only the startup scan is skipped: later queries such as
    /// <see cref="GetFinalizationLevel"/> and <see cref="GetLastLevelFinalizedBy"/> work as before. Intended for
    /// heads already past the merge transition, where the startup value no longer selects the active validator.
    /// On a post-merge head the scan can read back to the merge transition, or to genesis if no level was finalized.
    /// </param>
    public class AuRaBlockFinalizationManager(
        IBlockTree blockTree,
        IChainLevelInfoRepository chainLevelInfoRepository,
        IValidatorStore validatorStore,
        ILogManager logManager,
        ulong twoThirdsMajorityTransition = ulong.MaxValue,
        bool loadLastFinalizedBlockLevel = true) : IAuRaBlockFinalizationManager
    {
        private static readonly List<BlockHeader> Empty = [];
        private readonly IBlockTree _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
        private readonly IChainLevelInfoRepository _chainLevelInfoRepository = chainLevelInfoRepository ?? throw new ArgumentNullException(nameof(chainLevelInfoRepository));
        private readonly ILogger _logger = logManager?.GetClassLogger<AuRaBlockFinalizationManager>() ?? throw new ArgumentNullException(nameof(logManager));
        private IBranchProcessor? _branchProcessor;
        private readonly IValidatorStore _validatorStore = validatorStore ?? throw new ArgumentNullException(nameof(validatorStore));
        private readonly LruCache<ulong, (ulong Number, Hash256 Hash, ValidatorInfo History)> _finalizationLevels = new(8, "AuRaFinalizationLevels");
        private bool _branchProcessorWired;
        private Hash256 _lastProcessedBlockHash = Keccak.EmptyTreeHash;
        private readonly ValidationStampCollection _consecutiveValidatorsForNotYetFinalizedBlocks = new();

        // Must be computed eagerly: MultiValidator.SetFinalizationManager reads LastFinalizedBlockLevel
        // during DI resolution (inside InitializeBlockchain, before SetMainBlockBranchProcessor runs)
        // to pick the active validator. Reading 0 produces state-root divergence on archive sync when
        // crossing a validator-contract transition. Skippable via loadLastFinalizedBlockLevel; see its doc.
        private ulong _lastFinalizedBlockLevel = loadLastFinalizedBlockLevel ? LoadInitialLastFinalizedBlockLevel(blockTree, chainLevelInfoRepository, logManager) : 0UL;

        public void SetMainBlockBranchProcessor(IBranchProcessor branchProcessor)
        {
            if (_branchProcessorWired)
            {
                if (!ReferenceEquals(_branchProcessor, branchProcessor))
                    throw new InvalidOperationException($"{nameof(SetMainBlockBranchProcessor)} called with a different {nameof(IBranchProcessor)} instance after initialization.");
                return;
            }

            _branchProcessorWired = true;
            _branchProcessor = branchProcessor;
            _branchProcessor.BlockProcessed += OnBlockProcessed;
            _branchProcessor.BlocksProcessing += OnBlocksProcessing;

            // Catch up if processing was stopped between processing last block and running finalization logic.
            // Deferred out of construction because on post-merge chains the walk from head iterates every
            // un-finalized ancestor, allocating millions of BlockHeaders — see InitializeBlockchainAuRaMerge
            // for the post-merge skip.
            if (_blockTree.Head is not null)
            {
                FinalizeBlocks(_blockTree.Head.Header);
            }
        }

        private const ulong InitialScanLogInterval = 1_000_000;

        private static ulong LoadInitialLastFinalizedBlockLevel(IBlockTree blockTree, IChainLevelInfoRepository chainLevelInfoRepository, ILogManager logManager)
        {
            if (blockTree.Head is null) return 0UL;
            ILogger logger = logManager.GetClassLogger<AuRaBlockFinalizationManager>();
            ulong headNumber = blockTree.Head.Number;
            ulong level = headNumber + 1;
            ChainLevelInfo? chainLevel;
            do
            {
                if (level == 0) break;
                level--;
                ulong scanned = headNumber - level;
                if (scanned != 0 && scanned % InitialScanLogInterval == 0 && logger.IsInfo)
                    logger.Info($"Searching for the last AuRa-finalized block below head {headNumber}: {scanned} levels scanned, now at level {level}.");
                chainLevel = chainLevelInfoRepository.LoadLevel(level);
            }
            while (chainLevel?.MainChainBlock?.IsFinalized != true);

            if (headNumber - level >= InitialScanLogInterval && logger.IsInfo)
                logger.Info($"Last AuRa-finalized block search finished at level {level} after scanning {headNumber - level + 1} levels.");

            return level;
        }

        private void OnBlocksProcessing(object? sender, BlocksProcessingEventArgs e)
        {
            BlockHeader header = e.Blocks[0].Header;
            if (_blockTree.WasProcessed(header.Number, header.Hash!))
            {
                Rewind(header, e.Blocks);
            }
        }

        private void OnBlockProcessed(object? sender, BlockProcessedEventArgs e)
        {
            BlockHeader header = e.Block.Header;
            // A rejected or cancelled sibling must leave the current head's finality intact.
            if (header.ParentHash != _lastProcessedBlockHash && !_blockTree.WasProcessed(header.Number, header.Hash!))
            {
                Rewind(header, null);
            }

            FinalizeBlocks(header);
        }

        private void Rewind(BlockHeader header, IReadOnlyList<Block>? reprocessed)
        {
            void UnFinalizeBlock(BlockHeader blockHeader, BatchWrite batch)
            {
                (ChainLevelInfo chainLevel, BlockInfo blockInfo)? info = GetBlockInfo(blockHeader);
                if (info?.blockInfo.IsFinalized == true)
                {
                    (ChainLevelInfo chainLevel, BlockInfo blockInfo) = info.Value;
                    blockInfo.IsFinalized = false;
                    _chainLevelInfoRepository.PersistLevel(blockHeader.Number, chainLevel, batch);
                }
            }

            using BatchWrite batch = _chainLevelInfoRepository.StartBatch();
            List<(ulong Required, HashSet<Address> Sealers)> quorums = [];
            ValidatorInfo? validatorInfo = null;

            bool FinalizedOnSharedBranch(BlockHeader ancestor)
            {
                if (validatorInfo is null || ancestor.Number <= validatorInfo.FinalizingBlockNumber)
                {
                    validatorInfo = _validatorStore.GetValidatorsInfo(ancestor.Number);
                }

                ulong required = validatorInfo.Validators.MinSealersForFinalization(ancestor.Number >= twoThirdsMajorityTransition);
                if (quorums.Count == 0 || required < quorums[^1].Required)
                {
                    quorums.Add((required, []));
                }

                foreach ((ulong threshold, HashSet<Address> sealers) in quorums)
                {
                    sealers.Add(ancestor.Beneficiary!);
                    if ((ulong)sealers.Count >= threshold) return true;
                }

                return false;
            }

            BlockHeader ancestor = header;
            while (ancestor.Number > 1 && _blockTree.FindParentHeader(ancestor, BlockTreeLookupOptions.TotalDifficultyNotNeeded) is { } parent)
            {
                ancestor = parent;
                if (FinalizedOnSharedBranch(ancestor)) break;
                UnFinalizeBlock(ancestor, batch);
            }

            if (reprocessed is null) return;
            for (int i = 0; i < reprocessed.Count; i++)
            {
                UnFinalizeBlock(reprocessed[i].Header, batch);
            }
        }

        private void FinalizeBlocks(BlockHeader finalizingBlock)
        {
            IReadOnlyList<BlockHeader> finalizedBlocks = GetFinalizedBlocks(finalizingBlock);

            if (finalizedBlocks.Count > 0)
            {
                if (_logger.IsTrace) _logger.Trace(finalizedBlocks.Count == 1
                        ? $"Blocks finalized by {finalizingBlock.ToString(BlockHeader.Format.FullHashAndNumber)}: {finalizedBlocks[0].ToString(BlockHeader.Format.FullHashAndNumber)}."
                        : $"Blocks finalized by {finalizingBlock.ToString(BlockHeader.Format.FullHashAndNumber)}: {finalizedBlocks[0].Number}-{finalizedBlocks[^1].Number} [{string.Join(",", finalizedBlocks.Select(static b => b.Hash))}].");

                LastFinalizedBlockLevel = finalizedBlocks[^1].Number;
                _blockTree.ForkChoiceUpdated(finalizedBlocks[^1].Hash, _blockTree.SafeHash);
                BlocksFinalized?.Invoke(this, new AuRaFinalizeEventArgs(finalizingBlock, finalizedBlocks));
            }
        }

        private IReadOnlyList<BlockHeader> GetFinalizedBlocks(BlockHeader block)
        {
            if (block.Number == twoThirdsMajorityTransition)
            {
                if (_logger.IsInfo) _logger.Info($"Block {twoThirdsMajorityTransition}: Transitioning to 2/3 quorum.");
            }

            ulong minSealersForFinalization = GetMinSealersForFinalization(block.Number);
            BlockHeader originalBlock = block;

            bool IsConsecutiveBlock() => originalBlock.ParentHash == _lastProcessedBlockHash;
            bool ConsecutiveBlockWillFinalizeBlocks() => (ulong)_consecutiveValidatorsForNotYetFinalizedBlocks.Count >= minSealersForFinalization;

            List<BlockHeader> finalizedBlocks;
            bool isConsecutiveBlock = IsConsecutiveBlock();
            HashSet<Address> validators = [];
            bool iterateThroughBlocks = true;
            // For consecutive blocks we can do a lot of optimizations.
            if (isConsecutiveBlock)
            {
                _consecutiveValidatorsForNotYetFinalizedBlocks.Add(block);

                // if block is consecutive than we can just check if this sealer will cause any blocks get finalized
                // using cache of validators of not yet finalized blocks from previous block operation
                iterateThroughBlocks = ConsecutiveBlockWillFinalizeBlocks();

                if (iterateThroughBlocks)
                {
                    // if its consecutive block we already checked there will be finalization of some blocks. Lets start processing directly from the first block that will be finalized.
                    block = _consecutiveValidatorsForNotYetFinalizedBlocks.GetBlockThatWillBeFinalized(out validators, minSealersForFinalization) ?? block;
                }
            }
            else
            {
                _consecutiveValidatorsForNotYetFinalizedBlocks.Clear();
            }

            if (iterateThroughBlocks)
            {
                finalizedBlocks = [];
                Address originalBlockSealer = originalBlock.Beneficiary!;
                bool ancestorsNotYetRemoved = true;

                using (BatchWrite batch = _chainLevelInfoRepository.StartBatch())
                {
                    (ChainLevelInfo chainLevel, BlockInfo blockInfo)? info = GetBlockInfo(block);
                    if (info is not null)
                    {
                        (ChainLevelInfo chainLevel, BlockInfo blockInfo) = info.Value;

                        // if this block sealer seals for 2nd time than this seal can not finalize any blocks
                        // as the 1st seal or some seal between 1st seal and current one would already finalize some of them
                        bool OriginalBlockSealerSignedOnlyOnce() => !validators.Contains(originalBlockSealer) || block.Beneficiary != originalBlockSealer;

                        while (!blockInfo.IsFinalized && (isConsecutiveBlock || OriginalBlockSealerSignedOnlyOnce()))
                        {
                            validators.Add(block.Beneficiary!);
                            if ((ulong)validators.Count >= minSealersForFinalization)
                            {
                                blockInfo.IsFinalized = true;
                                _chainLevelInfoRepository.PersistLevel(block.Number, chainLevel, batch);

                                finalizedBlocks.Add(block);
                                if (ancestorsNotYetRemoved)
                                {
                                    _consecutiveValidatorsForNotYetFinalizedBlocks.RemoveAncestors(block.Number);
                                    ancestorsNotYetRemoved = false;
                                }
                            }
                            else
                            {
                                _consecutiveValidatorsForNotYetFinalizedBlocks.Add(block);
                            }

                            if (!block.IsGenesis)
                            {
                                if (_blockTree.FindParentHeader(block, BlockTreeLookupOptions.None) is not { } parent)
                                    break;
                                block = parent;
                                (ChainLevelInfo parentLevel, BlockInfo parentBlockInfo)? parentInfo = GetBlockInfo(block);
                                if (parentInfo is null)
                                    break;
                                (chainLevel, blockInfo) = parentInfo.Value;
                            }
                        }
                    }
                    else
                        return Empty;
                }

                finalizedBlocks.Reverse(); // we were adding from the last to earliest, going through parents
            }
            else
            {
                finalizedBlocks = Empty;
            }

            _lastProcessedBlockHash = originalBlock.Hash!;

            return finalizedBlocks;
        }

        private (ChainLevelInfo chainLevel, BlockInfo blockInfo)? GetBlockInfo(BlockHeader blockHeader)
        {
            ChainLevelInfo? chainLevelInfo = _chainLevelInfoRepository.LoadLevel(blockHeader.Number);
            BlockInfo? blockInfo = chainLevelInfo?.BlockInfos.FirstOrDefault(i => i.BlockHash == blockHeader.Hash);
            return chainLevelInfo is not null && blockInfo is not null ? (chainLevelInfo, blockInfo) : null;
        }

        /* Simple, unoptimized method implementation for reference:
        private IReadOnlyList<BlockHeader> GetFinalizedBlocks(BlockHeader block)
        {
            (ChainLevelInfo parentLevel, BlockInfo parentBlockInfo) GetBlockInfo(BlockHeader blockHeader)
            {
                var chainLevelInfo = _blockInfoRepository.LoadLevel(blockHeader.Number);
                var blockInfo = chainLevelInfo.BlockInfos.First(i => i.BlockHash == blockHeader.Hash);
                return (chainLevelInfo, blockInfo);
            }

            List<BlockHeader> finalizedBlocks = new List<BlockHeader>();
            var validators = new HashSet<Address>();
            var minSealersForFinalization = block.IsGenesis ? 1 : _auRaValidator.MinSealersForFinalization;
            var originalBlockSealer = block.Beneficiary;

            using (var batch = _blockInfoRepository.StartBatch())
            {
                var (chainLevel, blockInfo) = GetBlockInfo(block);

                while (!blockInfo.IsFinalized)
                {
                    validators.Add(block.Beneficiary);
                    if (validators.Count >= minSealersForFinalization)
                    {
                        blockInfo.IsFinalized = true;
                        _blockInfoRepository.PersistLevel(block.Number, chainLevel, batch);
                        finalizedBlocks.Add(block);
                    }

                    if (!block.IsGenesis)
                    {
                        block = _blockTree.FindHeader(block.ParentHash, BlockTreeLookupOptions.None);
                        (chainLevel, blockInfo) = GetBlockInfo(block);
                    }
                }
            }

            finalizedBlocks.Reverse(); // we were adding from the last to earliest, going through parents

            return finalizedBlocks;
        }
        */

        public event EventHandler<AuRaFinalizeEventArgs>? BlocksFinalized;

        public ulong GetLastLevelFinalizedBy(Hash256 blockHash)
        {
            BlockHeader? block = _blockTree.FindHeader(blockHash, BlockTreeLookupOptions.None)
                ?? throw new ArgumentException($"Block {blockHash} not found.", nameof(blockHash));
            HashSet<Address> validators = [];
            ulong minSealersForFinalization = GetMinSealersForFinalization(block.Number);
            while (block!.Number > 0)
            {
                validators.Add(block.Beneficiary!);
                if ((ulong)validators.Count >= minSealersForFinalization)
                {
                    return block.Number;
                }

                block = _blockTree.FindParentHeader(block, BlockTreeLookupOptions.None);
            }

            return 0;
        }

        public ulong? GetFinalizationLevel(ulong level, Hash256? parentHash, IBlockFinder? replayTree = null)
        {
            if (parentHash is null) return null;
            replayTree ??= _blockTree;
            BlockHeader? parent = replayTree.FindHeader(parentHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (parent is null || parent.Number < level) return null;

            // A canonical result is valid only through the common ancestor. If the branch
            // changes during lookup, continue from the original header by parent hash.
            Stack<Address>? path = null;
            BlockHeader cursor = parent;
            ulong? pivotEstimate = null;
            bool checkedCanonical = false;
            while (true)
            {
                if (!checkedCanonical && _blockTree.IsMainChain(cursor))
                {
                    checkedCanonical = true;
                    ulong? canonical = GetFinalizationLevel(level, out Hash256? finalizingHash, out bool estimated);
                    // Fast sync may never download pre-pivot headers. Match MultiValidator for old transitions.
                    // At the pivot, prefer the actual signers if hash lookups can still reach the transition.
                    if (estimated && canonical is { } estimate && estimate <= cursor.Number)
                    {
                        ulong pivot = _blockTree.SyncPivot.BlockNumber;
                        if (estimate < pivot) return estimate;
                        if (level < pivot) pivotEstimate = estimate;
                    }

                    if (canonical is { } number && finalizingHash is not null && cursor.Hash is { } cursorHash
                        && (number == cursor.Number ? finalizingHash == cursorHash
                            : _chainLevelInfoRepository.AreBothCanonical(number, finalizingHash, cursor.Number, cursorHash)))
                    {
                        if (canonical <= cursor.Number) return canonical;
                        if (path is null) return null;
                    }
                }

                (path ??= new()).Push(cursor.Beneficiary!);
                if (cursor.Number == level) break;
                if (cursor.ParentHash is not { } hash) return null;
                if (replayTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded) is not { } previous)
                    return cursor.Number <= _blockTree.SyncPivot.BlockNumber ? pivotEstimate : null;
                if (previous.Number != cursor.Number - 1) return null;
                cursor = previous;
            }

            HashSet<Address> signers = [];
            ulong height = level;
            while (path.TryPop(out Address? signer))
            {
                signers.Add(signer);
                if ((ulong)signers.Count >= GetMinSealersForFinalization(height)) return height;
                if (height == parent.Number) break;
                height++;
            }

            return null;
        }

        public ulong? GetFinalizationLevel(ulong level) => GetFinalizationLevel(level, out _, out _);

        private ulong? GetFinalizationLevel(ulong level, out Hash256? finalizingHash, out bool estimated)
        {
            finalizingHash = null;
            BlockHeader? block = _blockTree.FindHeader(level, BlockTreeLookupOptions.None);

            // Before the pivot there are no headers to count. Recheck the estimated quorum
            // if the first possible finalizing block crosses the majority transition.
            estimated = block is null;
            if (block is null)
            {
                ulong bestKnown = _blockTree.BestKnownNumber;
                if (bestKnown < level) return null;
                ulong required = GetMinSealersForFinalization(level);
                if (level < twoThirdsMajorityTransition && required > twoThirdsMajorityTransition - level)
                    required = GetMinSealersForFinalization(twoThirdsMajorityTransition);
                return required > 0 && required - 1 <= bestKnown - level ? level + (required - 1) : null;
            }

            // The finalizing hash identifies its ancestry. Estimates and disconnected walks
            // cannot prove that ancestry, and a new validator history can change quorum.
            ValidatorInfo history = _validatorStore.GetValidatorsInfo();
            if (_finalizationLevels.TryGet(level, out (ulong Number, Hash256 Hash, ValidatorInfo History) cached)
                && ReferenceEquals(history, cached.History)
                && _blockTree.FindHeader(cached.Number, BlockTreeLookupOptions.RequireCanonical)?.Hash == cached.Hash)
            {
                finalizingHash = cached.Hash;
                return cached.Number;
            }

            HashSet<Address> validators = [];
            bool connected = true;
            while (block is not null)
            {
                validators.Add(block.Beneficiary!);
                if ((ulong)validators.Count >= GetMinSealersForFinalization(block.Number))
                {
                    if (connected && block.Hash is { } hash)
                    {
                        finalizingHash = hash;
                        _finalizationLevels.Set(level, (block.Number, hash, history));
                    }
                    return block.Number;
                }

                if (block.Number == ulong.MaxValue) return null;
                BlockHeader previous = block;
                block = _blockTree.FindHeader(block.Number + 1, BlockTreeLookupOptions.None);
                connected &= previous.Hash is not null && previous.Hash == block?.ParentHash;
            }

            return null;
        }

        private ulong GetMinSealersForFinalization(ulong blockNumber) =>
            blockNumber == 0UL
                ? 1UL
                : _validatorStore.GetValidators(blockNumber).MinSealersForFinalization(blockNumber >= twoThirdsMajorityTransition);

        public ulong LastFinalizedBlockLevel
        {
            get => _lastFinalizedBlockLevel;
            private set
            {
                if (_lastFinalizedBlockLevel < value)
                {
                    _lastFinalizedBlockLevel = value;
                    if (_logger.IsTrace) _logger.Trace($"Setting {nameof(LastFinalizedBlockLevel)} to {value}.");
                }
            }
        }

        public void Dispose()
        {
            if (_branchProcessor is not null)
            {
                _branchProcessor.BlockProcessed -= OnBlockProcessed;
                _branchProcessor.BlocksProcessing -= OnBlocksProcessing;
            }
        }

        [DebuggerDisplay("Count = {Count}")]
        private class ValidationStampCollection
        {
            private readonly IDictionary<Address, int> _validatorCount = new Dictionary<Address, int>();
            private readonly Deque<BlockHeader> _blocks = new();

            public int Count => _validatorCount.Count;

            public void Add(BlockHeader blockHeader)
            {
                bool DoesNotContainBlock() => _blocks.Count == 0 || _blocks[0].Number > blockHeader.Number || _blocks[^1].Number < blockHeader.Number;

                if (DoesNotContainBlock())
                {
                    if (_blocks.Count == 0 || _blocks[0].Number < blockHeader.Number)
                    {
                        _blocks.AddToFront(blockHeader);
                    }
                    else
                    {
                        _blocks.AddToBack(blockHeader);
                    }
                    int count = _validatorCount.TryGetValue(blockHeader.Beneficiary!, out count) ? count + 1 : 1;
                    _validatorCount[blockHeader.Beneficiary!] = count;
                }
            }

            public void RemoveAncestors(ulong blockNumber)
            {
                for (int i = _blocks.Count - 1; i >= 0; i--)
                {
                    BlockHeader item = _blocks[i];
                    if (item.Number <= blockNumber)
                    {
                        _blocks.RemoveFromBack();
                        int setCount = _validatorCount[item.Beneficiary!];
                        if (setCount == 1)
                        {
                            _validatorCount.Remove(item.Beneficiary!);
                        }
                        else
                        {
                            _validatorCount[item.Beneficiary!] = setCount - 1;
                        }
                    }
                    else
                    {
                        break;
                    }
                }
            }

            public void Clear()
            {
                _validatorCount.Clear();
                _blocks.Clear();
            }

            public BlockHeader? GetBlockThatWillBeFinalized(out HashSet<Address> validators, ulong minSealersForFinalization)
            {
                validators = [];
                for (int i = 0; i < _blocks.Count; i++)
                {
                    BlockHeader block = _blocks[i];
                    validators.Add(block.Beneficiary!);
                    if ((ulong)validators.Count >= minSealersForFinalization)
                    {
                        return block;
                    }
                }

                return null;
            }
        }
    }
}
