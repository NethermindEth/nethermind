// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;

namespace Nethermind.PQ.Xmss;

/// <summary>
/// A stateful XMSS private key (RFC 8391 section 4.1) for XMSS-SHA2_h_256: the seeds SK_SEED, SK_PRF and PUB_SEED, the
/// index of the next signature, and the complete Merkle tree, so that signing computes one WOTS+ signature and reads
/// the authentication path. The WOTS+ secrets are PRF_keygen(SK_SEED, PUB_SEED || ADRS) as in the XMSS reference
/// implementation and NIST SP 800-208.
/// </summary>
/// <remarks>
/// <see cref="Sign"/> takes the index before it computes anything, so a failure never leads to a second use of an
/// index; persist <see cref="ExportState"/> after every signature and before it is released. Signing is serialised by
/// a lock that does not cover the caller's storage: threads that share the key have to sign, export and store as one
/// step, or one of them can replace a newer stored state with an older one. The state is in the layout of the
/// reference implementation with the OID in front: OID, index, SK_SEED, SK_PRF, root, PUB_SEED.
/// </remarks>
public sealed class XmssPrivateKey : IDisposable
{
    private readonly XmssCore _core;
    private readonly byte[] _publicKey = new byte[XmssLayout.PublicKeyLength];

    private XmssPrivateKey(XmssParameters parameters, XmssCore core)
    {
        Parameters = parameters;
        _core = core;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(_publicKey, parameters.Oid);
        core.Root.CopyTo(_publicKey.AsSpan(4));
        core.PublicSeed.CopyTo(_publicKey.AsSpan(4 + XmssLayout.N));
    }

    internal XmssCore Core => _core;

    /// <summary>The parameter set.</summary>
    public XmssParameters Parameters { get; }

    /// <summary>The public key: OID, root, PUB_SEED (68 bytes).</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The length of the signatures of this key.</summary>
    public int SignatureLength => Parameters.SignatureLength;

    /// <summary>The number of threads that later tree builds of this key use; zero or less means all processors.</summary>
    public int MaxDegreeOfParallelism { get => _core.MaxDegreeOfParallelism; set => _core.MaxDegreeOfParallelism = value; }

    /// <summary>The index of the next signature.</summary>
    public uint NextIndex => (uint)_core.NextIndex;

    /// <summary>The number of signatures that this key can still make.</summary>
    public ulong RemainingSignatures => _core.RemainingSignatures;

    /// <summary>Generates a key with random seeds.</summary>
    /// <param name="parameters">The parameter set.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static XmssPrivateKey Generate(XmssParameters parameters, int maxDegreeOfParallelism = 1)
    {
        byte[] seeds = RandomNumberGenerator.GetBytes(3 * XmssLayout.N);
        try { return FromSeedAndIndex(parameters, seeds.AsSpan(0, 32), seeds.AsSpan(32, 32), seeds.AsSpan(64, 32), 0, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seeds); }
    }

    /// <summary>Builds the key of three 32-byte seeds, before its first signature.</summary>
    /// <remarks>
    /// The WOTS+ secrets depend on the seeds and the address of the one-time key, not on the parameter set. Seeds that
    /// already made a key must not be used with another parameter set: the two keys would sign with the same one-time
    /// keys.
    /// The method takes no number, so that an index passed to it does not compile; <see cref="FromSeedAndIndex"/>
    /// with index 0 builds the tree on several threads.
    /// </remarks>
    public static XmssPrivateKey FromSeed(XmssParameters parameters, ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> publicSeed) =>
        FromSeedAndIndex(parameters, skSeed, skPrf, publicSeed, 0);

