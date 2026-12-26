// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>
/// Differential tests for deferred fixed-gas checks: every program runs untraced on the stock machine, where runs of
/// fixed-cost opcodes charge without a check, and with instruction tracing, where every opcode checks its own gas, at
/// every gas limit up to what it needs, and both must agree on status, error, gas and output, and on the opcode count of
/// a run in which no frame ran out of gas.
/// </summary>
[Parallelizable(ParallelScope.Self)]
[TestFixture(false)]
[TestFixture(true)]
public class DeferredGasTests(bool traceActions) : VirtualMachineTestsBase
{
    protected override ulong BlockNumber => MainnetSpecProvider.ParisBlockNumber;
    protected override ulong Timestamp => MainnetSpecProvider.CancunBlockTimestamp;

    private bool _traced;

    protected override TestAllTracerWithOutput CreateTracer() => _traced ? new TestAllTracerWithOutput() : new NoInstructionTracer(traceActions);

    private sealed class NoInstructionTracer(bool traceActions) : TestAllTracerWithOutput
    {
        public override bool IsTracingActions => traceActions;
        public override bool IsTracingInstructions => false;
    }

    /// <summary>A tiny assembler with labels, so the programs below can name their jump destinations.</summary>
    private sealed class Asm
    {
        private readonly List<byte> _code = [];
        private readonly Dictionary<string, int> _labels = [];
        private readonly List<(int At, string Label)> _fixups = [];

        public Asm Op(Instruction instruction) { _code.Add((byte)instruction); return this; }
        public Asm Push1(byte value) { _code.Add((byte)Instruction.PUSH1); _code.Add(value); return this; }
        public Asm Push(params byte[] data) { _code.Add((byte)((int)Instruction.PUSH1 + data.Length - 1)); _code.AddRange(data); return this; }
        public Asm Push2(string label) { _code.Add((byte)Instruction.PUSH2); _fixups.Add((_code.Count, label)); _code.Add(0); _code.Add(0); return this; }
        public Asm Push2(ushort value) => Push((byte)(value >> 8), (byte)value);
        public Asm Label(string label) { _labels[label] = _code.Count; _code.Add((byte)Instruction.JUMPDEST); return this; }

        /// <summary>Stores the top word at <paramref name="offset"/>.</summary>
        public Asm Store(byte offset) => Push1(offset).Op(Instruction.MSTORE);

        /// <summary>Returns the first <paramref name="words"/> words of memory.</summary>
        public byte[] Return(byte words)
        {
            Push1((byte)(words * 32)).Push1(0).Op(Instruction.RETURN);
            byte[] code = _code.ToArray();
            foreach ((int at, string label) in _fixups)
            {
                int destination = _labels[label];
                code[at] = (byte)(destination >> 8);
                code[at + 1] = (byte)destination;
            }
            return code;
        }
    }

    private static readonly byte[] Big = [0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x12, 0x34, 0x56, 0x78];
    private static readonly byte[] SStoreProgram = new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Push1(0).Op(Instruction.SSTORE).Return(1);
    private const ulong SStorePrefixGas = GasCostOf.Transaction + 4 * GasCostOf.VeryLow;
    private const ulong SStoreColdWriteGas = GasCostOf.ColdSLoad + GasCostOf.SSet;

