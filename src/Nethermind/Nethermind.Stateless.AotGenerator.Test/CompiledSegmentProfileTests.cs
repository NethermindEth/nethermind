// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Evm.ZkEvm.Test;
using NUnit.Framework;

namespace Nethermind.Stateless.AotGenerator.Test;

/// <summary>The zkEVM tests' guest profile must be the one <see cref="CompiledSegmentPrograms"/> make.</summary>
/// <remarks>Set <c>NETHERMIND_WRITE_TEST_PROFILE</c> to a path to write the profile there instead, after changing the
/// programs or the profile format.</remarks>
public class CompiledSegmentProfileTests
{
    private const string WriteVariable = "NETHERMIND_WRITE_TEST_PROFILE";

    /// <summary>Each program's trace from position 0, which follows every conditional jump the way it says.</summary>
    internal static List<ProfiledCode> Expected()
    {
        List<ProfiledCode> codes = [];
        foreach (CompiledSegmentPrograms.Program program in CompiledSegmentPrograms.All)
        {
            byte[] code = program.Code;
            Segment trace = Segments.Trace(new CodeMap(code), 0, Segments.MaxTraceOps, _ => program.Takes);
            // As the selector records them: every conditional jump the trace passes, not one it ends at.
            bool[] branches = trace.Ops
                .Select((op, i) => (op, i))
                .Where(x => x.op.Opcode == Opcodes.JumpI && !(x.i == trace.Ops.Length - 1 && trace.End == SegmentEnd.JumpI))
                .Select(x => trace.Follow[x.i])
                .ToArray();
            codes.Add(new ProfiledCode(Keccak.Compute(code).BytesToArray(), code, false, [new TraceSpec(0, trace.Ops.Length, branches)]));
        }
        return codes;
    }

    [Test]
    public void Test_profile_is_the_one_the_programs_make()
    {
        List<ProfiledCode> expected = Expected();
        if (Environment.GetEnvironmentVariable(WriteVariable) is { Length: > 0 } target)
        {
            GuestProfile.Write(target, expected);
            Assert.Ignore($"Wrote {target}");
        }

        IReadOnlyList<ProfiledCode> read = GuestProfile.Read(Path.Combine(TestContext.CurrentContext.TestDirectory, CompiledSegmentPrograms.ProfileFileName));
        static string Describe(IEnumerable<ProfiledCode> codes) => string.Join("\n", codes
            .OrderBy(c => Convert.ToHexString(c.Hash))
            .Select(c => $"{Convert.ToHexString(c.Hash)} {Convert.ToHexString(c.Code)} {c.Known} " +
                string.Join(";", c.Traces.Select(t => $"{t.Start}+{t.Length}:{string.Concat(t.Branches.Select(b => b ? '1' : '0'))}"))));
        Assert.That(Describe(read), Is.EqualTo(Describe(expected)), $"Regenerate it with {WriteVariable}");
    }

    [Test]
    public void Program_hashes_are_their_codes_hashes()
    {
        string[] hashes = [.. CompiledSegmentPrograms.All.Select(static p => Convert.ToHexStringLower(Keccak256.Hash(p.Code)))];
        Assert.That(CompiledSegmentPrograms.All.Select(static p => p.Hash), Is.EqualTo(hashes), string.Join("\n", hashes));
    }

    [Test]
    public void Every_program_has_a_compiled_trace()
    {
        foreach (ProfiledCode code in Expected())
        {
            Segment trace = code.Traces.Single().Build(new CodeMap(code.Code));
            Assert.That(trace.Ops.Length, Is.GreaterThanOrEqualTo(2), Convert.ToHexString(code.Code));
        }
    }
}
