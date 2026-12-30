// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Nethermind.PQ.Lms;

/// <summary>
/// A stateful HSS private key (RFC 8554 section 6): a chain of one to eight LMS trees, each signing the public key of
/// the next, the last one signing the messages. The trees below the first come from the root seed with the derivation
/// of RFC 8554 appendix A and the hash-sigs reference (seed and identifier of a child are hashes of the parent's seed,
/// identifier and the leaf that signs the child), so a key is a function of the root seed, the identifier and the state.
/// </summary>
/// <remarks>
/// The key holds the current tree of every level and the signatures that tie them together; when the lowest tree runs
/// out, the next one is built (the cost of a key generation of that tree) and signed with the next leaf of its parent.
/// Persist <see cref="ExportState"/> after every signature and before the signature is released. Signing is
/// serialised by a lock. That lock does not cover the caller's storage: threads that share the key have to sign,
/// export and store as one step, or one of them can replace a newer stored state with an older one.
/// </remarks>
public sealed class HssPrivateKey : IDisposable
{
    private const int MaxLevels = 8;
    private readonly object _sync = new();
    private readonly LmsLevel[] _levels;
    private readonly LmsPrivateKey[] _keys;
    /// <summary>For level l >= 1: the signature of the tree above over the public key of tree l, then that public key.</summary>
    private readonly byte[]?[] _signedPublicKeys;
    private readonly byte[] _rootSeed;
    private readonly byte[] _rootIdentifier;
    private readonly byte[] _publicKey;
    private bool _disposed;

    private HssPrivateKey(LmsLevel[] levels, byte[] rootSeed, byte[] rootIdentifier, int maxDegreeOfParallelism)
    {
        _levels = levels;
        _rootSeed = rootSeed;
        _rootIdentifier = rootIdentifier;
        _keys = new LmsPrivateKey[levels.Length];
        _signedPublicKeys = new byte[]?[levels.Length];
        _publicKey = new byte[4 + levels[0].Lms.PublicKeyLength];
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
    }

    /// <summary>The number of levels, 1 to 8.</summary>
    public int Levels => _levels.Length;

    /// <summary>The number of threads that later tree builds of this key use; zero or less means all processors.</summary>
    public int MaxDegreeOfParallelism { get; set; }

    /// <summary>The HSS public key: the number of levels, then the LMS public key of the top tree.</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The length of the signatures of this key.</summary>
    public int SignatureLength => SignatureLengthOf(_levels);

    /// <summary>The number of signatures that this key can still make, capped at <see cref="ulong.MaxValue"/>.</summary>
    public ulong RemainingSignatures
    {
        get
        {
            lock (_sync)
            {
                BigInteger total = BigInteger.One, used = BigInteger.Zero;
                for (int l = _levels.Length - 1; l >= 0; l--)
                {
                    uint digit = _keys[l].NextIndex - (l < _levels.Length - 1 ? 1u : 0u);
                    used += digit * total;
                    total <<= _levels[l].Lms.Height;
                }
                BigInteger remaining = total - used;
                return remaining > ulong.MaxValue ? ulong.MaxValue : (ulong)remaining;
            }
        }
    }

    internal static int SignatureLengthOf(ReadOnlySpan<LmsLevel> levels)
    {
        int length = 4 + levels[^1].SignatureLength;
        for (int l = 0; l < levels.Length - 1; l++) length += levels[l].SignatureLength + levels[l + 1].Lms.PublicKeyLength;
        return length;
    }

