// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using Nethermind.TxPool.Collections;
using Nethermind.TxPool.Comparison;

[assembly: InternalsVisibleTo("Nethermind.TxPool.Test")]

namespace Nethermind.TxPool
{
    public static class TransactionExtensions
    {
        private static readonly long MaxSizeOfTxForBroadcast = 4.KiB; //4KB, as in Geth https://github.com/ethereum/go-ethereum/pull/27618
        private static readonly ITransactionSizeCalculator _transactionSizeCalculator = new NetworkTransactionSizeCalculator(TxDecoder.Instance);

        public static int GetLength(this Transaction tx) => tx.GetLength(_transactionSizeCalculator);

        /// <summary>Size in bytes of the mempool (network) encoding of <paramref name="tx"/>, sidecar included.</summary>
        public static int GetLength(this MempoolTransaction tx) => tx.NetworkWrapper is null
            ? tx.Transaction.GetNetworkLength()
            : MempoolTxDecoder.Instance.GetLength(tx, RlpBehaviors.SkipTypedWrapping);

        /// <summary>Size in bytes of the mempool (network) encoding of a pooled <paramref name="tx"/>.</summary>
        /// <remarks>A pooled blob transaction is a <see cref="LightTransaction"/> that remembers the size of the sidecar it no longer holds.</remarks>
        public static int GetNetworkLength(this Transaction tx) => tx is LightTransaction lightTx ? lightTx.NetworkLength : tx.GetLength();

        /// <summary>
        /// Size in bytes of the blob-elided typed transaction encoding of <paramref name="tx"/>, as announced in
        /// <c>NewPooledTransactionHashes</c> for eth/72 and measured by peers after decoding a
        /// <c>PooledTransactions</c> response.
        /// </summary>
        /// <remarks>
        /// The current devp2p text calls for the consensus encoding size, but established clients size-check the
        /// delivered encoding instead. See <see href="https://github.com/ethereum/devp2p/pull/281"/>.
        /// </remarks>
        public static int GetElidedNetworkEncodingSize(this MempoolTransaction tx)
        {
            if (tx.Transaction is LightTransaction lightTx)
            {
                return lightTx.GetElidedNetworkEncodingSize();
            }

            if (!tx.SupportsBlobs)
            {
                return tx.GetLength();
            }

            if (tx.NetworkWrapper is not ShardBlobNetworkWrapper wrapper)
            {
                return 0;
            }

            int versionLength = GetProofVersionLength(wrapper.Version);
            if (versionLength < 0)
            {
                return 0;
            }

            int commitmentsLength = GetFixedByteStringsSequenceLength(wrapper.Commitments.Length, Ckzg.BytesPerCommitment);
            int proofsLength = GetFixedByteStringsSequenceLength(wrapper.ProofCount, Ckzg.BytesPerProof);
            if (commitmentsLength == 0 || proofsLength == 0)
            {
                return 0;
            }

            long contentLength = (long)tx.Transaction.GetLength() - 1
                + versionLength
                + Rlp.LengthOfNull
                + commitmentsLength
                + proofsLength;
            return GetTypedSequenceLength(contentLength);
        }

        internal static int CalculateElidedNetworkEncodingSize(int consensusEncodingSize, ProofVersion? proofVersion, int blobCount)
        {
            if (consensusEncodingSize <= 1 || blobCount <= 0 || proofVersion is null)
            {
                return 0;
            }

            int versionLength = GetProofVersionLength(proofVersion.Value);
            if (versionLength < 0)
            {
                return 0;
            }

            long proofCount = proofVersion is ProofVersion.V1
                ? (long)blobCount * Ckzg.CellsPerExtBlob
                : blobCount;
            int commitmentsLength = GetFixedByteStringsSequenceLength(blobCount, Ckzg.BytesPerCommitment);
            int proofsLength = GetFixedByteStringsSequenceLength(proofCount, Ckzg.BytesPerProof);
            if (commitmentsLength == 0 || proofsLength == 0)
            {
                return 0;
            }

            long contentLength = (long)consensusEncodingSize - 1
                + versionLength
                + Rlp.LengthOfNull
                + commitmentsLength
                + proofsLength;
            return GetTypedSequenceLength(contentLength);
        }

