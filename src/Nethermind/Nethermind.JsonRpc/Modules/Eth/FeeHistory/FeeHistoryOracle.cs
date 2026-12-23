// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.JsonRpc.Exceptions;
using NonBlocking;

namespace Nethermind.JsonRpc.Modules.Eth.FeeHistory
{
    public class FeeHistoryOracle : IFeeHistoryOracle, IDisposable
    {
        private static readonly ResultWrapper<FeeHistoryResults> _validationPassed = ResultWrapper<FeeHistoryResults>.Success(null!);
        private const int MaxBlockCount = 1024;
        private const int RewardPercentilesLengthLimit = 100;
        private readonly ulong _oldestBlockDistanceFromHeadAllowedInCache;
        private ulong _lastCleanupHeadBlockNumber = 0;
        // 1 while a cleanup is queued or running; only the thread that sets it writes _lastCleanupHeadBlockNumber.
        private int _cleanupRunning;
        private readonly ConcurrentDictionary<Hash256AsKey, BlockFeeHistorySearchInfo> _feeHistoryCache = new();
        private readonly IBlockTree _blockTree;
        private readonly IReceiptStorage _receiptStorage;
        private readonly ISpecProvider _specProvider;
        private readonly ulong _maxBlockCount;
        private readonly int _maxUncachedRequests;
        private int _uncachedRequests;

        public FeeHistoryOracle(IBlockTree blockTree, IReceiptStorage receiptStorage, ISpecProvider specProvider, IJsonRpcConfig jsonRpcConfig, ulong? maxDistanceFromHead = null)
        {
            _blockTree = blockTree;
            _receiptStorage = receiptStorage;
            _specProvider = specProvider;
            _oldestBlockDistanceFromHeadAllowedInCache = maxDistanceFromHead ?? MaxBlockCount + 4;
            _maxBlockCount = jsonRpcConfig.FeeHistoryMaxBlockCount > 0 ? (ulong)Math.Min(jsonRpcConfig.FeeHistoryMaxBlockCount, MaxBlockCount) : MaxBlockCount;
            _maxUncachedRequests = jsonRpcConfig.FeeHistoryMaxConcurrentRequests ?? Math.Max(1, Environment.ProcessorCount / 4);
            blockTree.BlockAddedToMain += OnBlockAddedToMain;
        }

        private void OnBlockAddedToMain(object? sender, BlockReplacementEventArgs e) => Task.Run(() =>
        {
            if (e.PreviousBlock is not null)
            {
                _feeHistoryCache.TryRemove(e.PreviousBlock.Hash!, out _);
            }

            if (ShouldCache(e.Block.Number))
            {
                SaveHistorySearchInfo(e.Block);
                TryRunCleanup();
            }
        });

        private readonly record struct RewardInfo(ulong GasUsed, UInt256 PremiumPerGas);

        private readonly struct RewardInfoByPremiumAscendingComparer : IComparer<RewardInfo>
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int Compare(RewardInfo i1, RewardInfo i2) => i1.PremiumPerGas.CompareTo(i2.PremiumPerGas);
        }

        private readonly record struct BlockFeeHistorySearchInfo(
            ulong BlockNumber,
            UInt256 BlockBaseFeePerGas,
            UInt256 BaseFeePerGasEst,
            UInt256 BaseFeePerBlobGas,
            UInt256 BaseFeePerBlobGasEst,
            double GasUsedRatio,
            double BlobGasUsedRatio,
            Hash256? ParentHash,
            Hash256 BlockHash,
            bool HasTransactions,
            // Filled by the first request for reward percentiles: loading receipts is wasted on head
            // processing and on requests without percentiles.
            StrongBox<BlockRewards?> Rewards);

        /// <param name="GasUsedTotal">Total of the per-tx reward weights. Not the header GasUsed: that is pre-refund under
        /// EIP-7778, and it never matched the GasLimit weights used when receipts are unavailable.</param>
        /// <param name="SortedByPremium">The per-tx reward weights, ascending by premium.</param>
        private sealed record BlockRewards(ulong GasUsedTotal, List<RewardInfo> SortedByPremium);

        private const BlockTreeLookupOptions AncestorLookupOptions = BlockTreeLookupOptions.ExcludeTxHashes |
                                                                     BlockTreeLookupOptions.TotalDifficultyNotNeeded |
                                                                     BlockTreeLookupOptions.DoNotCreateLevelIfMissing;

