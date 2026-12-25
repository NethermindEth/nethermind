// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// leanSig: the generalised XMSS signature of Ethereum's lean consensus (GeneralizedXmssScheme of the lean
/// specification): target-sum Winternitz chains under a Merkle tree split into a top tree and bottom trees, with
/// Poseidon1 over KoalaBear as the tweakable hash and SHAKE128 as the PRF. Keys and signatures use the SSZ
/// encodings of the specification.
/// </summary>
/// <remarks>
/// A secret key must never sign two different messages for the same epoch. Signing needs the epoch inside the
/// prepared interval of the key; call <see cref="LeanSigSecretKey.AdvancePreparation"/> to move it forward.
/// Key generation, the tree hashes and the chain walks are timing-independent of secret data; the number of
/// signing attempts and the chain lengths depend on the codeword, which the signature reveals anyway.
/// </remarks>
public static class LeanSig
{
    /// <summary>
    /// Generates a key pair for an activation interval, snapped outward to whole bottom trees (at least two)
    /// as the specification does. Randomness comes from <see cref="RandomNumberGenerator"/>.
    /// </summary>
    /// <param name="parameters">The configuration.</param>
    /// <param name="activationEpoch">The first epoch the caller wants to sign.</param>
    /// <param name="activeEpochs">The number of epochs the caller wants to sign.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors. The keys do not depend on it.</param>
    public static (LeanSigPublicKey PublicKey, LeanSigSecretKey SecretKey) GenerateKey(LeanSigParameters parameters, ulong activationEpoch,
        ulong activeEpochs, int maxDegreeOfParallelism = 1) =>
        GenerateKey(parameters, activationEpoch, activeEpochs, RandomNumberGenerator.Fill, maxDegreeOfParallelism);