    /// <summary>Generates a key with a random root seed and identifier.</summary>
    /// <param name="levels">The parameters of each level, top tree first; all levels have one hash size.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static HssPrivateKey Generate(ReadOnlySpan<LmsLevel> levels, int maxDegreeOfParallelism = 1)
    {
        ValidateLevels(levels);
        byte[] seed = RandomNumberGenerator.GetBytes(levels[0].Ots.N);
        byte[] identifier = RandomNumberGenerator.GetBytes(LmsLayout.IdentifierLength);
        try { return FromSeed(levels, seed, identifier, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Builds the key of the given root seed (n bytes of the top tree) and identifier (16 bytes), before its first signature.</summary>
    /// <remarks>
    /// The secret values of the one-time keys depend on the seed and the identifier only, and the public key on the
    /// top level and the number of levels. A seed and identifier that already made a key must not be used with other
    /// levels: the two keys would sign with the same secret values, and with the same top level and number of levels
    /// they would have one public key for different trees below it.
    /// </remarks>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static HssPrivateKey FromSeed(ReadOnlySpan<LmsLevel> levels, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> identifier, int maxDegreeOfParallelism = 1)
    {
        ValidateLevels(levels);
        if (seed.Length != levels[0].Ots.N) throw new ArgumentException($"The seed must have {levels[0].Ots.N} bytes.", nameof(seed));
        if (identifier.Length != LmsLayout.IdentifierLength) throw new ArgumentException("The identifier must have 16 bytes.", nameof(identifier));
        uint[] next = new uint[levels.Length];
        for (int l = 0; l < next.Length - 1; l++) next[l] = 1;
        return Build(levels.ToArray(), seed, identifier, next, maxDegreeOfParallelism);
    }

    private static void ValidateLevels(ReadOnlySpan<LmsLevel> levels)
    {
        if (levels.Length < 1 || levels.Length > MaxLevels) throw new ArgumentException("An HSS key has one to eight levels.", nameof(levels));
        foreach (LmsLevel level in levels)
        {
            if (level.Lms is null || level.Ots is null) throw new ArgumentException("A level has no parameters.", nameof(levels));
            if (level.Lms.M != level.Ots.N) throw new ArgumentException("The node size of a tree and the hash size of its one-time scheme differ.", nameof(levels));
            // NIST SP 800-208, section 4: the hash function of the top tree is used for every tree below it.
            // The parameter sets are SHA-256 and SHA-256/192, so the hash size tells the functions apart.
            if (level.Lms.M != levels[0].Lms.M) throw new ArgumentException("The levels of an HSS key use one hash size.", nameof(levels));
        }
    }

    /// <summary>Builds the trees of all levels for the given next indices (level l below level l - 1 uses leaf next[l - 1] - 1).</summary>
    private static HssPrivateKey Build(LmsLevel[] levels, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> identifier, uint[] next, int dop)
    {
        HssPrivateKey key = new(levels, seed.ToArray(), identifier.ToArray(), dop);
        try
        {
            key._keys[0] = LmsPrivateKey.FromSeedAndIndex(levels[0].Lms, levels[0].Ots, seed, identifier, next[0], dop);
            key._publicKey.AsSpan().Clear();
            BinaryPrimitives.WriteUInt32BigEndian(key._publicKey, (uint)levels.Length);
            key._keys[0].PublicKey.CopyTo(key._publicKey.AsSpan(4));
            for (int l = 1; l < levels.Length; l++) key.CreateChild(l, next[l - 1] - 1, next[l]);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Builds the tree of level l below the current tree of level l - 1, which signs its public key with leaf
    /// <paramref name="parentLeaf"/>. The signature is deterministic, so it can be made again after an import.
    /// </summary>
    private void CreateChild(int l, uint parentLeaf, uint childNext)
    {
        LmsPrivateKey parent = _keys[l - 1];
        LmsLevel level = _levels[l];
        byte[] childSeed = new byte[level.Ots.N], childIdentifier = new byte[LmsLayout.IdentifierLength];
        LmsPrivateKey child;
        try
        {
            LmsEngine.DeriveChild(parent.Material, parentLeaf, level.Ots.N, childSeed, childIdentifier);
            child = LmsPrivateKey.FromSeedAndIndex(level.Lms, level.Ots, childSeed, childIdentifier, childNext, MaxDegreeOfParallelism);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(childSeed);
        }
        byte[] signed = new byte[_levels[l - 1].SignatureLength + level.Lms.PublicKeyLength];
        parent.SignWithIndex(parentLeaf, child.PublicKey, signed);
        child.PublicKey.CopyTo(signed.AsSpan(_levels[l - 1].SignatureLength));
        _keys[l]?.Dispose();
        _keys[l] = child;
        _signedPublicKeys[l] = signed;
    }

    /// <summary>Moves to the next tree of the lowest level when its tree is used up; throws when everything is used.</summary>
    private void EnsureBottomTree()
    {
        int last = _levels.Length - 1;
        if (!_keys[last].IsExhausted) return;
        int top = last - 1;
        while (top >= 0 && _keys[top].IsExhausted) top--;
        if (top < 0) throw new InvalidOperationException("All one-time keys of this HSS key are used.");
        for (int l = top + 1; l <= last; l++) CreateChild(l, _keys[l - 1].Reserve(), 0);
    }

    /// <summary>
    /// Signs a message and returns the signature length. The one-time key is taken before the signature is computed;
    /// when the lowest tree is used up, the next tree is built first.
    /// </summary>
    /// <exception cref="ArgumentException">The signature buffer is too short or overlaps the message.</exception>
    /// <exception cref="InvalidOperationException">All one-time keys are used.</exception>
    public int Sign(ReadOnlySpan<byte> message, Span<byte> signature)
    {
        int length = SignatureLength;
        if (signature.Length < length) throw new ArgumentException($"The signature buffer needs {length} bytes.", nameof(signature));
        if (message.Overlaps(signature[..length])) throw new ArgumentException("The signature buffer must be separate from the message.", nameof(signature));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureBottomTree();
            LmsPrivateKey bottom = _keys[^1];
            uint q = bottom.Reserve();
            BinaryPrimitives.WriteUInt32BigEndian(signature, (uint)(_levels.Length - 1));
            int offset = 4;
            for (int l = 1; l < _levels.Length; l++)
            {
                _signedPublicKeys[l]!.CopyTo(signature[offset..]);
                offset += _signedPublicKeys[l]!.Length;
            }
            bottom.SignWithIndex(q, message, signature[offset..]);
        }
        return length;
    }

    /// <summary>The length of <see cref="ExportState"/> output.</summary>
    public int StateLength => 2 + 8 * _levels.Length + 4 * _levels.Length + LmsLayout.IdentifierLength + _levels[0].Ots.N + LmsState.DigestLength;

    /// <summary>
    /// Writes the state: the parameters, the next leaf of every tree, the root identifier, the root seed (secret!) and
    /// a checksum. The lower trees are rebuilt from them by <see cref="ImportState"/>. Returns the number of bytes written.
    /// </summary>
    public int ExportState(Span<byte> state)
    {
        int length = StateLength;
        if (state.Length < length) throw new ArgumentException($"The state buffer needs {length} bytes.", nameof(state));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            state[0] = LmsState.Version;
            state[1] = (byte)_levels.Length;
            int offset = 2;
            foreach (LmsLevel level in _levels)
            {
                BinaryPrimitives.WriteUInt32BigEndian(state[offset..], level.Lms.TypeCode);
                BinaryPrimitives.WriteUInt32BigEndian(state[(offset + 4)..], level.Ots.TypeCode);
                offset += 8;
            }
            foreach (LmsPrivateKey key in _keys)
            {
                BinaryPrimitives.WriteUInt32BigEndian(state[offset..], key.NextIndex);
                offset += 4;
            }
            _rootIdentifier.CopyTo(state[offset..]);
            _rootSeed.CopyTo(state[(offset + LmsLayout.IdentifierLength)..]);
        }
        LmsState.Seal(state[..length], length - LmsState.DigestLength);
        return length;
    }

    /// <summary>Returns the state as a new array; see <see cref="ExportState(Span{byte})"/>.</summary>
    public byte[] ExportState()
    {
        byte[] state = new byte[StateLength];
        ExportState(state);
        return state;
    }

    /// <summary>Restores a key from <see cref="ExportState(Span{byte})"/> output; every tree below the top is built again.</summary>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The format or a parameter set is unknown, the levels differ in hash size, or the state is damaged.</exception>
    public static HssPrivateKey ImportState(ReadOnlySpan<byte> state, int maxDegreeOfParallelism = 1)
    {
        if (state.Length < 2 || state[0] != LmsState.Version || state[1] < 1 || state[1] > MaxLevels) throw new ArgumentException("Unknown state format.", nameof(state));
        int count = state[1];
        if (state.Length < LmsState.DigestLength || !LmsState.IsSealed(state, state.Length - LmsState.DigestLength)) throw new ArgumentException("The state is damaged.", nameof(state));
        state = state[..^LmsState.DigestLength];
        if (state.Length < 2 + 12 * count) throw new ArgumentException("The state is damaged.", nameof(state));
        LmsLevel[] levels = new LmsLevel[count];
        int offset = 2;
        for (int l = 0; l < count; l++, offset += 8)
        {
            if (!LmsParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(state[offset..]), out LmsParameters? lms) ||
                !LmotsParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(state[(offset + 4)..]), out LmotsParameters? ots) || lms.M != ots.N)
                throw new ArgumentException("Unknown parameter set in the state.", nameof(state));
            if (l > 0 && lms.M != levels[0].Lms.M) throw new ArgumentException("The levels in the state differ in hash size.", nameof(state));
            levels[l] = new LmsLevel(lms, ots);
        }
        uint[] next = new uint[count];
        for (int l = 0; l < count; l++, offset += 4)
        {
            next[l] = BinaryPrimitives.ReadUInt32BigEndian(state[offset..]);
            if (next[l] > 1u << levels[l].Lms.Height || (l < count - 1 && next[l] == 0)) throw new ArgumentException("The state is damaged.", nameof(state));
        }
        if (state.Length != offset + LmsLayout.IdentifierLength + levels[0].Ots.N) throw new ArgumentException("The state is damaged.", nameof(state));
        return Build(levels, state.Slice(offset + LmsLayout.IdentifierLength, levels[0].Ots.N), state.Slice(offset, LmsLayout.IdentifierLength), next, maxDegreeOfParallelism);
    }

    /// <summary>Clears all seeds. The key cannot sign afterwards.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            CryptographicOperations.ZeroMemory(_rootSeed);
            foreach (LmsPrivateKey? key in _keys) key?.Dispose();
        }
    }
}
