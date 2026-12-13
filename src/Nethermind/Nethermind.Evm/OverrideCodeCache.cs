// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

/// <summary>
/// Remembers the Keccak hash and the analysed <see cref="CodeInfo"/> of code that arrives in state overrides.
/// </summary>
/// <remarks>
/// RPC clients replaying calls send the same override code again and again, and every call hashed it and
/// built (and later jump-analysed) a fresh <see cref="CodeInfo"/>. A small set-associative table keyed by a fast
/// content hash answers repeats, so a few codes used in turn do not evict each other; every hit is verified
/// byte for byte, so the hash and the CodeInfo always belong to exactly the bytes the caller passed. A second
/// table keyed by the hex text of the JSON value lets a repeat skip the code array as well; a hit is verified
/// by decoding the whole text against the entry's bytes, so the table keeps no copy of the text. It can keep
/// an entry that the first table has evicted, so at most 2 × 256 entries of up to 64 KB of code stay alive.
/// Entries are immutable and replaced whole, so concurrent requests at worst compute an entry twice. A shared
/// CodeInfo has no per-call state other than its lazily built jump-destination bitmap, which uses the same
/// protocol that lets the code cache share CodeInfo between block processing and RPC. A miss fills an empty way
/// of its set, or else replaces the ways of the set in turn.
/// </remarks>
internal static class OverrideCodeCache
{
    private const int Slots = 256;
    private const int Ways = 4;
    private const int Sets = Slots / Ways; // power of two
    private const int MaxCachedLength = 64 * 1024;
    private const int MaxCachedHexLength = 2 + 2 * MaxCachedLength;
    private const int HexCompareChunk = 256;

    /// <summary>The code, its Keccak hash and its <see cref="CodeInfo"/>, built from that code array.</summary>
    internal sealed class Entry(byte[] code, int fastHash, in ValueHash256 hash, CodeInfo info)
    {
        public readonly byte[] Code = code;
        public readonly int FastHash = fastHash;
        public readonly ValueHash256 Hash = hash;
        public readonly CodeInfo Info = info;
    }

    /// <summary>An entry found by hex text, with the fast hash of that text.</summary>
    private sealed class HexEntry(int fastHash, Entry resolved)
    {
        public readonly int FastHash = fastHash;
        public readonly Entry Resolved = resolved;
    }

    [InlineArray(Slots)]
    private struct EntryTable
    {
        private Entry? _element0;
    }

    [InlineArray(Slots)]
    private struct HexEntryTable
    {
        private HexEntry? _element0;
    }

    [InlineArray(Sets)]
    private struct TurnTable
    {
        private int _element0;
    }

    private static EntryTable _entries;
    private static HexEntryTable _hexEntries;
    private static TurnTable _nextWay;
    private static TurnTable _nextHexWay;

    /// <summary>Returns the Keccak hash and a <see cref="CodeInfo"/> of <paramref name="code"/>, with the code array they were built from.</summary>
    /// <param name="code">
    /// Kept by reference and served to later callers with equal bytes, so it must not be modified afterwards,
    /// as the world state already assumes of override code.
    /// </param>
    /// <remarks>On a hit the entry holds an earlier array with equal bytes, not <paramref name="code"/>.</remarks>
    public static Entry Resolve(byte[] code)
    {
        if (code.Length == 0 || code.Length > MaxCachedLength)
        {
            return new Entry(code, 0, code.Length == 0 ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(code), new CodeInfo(code));
        }

        int fastHash = ((ReadOnlySpan<byte>)code).FastHash();
        int set = fastHash & (Sets - 1);
        Span<Entry?> ways = ((Span<Entry?>)_entries).Slice(set * Ways, Ways);
        for (int way = 0; way < Ways; way++)
        {
            Entry? cached = Volatile.Read(ref ways[way]);
            if (cached is not null && cached.FastHash == fastHash && cached.Info.CodeSpan.SequenceEqual(code))
            {
                return cached;
            }
        }

        Entry entry = new(code, fastHash, ValueKeccak.Compute(code), new CodeInfo(code));
        Volatile.Write(ref ways[VictimWay(ways, ref _nextWay[set])], entry);
        return entry;
    }

