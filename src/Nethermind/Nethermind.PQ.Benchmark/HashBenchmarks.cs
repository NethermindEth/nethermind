using System.Security.Cryptography;
using Nethermind.PQ.Hashing;
using Org.BouncyCastle.Crypto.Digests;

/// <summary>The hash engines against the hash functions that other libraries would use for the same work.</summary>
internal static class HashBenchmarks
{
    internal static void Run()
    {
        byte[] input = new byte[8 * 64], output = new byte[8 * 32];
        new Random(1).NextBytes(input);
        ulong[] state = new ulong[200];
        KeccakDigest bouncy = new(256);
        // The system library has SHA3-256 and not Keccak-256; the two differ in one padding byte and cost the same.
        OpenSslDigest? openSsl = OpenSslDigest.TryOpen("KECCAK-256") ?? OpenSslDigest.TryOpen("SHA3-256");

        Bench.Header("Keccak: microseconds per call", "this", "BouncyCastle", ".NET (system library)", "OpenSSL");
        Bench.Row("Keccak-f[1600], one state", () => KeccakF1600.Permute(ref state[0]), null, null, null);
        Bench.Row("Keccak-f[1600], eight states", () => KeccakF1600.PermuteX8(ref state[0]), null, null, null);
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
            Bench.Row("Keccak-f[1600], eight states, AVX2 only", () => KeccakF1600.PermuteX8Avx2(ref state[0]), null, null, null);
        Bench.Row("Keccak-f[1600], eight states, no vectors", () => KeccakF1600.PermuteX8Scalar(ref state[0]), null, null, null);
        Bench.Row("Keccak-256 of 64 bytes",
            () => Keccak.Keccak256(input.AsSpan(0, 64), output),
            () => { bouncy.BlockUpdate(input, 0, 64); bouncy.DoFinal(output, 0); },
            SHA3_256.IsSupported ? () => SHA3_256.HashData(input.AsSpan(0, 64), output) : null,
            openSsl is null ? null : () => openSsl.Hash(input.AsSpan(0, 64), output.AsSpan(0, 32)));
        Bench.Row("Keccak-256 of 64 bytes, eight messages",
            () => Keccak.Keccak256X8(input, 64, output),
            () => { for (int k = 0; k < 8; k++) { bouncy.BlockUpdate(input, 64 * k, 64); bouncy.DoFinal(output, 32 * k); } },
            SHA3_256.IsSupported ? () => { for (int k = 0; k < 8; k++) SHA3_256.HashData(input.AsSpan(64 * k, 64), output.AsSpan(32 * k)); } : null,
            openSsl is null ? null : () => { for (int k = 0; k < 8; k++) openSsl.Hash(input.AsSpan(64 * k, 64), output.AsSpan(32 * k, 32)); });
    }
}