        private BlockFeeHistorySearchInfo? GetHistorySearchInfo(BlockParameter blockParameter, bool hashUnchecked, bool withRewards, ref UncachedRequestSlot uncachedRequestSlot, out bool headerFound)
        {
            BlockHeader? header = hashUnchecked ? null : _blockTree.FindHeader(blockParameter);
            Hash256? hash = hashUnchecked ? blockParameter.BlockHash : header?.Hash;
            headerFound = hash is not null;
            if (hash is not null && _feeHistoryCache.TryGetValue(hash, out BlockFeeHistorySearchInfo i))
            {
                return i;
            }

            // The head is held in memory, so a new head the cache has not taken in yet needs no read;
            // its rewards are filled like those of any cached block.
            if (_blockTree.Head is { } head && head.Hash == hash)
            {
                return SaveHistorySearchInfo(head);
            }

            // An unknown hash, or one that is not canonical when that is required, is reported without taking a slot, as an
            // unknown block number is.
            if (hashUnchecked && hash is not null)
            {
                header = _blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
            }
            if (blockParameter.Type is BlockParameterType.BlockHash && (hash is null || header is null))
            {
                headerFound = false;
                return null;
            }

            if (hash is not null)
            {
                uncachedRequestSlot.EnsureAcquired();
            }
            else if (!uncachedRequestSlot.TryAcquire())
            {
                // A newest block whose header is not found is looked up only with a free slot; at the limit it is reported
                // as not found.
                return null;
            }

            if (!withRewards && blockParameter.Type != BlockParameterType.Pending && header?.Hash is { } headerHash && _blockTree.HasBlock(header.Number, headerHash))
            {
                return SaveHistorySearchInfo(header, header.HasTransactions, cache: CanCache(header, hashUnchecked));
            }

            Block? block = _blockTree.FindBlock(blockParameter);
            return block is null
                ? null
                : _feeHistoryCache.TryGetValue(block.Hash!, out BlockFeeHistorySearchInfo info)
                    ? info
                    : SaveHistorySearchInfo(block, withRewards, CanCache(block.Header, hashUnchecked));
        }

        private BlockFeeHistorySearchInfo? GetAncestor(Hash256 blockHash, ulong blockNumber, int remaining, bool hashUnchecked, bool withRewards,
            ref UncachedRequestSlot uncachedRequestSlot, ref BlockHeader?[]? headers)
        {
            if (_feeHistoryCache.TryGetValue(blockHash, out BlockFeeHistorySearchInfo info)) return info;

            uncachedRequestSlot.EnsureAcquired();
            if (!withRewards)
            {
                // A miss inside the fee-cache window can be followed by a long run of hits.
                if (headers is null && !hashUnchecked && remaining > 1 && !ShouldCache(blockNumber))
                {
                    headers = new BlockHeader?[remaining];
                    using ArrayPoolSpan<bool> found = new(remaining);
                    _blockTree.FindCanonicalHeadersIfBloomMatches(blockNumber - (ulong)(remaining - 1), static _ => true, headers, found.AsMemory());
                }

                BlockHeader? header = headers is { Length: > 0 } ? headers[remaining - 1] : null;
                if (headers is { Length: > 0 } && header?.Hash != blockHash)
                {
                    // A reorg can change the canonical range after the newest block was resolved.
                    headers = [];
                    header = null;
                }

                header ??= _blockTree.FindHeader(blockHash, AncestorLookupOptions, blockNumber);
                if (header is not null && _blockTree.HasBlock(blockNumber, blockHash))
                {
                    return SaveHistorySearchInfo(header, header.HasTransactions, cache: CanCache(header, hashUnchecked));
                }
            }

            Block? block = _blockTree.FindBlock(blockHash, AncestorLookupOptions, blockNumber);
            return block is null ? null : SaveHistorySearchInfo(block, withRewards, CanCache(block.Header, hashUnchecked));
        }

        /// <remarks>
        /// A block reached through an unchecked hash, directly or as an ancestor, can be stored but not processed yet, so its
        /// rewards would fall back to the tx gas limits and stay cached once it is canonical; it is cached only while canonical.
        /// </remarks>
        private bool CanCache(BlockHeader header, bool hashUnchecked) => !hashUnchecked || _blockTree.IsMainChain(header);

        private BlockFeeHistorySearchInfo SaveHistorySearchInfo(Block block, bool withRewards = false, bool cache = true) =>
            SaveHistorySearchInfo(block.Header, block.Transactions.Length != 0, withRewards ? block : null, cache);

