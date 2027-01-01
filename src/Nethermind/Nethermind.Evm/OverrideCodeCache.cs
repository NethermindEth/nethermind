// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text.Json;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Serialization.Json;

namespace Nethermind.Evm;

/// <summary>
/// Remembers the decoded bytes, Keccak hash, and analysed <see cref="CodeInfo"/> of code that arrives in state overrides.
/// </summary>
/// <remarks>
/// The JSON table reuses decoded bytes after checking the full hex token. The identity and content tables
/// also retain the hash and <see cref="CodeInfo"/>. If both evict an entry, the next lookup rebuilds it
/// from the bytes. A displaced identity can reuse a content slot after checking the array reference.
/// Content matches across arrays require byte equality. Concurrent misses can construct independent
/// entries for the same code. Each table publishes complete entries or arrays in a single write.
/// </remarks>
internal static class OverrideCodeCache
{
    private const int Slots = byte.MaxValue + 1;
    private const int MaxCachedLength = 64 * 1024;

    private sealed class Entry(byte[] code, in ValueHash256 hash, CodeInfo info)
    {
        public readonly byte[] Code = code;
        public readonly ValueHash256 Hash = hash;
        public readonly CodeInfo Info = info;
    }

    [InlineArray(Slots)]
    private struct Table<T>
    {
        private T _element0;
    }

    private static Table<Entry?> _entries;
    private static Table<Entry?> _byRef;
    // JSON hits only need the bytes. Let the analysis expire when both entry tables evict it.
    private static Table<byte[]?> _byHex;
    // A displaced identity can name a content slot without retaining another entry.
    private static Table<byte> _displaced;

    /// <summary>Reads a JSON override <c>code</c> property, reusing the cached <c>byte[]</c> on verified UTF-8 hex hits.</summary>
    public static byte[]? ReadCode(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped && !reader.HasValueSequence)
        {
            ReadOnlySpan<byte> utf8 = reader.ValueSpan;
            if (utf8.Length >= 4 && (utf8.Length & 1) == 0 && utf8.Length <= 2 + 2 * MaxCachedLength
                && utf8[0] == (byte)'0' && utf8[1] == (byte)'x')
            {
                ReadOnlySpan<byte> hexDigits = utf8[2..];
                int hexSlot = HashHexSample(hexDigits) & (Slots - 1);
                byte[]? cached = Volatile.Read(ref _byHex[hexSlot]);
                if (cached is not null && MatchesUtf8Hex(hexDigits, cached))
                {
                    return cached;
                }

                byte[]? decoded = TypeInfoJsonSerializer.Deserialize<byte[]>(ref reader, options);
                if (decoded is { Length: > 0 and <= MaxCachedLength })
                {
                    byte[] resolved = ResolveEntry(decoded).Code;
                    Volatile.Write(ref _byHex[hexSlot], resolved);
                    return resolved;
                }

                return decoded;
            }
        }

