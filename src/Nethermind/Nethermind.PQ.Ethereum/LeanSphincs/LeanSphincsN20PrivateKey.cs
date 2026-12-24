// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Security.Cryptography;
using Nethermind.PQ.Hashing;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Core;
using static Nethermind.PQ.Ethereum.LeanSphincs.LeanSphincsN20Signer;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// A <see cref="LeanSphincsN20"/> private key (<c>SecretKey</c> of the specification): the 32-byte seed S, P and SK.prf
/// derived from it under the profile, the kept part of the top tree (2^b leaves and the nodes above them) and the
/// surrogates above that. Dispose the key to clear S and SK.prf.
/// </summary>
/// <remarks>
/// Signing is deterministic and stateless. A key may be used from several threads at once; <see cref="Dispose"/> waits
/// for them. With <c>maxDegreeOfParallelism</c> above one, key generation and signing spread their independent trees
/// over that many threads; the result is the same.
/// </remarks>
public sealed class LeanSphincsN20PrivateKey : IDisposable
{
    private readonly byte[] _seed = new byte[LeanSphincsN20.SeedSize];
    private readonly byte[] _prf = new byte[32];
    private readonly byte[] _publicKey = new byte[LeanSphincsN20.PublicKeySize];
    private readonly int _b;
    private byte[] _kept;
    private readonly byte[] _surrogates;
    /// <summary>Held for reading while the secrets are in use, and for writing while they are cleared.</summary>
    private readonly ReaderWriterLockSlim _secrets = new();
    private bool _disposed;

    private LeanSphincsN20PrivateKey(LeanSphincsN20Profile profile)
    {
        _b = (int)profile;
        _kept = new byte[((2 << _b) - 1) * N];
        _surrogates = new byte[(TopHeight - _b) * N];
        Profile = profile;
    }

    /// <summary>The 40-byte public key: P then the root. It stays readable after the key is disposed.</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The pruning profile of the key.</summary>
    public LeanSphincsN20Profile Profile { get; }

