// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>The EIP-8288 <c>dependency_proof</c>: one leanVM aggregate proving the claims of the block's stripped proof
/// frames (see <see cref="AggregatedDependencyProof"/>).</summary>
/// <param name="leanProofVerifier">Verifies the aggregate.</param>
public sealed class AggregatedDependencyProofHandler(ILeanProofVerifier leanProofVerifier) : IDependencyProofHandler
{
    public const string UnexpectedProof = "dependency proof is not empty for a block that strips no proof";

    /// <inheritdoc/>
    public bool IsActive(IReleaseSpec spec) => spec.IsEip8288Enabled;

    public int MaxBytes => Eip8288Constants.MaxDependencyProofBytes;

    /// <inheritdoc/>
    /// <remarks>Checks <c>block_deps_hash</c> and the dependency count, then the proof, and marks the stripped proof frames
    /// proven before they execute; a trusted block's are marked without checking anything.</remarks>
    /// <exception cref="InvalidOperationException">The aggregate cannot be verified here, so no verdict can be reached.</exception>
    public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
    {
        AssignTxIds(block);
        if (trusted)
        {
            AggregatedDependencyProof.MarkProven(block);
            return null;
        }

        List<AggregatedDependency> dependencies = AggregatedDependencyProof.StrippedDependencies(block.Transactions);
        if (dependencies.Count > Eip8288Constants.MaxAggregatedDeps) throw new InvalidBlockException(block, AggregatedDependencyProof.TooManyDependencies);
        if (block.Header.BlockDepsHash != new Hash256(Eip8288Dependencies.ComputeDepsHash(dependencies)))
            throw new InvalidBlockException(block, AggregatedDependencyProof.DepsHashMismatch);

        // Not trusted, so the proof is the one the header commits to.
        if (dependencies.Count != 0) AggregatedDependencyProof.Verify(block, proof!, dependencies, leanProofVerifier);
        else if (proof!.Length != 0) throw new InvalidBlockException(block, UnexpectedProof);

        return null;
    }

    /// <inheritdoc/>
    /// <remarks>The empty proof, committing the header to a block that strips nothing: <see cref="AggregatingBlockProcessor"/>
    /// replaces both once aggregation strips proofs.</remarks>
    public byte[] Build(Block block)
    {
        AssignTxIds(block);
        block.Header.BlockDepsHash = AggregatedDependencyProof.DepsHash(block.Transactions);
        return [];
    }

    /// <summary>Gives the block's frame transactions the EIP-8288 identity, which a payload's decode could not choose.</summary>
    private static void AssignTxIds(Block block)
    {
        foreach (Transaction tx in block.Transactions) FrameTxId.Assign(tx, stable: true);
    }
}
