// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class FixedRunTests
{
    private static readonly OpcodeBodySet _bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Osaka.Instance);

    private static bool TryBuild(ReadOnlySpan<byte> code, int start, OpcodeBodySet bodies, out FixedRun run) =>
        FixedRun.TryBuild(code, start, bodies, stackalloc nint[FixedRun.MaxCount], out _, out run);

    private static FixedRun Build(ReadOnlySpan<byte> code, int start = 0)
    {
        Assert.That(TryBuild(code, start, _bodies, out FixedRun run), Is.True);
        return run;
    }

    [Test]
    public void Entry_checks_cover_the_deepest_read_and_highest_temporary_slot()
    {
        FixedRun run = Build([(byte)Instruction.STOP, (byte)Instruction.POP, (byte)Instruction.SWAP16, (byte)Instruction.DUP2,
            (byte)Instruction.PUSH0, (byte)Instruction.PUSH2, (byte)Instruction.JUMPDEST, (byte)Instruction.JUMPI, (byte)Instruction.ADD], 1);
        BasicBlockProgram.Entry entry = new(run, 0, run.Emitted + 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((run.Start, run.End, (int)run.Count, run.Cost), Is.EqualTo((1, 9, 6, 16UL)));
            Assert.That(((int)run.Need, (int)run.Peak, (int)run.Delta), Is.EqualTo((18, 2, 1)));
            Assert.That(entry.CanEnter(17, 16), Is.False);
            Assert.That(entry.CanEnter(18, 16), Is.True);
            Assert.That(entry.CanEnter(1022, 16), Is.True);
            Assert.That(entry.CanEnter(1023, 16), Is.False);
            Assert.That(entry.CanEnter(18, 15), Is.False);
        }
    }

    [Test]
    public void Truncated_push_advances_its_declared_width_without_counting_padding([Range(1, 32)] int width)
    {
        FixedRun run = Build([(byte)((int)Instruction.PUSH0 + width)]);
        Assert.That((run.End, (int)run.Count, run.Cost), Is.EqualTo((1 + width, 1, 3UL)));
    }

    [Test]
    public void Each_marker_and_its_suffix_have_separate_entries()
    {
        byte[] code = [(byte)Instruction.PC, (byte)Instruction.JUMPDEST, (byte)Instruction.JUMPDEST, (byte)Instruction.PC];
        for (int pc = 0; pc < code.Length; pc++)
        {
            FixedRun run = Build(code, pc);
            Assert.That((run.End, run.Cost), Is.EqualTo((pc + 1, pc is 1 or 2 ? 1UL : 2UL)));
        }
    }

    [Test]
    public void Gas_observes_only_charges_through_itself()
    {
        FixedRun run = Build([(byte)Instruction.PUSH1, 7, (byte)Instruction.GAS, (byte)Instruction.ADD]);
        Assert.That((run.End, (int)run.Count, run.Cost), Is.EqualTo((3, 2, 5UL)));
    }

    [Test]
    public void Leaves_fused_pairs_to_dispatch([Values(Instruction.JUMP, Instruction.JUMPI, Instruction.ADD)] Instruction follower)
    {
        byte[] code = follower == Instruction.ADD
            ? [(byte)Instruction.PC, (byte)Instruction.MUL, (byte)follower]
            : [(byte)Instruction.PC, (byte)Instruction.PUSH2, 0, 0, (byte)follower];
        Assert.That(Build(code).End, Is.EqualTo(1));
    }

    [Test]
    public void Stops_before_unsupported_bodies([Values(Instruction.STOP, Instruction.SSTORE, Instruction.MLOAD, Instruction.JUMP,
        Instruction.JUMPI, Instruction.EXTCODESIZE, (Instruction)0x0c)] Instruction op)
    {
        byte[] code = [(byte)Instruction.PC, (byte)op, (byte)Instruction.PC];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Build(code).End, Is.EqualTo(1));
            Assert.That(TryBuild(code, 1, _bodies, out _), Is.False);
        }
    }

    [Test]
    public void Uses_the_active_fork_and_declines_call_destinations()
    {
        byte[] code = [(byte)Instruction.PUSH0];
        OpcodeBodySet paris = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Paris.Instance);
        OpcodeBodySet subroutines = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(new Osaka { IsEip7979Enabled = true });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TryBuild(code, 0, paris, out _), Is.False);
            Assert.That(TryBuild(code, 0, _bodies, out _), Is.True);
            Assert.That(TryBuild(code, 0, subroutines, out _), Is.False);
        }
    }

    [Test]
    public void Splits_long_runs_at_the_instruction_limit()
    {
        byte[] code = new byte[129];
        Array.Fill(code, (byte)Instruction.PUSH0);
        FixedRun run = Build(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((run.End, (int)run.Count, (int)run.Peak, (int)run.Delta, run.Cost), Is.EqualTo((128, 128, 128, 128, 256UL)));
            Assert.That(Build(code, run.End).End, Is.EqualTo(code.Length));
        }
    }
}
