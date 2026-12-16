// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Core.Test;

[TestFixture]
public class BlockHeaderTests
{
    /// <summary>
    /// Guards the hand-maintained roster in <see cref="BlockHeader.CloneForProcessing"/>: every settable
    /// member must be carried into the clone except execution outputs the processor recomputes.
    /// </summary>
    [Test]
    public void CloneForProcessing_carries_every_consensus_input()
    {
        BlockHeader src = new(
            Keccak.Compute("parent"), Keccak.Compute("uncles"), Address.Zero, 1, 2, 3, 4, [5]);
        BlockHeaderMembers.FillWithDistinctValues(src);

        BlockHeader clone = src.CloneForProcessing();

        BlockHeaderMembers.AssertCarriesAllMembers(src, clone,
            nameof(BlockHeader.StateRoot), nameof(BlockHeader.GasUsed), nameof(BlockHeader.GasUsedPerDimension), nameof(BlockHeader.Bloom));
    }

    /// <summary>A header cloned and re-costed for a call must not keep dimensions that contradict its gas.</summary>
    [Test]
    public void Assigning_gas_used_drops_the_per_dimension_totals()
    {
        BlockHeader header = new(
            Keccak.Compute("parent"), Keccak.Compute("uncles"), Address.Zero, 1, 2, 3, 4, [5])
        {
            GasUsed = 513_317,
            GasUsedPerDimension = (513_317, 97_920)
        };

        BlockHeader clone = header.Clone();
        clone.GasUsed = 0;

        Assert.That(clone.GasUsedPerDimension, Is.Null);
    }

    [Test]
    public void Clone_shares_the_bloom_and_fills_a_missing_one([Values] bool hasBloom)
    {
        BlockHeader header = new(
            Keccak.Compute("parent"), Keccak.Compute("uncles"), Address.Zero, 1, 2, 3, 4, [5])
        {
            Bloom = hasBloom ? new Bloom([Build.A.LogEntry.WithAddress(TestItem.AddressA).TestObject]) : null
        };

        BlockHeader clone = header.Clone();

        if (hasBloom)
            Assert.That(clone.Bloom, Is.SameAs(header.Bloom));
        else
            Assert.That(clone.Bloom, Is.EqualTo(Bloom.Empty).And.Not.SameAs(Bloom.Empty));
    }

    [Test]
    public void Hash_as_expected()
    {
        BlockHeader header = new()
        {
            Bloom = new Bloom(Bytes.FromHexString("0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")),
            Beneficiary = new Address("0x8888f1f195afa192cfee860698584c030f4c9db1"),
            Difficulty = Bytes.FromHexString("0x020000").ToUInt256(),
            ExtraData = [],
            GasLimit = 0x2fefbaUL,
            GasUsed = 0x5208UL,
            MixHash = new Hash256(Bytes.FromHexString("0x00be1f287e0911ea2f070b3650a1a0346535895b6c919d7e992a0c255a83fc8b")),
            Nonce = 0xa0ddc06c6d7b9f48UL,
            Number = 0x01UL,
            ParentHash = new Hash256(Bytes.FromHexString("0x5a39ed1020c04d4d84539975b893a4e7c53eab6c2965db8bc3468093a31bc5ae")),
            ReceiptsRoot = new Hash256(Bytes.FromHexString("0x056b23fbba480696b65fe5a59b8f2148a1299103c4f57df839233af2cf4ca2d2")),
            StateRoot = new Hash256(Bytes.FromHexString("0x5c2e5a51a79da58791cdfe572bcfa3dfe9c860bf7fad7d9738a1aace56ef9332")),
            Timestamp = 0x59d79f18UL,
            TxRoot = new Hash256(Bytes.FromHexString("0x5c9151c2413d1cd25c51ffb4ac38948acc1359bf08c6b49f283660e9bcf0f516")),
            UnclesHash = new Hash256(Bytes.FromHexString("0x1dcc4de8dec75d7aab85b567b6ccd41ad312451b948a7413f0a142fd40d49347"))
        };

        Assert.That(header.CalculateHash(), Is.EqualTo(new Hash256(Bytes.FromHexString("0x19a24085f6b1fb174aee0463264cc7163a7ffa165af04d3f40431ab3c3b08b98"))));
    }

