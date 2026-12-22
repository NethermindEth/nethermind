// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.BeaconBlockRoot;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Rewards;
using Nethermind.Consensus.Validators;
using Nethermind.Consensus.Withdrawals;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Test;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Xdc.Spec;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

[TestFixture]
public class XdcOpcodesTests : VirtualMachineTestsBase
{
    private TestableXdcBlockProcessor _xdcProcessor = null!;

    [SetUp]
    public new void Setup()
    {
        base.Setup();
        _xdcProcessor = new TestableXdcBlockProcessor();
        _processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, SpecProvider, TestState, Machine, CodeInfoRepository, LimboLogs.Instance);
    }

    // In XDC, ExcessBlobGas is always null — blob transactions are never used.
    // BLOBBASEFEE must return 0 when enabled, and BadInstruction when disabled.
    [Test]
    public void BlobBaseFee_opcode_returns_zero_when_enabled_and_bad_instruction_when_disabled([Values] bool eip4844Enabled)
    {
        byte[] code = Prepare.EvmCode
            .Op(Instruction.BLOBBASEFEE)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        (Block block, Transaction transaction) = PrepareTx((0, 0), 100000, code);
        block.Header.ExcessBlobGas = null;

        IReleaseSpec spec = new XdcReleaseSpec { IsEip4844Enabled = eip4844Enabled };
        BlockExecutionContext ctx = _xdcProcessor.CreateBlockExecutionContext(block.Header, spec);

        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, ctx, tracer);

        if (eip4844Enabled)
        {
            Assert.That(tracer.Error, Is.Null);
            AssertStorage(UInt256.Zero, UInt256.Zero);
        }
        else
        {
            Assert.That(tracer.Error, Is.EqualTo(EvmExceptionType.BadInstruction.ToString()));
        }
    }

    // In XDC, PREVRANDAO returns keccak(blockNumber) instead of the header Random field,
    // matching Go-XDC's big.Int.Bytes() behavior (block 0 produces empty bytes → keccak of empty).
    [
        TestCase(0UL, "0xc5d2460186f7233c927e7db2dcc703c0e500b653ca82273b7bfad8045d85a470"),
        TestCase(1UL, "0x5fe7f977e71dba2ea1a68e21057beebb9be2ac30c6410aa38d4f3fbe41dcffd2"),
        TestCase(100UL, "0xf1918e8562236eb17adc8502332f4c9c82bc14e19bfc0aa10ab674ff75b3d2f3"),
    ]
    public void PrevRandao_opcode_returns_keccak_of_block_number(ulong blockNumber, string expectedPrevRandaoHex)
    {
        byte[] code = Prepare.EvmCode
            .Op(Instruction.PREVRANDAO)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        (Block block, Transaction transaction) = PrepareTx((blockNumber, 0), 100000, code);

        IReleaseSpec spec = new XdcReleaseSpec { IsEip4844Enabled = true };
        BlockExecutionContext ctx = _xdcProcessor.CreateBlockExecutionContext(block.Header, spec);

        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, ctx, tracer);

        Assert.That(tracer.Error, Is.Null);
        AssertStorage(UInt256.Zero, new Hash256(expectedPrevRandaoHex));
    }

    // XDPoSChain's BASEFEE pushes params.InitialBaseFee while a block has no base fee (before EIP-1559, and always on
    // subnets) and the header's base fee from EIP-1559. Fees are charged against the header's base fee either way, so
    // the miner's premium must not shrink by the pushed value.
    [TestCase(false, 0UL, 12_500_000_000UL)]
    [TestCase(true, 7UL, 7UL)]
    public void BaseFee_opcode_pushes_initial_base_fee_until_eip1559(bool eip1559Enabled, ulong headerBaseFee, ulong expectedBaseFee)
    {
        const ulong gasPrice = 10;
        byte[] code = Prepare.EvmCode
            .Op(Instruction.BASEFEE)
            .PushData(0)
            .Op(Instruction.SSTORE)
            .Done;

        (Block block, Transaction transaction) = PrepareTx((1UL, 0UL), 100000, code, gasPrice: gasPrice);
        block.Header.BaseFeePerGas = headerBaseFee;
        Address miner = block.Header.GasBeneficiary!;
        UInt256 minerBalanceBefore = TestState.GetBalance(miner);

        IReleaseSpec spec = new XdcReleaseSpec { IsEip3198Enabled = true, IsEip1559Enabled = eip1559Enabled };
        BlockExecutionContext ctx = _xdcProcessor.CreateBlockExecutionContext(block.Header, spec);

        TestAllTracerWithOutput tracer = CreateTracer();
        _processor.Execute(transaction, ctx, tracer);

        Assert.That(tracer.Error, Is.Null);
        AssertStorage(UInt256.Zero, (UInt256)expectedBaseFee);
        Assert.That(TestState.GetBalance(miner) - minerBalanceBefore, Is.EqualTo((UInt256)((gasPrice - headerBaseFee) * tracer.GasSpent)));
    }

    [Test]
    public void BaseFee_override_survives_replacing_prev_randao_and_blob_base_fee()
    {
        (Block block, _) = PrepareTx((1UL, 0UL), 100000, null);
        BlockExecutionContext ctx = _xdcProcessor.CreateBlockExecutionContext(block.Header, new XdcReleaseSpec());

        BlockExecutionContext replaced = ctx.With(default, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replaced.HasBaseFeeOverride, Is.True);
            Assert.That(replaced.BaseFeeOverride, Is.EqualTo((UInt256)XdcBaseFeeCalculator.BaseFee));
        }
    }

    private class TestableXdcBlockProcessor : XdcBlockProcessor
    {
        public TestableXdcBlockProcessor() : base(
            Substitute.For<ISpecProvider>(),
            Substitute.For<IBlockValidator>(),
            Substitute.For<IRewardCalculator>(),
            Substitute.For<IBlockProcessor.IBlockTransactionsExecutor>(),
            Substitute.For<IWorldState>(),
            Substitute.For<IReceiptStorage>(),
            Substitute.For<IBeaconBlockRootHandler>(),
            Substitute.For<IBlockhashStore>(),
            NullLogManager.Instance,
            Substitute.For<IWithdrawalProcessor>(),
            Substitute.For<IExecutionRequestsProcessor>(),
            Substitute.For<IBlockAccessListManager>())
        { }

        public new BlockExecutionContext CreateBlockExecutionContext(BlockHeader header, IReleaseSpec spec)
            => base.CreateBlockExecutionContext(header, spec);
    }
}
