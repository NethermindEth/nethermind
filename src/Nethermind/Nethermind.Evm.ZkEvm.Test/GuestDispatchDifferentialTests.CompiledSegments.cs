// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Evm.ZkEvm.Test;

public partial class GuestDispatchDifferentialTests
{
    // Enough for every program to finish, and the expansion of its stores to fall short at each word on the way.
    private const ulong CompiledSegmentMaxGas = 320;

    // Stack depths whose seeded words differ, so each conditional jump goes both ways across them; "branch taken" needs 33
    // for a zero on top.
    private static readonly int[] CompiledSegmentHeads = [16, 17, 18, 19, 20, 21, 22, 23, 33];

    // Shorter than some loads read, so a word past the calldata's end reads zeros.
    private static readonly byte[] CompiledSegmentInput = [.. Enumerable.Range(1, 40).Select(static i => (byte)(i * 37))];

    public static IEnumerable<TestCaseData> CompiledSegmentCases() =>
        CompiledSegmentPrograms.All.Select(static p => new TestCaseData(p.Hex, p.Hash).SetArgDisplayNames(p.Name));

    /// <summary>
    /// A compiled segment, run from the start of its code, must reach the interpreter's outcome - fault, gas, program
    /// counter, stack and memory - whether it runs to its end or leaves early: where a conditional jump goes the
    /// other way, gas runs out, or a store's expansion is more than is left.
    /// </summary>
    /// <remarks>
    /// The segments come from the profile <c>compiled-segments.nmgp</c> beside this file, which the build compiles
    /// into Nethermind.Evm only with <c>-p:ZkGuestProfile</c> set to it, as the zkVM unit tests job does.
    /// </remarks>
    [TestCaseSource(nameof(CompiledSegmentCases))]
    public void Compiled_segment_matches_the_interpreter(string hex, string hash)
    {
        if (AotSegments.CodeHashes.IsEmpty)
            Assert.Ignore($"Built without a guest profile: build with -p:ZkGuestProfile=<path to {CompiledSegmentPrograms.ProfileFileName}>.");

        byte[] code = Convert.FromHexString(hex);
        // The ends of the guest's fork range, as a segment holds its static gas, and a fork before it.
        foreach (IReleaseSpec spec in (IReleaseSpec[])[ReleaseSpec, Amsterdam.Instance, Constantinople.Instance])
        {
            nint entry = CompiledSegmentAt(code, hash, spec);
            if (spec != Constantinople.Instance) Assert.That(entry, Is.Not.EqualTo((nint)0), "The profile has no segment for this program");
            // A fork without an opcode the segment holds must leave it to the interpreter.
            if (entry == 0) continue;

            foreach (int head in CompiledSegmentHeads)
            {
                for (ulong gas = 0; gas <= CompiledSegmentMaxGas; gas++)
                {
                    Outcome compiled = Run(gas, CompiledSegmentInput, head, new CodeInfo(code), Table.Untraced, spec, entry: entry);
                    Outcome reference = Run(gas, CompiledSegmentInput, head, new CodeInfo(code), Table.Traced, spec);
                    Assert.That(Matches(compiled, reference), Is.True, $"{spec.Name}, head {head}, gas {gas}\n{compiled}\n{reference}");
                }
            }
        }
    }

    [Test]
    public void Branches_go_both_ways_across_the_seeded_stacks([Values("branch taken", "branch not taken")] string name)
    {
        CompiledSegmentPrograms.Program program = CompiledSegmentPrograms.All.Single(p => p.Name == name);

        // The two ways differ by the gas of a JUMPDEST.
        IEnumerable<ulong> gasLeft = CompiledSegmentHeads.Select(head =>
            Run(CompiledSegmentMaxGas, CompiledSegmentInput, head, new CodeInfo(program.Code), Table.Traced).GasLeft);

        Assert.That(gasLeft.Distinct().Count(), Is.EqualTo(2));
    }

    /// <summary>
    /// A compiled jump to a stack word jumps itself only where the code's bitmap already holds the destination, and
    /// leaves the rest to the interpreter: <see cref="Compiled_segment_matches_the_interpreter"/> runs each program on
    /// a fresh code, whose bitmap is empty, so this runs the jump onto a destination analyzed before.
    /// </summary>
    [Test]
    public void Compiled_jump_onto_an_analyzed_destination_matches_the_interpreter()
    {
        if (AotSegments.CodeHashes.IsEmpty)
            Assert.Ignore("Built without a guest profile");

        CompiledSegmentPrograms.Program program = CompiledSegmentPrograms.All.Single(static p => p.Name == "jump to a stack word");
        const int destination = 4;
        nint entry = CompiledSegmentAt(program.Code, program.Hash, ReleaseSpec);
        Assert.That(entry, Is.Not.EqualTo((nint)0), "The profile has no segment for this program");

        int landed = 0;
        for (int head = 1; head <= 64; head++)
        {
            // Only a seeded word of zero on top puts the jump on the JUMPDEST; any other faults.
            if (IsFault(Run(CompiledSegmentMaxGas, CompiledSegmentInput, head, new CodeInfo(program.Code), Table.Traced).Exception)) continue;
            landed++;
            for (ulong gas = 0; gas <= CompiledSegmentMaxGas; gas++)
            {
                Outcome compiled = Run(gas, CompiledSegmentInput, head, Analyzed(program.Code, destination), Table.Untraced, entry: entry);
                Outcome reference = Run(gas, CompiledSegmentInput, head, Analyzed(program.Code, destination), Table.Traced);
                Assert.That(Matches(compiled, reference), Is.True, $"head {head}, gas {gas}\n{compiled}\n{reference}");
            }
        }

        Assert.That(landed, Is.Positive, "No seeded stack puts the jump on its destination");

        static CodeInfo Analyzed(byte[] code, int destination)
        {
            CodeInfo info = new(code);
            Assert.That(info.AnalyzeJump(destination, info.IncrementalJumpBitmap, info.CodeSpan), Is.True);
            return info;
        }
    }

    [Test]
    public void Compiled_segments_need_the_forks_of_their_opcodes()
    {
        if (AotSegments.CodeHashes.IsEmpty)
            Assert.Ignore("Built without a guest profile");

        CompiledSegmentPrograms.Program push0 = CompiledSegmentPrograms.All.Single(static p => p.Name == "push0");
        CompiledSegmentPrograms.Program shifts = CompiledSegmentPrograms.All.Single(static p => p.Name == "shifts past the word");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CompiledSegmentAt(push0.Code, push0.Hash, Shanghai.Instance), Is.Not.EqualTo((nint)0));
            Assert.That(CompiledSegmentAt(push0.Code, push0.Hash, Paris.Instance), Is.EqualTo((nint)0));
            Assert.That(CompiledSegmentAt(shifts.Code, shifts.Hash, Constantinople.Instance), Is.Not.EqualTo((nint)0));
            Assert.That(CompiledSegmentAt(shifts.Code, shifts.Hash, Byzantium.Instance), Is.EqualTo((nint)0));
        }
    }

    /// <summary>The compiled segment the guest would install at position 0 of <paramref name="code"/> under <paramref name="spec"/>, or 0.</summary>
    private static nint CompiledSegmentAt(byte[] code, string hash, IReleaseSpec spec)
    {
        nint[] cache = new nint[code.Length];
        VirtualMachine<EthereumGasPolicy>.InstallCompiledSegments(spec, new ValueHash256(Convert.FromHexString(hash)), code.Length, cache);
        return cache[0];
    }
}