    [Test]
    public void Hash_as_expected_2()
    {
        BlockHeader header = new()
        {
            Bloom = new Bloom(
            Bytes.FromHexString("0x00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000")),
            Beneficiary = new Address("0x8888f1f195afa192cfee860698584c030f4c9db1"),
            Difficulty = Bytes.FromHexString("0x020080").ToUInt256(),
            ExtraData = [],
            GasLimit = 0x2fefbaUL,
            GasUsed = 0x5208UL,
            MixHash = new Hash256(Bytes.FromHexString("0x615bbf44eb133eab3cb24d5766ae9617d9e45ee00e7a5667db30672b47d22149")),
            Nonce = 0x4c4f3d3e055cb264UL,
            Number = 0x03UL,
            ParentHash = new Hash256(Bytes.FromHexString("0xde1457da701ef916533750d46c124e9ae50b974410bd590fbcf4c935a4d19465")),
            ReceiptsRoot = new Hash256(Bytes.FromHexString("0x056b23fbba480696b65fe5a59b8f2148a1299103c4f57df839233af2cf4ca2d2")),
            StateRoot = new Hash256(Bytes.FromHexString("0xfb4084a7f8b57e370fefe24a3da3aaea6c4dd8b6f6251916c32440336035160b")),
            Timestamp = 0x59d79f1cUL,
            TxRoot = new Hash256(Bytes.FromHexString("0x1722b8a91bfc4f5614ce36ee77c7cce6620ab4af36d3c54baa66d7dbeb7bce1a")),
            UnclesHash = new Hash256(Bytes.FromHexString("0xe676a42c388d2d24bb2927605d5d5d82fba50fb60d74d44b1cd7d1c4e4eee3c0"))
        };
        header.Hash = header.CalculateHash();

        Assert.That(header.Hash, Is.EqualTo(new Hash256(Bytes.FromHexString("0x1423c2875714c31049cacfea8450f66a73ecbd61d7a6ab13089406a491aa9fc2"))));
    }

    [Test]
    public void Author()
    {
        Address author = new("0x05a56e2d52c817161883f50c441c3228cfe54d9f");

        BlockHeader header = new()
        {
            Beneficiary = author
        };

        Assert.That(header.GasBeneficiary, Is.EqualTo(author));
    }