        private BlockFeeHistorySearchInfo SaveHistorySearchInfo(BlockHeader header, bool hasTransactions, Block? rewardsBlock = null, bool cache = true)
        {
            IReleaseSpec spec = _specProvider.GetSpec(header);
            BlobGasCalculator.TryCalculateFeePerBlobGas(header, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas);
            ulong maxBlobGasPerBlock = spec.GasCosts.MaxBlobGasPerBlock;
            double blobGasUsedRatio = maxBlobGasPerBlock == 0 ? 0 : (header.BlobGasUsed ?? 0) / (double)maxBlobGasPerBlock;

            // Uses parent-block spec for BlobBaseFeeUpdateFraction, matching Geth's feehistory.go.
            // At hard-fork boundaries this is one block off, but it is intentional for compatibility.
            UInt256 nextFeePerBlobGas =
                header.ExcessBlobGas.HasValue &&
                BlobGasCalculator.TryCalculateFeePerBlobGas(BlobGasCalculator.CalculateExcessBlobGas(header, spec) ?? 0, spec.BlobBaseFeeUpdateFraction, out UInt256 fee)
                ? fee
                : UInt256.Zero;

            BlockFeeHistorySearchInfo historyInfo = new(
                header.Number,
                header.BaseFeePerGas,
                BaseFeeCalculator.Calculate(header, _specProvider.GetSpecFor1559(header.Number + 1)),
                feePerBlobGas == UInt256.MaxValue ? UInt256.Zero : feePerBlobGas,
                nextFeePerBlobGas,
                header.GasUsed / (double)header.GasLimit,
                blobGasUsedRatio,
                header.ParentHash,
                header.Hash!,
                hasTransactions,
                new StrongBox<BlockRewards?>(rewardsBlock is null ? null : GetRewardsInBlock(rewardsBlock, spec)));

            // Keeps an entry already cached for the hash, so its filled rewards are not dropped.
            return cache && ShouldCache(header.Number) ? _feeHistoryCache.GetOrAdd(header.Hash!, historyInfo) : historyInfo;
        }

        private bool ShouldCache(ulong number) =>
            _blockTree.Head is not { } head || number >= head.Number.SaturatingSub(_oldestBlockDistanceFromHeadAllowedInCache);

        public ResultWrapper<FeeHistoryResults> GetFeeHistory(
            ulong blockCount,
            BlockParameter newestBlock,
            double[] rewardPercentiles)
        {
            ArgumentNullException.ThrowIfNull(rewardPercentiles);
            if (blockCount > _maxBlockCount)
                blockCount = _maxBlockCount;

            ResultWrapper<FeeHistoryResults> initialCheckResult = Validate(blockCount, rewardPercentiles);
            if (initialCheckResult.Result.ResultType == ResultType.Failure)
            {
                return initialCheckResult;
            }

            UncachedRequestSlot uncachedRequestSlot = new(this);
            try
            {
                return GetFeeHistory(blockCount, newestBlock, rewardPercentiles, ref uncachedRequestSlot);
            }
            finally
            {
                uncachedRequestSlot.Dispose();
            }
        }

