// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>A leanSig public key (PublicKey of containers.py): the Merkle root and the public parameter.</summary>
public sealed class LeanSigPublicKey
{
    /// <summary>The configuration of the key.</summary>
    public LeanSigParameters Parameters { get; }

    internal readonly uint[] Root;
    internal readonly uint[] Parameter;

    internal LeanSigPublicKey(LeanSigParameters parameters, ReadOnlySpan<uint> root, ReadOnlySpan<uint> parameter)
    {
        Parameters = parameters;
        Root = root[..parameters.HashLength].ToArray();
        Parameter = parameter[..parameters.ParameterLength].ToArray();
    }

    /// <summary>The SSZ encoding: root (8 elements) then parameter (5 elements), each element four bytes little-endian.</summary>
    public byte[] ToBytes()
    {
        byte[] bytes = new byte[Parameters.PublicKeyLength];
        LeanSigCodec.WriteElements(Root, bytes);
        LeanSigCodec.WriteElements(Parameter, bytes.AsSpan(4 * Root.Length));
        return bytes;
    }

    /// <summary>Decodes a public key; null when the length is wrong or an element is not below p.</summary>
    public static LeanSigPublicKey? FromBytes(LeanSigParameters parameters, ReadOnlySpan<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (bytes.Length != parameters.PublicKeyLength) return null;
        Span<uint> values = stackalloc uint[parameters.HashLength + parameters.ParameterLength];
        if (!LeanSigCodec.ReadElements(bytes, values)) return null;
        return new LeanSigPublicKey(parameters, values[..parameters.HashLength], values[parameters.HashLength..]);
    }
}

/// <summary>
/// A leanSig signature (Signature of containers.py): the authentication path, the randomness rho, and the
/// released chain values.
/// </summary>
public sealed class LeanSigSignature
{
    /// <summary>The configuration of the signature.</summary>
    public LeanSigParameters Parameters { get; }

    /// <summary>LogLifetime siblings of eight elements, from the leaf upward.</summary>
    internal readonly uint[] Path;

    internal readonly uint[] Rho;

    /// <summary>Dimension digests of eight elements.</summary>
    internal readonly uint[] Hashes;

    internal LeanSigSignature(LeanSigParameters parameters, uint[] path, uint[] rho, uint[] hashes)
    {
        Parameters = parameters;
        Path = path;
        Rho = rho;
        Hashes = hashes;
    }

    /// <summary>
    /// The SSZ encoding: offset of the path (4), rho (28), offset of the hashes (4), then the path container
    /// (offset 4 and the siblings), then the hashes.
    /// </summary>
    public byte[] ToBytes()
    {
        LeanSigParameters c = Parameters;
        byte[] bytes = new byte[c.SignatureLength];
        int fixedPart = 4 + 4 * c.RandomnessLength + 4;
        int pathLength = 4 + 4 * Path.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)fixedPart);
        LeanSigCodec.WriteElements(Rho, bytes.AsSpan(4));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4 + 4 * c.RandomnessLength), (uint)(fixedPart + pathLength));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(fixedPart), 4);
        LeanSigCodec.WriteElements(Path, bytes.AsSpan(fixedPart + 4));
        LeanSigCodec.WriteElements(Hashes, bytes.AsSpan(fixedPart + pathLength));
        return bytes;
    }

    /// <summary>
    /// Decodes a signature; null unless the bytes are the SSZ encoding with exactly LogLifetime siblings and
    /// Dimension hashes (the only lengths the specification accepts) and every element is below p.
    /// </summary>
    public static LeanSigSignature? FromBytes(LeanSigParameters parameters, ReadOnlySpan<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        LeanSigParameters c = parameters;
        if (bytes.Length != c.SignatureLength) return null;
        uint[] rho = new uint[c.RandomnessLength], path = new uint[c.LogLifetime * c.HashLength], hashes = new uint[c.Dimension * c.HashLength];
        return TryRead(c, bytes, path, rho, hashes) ? new LeanSigSignature(c, path, rho, hashes) : null;
    }

    /// <summary>Decodes a signature into spans (canonical elements); false where <see cref="FromBytes"/> gives null.</summary>
    internal static bool TryRead(LeanSigParameters c, ReadOnlySpan<byte> bytes, Span<uint> path, Span<uint> rho, Span<uint> hashes)
    {
        if (bytes.Length != c.SignatureLength) return false;
        int fixedPart = 4 + 4 * c.RandomnessLength + 4;
        int pathLength = 4 + 4 * c.LogLifetime * c.HashLength;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes) != fixedPart) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[(4 + 4 * c.RandomnessLength)..]) != fixedPart + pathLength) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes[fixedPart..]) != 4) return false;
        return LeanSigCodec.ReadElements(bytes[4..], rho[..c.RandomnessLength])
            & LeanSigCodec.ReadElements(bytes[(fixedPart + 4)..], path[..(c.LogLifetime * c.HashLength)])
            & LeanSigCodec.ReadElements(bytes[(fixedPart + pathLength)..], hashes[..(c.Dimension * c.HashLength)]);
    }
}

