// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The EIP-8141 block <c>dependency_proof</c>, committed to by <see cref="BlockHeader.DependencyProofHash"/> and carried
/// beside the block: empty for a block without dependencies, and otherwise what the <see cref="IDependencyProofHandler"/>
/// active for the block's fork defines.
/// </summary>
public static class BlockDependencyProof
{
    public const string Unavailable = "dependency proof is not available";
    public const string TooLarge = "dependency proof exceeds MAX_DEPENDENCY_PROOF_BYTES";
    public const string HashMismatch = "dependency proof does not match the header's dependency_proof_hash";

    /// <summary>The block's dependency proof is not available, so the block can reach no verdict; it is not invalid.</summary>
    public sealed class UnavailableException(string message) : InvalidOperationException(message);

    /// <summary>The largest dependency proof a block under <paramref name="spec"/> may carry: the bound of
    /// <paramref name="handler"/> when it is active for the fork, and the transport's otherwise.</summary>
    public static int MaxBytes(IDependencyProofHandler? handler, IReleaseSpec spec) =>
        handler is not null && handler.IsActive(spec) ? handler.MaxBytes : Eip8141Constants.MaxDependencyProofBytes;

    /// <summary>Checks a received block's dependency proof against its header, and has <paramref name="handler"/>, when it
    /// is active for <paramref name="spec"/>, ready the block's transactions with it.</summary>
    /// <param name="trusted">Whether the block is processed without validation: its proof is then taken as it is, and may
    /// be missing.</param>
    /// <returns>Undoes the readying once the block has executed, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidBlockException">The proof does not match the header, or does not prove the block.</exception>
    /// <exception cref="UnavailableException">The proof is not available, so no verdict can be reached.</exception>
    /// <exception cref="InvalidOperationException">No handler active for the fork checks a non-empty proof, so no verdict can
    /// be reached.</exception>
    public static IDisposable? Attach(Block block, IDependencyProofHandler? handler, IReleaseSpec spec, bool trusted)
    {
        if (handler is not null && !handler.IsActive(spec)) handler = null;

        // Only a header committing to a proof has one to check; a fork block's header is validated to carry the hash.
        if (block.Header.DependencyProofHash is not { } proofHash) return null;

        byte[]? proof = block.DependencyProof;
        if (proof is null)
        {
            // The empty proof needs no carrying, and no other proof could match it.
            if (proofHash == Keccak.OfAnEmptyString) proof = [];
            // The proof travels beside the block, so a block read back without it is no fault of the block, which must
            // not be marked invalid for it.
            else if (!trusted) throw new UnavailableException($"{Unavailable} for block {block.ToString(Block.Format.Short)}");
        }
        else if (!trusted)
        {
            // The size check runs first, so a proof refused on its size is never hashed.
            if (proof.Length > MaxBytes(handler, spec)) throw new InvalidBlockException(block, TooLarge);
            // A node that cannot read the proof has no verdict on the block, which may well be valid.
            if (proof.Length != 0 && handler is null) throw new InvalidOperationException($"No dependency proof handler to check block {block.ToString(Block.Format.Short)}");

            if (proofHash != Keccak.Compute(proof)) throw new InvalidBlockException(block, HashMismatch);
        }

        return handler?.Attach(block, proof, trusted);
    }

    /// <summary>Commits the header of a block being produced to the dependency proof <paramref name="handler"/> builds for
    /// it, the empty one without a handler active for <paramref name="spec"/>.</summary>
    public static void Build(Block block, IDependencyProofHandler? handler, IReleaseSpec spec)
    {
        byte[] proof = handler is not null && handler.IsActive(spec) ? handler.Build(block) : [];
        block.DependencyProof = proof;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
    }
}
