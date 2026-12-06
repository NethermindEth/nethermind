// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Evm.CodeAnalysis;
using NUnit.Framework;

namespace Nethermind.Evm.Test.CodeAnalysis;

[TestFixture]
public class StackEntryMapTests
{
    /// <summary>
    /// A hub with a static JUMPI into every entry of a loop of entries, each falling into the next, the last popping and
    /// jumping back to the first: every turn of the loop raises every entry in it, and each raise reaches the hub.
    /// </summary>
    /// <param name="loopEntries">The entries in the loop.</param>
    /// <param name="hubJumps">Whether the hub jumps into the loop; without, its PUSH2s are popped instead.</param>
    private static byte[] HubOverRisingLoop(int loopEntries, bool hubJumps)
    {
        // JUMPDEST STOP | JUMPDEST (PUSH0 PUSH2 loop_k JUMPI)* STOP | JUMPDEST* POP PUSH2 loop_0 JUMP
        List<byte> code = [0x5b, 0x00, 0x5b];
        int loop = 3 + 5 * loopEntries + 1;
        for (int k = 0; k < loopEntries; k++)
        {
            int target = loop + k;
            code.AddRange([0x5f, 0x61, (byte)(target >> 8), (byte)target, hubJumps ? (byte)0x57 : (byte)0x50]);
        }

        code.Add(0x00);
        for (int k = 0; k < loopEntries; k++)
            code.Add(0x5b);
        code.AddRange([0x50, 0x61, (byte)(loop >> 8), (byte)loop, 0x56]);
        return code.ToArray();
    }

    private static long Work(byte[] code)
    {
        StackEntryMap.Create(code, new CodeInfo(code).JumpDestinationBitmap, out long work);
        return work;
    }

    /// <summary>The most work the solving may do on <paramref name="code"/>.</summary>
    /// <remarks>
    /// Every entry is taken at most MaxRaises + 2 times and every term visited as often; an instruction adds at most
    /// two terms and an entry.
    /// </remarks>
    private static long Bound(byte[] code) => (StackEntryMap.MaxRaises + 2L) * (3L * code.Length + 2);

    [TestCase(4094, TestName = "24 KB")]
    [TestCase(8190, TestName = "48 KB")]
    public void Solving_stays_linear_when_raises_fan_into_one_entry(int loopEntries)
    {
        byte[] adversarial = HubOverRisingLoop(loopEntries, hubJumps: true);
        long work = Work(adversarial);
        long control = Work(HubOverRisingLoop(loopEntries, hubJumps: false));

        Assert.That(work, Is.LessThanOrEqualTo(Bound(adversarial)));
        Assert.That(work, Is.LessThanOrEqualTo(2 * control));
    }

    [Test]
    public void Solving_work_per_byte_does_not_grow_with_the_code()
    {
        double least = double.MaxValue;
        double most = 0;
        foreach (int loopEntries in (int[])[64, 128, 256, 512, 1024, 2048, 4094, 8190])
        {
            byte[] code = HubOverRisingLoop(loopEntries, hubJumps: true);
            double perByte = (double)Work(code) / code.Length;
            least = Math.Min(least, perByte);
            most = Math.Max(most, perByte);
        }

        Assert.That(most, Is.LessThanOrEqualTo(1.5 * least));
    }

    /// <summary>
    /// Random code dense in entries and static jumps between them, forwards and backwards, with pushes and pops so that
    /// loops rise, fall or hold.
    /// </summary>
    private static byte[] DenseJumps(int size, int seed)
    {
        Random random = new(seed);
        List<byte> code = [];
        List<int> entries = [];
        List<int> targets = [];
        while (code.Count < size)
        {
            switch (random.Next(8))
            {
                case 0:
                case 1:
                    entries.Add(code.Count);
                    code.Add(0x5b);
                    break;
                case 2:
                    code.Add(0x5f);
                    break;
                case 3:
                    code.Add(0x50);
                    break;
                case 4:
                case 5:
                    // PUSH0 PUSH2 target JUMPI
                    code.AddRange([0x5f, 0x61, 0, 0, 0x57]);
                    targets.Add(code.Count - 3);
                    break;
                case 6:
                    // PUSH2 target JUMP
                    code.AddRange([0x61, 0, 0, 0x56]);
                    targets.Add(code.Count - 3);
                    break;
                default:
                    code.Add(random.Next(4) == 0 ? (byte)0x00 : (byte)0x80);
                    break;
            }
        }

        foreach (int at in targets)
        {
            int target = entries[random.Next(entries.Count)];
            code[at] = (byte)(target >> 8);
            code[at + 1] = (byte)target;
        }

        return code.ToArray();
    }

    [Test]
    public void Solving_stays_within_its_bound_on_dense_jumps([Values(1024, 8192, 24576, 49152)] int size, [Range(1, 4)] int seed)
    {
        byte[] code = DenseJumps(size, seed);
        Assert.That(Work(code), Is.LessThanOrEqualTo(Bound(code)));
    }

    [Test]
    public void Rising_loop_and_the_hub_into_it_fit_no_height()
    {
        byte[] code = HubOverRisingLoop(64, hubJumps: true);
        StackEntryMap map = StackEntryMap.Create(code, new CodeInfo(code).JumpDestinationBitmap);
        int loop = 3 + 5 * 64 + 1;
        Assert.That(map.EntryAt(3), Is.EqualTo(StackEntryMap.Never), "hub");
        for (int k = 0; k < 64; k++)
            Assert.That(map.EntryAt(loop + k + 1), Is.EqualTo(StackEntryMap.Never), $"loop entry {k}");
        Assert.That(map.EntryAt(1), Is.Not.EqualTo(StackEntryMap.Never), "halting entry");
    }
}
