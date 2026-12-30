// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Nethermind.PQ.SlhDsa;

/// <summary>
/// An SLH-DSA private key (FIPS 205): SK.seed, SK.prf, PK.seed and PK.root. Signs with the pure interface
/// (<see cref="Sign"/>) or the internal one (<see cref="SignInternal"/>). Dispose it to clear the secrets.
/// </summary>
/// <remarks>
/// A signature builds the k FORS trees and the d XMSS trees on its path in full; that work can be spread over
/// several threads with <c>maxDegreeOfParallelism</c> (default one; zero or less means one per processor). The
/// result does not depend on it. Each call rents one scratch buffer from the shared array pool and clears it before
/// returning it. A key may be used from several threads at once; <see cref="Dispose"/> waits for them.
/// </remarks>
public sealed class SlhDsaPrivateKey : IDisposable
{
    internal SlhDsaContext Context;

    /// <summary>Held for reading while the secrets are in use, and for writing while they are cleared.</summary>
    private readonly ReaderWriterLockSlim _secrets = new();
    private bool _disposed;

    private SlhDsaPrivateKey(SlhDsaParameters parameters, ReadOnlySpan<byte> privateKey) => Context.Init(parameters, privateKey, 0);

    /// <summary>The parameter set.</summary>
    public SlhDsaParameters Parameters => Context.P;