/// <summary>
/// A leanSig secret key (SecretKey of containers.py): the PRF key, the parameter, the activation interval, the
/// top tree, and the two prepared bottom trees. Dispose clears the PRF key.
/// </summary>
public sealed class LeanSigSecretKey : IDisposable
{
    /// <summary>The configuration of the key.</summary>
    public LeanSigParameters Parameters { get; }

    internal readonly byte[] PrfKey;
    internal readonly uint[] Parameter;
    internal readonly LeanSigSubTree TopTree;
    private readonly Lock _advancing = new();
    private volatile PreparedTrees _prepared;

    /// <summary>Held for reading while the PRF key is in use, and for writing while it is cleared.</summary>
    private readonly ReaderWriterLockSlim _secrets = new();
    private bool _disposed;

    /// <summary>The first epoch the key can sign for.</summary>
    public ulong ActivationEpoch { get; }

    /// <summary>The number of epochs the key can sign for, from <see cref="ActivationEpoch"/>.</summary>
    public ulong ActiveEpochs { get; }

    /// <summary>The bottom tree of the left half of the prepared interval.</summary>
    public ulong LeftBottomTreeIndex => _prepared.LeftIndex;

    /// <summary>The two prepared bottom trees. Read it once per operation: <see cref="AdvancePreparation"/> replaces it.</summary>
    internal PreparedTrees Prepared => _prepared;

    internal LeanSigSecretKey(LeanSigParameters parameters, byte[] prfKey, uint[] parameter, ulong activationEpoch, ulong activeEpochs,
        LeanSigSubTree topTree, ulong leftBottomTreeIndex, LeanSigSubTree left, LeanSigSubTree right)
    {
        Parameters = parameters;
        PrfKey = prfKey;
        Parameter = parameter;
        ActivationEpoch = activationEpoch;
        ActiveEpochs = activeEpochs;
        TopTree = topTree;
        _prepared = new PreparedTrees(leftBottomTreeIndex, left, right);
    }

    /// <summary>The epochs the key can sign for: [start, end).</summary>
    public (ulong Start, ulong End) ActivationInterval => (ActivationEpoch, ActivationEpoch + ActiveEpochs);

    /// <summary>The epochs of the two prepared bottom trees, which can be signed without rebuilding: [start, end).</summary>
    public (ulong Start, ulong End) PreparedInterval => _prepared.Interval(Parameters);

    /// <summary>The public key that belongs to this secret key.</summary>
    public LeanSigPublicKey PublicKey => new(Parameters, TopTree.Root, Parameter);

