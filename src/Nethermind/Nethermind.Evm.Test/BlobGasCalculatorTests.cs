// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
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
public class BlobGasCalculatorTests
{
    [Test]
    [TestCaseSource(nameof(GenerateTestCases))]
    public void Excess_blob_gas_is_calculated_properly(
        (ulong parentExcessBlobGas, int parentBlobsCount, ulong expectedExcessBlobGas) testCase,
        IReleaseSpec spec,
        bool areBlobsEnabled)
    {
        BlockHeader parentHeader = Build.A.BlockHeader
            .WithBlobGasUsed(BlobGasCalculator.CalculateBlobGas(testCase.parentBlobsCount))
            .WithExcessBlobGas(testCase.parentExcessBlobGas).TestObject;

        Assert.That(BlobGasCalculator.CalculateExcessBlobGas(parentHeader, spec),
            Is.EqualTo(areBlobsEnabled ? testCase.expectedExcessBlobGas : null));
    }

    [TestCaseSource(nameof(BlobGasCostTestCaseSource))]
    public void Blob_base_fee_is_calculated_properly(
        (Transaction tx, ulong excessBlobGas, UInt256 expectedCost) testCase)
    {
        BlockHeader header = Build.A.BlockHeader.WithExcessBlobGas(testCase.excessBlobGas).TestObject;

        bool success = BlobGasCalculator.TryCalculateBlobBaseFee(header, testCase.tx, Eip4844Constants.DefaultBlobGasPriceUpdateFraction, out UInt256 blobBaseFee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.True);
            Assert.That(blobBaseFee, Is.EqualTo(testCase.expectedCost));
        }
    }

    [Test]
    public void Blob_base_fee_may_overflow()
    {
        Transaction tx = Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1000).TestObject;
        BlockHeader header = Build.A.BlockHeader.WithExcessBlobGas(ulong.MaxValue).TestObject;

        bool success = BlobGasCalculator.TryCalculateBlobBaseFee(header, tx, Eip4844Constants.DefaultBlobGasPriceUpdateFraction, out UInt256 blobBaseFee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.False);
            Assert.That(blobBaseFee, Is.EqualTo(UInt256.MaxValue));
        }
    }

    [TestCase(726237415UL, 5007716UL, "961579142937789811928190354833461152738079180509453667782178017")]
    [TestCase(791887424UL, 5007716UL, "474773152999308731349776216010296122492945786420854344166680467195540")]
    [TestCase(888597561UL, 5007716UL, "115792066809685612546282733040189215367557975895581884671338705043003322009923")]
    [TestCase(177UL, 1UL, "74149706136313717636432824801193834870097785191721245871950585387062543475577")]
    [TestCase(888597562UL, 5007716UL, null)]
    [TestCase(178UL, 1UL, null)]
    public void Fee_per_blob_gas_overflows_only_when_the_fee_exceeds_256_bits(ulong excessBlobGas, ulong updateFraction, string? expectedFee)
    {
        bool success = BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, updateFraction, out UInt256 feePerBlobGas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.EqualTo(expectedFee is not null));
            Assert.That(feePerBlobGas, Is.EqualTo(expectedFee is null ? UInt256.MaxValue : UInt256.Parse(expectedFee)));
        }
    }

    [Test]
    public void CalculateBlobGas_counts_blob_carrying_frame_txs_alongside_type3()
    {
        Transaction type3 = Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(2).TestObject;
        Transaction frameWithBlobs = Build.A.Transaction.WithType(TxType.FrameTx).WithBlobVersionedHashes(3).TestObject;
        Transaction frameNoBlobs = Build.A.Transaction.WithType(TxType.FrameTx).TestObject;
        Transaction legacy = Build.A.Transaction.TestObject;

        ulong blobGas = BlobGasCalculator.CalculateBlobGas([type3, frameWithBlobs, frameNoBlobs, legacy]);

        Assert.That(blobGas, Is.EqualTo(BlobGasCalculator.CalculateBlobGas(2 + 3)));
    }

    // Otherwise the receipt reports no blob gas while the block budget still meters it.
    [Test]
    public void GetGasInfo_reports_blob_gas_for_blob_carrying_frame_tx()
    {
        IReleaseSpec spec = Cancun.Instance;
        BlockHeader header = Build.A.BlockHeader.WithExcessBlobGas(0).WithBaseFee(1).TestObject;
        Transaction frameBlobTx = Build.A.Transaction
            .WithType(TxType.FrameTx)
            .WithBlobVersionedHashes(2)
            .WithMaxFeePerBlobGas(1000)
            .TestObject;

        TxGasInfo gasInfo = frameBlobTx.GetGasInfo(spec, header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gasInfo.BlobGasUsed, Is.EqualTo(BlobGasCalculator.CalculateBlobGas(2)));
            Assert.That(gasInfo.BlobGasPrice, Is.Not.Null);
        }
    }

    [Test]
    public void Fee_per_blob_gas_follows_each_input_when_called_back_to_back()
    {
        const ulong excessBlobGas = 10_000_000;
        ulong cancunFraction = Cancun.Instance.BlobBaseFeeUpdateFraction;
        ulong pragueFraction = Prague.Instance.BlobBaseFeeUpdateFraction;

        BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, cancunFraction, out UInt256 cancun);
        BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, pragueFraction, out UInt256 prague);
        BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas + 1_000_000, cancunFraction, out UInt256 cancunHigherExcess);
        BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, cancunFraction, out UInt256 cancunAgain);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prague, Is.Not.EqualTo(cancun));
            Assert.That(cancunHigherExcess, Is.GreaterThan(cancun));
            Assert.That(cancunAgain, Is.EqualTo(cancun));
        }
    }

    [Test]
    public void GetGasInfo_computes_the_fee_per_blob_gas_once_per_block()
    {
        IReleaseSpec spec = Cancun.Instance;
        BlockHeader header = Build.A.BlockHeader.WithExcessBlobGas(0).WithBaseFee(1).TestObject;
        Transaction legacyTx = Build.A.Transaction.TestObject;
        Transaction blobTx = Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1).WithMaxFeePerBlobGas(1000).TestObject;
        UInt256? feePerBlobGas = null;

        legacyTx.GetGasInfo(spec, header, ref feePerBlobGas);
        UInt256? afterLegacy = feePerBlobGas;
        TxGasInfo first = blobTx.GetGasInfo(spec, header, ref feePerBlobGas);
        UInt256? afterBlob = feePerBlobGas;
        feePerBlobGas = 7;
        TxGasInfo second = blobTx.GetGasInfo(spec, header, ref feePerBlobGas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterLegacy, Is.Null);
            Assert.That(first.BlobGasPrice, Is.EqualTo(blobTx.GetGasInfo(spec, header).BlobGasPrice));
            Assert.That(afterBlob, Is.EqualTo(first.BlobGasPrice));
            Assert.That(second.BlobGasPrice, Is.EqualTo((UInt256)7));
        }
    }

    [Test]
    public void Blob_base_fee_requires_excess_blob_gas()
    {
        Transaction tx = Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1).TestObject;
        BlockHeader header = Build.A.BlockHeader.TestObject;

        bool success = BlobGasCalculator.TryCalculateBlobBaseFee(header, tx, Eip4844Constants.DefaultBlobGasPriceUpdateFraction, out UInt256 blobBaseFee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.False);
            Assert.That(blobBaseFee, Is.EqualTo(UInt256.MaxValue));
        }
    }

    private static IEnumerable<TestCaseData> GenerateTestCases()
    {
        (IReleaseSpec Instance, bool)[] specs =
        [
            (Homestead.Instance, false),
            (Frontier.Instance, false),
            (SpuriousDragon.Instance, false),
            (TangerineWhistle.Instance, false),
            (Byzantium.Instance, false),
            (Constantinople.Instance, false),
            (ConstantinopleFix.Instance, false),
            (Istanbul.Instance, false),
            (MuirGlacier.Instance, false),
            (Berlin.Instance, false),
            (GrayGlacier.Instance, false),
            (Shanghai.Instance, false),
            (Cancun.Instance, true),
            (Prague.Instance, true)
        ];

        foreach ((IReleaseSpec spec, bool areBlobsEnabled) in specs)
        {
            foreach ((ulong parentExcessBlobGas, int parentBlobsCount, ulong expectedExcessBlobGas) testCase in ExcessBlobGasTestCaseSource(spec))
            {
                yield return new TestCaseData(testCase, spec, areBlobsEnabled)
                    .SetName($"ExcessBlobGasTest_{spec.GetType().Name}_{testCase}");
            }
        }
    }

    private static IEnumerable<(ulong parentExcessBlobGas, int parentBlobsCount, ulong expectedExcessBlobGas)>
        ExcessBlobGasTestCaseSource(IReleaseSpec spec)
    {
        yield return (0, 0, 0);
        yield return (0, (int)spec.TargetBlobCount - 1, 0);
        yield return (0, (int)spec.TargetBlobCount, 0);
        yield return (100000, (int)spec.TargetBlobCount, 100000);
        yield return (0, (int)spec.TargetBlobCount + 1, Eip4844Constants.GasPerBlob * 1);
        yield return (spec.GasCosts.TargetBlobGasPerBlock, 1, Eip4844Constants.GasPerBlob * 1);
        yield return (spec.GasCosts.TargetBlobGasPerBlock, 0, 0);
        yield return (spec.GasCosts.TargetBlobGasPerBlock, 2, Eip4844Constants.GasPerBlob * 2);
        yield return (spec.GasCosts.MaxBlobGasPerBlock, 1, (spec.MaxBlobCount + 1 - spec.TargetBlobCount) * Eip4844Constants.GasPerBlob);
        yield return (1, (int)spec.TargetBlobCount, 1);
        yield return (
            spec.GasCosts.MaxBlobGasPerBlock,
            (int)spec.MaxBlobCount,
            (spec.MaxBlobCount * 2 - spec.TargetBlobCount) * Eip4844Constants.GasPerBlob
        );
    }

    public static IEnumerable<(Transaction tx, ulong excessBlobGas, UInt256 expectedCost)> BlobGasCostTestCaseSource()
    {
        yield return (Build.A.Transaction.TestObject, 0, 0);
        yield return (Build.A.Transaction.TestObject, 1000, 0);
        yield return (Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(0).TestObject, 1000, 0);
        yield return (Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1).TestObject, 0, 131072);
        yield return (Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1).TestObject, 10000000, 2490368);
        yield return (Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1000).TestObject, 0, 131072000);
        yield return (Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1000).TestObject, 10000000, 2490368000);
    }

    [TestCaseSource(nameof(TryCalculateBlobMaxFeeCases))]
    public void TryCalculateBlobMaxFee_computes_correctly((int blobCount, UInt256 maxFeePerBlobGas, bool expectedResult, UInt256 expectedFee) testCase)
    {
        bool result = BlobGasCalculator.TryCalculateBlobMaxFee(testCase.blobCount, testCase.maxFeePerBlobGas, out UInt256 blobFee);
        Assert.That(result, Is.EqualTo(testCase.expectedResult));
        if (testCase.expectedResult)
            Assert.That(blobFee, Is.EqualTo(testCase.expectedFee));
    }

    private static IEnumerable<(int, UInt256, bool, UInt256)> TryCalculateBlobMaxFeeCases()
    {
        yield return (1, (UInt256)1, true, (UInt256)Eip4844Constants.GasPerBlob);
        yield return (6, (UInt256)1_000_000_000, true, (UInt256)(6 * Eip4844Constants.GasPerBlob * 1_000_000_000));
        yield return (1, (UInt256)ulong.MaxValue, true, (UInt256)Eip4844Constants.GasPerBlob * ulong.MaxValue);
        yield return (1_000_000, UInt256.MaxValue, false, UInt256.Zero);
    }

    [TestCaseSource(nameof(TrySubtractBlobFeeCases))]
    public void TrySubtractBlobFee_computes_correctly((IReleaseSpec spec, Transaction tx, UInt256 available, bool expectedResult, UInt256 expectedAvailable) testCase)
    {
        UInt256 left = testCase.available;
        bool result = BlobGasCalculator.TrySubtractBlobFee(testCase.spec, testCase.tx, ref left);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(testCase.expectedResult));
            Assert.That(left, Is.EqualTo(testCase.expectedAvailable));
        }
    }

    private static IEnumerable<(IReleaseSpec, Transaction, UInt256, bool, UInt256)> TrySubtractBlobFeeCases()
    {
        UInt256 plenty = 1_000_000_000_000_000;
        UInt256 fee1 = (UInt256)Eip4844Constants.GasPerBlob * 1_000_000_000;
        Transaction blobTx = Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1).WithMaxFeePerBlobGas(1_000_000_000).TestObject;
        Transaction noHashTx = Build.A.Transaction.TestObject;
        Transaction overflowTx = Build.A.Transaction.WithType(TxType.Blob).WithBlobVersionedHashes(1_000_000).WithMaxFeePerBlobGas(UInt256.MaxValue).TestObject;

        yield return (Shanghai.Instance, blobTx, (UInt256)100, true, (UInt256)100);
        yield return (Cancun.Instance, noHashTx, plenty, true, plenty);
        yield return (Cancun.Instance, blobTx, plenty, true, plenty - fee1);
        yield return (Cancun.Instance, blobTx, fee1, true, UInt256.Zero);
        yield return (Cancun.Instance, blobTx, fee1 - 1, false, fee1 - 1);
        yield return (Cancun.Instance, overflowTx, plenty, false, plenty);
    }
}
