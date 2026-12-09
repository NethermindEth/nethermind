// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Crypto;

/// <summary>EIP-8141 <c>SECP256K1_VERIFIER</c> proof frames whose signer is recovered ahead of execution.</summary>
/// <remarks>Recovery never decides validity: a proof that does not recover is left to the protocol verifier, which applies
/// the same <see cref="IsCanonical"/> rule so a recovered signer never settles a proof the verifier rejects.</remarks>
internal static class FrameTxSecp256k1Proofs
{
    /// <summary>Whether <paramref name="proof"/> is a canonical <c>v || r || s</c> signature: 65 bytes, a 0/1 recovery id,
    /// <c>0 &lt; r &lt; N</c> and <c>0 &lt; s &lt;= N/2</c> per EIP-2.</summary>
    public static bool IsCanonical(ReadOnlySpan<byte> proof)
    {
        if (proof.Length != Eip8141Constants.Secp256k1ProofLength || proof[0] > 1) return false;

        UInt256 r = new(proof[1..33], isBigEndian: true);
        UInt256 s = new(proof[33..65], isBigEndian: true);
        return !(r.IsZero || r >= SecP256k1Curve.N || s.IsZero || s > SecP256k1Curve.HalfN);
    }

    /// <summary>Whether <paramref name="frame"/> proves to <c>SECP256K1_VERIFIER</c> with a full claim and a canonical proof.</summary>
    /// <param name="sender">Stands in for an omitted target.</param>
    public static bool IsRecoverable(TxFrame frame, Address? sender) =>
        frame.IsProof
        && (frame.Target ?? sender) == Eip8141Constants.Secp256k1VerifierAddress
        && frame.Data.Length == TxFrame.ClaimLength + Eip8141Constants.Secp256k1ProofLength
        && IsCanonical(frame.Proof.Span);

    /// <summary>Records the signer of every recoverable proof frame of <paramref name="tx"/> on the frame.</summary>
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

            // Through the sender cache, so a proof the pool verified is not recovered again.
            Address? signer = ecdsa.RecoverAddressCached(proof[1..], proof[0], in message);
            if (signer is not null) frame.SetSecp256k1Recovery(in message, signer);
        }
    }

    /// <summary>Whether every recoverable proof frame of <paramref name="tx"/> has its signer recorded.</summary>
    public static bool AllRecovered(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (IsRecoverable(frame, tx.SenderAddress) && !frame.HasSecp256k1Recovery()) return false;
        }

        return true;
    }
}
