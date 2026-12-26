// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Stateless.Execution.IO;

/// <summary>The codes of the build's guest profile, whose hashes the guest takes from <see cref="KnownCodeTable"/>
/// instead of hashing them.</summary>
/// <remarks>Hashing a code costs a Keccak permutation per 136 bytes, while comparing it with the bytes the profile
/// holds costs a few DMA operations. A code matches only byte for byte, so the hash is the hash of its bytes.</remarks>
internal static unsafe partial class KnownCodes
{
    /// <summary>Gets the hash of <paramref name="code"/> when the profile holds the same bytes.</summary>
    internal static bool TryGetHash(ReadOnlySpan<byte> code, out ValueHash256 hash)
    {
        ReadOnlySpan<int> offsets = KnownCodeTable.Offsets;
        int count = offsets.Length - 1;

        // By ascending length: the first code as long as this one.
        int lo = 0, hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (offsets[mid + 1] - offsets[mid] < code.Length) lo = mid + 1; else hi = mid;
        }

        ReadOnlySpan<byte> codes = KnownCodeTable.Codes;
        for (int i = lo; i < count && offsets[i + 1] - offsets[i] == code.Length; i++)
        {
            if (Equal(codes.Slice(offsets[i], code.Length), code))
            {
                hash = new ValueHash256(KnownCodeTable.Hashes.Slice(ValueHash256.MemorySize * i, ValueHash256.MemorySize));
                return true;
            }
        }

        hash = default;
        return false;
    }

    /// <remarks>ZisK's <c>memcmp</c> compares by DMA; elsewhere a span comparison does.</remarks>
    private static bool Equal(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        ZiskFlag.IsActive ? DmaEqual(left, right) : left.SequenceEqual(right);

    /// <remarks>Kept out of line: the host resolves an inlined import on entry to its caller, and has no <c>memcmp</c>
    /// under <c>__Internal</c>.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DmaEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        memcmp((byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(left)), (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(right)), (nuint)left.Length) == 0;

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static partial int memcmp(byte* left, byte* right, nuint length);
}
