// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>The provisional identity of a transaction under EIP-8288: <c>keccak(tx_type || rlp(tx))</c> with every
/// aggregatable proof frame stripped, as a block may carry it.</summary>
/// <remarks>
/// Stable whether or not a block strips the transaction's proofs, and the ordinary hash of a transaction with nothing to
/// strip. Every use of the identity goes through this class, which an SSZ <c>hash_tree_root</c> (EIP-8526) is expected
/// to replace.
/// </remarks>
public static class FrameTxId
{
    /// <summary>The identity of <paramref name="transaction"/>.</summary>
    public static Hash256 Compute(Transaction transaction) =>
        TxDecoder.Instance.ComputeHash(Eip8288Dependencies.Strip(transaction), RlpBehaviors.SkipTypedWrapping);

    /// <summary>The identity of the frame transaction encoded as <paramref name="typedEncoding"/>,
    /// <c>FRAME_TX_TYPE || rlp(tx)</c>.</summary>
    public static ValueHash256 Compute(ReadOnlySpan<byte> typedEncoding, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpReader reader = new(typedEncoding);
        Transaction? transaction = TxDecoder.Instance.Decode(ref reader, rlpBehaviors | RlpBehaviors.SkipTypedWrapping | RlpBehaviors.AllowUnsigned);
        return transaction?.Hash?.ValueHash256 ?? throw new RlpReaderException("Transaction decoding returned null.");
    }

    /// <summary>Sets the identity of a decoded <paramref name="transaction"/> when it differs from the hash of its encoding.</summary>
    internal static void Assign(Transaction transaction)
    {
        if (Eip8288Dependencies.HasStrippableFrame(transaction)) transaction.Hash = Compute(transaction);
    }
}
