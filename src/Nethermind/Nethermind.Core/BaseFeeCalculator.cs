// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Core;

public interface IBaseFeeCalculator
{
    UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559);
}

/// <summary>
/// Calculate <c>BaseFee</c> based on parent <see cref="BlockHeader"/> and <see cref="IEip1559Spec"/>.
/// </summary>
public sealed class DefaultBaseFeeCalculator : IBaseFeeCalculator
{
    public UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559)
    {
        UInt256 expectedBaseFee = parent.BaseFeePerGas;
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
                    expectedBaseFee = UInt256.MaxValue;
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
            }

            if (specFor1559.Eip1559BaseFeeMinValue.HasValue)
            {
                expectedBaseFee = UInt256.Max(expectedBaseFee, specFor1559.Eip1559BaseFeeMinValue.Value);
            }
        }

        return expectedBaseFee;
    }

    /// <summary>
    /// Returns <c>baseFee * gasDelta // gasTarget // denominator</c> computed over unbounded integers as EIP-1559 defines it,
    /// saturating at <see cref="UInt256.MaxValue"/> when the result does not fit in 256 bits.
    /// </summary>
    private static UInt256 ScaleByGasRatio(in UInt256 baseFee, ulong gasDelta, ulong gasTarget, in UInt256 denominator)
    {
        if (!UInt256.MultiplyOverflow(baseFee, (UInt256)gasDelta, out UInt256 product))
            return product / gasTarget / denominator;

        BigInteger scaled = (BigInteger)baseFee * gasDelta / gasTarget / (BigInteger)denominator;
        return scaled > (BigInteger)UInt256.MaxValue ? UInt256.MaxValue : (UInt256)scaled;
    }
}

public static class BaseFeeCalculator
{
    public static UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559) =>
        specFor1559.BaseFeeCalculator.Calculate(parent, specFor1559);
}
