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
                    FeeDelta(parentBaseFee, gasDelta, parentGasTarget, specFor1559.BaseFeeMaxChangeDenominator),
                    UInt256.One);
                expectedBaseFee = parentBaseFee + feeDelta;
            }
            else
            {
                ulong gasDelta = parentGasTarget - parent.GasUsed;
                UInt256 feeDelta = FeeDelta(parentBaseFee, gasDelta, parentGasTarget, specFor1559.BaseFeeMaxChangeDenominator);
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

    /// <summary><paramref name="value"/> * <paramref name="gasDelta"/> / <paramref name="gasTarget"/> / <paramref name="denominator"/>.</summary>
    /// <remarks>
    /// Only a base fee set by an <c>eth_simulateV1</c> override can make the product exceed 256 bits. Then the numerator
    /// stays wide through both divisions, since gasDelta / gasTarget can exceed 1 when the elasticity is above 2.
    /// </remarks>
    private static UInt256 FeeDelta(in UInt256 value, ulong gasDelta, ulong gasTarget, in UInt256 denominator)
    {
        if (!UInt256.MultiplyOverflow(value, gasDelta, out UInt256 product))
            return product / gasTarget / denominator;

        BigInteger feeDelta = (BigInteger)value * gasDelta / gasTarget / (BigInteger)denominator;
        return feeDelta > (BigInteger)UInt256.MaxValue ? UInt256.MaxValue : (UInt256)feeDelta;
    }
}

public static class BaseFeeCalculator
{
    public static UInt256 Calculate(BlockHeader parent, IEip1559Spec specFor1559) =>
        specFor1559.BaseFeeCalculator.Calculate(parent, specFor1559);
}
