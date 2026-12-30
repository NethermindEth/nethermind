// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.History;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Repositories;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization
{
    /// <summary>
    /// This class is responsible for serving sync requests from other nodes and for broadcasting new data to peers.
    /// </summary>
    public class SyncServer : ISyncServer
    {
        private readonly IBlockTree _blockTree;
        private readonly IBlockStore _blockStore;
        private readonly IHeaderStore _headerStore;
        private readonly IHeaderDecoder _headerDecoder;
        private readonly ILogger _logger;
        private readonly ISyncPeerPool _pool;
        private readonly ISyncStatusTracker _syncStatusTracker;
        private readonly IReceiptFinder _receiptFinder;
        private readonly IBlockAccessListStore _blockAccessListStore;
        private readonly IBlockValidator _blockValidator;
        private readonly ISealValidator _sealValidator;
        private readonly IReadOnlyKeyValueStore? _stateDb;
        private readonly IReadOnlyKeyValueStore _codeDb;
        private readonly IGossipPolicy _gossipPolicy;
        private readonly ISpecProvider _specProvider;
        private readonly IHistoryPruner _historyPruner;
        private readonly ISyncPointers? _syncPointers;
        private readonly IChainLevelInfoRepository? _chainLevelInfoRepository;
        private readonly ISyncConfig _syncConfig;
        private bool _gossipStopped = false;
        private readonly Random _broadcastRandomizer = new();

        private readonly IBlockAdmissionDelay _admissionDelay;
        private readonly LruCache<ValueHash256, ISyncPeer> _recentlySuggested = new(128, 128, "recently suggested blocks");

        private readonly ulong _pivotNumber;
        private readonly Hash256 _pivotHash;
        private BlockHeader? _pivotHeader;
        private CancellationTokenSource? _rangeBroadcastCts;
        private Task _rangeBroadcastTask = Task.CompletedTask;
        private readonly Lock _rangeBroadcastLock = new();

        private const int NewHeadBlockRangeUpdateFrequency = 32;
        internal const int NodeDataSoftResponseByteLimit = 2 * MemorySizes.MiB;
        // The most keys of one node data request that are looked up, found or not, as geth v1.10.26 limited it
        // (2 * maxNodeDataServe in eth/protocols/eth/handlers.go)
        private const int NodeDataLookupLimit = 2048;
        // An Amsterdam mainnet header is about 700 bytes long
        private const int HeaderRlpLengthEstimate = 720;

        public SyncServer(
            IWorldStateManager worldStateManager,
            [KeyFilter(DbNames.Code)] IReadOnlyKeyValueStore codeDb,
            IBlockTree blockTree,
            IBlockStore blockStore,
            IHeaderStore headerStore,
            IHeaderDecoder headerDecoder,
            IReceiptFinder receiptFinder,
            IBlockAccessListStore blockAccessListStore,
            IBlockValidator blockValidator,
            ISealValidator sealValidator,
            ISyncPeerPool pool,
            ISyncStatusTracker syncStatusTracker,
            ISyncConfig syncConfig,
            IGossipPolicy gossipPolicy,
            IHistoryPruner historyPruner,
            ISpecProvider specProvider,
            IBlockAdmissionDelay admissionDelay,
            ILogManager logManager,
            ISyncPointers? syncPointers = null,
            IChainLevelInfoRepository? chainLevelInfoRepository = null)
        {
            _admissionDelay = admissionDelay;
            _syncPointers = syncPointers;
            _chainLevelInfoRepository = chainLevelInfoRepository;
            ISyncConfig config = syncConfig ?? throw new ArgumentNullException(nameof(syncConfig));
            _syncConfig = config;
            _gossipPolicy = gossipPolicy ?? throw new ArgumentNullException(nameof(gossipPolicy));
            _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            _syncStatusTracker = syncStatusTracker ?? throw new ArgumentNullException(nameof(syncStatusTracker));
            _sealValidator = sealValidator ?? throw new ArgumentNullException(nameof(sealValidator));
            _stateDb = worldStateManager.HashServer;
            _codeDb = codeDb ?? throw new ArgumentNullException(nameof(codeDb));
            _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            _blockStore = blockStore ?? throw new ArgumentNullException(nameof(blockStore));
            _headerStore = headerStore ?? throw new ArgumentNullException(nameof(headerStore));
            _headerDecoder = headerDecoder ?? throw new ArgumentNullException(nameof(headerDecoder));
            _receiptFinder = receiptFinder ?? throw new ArgumentNullException(nameof(receiptFinder));
            _blockAccessListStore = blockAccessListStore ?? throw new ArgumentNullException(nameof(blockAccessListStore));
            _blockValidator = blockValidator ?? throw new ArgumentNullException(nameof(blockValidator));
            _historyPruner = historyPruner ?? throw new ArgumentNullException(nameof(historyPruner));
            _logger = logManager?.GetClassLogger<SyncServer>() ?? throw new ArgumentNullException(nameof(logManager));
            _pivotNumber = _blockTree.SyncPivot.BlockNumber;
            _pivotHash = new Hash256(config.PivotHash ?? Keccak.Zero.ToString());

            _blockTree.NewHeadBlock += OnNewHeadBlock;
            _blockTree.NewHeadBlock += OnNewRange;
            _pool.NotifyPeerBlock += OnNotifyPeerBlock;
            _historyPruner.NewOldestBlock += OnNewRange;
            // Seed the served floor at startup so JSON-RPC's pruned-history check agrees with the eth/69
            // advertisement before the first broadcast recomputes it.
            _blockTree.UpdateLowestServedBlock(ulong.Max(_blockTree.GetLowestBlock(), DownloadPointerFloor));
        }

        public ulong NetworkId => _blockTree.NetworkId;
        public BlockHeader Genesis => _blockTree.Genesis ?? throw new InvalidOperationException("The genesis block is not loaded");

        public BlockHeader? Head
        {
            get
            {
                if (_blockTree.Head is null)
                {
                    return null;
                }

                bool headIsGenesis = _blockTree.Head.Hash == _blockTree.Genesis?.Hash;
                if (headIsGenesis)
                {
                    _pivotHeader ??= _blockTree.FindHeader(_pivotHash, BlockTreeLookupOptions.None);
                }

                return headIsGenesis
                    ? _pivotHeader ?? _blockTree.Genesis
                    : _blockTree.Head?.Header;
            }
        }

        public UInt256? GetTotalDifficulty(BlockHeader header) => _blockTree.GetTotalDifficulty(header);

        // The advertised range covers bodies and receipts, so the honest earliest is the later of the two
        // download frontiers - the block tree's boundary is only the truth once the pruner has published one.
        // An absent pointer under fast sync falls back to the static config pivot - bodies exist only from
        // where full sync began, so the pivot is the honest earliest even when the feeds never run; the live
        // tree pivot rises with finality, so a genesis-following node (CL-discovered pivot) falls back to zero.
        private ulong DownloadPointerFloor
        {
            get
            {
                if (_syncPointers is null)
                    return 0;

                ulong fallback = _syncConfig.FastSync ? _syncConfig.PivotNumber : 0;
                return ulong.Max(
                    _syncPointers.LowestInsertedBodyNumber ?? fallback,
                    _syncPointers.LowestInsertedReceiptBlockNumber ?? fallback);
            }
        }

        public ulong LowestBlock => Math.Min(Head?.Number ?? 0UL, ulong.Max(_blockTree.GetLowestBlock(), DownloadPointerFloor));

        public int GetPeerCount() => _pool.PeerCount;

        private readonly Guid _sealValidatorUserGuid = Guid.NewGuid();

        /// <summary>Handles a block gossiped in a NewBlock message.</summary>
        /// <remarks>
        /// <paramref name="totalDifficulty"/> is the value the peer announced and is not verified, yet it updates the peer's
        /// head information and the block is relayed with it as received. This is retained from when total difficulty was
        /// carried on the block header. The block tree never stores it: it calculates the block's total difficulty from
        /// the parent when the block is suggested.
        /// </remarks>
        public void AddNewBlock(Block block, UInt256 totalDifficulty, ISyncPeer nodeWhoSentTheBlock)
        {
            if (!_gossipPolicy.CanGossipBlocks) return;
            if (block.Difficulty == 0) return; // don't gossip post merge blocks

            if (block.Hash is null)
            {
                throw new InvalidDataException("Cannot add a block with unknown hash");
            }

            // Now, there are some complexities here.
            // We can have a scenario when a node sends us a block whose parent we do not know.
            // In such cases we cannot verify the total difficulty of the block
            // but we do want to update the information about what the peer believes its total difficulty is.
            // This is tricky because we may end up preferring the node over others just because it is convinced
            // to have higher total difficulty .
            // Also, note, Parity consistently sends invalid TotalDifficulty values both on Clique and Mainnet.
            // So even validating the total difficulty and disconnecting misbehaving nodes leads to problems
            // - it creates an impression of Nethermind being unstable with peers.
            // So, in the end, we decide to update the peer info, but soon after nullify the TotalDifficulty information
            // so that the block tree may actually calculate it when the parent is known.
            // (in case the parent is unknown the tree will ignore the block anyway).
            // The other risky scenario (as happened in the past) is when we nor validate the TotalDifficulty
            // neither nullify it and then BlockTree may end up saving a header or block with incorrect value set.
            // This may lead to corrupted block tree history.
            UpdatePeerInfoBasedOnBlockData(block, totalDifficulty, nodeWhoSentTheBlock);

            // Now it is important that all the following checks happen after the peer information was updated
            // even if the block is not something that we want to include in the block tree
            // it delivers information about the peer's chain.

            bool isBlockBeforeTheSyncPivot = block.Number < _pivotNumber;
            ulong headNumber = _blockTree.Head?.Number ?? 0UL;
            bool isBlockOlderThanMaxReorgAllows = block.Number < headNumber.SaturatingSub(Sync.MaxReorgLength);

            // We skip blocks that are old
            if (isBlockBeforeTheSyncPivot || isBlockOlderThanMaxReorgAllows)
            {
                return;
            }

            // We skip already imported blocks
            if (_blockTree.IsKnownBlock(block.Number, block.Hash))
            {
                return;
            }

            if (_admissionDelay.ShouldDefer(block.Header)) return;

            if (_recentlySuggested.Set(block.Hash, nodeWhoSentTheBlock))
            {
                if (_specProvider.TerminalTotalDifficulty is not null && totalDifficulty >= _specProvider.TerminalTotalDifficulty)
                {
                    if (_logger.IsInfo) _logger.Info($"Peer {nodeWhoSentTheBlock:hide} sent block {block} with total difficulty {totalDifficulty} higher than TTD {_specProvider.TerminalTotalDifficulty}");
                }

                Block? parent = block.ParentHash is null ? null : _blockTree.FindBlock(block.ParentHash);
                if (parent is not null)
                {
                    bool aheadOfClock = false;
                    if (!_blockValidator.ValidateSuggestedBlock(block, parent.Header, out string? error))
                    {
                        aheadOfClock = error == BlockErrorMessages.FutureSealParameters;
                        if (!aheadOfClock) ThrowOnInvalidBlock(block, nodeWhoSentTheBlock);
                    }

                    if (!ValidateSeal(block, nodeWhoSentTheBlock))
                    {
                        ThrowOnInvalidBlock(block, nodeWhoSentTheBlock);
                    }

                    if (aheadOfClock)
                    {
                        // The hash stays in _recentlySuggested, so repeated announcements are not validated again. Forward sync imports the block later.
                        if (_logger.IsDebug) _logger.Debug($"Peer {nodeWhoSentTheBlock:hide} sent block {block.ToString(Block.Format.Short)} that is ahead of the local clock.");
                        return;
                    }

                    PeerInfo? servingPeer = _pool.GetPeer(nodeWhoSentTheBlock.Node);
                    if (servingPeer is not null && ReferenceEquals(servingPeer.SyncPeer, nodeWhoSentTheBlock))
                        servingPeer.RecordServedHead(block.Number);

                    // The block tree calculates its own total difficulty; the announced one is broadcast as received.
                    BroadcastBlock(block, totalDifficulty, false, nodeWhoSentTheBlock);

                    SyncStatus syncStatus = _syncStatusTracker.Current;
                    bool notInStateSync = (syncStatus & SyncStatus.StateNodes) == SyncStatus.None;
                    bool inWaitingForBlocks = (syncStatus & SyncStatus.WaitingForBlock) != SyncStatus.None;
                    if (notInStateSync || inWaitingForBlocks)
                    {
                        LogBlockAuthorNicely(block, totalDifficulty, nodeWhoSentTheBlock);
                        SyncBlock(block, nodeWhoSentTheBlock);
                    }
                }
                else
                {
                    _recentlySuggested.Delete(block.Hash);
                    if (_logger.IsDebug) _logger.Debug($"Peer {nodeWhoSentTheBlock:hide} sent block with unknown parent {block}, best suggested {_blockTree.BestSuggestedHeader}.");
                }
            }
        }

        private void ThrowOnInvalidBlock(Block block, ISyncPeer nodeWhoSentTheBlock)
        {
            string message = $"Peer {nodeWhoSentTheBlock.Node:c} sent an invalid block.";
            if (_logger.IsDebug) _logger.Debug(message);
            _recentlySuggested.Delete(block.Hash!);
            throw new EthSyncException(message);
        }

        private bool ValidateSeal(Block block, ISyncPeer syncPeer)
        {
            if (_logger.IsTrace) _logger.Trace($"Validating seal of {block.ToString(Block.Format.Short)}) from {syncPeer:hide}");

            // We hint validation range mostly to help ethash to cache epochs.
            // It is important that we only do that here, after we ensured that the block is
            // in the range of [Head - MaxReorganizationLength, Head].
            // Otherwise we could hint incorrect ranges and cause expensive cache recalculations.
            ulong start = block.Number.SaturatingSub(128);
            _sealValidator.HintValidationRange(_sealValidatorUserGuid, start, block.Number + 1024);
            return _sealValidator.ValidateSeal(block.Header, true);
        }

        private void UpdatePeerInfoBasedOnBlockData(Block block, UInt256 totalDifficulty, ISyncPeer syncPeer)
        {
            Hash256? expectedHash = syncPeer.HeadHash;
            ulong expectedNumber = syncPeer.HeadNumber;
            if (syncPeer.TotalDifficulty is { } peerTD && totalDifficulty > peerTD
                && syncPeer.TrySetHead(expectedHash, expectedNumber, block.Hash!, block.Number))
            {
                if (_logger.IsTrace) _logger.Trace($"ADD NEW BLOCK Updating header of {syncPeer:hide} from {expectedNumber} {peerTD} to {block.Number} {totalDifficulty}");
                syncPeer.TotalDifficulty = totalDifficulty;
            }
        }

        private void SyncBlock(Block block, ISyncPeer nodeWhoSentTheBlock)
        {
            bool shouldSkipProcessing = _blockTree.Head.IsPoS() || block.IsPostMerge;
            if (shouldSkipProcessing)
            {
                if (_logger.IsInfo) _logger.Info($"Skipped processing of discovered block {block}, block.IsPostMerge: {block.IsPostMerge}, current head: {_blockTree.Head}");
            }

            if (_logger.IsTrace) _logger.Trace($"SyncServer SyncPeer {nodeWhoSentTheBlock:hide} SuggestBlock BestSuggestedBlock {_blockTree.BestSuggestedBody}, Head: {_blockTree.Head}  Block {block.ToString(Block.Format.FullHashAndNumber)}");
            AddBlockResult result = _blockTree.SuggestBlock(block, shouldSkipProcessing ? BlockTreeSuggestOptions.ForceDontSetAsMain : BlockTreeSuggestOptions.ShouldProcess);
            if (_logger.IsTrace) _logger.Trace($"SyncServer block {block.ToString(Block.Format.FullHashAndNumber)}, SuggestBlock result: {result}.");
        }

        private void BroadcastBlock(Block block, UInt256 totalDifficulty, bool allowHashes, ISyncPeer? nodeWhoSentTheBlock = null)
        {
            if (!_gossipPolicy.CanGossipBlocks) return;

            Task.Run(() =>
                {
                    static double CalculateBroadcastRatio(int minPeers, int peerCount) => peerCount == 0 ? 0 : minPeers / (double)peerCount;

                    int peerCount = _pool.PeerCount - (nodeWhoSentTheBlock is null ? 0 : 1);
                    int minPeers = (int)Math.Ceiling(Math.Sqrt(peerCount));
                    double broadcastRatio = CalculateBroadcastRatio(minPeers, peerCount);
                    int counter = 0;
                    foreach (PeerInfo peerInfo in _pool.AllPeers)
                    {
                        if (nodeWhoSentTheBlock != peerInfo.SyncPeer)
                        {
                            if (_broadcastRandomizer.NextDouble() < broadcastRatio)
                            {
                                NotifyOfNewBlock(peerInfo, peerInfo.SyncPeer, block, totalDifficulty, SendBlockMode.FullBlock);
                                counter++;
                                minPeers--;
                            }
                            else if (allowHashes)
                            {
                                NotifyOfNewBlock(peerInfo, peerInfo.SyncPeer, block, totalDifficulty, SendBlockMode.HashOnly);
                            }

                            peerCount--;
                            broadcastRatio = CalculateBroadcastRatio(minPeers, peerCount);
                        }
                    }

                    if (counter > 0 && _logger.IsDebug) _logger.Debug($"Broadcasting block {block.ToString(Block.Format.Short)} to {counter} peers.");
                }
            ).ContinueWith(t => t.Exception?.Handle(ex =>
                {
                    if (_logger.IsError) _logger.Error($"Error while broadcasting block {block.ToString(Block.Format.Short)}.", ex);
                    return true;
                }),
                TaskContinuationOptions.OnlyOnFaulted);
        }

        /// <summary>
        /// Code from AndreaLanfranchi - https://github.com/NethermindEth/nethermind/pull/2078
        /// Generally it tries to find the sealer / miner name.
        /// </summary>
        private void LogBlockAuthorNicely(Block block, UInt256 totalDifficulty, ISyncPeer syncPeer)
        {
            StringBuilder sb = new();
            sb.Append($"Discovered new block {block.ToString(Block.Format.HashNumberAndTx)}");

            if (block.Author is not null)
            {
                sb.Append(" sealer ");
                sb.Append(block.Author);
            }
            else if (block.Beneficiary is not null)
            {
                sb.Append(" miner ");
                sb.Append(block.Beneficiary);
            }

            sb.Append($", sent by {syncPeer:s}");

            if (_logger.IsDebug)
            {
                sb.Append($", with difficulty {block.Difficulty}/{totalDifficulty}");
            }

            _logger.Info(sb.ToString());
        }

        public void HintBlock(Hash256 hash, ulong number, ISyncPeer syncPeer)
        {
            if (!_gossipPolicy.CanGossipBlocks) return;

            Hash256? expectedHash = syncPeer.HeadHash;
            ulong expectedNumber = syncPeer.HeadNumber;
            if (number > expectedNumber && syncPeer.TrySetHead(expectedHash, expectedNumber, hash, number))
            {
                if (_logger.IsTrace) _logger.Trace($"HINT Updating header of {syncPeer:hide} from {syncPeer.HeadNumber} {syncPeer.TotalDifficulty} to {number}");

                if (!_recentlySuggested.Contains(hash) && !_blockTree.IsKnownBlock(number, hash))
                {
                    _pool.RefreshTotalDifficulty(syncPeer, hash);
                }
            }
        }

        public TxReceipt[]? GetReceipts(Hash256? blockHash)
        {
            if (blockHash is null) return null;

            // The receipt finder loads and decodes the block itself, so check only the header and that the body exists.
            BlockHeader? header = _blockTree.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (header is null || !_blockTree.HasBlock(header.Number, blockHash)) return null;
            if (header.TxRoot == Keccak.EmptyTreeHash) return [];

            TxReceipt[] receipts = _receiptFinder.Get(blockHash);
            return receipts.Length == 0 ? null : receipts;
        }

        public bool TryAppendReceipts(Hash256 blockHash, IRlpDecoder<TxReceipt> decoder, bool withBloom, ArrayPoolList<byte> destination)
        {
            BlockHeader? header = _blockTree.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            if (header is null) return false;
            bool hasTransactions = header.TxRoot != Keccak.EmptyTreeHash;
            if (hasTransactions && _receiptFinder.TryAppendNetworkReceipts(header, withBloom, destination)) return true;
            if (!_blockTree.HasBlock(header.Number, blockHash)) return false;
            if (!hasTransactions)
            {
                destination.Add(Rlp.EmptyListByte);
                return true;
            }

            TxReceipt[] receipts = _receiptFinder.Get(blockHash);
            if (receipts.Length == 0) return false;

            // The behaviors that the receipts messages encode decoded receipts with.
            RlpBehaviors behaviors = _specProvider.GetReceiptSpec(header.Number).IsEip658Enabled ? RlpBehaviors.Eip658Receipts : RlpBehaviors.None;
            int contentLength = 0;
            foreach (TxReceipt receipt in receipts) contentLength += decoder.GetLength(receipt, behaviors);

            int length = Rlp.LengthOfSequence(contentLength);
            int start = destination.Count;
            try
            {
                RlpWriter writer = RlpWriter.ContentWriter(destination.AddUninitialized(length));
                RlpSequence sequence = writer.StartSequence(contentLength);
                foreach (TxReceipt receipt in receipts) decoder.Encode(ref writer, receipt, behaviors);
                writer.EndSequence(sequence);
                Rlp.CheckLength(in writer, length);
                return true;
            }
            catch
            {
                destination.Truncate(start);
                throw;
            }
        }

        public MemoryManager<byte>? GetBlockAccessListRlp(Hash256 blockHash)
        {
            BlockHeader? header = _blockTree.FindHeader(blockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            return header?.BlockAccessListHash is null
                ? null
                : _blockAccessListStore.GetRlp(header.Number, blockHash);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Walks the chain with <see cref="HeaderWalk"/>, as <see cref="IBlockTree.FindHeaders"/> does, but copies each
        /// header as the header store holds it and reads the parent hash from that encoding, so no header is decoded.
        /// A request with a skip on the main chain is first answered with two batched level reads and one batched header
        /// read.
        /// </remarks>
        public IOwnedReadOnlyList<byte> FindHeadersRlp(Hash256 hash, int numberOfBlocks, int skip, bool reverse)
        {
            if (numberOfBlocks == 0 || _headerStore.GetBlockNumber(hash) is not { } number)
            {
                return ArrayPoolList<byte>.Empty();
            }

            ArrayPoolList<byte> headers = [with(numberOfBlocks * HeaderRlpLengthEstimate)];
            try
            {
                if (TryFindMainChainHeadersRlp(in hash.ValueHash256, number, numberOfBlocks, skip, reverse, headers) is { } mainChainHeaders)
                {
                    return mainChainHeaders;
                }

                headers.Clear();
                EncodedHeaderSource source = new(_headerStore, _headerDecoder, headers);
                using ArrayPoolList<Range> items = HeaderWalk.FindHeaders<Range, EncodedHeaderSource>(_blockTree, ref source, in hash.ValueHash256, number, numberOfBlocks, skip, reverse);
                return InResponseOrder(headers, items.AsSpan());
            }
            catch
            {
                headers.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Finds the headers of a request with a skip whose numbers all resolve to main chain blocks, as the walk would
        /// find them, with batched level reads and one batched header read.
        /// </summary>
        /// <returns>
        /// The headers in response order, or <see langword="null"/>, with <paramref name="headers"/> still owned by the
        /// caller, when the walk must answer: the request has no skip, the start header is not on the main chain, or
        /// a reverse request meets a level without a main chain block.
        /// </returns>
        /// <remarks>
        /// Without a skip, the walk finds the headers by parent hash, which needs no level read per header. A forward
        /// request reads no level above the highest one the tree can have written, as such a level is missing. The start
        /// level is read first, so a request that starts off the main chain reads only that level before the walk.
        /// </remarks>
        private ArrayPoolList<byte>? TryFindMainChainHeadersRlp(in ValueHash256 hash, ulong number, int numberOfBlocks, int skip, bool reverse, ArrayPoolList<byte> headers)
        {
            if (_chainLevelInfoRepository is null || skip <= 0) return null;

            ulong step = (ulong)skip + 1;
            ulong highestLevel = Math.Max(_blockTree.BestKnownNumber, _blockTree.BestKnownBeaconNumber);
            ulong available = reverse ? number / step : highestLevel > number ? (highestLevel - number) / step : 0;
            int count = (int)Math.Min((ulong)numberOfBlocks, available + 1);

            using ArrayPoolSpan<ulong> numbers = new(count);
            for (int i = 0; i < count; i++)
            {
                ulong offset = (ulong)i * step;
                numbers[i] = reverse ? number - offset : number + offset;
            }

            using ArrayPoolListRef<ValueHash256> hashes = new(count);
            using (ArrayPoolSpan<(ValueHash256 BlockHash, UInt256 TotalDifficulty)> mainChainBlocks = new(count))
            {
                _chainLevelInfoRepository.GetMainChainBlocksWithoutCaching(numbers.AsReadOnlyMemory()[..1], mainChainBlocks.AsMemory()[..1]);
                if (mainChainBlocks[0].BlockHash != hash) return null;

                if (count > 1) _chainLevelInfoRepository.GetMainChainBlocksWithoutCaching(numbers.AsReadOnlyMemory()[1..], mainChainBlocks.AsMemory()[1..]);
                for (int i = 0; i < count; i++)
                {
                    ValueHash256 blockHash = mainChainBlocks[i].BlockHash;
                    if (blockHash == Keccak.Zero.ValueHash256)
                    {
                        // A level without a main chain block ends a forward walk; a reverse walk would take the best one.
                        if (reverse) return null;
                        break;
                    }

                    hashes.Add(blockHash);
                }

                // A reorg during the read can mix branches. As the forward walk does, keep a header only while the one
                // before it is still on the main chain.
                int previousCount = hashes.Count - 1;
                if (previousCount > 0)
                {
                    _chainLevelInfoRepository.GetMainChainBlocksWithoutCaching(numbers.AsReadOnlyMemory()[..previousCount], mainChainBlocks.AsMemory()[..previousCount]);
                    for (int i = 0; i < previousCount; i++)
                    {
                        if (mainChainBlocks[i].BlockHash != hashes[i])
                        {
                            hashes.Truncate(i + 1);
                            break;
                        }
                    }
                }
            }

            using ArrayPoolList<Range> items = new(hashes.Count, hashes.Count);
            _headerStore.AppendRlps(hashes.AsSpan(), ((ReadOnlySpan<ulong>)numbers)[..hashes.Count], _headerDecoder, headers, items.AsSpan());
            return InResponseOrder(headers, items.AsSpan());
        }

        /// <summary>Returns the headers at <paramref name="items"/> up to the first one not found, in their order.</summary>
        /// <remarks><paramref name="headers"/> is returned as it is when it already holds them in that order, otherwise it is disposed.</remarks>
        private static ArrayPoolList<byte> InResponseOrder(ArrayPoolList<byte> headers, ReadOnlySpan<Range> items)
        {
            int count = 0;
            int end = 0;
            bool inOrder = true;
            for (; count < items.Length && !items[count].Equals(default); count++)
            {
                inOrder &= items[count].Start.Value == end;
                end = items[count].End.Value;
            }

            if (inOrder)
            {
                headers.Truncate(end);
                return headers;
            }

            ArrayPoolList<byte> ordered = [with(headers.Count)];
            ReadOnlySpan<byte> encoded = headers.AsSpan();
            foreach (Range item in items[..count])
            {
                ordered.AddRange(encoded[item]);
            }

            headers.Dispose();
            return ordered;
        }

        private readonly struct EncodedHeaderSource(IHeaderStore headerStore, IHeaderDecoder decoder, ArrayPoolList<byte> headers) : IHeaderWalkSource<Range>
        {
            public bool TryGet(in ValueHash256 hash, Hash256? hashObject, ulong number, out Range item, out ValueHash256 parentHash)
            {
                int start = headers.Count;
                if (!headerStore.TryAppendRlp(in hash, number, decoder, headers))
                {
                    item = default;
                    parentHash = default;
                    return false;
                }

                item = start..headers.Count;
                RlpReader reader = new(headers.AsSpan()[start..]);
                RlpReader fields = reader.EnterSequence<OffFlag>(out _);
                parentHash = fields.DecodeValueKeccakNonNull();
                return true;
            }
        }

        public IByteArrayList GetNodeData(IReadOnlyList<Hash256> keys, CancellationToken cancellationToken, NodeDataType includedTypes = NodeDataType.State | NodeDataType.Code)
        {
            int lookups = Math.Min(keys.Count, NodeDataLookupLimit);
            // One entry per key looked up, after the root entry
            using DeferredRlpItemList.Builder builder = new(lookups + 1);
            DeferredRlpItemList.Builder.Writer writer = builder.BeginRootContainer();
            int count = 0;
            long byteCount = 0;

            for (int i = 0; i < lookups; i++)
            {
                if (byteCount > NodeDataSoftResponseByteLimit || cancellationToken.IsCancellationRequested) break;

                bool found = false;
                if ((includedTypes & NodeDataType.State) == NodeDataType.State && _stateDb is not null)
                {
                    Span<byte> value = _stateDb.GetSpan(keys[i].Bytes);
                    if (!value.IsNullOrEmpty())
                    {
                        writer.WriteValue(value);
                        byteCount += value.Length;
                        _stateDb.DangerousReleaseMemory(value);
                        found = true;
                    }
                }

                if (!found && (includedTypes & NodeDataType.Code) == NodeDataType.Code)
                {
                    Span<byte> value = _codeDb.GetSpan(keys[i].Bytes, ReadFlags.HintCacheMiss);
                    writer.WriteValue(value);
                    byteCount += value.Length;
                    _codeDb.DangerousReleaseMemory(value);
                    found = true;
                }

                if (!found)
                    writer.WriteValue([]);
                count++;
            }

            writer.Dispose();
            return count == 0
                ? EmptyByteArrayList.Instance
                : new RlpByteArrayList(builder.ToRlpItemList());
        }

        public MemoryManager<byte>? FindBlockRlp(Hash256 hash)
        {
            ulong? number = _headerStore.GetBlockNumber(hash);
            return number is null ? null : _blockStore.GetOwnedRlp(number.Value, hash);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Reads the block numbers in one batch, as <see cref="FindBlockRlp"/> needs them to find the blocks.
        /// <see cref="FindBlockRlp"/> then reads each number again, which the block cache usually serves.
        /// Blocks that only have a legacy hash-keyed number are not prefetched.
        /// Does nothing outside Linux, where the database does not read ahead, so a response that ends early reads no numbers it does not need.
        /// </remarks>
        public void PrefetchBlocks(IReadOnlyList<Hash256> hashes, int start, int count)
        {
            if (!OperatingSystem.IsLinux()) return;

            using ArrayPoolSpan<(ulong Number, ValueHash256 Hash)> blocks = new(count);
            _blockStore.Prefetch(blocks.Slice(0, _headerStore.GetKnownBlocks(hashes, start, count, blocks)));
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Reads the block numbers in one batch, as <see cref="TryAppendReceipts"/> needs them to find the headers.
        /// Does nothing outside Linux, as <see cref="PrefetchBlocks"/>.
        /// </remarks>
        public void PrefetchReceipts(IReadOnlyList<Hash256> hashes, int start, int count)
        {
            if (!OperatingSystem.IsLinux()) return;

            using ArrayPoolSpan<(ulong Number, ValueHash256 Hash)> blocks = new(count);
            ReadOnlySpan<(ulong Number, ValueHash256 Hash)> known = blocks.Slice(0, _headerStore.GetKnownBlocks(hashes, start, count, blocks));
            _headerStore.Prefetch(known);
            _receiptFinder.Prefetch(known);
        }

        public BlockHeader? FindHeader(Hash256 hash) => _blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);

        public Hash256? FindHash(ulong number)
        {
            try
            {
                Hash256? hash = _blockTree.FindHash(number);
                return hash;
            }
            catch (Exception)
            {
                if (_logger.IsDebug) _logger.Debug("Could not handle a request for block by number since multiple blocks are available at the level and none is marked as canonical. (a fix is coming)");
            }

            return null;
        }

        [Todo(Improve.Refactor, "This may not be desired if the other node is just syncing now too")]
        private void OnNewHeadBlock(object? sender, BlockEventArgs blockEventArgs)
        {
            if (!_gossipPolicy.CanGossipBlocks)
            {
                StopNotifyingPeersAboutNewBlocks();
                return;
            }

            Block block = blockEventArgs.Block;
            UInt256? bestSuggestedTotalDifficulty = _blockTree.BestSuggestedHeader is { } bestSuggestedHeader ? _blockTree.GetTotalDifficulty(bestSuggestedHeader) : null;
            if (_blockTree.GetTotalDifficulty(block.Header) is { } totalDifficulty && (bestSuggestedTotalDifficulty ?? 0) <= totalDifficulty)
            {
                BroadcastBlock(block, totalDifficulty, true, _recentlySuggested.Get(block.Hash));
            }
        }

        private void OnNewRange(object? sender, OnNewOldestBlockArgs onNewOldestBlockArgs)
        {
            if (_blockTree.Head is null)
                return;

            BlockHeader latest = _blockTree.Head.Header;
            ulong servedFloor = ulong.Max(_blockTree.GetLowestBlock(), DownloadPointerFloor);
            _blockTree.UpdateLowestServedBlock(servedFloor);
            ulong floor = ulong.Min(servedFloor, latest.Number);
            BlockHeader earliest = onNewOldestBlockArgs.OldestBlockHeader;
            if (earliest.Number < floor)
            {
                // TotalDifficultyNotNeeded: ancient headers carry no TD, and a null here must not fall back below the floor.
                earliest = _blockTree.FindHeader(floor, BlockTreeLookupOptions.TotalDifficultyNotNeeded) ?? latest;
            }

            OnNewRange(earliest, latest);
        }

        private void OnNewRange(object? sender, BlockEventArgs latestBlockEventArgs)
        {
            Block latestBlock = latestBlockEventArgs.Block;

            // Notify every 32 blocks
            if (latestBlock.Number % NewHeadBlockRangeUpdateFrequency != 0)
                return;

            // The same floor the status handshake advertises, so a peer never sees two different earliest values.
            ulong servedFloor = ulong.Max(_blockTree.GetLowestBlock(), DownloadPointerFloor);
            _blockTree.UpdateLowestServedBlock(servedFloor);
            ulong floor = ulong.Min(servedFloor, latestBlock.Number);
            BlockHeader? earliest = _historyPruner.OldestBlockHeader;
            if (earliest is null || earliest.Number > latestBlock.Number || earliest.Number < floor)
            {
                earliest = _blockTree.FindHeader(floor, BlockTreeLookupOptions.TotalDifficultyNotNeeded) ?? latestBlock.Header;
            }

            OnNewRange(earliest, latestBlock.Header);
        }

        private void OnNewRange(BlockHeader earliest, BlockHeader latest)
        {
            if (_pool.PeerCount == 0)
                return;

            // NewHeadBlock (block-processing thread) and NewOldestBlock (history-pruning background task)
            // both funnel here, so the swap of _rangeBroadcastCts / _rangeBroadcastTask must be serialised;
            // otherwise a concurrent CancelDisposeAndClear can dispose the source before Task.Run reads its
            // token, throwing ObjectDisposedException, or leave a freshly created source orphaned.
            lock (_rangeBroadcastLock)
            {
                CancellationTokenExtensions.CancelDisposeAndClear(ref _rangeBroadcastCts);
                CancellationTokenSource cts = _rangeBroadcastCts = new();
                // Capture the token now: RangeBroadcast runs on a pool thread and a later swap may already
                // have disposed the source by the time it reads cancellation, so it must not touch the CTS.
                CancellationToken token = cts.Token;

                _rangeBroadcastTask = _rangeBroadcastTask.IsCompleted
                    ? Task.Run(() => RangeBroadcast(earliest, latest, token), token)
                    : _rangeBroadcastTask.ContinueWith(
                        t => RangeBroadcast(earliest, latest, token),
                        TaskContinuationOptions.RunContinuationsAsynchronously);
            }
        }

        private void RangeBroadcast(BlockHeader earliest, BlockHeader latest, CancellationToken token)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            using ArrayPoolList<PeerInfo> allPeers = _pool.AllPeers.ToPooledList(_pool.PeerCount);
            int counter = 0;

            ParallelUnbalancedWork.For(0, allPeers.Count,
                (i) =>
                {
                    if (token.IsCancellationRequested)
                    {
                        if (_logger.IsDebug) _logger.Debug("Cancelled broadcasting block range update due to cancellation request.");
                        return;
                    }
                    PeerInfo peerInfo = allPeers[i];
                    if (peerInfo.ShouldNotifyNewRange(earliest.Number, latest.Number))
                    {
                        NotifyOfNewRange(peerInfo, earliest, latest);
                        Interlocked.Increment(ref counter);
                    }
                });

            if (counter > 0 && _logger.IsDebug)
                _logger.Debug($"Broadcasting range update {earliest.Number}-{latest.Number} to {counter} peers.");
        }

        private void NotifyOfNewBlock(PeerInfo? peerInfo, ISyncPeer syncPeer, Block broadcastedBlock, UInt256 totalDifficulty, SendBlockMode mode)
        {
            if (!_gossipPolicy.CanGossipBlocks) return;

            try
            {
                syncPeer.NotifyOfNewBlock(broadcastedBlock, totalDifficulty, mode);
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Error while broadcasting block {broadcastedBlock.ToString(Block.Format.Short)} to peer {peerInfo ?? (object)syncPeer:hide}.", SensitiveLogMasking.Enabled ? null : e);
            }
        }

        private void NotifyOfNewRange(PeerInfo peerInfo, BlockHeader earliest, BlockHeader latest)
        {
            try
            {
                peerInfo.SyncPeer.NotifyOfNewRange(earliest, latest);
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Error while broadcasting block range update: [{earliest.Number}, {latest.Number}, {latest.Hash}] to peer {peerInfo.SyncPeer:hide}.", SensitiveLogMasking.Enabled ? null : e);
            }
        }

        private void OnNotifyPeerBlock(object? sender, PeerBlockNotificationEventArgs e) => NotifyOfNewBlock(null, e.SyncPeer, e.Block, e.TotalDifficulty, SendBlockMode.FullBlock);

        private void StopNotifyingPeersAboutNewBlocks()
        {
            if (!_gossipStopped)
            {
                _blockTree.NewHeadBlock -= OnNewHeadBlock;
                _pool.NotifyPeerBlock -= OnNotifyPeerBlock;
                _gossipStopped = true;
            }
        }

        private void StopNotifyingPeersAboutBlockRangeUpdates()
        {
            _blockTree.NewHeadBlock -= OnNewRange;
            _historyPruner.NewOldestBlock -= OnNewRange;
        }

        public void Dispose()
        {
            StopNotifyingPeersAboutNewBlocks();
            StopNotifyingPeersAboutBlockRangeUpdates();

            // After the unsubscribes so no further source can be created; under the lock so it cannot race a
            // concurrent swap. Without this an in-flight RangeBroadcast keeps notifying peers past disposal.
            lock (_rangeBroadcastLock)
            {
                CancellationTokenExtensions.CancelDisposeAndClear(ref _rangeBroadcastCts);
            }
        }
    }
}