        private static int GetFixedByteStringsSequenceLength(long count, int itemLength)
        {
            int encodedItemLength = Rlp.LengthOfByteString(itemLength, firstByte: 0);
            return count < 0 || count > long.MaxValue / encodedItemLength
                ? 0
                : GetSequenceLength(count * encodedItemLength);
        }

        private static int GetTypedSequenceLength(long contentLength)
        {
            int sequenceLength = GetSequenceLength(contentLength);
            return sequenceLength is > 0 and < int.MaxValue ? sequenceLength + 1 : 0;
        }

        private static int GetSequenceLength(long contentLength)
        {
            const int maxSequencePrefixLength = 1 + sizeof(int);
            if (contentLength is < 0 or > int.MaxValue - maxSequencePrefixLength)
            {
                return 0;
            }

            return Rlp.LengthOfSequence((int)contentLength);
        }

        private static int GetProofVersionLength(ProofVersion proofVersion) => proofVersion switch
        {
            ProofVersion.V0 => 0,
            ProofVersion.V1 => Rlp.LengthOf((byte)proofVersion),
            _ => -1,
        };

        public static bool CanPayBaseFee(this Transaction tx, UInt256 currentBaseFee) => (UInt256)tx.MaxFeePerGas >= currentBaseFee;

        /// <summary>Whether <paramref name="tx"/> can pay <paramref name="currentBaseFee"/> in the next block.</summary>
        /// <remarks>An EIP-8141 <c>max_fee</c> must also cover <c>required_max_fee</c>, which prices intrinsic gas that
        /// the per-gas view leaves out, so it is checked at the base fee as block building checks it; the blob fee is left to block building.
        /// A pooled blob record carries no frames, so it is checked over the <see cref="MempoolTransaction.FrameMaxGas"/> admission recorded,
        /// as the pool ranks it.</remarks>
        internal static bool CanPayBaseFee(this MempoolTransaction tx, in UInt256 currentBaseFee, IReleaseSpec spec) =>
            tx.Transaction.CanPayBaseFee(currentBaseFee)
            && FrameTxValidation.CoversRequiredMaxFee(tx.Transaction, spec, currentBaseFee, UInt256.Zero)
            && (tx is not { Frames: null, FrameMaxGas: { } maxGas } || FrameTxValidation.ImpliedMaxFeePerGas(tx.MaxFee, maxGas) >= currentBaseFee);

        public static bool CanPayForBlobGas(this Transaction tx, UInt256 currentPricePerBlobGas) =>
            !tx.CarriesBlobs || !tx.IsBelowBlobBaseFee(currentPricePerBlobGas);

        /// <summary>Whether <paramref name="tx"/> cannot cover the blob base fee; never for a transaction without blob fees.</summary>
        /// <remarks>An EIP-8141 <c>max_fee</c> has no per-blob-gas cap, so the bound is its budget covering the blob gas
        /// alone: a lower bound on what execution requires, which adds the execution and state gas.</remarks>
        public static bool IsBelowBlobBaseFee(this Transaction tx, in UInt256 currentPricePerBlobGas) =>
            tx.SupportsFrames
                ? tx.CarriesBlobs && (UInt256.MultiplyOverflow((UInt256)tx.GetBlobGas(), currentPricePerBlobGas, out UInt256 blobFee) || tx.MaxFee < blobFee)
                : tx.MaxFeePerBlobGas < currentPricePerBlobGas;

        public static bool CanBeBroadcast(this Transaction tx) => !tx.CarriesBlobs && tx.GetLength() <= MaxSizeOfTxForBroadcast;