    /// <summary>The public key: PK.seed ‖ PK.root (2n bytes). Valid until the key is disposed.</summary>
    public ReadOnlySpan<byte> PublicKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Context.PublicKey;
        }
    }

    /// <summary>A new key from fresh randomness (slh_keygen, FIPS 205 Algorithm 21).</summary>
    public static SlhDsaPrivateKey Generate(SlhDsaParameters parameters, int maxDegreeOfParallelism = 1)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        int n = parameters.N;
        Span<byte> seeds = stackalloc byte[3 * 32];
        try
        {
            RandomNumberGenerator.Fill(seeds[..(3 * n)]);
            return FromSeeds(parameters, seeds[..n], seeds.Slice(n, n), seeds.Slice(2 * n, n), maxDegreeOfParallelism);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seeds);
        }
    }

    /// <summary>
    /// The key of the three seeds (slh_keygen_internal, FIPS 205 Algorithm 18): computes PK.root, the root of the
    /// top XMSS tree.
    /// </summary>
    public static SlhDsaPrivateKey FromSeeds(SlhDsaParameters parameters, ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> pkSeed, int maxDegreeOfParallelism = 1)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        int n = parameters.N;
        if (skSeed.Length != n) throw new ArgumentException($"SK.seed must be {n} bytes.", nameof(skSeed));
        if (skPrf.Length != n) throw new ArgumentException($"SK.prf must be {n} bytes.", nameof(skPrf));
        if (pkSeed.Length != n) throw new ArgumentException($"PK.seed must be {n} bytes.", nameof(pkSeed));
        Span<byte> key = stackalloc byte[4 * 32];
        skSeed.CopyTo(key);
        skPrf.CopyTo(key[n..]);
        pkSeed.CopyTo(key[(2 * n)..]);
        SlhDsaPrivateKey result = new(parameters, key[..(4 * n)]);
        CryptographicOperations.ZeroMemory(key);
        result.ComputeRoot(Threads(maxDegreeOfParallelism));
        return result;
    }

    /// <summary>
    /// The key of its FIPS 205 encoding SK.seed ‖ SK.prf ‖ PK.seed ‖ PK.root (4n bytes). PK.root is taken as it is;
    /// a wrong root gives signatures that do not verify.
    /// </summary>
    public static SlhDsaPrivateKey Import(SlhDsaParameters parameters, ReadOnlySpan<byte> privateKey)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (privateKey.Length != parameters.PrivateKeySize)
            throw new ArgumentException($"An {parameters.Name} private key is {parameters.PrivateKeySize} bytes.", nameof(privateKey));
        return new SlhDsaPrivateKey(parameters, privateKey);
    }

    /// <summary>Writes the FIPS 205 encoding SK.seed ‖ SK.prf ‖ PK.seed ‖ PK.root (4n bytes).</summary>
    public void Export(Span<byte> destination)
    {
        if (destination.Length < Parameters.PrivateKeySize) throw new ArgumentException("The destination is too short.", nameof(destination));
        _secrets.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Context.PrivateKey.CopyTo(destination);
        }
        finally
        {
            _secrets.ExitReadLock();
        }
    }

    /// <summary>
    /// Signs with the pure interface (slh_sign, FIPS 205 Algorithm 22): M' = 0 ‖ |ctx| ‖ ctx ‖ M. Hedged with fresh
    /// randomness by default; <paramref name="deterministic"/> uses PK.seed in its place.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <param name="context">The context string, at most 255 bytes (empty by default in FIPS 205).</param>
    /// <param name="signature">Room for <see cref="SlhDsaParameters.SignatureSize"/> bytes.</param>
    /// <param name="deterministic">Whether to sign deterministically.</param>
    /// <param name="maxDegreeOfParallelism">Threads to use; one by default, zero or less for one per processor.</param>
    /// <exception cref="ArgumentException">The context string is too long, the signature buffer is too short, or it overlaps the message or the context string.</exception>
    public void Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, Span<byte> signature, bool deterministic = false, int maxDegreeOfParallelism = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (deterministic)
        {
            SignWithRandomness(message, context, Context.PkSeed, signature, maxDegreeOfParallelism);
            return;
        }
        Span<byte> random = stackalloc byte[32];
        RandomNumberGenerator.Fill(random[..Parameters.N]);
        SignWithRandomness(message, context, random[..Parameters.N], signature, maxDegreeOfParallelism);
    }

    /// <summary>
    /// Signs with the pure interface and the given n bytes of additional randomness (addrnd of FIPS 205 Algorithm 22;
    /// PK.seed gives the deterministic variant).
    /// </summary>
    public void SignWithRandomness(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> additionalRandomness, Span<byte> signature, int maxDegreeOfParallelism = 1)
    {
        if (context.Length > 255) throw new ArgumentException("The context string is at most 255 bytes.", nameof(context));
        Span<byte> prefix = [0, (byte)context.Length];
        SignCore(new SlhDsaMessage(prefix, context, message), additionalRandomness, signature, maxDegreeOfParallelism);
    }

    /// <summary>
    /// Signs with HashSLH-DSA (hash_slh_sign, FIPS 205 Algorithm 23): the content is hashed with
    /// <paramref name="preHash"/>, and M' = 1 ‖ |ctx| ‖ ctx ‖ OID ‖ PH(M) is signed. Hedged by default.
    /// </summary>
    public void SignPreHash(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, SlhDsaPreHash preHash, Span<byte> signature, bool deterministic = false, int maxDegreeOfParallelism = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int n = Parameters.N;
        Span<byte> random = stackalloc byte[32];
        if (!deterministic) RandomNumberGenerator.Fill(random[..n]);
        SignPreHashWithRandomness(message, context, preHash, deterministic ? Context.PkSeed : random[..n], signature, maxDegreeOfParallelism);
    }

    /// <summary>Signs with HashSLH-DSA and the given n bytes of additional randomness; see <see cref="SignPreHash"/>.</summary>
    public void SignPreHashWithRandomness(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, SlhDsaPreHash preHash, ReadOnlySpan<byte> additionalRandomness, Span<byte> signature, int maxDegreeOfParallelism = 1)
    {
        if (context.Length > 255) throw new ArgumentException("The context string is at most 255 bytes.", nameof(context));
        Span<byte> prefix = [1, (byte)context.Length];
        Span<byte> tail = stackalloc byte[SlhDsaPreHashes.OidLength + 64];
        int length = SlhDsaPreHashes.OidLength + SlhDsaPreHashes.DigestLength(preHash);
        SlhDsaPreHashes.WriteOid(preHash, tail);
        SlhDsaPreHashes.Hash(preHash, message, tail[SlhDsaPreHashes.OidLength..]);
        SignCore(new SlhDsaMessage(prefix, context, tail[..length]), additionalRandomness, signature, maxDegreeOfParallelism);
    }

    /// <summary>
    /// slh_sign_internal of FIPS 205 Algorithm 19: signs <paramref name="message"/> as it is. An empty
    /// <paramref name="additionalRandomness"/> gives the deterministic variant (opt_rand = PK.seed); otherwise it
    /// must be n bytes.
    /// </summary>
    public void SignInternal(ReadOnlySpan<byte> message, ReadOnlySpan<byte> additionalRandomness, Span<byte> signature, int maxDegreeOfParallelism = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SignCore(new SlhDsaMessage(message, default, default), additionalRandomness.IsEmpty ? Context.PkSeed : additionalRandomness, signature, maxDegreeOfParallelism);
    }

    /// <summary>Clears the secrets once no other thread uses them.</summary>
    public void Dispose()
    {
        _secrets.EnterWriteLock();
        _disposed = true;
        Context.Clear();
        _secrets.ExitWriteLock();
    }

    private static int Threads(int maxDegreeOfParallelism) => maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;

    private void ComputeRoot(int threads)
    {
        SlhDsaPlan plan = new(Parameters, true, threads);
        int bytes = SlhDsaCore.ScratchBytes(in plan, threads);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            Execute(plan, default, scratch, threads);
            int n = Parameters.N;
            scratch.AsSpan(plan.XmssUpperOffset, n).CopyTo(((Span<byte>)Context.Key).Slice(3 * n, n));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch.AsSpan(0, bytes));
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private void SignCore(scoped in SlhDsaMessage message, ReadOnlySpan<byte> optRand, Span<byte> signature, int maxDegreeOfParallelism)
    {
        SlhDsaParameters p = Parameters;
        int n = p.N;
        if (optRand.Length != n) throw new ArgumentException($"The additional randomness must be {n} bytes.", nameof(optRand));
        if (signature.Length < p.SignatureSize) throw new ArgumentException($"An {p.Name} signature is {p.SignatureSize} bytes.", nameof(signature));
        signature = signature[..p.SignatureSize];
        if (message.Overlaps(signature)) throw new ArgumentException("The signature buffer must be separate from the message and the context string.", nameof(signature));

        _secrets.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            SignCore(p, message, optRand, signature, Threads(maxDegreeOfParallelism));
        }
        finally
        {
            _secrets.ExitReadLock();
        }
    }

    private void SignCore(SlhDsaParameters p, scoped in SlhDsaMessage message, ReadOnlySpan<byte> optRand, Span<byte> signature, int threads)
    {
        int n = p.N;
        SlhDsaHash.PrfMsg(in Context, optRand, message, signature[..n]);
        Span<byte> digest = stackalloc byte[64];
        SlhDsaHash.HMsg(p, signature[..n], Context.PkSeed, Context.PkRoot, message, digest);

        SlhDsaPlan plan = new(p, false, threads);
        int bytes = SlhDsaCore.ScratchBytes(in plan, threads);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            Span<byte> shared = scratch.AsSpan(0, plan.SharedBytes);
            Span<ulong> trees = plan.Trees(shared);
            Span<uint> leaves = plan.Leaves(shared);
            SlhDsaCore.ParseDigest(p, digest, plan.ForsTargets(shared), out trees[0], out leaves[0]);
            ulong mask = (1UL << p.HPrime) - 1;
            for (int j = 1; j < p.D; j++)
            {
                leaves[j] = (uint)(trees[j - 1] & mask);
                trees[j] = trees[j - 1] >> p.HPrime;
            }
            Execute(plan, signature, scratch, threads);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(scratch.AsSpan(0, bytes));
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private void Execute(SlhDsaPlan plan, Span<byte> signature, byte[] scratch, int threads)
    {
        SlhDsaParameters p = Parameters;
        if (p.HashFamily == SlhDsaHashFamily.Shake) SlhDsaCore.Execute<SlhDsaShakeBatch, SlhDsaShakeBatch>(this, plan, signature, scratch, threads);
        else if (!p.UsesSha512) SlhDsaCore.Execute<SlhDsaSha256Batch, SlhDsaSha256Batch>(this, plan, signature, scratch, threads);
        else SlhDsaCore.Execute<SlhDsaSha256Batch, SlhDsaSha512Batch>(this, plan, signature, scratch, threads);
    }
}

