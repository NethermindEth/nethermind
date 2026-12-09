// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT
// Vendored from NethermindEth/nethermind-pq; see PQ/README.md.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The Keccak-f[1600], on eight states or on one, that the leanSPHINCS code calls. The code is generic over a struct that implements
/// this interface, so the choice costs nothing at run time: the public API uses <see cref="DefaultPermuter"/>, the
/// tests pick one engine path or count the permutations.
/// </summary>
internal interface ILeanSphincsPermuter
{
    /// <summary>Permutes eight states kept lane by lane; <paramref name="used"/> of them hold real work.</summary>
    static abstract void Permute(ref ulong state, int used);

    /// <summary>
    /// Permutes one state of 25 consecutive lanes: a link of a chain of dependent hashes (the sponges of T_k and T_v,
    /// Tree.fold), which has nothing to share the eight states with.
    /// </summary>
    static abstract void PermuteOne(ref ulong state);

    /// <summary>Counts permutations done outside <see cref="Permute"/>'s own count (the counter search).</summary>
    static abstract void CountUseful(long permutations);
}

/// <summary>The engine's own choice of instructions; counts nothing.</summary>
internal readonly struct DefaultPermuter : ILeanSphincsPermuter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8(ref state);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PermuteOne(ref ulong state) => KeccakF1600.Permute(ref state);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CountUseful(long permutations) { }
}

/// <summary>
/// One state of 25 consecutive lanes put in state 0 of eight and permuted by an eight-state path, so that a forced
/// path covers the one-state calls too (tests only).
/// </summary>
internal static class OnStateZero
{
    internal delegate void EightStates(ref ulong state);

    internal static void Permute(ref ulong state, EightStates permute)
    {
        Span<ulong> eight = stackalloc ulong[KeccakF1600.Lanes * KeccakF1600.Width];
        eight.Clear();
        for (int i = 0; i < KeccakF1600.Lanes; i++) eight[KeccakF1600.Width * i] = Unsafe.Add(ref state, i);
        permute(ref MemoryMarshal.GetReference(eight));
        for (int i = 0; i < KeccakF1600.Lanes; i++) Unsafe.Add(ref state, i) = eight[KeccakF1600.Width * i];
    }
}

/// <summary>The engine's path without vector instructions (tests only).</summary>
internal readonly struct ScalarPermuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Scalar(ref state);
    public static void PermuteOne(ref ulong state) => OnStateZero.Permute(ref state, KeccakF1600.PermuteX8Scalar);
    public static void CountUseful(long permutations) { }
}

/// <summary>The engine's AVX2 path (tests only; needs AVX2).</summary>
internal readonly struct Avx2Permuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Avx2(ref state);
    public static void PermuteOne(ref ulong state) => OnStateZero.Permute(ref state, KeccakF1600.PermuteX8Avx2);
    public static void CountUseful(long permutations) { }
    internal static bool IsSupported => Avx2.IsSupported;
}

/// <summary>The engine's Arm64 Neon path (tests only; needs Arm64).</summary>
internal readonly struct NeonPermuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Neon(ref state);
    public static void PermuteOne(ref ulong state) => OnStateZero.Permute(ref state, KeccakF1600.PermuteX8Neon);
    public static void CountUseful(long permutations) { }
    internal static bool IsSupported => AdvSimd.Arm64.IsSupported;
}

/// <summary>The engine's AVX-512 path (tests only; needs AVX-512F).</summary>
internal readonly struct Avx512Permuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Avx512(ref state);
    public static void PermuteOne(ref ulong state) => OnStateZero.Permute(ref state, KeccakF1600.PermuteX8Avx512);
    public static void CountUseful(long permutations) { }
    internal static bool IsSupported => Avx512F.IsSupported;
}

/// <summary>The default engine with counters (tests and benchmarks only).</summary>
internal readonly struct CountingPermuter : ILeanSphincsPermuter
{
    /// <summary>Permutations in the sense of the specification: one per state that holds real work.</summary>
    internal static long Permutations;

    /// <summary>Calls of the eight-state permutation.</summary>
    internal static long Calls;

    /// <summary>Calls of the one-state permutation.</summary>
    internal static long OneStateCalls;

    internal static void Reset()
    {
        Permutations = 0;
        Calls = 0;
        OneStateCalls = 0;
    }

    public static void Permute(ref ulong state, int used)
    {
        Interlocked.Add(ref Permutations, used);
        Interlocked.Increment(ref Calls);
        KeccakF1600.PermuteX8(ref state);
    }

    public static void PermuteOne(ref ulong state)
    {
        Interlocked.Increment(ref Permutations);
        Interlocked.Increment(ref OneStateCalls);
        DefaultPermuter.PermuteOne(ref state);
    }

    public static void CountUseful(long permutations) => Interlocked.Add(ref Permutations, permutations);
}
