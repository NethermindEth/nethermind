// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nethermind.PQ.Xmss;

/// <summary>
/// The stateful key of XMSS (one layer) and XMSS^MT (d layers), RFC 8391 sections 4.1 and 4.2. It holds the three seeds,
/// the index of the next signature and, per layer, the complete current tree; for layers above the lowest it also holds
/// the signature of the root below it, which stays valid as long as the tree below is the same. When the index
/// crosses into a new tree the trees of the layers whose address changed are built again (the cost of that many trees
/// of key generation) and the cached signatures are renewed; this happens when the next signature is made, not when
/// the last one of a tree is.
/// </summary>
/// <remarks>
/// The WOTS+ secrets are PRF_keygen(SK_SEED, PUB_SEED || ADRS) as in the XMSS reference implementation and
/// NIST SP 800-208; the randomisation is R = PRF(SK_PRF, toByte(idx, 32)).
/// </remarks>
internal sealed class XmssCore : IDisposable
{
    private readonly object _sync = new();
    private readonly XmssShape _shape;
    private readonly byte[] _skSeed, _skPrf, _publicSeed, _root = new byte[XmssLayout.N];
    private readonly XmssHasher _hasher;
    private readonly XmssTree?[] _trees;
    private readonly ulong[] _treeAddresses;
    /// <summary>
    /// Per layer above 0: the WOTS+ signature and authentication path of this layer that sign the root of the layer below;
    /// null while that root is not signed.
    /// </summary>
    private readonly byte[]?[] _elements;
    private ulong _next;
    private bool _disposed;

    private XmssCore(XmssShape shape, byte[] skSeed, byte[] skPrf, byte[] publicSeed, int maxDegreeOfParallelism)
    {
        _shape = shape;
        _skSeed = skSeed; _skPrf = skPrf; _publicSeed = publicSeed;
        _hasher = new XmssHasher(skSeed, publicSeed);
        _trees = new XmssTree?[shape.Layers];
        _treeAddresses = new ulong[shape.Layers];
        _elements = new byte[]?[shape.Layers];
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
    }

    internal XmssShape Shape => _shape;
    internal int MaxDegreeOfParallelism { get; set; }
    internal ReadOnlySpan<byte> Root => _root;
    internal ReadOnlySpan<byte> PublicSeed => _publicSeed;
    internal ulong NextIndex { get { lock (_sync) return _next; } }
    internal ulong RemainingSignatures { get { lock (_sync) return _shape.SignatureCount - _next; } }