    /// <summary>Creates a key from a fresh random seed.</summary>
    /// <param name="profile">The pruning profile.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads that build the top tree; zero or less means all processors.</param>
    public static LeanSphincsN20PrivateKey Generate(LeanSphincsN20Profile profile = LeanSphincsN20Profile.Standard, int maxDegreeOfParallelism = 1)
    {
        Span<byte> seed = stackalloc byte[LeanSphincsN20.SeedSize];
        RandomNumberGenerator.Fill(seed);
        try { return FromSeed(seed, profile, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>
    /// Creates the key of a 32-byte seed under a profile (<c>keygen</c>): derives P and SK.prf, builds the kept part of
    /// the top tree and folds the surrogates above it into the root.
    /// </summary>
    /// <param name="seed">The secret seed S, 32 bytes.</param>
    /// <param name="profile">The pruning profile; it changes the public key.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads that build the top tree; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The seed is not 32 bytes.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The profile is not defined.</exception>
    public static LeanSphincsN20PrivateKey FromSeed(ReadOnlySpan<byte> seed, LeanSphincsN20Profile profile = LeanSphincsN20Profile.Standard, int maxDegreeOfParallelism = 1)
    {
        if (seed.Length != LeanSphincsN20.SeedSize) throw new ArgumentException($"The seed must be {LeanSphincsN20.SeedSize} bytes.", nameof(seed));
        if (profile is not (LeanSphincsN20Profile.Standard or LeanSphincsN20Profile.Automated)) throw new ArgumentOutOfRangeException(nameof(profile));
        if (maxDegreeOfParallelism <= 0) maxDegreeOfParallelism = Environment.ProcessorCount;

        LeanSphincsN20PrivateKey key = new(profile);
        seed.CopyTo(key._seed);
        try
        {
            key.BuildTree(maxDegreeOfParallelism);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private void BuildTree(int maxDegreeOfParallelism)
    {
        int b = _b;
        DeriveKeys(_seed, b, _publicKey.AsSpan(0, N), _prf);
        byte[] p = _publicKey[..N];

        int groups = (1 << b) / 8;
        if (maxDegreeOfParallelism == 1)
        {
            for (int group = 0; group < groups; group++) TopLeaves(p, group);
        }
        else
        {
            Parallel.For(0, groups, new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, group => TopLeaves(p, group));
        }
        TreeNodes(p, _kept, b, 2, 0, Tree, 0, 0);

        Span<byte> root = _publicKey.AsSpan(N, N);
        _kept.AsSpan(NodeOffset(b, b) * N, N).CopyTo(root);
        if (b < TopHeight)
        {
            Secrets(p, _seed, 2, 0, Surrogate, 0, 0, _surrogates);
            Span<byte> buffer = stackalloc byte[Prefix + 2 * N];
            p.CopyTo(buffer);
            for (int j = 0; j < TopHeight - b; j++)
            {
                WriteAddress(buffer[N..], 2, 0, Tree, 0, (uint)(b + j + 1), 0);
                root.CopyTo(buffer[Prefix..]);
                _surrogates.AsSpan(j * N, N).CopyTo(buffer[(Prefix + N)..]);
                Th(buffer, 2 * N, root);
            }
        }
    }

    private void TopLeaves(byte[] p, int group) =>
        WotsLeavesX8(p, _seed, 2, 0, (uint)(8 * group), _kept.AsSpan(8 * group * N, 8 * N));

    /// <summary>Signs a 40-byte message (<c>sign</c>); the signature is deterministic.</summary>
    /// <remarks>
    /// Standard signing time varies with the randomizer search. Its first candidate depends on SK.prf.
    /// The signature exposes the selected candidate, but not the number of trials.
    /// </remarks>
    /// <param name="message">The message, 40 bytes. It may overlap the signature buffer.</param>
    /// <param name="signature">Room for the signature: at least <see cref="LeanSphincsN20.SignatureSize"/> bytes.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors. The signature does not depend on it.</param>
    /// <exception cref="ArgumentException">The message is not 40 bytes, or the signature has too little room.</exception>
    /// <exception cref="ObjectDisposedException">The key is disposed.</exception>
    /// <exception cref="CryptographicException">A search of the signer found nothing in 2^32 attempts, which the specification
    /// also treats as a failure; the probability is negligible.</exception>
    public void Sign(ReadOnlySpan<byte> message, Span<byte> signature, int maxDegreeOfParallelism = 1)
    {
        if (message.Length != LeanSphincsN20.MessageSize) throw new ArgumentException($"The message must be {LeanSphincsN20.MessageSize} bytes.", nameof(message));
        if (signature.Length < SignatureSize) throw new ArgumentException($"The signature needs {SignatureSize} bytes.", nameof(signature));
        if (maxDegreeOfParallelism <= 0) maxDegreeOfParallelism = Environment.ProcessorCount;
        _secrets.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            signature = signature[..SignatureSize];
            ReadOnlySpan<byte> p = _publicKey.AsSpan(0, N), root = _publicKey.AsSpan(N, N);

            // The randomizer, from the first N bytes of Keccak-256(SK.prf ‖ P ‖ FRAME ‖ m).
            Span<byte> input = stackalloc byte[32 + N + 2 + ContextSize + LeanSphincsN20.MessageSize];
            Span<byte> hash = stackalloc byte[32];
            _prf.CopyTo(input);
            p.CopyTo(input[32..]);
            input[32 + N] = 0x00;
            input[32 + N + 1] = (byte)Context.Length;
            Context.CopyTo(input[(32 + N + 2)..]);
            message.CopyTo(input[(32 + N + 2 + ContextSize)..]);
            Keccak.Keccak256(input, hash);
            CryptographicOperations.ZeroMemory(input);
            Span<byte> r = hash[..N];
            int[] indices = new int[K];
            if (!Randomizer(r, p, root, message, _b, indices, out uint index)) throw new CryptographicException("No randomizer found in 2^32 attempts.");
            r.CopyTo(signature);

            byte[] seed = _seed, pk = _publicKey[..N];
            int threads = maxDegreeOfParallelism;
            ParallelOptions options = new() { MaxDegreeOfParallelism = threads };

            // FORS: K trees, then the key the bottom one-time key signs.
            Position(index, 0, out ulong tree0, out uint leaf0);
            byte[] fors = new byte[ForsBytes];
            byte[] roots = new byte[K * N];
            byte[] secrets = ArrayPool<byte>.Shared.Rent(K * ForsSecretBytes);
            const int secretGroups = (K + 7) / 8;
            void Secrets(int group) =>
                ForsSecrets(pk, seed, tree0, leaf0, 8 * group, secrets.AsSpan(8 * group * ForsSecretBytes, Math.Min(8, K - 8 * group) * ForsSecretBytes));
            void ForsTree(int c) =>
                ForsTreeSign(pk, secrets.AsSpan(c * ForsSecretBytes, ForsSecretBytes), tree0, leaf0, c, indices[c], fors.AsSpan(c * (A + 1) * N, (A + 1) * N), roots.AsSpan(c * N, N));
            try
            {
                if (threads == 1)
                {
                    for (int group = 0; group < secretGroups; group++) Secrets(group);
                    for (int c = 0; c < K; c++) ForsTree(c);
                }
                else
                {
                    Parallel.For(0, secretGroups, options, Secrets);
                    Parallel.For(0, K, options, ForsTree);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secrets.AsSpan(0, K * ForsSecretBytes));
                ArrayPool<byte>.Shared.Return(secrets);
            }
            fors.CopyTo(signature[N..]);
            Span<byte> m = stackalloc byte[N];
            ForsKey(pk, tree0, leaf0, roots, m);

            // The two lower trees are rebuilt: 32 leaves each, in groups of eight.
            const int lowGroups = (1 << LowHeight) / 8;
            const int lowNodes = (2 << LowHeight) - 1;
            byte[] lowTrees = new byte[2 * lowNodes * N];
            void LowLeaves(int item)
            {
                int layer = item / lowGroups, group = item % lowGroups;
                Position(index, layer, out ulong tree, out _);
                WotsLeavesX8(pk, seed, layer, tree, (uint)(8 * group), lowTrees.AsSpan((layer * lowNodes + 8 * group) * N, 8 * N));
            }
            if (threads == 1) for (int item = 0; item < 2 * lowGroups; item++) LowLeaves(item);
            else Parallel.For(0, 2 * lowGroups, options, LowLeaves);

            for (int layer = 0; layer < Layers; layer++)
            {
                Position(index, layer, out ulong tree, out uint leaf);
                Span<byte> part = signature[LayerOffset(layer)..];
                if (!WotsSign(pk, seed, layer, tree, leaf, m, part[..WotsBytes])) throw new CryptographicException("No WOTS+C counter found in 2^32 attempts.");
                Span<byte> path = part[WotsBytes..];
                if (layer < 2)
                {
                    Span<byte> nodes = lowTrees.AsSpan(layer * lowNodes * N, lowNodes * N);
                    TreeNodes(pk, nodes, LowHeight, layer, tree, Tree, 0, 0);
                    AuthPath(nodes, LowHeight, LowHeight, leaf, path);
                    nodes.Slice(NodeOffset(LowHeight, LowHeight) * N, N).CopyTo(m);
                }
                else
                {
                    AuthPath(_kept, _b, _b, leaf, path);
                    _surrogates.CopyTo(path[(_b * N)..]);
                }
            }
        }
        finally
        {
            _secrets.ExitReadLock();
        }
    }

    /// <summary>Clears the seed and SK.prf and releases the cached tree once no other thread uses them. The public key stays readable.</summary>
    public void Dispose()
    {
        _secrets.EnterWriteLock();
        _disposed = true;
        CryptographicOperations.ZeroMemory(_seed);
        CryptographicOperations.ZeroMemory(_prf);
        _kept = [];
        _secrets.ExitWriteLock();
    }
}