        private ResultWrapper<FeeHistoryResults> GetFeeHistory(
            ulong blockCount,
            BlockParameter newestBlock,
            double[] rewardPercentiles,
            ref UncachedRequestSlot uncachedRequestSlot)
        {
            bool withRewards = rewardPercentiles.Length > 0;
            bool hashUnchecked = newestBlock is { Type: BlockParameterType.BlockHash, RequireCanonical: false };
            BlockFeeHistorySearchInfo? historyInfo = GetHistorySearchInfo(newestBlock, hashUnchecked, withRewards, ref uncachedRequestSlot, out bool headerFound);

            if (historyInfo is null)
            {
                if (headerFound && _blockTree.FindHeader(newestBlock) is not null)
                {
                    return ResultWrapper<FeeHistoryResults>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable);
                }

                // EIP-1898: a known block that is not canonical is reported apart from an unknown one.
                return newestBlock is { Type: BlockParameterType.BlockHash, RequireCanonical: true, BlockHash: { } hash }
                       && _blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded) is not null
                    ? ResultWrapper<FeeHistoryResults>.Fail($"{hash} block is not canonical", ErrorCodes.InvalidInput)
                    : ResultWrapper<FeeHistoryResults>.Fail("request beyond head block", ErrorCodes.ResourceNotFound);
            }

            BlockFeeHistorySearchInfo info = historyInfo.Value;

            // Assumes if blockCount is ever greater than the BlockNumber then BlockNumber must fall within integer size limits
            int effectiveBlockCount = info.BlockNumber < blockCount - 1 ? (int)info.BlockNumber + 1 : (int)blockCount;
            int tempBlockCount = effectiveBlockCount + 1;
            ArrayPoolList<UInt256> baseFeePerGas = new(tempBlockCount, tempBlockCount);
            ArrayPoolList<UInt256> baseFeePerBlobGas = new(tempBlockCount, tempBlockCount);
            ArrayPoolList<double> gasUsedRatio = new(effectiveBlockCount, effectiveBlockCount);
            ArrayPoolList<double> blobGasUsedRatio = new(effectiveBlockCount, effectiveBlockCount);
            ArrayPoolList<ArrayPoolList<UInt256>>? rewards = withRewards
                ? new ArrayPoolList<ArrayPoolList<UInt256>>(effectiveBlockCount, effectiveBlockCount)
                : null;

            BlockHeader?[]? headers = null;
            ulong oldestBlockNumber = info.BlockNumber;
            baseFeePerGas[effectiveBlockCount] = info.BaseFeePerGasEst;
            baseFeePerBlobGas[effectiveBlockCount] = info.BaseFeePerBlobGasEst;

            try
            {
                while (historyInfo is not null && effectiveBlockCount-- > 0)
                {
                    info = historyInfo.Value;
                    if (rewards is not null)
                    {
                        // A cached block whose body is gone by the time its rewards are needed ends the walk like an unavailable ancestor.
                        if (CalculateRewardsPercentiles(info, rewardPercentiles) is not { } rewardsInBlock)
                        {
                            effectiveBlockCount++;
                            historyInfo = null;
                            break;
                        }

                        rewards[effectiveBlockCount] = rewardsInBlock;
                    }
                    oldestBlockNumber = info.BlockNumber;
                    baseFeePerGas[effectiveBlockCount] = info.BlockBaseFeePerGas;
                    baseFeePerBlobGas[effectiveBlockCount] = info.BaseFeePerBlobGas;
                    gasUsedRatio[effectiveBlockCount] = info.GasUsedRatio;
                    blobGasUsedRatio[effectiveBlockCount] = info.BlobGasUsedRatio;
                    // The oldest requested block needs no parent.
                    historyInfo = effectiveBlockCount == 0 || info.ParentHash is null ? null : GetAncestor(info.ParentHash, info.BlockNumber - 1, effectiveBlockCount, hashUnchecked, withRewards, ref uncachedRequestSlot, ref headers);
                }
            }
            catch
            {
                // The walk throws when a block outside the cache is reached while all slots are taken, or when a read fails.
                baseFeePerGas.Dispose();
                baseFeePerBlobGas.Dispose();
                gasUsedRatio.Dispose();
                blobGasUsedRatio.Dispose();
                rewards?.DisposeRecursive();
                throw;
            }

            // An unavailable ancestor ends the walk early; the leading slots were never filled,
            // so drop them to keep index 0 aligned with oldestBlock.
            if (historyInfo is null && effectiveBlockCount > 0)
            {
                DropLeading(baseFeePerGas, effectiveBlockCount);
                DropLeading(baseFeePerBlobGas, effectiveBlockCount);
                DropLeading(gasUsedRatio, effectiveBlockCount);
                DropLeading(blobGasUsedRatio, effectiveBlockCount);
                if (rewards is not null) DropLeading(rewards, effectiveBlockCount);
            }

            TryRunCleanup();

            return ResultWrapper<FeeHistoryResults>.Success(new(oldestBlockNumber, baseFeePerGas, gasUsedRatio, baseFeePerBlobGas, blobGasUsedRatio, rewards));
        }

        /// <summary>
        /// One of the limited slots for a request that needs a block missing from the fee cache.
        /// </summary>
        /// <remarks>
        /// Building uncached fee data reads headers and checks for bodies, or reads bodies and receipts for rewards,
        /// which costs far more than serving cached data, so the number of such requests running at once is capped.
        /// The slot is taken right before the first such read and held until the request ends, so requests served
        /// entirely from the cache take no slot. That includes the reward data of a cached block: one successful fill is
        /// shared by the requests that ask for it.
        /// </remarks>
        private struct UncachedRequestSlot(FeeHistoryOracle oracle) : IDisposable
        {
            private bool _acquired;

            /// <exception cref="LimitExceededException">All slots are taken.</exception>
            public void EnsureAcquired()
            {
                if (!TryAcquire())
                {
                    throw new LimitExceededException($"Too many concurrent eth_feeHistory requests for blocks outside the cache. Limit: {oracle._maxUncachedRequests}.");
                }
            }

            /// <returns><c>false</c> when all slots are taken.</returns>
            public bool TryAcquire()
            {
                if (_acquired || oracle._maxUncachedRequests <= 0) return true;

                if (Interlocked.Increment(ref oracle._uncachedRequests) > oracle._maxUncachedRequests)
                {
                    Interlocked.Decrement(ref oracle._uncachedRequests);
                    return false;
                }

                _acquired = true;
                return true;
            }

            public void Dispose()
            {
                if (!_acquired) return;
                _acquired = false;
                Interlocked.Decrement(ref oracle._uncachedRequests);
            }
        }

        private static void DropLeading<T>(ArrayPoolList<T> list, int count)
        {
            Span<T> items = list.AsSpan();
            items[count..].CopyTo(items);
            list.Truncate(items.Length - count);
        }

        private void TryRunCleanup()
        {
            ulong headNumber = _blockTree.Head?.Number ?? 0;
            if (_lastCleanupHeadBlockNumber != headNumber
                && _feeHistoryCache.Count > 2 * MaxBlockCount // let's let the cache grow a bit and do less cleanup
                && Interlocked.CompareExchange(ref _cleanupRunning, 1, 0) == 0)
            {
                // The flag is claimed above and released only by the cleanup (or below if it cannot be queued), so a cleanup
                // that ends before this method returns leaves nothing behind.
                Volatile.Write(ref _lastCleanupHeadBlockNumber, headNumber);
                try
                {
                    Task.Run(CleanupCache);
                }
                catch
                {
                    Volatile.Write(ref _cleanupRunning, 0);
                    throw;
                }
            }
        }

        private void CleanupCache()
        {
            try
            {
                // The bound ShouldCache uses, so nothing wraps while the head is below the distance.
                ulong oldestBlockNumber = _lastCleanupHeadBlockNumber.SaturatingSub(_oldestBlockDistanceFromHeadAllowedInCache);
                foreach (KeyValuePair<Hash256AsKey, BlockFeeHistorySearchInfo> historyInfo in _feeHistoryCache)
                {
                    if (historyInfo.Value.BlockNumber < oldestBlockNumber)
                    {
                        _feeHistoryCache.TryRemove(historyInfo);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _cleanupRunning, 0);
            }
        }

        private ArrayPoolList<UInt256>? CalculateRewardsPercentiles(
            BlockFeeHistorySearchInfo blockInfo,
            double[] rewardPercentiles) => !blockInfo.HasTransactions
                ? new ArrayPoolList<UInt256>(rewardPercentiles.Length, rewardPercentiles.Length)
                : GetRewards(blockInfo) is { } rewards
                    ? CalculatePercentileValues(rewardPercentiles, rewards)
                    : null;

        private BlockRewards? GetRewards(BlockFeeHistorySearchInfo blockInfo)
        {
            StrongBox<BlockRewards?> rewards = blockInfo.Rewards;
            if (Volatile.Read(ref rewards.Value) is { } filled)
            {
                return filled;
            }

            // Concurrent requests for the same cached block wait for one read of its body and receipts.
            lock (rewards)
            {
                if (rewards.Value is null && _blockTree.FindBlock(blockInfo.BlockHash, AncestorLookupOptions, blockInfo.BlockNumber) is { } block)
                {
                    Volatile.Write(ref rewards.Value, GetRewardsInBlock(block, _specProvider.GetSpec(block.Header)));
                }

                return rewards.Value;
            }
        }

        private BlockRewards GetRewardsInBlock(Block block, IReleaseSpec spec)
        {
            Transaction[] txs = block.Transactions;
            using ArrayPoolListRef<ulong> gasUsed = new(txs.Length, txs.Length);
            Span<ulong> gasUsedSpan = gasUsed.AsSpan();
            if (txs.Length > 0 && !TryGetReceiptsGasUsed(block, spec.IsEip8116Enabled, gasUsedSpan))
            {
                // If no receipts available, approximate on GasLimit
                // We could just go with null here too and just don't return percentiles
                for (int i = 0; i < txs.Length; i++)
                {
                    gasUsedSpan[i] = txs[i].GasLimit;
                }
            }

            List<RewardInfo> rewardInfos = [with(txs.Length)];
            ulong gasUsedTotal = 0;
            for (int i = 0; i < txs.Length; i++)
            {
                txs[i].TryCalculatePremiumPerGas(block.BaseFeePerGas, out UInt256 premiumPerGas);
                rewardInfos.Add(new RewardInfo(gasUsedSpan[i], premiumPerGas));
                gasUsedTotal += gasUsedSpan[i];
            }

            CollectionsMarshal.AsSpan(rewardInfos).Sort(default(RewardInfoByPremiumAscendingComparer));

            return new BlockRewards(gasUsedTotal, rewardInfos);
        }

        /// <summary>Reads each receipt's gas used, through the receipts iterator when the storage offers one, so its logs and bloom are not decoded.</summary>
        /// <returns>Whether there is exactly one receipt per transaction.</returns>
        private bool TryGetReceiptsGasUsed(Block block, bool isEip8116Enabled, Span<ulong> gasUsed)
        {
            if (_receiptStorage.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator))
            {
                int count = 0;
                using ReceiptsIterator receipts = iterator;
                while (receipts.TryGetNext(out TxReceiptStructRef receipt))
                {
                    if (count == gasUsed.Length) return false;
                    gasUsed[count++] = receipt.GasUsedTotal;
                }

                if (count != gasUsed.Length) return false;
            }
            else
            {
                TxReceipt[] receipts = _receiptStorage.Get(block, false);
                if (receipts.Length != gasUsed.Length) return false;
                for (int i = 0; i < receipts.Length; i++)
                {
                    gasUsed[i] = receipts[i].GasUsedTotal;
                }
            }

            // EIP-8116 receipts carry each transaction's own gas used; earlier receipts carry the block's running total.
            if (!isEip8116Enabled)
            {
                for (int i = gasUsed.Length - 1; i > 0; i--)
                {
                    gasUsed[i] -= gasUsed[i - 1];
                }
            }

            return true;
        }

        private static ArrayPoolList<UInt256> CalculatePercentileValues(
            double[] rewardPercentiles,
            BlockRewards blockRewards)
        {
            List<RewardInfo> rewardsInBlock = blockRewards.SortedByPremium;
            ulong sumGasUsed = rewardsInBlock[0].GasUsed;
            int txIndex = 0;
            ArrayPoolList<UInt256> percentileValues = [with(rewardPercentiles.Length)];

            foreach (double percentile in rewardPercentiles)
            {
                ulong thresholdGasUsed = (ulong)(blockRewards.GasUsedTotal * percentile / 100);
                while (txIndex + 1 < rewardsInBlock.Count && sumGasUsed < thresholdGasUsed)
                {
                    txIndex++;
                    sumGasUsed += rewardsInBlock[txIndex].GasUsed;
                }

                percentileValues.Add(rewardsInBlock[txIndex].PremiumPerGas);
            }

            return percentileValues;
        }

        private static ResultWrapper<FeeHistoryResults> Validate(ulong blockCount, double[] rewardPercentiles)
        {
            if (blockCount < 1)
            {
                return ResultWrapper<FeeHistoryResults>.Fail($"blockCount: Value {blockCount} is less than 1", ErrorCodes.InvalidParams);
            }

            if (rewardPercentiles.Length > RewardPercentilesLengthLimit)
            {
                return ResultWrapper<FeeHistoryResults>.Fail(
                    $"rewardPercentiles: {rewardPercentiles.Length} is over the query limit {RewardPercentilesLengthLimit}.",
                    ErrorCodes.InvalidParams);
            }

            double previousPercentile = -1;
            for (int i = 0; i < rewardPercentiles.Length; i++)
            {
                double currentPercentile = rewardPercentiles[i];
                if (currentPercentile is > 100 or < 0)
                {
                    return ResultWrapper<FeeHistoryResults>.Fail(
                        "rewardPercentiles: Some values are below 0 or greater than 100.",
                        ErrorCodes.InvalidParams);
                }

                if (currentPercentile <= previousPercentile)
                {
                    return ResultWrapper<FeeHistoryResults>.Fail(
                        $"rewardPercentiles: Value at index {i}: {currentPercentile} is less than or equal to the value at previous index {i - 1}: {rewardPercentiles[i - 1]}.",
                        ErrorCodes.InvalidParams);
                }

                previousPercentile = currentPercentile;
            }

            return _validationPassed;
        }

        public void Dispose() => _blockTree.BlockAddedToMain -= OnBlockAddedToMain;
    }
}