    /// <summary>Builds the key of the three seeds (n bytes each) whose next signature has index <paramref name="nextIndex"/>.</summary>
    internal static XmssCore Create(XmssShape shape, ReadOnlySpan<byte> skSeed, ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> publicSeed, ulong nextIndex, int maxDegreeOfParallelism, ReadOnlySpan<byte> expectedRoot = default)
    {
        if (skSeed.Length != XmssLayout.N) throw new ArgumentException("SK_SEED must have 32 bytes.", nameof(skSeed));
        if (skPrf.Length != XmssLayout.N) throw new ArgumentException("SK_PRF must have 32 bytes.", nameof(skPrf));
        if (publicSeed.Length != XmssLayout.N) throw new ArgumentException("PUB_SEED must have 32 bytes.", nameof(publicSeed));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nextIndex, shape.SignatureCount);
        XmssCore core = new(shape, skSeed.ToArray(), skPrf.ToArray(), publicSeed.ToArray(), maxDegreeOfParallelism);
        try
        {
            core._next = nextIndex;
            core.Prepare(Math.Min(nextIndex, shape.SignatureCount - 1));
            core._trees[shape.Layers - 1]!.RootBytes(core._root);
            if (!expectedRoot.IsEmpty && !expectedRoot.SequenceEqual(core._root))
                throw new ArgumentException("The root in the state does not match the seeds.", nameof(expectedRoot));
            return core;
        }
        catch
        {
            core.Dispose();
            throw;
        }
    }

    private ulong TreeAddress(int layer, ulong index) => layer + 1 == _shape.Layers ? 0 : index >> ((layer + 1) * _shape.TreeHeight);
    private uint LeafIndex(int layer, ulong index) => (uint)((index >> (layer * _shape.TreeHeight)) & ((1UL << _shape.TreeHeight) - 1));

    /// <summary>
    /// Makes the trees and cached signatures fit the signature with index <paramref name="index"/>: builds the trees of
    /// the layers whose tree address differs from the current one (all of them the first time).
    /// </summary>
    /// <remarks>
    /// This can fail between two layers, for example when there is no memory for a tree. The next call then does what is
    /// missing, because a new tree drops the signature of the root it replaces.
    /// </remarks>
    private void Prepare(ulong index)
    {
        int hl = _shape.TreeHeight;
        Span<byte> rootBelow = stackalloc byte[XmssLayout.N];
        for (int layer = 0; layer < _shape.Layers; layer++)
        {
            ulong address = TreeAddress(layer, index);
            if (_trees[layer] is null || _treeAddresses[layer] != address)
            {
                XmssTree tree = XmssTree.Build(_hasher, (uint)layer, address, hl, MaxDegreeOfParallelism);
                if (layer + 1 < _shape.Layers) _elements[layer + 1] = null;
                _trees[layer] = tree;
                _treeAddresses[layer] = address;
            }
            if (layer > 0 && _elements[layer] is null)
            {
                byte[] element = new byte[XmssLayout.WotsSignatureLength + hl * XmssLayout.N];
                _trees[layer - 1]!.RootBytes(rootBelow);
                uint leaf = LeafIndex(layer, index);
                XmssEngine.WotsSign(_hasher, (uint)layer, address, leaf, rootBelow, element);
                _trees[layer]!.AuthPath(leaf, element.AsSpan(XmssLayout.WotsSignatureLength));
                _elements[layer] = element;
            }
        }
    }

    internal int SignatureLength => _shape.SignatureLength;

    /// <summary>
    /// Signs a message with the next index (taken before anything is computed) and returns the signature length.
    /// </summary>
    internal int Sign(ReadOnlySpan<byte> message, Span<byte> signature)
    {
        int length = _shape.SignatureLength;
        if (signature.Length < length) throw new ArgumentException($"The signature buffer needs {length} bytes.", nameof(signature));
        if (message.Overlaps(signature[..length])) throw new ArgumentException("The signature buffer must be separate from the message.", nameof(signature));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_next >= _shape.SignatureCount) throw new InvalidOperationException("All one-time keys of this XMSS key are used.");
            ulong index = _next++;
            Prepare(index);
            int hl = _shape.TreeHeight, idxLength = _shape.IndexLength;
            Span<byte> indexBytes = signature[..idxLength];
            for (int i = 0; i < idxLength; i++) indexBytes[i] = (byte)(index >> (8 * (idxLength - 1 - i)));
            Span<byte> r = signature.Slice(idxLength, XmssLayout.N);
            XmssHasher.PrfIndex(_skPrf, index, r);
            Span<byte> digest = stackalloc byte[XmssLayout.N];
            XmssHasher.MessageHash(r, _root, index, message, digest);
            int layerLength = XmssLayout.WotsSignatureLength + hl * XmssLayout.N;
            int offset = idxLength + XmssLayout.N;
            uint leaf = LeafIndex(0, index);
            XmssEngine.WotsSign(_hasher, 0, TreeAddress(0, index), leaf, digest, signature.Slice(offset, XmssLayout.WotsSignatureLength));
            _trees[0]!.AuthPath(leaf, signature.Slice(offset + XmssLayout.WotsSignatureLength, hl * XmssLayout.N));
            for (int layer = 1; layer < _shape.Layers; layer++)
                _elements[layer].AsSpan().CopyTo(signature[(offset + layer * layerLength)..]);
        }
        return length;
    }

    /// <summary>The length of <see cref="ExportState"/> output: OID, index, SK_SEED, SK_PRF, root, PUB_SEED.</summary>
    internal int StateLength => 4 + _shape.StateIndexLength + 4 * XmssLayout.N;

    /// <summary>
    /// Writes the private key in the layout of the XMSS reference implementation with the OID in front:
    /// OID || index || SK_SEED || SK_PRF || root || PUB_SEED. Returns the number of bytes.
    /// </summary>
    internal int ExportState(Span<byte> state)
    {
        int length = StateLength;
        if (state.Length < length) throw new ArgumentException($"The state buffer needs {length} bytes.", nameof(state));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            BinaryPrimitives.WriteUInt32BigEndian(state, _shape.Oid);
            int idxLength = _shape.StateIndexLength;
            for (int i = 0; i < idxLength; i++) state[4 + i] = (byte)(_next >> (8 * (idxLength - 1 - i)));
            int offset = 4 + idxLength;
            _skSeed.CopyTo(state[offset..]);
            _skPrf.CopyTo(state[(offset + 32)..]);
            _root.CopyTo(state[(offset + 64)..]);
            _publicSeed.CopyTo(state[(offset + 96)..]);
        }
        return length;
    }

    internal byte[] ExportStateBytes()
    {
        byte[] state = new byte[StateLength];
        ExportState(state);
        return state;
    }

    /// <summary>Reads state written by <see cref="ExportState"/>; the trees are built again and the stored root is checked.</summary>
    internal static XmssCore ImportState(XmssShape shape, ReadOnlySpan<byte> state, int maxDegreeOfParallelism)
    {
        int idxLength = shape.StateIndexLength;
        if (state.Length != 4 + idxLength + 4 * XmssLayout.N) throw new ArgumentException("The state has the wrong length.", nameof(state));
        if (BinaryPrimitives.ReadUInt32BigEndian(state) != shape.Oid) throw new ArgumentException("The state belongs to another parameter set.", nameof(state));
        ulong next = 0;
        for (int i = 0; i < idxLength; i++) next = next << 8 | state[4 + i];
        int offset = 4 + idxLength;
        return Create(shape, state.Slice(offset, 32), state.Slice(offset + 32, 32), state.Slice(offset + 96, 32), next, maxDegreeOfParallelism, state.Slice(offset + 64, 32));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            CryptographicOperations.ZeroMemory(_skSeed);
            CryptographicOperations.ZeroMemory(_skPrf);
            _hasher.Dispose();
            foreach (byte[]? element in _elements) if (element is not null) Array.Clear(element);
        }
    }
}
