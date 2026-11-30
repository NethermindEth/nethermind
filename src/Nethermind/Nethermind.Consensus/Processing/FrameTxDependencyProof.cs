// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The EIP-8288 block <c>dependency_proof</c>, committed to by <see cref="BlockHeader.DependencyProofHash"/> and carried
/// beside the block: empty unless the block strips proofs, which it then proves (see <see cref="AggregatedDependencyProof"/>).
/// </summary>
public static class FrameTxDependencyProof
{
    public const string Unavailable = "dependency proof is not available";
    public const string TooLarge = "dependency proof exceeds MAX_DEPENDENCY_PROOF_BYTES";
    public const string HashMismatch = "dependency proof does not match the header's dependency_proof_hash";
    public const string Malformed = "dependency proof is not empty for a block that strips no proof";

    /// <summary>The block's dependency proof is not available, so the block can reach no verdict; it is not invalid.</summary>
    public sealed class UnavailableException(string message) : InvalidOperationException(message);

    /// <summary>Checks <paramref name="block"/>'s dependency proof against its header and its stripped proof frames, which
    /// it marks as proven before they execute.</summary>
    /// <param name="leanProofVerifier">Verifies the proof's recursive STARK.</param>
    /// <param name="trustBlock">Marks the stripped frames proven without checking anything, for a block processed
    /// without validation.</param>
    /// <exception cref="InvalidBlockException">The proof does not match the header, or does not prove the stripped frames.</exception>
    /// <exception cref="UnavailableException">The proof is not available, so no verdict can be reached.</exception>
    /// <exception cref="InvalidOperationException">The STARK cannot be verified here, so no verdict can be reached.</exception>
    public static void Verify(Block block, ILeanProofVerifier? leanProofVerifier, bool trustBlock = false)
    {
        if (trustBlock)
        {
            AggregatedDependencyProof.MarkProven(block);
            return;
        }

        // Only a header committing to a proof has one to check; a fork block's header is validated to carry the hash.
        if (block.Header.DependencyProofHash is null) return;

        bool stripsProofs = StripsProofs(block);
        byte[]? proof = block.DependencyProof;
        if (proof is null)
        {
            // A block that strips no proof commits to the empty proof, which needs no carrying.
            if (block.Header.DependencyProofHash == Keccak.OfAnEmptyString && !stripsProofs) return;
            // The proof travels only beside the block, so one read back without it reaches no verdict; that is no fault
            // of the block, which must not be marked invalid for it.
            throw new UnavailableException($"{Unavailable} for block {block.ToString(Block.Format.Short)}");
        }

        if (proof.Length > Eip8288Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, TooLarge);
        if (block.Header.DependencyProofHash != Keccak.Compute(proof)) throw new InvalidBlockException(block, HashMismatch);

        if (!stripsProofs)
        {
            if (proof.Length != 0) throw new InvalidBlockException(block, Malformed);
            return;
        }

        AggregatedDependencyProof.Verify(block, proof,
            leanProofVerifier ?? throw new InvalidOperationException($"No EIP-8288 verifier to check block {block.ToString(Block.Format.Short)}"));
    }

    /// <summary>Commits the header of a block being produced to its dependency proof, the empty one unless it strips proofs.</summary>
    public static void Commit(Block block)
    {
        block.DependencyProof ??= [];
        block.Header.DependencyProofHash = Keccak.Compute(block.DependencyProof);
    }

    private static bool StripsProofs(Block block)
    {
        foreach (Transaction tx in block.Transactions)
        {
            if (tx.Type != TxType.FrameTx) continue;

            foreach (TxFrame frame in tx.Frames!)
            {
                if (frame.IsProofStripped) return true;
            }
        }

        return false;
    }
}
