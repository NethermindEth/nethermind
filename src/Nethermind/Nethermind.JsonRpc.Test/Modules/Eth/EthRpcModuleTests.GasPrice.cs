// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;
using static Nethermind.JsonRpc.Test.Modules.GasPriceOracleTests;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    [TestCase(true, "0x4")] //Gas Prices: 1,2,3,4,5,6 | Max Index: 5 | 60th Percentile: 5 * (3/5) = 3 | Result: 4 (0x4)
    [TestCase(false, "0x4")] //Gas Prices: 1,2,3,4,5,6 | Max Index: 5 | 60th Percentile: 5 * (3/5) = 3 | Result: 4 (0x4)
    public async Task Eth_gasPrice_BlocksAvailableLessThanBlocksToCheck_ShouldGiveCorrectResult(bool eip1559Enabled, string expected)
    {
        using Context ctx = await Context.Create();
        Block[] blocks = GetThreeTestBlocks();
        BlockTree blockTree = Build.A.BlockTree(blocks[0]).WithBlocks(blocks).TestObject;
        GasPriceOracle gasPriceOracle = new(blockTree, GetSpecProviderWithEip1559EnabledAs(eip1559Enabled), LimboLogs.Instance);
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).WithGasPriceOracle(gasPriceOracle)
            .Build();

        string serialized = await ctx.Test.TestEthRpc("eth_gasPrice");

        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expected}\",\"id\":67}}"));
    }

    [TestCaseSource(nameof(GetBlobBaseFeeTestCases))]
    public async Task<string> Eth_blobBaseFee_ShouldGiveCorrectResult(ulong? excessBlobGas, ulong blobGasUsed)
    {
        ISpecProvider specProvider = new TestSpecProvider(Cancun.Instance);
        using Context ctx = await Context.Create(specProvider);
        Block[] blocks = [
            Build.A.Block.WithNumber(0).WithExcessBlobGas(excessBlobGas).WithBlobGasUsed(blobGasUsed).TestObject,
        ];
        BlockTree blockTree = Build.A.BlockTree(blocks[0]).WithBlocks(blocks).TestObject;
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).Build(specProvider);

        return await ctx.Test.TestEthRpc("eth_blobBaseFee");
    }

    [Test]
    public async Task Eth_blobBaseFee_at_bpo_boundary_matches_last_fee_history_entry()
    {
        TestSpecProvider specProvider = new(Osaka.Instance) { ForkOnBlockNumber = 1, NextForkSpec = BPO1.Instance };
        Block head = Build.A.Block.WithNumber(0)
            .WithExcessBlobGas(Osaka.Instance.GasCosts.MaxBlobGasPerBlock * 42)
            .WithBlobGasUsed(Osaka.Instance.GasCosts.MaxBlobGasPerBlock).TestObject;

        (string blobBaseFee, string lastFeeHistoryBlobFee) = await GetBlobBaseFeeAndLastFeeHistoryEntry(specProvider, head);

        ulong nextExcess = BlobGasCalculator.CalculateExcessBlobGas(head.Header, BPO1.Instance) ?? 0;
        BlobGasCalculator.TryCalculateFeePerBlobGas(nextExcess, BPO1.Instance.BlobBaseFeeUpdateFraction, out UInt256 nextSlotParamsFee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobBaseFee, Is.EqualTo(lastFeeHistoryBlobFee));
            Assert.That(blobBaseFee, Is.Not.EqualTo(nextSlotParamsFee.ToHexString(true)), "the head's blob parameters are used, not the next slot's");
        }
    }

    [Test]
    public async Task Eth_blobBaseFee_applies_the_eip7918_reserve_price()
    {
        TestSpecProvider specProvider = new(Osaka.Instance);
        Block head = Build.A.Block.WithNumber(0)
            .WithBaseFeePerGas(1_000_000_000)
            .WithExcessBlobGas(Osaka.Instance.GasCosts.MaxBlobGasPerBlock * 42)
            .WithBlobGasUsed(Osaka.Instance.GasCosts.TargetBlobGasPerBlock).TestObject;

        (string blobBaseFee, string lastFeeHistoryBlobFee) = await GetBlobBaseFeeAndLastFeeHistoryEntry(specProvider, head);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blobBaseFee, Is.EqualTo("0x5187"));
            Assert.That(blobBaseFee, Is.EqualTo(lastFeeHistoryBlobFee));
        }
    }

    private static async Task<(string BlobBaseFee, string LastFeeHistoryBlobFee)> GetBlobBaseFeeAndLastFeeHistoryEntry(ISpecProvider specProvider, Block head)
    {
        using Context ctx = await Context.Create(specProvider);
        BlockTree blockTree = Build.A.BlockTree(head).WithBlocks([head]).TestObject;
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).Build(specProvider);

        string blobBaseFee = JsonDocument.Parse(await ctx.Test.TestEthRpc("eth_blobBaseFee")).RootElement.GetProperty("result").GetString()!;
        FeeHistoryOracle oracle = new(blockTree, NullReceiptStorage.Instance, specProvider, new JsonRpcConfig());
        using ResultWrapper<FeeHistoryResults> feeHistory = oracle.GetFeeHistory(1, new BlockParameter(0ul), []);
        return (blobBaseFee, feeHistory.Data.BaseFeePerBlobGas.Last().ToHexString(true));
    }

    [TestCaseSource(nameof(GetBaseFeeTestCases))]
    public async Task<string> Eth_baseFee_ShouldGiveCorrectResult(UInt256 baseFeePerGas, ulong gasLimit, ulong gasUsed, ISpecProvider specProvider)
    {
        using Context ctx = await Context.Create(specProvider);
        Block[] blocks = [
            Build.A.Block.WithNumber(0).WithBaseFeePerGas(baseFeePerGas).WithGasLimit(gasLimit).WithGasUsed(gasUsed).TestObject,
        ];
        BlockTree blockTree = Build.A.BlockTree(blocks[0]).WithBlocks(blocks).TestObject;
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).Build(specProvider);

        return await ctx.Test.TestEthRpc("eth_baseFee");
    }

    public static IEnumerable<TestCaseData> GetBaseFeeTestCases
    {
        get
        {
            static string Success(UInt256 result) => $"{{\"jsonrpc\":\"2.0\",\"result\":\"{result.ToHexString(true)}\",\"id\":67}}";
            const string NullResult = "{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}";

            yield return new TestCaseData(UInt256.Zero, 30_000_000UL, 0UL, GetSpecProviderWithEip1559EnabledAs(false))
            {
                TestName = "Pre-London block returns null",
                ExpectedResult = NullResult
            };
            yield return new TestCaseData((UInt256)1_000_000_000, 30_000_000UL, 15_000_000UL, new TestSpecProvider(London.Instance))
            {
                TestName = "Block at gas target returns same base fee",
                ExpectedResult = Success(1_000_000_000)
            };
            yield return new TestCaseData((UInt256)1_000_000_000, 30_000_000UL, 30_000_000UL, new TestSpecProvider(London.Instance))
            {
                TestName = "Block over gas target increases base fee by 12.5%",
                ExpectedResult = Success(1_125_000_000)
            };
            yield return new TestCaseData((UInt256)1_000_000_000, 30_000_000UL, 0UL, new TestSpecProvider(London.Instance))
            {
                TestName = "Block under gas target decreases base fee by 12.5%",
                ExpectedResult = Success(875_000_000)
            };
        }
    }

    // AddBlocksOnStart builds 3 blocks on top of genesis, so head = block 3.
    // Setting ForkOnBlockNumber = 4 makes block 3 the last pre-London block,
    // with Eip1559TransitionBlock = 4, so eth_baseFee returns ForkBaseFee.
    [Test]
    public async Task Eth_baseFee_ForkTransition_ReturnsInitialForkBaseFee()
    {
        TestSpecProvider specProvider = new(Berlin.Instance)
        {
            ForkOnBlockNumber = 4,
            NextForkSpec = new OverridableReleaseSpec(London.Instance) { Eip1559TransitionBlock = 4 }
        };
        using Context ctx = await Context.Create(specProvider);
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build(specProvider);

        string result = await ctx.Test.TestEthRpc("eth_baseFee");

        UInt256 expected = Eip1559Constants.DefaultForkBaseFee;
        Assert.That(result, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expected.ToHexString(true)}\",\"id\":67}}"));
    }

    [TestCase(true, "0x4")] //Gas Prices: 1,2,3,3,4,5 | Max Index: 5 | 60th Percentile: 5 * (3/5) = 3 | Floor: base fee 3 + min gas price 1 | Result: 4 (0x4)
    [TestCase(false, "0x2")] //Gas Prices: 0,1,1,2,2,3 | Max Index: 5 | 60th Percentile: 5 * (3/5) = 3 | Result: 2 (0x2)
    public async Task Eth_gasPrice_BlocksAvailableLessThanBlocksToCheckWith1559Tx_ShouldGiveCorrectResult(bool eip1559Enabled, string expected)
    {
        using Context ctx = await Context.Create();
        Block[] blocks = GetThreeTestBlocksWith1559Tx();
        BlockTree blockTree = Build.A.BlockTree(blocks[0]).WithBlocks(blocks).TestObject;
        GasPriceOracle gasPriceOracle = new(blockTree, GetSpecProviderWithEip1559EnabledAs(eip1559Enabled), LimboLogs.Instance);
        ctx.Test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithBlockFinder(blockTree).WithGasPriceOracle(gasPriceOracle)
            .Build();

        string serialized = await ctx.Test.TestEthRpc("eth_gasPrice");

        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"{expected}\",\"id\":67}}"));
    }

    private static Block[] GetThreeTestBlocks(bool eip1559Enabled = true)
    {
        Block firstBlock = Build.A.Block.WithNumber(0).WithParentHash(Keccak.Zero)
            .WithExcessBlobGas(eip1559Enabled ? Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 4 : null)
            .WithTransactions(
            Build.A.Transaction.WithGasPrice(1).SignedAndResolved(TestItem.PrivateKeyA).WithNonce(0).TestObject,
            Build.A.Transaction.WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyB).WithNonce(0).TestObject
        ).TestObject;

        Block secondBlock = Build.A.Block.WithNumber(1).WithParentHash(firstBlock.Hash!)
            .WithExcessBlobGas(eip1559Enabled ? Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 8 : null)
            .WithTransactions(
            Build.A.Transaction.WithGasPrice(3).SignedAndResolved(TestItem.PrivateKeyC).WithNonce(0).TestObject,
            Build.A.Transaction.WithGasPrice(4).SignedAndResolved(TestItem.PrivateKeyD).WithNonce(0).TestObject
        ).TestObject;

        Block thirdBlock = Build.A.Block.WithNumber(2).WithParentHash(secondBlock.Hash!)
            .WithExcessBlobGas(eip1559Enabled ? Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 12 : null)
            .WithTransactions(
            Build.A.Transaction.WithGasPrice(5).SignedAndResolved(TestItem.PrivateKeyA).WithNonce(1).TestObject,
            Build.A.Transaction.WithGasPrice(6).SignedAndResolved(TestItem.PrivateKeyB).WithNonce(1).TestObject
        ).TestObject;

        return [firstBlock, secondBlock, thirdBlock];
    }

    private static Block[] GetThreeTestBlocksWith1559Tx()
    {
        Block firstBlock = Build.A.Block.WithNumber(0).WithParentHash(Keccak.Zero).WithBaseFeePerGas(3).WithTransactions(
            Build.A.Transaction.WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(1).SignedAndResolved(TestItem.PrivateKeyA).WithNonce(0).WithType(TxType.EIP1559).TestObject, //Min(1, 1 + 3) = 1
            Build.A.Transaction.WithMaxFeePerGas(2).WithMaxPriorityFeePerGas(2).SignedAndResolved(TestItem.PrivateKeyB).WithNonce(0).WithType(TxType.EIP1559).TestObject  //Min(2, 2 + 3) = 2
        ).TestObject;

        Block secondBlock = Build.A.Block.WithNumber(1).WithParentHash(firstBlock.Hash!).WithBaseFeePerGas(3).WithTransactions(
            Build.A.Transaction.WithMaxFeePerGas(3).WithMaxPriorityFeePerGas(3).SignedAndResolved(TestItem.PrivateKeyC).WithNonce(0).WithType(TxType.EIP1559).TestObject, //Min(3, 2 + 3) = 3
            Build.A.Transaction.WithMaxFeePerGas(4).WithMaxPriorityFeePerGas(0).SignedAndResolved(TestItem.PrivateKeyD).WithNonce(0).WithType(TxType.EIP1559).TestObject  //Min(4, 0 + 3) = 3
        ).TestObject;

        Block thirdBlock = Build.A.Block.WithNumber(2).WithParentHash(secondBlock.Hash!).WithBaseFeePerGas(3).WithTransactions(
            Build.A.Transaction.WithMaxFeePerGas(5).WithMaxPriorityFeePerGas(1).SignedAndResolved(TestItem.PrivateKeyA).WithNonce(1).WithType(TxType.EIP1559).TestObject, //Min(5, 1 + 3) = 4
            Build.A.Transaction.WithMaxFeePerGas(6).WithMaxPriorityFeePerGas(2).SignedAndResolved(TestItem.PrivateKeyB).WithNonce(1).WithType(TxType.EIP1559).TestObject  //Min(6, 2 + 3) = 5
        ).TestObject;

        return [firstBlock, secondBlock, thirdBlock];
    }

    public static IEnumerable<TestCaseData> GetBlobBaseFeeTestCases
    {
        get
        {
            static string Success(UInt256 result) => $"{{\"jsonrpc\":\"2.0\",\"result\":\"{result.ToHexString(true)}\",\"id\":67}}";
            static string Fail() => $"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32603,\"message\":\"Unable to calculate the next blob base fee\"}},\"id\":67}}";
            const string NullResult = "{\"jsonrpc\":\"2.0\",\"result\":null,\"id\":67}";
            ulong target = Cancun.Instance.GasCosts.TargetBlobGasPerBlock;
            ulong spikeExcess = Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 42;
            static UInt256 Fee(ulong excess)
            {
                BlobGasCalculator.TryCalculateFeePerBlobGas(excess, Cancun.Instance.BlobBaseFeeUpdateFraction, out UInt256 fee);
                return fee;
            }

            yield return new TestCaseData((ulong?)null, 0ul)
            {
                TestName = "Pre-Cancun block",
                ExpectedResult = NullResult
            };
            yield return new TestCaseData(0ul, target)
            {
                TestName = $"Cancun block no {nameof(BlockHeader.ExcessBlobGas)} accumulated",
                ExpectedResult = Success(Eip4844Constants.MinBlobGasPrice)
            };
            yield return new TestCaseData(1ul, target)
            {
                TestName = $"Low {nameof(BlockHeader.ExcessBlobGas)}",
                ExpectedResult = Success(Eip4844Constants.MinBlobGasPrice)
            };
            yield return new TestCaseData(Eip4844Constants.GasPerBlob, target)
            {
                TestName = $"Low {nameof(BlockHeader.ExcessBlobGas)}",
                ExpectedResult = Success(Eip4844Constants.MinBlobGasPrice)
            };
            yield return new TestCaseData(Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 4, target)
            {
                TestName = "Initial price spike",
                ExpectedResult = Success(2)
            };
            yield return new TestCaseData(Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 42, target)
            {
                TestName = "Price spike",
                ExpectedResult = Success(19806)
            };
            yield return new TestCaseData(spikeExcess, 0ul)
            {
                TestName = "Next block after an empty head",
                ExpectedResult = Success(Fee(spikeExcess - target))
            };
            yield return new TestCaseData(spikeExcess, Cancun.Instance.GasCosts.MaxBlobGasPerBlock)
            {
                TestName = "Next block after a full head",
                ExpectedResult = Success(Fee(spikeExcess + Cancun.Instance.GasCosts.MaxBlobGasPerBlock - target))
            };
            yield return new TestCaseData(Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 419, target)
            {
                TestName = $"Price spike higher than {nameof(UInt64)} value",
                ExpectedResult = Success(UInt256.Parse("0x54486950184d094e079641e7e0d6dd85a81c"))
            };
            yield return new TestCaseData(Cancun.Instance.GasCosts.MaxBlobGasPerBlock * 3000, target)
            {
                TestName = $"Overflow for huge {nameof(BlockHeader.ExcessBlobGas)} value",
                ExpectedResult = Fail()
            };
            yield return new TestCaseData(ulong.MaxValue, 0ul)
            {
                TestName = $"Overflow for max {nameof(BlockHeader.ExcessBlobGas)} value",
                ExpectedResult = Fail()
            };
        }
    }
}
