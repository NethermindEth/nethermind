// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Evm;

public static class BlobGasCalculator
{
    /// <summary>
    /// Tries to compute the total blob fee: <c>blobCount × GAS_PER_BLOB × maxFeePerBlobGas</c>.
    /// </summary>
    /// <returns><see langword="false"/> if the multiplication overflows; otherwise <see langword="true"/>.</returns>
    public static bool TryCalculateBlobMaxFee(int blobCount, UInt256 maxFeePerBlobGas, out UInt256 blobFee) =>
        TryCalculateBlobMaxFee((ulong)blobCount, maxFeePerBlobGas, out blobFee);

    public static bool TryCalculateBlobMaxFee(ulong blobCount, UInt256 maxFeePerBlobGas, out UInt256 blobFee) =>
        !UInt256.MultiplyOverflow((UInt256)blobCount * (UInt256)Eip4844Constants.GasPerBlob, maxFeePerBlobGas, out blobFee);

    public static bool TrySubtractBlobFee(IReleaseSpec spec, Transaction tx, ref UInt256 available)
    {
        if (!spec.IsEip4844Enabled || tx.BlobVersionedHashes?.Length is not > 0)
            return true;

        if (!TryCalculateBlobMaxFee((ulong)tx.BlobVersionedHashes.Length, tx.MaxFeePerBlobGas ?? UInt256.Zero, out UInt256 blobFee)
            || blobFee > available)
            return false;

        available -= blobFee;
        return true;
    }

    public static ulong CalculateBlobGas(int blobCount) =>
        CalculateBlobGas((ulong)blobCount);

    public static ulong CalculateBlobGas(ulong blobCount) =>
        blobCount * Eip4844Constants.GasPerBlob;

    public static ulong CalculateBlobGas(Transaction transaction) =>
        CalculateBlobGas(transaction.GetBlobCount());

    public static ulong CalculateBlobGas(Transaction[] transactions)
    {
        ulong blobCount = 0UL;
        foreach (Transaction tx in transactions)
        {
            // EIP-8141: count from blob hashes, not the type-3-only SupportsBlobs, so blob-carrying frame txs also count.
            blobCount += (ulong)tx.GetBlobCount();
        }

        return CalculateBlobGas(blobCount);
    }

    public static bool TryCalculateBlobBaseFee(BlockHeader header, Transaction transaction, ulong blobGasPriceUpdateFraction, out UInt256 blobBaseFee)
    {
        if (!TryCalculateFeePerBlobGas(header, blobGasPriceUpdateFraction, out UInt256 feePerBlobGas))
        {
            blobBaseFee = UInt256.MaxValue;
            return false;
        }
        return !UInt256.MultiplyOverflow(CalculateBlobGas(transaction), feePerBlobGas, out blobBaseFee);
    }

    public static bool TryCalculateFeePerBlobGas(BlockHeader header, ulong blobGasPriceUpdateFraction, out UInt256 feePerBlobGas)
    {
        feePerBlobGas = UInt256.MaxValue;
        return header.ExcessBlobGas is not null
            && TryCalculateFeePerBlobGas(header.ExcessBlobGas.Value, blobGasPriceUpdateFraction, out feePerBlobGas);
    }

    private static FeePerBlobGasMemo? _lastFeePerBlobGas;

    public static bool TryCalculateFeePerBlobGas(ulong excessBlobGas, ulong blobGasPriceUpdateFraction, out UInt256 feePerBlobGas)
    {
        UInt256 minBlobGasPrice = Eip4844Constants.MinBlobGasPrice;
        FeePerBlobGasMemo? last = Volatile.Read(ref _lastFeePerBlobGas);
        if (last is not null && last.Matches(excessBlobGas, blobGasPriceUpdateFraction, in minBlobGasPrice))
        {
            feePerBlobGas = last.FeePerBlobGas;
            return last.Success;
        }

        bool success = CalculateFeePerBlobGas(excessBlobGas, blobGasPriceUpdateFraction, in minBlobGasPrice, out feePerBlobGas);
        Volatile.Write(ref _lastFeePerBlobGas, new FeePerBlobGasMemo(excessBlobGas, blobGasPriceUpdateFraction, minBlobGasPrice, feePerBlobGas, success));
        return success;
    }

    private sealed class FeePerBlobGasMemo(ulong excessBlobGas, ulong updateFraction, UInt256 minBlobGasPrice, UInt256 feePerBlobGas, bool success)
    {
        public readonly UInt256 FeePerBlobGas = feePerBlobGas;
        public readonly bool Success = success;

        public bool Matches(ulong excess, ulong fraction, in UInt256 minPrice) =>
            excess == excessBlobGas && fraction == updateFraction && minPrice == minBlobGasPrice;
    }

