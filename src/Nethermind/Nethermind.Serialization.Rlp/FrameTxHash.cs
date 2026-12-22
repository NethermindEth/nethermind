// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 transaction hash, which is the 32-byte signature hash, and the full hash
/// <c>keccak(FRAME_TX_TYPE || rlp(payload))</c> that identifies a frame transaction on the p2p wire only.</summary>
/// <remarks>EIPs#12974: two transactions that differ only in proof bytes of the same length share a transaction hash.</remarks>
public static class FrameTxHash
{
    /// <summary>The transaction hash of <paramref name="transaction"/>, a frame transaction.</summary>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>Sets the transaction hash of the frame transaction <paramref name="transaction"/> from its current
    /// fields and memoizes it as its signature hash.</summary>
    /// <remarks>The signature hash and the full hash, when known, are recorded after the hash, as setting the hash drops them.</remarks>
    public static void SetHashes(Transaction transaction, Hash256? fullHash = null)
    {
        Hash256 sigHash = Compute(transaction);
        transaction.Hash = sigHash;
        transaction.FrameSigHash = sigHash;
        transaction.FullHash = fullHash;
    }

    /// <summary>The hash of <paramref name="transaction"/> of any type: <see cref="Compute(Transaction)"/> for a frame
    /// transaction, otherwise that of its encoding.</summary>
    public static Hash256 ComputeAnyType(Transaction transaction) =>
        transaction.Type == TxType.FrameTx
            ? Compute(transaction)
            : TxDecoder.Instance.ComputeHash(transaction, RlpBehaviors.SkipTypedWrapping);

    /// <inheritdoc cref="Compute(Transaction)"/>
    public static ValueHash256 ComputeValue(Transaction transaction) => FrameTxSigHash.ComputeValue(transaction);

    /// <summary>The full hash of <paramref name="transaction"/>, a frame transaction, from its encoding.</summary>
    public static Hash256 ComputeFullHash(Transaction transaction) =>
        TxDecoder.Instance.ComputeHash(transaction, RlpBehaviors.SkipTypedWrapping);

    /// <summary>The hash that announces <paramref name="transaction"/> on the p2p wire: its full hash for a frame
    /// transaction, otherwise its hash.</summary>
    public static Hash256 GetFullHash(Transaction transaction)
    {
        if (transaction.Type != TxType.FrameTx) return transaction.Hash!;
        return transaction.FullHash ??= ComputeFullHash(transaction);
    }

    /// <summary>The transaction hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>.</summary>
    public static ValueHash256 ComputeValue(ReadOnlySpan<byte> typedEncoding)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);
        ValueHash256 hash = FrameTxSigHash.ComputeValue(transaction!);
        TxDecoder.TxObjectPool.Return(transaction!);
        return hash;
    }

    /// <summary>The transaction hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>, decoded without copying the frame data.</summary>
    public static ValueHash256 ComputeValue(Memory<byte> typedEncoding)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding.Span);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes, typedEncoding);
        ValueHash256 hash = FrameTxSigHash.ComputeValue(transaction!);
        TxDecoder.TxObjectPool.Return(transaction!);
        return hash;
    }
}
