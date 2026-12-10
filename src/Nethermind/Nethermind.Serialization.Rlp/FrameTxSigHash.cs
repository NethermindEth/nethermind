// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 canonical signature hash, the EIP-6493 signing hash of the SSZ <c>tx.payload</c> under
/// <c>DOMAIN_FRAME_TX</c> (EIPs#12845, with SHA-256 tree hashes).</summary>
public static class FrameTxSigHash
{
    /// <summary>The digest a proof frame of <paramref name="transaction"/> with a zero <c>msg</c> proves.</summary>
    /// <remarks>Allocates; prefer <see cref="ComputeValue"/> on the verification path, which this wraps.</remarks>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>The digest a proof frame of <paramref name="transaction"/> with a zero <c>msg</c> proves.</summary>
    /// <remarks>
    /// The payload keeps each proof frame's claim and the length of its proof, not the proof, so a proof can be filled
    /// in after this is computed (EIP-8141 § Signature Hash).
    /// </remarks>
    public static ValueHash256 ComputeValue(Transaction transaction) => FrameTxSsz<Sha256SszTreeHasher>.ComputeSigHash(transaction);
}
