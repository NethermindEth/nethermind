// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Repositories;

namespace Nethermind.Blockchain
{
    public partial class BlockTree : IBlockTree, IStackIndependentBlockhashLookup
    {
        bool IStackIndependentBlockhashLookup.IsStackIndependent => GetType() == typeof(BlockTree) && LookupDependenciesAreStackIndependent;

        /// <summary>Whether the header store and chain-level repository that header lookups read declare <see cref="IStackIndependentBlockhashLookup"/>.</summary>
        /// <remarks>A subclass that keeps the stock lookups declares through this, after its own exact-type check.</remarks>
        protected bool LookupDependenciesAreStackIndependent =>
            IStackIndependentBlockhashLookup.Declares(_headerStore) && IStackIndependentBlockhashLookup.Declares(_chainLevelInfoRepository);

        // there is not much logic in the addressing here
        internal static Hash256 DeletePointerAddressInDb = new(new BitArray(32 * 8, true).ToBytes());
        internal static Hash256 HeadAddressInDb = Keccak.Zero;

        private const int BestKnownSearchLimit = 256_000_000;

        // Bounds the levels held at once by a batched read of a long level range.
        private const int LevelReadChunk = 1024;

        private readonly IBlockStore _blockStore;
        private readonly IHeaderStore _headerStore;
        private readonly IDb _blockInfoDb;
        private readonly IDb _metadataDb;
        private readonly IBadBlockStore _badBlockStore;
        private readonly IBlockAccessListStore _balStore;

        // Headers only: a rejected block body can be large (e.g. its block access list) and nothing reads it back.
        private readonly LruCache<ValueHash256, BlockHeader> _invalidHeaders =
            new(128, 128, "invalid headers");

        protected readonly ILogger Logger;
        protected readonly ISpecProvider SpecProvider;
        private readonly ISyncConfig _syncConfig;
        private readonly ISyncPivotStore _syncPivotStore;
        private readonly IChainLevelInfoRepository _chainLevelInfoRepository;
        private readonly IStateBoundary _stateBoundary;
        private readonly BlockTreeMutationLock _mutationLock;
        // Low 32 bits: deletions in progress; high 32 bits: deletions completed.
        private long _deletions;

        private readonly Lock _forkChoiceLock = new();
        // Null while unknown; set only after this exact pair was committed. A persisted (null, null) is not unknown.
        private (Hash256? Finalized, Hash256? Safe)? _persistedForkChoice;

        public BlockHeader? Genesis { get; protected set; }
        public Block? Head { get; private set; }

        public BlockHeader? BestSuggestedHeader { get; private set; }

        public Block? BestSuggestedBody { get; private set; }
        public BlockHeader? LowestInsertedHeader
        {
            get => _lowestInsertedHeader;
            [SkipLocalsInit]
            set
            {
                _lowestInsertedHeader = value;
                Span<byte> buffer = stackalloc byte[Rlp.LengthOfKeccakRlp];
                _metadataDb.PutSpan(MetadataDbKeys.LowestInsertedFastHeaderHash, Rlp.Encode(value?.Hash ?? value?.CalculateHash(), buffer));
            }
        }

        private BlockHeader? _lowestInsertedHeader;

        /// <inheritdoc/>
        public bool StoredPivotDisabledUpdater => _syncPivotStore.StoredPivotDisabledUpdater;

        public BlockHeader? BestSuggestedBeaconHeader { get; private set; }

        public Block? BestSuggestedBeaconBody { get; private set; }

        public BlockHeader? LowestInsertedBeaconHeader
        {
            get => _lowestInsertedBeaconHeader;
            [SkipLocalsInit]
            set
            {
                using Lock.Scope _ = _lowestInsertedBeaconHeaderLock.EnterScope();
                _lowestInsertedBeaconHeader = value;
                Span<byte> buffer = stackalloc byte[Rlp.LengthOfKeccakRlp];
                _metadataDb.PutSpan(MetadataDbKeys.LowestInsertedBeaconHeaderHash, Rlp.Encode(value?.Hash ?? value?.CalculateHash(), buffer));
            }
        }

        private BlockHeader? _lowestInsertedBeaconHeader;
        private readonly Lock _lowestInsertedBeaconHeaderLock = new();

        public ulong BestKnownNumber { get; private set; }

        public ulong BestKnownBeaconNumber { get; private set; }

        public ulong NetworkId => SpecProvider.NetworkId;

        public ulong ChainId => SpecProvider.ChainId;

        private int _canAcceptNewBlocksCounter;
        public bool CanAcceptNewBlocks => _canAcceptNewBlocksCounter == 0;

        private ulong _oldestBlock;
        private ulong _lowestServedBlock;

        private TaskCompletionSource? _taskCompletionSource;

        private readonly ulong _genesisBlockNumber;

        public BlockTree(
            IBlockStore blockStore,
            IHeaderStore headerDb,
            [KeyFilter(DbNames.BlockInfos)] IDb blockInfoDb,
            [KeyFilter(DbNames.Metadata)] IDb metadataDb,
            IBadBlockStore badBlockStore,
            IBlockAccessListStore balStore,
            IChainLevelInfoRepository chainLevelInfoRepository,
            ISpecProvider specProvider,
            ISyncConfig syncConfig,
            ISyncPivotStore syncPivotStore,
            IStateBoundary stateBoundary,
            ILogManager logManager,
            BlockTreeMutationLock mutationLock,
            ulong genesisBlockNumber = 0)
        {
            Logger = logManager.GetClassLogger<BlockTree>();
            _blockStore = blockStore;
            _headerStore = headerDb;
            _blockInfoDb = blockInfoDb;
            _metadataDb = metadataDb;
            _badBlockStore = badBlockStore;
            _balStore = balStore;
            SpecProvider = specProvider;
            _syncConfig = syncConfig;
            _syncPivotStore = syncPivotStore;
            _chainLevelInfoRepository = chainLevelInfoRepository;
            _stateBoundary = stateBoundary;
            _mutationLock = mutationLock;
            _oldestBlock = syncConfig.AncientBodiesBarrierCalc;

            _genesisBlockNumber = genesisBlockNumber;

            byte[]? deletePointer = _blockInfoDb.Get(DeletePointerAddressInDb);
            if (deletePointer is not null)
            {
                DeleteBlocks(new Hash256(deletePointer));
            }

            // Need to be here because it still need to run even if there are no genesis to store the null entry.
            LoadLowestInsertedHeader();

            ChainLevelInfo? genesisLevel = LoadLevel(_genesisBlockNumber);
            if (genesisLevel is not null)
            {
                BlockInfo genesisBlockInfo = genesisLevel.BlockInfos[0];
                if (genesisLevel.BlockInfos.Length != 1)
                {
                    // just for corrupted test bases

                    genesisLevel.BlockInfos = [genesisBlockInfo];
                    _chainLevelInfoRepository.PersistLevel(0, genesisLevel);
                    //throw new InvalidOperationException($"Genesis level in DB has {genesisLevel.BlockInfos.Length} blocks");
                }

                if (genesisBlockInfo.WasProcessed)
                {
                    BlockHeader? genesisHeader = FindHeader(genesisBlockInfo.BlockHash, BlockTreeLookupOptions.None);
                    Genesis = genesisHeader;
                    LoadStartBlock();
                    Head ??= FindBlock(genesisBlockInfo.BlockHash, BlockTreeLookupOptions.None);
                }

                RecalculateTreeLevels();
                AttemptToFixCorruptionByMovingHeadBackwards();
            }

            if (Logger.IsInfo)
            {
                Logger.Info($"Block tree initialized, " +
                             $"last processed is {Head?.Header.ToString(BlockHeader.Format.Short) ?? "0"}, " +
                             $"best queued is {BestSuggestedHeader?.Number.ToString() ?? "0"}, " +
                             $"best known is {BestKnownNumber}, " +
                             $"lowest inserted header {LowestInsertedHeader?.Number}, " +
                             $"lowest sync inserted block number {LowestInsertedBeaconHeader?.Number}");
            }

            ProductInfo.Network = $"{(ChainId == NetworkId ? BlockchainIds.GetBlockchainName(NetworkId) : ChainId)}";
            ThisNodeInfo.AddInfo("Chain ID     :", ProductInfo.Network);
            ThisNodeInfo.AddInfo("Chain head   :", $"{Head?.Header.ToString(BlockHeader.Format.Short) ?? "0"}");
            if (ChainId != NetworkId)
            {
                ThisNodeInfo.AddInfo("Network ID   :", $"{NetworkId}");
            }
        }

        public AddBlockResult Insert(BlockHeader header, UInt256? totalDifficulty, BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None)
        {
            if (!CanAcceptNewBlocks)
            {
                return AddBlockResult.CannotAccept;
            }

            if (header.Hash is null)
            {
                throw new InvalidOperationException("An attempt to insert a block header without a known hash.");
            }

            if (header.Bloom is null)
            {
                throw new InvalidOperationException("An attempt to insert a block header without a known bloom.");
            }

            if (header.Number == _genesisBlockNumber)
            {
                throw new InvalidOperationException("Genesis block should not be inserted.");
            }

            bool totalDifficultyNeeded = (headerOptions & BlockTreeInsertHeaderOptions.TotalDifficultyNotNeeded) == 0;
            totalDifficulty ??= totalDifficultyNeeded ? CalculateTotalDifficulty(header) : null;

            _headerStore.Insert(header);

            bool isOnMainChain = (headerOptions & BlockTreeInsertHeaderOptions.NotOnMainChain) == 0;
            bool beaconInsert = (headerOptions & BlockTreeInsertHeaderOptions.BeaconHeaderMetadata) != 0;
            BlockInfo blockInfo = TrackInsertedHeader(header, totalDifficulty, headerOptions);

            UpdateOrCreateLevel(header.Number, blockInfo, isOnMainChain);

            // Moved only after the level is stored, so a crash cannot leave the pointer on a header without a level.
            if (beaconInsert)
            {
                LowerLowestInsertedBeaconHeader(header);
            }

            return AddBlockResult.Added;
        }

        public void BulkInsertHeader(IReadOnlyList<BlockHeader> headers, ReadOnlySpan<UInt256?> totalDifficulties,
            BlockTreeInsertHeaderOptions headerOptions = BlockTreeInsertHeaderOptions.None)
        {
            if (!CanAcceptNewBlocks)
            {
                throw new BlockTreeNotReadyException();
            }
            _headerStore.BulkInsert(headers);

            bool isOnMainChain = (headerOptions & BlockTreeInsertHeaderOptions.NotOnMainChain) == 0;
            bool beaconInsert = (headerOptions & BlockTreeInsertHeaderOptions.BeaconHeaderMetadata) != 0;
            using ArrayPoolListRef<(ulong, BlockInfo)> blockInfos = new(headers.Count);
            BlockHeader? lowestInsertedBeaconHeader = null;

            for (int i = 0; i < headers.Count; i++)
            {
                BlockHeader header = headers[i];
                BlockInfo blockInfo = TrackInsertedHeader(header, totalDifficulties[i], headerOptions);
                if (beaconInsert && header.Number < (lowestInsertedBeaconHeader?.Number ?? ulong.MaxValue))
                {
                    lowestInsertedBeaconHeader = header;
                }

                blockInfos.Add((header.Number, blockInfo));
            }

            UpdateOrCreateLevel(blockInfos, isOnMainChain);

            // Moved only after the levels are stored, so a crash cannot leave the pointer below headers without levels.
            if (lowestInsertedBeaconHeader is not null)
            {
                LowerLowestInsertedBeaconHeader(lowestInsertedBeaconHeader);
            }
        }

        /// <summary>
        /// Raises the best known and best suggested pointers to an inserted header and builds its level entry.
        /// </summary>
        private BlockInfo TrackInsertedHeader(BlockHeader header, UInt256? totalDifficulty, BlockTreeInsertHeaderOptions headerOptions)
        {
            BlockInfo blockInfo = new(RequireHash(header), totalDifficulty ?? 0);
            if ((headerOptions & BlockTreeInsertHeaderOptions.BeaconHeaderMetadata) != 0)
            {
                if (header.Number > BestKnownBeaconNumber)
                {
                    BestKnownBeaconNumber = header.Number;
                }

                if (header.Number > (BestSuggestedBeaconHeader?.Number ?? 0))
                {
                    BestSuggestedBeaconHeader = header;
                }

                blockInfo.Metadata |= BlockMetadata.BeaconHeader;
            }
            else
            {
                if (header.Number > BestKnownNumber)
                {
                    BestKnownNumber = header.Number;
                }

                if (header.Number > (BestSuggestedHeader?.Number ?? 0))
                {
                    BestSuggestedHeader = header;
                }
            }

            if ((headerOptions & BlockTreeInsertHeaderOptions.BeaconBodyMetadata) != 0)
            {
                blockInfo.Metadata |= BlockMetadata.BeaconBody;
            }

            if ((headerOptions & BlockTreeInsertHeaderOptions.MoveToBeaconMainChain) != 0)
            {
                blockInfo.Metadata |= BlockMetadata.BeaconMainChain;
            }

            return blockInfo;
        }