    /// <summary>Keeps <see cref="Dispose"/> from clearing the PRF key until <see cref="EndUse"/>.</summary>
    /// <exception cref="ObjectDisposedException">The key is disposed; there is no use to end.</exception>
    internal void BeginUse()
    {
        _secrets.EnterReadLock();
        if (_disposed) _secrets.ExitReadLock();
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    internal void EndUse() => _secrets.ExitReadLock();

    /// <summary>
    /// Slides the prepared interval one bottom tree forward (advance_preparation): builds the next bottom tree from
    /// the PRF key. Does nothing when the next interval would leave the activation interval.
    /// </summary>
    /// <remarks>Other threads can sign meanwhile. They use the previous interval until the new tree is complete.</remarks>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors. The result does not depend on it.</param>
    public void AdvancePreparation(int maxDegreeOfParallelism = 1)
    {
        lock (_advancing)
        {
            BeginUse();
            try
            {
                PreparedTrees current = _prepared;
                if ((current.LeftIndex + 3) * (ulong)Parameters.LeavesPerBottomTree > ActivationEpoch + ActiveEpochs) return;
                LeanSigSubTree next = LeanSigScheme.BuildBottomTree(new LeanSigHasher(Parameters, Parameter), PrfKey, current.LeftIndex + 2, LeanSigScheme.Threads(maxDegreeOfParallelism));
                _prepared = new PreparedTrees(current.LeftIndex + 1, current.Right, next);
            }
            finally
            {
                EndUse();
            }
        }
    }

    /// <summary>
    /// The SSZ encoding: prf_key (32), parameter (20), activation_slot (8), num_active_slots (8), offset of the top
    /// tree, left_bottom_tree_index (8), offsets of the two bottom trees, then the three trees.
    /// </summary>
    public byte[] ToBytes()
    {
        const int fixedPart = 32 + 20 + 8 + 8 + 4 + 8 + 4 + 4;
        PreparedTrees prepared = _prepared;
        int top = TopTree.SerializedLength, left = prepared.Left.SerializedLength, right = prepared.Right.SerializedLength;
        byte[] bytes = new byte[fixedPart + top + left + right];
        Span<byte> s = bytes;
        BeginUse();
        PrfKey.CopyTo(s);
        EndUse();
        LeanSigCodec.WriteElements(Parameter, s[32..]);
        BinaryPrimitives.WriteUInt64LittleEndian(s[52..], ActivationEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(s[60..], ActiveEpochs);
        BinaryPrimitives.WriteUInt32LittleEndian(s[68..], fixedPart);
        BinaryPrimitives.WriteUInt64LittleEndian(s[72..], prepared.LeftIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(s[80..], (uint)(fixedPart + top));
        BinaryPrimitives.WriteUInt32LittleEndian(s[84..], (uint)(fixedPart + top + left));
        TopTree.Write(s[fixedPart..]);
        prepared.Left.Write(s[(fixedPart + top)..]);
        prepared.Right.Write(s[(fixedPart + top + left)..]);
        return bytes;
    }

    /// <summary>
    /// Decodes a secret key; null when the bytes are not a valid encoding or the trees do not have the shapes that
    /// key generation gives them (signing relies on those shapes).
    /// </summary>
    /// <remarks>
    /// Only the shapes are checked. The PRF key, the parameter and the tree nodes are taken as they are, so a key that
    /// changed in storage can decode and then sign signatures that do not verify.
    /// </remarks>
    public static LeanSigSecretKey? FromBytes(LeanSigParameters parameters, ReadOnlySpan<byte> bytes)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        LeanSigParameters c = parameters;
        const int fixedPart = 88;
        if (bytes.Length < fixedPart) return null;
        uint[] parameter = new uint[c.ParameterLength];
        if (!LeanSigCodec.ReadElements(bytes[32..], parameter)) return null;
        ulong activation = BinaryPrimitives.ReadUInt64LittleEndian(bytes[52..]);
        ulong active = BinaryPrimitives.ReadUInt64LittleEndian(bytes[60..]);
        uint topOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[68..]);
        ulong leftIndex = BinaryPrimitives.ReadUInt64LittleEndian(bytes[72..]);
        uint leftOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[80..]);
        uint rightOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[84..]);
        if (topOffset != fixedPart || leftOffset < topOffset || rightOffset < leftOffset || rightOffset > bytes.Length) return null;
        LeanSigSubTree? top = LeanSigSubTree.Read(bytes[(int)topOffset..(int)leftOffset], c);
        LeanSigSubTree? left = LeanSigSubTree.Read(bytes[(int)leftOffset..(int)rightOffset], c);
        LeanSigSubTree? right = LeanSigSubTree.Read(bytes[(int)rightOffset..], c);
        if (top is null || left is null || right is null) return null;

        ulong w = (ulong)c.LeavesPerBottomTree, half = (ulong)(c.LogLifetime / 2);
        if (activation % w != 0 || active % w != 0 || active < 2 * w || active > c.Lifetime || activation > c.Lifetime - active) return null;
        // Compared in bottom trees: the product (leftIndex + 2) * w wraps for an index near 2^64 / w.
        if (leftIndex < activation / w || leftIndex > (activation + active) / w - 2) return null;
        if (top.Depth != (ulong)c.LogLifetime || top.LowestLayer != half || top.Layers.Length != (int)half + 1) return null;
        foreach (LeanSigLayer layer in top.Layers) if (layer.Count == 0) return null;
        if (top.Layers[0].StartIndex > activation / w || top.Layers[0].StartIndex + (ulong)top.Layers[0].Count < (activation + active) / w) return null;
        if (!IsBottomTree(left, c, leftIndex) || !IsBottomTree(right, c, leftIndex + 1)) return null;
        return new LeanSigSecretKey(c, bytes[..32].ToArray(), parameter, activation, active, top, leftIndex, left, right);
    }

    private static bool IsBottomTree(LeanSigSubTree tree, LeanSigParameters c, ulong index)
    {
        int half = c.LogLifetime / 2;
        if (tree.Depth != (ulong)c.LogLifetime || tree.LowestLayer != 0 || tree.Layers.Length != half + 1) return false;
        for (int level = 0; level < half; level++)
        {
            LeanSigLayer layer = tree.Layers[level];
            if (layer.StartIndex != (index << half) >> level || layer.Count != c.LeavesPerBottomTree >> level) return false;
        }
        return tree.Layers[half].StartIndex == index && tree.Layers[half].Count == 1;
    }

    /// <summary>Two neighbouring bottom trees, the left one with index <paramref name="LeftIndex"/>.</summary>
    internal sealed record PreparedTrees(ulong LeftIndex, LeanSigSubTree Left, LeanSigSubTree Right)
    {
        internal (ulong Start, ulong End) Interval(LeanSigParameters parameters)
        {
            ulong w = (ulong)parameters.LeavesPerBottomTree, start = LeftIndex * w;
            return (start, start + 2 * w);
        }
    }

    /// <summary>Clears the PRF key once no other thread uses it.</summary>
    public void Dispose()
    {
        _secrets.EnterWriteLock();
        _disposed = true;
        Array.Clear(PrfKey);
        _secrets.ExitWriteLock();
    }
}