    /// <summary>
    /// Builds the key of three 32-byte seeds whose next signature uses index <paramref name="nextIndex"/>, for a caller
    /// that stores the seeds and the index rather than <see cref="ExportState(Span{byte})"/> output.
    /// </summary>
    /// <param name="nextIndex">The first index that no released signature has used.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static XmssPrivateKey FromSeedAndIndex(XmssParameters parameters, ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> publicSeed, uint nextIndex, int maxDegreeOfParallelism = 1)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return new XmssPrivateKey(parameters, XmssCore.Create(parameters.Shape, skSeed, skPrf, publicSeed, nextIndex, maxDegreeOfParallelism));
    }

    /// <summary>Signs a message with the next index and returns the signature length.</summary>
    /// <exception cref="ArgumentException">The signature buffer is too short or overlaps the message.</exception>
    /// <exception cref="InvalidOperationException">All one-time keys are used.</exception>
    public int Sign(ReadOnlySpan<byte> message, Span<byte> signature) => _core.Sign(message, signature);

    /// <summary>The length of <see cref="ExportState(Span{byte})"/> output.</summary>
    public int StateLength => _core.StateLength;

    /// <summary>Writes the state (secret!): OID, index, SK_SEED, SK_PRF, root, PUB_SEED. Returns the number of bytes.</summary>
    public int ExportState(Span<byte> state) => _core.ExportState(state);

    /// <summary>Returns the state as a new array.</summary>
    public byte[] ExportState()
    {
        byte[] state = new byte[StateLength];
        ExportState(state);
        return state;
    }

    /// <summary>
    /// Restores a key from state. The tree is computed again (the cost of key generation) and the root in the state is checked.
    /// </summary>
    /// <remarks>
    /// The root depends on SK_SEED and PUB_SEED only. SK_PRF and the index are taken as they are, so the caller has to
    /// keep the stored state intact.
    /// </remarks>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static XmssPrivateKey ImportState(ReadOnlySpan<byte> state, int maxDegreeOfParallelism = 1)
    {
        if (state.Length < 4 || !XmssParameters.TryGet(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(state), out XmssParameters? parameters))
            throw new ArgumentException("Unknown parameter set in the state.", nameof(state));
        return new XmssPrivateKey(parameters, XmssCore.ImportState(parameters.Shape, state, maxDegreeOfParallelism));
    }

    /// <summary>Clears the seeds. The key cannot sign afterwards.</summary>
    public void Dispose() => _core.Dispose();
}

/// <summary>
/// A stateful XMSS^MT private key (RFC 8391 section 4.2) for XMSSMT-SHA2_h/d_256: d layers of trees. The key holds the
/// current tree of every layer completely (at most 64 MiB for a tree of height 20, which the sets 40/2 and 60/3 use)
/// and the signatures that tie the layers together; when the index crosses into a new tree, the trees of the layers whose
/// address changed are built again by the next signature. That is a pause of the size of one key generation of that
/// many trees (milliseconds for 60/12, about a second for 60/6, as long as a XMSS-SHA2_20_256 key generation per
/// layer for 40/2 and 60/3). The derivation and the state layout are those of <see cref="XmssPrivateKey"/>.
/// </summary>
/// <remarks>
/// The state of the sets with h = 40 has six index bytes where the reference implementation has five: the index of a
/// used-up key, 2^40, needs the sixth. Signing is serialised by a lock that does not cover the caller's storage:
/// threads that share the key have to sign, export and store as one step, or one of them can replace a newer stored
/// state with an older one.
/// </remarks>
public sealed class XmssMtPrivateKey : IDisposable
{
    private readonly XmssCore _core;
    private readonly byte[] _publicKey = new byte[XmssLayout.PublicKeyLength];

    private XmssMtPrivateKey(XmssMtParameters parameters, XmssCore core)
    {
        Parameters = parameters;
        _core = core;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(_publicKey, parameters.Oid);
        core.Root.CopyTo(_publicKey.AsSpan(4));
        core.PublicSeed.CopyTo(_publicKey.AsSpan(4 + XmssLayout.N));
    }

    internal XmssCore Core => _core;

    /// <summary>The parameter set.</summary>
    public XmssMtParameters Parameters { get; }

    /// <summary>The public key: OID, root, PUB_SEED (68 bytes).</summary>
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    /// <summary>The length of the signatures of this key.</summary>
    public int SignatureLength => Parameters.SignatureLength;

    /// <summary>The number of threads that later tree builds of this key use; zero or less means all processors.</summary>
    public int MaxDegreeOfParallelism { get => _core.MaxDegreeOfParallelism; set => _core.MaxDegreeOfParallelism = value; }

