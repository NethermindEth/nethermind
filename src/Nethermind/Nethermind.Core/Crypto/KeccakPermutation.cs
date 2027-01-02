// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;

namespace Nethermind.Core.Crypto;

/// <summary>The raw Keccak-f[1600] permutation of FIPS 202, for callers that run their own sponge.</summary>
/// <remarks>A state is 25 lanes of 64 bits; lane <c>x + 5y</c> holds column x and row y, least significant bit first.</remarks>
public static class KeccakPermutation
{
    /// <summary>The number of 64-bit lanes in one state.</summary>
    public const int StateLanes = 25;

    /// <summary>The number of states <see cref="PermuteInterleaved"/> keeps side by side.</summary>
    public const int InterleavedStates = KeccakHash.InterleavedStates;

    /// <summary>Permutes one state of <see cref="StateLanes"/> consecutive lanes in place.</summary>
    /// <param name="state">The state, exactly <see cref="StateLanes"/> lanes.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="state"/> is not <see cref="StateLanes"/> lanes long.</exception>
    public static void Permute(Span<ulong> state)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(state.Length, StateLanes, nameof(state));
        KeccakHash.KeccakF(state);
    }

    /// <summary>Permutes the first <paramref name="count"/> of <see cref="InterleavedStates"/> states stored lane by lane, in place.</summary>
    /// <param name="states">At least <c>StateLanes * InterleavedStates</c> elements: element <c>8 * lane + k</c> is lane <c>lane</c> of state <c>k</c>.</param>
    /// <param name="count">The states to permute, 1 to <see cref="InterleavedStates"/>; the others are left unchanged.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="states"/> is too short or <paramref name="count"/> is out of range.</exception>
    /// <remarks>AVX-512F permutes all eight states at once, AVX2 four and ARM SHA3 two at a time; elsewhere each state is permuted on its own.</remarks>
    public static void PermuteInterleaved(Span<ulong> states, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(states.Length, StateLanes * InterleavedStates, nameof(states));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, InterleavedStates);
        KeccakHash.PermuteInterleaved(ref MemoryMarshal.GetReference(states), count);
    }
}
