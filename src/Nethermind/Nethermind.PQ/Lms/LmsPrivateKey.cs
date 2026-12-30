// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nethermind.PQ.Lms;

/// <summary>
/// A stateful LMS private key (RFC 8554): a seed, the identifier I and the index q of the next unused one-time key.
/// The one-time keys come from the seed with the pseudorandom derivation of RFC 8554 appendix A (the one that
/// BouncyCastle and the hash-sigs reference use), the Merkle tree is kept so that signing reads a path.
/// </summary>
/// <remarks>
/// <see cref="Sign"/> takes the index before it computes the signature, so a failure never leads to a second use of an
/// index. Persist <see cref="ExportState"/> after every signature and before the signature is released. The object is
/// safe to share between threads: signing is serialised by a lock. That lock does not cover the caller's storage:
/// threads that share the key have to sign, export and store as one step, or one of them can replace a newer stored
/// state with an older one.
/// </remarks>
public sealed class LmsPrivateKey : IDisposable
{
    private readonly object _sync = new();
    private readonly byte[] _seed;
    private readonly byte[] _identifier;
    private readonly byte[] _publicKey;
    private readonly LmsKeyMaterial _material;
    private readonly LmsTree _tree;
    private uint _next;
    private bool _disposed;

    private LmsPrivateKey(LmsParameters lms, LmotsParameters ots, byte[] seed, byte[] identifier, uint next, LmsTree tree, int maxDegreeOfParallelism)
    {
        Parameters = lms;
        OtsParameters = ots;
        _seed = seed;
        _identifier = identifier;
        _material = new LmsKeyMaterial(lms, ots, identifier, seed);
        _next = next;
        _tree = tree;
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
        _publicKey = new byte[lms.PublicKeyLength];
        BinaryPrimitives.WriteUInt32BigEndian(_publicKey, lms.TypeCode);
        BinaryPrimitives.WriteUInt32BigEndian(_publicKey.AsSpan(4), ots.TypeCode);
        identifier.CopyTo(_publicKey.AsSpan(8));
        tree.Root.CopyTo(_publicKey.AsSpan(8 + LmsLayout.IdentifierLength));
    }

    /// <summary>The tree parameters.</summary>
    public LmsParameters Parameters { get; }

    /// <summary>The one-time signature parameters.</summary>
    public LmotsParameters OtsParameters { get; }

    /// <summary>The identifier I of this key pair (16 bytes).</summary>
    public ReadOnlySpan<byte> Identifier => _identifier;

    /// <summary>The number of threads that later tree builds of this key use; zero or less means all processors.</summary>
    public int MaxDegreeOfParallelism { get; set; }

    /// <summary>The LMS public key: tree type, one-time type, I, T[1].</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The length of the signatures of this key.</summary>
    public int SignatureLength => new LmsLevel(Parameters, OtsParameters).SignatureLength;

    /// <summary>The index of the one-time key that the next signature uses.</summary>
    public uint NextIndex { get { lock (_sync) return _next; } }

    /// <summary>The number of signatures that this key can still make.</summary>
    public ulong RemainingSignatures { get { lock (_sync) return (1UL << Parameters.Height) - _next; } }