        /// <remarks>
        /// Compares and sets under a lock, so a lower pointer that a concurrent insert stores during a level write is not overwritten.
        /// </remarks>
        private void LowerLowestInsertedBeaconHeader(BlockHeader header)
        {
            using Lock.Scope _ = _lowestInsertedBeaconHeaderLock.EnterScope();
            if (header.Number < (LowestInsertedBeaconHeader?.Number ?? ulong.MaxValue))
            {
                if (Logger.IsTrace)
                    Logger.Trace(
                        $"LowestInsertedBeaconHeader changed, old: {LowestInsertedBeaconHeader?.Number}, new: {header.Number}");
                LowestInsertedBeaconHeader = header;
            }
        }

        public AddBlockResult Insert(Block block, BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None,
            BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None, WriteFlags blockWriteFlags = WriteFlags.None)
        {
            bool skipCanAcceptNewBlocks = (insertBlockOptions & BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks) != 0;
            if (!CanAcceptNewBlocks)
            {
                if (Logger.IsTrace) Logger.Trace($"Block tree in cannot accept new blocks mode. SkipCanAcceptNewBlocks: {skipCanAcceptNewBlocks}, Block {block}");
            }

            if (!CanInsertBlock(block.Header, insertBlockOptions)) return AddBlockResult.CannotAccept;

            _blockStore.Insert(block, writeFlags: blockWriteFlags);
            _headerStore.InsertBlockNumber(RequireHash(block.Header), block.Number);
            _balStore.InsertFromBlock(block);

            InsertHeaderIfRequested(block.Header, insertBlockOptions, insertHeaderOptions);

            return AddBlockResult.Added;
        }

        /// <inheritdoc/>
        public AddBlockResult Insert(BlockHeader header, ReadOnlySpan<byte> body, BlockTreeInsertBlockOptions insertBlockOptions = BlockTreeInsertBlockOptions.None,
            BlockTreeInsertHeaderOptions insertHeaderOptions = BlockTreeInsertHeaderOptions.None, WriteFlags bodiesWriteFlags = WriteFlags.None)
        {
            if (!CanInsertBlock(header, insertBlockOptions)) return AddBlockResult.CannotAccept;

            _blockStore.Insert(header, body, bodiesWriteFlags);
            _headerStore.InsertBlockNumber(header.Hash!, header.Number);

            InsertHeaderIfRequested(header, insertBlockOptions, insertHeaderOptions);

            return AddBlockResult.Added;
        }

        private bool CanInsertBlock(BlockHeader header, BlockTreeInsertBlockOptions options)
        {
            if (!CanAcceptNewBlocks && (options & BlockTreeInsertBlockOptions.SkipCanAcceptNewBlocks) == 0)
            {
                return false;
            }

            if (header.Number == _genesisBlockNumber)
            {
                throw new InvalidOperationException("Genesis block should not be inserted.");
            }

            return true;
        }

        private void InsertHeaderIfRequested(BlockHeader header, BlockTreeInsertBlockOptions blockOptions, BlockTreeInsertHeaderOptions headerOptions)
        {
            if ((blockOptions & BlockTreeInsertBlockOptions.SaveHeader) != 0)
            {
                Insert(header, null, headerOptions);
            }
        }

        protected virtual AddBlockResult Suggest(Block? block, BlockHeader header, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess)
        {
            bool shouldProcess = options.ContainsFlag(BlockTreeSuggestOptions.ShouldProcess);
            bool fillBeaconBlock = options.ContainsFlag(BlockTreeSuggestOptions.FillBeaconBlock);
            bool setAsMain = options.ContainsFlag(BlockTreeSuggestOptions.ForceSetAsMain) ||
                             !options.ContainsFlag(BlockTreeSuggestOptions.ForceDontSetAsMain) && !shouldProcess;

            if (Logger.IsTrace) Logger.Trace($"Suggesting a new block. BestSuggestedBlock {BestSuggestedBody}, Head: {Head}, Block {block?.ToString(Block.Format.FullHashAndNumber)}. ShouldProcess: {shouldProcess}, TryProcessKnownBlock: {fillBeaconBlock}, SetAsMain {setAsMain}");

#if DEBUG
            /* this is just to make sure that we do not fall into this trap when creating tests */
            if (header.StateRoot is null && !header.IsGenesis)
            {
                throw new InvalidDataException($"State root is null in {header.ToString(BlockHeader.Format.Short)}");
            }
#endif

            if (header.Hash is null)
            {
                throw new InvalidOperationException("An attempt to suggest a header with a null hash.");
            }

            if (!CanAcceptNewBlocks)
            {
                return AddBlockResult.CannotAccept;
            }

            if (_invalidHeaders.Contains(header.Hash))
            {
                return AddBlockResult.InvalidBlock;
            }

            bool isKnown = IsKnownBlock(header.Number, header.Hash);
            if (IsKnownBlockAtOrBelowBestSuggestedHeader(header, isKnown))
            {
                // A known header says nothing about the payloads hanging off it: fast sync inserts headers ahead of
                // bodies and access lists, so this can still be the first time either arrives. Persist rather than
                // discard - once a feed has finished its descent nothing fetches its payload again. The two feeds
                // descend independently, so each write needs its own presence check.
                // History pruning drops bodies and access lists while keeping levels and headers, so "known header,
                // no payload" also describes a pruned block; no cutoff check is needed because that cutoff sits far
                // below the head that Suggest callers work near, while below-cutoff payloads arrive through Insert.
                if (block is not null)
                {
                    // The header too: a crash can lose a block's deferred header after its chain level is written.
                    // Queued ahead of the body, as below.
                    if (_headerStore.Get(header.Hash, shouldCache: false, blockNumber: header.Number) is null)
                    {
                        _headerStore.InsertDeferred(header);
                    }

                    if (!_blockStore.HasBlock(header.Number, header.Hash))
                    {
                        _blockStore.InsertDeferred(block);
                    }

                    if ((block.EncodedBlockAccessList is not null || block.BlockAccessList is not null) &&
                        !_balStore.Exists(header.Number, header.Hash))
                    {
                        _balStore.InsertFromBlockDeferred(block);
                    }
                }

                if (Logger.IsTrace) Logger.Trace($"Block {header.ToString(BlockHeader.Format.FullHashAndNumber)} already known.");
                return AddBlockResult.AlreadyKnown;
            }

            bool parentExists = IsKnownBlock(header.Number - 1, header.ParentHash!) ||
                                IsKnownBeaconBlock(header.Number - 1, header.ParentHash!);
            if (!header.IsGenesis && !parentExists)
            {
                if (Logger.IsTrace) Logger.Trace($"Could not find parent ({header.ParentHash}) of block {header.Hash}");
                return AddBlockResult.UnknownParent;
            }

            UInt256 totalDifficulty = CalculateTotalDifficulty(header);

            if (block is not null && block.Hash is null)
            {
                throw new InvalidOperationException("An attempt to suggest block with a null hash.");
            }

            // A known block may still lack its header: the chain level that makes it known is written at once, while
            // its deferred header is lost in a crash before the write. Suggesting the block again writes the header,
            // as the already-known path above writes a missing body.
            if (!isKnown || (block is not null && _headerStore.Get(header.Hash, shouldCache: false, blockNumber: header.Number) is null))
            {
                // Deferred with the body: the engine API path waits for neither database write. Queued ahead of it, as
                // the deferred writer runs its queue in order: a crash between the two writes then leaves a header
                // without its body, which the block tree loads as before, never a body without its header, which it
                // takes for corruption.
                if (block is not null) _headerStore.InsertDeferred(header);
                else _headerStore.Insert(header);
            }

            if (block is not null)
            {
                // Body and BAL persistence defer off the engine API path; visibility stays synchronous via
                // each store's pending overlay, and the live block's BAL is freed synchronously as before.
                _blockStore.InsertDeferred(block);
                _balStore.InsertFromBlockDeferred(block);
            }

            if (!isKnown || fillBeaconBlock)
            {
                BlockInfo blockInfo = new(header.Hash, totalDifficulty);
                UpdateOrCreateLevel(header.Number, blockInfo, setAsMain);
                NewSuggestedBlock?.Invoke(this, new BlockEventArgs(block!));
            }

            if (header.IsGenesis)
            {
                Genesis = header;
                BestSuggestedHeader = header;
            }

            if (block is not null)
            {
                bool bestSuggestedImprovementSatisfied = BestSuggestedImprovementRequirementsSatisfied(header);
                if (bestSuggestedImprovementSatisfied && !IsLighterPreMergeThanBestSuggestedHeader(totalDifficulty))
                {
                    if (Logger.IsTrace) Logger.Trace($"New best suggested block. PreviousBestSuggestedBlock {BestSuggestedBody}, Block TD {totalDifficulty}, Head: {Head}, Block {block.ToString(Block.Format.FullHashAndNumber)}");
                    BestSuggestedHeader = block.Header;

                    if (block.IsPostMerge)
                    {
                        BestSuggestedBody = block;
                    }
                }

                if (shouldProcess && (bestSuggestedImprovementSatisfied || header.IsGenesis || fillBeaconBlock))
                {
                    BestSuggestedBody = block;
                    NewBestSuggestedBlock?.Invoke(this, new BlockEventArgs(block)
                    {
                        NonBlockingProcessing = options.ContainsFlag(BlockTreeSuggestOptions.NonBlockingProcessing)
                    });
                }
            }

            return AddBlockResult.Added;
        }

        /// <summary>Tells whether a pre-merge block with <paramref name="totalDifficulty"/> is lighter than <see cref="BestSuggestedHeader"/>.</summary>
        /// <remarks>The improvement check compares against <see cref="BestSuggestedBody"/>, which unprocessed
        /// suggestions never advance, so any lighter pre-merge block would otherwise replace the header. Derived
        /// trees may change header promotion while the existing body-selection policy remains responsible for bodies.</remarks>
        protected virtual bool IsLighterPreMergeThanBestSuggestedHeader(UInt256 totalDifficulty) =>
            !BlockExtensions.IsPostTTD(totalDifficulty, SpecProvider) && totalDifficulty < FindTotalDifficulty(BestSuggestedHeader);

        /// <summary>Tells whether <paramref name="header"/> is one <see cref="Suggest"/> answers with
        /// <see cref="AddBlockResult.AlreadyKnown"/> rather than adding.</summary>
        /// <remarks>Derived trees may return <see langword="false"/> for a known header when an external policy
        /// needs the normal suggestion and promotion path to reconsider it.</remarks>
        /// <param name="isKnown">The caller's <see cref="IsKnownBlock"/> result for <paramref name="header"/>, taken as
        /// a parameter because callers already need it for their own branches; this method does not re-derive it, so
        /// passing a value read for another header or before a concurrent insert gives a wrong answer.</param>
        /// <param name="header">The block header to compare with the best suggested header.</param>
        protected virtual bool IsKnownBlockAtOrBelowBestSuggestedHeader(BlockHeader header, bool isKnown) =>
            isKnown && (BestSuggestedHeader?.Number ?? 0) >= header.Number;

        public AddBlockResult SuggestHeader(BlockHeader header) => Suggest(null, header);

        public async ValueTask<AddBlockResult> SuggestBlockAsync(Block block, BlockTreeSuggestOptions suggestOptions = BlockTreeSuggestOptions.ShouldProcess)
        {
            if (!WaitForReadinessToAcceptNewBlock.IsCompleted)
            {
                await WaitForReadinessToAcceptNewBlock;
            }

            return SuggestBlock(block, suggestOptions);
        }

        public AddBlockResult SuggestBlock(Block block, BlockTreeSuggestOptions options = BlockTreeSuggestOptions.ShouldProcess)
        {
            if (Genesis is null && !block.IsGenesis)
            {
                throw new InvalidOperationException("Block tree should be initialized with genesis before suggesting other blocks.");
            }

            return Suggest(block, block.Header, options);
        }

        public BlockHeader? FindHeader(ulong number, BlockTreeLookupOptions options)
        {
            Hash256? blockHash = GetBlockHashOnMainOrBestDifficultyHash(number);
            return blockHash is null ? null : FindHeader(blockHash, options, blockNumber: number);
        }

        /// <inheritdoc/>
        /// <remarks>A level outside the cached window is read without caching it, as long scans read many.</remarks>
        public BlockHeader? FindCanonicalHeaderIfBloomMatches(ulong blockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, out bool found)
        {
            if (!ShouldCache(blockNumber)) return FindUncachedCanonicalHeaderIfBloomMatches(blockNumber, bloomMatches, out found);

            long deletions = Volatile.Read(ref _deletions);
            if (LoadLevel(blockNumber)?.MainChainBlock is not { } blockInfo || blockInfo.BlockHash == Keccak.Zero)
            {
                found = false;
                return null;
            }

            BlockHeader? header = _headerStore.GetIfBloomMatches(blockInfo.BlockHash, blockNumber, bloomMatches, out found);
            if (header is not null)
            {
                header.Hash ??= blockInfo.BlockHash;
                _headerStore.Cache(header);
                if (OverlappedDeletion(deletions)) (_headerStore as IClearableCache)?.ClearCache();
            }

            return header;
        }