        internal static UInt256 CalculateGasPrice(this MempoolTransaction tx, bool eip1559Enabled, in UInt256 baseFee, in UInt256 feePerBlobGas, IReleaseSpec spec)
        {
            if (eip1559Enabled && tx.Transaction.Supports1559)
            {
                if (tx.GasLimit > 0)
                {
                    return tx.CalculateEffectiveGasPrice(eip1559Enabled, baseFee, feePerBlobGas, spec);
                }

                return 0;
            }

            return tx.GasPrice;
        }

        /// <summary>The effective gas price the pool ranks <paramref name="tx"/> by at the given base fees.</summary>
        /// <remarks>An EIP-8141 <see cref="Transaction.MaxFeePerGas"/> spreads <c>max_fee</c> over the frame gas alone, so it is
        /// also capped by what <c>max_fee</c> leaves after the blob fee, over the intrinsic-inclusive <c>max_gas</c>: a <c>max_fee</c>
        /// short of <c>required_max_fee</c> then ranks below the base fee, as an under-priced EIP-1559 transaction does.
        /// A pooled blob record carries no frames, so there <c>max_gas</c> is the <see cref="MempoolTransaction.FrameMaxGas"/> admission
        /// recorded. The cap is kept out of <see cref="Transaction.MaxFeePerGas"/>, which the replacement rule compares.</remarks>
        internal static UInt256 CalculateEffectiveGasPrice(this MempoolTransaction tx, bool eip1559Enabled, in UInt256 baseFee, in UInt256 feePerBlobGas, IReleaseSpec spec)
        {
            UInt256 effectiveGasPrice = tx.Transaction.CalculateEffectiveGasPrice(eip1559Enabled, baseFee);
            ulong? maxGas = tx.SupportsFrames && tx.Frames is not null
                ? FrameTxValidation.TryCalculateGasBudget(tx.Transaction, spec, out _, out _, out ulong priced) ? priced : null
                : tx.FrameMaxGas;
            if (maxGas is not { } gas)
            {
                return effectiveGasPrice;
            }

            UInt256 executionFee = UInt256.MultiplyOverflow((UInt256)tx.Transaction.GetBlobGas(), feePerBlobGas, out UInt256 blobFee) || blobFee > tx.MaxFee
                ? UInt256.Zero
                : tx.MaxFee - blobFee;
            return UInt256.Min(effectiveGasPrice, FrameTxValidation.ImpliedMaxFeePerGas(executionFee, gas));
        }

        internal static UInt256 CalculateAffordableGasPrice(this Transaction tx, bool eip1559Enabled, in UInt256 baseFee, in UInt256 balance)
        {
            if (eip1559Enabled && tx.Supports1559)
            {
                if (balance > tx.Value && tx.GasLimit > 0)
                {
                    UInt256 effectiveGasPrice = tx.CalculateEffectiveGasPrice(eip1559Enabled, baseFee);
                    effectiveGasPrice.Multiply((UInt256)tx.GasLimit, out UInt256 gasCost);

                    if (balance >= tx.Value + gasCost)
                    {
                        return effectiveGasPrice;
                    }

                    UInt256 balanceAvailableForFeePayment = balance - tx.Value;
                    balanceAvailableForFeePayment.Divide((UInt256)tx.GasLimit, out UInt256 payablePricePerGasUnit);
                    return payablePricePerGasUnit;
                }

                return 0;
            }

            return balance <= tx.Value ? default : tx.GasPrice;
        }

