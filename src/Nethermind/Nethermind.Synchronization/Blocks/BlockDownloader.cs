// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.History;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Stats.SyncLimits;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using Nethermind.Synchronization.Reporting;
using NonBlocking;

namespace Nethermind.Synchronization.Blocks
{
    public class BlockDownloader : IForwardSyncController
    {
        private static readonly IPeerAllocationStrategy EstimatedAllocationStrategy =
            BlocksSyncPeerAllocationStrategyFactory.AllocationStrategy;

        private static readonly IRlpDecoder<TxReceipt> _receiptEncoder = Rlp.GetDecoder<TxReceipt>() ?? throw new InvalidOperationException();

        private readonly IBlockAdmissionDelay _admissionDelay;
        private readonly IBlockTree _blockTree;
        private readonly IBlockValidator _blockValidator;
        private readonly ISyncReport _syncReport;
        private readonly IReceiptStorage _receiptStorage;
        private readonly IReceiptsRecovery _receiptsRecovery;
        private readonly ISpecProvider _specProvider;
        private readonly IBetterPeerStrategy _betterPeerStrategy;
        private readonly IFullStateFinder _fullStateFinder;
        private readonly IForwardHeaderProvider _forwardHeaderProvider;
        private readonly ISyncPeerPool _syncPeerPool;
        private readonly IBlockProcessingQueue _processingQueue;
        private readonly ISyncConfig _syncConfig;
        private readonly BlockAccessListServingWindow _balServingWindow;
        private readonly ILogger _logger;

        // Estimated maximum tx in buffer used to estimate memory limit. Each tx is on average about 1KB.
        private readonly int _maxTxInBuffer;
        private readonly int _maxTxInInProcessingQueue;
        private const int MinEstimateTxPerBlock = 10;

        // Header lookup need to be limited, because `IForwardHeaderProvider.GetBlockHeaders` can be slow.
        private const int MaxHeaderLookup = 4 * 1024;

        // This var is updated as blocks get downloaded.
        private int _estimateTxPerBlock = 100;
        private bool _stateReachedPivot;

        // Downloaded access lists stay in the buffer until suggestion. Their kilobytes per block count as transactions.
        private int _estimateAccessListKbPerBlock;

        // On the off chance that something goes wrong somewhere, request completely hang for example. Retry
        // the request.
        private static readonly TimeSpan RequestHardTimeout = TimeSpan.FromSeconds(30);

        private const long UnservedAccessListWarningIntervalMs = 60_000;
        private long _nextUnservedAccessListWarningMs;

        // The forward lookup size determine the buffer size of concurrent download. Estimated from the _maxTxInBuffer
        // and _estimateTxPerBlock. It is capped because of memory limit and to reduce workload by `_forwardHeaderProvider`.
        private int HeaderLookupSize => Math.Min(_maxTxInBuffer / (_estimateTxPerBlock + _estimateAccessListKbPerBlock), MaxHeaderLookup);

        private readonly ConcurrentDictionary<Hash256, BlockEntry> _downloadRequests = new();

        // Entries kept or added while the feed sleeps can be on a branch that is abandoned by the time it wakes up.
        private bool _hasUncheckedEntries;

        // Separate from the flag above, so that a request whose headers predate the wake-up leaves the check to the next one.
        private bool _wakeUpPending;

        // The lowest block found invalid that no block at or above its height has followed, with the time it was first found so.
        private RejectedBlock? _firstRejection;

        public int DownloadRequestBufferSize => _downloadRequests.Count;

        public DateTime? FirstRejectionSinceLastAcceptedBlock => Volatile.Read(ref _firstRejection)?.At;

        private SemaphoreSlim _requestLock = new(1);

        public BlockDownloader(
            IBlockTree blockTree,
            IBlockValidator blockValidator,
            ISyncReport syncReport,
            IReceiptStorage receiptStorage,
            ISpecProvider specProvider,
            IBetterPeerStrategy betterPeerStrategy,
            IFullStateFinder fullStateFinder,
            IForwardHeaderProvider forwardHeaderProvider,
            ISyncPeerPool syncPeerPool,
            IReceiptsRecovery receiptsRecovery,
            IBlockProcessingQueue processingQueue,
            ISyncConfig syncConfig,
            BlockAccessListServingWindow balServingWindow,
            IBlockAdmissionDelay admissionDelay,
            ILogManager logManager)
        {
            _admissionDelay = admissionDelay;
            _blockTree = blockTree;
            _blockValidator = blockValidator;
            _syncReport = syncReport;
            _receiptStorage = receiptStorage;
            _specProvider = specProvider;
            _betterPeerStrategy = betterPeerStrategy;
            _fullStateFinder = fullStateFinder;
            _forwardHeaderProvider = forwardHeaderProvider;
            _syncPeerPool = syncPeerPool;
            _logger = logManager.GetClassLogger<BlockDownloader>();
            // Assume that each tx cost about 1kb.
            _maxTxInBuffer = (int)(syncConfig.ForwardSyncDownloadBufferMemoryBudget / 1000);
            _maxTxInInProcessingQueue = (int)(syncConfig.ForwardSyncBlockProcessingQueueMemoryBudget / 1000);
            _receiptsRecovery = receiptsRecovery;
            _processingQueue = processingQueue;
            _syncConfig = syncConfig;
            _balServingWindow = balServingWindow;
            _blockTree.NewHeadBlock += BlockTreeOnNewHeadBlock;
        }

        private void BlockTreeOnNewHeadBlock(object? sender, BlockEventArgs e)
        {
            if (e.Block is null)
            {
                if (_logger.IsError) _logger.Error("Received a new block head which is null.");
                return;
            }

            _syncReport.FullSyncBlocksDownloaded.TargetValue = Math.Max(_syncReport.FullSyncBlocksDownloaded.TargetValue, e.Block.Number);
            _syncReport.FullSyncBlocksDownloaded.Update(_blockTree.BestSuggestedHeader?.Number ?? 0UL);
            MarkAccepted(e.Block.Number);
        }

        // The record keeps the time of the first rejection and the lowest rejected block: a block rejected below the
        // recorded one, on another branch or under a block judged before its ancestors, is where the node now stands,
        // and it has accepted nothing at that height since the first rejection either.
        private void MarkRejected(BlockHeader header)
        {
            RejectedBlock? rejection = Volatile.Read(ref _firstRejection);
            if (rejection is null || header.Number < rejection.Number)
            {
                Interlocked.CompareExchange(ref _firstRejection, new RejectedBlock(header.Number, rejection?.At ?? DateTime.UtcNow), rejection);
            }
        }

