// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Compression;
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

    [TestCase(128, false, Description = "The jump back to it hides that the conditional jump never falls through")]
    [TestCase(64, true, Description = "At most half the runs fall through, so the jump is the hotter way")]
    [TestCase(0, true)]
    public void A_trace_goes_past_a_conditional_jump_into_a_JUMPDEST_only_where_the_counts_tell_which_way(long fallRuns, bool goesOn)
    {
        // CALLDATASIZE x7  PUSH1 14  JUMPI  10: JUMPDEST  POP  STOP  STOP  14: JUMPDEST  PUSH1 1  PUSH1 10  JUMP
        byte[] code = Convert.FromHexString("36191919191919600e575b5000005b6001600a56");
        ProfileStats stats = Stats([code]);
        CodeStats added = stats.Codes.Values.Single();
        foreach (int pc in new[] { 10, 11, 12 }) added.Counts![pc] = fallRuns;
        added.Counts![13] = 0;
        Select(stats, maxTraces: 1);

        TraceSpec trace = GuestProfile.Read(ProfilePath).Single().Traces.Single();
        Assert.That((trace.Start, trace.Branches), Is.EqualTo((0, goesOn ? new[] { true } : [])));
    }

    [TestCase(2)]
    [TestCase(3, Description = "May have been resumed from version 2")]
    public void Statistics_that_may_mix_in_init_code_are_refused(byte version)
    {
        Stats([[0x60, 0x01, 0x50, 0x00]]).Save(StatsPath);
        byte[] raw;
        using (GZipStream gzip = new(File.OpenRead(StatsPath), CompressionMode.Decompress))
        using (MemoryStream plain = new())
        {
            gzip.CopyTo(plain);
            raw = plain.ToArray();
        }

        raw[4] = version; // The version, after the magic.
        using (GZipStream gzip = new(File.Create(StatsPath), CompressionLevel.Fastest)) gzip.Write(raw);

        Assert.That(() => ProfileStats.Load(StatsPath), Throws.TypeOf<InvalidDataException>().With.Message.Contains("collect them again"));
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
    private static ProfileStats Stats(byte[][] codes)
    {
        ProfileStats stats = new() { Blocks = 2 };
        stats.BlockNumbers.UnionWith([1, 2]);
        foreach (byte[] code in codes)
        {
            CodeStats added = stats.GetOrAdd(ValueKeccak.Compute(code), code);
            added.ExecutedBlocks = 2;
            added.WitnessBlocks = 2;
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
