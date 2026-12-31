// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;

namespace Nethermind.PQ.Primitives;

/// <summary>Where a one-time or few-time key lives: the tree it belongs to and its index in that tree.</summary>
/// <remarks>Both numbers go into every tweak of the key, so equal hash inputs at different addresses never collide.</remarks>
public readonly record struct KeyAddress(uint Tree, uint Index);

/// <summary>
/// The public setting of all schemes in this module: the public parameter P and the hash length n.
/// </summary>
/// <remarks>
/// Every scheme is built from one tweakable hash, <c>Th(P, T, M) = first n bytes of Keccak-256(P || T || M)</c>, where
/// P is the 16 or 32 bytes of the public parameter and T is a 16-byte tweak: byte 0 the kind of hash, byte 1 an
/// auxiliary number (tree height), bytes 2-3 the chain or tree number, bytes 4-7 the tree index of the key,
/// bytes 8-11 the key index, bytes 12-15 the position (all numbers little-endian). Secret values are
/// <c>PRF(seed, T) = first n bytes of Keccak-256(seed || T)</c> with a 32-byte seed; the kinds of T used for secrets
/// and for hashes are disjoint. Both P and the tweak have a length that is a multiple of eight, so that a hash input
/// fills whole 64-bit lanes of the Keccak state and the vectorised code can write the lanes directly.
/// A secret value depends on the seed, the kind of scheme (one kind for WOTS and WOTS+) and the address of its key,
/// not on the parameters of the scheme, on P or on n (a shorter value is the start of the longer one). A seed and an
/// address therefore belong to one set of parameters and one setting: used with another, they give a key that shares
/// secret values with the first, and a signature of one key helps to forge one of the other.
/// </remarks>
public sealed class PrimitivesContext
{
    /// <summary>The length of the private key (the seed) in bytes.</summary>
    public const int SeedLength = 32;

    private readonly byte[] _parameter;
    internal readonly ulong[] Prefix;

    /// <summary>Creates a setting from the public parameter (16 or 32 bytes) and the hash length n (16 or 32).</summary>
    public PrimitivesContext(ReadOnlySpan<byte> publicParameter, int n = 32)
    {
        if (publicParameter.Length is not (16 or 32)) throw new ArgumentException("The public parameter must have 16 or 32 bytes.", nameof(publicParameter));
        if (n is not (16 or 32)) throw new ArgumentOutOfRangeException(nameof(n), "n must be 16 or 32.");
        _parameter = publicParameter.ToArray();
        N = n;
        Prefix = new ulong[publicParameter.Length / 8];
        Lanes.Load(publicParameter, Prefix);
    }

    /// <summary>A setting with n = 32 and a public parameter of 32 zero bytes: for tests and benchmarks, not for keys.</summary>
    public static PrimitivesContext Default { get; } = new(new byte[32]);

    /// <summary>The hash length n in bytes.</summary>
    public int N { get; }

    /// <summary>The public parameter P.</summary>
    public ReadOnlySpan<byte> PublicParameter => _parameter;

    internal int NLanes => N >> 3;
}

/// <summary>The kinds of tweak, and the packing of a tweak into two 64-bit lanes.</summary>
internal static class Tweak
{
    // Secret values: used only in PRF(seed, T).
    internal const byte SkLamport = 0x01, SkWots = 0x02, SkTargetSum = 0x03, SkRandom = 0x04, SkFors = 0x05, SkHors = 0x06;

    // Hashes of the schemes.
    internal const byte LamportPublic = 0x11, LamportNode = 0x12;
    internal const byte WotsChain = 0x21, WotsNode = 0x22, WotsPlusChain = 0x23, WotsPlusNode = 0x24, TargetSumChain = 0x25, TargetSumNode = 0x26;
    internal const byte HorsLeaf = 0x31, HorsNode = 0x32, ForsLeaf = 0x33, ForsNode = 0x34, ForsRoots = 0x35;
    internal const byte MerkleNode = 0x41;
    internal const byte Message = 0x51;

    /// <summary>Bytes 0-7 of the tweak: kind, auxiliary byte, chain or tree number, tree index.</summary>
    internal static ulong T0(byte kind, byte aux, ushort chain, uint tree) => kind | (ulong)aux << 8 | (ulong)chain << 16 | (ulong)tree << 32;

    /// <summary>Bytes 8-15 of the tweak: key index and position.</summary>
    internal static ulong T1(uint key, uint position) => key | (ulong)position << 32;

    internal static void Write(Span<byte> tweak, byte kind, byte aux, ushort chain, uint tree, uint key, uint position)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(tweak, T0(kind, aux, chain, tree));
        BinaryPrimitives.WriteUInt64LittleEndian(tweak[8..], T1(key, position));
    }
}

/// <summary>Conversions between byte strings and the 64-bit lanes that the hash engine works on.</summary>
internal static class Lanes
{
    internal static void Load(ReadOnlySpan<byte> bytes, Span<ulong> lanes)
    {
        for (int i = 0; i < lanes.Length; i++) lanes[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(8 * i)..]);
    }

    internal static void Store(ReadOnlySpan<ulong> lanes, Span<byte> bytes)
    {
        for (int i = 0; i < lanes.Length; i++) BinaryPrimitives.WriteUInt64LittleEndian(bytes[(8 * i)..], lanes[i]);
    }

    /// <summary>Checks the length of a seed and loads it.</summary>
    internal static void LoadSeed(ReadOnlySpan<byte> seed, Span<ulong> lanes)
    {
        if (seed.Length != PrimitivesContext.SeedLength) throw new ArgumentException("The seed must have 32 bytes.", nameof(seed));
        Load(seed, lanes);
    }
}
