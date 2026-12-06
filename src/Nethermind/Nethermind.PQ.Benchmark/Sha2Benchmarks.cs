using System.Runtime.Intrinsics.X86;
using Nethermind.PQ.Hashing;
using Org.BouncyCastle.Crypto.Digests;

/// <summary>The SHA-2 engine on each instruction set, against BouncyCastle and the system library.</summary>
internal static class Sha2Benchmarks
{
    internal static void Run()
    {
        byte[] data = new byte[16 * 256], output = new byte[16 * 64];
        new Random(1).NextBytes(data);
        uint[] state256 = new uint[16 * 8], words256 = new uint[16 * 16];
        ulong[] state512 = new ulong[8 * 8], words512 = new ulong[8 * 16];
        for (int i = 0; i < words256.Length; i++) words256[i] = (uint)(i * 0x9E3779B9U);
        for (int i = 0; i < words512.Length; i++) words512[i] = (ulong)i * 0x9E3779B97F4A7C15UL;
        Sha256Digest bouncy256 = new();
        Sha512Digest bouncy512 = new();
        OpenSslDigest? openSsl256 = OpenSslDigest.TryOpen("SHA2-256"), openSsl512 = OpenSslDigest.TryOpen("SHA2-512");

        // A seeded state, as SLH-DSA keeps it: the public seed padded to one block, already compressed.
        uint[] seeded256 = Sha256.InitialState.ToArray();
        Sha256.Compress(ref seeded256[0], ref data[0], 1);
        ulong[] seeded512 = Sha512.InitialState.ToArray();
        Sha512.Compress(ref seeded512[0], ref data[0], 1);

        Bench.Header($"SHA-256: microseconds per call (states per instruction: {Sha256.VectorWidth})", "this", "BouncyCastle", ".NET (system library)", "OpenSSL");
        Bench.Row("SHA-256 compression, one state", () => Sha256.Compress(ref state256[0], ref data[0], 1), null, null, null);
        Bench.Row("SHA-256 compression, sixteen states", () => Sha256.CompressX16(ref state256[0], ref data[0], 64), null, null, null);
        Bench.Row("SHA-256 compression, sixteen states, words given", () => Sha256.CompressX16(ref state256[0], ref words256[0]), null, null, null);
        if (Sha256.UseAvx512)
        {
            Bench.Row("SHA-256 compression, sixteen states, AVX-512", () => Sha256.CompressX16Avx512(ref state256[0], ref data[0], 64), null, null, null);
            Bench.Row("SHA-256 compression, sixteen states, AVX-512, words given", () => Sha256.CompressX16Avx512(ref state256[0], ref words256[0]), null, null, null);
        }
        if (Avx2.IsSupported)
        {
            Bench.Row("SHA-256 compression, sixteen states, AVX2", () => Sha256.CompressX16Avx2(ref state256[0], ref data[0], 64), null, null, null);
            Bench.Row("SHA-256 compression, sixteen states, AVX2, words given", () => Sha256.CompressX16Avx2(ref state256[0], ref words256[0]), null, null, null);
        }
        Bench.Row("SHA-256 compression, sixteen states, no vectors", () => Sha256.CompressX16Scalar(ref state256[0], ref data[0], 64), null, null, null);
        Bench.Row("SHA-256 of 55 bytes",
            () => Sha256.Hash(data.AsSpan(0, 55), output),
            () => { bouncy256.BlockUpdate(data, 0, 55); bouncy256.DoFinal(output, 0); },
            () => System.Security.Cryptography.SHA256.HashData(data.AsSpan(0, 55), output),
            openSsl256 is null ? null : () => openSsl256.Hash(data.AsSpan(0, 55), output.AsSpan(0, 32)));
        Bench.Row("SHA-256 of 55 bytes, sixteen messages",
            () => Sha256.HashX16(Sha256.InitialState, 0, data, 55, output, 32),
            () => { for (int k = 0; k < 16; k++) { bouncy256.BlockUpdate(data, 55 * k, 55); bouncy256.DoFinal(output, 32 * k); } },
            () => { for (int k = 0; k < 16; k++) System.Security.Cryptography.SHA256.HashData(data.AsSpan(55 * k, 55), output.AsSpan(32 * k)); },
            openSsl256 is null ? null : () => { for (int k = 0; k < 16; k++) openSsl256.Hash(data.AsSpan(55 * k, 55), output.AsSpan(32 * k, 32)); });
        Bench.Row("SHA-256 from a seeded state, 38 bytes to 16, one message",
            () => Sha256.HashFrom(seeded256, 64, data.AsSpan(0, 38), output.AsSpan(0, 16)), null, null, null);
        Bench.Row("SHA-256 from a seeded state, 38 bytes to 16, sixteen messages",
            () => Sha256.HashX16(seeded256, 64, data, 38, output, 16), null, null, null);
        Bench.Row("SHA-256 of 200 bytes, sixteen messages",
            () => Sha256.HashX16(Sha256.InitialState, 0, data, 200, output, 32),
            () => { for (int k = 0; k < 16; k++) { bouncy256.BlockUpdate(data, 200 * k, 200); bouncy256.DoFinal(output, 32 * k); } },
            () => { for (int k = 0; k < 16; k++) System.Security.Cryptography.SHA256.HashData(data.AsSpan(200 * k, 200), output.AsSpan(32 * k)); },
            openSsl256 is null ? null : () => { for (int k = 0; k < 16; k++) openSsl256.Hash(data.AsSpan(200 * k, 200), output.AsSpan(32 * k, 32)); });

        Bench.Header($"SHA-512: microseconds per call (states per instruction: {Sha512.VectorWidth})", "this", "BouncyCastle", ".NET (system library)", "OpenSSL");
        Bench.Row("SHA-512 compression, one state", () => Sha512.Compress(ref state512[0], ref data[0], 1), null, null, null);
        Bench.Row("SHA-512 compression, eight states", () => Sha512.CompressX8(ref state512[0], ref data[0], 128), null, null, null);
        Bench.Row("SHA-512 compression, eight states, words given", () => Sha512.CompressX8(ref state512[0], ref words512[0]), null, null, null);
        if (Sha512.UseAvx512)
        {
            Bench.Row("SHA-512 compression, eight states, AVX-512", () => Sha512.CompressX8Avx512(ref state512[0], ref data[0], 128), null, null, null);
            Bench.Row("SHA-512 compression, eight states, AVX-512, words given", () => Sha512.CompressX8Avx512(ref state512[0], ref words512[0]), null, null, null);
        }
        if (Avx2.IsSupported)
        {
            Bench.Row("SHA-512 compression, eight states, AVX2", () => Sha512.CompressX8Avx2(ref state512[0], ref data[0], 128), null, null, null);
            Bench.Row("SHA-512 compression, eight states, AVX2, words given", () => Sha512.CompressX8Avx2(ref state512[0], ref words512[0]), null, null, null);
        }
        Bench.Row("SHA-512 compression, eight states, no vectors", () => Sha512.CompressX8Scalar(ref state512[0], ref data[0], 128), null, null, null);
        Bench.Row("SHA-512 of 111 bytes",
            () => Sha512.Hash(data.AsSpan(0, 111), output),
            () => { bouncy512.BlockUpdate(data, 0, 111); bouncy512.DoFinal(output, 0); },
            () => System.Security.Cryptography.SHA512.HashData(data.AsSpan(0, 111), output),
            openSsl512 is null ? null : () => openSsl512.Hash(data.AsSpan(0, 111), output.AsSpan(0, 64)));
        Bench.Row("SHA-512 of 111 bytes, eight messages",
            () => Sha512.HashX8(Sha512.InitialState, 0, data, 111, output, 64),
            () => { for (int k = 0; k < 8; k++) { bouncy512.BlockUpdate(data, 111 * k, 111); bouncy512.DoFinal(output, 64 * k); } },
            () => { for (int k = 0; k < 8; k++) System.Security.Cryptography.SHA512.HashData(data.AsSpan(111 * k, 111), output.AsSpan(64 * k)); },
            openSsl512 is null ? null : () => { for (int k = 0; k < 8; k++) openSsl512.Hash(data.AsSpan(111 * k, 111), output.AsSpan(64 * k, 64)); });
        Bench.Row("SHA-512 from a seeded state, 54 bytes to 32, eight messages",
            () => Sha512.HashX8(seeded512, 128, data, 54, output, 32), null, null, null);
    }
}
