// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BasicBlockProgramTests
{
    private static readonly OpcodeBodySet _bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Osaka.Instance);
    private static readonly nint _finish = VirtualMachine<EthereumGasPolicy>.FinishRunHandler;
    private static readonly nint _finishPlain = VirtualMachine<EthereumGasPolicy>.FinishPlainHandler;

    private static BasicBlockProgram Build(byte[] code, int start = 0) =>
        BasicBlockProgram.Build(new CodeInfo(code), _bodies, start);

    [Test]
    public void Resume_and_gas_split_produce_independent_terminated_streams()
    {
        byte[] code = [0x00, 0x60, 0x5b, 0x61, 0x56, 0x5b, 0x01, 0x5a, 0x58, 0x5f, 0x7f];
        BasicBlockProgram program = Build(code, 1);
        ushort[] index = new ushort[code.Length + CodeInfo.ExecutionPadding];
        index[1] = 1;
        index[8] = 2;
        static nint Handler(Instruction op) => _bodies.Bodies[(byte)op].Prepaid;
        nint[] expected =
        [
            Handler(Instruction.PUSH1), Handler(Instruction.PUSH2), Handler(Instruction.ADD), Handler(Instruction.GAS), _finish,
            Handler(Instruction.PC), Handler(Instruction.PUSH0), Handler(Instruction.PUSH32), _finishPlain
        ];
        Assert.That(FixedRun.TryBuild(code, 8, _bodies, stackalloc nint[FixedRun.MaxCount], out _, out FixedRun suffix), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Unsafe.SizeOf<BasicBlockProgram.Entry>(), Is.EqualTo(16));
            Assert.That(_finishPlain, Is.Not.EqualTo(_finish));
            Assert.That(program.BodySetId, Is.EqualTo(_bodies.Id));
            Assert.That(program.Index, Is.EqualTo(index));
            Assert.That(program.Handlers, Is.EqualTo(expected));
            Assert.That(program.Handlers, Has.None.EqualTo((nint)0));
            Assert.That(program.Entries[0], Is.EqualTo(default(BasicBlockProgram.Entry)));
            Assert.That(program.Entries[1].Offset, Is.Zero);
            Assert.That(program.Entries[1].HandlerCount, Is.EqualTo(5));
            Assert.That(program.Entries[2].Offset, Is.EqualTo(5));
            Assert.That(program.Entries[2].Count, Is.EqualTo(suffix.Count));
            Assert.That(suffix.End, Is.EqualTo(code.Length + 32));
        }
    }

    [Test]
    public void Admission_on_resume_also_covers_future_frame_entries([Values] bool shortTail)
    {
        byte[] tail = shortTail ? [0x50, 0x00] : [0x50, 0x58, 0x58, 0x01, 0x00];
        BasicBlockProgram program = Build([0x5f, 0x5f, 0x5f, 0x5f, 0x60, 0x80, 0x5a, (byte)Instruction.STATICCALL, .. tail], 8);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[0], Is.Not.Zero);
            Assert.That(program.Index[8], Is.EqualTo(shortTail ? 0 : 1));
        }
    }

    [Test]
    public void Constant_jump_follows_the_taken_edge_once_and_only_jumpi_falls_through(
        [Range(1, 4)] int width, [Values(Instruction.JUMP, Instruction.JUMPI)] Instruction jump)
    {
        byte[] code = new byte[17];
        code[0] = (byte)((int)Instruction.PUSH0 + width);
        code[width] = 10;
        code[width + 1] = (byte)jump;
        code.AsSpan(width + 2, 3).Fill((byte)Instruction.PC);
        // JUMPDEST, PUSH0, PUSH0, ADD, PUSH1 10, JUMP back to the same marker.
        new byte[] { 0x5b, 0x5f, 0x5f, 0x01, 0x60, 10, 0x56 }.CopyTo(code, 10);
        BasicBlockProgram program = Build(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[width + 2] != 0, Is.EqualTo(jump == Instruction.JUMPI));
            Assert.That(program.Index[10], Is.Zero);
            Assert.That(program.Index[11], Is.Not.Zero);
            Assert.That(program.Entries, Has.Length.EqualTo(jump == Instruction.JUMPI ? 3 : 2));
        }
    }

    [Test]
    public void A_prepaid_jump_includes_the_temporary_push_and_landing_marker([Values] bool conditional)
    {
        Instruction op = conditional ? Instruction.JUMPI : Instruction.JUMP;
        BasicBlockProgram program = Build([0x58, 0x61, 0, 5, (byte)op, 0x5b]);
        BasicBlockProgram.Entry entry = program.Entries[program.Index[0]];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Count, Is.EqualTo(4));
            Assert.That(entry.Cost, Is.EqualTo(conditional ? 16UL : 14UL));
            Assert.That(entry.CanEnter(1022, entry.Cost), Is.True);
            Assert.That(entry.CanEnter(1023, entry.Cost), Is.False);
            Assert.That(program.Handlers[1], Is.EqualTo(VirtualMachine<EthereumGasPolicy>.PrepaidJumpHandler(conditional)));
            Assert.That(program.Handlers[2], Is.EqualTo((nint)6));
        }
    }

    [Test]
    public void Selector_chains_share_stack_bounds_and_a_single_marker([Values(1, 2, 25, 26)] int arms)
    {
        int target = 11 * arms;
        byte[] code = new byte[target + 1];
        for (int i = 0; i < arms; i++)
        {
            ReadOnlySpan<byte> arm = [0x80, 0x63, 0x5b, 0, 0, (byte)i, 0x14, 0x61, (byte)(target >> 8), (byte)target, 0x57];
            arm.CopyTo(code.AsSpan(11 * i));
        }
        code[target] = (byte)Instruction.JUMPDEST;

        BasicBlockProgram program = Build(code);
        BasicBlockProgram.Entry entry = program.Entries[program.Index[0]];
        int included = Math.Min(25, arms);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Count, Is.EqualTo(5 * included + 1));
            Assert.That(entry.HandlerCount, Is.EqualTo(1));
            Assert.That(entry.Cost, Is.EqualTo((ulong)(22 * included + 1)));
            Assert.That(entry.CanEnter(0, entry.Cost), Is.False);
            Assert.That(entry.CanEnter(1, entry.Cost), Is.True);
            Assert.That(entry.CanEnter(1023, entry.Cost), Is.False);
            Assert.That(program.Handlers[0], Is.EqualTo(VirtualMachine<EthereumGasPolicy>.SelectorHandler(arms > 1)));
            Assert.That(program.Handlers[1], Is.EqualTo((nint)(arms == 1 ? target + 1 : included)));
            Assert.That(program.Entries, Has.Length.EqualTo(arms <= 25 ? 2 : 3));
        }
    }

    [Test]
    public void A_gt_pivot_leaves_the_following_equality_arm_to_a_separate_run()
    {
        BasicBlockProgram program = Build([
            0x80, 0x63, 0x80, 0, 0, 1, 0x11, 0x61, 0, 22, 0x57,
            0x80, 0x63, 0x80, 0, 0, 1, 0x14, 0x61, 0, 22, 0x57, 0x5b
        ]);
        nint[] expected =
        [
            VirtualMachine<EthereumGasPolicy>.GreaterSelectorHandler, 23,
            VirtualMachine<EthereumGasPolicy>.SelectorHandler(false), 23
        ];
        Assert.That(program.Handlers, Is.EqualTo(expected));
    }

    [Test]
    public void Selector_bytes_in_a_push_immediate_do_not_form_a_selector_arm([Values(Instruction.EQ, Instruction.GT)] Instruction op)
    {
        BasicBlockProgram program = Build([0x58, 0x58, 0x65, 0x80, 0x63, 0, 0, 0, 1, (byte)op, 0x61, 0, 14, 0x57, 0x5b]);
        Assert.That(program.Handlers[4], Is.EqualTo(VirtualMachine<EthereumGasPolicy>.PrepaidJumpHandler(true)));
    }

    [Test]
    public void Inverted_comparison_preserves_the_original_entry_bounds()
    {
        BasicBlockProgram program = Build([0x10, 0x15, 0x61, 0, 6, 0x57, 0x5b]);
        BasicBlockProgram.Entry entry = program.Entries[program.Index[0]];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Handlers, Is.EqualTo(new nint[] { VirtualMachine<EthereumGasPolicy>.InvertedLtHandler, 7 }));
            Assert.That(((int)entry.Count, entry.Cost), Is.EqualTo((5, 20UL)));
            Assert.That(entry.CanEnter(1, 20), Is.False);
            Assert.That(entry.CanEnter(2, 20), Is.True);
            Assert.That(entry.CanEnter(1024, 20), Is.True);
        }
    }

    [Test]
    public void Mask_fusion_stops_at_the_run_boundary()
    {
        byte[] prefix = new byte[FixedRun.MaxCount - 5];
        Array.Fill(prefix, (byte)Instruction.PC);
        BasicBlockProgram program = Build([.. prefix, 0x60, 1, 0x60, 1, 0x60, 64, 0x1b, 0x03, 0x16, 0x58, 0x58]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Entries[1].Count, Is.EqualTo(FixedRun.MaxCount));
            Assert.That(program.Entries[1].HandlerCount, Is.EqualTo(prefix.Length + 2));
            Assert.That(program.Handlers[prefix.Length], Is.EqualTo(VirtualMachine<EthereumGasPolicy>.MaskHandler(64, and: false)));
            Assert.That(program.Handlers[program.Entries[2].Offset], Is.EqualTo(_bodies[Instruction.AND].Prepaid));
        }
    }

    [Test]
    public void Swap_pop_only_fuses_inside_a_run_and_keeps_its_depth_check([Range(1, 16)] int depth)
    {
        byte[] prefix = new byte[FixedRun.MaxCount - 1];
        Array.Fill(prefix, (byte)Instruction.PC);
        Instruction swap = (Instruction)((int)Instruction.SWAP1 + depth - 1);
        BasicBlockProgram program = Build([.. prefix, (byte)swap, 0x50, 0x90, (byte)swap, 0x50]);
        BasicBlockProgram.Entry second = program.Entries[2];
        nint[] tail =
        [
            _bodies[swap].Prepaid, _finish, _bodies[Instruction.POP].Prepaid, _bodies[Instruction.SWAP1].Prepaid,
            VirtualMachine<EthereumGasPolicy>.SwapPopHandler, _finishPlain
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Handlers[prefix.Length..], Is.EqualTo(tail));
            Assert.That(((int)second.Count, second.Cost), Is.EqualTo((4, 10UL)));
            Assert.That(second.CanEnter(depth + 1, 10), Is.False);
            Assert.That(second.CanEnter(depth + 2, 10), Is.True);
        }
    }

    [Test]
    public void Pop_groups_restart_after_a_swap_pop_and_after_four_pops()
    {
        BasicBlockProgram program = Build([0x96, 0x50, 0x50, 0x50, 0x50, 0x50, 0x50, 0x50, 0x58, 0x50, 0x50, 0x50]);
        static nint Pops(int count) => VirtualMachine<EthereumGasPolicy>.PopsHandler(count);
        nint[] expected =
        [
            VirtualMachine<EthereumGasPolicy>.SwapPopHandler, Pops(4), Pops(2), _bodies[Instruction.PC].Prepaid, Pops(3), _finishPlain
        ];
        BasicBlockProgram.Entry entry = program.Entries[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Handlers, Is.EqualTo(expected));
            Assert.That(((int)entry.Count, (int)entry.Need, entry.Cost), Is.EqualTo((12, 9, 25UL)));
        }
    }

    [Test]
    public void Selector_load_keeps_the_temporary_shift_slot([Values] bool push0)
    {
        byte[] zero = push0 ? [0x5f] : [0x60, 0];
        BasicBlockProgram program = Build([.. zero, 0x35, 0x60, 224, 0x1c]);
        BasicBlockProgram.Entry entry = program.Entries[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Handlers, Is.EqualTo(new[] { VirtualMachine<EthereumGasPolicy>.SelectorLoadHandler(push0), _finishPlain }));
            Assert.That(((int)entry.Count, entry.Cost), Is.EqualTo((4, push0 ? 11UL : 12UL)));
            Assert.That(entry.CanEnter(1022, entry.Cost), Is.True);
            Assert.That(entry.CanEnter(1023, entry.Cost), Is.False);
        }
    }

    [TestCase(new byte[] { 0x60, 0x5f, 0x35, 0x60, 224, 0x1c })] // PUSH1 95.
    [TestCase(new byte[] { 0x5f, 0x35, 0x60, 223, 0x1c })]
    [TestCase(new byte[] { 0x58, 0x58, 0x63, 0x5f, 0x35, 0x60, 224, 0x1c })] // PUSH4 data.
    public void Selector_load_requires_exact_instructions(byte[] code) =>
        Assert.That(Build(code).Handlers, Has.Length.EqualTo(5));

    [TestCase(new byte[] { 0x60, 1, 0x60, 1, 0x60, 160, 0x1b, 0x03 })]
    [TestCase(new byte[] { 0x60, 0, 0x35, 0x60, 224, 0x1c })]
    public void Fusion_requires_an_enabled_shift(byte[] code)
    {
        OpcodeBodySet byzantium = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Byzantium.Instance);
        BasicBlockProgram program = BasicBlockProgram.Build(new CodeInfo(code), byzantium, 0);
        Assert.That(((int)program.Entries[1].Count, program.Handlers.Length), Is.EqualTo((3, 4)));
    }

    [Test]
    public void Gas_ends_the_charge_even_before_a_validated_jump()
    {
        BasicBlockProgram program = Build([0x5f, 0x50, 0x5a, 0x61, 0, 7, 0x57, 0x5b]);
        BasicBlockProgram.Entry entry = program.Entries[program.Index[0]];
        Assert.That((entry.Cost, (int)entry.Count, program.Handlers[^1]), Is.EqualTo((6UL, 3, _finishPlain)));
    }

    [Test]
    public void An_invalid_constant_target_in_push_data_leaves_the_conditional_fallthrough()
    {
        BasicBlockProgram program = Build([0x61, 0, 9, 0x57, 0x58, 0x58, 1, 0, 0x60, 0x5b, 0x58, 0x58, 1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[4], Is.Not.Zero);
            Assert.That(program.Index[10], Is.Zero);
        }
    }

    [Test]
    public void Computed_jumps_visit_multiple_destinations_per_word_and_skip_empty_words()
    {
        byte[] code = new byte[197];
        code[0] = (byte)Instruction.JUMP;
        int[] markers = [1, 63, 70, 192];
        foreach (int marker in markers)
        {
            code[marker] = (byte)Instruction.JUMPDEST;
            code.AsSpan(marker + 1, 3).Fill((byte)Instruction.PC);
        }

        BasicBlockProgram program = Build(code);
        using (Assert.EnterMultipleScope())
        {
            foreach (int marker in markers)
                Assert.That(program.Index[marker + 1], Is.Not.Zero);
            Assert.That(program.Entries, Has.Length.EqualTo(markers.Length + 1));
        }
    }

    [Test]
    public void A_computed_jump_includes_only_legal_markers()
    {
        BasicBlockProgram program = Build([0x56, 0x60, 0x5b, 0x58, 0x58, 1, 0, 0x5b, 0x5b, 0x58, 0x58, 1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[3], Is.Zero);
            Assert.That(program.Index[9], Is.Not.Zero);
        }
    }

    [Test]
    public void Memory_setup_can_resume_after_each_guard([Values] bool nonpayable)
    {
        byte[] guard = nonpayable ? [0x34, 0x80, 0x15, 0x61, 0, 13, 0x57, 0, 0x5b, 0x50] : [];
        BasicBlockProgram program = Build([0x60, 0x80, 0x60, 0x40, 0x52, .. guard, 0x60, 4, 0x36, 0x10, 0x61, 0, 0, 0x57, 0x58, 0x58, 1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[5], Is.Not.Zero);
            if (nonpayable) Assert.That(program.Index[15], Is.Not.Zero);
            Assert.That(program.Index[13 + guard.Length], Is.Not.Zero);
        }
    }

    [Test]
    public void Multiply_add_requires_three_operands_and_stops_at_a_run_boundary([Values] bool split)
    {
        byte[] prefix = new byte[split ? FixedRun.MaxCount - 1 : 0];
        Array.Fill(prefix, (byte)Instruction.PC);
        BasicBlockProgram program = Build([.. prefix, 0x02, 0x01, 0x58, 0x58]);
        nint[] expected = split
            ? [_bodies[Instruction.MUL].Prepaid, _finish, _bodies[Instruction.ADD].Prepaid]
            : [VirtualMachine<EthereumGasPolicy>.MultiplyAddHandler];
        BasicBlockProgram.Entry entry = program.Entries[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Handlers.AsSpan(prefix.Length, expected.Length).ToArray(), Is.EqualTo(expected));
            if (!split)
                Assert.That(((int)entry.Need, (int)entry.Count, entry.Cost), Is.EqualTo((3, 4, 12UL)));
        }
    }

    [TestCase(Instruction.EXTCODESIZE, Instruction.ISZERO, false)]
    [TestCase(Instruction.EXTCODESIZE, Instruction.GT, true)]
    [TestCase(Instruction.EXTCODESIZE, Instruction.EQ, true)]
    public void Plain_pairs_resume_at_each_possible_successor(Instruction first, Instruction second, bool conditional)
    {
        BasicBlockProgram program = Build([(byte)first, (byte)second, 0x58, 0x58, 1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[1] != 0, Is.EqualTo(conditional));
            Assert.That(program.Index[2], Is.Not.Zero);
        }
    }

    [Test]
    public void Extended_stack_operations_skip_the_immediate([Values(Instruction.DUPN, Instruction.SWAPN, Instruction.EXCHANGE)] Instruction op)
    {
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(new Osaka { IsEip8024Enabled = true });
        CodeInfo code = new(new byte[] { (byte)op, 1, 0x58, 0x58, 1 });
        BasicBlockProgram program = BasicBlockProgram.Build(code, bodies, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[1], Is.Zero);
            Assert.That(program.Index[2], Is.Not.Zero);
        }
    }

    [Test]
    public void The_last_run_can_finish_in_the_padding_of_maximum_length_code()
    {
        byte[] code = new byte[BasicBlockProgram.MaxCodeLength];
        int start = code.Length - 6;
        new byte[] { 0x58, 0x58, 0x5a, 0x58, 0x58, 0x7f }.CopyTo(code, start);
        BasicBlockProgram program = Build(code, start);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Handlers[3], Is.EqualTo(_finish));
            Assert.That(program.Handlers[^1], Is.EqualTo(_finishPlain));
        }
    }

    [Test]
    public void The_run_budget_covers_fallthrough_before_deferred_targets()
    {
        byte[] code = new byte[2048];
        new byte[] { 0x61, 0x07, 0xfc, 0x57 }.CopyTo(code, 0);
        for (int i = 4; i < 4 + 3 * 512; i += 3)
        {
            code[i] = code[i + 1] = (byte)Instruction.PC;
            code[i + 2] = (byte)Instruction.GAS;
        }
        new byte[] { 0x5b, 0x58, 0x58, 0x58 }.CopyTo(code, 0x7fc);
        BasicBlockProgram program = Build(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index[4], Is.EqualTo(1));
            Assert.That(program.Index[4 + 3 * 511], Is.EqualTo(512));
            Assert.That(program.Index[0x7fd], Is.Zero);
            Assert.That(program.Handlers[^1], Is.EqualTo(_finishPlain));
        }
    }

    [TestCase(3, 512)]
    [TestCase(31, 128)]
    [TestCase(FixedRun.MaxCount, 31)]
    public void Bounds_headers_and_handler_slots(int width, int runs)
    {
        byte[] code = new byte[BasicBlockProgram.MaxCodeLength];
        Array.Fill(code, (byte)Instruction.PC);
        for (int i = width - 1; i < code.Length; i += width) code[i] = (byte)Instruction.GAS;
        BasicBlockProgram program = Build(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Entries, Has.Length.EqualTo(runs + 1));
            Assert.That(program.Entries[1].HandlerCount, Is.EqualTo(width + 1));
            Assert.That(program.Handlers, Has.Length.EqualTo((width + 1) * runs));
        }
    }

    [Test]
    public void No_dense_index_for_short_runs_or_oversized_code([Values] bool oversized)
    {
        byte[] code = new byte[BasicBlockProgram.MaxCodeLength + (oversized ? 1 : 0)];
        code.AsSpan(0, oversized ? 3 : 2).Fill((byte)Instruction.PC);
        BasicBlockProgram program = Build(code);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Index, Is.Empty);
            Assert.That(program.Handlers, Is.Empty);
        }
    }
}
