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
    internal LeanSigSubTree LeftBottomTree;
    internal LeanSigSubTree RightBottomTree;
    private bool _disposed;

    /// <summary>The first epoch the key can sign for.</summary>
    public ulong ActivationEpoch { get; }

    /// <summary>The number of epochs the key can sign for, from <see cref="ActivationEpoch"/>.</summary>
    public ulong ActiveEpochs { get; }

    /// <summary>The bottom tree of the left half of the prepared interval.</summary>
    public ulong LeftBottomTreeIndex { get; internal set; }

    internal LeanSigSecretKey(LeanSigParameters parameters, byte[] prfKey, uint[] parameter, ulong activationEpoch, ulong activeEpochs,
        LeanSigSubTree topTree, ulong leftBottomTreeIndex, LeanSigSubTree left, LeanSigSubTree right)
    {
        Parameters = parameters;
        PrfKey = prfKey;
        Parameter = parameter;
        ActivationEpoch = activationEpoch;
        ActiveEpochs = activeEpochs;
        TopTree = topTree;
        LeftBottomTreeIndex = leftBottomTreeIndex;
        LeftBottomTree = left;
        RightBottomTree = right;
    }

    /// <summary>The epochs the key can sign for: [start, end).</summary>
    public (ulong Start, ulong End) ActivationInterval => (ActivationEpoch, ActivationEpoch + ActiveEpochs);

    /// <summary>The epochs of the two prepared bottom trees, which can be signed without rebuilding: [start, end).</summary>
    public (ulong Start, ulong End) PreparedInterval
    {
        get
        {
            ulong w = (ulong)Parameters.LeavesPerBottomTree, start = LeftBottomTreeIndex * w;
            return (start, start + 2 * w);
        }
    }

    /// <summary>The public key that belongs to this secret key.</summary>
    public LeanSigPublicKey PublicKey => new(Parameters, TopTree.Root, Parameter);

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>
    /// Slides the prepared interval one bottom tree forward (advance_preparation): builds the next bottom tree from
    /// the PRF key. Does nothing when the next interval would leave the activation interval.
    /// </summary>
    /// <param name="maxDegreeOfParallelism">The number of threads to use; zero or less means all processors. The result does not depend on it.</param>
    public void AdvancePreparation(int maxDegreeOfParallelism = 1)
    {
        ThrowIfDisposed();
        ulong w = (ulong)Parameters.LeavesPerBottomTree;
        if ((LeftBottomTreeIndex + 3) * w > ActivationEpoch + ActiveEpochs) return;
        LeanSigSubTree next = LeanSigScheme.BuildBottomTree(new LeanSigHasher(Parameters, Parameter), PrfKey, LeftBottomTreeIndex + 2, LeanSigScheme.Threads(maxDegreeOfParallelism));
        LeftBottomTree = RightBottomTree;
        RightBottomTree = next;
        LeftBottomTreeIndex++;
    }

    /// <summary>
    /// The SSZ encoding: prf_key (32), parameter (20), activation_slot (8), num_active_slots (8), offset of the top
    /// tree, left_bottom_tree_index (8), offsets of the two bottom trees, then the three trees.
    /// </summary>
    public byte[] ToBytes()
    {
        ThrowIfDisposed();
        const int fixedPart = 32 + 20 + 8 + 8 + 4 + 8 + 4 + 4;
        int top = TopTree.SerializedLength, left = LeftBottomTree.SerializedLength, right = RightBottomTree.SerializedLength;
        byte[] bytes = new byte[fixedPart + top + left + right];
        Span<byte> s = bytes;
        PrfKey.CopyTo(s);
        LeanSigCodec.WriteElements(Parameter, s[32..]);
        BinaryPrimitives.WriteUInt64LittleEndian(s[52..], ActivationEpoch);
        BinaryPrimitives.WriteUInt64LittleEndian(s[60..], ActiveEpochs);
        BinaryPrimitives.WriteUInt32LittleEndian(s[68..], fixedPart);
        BinaryPrimitives.WriteUInt64LittleEndian(s[72..], LeftBottomTreeIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(s[80..], (uint)(fixedPart + top));
        BinaryPrimitives.WriteUInt32LittleEndian(s[84..], (uint)(fixedPart + top + left));
        TopTree.Write(s[fixedPart..]);
        LeftBottomTree.Write(s[(fixedPart + top)..]);
        RightBottomTree.Write(s[(fixedPart + top + left)..]);
        return bytes;
    }

    /// <summary>
    /// Decodes a secret key; null when the bytes are not a valid encoding or the trees do not have the shapes that
    /// key generation gives them (signing relies on those shapes).
    /// </summary>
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
        if (leftIndex < activation / w || (leftIndex + 2) * w > activation + active) return null;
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

    /// <summary>Clears the PRF key.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        Array.Clear(PrfKey);
        _disposed = true;
    }
}