        /// <summary>Whether the sender's balance is what a pooled <paramref name="tx"/>'s gas and blob fees are
        /// measured against.</summary>
        /// <remarks>An EIP-8141 frame transaction that resolved a third-party payer is measured against that payer
        /// instead — by <see cref="Filters.FrameTxPayerExposureFilter"/> at admission, and against the same account
        /// by the revalidation sweep. Charging it to the sender would evict a sponsored transaction whose sponsor
        /// still covers it, and let it spend the sender's budget for its other transactions. One admitted with no
        /// payer resolved names no other account, so it stays on the sender. Only meaningful once admission has
        /// recorded a payer.</remarks>
        internal static bool FeeChargedToSender(this MempoolTransaction tx) =>
            !tx.SupportsFrames || tx.PayerAddress is null || tx.PayerAddress == tx.SenderAddress;

        /// <summary>Whether <paramref name="balance"/> no longer covers <paramref name="tx"/> on top of the
        /// bucket ahead of it.</summary>
        /// <remarks>Priced the way admission priced it, so the retention sweep cannot retain a frame transaction
        /// on a cheaper reading of the cost the admission bound already refused to grant.</remarks>
        internal static bool CheckForNotEnoughBalance(this MempoolTransaction tx, UInt256 currentCost, UInt256 balance, out UInt256 cumulativeCost)
            => tx.IsOverflowWhenAddingPricedCostToCumulative(currentCost, out cumulativeCost) || balance < cumulativeCost;

        private struct SenderBucketState(Transaction tx, ulong accountNonce, bool unreservedOnly, bool keyedNoncesEnabled)
        {
            public readonly Transaction Tx = tx;
            // Match the source nonce types to avoid UInt256 copies and comparisons during bucket scans.
            public readonly ulong AccountNonce = accountNonce;
            public readonly ulong TxNonce = tx.Nonce;
            public readonly bool UnreservedOnly = unreservedOnly;
            public readonly bool KeyedNoncesEnabled = keyedNoncesEnabled;
            public UInt256 CumulativeCost = UInt256.Zero;
            public bool Overflow = false;
            public bool IsReplacement = false;
        }

        /// <summary>Sums what the sender of <paramref name="tx"/> already owes across the pending transactions
        /// it does not displace, so one balance cannot fund a whole bucket.</summary>
        /// <remarks>An EIP-8141 frame transaction a third-party payer covers is never counted — its cost is that
        /// payer's. <paramref name="unreservedOnly"/> additionally drops the self-paid ones, for a caller that
        /// measures against <see cref="PayerExposureCache"/>, which already sums them. EIP-8250 sequences order
        /// only within one nonce domain, so a pending transaction in another domain is an independent liability
        /// however its sequence compares: with <paramref name="keyedNoncesEnabled"/> the whole bucket is walked
        /// rather than stopped at a numeric match. Buckets are unbounded by default, so before activation — where
        /// admission rejects a keyed transaction outright — the walk keeps the early exit ascending nonce order
        /// allows. A transaction taking a new nonce owes only what executes ahead of it. A replacement also owes
        /// what stays pending behind the transaction it displaces, or it could spend the balance those were
        /// admitted on, and inserting it would then drop them.</remarks>
        /// <returns><c>true</c> when the sum overflows, leaving <paramref name="cumulativeCost"/> unusable.</returns>
        internal static bool IsOverflowWhenSummingSenderBucket(this Transaction tx, TxDistinctSortedPool pool, ulong accountNonce, bool unreservedOnly, bool keyedNoncesEnabled, out UInt256 cumulativeCost)
        {
            SenderBucketState bucket = new(tx, accountNonce, unreservedOnly, keyedNoncesEnabled);
            // tx.SenderAddress! as unknownSenderFilter will run before either caller
            pool.VisitBucket(tx.SenderAddress!, ref bucket, static (MempoolTransaction otherTx, ref SenderBucketState bucketState) =>
            {
                // An account nonce below the account's own is already mined; a keyed sequence is not
                // comparable to it, and its domain's floor is not readable here.
                if (!KeyedNonceManager.UsesKeyedNonce(otherTx.Transaction) && otherTx.Transaction.Nonce < bucketState.AccountNonce)
                {
                    return true;
                }

                // Within one domain, at or past the incoming sequence is the transaction it displaces, or one
                // that only executes after it. Ascending nonce order visits the displaced one first.
                if (otherTx.Transaction.Nonce >= bucketState.TxNonce && CompetingTransactionEqualityComparer.SameNonceDomain(bucketState.Tx, otherTx.Transaction))
                {
                    if (otherTx.Nonce == bucketState.TxNonce)
                    {
                        bucketState.IsReplacement = true;
                        return true;
                    }

                    // Another domain runs independently, so its cost is owed either way — and where none can
                    // exist, ascending nonce order means nothing past this entry is owed by a new nonce.
                    if (!bucketState.IsReplacement)
                    {
                        return bucketState.KeyedNoncesEnabled;
                    }
                }

                bool chargedElsewhere = bucketState.UnreservedOnly
                    ? otherTx.PayerAddress is not null
                    : !otherTx.FeeChargedToSender();
                if (chargedElsewhere)
                {
                    return true;
                }

                bucketState.Overflow = otherTx.IsOverflowWhenAddingPricedCostToCumulative(bucketState.CumulativeCost, out bucketState.CumulativeCost);
                return !bucketState.Overflow;
            });

            cumulativeCost = bucket.CumulativeCost;
            return bucket.Overflow;
        }