    [Test]
    public void CreateSimulatedChild_should_use_explicit_header_defaults()
    {
        BlockHeader parent = new(
            TestItem.KeccakA,
            Keccak.Zero,
            TestItem.AddressA,
            UInt256.One,
            1,
            30_000_000,
            100,
            [1, 2, 3],
            blobGasUsed: 1,
            excessBlobGas: 2,
            parentBeaconBlockRoot: TestItem.KeccakC,
            requestsHash: TestItem.KeccakD,
            slotNumber: 3)
        {
            Author = TestItem.AddressB,
            StateRoot = TestItem.KeccakB,
            TxRoot = TestItem.KeccakB,
            ReceiptsRoot = TestItem.KeccakB,
            Bloom = Bloom.Empty,
            GasUsed = 1,
            MixHash = TestItem.KeccakB,
            Nonce = 1,
            Hash = TestItem.KeccakB,
            TotalDifficulty = UInt256.One,
            BaseFeePerGas = 2,
            WithdrawalsRoot = TestItem.KeccakB,
            BlockAccessListHash = TestItem.KeccakB,
            IsPostMerge = true
        };

        BlockHeader child = parent.CreateSimulatedChild(112);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(child, Is.TypeOf<BlockHeader>());
            Assert.That(child.ParentHash, Is.EqualTo(parent.Hash!));
            Assert.That(child.UnclesHash, Is.EqualTo(Keccak.OfAnEmptySequenceRlp));
            Assert.That(child.Beneficiary, Is.EqualTo(parent.Beneficiary!));
            Assert.That(child.Difficulty, Is.EqualTo(UInt256.Zero));
            Assert.That(child.Number, Is.EqualTo(parent.Number + 1));
            Assert.That(child.GasLimit, Is.EqualTo(parent.GasLimit));
            Assert.That(child.Timestamp, Is.EqualTo(112));
            Assert.That(child.ExtraData, Is.Empty);
            Assert.That(child.MixHash, Is.EqualTo(Hash256.Zero));
            Assert.That(child.RequestsHash, Is.EqualTo(parent.RequestsHash!));
            Assert.That(child.Hash, Is.Null);
            Assert.That(child.Bloom, Is.Null);
            Assert.That(child.StateRoot, Is.Null);
            Assert.That(child.TxRoot, Is.Null);
            Assert.That(child.ReceiptsRoot, Is.Null);
            Assert.That(child.BlobGasUsed, Is.Null);
            Assert.That(child.ExcessBlobGas, Is.Null);
            Assert.That(child.ParentBeaconBlockRoot, Is.Null);
            Assert.That(child.SlotNumber, Is.EqualTo(parent.SlotNumber + 1));
        }
    }

    [Test]
    public void CreateSimulatedChild_should_leave_slot_number_unset_for_a_parent_without_one()
    {
        BlockHeader parent = Build.A.BlockHeader.WithSlotNumber(null).TestObject;

        Assert.That(parent.CreateSimulatedChild(112).SlotNumber, Is.Null);
    }

    [Test]
    public void Eip_1559_CalculateBaseFee_should_returns_zero_when_eip1559_not_enabled()
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.IsEip1559Enabled.Returns(false);

        BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
        blockHeader.Number = 2001;
        blockHeader.GasLimit = 100;
        UInt256 baseFee = BaseFeeCalculator.Calculate(blockHeader, releaseSpec);
        Assert.That(baseFee, Is.EqualTo(UInt256.Zero));
    }

    [TestCase(100, 100, 88, 0UL)]
    [TestCase(100, 300, 267, 10UL)]
    [TestCase(500, 200, 185, 200UL)]
    [TestCase(500, 0, 0, 200UL)]
    [TestCase(21, 23, 23, 21UL)]
    [TestCase(21, 23, 61, 300UL)]
    [TestCase(500, 0, 10, 200UL, 10)]
    [TestCase(100, 100, 88, 0UL, 80)]
    [TestCase(100, 100, 110, 0UL, 110)]
    public void Eip_1559_CalculateBaseFee(long gasTarget, long baseFee, long expectedBaseFee, ulong gasUsed, long? minimalBaseFee = null)
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.BaseFeeCalculator.Returns(new DefaultBaseFeeCalculator());
        releaseSpec.IsEip1559Enabled.Returns(true);
        releaseSpec.Eip1559BaseFeeMinValue.Returns((UInt256?)minimalBaseFee);
        releaseSpec.ForkBaseFee.Returns(Eip1559Constants.DefaultForkBaseFee);
        releaseSpec.BaseFeeMaxChangeDenominator.Returns(Eip1559Constants.DefaultBaseFeeMaxChangeDenominator);
        releaseSpec.ElasticityMultiplier.Returns(Eip1559Constants.DefaultElasticityMultiplier);

        BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
        blockHeader.Number = 2001;
        blockHeader.GasLimit = (ulong)gasTarget * Eip1559Constants.DefaultElasticityMultiplier;
        blockHeader.BaseFeePerGas = (UInt256)baseFee;
        blockHeader.GasUsed = gasUsed;
        UInt256 actualBaseFee = BaseFeeCalculator.Calculate(blockHeader, releaseSpec);
        Assert.That(actualBaseFee, Is.EqualTo((UInt256)expectedBaseFee));
    }

    [TestCase(250, 2UL, 0UL, false)]
    [TestCase(250, 2UL, 10_000_000UL, false)]
    [TestCase(250, 2UL, 30_000_000UL, true)]
    [TestCase(250, 2UL, 20_000_000UL, true)]
    [TestCase(255, 3UL, 45_000_000UL, true)]
    [TestCase(254, 6UL, 90_000_000UL, true)]
    [TestCase(255, 6UL, 0UL, false)]
    [TestCase(255, 10UL, 150_000_000UL, true)]
    [TestCase(255, 20UL, 285_000_000UL, true)]
    [TestCase(255, 3UL, 0UL, false, true)]
    [TestCase(254, 6UL, 90_000_000UL, true, true)]
    public void Eip_1559_CalculateBaseFee_matches_unbounded_formula_for_large_base_fee(int baseFeeExponent, ulong elasticityMultiplier, ulong gasUsed, bool increases, bool setLowerBits = false)
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.BaseFeeCalculator.Returns(new DefaultBaseFeeCalculator());
        releaseSpec.IsEip1559Enabled.Returns(true);
        releaseSpec.ForkBaseFee.Returns(Eip1559Constants.DefaultForkBaseFee);
        releaseSpec.BaseFeeMaxChangeDenominator.Returns(Eip1559Constants.DefaultBaseFeeMaxChangeDenominator);
        releaseSpec.ElasticityMultiplier.Returns(elasticityMultiplier);

        const ulong gasTarget = 15_000_000;
        UInt256 highBit = UInt256.One << baseFeeExponent;
        UInt256 parentBaseFee = setLowerBits ? highBit | (highBit - UInt256.One) : highBit;
        BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
        blockHeader.Number = 2001;
        blockHeader.GasLimit = gasTarget * elasticityMultiplier;
        blockHeader.BaseFeePerGas = parentBaseFee;
        blockHeader.GasUsed = gasUsed;

        BigInteger gasDelta = increases ? gasUsed - gasTarget : gasTarget - gasUsed;
        BigInteger feeDelta = (BigInteger)parentBaseFee * gasDelta / gasTarget / (BigInteger)Eip1559Constants.DefaultBaseFeeMaxChangeDenominator;
        BigInteger unbounded = increases ? (BigInteger)parentBaseFee + feeDelta : (BigInteger)parentBaseFee - feeDelta;
        UInt256 expected = unbounded > (BigInteger)UInt256.MaxValue ? UInt256.MaxValue : (UInt256)unbounded;

        Assert.That(BaseFeeCalculator.Calculate(blockHeader, releaseSpec), Is.EqualTo(expected));
    }

    [Test]
    public void Eip_1559_CalculateBaseFee_divides_a_full_block_by_a_denominator_above_2_255()
    {
        UInt256 parentBaseFee = UInt256.One << 255;
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.BaseFeeCalculator.Returns(new DefaultBaseFeeCalculator());
        releaseSpec.IsEip1559Enabled.Returns(true);
        releaseSpec.ForkBaseFee.Returns(Eip1559Constants.DefaultForkBaseFee);
        releaseSpec.BaseFeeMaxChangeDenominator.Returns(parentBaseFee + UInt256.One);
        releaseSpec.ElasticityMultiplier.Returns(5UL);

        BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
        blockHeader.Number = 2001;
        blockHeader.GasLimit = 75_000_000;
        blockHeader.GasUsed = 75_000_000;
        blockHeader.BaseFeePerGas = parentBaseFee;

        Assert.That(BaseFeeCalculator.Calculate(blockHeader, releaseSpec), Is.EqualTo(parentBaseFee + 3));
    }

    [TestCase(1, true)]
    [TestCase(0, false)]
    public void Eip_1559_TryCalculateBaseFee_fails_only_when_the_increase_passes_max_value(int parentBelowMaxValue, bool fits)
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.BaseFeeCalculator.Returns(new DefaultBaseFeeCalculator());
        releaseSpec.IsEip1559Enabled.Returns(true);
        releaseSpec.ForkBaseFee.Returns(Eip1559Constants.DefaultForkBaseFee);
        releaseSpec.BaseFeeMaxChangeDenominator.Returns(UInt256.MaxValue);
        releaseSpec.ElasticityMultiplier.Returns(Eip1559Constants.DefaultElasticityMultiplier);

        BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
        blockHeader.Number = 2001;
        blockHeader.GasLimit = 30_000_000;
        blockHeader.GasUsed = 15_000_001;
        blockHeader.BaseFeePerGas = UInt256.MaxValue - (UInt256)parentBelowMaxValue;

        bool result = BaseFeeCalculator.TryCalculate(blockHeader, releaseSpec, out UInt256 baseFee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(fits));
            Assert.That(baseFee, Is.EqualTo(UInt256.MaxValue));
        }
    }

    [Test]
    public void Eip_1559_TryCalculateBaseFee_uses_any_checked_calculator()
    {
        ICheckedBaseFeeCalculator calculator = Substitute.For<ICheckedBaseFeeCalculator>();
        calculator.TryCalculate(Arg.Any<BlockHeader>(), Arg.Any<IEip1559Spec>(), out Arg.Any<UInt256>()).Returns(false);
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.BaseFeeCalculator.Returns(calculator);

        Assert.That(BaseFeeCalculator.TryCalculate(Build.A.BlockHeader.TestObject, releaseSpec, out _), Is.False);
    }

    [TestCaseSource(nameof(HasBodyTestSource))]
    public void Should_have_empty_body_as_expected((BlockHeader Header, bool HasBody) fixture) =>
        Assert.That(fixture.Header.HasBody, Is.EqualTo(fixture.HasBody));

    public class BaseFeeTestCases
    {
        public int ParentBaseFee { get; set; }
        public ulong ParentGasUsed { get; set; }
        public ulong ParentTargetGasUsed { get; set; }
        public int ExpectedBaseFee { get; set; }
    }

    [TestCaseSource(nameof(Eip1559BaseFeeTestSource))]
    public void Eip_1559_CalculateBaseFee_shared_test_cases((BaseFeeTestCases Info, string Description) testCase)
    {
        IReleaseSpec releaseSpec = ReleaseSpecSubstitute.Create();
        releaseSpec.IsEip1559Enabled.Returns(true);
        releaseSpec.ForkBaseFee.Returns(Eip1559Constants.DefaultForkBaseFee);
        releaseSpec.BaseFeeMaxChangeDenominator.Returns(Eip1559Constants.DefaultBaseFeeMaxChangeDenominator);
        releaseSpec.ElasticityMultiplier.Returns(Eip1559Constants.DefaultElasticityMultiplier);

        BlockHeader blockHeader = Build.A.BlockHeader.TestObject;
        blockHeader.Number = 2001;
        blockHeader.GasLimit = testCase.Info.ParentTargetGasUsed * Eip1559Constants.DefaultElasticityMultiplier;
        blockHeader.BaseFeePerGas = (UInt256)testCase.Info.ParentBaseFee;
        blockHeader.GasUsed = testCase.Info.ParentGasUsed;
        UInt256 actualBaseFee = BaseFeeCalculator.Calculate(blockHeader, releaseSpec);
        Assert.That(actualBaseFee, Is.EqualTo((UInt256)testCase.Info.ExpectedBaseFee), testCase.Description);
    }

    private static IEnumerable<(BaseFeeTestCases, string)> Eip1559BaseFeeTestSource()
    {
        string testCases = File.ReadAllText("TestFiles/BaseFeeTestCases.json");
        BaseFeeTestCases[] deserializedTestCases = JsonSerializer.Deserialize<BaseFeeTestCases[]>(testCases) ?? [];

        for (int i = 0; i < deserializedTestCases.Length; ++i)
        {
            yield return (deserializedTestCases[i], $"Test case number {i}");
        }
    }

    private static IEnumerable<(BlockHeader, bool)> HasBodyTestSource() =>
        new[]
        {
            (new BlockHeader(), false),

            (new BlockHeader
            {
                TxRoot = Keccak.EmptyTreeHash,
                UnclesHash = Keccak.OfAnEmptySequenceRlp,
                WithdrawalsRoot = Keccak.EmptyTreeHash
            }, false),

            (new BlockHeader
            {
                TxRoot = Keccak.Zero,
                UnclesHash = Keccak.OfAnEmptySequenceRlp,
                WithdrawalsRoot = Keccak.EmptyTreeHash
            }, true),

            (new BlockHeader
            {
                UnclesHash = Keccak.Zero,
                WithdrawalsRoot = Keccak.EmptyTreeHash
            }, true),

            (new BlockHeader { WithdrawalsRoot = Keccak.Zero }, true),

            (new BlockHeader
            {
                TxRoot = Keccak.Zero,
                UnclesHash = Keccak.Zero,
                WithdrawalsRoot = Keccak.Zero
            }, true)
        };
}
