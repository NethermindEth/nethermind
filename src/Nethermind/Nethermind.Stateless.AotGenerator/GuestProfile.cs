// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Compression;

namespace Nethermind.Stateless.AotGenerator;

/// <summary>A code the guest profile names: its bytes, whether the guest keeps them to skip hashing the code, and
/// the traces the guest runs compiled.</summary>
/// <param name="Hash">The Keccak-256 hash of <paramref name="Code"/>.</param>
/// <param name="Code">The bytecode.</param>
/// <param name="Known">Whether the guest takes the hash of a witness code with these bytes from the profile.</param>
/// <param name="Traces">The compiled traces, by ascending start.</param>
internal sealed record ProfiledCode(byte[] Hash, byte[] Code, bool Known, TraceSpec[] Traces);

/// <summary>A compiled trace: where it starts, how many instructions it takes and, for each conditional jump it goes
/// on across, whether it follows the jump. See <see cref="Segments.Trace"/>.</summary>
internal sealed record TraceSpec(int Start, int Length, bool[] Branches)
{
    /// <summary>Rebuilds the trace of <paramref name="map"/> this describes.</summary>
    public Segment Build(CodeMap map)
    {
        int next = 0;
        Segment trace = Segments.Trace(map, Start, Length, _ => next < Branches.Length ? Branches[next++] : null);
        if (trace.Ops.Length != Length || next != Branches.Length)
            throw new InvalidDataException($"The trace at {Start} takes {trace.Ops.Length} instructions and {next} branches, not {Length} and {Branches.Length}.");
        return trace;
    }
}

/// <summary>The guest profile: the codes the ZisK guest compiles segments of or knows the hash of.</summary>
/// <remarks>
/// A gzip stream of: the magic <c>NMGP</c>, a version u16, a code count u32, then per code, by ascending hash, the
/// hash (32 bytes), flags u8 (1: known), the code length u32, the code and a trace count u32, then per trace its start
/// u32, length u16, branch count u16 and the branches, a bit each (1: follow the jump) from the low bit of each byte.
/// Integers are little-endian.
/// </remarks>
internal static class GuestProfile
{
    private const uint Magic = 0x50474D4E; // "NMGP"
    private const ushort Version = 2;
    private const byte KnownFlag = 1;

    public static IReadOnlyList<ProfiledCode> Read(string path)
    {
        using FileStream file = File.OpenRead(path);
        using GZipStream gzip = new(file, CompressionMode.Decompress);
        using BinaryReader reader = new(gzip);
        if (reader.ReadUInt32() != Magic) throw new InvalidDataException($"{path} is not a guest profile");
        ushort version = reader.ReadUInt16();
        if (version != Version) throw new InvalidDataException($"{path} has profile version {version}, not {Version}");

        int count = checked((int)reader.ReadUInt32());
        List<ProfiledCode> codes = [];
        byte[]? previous = null;
        for (int i = 0; i < count; i++)
        {
            byte[] hash = reader.ReadBytes(32);
            byte flags = reader.ReadByte();
            byte[] code = reader.ReadBytes(checked((int)reader.ReadUInt32()));
            TraceSpec[] traces = new TraceSpec[checked((int)reader.ReadUInt32())];
            for (int t = 0; t < traces.Length; t++)
            {
                int start = checked((int)reader.ReadUInt32());
                int length = reader.ReadUInt16();
                bool[] branches = new bool[reader.ReadUInt16()];
                byte[] bits = reader.ReadBytes((branches.Length + 7) / 8);
                for (int b = 0; b < branches.Length; b++) branches[b] = (bits[b / 8] >> (b % 8) & 1) != 0;
                traces[t] = new TraceSpec(start, length, branches);
            }

            if (hash.Length != 32 || (flags & ~KnownFlag) != 0) throw new InvalidDataException($"{path}: code {i} is malformed");
            // The guest takes a known code's hash from the profile and finds compiled segments by it, so a code filed
            // under another hash would run under an account whose code it is not.
            if (!Keccak256.Hash(code).AsSpan().SequenceEqual(hash))
                throw new InvalidDataException($"{path}: code {Convert.ToHexString(hash)} does not hash to it");
            if (previous is not null && previous.AsSpan().SequenceCompareTo(hash) >= 0) throw new InvalidDataException($"{path}: codes are not in ascending hash order");
            for (int t = 0; t < traces.Length; t++)
            {
                if ((uint)traces[t].Start >= (uint)code.Length || (t > 0 && traces[t].Start <= traces[t - 1].Start))
                    throw new InvalidDataException($"{path}: code {Convert.ToHexString(hash)} has trace starts out of order or range");
            }

            codes.Add(new ProfiledCode(hash, code, (flags & KnownFlag) != 0, traces));
            previous = hash;
        }

        if (gzip.ReadByte() != -1) throw new InvalidDataException($"{path} has data past its last code");
        return codes;
    }

    public static void Write(string path, IEnumerable<ProfiledCode> codes)
    {
        ProfiledCode[] sorted = codes.OrderBy(c => c.Hash, ByteArrayComparer.Instance).ToArray();
        using FileStream file = File.Create(path);
        using GZipStream gzip = new(file, CompressionLevel.SmallestSize);
        using BinaryWriter writer = new(gzip);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write((uint)sorted.Length);
        foreach (ProfiledCode code in sorted)
        {
            writer.Write(code.Hash);
            writer.Write(code.Known ? KnownFlag : (byte)0);
            writer.Write((uint)code.Code.Length);
            writer.Write(code.Code);
            writer.Write((uint)code.Traces.Length);
            foreach (TraceSpec trace in code.Traces)
            {
                writer.Write((uint)trace.Start);
                writer.Write(checked((ushort)trace.Length));
                writer.Write(checked((ushort)trace.Branches.Length));
                byte[] bits = new byte[(trace.Branches.Length + 7) / 8];
                for (int b = 0; b < trace.Branches.Length; b++)
                {
                    if (trace.Branches[b]) bits[b / 8] |= (byte)(1 << (b % 8));
                }

                writer.Write(bits);
            }
        }
    }

    internal sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
