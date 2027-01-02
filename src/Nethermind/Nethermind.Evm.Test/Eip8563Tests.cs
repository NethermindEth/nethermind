// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class Eip8563Tests : VirtualMachineTestsBase
{
    private const int StateSize = 200;
    private const int Rate = 136;
    private const int ResultsOffset = 512;

    private static readonly byte[] PermutedZeroState = Bytes.FromHexString(
        "e7dde140798f25f18a47c033f9ccd584eea95aa61e2698d54d49806f304715bd" +
        "57d05362054e288bd46f8e7f2da497ffc44746a4a0e5fe90762e19d60cda5b8c" +
        "9c05191bf7a630ad64fc8fd0b75a933035d617233fa95aeb0321710d26e6a6a9" +
        "5f55cfdb167ca58126c84703cd31b8439f56a5111a2ff20161aed9215a63e505" +
        "f270c98cf2febe641166c47b95703661cb0ed04f555a7cb8c832cf1c8ae83e8c" +
        "14263aae22790c94e409c5a224f94118c26504e72635f5163ba1307fe944f675" +
        "49a2ec5c7bfff1ea");

    private static readonly byte[] PermutedEmptySha3Block = Bytes.FromHexString(
        "a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a" +
        "5266beb7346bf3e26695ccca215987ff89bab376577bd9803b316afc55bdde28" +
        "cc8ee4f1193dac03e934e4c1ec3a1978791ee8af23a987c2331f6001e34a6821" +
        "5fe7099e467e2e28b8b682c2d21e7dd14e43afadd2e050f0b089a96afbf67553" +
        "1ef1fa3260b9c6c2b2a155f0d34d6863b2c28e988b3908d926d30b3e90103f91" +
        "1798474d6634fc3358de8f071a5c712b79973651927c0b145eebbdaaa7437385" +
        "e5707bfb0e6e1392");

    protected override ISpecProvider SpecProvider { get; } = new TestSpecProvider(
        new OverridableReleaseSpec(Osaka.Instance) { IsEip8563Enabled = true });

    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.OsakaBlockTimestamp;

    [Test]
    public void Permutes_all_zero_state()
    {
        (byte[] memory, ulong cost, ulong msize) = Permute(Prepare.EvmCode, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(memory[..StateSize], Is.EqualTo(PermutedZeroState));
            Assert.That(cost, Is.EqualTo(81));
            Assert.That(msize, Is.EqualTo(224));
        }
    }

    [Test]
    public void Permutes_empty_sha3_256_block()
    {
        Prepare setup = Prepare.EvmCode.MSTORE8(0, [0x06]).MSTORE8(135, [0x80]);

        (byte[] memory, ulong cost, ulong msize) = Permute(setup, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(memory[..StateSize], Is.EqualTo(PermutedEmptySha3Block));
            Assert.That(memory[..32], Is.EqualTo(Bytes.FromHexString("a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a")));
            Assert.That(cost, Is.EqualTo(66));
            Assert.That(msize, Is.EqualTo(224));
        }
    }

    [TestCase(24, 81UL, 224UL)]
    [TestCase(25, 84UL, 256UL)]
    public void Expands_memory_to_word_boundary(int offset, ulong expectedCost, ulong expectedMsize)
    {
        (byte[] memory, ulong cost, ulong msize) = Permute(Prepare.EvmCode, (UInt256)offset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(memory[offset..(offset + StateSize)], Is.EqualTo(PermutedZeroState));
            Assert.That(cost, Is.EqualTo(expectedCost));
            Assert.That(msize, Is.EqualTo(expectedMsize));
        }
    }

    [Test]
    public void Leaves_adjacent_bytes_unchanged()
    {
        Prepare setup = Prepare.EvmCode.StoreDataInMemory(0, Enumerable.Repeat((byte)0xff, 256).ToArray())
            .PushData(StateSize).PushData(0).PushData(25).Op(Instruction.CALLDATACOPY);

        (byte[] memory, ulong cost, ulong msize) = Permute(setup, 25);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(memory[..25], Is.All.EqualTo(0xff));
            Assert.That(memory[25..225], Is.EqualTo(PermutedZeroState));
            Assert.That(memory[225..256], Is.All.EqualTo(0xff));
            Assert.That(cost, Is.EqualTo(60));
            Assert.That(msize, Is.EqualTo(256));
        }
    }

    [TestCase(0)]
    [TestCase(135)]
    [TestCase(136)]
    [TestCase(300)]
    public void Keccak256_sponge_matches_KECCAK256(int length)
    {
        byte[] message = new byte[length];
        new Random(length).NextBytes(message);

        Prepare code = Prepare.EvmCode;
        foreach (byte[] block in PaddedKeccak256Blocks(message))
        {
            for (int offset = 0; offset < Rate; offset += 32)
            {
                byte[] word = new byte[32];
                block.AsSpan(offset, Math.Min(32, Rate - offset)).CopyTo(word);
                code.PushData(word).PushData(offset).Op(Instruction.MLOAD).Op(Instruction.XOR).PushData(offset).Op(Instruction.MSTORE);
            }
            code.PushData(0).Op(Instruction.KECCAKF1600);
        }

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code.Return(32, 0).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(result.ReturnValue, Is.EqualTo(Keccak.Compute(message).BytesToArray()));
        }
    }

    [Test]
    public void Halts_on_stack_underflow()
    {
        TestAllTracerWithOutput result = Execute(Prepare.EvmCode.Op(Instruction.KECCAKF1600).Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(result.Error, Is.EqualTo(EvmExceptionType.StackUnderflow.ToString()));
        }
    }

    [TestCase(false, 80UL, false)]
    [TestCase(false, 81UL, true)]
    [TestCase(true, 59UL, false)]
    [TestCase(true, 60UL, true)]
    public void Halts_out_of_gas_below_cost(bool preExpanded, ulong gasForOpcode, bool succeeds)
    {
        Prepare callee = Prepare.EvmCode;
        ulong setupCost = 0;
        if (preExpanded)
        {
            callee.MSTORE(192, new byte[32]);
            setupCost = 3 * GasCostOf.VeryLow + 7 * GasCostOf.Memory;
        }
        callee.PushData(0).Op(Instruction.KECCAKF1600).STOP();
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, callee.Done, Spec);

        byte[] code = Prepare.EvmCode
            .Call(TestItem.AddressC, (long)(setupCost + GasCostOf.VeryLow + gasForOpcode))
            .MSTORE(0)
            .Return(32, 0)
            .Done;
        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(result.ReturnValue![^1], Is.EqualTo(succeeds ? 1 : 0));
        }
    }

    private static IEnumerable<UInt256> OverflowingOffsets()
    {
        yield return (UInt256)ulong.MaxValue - 199;
        yield return (UInt256)ulong.MaxValue + 1;
        yield return UInt256.MaxValue - 230;
        yield return UInt256.MaxValue - 199;
        yield return UInt256.MaxValue;
    }

    [TestCaseSource(nameof(OverflowingOffsets))]
    public void Halts_out_of_gas_on_overflowing_offset(UInt256 offset)
    {
        TestAllTracerWithOutput result = Execute(Activation, 1_000_000,
            Prepare.EvmCode.PushData(offset).Op(Instruction.KECCAKF1600).STOP().Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(result.Error, Is.EqualTo(EvmExceptionType.OutOfGas.ToString()));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Trace_reports_memory_expansion_in_operation_cost(bool streaming)
    {
        IReadOnlyList<(ulong Cost, bool HasSubtrace, int Pushes)> operations = TraceVmOperations(
            Prepare.EvmCode.PushData(0).Op(Instruction.KECCAKF1600).STOP().Done, streaming);

        Assert.That(operations[1].Cost, Is.EqualTo(81));
    }

    [Test]
    public void JavaScript_tracer_reports_memory_expansion_in_step_cost()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0x21) this.events.push(log.op.toString() + ":" + log.getCost()); },
                fault: function(log) { },
                result: function() { return this.events; }
            }
            """;
        (Block block, Transaction transaction) = PrepareTx(Activation, 100000UL, Prepare.EvmCode.PushData(0).Op(Instruction.KECCAKF1600).STOP().Done);
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, Spec, GethTraceOptions.Default with { Tracer = userTracer });
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, Spec), txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();

        Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult?.Value), Is.EqualTo("[\"KECCAKF1600:81\"]"));
    }

    [Test]
    public void JavaScript_tracer_names_the_opcode_by_the_simulated_block_spec()
    {
        const string userTracer = """
            {
                events: [],
                step: function(log) { if (log.op.toNumber() === 0x21) this.events.push(log.op.toString()); },
                fault: function(log) { },
                result: function() { return this.events; }
            }
            """;
        (Block block, Transaction transaction) = PrepareTx(Activation, 100000UL, Prepare.EvmCode.PushData(0).Op(Instruction.KECCAKF1600).STOP().Done);
        TestSpecProvider simulationSpecProvider = new(Osaka.Instance) { ForkOnBlockNumber = block.Number, NextForkSpec = Spec };
        using GethLikeBlockJavaScriptTracer tracer = new(TestState, simulationSpecProvider, GethTraceOptions.Default with { Tracer = userTracer });
        tracer.StartNewBlockTrace(block);
        ITxTracer txTracer = ((IBlockTracer)tracer).StartNewTxTrace(transaction);
        _processor.Execute(transaction, new BlockExecutionContext(block.Header, Spec), txTracer);
        tracer.EndTxTrace();
        tracer.EndBlockTrace();
        using GethLikeTxTrace trace = tracer.BuildResult().First();

        Assert.That(JsonSerializer.Serialize(trace.CustomTracerResult?.Value), Is.EqualTo("[\"KECCAKF1600\"]"));
    }

    [Test]
    public void Runs_inside_STATICCALL()
    {
        byte[] callee = Prepare.EvmCode.PushData(0).Op(Instruction.KECCAKF1600).Return(StateSize, 0).Done;
        TestState.CreateAccount(TestItem.AddressC, 0);
        TestState.InsertCode(TestItem.AddressC, callee, Spec);

        byte[] code = Prepare.EvmCode
            .StaticCall(TestItem.AddressC, 100_000)
            .POP()
            .RETURNDATACOPY(0, 0, StateSize)
            .Return(StateSize, 0)
            .Done;
        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
            Assert.That(result.ReturnValue, Is.EqualTo(PermutedZeroState));
        }
    }

    private (byte[] Memory, ulong Cost, ulong Msize) Permute(Prepare setup, UInt256 offset)
    {
        const ulong pushAndGasCost = GasCostOf.VeryLow + GasCostOf.Base;
        byte[] code = setup
            .GAS()
            .PushData(offset)
            .Op(Instruction.KECCAKF1600)
            .GAS()
            .MSIZE()
            .PushData(ResultsOffset + 32)
            .Op(Instruction.MSTORE)
            .SWAPx(1)
            .Op(Instruction.SUB)
            .PushData(ResultsOffset)
            .Op(Instruction.MSTORE)
            .Return(ResultsOffset + 64, 0)
            .Done;

        TestAllTracerWithOutput result = Execute(Activation, 1_000_000, code);

        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Success), result.Error);
        byte[] output = result.ReturnValue ?? [];
        ulong cost = (ulong)new UInt256(output.AsSpan(ResultsOffset, 32), isBigEndian: true) - pushAndGasCost;
        ulong msize = (ulong)new UInt256(output.AsSpan(ResultsOffset + 32, 32), isBigEndian: true);
        return (output[..ResultsOffset], cost, msize);
    }

    private static IEnumerable<byte[]> PaddedKeccak256Blocks(byte[] message)
    {
        int blocks = message.Length / Rate + 1;
        byte[] padded = new byte[blocks * Rate];
        message.CopyTo(padded, 0);
        padded[message.Length] ^= 0x01;
        padded[^1] ^= 0x80;
        for (int i = 0; i < blocks; i++)
            yield return padded[(i * Rate)..((i + 1) * Rate)];
    }
}