    private static bool CalculateFeePerBlobGas(ulong excessBlobGas, ulong blobGasPriceUpdateFraction, in UInt256 minBlobGasPrice, out UInt256 feePerBlobGas)
    {
        static bool FakeExponentialOverflow(UInt256 factor, UInt256 num, UInt256 denominator, out UInt256 feePerBlobGas)
        {
            UInt256 accumulator;
            if (factor == UInt256.One)
            {
                // Skip expensive 256bit multiplication if factor is 1
                accumulator = denominator;
            }
            else if (UInt256.MultiplyOverflow(factor, denominator, out accumulator))
            {
                return FakeExponentialOverflowExact(factor, num, denominator, out feePerBlobGas);
            }

            UInt256 output = default;
            for (ulong i = 1; !accumulator.IsZero; i++)
            {
                if (UInt256.AddOverflow(output, accumulator, out output))
                {
                    return FakeExponentialOverflowExact(factor, num, denominator, out feePerBlobGas);
                }

                if (UInt256.MultiplyOverflow(accumulator, num, out UInt256 updatedAccumulator))
                {
                    return FakeExponentialOverflowExact(factor, num, denominator, out feePerBlobGas);
                }

                if (UInt256.MultiplyOverflow(i, denominator, out UInt256 multipliedDenominator))
                {
                    return FakeExponentialOverflowExact(factor, num, denominator, out feePerBlobGas);
                }

                accumulator = multipliedDenominator.IsZero ? default : updatedAccumulator / multipliedDenominator;
            }

            feePerBlobGas = denominator.IsZero ? default : output / denominator;
            return false;
        }

        UInt256 denominator = blobGasPriceUpdateFraction;
        return !FakeExponentialOverflow(minBlobGasPrice, excessBlobGas, denominator, out feePerBlobGas);
    }

    /// <summary>
    /// Evaluates EIP-4844 <c>fake_exponential</c> exactly, reporting overflow only when the fee itself is at least 2^256.
    /// </summary>
    /// <remarks>
    /// The 256-bit loop can overflow in an intermediate while the final fee still fits, so it falls back here.
    /// Each accumulator term is kept as <c>denominator * quotient + remainder</c> with <c>remainder &lt; denominator</c>,
    /// and the fee is the sum of the quotients plus the sum of the remainders divided by <c>denominator</c>. Every
    /// intermediate then stays below 2^256 while the fee fits, given that <paramref name="num"/> and
    /// <paramref name="denominator"/> fit in 64 bits, as the excess blob gas and update fraction do.
    /// </remarks>
    /// <returns><see langword="true"/> if the fee does not fit in 256 bits.</returns>
    private static bool FakeExponentialOverflowExact(in UInt256 factor, in UInt256 num, in UInt256 denominator, out UInt256 feePerBlobGas)
    {
        feePerBlobGas = UInt256.MaxValue;
        if (denominator.IsZero)
        {
            feePerBlobGas = default;
            return false;
        }

        UInt256 quotient = factor;
        UInt256 remainder = default;
        UInt256 quotientSum = default;
        UInt256 remainderSum = default;
        for (ulong i = 1; !quotient.IsZero || !remainder.IsZero; i++)
        {
            if (AddOverflowExact(quotientSum, quotient, out quotientSum))
            {
                return true;
            }

            _ = AddOverflowExact(remainderSum, remainder, out remainderSum);

            // The next term is floor((denominator * quotient + remainder) * num / (denominator * i)).
            UInt256 divisor = denominator * i;
            UInt256 carry = remainder * num / denominator;
            UInt256.Divide(quotient, divisor, out UInt256 high);
            UInt256 low = quotient - high * divisor;
            if (UInt256.MultiplyOverflow(high, num, out UInt256 nextQuotient))
            {
                return true;
            }

            _ = AddOverflowExact(low * num, carry, out UInt256 rest);
            if (AddOverflowExact(nextQuotient, rest / divisor, out nextQuotient))
            {
                return true;
            }

            remainder = rest % divisor / i;
            quotient = nextQuotient;
        }

        if (AddOverflowExact(quotientSum, remainderSum / denominator, out feePerBlobGas))
        {
            feePerBlobGas = UInt256.MaxValue;
            return true;
        }

        return false;
    }

    // Share the wide addition code across the exact fallback to keep native guest code size bounded.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AddOverflowExact(in UInt256 left, in UInt256 right, out UInt256 result) =>
        UInt256.AddOverflow(in left, in right, out result);

    public static ulong? CalculateExcessBlobGas(BlockHeader? parentBlockHeader, IReleaseSpec releaseSpec)
    {
        if (!releaseSpec.IsEip4844Enabled)
        {
            return null;
        }

        if (parentBlockHeader is null)
        {
            return 0;
        }

        ulong excessBlobGas = parentBlockHeader.ExcessBlobGas ?? 0;
        ulong blobGasUsed = parentBlockHeader.BlobGasUsed ?? 0;
        ulong parentBlobGas = excessBlobGas + blobGasUsed;
        ulong targetBlobGasPerBlock = releaseSpec.GasCosts.TargetBlobGasPerBlock;

        if (parentBlobGas < targetBlobGasPerBlock)
        {
            return 0;
        }

        if (releaseSpec.IsEip7918Enabled)
        {
            TryCalculateFeePerBlobGas(parentBlockHeader, releaseSpec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas);
            // Cancel the common factor before comparing to avoid overflow in either original product.
            if (!UInt256.MultiplyOverflow(feePerBlobGas, Eip4844Constants.GasPerBlob / Eip7918Constants.BlobBaseCost, out UInt256 scaledBlobFee)
                && parentBlockHeader.BaseFeePerGas > scaledBlobFee)
            {
                ulong target = releaseSpec.TargetBlobCount;
                ulong max = releaseSpec.MaxBlobCount;
                return excessBlobGas + (blobGasUsed * (max - target) / max);
            }
        }

        return parentBlobGas - targetBlobGasPerBlock;
    }
}
