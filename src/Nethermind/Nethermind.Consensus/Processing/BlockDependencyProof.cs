// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The EIP-8141 block <c>dependency_proof</c>, committed to by <see cref="BlockHeader.DependencyProofHash"/> and carried
/// beside the block: empty for a block without dependencies, and otherwise a version byte followed by what
/// <see cref="IDependencyProofHandler"/> of that version defines.
/// </summary>
public static class BlockDependencyProof
{
    public const string Unavailable = "dependency proof is not available";
    public const string TooLarge = "dependency proof exceeds MAX_DEPENDENCY_PROOF_BYTES";
    public const string HashMismatch = "dependency proof does not match the header's dependency_proof_hash";
    public const string UnsupportedVersion = "dependency proof version is not supported";

    /// <summary>The block's dependency proof is not available, so the block can reach no verdict; it is not invalid.</summary>
    public sealed class UnavailableException(string message) : InvalidOperationException(message);

    /// <summary>Checks a received block's dependency proof against its header, and has <paramref name="handler"/> ready
    /// the block's transactions with it.</summary>
    /// <param name="trusted">Whether the block is processed without validation: its proof is then taken as it is, and may
    /// be missing.</param>
    /// <returns>Undoes the readying once the block has executed, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidBlockException">The proof does not match the header, or does not prove the block.</exception>
    /// <exception cref="UnavailableException">The proof is not available, so no verdict can be reached.</exception>
    /// <exception cref="InvalidOperationException">No handler is registered to check a non-empty proof, so no verdict can be
    /// reached.</exception>
    public static IDisposable? Attach(Block block, IDependencyProofHandler? handler, bool trusted)
    {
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
            // The cheap checks run first, so a proof refused on its size or version is never hashed.
            if (proof.Length > Eip8141Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, TooLarge);
            if (proof.Length != 0)
            {
                // A node that cannot read the proof has no verdict on the block, which may well be valid.
                if (handler is null) throw new InvalidOperationException($"No dependency proof handler to check block {block.ToString(Block.Format.Short)}");
                if (proof[0] != handler.Version) throw new InvalidBlockException(block, UnsupportedVersion);
                if (proof.Length > handler.MaxBytes) throw new InvalidBlockException(block, TooLarge);
            }

            if (proofHash != Keccak.Compute(proof)) throw new InvalidBlockException(block, HashMismatch);
        }

        return handler?.Attach(block, proof, trusted);
    }

    /// <summary>Commits the header of a block being produced to the dependency proof <paramref name="handler"/> builds for
    /// it, the empty one without a handler.</summary>
    public static void Build(Block block, IDependencyProofHandler? handler)
    {
        byte[] proof = handler?.Build(block) ?? [];
        block.DependencyProof = proof;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
    }
}