        /// <summary>Adds what a pooled <paramref name="tx"/> costs the account that pays it, preferring the
        /// figure admission priced over the gas-limit product.</summary>
        /// <remarks>An EIP-8141 frame transaction is priced on its whole gas budget, of which
        /// <see cref="Transaction.GasLimit"/> carries only the frame-gas sum, so the product understates it.</remarks>
        private static bool IsOverflowWhenAddingPricedCostToCumulative(this MempoolTransaction tx, in UInt256 currentCost, out UInt256 cumulativeCost)
            => tx.PayerExposure is { } priced
                ? UInt256.AddOverflow(currentCost, priced, out cumulativeCost)
                : tx.Transaction.IsOverflowWhenAddingTxCostToCumulative(currentCost, out cumulativeCost);

        internal static bool IsOverflowWhenAddingTxCostToCumulative(this Transaction tx, UInt256 currentCost, out UInt256 cumulativeCost)
        {
            bool overflow = false;

            // EIP-8141: max_fee bounds what execution, state and blob gas can cost together.
            if (tx.SupportsFrames)
            {
                return UInt256.AddOverflow(currentCost, tx.MaxFee, out cumulativeCost)
                    | UInt256.AddOverflow(cumulativeCost, (UInt256)tx.Value, out cumulativeCost);
            }

            overflow |= UInt256.MultiplyOverflow((UInt256)tx.MaxFeePerGas, tx.GasLimit, out UInt256 maxTxCost);
            overflow |= UInt256.AddOverflow(currentCost, maxTxCost, out cumulativeCost);
            overflow |= UInt256.AddOverflow(cumulativeCost, (UInt256)tx.Value, out cumulativeCost);

            // EIP-8141: blob fee priced at max_fee_per_blob_gas, an upper bound on the processor's escrow,
            // so mempool affordability never admits a tx the processor cannot charge.
            if (tx.CarriesBlobs)
            {
                overflow |= UInt256.MultiplyOverflow(Eip4844Constants.GasPerBlob, (UInt256)tx.GetBlobCount(), out UInt256 blobGas);
                overflow |= UInt256.MultiplyOverflow(blobGas, tx.MaxFeePerBlobGas ?? UInt256.MaxValue, out UInt256 blobGasCost);
                overflow |= UInt256.AddOverflow(cumulativeCost, blobGasCost, out cumulativeCost);
            }

            return overflow;
        }

        internal static bool IsOverflowInTxCostAndValue(this Transaction tx, out UInt256 txCost)
            => IsOverflowWhenAddingTxCostToCumulative(tx, UInt256.Zero, out txCost);
    }
}