    /// <summary>Generates a key with a random seed and identifier.</summary>
    /// <param name="lms">Tree parameters.</param>
    /// <param name="ots">One-time signature parameters; its n must be the m of the tree.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static LmsPrivateKey Generate(LmsParameters lms, LmotsParameters ots, int maxDegreeOfParallelism = 1)
    {
        Check(lms, ots);
        byte[] seed = RandomNumberGenerator.GetBytes(ots.N);
        byte[] identifier = RandomNumberGenerator.GetBytes(LmsLayout.IdentifierLength);
        try { return FromSeedAndIndex(lms, ots, seed, identifier, 0, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    /// <summary>Builds the key of the given seed (n bytes) and identifier (16 bytes), before its first signature.</summary>
    /// <remarks>
    /// The secret values of the one-time keys depend on the seed and the identifier, not on the parameter sets. A seed
    /// and identifier that already made a key must not be used with other parameters: the two keys would sign with the
    /// same secret values.
    /// The method takes no number, so that an index passed to it does not compile; <see cref="FromSeedAndIndex"/>
    /// with index 0 builds the tree on several threads.
    /// </remarks>
    public static LmsPrivateKey FromSeed(LmsParameters lms, LmotsParameters ots, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> identifier) =>
        FromSeedAndIndex(lms, ots, seed, identifier, 0);

    /// <summary>
    /// Builds the key of the given seed and identifier whose next signature uses index <paramref name="nextIndex"/>,
    /// for a caller that stores the seed and the index rather than <see cref="ExportState(Span{byte}, bool)"/> output.
    /// </summary>
    /// <param name="nextIndex">The first index that no released signature has used.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static LmsPrivateKey FromSeedAndIndex(LmsParameters lms, LmotsParameters ots, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> identifier, uint nextIndex, int maxDegreeOfParallelism = 1)
    {
        Check(lms, ots);
        if (seed.Length != ots.N) throw new ArgumentException($"The seed must have {ots.N} bytes.", nameof(seed));
        if (identifier.Length != LmsLayout.IdentifierLength) throw new ArgumentException("The identifier must have 16 bytes.", nameof(identifier));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nextIndex, 1u << lms.Height);
        byte[] seedCopy = seed.ToArray(), identifierCopy = identifier.ToArray();
        LmsTree tree = LmsTree.Build(new LmsKeyMaterial(lms, ots, identifierCopy, seedCopy), maxDegreeOfParallelism);
        return new LmsPrivateKey(lms, ots, seedCopy, identifierCopy, nextIndex, tree, maxDegreeOfParallelism);
    }

    private static void Check(LmsParameters lms, LmotsParameters ots)
    {
        ArgumentNullException.ThrowIfNull(lms);
        ArgumentNullException.ThrowIfNull(ots);
        if (lms.M != ots.N) throw new ArgumentException("The node size of the tree and the hash size of the one-time scheme differ.");
    }

    /// <summary>
    /// Signs a message with the next one-time key and returns the signature length. The index is taken before the
    /// signature is computed.
    /// </summary>
    /// <exception cref="ArgumentException">The signature buffer is too short or overlaps the message.</exception>
    /// <exception cref="InvalidOperationException">All one-time keys are used.</exception>
    public int Sign(ReadOnlySpan<byte> message, Span<byte> signature)
    {
        int length = SignatureLength;
        if (signature.Length < length) throw new ArgumentException($"The signature buffer needs {length} bytes.", nameof(signature));
        if (message.Overlaps(signature[..length])) throw new ArgumentException("The signature buffer must be separate from the message.", nameof(signature));
        // The lock covers the whole signature, so that Dispose cannot clear the seed under it.
        lock (_sync) SignWithIndex(Reserve(), message, signature);
        return length;
    }

    /// <summary>Signs with a given one-time key without touching the index; the caller guarantees that it is used once.</summary>
    internal void SignWithIndex(uint q, ReadOnlySpan<byte> message, Span<byte> signature)
    {
        int n = Parameters.M, h = Parameters.Height;
        BinaryPrimitives.WriteUInt32BigEndian(signature, q);
        LmsEngine.OtsSign(_material, q, message, signature[4..]);
        int offset = 4 + OtsParameters.SignatureLength;
        BinaryPrimitives.WriteUInt32BigEndian(signature[offset..], Parameters.TypeCode);
        _tree.AuthPath(_material, q, signature.Slice(offset + 4, h * n));
    }

    /// <summary>Takes the next index for a caller that signs with <see cref="SignWithIndex"/> (the HSS key).</summary>
    internal uint Reserve()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_next >= 1u << Parameters.Height) throw new InvalidOperationException("All one-time keys of this LMS key are used.");
            return _next++;
        }
    }

    internal bool IsExhausted { get { lock (_sync) return _next >= 1u << Parameters.Height; } }

    internal ref readonly LmsKeyMaterial Material => ref _material;

    /// <summary>The length of <see cref="ExportState"/> output.</summary>
    /// <param name="includeTree">Whether the output carries the stored part of the Merkle tree.</param>
    public int StateLength(bool includeTree = false) =>
        FieldsLength(Parameters.M) + (includeTree ? LmsState.DigestLength + LmsTree.ExportedBytes(Parameters.M, Parameters.Height) : 0) + LmsState.DigestLength;

    /// <summary>The length of the state before a tree: version, tree flag, the two parameter sets, the next index, the identifier and the seed.</summary>
    private static int FieldsLength(int seedLength) => 2 + 12 + LmsLayout.IdentifierLength + seedLength;

    /// <summary>
    /// Writes the state of the key: the parameters, the identifier, the seed (secret!), the next index, optionally
    /// the tree, which makes <see cref="ImportState"/> fast, and a checksum. Returns the number of bytes written.
    /// </summary>
    /// <remarks>
    /// With the tree, its SHA-256 stands before it and the checksum covers that digest, not the tree. The key keeps the
    /// digest, so an export copies the tree and does not hash it.
    /// </remarks>
    public int ExportState(Span<byte> state, bool includeTree = false)
    {
        int length = StateLength(includeTree), covered = FieldsLength(_seed.Length);
        if (state.Length < length) throw new ArgumentException($"The state buffer needs {length} bytes.", nameof(state));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            state[0] = LmsState.Version;
            state[1] = includeTree ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32BigEndian(state[2..], Parameters.TypeCode);
            BinaryPrimitives.WriteUInt32BigEndian(state[6..], OtsParameters.TypeCode);
            BinaryPrimitives.WriteUInt32BigEndian(state[10..], _next);
            _identifier.CopyTo(state[14..]);
            _seed.CopyTo(state[(14 + LmsLayout.IdentifierLength)..]);
            if (includeTree)
            {
                _tree.Digest.CopyTo(state[covered..]);
                covered += LmsState.DigestLength;
                _tree.Export(state[covered..]);
            }
        }
        LmsState.Seal(state[..length], covered);
        return length;
    }

    /// <summary>Returns the state as a new array; see <see cref="ExportState(Span{byte}, bool)"/>.</summary>
    public byte[] ExportState(bool includeTree = false)
    {
        byte[] state = new byte[StateLength(includeTree)];
        ExportState(state, includeTree);
        return state;
    }

    /// <summary>
    /// Restores a key from <see cref="ExportState(Span{byte}, bool)"/> output. Without the tree the tree is computed again
    /// (the cost of key generation). A tree in the state is not computed again.
    /// </summary>
    /// <remarks>The checksum and, for a state with a tree, the digest of the tree are checked before the state is used.</remarks>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    /// <exception cref="ArgumentException">The format or a parameter set is unknown, or the state is damaged.</exception>
    public static LmsPrivateKey ImportState(ReadOnlySpan<byte> state, int maxDegreeOfParallelism = 1)
    {
        if (state.Length < 14 || state[0] != LmsState.Version || state[1] > 1) throw new ArgumentException("Unknown state format.", nameof(state));
        if (!LmsParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(state[2..]), out LmsParameters? lms) ||
            !LmotsParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(state[6..]), out LmotsParameters? ots) || lms.M != ots.N)
            throw new ArgumentException("Unknown parameter set in the state.", nameof(state));
        bool hasTree = state[1] == 1;
        uint next = BinaryPrimitives.ReadUInt32BigEndian(state[10..]);
        int fields = FieldsLength(ots.N), covered = fields + (hasTree ? LmsState.DigestLength : 0);
        int treeLength = hasTree ? LmsTree.ExportedBytes(lms.M, lms.Height) : 0;
        if (state.Length != covered + treeLength + LmsState.DigestLength || !LmsState.IsSealed(state, covered) || next > 1u << lms.Height)
            throw new ArgumentException("The state is damaged.", nameof(state));
        ReadOnlySpan<byte> treeNodes = state.Slice(covered, treeLength);
        byte[] treeDigest = hasTree ? SHA256.HashData(treeNodes) : [];
        if (!state[fields..covered].SequenceEqual(treeDigest)) throw new ArgumentException("The state is damaged.", nameof(state));
        byte[] identifier = state.Slice(14, LmsLayout.IdentifierLength).ToArray();
        byte[] seed = state.Slice(14 + LmsLayout.IdentifierLength, ots.N).ToArray();
        LmsTree tree = hasTree
            ? LmsTree.Import(lms.M, lms.Height, treeNodes, treeDigest)
            : LmsTree.Build(new LmsKeyMaterial(lms, ots, identifier, seed), maxDegreeOfParallelism);
        return new LmsPrivateKey(lms, ots, seed, identifier, next, tree, maxDegreeOfParallelism);
    }

    /// <summary>Clears the seed. The key cannot sign afterwards.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            CryptographicOperations.ZeroMemory(_seed);
        }
    }
}

/// <summary>The frame of an exported LMS or HSS state: a version byte in front and a checksum at the end.</summary>
internal static class LmsState
{
    internal const byte Version = 2;

    /// <summary>The length of the checksum and of the digest of a tree: both are SHA-256.</summary>
    internal const int DigestLength = 32;

    /// <summary>Writes the checksum, the SHA-256 of the first <paramref name="covered"/> bytes, into the last bytes of a state.</summary>
    internal static void Seal(Span<byte> state, int covered) => SHA256.HashData(state[..covered], state[^DigestLength..]);

    /// <summary>Whether the last bytes of a state are the checksum that <see cref="Seal"/> writes.</summary>
    internal static bool IsSealed(ReadOnlySpan<byte> state, int covered)
    {
        Span<byte> checksum = stackalloc byte[DigestLength];
        SHA256.HashData(state[..covered], checksum);
        return checksum.SequenceEqual(state[^DigestLength..]);
    }
}
