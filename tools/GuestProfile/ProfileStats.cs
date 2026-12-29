// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Compression;
using Nethermind.Core.Crypto;

namespace Nethermind.GuestProfile;

/// <summary>What the guest did with one code over the profiled blocks.</summary>
internal sealed class CodeStats(byte[] code)
{
    public byte[] Code { get; } = code;

    /// <summary>The blocks whose witness held the code.</summary>
    public long WitnessBlocks { get; set; }

    /// <summary>The blocks that ran the code.</summary>
    public long ExecutedBlocks { get; set; }

    /// <summary>How many times each instruction ran, by position; <see langword="null"/> until the code runs.</summary>
    public long[]? Counts { get; set; }
}

/// <summary>The statistics the profile is selected from: per code, how often blocks carried and ran it.</summary>
/// <remarks>
/// A gzip stream of: the magic <c>NMPS</c>, a version u16, the block count u64, the instructions init code ran
/// u64 (version 3 on), the count of runs of profiled block
/// numbers u32 followed by each run as its first and last number u64 (version 2 on), and the code count u32, then per
/// code the hash (32 bytes), the code length u32 and the code, the witness and executed block counts u64, and the count
/// of positions that ran u32 followed by each as position u32 and count u64. Integers are little-endian.
/// </remarks>
internal sealed class ProfileStats
{
    private const uint Magic = 0x53504D4E; // "NMPS"
    private const ushort Version = 3;

    public Dictionary<ValueHash256, CodeStats> Codes { get; } = [];

    /// <summary>How many blocks the statistics hold.</summary>
    public long Blocks { get; set; }

    /// <summary>How many instructions init code ran. No trace can run there, so they are in no code's counts.</summary>
    /// <remarks>Statistics from before version 3 counted them under the hash of the init code.</remarks>
    public long InitCodeRuns { get; set; }

    /// <summary>The numbers of the blocks the statistics hold, so that a later run can leave them out.</summary>
    /// <remarks>Version 1 did not keep them: statistics read from it hold <see cref="Blocks"/> blocks that are not here.</remarks>
    public HashSet<long> BlockNumbers { get; } = [];

    /// <summary>How many of the <see cref="Blocks"/> are not in <see cref="BlockNumbers"/>, from version 1.</summary>
    public long UnnumberedBlocks => Blocks - BlockNumbers.Count;

    public CodeStats GetOrAdd(in ValueHash256 hash, ReadOnlySpan<byte> code)
    {
        if (!Codes.TryGetValue(hash, out CodeStats? stats))
            Codes[hash] = stats = new CodeStats(code.ToArray());
        return stats;
    }

    public static ProfileStats Load(string path)
    {
        ProfileStats stats = new();
        if (!File.Exists(path)) return stats;

        using FileStream file = File.OpenRead(path);
        using GZipStream gzip = new(file, CompressionMode.Decompress);
        using BinaryReader reader = new(gzip);
        ushort version = reader.ReadUInt32() == Magic ? reader.ReadUInt16() : (ushort)0;
        if (version is < 1 or > Version)
            throw new InvalidDataException($"{path} is not profile statistics of version 1 to {Version}");

        stats.Blocks = reader.ReadInt64();
        if (version >= 3) stats.InitCodeRuns = reader.ReadInt64();
        if (version >= 2)
        {
            uint runs = reader.ReadUInt32();
            for (uint r = 0; r < runs; r++)
            {
                long first = reader.ReadInt64(), last = reader.ReadInt64();
                for (long number = first; number <= last; number++) stats.BlockNumbers.Add(number);
            }
        }

        uint count = reader.ReadUInt32();
        for (uint i = 0; i < count; i++)
        {
            ValueHash256 hash = new(reader.ReadBytes(ValueHash256.MemorySize));
            CodeStats code = new(reader.ReadBytes(checked((int)reader.ReadUInt32())))
            {
                WitnessBlocks = reader.ReadInt64(),
                ExecutedBlocks = reader.ReadInt64()
            };
            uint positions = reader.ReadUInt32();
            if (positions > 0) code.Counts = new long[code.Code.Length];
            for (uint p = 0; p < positions; p++)
            {
                int pc = checked((int)reader.ReadUInt32());
                code.Counts![pc] = reader.ReadInt64();
            }

            stats.Codes[hash] = code;
        }

        return stats;
    }

    /// <summary>Writes the statistics to <paramref name="path"/> through a temporary file, so a reader never sees a partial one.</summary>
    public void Save(string path)
    {
        string temporary = path + ".tmp";
        using (FileStream file = File.Create(temporary))
        using (GZipStream gzip = new(file, CompressionLevel.Fastest))
        using (BinaryWriter writer = new(gzip))
        {
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(Blocks);
            writer.Write(InitCodeRuns);
            List<(long First, long Last)> runs = Runs(BlockNumbers);
            writer.Write((uint)runs.Count);
            foreach ((long first, long last) in runs)
            {
                writer.Write(first);
                writer.Write(last);
            }

            writer.Write((uint)Codes.Count);
            foreach ((ValueHash256 hash, CodeStats code) in Codes)
            {
                writer.Write(hash.Bytes);
                writer.Write((uint)code.Code.Length);
                writer.Write(code.Code);
                writer.Write(code.WitnessBlocks);
                writer.Write(code.ExecutedBlocks);
                long[]? counts = code.Counts;
                uint positions = 0;
                if (counts is not null)
                {
                    foreach (long n in counts)
                        if (n != 0) positions++;
                }

                writer.Write(positions);
                if (counts is null) continue;
                for (int pc = 0; pc < counts.Length; pc++)
                {
                    if (counts[pc] == 0) continue;
                    writer.Write((uint)pc);
                    writer.Write(counts[pc]);
                }
            }
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The runs of consecutive numbers in <paramref name="numbers"/>, in order.</summary>
    private static List<(long First, long Last)> Runs(HashSet<long> numbers)
    {
        long[] sorted = new long[numbers.Count];
        numbers.CopyTo(sorted);
        Array.Sort(sorted);
        List<(long First, long Last)> runs = [];
        for (int i = 0; i < sorted.Length; i++)
        {
            if (runs.Count > 0 && runs[^1].Last == sorted[i] - 1) runs[^1] = (runs[^1].First, sorted[i]);
            else runs.Add((sorted[i], sorted[i]));
        }

        return runs;
    }

    /// <summary>The sum of <paramref name="counts"/>.</summary>
    public static long Total(long[] counts)
    {
        long total = 0;
        foreach (long n in counts) total = checked(total + n);
        return total;
    }
}