    /// <summary>
    /// Generates a key pair drawing randomness from <paramref name="randomBytes"/>, in the order of the
    /// specification: the parameter (5 field elements), the PRF key (32 bytes), then one padding node (8 field
    /// elements) per bottom tree and the padding nodes of the top tree, layer by layer, front before back. A field
    /// element is four bytes little-endian with the top bit cleared, drawn again while not below p.
    /// </summary>
    /// <param name="parameters">The configuration.</param>
    /// <param name="activationEpoch">The first epoch the caller wants to sign.</param>
    /// <param name="activeEpochs">The number of epochs the caller wants to sign.</param>
    /// <param name="randomBytes">Fills a span with random bytes.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors. The keys do not depend on it.</param>
    public static (LeanSigPublicKey PublicKey, LeanSigSecretKey SecretKey) GenerateKey(LeanSigParameters parameters, ulong activationEpoch,
        ulong activeEpochs, Action<Span<byte>> randomBytes, int maxDegreeOfParallelism = 1)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(randomBytes);
        return LeanSigScheme.GenerateKey(parameters, activationEpoch, activeEpochs, new LeanSigRandom(randomBytes), LeanSigScheme.Threads(maxDegreeOfParallelism));
    }

    /// <summary>Signs a 32-byte message for an epoch inside the prepared interval of the key.</summary>
    /// <remarks>
    /// The key does not remember the epochs that it signed. The caller has to record an epoch before releasing its
    /// signature, also across restarts and copies of the key. Signing the same message again gives the same signature.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The epoch is outside the activation interval.</exception>
    /// <exception cref="InvalidOperationException">The epoch is outside the prepared interval.</exception>
    public static LeanSigSignature Sign(LeanSigSecretKey secretKey, ulong epoch, ReadOnlySpan<byte> message)
    {
        ArgumentNullException.ThrowIfNull(secretKey);
        secretKey.BeginUse();
        try
        {
            return LeanSigScheme.Sign(secretKey, epoch, message);
        }
        finally
        {
            secretKey.EndUse();
        }
    }

    /// <summary>Verifies a signature; false for any invalid input.</summary>
    public static bool Verify(LeanSigPublicKey publicKey, ulong epoch, ReadOnlySpan<byte> message, LeanSigSignature signature)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        ArgumentNullException.ThrowIfNull(signature);
        return LeanSigScheme.Verify(publicKey, epoch, message, signature);
    }

    /// <summary>Verifies an encoded signature under an encoded public key; false for any invalid input.</summary>
    public static bool Verify(LeanSigParameters parameters, ReadOnlySpan<byte> publicKey, ulong epoch, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        LeanSigPublicKey? pk = LeanSigPublicKey.FromBytes(parameters, publicKey);
        LeanSigSignature? sig = LeanSigSignature.FromBytes(parameters, signature);
        return pk is not null && sig is not null && LeanSigScheme.Verify(pk, epoch, message, sig);
    }

    /// <summary>
    /// Verifies many encoded signatures, sixteen at a time: every permutation of sixteen verifications runs as one
    /// sixteen-state call, which costs a fraction of verifying them one by one. Each result is what
    /// <see cref="Verify(LeanSigParameters, ReadOnlySpan{byte}, ulong, ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> returns.
    /// </summary>
    /// <param name="parameters">The configuration of every key and signature.</param>
    /// <param name="publicKeys">The encoded public keys one after another, one per signature; or one key for all.</param>
    /// <param name="epochs">The epochs, one per signature; or one epoch for all.</param>
    /// <param name="messages">The 32-byte messages one after another, one per signature; or one message for all.</param>
    /// <param name="signatures">The encoded signatures one after another (<see cref="LeanSigParameters.SignatureLength"/> bytes each).</param>
    /// <param name="results">One entry per signature: whether it is valid. Its length is the number of signatures.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The lengths do not fit the number of signatures, or the result buffer overlaps an input.</exception>
    public static unsafe void VerifyBatch(LeanSigParameters parameters, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<ulong> epochs,
        ReadOnlySpan<byte> messages, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism = 1)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        Span<byte> output = MemoryMarshal.AsBytes(results);
        if (publicKeys.Overlaps(output) || MemoryMarshal.AsBytes(epochs).Overlaps(output) || messages.Overlaps(output) || signatures.Overlaps(output))
            throw new ArgumentException("The result buffer must be separate from the inputs.", nameof(results));

        int count = results.Length, pkLength = parameters.PublicKeyLength, sigLength = parameters.SignatureLength;
        if (signatures.Length != (long)count * sigLength) throw new ArgumentException("One signature per result.", nameof(signatures));
        int keyStride = publicKeys.Length == pkLength && count != 1 ? 0 : pkLength;
        if (keyStride != 0 && publicKeys.Length != (long)count * pkLength) throw new ArgumentException("One public key per signature, or one for all.", nameof(publicKeys));
        int epochStride = epochs.Length == 1 && count != 1 ? 0 : 1;
        if (epochStride != 0 && epochs.Length != count) throw new ArgumentException("One epoch per signature, or one for all.", nameof(epochs));
        int messageStride = messages.Length == 32 && count != 1 ? 0 : 32;
        if (messageStride != 0 && messages.Length != (long)count * 32) throw new ArgumentException("One 32-byte message per signature, or one for all.", nameof(messages));
        if (count == 0) return;

        const int lanes = LeanSigBatchVerifier.Lanes;
        int groups = (count + lanes - 1) / lanes, threads = LeanSigScheme.Threads(maxDegreeOfParallelism);
        if (threads == 1 || groups == 1)
        {
            LeanSigBatchVerifier verifier = LeanSigBatchVerifier.ForThread(parameters);
            for (int g = 0; g < groups; g++) VerifyGroup(verifier, g, results, publicKeys, keyStride, epochs, epochStride, messages, messageStride, signatures);
            return;
        }
        // Spans cannot enter the worker delegates: pin the inputs and rebuild the spans inside.
        fixed (byte* keys = publicKeys, texts = messages, all = signatures)
        fixed (ulong* slots = epochs)
        fixed (bool* answers = results)
        {
            nint k0 = (nint)keys, t0 = (nint)texts, s0 = (nint)all, e0 = (nint)slots, r0 = (nint)answers;
            int keyBytes = publicKeys.Length, textBytes = messages.Length, signatureBytes = signatures.Length, epochCount = epochs.Length;
            Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = threads }, g =>
                VerifyGroup(LeanSigBatchVerifier.ForThread(parameters), g, new Span<bool>((void*)r0, count), new ReadOnlySpan<byte>((void*)k0, keyBytes), keyStride,
                    new ReadOnlySpan<ulong>((void*)e0, epochCount), epochStride, new ReadOnlySpan<byte>((void*)t0, textBytes), messageStride,
                    new ReadOnlySpan<byte>((void*)s0, signatureBytes)));
        }
    }

    private static void VerifyGroup(LeanSigBatchVerifier verifier, int group, Span<bool> results, ReadOnlySpan<byte> publicKeys, int keyStride,
        ReadOnlySpan<ulong> epochs, int epochStride, ReadOnlySpan<byte> messages, int messageStride, ReadOnlySpan<byte> signatures)
    {
        const int lanes = LeanSigBatchVerifier.Lanes;
        int first = lanes * group, size = Math.Min(lanes, results.Length - first);
        int sigLength = signatures.Length / results.Length;
        int valid = verifier.Verify(size, publicKeys[(keyStride * first)..], keyStride, epochs[(epochStride * first)..], epochStride,
            messages[(messageStride * first)..], messageStride, signatures.Slice(sigLength * first, sigLength * size));
        for (int k = 0; k < size; k++) results[first + k] = (valid >> k & 1) != 0;
    }
}
