// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;

namespace Nethermind.Zkvm.Abstractions;

public static partial class Accelerators
{
    /// <summary>
    /// Computes <c>x = (x * y) mod m</c> for 256-bit integers in place, with <c>m</c> the 256-bit integer that
    /// follows <paramref name="y"/>.
    /// </summary>
    /// <param name="x">The multiplicand, overwritten with the result.</param>
    /// <param name="y">The multiplier, immediately followed by the modulus. A zero modulus means 2^256.</param>
    /// <remarks>
    /// Calls SP1's <c>uint256_mulmod</c> precompile. Every integer is stored as four 64-bit limbs, least
    /// significant first, 8-byte aligned. Unchecked for hot paths: the caller guarantees 32 bytes at
    /// <paramref name="x"/> and 64 at <paramref name="y"/>, not overlapping.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256MulMod(ulong* x, ulong* y) => zkvm_uint256_mulmod(x, y);
}