        return TypeInfoJsonSerializer.Deserialize<byte[]>(ref reader, options);
    }

    // Caller-owned arrays can change between applications. Never key them by identity.
    internal static byte[] Snapshot(ReadOnlySpan<byte> code)
    {
        if (code.Length is > 0 and <= MaxCachedLength)
        {
            byte slot = unchecked((byte)code.FastHash());
            Entry? cached = Volatile.Read(ref _entries[slot]);
            if (cached is not null && code.SequenceEqual(cached.Code)) return cached.Code;
        }

        return code.ToArray();
    }

    /// <summary>Returns the Keccak hash and a <see cref="CodeInfo"/> of <paramref name="code"/>.</summary>
    /// <param name="code">
    /// Kept by reference and served to later callers with equal bytes, so it must not be modified afterwards,
    /// as the world state already assumes of override code.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Resolve(byte[] code, out ValueHash256 codeHash, out CodeInfo codeInfo)
    {
        if ((uint)(code.Length - 1) >= MaxCachedLength)
        {
            ResolveUncached(code, out codeHash, out codeInfo);
            return;
        }

        Entry entry = ResolveEntry(code);
        codeHash = entry.Hash;
        codeInfo = entry.Info;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ResolveUncached(byte[] code, out ValueHash256 codeHash, out CodeInfo codeInfo)
    {
        codeHash = code.Length == 0 ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(code);
        codeInfo = new CodeInfo(code);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Entry ResolveEntry(byte[] code)
    {
        int refIndex = RuntimeHelpers.GetHashCode(code) & (Slots - 1);
        Entry? entry = Volatile.Read(ref _byRef[refIndex]);
        return entry is not null && ReferenceEquals(entry.Code, code)
            ? entry
            : ResolveMiss(code, refIndex);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Entry ResolveMiss(byte[] code, int refIndex)
    {
        byte hint = Volatile.Read(ref _displaced[refIndex]);
        Entry? displaced = Volatile.Read(ref _entries[hint]);
        if (displaced is not null && ReferenceEquals(displaced.Code, code))
        {
            return displaced;
        }

        byte contentIndex = unchecked((byte)((ReadOnlySpan<byte>)code).FastHash());
        ref Entry? slot = ref _entries[contentIndex];
        Entry? entry = Volatile.Read(ref slot);
        if (entry is not null)
        {
            if (ReferenceEquals(entry.Code, code))
            {
                Volatile.Write(ref _displaced[refIndex], contentIndex);
                return entry;
            }

            if (entry.Info.CodeSpan.SequenceEqual(code))
            {
                return entry;
            }
        }

        ValueHash256 codeHash = ValueKeccak.Compute(code);
        CodeInfo codeInfo = new(code);
        Entry created = new(code, in codeHash, codeInfo);
        Volatile.Write(ref slot, created);
        Volatile.Write(ref _byRef[refIndex], created);
        return created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashHexSample(ReadOnlySpan<byte> hexDigits)
    {
        const ulong Prime = 0x9E3779B97F4A7C15UL;
        const ulong CaseFold = 0x2020202020202020UL;
        int len = hexDigits.Length;
        ulong hash = (ulong)len * Prime;
        if (len >= 32)
        {
            ulong s0 = BinaryPrimitives.ReadUInt64LittleEndian(hexDigits) | CaseFold;
            ulong s1 = BinaryPrimitives.ReadUInt64LittleEndian(hexDigits.Slice(len / 3, sizeof(ulong))) | CaseFold;
            ulong s2 = BinaryPrimitives.ReadUInt64LittleEndian(hexDigits.Slice((2 * len) / 3, sizeof(ulong))) | CaseFold;
            ulong s3 = BinaryPrimitives.ReadUInt64LittleEndian(hexDigits.Slice(len - sizeof(ulong), sizeof(ulong))) | CaseFold;
            hash ^= s0 * Prime;
            hash = ((hash << 27) | (hash >> 37)) ^ (s1 * 0xBF58476D1CE4E5B9UL);
            hash ^= s2 * Prime;
            hash = ((hash << 31) | (hash >> 33)) ^ (s3 * 0x94D049BB133111EBUL);
        }
        else
        {
            for (int i = 0; i < len; i++)
            {
                hash = (hash ^ (ulong)(hexDigits[i] | 0x20)) * Prime;
            }
        }

        return (int)(hash ^ (hash >> 32));
    }

    /// <summary>Verifies that <paramref name="hexDigits"/> is valid ASCII hex decoding exactly to <paramref name="code"/>.</summary>
    internal static bool MatchesUtf8Hex(ReadOnlySpan<byte> hexDigits, ReadOnlySpan<byte> code)
    {
        if (hexDigits.Length != code.Length * 2) return false;

        ref byte hexRef = ref MemoryMarshal.GetReference(hexDigits);
        ref byte codeRef = ref MemoryMarshal.GetReference(code);
        int offset = 0;

        if (Avx2.IsSupported && code.Length >= Vector128<byte>.Count)
        {
            Vector256<byte> nibbleMask256 = Vector256.Create((byte)0x0F);
            Vector256<byte> lowerLut = Vector256.Create(
                (byte)'0', (byte)'1', (byte)'2', (byte)'3', (byte)'4', (byte)'5', (byte)'6', (byte)'7',
                (byte)'8', (byte)'9', (byte)'a', (byte)'b', (byte)'c', (byte)'d', (byte)'e', (byte)'f',
                (byte)'0', (byte)'1', (byte)'2', (byte)'3', (byte)'4', (byte)'5', (byte)'6', (byte)'7',
                (byte)'8', (byte)'9', (byte)'a', (byte)'b', (byte)'c', (byte)'d', (byte)'e', (byte)'f');
            Vector256<byte> caseLut = Vector256.Create(
                (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20);

            for (; offset <= code.Length - Vector256<byte>.Count; offset += Vector256<byte>.Count)
            {
                // Permute [Q0, Q1, Q2, Q3] -> [Q0, Q2, Q1, Q3] so lane-local unpack yields sequential nibbles 0..63.
                Vector256<byte> perm = Avx2.Permute4x64(Vector256.LoadUnsafe(ref codeRef, (nuint)offset).AsUInt64(), 0xD8).AsByte();
                Vector256<byte> hi = (perm.AsUInt16() >>> 4).AsByte() & nibbleMask256;
                Vector256<byte> lo = perm & nibbleMask256;
                Vector256<byte> nib0 = Avx2.UnpackLow(hi, lo);
                Vector256<byte> nib1 = Avx2.UnpackHigh(hi, lo);

                Vector256<byte> act0 = Vector256.LoadUnsafe(ref hexRef, (nuint)(offset * 2));
                Vector256<byte> act1 = Vector256.LoadUnsafe(ref hexRef, (nuint)(offset * 2 + Vector256<byte>.Count));
                Vector256<byte> diff = ((act0 | Avx2.Shuffle(caseLut, nib0)) ^ Avx2.Shuffle(lowerLut, nib0))
                    | ((act1 | Avx2.Shuffle(caseLut, nib1)) ^ Avx2.Shuffle(lowerLut, nib1));
                if (!Avx.TestZ(diff, diff)) return false;
            }

            if (offset <= code.Length - Vector128<byte>.Count)
            {
                Vector128<byte> raw = Vector128.LoadUnsafe(ref codeRef, (nuint)offset);
                Vector128<byte> hi = (raw.AsUInt16() >>> 4).AsByte() & nibbleMask256.GetLower();
                Vector128<byte> lo = raw & nibbleMask256.GetLower();
                Vector256<byte> nib = Vector256.Create(Sse2.UnpackLow(hi, lo), Sse2.UnpackHigh(hi, lo));
                Vector256<byte> act = Vector256.LoadUnsafe(ref hexRef, (nuint)(offset * 2));
                Vector256<byte> diff = (act | Avx2.Shuffle(caseLut, nib)) ^ Avx2.Shuffle(lowerLut, nib);
                if (!Avx.TestZ(diff, diff)) return false;
                offset += Vector128<byte>.Count;
            }
        }
        else if ((AdvSimd.Arm64.IsSupported || Ssse3.IsSupported) && code.Length >= Vector128<byte>.Count)
        {
            Vector128<byte> nibbleMask = Vector128.Create((byte)0x0F);
            Vector128<byte> lowerLut = Vector128.Create(
                (byte)'0', (byte)'1', (byte)'2', (byte)'3', (byte)'4', (byte)'5', (byte)'6', (byte)'7',
                (byte)'8', (byte)'9', (byte)'a', (byte)'b', (byte)'c', (byte)'d', (byte)'e', (byte)'f');
            Vector128<byte> caseLut = Vector128.Create(
                (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x20, 0x20, 0x20, 0x20, 0x20, 0x20);

            for (; offset <= code.Length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
            {
                Vector128<byte> raw = Vector128.LoadUnsafe(ref codeRef, (nuint)offset);
                Vector128<byte> hi = (raw.AsUInt16() >>> 4).AsByte() & nibbleMask;
                Vector128<byte> lo = raw & nibbleMask;
                Vector128<byte> nib0 = AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipLow(hi, lo) : Sse2.UnpackLow(hi, lo);
                Vector128<byte> nib1 = AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.ZipHigh(hi, lo) : Sse2.UnpackHigh(hi, lo);
                Vector128<byte> act0 = Vector128.LoadUnsafe(ref hexRef, (nuint)(offset * 2));
                Vector128<byte> act1 = Vector128.LoadUnsafe(ref hexRef, (nuint)(offset * 2 + Vector128<byte>.Count));
                Vector128<byte> exp0 = AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(lowerLut, nib0) : Ssse3.Shuffle(lowerLut, nib0);
                Vector128<byte> msk0 = AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(caseLut, nib0) : Ssse3.Shuffle(caseLut, nib0);
                Vector128<byte> exp1 = AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(lowerLut, nib1) : Ssse3.Shuffle(lowerLut, nib1);
                Vector128<byte> msk1 = AdvSimd.Arm64.IsSupported ? AdvSimd.Arm64.VectorTableLookup(caseLut, nib1) : Ssse3.Shuffle(caseLut, nib1);
                if ((((act0 | msk0) ^ exp0) | ((act1 | msk1) ^ exp1)) != Vector128<byte>.Zero)
                    return false;
            }
        }

        // Branchless 64-bit SWAR: verifies 4 code bytes (8 ASCII hex bytes) per iteration without SIMD or LUTs.
        for (; offset <= code.Length - sizeof(uint); offset += sizeof(uint))
        {
            uint raw4 = BinaryPrimitives.ReadUInt32LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref codeRef, code.Length).Slice(offset, sizeof(uint)));
            ulong spread = ((ulong)(raw4 & 0xFFFF0000u) << 16) | (raw4 & 0x0000FFFFu);
            spread = ((spread & 0x0000FF000000FF00UL) << 8) | (spread & 0x000000FF000000FFUL);
            ulong nibs = ((spread >> 4) & 0x000F000F000F000FUL) | ((spread & 0x000F000F000F000FUL) << 8);
            ulong ge10 = ((nibs + 0x0606060606060606UL) >> 4) & 0x0101010101010101UL;
            ulong caseMask = ge10 << 5;
            ulong expectedLower = nibs + 0x3030303030303030UL + ge10 * 39UL;
            ulong actual = BinaryPrimitives.ReadUInt64LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref hexRef, hexDigits.Length).Slice(offset * 2, sizeof(ulong)));
            if ((actual | caseMask) != expectedLower)
                return false;
        }

        for (; offset < code.Length; offset++)
        {
            uint b = code[offset];
            uint hi = b >> 4;
            uint lo = b & 0x0Fu;
            uint hiGe10 = (hi + 6u) >> 4;
            uint loGe10 = (lo + 6u) >> 4;
            if ((hexDigits[offset * 2] | (hiGe10 << 5)) != (hi + '0' + hiGe10 * 39u)
                || (hexDigits[offset * 2 + 1] | (loGe10 << 5)) != (lo + '0' + loGe10 * 39u))
            {
                return false;
            }
        }

        return true;
    }
}
