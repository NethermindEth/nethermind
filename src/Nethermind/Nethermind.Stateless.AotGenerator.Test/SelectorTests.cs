// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.GuestProfile;
using NUnit.Framework;

namespace Nethermind.Stateless.AotGenerator.Test;

/// <summary>The profile decides the guest's verification key, so it must depend on what the statistics hold alone, and
/// spend the ROM only where a trace can run.</summary>
public class SelectorTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("guest-profile-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void Equal_scores_are_chosen_the_same_whatever_order_the_blocks_arrived_in()
    {
        // PUSH1 1 (or 2)  POP  STOP
        byte[][] codes = [[0x60, 0x01, 0x50, 0x00], [0x60, 0x02, 0x50, 0x00]];

        byte[] forward = Select(Stats(codes), maxTraces: 1);
        byte[] backward = Select(Stats([codes[1], codes[0]]), maxTraces: 1);

        Assert.That(backward, Is.EqualTo(forward));
    }

    [TestCase(2, 1)]
    [TestCase(0, 0, Description = "Init code, as statistics from before version 3 counted it")]
    public void Only_a_code_some_witness_carried_is_traced(long witnessBlocks, int traced)
    {
        ProfileStats stats = Stats([[0x60, 0x01, 0x50, 0x00]], witnessBlocks);
        Select(stats, maxTraces: 10);

        Assert.That(GuestProfile.Read(ProfilePath).Count(static code => code.Traces.Length > 0), Is.EqualTo(traced));
    }

    [Test]
    public void Statistics_keep_what_init_code_ran()
    {
        ProfileStats stats = Stats([[0x60, 0x01, 0x50, 0x00]]);
        stats.InitCodeRuns = 7;
        stats.Save(StatsPath);
        ProfileStats loaded = ProfileStats.Load(StatsPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded.InitCodeRuns, Is.EqualTo(7));
            Assert.That(loaded.Blocks, Is.EqualTo(stats.Blocks));
            Assert.That(loaded.BlockNumbers, Is.EquivalentTo(stats.BlockNumbers));
            Assert.That(loaded.Codes.Keys, Is.EquivalentTo(stats.Codes.Keys));
        }
    }

    private string StatsPath => Path.Join(_directory, "test.stats");
    private string ProfilePath => Path.Join(_directory, "test.nmgp");

    /// <summary>Two blocks that ran every instruction of each code 128 times.</summary>
    private static ProfileStats Stats(byte[][] codes, long witnessBlocks = 2)
    {
        ProfileStats stats = new() { Blocks = 2 };
        stats.BlockNumbers.UnionWith([1, 2]);
        foreach (byte[] code in codes)
        {
            CodeStats added = stats.GetOrAdd(ValueKeccak.Compute(code), code);
            added.ExecutedBlocks = 2;
            added.WitnessBlocks = witnessBlocks;
            added.Counts = new long[code.Length];
            foreach (Op op in Segments.Parse(code)) added.Counts[op.Pc] = 128;
        }

        return stats;
    }

    private byte[] Select(ProfileStats stats, int maxTraces)
    {
        stats.Save(StatsPath);
        Assert.That(Selector.Run(StatsPath, ProfilePath, maxTraces, maxKnownBytes: 0, minBlocks: 2, maxRows: 1_000_000), Is.Zero);
        return File.ReadAllBytes(ProfilePath);
    }
}
