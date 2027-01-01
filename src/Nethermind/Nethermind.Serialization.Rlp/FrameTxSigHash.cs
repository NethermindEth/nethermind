// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 signature hash of the SSZ payload under <c>DOMAIN_FRAME_TX</c>.</summary>
public static class FrameTxSigHash
{
    /// <summary>The length of the wide signature hash.</summary>
    public const int WideLength = FrameTxSsz.RootLength;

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
    public static void Compute(Transaction transaction, Span<byte> output) => FrameTxSsz.WriteSignatureHash(transaction, output);

    /// <summary>Writes the first <c>output.Length</c> bytes of the signature hash, read from the memo kept on decoding when it still matches.</summary>
    public static void Get(Transaction transaction, Span<byte> output)
    {
        if (!transaction.TryGetFrameWideSigHash(output)) Compute(transaction, output);
    }

    /// <summary>The signature hash of <paramref name="transaction"/>, memoized on decoding or else computed.</summary>
    public static ValueHash256 GetValue(Transaction transaction)
    {
        if (transaction.FrameSigHash is not { } sigHash) return ComputeValue(transaction);

        Debug.Assert(sigHash.ValueHash256 == ComputeValue(transaction));
        return sigHash.ValueHash256;
    }
}