        // Only a block at or above the rejected one shows that the node is past it: the blocks accepted before the
        // rejection are still to become the head, and the same blocks can be handed to the downloader again.
        private void MarkAccepted(ulong blockNumber)
        {
            // Retried: a lower block rejected meanwhile replaces the record, and this block is past that one too
            while (Volatile.Read(ref _firstRejection) is { } rejection && blockNumber >= rejection.Number)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _firstRejection, null, rejection), rejection)) return;
            }
        }

        public async Task<BlocksRequest?> PrepareRequest(CancellationToken cancellation)
        {
            await _requestLock.WaitAsync(cancellation);
            try
            {
                return await DoPrepareRequest(cancellation);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // A cancelled request is not a downloader failure: the dispatcher owns cancellation
                // handling. A cancellation raised by another token still falls through to the
                // catch-all below, so a single bad response cannot finish the feed.
                throw;
            }
            catch (BlockTreeNotReadyException e)
            {
                if (_logger.IsDebug) _logger.Debug($"Block download deferred: {e.Message}");
                return null;
            }
            catch (Exception ex)
            {
                _logger.DebugError($"Unhandled exception in {nameof(BlockDownloader)}: {ex}");
                return null;
            }
            finally
            {
                _requestLock.Release();
            }
        }

        private async Task<BlocksRequest?> DoPrepareRequest(CancellationToken cancellation)
        {
            // The state lookup reads the database, so it is skipped while the queue is full.
            if (IsProcessingQueueFull()) return null;
            (ulong lastInsertedBlock, ulong headLag) = GetStateAvailability();

            int blocksSynced = 0;
            ulong? previousStartingHeaderNumber = null;

            while (true)
            {
                if (IsProcessingQueueFull()) return null;

                if (Interlocked.Exchange(ref _wakeUpPending, false))
                {
                    _hasUncheckedEntries = true;
                    RefreshStoredAccessLists();
                }

                using IOwnedReadOnlyList<BlockHeader?>? headers = await _forwardHeaderProvider.GetBlockHeaders(headLag, (ulong)HeaderLookupSize + 1, cancellation);
                if (cancellation.IsCancellationRequested) return null; // check before every heavy operation
                {
                    if (headers is null || headers.Count <= 1) return null;

                    ReadOnlySpan<BlockHeader?> headersSpan = headers.AsSpan();
                    if (headersSpan[0] is not { } startingHeader) return null;

                    if (_logger.IsTrace) _logger.Trace($"Prepared request from block {startingHeader.Number} to {headersSpan[^1]?.Number}");

                    if (previousStartingHeaderNumber == startingHeader.Number)
                    {
                        // When the block is suggested right between a `NewPayload` and `ForkChoiceUpdatedHandler` the block is not added because it was added already
                        // by NP, but it still a beacon block because `FCU` has not happened yet. Causing this situation.
                        if (_logger.IsDebug) _logger.Debug($"Forward header starting block number did not changed from {previousStartingHeaderNumber}.");
                        return null;
                    }

                    BlockHeader previousHeader = startingHeader;
                    for (int i = 1; i < headersSpan.Length; i++)
                    {
                        if (headersSpan[i] is not { } header) return null;

                        if (header.Number - 1 != previousHeader.Number)
                        {
                            if (_logger.IsWarn) _logger.Warn($"Non consecutive header sequence from forward header provider. {header.Number} vs {previousHeader.Number + 1}");
                            return null;
                        }

                        if (header.ParentHash != previousHeader.Hash)
                        {
                            if (_logger.IsWarn) _logger.Warn($"Unexpected parent hash from forward header provider {header.ParentHash} vs {previousHeader.Hash}");
                            return null;
                        }

                        previousHeader = header;
                    }

                    previousStartingHeaderNumber = startingHeader.Number;
                }

                using ArrayPoolList<BlockEntry> satisfiedEntry = AssembleSatisfiedEntries(headers, lastInsertedBlock, out BlockEntry? invalidBodyEntry, out BlockEntry? unservedEntry);

                if (satisfiedEntry.Count == 0)
                {
                    if (_logger.IsTrace) _logger.Trace($"No entries satisfied");
                }
                else
                {
                    if (_logger.IsDebug) _logger.Debug($"Processing {satisfiedEntry.Count} entries from {satisfiedEntry[0]?.Header.Number ?? ulong.MaxValue} to {satisfiedEntry[^1]?.Header.Number ?? ulong.MaxValue}");
                }

                for (int blockIndex = 0; blockIndex < satisfiedEntry.Count; blockIndex++)
                {
                    if (cancellation.IsCancellationRequested)
                    {
                        if (_logger.IsTrace) _logger.Trace("Peer sync cancelled");
                        break;
                    }

                    BlockEntry entry = satisfiedEntry[blockIndex];
                    Block currentBlock = entry.Block!;

                    if (!IsValidDownloadedBlock(currentBlock, entry.ParentHeader, out string? errorMessage))
                    {
                        if (errorMessage == BlockErrorMessages.FutureSealParameters)
                        {
                            if (_logger.IsDebug) _logger.Debug($"Block {currentBlock.Header.ToString(BlockHeader.Format.Short)} is ahead of the local clock, retrying later");

                            for (int i = blockIndex; i < satisfiedEntry.Count; i++)
                            {
                                _downloadRequests.TryAdd(satisfiedEntry[i].Header.Hash!, satisfiedEntry[i]);
                            }

                            _forwardHeaderProvider.OnBlockAheadOfClock();
                            return null;
                        }

                        PeerInfo? peer = entry.PeerInfo;
                        if (_logger.IsDebug) _logger.Debug($"Invalid downloaded block from {peer:hide}, {errorMessage:hide}");

                        if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, $"invalid block received: {errorMessage}. Block: {currentBlock.Header.ToString(BlockHeader.Format.Short)}");
                        entry.RetryBlockRequest();
                        MarkRejected(currentBlock.Header);

                        // At this point, the chain is somehow invalid. `IForwardHeaderProvider` returned a chain whose block
                        // is interpreted as invalid. `IForwardHeaderProvider` need to provide a different chain later on.
                        return null;
                    }

                    entry.PeerInfo?.RecordServedHead(currentBlock.Number);
                    GC.KeepAlive(entry.ParentHeader); // ParentHeader is used with `Header.MaybeParent` to ensure reference is kept.

                    bool shouldProcess = entry.Header.Number > lastInsertedBlock;
                    if (SuggestBlock(entry.PeerInfo, currentBlock, blockIndex == 0, shouldProcess, ShouldDownloadReceipts(entry.Header, shouldProcess), entry.Receipts))
                    {
                        entry.PeerInfo?.SyncPeer.NotifyUsefulSyncResponse();
                        blocksSynced++;
                    }
                }

                if (invalidBodyEntry is not null && !cancellation.IsCancellationRequested)
                {
                    MarkRejected(invalidBodyEntry.Header);
                    OnInvalidBlockBody(invalidBodyEntry.Header);
                }

                if (unservedEntry is not null && !cancellation.IsCancellationRequested)
                {
                    // Nobody serves the data of an invalid block, so waiting for it would leave the block without a verdict.
                    JudgeBodyWithoutMissingData(unservedEntry);
                    if (unservedEntry.HasInvalidBody) return null;
                }

                // Goes before the size limit, which would drop kept blocks above a first header window that is short.
                if (_hasUncheckedEntries)
                {
                    _hasUncheckedEntries = false;
                    PruneAbandonedEntries(headers!);
                }
                // Should only happen because of a lot of reorg
                // or if the `HeaderLookupSize` become smaller significantly.
                else if (_downloadRequests.Count > headers.Count * 2 && !Volatile.Read(ref _wakeUpPending))
                {
                    PruneRequestMap(headers!);
                }

                if (blocksSynced > 0)
                {
                    _syncReport.FullSyncBlocksDownloaded.Update(_blockTree.BestSuggestedHeader?.Number ?? 0UL);
                }

                _syncReport.FullSyncBlocksDownloaded.CurrentQueued = _downloadRequests.Count;

                if (satisfiedEntry.Count == 0) // Nothing left to process
                {
                    return await AssembleRequest(headers!, lastInsertedBlock, cancellation);
                }
            }
        }

        private bool IsProcessingQueueFull()
        {
            if (_processingQueue.Count <= _maxTxInInProcessingQueue / _estimateTxPerBlock) return false;

            if (_logger.IsTrace) _logger.Trace("Processing queue full");
            return true;
        }

        public void PruneDownloadBuffer()
        {
            // A request still being prepared must not apply the size limit to the entries kept here.
            Volatile.Write(ref _wakeUpPending, true);

            KeyValuePair<Hash256, BlockEntry>[] entries = _downloadRequests.ToArray();
            Array.Sort(entries, static (a, b) => a.Value.Header.Number.CompareTo(b.Value.Header.Number));

            // Withholding required data or serving an invalid body drops the peer, which can put the feed to sleep before
            // the block, or a block behind it, gets its verdict.
            bool behindUnserved = false;
            foreach (KeyValuePair<Hash256, BlockEntry> kv in entries)
            {
                BlockEntry entry = kv.Value;
                if (entry.HasInvalidBody) continue;

                // The bodies above stay even when one between them is missing. The wake-up drops those of an abandoned branch.
                behindUnserved |= entry.Block is not null && entry.IsRequiredDataUnserved;
                if (!behindUnserved || entry.Block is null) _downloadRequests.TryRemove(kv);
            }
        }

        public void OnFeedWakeUp() => Volatile.Write(ref _wakeUpPending, true);

        private bool IsValidDownloadedBlock(Block block, BlockHeader parent, out string? errorMessage)
        {
            if (!HeaderValidator.ValidateHash(block.Header, out Hash256 actualHash))
            {
                errorMessage = BlockErrorMessages.InvalidHeaderHash(block.Header.Hash!, actualHash);
                return false;
            }

            return _blockValidator.ValidateSuggestedBlock(block, parent, out errorMessage, validateHashes: false);
        }

        /// <summary>Validates a block that waits for data no peer serves, and records it when it is invalid.</summary>
        /// <remarks>
        /// The validator would record the parent as the last valid block, but the parent is often only inserted or still
        /// waits itself, so the verdict goes through <see cref="OnInvalidBlockBody"/>, which checks that it is executed.
        /// </remarks>
        private void JudgeBodyWithoutMissingData(BlockEntry entry)
        {
            Block block = entry.Block!;
            string? error;
            using (UntrackedValidation.Begin())
            {
                entry.IsBodyValid = IsValidDownloadedBlock(block, entry.ParentHeader, out error);
            }

            if (entry.IsBodyValid) return;

            if (_logger.IsDebug) _logger.Debug($"Invalid downloaded block whose access list or receipts are not served, {error:hide}");

            // A failure of the local clock, or of a header or body that is not bound to the block hash, does not make the block invalid,
            // so the block keeps waiting for its data without a verdict.
            if (error != BlockErrorMessages.FutureSealParameters
                && HeaderValidator.ValidateHash(entry.Header)
                && _blockValidator.ValidateBodyAgainstHeader(entry.Header, block.Body, out _))
            {
                entry.RejectBody();
                MarkRejected(entry.Header);
                OnInvalidBlockBody(entry.Header);
            }
        }

        /// <summary>
        /// Rejects the body of each requested block that is bound to its header by every body root but does not decode,
        /// as such a body makes the block invalid, not only the peer that served it.
        /// </summary>
        private void RejectUndecodableBodies(BlocksRequest response)
        {
            OwnedBlockBodies? ownedBodies = response.OwnedBodies;
            IOwnedReadOnlyList<BlockHeader>? headers = response.BodiesRequests;
            if (ownedBodies is null || headers is null) return;

            for (int i = 0; i < ownedBodies.Count; i++)
            {
                if (!ownedBodies.IsUndecodableByItsBytes(i) || !TryCalculateBodyRoots(ownedBodies.GetEncoded(i).Span, out BodyRoots roots)) continue;

                foreach (BlockHeader header in headers.AsSpan())
                {
                    if (!roots.AreBoundTo(header)) continue;
                    if (_downloadRequests.TryGetValue(header.Hash!, out BlockEntry? entry)) RejectInvalidBody(header, entry);
                    break;
                }
            }
        }

        private sealed record RejectedBlock(ulong Number, DateTime At);

        private readonly record struct BodyRoots(Hash256 TxRoot, Hash256 UnclesHash, Hash256? WithdrawalsRoot)
        {
            public bool AreBoundTo(BlockHeader header) =>
                TxRoot == header.TxRoot && UnclesHash == header.UnclesHash && WithdrawalsRoot == header.WithdrawalsRoot;
        }

        private static bool TryCalculateBodyRoots(ReadOnlySpan<byte> encodedBody, out BodyRoots roots)
        {
            try
            {
                RlpReader body = new RlpReader(encodedBody).EnterSequence(out _);
                Hash256 txRoot = CalculateIndexedRoot(body.ReadEncodedItem(), BlockBodyDecoder.TransactionsCountLimit);
                Hash256 unclesHash = Keccak.Compute(body.ReadEncodedItem());
                Hash256? withdrawalsRoot = body.HasNext ? CalculateIndexedRoot(body.ReadEncodedItem(), BlockBodyDecoder.WithdrawalsCountLimit) : null;
                roots = new BodyRoots(txRoot, unclesHash, withdrawalsRoot);
                return !body.HasNext;
            }
            catch (Exception)
            {
                roots = default;
                return false;
            }
        }

        private static Hash256 CalculateIndexedRoot(ReadOnlySpan<byte> encodedSequence, RlpLimit countLimit)
        {
            RlpReader items = new RlpReader(encodedSequence).EnterSequence(out _);
            byte[][] values = new byte[items.CountItems(countLimit)][];
            for (int i = 0; i < values.Length; i++)
            {
                if (items.IsNextSequence)
                {
                    values[i] = items.ReadEncodedItem().ToArray();
                    continue;
                }

                ReadOnlySpan<byte> envelope = items.ReadBytes();
                if (envelope.IsEmpty || envelope[0] >= Rlp.EmptyListByte)
                {
                    throw new RlpReaderException("A string item must not hold what a list item encodes");
                }

                values[i] = envelope.ToArray();
            }

            return values.Length == 0 ? Keccak.EmptyTreeHash : TxTrie.CalculateRoot(values);
        }

        private void PruneRequestMap(IOwnedReadOnlyList<BlockHeader> currentHeaders)
        {
            ReadOnlySpan<BlockHeader> currentHeadersSpan = currentHeaders.AsSpan();
            HashSet<Hash256> currentHeaderHashes = [with(currentHeadersSpan.Length)];
            foreach (BlockHeader header in currentHeadersSpan)
            {
                currentHeaderHashes.Add(header.Hash!);
            }

            foreach (KeyValuePair<Hash256, BlockEntry> kv in _downloadRequests)
            {
                if (!currentHeaderHashes.Contains(kv.Key))
                {
                    _downloadRequests.Remove(kv.Key, out _);
                }
            }
        }

        /// <summary>Finds the access lists that were stored while the feed slept, such as by <c>engine_newPayload</c>.</summary>
        private void RefreshStoredAccessLists()
        {
            foreach (KeyValuePair<Hash256, BlockEntry> kv in _downloadRequests)
            {
                BlockEntry entry = kv.Value;
                if (!entry.AccessListStored && entry.EncodedAccessList is null) entry.AccessListStored = IsAccessListStored(entry.Header);
            }
        }

        /// <summary>Drops the entries that are not on the branch of <paramref name="currentHeaders"/>.</summary>
        /// <remarks>An entry above the last header can still be on the branch, so it stays until a later window covers it.</remarks>
        private void PruneAbandonedEntries(IOwnedReadOnlyList<BlockHeader> currentHeaders)
        {
            ulong first = currentHeaders[0].Number;
            ulong last = currentHeaders[^1].Number;
            foreach (KeyValuePair<Hash256, BlockEntry> kv in _downloadRequests)
            {
                ulong number = kv.Value.Header.Number;
                if (number > last)
                {
                    _hasUncheckedEntries = true;
                }
                else if (number < first || currentHeaders[(int)(number - first)].Hash != kv.Key)
                {
                    _downloadRequests.TryRemove(kv);
                }
            }
        }

        // The estimate waits up to a second for a peer to allocate; with no free eth/71 peer that only delays the batch.
        private bool HasFreeBlockAccessListsPeer()
        {
            foreach (PeerInfo peer in _syncPeerPool.InitializedPeers)
            {
                if (peer.CanBeAllocated(AllocationContexts.BlockAccessLists)) return true;
            }

            return false;
        }

        /// <summary>The highest head of the awake peers that serve block access lists, or <c>null</c> when no such peer is connected.</summary>
        /// <remarks>
        /// The access list allocation takes only an awake peer whose head is at or above the requested blocks.
        /// A peer sleeps for lists after it answers without one, see <see cref="SleepForAccessLists"/>.
        /// </remarks>
        private ulong? GetBlockAccessListsPeerHead()
        {
            ulong? head = null;
            foreach (PeerInfo peer in _syncPeerPool.InitializedPeers)
            {
                if (peer.SyncPeer.SupportsBlockAccessLists() && !peer.IsAsleep(AllocationContexts.BlockAccessLists)) head = ulong.Max(head ?? 0, peer.HeadNumber);
            }

            return head;
        }

        /// <summary>Marks whether no awake eth/71 peer has the block, for a block that executes without its list.</summary>
        /// <remarks>
        /// Without such a peer every request for the list fails, so the block executes without waiting for the retries.
        /// This is checked on each pass, so a peer that connects or wakes later serves the list. The peers are read once per pass.
        /// </remarks>
        private void UpdateNoAccessListPeer(BlockEntry entry, ref ulong? peerHead, ref bool peerHeadKnown)
        {
            if (!entry.CanExecuteMissingData) return;

            if (!peerHeadKnown)
            {
                peerHead = GetBlockAccessListsPeerHead();
                peerHeadKnown = true;
            }

            entry.NoAccessListPeer = peerHead is not { } head || entry.Header.Number > head;
        }

        private async Task<BlocksRequest?> AssembleRequest(IOwnedReadOnlyList<BlockHeader> headers, ulong lastInsertedBlock, CancellationToken cancellation)
        {
            ArrayPoolList<BlockHeader> receiptsToDownload = [with(headers.Count)];
            ArrayPoolList<int> expectedReceiptCounts = [with(headers.Count)];
            ArrayPoolList<BlockHeader> bodiesToDownload = [with(headers.Count)];
            ArrayPoolList<BlockHeader> blockAccessListsToDownload = [with(headers.Count)];
            try
            {
                return await FillRequest(headers, lastInsertedBlock, receiptsToDownload, expectedReceiptCounts, bodiesToDownload, blockAccessListsToDownload, cancellation);
            }
            catch
            {
                // The lists go to the request only on success, and the empty request disposes them itself.
                bodiesToDownload.Dispose();
                blockAccessListsToDownload.Dispose();
                receiptsToDownload.Dispose();
                expectedReceiptCounts.Dispose();
                throw;
            }
        }

        private async Task<BlocksRequest?> FillRequest(
            IOwnedReadOnlyList<BlockHeader> headers,
            ulong lastInsertedBlock,
            ArrayPoolList<BlockHeader> receiptsToDownload,
            ArrayPoolList<int> expectedReceiptCounts,
            ArrayPoolList<BlockHeader> bodiesToDownload,
            ArrayPoolList<BlockHeader> blockAccessListsToDownload,
            CancellationToken cancellation)
        {
            BlocksRequestContentType? requestContentType = null;

            int bodiesRequestSize =
                (await _syncPeerPool.EstimateRequestLimit(RequestType.Bodies, EstimatedAllocationStrategy, AllocationContexts.Blocks, cancellation))
                ?? GethSyncLimits.MaxBodyFetch;
            int? blockAccessListsRequestSize = null;
            ulong? blockAccessListsPeerHead = null;
            bool blockAccessListsPeerHeadKnown = false;
            bool accessListsInBuffer = false;
            int receiptsRequestSize =
                (await _syncPeerPool.EstimateRequestLimit(RequestType.Receipts, BlocksSyncPeerAllocationStrategyFactory.ReceiptsAllocationStrategy, AllocationContexts.Blocks, cancellation))
                ?? GethSyncLimits.MaxReceiptFetch;

            int headersCount = headers.Count;
            BlockHeader parentHeader = headers[0];
            for (int i = 1; i < headersCount; i++)
            {
                BlockHeader blockHeader = headers[i];
                if (parentHeader.Hash != blockHeader.ParentHash)
                {
                    // Precaution for weird consensus
                    throw new InvalidOperationException($"{nameof(IForwardHeaderProvider)} return a disconnected chain");
                }

                BlockEntry? entry;
                while (!_downloadRequests.TryGetValue(blockHeader.Hash!, out entry))
                {
                    _downloadRequests.TryAdd(
                        blockHeader.Hash!,
                        new BlockEntry(
                            parentHeader,
                            blockHeader,
                            Block: TryGetLocalBlock(blockHeader),
                            Receipts: null,
                            PeerInfo: null,
                            EncodedAccessList: null)
                        { AccessListStored = IsAccessListStored(blockHeader) });
                }

                // Neither a block whose body is invalid nor its descendants are downloaded.
                if (entry.HasInvalidBody) break;

                bool shouldProcess = blockHeader.Number > lastInsertedBlock;
                entry.CanExecuteMissingData = shouldProcess && ShouldDownloadAccessList(blockHeader, true);
                parentHeader = blockHeader;

                UpdateNoAccessListPeer(entry, ref blockAccessListsPeerHead, ref blockAccessListsPeerHeadKnown);

                if ((requestContentType is null or BlocksRequestContentType.Bodies) && entry.NeedBodyDownload)
                {
                    entry.MarkBlockRequestSent();
                    bodiesToDownload.Add(blockHeader);
                    requestContentType = BlocksRequestContentType.Bodies;
                }

                bool downloadAccessList = ShouldDownloadAccessList(blockHeader, shouldProcess);
                accessListsInBuffer |= entry.EncodedAccessList is not null || (downloadAccessList && !entry.HasAccessList);
                if (downloadAccessList && (requestContentType is null or BlocksRequestContentType.BlockAccessLists) && entry.NeedAccessListDownload)
                {
                    blockAccessListsRequestSize ??=
                        (HasFreeBlockAccessListsPeer()
                            ? await _syncPeerPool.EstimateRequestLimit(RequestType.BlockAccessLists, BlocksSyncPeerAllocationStrategyFactory.BlockAccessListsAllocationStrategy, AllocationContexts.BlockAccessLists, cancellation)
                            : null)
                        ?? GethSyncLimits.MaxBodyFetch;

                    if (blockAccessListsToDownload.Count < blockAccessListsRequestSize.Value)
                    {
                        entry.MarkAccessListRequestSent();
                        blockAccessListsToDownload.Add(blockHeader);
                        requestContentType = BlocksRequestContentType.BlockAccessLists;
                    }
                }

                if (
                    ShouldDownloadReceipts(blockHeader, shouldProcess) &&
                    (requestContentType is null or BlocksRequestContentType.Receipts) &&
                    entry.NeedReceiptDownload)
                {
                    entry.MarkReceiptRequestSent();
                    receiptsToDownload.Add(blockHeader);
                    expectedReceiptCounts.Add(entry.Block!.Transactions.Length);
                    requestContentType = BlocksRequestContentType.Receipts;
                }

                if (bodiesToDownload.Count >= bodiesRequestSize)
                {
                    break;
                }
                if (blockAccessListsRequestSize is not null && blockAccessListsToDownload.Count >= blockAccessListsRequestSize.Value)
                {
                    break;
                }
                if (receiptsToDownload.Count >= receiptsRequestSize)
                {
                    break;
                }
            }

            // When no block in the buffer holds or still needs a list, e.g. all are stored or below the serving window,
            // the last downloaded list size no longer limits the buffer. A break leaves headers unchecked, so it keeps the estimate.
            if (!accessListsInBuffer && bodiesToDownload.Count < bodiesRequestSize && receiptsToDownload.Count < receiptsRequestSize)
            {
                _estimateAccessListKbPerBlock = 0;
            }

            if (_logger.IsTrace) _logger.Trace($"Assembled request of {bodiesToDownload.Count} bodies, {blockAccessListsToDownload.Count} access lists and {receiptsToDownload.Count} receipts.");

            if (receiptsToDownload.Count + bodiesToDownload.Count + blockAccessListsToDownload.Count == 0)
            {
                bodiesToDownload.Dispose();
                blockAccessListsToDownload.Dispose();
                receiptsToDownload.Dispose();
                expectedReceiptCounts.Dispose();
                return null;
            }

            return new BlocksRequest()
            {
                BodiesRequests = bodiesToDownload,
                BlockAccessListsRequests = blockAccessListsToDownload,
                ReceiptsRequests = receiptsToDownload,
                ExpectedReceiptCounts = expectedReceiptCounts,
            };
        }

        /// <param name="invalidBodyEntry">The entry after the satisfied ones when its body is rejected as invalid in its block.</param>
        /// <param name="unservedEntry">
        /// The first entry with a body not validated yet, when a peer did not serve the required data of it or of an entry before it.
        /// </param>
        private ArrayPoolList<BlockEntry> AssembleSatisfiedEntries(IOwnedReadOnlyList<BlockHeader?> headers, ulong lastInsertedBlock, out BlockEntry? invalidBodyEntry, out BlockEntry? unservedEntry)
        {
            ArrayPoolList<BlockEntry>? satisfiedEntry = null;
            invalidBodyEntry = null;
            unservedEntry = null;
            try
            {
                satisfiedEntry = [with(headers.Count)];
                ulong? blockAccessListsPeerHead = null;
                bool blockAccessListsPeerHeadKnown = false;
                bool behindUnserved = false;
                ReadOnlySpan<BlockHeader?> headersSpan = headers.AsSpan();
                for (int i = 1; i < headersSpan.Length; i++)
                {
                    BlockHeader? blockHeader = headersSpan[i];
                    if (blockHeader is null) break;
                    if (!_downloadRequests.TryGetValue(blockHeader.Hash!, out BlockEntry? blockEntry))
                    {
                        if (TryGetLocalBlock(blockHeader) is not { } localBlock) break;
                        blockEntry = _downloadRequests.GetOrAdd(blockHeader.Hash!, new BlockEntry(headersSpan[i - 1]!, blockHeader, localBlock, Receipts: null, PeerInfo: null, EncodedAccessList: null)
                        { AccessListStored = IsAccessListStored(blockHeader) });
                    }

                    bool shouldProcess = blockHeader.Number > lastInsertedBlock;
                    blockEntry.CanExecuteMissingData = shouldProcess && ShouldDownloadAccessList(blockHeader, true);
                    if (blockEntry.Block is null)
                    {
                        if (blockEntry.HasInvalidBody) invalidBodyEntry = blockEntry;
                        break;
                    }
                    // A peer that answered without the list sleeps for lists, so the block need not wait for the next request.
                    UpdateNoAccessListPeer(blockEntry, ref blockAccessListsPeerHead, ref blockAccessListsPeerHeadKnown);
                    if (behindUnserved
                        || (ShouldDownloadAccessList(blockHeader, shouldProcess) && !blockEntry.HasAccessList)
                        || (ShouldDownloadReceipts(blockHeader, shouldProcess) && !blockEntry.HasReceipt))
                    {
                        if (!RecordsInvalidBlockBodies || !(behindUnserved || blockEntry.IsRequiredDataUnserved)) break;

                        // Proof-of-work checks, such as those of uncles, look ancestors up in the block tree, which lacks the ones that wait.
                        if (behindUnserved && !blockHeader.Difficulty.IsZero) break;

                        // A valid block still waits for its data, but an invalid block behind it must not wait with it.
                        behindUnserved = true;
                        if (blockEntry.IsBodyValid) continue;
                        unservedEntry = blockEntry;
                        break;
                    }

                    if (_admissionDelay.ShouldDefer(blockEntry.Block.Header)) break;

                    satisfiedEntry.Add(blockEntry);
                    _downloadRequests.Remove(blockHeader.Hash!, out _);
                }

                return satisfiedEntry;
            }
            catch
            {
                satisfiedEntry?.Dispose();
                throw;
            }
        }

        public SyncResponseHandlingResult HandleResponse(BlocksRequest response, PeerInfo? peer)
        {
            response.VerifiedProgressContexts = AllocationContexts.None;
            using BlocksRequest _ = response;
            SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
            BlockBody?[]? bodies;
            bool[]? wideVBodies = null;
            int requestedBodies = response.BodiesRequests.Count;
            int receivedBodies = response.OwnedBodies?.Count ?? 0;
            if (receivedBodies > requestedBodies)
            {
                if (_logger.IsDebug) _logger.Debug($"Invalid block bodies from {peer:hide}: {receivedBodies} bodies for {requestedBodies} requested");
                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "more block bodies received than requested");
                bodies = null;
                result = SyncResponseHandlingResult.LesserQuality;
            }
            else
            {
                try
                {
                    bodies = response.OwnedBodies?.Bodies;
                }
                // Any decode failure comes from the bytes the peer sent, so it is the peer's fault, unless the downloader
                // records invalid blocks and each body that fails holds a legacy v too wide to decode, or a body that fails is
                // bound to its header by every body root; either makes its block invalid as it makes engine_newPayload answer invalid.
                catch (Exception e)
                {
                    bodies = e is RlpReaderException && RecordsInvalidBlockBodies ? response.OwnedBodies!.DecodeEachAlone(out wideVBodies) : null;
                    if (bodies is null)
                    {
                        if (_logger.IsDebug) _logger.Debug($"Invalid block bodies from {peer:hide}: {e.Message}");
                        if (RecordsInvalidBlockBodies) RejectUndecodableBodies(response);
                        if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "invalid block bodies received");
                        result = SyncResponseHandlingResult.LesserQuality;
                    }
                    else if (_logger.IsDebug) _logger.Debug($"Block bodies from {peer:hide} hold a legacy v too wide to decode: {e.Message}");
                }
            }

            // Disposed before the response, whose encoded memory the transactions of these bodies refer to.
            using WideVBodyRentals wideVBodyRentals = new(bodies, wideVBodies);
            if (wideVBodies is null) response.OwnedBodies?.Disown();
            IOwnedReadOnlyList<byte[]?>? blockAccessLists = response.BlockAccessLists;
            bool unsupportedBlockAccessListsPeer = response.BlockAccessListsRequests.Count > 0 &&
                                                   peer is not null &&
                                                   !peer.SyncPeer.SupportsBlockAccessLists();

            using ArrayPoolListRef<Block> blocks = new(requestedBodies);
            int bodiesCount = 0;
            int invalidBodiesCount = 0;
            bool undecodableBodyFits = false;
            int blockAccessListsCount = 0;
            int receiptsCount = 0;

            // Body replies are sparse: a peer omits the bodies it does not have, so the reply is consumed
            // with a cursor and a body that does not fit its header is retried against the headers behind it.
            int requestedBodiesCount = response.BodiesRequests.Count;
            int receivedBodiesCount = bodies?.Length ?? 0;
            int speculativeBodyCount = Math.Min(requestedBodiesCount, receivedBodiesCount);
            int requestedReceiptsCount = response.ReceiptsRequests.Count;
            int receiptsServed = response.Receipts?.Count ?? 0;
            int preparedReceiptsCount = Math.Min(requestedReceiptsCount, receiptsServed);
            int processorCount = Environment.ProcessorCount;
            using ParallelUnbalancedWork.WorkerScope? workerScope =
                (speculativeBodyCount >= 2 || preparedReceiptsCount >= 2) && processorCount > 1
                    ? ParallelUnbalancedWork.BeginWorkerScope(processorCount)
                    : null;

            int firstBodyMismatch = 0;
            if (speculativeBodyCount >= 2)
            {
                firstBodyMismatch = speculativeBodyCount;
                ParallelUnbalancedWork.For(0, speculativeBodyCount, i =>
                {
                    if (i >= Volatile.Read(ref firstBodyMismatch)) return;
                    BlockBody? candidate = bodies![i];
                    if (candidate is null) return;
                    if (!_blockValidator.ValidateBodyAgainstHeader(response.BodiesRequests[i], candidate, out string? ignoredError))
                    {
                        InterlockedEx.Min(ref firstBodyMismatch, i);
                    }
                });

                for (int i = 0; i < firstBodyMismatch; i++)
                {
                    BlockHeader header = response.BodiesRequests[i];
                    _downloadRequests.TryGetValue(header.Hash!, out BlockEntry? entry);
                    BlockBody? body = bodies![i];
                    if (body is null)
                    {
                        entry?.RetryBlockRequest();
                        continue;
                    }

                    if (entry is not null && wideVBodies is not null && wideVBodies[i])
                    {
                        if (RejectInvalidBody(header, entry)) invalidBodiesCount++;
                        else undecodableBodyFits = true;
                        continue;
                    }

                    if (entry is null)
                    {
                        continue;
                    }

                    blocks.Add(AcceptBody(entry, body, peer));
                    bodiesCount++;
                }
            }

            int bodyIndex = firstBodyMismatch;
            Hash256? rejectedBodyTxRoot = null;
            BlockBodyValidationCache bodyCache = default;
            for (int i = firstBodyMismatch; i < requestedBodiesCount; i++)
            {
                BlockHeader header = response.BodiesRequests[i];
                _downloadRequests.TryGetValue(header.Hash!, out BlockEntry? entry);

                if (receivedBodiesCount <= bodyIndex)
                {
                    entry?.RetryBlockRequest();
                    continue;
                }

                BlockBody? body = bodies![bodyIndex];
                if (body is null)
                {
                    bodyIndex++;
                    rejectedBodyTxRoot = null;
                    bodyCache = default;
                    entry?.RetryBlockRequest();
                    continue;
                }

                string? bodyError = null;
                bool bodyFitsHeader = (rejectedBodyTxRoot is null || rejectedBodyTxRoot == header.TxRoot)
                                      && _blockValidator.ValidateBodyAgainstHeader(header, body, ref bodyCache, out bodyError);
                if (!bodyFitsHeader)
                {
                    if (_logger.IsTrace) _logger.Trace($"Body {bodyIndex} from {peer:hide} does not fit {header.ToString(BlockHeader.Format.Short)}: {bodyError ?? "tx root differs"}");
                    rejectedBodyTxRoot ??= bodyCache.GetTxRoot(body);
                    entry?.RetryBlockRequest();
                    continue;
                }

                if (entry is not null && wideVBodies is not null && wideVBodies[bodyIndex])
                {
                    if (RejectInvalidBody(header, entry)) invalidBodiesCount++;
                    else undecodableBodyFits = true;
                    bodyIndex++;
                    rejectedBodyTxRoot = null;
                    bodyCache = default;
                    continue;
                }

                bodyIndex++;
                rejectedBodyTxRoot = null;
                bodyCache = default;
                if (entry is null)
                {
                    continue;
                }

                blocks.Add(AcceptBody(entry, body, peer));
                bodiesCount++;
            }

            if (undecodableBodyFits)
            {
                if (_logger.IsDebug) _logger.Debug($"Invalid block bodies from {peer:hide}: a body with a legacy v too wide to decode is not proven invalid in its block");
                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "invalid block bodies received");
                result = SyncResponseHandlingResult.LesserQuality;
            }

            if (bodyIndex < receivedBodiesCount)
            {
                if (_logger.IsDebug) _logger.Debug($"Invalid downloaded block from {peer:hide}, a body matches none of the requested headers");

                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "invalid block received: body matches none of the requested headers");
                result = SyncResponseHandlingResult.LesserQuality;
            }

            if (result == SyncResponseHandlingResult.OK)
            {
                if (bodiesCount > 0)
                {
                    long txCount = 0;
                    foreach (Block block in blocks)
                    {
                        txCount += block.Transactions?.Length ?? 0;
                    }
                    _estimateTxPerBlock = (int)Math.Max(txCount / blocks.Count, MinEstimateTxPerBlock);
                }
            }

            if (preparedReceiptsCount > 0)
            {
                ReceiptValidationItem[] items = ArrayPool<ReceiptValidationItem>.Shared.Rent(preparedReceiptsCount);
                items.AsSpan(0, preparedReceiptsCount).Clear();
                try
                {
                    if (preparedReceiptsCount == 1)
                    {
                        PrepareReceiptItem(response.ReceiptsRequests[0], response.Receipts!, 0, ref items[0]);
                    }
                    else
                    {
                        ParallelUnbalancedWork.For(0, preparedReceiptsCount, i =>
                            PrepareReceiptItem(response.ReceiptsRequests[i], response.Receipts!, i, ref items[i]));
                    }

                    for (int i = 0; i < preparedReceiptsCount; i++)
                    {
                        BlockHeader header = response.ReceiptsRequests[i];
                        ref ReceiptValidationItem item = ref items[i];
                        switch (item.Outcome)
                        {
                            case ReceiptItemOutcome.NotInMap:
                                break;

                            case ReceiptItemOutcome.DecodeFailed:
                                if (_logger.IsDebug) _logger.Debug($"Invalid receipts from {peer:hide} for block {header.ToString(BlockHeader.Format.Short)}: {item.ErrorMessage}");
                                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "invalid receipts received");
                                result = SyncResponseHandlingResult.LesserQuality;
                                item.Entry!.RetryReceiptRequest();
                                break;

                            case ReceiptItemOutcome.NullReceipts:
                                item.Entry!.RecordMissingReceipt();
                                item.Entry.RetryReceiptRequest();
                                break;

                            case ReceiptItemOutcome.MissingBlock:
                                // Could happen if the buffer is reduced and then reenlarged.
                                item.Entry!.RetryBlockRequest();
                                item.Entry.RetryReceiptRequest();
                                break;

                            case ReceiptItemOutcome.RecoveryFailed:
                                if (_logger.IsDebug) _logger.Debug($"Recovery failure from {peer:hide} for block {header.ToString(BlockHeader.Format.Short)}");
                                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "receipt recovery failed");
                                result = SyncResponseHandlingResult.LesserQuality;
                                item.Entry!.RetryReceiptRequest();
                                break;

                            case ReceiptItemOutcome.InvalidRoot:
                                if (_logger.IsDebug) _logger.Debug($"Invalid receipt root from {peer:hide} for block {header.ToString(BlockHeader.Format.Short)}");
                                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, "invalid receipt root");
                                result = SyncResponseHandlingResult.LesserQuality;
                                item.Entry!.RetryReceiptRequest();
                                break;

                            case ReceiptItemOutcome.Valid:
                                if (_logger.IsTrace) _logger.Trace($"Adding receipts to requests map {item.Entry!.Header.Number}");
                                item.Entry!.ResetMissingReceipt();
                                item.Entry.Receipts = item.Receipts;
                                item.Entry.PeerInfo = peer;
                                receiptsCount++;
                                peer?.RecordHistoryData(AllocationContexts.Receipts, header.Number);
                                break;
                        }
                    }
                }
                finally
                {
                    ArrayPool<ReceiptValidationItem>.Shared.Return(items, clearArray: true);
                }
            }

            for (int i = preparedReceiptsCount; i < requestedReceiptsCount; i++)
            {
                BlockHeader header = response.ReceiptsRequests[i];
                if (!_downloadRequests.TryGetValue(header.Hash!, out BlockEntry? entry))
                {
                    continue;
                }

                // A non-empty reply cut short by the peer's size limit is not evidence the data is missing.
                if (receiptsServed == 0) entry.RecordMissingReceipt();
                entry.RetryReceiptRequest();
            }

            long blockAccessListsBytes = 0;
            // An answer that stores no list is still progress, so the zero-progress rule below does not put the peer to sleep for blocks.
            int answeredWithoutStoredListCount = 0;
            for (int i = 0; i < response.BlockAccessListsRequests.Count; i++)
            {
                BlockHeader header = response.BlockAccessListsRequests[i];
                if (!_downloadRequests.TryGetValue(header.Hash!, out BlockEntry? entry))
                {
                    // The block left the buffer while the request was in flight, e.g. released without its list.
                    if (blockAccessLists is not null) answeredWithoutStoredListCount++;
                    continue;
                }

                if (TryHandleBlockAccessListResponse(header, entry, blockAccessLists, i, unsupportedBlockAccessListsPeer, peer, ref result))
                {
                    blockAccessListsCount++;
                    blockAccessListsBytes += entry.EncodedAccessList!.Length;
                }
                else if (blockAccessLists is not null && entry.CanExecuteMissingData)
                {
                    answeredWithoutStoredListCount++;
                }
            }

            if (blockAccessListsCount > 0)
            {
                _estimateAccessListKbPerBlock = (int)(blockAccessListsBytes / blockAccessListsCount / 1000);
            }

            if (result == SyncResponseHandlingResult.OK)
            {
                // Request and body does not have the same size so this heuristic is wrong.
                if (bodiesCount + invalidBodiesCount + blockAccessListsCount + answeredWithoutStoredListCount + receiptsCount == 0)
                {
                    // Trigger sleep
                    result = SyncResponseHandlingResult.LesserQuality;
                }
            }

            if (bodiesCount > 0) response.VerifiedProgressContexts |= AllocationContexts.Bodies;
            if (receiptsCount > 0) response.VerifiedProgressContexts |= AllocationContexts.Receipts;
            if (blockAccessListsCount > 0) response.VerifiedProgressContexts |= AllocationContexts.BlockAccessLists;
            HandleSyncRequestResult(response.DownloadTask, peer);

            return result;
        }

        private Block AcceptBody(BlockEntry entry, BlockBody body, PeerInfo? peer)
        {
            Block block = new(entry.Header, body)
            {
                EncodedBlockAccessList = entry.EncodedAccessList
            };

            if (_logger.IsTrace) _logger.Trace($"Adding block to requests map {entry.Header.Number}");
            entry.Block = block;
            entry.PeerInfo = peer;
            peer?.RecordHistoryData(AllocationContexts.Bodies, block.Number);
            return block;
        }

        private bool TryHandleBlockAccessListResponse(
            BlockHeader header,
            BlockEntry entry,
            IOwnedReadOnlyList<byte[]?>? blockAccessLists,
            int index,
            bool unsupportedBlockAccessListsPeer,
            PeerInfo? peer,
            ref SyncResponseHandlingResult result)
        {
            int served = blockAccessLists?.Count ?? 0;
            if (blockAccessLists is null || served <= index)
            {
                if (unsupportedBlockAccessListsPeer)
                {
                    result = SyncResponseHandlingResult.LesserQuality;
                }

                if (served == 0) entry.RecordMissingAccessList();
                if (blockAccessLists is { Count: 0 }) SleepForAccessLists(entry, peer);
                entry.RetryAccessListRequest();
                return false;
            }

            byte[]? encodedAccessList = blockAccessLists[index];
            if (encodedAccessList is null)
            {
                entry.RecordMissingAccessList();
                entry.RetryAccessListRequest();
                SleepForAccessLists(entry, peer);
                bool mustServe = _balServingWindow.MustServe(header, peer?.HeadNumber ?? 0);
                // Outside the serving window (e.g. full sync resuming far behind after downtime) a required list may be
                // pruned on every peer, so the answer is not proof of withholding.
                if (mustServe || !entry.CanExecuteMissingData)
                {
                    // A weak peer sleeps, so each retry of a list that the block does not need would hold the block back.
                    if (!entry.CanExecuteMissingData) result = SyncResponseHandlingResult.LesserQuality;
                    WarnUnservedAccessList(header, peer, mustServe, entry.CanExecuteMissingData);
                    // The peer that served this block's body or receipts has the block, so it is withholding the list.
                    // When processing can go ahead without the list, a peer still backfilling lists is not worth dropping.
                    if (mustServe && !entry.CanExecuteMissingData && peer is not null && ReferenceEquals(entry.PeerInfo, peer))
                    {
                        _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, $"withheld block access list. Block: {header.ToString(BlockHeader.Format.Short)}");
                    }
                }
                return false;
            }

            if (!BlockAccessListHashValidator.Validate(header, encodedAccessList, out string? errorMessage))
            {
                if (_logger.IsDebug) _logger.Debug($"Invalid block access list from {peer:hide} for block {header.ToString(BlockHeader.Format.Short)}, {errorMessage:hide}");

                if (peer is not null) _syncPeerPool.ReportBreachOfProtocol(peer, DisconnectReason.ForwardSyncFailed, $"invalid block access list received: {errorMessage}. Block: {header.ToString(BlockHeader.Format.Short)}");
                result = SyncResponseHandlingResult.LesserQuality;
                entry.RetryAccessListRequest();
                return false;
            }

            entry.ResetMissingAccessList();
            entry.EncodedAccessList = encodedAccessList;
            // Read once: a concurrent PrepareRequest can reject the body and clear the property.
            if (entry.Block is { } block)
            {
                block.EncodedBlockAccessList = encodedAccessList;
            }

            entry.PeerInfo = peer;
            return true;
        }

        /// <summary>Puts a peer that answered without the list of a block that executes without it to sleep for lists only.</summary>
        /// <remarks>
        /// A retry then goes to another peer. With no other awake list peer that has the block, the block executes at once.
        /// The pool wakes the peer later, so a peer that was still backfilling lists serves them again.
        /// </remarks>
        private static void SleepForAccessLists(BlockEntry entry, PeerInfo? peer)
        {
            if (entry.CanExecuteMissingData) peer?.PutToSleep(AllocationContexts.BlockAccessLists, DateTime.UtcNow);
        }

        /// <summary>Warns, at most once a minute, that a static or trusted peer did not serve a block access list it must serve.</summary>
        /// <remarks>
        /// Only an operator-chosen peer is worth a warning: with it as the sole peer, sync cannot pass a block that needs the list,
        /// and a block that can execute without it executes slower.
        /// </remarks>
        private void WarnUnservedAccessList(BlockHeader header, PeerInfo? peer, bool insideServingWindow, bool canExecuteWithoutList)
        {
            if (!_logger.IsWarn || peer?.SyncPeer.Node is not { } node || !(node.IsStatic || node.IsTrusted)) return;

            long now = Environment.TickCount64;
            long next = Interlocked.Read(ref _nextUnservedAccessListWarningMs);
            if (now < next || Interlocked.CompareExchange(ref _nextUnservedAccessListWarningMs, now + UnservedAccessListWarningIntervalMs, next) != next) return;

            string reason = insideServingWindow ? "withheld" : "withheld or past the retention window";
            string effect = canExecuteWithoutList
                ? "another peer serves it, or the block executes without it"
                : "sync cannot pass this block until another peer serves it";
            _logger.Warn($"{(node.IsStatic ? "Static" : "Trusted")} peer {peer:hide} did not serve the block access list of {header.ToString(BlockHeader.Format.Short)} ({reason}); {effect}.");
        }

        private enum BlocksRequestContentType
        {
            Bodies,
            BlockAccessLists,
            Receipts
        }

        private enum ReceiptItemOutcome : byte
        {
            NotInMap,
            DecodeFailed,
            NullReceipts,
            MissingBlock,
            RecoveryFailed,
            InvalidRoot,
            Valid
        }

        private struct ReceiptValidationItem
        {
            public ReceiptItemOutcome Outcome;
            public BlockEntry? Entry;
            public TxReceipt[]? Receipts;
            public string? ErrorMessage;
        }

        private void PrepareReceiptItem(
            BlockHeader header,
            IOwnedReadOnlyList<TxReceipt[]?> responseReceipts,
            int index,
            ref ReceiptValidationItem result)
        {
            if (!_downloadRequests.TryGetValue(header.Hash!, out BlockEntry? entry))
            {
                result.Outcome = ReceiptItemOutcome.NotInMap;
                return;
            }

            result.Entry = entry;
            TxReceipt[]? receipts;
            try
            {
                receipts = responseReceipts[index];
            }
            // Receipts kept encoded decode on this first read, so a failure comes from the bytes the peer sent.
            catch (Exception e)
            {
                result.Outcome = ReceiptItemOutcome.DecodeFailed;
                result.ErrorMessage = e.Message;
                return;
            }

            if (receipts is null)
            {
                result.Outcome = ReceiptItemOutcome.NullReceipts;
                return;
            }

            Block? block = entry.Block;
            if (block is null)
            {
                result.Outcome = ReceiptItemOutcome.MissingBlock;
                return;
            }

            if (_receiptsRecovery.TryRecover(block, receipts, false) == ReceiptsRecoveryResult.Fail)
            {
                result.Outcome = ReceiptItemOutcome.RecoveryFailed;
                return;
            }

            if (!ValidateReceiptsRoot(block, receipts, responseReceipts, index))
            {
                result.Outcome = ReceiptItemOutcome.InvalidRoot;
                return;
            }

            result.Outcome = ReceiptItemOutcome.Valid;
            result.Receipts = receipts;
        }

        private bool ValidateReceiptsRoot(
            Block block,
            TxReceipt[] blockReceipts,
            IOwnedReadOnlyList<TxReceipt[]?> responseReceipts,
            int index)
        {
            IReleaseSpec spec = _specProvider.GetSpec(block.Header);
            if (block.ReceiptsRoot == Keccak.EmptyTreeHash)
            {
                return blockReceipts.Length == 0;
            }

            if (responseReceipts is NetworkBlockReceipts { WithBloom: false } network
                && ReceiptTrie.TryCalculateRoot(spec, network.GetEncoded(index).Span, withBloom: false, out Hash256 encodedRoot)
                && encodedRoot == block.ReceiptsRoot)
            {
                return true;
            }

            Hash256 receiptsRoot = ReceiptTrie.CalculateRoot(spec, blockReceipts, _receiptEncoder);
            return receiptsRoot == block.ReceiptsRoot;
        }

        /// <summary>Whether this header requires a BAL before suggestion.</summary>
        protected virtual bool ShouldDownloadAccessList(BlockHeader header, bool shouldProcess) => !shouldProcess;

        /// <summary>Whether the block access list of this header is already in the store, so that it is not downloaded.</summary>
        /// <remarks>Checked when the block enters the download buffer and when the feed wakes up; processing takes a stored list from the store.</remarks>
        protected virtual bool IsAccessListStored(BlockHeader header) => false;

        /// <summary>Whether this header requires receipts before suggestion.</summary>
        protected virtual bool ShouldDownloadReceipts(BlockHeader header, bool shouldProcess) => !shouldProcess;

        /// <summary>
        /// Returns a block already stored locally for <paramref name="header"/>, so that its body is not downloaded again.
        /// </summary>
        /// <returns>The stored block, or <c>null</c> when the body has to be downloaded from a peer.</returns>
        protected virtual Block? FindLocalBlock(BlockHeader header) => null;

        /// <summary>
        /// Whether <see cref="OnInvalidBlockBody"/> records the block, so that a body bound to its header that does not decode
        /// makes the block invalid rather than only the peer at fault.
        /// </summary>
        /// <remarks>
        /// Without it, such a body is the peer's fault and no body of the reply is used.
        /// A body that only exceeds a decoder limit is not judged undecodable, as a local limit does not establish that the block is invalid.
        /// </remarks>
        protected virtual bool RecordsInvalidBlockBodies => false;

        /// <summary>
        /// Called for a requested block that is invalid because its body, bound to the header by its hash and every body
        /// root, does not decode, or because it fails validation while a peer does not serve its access list or receipts.
        /// </summary>
        /// <remarks>
        /// Called only when <see cref="RecordsInvalidBlockBodies"/> is set, once every ancestor of the block is either
        /// suggested, or found valid while it waits for data that no peer serves.
        /// Called again on each later pass that reaches the block, which restores a record that is no longer kept and
        /// adds the last valid hash once the parent is executed.
        /// </remarks>
        protected virtual void OnInvalidBlockBody(BlockHeader header) { }

        /// <summary>
        /// Rejects the body of <paramref name="header"/>, which fits the header by every body root and does not decode.
        /// </summary>
        /// <remarks>A rejected body is not downloaded again.</remarks>
        /// <returns>Whether the body is rejected; otherwise the body is not proven to be that of the block and the peer is at fault.</returns>
        private bool RejectInvalidBody(BlockHeader header, BlockEntry entry)
        {
            if (entry.Block is not null || !HeaderValidator.ValidateHash(header))
            {
                entry.RetryBlockRequest();
                return false;
            }

            if (_logger.IsDebug) _logger.Debug($"Invalid block {header.ToString(BlockHeader.Format.Short)}: its body does not decode");
            entry.RejectBody();
            return true;
        }

        /// <summary>Returns the pooled transactions of the bodies that hold a <c>v</c> too wide to decode.</summary>
        private readonly struct WideVBodyRentals(BlockBody?[]? bodies, bool[]? wideVBodies) : IDisposable
        {
            public void Dispose()
            {
                if (wideVBodies is null) return;
                for (int i = 0; i < wideVBodies.Length; i++)
                {
                    if (wideVBodies[i]) BlockBodyDecoder.ReturnTransactions(bodies![i]);
                }
            }
        }

        private Block? TryGetLocalBlock(BlockHeader header)
        {
            if (FindLocalBlock(header) is not { } localBlock) return null;

            // Only check binding a stored body to its header: IsValidDownloadedBlock skips the roots (validateHashes: false),
            // and a beacon body can mismatch its header, e.g. a Taiko payload with null Transactions/Withdrawals stored under the wire roots.
            if (!_blockValidator.ValidateBodyAgainstHeader(header, localBlock.Body, out string? errorMessage))
            {
                if (_logger.IsDebug) _logger.Debug($"Stored body of {header.ToString(BlockHeader.Format.Short)} does not match its header, downloading it instead: {errorMessage}");
                return null;
            }

            return new Block(header, localBlock.Body);
        }

        protected virtual BlockTreeSuggestOptions GetSuggestOption(bool shouldProcess, Block currentBlock) =>
            shouldProcess
                ? BlockTreeSuggestOptions.ShouldProcess | BlockTreeSuggestOptions.NonBlockingProcessing
                : BlockTreeSuggestOptions.None;

        private bool SuggestBlock(
            PeerInfo? bestPeer,
            Block currentBlock,
            bool isFirstInBatch,
            bool shouldProcess,
            bool downloadReceipts,
            TxReceipt[]? receipts)
        {
            BlockTreeSuggestOptions suggestOptions = GetSuggestOption(shouldProcess, currentBlock);
            if (_logger.IsDebug) _logger.Debug($"Suggesting block {currentBlock.Header.ToString(BlockHeader.Format.Short)} with option {suggestOptions}");
            // Processing can start before SuggestBlock returns, and BAL reconstruction reads these receipts.
            if (shouldProcess && downloadReceipts && receipts is not null)
                _receiptStorage.Insert(currentBlock, receipts, ensureCanonical: false);

            AddBlockResult addResult = _blockTree.SuggestBlock(currentBlock, suggestOptions);
            bool handled = HandleAddResult(bestPeer, currentBlock.Header, isFirstInBatch, addResult);
            MarkAccepted(currentBlock.Number);

            if (!shouldProcess && downloadReceipts && addResult is AddBlockResult.Added or AddBlockResult.AlreadyKnown)
            {
                if (receipts is not null)
                {
                    _receiptStorage.Insert(currentBlock, receipts);
                }
                else if (currentBlock.Header.HasTransactions)
                {
                    if (_logger.IsError) _logger.Error($"{currentBlock} is missing receipts");
                }
            }

            if (!shouldProcess)
            {
                if (!_blockTree.TryUpdateMainChain(currentBlock.Header, wereProcessed: false, preloadedBlocks: [currentBlock]))
                {
                    if (_logger.IsDebug) _logger.Debug($"Canonical update deferred for {currentBlock.Header.ToString(BlockHeader.Format.Short)}: a predecessor is missing or chain maintenance overlapped.");
                }
            }

            _forwardHeaderProvider.OnSuggestBlock(suggestOptions, currentBlock, addResult);

            return handled;
        }

        /// <summary>Finds which blocks have to be inserted because they cannot or need not be processed.</summary>
        /// <returns>
        /// The last block to insert with its receipts, and how far behind the head the download stops. Later blocks are processed.
        /// </returns>
        private (ulong LastInsertedBlock, ulong HeadLag) GetStateAvailability()
        {
            ulong bestFullState = _fullStateFinder.FindBestFullState();

            // Any state below the pivot, e.g. the genesis state, does not connect to the downloaded blocks. Once state has
            // reached the pivot, the pivot follows the persisted state and can briefly be ahead of the state found here.
            _stateReachedPivot |= !_syncConfig.FastSync || bestFullState >= _blockTree.SyncPivot.BlockNumber;
            if (!_stateReachedPivot)
                return (ulong.MaxValue, _syncConfig.StateMinDistanceFromHead);

            // Persisted state can sit ahead of the head after state sync or a crash. Blocks at
            // or below it already have their post-state; processing them finds no parent state, throws, and
            // deletes the branch.
            ulong headNumber = _blockTree.Head?.Number ?? 0;
            return (bestFullState > headNumber ? bestFullState : 0, 0);
        }

        private bool HandleAddResult(PeerInfo? peerInfo, BlockHeader block, bool isFirstInBatch, AddBlockResult addResult)
        {
            void UpdatePeerInfo(PeerInfo? peer, BlockHeader header)
            {
                if (peer?.SyncPeer is not { } syncPeer || header.Hash is null || _blockTree.GetTotalDifficulty(header) is not { } totalDifficulty) return;
                Hash256? expectedHash = syncPeer.HeadHash;
                ulong expectedNumber = syncPeer.HeadNumber;
                if (_betterPeerStrategy.Compare((totalDifficulty, header.Number), syncPeer) > 0
                    && syncPeer.TrySetHead(expectedHash, expectedNumber, header.Hash, header.Number))
                {
                    syncPeer.TotalDifficulty = totalDifficulty;
                }
            }
            string DescribePeer() => SensitiveLogMasking.Enabled ? "[redacted]" : peerInfo?.ToString() ?? string.Empty;
            switch (addResult)
            {
                // this generally should not happen as there is a consistency check before
                case AddBlockResult.UnknownParent:
                    {
                        if (_logger.IsTrace) _logger.Trace($"Block/header {block.Number} ignored (unknown parent)");
                        string blockId = $"#{block.Number} ({block.Hash}, parent {block.ParentHash})";
                        string message = isFirstInBatch
                            ? $"Peer {DescribePeer()} sent orphaned blocks/headers inside the batch: {blockId}"
                            : $"Peer {DescribePeer()} sent an inconsistent batch of blocks/headers: {blockId}";
                        _logger.Error(message);
                        throw new EthSyncException(message);
                    }
                case AddBlockResult.CannotAccept:
                    {
                        throw new BlockTreeNotReadyException($"Block tree cannot accept block/header from peer {DescribePeer()}: #{block.Number} ({block.Hash}, parent {block.ParentHash})");
                    }
                case AddBlockResult.InvalidBlock:
                    {
                        // A block that failed processing before passes validation here, and the tree refuses it.
                        MarkRejected(block);
                        // Validator-level reason (e.g. InvalidReceiptsRoot, BAL hash mismatch) is logged
                        // separately via InvalidBlockException by the validator/processor; see preceding
                        // 'Rejected invalid block' log lines and the RLP dump at /tmp/block_<hash>.rlp.
                        string message = $"Peer {DescribePeer()} sent an invalid block/header: " +
                                         $"#{block.Number} ({block.Hash}, parent {block.ParentHash})";
                        throw new EthSyncException(message);
                    }
                case AddBlockResult.Added:
                    UpdatePeerInfo(peerInfo, block);
                    if (_logger.IsTrace) _logger.Trace($"Block/header {block.Number} suggested for processing");
                    return true;
                case AddBlockResult.AlreadyKnown:
                    UpdatePeerInfo(peerInfo, block);
                    if (_logger.IsTrace) _logger.Trace($"Block/header {block.Number} skipped - already known");
                    return false;
                default:
                    throw new NotSupportedException($"Unknown {nameof(AddBlockResult)} {addResult}");
            }
        }

        public event EventHandler<SyncEventArgs>? SyncEvent;

        private void InvokeEvent(SyncEventArgs args) => SyncEvent?.Invoke(this, args);

        private void HandleSyncRequestResult(Task? task, PeerInfo? peerInfo)
        {
            switch (task)
            {
                case { IsFaulted: true } t:
                    string reason;
                    if (t.HasTimeoutException())
                    {
                        if (_logger.IsDebug) _logger.Debug($"Block download from {peerInfo:hide} timed out. {t.Exception?.Message:hide}");
                        reason = "timeout";
                    }
                    else if (t.HasCanceledException())
                    {
                        if (_logger.IsDebug) _logger.Debug($"Block download from {peerInfo:hide} was canceled.");
                        reason = "cancel";
                    }
                    else
                    {
                        _logger.DebugError($"Block download from {peerInfo:hide} failed. {t.Exception:hide}");
                        // ReSharper disable once RedundantAssignment
                        reason = $"sync fault";
#if DEBUG
                        reason = $"sync fault| {t.Exception}";
#endif
                    }

                    if (peerInfo is not null && !t.HasTimeoutException() && !t.HasCanceledException()) // fix this for node data sync
                    {
                        peerInfo.SyncPeer.Disconnect(DisconnectReason.ForwardSyncFailed, reason);
                        // redirect sync event from block downloader here (move this one inside)
                        InvokeEvent(new SyncEventArgs(peerInfo.SyncPeer, Synchronization.SyncEvent.Failed));
                    }

                    break;
                case { IsCanceled: true }:
                    if (_logger.IsTrace) _logger.Trace($"Blocks download from {peerInfo:hide} canceled. Removing node from sync peers.");

                    break;
                case { IsCompletedSuccessfully: true } t:
                    if (_logger.IsDebug) _logger.Debug($"Blocks download from {peerInfo:hide} completed.");
                    if (peerInfo is not null) // fix this for node data sync
                    {
                        InvokeEvent(new SyncEventArgs(peerInfo.SyncPeer, Synchronization.SyncEvent.Completed));
                    }

                    break;
            }
        }

        private record BlockEntry(
            BlockHeader ParentHeader, // Needed to keep the `MaybeParent` of the `Header` alive.
            BlockHeader Header,
            Block? Block,
            TxReceipt[]? Receipts,
            PeerInfo? PeerInfo,
            byte[]? EncodedAccessList
        )
        {
            private const int MissingDataRetries = 3;
            private int _missingAccessLists;
            private int _missingReceipts;
            public void RecordMissingAccessList()
            {
                if (!CanExecuteMissingData) IsRequiredDataUnserved = true;
                else if (++_missingAccessLists >= MissingDataRetries) SkipAccessListDownload = true;
            }
            public void RecordMissingReceipt()
            {
                if (!CanExecuteMissingData) IsRequiredDataUnserved = true;
                else if (++_missingReceipts >= MissingDataRetries) SkipReceiptDownload = true;
            }
            public void ResetMissingAccessList() { _missingAccessLists = 0; SkipAccessListDownload = false; }
            public void ResetMissingReceipt() { _missingReceipts = 0; SkipReceiptDownload = false; }
            public bool CanExecuteMissingData { get; set; }
            public bool SkipAccessListDownload { get; set; }
            /// <summary>Whether a peer did not serve an access list or receipts that the block cannot go ahead without.</summary>
            public bool IsRequiredDataUnserved { get; private set; }
            /// <summary>Whether the body is found valid while the block waits for its data, so that it is not validated on each pass.</summary>
            public bool IsBodyValid { get; set; }
            public bool NoAccessListPeer { get; set; }
            public bool AccessListStored { get; set; }
            public bool SkipReceiptDownload { get; set; }
            public bool HasAccessList => AccessListStored || (CanExecuteMissingData && (SkipAccessListDownload || NoAccessListPeer)) || Header.BlockAccessListHash is null || EncodedAccessList is not null || Block?.BlockAccessList is not null;
            public bool HasReceipt => (CanExecuteMissingData && (SkipReceiptDownload || SkipAccessListDownload || (NoAccessListPeer && !AccessListStored && EncodedAccessList is null))) || !Header.HasTransactions || Receipts?.Length > 0;
            private DateTimeOffset _blockRequestDeadline = DateTimeOffset.MinValue;
            public bool NeedBodyDownload => Block is null && _blockRequestDeadline < DateTimeOffset.Now;
            public void MarkBlockRequestSent() => _blockRequestDeadline = DateTimeOffset.UtcNow + RequestHardTimeout;
            public void RetryBlockRequest() => _blockRequestDeadline = DateTimeOffset.MinValue;

            /// <summary>Whether the body is invalid in its block, so that it is not downloaded again.</summary>
            public bool HasInvalidBody { get; private set; }
            public void RejectBody()
            {
                HasInvalidBody = true;
                Block = null;
            }

            private DateTimeOffset _accessListRequestDeadline = DateTimeOffset.MinValue;
            public bool NeedAccessListDownload =>
                !HasAccessList &&
                _accessListRequestDeadline < DateTimeOffset.Now;

            public void MarkAccessListRequestSent() => _accessListRequestDeadline = DateTimeOffset.UtcNow + RequestHardTimeout;

            public void RetryAccessListRequest() => _accessListRequestDeadline = DateTimeOffset.MinValue;

            private DateTimeOffset _receiptRequestDeadline = DateTimeOffset.MinValue;
            public bool NeedReceiptDownload =>
                Block is not null &&
                !HasReceipt &&
                _receiptRequestDeadline < DateTimeOffset.Now;

            public void MarkReceiptRequestSent() => _receiptRequestDeadline = DateTimeOffset.UtcNow + RequestHardTimeout;
            public void RetryReceiptRequest() => _receiptRequestDeadline = DateTimeOffset.MinValue;

            public PeerInfo? PeerInfo { get; set; } = PeerInfo;
            public Block? Block { get; set; } = Block;
            public TxReceipt[]? Receipts { get; set; } = Receipts;
            public byte[]? EncodedAccessList { get; set; } = EncodedAccessList;
        }
    }
}
