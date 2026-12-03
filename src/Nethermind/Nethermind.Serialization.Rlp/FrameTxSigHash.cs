// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 canonical signature hash <c>keccak(FRAME_TX_TYPE || rlp(tx))</c>, with the data of every
/// proof frame elided to <c>[claim, len(proof)]</c>, or <c>[claim, len(proof), keccak(proof)]</c> for a committed proof.
/// Encodes to a scratch buffer, so the transaction is never mutated.</summary>
public static class FrameTxSigHash
{
    private const int MaxStackLength = 512;

    // SkipTypedWrapping makes the decoder emit exactly FRAME_TX_TYPE || rlp(tx).
    private const RlpBehaviors Behaviors = RlpBehaviors.SkipTypedWrapping;

    /// <summary>The digest a proof frame of <paramref name="transaction"/> with a zero <c>msg</c> proves.</summary>
    /// <remarks>Allocates; prefer <see cref="ComputeValue"/> on the verification path, which this wraps.</remarks>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>The digest a proof frame of <paramref name="transaction"/> with a zero <c>msg</c> proves.</summary>
    /// <remarks>
    /// The preimage keeps each proof frame's claim and the length of its proof, and the digest of a committed proof,
    /// so a proof can be filled in after this is computed. Only a committed proof must be final by then
    /// (EIP-8141 § Signature Hash).
    /// </remarks>
    public static ValueHash256 ComputeValue(Transaction transaction) => ComputeValue(transaction, FrameProofForm.Elided);

    /// <summary>The hash of <paramref name="transaction"/> with every proof inline, <c>keccak(FRAME_TX_TYPE || rlp(tx))</c>.</summary>
    /// <remarks>Unlike the transaction id, which elides the segregated proofs, it tells apart copies of one transaction
    /// that carry different proofs, so a rejection keyed by it cannot shadow a copy with a valid proof.</remarks>
    /// <exception cref="InvalidOperationException">A proof of <paramref name="transaction"/> is elided.</exception>
    public static ValueHash256 ComputeInlineHash(Transaction transaction) => ComputeValue(transaction, FrameProofForm.Inline);

    [SkipLocalsInit]
    private static ValueHash256 ComputeValue(Transaction transaction, FrameProofForm form)
    {
        int length = FrameTxDecoder.GetTransactionLength(transaction, Behaviors, form);
        if (length <= MaxStackLength)
        {
            Span<byte> buffer = stackalloc byte[MaxStackLength];
            return EncodeAndHash(transaction, buffer[..length], form);
        }

        using ArrayPoolSpan<byte> pooled = new(length);
        return EncodeAndHash(transaction, pooled, form);
    }

    private static ValueHash256 EncodeAndHash(Transaction transaction, Span<byte> buffer, FrameProofForm form)
    {
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        FrameTxDecoder.EncodeTransaction(transaction, ref writer, Behaviors, form);
        Rlp.CheckLength(in writer, buffer.Length);
        return ValueKeccak.Compute(buffer);
    }
}
