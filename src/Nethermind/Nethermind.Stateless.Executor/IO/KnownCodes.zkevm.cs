// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#pragma warning disable IDE0005 // The generator's test project, which links this file, imports it implicitly.
using System;
#pragma warning restore IDE0005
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
        ReadOnlySpan<byte> codes = KnownCodeTable.Codes;

        // The table is in order of length, then of bytes. Clones of one contract share their length, over a hundred of
        // them for the most cloned, so the search goes on by bytes among the codes as long as this one.
        int lo = 0, hi = offsets.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            int length = offsets[mid + 1] - offsets[mid];
            int order = length != code.Length ? length - code.Length : Compare(codes.Slice(offsets[mid], length), code);
            if (order == 0)
            {
                hash = new ValueHash256(KnownCodeTable.Hashes.Slice(ValueHash256.MemorySize * mid, ValueHash256.MemorySize));
                return true;
            }

            if (order < 0) lo = mid + 1; else hi = mid;
        }

        hash = default;
        return false;
    }

    /// <remarks>ZisK's <c>memcmp</c> compares by DMA; elsewhere a span comparison does.</remarks>
    private static int Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        ZiskFlag.IsActive ? DmaCompare(left, right) : left.SequenceCompareTo(right);

    /// <remarks>Kept out of line: the host resolves an inlined import on entry to its caller, and has no <c>memcmp</c>
    /// under <c>__Internal</c>.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int DmaCompare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        memcmp((byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(left)), (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(right)), (nuint)left.Length);

    [LibraryImport("__Internal")]
    [SuppressGCTransition]
    private static partial int memcmp(byte* left, byte* right, nuint length);
}
