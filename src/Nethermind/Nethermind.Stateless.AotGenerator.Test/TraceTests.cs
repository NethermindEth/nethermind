// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nethermind.Core.Crypto;
using NUnit.Framework;

namespace Nethermind.Stateless.AotGenerator.Test;

/// <summary>
/// The guest runs a trace in place of the interpreter from its start on, so a trace must take exactly the path the
/// profile names, and leave the handler wherever execution goes another way.
/// </summary>
public class TraceTests
{
    // 0: PUSH1 1  2: PUSH1 9  4: JUMPI  5: PUSH1 0  7: POP  8: STOP  9: JUMPDEST  10: PUSH1 2  12: ADD  13: STOP
    private static readonly byte[] Branch = [0x60, 0x01, 0x60, 0x09, 0x57, 0x60, 0x00, 0x50, 0x00, 0x5b, 0x60, 0x02, 0x01, 0x00];

    [TestCase(true, new[] { 0, 2, 4, 9, 10, 12 }, 13)]
    [TestCase(false, new[] { 0, 2, 4, 5, 7 }, 8)]
    public void Trace_goes_on_across_a_conditional_jump_the_way_it_is_told(bool taken, int[] pcs, int next)
    {
        Segment trace = Segments.Trace(new CodeMap(Branch), 0, Segments.MaxTraceOps, _ => taken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Ops.Select(o => o.Pc), Is.EqualTo(pcs));
            Assert.That(trace.End, Is.EqualTo(SegmentEnd.Fall));
            Assert.That(trace.Next, Is.EqualTo(next));
            Assert.That(trace.Follow[2], Is.EqualTo(taken));
            Assert.That(trace.Branches, Is.EqualTo(1));
        }
    }

    [Test]
    public void Trace_ends_with_a_conditional_jump_it_is_told_nothing_about()
    {
        Segment trace = Segments.Trace(new CodeMap(Branch), 0, Segments.MaxTraceOps, _ => null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Ops.Select(o => o.Pc), Is.EqualTo(new[] { 0, 2, 4 }));
            Assert.That(trace.End, Is.EqualTo(SegmentEnd.JumpI));
            Assert.That(trace.Branches, Is.Zero);
        }
    }

    // 0: PUSH1 8  2: CALLDATASIZE  3: SWAP1  4: JUMPI  5: JUMPDEST  6: STOP  7: JUMPDEST  8: JUMPDEST  9: STOP
    [TestCase(true, new[] { 2, 3, 4, 5, 8 }, Description = "Falling through leaves past the JUMPDEST at 5")]
    [TestCase(false, new[] { 2, 3, 4, 5 }, Description = "The interpreter's jump lands past the JUMPDEST at 8 too")]
    public void Undispatched_positions_are_those_after_the_start_and_the_JUMPDESTs_exits_land_past(bool taken, int[] pcs)
    {
        CodeMap map = new([0x60, 0x08, 0x36, 0x90, 0x57, 0x5b, 0x00, 0x5b, 0x5b, 0x00]);
        Segment trace = Segments.Trace(map, 0, Segments.MaxTraceOps, _ => taken);

        Assert.That(trace.Undispatched(map).Distinct().Order(), Is.EqualTo(pcs));
    }

    // The opcode, its operand, then NOT, NOT, STOP
    [TestCase(0xe6, 0x5a, new[] { 2 })]
    [TestCase(0xe6, 0x5b, new[] { 2 }, Description = "A JUMPDEST is no operand, and a run that starts with one is entered after it")]
    [TestCase(0xe7, 0x80, new[] { 2 })]
    [TestCase(0xe8, 0x51, new[] { 2 })]
    [TestCase(0xe8, 0x52, new[] { 1 }, Description = "MSTORE, which EXCHANGE disallows")]
    [TestCase(0xe8, 0x8e, new[] { 2 })]
    [TestCase(0xe5, 0x8e, new[] { 1 }, Description = "No opcode that takes an operand")]
    public void Traces_start_after_the_operand_of_an_EIP8024_instruction(byte opcode, byte operand, int[] starts) =>
        Assert.That(Segments.TraceStarts([opcode, operand, 0x19, 0x19, 0x00]), Is.EqualTo(starts));

    [TestCase("610fff5a10600957195b1919", new[] { 8, 10 }, Description = "PUSH2 GAS LT PUSH1 JUMPI")]
    [TestCase("610fff5a11600957195b1919", new[] { 4, 8, 10 }, Description = "GT in place of LT is not fused")]
    [TestCase("541c901919", new[] { 3 }, Description = "SLOAD, then SHR SWAP1")]
    [TestCase("541c821919", new[] { 3 }, Description = "SLOAD, then SHR DUP3")]
    [TestCase("541c811919", new[] { 2 }, Description = "SHR DUP2 is not fused")]
    [TestCase("60011c901919", new[] { 0 }, Description = "A shift after a push is part of the run")]
    public void Traces_do_not_start_inside_what_the_interpreter_runs_fused(string code, int[] starts) =>
        Assert.That(Segments.TraceStarts(Convert.FromHexString(code)), Is.EqualTo(starts));

    // PUSH1 3, JUMP, JUMPDEST, STOP
    [TestCase(new byte[] { 0x60, 0x03, 0x56, 0x5b, 0x00 }, 2, true, new[] { 2 }, Description = "After a jump")]
    // CALLDATASIZE, PUSH1 5, JUMPI, STOP, JUMPDEST, STOP
    [TestCase(new byte[] { 0x36, 0x60, 0x05, 0x57, 0x00, 0x5b, 0x00 }, 3, true, new[] { 1, 3 }, Description = "After a conditional jump it follows")]
    // CALLDATASIZE, PUSH1 6, JUMPI, JUMPDEST, STOP, JUMPDEST, STOP
    [TestCase(new byte[] { 0x36, 0x60, 0x06, 0x57, 0x5b, 0x00, 0x5b, 0x00 }, 3, false, new[] { 1, 3, 4 }, Description = "After one it falls through")]
    public void A_path_cut_off_after_a_jump_saves_no_JUMPDEST_the_interpreter_lands_past(byte[] code, int maxOps, bool taken, int[] pcs)
    {
        CodeMap map = new(code);
        Segment trace = Segments.Trace(map, 0, maxOps, _ => taken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.End, Is.EqualTo(SegmentEnd.Fall));
            Assert.That(trace.Undispatched(map).Order(), Is.EqualTo(pcs));
        }
    }

    [Test]
    public void Trace_follows_the_return_from_an_internal_function_to_the_address_it_pushed()
    {
        // 0: PUSH1 8 (the return address)  2: PUSH1 5  4: JUMP  5: JUMPDEST  6: JUMP (back to 8)  7: STOP  8: JUMPDEST  9: PUSH1 1  11: STOP
        byte[] code = [0x60, 0x08, 0x60, 0x05, 0x56, 0x5b, 0x56, 0x00, 0x5b, 0x60, 0x01, 0x00];
        Segment trace = Segments.Trace(new CodeMap(code), 0, Segments.MaxTraceOps, _ => true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Ops.Select(o => o.Pc), Is.EqualTo(new[] { 0, 2, 4, 5, 6, 8, 9 }));
            Assert.That(trace.End, Is.EqualTo(SegmentEnd.Fall));
            Assert.That(trace.Next, Is.EqualTo(11));
        }
    }

    [Test]
    public void Trace_ends_at_a_jump_to_a_value_it_cannot_know()
    {
        // 0: CALLDATASIZE  1: JUMP  2: STOP
        byte[] code = [0x36, 0x56, 0x00];
        Segment trace = Segments.Trace(new CodeMap(code), 0, Segments.MaxTraceOps, _ => true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Ops.Select(o => o.Pc), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(trace.End, Is.EqualTo(SegmentEnd.DynamicJump));
        }
    }

    [Test]
    public void Trace_stops_before_an_instruction_it_ran_already()
    {
        // 0: JUMPDEST  1: PUSH1 0  3: JUMP (back to 0)
        byte[] code = [0x5b, 0x60, 0x00, 0x56];
        Segment trace = Segments.Trace(new CodeMap(code), 0, Segments.MaxTraceOps, _ => true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Ops.Select(o => o.Pc), Is.EqualTo(new[] { 0, 1, 3 }));
            Assert.That(trace.Next, Is.Zero);
        }
    }

    [Test]
    public void Trace_does_not_jump_to_a_destination_inside_push_data()
    {
        // 0: PUSH1 4  2: JUMP  3: PUSH1 0x5b (a JUMPDEST byte inside push data at 4)
        byte[] code = [0x60, 0x04, 0x56, 0x60, 0x5b, 0x00];
        Segment trace = Segments.Trace(new CodeMap(code), 0, Segments.MaxTraceOps, _ => true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trace.Ops.Select(o => o.Pc), Is.EqualTo(new[] { 0 }));
            Assert.That(trace.Next, Is.EqualTo(2));
        }
    }

    [Test]
    // 0: PUSH1 1  2: PUSH1 9  4: JUMPI | 5: PUSH1 0  7: POP | 8: STOP | 9: JUMPDEST  10: PUSH1 2  12: ADD | 13: STOP
    public void Traces_start_after_a_jumpdest_where_jumps_dispatch() =>
        Assert.That(Segments.TraceStarts(Branch), Is.EqualTo(new[] { 0, 5, 10 }));

    [Test]
    public void Profile_round_trips_and_rebuilds_the_same_trace()
    {
        CodeMap map = new(Branch);
        Segment trace = Segments.Trace(map, 0, Segments.MaxTraceOps, _ => true);
        ProfiledCode code = new(Keccak.Compute(Branch).BytesToArray(), Branch, true, [new TraceSpec(0, trace.Ops.Length, [true])]);
        string path = Path.GetTempFileName();
        try
        {
            GuestProfile.Write(path, [code]);
            ProfiledCode read = GuestProfile.Read(path).Single();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(read.Code, Is.EqualTo(Branch));
                Assert.That(read.Known, Is.True);
            }
            Segment rebuilt = read.Traces.Single().Build(map);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rebuilt.Ops, Is.EqualTo(trace.Ops));
                Assert.That(rebuilt.Follow, Is.EqualTo(trace.Follow));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(135)]
    [TestCase(136)]
    [TestCase(137)]
    [TestCase(1000)]
    public void Keccak_matches_the_node(int length)
    {
        byte[] data = [.. Enumerable.Range(0, length).Select(static i => (byte)(i * 131 + 7))];
        Assert.That(Keccak256.Hash(data), Is.EqualTo(Keccak.Compute(data).BytesToArray()));
    }

    [Test]
    public void Profile_with_a_code_under_another_hash_is_rejected()
    {
        byte[] hash = Keccak.Compute(Branch).BytesToArray();
        hash[^1] ^= 1;
        string path = Path.GetTempFileName();
        try
        {
            GuestProfile.Write(path, [new ProfiledCode(hash, Branch, true, [])]);
            Assert.That(() => GuestProfile.Read(path), Throws.InstanceOf<InvalidDataException>().With.Message.Contains("does not hash to it"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void Trace_that_takes_another_path_than_the_profile_names_is_rejected()
    {
        TraceSpec spec = new(0, 6, [false]);
        Assert.That(() => spec.Build(new CodeMap(Branch)), Throws.InstanceOf<InvalidDataException>());
    }

    [Test]
    public void Compiled_trace_leaves_where_the_conditional_jump_goes_the_other_way()
    {
        Segment trace = Segments.Trace(new CodeMap(Branch), 0, Segments.MaxTraceOps, _ => true);
        string body = SegmentCompiler.Compile(trace, new CodeMap(Branch));

        // The condition is the constant 1, so the path cannot leave by the branch; it ends at 13 having charged all its gas.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Not.Contain("ip = ref Unsafe.Add(ref ip, 5);"));
            Assert.That(body, Does.Contain("gas -= 23;"));
            Assert.That(body, Does.Contain("ip = ref Unsafe.Add(ref ip, 13);"));
        }
    }

    [Test]
    public void Compiled_trace_that_ends_at_a_jumpdest_goes_on_past_it_and_charges_it()
    {
        // 0: PUSH1 1  2: PUSH1 1  4: ADD  5: JUMPDEST  6: STOP
        byte[] code = [0x60, 0x01, 0x60, 0x01, 0x01, 0x5b, 0x00];
        CodeMap map = new(code);
        string body = SegmentCompiler.Compile(Segments.Trace(map, 0, 3, _ => true), map);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Contain("gas -= 10;"));
            Assert.That(body, Does.Contain("ip = ref Unsafe.Add(ref ip, 6);"));
        }
    }

    [Test]
    public void Compiled_store_grows_memory_and_leaves_only_when_the_rest_of_the_path_is_not_covered()
    {
        // 0: PUSH1 1  2: PUSH1 0x40  4: MSTORE  5: PUSH1 2  7: POP  8: STOP
        byte[] code = [0x60, 0x01, 0x60, 0x40, 0x52, 0x60, 0x02, 0x50, 0x00];
        CodeMap map = new(code);
        string body = SegmentCompiler.Compile(Segments.Trace(map, 0, 5, _ => true), map);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Contain("AotPrepareWord(ref state, "));
            Assert.That(body, Does.Contain("!Covers(gas, 14)"));
        }
    }

    [Test]
    public void Compiled_path_leaves_before_any_store_by_running_it_again_and_after_one_by_writing_the_stack_back()
    {
        // 0: PUSH1 0  2: MLOAD  3: PUSH1 0x40  5: MSTORE  6: PUSH1 0x20  8: MLOAD  9: STOP
        byte[] code = [0x60, 0x00, 0x51, 0x60, 0x40, 0x52, 0x60, 0x20, 0x51, 0x00];
        CodeMap map = new(code);
        string body = SegmentCompiler.Compile(Segments.Trace(map, 0, 6, _ => true), map);
        string[] exits = body.Split("Entry(&AotFallback)");

        using (Assert.EnterMultipleScope())
        {
            // The check at entry, the load's and the store's leave as they came; the second load's writes back.
            Assert.That(exits, Has.Length.EqualTo(5));
            Assert.That(exits[1..3].Select(e => e.Contains("ip = ref Unsafe.Add(ref ip")), Is.All.False);
            Assert.That(exits[3], Does.Contain("ip = ref Unsafe.Add(ref ip, 8);"));
        }
    }

    [Test]
    public void Rendered_segments_are_valid_csharp()
    {
        // 0: CALLDATALOAD of 0, branch on it: the trace leaves at run time one way or the other.
        byte[] code = [0x60, 0x00, 0x35, 0x60, 0x08, 0x57, 0x00, 0x00, 0x5b, 0x60, 0x01, 0x60, 0x02, 0x03, 0x50, 0x00];
        CodeMap map = new(code);
        Segment trace = Segments.Trace(map, 0, Segments.MaxTraceOps, _ => true);
        ProfiledCode profiled = new(Keccak.Compute(code).BytesToArray(), code, true, [new TraceSpec(0, trace.Ops.Length, [true])]);

        string source = Renderers.Segments([profiled], out _);
        IEnumerable<Diagnostic> diagnostics = CSharpSyntaxTree.ParseText(source).GetDiagnostics()
            .Concat(CSharpSyntaxTree.ParseText(Renderers.KnownCodes([profiled], out _)).GetDiagnostics());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(source, Does.Contain("NextHandler(handlers, ref ip)"));
        }
    }

    [Test]
    public void Known_code_bytes_lie_where_the_table_offsets_say()
    {
        byte[] a = [.. Enumerable.Repeat((byte)0xaa, 70)], b = [.. Enumerable.Repeat((byte)0xbb, 65)], c = [.. Enumerable.Repeat((byte)0xcc, 65)];
        ProfiledCode[] codes = [new([1, .. new byte[31]], a, true, []), new([2, .. new byte[31]], c, true, []), new([3, .. new byte[31]], b, true, [])];

        byte[] bytes = Renderers.KnownCodeBytes(codes, out _);

        // By length, then by bytes.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bytes, Is.EqualTo(b.Concat(c).Concat(a).ToArray()));
            Assert.That(Renderers.KnownCodes(codes, out _), Does.Contain("Offsets => [0,65,130,200]"));
        }
    }

    [Test]
    public void Known_code_table_links_only_with_the_bytes_of_its_profile()
    {
        ProfiledCode a = new([1, .. new byte[31]], new byte[70], true, []), b = new([2, .. new byte[31]], new byte[65], true, []);

        string alias = Renderers.KnownCodesAlias([a, b]);
        string symbol = alias.Split('\n')[0].Split(' ')[^1];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Renderers.KnownCodes([b, a], out _), Does.Contain($"EntryPoint = \"{symbol}\""));
            Assert.That(Renderers.KnownCodes([a], out _), Does.Not.Contain(symbol));
        }
    }
}
