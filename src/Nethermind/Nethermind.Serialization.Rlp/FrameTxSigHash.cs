// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 canonical signature hash <c>shake256(FRAME_TX_TYPE || rlp(tx))</c>, with the data of every
/// proof frame elided to <c>claim ++ uint32be(len(proof))</c> with <c>ELIDED_FLAG</c> set: <see cref="WideLength"/> bytes, of which the 32-byte hash is the prefix.
/// Encodes to a scratch buffer, so the transaction is never mutated.</summary>
public static class FrameTxSigHash
{
    private const int MaxStackLength = 512;

    /// <summary>The length of the wide signature hash.</summary>
    public const int WideLength = 40;

    // SkipTypedWrapping makes the decoder emit exactly FRAME_TX_TYPE || rlp(tx).
    private const RlpBehaviors Behaviors = RlpBehaviors.SkipTypedWrapping;

    /// <summary>The digest a proof frame of <paramref name="transaction"/> with a zero <c>msg</c> proves.</summary>
    /// <remarks>Allocates; prefer <see cref="ComputeValue"/> on the verification path, which this wraps.</remarks>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>The digest a proof frame of <paramref name="transaction"/> with a zero <c>msg</c> proves.</summary>
    /// <remarks>
    /// The preimage keeps each proof frame's claim and the length of its proof, so a proof can be filled in after
    /// this is computed (EIP-8141 § Signature Hash).
    /// </remarks>
    [SkipLocalsInit]
    public static ValueHash256 ComputeValue(Transaction transaction)
    {
        Unsafe.SkipInit(out ValueHash256 hash);
        Compute(transaction, hash.BytesAsSpan);
        return hash;
    }

    /// <summary>Writes the first <c>output.Length</c> bytes of the signature hash, up to <see cref="WideLength"/>.</summary>
    [SkipLocalsInit]
    public static void Compute(Transaction transaction, Span<byte> output)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(output.Length, WideLength);

        int length = FrameTxDecoder.GetTransactionLength(transaction, Behaviors, forSigning: true);
        if (length <= MaxStackLength)
        {
            Span<byte> buffer = stackalloc byte[MaxStackLength];
            EncodeAndHash(transaction, buffer[..length], output);
            return;
        }

        using ArrayPoolSpan<byte> pooled = new(length);
        EncodeAndHash(transaction, pooled, output);
    }

    /// <summary>The signature hash of <paramref name="transaction"/>, memoized on decoding or else computed.</summary>
    public static ValueHash256 GetValue(Transaction transaction)
    {
        if (transaction.FrameSigHash is not { } sigHash) return ComputeValue(transaction);

        Debug.Assert(sigHash.ValueHash256 == ComputeValue(transaction));
        return sigHash.ValueHash256;
    }

    private static void EncodeAndHash(Transaction transaction, Span<byte> buffer, Span<byte> output)
    {
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        FrameTxDecoder.EncodeTransaction(transaction, ref writer, Behaviors, forSigning: true);
        Rlp.CheckLength(in writer, buffer.Length);
        KeccakHash.ComputeShake256(buffer, output);
    }
}
