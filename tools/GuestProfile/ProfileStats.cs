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
/// A gzip stream of: the magic <c>NMPS</c>, a version u16, the block count u64 and the code count u32, then per code
/// the hash (32 bytes), the code length u32 and the code, the witness and executed block counts u64, and the count of
/// positions that ran u32 followed by each as position u32 and count u64. Integers are little-endian.
/// </remarks>
internal sealed class ProfileStats
{
    private const uint Magic = 0x53504D4E; // "NMPS"
    private const ushort Version = 1;

    public Dictionary<ValueHash256, CodeStats> Codes { get; } = [];

    public long Blocks { get; set; }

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
        if (reader.ReadUInt32() != Magic || reader.ReadUInt16() != Version)
            throw new InvalidDataException($"{path} is not version {Version} profile statistics");

        stats.Blocks = reader.ReadInt64();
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
            writer.Write((uint)Codes.Count);
            foreach ((ValueHash256 hash, CodeStats code) in Codes)
            {
                writer.Write(hash.Bytes);
                writer.Write((uint)code.Code.Length);
                writer.Write(code.Code);
                writer.Write(code.WitnessBlocks);
                writer.Write(code.ExecutedBlocks);
                long[]? counts = code.Counts;
                writer.Write(counts is null ? 0u : (uint)counts.Count(n => n != 0));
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
}