    /// <summary>The index of the next signature.</summary>
    public ulong NextIndex => _core.NextIndex;

    /// <summary>The number of signatures that this key can still make.</summary>
    public ulong RemainingSignatures => _core.RemainingSignatures;

    /// <summary>Generates a key with random seeds.</summary>
    /// <param name="parameters">The parameter set.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static XmssMtPrivateKey Generate(XmssMtParameters parameters, int maxDegreeOfParallelism = 1)
    {
        byte[] seeds = RandomNumberGenerator.GetBytes(3 * XmssLayout.N);
        try { return FromSeedAndIndex(parameters, seeds.AsSpan(0, 32), seeds.AsSpan(32, 32), seeds.AsSpan(64, 32), 0, maxDegreeOfParallelism); }
        finally { CryptographicOperations.ZeroMemory(seeds); }
    }

    /// <summary>Builds the key of three 32-byte seeds, before its first signature.</summary>
    /// <remarks>
    /// The WOTS+ secrets depend on the seeds and the address of the one-time key, not on the parameter set. Seeds that
    /// already made a key must not be used with another parameter set: the two keys would sign with the same one-time
    /// keys.
    /// The method takes no number, so that an index passed to it does not compile; <see cref="FromSeedAndIndex"/>
    /// with index 0 builds the trees on several threads.
    /// </remarks>
    public static XmssMtPrivateKey FromSeed(XmssMtParameters parameters, ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> publicSeed) =>
        FromSeedAndIndex(parameters, skSeed, skPrf, publicSeed, 0);

    /// <summary>
    /// Builds the key of three 32-byte seeds whose next signature uses index <paramref name="nextIndex"/>, for a caller
    /// that stores the seeds and the index rather than <see cref="ExportState(Span{byte})"/> output.
    /// </summary>
    /// <param name="nextIndex">The first index that no released signature has used.</param>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static XmssMtPrivateKey FromSeedAndIndex(XmssMtParameters parameters, ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> publicSeed, ulong nextIndex, int maxDegreeOfParallelism = 1)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return new XmssMtPrivateKey(parameters, XmssCore.Create(parameters.Shape, skSeed, skPrf, publicSeed, nextIndex, maxDegreeOfParallelism));
    }

    /// <summary>Signs a message with the next index and returns the signature length.</summary>
    /// <exception cref="ArgumentException">The signature buffer is too short or overlaps the message.</exception>
    /// <exception cref="InvalidOperationException">All one-time keys are used.</exception>
    public int Sign(ReadOnlySpan<byte> message, Span<byte> signature) => _core.Sign(message, signature);

    /// <summary>The length of <see cref="ExportState(Span{byte})"/> output.</summary>
    public int StateLength => _core.StateLength;

    /// <summary>Writes the state (secret!): OID, index, SK_SEED, SK_PRF, root, PUB_SEED. Returns the number of bytes.</summary>
    public int ExportState(Span<byte> state) => _core.ExportState(state);

    /// <summary>Returns the state as a new array.</summary>
    public byte[] ExportState()
    {
        byte[] state = new byte[StateLength];
        ExportState(state);
        return state;
    }

    /// <summary>
    /// Restores a key from state. The current tree of every layer is computed again and the root in the state is checked.
    /// </summary>
    /// <remarks>
    /// The root depends on SK_SEED and PUB_SEED only. SK_PRF and the index are taken as they are, so the caller has to
    /// keep the stored state intact.
    /// </remarks>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors.</param>
    public static XmssMtPrivateKey ImportState(ReadOnlySpan<byte> state, int maxDegreeOfParallelism = 1)
    {
        if (state.Length < 4 || !XmssMtParameters.TryGet(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(state), out XmssMtParameters? parameters))
            throw new ArgumentException("Unknown parameter set in the state.", nameof(state));
        return new XmssMtPrivateKey(parameters, XmssCore.ImportState(parameters.Shape, state, maxDegreeOfParallelism));
    }

    /// <summary>Clears the seeds. The key cannot sign afterwards.</summary>
    public void Dispose() => _core.Dispose();
}