/// <summary>SLH-DSA verification (FIPS 205), which needs only the public key.</summary>
public static class SlhDsa
{
    /// <summary>
    /// Verifies a signature of the pure interface (slh_verify, FIPS 205 Algorithm 24): M' = 0 ‖ |ctx| ‖ ctx ‖ M.
    /// Returns false for a public key or signature of the wrong length and for a context string longer than 255 bytes.
    /// </summary>
    /// <param name="parameters">The parameter set.</param>
    /// <param name="publicKey">PK.seed ‖ PK.root (2n bytes).</param>
    /// <param name="message">The message.</param>
    /// <param name="context">The context string.</param>
    /// <param name="signature">The signature.</param>
    public static bool Verify(SlhDsaParameters parameters, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature)
    {
        if (context.Length > 255) return false;
        Span<byte> prefix = [0, (byte)context.Length];
        return VerifyCore(parameters, publicKey, new SlhDsaMessage(prefix, context, message), signature);
    }

    /// <summary>
    /// Verifies a HashSLH-DSA signature (hash_slh_verify, FIPS 205 Algorithm 25): M' = 1 ‖ |ctx| ‖ ctx ‖ OID ‖ PH(M).
    /// </summary>
    public static bool VerifyPreHash(SlhDsaParameters parameters, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, SlhDsaPreHash preHash, ReadOnlySpan<byte> signature)
    {
        if (context.Length > 255) return false;
        Span<byte> prefix = [1, (byte)context.Length];
        Span<byte> tail = stackalloc byte[SlhDsaPreHashes.OidLength + 64];
        int length = SlhDsaPreHashes.OidLength + SlhDsaPreHashes.DigestLength(preHash);
        SlhDsaPreHashes.WriteOid(preHash, tail);
        SlhDsaPreHashes.Hash(preHash, message, tail[SlhDsaPreHashes.OidLength..]);
        return VerifyCore(parameters, publicKey, new SlhDsaMessage(prefix, context, tail[..length]), signature);
    }

