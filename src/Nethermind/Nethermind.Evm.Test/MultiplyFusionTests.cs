// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;
using Nethermind.Core;
using Nethermind.Int256;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[Parallelizable(ParallelScope.Self)]
public class MultiplyFusionTests : VirtualMachineTestsBase
{
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.CancunBlockTimestamp;

    protected override TestAllTracerWithOutput CreateTracer() => new Untraced();

    private sealed class Untraced : TestAllTracerWithOutput
    {
        public override bool IsTracingInstructions => false;
        public override bool IsTracingActions => false;
    }

    [Test]
    public void Reads_the_selected_word_and_wraps_the_product([Range(2, 16)] int depth, [Values] bool add)
    {
        Prepare program = Prepare.EvmCode;
        for (byte value = 1; value <= 15; value++)
            program.PushData(value);

        UInt256 factor = UInt256.MaxValue - 1;
        program.PushData(1).Op(Instruction.MUL).PushData(factor.ToBigEndian())
            .Op(Instruction.DUP1 + (byte)(depth - 1))
            .Op(Instruction.MUL);
        if (add) program.Op(Instruction.ADD);
        byte[] code = program.Op(Instruction.PUSH0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;

        TestAllTracerWithOutput result = Execute(code);
        UInt256 expected = factor * (uint)(17 - depth);
        if (add) expected += 15;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertStorage(0, expected);
            AssertGas(result, add ? 43169UL : 43166UL);
            Assert.That(Machine.OpCodeCount, Is.EqualTo(add ? 24 : 23));
        }
    }

    [TestCase(Instruction.MUL, Instruction.POP, 7)]
    [TestCase(Instruction.MUL, Instruction.SUB, 14)]
    [TestCase(Instruction.MUL, Instruction.XOR, 18)]
    [TestCase(Instruction.ADD, Instruction.ADD, 17)]
    public void Preserves_the_following_instruction(Instruction first, Instruction second, int expected)
    {
        byte[] code = Prepare.EvmCode.PushData(7).PushData(new UInt256(3).ToBigEndian())
            .Op(Instruction.DUP2).Op(first).Op(second)
            .Op(Instruction.PUSH0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;

        Execute(code);
        AssertStorage(0, new BigInteger(expected));
    }

    [Test]
    public void Preserves_the_source_word_when_the_product_overflows()
    {
        BigInteger source = (BigInteger.One << 255) + (BigInteger.One << 129) + 5;
        BigInteger factor = (BigInteger.One << 254) + (BigInteger.One << 65) + 3;
        byte[] code = Prepare.EvmCode.PushData(source.ToByteArray(isUnsigned: true, isBigEndian: true))
            .PushData(7).PushData(1).Op(Instruction.MUL)
            .PushData(factor.ToByteArray(isUnsigned: true, isBigEndian: true))
            .Op(Instruction.DUP3).Op(Instruction.MUL).Op(Instruction.ADD)
            .Op(Instruction.PUSH0).Op(Instruction.SSTORE)
            .PushData(1).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;

        Execute(code);
        using (Assert.EnterMultipleScope())
        {
            AssertStorage(0, (source * factor + 7) % (BigInteger.One << 256));
            AssertStorage(1, source);
        }
    }

    [Test]
    public void Dup1_does_not_supply_an_accumulator()
    {
        byte[] code = Prepare.EvmCode.PushData(new UInt256(3).ToBigEndian())
            .Op(Instruction.DUP1).Op(Instruction.MUL).Op(Instruction.ADD).Done;

        TestAllTracerWithOutput result = Execute(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo(EvmExceptionType.StackUnderflow.ToString()));
            Assert.That(Machine.OpCodeCount, Is.EqualTo(4));
        }
    }

    [TestCase(8UL, 3)]
    [TestCase(13UL, 4)]
    [TestCase(14UL, 5)]
    [TestCase(16UL, 5)]
    [TestCase(17UL, 6)]
    public void Preserves_gas_fault_boundaries(ulong executionGas, int opcodes)
    {
        byte[] code = Prepare.EvmCode.PushData(7).PushData(UInt256.MaxValue.ToBigEndian())
            .Op(Instruction.DUP2).Op(Instruction.MUL).Op(Instruction.ADD).Op(Instruction.STOP).Done;
        AssertGasBoundary(code, executionGas, opcodes, 17);
    }

    private void AssertGasBoundary(byte[] code, ulong executionGas, int opcodes, ulong requiredGas)
    {
        ulong gasLimit = GasCostOf.Transaction + executionGas;
        TestAllTracerWithOutput result = Execute(Activation, gasLimit, code);

        using (Assert.EnterMultipleScope())
        {
            AssertGas(result, gasLimit);
            Assert.That(Machine.OpCodeCount, Is.EqualTo(opcodes));
            Assert.That(result.StatusCode, Is.EqualTo(executionGas >= requiredGas ? StatusCode.Success : StatusCode.Failure));
        }
    }

    [Test]
    public void Stops_after_an_exactly_funded_multiply_at_end_of_code()
    {
        byte[] code = Prepare.EvmCode.PushData(7).PushData(UInt256.MaxValue.ToBigEndian())
            .Op(Instruction.DUP2).Op(Instruction.MUL).Done;
        ulong gasLimit = GasCostOf.Transaction + 14;
        TestAllTracerWithOutput result = Execute(Activation, gasLimit, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success));
            AssertGas(result, gasLimit);
            Assert.That(Machine.OpCodeCount, Is.EqualTo(4));
        }
    }
}
