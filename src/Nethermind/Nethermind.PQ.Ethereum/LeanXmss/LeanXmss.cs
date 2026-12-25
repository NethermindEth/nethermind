// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;

namespace Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>leanXMSS over Keccak-256, with a height-32 Merkle tree and 80 WOTS+C chains per leaf.</summary>
public static class LeanXmss
{
    /// <summary>The size of a secret seed in bytes.</summary>
    public const int SeedSize = 32;

    /// <summary>The public parameter followed by the Merkle root.</summary>
    public const int PublicKeySize = 2 * LeanXmssCore.N;

    /// <summary>The message size in bytes.</summary>
    public const int MessageSize = 40;

    /// <summary>The big-endian leaf index followed by the randomizer, WOTS+C chain values and authentication path.</summary>
    public const int SignatureSize = LeanXmssCore.PathOffset + LeanXmssCore.Height * LeanXmssCore.N;

    /// <summary>Verifies a signature. Returns false for malformed inputs, including incorrect sizes.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        publicKey.Length == PublicKeySize && message.Length == MessageSize && signature.Length == SignatureSize &&
        LeanXmssCore.Verify(publicKey, message, signature);

    /// <summary>
    /// Verifies a batch, folding up to eight authentication paths in parallel.
    /// </summary>
    /// <param name="publicKeys">The public keys, 40 bytes each, one after another.</param>
    /// <param name="messages">The messages, 40 bytes each, one after another; or one 40-byte message that all signed.</param>
    /// <param name="signatures">The signatures, 2,264 bytes each, one after another.</param>
    /// <param name="results">One entry per signature: whether it is valid. Its length is the number of signatures.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">An input length is invalid or the result buffer overlaps an input.</exception>
    public static unsafe void VerifyBatch(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism = 1)
    {
        Span<byte> output = MemoryMarshal.AsBytes(results);
        if (publicKeys.Overlaps(output) || messages.Overlaps(output) || signatures.Overlaps(output))
            throw new ArgumentException("The result buffer must be separate from the inputs.", nameof(results));

        int count = results.Length;
        if (publicKeys.Length != (long)count * PublicKeySize) throw new ArgumentException("One 40-byte public key per signature.", nameof(publicKeys));
        if (signatures.Length != (long)count * SignatureSize) throw new ArgumentException("Signatures of 2,264 bytes, one per result.", nameof(signatures));
        bool shared = messages.Length == MessageSize && count != 1;
        if (!shared && messages.Length != (long)count * MessageSize) throw new ArgumentException("One 40-byte message per signature, or one for all.", nameof(messages));
        int stride = shared ? 0 : MessageSize, groups = (count + 7) / 8;
        int threads = maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
        if (threads == 1 || groups <= 1)
        {
            for (int group = 0; group < groups; group++)
            {
                int first = 8 * group, size = Math.Min(8, count - first);
                int valid = LeanXmssCore.VerifyX8(publicKeys[(PublicKeySize * first)..], messages[(stride * first)..], stride, signatures[(SignatureSize * first)..], size);
                for (int k = 0; k < size; k++) results[first + k] = (valid >> k & 1) != 0;
            }
            return;
        }
        // Parallel.For joins before the fixed scope ends. The validated sizes bound all per-group slices.
        fixed (byte* keys = publicKeys, texts = messages, all = signatures)
        fixed (bool* answers = results)
        {
            nint k0 = (nint)keys, t0 = (nint)texts, s0 = (nint)all, r0 = (nint)answers;
            int keyBytes = publicKeys.Length, textBytes = messages.Length, signatureBytes = signatures.Length;
            Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = threads }, group =>
            {
                int first = 8 * group, size = Math.Min(8, count - first);
                int valid = LeanXmssCore.VerifyX8(
                    new ReadOnlySpan<byte>((byte*)k0, keyBytes)[(PublicKeySize * first)..],
                    new ReadOnlySpan<byte>((byte*)t0, textBytes)[(stride * first)..], stride,
                    new ReadOnlySpan<byte>((byte*)s0, signatureBytes)[(SignatureSize * first)..], size);
                for (int k = 0; k < size; k++) ((bool*)r0)[first + k] = (valid >> k & 1) != 0;
            });
        }
    }
}