        private BlockHeader? FindUncachedCanonicalHeaderIfBloomMatches(ulong blockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, out bool found)
        {
            if (!_chainLevelInfoRepository.TryGetMainChainBlockWithoutCaching(blockNumber, out ValueHash256 blockHash, out _)
                || blockHash == Keccak.Zero.ValueHash256)
            {
                found = false;
                return null;
            }

            BlockHeader? header = _headerStore.GetIfBloomMatches(in blockHash, blockNumber, bloomMatches, out found);
            if (header is not null)
            {
                header.Hash ??= new Hash256(in blockHash);
            }

            return header;
        }

        /// <inheritdoc/>
        /// <remarks>The levels and headers outside the cached window are read in one batch each, without caching them.</remarks>
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            IBlockFinder.FindConsecutiveCanonicalHeadersIfBloomMatches(this, firstBlockNumber, bloomMatches, headers, found);

        /// <inheritdoc/>
        /// <remarks>The levels and headers outside the cached window are read in one batch each, without caching them.</remarks>
        public void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found)
        {
            ReadOnlySpan<ulong> blockNumberSpan = blockNumbers.Span;
            Span<BlockHeader?> headerSpan = headers.Span;
            Span<bool> foundSpan = found.Span;
            ArgumentOutOfRangeException.ThrowIfNotEqual(headerSpan.Length, blockNumberSpan.Length);
            ArgumentOutOfRangeException.ThrowIfNotEqual(foundSpan.Length, blockNumberSpan.Length);

            using ArrayPoolListRef<ulong> uncachedNumbers = new(blockNumberSpan.Length);
            using ArrayPoolListRef<int> uncachedIndexes = new(blockNumberSpan.Length);
            for (int i = 0; i < blockNumberSpan.Length; i++)
            {
                ulong number = blockNumberSpan[i];
                if (ShouldCache(number))
                {
                    headerSpan[i] = FindCanonicalHeaderIfBloomMatches(number, bloomMatches, out foundSpan[i]);
                }
                else
                {
                    headerSpan[i] = null;
                    foundSpan[i] = false;
                    uncachedNumbers.Add(number);
                    uncachedIndexes.Add(i);
                }
            }

            int count = uncachedNumbers.Count;
            if (count == 0) return;

            if (count == 1)
            {
                headerSpan[uncachedIndexes[0]] = FindUncachedCanonicalHeaderIfBloomMatches(uncachedNumbers[0], bloomMatches, out foundSpan[uncachedIndexes[0]]);
                return;
            }

            using ArrayPoolSpan<ulong> numbers = new(count);
            using ArrayPoolSpan<(ValueHash256 BlockHash, UInt256 TotalDifficulty)> mainChainBlocks = new(count);
            uncachedNumbers.AsSpan().CopyTo(numbers);
            _chainLevelInfoRepository.GetMainChainBlocksWithoutCaching(numbers.AsReadOnlyMemory(), mainChainBlocks.AsMemory());

            using ArrayPoolSpan<ValueHash256> hashes = new(count);
            using ArrayPoolSpan<int> indexes = new(count);
            int stored = 0;
            for (int i = 0; i < count; i++)
            {
                ValueHash256 blockHash = mainChainBlocks[i].BlockHash;
                if (blockHash == Keccak.Zero.ValueHash256) continue;

                hashes[stored] = blockHash;
                numbers[stored] = numbers[i];
                indexes[stored] = uncachedIndexes[i];
                stored++;
            }

            if (stored == 0) return;

            using ArrayPoolSpan<BlockHeader?> storedHeaders = new(stored);
            using ArrayPoolSpan<bool> storedFound = new(stored);
            _headerStore.GetIfBloomMatches(hashes.AsReadOnlyMemory()[..stored], numbers.AsReadOnlyMemory()[..stored], bloomMatches, storedHeaders.AsMemory(), storedFound.AsMemory());
            for (int i = 0; i < stored; i++)
            {
                BlockHeader? header = storedHeaders[i];
                if (header is not null)
                {
                    header.Hash ??= new Hash256(in hashes[i]);
                }

                headerSpan[indexes[i]] = header;
                foundSpan[indexes[i]] = storedFound[i];
            }

            ((Span<BlockHeader?>)storedHeaders).Clear();
        }

        public Hash256? FindBlockHash(ulong blockNumber) => GetBlockHashOnMainOrBestDifficultyHash(blockNumber);

        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => _blockStore.HasBlock(blockNumber, blockHash);

        public BlockHeader? FindHeader(Hash256? blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            if (blockHash is null || blockHash == Keccak.Zero)
            {
                // TODO: would be great to check why this is still needed (maybe it is something archaic)
                return null;
            }

            long deletions = Volatile.Read(ref _deletions);
            BlockHeader? header = _headerStore.Get(blockHash, shouldCache: false, blockNumber: blockNumber);
            if (header is null)
            {
                bool allowInvalid = (options & BlockTreeLookupOptions.AllowInvalid) == BlockTreeLookupOptions.AllowInvalid;
                if (allowInvalid)
                {
                    _invalidHeaders.TryGet(blockHash, out header);
                }

                return header;
            }

            header.Hash ??= blockHash;
            bool createLevelIfMissing = (options & BlockTreeLookupOptions.DoNotCreateLevelIfMissing) == BlockTreeLookupOptions.None;
            bool requiresCanonical = (options & BlockTreeLookupOptions.RequireCanonical) == BlockTreeLookupOptions.RequireCanonical;

            if (requiresCanonical)
            {
                header = IsCanonicalOrCreateLevel(header, blockHash, createLevelIfMissing, nameof(FindHeader)) ? header : null;
            }

            if (header is not null && ShouldCache(header.Number))
            {
                _headerStore.Cache(header);
                if (OverlappedDeletion(deletions)) (_headerStore as IClearableCache)?.ClearCache();
            }

            return header;
        }

        private bool IsCanonicalOrCreateLevel(BlockHeader header, Hash256 blockHash, bool createLevelIfMissing, string scope)
        {
            (BlockInfo? blockInfo, ChainLevelInfo? level) = LoadInfo(header.Number, blockHash, true);
            if (level is null || blockInfo is null)
            {
                // TODO: this is here because storing block data is not transactional
                // TODO: would be great to remove it, he?
                // TODO: we should remove it - readonly method modifies DB
                bool isSearchingForBeaconBlock = (BestKnownBeaconNumber > BestKnownNumber && header.Number > BestKnownNumber);  // if we're searching for beacon block we don't want to create level. We're creating it in different place with beacon metadata
                if (!createLevelIfMissing || isSearchingForBeaconBlock)
                {
                    if (Logger.IsInfo) Logger.Info($"Missing block info - ignoring creation of the level in {scope} scope when head is {Head?.ToString(Block.Format.Short)}. BlockHeader {header.ToString(BlockHeader.Format.FullHashAndNumber)}, CreateLevelIfMissing: {createLevelIfMissing}. BestKnownBeaconNumber: {BestKnownBeaconNumber}, BestKnownNumber: {BestKnownNumber}");
                }
                else
                {
                    if (Logger.IsInfo) Logger.Info($"Missing block info - creating level in {scope} scope when head is {Head?.ToString(Block.Format.Short)}. BlockHeader {header.ToString(BlockHeader.Format.FullHashAndNumber)}, CreateLevelIfMissing: {createLevelIfMissing}. BestKnownBeaconNumber: {BestKnownBeaconNumber}, BestKnownNumber: {BestKnownNumber}");
                    blockInfo = new BlockInfo(blockHash, CalculateTotalDifficulty(header));
                    level = UpdateOrCreateLevel(header.Number, blockInfo, keepExistingMetadata: true);
                }
            }

            return level?.MainChainBlock?.BlockHash.Equals(blockHash) == true;
        }

        /// <returns>
        /// If level has a block on the main chain then returns the block info,otherwise <value>null</value>
        /// </returns>
        public BlockInfo? FindCanonicalBlockInfo(ulong blockNumber)
        {
            ChainLevelInfo? level = LoadLevel(blockNumber);
            if (level is null)
            {
                return null;
            }

            if (level.HasBlockOnMainChain)
            {
                BlockInfo blockInfo = level.BlockInfos[0];
                blockInfo.BlockNumber = blockNumber;
                return blockInfo;
            }

            return null;
        }

        public Hash256? FindHash(ulong number) => GetBlockHashOnMainOrBestDifficultyHash(number);

        public IOwnedReadOnlyList<BlockHeader> FindHeaders(Hash256? blockHash, int numberOfBlocks, int skip, bool reverse)
        {
            if (numberOfBlocks == 0)
            {
                return ArrayPoolList<BlockHeader>.Empty();
            }

            BlockHeader? startHeader = blockHash is null ? null : FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (blockHash is null || startHeader is null)
            {
                return new ArrayPoolList<BlockHeader>(numberOfBlocks, numberOfBlocks);
            }

            HeaderSource source = new(this, startHeader);
            return HeaderWalk.FindHeaders<BlockHeader, HeaderSource>(this, ref source, in blockHash.ValueHash256, startHeader.Number, numberOfBlocks, skip, reverse);
        }

        private struct HeaderSource(BlockTree tree, BlockHeader startHeader) : IHeaderWalkSource<BlockHeader>
        {
            // The walk mostly asks for the parent of the last header found, so its hash object is reused
            private Hash256? _parentHash;

            public bool TryGet(in ValueHash256 hash, Hash256? hashObject, ulong number, [MaybeNullWhen(false)] out BlockHeader header, out ValueHash256 parentHash)
            {
                header = hash == startHeader.Hash
                    ? startHeader
                    : tree.FindHeader(hashObject ?? (hash == _parentHash ? _parentHash : new Hash256(in hash)), BlockTreeLookupOptions.TotalDifficultyNotNeeded, number);
                _parentHash = header?.ParentHash;
                parentHash = _parentHash;
                return header is not null;
            }
        }

