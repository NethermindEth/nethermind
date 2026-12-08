// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT
// Vendored from NethermindEth/nethermind-pq; see PQ/README.md.

using System;
using System.Threading.Tasks;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// leanSPHINCS: the stateless hash-based signature proposed for Ethereum (leanVM, doc/lean_sphincs/main.tex at
/// commit 3af32c7). It has the structure of SLH-DSA (FIPS 205: FORS under a hypertree of XMSS trees) on
/// Keccak-256, with WOTS+C one-time keys (a target-sum encoding found by searching a counter), n = 16, three layers
/// of heights 8, 8 and 10 and FORS with k = 24 trees of height 10. Signing is deterministic, on 32-byte messages.
/// </summary>
/// <remarks>
/// Create a key with <see cref="LeanSphincsPrivateKey.Generate"/> or <see cref="LeanSphincsPrivateKey.FromSeed"/>,
/// sign with <see cref="LeanSphincsPrivateKey.Sign"/> and verify with <see cref="Verify"/>. A key may sign at most
/// 2^30 messages.
/// </remarks>
internal static class LeanSphincs
{
    /// <summary>The size of the secret seed SK.seed, which is the whole secret key, in bytes.</summary>
    public const int SeedSize = 32;

    /// <summary>The size of a public key (PK.seed then PK.root) in bytes.</summary>
    public const int PublicKeySize = 2 * N;

    /// <summary>The size of a message in bytes.</summary>
    public const int MessageSize = 32;

    /// <summary>The size of a signature in bytes: 7,740.</summary>
    public const int SignatureSize = N + K * (1 + A) * N + D * (4 + V * N) + H * N;

    /// <summary>
    /// Verifies a signature. Returns false for a wrong signature and for inputs of the wrong length.
    /// </summary>
    /// <param name="publicKey">The 32-byte public key.</param>
    /// <param name="message">The 32-byte message.</param>
    /// <param name="signature">The 7,740-byte signature.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        LeanSphincsEngine<DefaultPermuter>.Verify(publicKey, message, signature);

    /// <summary>
    /// Verifies many signatures, eight at a time on the eight Keccak states. <c>results[i]</c> is what
    /// <see cref="Verify"/> returns for public key i, message i and signature i; an invalid signature changes only
    /// its own result.
    /// </summary>
    /// <param name="publicKeys">One 32-byte public key per signature, one after another.</param>
    /// <param name="messages">One 32-byte message per signature, one after another, or a single message that all signed.</param>
    /// <param name="signatures">The 7,740-byte signatures, one after another.</param>
    /// <param name="results">One result per signature; its length is the number of signatures.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads among which the groups of eight are divided; one by
    /// default, zero or less for all processors. The results do not depend on it.</param>
    /// <exception cref="ArgumentException">The lengths of the spans do not fit the number of results.</exception>
    public static void VerifyBatch(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism = 1) =>
        VerifyBatch<DefaultPermuter>(publicKeys, messages, signatures, results, maxDegreeOfParallelism);

    internal static unsafe void VerifyBatch<TP>(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism)
        where TP : struct, ILeanSphincsPermuter
    {
        int count = results.Length;
        if (publicKeys.Length != (long)count * PublicKeySize) throw new ArgumentException("One 32-byte public key per signature.", nameof(publicKeys));
        if (signatures.Length != (long)count * SignatureSize) throw new ArgumentException("Signatures of 7,740 bytes, one per result.", nameof(signatures));
        bool shared = messages.Length == MessageSize && count != 1;
        if (!shared && messages.Length != (long)count * MessageSize) throw new ArgumentException("One 32-byte message per signature, or one for all.", nameof(messages));
        int stride = shared ? 0 : MessageSize, groups = (count + 7) / 8;
        int threads = maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
        if (threads == 1 || groups <= 1)
        {
            for (int group = 0; group < groups; group++)
            {
                int first = 8 * group, size = Math.Min(8, count - first);
                int valid = LeanSphincsEngine<TP>.VerifyX8(publicKeys[(PublicKeySize * first)..], messages[(stride * first)..], stride, signatures[(SignatureSize * first)..], size);
                for (int k = 0; k < size; k++) results[first + k] = (valid >> k & 1) != 0;
            }
            return;
        }
        fixed (byte* keys = publicKeys, texts = messages, all = signatures)
        fixed (bool* answers = results)
        {
            nint k0 = (nint)keys, t0 = (nint)texts, s0 = (nint)all, r0 = (nint)answers;
            int keyBytes = publicKeys.Length, textBytes = messages.Length, signatureBytes = signatures.Length;
            Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = threads }, group =>
            {
                int first = 8 * group, size = Math.Min(8, count - first);
                int valid = LeanSphincsEngine<TP>.VerifyX8(
                    new ReadOnlySpan<byte>((byte*)k0, keyBytes)[(PublicKeySize * first)..],
                    new ReadOnlySpan<byte>((byte*)t0, textBytes)[(stride * first)..], stride,
                    new ReadOnlySpan<byte>((byte*)s0, signatureBytes)[(SignatureSize * first)..], size);
                for (int k = 0; k < size; k++) ((bool*)r0)[first + k] = (valid >> k & 1) != 0;
            });
        }
    }

    // The parameters of Section 2 of the specification.
    internal const int N = 16;            // bytes of a hash value
    internal const int V = 64;            // chains of a one-time key
    internal const int ChainEnd = 3;      // the last position of a chain, 2^w - 1
    internal const int Target = 128;      // sum of the signed chain positions
    internal const int D = 3;             // layers
    internal const int H = 26;            // total height
    internal const int K = 24;            // FORS trees
    internal const int A = 10;            // FORS tree height
    internal const int M = 34;            // bytes of the digest
    internal const ulong CounterLimit = 1UL << 32;
    internal const int H0 = 8, H1 = 8, H2 = 10;

    internal static int Height(int layer) => layer == 2 ? H2 : H0;

    /// <summary>The bytes of a FORS opening: k trees of a secret and a path of a values.</summary>
    internal const int ForsBytes = K * (1 + A) * N;

    /// <summary>The offset of layer l's part of a signature.</summary>
    internal static int LayerOffset(int layer) => layer switch
    {
        0 => N + ForsBytes,
        1 => N + ForsBytes + 4 + V * N + H0 * N,
        _ => N + ForsBytes + 2 * (4 + V * N) + (H0 + H1) * N,
    };
}
