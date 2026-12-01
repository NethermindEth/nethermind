// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>The EIP-8288 <c>dependency_proof</c> version: one recursive STARK proving the claims of the block's stripped
/// proof frames (see <see cref="AggregatedDependencyProof"/>).</summary>
/// <param name="leanProofVerifier">Verifies the proof's recursive STARK.</param>
public sealed class AggregatedDependencyProofHandler(ILeanProofVerifier leanProofVerifier) : IDependencyProofHandler
{
    public const string UnexpectedProof = "dependency proof is not empty for a block that strips no proof";

    public byte Version => Eip8288Constants.DependencyProofVersionAggregated;

    public int MaxBytes => Eip8288Constants.MaxDependencyProofBytes;

    /// <inheritdoc/>
    /// <remarks>Marks the stripped proof frames proven before they execute; a trusted block's without checking anything.</remarks>
    /// <exception cref="InvalidOperationException">The STARK cannot be verified here, so no verdict can be reached.</exception>
    public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
    {
        if (trusted)
        {
            AggregatedDependencyProof.MarkProven(block);
            return null;
        }

        // Not trusted, so the proof is the one the header commits to.
        if (StripsProofs(block)) AggregatedDependencyProof.Verify(block, proof!, leanProofVerifier);
        else if (proof!.Length != 0) throw new InvalidBlockException(block, UnexpectedProof);

        return null;
    }

    /// <inheritdoc/>
    /// <remarks>The empty proof: <see cref="AggregatingBlockProcessor"/> replaces it once aggregation strips proofs.</remarks>
    public byte[] Build(Block block) => [];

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
