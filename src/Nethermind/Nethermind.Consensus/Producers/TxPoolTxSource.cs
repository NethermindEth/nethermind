// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Autofac.Features.AttributeFilters;
using Nethermind.Config;
using Nethermind.Consensus.Comparers;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.TxPool;
using Nethermind.TxPool.Comparison;
using static Nethermind.TxPool.Comparison.TxComparisonResult;

[assembly: InternalsVisibleTo("Nethermind.AuRa.Test")]

namespace Nethermind.Consensus.Producers
{
    public class TxPoolTxSource(
        ITxPool? transactionPool,
        ISpecProvider? specProvider,
        ITransactionComparerProvider? transactionComparerProvider,
        ILogManager? logManager,
        ITxFilterPipeline? txFilterPipeline,
        IBlocksConfig blocksConfig,
        [KeyFilter(ITxValidator.SpecChangeTxValidatorKey)] ITxValidator? specChangeTxValidator)
        : ITxSource
    {
        private const ulong BlobConsiderationMultiplier = 5;
        private const ulong RejectedBlobReadMultiplier = 10;

        private readonly ITxPool _transactionPool = transactionPool ?? throw new ArgumentNullException(nameof(transactionPool));
        private readonly ITransactionComparerProvider _transactionComparerProvider = transactionComparerProvider ?? throw new ArgumentNullException(nameof(transactionComparerProvider));
        private readonly ITxFilterPipeline _txFilterPipeline = txFilterPipeline ?? throw new ArgumentNullException(nameof(txFilterPipeline));
        private readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
        private readonly ITxValidator _specChangeTxValidator = specChangeTxValidator ?? throw new ArgumentNullException(nameof(specChangeTxValidator));
        protected readonly ILogger _logger = logManager?.GetClassLogger<TxPoolTxSource>() ?? throw new ArgumentNullException(nameof(logManager));

        public IEnumerable<MempoolTransaction> GetTransactions(
            BlockHeader parent,
            BlockHeader targetBlock,
            ulong gasLimit,
            PayloadAttributes? payloadAttributes = null,
            bool filterSource = false) => GetTransactions(parent, targetBlock, gasLimit, filterSource, null);

        internal IEnumerable<MempoolTransaction> GetTransactions(
            BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, bool filterSource, BlockMarginalWatermark? watermark, HashSet<(AddressAsKey, ulong)>? includedNonces = null)
        {
            IReleaseSpec spec = _specProvider.GetSpec(targetBlock);
            UInt256 baseFee = BaseFeeCalculator.Calculate(parent, spec);
            PendingTransactionsView pending = _transactionPool.GetPendingForProduction(targetBlock, filterSource, baseFee);
            bool isRevalidatedForTarget = pending.IsRevalidated;
            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingTransactions = pending.Transactions;
            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingBlobTransactionsEquivalences = pending.BlobTransactions;
            IComparer<MempoolTransaction> comparer = GetComparer(parent, new BlockPreparationContext(baseFee, targetBlock.Number));
            comparer = comparer is ProducerComparer producer ? producer with { IncludeHash = true } : comparer.ThenBy(ByHashTxComparer.Instance.ForMempool());

            TxFilterContext filterContext = new(parent, spec, baseFee);
            // EIP-8141: the producer orders by the per-gas view of max_fee, which leaves out intrinsic gas, so the budget the
            // processor checks is checked here too, rather than failing at execution in every block built.
            Func<Transaction, bool> filter = tx => _txFilterPipeline.Execute(tx, in filterContext)
                && FrameTxValidation.CoversRequiredMaxFee(tx, spec, baseFee, UInt256.Zero);
            // A revalidated pool has already rejected everything whose validity changes with the target spec.
            Func<Transaction, bool> pendingTxFilter = isRevalidatedForTarget
                ? filter
                : tx => filter(tx) && IsForkSensitiveStateValid(tx, spec);

            ulong maxBlobCount = spec.MaxProductionBlobCount(blocksConfig.BlockProductionBlobLimit);
            IEnumerable<MempoolTransaction> transactions = GetOrderedTransactions(
                pendingTransactions,
                comparer,
                pendingTxFilter,
                gasLimit,
                spec);
            if (_logger.IsTrace) _logger.Trace($"Collecting pending transactions at block gas limit {gasLimit}.");

            int checkedTransactions = 0;
            int selectedTransactions = 0;

            using ArrayPoolList<MempoolTransaction> selectedBlobTxs = new((int)maxBlobCount);

            Dictionary<Hash256, MempoolTransaction>? fullBlobTxs = null;
            if (pendingBlobTransactionsEquivalences.Count > 0 && TryUpdateFeePerBlobGas(parent, spec, out UInt256 feePerBlobGas))
            {
                // Keyed nonces can share a sender bucket with an independent account nonce.
                bool checkBlobFeeAfterOrdering = spec.IsEip8250Enabled;
                UInt256 orderingBlobFee = checkBlobFeeAfterOrdering ? UInt256.Zero : feePerBlobGas;
                bool BlobFilter(Transaction tx) => !(orderingBlobFee > tx.MaxFeePerBlobGas)
                    && tx is LightTransaction { BlobCellMask.IsFull: true } light && light.ProofVersion == spec.BlobProofVersion
                    && _txFilterPipeline.Execute(tx, in filterContext) && FrameTxValidation.CoversRequiredMaxFee(tx, spec, baseFee, orderingBlobFee);

                IEnumerable<MempoolTransaction> blobTransactions = GetOrderedBlobTransactions(
                    pendingBlobTransactionsEquivalences, comparer, BlobFilter, maxBlobCount, spec, includedNonces);
                fullBlobTxs = SelectBlobTransactions(blobTransactions, spec, baseFee, feePerBlobGas,
                    selectedBlobTxs, maxBlobCount, !isRevalidatedForTarget, checkBlobFeeAfterOrdering, pendingBlobTransactionsEquivalences, watermark);
            }

            int selectedBlobIndex = 0;
            foreach (MempoolTransaction tx in transactions)
            {
                checkedTransactions++;

                if (tx.SenderAddress is null)
                {
                    _transactionPool.RemoveTransaction(tx.Hash!);
                    if (_logger.IsDebug) _logger.Debug($"Rejecting (null sender) {tx.ToShortString()}");
                    continue;
                }

                while (selectedBlobIndex < selectedBlobTxs.Count && comparer.Compare(selectedBlobTxs[selectedBlobIndex], tx) < Equal)
                {
                    Transaction blobTx = selectedBlobTxs[selectedBlobIndex++].Transaction;
                    if (TryResolveSelectedBlob(blobTx, out MempoolTransaction? fullBlobTx))
                    {
                        yield return fullBlobTx;
                        // The consumer has executed the full transaction by now; the light record the next build scores keeps its measured gas.
                        blobTx.SpentGas = fullBlobTx.Transaction.SpentGas;
                    }
                }

                if (_logger.IsTrace) _logger.Trace($"Selected {tx.ToShortString()} to be potentially included in block.");

                selectedTransactions++;
                yield return tx;
            }

            while (selectedBlobIndex < selectedBlobTxs.Count)
            {
                Transaction blobTx = selectedBlobTxs[selectedBlobIndex++].Transaction;
                if (TryResolveSelectedBlob(blobTx, out MempoolTransaction? fullBlobTx))
                {
                    yield return fullBlobTx;
                    blobTx.SpentGas = fullBlobTx.Transaction.SpentGas;
                }
            }

            if (_logger.IsTrace) _logger.Trace($"Potentially selected {selectedTransactions} out of {checkedTransactions} pending transactions checked.");

            bool TryResolveSelectedBlob(Transaction blobTx, [NotNullWhen(true)] out MempoolTransaction? fullBlobTx)
            {
                if (fullBlobTxs is not null
                    && blobTx.Hash is Hash256 hash
                    && fullBlobTxs.TryGetValue(hash, out fullBlobTx))
                {
                    return true;
                }

                return TryResolveBlob(blobTx, spec, out fullBlobTx);
            }
        }

        private Dictionary<Hash256, MempoolTransaction>? SelectBlobTransactions(
            IEnumerable<MempoolTransaction> blobTransactions,
            IReleaseSpec spec,
            in UInt256 baseFee,
            in UInt256 feePerBlobGas,
            ArrayPoolList<MempoolTransaction> selectedBlobTxs,
            ulong maxBlobs,
            bool validateForkSensitiveState,
            bool checkBlobFeeAfterOrdering,
            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> buckets,
            BlockMarginalWatermark? watermark)
        {
            // Allow more rejected sidecar loads than valid candidates, but keep storage work bounded. Light-only
            // rejections do no I/O and are bounded by the pool size instead, so they do not consume this budget.
            ulong maxBlobsToConsider = maxBlobs * BlobConsiderationMultiplier;
            ulong maxRejectedBlobsToConsider = maxBlobs * RejectedBlobReadMultiplier;
            ulong countOfRemainingBlobs = 0UL;
            ulong consideredBlobCount = 0UL;
            ulong rejectedBlobCount = 0UL;
            Dictionary<Hash256, MempoolTransaction>? fullBlobTxs = null;
            ILightTxValidator? lightTxValidator = _specChangeTxValidator as ILightTxValidator;

            ArrayPoolList<MempoolTransaction>? candidates = null;
            HashSet<AddressAsKey>? declined = null;

            void Decline(Transaction tx)
            {
                if (tx.NonceKeys is not { Length: > 0 })
                {
                    (declined ??= []).Add(tx.SenderAddress!);
                }
            }

            try
            {
                foreach (MempoolTransaction lightBlobTx in blobTransactions)
                {
                    Transaction blobTx = lightBlobTx.Transaction;
                    if (declined is not null && blobTx.NonceKeys is not { Length: > 0 } && declined.Contains(blobTx.SenderAddress!)) continue;

                    ulong txBlobCount = (ulong)blobTx.GetBlobCount();
                    if (txBlobCount > maxBlobs)
                    {
                        if (_logger.IsTrace) _logger.Trace($"Declining {blobTx.ToShortString()}, not enough blob space.");
                        Decline(blobTx);
                        continue;
                    }

                    if (checkBlobFeeAfterOrdering && (feePerBlobGas > blobTx.MaxFeePerBlobGas
                        || !FrameTxValidation.CoversRequiredMaxFee(blobTx, spec, baseFee, feePerBlobGas)))
                    {
                        Decline(blobTx);
                        continue;
                    }

                    // The max_gas admission recorded prices required_max_fee without the body, so a short budget costs no rejected read.
                    // It is exact only within the admission fork: a fork that lowers intrinsic gas can decline a record the full check accepts.
                    if (blobTx.SupportsFrames && blobTx.Frames is null && lightBlobTx.FrameMaxGas is { } maxGas
                        && (UInt256.MultiplyOverflow((UInt256)blobTx.GetBlobGas(), feePerBlobGas, out UInt256 blobFee)
                            || !FrameTxFeeBudget.TryCalculate(blobTx.MaxFee, blobTx.MaxPriorityFeePerGas, maxGas, baseFee, blobFee, out UInt256 requiredMaxFee, out _)
                            || blobTx.MaxFee < requiredMaxFee))
                    {
                        Decline(blobTx);
                        continue;
                    }

                    // A frameless record only bounds max_gas from below, so a max_fee is checked exactly on the full tx.
                    // Fork revalidation does not pin sidecars. Keep the full predecessor before
                    // allowing another transaction in this bucket to compete for space.
                    if (validateForkSensitiveState || (blobTx.SupportsFrames && blobTx.Frames is null)
                        || (blobTx.SenderAddress is { } sender && buckets.TryGetValue(sender, out MempoolTransaction[]? bucket) && bucket.Length > 1))
                    {
                        if (validateForkSensitiveState
                            && blobTx is LightTransaction lightTransaction
                            && lightTxValidator is not null
                            && !lightTxValidator.IsWellFormedLight(lightTransaction, spec))
                        {
                            Decline(blobTx);
                            continue;
                        }

                        if (!TryResolveBlob(blobTx, spec, out MempoolTransaction? fullBlobTx)
                            || (validateForkSensitiveState && !IsForkSensitiveStateValid(fullBlobTx.Transaction, spec)))
                        {
                            rejectedBlobCount += txBlobCount;
                            if (rejectedBlobCount > maxRejectedBlobsToConsider) break;
                            Decline(blobTx);
                            continue;
                        }

                        if (!FrameTxValidation.CoversRequiredMaxFee(fullBlobTx.Transaction, spec, baseFee, feePerBlobGas))
                        {
                            rejectedBlobCount += txBlobCount;
                            if (rejectedBlobCount > maxRejectedBlobsToConsider) break;
                            Decline(blobTx);
                            continue;
                        }

                        if (blobTx.Hash is Hash256 hash)
                        {
                            (fullBlobTxs ??= [])[hash] = fullBlobTx;
                        }
                    }

                    consideredBlobCount += txBlobCount;
                    bool reachedConsiderationLimit = consideredBlobCount > maxBlobsToConsider;

                    if (txBlobCount == 1UL && candidates is null)
                    {
                        selectedBlobTxs.Add(lightBlobTx);
                        if ((ulong)selectedBlobTxs.Count == maxBlobs)
                        {
                            // Early exit, have complete set of 1 blob txs with maximal priority fees
                            // No need to consider other tx.
                            return GetSelectedFullBlobTransactions();
                        }
                    }
                    else
                    {
                        candidates ??= [with(16)];

                        candidates.Add(lightBlobTx);
                        countOfRemainingBlobs += txBlobCount;
                    }

                    if (reachedConsiderationLimit)
                    {
                        // Reached max blobs to consider, should have enough to fill the block.
                        break;
                    }
                }
            }
            catch
            {
                candidates?.Dispose();
                throw;
            }

            // No leftover candidates
            if (candidates is null) return GetSelectedFullBlobTransactions();

            using (candidates)
            {
                // We have leftover candidates. Check how many blob slots remain.
                ulong leftoverCapacity = maxBlobs - (ulong)selectedBlobTxs.Count;
                if (countOfRemainingBlobs <= leftoverCapacity)
                {
                    foreach (MempoolTransaction tx in candidates.AsSpan())
                    {
                        selectedBlobTxs.Add(tx);
                    }
                }
                else
                {
                    ChooseBestBlobTransactions(candidates, (int)leftoverCapacity, baseFee, selectedBlobTxs, watermark);
                }
            }

            return GetSelectedFullBlobTransactions();

            Dictionary<Hash256, MempoolTransaction>? GetSelectedFullBlobTransactions()
            {
                if (fullBlobTxs is null || fullBlobTxs.Count == selectedBlobTxs.Count)
                {
                    return fullBlobTxs;
                }

                Dictionary<Hash256, MempoolTransaction> selectedFullBlobTxs = [with(selectedBlobTxs.Count)];
                foreach (MempoolTransaction selectedBlobTx in selectedBlobTxs)
                {
                    if (selectedBlobTx.Hash is Hash256 hash
                        && fullBlobTxs.TryGetValue(hash, out MempoolTransaction? fullBlobTx))
                    {
                        selectedFullBlobTxs[hash] = fullBlobTx;
                    }
                }

                return selectedFullBlobTxs;
            }
        }

        /// <summary>
        /// Selects a subset of candidate transactions
        /// that maximizes the total fee without exceeding the available blob capacity.
        /// Uses a 1D knapsack dynamic programming approach to find the optimal selection.
        /// The chosen transactions are appended to <paramref name="selectedBlobTxs"/>.
        /// </summary>
        /// <param name="candidateTxs">A list of candidate blob transactions.</param>
        /// <param name="leftoverCapacity">The maximum remaining blob capacity available.</param>
        /// <param name="baseFee"></param>
        /// <param name="selectedBlobTxs">
        /// A collection to which the chosen transactions will be added.
        /// Existing entries remain untouched; chosen ones are appended at the end.
        /// </param>
        private static void ChooseBestBlobTransactions(
            ArrayPoolList<MempoolTransaction> candidateTxs,
            int leftoverCapacity,
            in UInt256 baseFee,
            ArrayPoolList<MempoolTransaction> selectedBlobTxs,
            BlockMarginalWatermark? watermark)
        {
            int maxCapacity = leftoverCapacity + 1;
            // The maximum total fee achievable with capacity
            using ArrayPoolListRef<UInt256> dpFeesPooled = new(maxCapacity, maxCapacity);
            Span<UInt256> dpFees = dpFeesPooled.AsSpan();

            int count = candidateTxs.Count;
            using ArrayPoolSpan<(int Previous, int Blobs, UInt256 Fee)> prefixBuffer = new(count);
            Span<(int Previous, int Blobs, UInt256 Fee)> prefixes = prefixBuffer;
            int tailCount = count;
            using ArrayPoolBitMap hasSuccessor = new(count);
            Dictionary<AddressAsKey, int>? tails = null;

            for (int i = 0; i < count; i++)
            {
                Transaction tx = candidateTxs[i].Transaction;
                int previous = -1;
                if (tx.NonceKeys is not { Length: > 0 })
                {
                    ref int tail = ref CollectionsMarshal.GetValueRefOrAddDefault(tails ??= [with(count)], tx.SenderAddress!, out bool found);
                    if (found)
                    {
                        previous = tail;
                        hasSuccessor[tail] = true;
                        tailCount--;
                    }
                    tail = i;
                }

                int blobs = tx.GetBlobCount();
                ulong spentGas = tx.SpentGas;
                if (!tx.TryCalculatePremiumPerGas(baseFee, out UInt256 premiumPerGas))
                {
                    prefixes[i] = (previous, maxCapacity, 0);
                    continue;
                }

                watermark?.RecordBlobScore(tx.Hash, spentGas);
                if (UInt256.MultiplyOverflow(premiumPerGas, spentGas, out UInt256 fee)) fee = UInt256.MaxValue;
                if (previous >= 0)
                {
                    blobs += prefixes[previous].Blobs;
                    if (UInt256.AddOverflow(fee, prefixes[previous].Fee, out UInt256 total)) total = UInt256.MaxValue;
                    fee = total;
                }
                prefixes[i] = (previous, blobs, fee);
            }

            int size = checked(tailCount * maxCapacity);
            using ArrayPoolListRef<int> choices = new(size, size);
            Span<int> chosen = choices.AsSpan();
            int row = 0;
            for (int tail = 0; tail < count; tail++)
            {
                if (hasSuccessor[tail]) continue;
                Span<int> current = chosen.Slice(row++ * maxCapacity, maxCapacity);

                for (int capacity = leftoverCapacity; capacity > 0; capacity--)
                {
                    for (int end = tail; end >= 0; end = prefixes[end].Previous)
                    {
                        int blobs = prefixes[end].Blobs;
                        if (blobs > capacity) continue;

                        if (UInt256.AddOverflow(dpFees[capacity - blobs], prefixes[end].Fee, out UInt256 fee)) fee = UInt256.MaxValue;
                        if (fee > dpFees[capacity] || (fee == dpFees[capacity] && current[capacity] == 0))
                        {
                            dpFees[capacity] = fee;
                            current[capacity] = end + 1;
                        }
                    }
                }
            }

            using ArrayPoolBitMap selected = new(count);
            int remaining = leftoverCapacity;
            for (int tail = count - 1; tail >= 0; tail--)
            {
                if (hasSuccessor[tail]) continue;
                int end = chosen[--row * maxCapacity + remaining] - 1;
                if (end < 0) continue;

                remaining -= prefixes[end].Blobs;
                for (int i = end; i >= 0; i = prefixes[i].Previous)
                {
                    selected[i] = true;
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (selected[i]) selectedBlobTxs.Add(candidateTxs[i]);
            }
        }

        private bool TryResolveBlob(Transaction blobTx, IReleaseSpec spec, [NotNullWhen(true)] out MempoolTransaction? fullBlobTx)
        {
            fullBlobTx = null;
            if (blobTx.Hash is null || !_transactionPool.TryGetPendingBlobTransaction(blobTx.Hash, out MempoolTransaction? mempoolBlobTx))
            {
                if (_logger.IsTrace) _logger.Trace($"Declining {blobTx.ToShortString()}, failed to get full version of this blob tx from TxPool.");
                return false;
            }

            if (mempoolBlobTx.NetworkWrapper is not ShardBlobNetworkWrapper wrapper)
            {
                if (_logger.IsTrace) _logger.Trace($"Declining {blobTx.ToShortString()}, missing blob data.");
                return false;
            }

            if (wrapper.Version != spec.BlobProofVersion)
            {
                if (_logger.IsTrace) _logger.Trace($"Declining {blobTx.ToShortString()}, {spec.BlobProofVersion} is wanted, but tx's proof version is {wrapper.Version}.");
                return false;
            }

            if (!wrapper.HasFullBlobs())
            {
                if (_logger.IsTrace) _logger.Trace($"Declining {blobTx.ToShortString()}, blob data is only sampled locally.");
                return false;
            }

            if (wrapper.Blobs.Length != blobTx.BlobVersionedHashes?.Length)
            {
                if (_logger.IsTrace) _logger.Trace($"Declining {blobTx.ToShortString()}, incorrect blob count.");
                return false;
            }

            fullBlobTx = mempoolBlobTx;
            return true;
        }

        private bool IsForkSensitiveStateValid(Transaction tx, IReleaseSpec spec) =>
            _specChangeTxValidator.IsWellFormed(tx, spec);

        private bool TryUpdateFeePerBlobGas(BlockHeader parent, IReleaseSpec spec, out UInt256 feePerBlobGas)
        {
            ulong? excessDataGas = BlobGasCalculator.CalculateExcessBlobGas(parent, spec);
            if (excessDataGas is null)
            {
                if (_logger.IsTrace) _logger.Trace($"Declining blobs, the specification is not configured to handle shard blob transactions.");
                feePerBlobGas = UInt256.Zero;
                return false;
            }

            if (!BlobGasCalculator.TryCalculateFeePerBlobGas(excessDataGas.Value, spec.BlobBaseFeeUpdateFraction, out feePerBlobGas))
            {
                if (_logger.IsTrace) _logger.Trace($"Declining blobs, failed to calculate data gas price.");
                feePerBlobGas = UInt256.Zero;
                return false;
            }

            return true;
        }

        protected virtual IEnumerable<MempoolTransaction> GetOrderedTransactions(IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingTransactions, IComparer<MempoolTransaction> comparer, Func<Transaction, bool> filter, ulong gasLimit, IReleaseSpec spec) =>
            Order(pendingTransactions, comparer, filter, gasLimit, spec);

        private static IEnumerable<MempoolTransaction> GetOrderedBlobTransactions(IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingTransactions, IComparer<MempoolTransaction> comparer, Func<Transaction, bool> filter, ulong maxBlobs, IReleaseSpec spec, HashSet<(AddressAsKey, ulong)>? includedNonces) =>
            OrderCore<MempoolTransaction, BlobOrdering>(pendingTransactions, comparer, filter, maxBlobs, spec, includedNonces);

        protected virtual IComparer<MempoolTransaction> GetComparer(BlockHeader parent, BlockPreparationContext blockPreparationContext)
            => _transactionComparerProvider.GetDefaultProducerComparer(blockPreparationContext);

        internal static IEnumerable<MempoolTransaction> Order(IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingTransactions, IComparer<MempoolTransaction> comparer, Func<Transaction, bool> filter, ulong gasLimit, IReleaseSpec spec) =>
            OrderCore<MempoolTransaction, TransactionOrdering>(pendingTransactions, comparer, filter, gasLimit, spec);

        private interface IOrdering<TResult>
        {
            static abstract TResult Select(MempoolTransaction transaction, ulong resource);
            static abstract ulong GetResource(Transaction transaction, IReleaseSpec spec);
            /// <summary>The part of a candidate's <paramref name="resource"/> that counts against its sender's later transactions.</summary>
            static abstract ulong GetChainResource(Transaction transaction, ulong resource, IReleaseSpec spec);
            static abstract bool EnforceSequentialNonces { get; }
        }

        private readonly struct TransactionOrdering : IOrdering<MempoolTransaction>
        {
            public static MempoolTransaction Select(MempoolTransaction transaction, ulong resource) => transaction;
            /// <remarks>
            /// Under EIP-8037 a transaction's gas limit also covers state gas, which has its own block budget,
            /// so only the execution reservation counts against the gas limit here.
            /// </remarks>
            public static ulong GetResource(Transaction transaction, IReleaseSpec spec) =>
                spec.IsEip8037Enabled && Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(transaction, spec, out ulong executionReservation, out _)
                    ? Math.Min(transaction.BlockGasUsed, executionReservation)
                    : transaction.BlockGasUsed;
            /// <remarks>
            /// A transaction that has not run must fit at its gas limit, but it uses no less than the base cost of a
            /// transaction, so only that counts against its sender's later ones. The picker still checks each of them
            /// against the gas left in the block.
            /// </remarks>
            public static ulong GetChainResource(Transaction transaction, ulong resource, IReleaseSpec spec) =>
                transaction.HasBlockGasUsed ? resource : Math.Min(resource, MinimumGas(transaction, spec));
            public static bool EnforceSequentialNonces => false;

            private static ulong MinimumGas(Transaction transaction, IReleaseSpec spec) =>
                transaction.SupportsFrames ? (ulong)Eip8141Constants.IntrinsicGasCost
                : spec.IsEip2780Enabled ? GasCostOf.TransactionEip2780
                : GasCostOf.Transaction;
        }

        private readonly struct BlobOrdering : IOrdering<MempoolTransaction>
        {
            public static MempoolTransaction Select(MempoolTransaction transaction, ulong resource) => transaction;
            public static ulong GetResource(Transaction transaction, IReleaseSpec spec) => (ulong)transaction.GetBlobCount();
            public static ulong GetChainResource(Transaction transaction, ulong resource, IReleaseSpec spec) => resource;
            public static bool EnforceSequentialNonces => true;
        }

        private struct HeapEntry(MempoolTransaction[] bucket, int heapIndex, ulong price)
        {
            public MempoolTransaction[] Bucket = bucket;
            public int Index;
            public int HeapIndex = heapIndex;
            public ulong Resource;
            public ulong Price = price;
            public readonly MempoolTransaction Current => Bucket[Index];
        }
        private interface IHeapComparer
        {
            ulong GetPrice(MempoolTransaction tx);
            int Compare(in HeapEntry x, in HeapEntry y);
        }

        private readonly struct CustomHeapComparer(IComparer<MempoolTransaction> comparer) : IHeapComparer
        {
            public ulong GetPrice(MempoolTransaction tx) => 0;
            public int Compare(in HeapEntry x, in HeapEntry y) => comparer.Compare(x.Current, y.Current);
        }

        private readonly struct FeeHeapComparer(ProducerComparer comparer) : IHeapComparer
        {
            public ulong GetPrice(MempoolTransaction tx) => comparer.GetHeapPrice(tx);

            public int Compare(in HeapEntry x, in HeapEntry y)
            {
                if (x.Price != y.Price) return y.Price.CompareTo(x.Price);
                // Equal saturated keys may represent different 256-bit prices.
                if (x.Price == ulong.MaxValue) return comparer.Compare(x.Current, y.Current);
                int feeCap = comparer.Eip1559Enabled ? y.Current.Transaction.MaxFeePerGas.CompareTo(x.Current.Transaction.MaxFeePerGas) : 0;
                return feeCap != 0 ? feeCap : comparer.CompareAfterGasPrice(x.Current, y.Current);
            }
        }

        private static IEnumerable<TResult> OrderCore<TResult, TOrdering>(
            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingTransactions, IComparer<MempoolTransaction> comparer,
            Func<Transaction, bool> filter, ulong resourceLimit, IReleaseSpec spec, HashSet<(AddressAsKey, ulong)>? includedNonces = null)
            where TOrdering : struct, IOrdering<TResult> =>
            comparer is ProducerComparer producer
                ? OrderCore<TResult, TOrdering, FeeHeapComparer>(pendingTransactions, new(producer), filter, resourceLimit, spec, includedNonces)
                : OrderCore<TResult, TOrdering, CustomHeapComparer>(pendingTransactions, new(comparer), filter, resourceLimit, spec, includedNonces);

        private static IEnumerable<TResult> OrderCore<TResult, TOrdering, TComparer>(
            IReadOnlyDictionary<AddressAsKey, MempoolTransaction[]> pendingTransactions, TComparer comparer,
            Func<Transaction, bool> filter, ulong resourceLimit, IReleaseSpec spec, HashSet<(AddressAsKey, ulong)>? includedNonces)
            where TOrdering : struct, IOrdering<TResult>
            where TComparer : struct, IHeapComparer
        {
            // Rank a sender by its first remaining transaction. An admitted nonce has
            // already been paid for and does not reserve any of the pool's blob budget.
            int SkipCovered(MempoolTransaction[] bucket, int index)
            {
                if (!TOrdering.EnforceSequentialNonces || includedNonces is null) return index;
                while (index < bucket.Length)
                {
                    MempoolTransaction tx = bucket[index];
                    if (tx.NonceKeys is { Length: > 0 } || tx.SenderAddress is not { } sender
                        || !includedNonces.Contains((sender, tx.Nonce))) break;

                    index++;
                    if (index < bucket.Length && (tx.Nonce == ulong.MaxValue || bucket[index].Nonce != tx.Nonce + 1))
                        return bucket.Length;
                }

                return index;
            }

            using ArrayPoolList<HeapEntry> entries = new(pendingTransactions.Count);
            foreach (MempoolTransaction[] bucket in pendingTransactions.Values)
            {
                int first = SkipCovered(bucket, 0);
                if (first < bucket.Length)
                {
                    entries.Add(new HeapEntry(bucket, entries.Count, comparer.GetPrice(bucket[first])) { Index = first });
                }
            }

            // Heap slots store indices into stationary sender entries; sifting moves no managed references.
            int count = entries.Count;
            for (int i = count / 2 - 1; i >= 0; i--) SiftDown(entries.AsSpan(), count, entries[i].HeapIndex, i, comparer);
            while (count > 0)
            {
                int entryIndex = entries[0].HeapIndex;
                HeapEntry entry = entries[entryIndex];
                MempoolTransaction candidate = entry.Current;
                Transaction candidateTx = candidate.Transaction;
                ulong candidateResource = TOrdering.GetResource(candidateTx, spec);
                bool accepted = entry.Resource + candidateResource <= resourceLimit && filter(candidateTx);
                int nextIndex = entry.Index + 1;
                if (accepted && nextIndex < entry.Bucket.Length
                    && (!TOrdering.EnforceSequentialNonces
                        || candidateTx.Nonce != ulong.MaxValue
                        && entry.Bucket[nextIndex].Nonce == candidateTx.Nonce + 1)
                    && (nextIndex = SkipCovered(entry.Bucket, nextIndex)) < entry.Bucket.Length)
                {
                    ref HeapEntry next = ref entries.AsSpan()[entryIndex];
                    next.Index = nextIndex;
                    next.Resource = entry.Resource + TOrdering.GetChainResource(candidateTx, candidateResource, spec);
                    if (count > 1)
                    {
                        next.Price = comparer.GetPrice(next.Current);
                        SiftDown(entries.AsSpan(), count, entryIndex, 0, comparer);
                    }
                }
                else
                {
                    count--;
                    if (count > 0) SiftAfterRemoval(entries.AsSpan(), count, entries[count].HeapIndex, comparer);
                    entries.AsSpan()[entryIndex].Bucket = null!;
                }

                if (accepted) yield return TOrdering.Select(candidate, entry.Resource);
            }
        }

        private static void SiftDown<TComparer>(Span<HeapEntry> entries, int count, int item, int index, TComparer comparer)
            where TComparer : struct, IHeapComparer
        {
            while (index < count / 2)
            {
                int child = index * 2 + 1;
                if (child + 1 < count && comparer.Compare(in entries[entries[child + 1].HeapIndex], in entries[entries[child].HeapIndex]) < 0) child++;
                if (comparer.Compare(in entries[item], in entries[entries[child].HeapIndex]) <= 0) break;
                entries[index].HeapIndex = entries[child].HeapIndex;
                index = child;
            }
            entries[index].HeapIndex = item;
        }

        private static void SiftAfterRemoval<TComparer>(Span<HeapEntry> entries, int count, int item, TComparer comparer)
            where TComparer : struct, IHeapComparer
        {
            int index = 0;
            // The last heap item usually belongs near the bottom; compare it only on the ascent.
            while (index < count / 2)
            {
                int child = index * 2 + 1;
                if (child + 1 < count && comparer.Compare(in entries[entries[child + 1].HeapIndex], in entries[entries[child].HeapIndex]) < 0) child++;
                entries[index].HeapIndex = entries[child].HeapIndex;
                index = child;
            }

            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (comparer.Compare(in entries[item], in entries[entries[parent].HeapIndex]) > 0) break;
                entries[index].HeapIndex = entries[parent].HeapIndex;
                index = parent;
            }
            entries[index].HeapIndex = item;
        }
        public bool SupportsBlobs => _transactionPool.SupportsBlobs;

        internal bool UsesStandardFeeOrder => GetType() == typeof(TxPoolTxSource) &&
            _transactionComparerProvider.GetType() == typeof(TransactionComparerProvider);

        public override string ToString() => $"{nameof(TxPoolTxSource)}";

        private readonly ref struct ArrayPoolBitMap : IDisposable
        {
            private const int BitShiftPerInt64 = 6;
            private static int GetLengthOfBitLength(int n) => (n - 1 + (1 << BitShiftPerInt64)) >>> BitShiftPerInt64;

            private readonly ulong[] _array;

            public ArrayPoolBitMap(int size)
            {
                _array = ArrayPool<ulong>.Shared.Rent(GetLengthOfBitLength(size));
                _array.AsSpan().Clear();
            }

            public bool this[int i]
            {
                get => (_array[i >> BitShiftPerInt64] & (1UL << i)) != 0;
                set
                {
                    ref ulong element = ref _array[(uint)i >> BitShiftPerInt64];
                    ulong selector = (1UL << i);
                    if (value)
                    {
                        element |= selector;
                    }
                    else
                    {
                        element &= ~selector;
                    }
                }
            }

            public void Dispose() => ArrayPool<ulong>.Shared.Return(_array);
        }
    }
}