    /// <summary>Finds the entry recorded for the JSON hex text <paramref name="hex"/>.</summary>
    /// <remarks>Only valid for text that the default <c>byte[]</c> JSON converter reads.</remarks>
    /// <param name="fastHash">The fast hash of <paramref name="hex"/> for <see cref="ResolveHex"/> on a miss.</param>
    public static bool TryGetByHex(ReadOnlySpan<byte> hex, out int fastHash, [NotNullWhen(true)] out Entry? entry)
    {
        fastHash = 0;
        if (hex.Length > 2 && hex.Length <= MaxCachedHexLength)
        {
            fastHash = hex.FastHash();
            Span<HexEntry?> ways = HexWays(fastHash);
            for (int way = 0; way < Ways; way++)
            {
                HexEntry? cached = Volatile.Read(ref ways[way]);
                if (cached is not null && cached.FastHash == fastHash && IsHexOf(hex, cached.Resolved.Code))
                {
                    entry = cached.Resolved;
                    return true;
                }
            }
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// Resolves <paramref name="code"/>, the bytes the default <c>byte[]</c> JSON converter read from
    /// <paramref name="hex"/>, and records the result for <see cref="TryGetByHex"/>.
    /// </summary>
    /// <param name="fastHash">The fast hash that <see cref="TryGetByHex"/> returned for <paramref name="hex"/>.</param>
    public static Entry ResolveHex(ReadOnlySpan<byte> hex, int fastHash, byte[] code)
    {
        Entry entry = Resolve(code);
        if (code.Length != 0 && hex.Length <= MaxCachedHexLength && IsPrefixedHexOfLength(hex, code.Length))
        {
            Span<HexEntry?> ways = HexWays(fastHash);
            Volatile.Write(ref ways[VictimWay(ways, ref _nextHexWay[fastHash & (Sets - 1)])], new HexEntry(fastHash, entry));
        }

        return entry;
    }

    private static Span<HexEntry?> HexWays(int fastHash) =>
        ((Span<HexEntry?>)_hexEntries).Slice((fastHash & (Sets - 1)) * Ways, Ways);

    private static bool IsPrefixedHexOfLength(ReadOnlySpan<byte> hex, int length) =>
        hex.Length == 2 + 2 * length && hex[0] == (byte)'0' && hex[1] == (byte)'x';

    /// <summary>Whether <paramref name="hex"/> is <c>0x</c> followed by exactly the hex digits of <paramref name="code"/>.</summary>
    [SkipLocalsInit]
    private static bool IsHexOf(ReadOnlySpan<byte> hex, ReadOnlySpan<byte> code)
    {
        if (!IsPrefixedHexOfLength(hex, code.Length)) return false;

        hex = hex[2..];
        Span<byte> decoded = stackalloc byte[HexCompareChunk];
        while (!code.IsEmpty)
        {
            int length = Math.Min(HexCompareChunk, code.Length);
            Span<byte> chunk = decoded[..length];
            if (!HexConverter.TryDecodeFromUtf8(hex[..(2 * length)], chunk) || !chunk.SequenceEqual(code[..length])) return false;
            hex = hex[(2 * length)..];
            code = code[length..];
        }

        return true;
    }

    /// <summary>Picks the way a new entry takes: the first empty one, else the set's next in turn.</summary>
    /// <remarks>Racing writers may pick the same way; one entry is then lost, which a cache allows.</remarks>
    private static int VictimWay<T>(Span<T?> ways, ref int turn) where T : class
    {
        for (int way = 0; way < ways.Length; way++)
        {
            if (Volatile.Read(ref ways[way]) is null) return way;
        }

        return (int)((uint)Interlocked.Increment(ref turn) % Ways);
    }
}
