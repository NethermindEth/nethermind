using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;

/// <summary>
/// The designs of the one-state Keccak-f[1600] of <see cref="KeccakF1600Single"/>, next to the scalar permutation of
/// <see cref="KeccakF1600"/>; then the two helpers against doing the same with <see cref="KeccakF1600Single.Permute"/>.
/// </summary>
internal static class KeccakSingleBenchmarks
{
    internal static void Run()
    {
        ulong[] state = new ulong[25], x8 = new ulong[200], lanes = new ulong[17 * 8];
        new Random(1).NextBytes(MemoryMarshal.AsBytes(state.AsSpan()));
        new Random(2).NextBytes(MemoryMarshal.AsBytes(lanes.AsSpan()));

        Bench.Header("Keccak-f[1600], one state: microseconds per call", "this", "plain code");
        Bench.Row("Permute", () => KeccakF1600Single.Permute(ref state[0]), () => KeccakF1600.PermutePlain(ref state[0]));
        Bench.Row("design: general registers, two-round loop", () => KeccakF1600Single.PermuteScalarTwoRound(ref state[0]), null);
        Bench.Row("design: general registers, lanes in memory", () => KeccakF1600Single.PermuteScalarMemory(ref state[0]), null);
        if (Avx512F.IsSupported)
        {
            Bench.Row("design: AVX-512 rows, theta in pi, late rho (Permute)", () => KeccakF1600Single.PermuteAvx512FusedLateRho(ref state[0]), null);
            Bench.Row("design: AVX-512 rows, theta in pi", () => KeccakF1600Single.PermuteAvx512Fused(ref state[0]), null);
            Bench.Row("design: AVX-512 rows, XKCP order", () => KeccakF1600Single.PermuteAvx512Planes(ref state[0]), null);
            if (Avx512F.VL.IsSupported)
                Bench.Row("design: one lane per 128-bit register", () => KeccakF1600Single.PermuteLanesTwoRound(ref state[0]), null);
        }
#if NET11_0_OR_GREATER
        if (System.Runtime.Intrinsics.Arm.Sha3.IsSupported)
            Bench.Row("design: one lane per 128-bit register with Arm64 SHA3", () => KeccakF1600Single.PermuteLanesSha3(ref state[0]), null);
#endif
        Bench.Row("eight states (KeccakF1600.PermuteX8), for scale", null, () => KeccakF1600.PermuteX8(ref x8[0]));

        Bench.Header("Keccak-f[1600] helpers, one state: microseconds per call", "this", "with Permute", "plain code");
        Bench.Row("lanes 0 to 3 only (PermuteFirst4)",
            () => KeccakF1600Single.PermuteFirst4(ref state[0]),
            () => KeccakF1600Single.Permute(ref state[0]),
            () => KeccakF1600.PermuteFirst4Plain(ref state[0]));
        Bench.Row("sponge, 8 blocks of 17 lanes (Absorb17)",
            () => KeccakF1600Single.Absorb17(ref state[0], ref lanes[0], 8),
            () => XorAndPermute(state, lanes, KeccakF1600Single.Permute),
            () => XorAndPermute(state, lanes, KeccakF1600.PermutePlain));
#if NET11_0_OR_GREATER
        if (System.Runtime.Intrinsics.Arm.Sha3.IsSupported)
        {
            Bench.Row("lanes 0 to 3 only (fallback)", () => KeccakF1600Single.PermuteFirst4Fallback(ref state[0]), null, null);
            Bench.Row("sponge of 8 blocks of 17 lanes (fallback)", () => KeccakF1600Single.Absorb17Fallback(ref state[0], ref lanes[0], 8), null, null);
        }
#endif
    }

    private delegate void Permutation(ref ulong state);

    private static void XorAndPermute(ulong[] state, ulong[] lanes, Permutation permute)
    {
        for (int block = 0; block < lanes.Length / 17; block++)
        {
            for (int i = 0; i < 17; i++) state[i] ^= lanes[17 * block + i];
            permute(ref state[0]);
        }
    }
}
