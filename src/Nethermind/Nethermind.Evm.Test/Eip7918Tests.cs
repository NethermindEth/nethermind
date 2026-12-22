// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
public class Eip7918Tests : VirtualMachineTestsBase
{
    [Test]
    [TestCaseSource(nameof(GenerateTestCases))]
    public void Excess_blob_gas_is_calculated_properly(
        (ulong parentExcessBlobGas, int parentBlobsCount, UInt256 parentBaseFee, ulong expectedExcessBlobGas) testCase,
        IReleaseSpec spec)
    {
        BlockHeader parentHeader = Build.A.BlockHeader
            .WithBlobGasUsed(BlobGasCalculator.CalculateBlobGas(testCase.parentBlobsCount))
            .WithExcessBlobGas(testCase.parentExcessBlobGas)
            .WithBaseFee(testCase.parentBaseFee).TestObject;

        Assert.That(BlobGasCalculator.CalculateExcessBlobGas(parentHeader, spec),
            Is.EqualTo(testCase.expectedExcessBlobGas));
    }

    private static IEnumerable<TestCaseData> GenerateTestCases()
    {
        IReleaseSpec[] specs = [Osaka.Instance];

        foreach (IReleaseSpec spec in specs)
        {
            foreach ((ulong parentExcessBlobGas, int parentBlobsCount, UInt256 parentBaseFee, ulong expectedExcessBlobGas) testCase in ExcessBlobGasTestCaseSource(spec))
            {
                yield return new TestCaseData(testCase, spec)
                    .SetName($"ExcessBlobGasTest_{spec.GetType().Name}_{testCase}");
            }
        }
    }

    private static IEnumerable<(ulong parentExcessBlobGas, int parentBlobsCount, UInt256 parentBaseFee, ulong expectedExcessBlobGas)>
        ExcessBlobGasTestCaseSource(IReleaseSpec spec)
    {
        ulong targetBlobGasPerBlock = spec.GasCosts.TargetBlobGasPerBlock;
        yield return (
            targetBlobGasPerBlock + 1,
            0,
            1_000_000_000,
            targetBlobGasPerBlock + 1);

        int blobsUsed = (int)spec.TargetBlobCount + 1;
        ulong blobGasUsed = (ulong)blobsUsed * Eip4844Constants.GasPerBlob;
        yield return (
            1000,
            blobsUsed,
            1_000_000_000,
            1000 + blobGasUsed / 3);

        yield return (
            targetBlobGasPerBlock,
            (int)spec.TargetBlobCount,
            1_000_000_000,
            4 * targetBlobGasPerBlock / 3);

        // The blob fee fits in 256 bits, but multiplying it by GasPerBlob overflows.
        yield return (888_597_561, 0, (UInt256)63 << 237, 888_597_561 - targetBlobGasPerBlock);
        yield return (888_597_561, 0, UInt256.MaxValue, 888_597_561 - targetBlobGasPerBlock);

        // The reserve floor exceeds 256 bits even though the blob fee is small.
        yield return (targetBlobGasPerBlock + 1, 0, UInt256.One << 243, targetBlobGasPerBlock + 1);

        // Both products overflow; compare correctly on either side of their equality boundary.
        const ulong largeExcessBlobGas = 850_000_000;
        BlobGasCalculator.TryCalculateFeePerBlobGas(largeExcessBlobGas, spec.BlobBaseFeeUpdateFraction, out UInt256 largeBlobFee);
        UInt256 largeBaseFee = largeBlobFee << 4;
        yield return (largeExcessBlobGas, 0, largeBaseFee - UInt256.One, largeExcessBlobGas - targetBlobGasPerBlock);
        yield return (largeExcessBlobGas, 0, largeBaseFee, largeExcessBlobGas - targetBlobGasPerBlock);
        yield return (largeExcessBlobGas, 0, largeBaseFee + UInt256.One, largeExcessBlobGas);

        // target above floor
        yield return (spec.GasCosts.TargetBlobGasPerBlock + 1, 0, 1, 1);

        // boundary cases
        ulong excessBlobGas = 1000;
        BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas);
        UInt256 targetCost = Eip4844Constants.GasPerBlob * feePerBlobGas;
        UInt256 baseFeePerGas = targetCost / Eip7918Constants.BlobBaseCost;

        // at boundary so floor not applied
        yield return (
            excessBlobGas,
            (int)spec.TargetBlobCount,
            (ulong)baseFeePerGas,
            excessBlobGas);

        // below floor
        ulong expectedExcessBlobGas = excessBlobGas + (targetBlobGasPerBlock * (spec.MaxBlobCount - spec.TargetBlobCount) / spec.MaxBlobCount);
        yield return (
            excessBlobGas,
            (int)spec.TargetBlobCount,
            (ulong)baseFeePerGas + 100,
            expectedExcessBlobGas);
    }
}
