// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Core;

public interface IBaseFeeCalculator
{
    UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559);
}

public interface ICheckedBaseFeeCalculator : IBaseFeeCalculator
{
    /// <summary>
    /// Outputs the value <see cref="IBaseFeeCalculator.Calculate"/> returns, and returns <see langword="false"/> when the exact base fee
    /// exceeds <see cref="UInt256.MaxValue"/>, so no header can carry it.
    /// </summary>
    bool TryCalculate(BlockHeader parent, IEip1559Spec specFor1559, out UInt256 expectedBaseFee);
}

/// <summary>
/// Calculate <c>BaseFee</c> based on parent <see cref="BlockHeader"/> and <see cref="IEip1559Spec"/>.
/// </summary>
public sealed class DefaultBaseFeeCalculator : ICheckedBaseFeeCalculator
{
    public UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559)
    {
        TryCalculate(parent, specFor1559, out UInt256 expectedBaseFee);
        return expectedBaseFee;
    }

    public bool TryCalculate(BlockHeader parent, IEip1559Spec specFor1559, out UInt256 expectedBaseFee)
    {
        bool fits = true;
        expectedBaseFee = parent.BaseFeePerGas;
        if (specFor1559.IsEip1559Enabled)
        {
            UInt256 parentBaseFee = parent.BaseFeePerGas;
            bool isForkBlockNumber = specFor1559.Eip1559TransitionBlock == parent.Number + 1;
            ulong parentGasTarget = parent.GasLimit / specFor1559.ElasticityMultiplier;
            if (isForkBlockNumber)
                parentGasTarget = parent.GasLimit;

            if (parent.GasUsed == parentGasTarget)
            {
                expectedBaseFee = parent.BaseFeePerGas;
            }
            else if (parentGasTarget == 0 || specFor1559.BaseFeeMaxChangeDenominator.IsZero)
            {
                expectedBaseFee = parentBaseFee;
            }
            else if (parent.GasUsed > parentGasTarget)
            {
                ulong gasDelta = parent.GasUsed - parentGasTarget;
                UInt256 feeDelta = UInt256.Max(
                    ScaleByGasRatio(parentBaseFee, gasDelta, parentGasTarget, specFor1559.BaseFeeMaxChangeDenominator),
                    UInt256.One);
                if (UInt256.AddOverflow(parentBaseFee, feeDelta, out expectedBaseFee))
                {
                    expectedBaseFee = UInt256.MaxValue;
                    fits = false;
                }
            }
            else
            {
                ulong gasDelta = parentGasTarget - parent.GasUsed;
                UInt256 feeDelta = ScaleByGasRatio(parentBaseFee, gasDelta, parentGasTarget, specFor1559.BaseFeeMaxChangeDenominator);
                expectedBaseFee = UInt256.Max(parentBaseFee - feeDelta, 0);
            }

            if (isForkBlockNumber)
            {
                expectedBaseFee = specFor1559.ForkBaseFee;
                fits = true;
            }

            if (specFor1559.Eip1559BaseFeeMinValue.HasValue)
            {
                expectedBaseFee = UInt256.Max(expectedBaseFee, specFor1559.Eip1559BaseFeeMinValue.Value);
            }
        }

        return fits;
    }

    /// <summary>
    /// Returns <c>baseFee * gasDelta // gasTarget // denominator</c> computed over unbounded integers as EIP-1559 defines it,
    /// saturating at <see cref="UInt256.MaxValue"/> when the result does not fit in 256 bits.
    /// </summary>
    private static UInt256 ScaleByGasRatio(in UInt256 baseFee, ulong gasDelta, ulong gasTarget, in UInt256 denominator)
    {
        if (!UInt256.MultiplyOverflow(baseFee, (UInt256)gasDelta, out UInt256 product))
            return product / gasTarget / denominator;

        ulong high = MultiplyWide(baseFee, gasDelta, out UInt256 low);
        DivideWide(ref high, ref low, gasTarget);
        DivideWide(ref high, ref low, denominator);
        return high == 0 ? low : UInt256.MaxValue;
    }

    /// <summary>
    /// Returns the upper 64 bits of the 320-bit product <c>x * y</c> and outputs the lower 256 bits.
    /// </summary>
    private static ulong MultiplyWide(in UInt256 x, ulong y, out UInt256 low)
    {
        UInt128 limb0 = (UInt128)x.u0 * y;
        UInt128 limb1 = (UInt128)x.u1 * y + (ulong)(limb0 >> 64);
        UInt128 limb2 = (UInt128)x.u2 * y + (ulong)(limb1 >> 64);
        UInt128 limb3 = (UInt128)x.u3 * y + (ulong)(limb2 >> 64);
        low = new UInt256((ulong)limb0, (ulong)limb1, (ulong)limb2, (ulong)limb3);
        return (ulong)(limb3 >> 64);
    }

    /// <summary>
    /// Replaces the 320-bit value <c>high:low</c> with its floor quotient by <paramref name="divisor"/> using restoring long division.
    /// </summary>
    private static void DivideWide(ref ulong high, ref UInt256 low, in UInt256 divisor)
    {
        UInt256 remainder = UInt256.Zero;
        for (int i = 0; i < 320; i++)
        {
            bool remainderExceeds256Bits = (remainder.u3 >> 63) != 0;
            remainder = new UInt256(
                (remainder.u0 << 1) | (high >> 63),
                (remainder.u1 << 1) | (remainder.u0 >> 63),
                (remainder.u2 << 1) | (remainder.u1 >> 63),
                (remainder.u3 << 1) | (remainder.u2 >> 63));
            high = (high << 1) | (low.u3 >> 63);
            low = new UInt256(
                low.u0 << 1,
                (low.u1 << 1) | (low.u0 >> 63),
                (low.u2 << 1) | (low.u1 >> 63),
                (low.u3 << 1) | (low.u2 >> 63));

            if (remainderExceeds256Bits || remainder >= divisor)
            {
                UInt256.Subtract(remainder, divisor, out remainder);
                low = new UInt256(low.u0 | 1, low.u1, low.u2, low.u3);
            }
        }
    }
}

public static class BaseFeeCalculator
{
    public static UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559) =>
        specFor1559.BaseFeeCalculator.Calculate(parent, specFor1559);

    /// <inheritdoc cref="ICheckedBaseFeeCalculator.TryCalculate"/>
    public static bool TryCalculate(BlockHeader parent, IEip1559Spec specFor1559, out UInt256 baseFee)
    {
        if (specFor1559.BaseFeeCalculator is ICheckedBaseFeeCalculator calculator)
            return calculator.TryCalculate(parent, specFor1559, out baseFee);

        baseFee = specFor1559.BaseFeeCalculator.Calculate(parent, specFor1559);
        return true;
    }
}
