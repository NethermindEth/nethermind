// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Xdc.Test.Helpers;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Xdc.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
internal class XdcBlockProcessorTests
{
    private TestableXdcBlockProcessor _processor = null!;

    [SetUp]
    public void SetUp() =>
        _processor = new TestableXdcBlockProcessor();

    [
        TestCase(0UL, "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470"),
        TestCase(1UL, "0x5fe7f977e71dba2ea1a68e21057beebb9be2ac30c6410aa38d4f3fbe41dcffd2"),
        TestCase(2UL, "0xf2ee15ea639b73fa3db9b34a245bdfa015c260c598b211bf05a1ecc4b3e3b4f2"),
        TestCase(100UL, "0xf1918e8562236eb17adc8502332f4c9c82bc14e19bfc0aa10ab674ff75b3d2f3"),
        TestCase(10_000_000UL, "0xcb2bea23225e166d181633a5500bb13f45947baf4699fe7d7be7709662ed2cd4"),
        TestCase(50_000_000UL, "0xcfa4f717b73afc03b1397871f456c85553ea93c536860d57572d2f2b6947e962"),
        TestCase(999_999_999UL, "0xecfe0cf238d62038a8de7039c5c1700a26581c9c3c61e6352085728207948d1f"),
    ]
    public void CreateBlockExecutionContext_PrevRandao_MatchesGoXdcRandomValue(ulong blockNumber, string expectedPrevRandaoHex)
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(blockNumber).TestObject;
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();

        BlockExecutionContext ctx = _processor.CreateBlockExecutionContext(header, spec);