    /// <summary>slh_verify_internal of FIPS 205 Algorithm 20: verifies a signature of <paramref name="message"/> as it is.</summary>
    public static bool VerifyInternal(SlhDsaParameters parameters, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        VerifyCore(parameters, publicKey, new SlhDsaMessage(message, default, default), signature);

    /// <summary>
    /// Verifies many signatures of the pure interface (FIPS 205, Section 10.3) together: sixteen at a time for
    /// the SHA2 sets and eight for the SHAKE sets, which costs much less per signature than <see cref="Verify"/>.
    /// Each result is what <see cref="Verify"/> gives for the same public key, message, context and signature;
    /// an invalid signature makes only its own result false. All results are false for a context string longer
    /// than 255 bytes.
    /// </summary>
    /// <param name="parameters">The parameter set of all keys.</param>
    /// <param name="publicKeys">The public keys (2n bytes each), one after another, one per signature.</param>
    /// <param name="messages">
    /// The messages, <paramref name="messageLength"/> bytes each, one after another; or one message of that length
    /// that all signed.
    /// </param>
    /// <param name="messageLength">The length of each message.</param>
    /// <param name="context">The context string of all signatures.</param>
    /// <param name="signatures">The signatures, one after another.</param>
    /// <param name="results">One entry per signature: whether it is valid. Its length is the number of signatures.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The lengths do not fit the number of signatures, or the result buffer overlaps an input.</exception>
    public static void VerifyBatch(SlhDsaParameters parameters, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageLength,
        ReadOnlySpan<byte> context, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism = 1)
    {
        int stride = CheckBatch(parameters, publicKeys, messages, messageLength, context, signatures, results);
        if (context.Length > 255)
        {
            results.Clear();
            return;
        }
        Span<byte> header = [0, (byte)context.Length];
        RunBatch(parameters, publicKeys, messages, stride, messageLength, header, context, signatures, results, maxDegreeOfParallelism);
    }

    /// <summary>
    /// slh_verify_internal of FIPS 205 Algorithm 20 for many signatures together; see <see cref="VerifyBatch"/>
    /// for the arguments. Each result is what <see cref="VerifyInternal"/> gives.
    /// </summary>
    /// <param name="parameters">The parameter set of all keys.</param>
    /// <param name="publicKeys">The public keys (2n bytes each), one after another, one per signature.</param>
    /// <param name="messages">The messages, one after another, or one message that all signed.</param>
    /// <param name="messageLength">The length of each message.</param>
    /// <param name="signatures">The signatures, one after another.</param>
    /// <param name="results">One entry per signature: whether it is valid.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The lengths do not fit the number of signatures, or the result buffer overlaps an input.</exception>
    public static void VerifyInternalBatch(SlhDsaParameters parameters, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageLength,
        ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism = 1)
    {
        int stride = CheckBatch(parameters, publicKeys, messages, messageLength, default, signatures, results);
        RunBatch(parameters, publicKeys, messages, stride, messageLength, default, default, signatures, results, maxDegreeOfParallelism);
    }

    /// <summary>Checks the arguments of a batch; returns the distance between messages (zero for one shared message).</summary>
    private static int CheckBatch(SlhDsaParameters p, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int messageLength,
        ReadOnlySpan<byte> context, ReadOnlySpan<byte> signatures, Span<bool> results)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentOutOfRangeException.ThrowIfNegative(messageLength);
        Span<byte> output = MemoryMarshal.AsBytes(results);
        if (publicKeys.Overlaps(output) || messages.Overlaps(output) || context.Overlaps(output) || signatures.Overlaps(output))
            throw new ArgumentException("The result buffer must be separate from the inputs.", nameof(results));

        int count = results.Length;
        if (publicKeys.Length != (long)count * p.PublicKeySize)
            throw new ArgumentException($"One {p.PublicKeySize}-byte public key per signature.", nameof(publicKeys));
        if (signatures.Length != (long)count * p.SignatureSize)
            throw new ArgumentException($"Signatures of {p.SignatureSize} bytes, one per result.", nameof(signatures));
        bool shared = messages.Length == messageLength && count != 1;
        if (!shared && messages.Length != (long)count * messageLength)
            throw new ArgumentException($"One {messageLength}-byte message per signature, or one for all.", nameof(messages));
        return shared ? 0 : messageLength;
    }