    private static IEnumerable<TestCaseData> Programs()
    {
        Instruction[] comparisons = [Instruction.ISZERO, Instruction.EQ, Instruction.LT, Instruction.GT, Instruction.SLT, Instruction.SGT];
        byte[][] operands = [[0], [1], [2], [0xff], Big];
        foreach (Instruction comparison in comparisons)
            foreach (bool negate in new[] { false, true })
                foreach (byte[] a in operands)
                    foreach (byte[] b in operands)
                    {
                        if (comparison == Instruction.ISZERO && b != operands[0]) continue;
                        Asm asm = new Asm().Push1(0x77).Push(b).Push(a).Op(comparison);
                        if (negate) asm.Op(Instruction.ISZERO);
                        byte[] code = asm.Push2("taken").Op(Instruction.JUMPI)
                            .Push1(0x11).Store(0x40).Store(0x20).Push2("end").Op(Instruction.JUMP)
                            .Label("taken").Push1(0x22).Store(0x40).Store(0x20)
                            .Label("end").Return(3);
                        yield return new TestCaseData(code).SetName($"{comparison}{(negate ? "_ISZERO" : "")}_{a[^1]:x2}_{b[^1]:x2}_PUSH2_JUMPI");
                    }

        // A taken jump to a byte that is not a JUMPDEST, and one past the code.
        foreach (ushort destination in new ushort[] { 3, 0xfff0 })
            yield return new TestCaseData(new Asm().Push1(1).Op(Instruction.ISZERO).Op(Instruction.ISZERO).Push2(destination).Op(Instruction.JUMPI).Return(1))
                .SetName($"ISZERO_ISZERO_PUSH2_JUMPI_invalid_{destination}");

        Instruction[] selectorTests = [Instruction.EQ, Instruction.LT, Instruction.GT];
        byte[][] selectors = [[0x12, 0x34, 0x56, 0x78], [0x12, 0x34, 0x56, 0x77], [0x12, 0x34, 0x56, 0x79], [0, 0, 0, 0]];
        byte[][] words = [[0x12, 0x34, 0x56, 0x78], [0x12, 0x34, 0x56, 0x78, 0x00], Big, [0]];
        foreach (Instruction test in selectorTests)
            foreach (byte[] selector in selectors)
                foreach (byte[] word in words)
                {
                    byte[] code = new Asm().Push(word)
                        .Op(Instruction.DUP1).Push(selector).Op(test).Push2("taken").Op(Instruction.JUMPI)
                        .Push1(0x11).Store(0x20).Store(0x00).Push2("end").Op(Instruction.JUMP)
                        .Label("taken").Push1(0x22).Store(0x20).Store(0x00)
                        .Label("end").Return(2);
                    yield return new TestCaseData(code).SetName($"DUP1_PUSH4_{test}_{selector[^1]:x2}_{word.Length}_{word[^1]:x2}_PUSH2_JUMPI");
                }

        foreach (byte[] word in operands)
        {
            byte[] code = new Asm().Push(word)
                .Op(Instruction.DUP1).Op(Instruction.ISZERO).Push2("taken").Op(Instruction.JUMPI)
                .Push1(0x11).Store(0x20).Store(0x00).Push2("end").Op(Instruction.JUMP)
                .Label("taken").Push1(0x22).Store(0x20).Store(0x00)
                .Label("end").Return(2);
            yield return new TestCaseData(code).SetName($"DUP1_ISZERO_PUSH2_JUMPI_{word[^1]:x2}");
        }

        // Internal-function tails: POP JUMP, POP POP JUMP, POP POP, SWAP1 JUMP, SWAP1 POP JUMP, SWAP1 POP.
        yield return new TestCaseData(new Asm().Push1(0x77).Push2("l").Push1(0x99).Op(Instruction.POP).Op(Instruction.JUMP)
            .Op(Instruction.INVALID).Label("l").Store(0).Return(1)).SetName("POP_JUMP");
        yield return new TestCaseData(new Asm().Push1(0x77).Push2("l").Push1(0x98).Push1(0x99).Op(Instruction.POP).Op(Instruction.POP).Op(Instruction.JUMP)
            .Op(Instruction.INVALID).Label("l").Store(0).Return(1)).SetName("POP_POP_JUMP");
        yield return new TestCaseData(new Asm().Push1(0x77).Push1(0x98).Push1(0x99).Op(Instruction.POP).Op(Instruction.POP).Store(0).Return(1)).SetName("POP_POP");
        yield return new TestCaseData(new Asm().Push1(0x99).Op(Instruction.POP).Op(Instruction.POP).Return(1)).SetName("POP_POP_underflow");
        yield return new TestCaseData(new Asm().Push2("l").Op(Instruction.POP).Op(Instruction.JUMP).Label("l").Return(1)).SetName("POP_JUMP_underflow");
        yield return new TestCaseData(new Asm().Push1(0x77).Push1(4).Push1(0x99).Op(Instruction.POP).Op(Instruction.JUMP).Return(1)).SetName("POP_JUMP_invalid");
        yield return new TestCaseData(new Asm().Push1(0x77).Push2("l").Push1(0x55).Op(Instruction.SWAP1).Op(Instruction.JUMP)
            .Op(Instruction.INVALID).Label("l").Store(0).Store(0x20).Return(2)).SetName("SWAP1_JUMP");
        yield return new TestCaseData(new Asm().Push1(0x77).Push1(0x55).Push2("l").Op(Instruction.SWAP1).Op(Instruction.POP).Op(Instruction.JUMP)
            .Op(Instruction.INVALID).Label("l").Store(0).Return(1)).SetName("SWAP1_POP_JUMP");
        yield return new TestCaseData(new Asm().Push1(0x77).Push1(0x55).Push1(0x66).Op(Instruction.SWAP1).Op(Instruction.POP).Store(0).Store(0x20).Return(2)).SetName("SWAP1_POP");
        yield return new TestCaseData(new Asm().Push1(0x77).Push(Big).Op(Instruction.SWAP1).Op(Instruction.JUMP).Return(1)).SetName("SWAP1_JUMP_invalid");

        // PUSH1 followed by a one-word operation, on small and large words.
        Instruction[] operations = [Instruction.ADD, Instruction.SUB, Instruction.LT, Instruction.GT, Instruction.AND, Instruction.OR, Instruction.EQ, Instruction.SHL, Instruction.SHR, Instruction.MUL];
        foreach (Instruction operation in operations)
            foreach (byte[] word in operands)
                foreach (byte immediate in new byte[] { 0, 1, 0x1f, 0xe0, 0xff })
                    yield return new TestCaseData(new Asm().Push(word).Push1(immediate).Op(operation).Store(0).Return(1))
                        .SetName($"PUSH1_{immediate:x2}_{operation}_{word[^1]:x2}");
        yield return new TestCaseData(new Asm().Push1(1).Op(Instruction.ADD).Return(1)).SetName("PUSH1_ADD_underflow");

        // PUSH20 and PUSH32 masks.
        byte[] addressMask = new byte[20];
        Array.Fill(addressMask, (byte)0xff);
        yield return new TestCaseData(new Asm().Push(Big).Push(addressMask).Op(Instruction.AND).Store(0).Return(1)).SetName("PUSH20_AND");
        yield return new TestCaseData(new Asm().Push(addressMask).Op(Instruction.AND).Return(1)).SetName("PUSH20_AND_underflow");
        yield return new TestCaseData(new Asm().Push(addressMask).Push(Big).Op(Instruction.AND).Store(0).Return(1)).SetName("PUSH32_AND");

        // Full stacks: the fused PUSH2 or PUSH4 must overflow exactly where it would unfused.
        yield return new TestCaseData(FullStack(1024).Op(Instruction.ISZERO).Push2(0).Op(Instruction.JUMPI).Return(1)).SetName("ISZERO_PUSH2_JUMPI_full_stack");
        yield return new TestCaseData(FullStack(1023).Op(Instruction.ISZERO).Push2("l").Op(Instruction.JUMPI).Label("l").Return(1)).SetName("ISZERO_PUSH2_JUMPI_nearly_full_stack");
        yield return new TestCaseData(FullStack(1023).Op(Instruction.DUP1).Push(selectors[0]).Op(Instruction.EQ).Push2(0).Op(Instruction.JUMPI).Return(1)).SetName("DUP1_PUSH4_EQ_full_stack");
        yield return new TestCaseData(FullStack(1022).Op(Instruction.DUP1).Push(selectors[0]).Op(Instruction.EQ).Push2("l").Op(Instruction.JUMPI).Label("l").Return(1)).SetName("DUP1_PUSH4_EQ_nearly_full_stack");
        yield return new TestCaseData(FullStack(1023).Op(Instruction.DUP1).Op(Instruction.ISZERO).Push2(0).Op(Instruction.JUMPI).Return(1)).SetName("DUP1_ISZERO_full_stack");
        yield return new TestCaseData(FullStack(1023).Push1(1).Op(Instruction.ADD).Store(0).Return(1)).SetName("PUSH1_ADD_nearly_full_stack");

        // Runs of deferred opcodes ended by each kind of successor.
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Op(Instruction.DUP1).Op(Instruction.SWAP1).Op(Instruction.POP).Op(Instruction.STOP).Return(1)).SetName("run_STOP");
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Op(Instruction.DUP1).Op(Instruction.MUL).Return(1)).SetName("run_implicit_end");
        yield return new TestCaseData(new byte[] { (byte)Instruction.PUSH1, 1, (byte)Instruction.PUSH1, 2, (byte)Instruction.ADD }).SetName("run_off_the_end");
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Op(Instruction.GAS).Store(0).Return(1)).SetName("run_GAS");
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Push1(0).Op(Instruction.MLOAD).Store(0).Return(1)).SetName("run_MLOAD");
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Push1(1).Op(Instruction.EXP).Store(0).Return(1)).SetName("run_EXP");
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Op(Instruction.ADD).Return(1)).SetName("run_underflow");
        yield return new TestCaseData(new Asm().Push1(1).Push1(2).Op(Instruction.ADD).Push1(0).Push1(0).Op(Instruction.REVERT).Return(1)).SetName("run_REVERT");
        yield return new TestCaseData(new Asm().Push1(1).Op(Instruction.JUMPDEST).Op(Instruction.CALLER).Op(Instruction.CALLVALUE).Op(Instruction.CALLDATASIZE).Op(Instruction.ADDRESS)
            .Op(Instruction.SELFBALANCE).Op(Instruction.CODESIZE).Op(Instruction.PC).Op(Instruction.RETURNDATASIZE).Push1(0).Op(Instruction.CALLDATALOAD).Op(Instruction.PUSH0).Op(Instruction.INVALID).Return(1)).SetName("run_INVALID");
        yield return new TestCaseData(FullStack(1024).Op(Instruction.DUP1).Return(1)).SetName("run_overflow");

        // Sequences at the very end of the code, whose successors are read from the padding.
        yield return new TestCaseData(new byte[] { (byte)Instruction.PUSH1, 1, (byte)Instruction.DUP1 }).SetName("DUP1_at_end");
        yield return new TestCaseData(new byte[] { (byte)Instruction.PUSH1, 1, (byte)Instruction.PUSH1 }).SetName("PUSH1_at_end");
        yield return new TestCaseData(new byte[] { (byte)Instruction.PUSH1, 1, (byte)Instruction.PUSH1, 2, (byte)Instruction.LT, (byte)Instruction.PUSH2, 0 }).SetName("LT_PUSH2_truncated");
    }

    private static Asm FullStack(int depth)
    {
        Asm asm = new();
        for (int i = 0; i < depth; i++) asm.Push1((byte)(i & 1));
        return asm;
    }

    /// <summary>Programs whose child frame runs out of gas in a run of fixed-cost opcodes, while the parent goes on.</summary>
    /// <remarks>
    /// The parent calls itself with one byte of input and 40 gas, then returns the call's result and its own gas left.
    /// The child, seeing the input, has 24 gas left for nine pushes, so the ninth overdraws, and the overdraw is noticed
    /// by what follows the pushes. The child consumes all its gas either way, so the parent sees the same.
    /// </remarks>
    private static IEnumerable<TestCaseData> ChildFramePrograms()
    {
        foreach ((string name, Instruction successor) in new[] { ("STOP", Instruction.STOP), ("CALL", Instruction.CALL), ("SSTORE", Instruction.SSTORE) })
        {
            Asm asm = new Asm().Op(Instruction.CALLDATASIZE).Push2("child").Op(Instruction.JUMPI)
                .Push1(0).Push1(0).Push1(1).Push1(0).Push1(0).Op(Instruction.ADDRESS).Push1(40).Op(Instruction.CALL)
                .Store(0).Op(Instruction.GAS).Store(0x20)
                .Push1(0x40).Push1(0).Op(Instruction.RETURN)
                .Label("child");
            for (int i = 0; i < 9; i++) asm.Push1(1);
            yield return new TestCaseData(asm.Op(successor).Return(1)).SetName($"child_run_{name}");
        }
    }

    [TestCaseSource(nameof(Programs))]
    public void Untraced_deferred_gas_matches_traced_execution(byte[] code) => AssertUntracedMatchesTraced(code, compareOpCodeCount: true);

    [Test]
    public void Untraced_deferred_sstore_matches_traced_execution() =>
        AssertUntracedMatchesTraced(
            SStoreProgram, compareOpCodeCount: true, isolateStorage: true);

    /// <remarks>
    /// The transaction succeeds, but its opcode count may differ: the untraced child may have run on to the end of its
    /// deferred run before it halted.
    /// </remarks>
    [TestCaseSource(nameof(ChildFramePrograms))]
    public void Untraced_child_overdraw_matches_traced_execution(byte[] code) => AssertUntracedMatchesTraced(code, compareOpCodeCount: false);

    private void AssertUntracedMatchesTraced(byte[] code, bool compareOpCodeCount, bool isolateStorage = false)
    {
        _traced = true;
        TestAllTracerWithOutput full = ExecuteForComparison(code, 1_000_000UL, isolateStorage);
        if (isolateStorage)
            Assert.That(full.StatusCode, Is.EqualTo(StatusCode.Success), "ample-gas SSTORE sizing run");

        // A program that fails spends the whole limit; its interesting limits all lie below the cost of a full stack.
        ulong needed = full.StatusCode == StatusCode.Success ? full.GasSpent : GasCostOf.Transaction + 3200;
        // Generic programs cover every limit; the SSTORE case supplies only its charge boundaries.
        IEnumerable<ulong> gasLimits = isolateStorage ? SStoreGasLimits(needed) : EveryGasLimitThrough(needed);
        foreach (ulong gasLimit in gasLimits)
        {
            _traced = true;
            TestAllTracerWithOutput traced = ExecuteForComparison(code, gasLimit, isolateStorage);
            int tracedCount = Machine.OpCodeCount;
            _traced = false;
            TestAllTracerWithOutput untraced = ExecuteForComparison(code, gasLimit, isolateStorage);
            int untracedCount = Machine.OpCodeCount;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(untraced.StatusCode, Is.EqualTo(traced.StatusCode), $"status at {gasLimit}");
                Assert.That(untraced.Error, Is.EqualTo(traced.Error), $"error at {gasLimit}");
                Assert.That(untraced.GasSpent, Is.EqualTo(traced.GasSpent), $"gas at {gasLimit}");
                Assert.That(untraced.ReturnValue, Is.EqualTo(traced.ReturnValue), $"output at {gasLimit}");
                // An untraced run that ran out of gas may have run on to the end of the deferred run.
                if (compareOpCodeCount && traced.StatusCode == StatusCode.Success)
                    Assert.That(untracedCount, Is.EqualTo(tracedCount), $"opcode count at {gasLimit}");
            }
        }
    }

    private static IEnumerable<ulong> EveryGasLimitThrough(ulong needed)
    {
        for (ulong gasLimit = GasCostOf.Transaction; gasLimit <= needed + 1; gasLimit++)
            yield return gasLimit;
    }

    private static IEnumerable<ulong> SStoreGasLimits(ulong needed)
    {
        SortedSet<ulong> gasLimits = [];
        // Two PUSH1s, ADD and the SSTORE key PUSH1 precede the storage operation.
        for (int charge = 0; charge <= 4; charge++)
            AddGasBoundary(gasLimits, GasCostOf.Transaction + (ulong)charge * GasCostOf.VeryLow);

        // EIP-2200's sentry is checked before the cold access and zero-to-nonzero write charges.
        AddGasBoundary(gasLimits, SStorePrefixGas + GasCostOf.CallStipend);
        AddGasBoundary(gasLimits, SStorePrefixGas + SStoreColdWriteGas);
        // RETURN charges two PUSH1s and memory expansion after SSTORE.
        AddGasBoundary(gasLimits, SStorePrefixGas + SStoreColdWriteGas + GasCostOf.VeryLow);
        AddGasBoundary(gasLimits, SStorePrefixGas + SStoreColdWriteGas + 2 * GasCostOf.VeryLow);
        AddGasBoundary(gasLimits, SStorePrefixGas + SStoreColdWriteGas + 2 * GasCostOf.VeryLow + GasCostOf.Memory);
        AddGasBoundary(gasLimits, needed);

        return gasLimits;
    }

    private static void AddGasBoundary(SortedSet<ulong> gasLimits, ulong boundary)
    {
        if (boundary > GasCostOf.Transaction)
            gasLimits.Add(boundary - 1);

        gasLimits.Add(boundary);
        gasLimits.Add(boundary + 1);
    }

    private TestAllTracerWithOutput ExecuteForComparison(byte[] code, ulong gasLimit, bool isolateStorage)
    {
        if (isolateStorage)
        {
            TestState.CreateAccountIfNotExists(Recipient, 0);
            TestState.Set(new StorageCell(Recipient, UInt256.Zero), UInt256.Zero);
            TestState.Commit(Spec);
        }

        TestAllTracerWithOutput tracer = Execute(Activation, gasLimit, code);
        if (isolateStorage)
            AssertStorage(UInt256.Zero, tracer.StatusCode == StatusCode.Success ? (UInt256)3 : UInt256.Zero);

        return tracer;
    }
}
