// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using Op = Nethermind.Evm.CodeAnalysis.BasicBlockProgram.Operation;

namespace Nethermind.Evm.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
internal class BasicBlockProgramTests
{
    private static readonly OpcodeBodySet _bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Osaka.Instance);

    private static Op Decode(CodeInfo code, int pc = 0) =>
        BasicBlockProgram.Decode(code.CodeSpan, pc, _bodies, code.JumpDestinationBitmap);

    // The destination is always PC 1. The first byte can turn it into PUSH1 data without moving any operand.
    private const string Arm = "80635b0000011461000157";
    private const string Branch = "61000157";
    private const string Mask160 = "6001600160a01b03";
    private const string Mask64 = "6001600160401b03";

    private static string CopyLoop(int back, int exit) => $"8381101561{exit:x4}57818101518382015260200161{back:x4}565b";

    private static readonly Dictionary<Op, string> _examples = new()
    {
        [Op.Selector] = Arm,
        [Op.ThreeSelectors] = Arm + Arm + Arm,
        [Op.SelectorPivot] = "80635b0000011161000157",
        [Op.ReadSelector] = "5f3560e01c",
        [Op.Jump] = "600156",
        [Op.JumpIf] = "600157",
        [Op.PushSLoad] = "600154",
        [Op.Push2] = "61023450",
        [Op.Push2Jump] = "61000156",
        [Op.Push2JumpIf] = Branch,
        [Op.DiscardJump] = "605b5061000156",
        [Op.SwapSLoad] = "905490",
        [Op.Return1] = "9056",
        [Op.Return2] = "91905056",
        [Op.Return3] = "9291505056",
        [Op.Return4] = "939250505056",
        [Op.ReturnZero] = "5f81905091905056",
        [Op.ReturnConstant] = "60ff81905091905056",
        [Op.ReturnAfterPop] = "905091905056",
        [Op.Call] = "615bfe61000156",
        [Op.CallDup] = "615bfe8f61000156",
        [Op.CallZeroDup] = "5f615bfe8061000156",
        [Op.CallConstantDup] = "60ff615bfe8061000156",
        [Op.AddJump] = "60ff0161000156",
        [Op.JumpIfZero] = "15" + Branch,
        [Op.DupJumpIf] = "8f" + Branch,
        [Op.DupJumpIfZero] = "8015" + Branch,
        [Op.Lt] = "10" + Branch,
        [Op.NotLt] = "1015" + Branch,
        [Op.DupLt] = "8010" + Branch,
        [Op.DupNotLt] = "801015" + Branch,
        [Op.DupDupLt] = "808110" + Branch,
        [Op.DupDupNotLt] = "80811015" + Branch,
        [Op.CopyLoop] = CopyLoop(1, 25),
        [Op.ReplaceSum] = "600182019150",
        [Op.Gt] = "11" + Branch,
        [Op.NotGt] = "1115" + Branch,
        [Op.DupGt] = "8011" + Branch,
        [Op.DupNotGt] = "801115" + Branch,
        [Op.DupDupGt] = "808111" + Branch,
        [Op.DupDupNotGt] = "80811115" + Branch,
        [Op.Eq] = "14" + Branch,
        [Op.NotEq] = "1415" + Branch,
        [Op.DupEq] = "8014" + Branch,
        [Op.DupNotEq] = "801415" + Branch,
        [Op.Mask160] = Mask160,
        [Op.And160] = Mask160 + "16",
        [Op.DupAnd160] = Mask160 + "8116",
        [Op.Mask64] = Mask64,
        [Op.And64] = Mask64 + "16",
        [Op.DupAnd64] = Mask64 + "8116",
        [Op.Literal160] = "73" + new string('f', 40) + "16",
        [Op.LiteralDup160] = "73" + new string('f', 40) + "8116",
        [Op.Literal64] = "67ffffffffffffffff16",
        [Op.PushAdd] = "60ff01",
        [Op.PushShift] = "60051b",
        [Op.PushDupAdd] = "60ff8f01",
        [Op.DupAdd] = "8001",
        [Op.DupDupAdd] = "808101",
        [Op.CheckedMultiply] = "8082028215828483041417",
        [Op.PushPush] = "605b60fe",
        [Op.PushDup] = "605b81",
        [Op.ImmediateKeccak] = "60405f20",
        [Op.DupLoad] = "8f35",
        [Op.Push0MLoad] = "5f51",
        [Op.Push1MLoad] = "604051",
        [Op.Push2MLoad] = "61014051",
        [Op.CheckedArrayLoad] = "81818151811061000d57fe5b6020026020010151",
        [Op.Push0MStore] = "5f52",
        [Op.Push1MStore] = "604052",
        [Op.Push2MStore] = "61014052",
        [Op.DupMStore] = "8152",
        [Op.DupDup] = "8f80",
        [Op.SwapDup] = "9f8f",
        [Op.DupSwap] = "809f",
        [Op.DupSwapPop] = "8f9050",
        [Op.Reverse] = "919091",
        [Op.Pop2] = "5050",
        [Op.Pop3] = "505050",
        [Op.Pop4] = "50505050",
        [Op.Pop5] = "5050505050",
        [Op.SwapPop] = "9f50",
        [Op.SwapPop2] = "9f5050",
        [Op.SwapPop3] = "9f505050",
        [Op.SwapPop4] = "9f50505050",
        [Op.SwapPop5] = "9f505050505050",
        [Op.SwapSwap] = "9191",
        [Op.SwapSwapPop] = "909150",
        [Op.SwapSwapPop2] = "90915050",
        [Op.SwapSwapPop3] = "9091505050"
    };

    private static IEnumerable<Op> Fusions => Enum.GetValues<Op>().Except([Op.Ordinary, Op.Decode, Op.Count]);

    [Test]
    public void Every_fusion_is_reachable_from_the_initial_map([ValueSource(nameof(Fusions))] Op operation)
    {
        CodeInfo code = new(Convert.FromHexString("5b5b" + _examples[operation]));
        BasicBlockProgram program = BasicBlockProgram.Build(code, _bodies, 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Dispatch[2], Is.EqualTo(BasicBlockProgram.Slot(Op.Decode)));
            Assert.That(Decode(code, 2), Is.EqualTo(operation));
        }
    }

    [Test]
    public void Private_slots_are_distinct_and_raw_bytes_never_dispatch_as_fusions()
    {
        byte[] raw = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        BasicBlockProgram program = BasicBlockProgram.Build(new CodeInfo(raw), _bodies, 0);
        byte[] slots = Enum.GetValues<Op>().Except([Op.Ordinary, Op.Count]).Select(BasicBlockProgram.Slot).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots, Is.Unique);
            Assert.That(slots, Has.None.EqualTo((byte)0));
            Assert.That(slots.Select(slot => (Instruction)slot).Intersect(Enum.GetValues<Instruction>()).Except([Instruction.APPROVE, Instruction.REVERT]),
                Is.EquivalentTo(new[] { Instruction.CALLSUB, Instruction.CALLDEST, Instruction.RETURNSUB, Instruction.INVALID }));
            foreach (byte slot in slots)
                Assert.That(program.Dispatch[slot], Is.EqualTo(BasicBlockProgram.Slot(Op.Decode)), $"0x{slot:x2}");
            // Ordinary handlers look ahead for MUL ADD and PUSH2 JUMP/JUMPI.
            foreach (Instruction op in new[]
            {
                Instruction.ADD, Instruction.JUMP, Instruction.JUMPI, Instruction.INVALID, Instruction.TXPARAM,
                Instruction.FRAMEDATALOAD, Instruction.FRAMEDATACOPY, Instruction.FRAMEPARAM, Instruction.HASCLAIM
            })
                Assert.That(program.Dispatch[(byte)op], Is.EqualTo((byte)op));
            Assert.That(program.Dispatch.Take(raw.Length).Intersect(Fusions.Select(BasicBlockProgram.Slot)), Is.Empty);
        }
    }

    [Test]
    public void Terminating_handlers_follow_all_undefined_dispatch_bytes()
    {
        Instruction[] instructions = Enum.GetValues<Instruction>();
        byte[] slots = new byte[256];
        int end = BasicBlockProgram.AssignSlots(instructions, slots);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots[1..end], Is.Unique);
            Assert.That(slots[end - 2], Is.EqualTo((byte)Instruction.APPROVE));
            Assert.That(slots[end - 1], Is.EqualTo((byte)Instruction.REVERT));
            Assert.That(VirtualMachine<EthereumGasPolicy>.IsRevertOpcode(_bodies[Instruction.REVERT]), Is.True);
            Assert.That(slots[1..(end - 2)].Select(slot => (Instruction)slot),
                Is.SupersetOf(Enumerable.Range(1, byte.MaxValue).Select(i => (Instruction)i).Except(instructions)));
        }
    }

    [Test]
    public void Private_slots_still_fit_with_one_more_defined_instruction()
    {
        Instruction[] instructions = Enum.GetValues<Instruction>();
        Instruction next = Enumerable.Range(1, byte.MaxValue).Select(i => (Instruction)i).Except(instructions).First();
        byte[] slots = new byte[(int)Op.Count];
        int end = BasicBlockProgram.AssignSlots([.. instructions, next], slots);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(end, Is.EqualTo(slots.Length), "Leave one spare dispatch byte for the next EVM opcode.");
            Assert.That(slots, Has.None.EqualTo((byte)next));
        }
    }

    [Test]
    public void Initial_dispatch_matches_single_byte_lookups([Values(0, 1, 15, 16, 31, 32, 63)] int tail)
    {
        // Visit every byte in mixed order, then exercise the partial vector and STOP padding.
        byte[] bytes = Enumerable.Range(0, 256 + tail).Select(i => unchecked((byte)(i * 113 + 7))).ToArray();
        byte[] expected = new byte[bytes.Length + CodeInfo.ExecutionPadding];
        for (int i = 0; i < bytes.Length; i++)
            expected[i] = BasicBlockProgram.Build(new CodeInfo(new byte[] { bytes[i] }), _bodies, 0).Dispatch[0];

        Assert.That(BasicBlockProgram.Build(new CodeInfo(bytes), _bodies, 0).Dispatch, Is.EqualTo(expected));
    }

    [Test]
    public void A_reassigned_or_unrecorded_private_slot_disables_the_program(
        [Values(null, Instruction.STOP, Instruction.ADD)] Instruction? replacement)
    {
        CodeInfo code = new(new byte[3]);
        OpcodeBody body = replacement is { } opcode ? _bodies[opcode] : OpcodeBody.Unrecorded;
        Assert.That(BasicBlockProgram.Build(code, _bodies, 0).Dispatch, Is.Not.Empty);
        foreach (Op operation in Fusions.Prepend(Op.Decode))
        {
            OpcodeBody[] entries = [.. _bodies.Bodies];
            byte slot = BasicBlockProgram.Slot(operation);
            entries[slot] = body;
            OpcodeBodySet bodies = new(entries, usesCallDestinations: false);
            Assert.That(BasicBlockProgram.Build(code, bodies, 0).Dispatch, Is.Empty, $"{operation} at 0x{slot:x2}");
        }
    }

    [TestCase(0, 0)]
    [TestCase(3, -1)]
    [TestCase(3, 3)]
    [TestCase(BasicBlockProgram.MaxCodeLength + 1, 0)]
    public void Invalid_entries_do_not_allocate_a_map(int length, int pc) =>
        Assert.That(BasicBlockProgram.Build(new CodeInfo(new byte[length]), _bodies, pc).Dispatch, Is.Empty);

    [Test]
    public void Truncated_push_can_advance_into_stop_padding_at_the_size_limit([Range(1, 32)] int width)
    {
        byte[] bytes = new byte[BasicBlockProgram.MaxCodeLength];
        bytes[^1] = (byte)((int)Instruction.PUSH0 + width);
        CodeInfo code = new(bytes);
        BasicBlockProgram program = BasicBlockProgram.Build(code, _bodies, bytes.Length - 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Decode(code, bytes.Length - 1), Is.EqualTo(Op.Ordinary));
            Assert.That(program.Dispatch, Has.Length.EqualTo(bytes.Length + CodeInfo.ExecutionPadding));
            Assert.That(program.Dispatch[bytes.Length + width], Is.EqualTo((byte)Instruction.STOP));
        }
    }

    [Test]
    public void Resuming_inside_a_pair_preserves_independent_slots_and_original_operands()
    {
        byte[] raw = [0x60, BasicBlockProgram.Slot(Op.Decode), 0x60, BasicBlockProgram.Slot(Op.PushPush), 0x01];
        CodeInfo code = new(raw.ToArray());
        BasicBlockProgram resumed = BasicBlockProgram.Build(code, _bodies, 2);
        BasicBlockProgram fresh = BasicBlockProgram.Build(code, _bodies, 0);
        resumed.Dispatch[0] = BasicBlockProgram.Slot(Decode(code));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed.BodySetId, Is.EqualTo(_bodies.Id));
            Assert.That(resumed.Dispatch[0], Is.EqualTo(BasicBlockProgram.Slot(Op.PushPush)));
            Assert.That(resumed.Dispatch[2], Is.EqualTo(BasicBlockProgram.Slot(Op.Decode)));
            Assert.That(fresh.Dispatch[0], Is.EqualTo(BasicBlockProgram.Slot(Op.Decode)));
            Assert.That(Decode(code, 2), Is.EqualTo(Op.PushAdd));
            Assert.That(code.CodeSpan.ToArray(), Is.EqualTo(raw));
        }
    }

    [Test]
    public void Fork_rules_gate_only_the_affected_patterns()
    {
        OpcodeBodySet byzantium = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Byzantium.Instance);
        OpcodeBodySet paris = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Paris.Instance);
        OpcodeBodySet subroutines = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(new Osaka { IsEip7979Enabled = true });
        OpcodeBodySet metered = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(new Osaka { IsEip8279Enabled = true });
        OpcodeBodySet transient = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(new Osaka { IsEip8360Enabled = true });
        CodeInfo selector = new(Convert.FromHexString("60003560e01c"));
        using (Assert.EnterMultipleScope())
        {
            foreach (OpcodeBodySet bodies in new[] { byzantium, metered, transient })
            {
                Assert.That(BasicBlockProgram.Decode(Convert.FromHexString("600154"), 0, bodies, []), Is.EqualTo(Op.Ordinary));
                Assert.That(BasicBlockProgram.Decode(Convert.FromHexString("905490"), 0, bodies, []), Is.EqualTo(Op.Ordinary));
            }
            Assert.That(BasicBlockProgram.Build(selector, subroutines, 0).Dispatch, Is.Empty);
            Assert.That(BasicBlockProgram.Decode(selector.CodeSpan, 0, byzantium, []), Is.EqualTo(Op.Ordinary));
            Assert.That(BasicBlockProgram.Decode(selector.CodeSpan, 0, paris, []), Is.EqualTo(Op.ReadSelector));
            Assert.That(BasicBlockProgram.Decode(Convert.FromHexString(Mask160), 0, byzantium, []), Is.EqualTo(Op.PushPush));
            Assert.That(BasicBlockProgram.Decode(Convert.FromHexString(_examples[Op.ReturnZero]), 0, paris, []), Is.EqualTo(Op.Ordinary));
            Assert.That(BasicBlockProgram.Decode(Convert.FromHexString("60405f20"), 0, paris, []), Is.EqualTo(Op.Ordinary));
            Assert.That(BasicBlockProgram.Decode(Convert.FromHexString("6040600020"), 0, paris, []), Is.EqualTo(Op.ImmediateKeccak));
        }
    }

    [TestCase("600156", Op.Jump)]
    [TestCase("600157", Op.JumpIf)]
    [TestCase("605b5061000156", Op.DiscardJump)]
    [TestCase("61abcd50600157", Op.Push2)]
    [TestCase("605b5061000157", Op.Ordinary)]
    [TestCase("50505050505050", Op.Pop5)]
    [TestCase("90915050505050", Op.SwapSwapPop3)]
    [TestCase("60205f20", Op.ImmediateKeccak)]
    [TestCase("60405f20", Op.ImmediateKeccak)]
    [TestCase("6020608020", Op.ImmediateKeccak)]
    [TestCase("6040602020", Op.ImmediateKeccak)]
    [TestCase("60209020", Op.ImmediateKeccak)]
    [TestCase("60409020", Op.ImmediateKeccak)]
    [TestCase("600060409020", Op.Ordinary)]
    [TestCase("60309020", Op.Ordinary)]
    [TestCase("60305f20", Op.Ordinary)]
    [TestCase("60051b", Op.PushShift)]
    [TestCase("60ff1c", Op.PushShift)]
    [TestCase("73ffffffffffffffffffffffffffffffffffffffff8f16", Op.LiteralDup160)]
    [TestCase("73ffffffffffffffffffffffffffffffffffffffff8016", Op.Ordinary)]
    public void Dedicated_jumps_capped_pops_and_new_fusions_decode_expected_shapes(string hex, Op expected) =>
        Assert.That(Decode(new CodeInfo(Convert.FromHexString("5b5b" + hex)), 2), Is.EqualTo(expected));

    [TestCase("60fe80", Op.PushDup)]
    [TestCase("60fe8035", Op.PushDup)]
    [TestCase("60fe8051", Op.PushDup)]
    [TestCase("60fe8052", Op.PushDup)]
    [TestCase("60fe8082", Op.Ordinary)] // DUP1 DUP3
    [TestCase("60fe8001", Op.Ordinary)] // DUP1 ADD
    public void Push_dup1_preserves_existing_fusions(string hex, Op expected) =>
        Assert.That(Decode(new CodeInfo(Convert.FromHexString(hex))), Is.EqualTo(expected));

    [Test]
    public void A_partial_multiplication_check_keeps_the_duplicates(
        [Values("80820282158284830414", "8082028215828483041416", "8082028115838483041417", "8182028215828483041417")] string hex) =>
        Assert.That(Decode(new CodeInfo(Convert.FromHexString(hex))), Is.EqualTo(Op.DupDup));

    [Test]
    public void An_array_read_requires_the_complete_load_at_a_valid_target(
        [Values("605b6020026020010151", "fe5b60200260200101", "fe5b6020026040010151", "fe5b6020026020010152")] string target)
    {
        CodeInfo code = new(Convert.FromHexString("81818151811061000b57" + target));
        Assert.That(Decode(code), Is.EqualTo(Op.DupDup));
    }

    [TestCase(0, 25, Op.DupDupNotLt)] // A valid back edge to a different JUMPDEST.
    [TestCase(1, 24, Op.DupDup)] // The exit points at JUMP instead of JUMPDEST.
    public void A_copy_loop_requires_its_own_back_edge_and_a_valid_exit(int back, int exit, Op expected)
    {
        CodeInfo code = new(Convert.FromHexString("5b5b" + CopyLoop(back, exit)));
        Assert.That(Decode(code, 2), Is.EqualTo(expected));
    }

    [TestCase(Op.Jump, Op.Ordinary)]
    [TestCase(Op.Call, Op.Push2)]
    [TestCase(Op.AddJump, Op.PushAdd)]
    [TestCase(Op.DupDupLt, Op.DupDup)]
    [TestCase(Op.CopyLoop, Op.DupDupNotLt)]
    public void A_jump_into_push_data_can_only_fuse_a_safe_prefix(Op operation, Op expected)
    {
        CodeInfo code = new(Convert.FromHexString("605b" + _examples[operation]));
        Assert.That(Decode(code, 2), Is.EqualTo(expected));
    }

    [Test]
    public void Push2_only_specializes_valid_jumps_and_keeps_the_jump_entry([Values(Instruction.JUMP, Instruction.JUMPI)] Instruction jump)
    {
        byte[] bytes = [0x5b, 0x61, 0, 0, (byte)jump];
        CodeInfo code = new(bytes);
        byte[] invalid = [0x60, 0x5b, 0x61, 0, 1, (byte)jump];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Decode(code, 1), Is.EqualTo(jump == Instruction.JUMP ? Op.Push2Jump : Op.Push2JumpIf));
            Assert.That(Decode(new CodeInfo(invalid), 2), Is.EqualTo(Op.Ordinary));
            Assert.That(BasicBlockProgram.Build(code, _bodies, 1).Dispatch[4], Is.EqualTo((byte)jump));
        }
    }

    [TestCase(0, Op.Ordinary)]
    [TestCase(1, Op.Selector)]
    [TestCase(2, Op.Selector)]
    public void Three_selectors_require_three_valid_destinations(int arm, Op expected)
    {
        byte[] bytes = Convert.FromHexString("5b5b" + Arm + Arm + Arm);
        bytes[2 + arm * BasicBlockProgram.SelectorBytes + 9] = 4; // A JUMPDEST byte in the first PUSH4.
        Assert.That(Decode(new CodeInfo(bytes), 2), Is.EqualTo(expected));
    }

    [TestCase("10600157", Op.Lt)]
    [TestCase("1015600157", Op.NotLt)]
    [TestCase("11600157", Op.Gt)]
    [TestCase("1115600157", Op.NotGt)]
    [TestCase("14600157", Op.Eq)]
    [TestCase("1415600157", Op.NotEq)]
    public void Conditional_branches_also_fuse_push1_targets(string hex, Op expected)
    {
        CodeInfo valid = new(Convert.FromHexString("5b5b" + hex));
        CodeInfo invalid = new(Convert.FromHexString("605b" + hex));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Decode(valid, 2), Is.EqualTo(expected));
            Assert.That(Decode(invalid, 2), Is.EqualTo(Op.Ordinary));
        }
    }

    [Test]
    public void Invalid_extended_immediates_do_not_hide_later_jump_targets(
        [Values(Instruction.DUPN, Instruction.SWAPN, Instruction.EXCHANGE)] Instruction extended)
    {
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(new Osaka { IsEip8024Enabled = true });
        byte[] bytes = [0x60, 6, 0x56, (byte)extended, 0x60, 0x7f, 0x5b];
        CodeInfo code = new(bytes);
        BasicBlockProgram program = BasicBlockProgram.Build(code, bodies, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(program.Dispatch[3], Is.EqualTo((byte)extended));
            Assert.That(BasicBlockProgram.Decode(code.CodeSpan, 0, bodies, code.JumpDestinationBitmap), Is.EqualTo(Op.Jump));
        }
    }
}
