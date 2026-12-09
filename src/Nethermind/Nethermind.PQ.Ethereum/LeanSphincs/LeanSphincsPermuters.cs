using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The eight-state Keccak-f[1600] that the leanSPHINCS code calls. The code is generic over a struct that implements
/// this interface, so the choice costs nothing at run time: the public API uses <see cref="DefaultPermuter"/>, the
/// tests pick one engine path or count the permutations.
/// </summary>
internal interface ILeanSphincsPermuter
{
    /// <summary>Permutes eight states kept lane by lane; <paramref name="used"/> of them hold real work.</summary>
    static abstract void Permute(ref ulong state, int used);

    /// <summary>Permutes state 0 of eight kept lane by lane, the only one that holds work; the other seven may be left as they are.</summary>
    static abstract void PermuteFirst(ref ulong state);

    /// <summary>Counts permutations done outside <see cref="Permute"/>'s own count (the counter search).</summary>
    static abstract void CountUseful(long permutations);
}

/// <summary>The engine's own choice of instructions; counts nothing.</summary>
internal readonly struct DefaultPermuter : ILeanSphincsPermuter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8(ref state);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PermuteFirst(ref ulong state)
    {
        if (Avx512F.IsSupported) KeccakF1600.PermuteX8(ref state);
        else OneState.Permute(ref state);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void CountUseful(long permutations) { }
}

/// <summary>State 0 of eight kept lane by lane, permuted on its own with the one-state Keccak-f[1600].</summary>
/// <remarks>
/// A chain of dependent hashes (the sponges of T_k and T_v, Tree.fold) has nothing to put in the other seven states.
/// The one-state permutation costs a fraction of the eight-state one wherever the latter is not a single AVX-512
/// pass; with AVX-512 the two cost about the same, so <see cref="DefaultPermuter"/> keeps the eight-state call there.
/// </remarks>
internal static class OneState
{
    [SkipLocalsInit]
    internal static void Permute(ref ulong state)
    {
        Span<ulong> one = stackalloc ulong[KeccakF1600.Lanes];
        for (int i = 0; i < KeccakF1600.Lanes; i++) one[i] = Unsafe.Add(ref state, KeccakF1600.Width * i);
        KeccakF1600.Permute(ref MemoryMarshal.GetReference(one));
        for (int i = 0; i < KeccakF1600.Lanes; i++) Unsafe.Add(ref state, KeccakF1600.Width * i) = one[i];
    }
}

/// <summary>The engine's path without vector instructions (tests only).</summary>
internal readonly struct ScalarPermuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Scalar(ref state);
    public static void PermuteFirst(ref ulong state) => KeccakF1600.PermuteX8Scalar(ref state);
    public static void CountUseful(long permutations) { }
}

/// <summary>The engine's AVX2 path (tests only; needs AVX2).</summary>
internal readonly struct Avx2Permuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Avx2(ref state);
    public static void PermuteFirst(ref ulong state) => KeccakF1600.PermuteX8Avx2(ref state);
    public static void CountUseful(long permutations) { }
    internal static bool IsSupported => Avx2.IsSupported;
}

/// <summary>The engine's Arm64 Neon path (tests only; needs Arm64).</summary>
internal readonly struct NeonPermuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Neon(ref state);
    public static void PermuteFirst(ref ulong state) => KeccakF1600.PermuteX8Neon(ref state);
    public static void CountUseful(long permutations) { }
    internal static bool IsSupported => AdvSimd.Arm64.IsSupported;
}

/// <summary>The engine's AVX-512 path (tests only; needs AVX-512F).</summary>
internal readonly struct Avx512Permuter : ILeanSphincsPermuter
{
    public static void Permute(ref ulong state, int used) => KeccakF1600.PermuteX8Avx512(ref state);
    public static void PermuteFirst(ref ulong state) => KeccakF1600.PermuteX8Avx512(ref state);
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
    internal static long FirstCalls;

    internal static void Reset()
    {
        Permutations = 0;
        Calls = 0;
        FirstCalls = 0;
    }

    public static void Permute(ref ulong state, int used)
    {
        Interlocked.Add(ref Permutations, used);
        Interlocked.Increment(ref Calls);
        KeccakF1600.PermuteX8(ref state);
    }

    public static void PermuteFirst(ref ulong state)
    {
        Interlocked.Increment(ref Permutations);
        Interlocked.Increment(ref FirstCalls);
        OneState.Permute(ref state);
    }

    public static void CountUseful(long permutations) => Interlocked.Add(ref Permutations, permutations);
}