        Assert.That(ctx.PrevRandao, Is.EqualTo(new ValueHash256(expectedPrevRandaoHex)));
    }

    [Test]
    public void PrepareBlockForProcessing_PreservesSubnetHeaderFields()
    {
        XdcSubnetBlockHeaderBuilder builder = Build.A.XdcSubnetBlockHeader();
        builder.WithNextValidators([Address.FromNumber(1)]);
        builder.WithValidators([Address.FromNumber(2)]);
        builder.WithPenalties([Address.FromNumber(3)]);
        XdcSubnetBlockHeader header = builder.TestObject;
        header.SlotNumber = 3;

        Block preparedBlock = _processor.PrepareBlockForProcessing(Build.A.Block.WithHeader(header).TestObject);

        Assert.That(preparedBlock.Header, Is.TypeOf<XdcSubnetBlockHeader>());
        XdcSubnetBlockHeader preparedHeader = (XdcSubnetBlockHeader)preparedBlock.Header;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preparedHeader.NextValidators, Is.EqualTo(header.NextValidators));
            Assert.That(preparedHeader.Validators, Is.EqualTo(header.Validators));
            Assert.That(preparedHeader.Penalties, Is.EqualTo(header.Penalties));
            Assert.That(preparedHeader.SlotNumber, Is.EqualTo(header.SlotNumber));
        }
    }

    [Test]
    public void CloneForProcessing_PreservesXdcHeaderFields()
    {
        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithValidators([Address.FromNumber(2)])
            .WithPenalties([Address.FromNumber(3)])
            .TestObject;

        BlockHeader clone = header.CloneForProcessing();

        Assert.That(clone, Is.TypeOf<XdcBlockHeader>());
        XdcBlockHeader preparedHeader = (XdcBlockHeader)clone;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preparedHeader.Validators, Is.EqualTo(header.Validators));
            Assert.That(preparedHeader.Penalties, Is.EqualTo(header.Penalties));
        }
    }

    [Test]
    public async Task ProducedBlock_HasNoBlobGasUsed_WhenEip4844Enabled()
    {
        using XdcTestBlockchain chain = await XdcTestBlockchain.Create(1);
        chain.ChangeReleaseSpec(spec => spec.IsEip4844Enabled = true);
        BlockHeader? importedHeader = null;
        chain.BranchProcessor.BlockProcessed += (_, e) => importedHeader = e.Block.Header;

        await chain.AddBlocks(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Header.BlobGasUsed, Is.Null);
            Assert.That(importedHeader, Is.Not.Null);
            Assert.That(importedHeader?.BlobGasUsed, Is.Null);
        }
    }

    [Test]
    public async Task SimulatedBlock_HasNoBlobGasFields_WhenEip4844Enabled()
    {
        using XdcTestBlockchain chain = await CreateRpcChain();
        chain.ChangeReleaseSpec(spec => spec.IsEip4844Enabled = true);

        IEthRpcModule eth = chain.Container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        string response = await RpcTest.TestSerializedRequest(eth, "eth_simulateV1",
            new { blockStateCalls = new[] { new { } } }, "latest");

        JToken block = JToken.Parse(response)["result"]![0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block["blobGasUsed"], Is.Null, response);
            Assert.That(block["excessBlobGas"], Is.Null, response);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task Trace_UsesXdcBlockExecutionContext(bool indexedCall, bool overridePrevRandao)
    {
        using XdcTestBlockchain chain = await CreateRpcChain();
        chain.ChangeReleaseSpec(spec =>
        {
            spec.IsEip4844Enabled = true;
            // With the test chain's zero update fraction the generic blob fee is zero as well.
            spec.BlobBaseFeeUpdateFraction = Eip4844Constants.DefaultBlobGasPriceUpdateFraction;
        });
        byte[] initCode = Prepare.EvmCode
            .Op(Instruction.PREVRANDAO)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Op(Instruction.BLOBBASEFEE)
            .PushData(1)
            .Op(Instruction.SSTORE)
            .Done;
        Transaction transaction = chain.CreateTransactionBuilder()
            .WithNonce(chain.TxPool.GetLatestPendingNonce(TestItem.AddressA))
            .WithTo(null)
            .WithCode(initCode)
            .WithGasLimit(200_000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        Block block = await chain.AddBlock(transaction);
        TxReceipt receipt = chain.ReceiptStorage.Get(block).Single(r => r.TxHash == transaction.Hash);
        Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success), "precondition: the chain runs both opcodes");

        IDebugRpcModule debug = chain.Container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create();
        string response = indexedCall
            ? await RpcTest.TestSerializedRequest(debug, "debug_traceCall",
                // A priced call: one without fees runs with a zero blob fee whatever the context holds.
                new { from = TestItem.AddressA.ToString(), input = initCode.ToHexString(true), gas = "0x30d40", gasPrice = transaction.GasPrice.ToHexString(true) },
                $"0x{block.Number:x}",
                new
                {
                    txIndex = $"0x{Array.IndexOf(block.Transactions, transaction):x}",
                    blockOverrides = overridePrevRandao ? new { prevRandao = TestItem.KeccakA.ToString() } : null,
                })
            : await RpcTest.TestSerializedRequest(debug, "debug_traceTransaction", transaction.Hash!);

        JToken trace = JToken.Parse(response)["result"]!;
        ValueHash256 prevRandao = overridePrevRandao
            ? TestItem.KeccakA.ValueHash256
            : ValueKeccak.Compute(block.Number.ToBigEndianSpanWithoutLeadingZeros(out _));
        // PREVRANDAO and BLOBBASEFEE are the init code's first and fourth instructions, so their results top the stack
        // of the second and fifth steps.
        UInt256 TopOfStackAfter(int step) =>
            new(Bytes.FromHexString((string)trace["structLogs"]![step + 1]!["stack"]!.Last()!), isBigEndian: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool?)trace["failed"], Is.False, response);
            Assert.That((ulong?)trace["gas"], Is.EqualTo(receipt.GasUsed), response);
            Assert.That(TopOfStackAfter(0), Is.EqualTo(new UInt256(prevRandao.Bytes, isBigEndian: true)), response);
            Assert.That(TopOfStackAfter(3), Is.EqualTo(UInt256.Zero), response);
        }
    }

    [Test]
    public async Task Call_UsesXdcBlockExecutionContext([Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method)
    {
        using XdcTestBlockchain chain = await CreateRpcChain();
        chain.ChangeReleaseSpec(spec =>
        {
            spec.IsEip4844Enabled = true;
            spec.BlobBaseFeeUpdateFraction = Eip4844Constants.DefaultBlobGasPriceUpdateFraction;
        });
        // Returns PREVRANDAO and BLOBBASEFEE as two words.
        byte[] code = Prepare.EvmCode
            .Op(Instruction.PREVRANDAO)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .Op(Instruction.BLOBBASEFEE)
            .PushData(32)
            .Op(Instruction.MSTORE)
            .PushData(64)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        IEthRpcModule eth = chain.Container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        string response = await RpcTest.TestSerializedRequest(eth, method,
            new { from = TestItem.AddressA.ToString(), input = code.ToHexString(true), gas = "0x30d40" }, "latest");

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        // eth_createAccessList reports a failed execution inside its result.
        if (json["result"] is JObject result) Assert.That(result["error"], Is.Null, response);
        if (method == "eth_call")
        {
            byte[] expected = Bytes.Concat(
                ValueKeccak.Compute(chain.BlockTree.Head!.Number.ToBigEndianSpanWithoutLeadingZeros(out _)).ToByteArray(),
                new byte[32]);
            Assert.That((string?)json["result"], Is.EqualTo(expected.ToHexString(true)), response);
        }
    }

    // XDPoSChain skips the fee checks of a call without a gas price but still has BASEFEE push the block's base fee.
    [Test]
    public async Task Call_without_gas_price_reads_the_block_base_fee([Values("eth_call", "eth_estimateGas")] string method, [Values] bool eip1559Enabled)
    {
        using XdcTestBlockchain chain = await CreateRpcChain();
        chain.ChangeReleaseSpec(spec => spec.IsEip1559Enabled = eip1559Enabled);
        // Returns BASEFEE, or reverts unless it equals XDPoSChain's initial base fee so that eth_estimateGas checks it too.
        byte[] code = Prepare.EvmCode
            .Op(Instruction.BASEFEE)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(XdcBaseFeeCalculator.BaseFee)
            .Op(Instruction.BASEFEE)
            .Op(Instruction.EQ)
            // The offset of the JUMPDEST below.
            .PushData(20)
            .Op(Instruction.JUMPI)
            .PushData(0)
            .PushData(0)
            .Op(Instruction.REVERT)
            .Op(Instruction.JUMPDEST)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        IEthRpcModule eth = chain.Container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        string response = await RpcTest.TestSerializedRequest(eth, method,
            new { from = TestItem.AddressA.ToString(), input = code.ToHexString(true), gas = "0x30d40" }, "latest");

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        if (method == "eth_call")
            Assert.That((string?)json["result"], Is.EqualTo(((UInt256)XdcBaseFeeCalculator.BaseFee).ToBigEndian().ToHexString(true)), response);
    }

    // The RPC modules need a fork id, which the test chain spec cannot provide.
    private static Task<XdcTestBlockchain> CreateRpcChain() =>
        XdcTestBlockchain.Create(1, configurer: builder => builder.AddSingleton(Substitute.For<IForkInfo>()));

    [Test]
    public void PostValidation_CopiesProcessedRewardsToSuggestedHeader()
    {
        XdcBlockHeader suggestedHeader = Build.A.XdcBlockHeader().TestObject;
        XdcBlockHeader processedHeader = (XdcBlockHeader)suggestedHeader.CloneForProcessing();
        XdcProcessedRewards rewards = new([new BlockReward(Address.FromNumber(1), (UInt256)42)], new XdcEpochRewards());
        processedHeader.ProcessedRewards = rewards;
        Block suggestedBlock = Build.A.Block.WithHeader(suggestedHeader).TestObject;
        Block processedBlock = suggestedBlock.WithReplacedHeader(processedHeader);

        _processor.PostValidation(suggestedBlock, processedBlock, [], ProcessingOptions.NoValidation);

        Assert.That(suggestedHeader.ProcessedRewards, Is.SameAs(rewards));
    }

    private class TestableXdcBlockProcessor(IRewardCalculator? rewardCalculator = null) : XdcBlockProcessor(
        Substitute.For<ISpecProvider>(),
        Substitute.For<IBlockValidator>(),
        rewardCalculator ?? Substitute.For<IRewardCalculator>(),
        CreateTransactionsExecutor(),
        Substitute.For<IWorldState>(),
        Substitute.For<IReceiptStorage>(),
        Substitute.For<IBeaconBlockRootHandler>(),
        Substitute.For<IBlockhashStore>(),
        NullLogManager.Instance,
        Substitute.For<IWithdrawalProcessor>(),
        Substitute.For<IExecutionRequestsProcessor>(),
        Substitute.For<IBlockAccessListManager>())
    {
        public new BlockExecutionContext CreateBlockExecutionContext(BlockHeader header, IReleaseSpec spec)
            => base.CreateBlockExecutionContext(header, spec);

        public new Block PrepareBlockForProcessing(Block block)
            => base.PrepareBlockForProcessing(block);

        public new void PostValidation(Block suggestedBlock, Block processedBlock, TxReceipt[] receipts, ProcessingOptions options)
            => base.PostValidation(suggestedBlock, processedBlock, receipts, options);

        private static IBlockProcessor.IBlockTransactionsExecutor CreateTransactionsExecutor()
        {
            IBlockProcessor.IBlockTransactionsExecutor executor = Substitute.For<IBlockProcessor.IBlockTransactionsExecutor>();
            executor.ProcessTransactions(
                    Arg.Any<Block>(),
                    Arg.Any<ProcessingOptions>(),
                    Arg.Any<BlockReceiptsTracer>(),
                    Arg.Any<CancellationToken>())
                .Returns([]);
            return executor;
        }
    }
}