        private Hash256? GetBlockHashOnMainOrBestDifficultyHash(ulong blockNumber)
        {
            ChainLevelInfo? level = LoadLevel(blockNumber);
            if (level is null)
            {
                return null;
            }

            if (level.HasBlockOnMainChain)
            {
                return level.BlockInfos[0].BlockHash;
            }

            bool IsPostMerge(Block? block) => SpecProvider.TerminalTotalDifficulty is { } ttd
                                              && (FindTotalDifficulty(block?.Header) ?? UInt256.Zero) >= ttd;

            // Post-merge: TD never increases, so the best-TD fallback cannot distinguish canonical from orphaned.
            if (IsPostMerge(Head))
            {
                return null;
            }

            // Pre-merge: the block with the highest total difficulty is canonical by PoW rule.
            UInt256 bestDifficultySoFar = UInt256.Zero;
            Hash256? bestHash = null;
            for (int i = 0; i < level.BlockInfos.Length; i++)
            {
                BlockInfo current = level.BlockInfos[i];
                if (current.TotalDifficulty >= bestDifficultySoFar)
                {
                    bestDifficultySoFar = current.TotalDifficulty;
                    bestHash = current.BlockHash;
                }
            }

            return bestHash;
        }

        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options)
        {
            Hash256? hash = GetBlockHashOnMainOrBestDifficultyHash(blockNumber);
            return FindBlock(hash, options, blockNumber: blockNumber);
        }

        public void ReportBadBlock(Block badBlock)
        {
            if (badBlock.Hash is null)
            {
                if (Logger.IsWarn) Logger.Warn($"{nameof(ReportBadBlock)} call has been made for a block with a null hash.");
                return;
            }

            _invalidHeaders.Set(badBlock.Hash, badBlock.Header);
            _badBlockStore.Insert(badBlock);
        }

        public void DeleteInvalidBlock(Block invalidBlock)
        {
            if (invalidBlock.Hash is null)
            {
                if (Logger.IsWarn) Logger.Warn($"{nameof(DeleteInvalidBlock)} call has been made for a block with a null hash.");
                return;
            }

            if (Logger.IsDebug) Logger.Debug($"Deleting invalid block {invalidBlock.ToString(Block.Format.FullHashAndNumber)}");

            ReportBadBlock(invalidBlock);
            DeleteBranchFrom(invalidBlock.Hash);
        }

        public void DeleteBranchWithoutBadBlockReport(BlockHeader branchRoot)
        {
            if (branchRoot.Hash is null)
            {
                if (Logger.IsWarn) Logger.Warn($"{nameof(DeleteBranchWithoutBadBlockReport)} call has been made for a block with a null hash.");
                return;
            }

            if (Logger.IsDebug) Logger.Debug($"Deleting branch from {branchRoot.ToString(BlockHeader.Format.FullHashAndNumber)}");

            DeleteBranchFrom(branchRoot.Hash);
        }

        private void DeleteBranchFrom(Hash256 branchRootHash)
        {
            BestSuggestedHeader = Head?.Header;
            BestSuggestedBody = Head;

            BlockAcceptingNewBlocks();
            BeginDeletion();

            try
            {
                DeleteBlocks(branchRootHash);
            }
            finally
            {
                EndDeletion();
                ReleaseAcceptingNewBlocks();
            }
        }

        public void DeleteOldBlockRange(ulong fromInclusive, ulong toExclusive)
            => _blockStore.DeleteRange(fromInclusive, toExclusive);

        /// <inheritdoc/>
        public void DeleteOldBlockRanges(IReadOnlyList<(ulong FromInclusive, ulong ToExclusive)> ranges)
            => _blockStore.DeleteRanges(ranges);

        public void DeleteOldBlock(ulong blockNumber, Hash256 blockHash)
            => _blockStore.Delete(blockNumber, blockHash);

        private void DeleteBlocks(Hash256 deletePointer)
        {
            BlockHeader? deleteHeader = FindHeader(deletePointer, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (deleteHeader is null)
            {
                if (Logger.IsWarn) Logger.Warn($"Cannot delete invalid block {deletePointer} - block has not been added to the database or has already been deleted.");
                return;
            }

            if (deleteHeader.Hash is null)
            {
                if (Logger.IsWarn) Logger.Warn($"Cannot delete invalid block {deletePointer} - black has a null hash.");
                return;
            }

            ulong currentNumber = deleteHeader.Number;
            ArrayPoolList<Hash256> currentHashes = new(1) { deleteHeader.Hash };
            ulong highestRemainingLevel = currentNumber.SaturatingSub(1ul);
            ChainLevelInfo? nextLevel = null;

            CanonicalMutationState mutatedCanonical = default;
            try
            {
                using BatchWrite batch = _chainLevelInfoRepository.StartBatch();
                (ulong observedHighWater, long observedGeneration) = SnapshotHighestCanonicalLevel();
                while (true)
                {
                    ChainLevelInfo? currentLevel = nextLevel ?? LoadLevel(currentNumber);
                    nextLevel = LoadLevel(currentNumber + 1);

                    bool shouldRemoveLevel = false;
                    if (currentLevel is not null) // preparing update of the level (removal of the invalid branch block)
                    {
                        if (currentLevel.MainChainBlock is { } mainBlock && currentHashes.Contains(mainBlock.BlockHash))
                        {
                            BeginCanonicalMutation(ref mutatedCanonical, currentNumber);
                        }

                        BlockInfo[] remainingBlockInfos = currentLevel.BlockInfos.Where(bi => !currentHashes.Contains(bi.BlockHash)).ToArray();
                        if (remainingBlockInfos.Length == 0)
                        {
                            shouldRemoveLevel = true;
                        }
                        else
                        {
                            currentLevel.BlockInfos = remainingBlockInfos;
                            highestRemainingLevel = currentNumber;
                        }
                    }

                    // just finding what the next descendants will be
                    ArrayPoolList<Hash256> nextHashes = nextLevel is null ? ArrayPoolList<Hash256>.Empty() : FindChildren(nextLevel, currentHashes);

                    UpdateDeletePointer(nextHashes.Count == 0 ? null : nextHashes[0]);

                    if (shouldRemoveLevel)
                    {
                        _chainLevelInfoRepository.Delete(currentNumber, batch);
                    }
                    else if (currentLevel is not null)
                    {
                        _chainLevelInfoRepository.PersistLevel(currentNumber, currentLevel, batch);
                    }

                    foreach (Hash256 currentHash in currentHashes)
                    {
                        if (Logger.IsInfo) Logger.Info($"Deleting invalid block {currentHash} at level {currentNumber}");
                        _blockStore.Delete(currentNumber, currentHash);
                        _headerStore.Delete(currentHash);
                        _balStore.Delete(currentNumber, currentHash);
                    }

                    currentHashes.Dispose();
                    if (nextHashes.Count == 0)
                    {
                        nextHashes.Dispose();
                        break;
                    }

                    currentNumber++;
                    currentHashes = nextHashes;
                }

                if (BestKnownNumber <= currentNumber)
                {
                    BestKnownNumber = Math.Min(BestKnownNumber, highestRemainingLevel);
                }

                if (observedHighWater <= currentNumber)
                {
                    ClampHighestCanonicalLevel(highestRemainingLevel, observedGeneration);
                }
            }
            finally
            {
                if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
            }
        }

        private ArrayPoolList<Hash256> FindChildren(ChainLevelInfo level, ArrayPoolList<Hash256> parentHashes)
        {
            ArrayPoolList<Hash256> childHashes = new(0);
            for (int i = 0; i < level.BlockInfos.Length; i++)
            {
                Hash256 potentialChildHash = level.BlockInfos[i].BlockHash;
                BlockHeader? potentialChild = FindHeader(potentialChildHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
                if (potentialChild is null)
                {
                    if (Logger.IsWarn) Logger.Warn($"Block with hash {potentialChildHash} has been found on chain level but its header is missing from the DB.");
                    continue;
                }

                if (potentialChild.ParentHash is not null && parentHashes.Contains(potentialChild.ParentHash))
                {
                    childHashes.Add(potentialChildHash);
                }
            }

            return childHashes;
        }

        public bool IsMainChain(BlockHeader blockHeader) =>
            LoadLevel(blockHeader.Number)?.MainChainBlock?.BlockHash.Equals(blockHeader.Hash) == true;

        private struct CanonicalMutationState
        {
            public bool Active;
            public ulong MinLevel;
        }

        private const int CanonicalMutationHistorySize = 64;
        private readonly Lock _canonicalMutationHistoryLock = new();
        private readonly (long Version, ulong MinLevel)[] _canonicalMutationHistory = new (long, ulong)[CanonicalMutationHistorySize];
        private int _canonicalMutationHistoryHead;
        private int _canonicalMutationHistoryCount;
        private long _canonicalChanges;
        private int _activeCanonicalMutations;

        /// <inheritdoc/>
        public long CanonicalChainVersion
        {
            get
            {
                long v1 = Volatile.Read(ref _canonicalChanges);
                int active = Volatile.Read(ref _activeCanonicalMutations);
                long v2 = Volatile.Read(ref _canonicalChanges);
                return active != 0 || v1 != v2 ? IBlockFinder.InFlightCanonicalMutationVersion : v1;
            }
        }

        /// <inheritdoc/>
        public bool IsCanonicalUnchangedThrough(long fromVersion, long toVersion, ulong maxBlockNumber)
        {
            if (fromVersion < 0 || toVersion < 0 || toVersion < fromVersion) return false;
            if (fromVersion == toVersion) return true;

            using (_canonicalMutationHistoryLock.EnterScope())
            {
                if (_canonicalMutationHistoryCount == 0) return false;

                int oldestIdx = (_canonicalMutationHistoryHead - _canonicalMutationHistoryCount + CanonicalMutationHistorySize) % CanonicalMutationHistorySize;
                if (_canonicalMutationHistoryCount == CanonicalMutationHistorySize
                    && _canonicalMutationHistory[oldestIdx].Version > fromVersion)
                {
                    return false;
                }

                bool coveredEnd = false;
                for (int i = 0; i < _canonicalMutationHistoryCount; i++)
                {
                    int idx = (oldestIdx + i) % CanonicalMutationHistorySize;
                    (long version, ulong minLevel) = _canonicalMutationHistory[idx];
                    if (version <= fromVersion) continue;
                    if (version > toVersion) break;
                    if (minLevel <= maxBlockNumber) return false;
                    if (version == toVersion) coveredEnd = true;
                }

                return coveredEnd;
            }
        }

        private void BeginCanonicalMutation(ref CanonicalMutationState state, ulong levelNumber)
        {
            if (!state.Active)
            {
                state.Active = true;
                state.MinLevel = levelNumber;
                Interlocked.Increment(ref _activeCanonicalMutations);
                Interlocked.Increment(ref _canonicalChanges);
            }
            else if (levelNumber < state.MinLevel)
            {
                state.MinLevel = levelNumber;
            }
        }

        private void EndCanonicalMutation(in CanonicalMutationState state)
        {
            using (_canonicalMutationHistoryLock.EnterScope())
            {
                long endVersion = Interlocked.Increment(ref _canonicalChanges);
                _canonicalMutationHistory[_canonicalMutationHistoryHead] = (endVersion, state.MinLevel);
                _canonicalMutationHistoryHead = (_canonicalMutationHistoryHead + 1) % CanonicalMutationHistorySize;
                if (_canonicalMutationHistoryCount < CanonicalMutationHistorySize) _canonicalMutationHistoryCount++;
            }
            Interlocked.Decrement(ref _activeCanonicalMutations);
        }

        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true)
        {
            BlockHeader? header = FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            return header is not null
                ? IsMainChain(header)
                : throwOnMissingHash
                    ? throw new InvalidOperationException($"Not able to retrieve block number for an unknown block {blockHash}")
                    : false;
        }

        public BlockHeader? FindBestSuggestedHeader() => BestSuggestedHeader;

        public bool WasProcessed(ulong number, Hash256 blockHash)
        {
            ChainLevelInfo? levelInfo = LoadLevel(number) ?? throw new InvalidOperationException($"Not able to find block {blockHash} from an unknown level {number}");
            int? index = levelInfo.FindIndex(blockHash) ?? throw new InvalidOperationException($"Not able to find block {blockHash} index on the chain level");
            return levelInfo.BlockInfos[index.Value].WasProcessed;
        }

        public void MarkChainAsProcessed(IReadOnlyList<Block> blocks)
        {
            if (blocks.Count == 0)
            {
                return;
            }

            using BatchWrite batch = _chainLevelInfoRepository.StartBatch();

            for (int i = 0; i < blocks.Count; i++)
            {
                Block block = blocks[i];
                if (ShouldCache(block.Number))
                {
                    _blockStore.Cache(block);
                    _headerStore.Cache(block.Header);
                }

                ChainLevelInfo? level = LoadLevel(block.Number);
                int? index = (level?.FindIndex(RequireHash(block.Header))) ?? throw new InvalidOperationException($"Cannot mark unknown block {block.ToString(Block.Format.FullHashAndNumber)} as processed");
                BlockInfo info = level.BlockInfos[index.Value];
                info.WasProcessed = true;
                _chainLevelInfoRepository.PersistLevel(block.Number, level, batch);
            }
        }

        public bool TryUpdateMainChain(BlockHeader newHead, bool wereProcessed, bool forceUpdateHeadBlock = false, params ReadOnlySpan<Block> preloadedBlocks)
        {
            if (!_mutationLock.TryEnter(out BlockTreeMutationLock.Scope mutation)) return false;
            using BlockTreeMutationLock.Scope mutationScope = mutation;
            PreloadedBlockLookup cache = PreloadedBlockLookup.Build(preloadedBlocks);

            // The head must have a body to be moved onto the main chain - preloaded by the caller or already in
            // the store (the walk below checks every ancestor the same way). Fail fast here rather than throwing
            // later when GetBlock can't load it.
            if (!cache.TryGet(newHead.Hash!, out _) && !_blockStore.HasBlock(newHead.Number, newHead.Hash!))
            {
                return false;
            }

            // Walk back from the new head, collecting the branch of headers down to the current main chain.
            // Only headers are loaded here, so this stays cheap regardless of reorg depth. A missing
            // predecessor means we cannot complete the reorg - bail out without mutating anything.
            using ArrayPoolList<BlockHeader> headers = new(16) { newHead };
            BlockHeader current = newHead;
            while (!current.IsGenesis)
            {
                // Prefer the preloaded cache (a full block the caller already holds) over a store lookup.
                bool fromCache = cache.TryGet(current.ParentHash!, out Block? cachedParent);
                BlockHeader? parent = fromCache
                    ? cachedParent!.Header
                    : this.FindParentHeader(current, BlockTreeLookupOptions.DoNotCreateLevelIfMissing);
                if (parent is null)
                {
                    return false;
                }

                // Stop at the reorg's common ancestor - the first parent already on the main chain. Genesis is
                // canonicalized at init (GenesisLoader, and TaikoGenesisBuilder for Taiko), so it is caught here
                // by IsMainChain; we deliberately do not special-case it, so a not-yet-canonical root is moved.
                if (IsMainChain(parent)) break;

                // A header whose body is missing cannot be moved onto the main chain. Preloaded blocks
                // already carry their body, so only store-fetched parents need the check. For a forced (FCU)
                // reorg a missing body means the branch is incomplete; for forward processing it is a
                // header-only beacon gap below the processed block, so we stop and move only the suffix above.
                if (!fromCache && !_blockStore.HasBlock(parent.Number, parent.Hash!))
                {
                    if (forceUpdateHeadBlock) return false;
                    break;
                }

                headers.Add(parent);
                current = parent;
            }

            headers.Reverse(); // ascending order, from the branching point up to the new head
            UpdateMainChainCore(headers, wereProcessed, forceUpdateHeadBlock, cache);
            return true;
        }

        /// <summary>
        /// Test-only: marks exactly the supplied blocks canonical without walking to the current main chain.
        /// </summary>
        /// <remarks>
        /// <see cref="TryUpdateMainChain"/> deliberately validates connectivity (it walks back to a main-chain
        /// ancestor and refuses if a predecessor is missing). Some tests need to stage states that violate that —
        /// e.g. a disconnected fast-sync head, beacon blocks marked canonical above a stale head, or deliberately
        /// inconsistent level markers. This bypass moves exactly the given blocks; do not use it from production.
        /// </remarks>
        internal void MarkBlocksCanonicalForTest(IReadOnlyList<Block> blocks, bool wereProcessed, bool forceUpdateHeadBlock = false)
        {
            if (blocks.Count == 0)
            {
                return;
            }

            bool descending = blocks.Count > 1 && blocks[^1].Number < blocks[0].Number;
            using ArrayPoolList<BlockHeader> headers = new(blocks.Count);
            if (descending)
                for (int i = blocks.Count - 1; i >= 0; i--) headers.Add(blocks[i].Header);
            else
                for (int i = 0; i < blocks.Count; i++) headers.Add(blocks[i].Header);

            UpdateMainChainCore(headers, wereProcessed, forceUpdateHeadBlock, PreloadedBlockLookup.Build(blocks as Block[] ?? [.. blocks]));
        }

        /// <remarks>
        /// <paramref name="headers"/> must be in ascending order and contiguous, ending at the new head.
        /// The chain-level manipulation is header-only; full blocks are loaded one at a time afterwards
        /// (from <paramref name="cache"/> or the store) purely to fire events and write BAL/cache, so peak
        /// memory stays bounded. Events are raised only after the chain-level batch is flushed, so
        /// subscribers always observe committed state.
        /// </remarks>
        private void UpdateMainChainCore(IReadOnlyList<BlockHeader> headers, bool wereProcessed, bool forceUpdateHeadBlock, in PreloadedBlockLookup cache)
        {
            if (headers.Count == 0)
            {
                return;
            }

#if DEBUG
            for (int i = 1; i < headers.Count; i++)
            {
                if (headers[i].Number != headers[i - 1].Number + 1)
                {
                    throw new InvalidOperationException("Update main chain invoked with gaps");
                }
            }
#endif

            ulong lastNumber = headers[^1].Number;
            ulong previousHeadNumber = Head?.Number ?? 0UL;
            Hash256? previousHeadHash = Head?.Hash;
            bool previousHeadRemovedFromMain = false;

            using ArrayPoolListRef<DeferredHeaderEvent> pending = new(headers.Count);
            using ArrayPoolListRef<(ulong Number, Hash256 Hash)> removedFromMain = new(0);
            Block? headBlock = null;

            CanonicalMutationState mutatedCanonical = default;
            try
            {
                using BatchWrite batch = _chainLevelInfoRepository.StartBatch();
                (ulong observedHighWater, long observedGeneration) = SnapshotHighestCanonicalLevel();

                for (ulong levelNumber = previousHeadNumber; levelNumber > lastNumber;)
                {
                    using IOwnedReadOnlyList<ChainLevelInfo?> levels = LoadLevelsDownTo(levelNumber, lastNumber);
                    for (int i = 0; i < levels.Count; i++, levelNumber--)
                    {
                        ChainLevelInfo? level = levels[i];
                        if (level is not null)
                        {
                            if (BlockRemovedFromMain is not null && level.MainChainBlock?.BlockHash is { } removedHash)
                            {
                                removedFromMain.Add((levelNumber, removedHash));
                            }

                            if (level.HasBlockOnMainChain)
                            {
                                BeginCanonicalMutation(ref mutatedCanonical, levelNumber);
                                if (levelNumber == previousHeadNumber) previousHeadRemovedFromMain = true;
                            }
                            level.HasBlockOnMainChain = false;
                            _chainLevelInfoRepository.PersistLevel(levelNumber, level, batch);
                        }
                    }
                }

                // Clear stale canonical markers above the new head left by beacon sync.
                // Only needed on FCU reorgs (forceUpdateHeadBlock == true). During forward sync
                // (BlockDownloader) and forward processing (BlockchainProcessor), the markers above
                // are either not yet set or belong to the same chain and must not be cleared.
                if (forceUpdateHeadBlock && ClearStaleMarkersOnForcedHeadUpdate)
                {
                    ClearStaleMarkersAbove(
                        Math.Max(previousHeadNumber, lastNumber),
                        batch,
                        out _,
                        ref mutatedCanonical,
                        clampTo: lastNumber,
                        snapshot: (observedHighWater, observedGeneration));
                }
                else if (previousHeadNumber > lastNumber && observedHighWater <= previousHeadNumber)
                {
                    ClampHighestCanonicalLevel(lastNumber, observedGeneration);
                }

                for (int i = 0; i < headers.Count; i++)
                {
                    BlockHeader header = headers[i];

                    // Cache the header up front (it is already in hand) so the sync-pivot lookup below and any
                    // sync requests can be served without touching the DB - matching the pre-refactor behavior.
                    if (ShouldCache(header.Number)) _headerStore.Cache(header);

                    Hash256? previousMainHash = MoveHeaderToMain(header, batch, wereProcessed, ref mutatedCanonical);
                    if (header.Number == previousHeadNumber && previousHeadHash is not null && previousMainHash == previousHeadHash && header.Hash != previousHeadHash)
                        previousHeadRemovedFromMain = true;

                    // we only force update head block for the last header in the branch
                    bool forceThisHead = forceUpdateHeadBlock && i == headers.Count - 1;
                    bool isNewHead = wereProcessed && (forceThisHead || header.IsGenesis || HeadImprovementRequirementsSatisfied(header));
                    if (isNewHead)
                    {
                        // Head improvement is evaluated progressively (HeadImprovementRequirementsSatisfied reads the
                        // current Head), so the head must be moved here, inside the batch, before TryUpdateSyncPivot
                        // and any event observes it. Loading one block at a time keeps peak memory bounded.
                        headBlock = GetBlock(cache, header);
                        SetHeadBlock(headBlock);
                    }

                    pending.Add(new DeferredHeaderEvent(header, previousMainHash, isNewHead));
                }
            }
            finally
            {
                if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
            }

            if (previousHeadRemovedFromMain && Head?.Hash != previousHeadHash) Metrics.Reorganizations++;

            TryUpdateSyncPivot();

            foreach ((ulong number, Hash256 hash) in removedFromMain.AsSpan())
            {
                // Header only, so a deep rewind does not load its whole removed branch here.
                BlockHeader? removed = FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber: number);
                if (removed is not null)
                {
                    BlockRemovedFromMain?.Invoke(this, new BlockHeaderEventArgs(removed));
                }
            }

            // Events fire only after the chain-level batch is flushed, so subscribers observe committed state.
            // Blocks are loaded one at a time here (cache hit for preloaded/near-head blocks) and released each
            // iteration, so a deep reorg never materializes its whole branch at once.
            foreach (DeferredHeaderEvent deferred in pending.AsSpan())
            {
                BlockHeader header = deferred.Header;
                Block block = headBlock is not null && headBlock.Hash == header.Hash ? headBlock : GetBlock(cache, header);

                // Deferred so the authoritative generated BAL supersedes any suggested BAL entry from Suggest
                // (the later overlay entry wins; the stale suggested write no-ops). Falls back to synchronous
                // when deferral is off.
                _balStore.InsertFromBlockDeferred(block);

                if (ShouldCache(block.Number)) _blockStore.Cache(block);

                if (deferred.IsNewHead)
                {
                    NewHeadBlock?.Invoke(this, new BlockEventArgs(block));
                }

                Block? previous = deferred.PreviousMainHash is not null && deferred.PreviousMainHash != block.Hash
                    ? FindBlock(deferred.PreviousMainHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, blockNumber: block.Number)
                    : null;
                BlockAddedToMain?.Invoke(this, new BlockReplacementEventArgs(block, previous));
            }

            OnUpdateMainChain?.Invoke(this, new OnUpdateMainChainArgs(headers, wereProcessed));
        }

        /// <remarks>
        /// Lookup over caller-preloaded blocks. The steady-state hot callers (BlockchainProcessor, BlockDownloader)
        /// preload a single block, so a linear span scan is allocation-free and faster than building a dictionary.
        /// Above the threshold we fall back to a Dictionary so deep reorgs stay O(1) per lookup.
        /// </remarks>
        private readonly ref struct PreloadedBlockLookup
        {
            private const int DictionaryThreshold = 8;

            private readonly ReadOnlySpan<Block> _span;
            private readonly Dictionary<Hash256, Block>? _dict;

            private PreloadedBlockLookup(ReadOnlySpan<Block> span, Dictionary<Hash256, Block>? dict)
            {
                _span = span;
                _dict = dict;
            }

            public static PreloadedBlockLookup Build(ReadOnlySpan<Block> preloadedBlocks)
            {
                if (preloadedBlocks.Length == 0) return default;
                if (preloadedBlocks.Length <= DictionaryThreshold) return new PreloadedBlockLookup(preloadedBlocks, null);

                Dictionary<Hash256, Block> dict = [with(preloadedBlocks.Length)];
                foreach (Block block in preloadedBlocks)
                {
                    if (block.Hash is not null) dict[block.Hash] = block;
                }
                return new PreloadedBlockLookup(default, dict);
            }

            public bool TryGet(Hash256 hash, out Block? block)
            {
                if (_dict is not null) return _dict.TryGetValue(hash, out block);

                foreach (Block b in _span)
                {
                    if (b.Hash == hash)
                    {
                        block = b;
                        return true;
                    }
                }

                block = null;
                return false;
            }
        }

        private Block GetBlock(in PreloadedBlockLookup cache, BlockHeader header) =>
            cache.TryGet(header.Hash!, out Block? block)
                ? block!
                : FindBlock(header.Hash!, BlockTreeLookupOptions.DoNotCreateLevelIfMissing, blockNumber: header.Number)
                  ?? throw new InvalidOperationException($"Cannot load block {header.ToString(BlockHeader.Format.FullHashAndNumber)} required to update main chain");

        private readonly record struct DeferredHeaderEvent(BlockHeader Header, Hash256? PreviousMainHash, bool IsNewHead);

        private void TryUpdateSyncPivot()
        {
            BlockHeader? newPivotHeader = FinalizedHash is not null
                ? FindHeader(FinalizedHash, BlockTreeLookupOptions.RequireCanonical)
                : FindHeader((Head?.Number ?? 0UL).SaturatingSub(Reorganization.MaxDepth), BlockTreeLookupOptions.RequireCanonical);

            if (newPivotHeader is null)
            {
                if (Logger.IsTrace) Logger.Trace("Did not update sync pivot because unable to find finalized header");
                return;
            }

            ulong? bestPersisted = _stateBoundary.BestPersistedState;
            if (bestPersisted is null)
            {
                if (Logger.IsTrace) Logger.Trace("Did not update sync pivot because no best persisted state");
                return;
            }

            if (bestPersisted < newPivotHeader.Number)
            {
                if (Logger.IsTrace) Logger.Trace("Best persisted is lower than sync pivot. Using best persisted state as pivot.");
                newPivotHeader = FindHeader(bestPersisted.Value, BlockTreeLookupOptions.RequireCanonical);
            }
            if (newPivotHeader is null) return;

            if (SyncPivot.BlockNumber >= newPivotHeader.Number) return;

            (ulong BlockNumber, Hash256? BlockHash) newSyncPivot = (newPivotHeader.Number, newPivotHeader.Hash);
            SyncPivot = newSyncPivot;
        }

        public void UpdateBeaconMainChain(IReadOnlyList<BlockInfo>? blockInfos, ulong clearBeaconMainChainStartPoint)
        {
            if (blockInfos is null || blockInfos.Count == 0)
                return;

            using BatchWrite batch = _chainLevelInfoRepository.StartBatch();

            ClearBeaconLevelsAbove(blockInfos[^1].BlockNumber, clearBeaconMainChainStartPoint, batch);

            for (int start = 0; start < blockInfos.Count; start += LevelReadChunk)
            {
                int count = Math.Min(LevelReadChunk, blockInfos.Count - start);
                using ArrayPoolListRef<ulong> levelNumbers = new(count);
                for (int k = 0; k < count; k++)
                {
                    levelNumbers.Add(blockInfos[start + k].BlockNumber);
                }

                using IOwnedReadOnlyList<ChainLevelInfo?> levels = _chainLevelInfoRepository.MultiLoadLevel(levelNumbers);
                for (int k = 0; k < count; k++)
                {
                    BlockInfo blockInfo = blockInfos[start + k];
                    ChainLevelInfo? level = levels[k];
                    if (level is not null)
                    {
                        for (int i = 0; i < level.BlockInfos.Length; ++i)
                        {
                            if (level.BlockInfos[i].BlockHash == blockInfo.BlockHash)
                            {
                                level.BlockInfos[i].Metadata |= BlockMetadata.BeaconMainChain;
                            }
                            else
                            {
                                level.BlockInfos[i].Metadata &= ~BlockMetadata.BeaconMainChain;
                            }
                        }

                        _chainLevelInfoRepository.PersistLevel(blockInfo.BlockNumber, level, batch);
                    }
                }
            }
        }

        private void ClearBeaconLevelsAbove(ulong head, ulong upperBound, BatchWrite batch)
        {
            while (head < upperBound)
            {
                ulong highest = head + Math.Min(LevelReadChunk, upperBound - head);
                using IOwnedReadOnlyList<ChainLevelInfo?> levels = LoadLevelsDownTo(highest, head);
                bool found = false;
                for (int k = levels.Count - 1; k >= 0; k--)
                {
                    head++;
                    if (levels[k] is not { } level) continue;
                    found = true;
                    ClearBeaconMarker(head, level, batch);
                }

                if (found || upperBound - head <= LevelReadChunk) continue;

                // An unknown count can mean point reads see more keys than local enumeration.
                long estimate = _blockInfoDb.EstimatedCount;
                if (estimate > 0 && upperBound - head > (ulong)estimate)
                {
                    ClearStoredBeaconLevels(head, upperBound, batch);
                    return;
                }
            }
        }

        [SkipLocalsInit]
        private void ClearStoredBeaconLevels(ulong head, ulong upperBound, BatchWrite batch)
        {
            if (_blockInfoDb is ISortedKeyValueStore sorted)
            {
                // Minimal big-endian keys sort numerically only within a single key width.
                ReadOnlySpan<byte> first = (head + 1).ToBigEndianSpanWithoutLeadingZeros(out ulong firstBuffer);
                ReadOnlySpan<byte> last = upperBound.ToBigEndianSpanWithoutLeadingZeros(out ulong lastBuffer);
                Span<byte> exclusive = stackalloc byte[last.Length + 1];
                last.CopyTo(exclusive);
                exclusive[^1] = 0;
                ReadOnlySpan<byte> endOfLevels = [255, 255, 255, 255, 255, 255, 255, 255, 0];
                if (first.Length == last.Length)
                {
                    Scan(first, exclusive);
                }
                else if (last.Length == first.Length + 1 && first.SequenceCompareTo(last) > 0)
                {
                    // Wider keys wrap to the front of the sorted range. Visit only the two ends.
                    Scan([1], exclusive);
                    Scan(first, endOfLevels);
                }
                else
                {
                    Scan([1], endOfLevels);
                }

                void Scan(ReadOnlySpan<byte> start, ReadOnlySpan<byte> end)
                {
                    using ISortedView view = sorted.GetViewBetween(start, end, ReadFlags.HintCacheMiss);
                    while (view.MoveNext()) Visit(view.CurrentKey);
                }
            }
            else
            {
                foreach (byte[] key in _blockInfoDb.GetAllKeys()) Visit(key);
            }

            void Visit(ReadOnlySpan<byte> key)
            {
                if (key.Length is 0 or > sizeof(ulong) || key[0] == 0) return;
                ulong number = key.ToULongFromBigEndianByteArrayWithoutLeadingZeros();
                if (number > head && number <= upperBound && _chainLevelInfoRepository.LoadLevel(number) is { } stored)
                {
                    ClearBeaconMarker(number, stored, batch);
                }
            }
        }

        private void ClearBeaconMarker(ulong number, ChainLevelInfo level, BatchWrite batch)
        {
            bool changed = false;
            foreach (BlockInfo info in level.BlockInfos)
            {
                if (!info.IsBeaconMainChain) continue;
                info.Metadata &= ~BlockMetadata.BeaconMainChain;
                changed = true;
            }

            if (changed) _chainLevelInfoRepository.PersistLevel(number, level, batch);
        }

        /// <summary>
        /// Loads the levels from <paramref name="highest"/> down to above <paramref name="lowestExclusive"/>, at most
        /// <see cref="LevelReadChunk"/> of them, in that order.
        /// </summary>
        private IOwnedReadOnlyList<ChainLevelInfo?> LoadLevelsDownTo(ulong highest, ulong lowestExclusive)
        {
            int count = (int)Math.Min(LevelReadChunk, highest - lowestExclusive);
            using ArrayPoolListRef<ulong> levelNumbers = new(count);
            for (int i = 0; i < count; i++)
            {
                levelNumbers.Add(highest - (ulong)i);
            }

            return _chainLevelInfoRepository.MultiLoadLevel(levelNumbers);
        }

        public (ulong BlockNumber, Hash256? BlockHash) SyncPivot
        {
            get => _syncPivotStore.SyncPivot;
            set => _syncPivotStore.SyncPivot = value;
        }

        /// <inheritdoc/>
        public void ReplaceSyncPivot((ulong BlockNumber, Hash256 BlockHash) pivot)
        {
            _syncPivotStore.ReplaceSyncPivot(pivot);
            _lowestInsertedHeader = null;
            ResetExecutionHeaderProgress();
        }

        private void ResetExecutionHeaderProgress()
        {
            BestSuggestedBody = Head;
            BestSuggestedHeader = Head?.Header;
            BestKnownNumber = Head?.Number ?? 0;
        }

        public virtual bool IsBetterThanHead(BlockHeader? header)
        {
            if (header is null) return false; // null is never better
            if (header.IsGenesis && Genesis is null) return true; // is genesis

            UInt256? totalDifficulty = FindTotalDifficulty(header);
            UInt256? headTotalDifficulty = FindTotalDifficulty(Head?.Header);
            return totalDifficulty >= SpecProvider.TerminalTotalDifficulty // is post-merge block, we follow engine API
                || totalDifficulty > (headTotalDifficulty ?? 0) // pre-merge rules
                || (totalDifficulty == headTotalDifficulty // when in doubt on difficulty
                    && ((Head?.Number ?? 0L).CompareTo(header.Number) > 0 // pick longer chain
                        || (Head?.Hash ?? Keccak.Zero).CompareTo(header.Hash) > 0)); // or have a deterministic order on hash
        }


        /// <summary>
        /// Marks the block identified by <paramref name="header"/> as the main-chain block at its level.
        /// </summary>
        /// <remarks>
        /// Header-only: it touches the chain level (swap to main, processed flag, bloom) but does not load
        /// the full block or update <see cref="Head"/>. The caller sets the head and raises events.
        /// </remarks>
        /// <returns>The hash of the block that was on main at this level before the move, or null if none.</returns>
        /// <exception cref="InvalidOperationException">Invalid block</exception>
        private Hash256? MoveHeaderToMain(BlockHeader header, BatchWrite batch, bool wasProcessed, ref CanonicalMutationState mutatedCanonical)
        {
            if (Logger.IsTrace) Logger.Trace($"Moving {header.ToString(BlockHeader.Format.Short)} to main");
            if (header.Hash is null)
            {
                throw new InvalidOperationException("An attempt to move to main a block with hash not set.");
            }

            if (header.Bloom is null)
            {
                throw new InvalidOperationException("An attempt to move to main a block with bloom not set.");
            }

            ChainLevelInfo? level = LoadLevel(header.Number);
            int? index = (level?.FindIndex(header.Hash)) ?? throw new InvalidOperationException($"Cannot move unknown block {header.ToString(BlockHeader.Format.FullHashAndNumber)} to main");
            Hash256? hashOfThePreviousMainBlock = level.MainChainBlock?.BlockHash;
            if (hashOfThePreviousMainBlock is not null && hashOfThePreviousMainBlock != header.Hash)
            {
                BeginCanonicalMutation(ref mutatedCanonical, header.Number);
            }

            BlockInfo info = level.BlockInfos[index.Value];
            info.WasProcessed = wasProcessed;
            if (index.Value != 0)
            {
                level.SwapToMain(index.Value);
            }

            level.HasBlockOnMainChain = true;
            _chainLevelInfoRepository.PersistLevel(header.Number, level, batch);
            RaiseHighestCanonicalLevel(header.Number);

            if (header.Number == _genesisBlockNumber)
            {
                Genesis = header;
            }

            if (Logger.IsTrace) Logger.Trace($"Block {header.ToString(BlockHeader.Format.Short)}, TD: {info.TotalDifficulty} added to main chain");

            return hashOfThePreviousMainBlock;
        }

        protected virtual bool HeadImprovementRequirementsSatisfied(BlockHeader header)
        {
            UInt256? totalDifficulty = FindTotalDifficulty(header);

            // before merge TD requirements are satisfied only if TD > block head
            bool preMergeImprovementRequirementSatisfied = totalDifficulty > (FindTotalDifficulty(Head?.Header) ?? 0)
                                                           && (totalDifficulty <
                                                               SpecProvider.TerminalTotalDifficulty
                                                               || SpecProvider.TerminalTotalDifficulty is null);

            // after the merge, we will accept only the blocks with Difficulty = 0. However, during the transition process
            // we can have terminal PoW blocks with Difficulty > 0. That is why we accept everything greater or equal
            // than current head and header.TD >= TTD.
            bool postMergeImprovementRequirementSatisfied = SpecProvider.TerminalTotalDifficulty is not null &&
                                                            totalDifficulty >=
                                                            SpecProvider.TerminalTotalDifficulty;
            return preMergeImprovementRequirementSatisfied || postMergeImprovementRequirementSatisfied;
        }

        protected virtual bool BestSuggestedImprovementRequirementsSatisfied(BlockHeader header)
        {
            if (BestSuggestedHeader is null) return true;

            UInt256? totalDifficulty = FindTotalDifficulty(header);
            bool reachedTtd = BlockExtensions.IsPostTTD(totalDifficulty, SpecProvider);
            bool isPostMerge = header.IsPoS();
            bool tdImproved = totalDifficulty > (FindTotalDifficulty(BestSuggestedBody?.Header) ?? 0);
            bool preMergeImprovementRequirementSatisfied = tdImproved && !reachedTtd;
            bool terminalBlockRequirementSatisfied = tdImproved && reachedTtd && header.IsTerminalBlock(totalDifficulty, SpecProvider) && !Head.IsPoS();
            bool postMergeImprovementRequirementSatisfied = reachedTtd && (BestSuggestedBody?.Number ?? 0) <= header.Number && isPostMerge;

            return preMergeImprovementRequirementSatisfied || terminalBlockRequirementSatisfied || postMergeImprovementRequirementSatisfied;
        }

        public bool IsKnownBlock(ulong number, Hash256 blockHash)
        {
            // Recalculating progress can publish a bound below a concurrently advanced head.
            // The captured canonical head is already downloaded, regardless of that stale bound.
            Block? head = Head;
            if (head is not null && blockHash == head.Hash)
            {
                return number == head.Number;
            }

            if (number > BestKnownNumber)
            {
                return false;
            }

            (BlockInfo? blockInfo, ChainLevelInfo? level) = LoadInfo(number, blockHash, false);
            if (level is null || blockInfo is null) return false;
            return !blockInfo.IsBeaconInfo;
        }

        public bool IsKnownBeaconBlock(ulong number, Hash256 blockHash)
        {
            if (number > BestKnownBeaconNumber)
            {
                return false;
            }

            (BlockInfo? blockInfo, ChainLevelInfo? level) = LoadInfo(number, blockHash, true);
            if (level is null || blockInfo is null) return false;
            return blockInfo.IsBeaconInfo;
        }

        private void UpdateDeletePointer(Hash256? hash)
        {
            if (hash is null)
            {
                _blockInfoDb.Delete(DeletePointerAddressInDb);
            }
            else
            {
                if (Logger.IsDebug) Logger.Debug($"Deleting an invalid block or its descendant {hash}");
                _blockInfoDb.Set(DeletePointerAddressInDb, hash.Bytes);
            }
        }

        public void UpdateHeadBlock(Hash256 blockHash)
        {
            BlockHeader? header = FindHeader(blockHash, BlockTreeLookupOptions.None);
            if (header is not null)
            {
                if (Logger.IsError) Logger.Error($"Block tree override detected - updating head block to {blockHash}.");
                _blockInfoDb.Set(HeadAddressInDb, blockHash.Bytes);
            }
            else
            {
                if (Logger.IsError) Logger.Error($"Block tree override detected - cannot find block: {blockHash}.");
            }
        }

        /// <inheritdoc/>
        public bool TryRewindHead(Hash256 blockHash)
        {
            if (!_mutationLock.TryEnter(out BlockTreeMutationLock.Scope mutation)) return false;
            using BlockTreeMutationLock.Scope mutationScope = mutation;
            Block? block = FindBlock(blockHash, BlockTreeLookupOptions.None);
            if (block?.Hash is null)
            {
                if (Logger.IsWarn) Logger.Warn($"Cannot rewind the head to {blockHash} - the block is unknown or its body is unavailable.");
                return false;
            }

            Block? head = Head;
            if (head is null)
            {
                if (Logger.IsWarn) Logger.Warn($"Cannot rewind the head to {block.ToString(Block.Format.Short)} - there is no current head.");
                return false;
            }

            if (block.Number > head.Number)
            {
                if (Logger.IsWarn) Logger.Warn($"Cannot rewind the head to {block.ToString(Block.Format.Short)} - it is above the current head {head.ToString(Block.Format.Short)}.");
                return false;
            }

            if (!IsMainChain(block.Header))
            {
                if (Logger.IsWarn) Logger.Warn($"Cannot rewind the head to {block.ToString(Block.Format.Short)} - the block is not on the main chain.");
                return false;
            }

            bool isCurrentHead = block.Hash == head.Hash;
            if (!isCurrentHead && Logger.IsWarn) Logger.Warn($"Rewinding the head from {head.ToString(Block.Format.Short)} to {block.ToString(Block.Format.Short)}.");

            BlockAcceptingNewBlocks();
            try
            {
                if (isCurrentHead)
                {
                    CanonicalMutationState mutatedCanonical = default;
                    try
                    {
                        using BatchWrite batch = _chainLevelInfoRepository.StartBatch();
                        ClearStaleMarkersAbove(block.Number, batch, out _, ref mutatedCanonical);
                    }
                    finally
                    {
                        if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
                    }
                }
                // Updating an existing canonical block clears the canonical markers above it.
                else if (!TryUpdateMainChain(block.Header, wereProcessed: true, forceUpdateHeadBlock: true, block))
                {
                    if (Logger.IsWarn) Logger.Warn($"Failed to rewind the head to {block.ToString(Block.Format.Short)}.");
                    return false;
                }

                // Allow a shorter replacement branch to become best suggested.
                BestSuggestedHeader = block.Header;
                BestSuggestedBody = block;
            }
            finally
            {
                ReleaseAcceptingNewBlocks();
            }

            return true;
        }

        private void UpdateHeadBlock(Block block)
        {
            BlockEventArgs args = SetHeadBlock(block);
            NewHeadBlock?.Invoke(this, args);
        }

        // Mutates Head and writes the head hash without raising NewHeadBlock.
        // TryUpdateMainChain raises the event itself after the ChainLevelInfoRepository write batch
        // has been disposed (and therefore flushed) so subscribers always observe committed state.
        private BlockEventArgs SetHeadBlock(Block block)
        {
            if (block.Hash is null)
            {
                throw new InvalidOperationException("Block suggested as the new head block has no hash set.");
            }

            if (block.IsGenesis)
            {
                Genesis = block.Header;
            }

            Head = block;
            _blockInfoDb.Set(HeadAddressInDb, block.Hash.Bytes);
            return new BlockEventArgs(block);
        }

        private ChainLevelInfo UpdateOrCreateLevel(ulong number, BlockInfo blockInfo, bool setAsMain = false, bool keepExistingMetadata = false)
        {
            CanonicalMutationState mutatedCanonical = default;
            try
            {
                using BatchWrite? batch = _chainLevelInfoRepository.StartBatch();

                if (!blockInfo.IsBeaconInfo && number > BestKnownNumber)
                {
                    BestKnownNumber = number;
                }

                ChainLevelInfo? existing = LoadLevel(number, false);
                if (WillReplaceMainChainBlock(existing, blockInfo, setAsMain, keepExistingMetadata))
                {
                    BeginCanonicalMutation(ref mutatedCanonical, number);
                }

                ChainLevelInfo level = StoreInLevel(number, existing, blockInfo, setAsMain, keepExistingMetadata, batch);

                if (setAsMain)
                {
                    RaiseHighestCanonicalLevel(number);
                }

                return level;
            }
            finally
            {
                if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
            }
        }

        private void UpdateOrCreateLevel(in ArrayPoolListRef<(ulong number, BlockInfo blockInfo)> blockInfos, bool setAsMain = false)
        {
            CanonicalMutationState mutatedCanonical = default;
            try
            {
                using BatchWrite? batch = _chainLevelInfoRepository.StartBatch();

                using ArrayPoolListRef<ulong> blockNumbers = blockInfos.Select(b => b.number);

                // Yes, this is measurably faster
                using IOwnedReadOnlyList<ChainLevelInfo?> levels = _chainLevelInfoRepository.MultiLoadLevel(blockNumbers);
                ReadOnlySpan<ChainLevelInfo?> levelsSpan = levels.AsSpan();

                ulong highestCanonical = 0;
                for (int i = 0; i < blockInfos.Count; i++)
                {
                    (ulong number, BlockInfo blockInfo) = blockInfos[i];

                    if (!blockInfo.IsBeaconInfo && number > BestKnownNumber)
                    {
                        BestKnownNumber = number;
                    }

                    ChainLevelInfo? existing = levelsSpan[i];
                    if (WillReplaceMainChainBlock(existing, blockInfo, setAsMain, keepExistingMetadata: false))
                    {
                        BeginCanonicalMutation(ref mutatedCanonical, number);
                    }

                    StoreInLevel(number, existing, blockInfo, setAsMain, keepExistingMetadata: false, batch);

                    if (setAsMain && number > highestCanonical)
                    {
                        highestCanonical = number;
                    }
                }

                if (setAsMain && blockInfos.Count > 0)
                {
                    RaiseHighestCanonicalLevel(highestCanonical);
                }
            }
            finally
            {
                if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
            }
        }

        private static bool WillReplaceMainChainBlock(ChainLevelInfo? existing, BlockInfo blockInfo, bool setAsMain, bool keepExistingMetadata)
        {
            if (existing?.MainChainBlock is not { } prev || prev.BlockHash == blockInfo.BlockHash)
            {
                return false;
            }

            if (setAsMain)
            {
                return true;
            }

            if (!prev.IsBeaconMainChain)
            {
                return false;
            }

            return blockInfo.IsBeaconMainChain
                || ((keepExistingMetadata || blockInfo.IsBeaconInfo) && existing.FindBlockInfo(blockInfo.BlockHash)?.IsBeaconMainChain == true);
        }

        private ChainLevelInfo StoreInLevel(ulong number, ChainLevelInfo? level, BlockInfo blockInfo, bool setAsMain, bool keepExistingMetadata, BatchWrite? batch)
        {
            if (level is not null)
            {
                level.InsertBlockInfo(blockInfo.BlockHash, blockInfo, setAsMain, keepExistingMetadata);
            }
            else
            {
                level = new ChainLevelInfo(false, new[] { blockInfo });
            }

            if (setAsMain)
            {
                level.HasBlockOnMainChain = true;
            }

            _chainLevelInfoRepository.PersistLevel(number, level, batch);
            return level;
        }

        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => LoadInfo(number, blockHash, true);

        private (BlockInfo? Info, ChainLevelInfo? Level) LoadInfo(ulong number, Hash256 blockHash, bool forceLoad)
        {
            ChainLevelInfo? chainLevelInfo = LoadLevel(number, forceLoad);
            return chainLevelInfo is null ? (null, null) : (chainLevelInfo.FindBlockInfo(blockHash), chainLevelInfo);
        }

        private static Hash256 RequireHash(BlockHeader header) =>
            header.Hash ?? throw new InvalidOperationException($"Block header {header.Number} does not have a known hash.");

        private ChainLevelInfo? LoadLevel(ulong number, bool forceLoad = true) =>
            number > Math.Max(BestKnownNumber, BestKnownBeaconNumber) && !forceLoad
                ? null
                : _chainLevelInfoRepository.LoadLevel(number);

        /// <summary>
        /// To make cache useful even when we handle sync requests
        /// </summary>
        /// <param name="number"></param>
        /// <returns></returns>
        private bool ShouldCache(ulong number) =>
            number == _genesisBlockNumber || Head is null || Head.Number < BlockStore.CacheSize || number >= Head.Number - BlockStore.CacheSize;

        public ChainLevelInfo? FindLevel(ulong number) => _chainLevelInfoRepository.LoadLevel(number);

        public Hash256? HeadHash => Head?.Hash;
        public Hash256? GenesisHash => Genesis?.Hash;
        public Hash256? PendingHash => Head?.Hash;
        public Hash256? FinalizedHash { get; private set; }
        public Hash256? SafeHash { get; private set; }
        public ulong LastFinalizedBlockLevel { get; private set; }

        public event EventHandler<FinalizeEventArgs>? BlocksFinalized;

        public Block? FindBlock(Hash256? blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null)
        {
            if (blockHash is null || blockHash == Keccak.Zero)
            {
                return null;
            }

            long deletions = Volatile.Read(ref _deletions);
            Block? block = null;
            blockNumber ??= _headerStore.GetBlockNumber(blockHash);
            if (blockNumber is not null)
            {
                block = _blockStore.Get(
                    blockNumber.Value,
                    blockHash,
                    (options & BlockTreeLookupOptions.ExcludeTxHashes) != 0 ? RlpBehaviors.ExcludeHashes : RlpBehaviors.None,
                    shouldCache: false);
            }

            if (block is null)
            {
                return null;
            }

            bool createLevelIfMissing = (options & BlockTreeLookupOptions.DoNotCreateLevelIfMissing) ==
                                        BlockTreeLookupOptions.None;
            bool requiresCanonical = (options & BlockTreeLookupOptions.RequireCanonical) ==
                                     BlockTreeLookupOptions.RequireCanonical;

            if (requiresCanonical)
            {
                block = IsCanonicalOrCreateLevel(block.Header, blockHash, createLevelIfMissing, nameof(FindBlock)) ? block : null;
            }

            if (block is not null && ShouldCache(block.Number))
            {
                _blockStore.Cache(block);
                _headerStore.Cache(block.Header);
                if (OverlappedDeletion(deletions))
                {
                    (_blockStore as IClearableCache)?.ClearCache();
                    (_headerStore as IClearableCache)?.ClearCache();
                }
            }

            return block;
        }

        /// <summary>Whether a block deletion ran during a lookup that began at <paramref name="deletionsAtLookup"/>.</summary>
        /// <remarks>
        /// Lookups cache what they read without the mutation lock, so one overlapping a deletion can re-cache a block it
        /// has just removed. Call after caching: the fence orders that write before the counter read, so either the
        /// deletion evicts the entry or this sees the deletion and the caller drops the cache.
        /// </remarks>
        private bool OverlappedDeletion(long deletionsAtLookup)
        {
            Interlocked.MemoryBarrier();
            return (uint)deletionsAtLookup != 0 || Volatile.Read(ref _deletions) != deletionsAtLookup;
        }

        private void BeginDeletion() => Interlocked.Increment(ref _deletions);

        private void EndDeletion() => Interlocked.Add(ref _deletions, (1L << 32) - 1);

        private bool IsTotalDifficultyAlwaysZero() =>
            // In some Ethereum tests and possible testnets difficulty of all blocks might be zero
            // We also checking TTD is zero to ensure that block after genesis have zero difficulty
            Genesis?.Difficulty == 0 && SpecProvider.TerminalTotalDifficulty == 0;

        protected UInt256? FindTotalDifficulty(BlockHeader? header) => header is null ? null : GetTotalDifficulty(header);

        /// <inheritdoc/>
        public UInt256? GetTotalDifficulty(BlockHeader header)
        {
            if (header.IsGenesis) return header.Difficulty;
            if (IsTotalDifficultyAlwaysZero()) return UInt256.Zero;
            if (header.Hash is not null && GetStoredTotalDifficulty(header) is { } totalDifficulty) return totalDifficulty;
            return header.ParentHash is not null
                && LoadInfo(header.Number - 1, header.ParentHash, true).Info?.TotalDifficulty is { } parentTotalDifficulty
                && (!parentTotalDifficulty.IsZero || header.Number == 1)
                    ? parentTotalDifficulty + header.Difficulty
                    : null;
        }

        private UInt256? GetStoredTotalDifficulty(BlockHeader header) =>
            LoadInfo(header.Number, header.Hash!, true).Info?.TotalDifficulty is { IsZero: false } totalDifficulty ? totalDifficulty : null;

        /// <summary>
        /// Returns the total difficulty of <paramref name="header"/>, computing and recording it for any ancestors
        /// whose chain level does not have it yet.
        /// </summary>
        private UInt256 CalculateTotalDifficulty(BlockHeader header)
        {
            if (header.IsGenesis)
            {
                return header.Difficulty;
            }

            if (IsTotalDifficultyAlwaysZero())
            {
                if (Logger.IsTrace) Logger.Trace($"Block {header} has zero total difficulty");
                return UInt256.Zero;
            }

            if (GetStoredTotalDifficulty(header) is { } storedTotalDifficulty)
            {
                return storedTotalDifficulty;
            }

            if (Logger.IsTrace) Logger.Trace($"Calculating total difficulty for {header.ToString(BlockHeader.Format.Short)}");

            BlockHeader GetParentHeader(BlockHeader current) =>
                // TotalDifficultyNotNeeded is by design here,
                // if it was absent this would result in recursion, as if parent doesn't already have total difficulty
                // then it would call back to CalculateTotalDifficulty for it
                this.FindParentHeader(current, BlockTreeLookupOptions.TotalDifficultyNotNeeded)
                ?? throw new InvalidOperationException($"An orphaned block on the chain {current}");

            Stack<(BlockHeader Header, bool WasProcessed)> ancestorsWithoutTotalDifficulty = new();
            BlockHeader ancestor = GetParentHeader(header);
            UInt256 ancestorTotalDifficulty;
            while (true)
            {
                if (ancestor.IsGenesis)
                {
                    ancestorTotalDifficulty = ancestor.Difficulty;
                    if (LoadInfo(ancestor.Number, RequireHash(ancestor), true).Info is null)
                    {
                        UpdateOrCreateLevel(ancestor.Number, new BlockInfo(RequireHash(ancestor), ancestor.Difficulty) { WasProcessed = true }, keepExistingMetadata: true);
                    }

                    break;
                }

                BlockInfo? ancestorInfo = LoadInfo(ancestor.Number, RequireHash(ancestor), true).Info;
                if (ancestorInfo?.TotalDifficulty is { IsZero: false } ancestorStoredTotalDifficulty)
                {
                    ancestorTotalDifficulty = ancestorStoredTotalDifficulty;
                    break;
                }

                if (Logger.IsTrace) Logger.Trace($"Calculating total difficulty for {ancestor.ToString(BlockHeader.Format.Short)}");
                ancestorsWithoutTotalDifficulty.Push((ancestor, ancestorInfo?.WasProcessed ?? false));
                ancestor = GetParentHeader(ancestor);
            }

            while (ancestorsWithoutTotalDifficulty.TryPop(out (BlockHeader Header, bool WasProcessed) entry))
            {
                BlockHeader child = entry.Header;
                ancestorTotalDifficulty += child.Difficulty;
                // The stored info differs only in total difficulty, which InsertBlockInfo needs to match to keep the processed flag.
                UpdateOrCreateLevel(child.Number, new BlockInfo(RequireHash(child), ancestorTotalDifficulty) { WasProcessed = entry.WasProcessed }, keepExistingMetadata: true);
                if (Logger.IsTrace) Logger.Trace($"Calculated total difficulty for {child} is {ancestorTotalDifficulty}");
            }

            UInt256 totalDifficulty = ancestorTotalDifficulty + header.Difficulty;
            if (Logger.IsTrace) Logger.Trace($"Calculated total difficulty for {header} is {totalDifficulty}");
            return totalDifficulty;
        }

        public event EventHandler<BlockReplacementEventArgs>? BlockAddedToMain;

        public event EventHandler<BlockHeaderEventArgs>? BlockRemovedFromMain;

        public event EventHandler<OnUpdateMainChainArgs>? OnUpdateMainChain;

        public event EventHandler<BlockEventArgs>? NewBestSuggestedBlock;

        public event EventHandler<BlockEventArgs>? NewSuggestedBlock;

        public event EventHandler<BlockEventArgs>? NewHeadBlock;
        public event EventHandler<IBlockTree.ForkChoiceUpdateEventArgs>? OnForkChoiceUpdated;

        /// <summary>
        /// Can delete a slice of the chain (usually invoked when the chain is corrupted in the DB).
        /// This will only allow to delete a slice starting somewhere before the head of the chain
        /// and ending somewhere after the head (in case there are some hanging levels later).
        /// </summary>
        /// <param name="startNumber">Start level of the slice to delete</param>
        /// <param name="endNumber">End level of the slice to delete</param>
        /// <param name="force">Should it force of deletion of valid blocks</param>
        /// <exception cref="ArgumentException">Thrown when <paramref name="startNumber"/> ot <paramref name="endNumber"/> do not satisfy the slice position rules</exception>
        /// <exception cref="InvalidOperationException">Chain maintenance overlaps the deletion or the replacement head block is unavailable.</exception>
        public int DeleteChainSlice(in ulong startNumber, ulong? endNumber = null, bool force = false)
        {
            if (!_mutationLock.TryEnter(out BlockTreeMutationLock.Scope mutation)) throw new InvalidOperationException("Chain mutation contention or overlapping maintenance; retry the request.");
            using BlockTreeMutationLock.Scope mutationScope = mutation;
            BlockAcceptingNewBlocks();
            BeginDeletion();
            try
            {
                return DeleteChainSliceCore(startNumber, endNumber, force);
            }
            finally
            {
                EndDeletion();
                ReleaseAcceptingNewBlocks();
            }
        }

        private int DeleteChainSliceCore(ulong startNumber, ulong? endNumber, bool force)
        {
            int deleted = 0;
            endNumber ??= BestKnownNumber;

            if (endNumber < startNumber)
            {
                throw new ArgumentException("Start number must be equal or greater end number.", nameof(startNumber));
            }

            if (endNumber - startNumber > IBlockTree.MaxDeletionSpan)
            {
                throw new ArgumentException(
                    $"Cannot delete that many blocks at once (start: {startNumber}, end {endNumber}).",
                    nameof(startNumber));
            }

            if (startNumber < 1)
            {
                throw new ArgumentException("Start number must be strictly greater than 0", nameof(startNumber));
            }

            Block? newHeadBlock = null;

            // we are running these checks before all the deletes
            if (Head?.Number >= startNumber)
            {
                // greater than zero so will not fail
                ChainLevelInfo? chainLevelInfo = _chainLevelInfoRepository.LoadLevel(startNumber - 1) ?? throw new InvalidDataException(
                        $"Chain level {startNumber - 1} does not exist when {startNumber} level exists.");

                // there may be no canonical block marked on this level - then we just hack to genesis
                Hash256? newHeadHash = chainLevelInfo.HasBlockOnMainChain
                    ? chainLevelInfo.BlockInfos[0].BlockHash
                    : Genesis?.Hash;
                newHeadBlock = (newHeadHash is null ? null : FindBlock(newHeadHash, BlockTreeLookupOptions.None,
                    blockNumber: chainLevelInfo.HasBlockOnMainChain ? startNumber - 1 : Genesis?.Number))
                    ?? throw new InvalidOperationException("The replacement head block is unavailable.");
            }

            CanonicalMutationState mutatedCanonical = default;
            try
            {
                using BatchWrite batch = _chainLevelInfoRepository.StartBatch();
                (ulong observedHighWater, long observedGeneration) = SnapshotHighestCanonicalLevel();
                bool sweptAboveNewHead = false;
                if (newHeadBlock is not null)
                {
                    ClearStaleMarkersAbove(
                        newHeadBlock.Number,
                        batch,
                        out sweptAboveNewHead,
                        ref mutatedCanonical,
                        (startNumber, endNumber.Value),
                        scanThrough: Head!.Number,
                        bypassHighWaterMark: true,
                        snapshot: (observedHighWater, observedGeneration));
                }

                for (ulong i = endNumber.Value; i >= startNumber;)
                {
                    using IOwnedReadOnlyList<ChainLevelInfo?> levels = LoadLevelsDownTo(i, startNumber - 1);
                    for (int k = 0; k < levels.Count; k++, i--)
                    {
                        ChainLevelInfo? chainLevelInfo = levels[k];
                        if (chainLevelInfo is null)
                        {
                            continue;
                        }

                        if (chainLevelInfo.HasBlockOnMainChain)
                        {
                            BeginCanonicalMutation(ref mutatedCanonical, i);
                        }

                        _chainLevelInfoRepository.Delete(i, batch);
                        deleted++;

                        foreach (BlockInfo blockInfo in chainLevelInfo.BlockInfos)
                        {
                            Hash256 blockHash = blockInfo.BlockHash;
                            _blockInfoDb.Delete(blockHash);
                            _blockStore.Delete(i, blockHash);
                            _headerStore.Delete(blockHash);
                            _balStore.Delete(i, blockHash);
                        }
                    }
                }

                if (newHeadBlock is not null && sweptAboveNewHead)
                {
                    ClampHighestCanonicalLevel(newHeadBlock.Number, observedGeneration);
                }
                else if (newHeadBlock is null && endNumber.Value >= observedHighWater)
                {
                    ClampHighestCanonicalLevel(startNumber - 1, observedGeneration);
                }
            }
            finally
            {
                if (mutatedCanonical.Active) EndCanonicalMutation(in mutatedCanonical);
            }

            if (BestKnownNumber <= endNumber)
                BestKnownNumber = Math.Min(BestKnownNumber, startNumber - 1);

            // Suggestions above a deleted level lose their ancestry; reset bodies before using them as header fallbacks.
            if (newHeadBlock is not null || (deleted > 0 && BestSuggestedBody?.Number >= startNumber))
                BestSuggestedBody = newHeadBlock ?? Head;
            if (newHeadBlock is not null || (deleted > 0 && BestSuggestedHeader?.Number >= startNumber))
                BestSuggestedHeader = BestSuggestedBody?.Header ?? Head?.Header;
            if (deleted > 0 && BestSuggestedBeaconBody?.Number >= startNumber)
                BestSuggestedBeaconBody = null;
            if (deleted > 0 && BestSuggestedBeaconHeader?.Number >= startNumber)
                BestSuggestedBeaconHeader = BestSuggestedBeaconBody?.Header;
            if (LowestInsertedBeaconHeader?.Number >= startNumber && LowestInsertedBeaconHeader.Number <= endNumber)
                LowestInsertedBeaconHeader = null;
            if (LowestInsertedHeader?.Number >= startNumber && LowestInsertedHeader.Number <= endNumber)
                LowestInsertedHeader = null;
            if (newHeadBlock is not null)
                UpdateHeadBlock(newHeadBlock);

            return deleted;
        }

        internal void BlockAcceptingNewBlocks()
        {
            if (CanAcceptNewBlocks)
            {
                Interlocked.CompareExchange(ref _taskCompletionSource, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
            }

            Interlocked.Increment(ref _canAcceptNewBlocksCounter);
        }

        internal void ReleaseAcceptingNewBlocks()
        {
            Interlocked.Decrement(ref _canAcceptNewBlocksCounter);
            if (CanAcceptNewBlocks)
            {
                TaskCompletionSource? tcs = Interlocked.Exchange(ref _taskCompletionSource, null);
                tcs?.SetResult();
            }
        }

        private Task WaitForReadinessToAcceptNewBlock => _taskCompletionSource?.Task ?? Task.CompletedTask;

        /// <inheritdoc/>
        /// <remarks>
        /// AuRa finalization, era import and XDC can call this concurrently. Deciding whether finality advanced,
        /// persisting and publishing <see cref="FinalizedHash"/>/<see cref="SafeHash"/> happen under one lock, so calls
        /// take effect in the order they acquire it and the published pair is never ahead of disk. Events are raised
        /// outside the lock with this call's own hashes.
        /// A <see cref="Keccak.Zero"/> hash means the caller does not know that block, so the previously known
        /// <see cref="FinalizedHash"/>/<see cref="SafeHash"/> is kept rather than cleared, matching other execution clients.
        /// A kept safe block below a finalized block that moved past it is replaced with that finalized block, so the safe
        /// block is never older than the finalized one.
        /// </remarks>
        public void ForkChoiceUpdated(Hash256? finalizedBlockHash, Hash256? safeBlockHash)
        {
            BlockHeader? finalizedHeader;
            using (_forkChoiceLock.EnterScope())
            {
                if (finalizedBlockHash == Keccak.Zero) finalizedBlockHash = FinalizedHash ?? finalizedBlockHash;
                bool safeKept = safeBlockHash == Keccak.Zero;
                if (safeKept) safeBlockHash = SafeHash ?? safeBlockHash;

                bool finalizedAdvanced = finalizedBlockHash is not null
                    && finalizedBlockHash != Keccak.Zero
                    && finalizedBlockHash != FinalizedHash;
                finalizedHeader = finalizedAdvanced
                    ? FindHeader(finalizedBlockHash!, BlockTreeLookupOptions.TotalDifficultyNotNeeded)
                    : null;

                if (safeKept && finalizedHeader is not null && _headerStore.GetBlockNumber(safeBlockHash!) < finalizedHeader.Number)
                    safeBlockHash = finalizedBlockHash;

                PersistForkChoice(finalizedBlockHash, safeBlockHash);

                FinalizedHash = finalizedBlockHash;
                SafeHash = safeBlockHash;
                if (finalizedHeader is not null) LastFinalizedBlockLevel = finalizedHeader.Number;
            }

            if (finalizedHeader is not null)
            {
                BlocksFinalized?.Invoke(this, new FinalizeEventArgs(finalizedHeader));
            }

            TryUpdateSyncPivot();

            OnForkChoiceUpdated?.Invoke(
                this,
                new(
                    Head,
                    safeBlockHash is null ? 0UL : _headerStore.GetBlockNumber(safeBlockHash) ?? 0UL,
                    finalizedBlockHash is null ? 0UL : _headerStore.GetBlockNumber(finalizedBlockHash) ?? 0UL)
                );
        }

        /// <summary>
        /// Commits the finalized and safe hashes as one metadata batch, unless this exact pair was the last one committed.
        /// </summary>
        /// <remarks>
        /// Caller holds <see cref="_forkChoiceLock"/>. The pair is forgotten before each attempt, so a failed or uncertain
        /// commit is retried on the next call.
        /// </remarks>
        [SkipLocalsInit]
        private void PersistForkChoice(Hash256? finalizedBlockHash, Hash256? safeBlockHash)
        {
            (Hash256? Finalized, Hash256? Safe) requested = (finalizedBlockHash, safeBlockHash);
            if (_persistedForkChoice == requested) return;

            Span<byte> finalizedRlp = Rlp.Encode(finalizedBlockHash, stackalloc byte[Rlp.LengthOfKeccakRlp]);
            Span<byte> safeRlp = Rlp.Encode(safeBlockHash, stackalloc byte[Rlp.LengthOfKeccakRlp]);
            _persistedForkChoice = null;
            using (IWriteBatch batch = _metadataDb.StartWriteBatch())
            {
                batch.PutSpan(MetadataDbKeys.FinalizedBlockHash, finalizedRlp);
                batch.PutSpan(MetadataDbKeys.SafeBlockHash, safeRlp);
            }

            _persistedForkChoice = requested;
        }

        public ulong GetLowestBlock() => _oldestBlock;

        public ulong LowestServedBlock => Math.Max(_oldestBlock, Volatile.Read(ref _lowestServedBlock));

        public void UpdateLowestServedBlock(ulong lowestServed) => Volatile.Write(ref _lowestServedBlock, lowestServed);

        public void NewOldestBlock(ulong oldestBlock) => _oldestBlock = oldestBlock;
    }
}
