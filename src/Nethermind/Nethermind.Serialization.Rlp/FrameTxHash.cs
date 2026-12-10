// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 transaction hash <c>keccak(FRAME_TX_TYPE || hash_tree_root(tx))</c>, the SSZ
/// <c>Transaction</c> of EIPs#12845 with SHA-256 tree hashes.</summary>
/// <remarks>The identifying hash, not that of the encoding: a stripped proof's root takes the place of its bytes, so the hash
/// survives aggregation (EIP-8141 § Transaction Hash).</remarks>
public static class FrameTxHash
{
    /// <summary>The identifying hash of <paramref name="transaction"/>, a frame transaction.</summary>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>The hash of <paramref name="transaction"/> of any type: <see cref="Compute(Transaction)"/> for a frame
    /// transaction, otherwise that of its encoding.</summary>
    public static Hash256 ComputeAnyType(Transaction transaction) =>
        transaction.Type == TxType.FrameTx
            ? Compute(transaction)
            : TxDecoder.Instance.ComputeHash(transaction, RlpBehaviors.SkipTypedWrapping);

    /// <inheritdoc cref="Compute(Transaction)"/>
    public static ValueHash256 ComputeValue(Transaction transaction) => FrameTxSsz<Sha256SszTreeHasher>.ComputeTxHash(transaction);

    /// <summary>The identifying hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>.</summary>
    public static ValueHash256 ComputeValue(ReadOnlySpan<byte> typedEncoding)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);
        ValueHash256 hash = ComputeValue(transaction!);
        TxDecoder.TxObjectPool.Return(transaction!);
        return hash;
    }
}