    private static void RunBatch(SlhDsaParameters p, ReadOnlySpan<byte> publicKeys, ReadOnlySpan<byte> messages, int stride, int messageLength,
        ReadOnlySpan<byte> header, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signatures, Span<bool> results, int maxDegreeOfParallelism)
    {
        if (results.Length == 0) return;
        int threads = maxDegreeOfParallelism <= 0 ? Environment.ProcessorCount : maxDegreeOfParallelism;
        if (p.HashFamily == SlhDsaHashFamily.Shake)
            SlhDsaBatchVerify.Run<SlhDsaShakeBatch, SlhDsaShakeBatch>(p, publicKeys, messages, stride, messageLength, header, context, signatures, results, threads);
        else if (!p.UsesSha512)
            SlhDsaBatchVerify.Run<SlhDsaSha256Batch, SlhDsaSha256Batch>(p, publicKeys, messages, stride, messageLength, header, context, signatures, results, threads);
        else
            SlhDsaBatchVerify.Run<SlhDsaSha256Batch, SlhDsaSha512Batch>(p, publicKeys, messages, stride, messageLength, header, context, signatures, results, threads);
    }

    private static bool VerifyCore(SlhDsaParameters p, ReadOnlySpan<byte> publicKey, scoped in SlhDsaMessage message, ReadOnlySpan<byte> signature)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (publicKey.Length != p.PublicKeySize || signature.Length != p.SignatureSize) return false;
        SlhDsaContext c = default;
        c.Init(p, publicKey, 2 * p.N);
        if (p.HashFamily == SlhDsaHashFamily.Shake) return SlhDsaCore.Verify<SlhDsaShakeBatch, SlhDsaShakeBatch>(in c, message, signature);
        if (!p.UsesSha512) return SlhDsaCore.Verify<SlhDsaSha256Batch, SlhDsaSha256Batch>(in c, message, signature);
        return SlhDsaCore.Verify<SlhDsaSha256Batch, SlhDsaSha512Batch>(in c, message, signature);
    }
}
