// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Crypto;

/// <summary>Recovers the signers of EIP-8141 <c>SECP256K1_VERIFIER</c> proof frames ahead of execution, and decides which
/// proofs are canonical.</summary>
/// <remarks>A proof frame is recoverable when it targets <c>SECP256K1_VERIFIER</c>, carries a full claim and a 65-byte
/// canonical proof. Recovery never decides validity: a proof that does not recover is left to the protocol verifier, which
/// applies the same <see cref="IsCanonical"/> rule, so a recovered signer never settles a proof the verifier rejects.</remarks>
public static class FrameTxSecp256k1Proofs
{
    /// <summary>Whether <paramref name="proof"/> is a canonical EIP-8141 secp256k1 proof.</summary>
    /// <remarks>Canonical means a 65-byte <c>v || r || s</c> with a 0/1 recovery id <c>v</c>, <c>0 &lt; r &lt; N</c> and
    /// <c>0 &lt; s &lt;= N/2</c> (low <c>s</c>, per EIP-2), so each signature has one encoding.</remarks>
    /// <param name="proof">The proof bytes of a proof frame.</param>
    /// <returns><see langword="true"/> if the proof is canonical; otherwise <see langword="false"/>.</returns>
    public static bool IsCanonical(ReadOnlySpan<byte> proof)
    {
        if (proof.Length != Eip8141Constants.Secp256k1ProofLength || proof[0] > 1) return false;

        UInt256 r = new(proof[1..33], isBigEndian: true);
        UInt256 s = new(proof[33..65], isBigEndian: true);
        return !(r.IsZero || r >= SecP256k1Curve.N || s.IsZero || s > SecP256k1Curve.HalfN);
    }

    /// <summary>Whether <paramref name="frame"/> proves to <c>SECP256K1_VERIFIER</c> with a full claim and a canonical proof.</summary>
    /// <param name="sender">Stands in for an omitted target.</param>
    internal static bool IsRecoverable(TxFrame frame, Address? sender) =>
        frame.IsProof
        && (frame.Target ?? sender) == Eip8141Constants.Secp256k1VerifierAddress
        && frame.HasClaim
        && frame.ClaimLength == TxFrame.MinClaimLength
        && frame.Data.Length == TxFrame.MinClaimLength + Eip8141Constants.Secp256k1ProofLength
        && IsCanonical(frame.Proof.Span);

    /// <summary>Records on each recoverable proof frame of <paramref name="tx"/> the signer its proof recovers to.</summary>
    /// <remarks>A frame already holding a signer for its message is skipped, and recovery goes through the sender cache, so
    /// a proof verified on admission is not recovered again. A proof that does not recover is left unrecorded.</remarks>
    /// <param name="tx">The frame transaction whose proof frames to recover.</param>
    /// <param name="ecdsa">Recovers the signer from a proof and its message.</param>
    public static void Recover(Transaction tx, IEthereumEcdsa ecdsa)
    {
        ValueHash256? sigHash = null;
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (!IsRecoverable(frame, tx.SenderAddress)) continue;

            ReadOnlySpan<byte> proof = frame.Proof.Span;
            ValueHash256 message = frame.ProvesSigHash
                ? sigHash ??= FrameTxSigHash.ComputeValue(tx)
                : new ValueHash256(frame.GetProofMsg());
            if (frame.TryGetSecp256k1Recovery(in message, out _)) continue;

            Address? signer = ecdsa.RecoverAddressCached(proof[1..], proof[0], in message);
            if (signer is not null) frame.SetSecp256k1Recovery(in message, signer);
        }
    }

    /// <summary>Whether every recoverable proof frame of <paramref name="tx"/> has its signer recorded.</summary>
    /// <param name="tx">The frame transaction to check.</param>
    /// <returns><see langword="false"/> if any recoverable proof frame still lacks a recorded signer.</returns>
    public static bool AllRecovered(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            // The recorded signer is checked first, sparing a recovered frame the canonical-proof parse.
            if (!frame.HasSecp256k1Recovery() && IsRecoverable(frame, tx.SenderAddress)) return false;
        }

        return true;
    }
}
