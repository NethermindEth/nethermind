// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Int256;

namespace Nethermind.Core;

internal sealed class FrameTxRootCache
{
    private readonly byte[] _root;
    private readonly byte[] _wideSigHash;
    private readonly Memory<byte> _preHash;
    private readonly ulong _chainId;
    private readonly ulong _nonce;
    private readonly Address? _sender;
    private readonly UInt256 _gasPrice;
    private readonly UInt256 _maxFee;
    private readonly TxFrame[] _frames;
    private readonly UInt256[] _nonceKeys;
    private readonly byte[][] _blobs;

    internal FrameTxRootCache(Transaction tx, ReadOnlySpan<byte> root, ReadOnlySpan<byte> wideSigHash)
    {
        _root = root.ToArray();
        _wideSigHash = wideSigHash.ToArray();
        _preHash = tx.PreHash;
        _chainId = tx.ChainId ?? 0;
        _nonce = tx.Nonce;
        _sender = tx.SenderAddress;
        _gasPrice = tx.GasPrice;
        _maxFee = tx.MaxFee;
        _frames = tx.Frames.AsSpan().ToArray();
        _nonceKeys = tx.NonceKeys.AsSpan().ToArray();
        _blobs = Array.ConvertAll(tx.BlobVersionedHashes ?? [], static hash => hash.AsSpan().ToArray());
    }

    internal ReadOnlySpan<byte> Root => _root;

    internal ReadOnlySpan<byte> WideSigHash => _wideSigHash;

    internal bool Matches(Transaction tx)
    {
        if (!_preHash.IsEmpty) return _preHash.Equals(tx.PreHash);
        ReadOnlySpan<TxFrame> frames = tx.Frames;
        ReadOnlySpan<byte[]?> blobs = tx.BlobVersionedHashes;
        if (!tx.PreHash.IsEmpty || _chainId != (tx.ChainId ?? 0) || _nonce != tx.Nonce || _sender != tx.SenderAddress
            || _gasPrice != tx.GasPrice || _maxFee != tx.MaxFee || frames.Length != _frames.Length
            || blobs.Length != _blobs.Length || !tx.NonceKeys.AsSpan().SequenceEqual(_nonceKeys)) return false;

        for (int i = 0; i < frames.Length; i++)
            if (!ReferenceEquals(frames[i], _frames[i])) return false;
        for (int i = 0; i < blobs.Length; i++)
            if (!blobs[i].AsSpan().SequenceEqual(_blobs[i])) return false;
        return true;
    }
}
