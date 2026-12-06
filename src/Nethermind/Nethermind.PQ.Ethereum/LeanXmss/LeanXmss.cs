using System.Buffers.Binary;

namespace Nethermind.PQ.Ethereum.LeanXmss;

/// <summary>
/// leanXMSS: the stateful hash-based signature of Ethereum's post-quantum consensus proposals, on Keccak-256.
/// </summary>
/// <remarks>
/// <para>
/// A key has 2^32 one-time keys in two layers of trees of height 16. A signature names the one-time key it uses
/// (the index, in Ethereum the slot), and carries a one-time signature and a tree path for each layer: 2,404 bytes.
/// The public key is the root of the top tree and a public parameter: 32 bytes. The one-time signature is WOTS+C:
/// 58 chains of four positions, and a message digest that must have a fixed digit sum, which the signer reaches by
/// trying randomizers.
/// </para>
/// <para>
/// This class verifies. <see cref="LeanXmssPrivateKey"/> generates keys and signs.
/// </para>
/// </remarks>
public static class LeanXmss
{
    /// <summary>The size of the secret seed in bytes.</summary>
    public const int SeedSize = 32;

    /// <summary>The size of a public key in bytes: the root, then the public parameter.</summary>
    public const int PublicKeySize = 32;

    /// <summary>The size of a message in bytes. Longer data is hashed by the caller first.</summary>
    public const int MessageSize = 32;

    /// <summary>The size of a signature in bytes: the index, the bottom layer, the top layer.</summary>
    public const int SignatureSize = 4 + 2 * LayerSize;

    /// <summary>The number of one-time keys under one bottom tree.</summary>
    public const int KeysPerTree = LeanXmssCore.TreeLeaves;

    internal const int LayerSize = 8 * LeanXmssCore.LayerLanes;

    /// <summary>
    /// Verifies a signature. Returns false for a signature of the wrong length or one that does not lead to the
    /// root of the public key.
    /// </summary>
    /// <param name="publicKey">The 32-byte public key.</param>
    /// <param name="message">The 32-byte message.</param>
    /// <param name="signature">The signature; 2,404 bytes if it is to be accepted.</param>
    /// <exception cref="ArgumentException">The public key or the message has the wrong length.</exception>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize) throw new ArgumentException("A public key is 32 bytes.", nameof(publicKey));
        if (message.Length != MessageSize) throw new ArgumentException("A message is 32 bytes.", nameof(message));
        if (signature.Length != SignatureSize) return false;

        Span<ulong> key = stackalloc ulong[4];
        Span<ulong> signed = stackalloc ulong[4];
        Span<ulong> layer = stackalloc ulong[LeanXmssCore.LayerLanes];
        LeanXmssCore.ReadLanes(publicKey, key);
        LeanXmssCore.ReadLanes(message, signed);
        uint index = BinaryPrimitives.ReadUInt32LittleEndian(signature);

        LeanXmssCore.ReadLanes(signature.Slice(4, LayerSize), layer);
        if (!LeanXmssCore.LayerRoot(key[2], key[3], 0, index, signed, layer, out ulong lo, out ulong hi)) return false;
        signed[0] = lo;
        signed[1] = hi;
        LeanXmssCore.ReadLanes(signature.Slice(4 + LayerSize, LayerSize), layer);
        if (!LeanXmssCore.LayerRoot(key[2], key[3], 1, index >> LeanXmssCore.Height, signed[..2], layer, out lo, out hi)) return false;
        return lo == key[0] && hi == key[1];
    }

    /// <summary>
    /// Verifies many signatures, eight at a time, which costs less than half of verifying them one by one.
    /// </summary>
    /// <param name="publicKeys">The public keys, 32 bytes each, one after another.</param>
    /// <param name="messages">The messages, 32 bytes each, one after another; or one 32-byte message that all signed.</param>
    /// <param name="signatures">The signatures, 2,404 bytes each, one after another.</param>
    /// <param name="results">One entry per signature: whether it is valid. Its length is the number of signatures.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The lengths do not fit the number of signatures.</exception>
    public static unsafe void VerifyBatch(ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism = 1)
    {
        int count = results.Length;
        if (publicKeys.Length != (long)count * PublicKeySize) throw new ArgumentException("One 32-byte public key per signature.", nameof(publicKeys));
        if (signatures.Length != (long)count * SignatureSize) throw new ArgumentException("Signatures of 2,404 bytes, one per result.", nameof(signatures));
        bool shared = messages.Length == MessageSize && count != 1;
        if (!shared && messages.Length != (long)count * MessageSize) throw new ArgumentException("One 32-byte message per signature, or one for all.", nameof(messages));
        int stride = shared ? 0 : MessageSize, groups = (count + 7) / 8;
        int threads = maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
        if (threads == 1 || groups == 1)
        {
            for (int group = 0; group < groups; group++)
            {
                int first = 8 * group, size = Math.Min(8, count - first);
                int valid = LeanXmssCore.VerifyX8(publicKeys[(PublicKeySize * first)..], messages[(stride * first)..], stride, signatures[(SignatureSize * first)..], size);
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
                int valid = LeanXmssCore.VerifyX8(
                    new ReadOnlySpan<byte>((byte*)k0, keyBytes)[(PublicKeySize * first)..],
                    new ReadOnlySpan<byte>((byte*)t0, textBytes)[(stride * first)..], stride,
                    new ReadOnlySpan<byte>((byte*)s0, signatureBytes)[(SignatureSize * first)..], size);
                for (int k = 0; k < size; k++) ((bool*)r0)[first + k] = (valid >> k & 1) != 0;
            });
        }
    }
}
