using System.Runtime.InteropServices;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The two pruning profiles of leanSPHINCS (<see cref="LeanSphincsN20"/>): the signer keeps the first 2^b leaves of the
/// top tree. The profile is part of the key: one seed gives a different public key under each profile.
/// </summary>
public enum LeanSphincsN20Profile
{
    /// <summary>b = 10: 130,687 signing requests per key; key generation of about 0.63 million permutations.</summary>
    Standard = 10,

    /// <summary>b = 20: 33,981,680 signing requests per key; key generation of about 644 million permutations.</summary>
    Automated = 20,
}

/// <summary>
/// leanSPHINCS as specified by ethereum/lean-sphincs (formal/Scheme/Spec.lean at commit d06a1ad): the stateless
/// hash-based signature with the structure of SLH-DSA (FORS under a hypertree) on Keccak-256 and SHAKE256, with
/// WOTS+C one-time keys, n = 20, layers of heights 5, 5 and 20 (bottom first), FORS with k = 17 trees of height 10 and
/// WOTS+C with 40 chains of 16 positions whose digits sum to 375. Messages are 40 bytes.
/// </summary>
/// <remarks>
/// This is not the parameter set of <see cref="LeanSphincs"/>, which follows the earlier leanVM draft (n = 16).
/// Create a key with <see cref="LeanSphincsN20PrivateKey.Generate"/> or <see cref="LeanSphincsN20PrivateKey.FromSeed"/>,
/// sign with <see cref="LeanSphincsN20PrivateKey.Sign"/> and verify with <see cref="Verify"/>.
/// </remarks>
public static class LeanSphincsN20
{
    /// <summary>The size of the secret seed, which with the profile is the whole secret key, in bytes.</summary>
    public const int SeedSize = 32;

    /// <summary>The size of a public key (P then the root) in bytes: 40.</summary>
    public const int PublicKeySize = 2 * LeanSphincsN20Core.N;

    /// <summary>The size of a message in bytes.</summary>
    public const int MessageSize = 40;

    /// <summary>The size of a signature in bytes: 6,772.</summary>
    public const int SignatureSize = LeanSphincsN20Core.SignatureSize;

    /// <summary>
    /// The number of signing requests one key may serve under a profile, repeats and requests that return no signature
    /// included, at the 159-bit level the specification proves.
    /// </summary>
    public static long SignatureLimit(LeanSphincsN20Profile profile) => profile switch
    {
        LeanSphincsN20Profile.Standard => 130_687,
        LeanSphincsN20Profile.Automated => 33_981_680,
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    /// <summary>Verifies a signature. Returns false for a wrong signature and for inputs of the wrong length.</summary>
    /// <param name="publicKey">The 40-byte public key.</param>
    /// <param name="message">The 40-byte message.</param>
    /// <param name="signature">The 6,772-byte signature.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (KeccakF1600.VectorWidth == 1) return VerifyScalar(publicKey, message, signature);
        if (publicKey.Length != PublicKeySize || message.Length != MessageSize || signature.Length != SignatureSize) return false;
        return LeanSphincsN20Vector.Verify(publicKey, message, MessageSize, signature, 1) != 0;
    }

    /// <summary>Runs the single-hash reference verifier regardless of vector support.</summary>
    /// <remarks>Keccak still selects its own hardware implementation.</remarks>
    public static bool VerifyScalar(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        LeanSphincsN20Core.Verify(publicKey, message, signature);

    /// <summary>Verifies one signature per result. Each span holds its values in result order.</summary>
    /// <remarks>Supply one message for all signatures or one per signature. A non-positive thread limit uses the processor count.</remarks>
    /// <exception cref="ArgumentException">An input length is invalid or the result buffer overlaps an input.</exception>
    public static void VerifyBatch(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, ReadOnlySpan<byte> signatures,
        Span<bool> results, int maxDegreeOfParallelism = 1)
    {
        Span<byte> output = MemoryMarshal.AsBytes(results);
        if (publicKeys.Overlaps(output) || messages.Overlaps(output) || signatures.Overlaps(output))
            throw new ArgumentException("The result buffer must be separate from the inputs.", nameof(results));

        int count = results.Length;
        if (publicKeys.Length != (long)count * PublicKeySize) throw new ArgumentException("Expected one public key per result.", nameof(publicKeys));
        if (signatures.Length != (long)count * SignatureSize) throw new ArgumentException("Expected one signature per result.", nameof(signatures));
        int stride = messages.Length == MessageSize ? 0 : MessageSize;
        if (stride != 0 && messages.Length != (long)count * MessageSize)
            throw new ArgumentException("Expected a shared message or one message per result.", nameof(messages));

        int threads = maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
        if (threads > 1 && count > 8)
            VerifyParallel(publicKeys, messages, stride, signatures, results, threads);
        else
            for (int first = 0; first < count; first += 8)
                VerifyGroup(publicKeys, messages, stride, signatures, results, first);
    }

    private static void VerifyGroup(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> messages, int stride,
        ReadOnlySpan<byte> signatures, Span<bool> results, int first)
    {
        int size = Math.Min(8, results.Length - first);
        if (size == 8 && KeccakF1600.VectorWidth > 1)
        {
            int mask = LeanSphincsN20Vector.Verify(keys[(first * PublicKeySize)..], messages[(first * stride)..],
                stride, signatures[(first * SignatureSize)..], 8);
            for (int i = 0; i < 8; i++) results[first + i] = (mask & (1 << i)) != 0;
            return;
        }
        for (int i = first; i < first + size; i++)
            results[i] = Verify(keys.Slice(i * PublicKeySize, PublicKeySize), messages.Slice(i * stride, MessageSize),
                signatures.Slice(i * SignatureSize, SignatureSize));
    }

    private static unsafe void VerifyParallel(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> messages, int stride,
        ReadOnlySpan<byte> signatures, Span<bool> results, int threads)
    {
        // Parallel.For joins before the input and result spans are unpinned.
        fixed (byte* pk = keys, pm = messages, ps = signatures)
        fixed (bool* pr = results)
        {
            nint k = (nint)pk, m = (nint)pm, s = (nint)ps, r = (nint)pr;
            int count = results.Length, messageBytes = messages.Length;
            Parallel.For(0, (count + 7) / 8, new ParallelOptions { MaxDegreeOfParallelism = threads }, group =>
                VerifyGroup(new((byte*)k, count * PublicKeySize), new((byte*)m, messageBytes), stride,
                    new((byte*)s, count * SignatureSize), new((bool*)r, count), group * 8));
        }
    }
}
