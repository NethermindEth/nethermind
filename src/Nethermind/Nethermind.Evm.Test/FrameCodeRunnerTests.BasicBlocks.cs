// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public partial class FrameCodeRunnerTests
{
    private Outcome AssertSameFrame(CodeInfo code, IReleaseSpec spec, ulong gas = 1_000_000, byte[]? input = null)
    {
        Outcome expected = Run(code, spec, new(cancelable: true), gas, input, bare: true);
        Outcome actual = Run(code, spec, new(cancelable: true), gas, input);
        Assert.That(actual, Is.EqualTo(expected), $"Gas {gas}, code {Convert.ToHexString(code.CodeSpan)}");
        return actual;
    }

    [Test]
    public void Basic_blocks_do_not_execute_undefined_bytes_as_handlers()
    {
        OpcodeBodySet bodies = VirtualMachine<EthereumGasPolicy>.GetOpcodeBodySet(Spec);
        _runner.Inner = new BasicBlockRunner(0);
        for (int op = 0; op <= byte.MaxValue; op++)
        {
            if (bodies[(Instruction)op].IsDefined && op != (byte)Instruction.INVALID) continue;

            // At nine gas INVALID cannot pay its charge. Undefined bytes still fail as bad instructions.
            CodeInfo code = new(Bytes.FromHexString($"6001600201{op:x2}00"));
            Outcome first = AssertSameFrame(code, Spec);
            Outcome repeated = AssertSameFrame(code, Spec, 9);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(PublishedProgram(code).Dispatch[0], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.PushPush)));
                Assert.That(first.OpCodes, Is.EqualTo(4));
                Assert.That(repeated.OpCodes, Is.EqualTo(4));
                Assert.That(repeated.Exception, Is.EqualTo(op == (byte)Instruction.INVALID
                    ? EvmExceptionType.OutOfGas : EvmExceptionType.BadInstruction));
            }
        }
    }

    [Test]
    public void Basic_blocks_keep_original_code_visible_to_codecopy()
    {
        // Execute PUSH1 PUSH1 ADD POP before returning CODECOPY(0, 0, CODESIZE).
        byte[] bytes = [.. Bytes.FromHexString("600160020150385f5f39385ff3"), .. Enumerable.Range(0, 256).Select(i => (byte)i)];
        CodeInfo code = new(bytes);
        _runner.Inner = new BasicBlockRunner(0);

        AssertSameFrame(code, Spec);
        Assert.That(AssertSameFrame(code, Spec).Output, Is.EqualTo(bytes.ToHexString()));
    }

    [Test]
    public void Basic_blocks_keep_push_data_out_of_dispatch([Values("60", "615b", "67fbf9", "735b61", "7ff95bfe")] string tail)
    {
        CodeInfo code = new(Bytes.FromHexString("6001600201" + tail));
        _runner.Inner = new BasicBlockRunner(0);

        AssertSameFrame(code, Spec, 11);
        Assert.That(AssertSameFrame(code, Spec, 12).OpCodes, Is.EqualTo(4));
    }

    [Test]
    public void Basic_blocks_recheck_shift_and_push_availability_on_a_fork_change(
        [Values("6001600160401b038116", "6001600160a01b038116", "60003560e01c", "5f3560e01c", "5f51", "5f525f51", "60051b", "60801c")] string expression)
    {
        CodeInfo code = new(Bytes.FromHexString("602a195b" + expression + "60005260206000f3"));
        _runner.Inner = new BasicBlockRunner(0);

        foreach (IReleaseSpec spec in new IReleaseSpec[] { Spec, Byzantium.Instance, Paris.Instance, Spec })
            AssertSameFrame(code, spec, input: [0x80, 0x5b, 0xf9]);
    }

    // Each arm returns a different word. The three JUMPDESTs start at 0x24, 0x2d and 0x36.
    private static CodeInfo SelectorProgram(int lastKey) => new(Bytes.FromHexString(
        "5f35" + "8063805b00011461002457" + "8063805b00021461002d57" + $"8063805b00{lastKey:x2}1461003657" + "00" +
        "5b60015f5260205ff3" + "5b60025f5260205ff3" + "5b60035f5260205ff3"));

    [TestCase(1, 1, 44UL)] // Duplicate selector, only the first arm is affordable.
    [TestCase(1, 1, 72UL)] // Enough to prepay three arms, still take the first.
    [TestCase(2, 3, 66UL)]
    [TestCase(3, 3, 88UL)]
    [TestCase(4, 3, 71UL)] // Fall through without paying for a marker.
    public void Basic_blocks_charge_only_the_selector_arms_reached(int key, int lastKey, ulong gas)
    {
        CodeInfo code = SelectorProgram(lastKey);
        byte[] input = new UInt256(0x805b0000u + (uint)key).ToBigEndian();
        BlockRunnerProbe probe = new();
        _runner.Inner = probe;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertSameFrame(code, Spec, gas, input).Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(probe.Result, Is.EqualTo(EvmExceptionType.Stop));
            AssertSameFrame(code, Spec, gas - 1, input);
        }
    }

    [Test]
    public void Basic_blocks_share_code_across_machines_with_different_selector_inputs()
    {
        CodeInfo code = SelectorProgram(3);
        BasicBlockRunner runner = new(0);
        _runner.Inner = runner;
        Run(code, Spec, new(), gas: 0); // Publish the program without reaching the selectors.
        byte[][] inputs = Enumerable.Range(1, 4).Select(i => new UInt256(0x805b0000u + (uint)i).ToBigEndian()).ToArray();
        Outcome[] expected = inputs.Select((input, i) => Run(code, Spec, new(i % 2 == 0), input: input, bare: true)).ToArray();
        Outcome[] actual = new Outcome[inputs.Length];

        Parallel.For(0, inputs.Length, i =>
        {
            FrameCodeRunnerTests worker = new();
            worker.Setup();
            try
            {
                worker._runner.Inner = runner;
                actual[i] = worker.Run(code, worker.Spec, new(i % 2 == 0), input: inputs[i]);
            }
            finally
            {
                worker.TearDown();
            }
        });

        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void Basic_blocks_shift_a_word_by_a_byte_immediate(
        [Values("1b", "1c")] string opcode, [Values(0, 1, 63, 64, 127, 128, 191, 192, 255)] int bits)
    {
        const string value = "7f800102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
        AssertWordPcAndGas($"{value}60{bits:x2}{opcode}", 64);
    }

    [Test]
    public void Basic_blocks_keep_both_factors_the_wrapped_product_and_the_success_flag(
        [Values("8082028215828483041417", "8082028115838383041417", "8082028115828204841417")] string check)
    {
        CodeInfo code = new(Bytes.FromHexString($"5f35602035{check}5f5260205260405260605260805ff3"));
        _runner.Inner = new BasicBlockRunner(0);
        UInt256 max = UInt256.MaxValue;
        UInt256 half = UInt256.One << 128;
        (UInt256, UInt256)[] factors =
        [
            (0UL, max), (max, 0UL), (0UL, 0UL), (7UL, 3UL), (ulong.MaxValue, ulong.MaxValue),
            (half - UInt256.One, half - UInt256.One), (half, half), (UInt256.One << 255, 2UL),
            (UInt256.One << 96, UInt256.One << 159), (UInt256.One << 96, UInt256.One << 160),
            (max, UInt256.One), (max, 3UL), (max, max)
        ];
        foreach ((UInt256 x, UInt256 y) in factors)
        {
            BigInteger full = (BigInteger)x * (BigInteger)y;
            UInt256 flag = full <= (BigInteger)max ? UInt256.One : UInt256.Zero;
            UInt256 product = (UInt256)(full & (BigInteger)max);
            byte[] expected = [.. flag.ToBigEndian(), .. product.ToBigEndian(), .. y.ToBigEndian(), .. x.ToBigEndian()];
            Outcome result = AssertSameFrame(code, Spec, 88, [.. x.ToBigEndian(), .. y.ToBigEndian()]);
            Assert.That(result.Output, Is.EqualTo(expected.ToHexString()));
        }

        Assert.That(PublishedProgram(code).Dispatch[5], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.CheckedMultiply)));
        for (ulong gas = 11; gas <= 48; gas++)
            AssertSameFrame(code, Spec, gas);
    }

    [Test]
    public void Basic_blocks_propagate_carry_across_limbs(
        [Values(8, 16, 24, 32)] int bytes, [Values("600101", "8001", "6001810103", "80810103", "60ff01", "600181019050")] string add)
    {
        // DUP1 ADD aliases both inputs and the result. SUB also checks the preserved word after a pair of pushes.
        string expression = $"{0x5f + bytes:x2}{new string('f', 2 * bytes)}5b{add}";
        AssertWordPcAndGas(expression, 64);
        AssertWordPcAndGas(expression + $"61{expression.Length / 2 + 5:x4}56fe5b", 80);
    }

    [Test]
    public void Basic_blocks_overwrite_both_push_slots([Values("605b60ff", "60fe80", "60fe81")] string pair)
    {
        // Leave two discarded copies of a full-width word above the live stack.
        CodeInfo code = new(Bytes.FromHexString($"5f19808050505b{pair}5f5260205260405ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(AssertSameFrame(code, Spec).Exception, Is.EqualTo(EvmExceptionType.None));
    }

    [TestCase("9f80", 16, EvmExceptionType.StackUnderflow)] // SWAP16 needs 17 words.
    [TestCase("9f80", 17, EvmExceptionType.None)]
    [TestCase("908f", 15, EvmExceptionType.StackUnderflow)] // DUP16 needs 16 words.
    [TestCase("908f", 16, EvmExceptionType.None)]
    [TestCase("9081", 1023, EvmExceptionType.None)]
    [TestCase("9081", 1024, EvmExceptionType.StackOverflow)]
    public void Swap_then_duplicate_checks_both_sources_and_peak(string pair, int depth, EvmExceptionType expected)
    {
        CodeInfo code = new(Bytes.FromHexString(string.Concat(Enumerable.Repeat("5f", depth)) + "5b" + pair + "00"));
        _runner.Inner = new BasicBlockRunner(0);
        Outcome result = AssertSameFrame(code, Spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Exception, Is.EqualTo(expected));
            Assert.That(PublishedProgram(code).Dispatch[depth + 1], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.SwapDup)));
        }
    }

    [TestCase("8080", 7)] // DUP1 reads the first duplicate.
    [TestCase("91915050", 3)] // Equal swap depths cancel.
    [TestCase("9093505050", 2)]
    [TestCase("9182", 6)] // DUP3 reads the original top after SWAP2.
    [TestCase("829150", 5)]
    [TestCase("909190", 5)]
    [TestCase("915050919050", 2)]
    [TestCase("81905092915050", 3)]
    [TestCase("600182019150", 5)]
    [TestCase("602084019350", 5)]
    [TestCase("602082019050", 5)]
    public void Basic_blocks_preserve_every_live_word_after_a_shuffle(string shuffle, int live)
    {
        string stores = string.Concat(Enumerable.Range(0, live).Select(i => $"60{32 * i:x2}52"));
        CodeInfo code = new(Bytes.FromHexString($"600160026003600460055b{shuffle}{stores}60{32 * live:x2}5ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(AssertSameFrame(code, Spec).Exception, Is.EqualTo(EvmExceptionType.None));
    }

    private static byte[] CopyLoop(string prefix, bool swap, string suffix = "00")
    {
        string body = swap ? "8082015181840152602081019050" : "8181015183820152602001";
        int back = prefix.Length / 2;
        int exit = back + 13 + body.Length / 2;
        return Bytes.FromHexString($"{prefix}5b8381101561{exit:x4}57{body}61{back:x4}565b{suffix}");
    }

    [Test]
    public void Basic_blocks_copy_full_words_in_forward_order(
        [Values] bool swap, [Values(-64, -1, 0, 1, 17, 31, 32, 33, 192)] int distance)
    {
        byte[] input = Enumerable.Range(1, 128).Select(static i => (byte)i).ToArray();
        // Start at index 1 and copy through index 129. Each MLOAD sees the preceding stores.
        string prefix = $"60805f5f37608260{Math.Max(0, distance):x2}60{Math.Max(0, -distance):x2}6001";
        // Append the final index, source, destination and length at MSIZE and return all memory.
        CodeInfo code = new(CopyLoop(prefix, swap, "5952595259525952595ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        Outcome outcome = AssertSameFrame(code, Spec, input: input);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(code).Dispatch[prefix.Length / 2 + 1], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.CopyLoop)));
        }
    }

    [Test]
    public void Basic_blocks_charge_copy_steps_and_the_exit_marker([Values] bool swap, [Values(0, 1, 32, 33)] int length)
    {
        CodeInfo code = new(CopyLoop($"60{length:x2}5f5f5f", swap));
        _runner.Inner = new BasicBlockRunner(0);

        // The four pushes and marker cost 10. Each step expands memory by one word.
        ulong end = 10 + ((ulong)length + 31) / 32 * (swap ? 78UL : 70UL);
        foreach (ulong gas in new[] { end - 1, end, end + 25 })
            AssertSameFrame(code, Spec, gas);
        Assert.That(AssertSameFrame(code, Spec, end + 26).Exception, Is.EqualTo(EvmExceptionType.None));
    }

    [Test]
    public void Basic_blocks_preserve_the_copy_loop_peak([Range(1017, 1018)] int padding, [Values] bool swap)
    {
        string prefix = string.Concat(Enumerable.Repeat("5f", padding)) + "60205f5f5f";
        CodeInfo code = new(CopyLoop(prefix, swap));
        _runner.Inner = new BasicBlockRunner(0);
        EvmExceptionType expected = padding == 1017 ? EvmExceptionType.None : EvmExceptionType.StackOverflow;
        Assert.That(AssertSameFrame(code, Spec).Exception, Is.EqualTo(expected));
    }

    [Test]
    public void Basic_blocks_poll_at_the_first_due_copy_back_edge([Values] bool swap, [Range(-1, 1)] int delta)
    {
        // The 53rd short or 46th long iteration lands at opcode 1024 + delta. One more poll
        // interval fits exactly when that edge polls, but not if it waits another iteration.
        int words = swap ? 46 + 47 : 53 + 54;
        string padding = string.Concat(Enumerable.Repeat("5f", (swap ? 4 : 9) + delta));
        byte[] code = CopyLoop($"{padding}6001610fe05261{words * 32:x4}5f5f5f", swap, "5f5260205ff3");
        _runner.Inner = new BasicBlockRunner(0);
        int polls = delta < 0 ? 2 : 3;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertSameFrame(new CodeInfo(code), Spec).Polls, Is.EqualTo(polls));
            Assert.That(RunCancelled(code, polls), Is.EqualTo(polls));
            Assert.That(Run(code), Is.EqualTo(Run(code, bare: true)));
        }
    }

    [TestCase("5f5f5f", EvmExceptionType.StackUnderflow)]
    [TestCase("60206104005f5f", EvmExceptionType.None)] // Valid destination beyond the inline buffer.
    [TestCase("60205f680100000000000000005f", EvmExceptionType.OutOfGas)] // Wide source.
    [TestCase("6020680100000000000000005f5f", EvmExceptionType.OutOfGas)] // Wide destination.
    [TestCase("60205f5f68010000000000000000", EvmExceptionType.None)] // The high index limb ends the loop.
    [TestCase("680100000000000000005f5f5f", EvmExceptionType.OutOfGas)] // Only the high length limb keeps the loop running.
    public void Basic_blocks_retry_copy_loops_outside_the_fast_path(string prefix, EvmExceptionType expected)
    {
        CodeInfo code = new(CopyLoop(prefix, false));
        _runner.Inner = new BasicBlockRunner(0);
        Assert.That(AssertSameFrame(code, Spec, 205).Exception, Is.EqualTo(expected));
    }

    [TestCase("600060015500", 2307UL, 101UL, 201UL)] // Cold unchanged.
    [TestCase("60015450600060015500", 4412UL, 2201UL, 2201UL)] // Warm unchanged.
    public void Storage_writes_respect_the_stipend_sentry(string program, ulong gas, ulong fusakaLeft, ulong amsterdamLeft)
    {
        CodeInfo code = new(Bytes.FromHexString(program));
        _runner.Inner = new BasicBlockRunner(0);
        foreach (IReleaseSpec spec in new[] { Spec, Amsterdam.Instance })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AssertSameFrame(code, spec, gas - 1).Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
                Outcome result = AssertSameFrame(code, spec, gas);
                Assert.That(result.Exception, Is.EqualTo(EvmExceptionType.None));
                Assert.That(result.GasLeft, Is.EqualTo(spec.IsEip8038Enabled ? amsterdamLeft : fusakaLeft));
            }
        }
    }

    [TestCase("600160025b90549000", 2113UL)] // SWAP1 SLOAD SWAP1.
    [TestCase("600060025b90549090549000", 2219UL)] // Warm access below the guard.
    [TestCase("60015b5400", 2104UL)] // Standalone cold read after JUMPDEST.
    [TestCase("60015400", 2103UL)] // Literal key exactly at the fast guard.
    [TestCase("6001545060015400", 2208UL)] // The second access is warm but below the guard.
    [TestCase("60015460015500", 4407UL)] // EIP-2200 requires 2,301 gas on entry to SSTORE.
    public void Basic_blocks_preserve_storage_gas_boundaries(string program, ulong gas)
    {
        CodeInfo code = new(Bytes.FromHexString(program));
        _runner.Inner = new BasicBlockRunner(0);
        foreach (IReleaseSpec spec in new[] { Spec, Amsterdam.Instance })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AssertSameFrame(code, spec, gas - 1).Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
                Assert.That(AssertSameFrame(code, spec, gas).Exception, Is.EqualTo(EvmExceptionType.None));
            }
        }
    }

    [Test]
    public void Storage_loops_charge_each_iteration_and_poll_at_taken_jumps(
        [Values("60015450", "600060015b9054905050", "6000600155", "60015450600154506000600155")] string body,
        [Values] bool conditional)
    {
        // Count down from 1,024 so even the high-gas reference run has a finite exit.
        string prefix = "6104005b" + body + "6001900380";
        string loop = conditional
            ? prefix + "60035700"
            : prefix + $"1560{prefix.Length / 2 + 7:x2}576003565b00";
        CodeInfo code = new(Bytes.FromHexString(loop));
        _runner.Inner = new BasicBlockRunner(0);
        foreach (IReleaseSpec spec in new[] { Spec, Amsterdam.Instance })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AssertSameFrame(code, spec, 50_000).Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
                Outcome completed = AssertSameFrame(code, spec);
                Assert.That(completed.Exception, Is.EqualTo(EvmExceptionType.None));
                Assert.That(completed.Polls, Is.GreaterThan(2));
            }
            UntracedTracer tracer = new(cancelable: true, cancelAtPoll: 3);
            Assert.Throws<OperationCanceledException>(() => Run(code, spec, tracer));
        }
    }

    [Test]
    public void The_spare_revert_slot_preserves_the_forks_terminating_handler()
    {
        CodeInfo code = new(Bytes.FromHexString("602a60005260206000fdfe"));
        _runner.Inner = new BasicBlockRunner(0);
        byte marker = BasicBlockProgram.IsPrivate((byte)Instruction.REVERT)
            ? BasicBlockProgram.Slot(BasicBlockProgram.Operation.Decode) : (byte)Instruction.REVERT;
        foreach (IReleaseSpec spec in new[] { SpuriousDragon.Instance, Spec, Amsterdam.Instance })
        {
            AssertSameFrame(code, spec);
            Assert.That(PublishedProgram(code).Dispatch[9], Is.EqualTo(marker));
        }
    }

    [TestCase(1023)]
    [TestCase(1024)]
    public void A_literal_storage_read_requires_a_temporary_slot(int depth)
    {
        CodeInfo code = new(Bytes.FromHexString(string.Concat(Enumerable.Repeat("5f", depth)) + "5b60ff5400"));
        _runner.Inner = new BasicBlockRunner(0);
        AssertSameFrame(code, Spec);
        Assert.That(PublishedProgram(code).Dispatch[depth + 1], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.PushSLoad)));
    }

    [Test]
    public void Basic_blocks_load_the_second_word_without_moving_the_top()
    {
        CodeInfo code = new(Bytes.FromHexString("602a600155600160025b905490505f5260205ff3"));
        _runner.Inner = new BasicBlockRunner(0);
        foreach (IReleaseSpec spec in new[] { Spec, Amsterdam.Instance })
        {
            AssertSameFrame(code, spec);
            Assert.That(PublishedProgram(code).Dispatch[10], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.SwapSLoad)));
        }
    }

    [TestCase("60015460015400")]
    [TestCase("5f60025b90549090549000")]
    public void Basic_blocks_report_cold_and_warm_storage_reads_to_the_tracer(string program)
    {
        CodeInfo code = new(Bytes.FromHexString(program));
        _runner.Inner = new BasicBlockRunner(0);
        UntracedTracer tracer = new(traceStorage: true);
        Run(code, Spec, tracer);
        Assert.That(tracer.StorageLoads, Is.EqualTo(2));
    }

    [TestCase("60015b90549000")] // SWAP1 underflow.
    [TestCase("5b5400")] // Underflow with enough gas for a cold access.
    [TestCase("602a60015560015460005260206000f3")] // A warm read must return the newly stored word.
    public void Basic_blocks_use_the_active_forks_storage_rules(string program)
    {
        CodeInfo code = new(Bytes.FromHexString(program));
        _runner.Inner = new BasicBlockRunner(0);
        foreach (IReleaseSpec spec in new IReleaseSpec[] { Spec, Byzantium.Instance, Amsterdam.Instance, Spec })
            AssertSameFrame(code, spec);
    }

    [Test]
    public void Basic_blocks_store_the_top_word_at_a_duplicated_offset(
        [Values(1, 2, 16)] int depth, [Values] bool active)
    {
        string activate = active ? "5f604052" : "";
        string operands = depth == 1 ? "" : string.Concat(Enumerable.Repeat("5f", depth - 2)) + "5f35";
        string prefix = $"{activate}6011{operands}5b";
        string spill = depth == 1 ? "" : string.Concat(Enumerable.Repeat("50", depth - 2)) + "604052";
        CodeInfo code = new(Bytes.FromHexString($"{prefix}{(int)Instruction.DUP1 + depth - 1:x2}52{spill}60605ff3"));
        byte[] input = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        _runner.Inner = new BasicBlockRunner(0);
        Outcome result = AssertSameFrame(code, Spec, input: input);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(code).Dispatch[prefix.Length / 2], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.DupMStore)));
        }
    }

    [TestCase("5f6040526040602a5b", 30UL)] // Overwrite the active third word.
    [TestCase("6040602a5b", 22UL)] // Expand to three words in the inline buffer.
    [TestCase("610400602a5b", 114UL)] // The 33rd word needs a new backing and quadratic gas.
    public void Basic_blocks_charge_duplicated_stores_once_at_the_gas_boundary(string prefix, ulong exactGas)
    {
        CodeInfo code = new(Bytes.FromHexString($"{prefix}815200"));
        _runner.Inner = new BasicBlockRunner(0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertSameFrame(code, Spec, exactGas - 1).Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(AssertSameFrame(code, Spec, exactGas).Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(code).Dispatch[prefix.Length / 2], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.DupMStore)));
        }
    }

    [Test]
    public void Basic_blocks_preserve_immediate_memory_offsets([Values("5f", "6001", "6040", "610140", "6103ff", "61ffff")] string offset)
    {
        // The first read activates the word, so the subsequent store and load can both run in place.
        string store = $"{offset}51506781020304050607fe{offset}52";
        AssertWordPcAndGas(store + offset + "51", 20_000);
        AssertSameFrame(new CodeInfo(Bytes.FromHexString(store + "6020" + offset + "f3")), Spec);
    }

    [TestCase("6002", "6001", "602b604052")] // Last element.
    [TestCase("6001", "6001", "602b604052")] // Index equals the length.
    [TestCase("6002", "6001", "")] // The final MLOAD expands memory.
    [TestCase("68010000000000000000", "6001", "602b604052")] // Only a high limb proves the bound.
    [TestCase("68010000000000000002", "68010000000000000001", "602b604052")]
    public void Basic_blocks_read_an_indexed_word_or_take_the_failing_branch(string length, string index, string last)
    {
        string prefix = $"{length}5f52602a602052{last}5f{index}5b";
        int pc = prefix.Length / 2;
        // Return the word and both original operands so a misplaced DUP is observable.
        CodeInfo code = new(Bytes.FromHexString($"{prefix}81818151811061{pc + 11:x4}57fe5b60200260200101515f5260205260405260605ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        AssertSameFrame(code, Spec);
        Assert.That(PublishedProgram(code).Dispatch[pc], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.CheckedArrayLoad)));
    }

    [Test]
    public void Basic_blocks_preserve_the_array_jump_poll_and_peak([Values(1002, 1003, 1018, 1019)] int padding)
    {
        // The landed marker is opcode padding + 21. The comparison needs padding + 6 stack slots.
        string prefix = string.Concat(Enumerable.Repeat("5f", padding)) + "60025f52602a602052602b6040525f60015b";
        CodeInfo code = new(Bytes.FromHexString($"{prefix}81818151811061{padding + 29:x4}57fe5b602002602001015100"));
        _runner.Inner = new BasicBlockRunner(0);
        AssertSameFrame(code, Spec);
    }

    [Test]
    public void Basic_blocks_accept_an_array_load_at_an_earlier_destination()
    {
        const string Setup = "60025f52602a602052602b6040525f6001";
        const string Load = "5b60200260200101515f5260205ff3";
        int target = Setup.Length / 2 + 4;
        int entry = target + Load.Length / 2;
        CodeInfo code = new(Bytes.FromHexString($"{Setup}61{entry:x4}56{Load}5b81818151811061{target:x4}57fe"));
        _runner.Inner = new BasicBlockRunner(0);
        Outcome outcome = AssertSameFrame(code, Spec);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Output, Does.EndWith("2b"));
            Assert.That(PublishedProgram(code).Dispatch[entry + 1], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.CheckedArrayLoad)));
        }
    }

    [Test]
    public void An_untaken_array_jump_retains_the_original_pair_and_the_duplicates()
    {
        const string Setup = "60015f52602a602052602b6040525f60015b";
        const string ReturnFour = "5f5260205260405260605260805ff3";
        int target = (Setup.Length + ReturnFour.Length) / 2 + 10;
        CodeInfo code = new(Bytes.FromHexString($"{Setup}81818151811061{target:x4}57{ReturnFour}5b602002602001015100"));
        _runner.Inner = new BasicBlockRunner(0);
        AssertSameFrame(code, Spec);
    }

    [Test]
    public void Basic_blocks_read_a_word_at_a_duplicated_offset(
        [Values(Instruction.MLOAD, Instruction.CALLDATALOAD)] Instruction load, [Values(1, 2, 16)] int depth,
        [Values("6001", "63ffffffff", "640100000001", "67ffffffffffffffff", "68010000000000000001")] string offset)
    {
        string init = load == Instruction.MLOAD ? "5f35600152" : "";
        string prefix = $"{init}{offset}{string.Concat(Enumerable.Repeat("5f", depth - 1))}5b";
        string discard = string.Concat(Enumerable.Repeat("50", depth - 1));
        CodeInfo code = new(Bytes.FromHexString($"{prefix}{(int)Instruction.DUP1 + depth - 1:x2}{(byte)load:x2}604052{discard}60605260406040f3"));
        _runner.Inner = new BasicBlockRunner(0);
        foreach (int length in new[] { 33, 32, 0 })
        {
            byte[] input = Enumerable.Range(1, length).Select(i => (byte)i).ToArray();
            Outcome outcome = AssertSameFrame(code, Spec, input: input);
            if (load == Instruction.CALLDATALOAD || offset == "6001")
                Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(code).Dispatch[prefix.Length / 2], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.DupLoad)));
        }
    }

    [Test]
    public void Basic_blocks_continue_through_adjacent_padded_loads()
    {
        // DUP1 and DUP3 read at offsets one and zero. Each DUP4 selects the destination of the next store.
        CodeInfo code = new(Bytes.FromHexString("60205f60015b803582358352835260405ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        foreach (int length in new[] { 33, 32, 31, 17, 16, 9, 8, 2, 1, 0 })
        {
            byte[] input = Enumerable.Range(1, length).Select(i => (byte)i).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AssertSameFrame(code, Spec, 20, input).Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
                Assert.That(AssertSameFrame(code, Spec, 44, input).Exception, Is.EqualTo(EvmExceptionType.None));
            }
        }

        byte[] dispatch = PublishedProgram(code).Dispatch;
        byte load = BasicBlockProgram.Slot(BasicBlockProgram.Operation.DupLoad);
        byte store = BasicBlockProgram.Slot(BasicBlockProgram.Operation.DupMStore);
        Assert.That(new[] { dispatch[6], dispatch[8], dispatch[10], dispatch[12] }, Is.EqualTo(new[] { load, load, store, store }));
    }

    [TestCase("8f35", 1023)]
    [TestCase("8f51", 1023)]
    [TestCase("5f51", 1023)]
    [TestCase("600052", 1023)]
    [TestCase("8152", 1023)]
    [TestCase("60801b", 1023)]
    [TestCase("600101", 1023)] // The result replaces the old top word.
    [TestCase("605b60ff", 1022)]
    [TestCase("605b8f", 1022)]
    [TestCase("615b0050600356", 1023)] // Both pushes are discarded.
    [TestCase("602082019150", 1022)]
    [TestCase("60018101", 1022)]
    [TestCase("808101", 1022)]
    [TestCase("8082028215828483041417", 1019)]
    [TestCase("8082028115838383041417", 1019)]
    [TestCase("8082028115828204841417", 1020)] // DUP5 follows DIV.
    [TestCase("63000000001461000357", 1023)]
    [TestCase("8063000000001461000357", 1022)]
    [TestCase("6001600160a01b038116", 1021)]
    [TestCase("73ffffffffffffffffffffffffffffffffffffffff8116", 1022)]
    [TestCase("60205f20", 1022)]
    [TestCase("6040600020", 1022)]
    [TestCase("60409020", 1023)]
    public void Basic_blocks_check_temporary_stack_space(string expression, int limit)
    {
        _runner.Inner = new BasicBlockRunner(0);
        foreach (int depth in new[] { limit, limit + 1 })
        {
            // Jump over the return marker at 3. A JUMPDEST after the pushes keeps the expression at a dispatch boundary.
            string pushes = string.Concat(Enumerable.Repeat("5f", depth));
            CodeInfo code = new(Bytes.FromHexString("6005565b005b" + pushes + "5b" + expression + "00"));
            EvmExceptionType expected = depth == limit ? EvmExceptionType.None : EvmExceptionType.StackOverflow;
            Assert.That(AssertSameFrame(code, Spec).Exception, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Basic_blocks_preserve_both_paths_of_an_immediate_jump(
        [Values("", "605b50", "615bfe50")] string discard, [Values] bool wide, [Values] bool taken)
    {
        string prefix = (taken ? "6001" : "6000") + "5b" + discard;
        int target = prefix.Length / 2 + (wide ? 5 : 4);
        string push = wide ? $"61{target:x4}" : $"60{target:x2}";
        _runner.Inner = new BasicBlockRunner(0);
        foreach (string suffix in new[] { "005b00", "605b00" }) // The latter marker is PUSH1 data.
        {
            CodeInfo code = new(Bytes.FromHexString(prefix + push + "57" + suffix));
            ulong gas = 4UL + (discard.Length == 0 ? 0UL : 5UL) + 13UL;
            AssertSameFrame(code, Spec, gas - 1);
            AssertSameFrame(code, Spec, gas);
            AssertSameFrame(code, Spec, gas + 1);
            AssertSameFrame(code, Spec);
        }
    }

    [Test]
    public void Basic_blocks_compare_duplicated_operands_at_full_width(
        [Values("818110", "81811015", "818111", "8111", "8114", "811415")] string comparison)
    {
        string prefix = "5f3560015b" + comparison;
        CodeInfo code = new(Bytes.FromHexString($"{prefix}61{prefix.Length / 2 + 5:x4}57005b5f5260205ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        foreach (UInt256 value in new[] { UInt256.Zero, UInt256.One, new UInt256(1, 1, 0, 0), new UInt256(1, 0, 1, 0), new UInt256(1, 0, 0, 1UL << 63) })
            AssertSameFrame(code, Spec, input: value.ToBigEndian());
    }

    [Test]
    public void Basic_blocks_resume_on_the_callers_code()
    {
        byte[] caller = CallerCode(DeployCallee());
        byte[] bytes = [.. caller[..^1], .. Bytes.FromHexString("6001015f5260205ff3")];
        _runner.Inner = new BasicBlockRunner(0);

        Assert.That(AssertSameFrame(new CodeInfo(bytes), Spec).Output, Is.EqualTo(new UInt256(2).ToBigEndian().ToHexString()));
    }

    [Test]
    public void Basic_blocks_keep_call_arguments_and_return_addresses(
        [Values("5b61beef61000956fe5b", "5b61beef8061000a56fe5b", "5b5f61beef8161000b56fe5b", "5b602a61beef8161000c56fe5b")] string call) =>
        AssertWordPcAndGas(call, 64);

    [TestCase("90", 1)]
    [TestCase("919050", 2)]
    [TestCase("905090", 2)]
    [TestCase("92915050", 3)]
    [TestCase("9392505050", 4)]
    [TestCase("5f819050919050", 1)]
    [TestCase("60a5819050919050", 1)]
    [TestCase("9050919050", 3)]
    public void Basic_blocks_keep_the_return_word_and_validate_the_whole_destination(string shuffle, int arguments)
    {
        string words = string.Concat(Enumerable.Range(1, arguments).Select(i => $"60{i:x2}"));
        string body = "5f35" + words + "5b" + shuffle + "56fe";
        CodeInfo code = new(Bytes.FromHexString(body + "5b5f5260205ff3"));
        ulong target = (ulong)body.Length / 2;
        _runner.Inner = new BasicBlockRunner(0);

        AssertSameFrame(code, Spec, input: new UInt256(target).ToBigEndian());
        AssertSameFrame(code, Spec, input: new UInt256(target, 0, 0, 1UL << 63).ToBigEndian());
    }

    [Test]
    public void Basic_blocks_poll_after_discarded_pushes([Values("5b61000050600056", "5f5b600101615b5b50600156")] string loop)
    {
        byte[] code = Bytes.FromHexString(loop);
        int expected = RunCancelled(code, 3, bare: true);
        _runner.Inner = new BasicBlockRunner(0);
        Assert.That(RunCancelled(code, 3), Is.EqualTo(expected));
    }

    [Test]
    public void Basic_blocks_mask_duplicated_addresses_at_any_depth(
        [Values(2, 3, 16)] int depth, [Values] bool literal)
    {
        string mask = literal ? "73" + new string('f', 40) : "6001600160a01b03";
        string padding = string.Concat(Enumerable.Repeat("6001", depth - 2));
        string prefix = $"5f35{padding}5b";
        byte dup = (byte)((int)Instruction.DUP1 + depth - 1);
        CodeInfo code = new(Bytes.FromHexString($"{prefix}{mask}{dup:x2}165f5260205ff3"));
        byte[] input = Enumerable.Range(0xa0, 32).Select(static i => (byte)i).ToArray();
        _runner.Inner = new BasicBlockRunner(0);

        Outcome result = AssertSameFrame(code, Spec, input: input);
        BasicBlockProgram.Operation expectedOp = literal
            ? BasicBlockProgram.Operation.LiteralDup160
            : BasicBlockProgram.Operation.DupAnd160;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(code).Dispatch[prefix.Length / 2], Is.EqualTo(BasicBlockProgram.Slot(expectedOp)));
            AssertSameFrame(code, Spec, gas: literal ? 11UL : 23UL, input: input);
        }
    }

    [Test]
    public void Basic_blocks_execute_immediate_keccak_across_hits_misses_and_unexpanded_memory(
        [Values(32, 64)] int length, [Values("5f", "6000", "6020")] string pushOffset)
    {
        string keccak = $"60{length:x2}{pushOffset}20";
        // First call misses and populates the 2-way memo; second hits the memo; third hashes mutated memory.
        string prefix = "5f355f526020356020526040356040525b";
        CodeInfo initialized = new(Bytes.FromHexString($"{prefix}{keccak}{keccak}01805f52{keccak}015f5260205ff3"));
        CodeInfo unexpanded = new(Bytes.FromHexString($"5b{keccak}5f5260205ff3"));
        byte[] input = Enumerable.Range(1, 96).Select(static i => (byte)i).ToArray();
        _runner.Inner = new BasicBlockRunner(0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AssertSameFrame(unexpanded, Spec).Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(AssertSameFrame(initialized, Spec, input: input).Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(initialized).Dispatch[prefix.Length / 2],
                Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.ImmediateKeccak)));
            for (ulong gas = 40; gas <= 95; gas++)
                AssertSameFrame(unexpanded, Spec, gas);
        }
    }

    [Test]
    public void Basic_blocks_execute_push_swap_keccak_across_offsets_and_faults(
        [Values(32, 64)] int length,
        [Values("", "5f", "6020", "640100000000", "68010000000000000000")] string pushOffset)
    {
        string keccak = $"60{length:x2}9020";
        string prefix = $"5f355f52602035602052604035604052{pushOffset}5b";
        string repeat = pushOffset.Length == 0 ? "" : $"{pushOffset}{keccak}01";
        CodeInfo code = new(Bytes.FromHexString($"{prefix}{keccak}{repeat}5f5260205ff3"));
        byte[] input = Enumerable.Range(1, 96).Select(static i => (byte)i).ToArray();
        _runner.Inner = new BasicBlockRunner(0);

        using (Assert.EnterMultipleScope())
        {
            Outcome outcome = AssertSameFrame(code, Spec, gas: 200, input: input);
            if (pushOffset is "5f" or "6020")
                Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.None));
            else if (pushOffset.Length == 0)
                Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.StackUnderflow));
            else
                Assert.That(outcome.Exception, Is.EqualTo(EvmExceptionType.OutOfGas));
            Assert.That(PublishedProgram(code).Dispatch[prefix.Length / 2],
                Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.ImmediateKeccak)));
        }
    }

    [TestCase("10", nameof(BasicBlockProgram.Operation.Lt))]
    [TestCase("1015", nameof(BasicBlockProgram.Operation.NotLt))]
    [TestCase("11", nameof(BasicBlockProgram.Operation.Gt))]
    [TestCase("1115", nameof(BasicBlockProgram.Operation.NotGt))]
    [TestCase("14", nameof(BasicBlockProgram.Operation.Eq))]
    [TestCase("1415", nameof(BasicBlockProgram.Operation.NotEq))]
    public void Basic_blocks_execute_push1_conditional_branches(string prefixOps, string expectedOpName)
    {
        BasicBlockProgram.Operation expectedOp = Enum.Parse<BasicBlockProgram.Operation>(expectedOpName);
        // Load two input words at PC 0..5, then run prefixOps + PUSH1 <target> JUMPI, fallthrough returns 1, target returns 2.
        const string setup = "5f35602035";
        const string fallthrough = "60015f5260205ff3";
        int branchStart = setup.Length / 2;
        int target = branchStart + prefixOps.Length / 2 + 3 + fallthrough.Length / 2;
        string hex = $"{setup}{prefixOps}60{target:x2}57{fallthrough}5b60025f5260205ff3";
        CodeInfo code = new(Bytes.FromHexString(hex));
        _runner.Inner = new BasicBlockRunner(0);

        (ulong a, ulong b)[] pairs = [(0UL, 0UL), (0UL, 1UL), (1UL, 0UL), (5UL, 5UL), (5UL, 9UL), (9UL, 5UL)];
        foreach ((ulong a, ulong b) in pairs)
        {
            byte[] input = [.. new UInt256(a).ToBigEndian(), .. new UInt256(b).ToBigEndian()];
            AssertSameFrame(code, Spec, gas: 500, input: input);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PublishedProgram(code).Dispatch[branchStart], Is.EqualTo(BasicBlockProgram.Slot(expectedOp)));
            byte[] equalInput = [.. new UInt256(1UL).ToBigEndian(), .. new UInt256(1UL).ToBigEndian()];
            byte[] ltInput = [.. new UInt256(1UL).ToBigEndian(), .. new UInt256(2UL).ToBigEndian()];
            for (ulong gas = 10; gas <= 45; gas++)
            {
                AssertSameFrame(code, Spec, gas, equalInput);
                AssertSameFrame(code, Spec, gas, ltInput);
            }
        }
    }

    [Test]
    public void Basic_blocks_execute_gas_bounded_push1_loop()
    {
        // PUSH1 0; JUMPDEST(2); PUSH2 0x0100; GAS; LT; PUSH1 0x15; JUMPI; PUSH1 1; ADD; PUSH2 0x1234; POP; PUSH1 0x02; JUMP; JUMPDEST(21); PUSH0; MSTORE; PUSH1 0x20; PUSH0; RETURN
        CodeInfo code = new(Bytes.FromHexString("60005b6101005a10601557600101611234506002565b5f5260205ff3"));
        _runner.Inner = new BasicBlockRunner(0);

        Outcome result = AssertSameFrame(code, Spec, gas: 20_000);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Exception, Is.EqualTo(EvmExceptionType.None));
            Assert.That(PublishedProgram(code).Dispatch[7], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.Lt)));
            Assert.That(PublishedProgram(code).Dispatch[14], Is.EqualTo(BasicBlockProgram.Slot(BasicBlockProgram.Operation.DiscardJump)));
        }
    }
}
