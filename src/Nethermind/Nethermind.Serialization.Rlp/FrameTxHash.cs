// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 transaction hash for RPC and the proof-dependent payload hash for peers.</summary>
/// <remarks>Two transactions that differ only in proof bytes of the same length share a transaction hash.</remarks>
public static class FrameTxHash
{
    /// <summary>The transaction hash of <paramref name="transaction"/>, a frame transaction.</summary>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>Sets the transaction hash of the frame transaction <paramref name="transaction"/> from its current
    /// fields and memoizes it as its signature hash.</summary>
    /// <remarks>Setting the transaction hash drops the cached signature and payload hashes.</remarks>
    public static void SetHashes(Transaction transaction)
    {
        Span<byte> root = stackalloc byte[FrameTxSsz.RootLength];
        Span<byte> wide = stackalloc byte[FrameTxSigHash.WideLength];
        Hash256 sigHash = FrameTxSsz.ComputeHashes(transaction, root, wide);
        transaction.Hash = sigHash;
        transaction.FrameSigHash = sigHash;
        transaction.FullHash = new Hash256(root[..Hash256.Size]);
        transaction.FrameRootCache = new(transaction, root, wide);
    }

    internal static void SetEncodedHash(Transaction transaction)
    {
        Transaction decoded = Decode(transaction.PreHash.Span, transaction.PreHash);
        Span<byte> root = stackalloc byte[FrameTxSsz.RootLength];
        Span<byte> wide = stackalloc byte[FrameTxSigHash.WideLength];
        transaction.SetHashKeepingPreHashNoLock(FrameTxSsz.ComputeHashes(decoded, root, wide));
        transaction.FrameRootCache = new(transaction, root, wide);
        TxDecoder.TxObjectPool.Return(decoded);
    }

    /// <summary>The hash of <paramref name="transaction"/> of any type: <see cref="Compute(Transaction)"/> for a frame
    /// transaction, otherwise that of its encoding.</summary>
    public static Hash256 ComputeAnyType(Transaction transaction) =>
        transaction.Type == TxType.FrameTx
            ? Compute(transaction)
            : TxDecoder.Instance.ComputeHash(transaction, RlpBehaviors.SkipTypedWrapping);

    /// <inheritdoc cref="Compute(Transaction)"/>
    public static ValueHash256 ComputeValue(Transaction transaction) => FrameTxSigHash.ComputeValue(transaction);

    /// <summary>The first 32 bytes of the transaction's SSZ root, including proofs.</summary>
    public static Hash256 ComputeFullHash(Transaction transaction)
    {
        Span<byte> root = stackalloc byte[FrameTxSsz.RootLength];
        FrameTxSsz.WriteTransactionRoot(transaction, root);
        return new Hash256(root[..Hash256.Size]);
    }

    /// <summary>The hash that announces <paramref name="transaction"/> on the p2p wire: its full hash for a frame
    /// transaction, otherwise its hash.</summary>
    public static Hash256 GetFullHash(Transaction transaction)
    {
        if (transaction.Type != TxType.FrameTx) return transaction.Hash!;
        return transaction.FullHash ??= ComputeFullHash(transaction);
    }

    /// <summary>The transaction hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>.</summary>
    public static ValueHash256 ComputeValue(ReadOnlySpan<byte> typedEncoding) => ComputeValue(typedEncoding, default);

    /// <summary>The transaction hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>, decoded without copying the frame data.</summary>
    public static ValueHash256 ComputeValue(Memory<byte> typedEncoding) => ComputeValue(typedEncoding.Span, typedEncoding);

    private static ValueHash256 ComputeValue(ReadOnlySpan<byte> typedEncoding, Memory<byte> source)
    {
        Transaction transaction = Decode(typedEncoding, source);
        ValueHash256 hash = FrameTxSigHash.ComputeValue(transaction);
        TxDecoder.TxObjectPool.Return(transaction);
        return hash;
    }

    /// <summary>Writes the SSZ transaction root for a typed frame transaction without copying its frame data.</summary>
    /// <remarks>Ignores the protocol limits on frame, nonce key and blob hash counts, which the SSZ types do not have, so a
    /// header can commit to a transaction that validation rejects. Malformed claims and fees of 2^128 or more still throw.</remarks>
    public static void WriteTransactionRoot(Memory<byte> typedEncoding, Span<byte> output)
    {
        Transaction transaction = Decode(typedEncoding.Span, typedEncoding, RlpBehaviors.SkipFrameCountLimits);
        FrameTxSsz.WriteTransactionRoot(transaction, output);
        TxDecoder.TxObjectPool.Return(transaction);
    }

    private static Transaction Decode(ReadOnlySpan<byte> typedEncoding, Memory<byte> source, RlpBehaviors extraBehaviors = RlpBehaviors.None)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes | extraBehaviors, source);
        return transaction ?? throw new RlpReaderException("Expected an EIP-8141 frame transaction.");
    }
}
