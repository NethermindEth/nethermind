// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The EIP-8141 block <c>dependency_proof</c>: the proofs of the block's segregated proof frames, which the block's
/// transactions carry elided, committed to by <see cref="BlockHeader.DependencyProofHash"/> and carried beside the block.
/// </summary>
/// <remarks>Encoded as <c>DEPENDENCY_PROOF_VERSION_RAW || rlp([proof, ...])</c>, the proofs in block order: transaction
/// order, then frame order, one per proof frame without <c>PROOF_READ_FLAG</c>, with no deduplication. A block without
/// such a frame carries <see cref="Eip8141Constants.EmptyDependencyProof"/>.</remarks>
public static class FrameTxDependencyProof
{
    public const string Unavailable = "dependency proof is not available";
    public const string TooLarge = "dependency proof exceeds MAX_DEPENDENCY_PROOF_BYTES";
    public const string HashMismatch = "dependency proof does not match the header's dependency_proof_hash";
    public const string Malformed = "dependency proof is malformed";
    public const string ProofCountMismatch = "dependency proof must carry exactly one proof per segregated proof frame";
    public const string ProofMismatch = "dependency proof does not match its proof frame's length or digest";
    public const string MissingProof = "frame transaction does not carry the proof of a segregated proof frame";
    public const string VerifierGasExceedsBlockGasLimit = "segregated proof verification exceeds the block gas limit";

    /// <summary>The block's dependency proof is not available, so the block can reach no verdict; it is not invalid.</summary>
    public sealed class UnavailableException(string message) : InvalidOperationException(message);

    private static readonly RlpLimit ProofsCountLimit = RlpLimit.For<Block>(Eip8141Constants.MaxDependencyProofBytes, nameof(Block.DependencyProof));

    /// <summary>Encodes <paramref name="proofs"/> as a dependency proof.</summary>
    public static byte[] Encode(IReadOnlyList<ReadOnlyMemory<byte>> proofs)
    {
        int contentLength = 0;
        foreach (ReadOnlyMemory<byte> proof in proofs) contentLength += Rlp.LengthOf(proof.Span);

        byte[] dependencyProof = new byte[1 + Rlp.LengthOfSequence(contentLength)];
        dependencyProof[0] = Eip8141Constants.DependencyProofVersionRaw;
        RlpWriter writer = RlpWriter.ContentWriter(dependencyProof.AsSpan(1));
        RlpSequence sequence = writer.StartSequence(contentLength);
        foreach (ReadOnlyMemory<byte> proof in proofs) writer.Encode(proof.Span);
        writer.EndSequence(sequence);
        return dependencyProof;
    }

    /// <summary>Decodes a dependency proof into its proofs.</summary>
    public static bool TryDecode(byte[] dependencyProof, out byte[][] proofs)
    {
        proofs = [];
        if (dependencyProof.Length < 2 || dependencyProof[0] != Eip8141Constants.DependencyProofVersionRaw) return false;

        try
        {
            RlpReader reader = new(dependencyProof.AsSpan(1));
            proofs = reader.DecodeByteArrays(ProofsCountLimit);
            return !reader.HasNext;
        }
        catch (RlpReaderException)
        {
            return false;
        }
    }

    /// <summary>Checks <paramref name="block"/>'s dependency proof against its header and its segregated proof frames, and
    /// re-joins each frame with its proof, which its transaction's execution then verifies.</summary>
    /// <remarks>Every check runs before any frame is re-joined, so a block that fails one is left as it was. A frame
    /// that still carries a proof, as one the node produced, takes the block's instead, once it has the same length and
    /// digest. A proof frame's verifier is pure and the frame is charged its full limit, so where its proof comes from
    /// changes nothing else in how the transaction executes (EIP-8141 § Aggregation).</remarks>
    /// <returns>The frames the re-joined transactions held before, to give back to <see cref="Restore"/> once the block has
    /// executed, or <see langword="null"/> when nothing was re-joined.</returns>
    /// <exception cref="InvalidBlockException">The proof does not match the header, or does not fit the frames.</exception>
    /// <exception cref="UnavailableException">The proof is not available, so no verdict can be reached.</exception>
    public static TxFrame[]?[]? Attach(Block block)
    {
        // Only a header committing to a proof has one to check; a fork block's header is validated to carry the hash.
        if (block.Header.DependencyProofHash is not { } proofHash) return null;

        byte[]? dependencyProof = block.DependencyProof;
        if (dependencyProof is null)
        {
            // A block with nothing segregated commits to the empty proof, which needs no carrying, and no other proof
            // could match it.
            if (!HasSegregatedProof(block))
            {
                return proofHash == Eip8141Constants.EmptyDependencyProofHash ? null : throw new InvalidBlockException(block, HashMismatch);
            }

            // The proof travels beside the block, so a block read back without it is no fault of the block, which
            // must not be marked invalid for it.
            throw new UnavailableException($"{Unavailable} for block {block.ToString(Block.Format.Short)}");
        }

        if (dependencyProof.Length > Eip8141Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, TooLarge);
        if (proofHash != Keccak.Compute(dependencyProof)) throw new InvalidBlockException(block, HashMismatch);
        // Each segregated proof frame is charged its full limit, so a valid block never needs more verifier gas than its
        // own gas limit; checked before any verifier runs, as a bound on their work.
        if (ExceedsGasLimit(block)) throw new InvalidBlockException(block, VerifierGasExceedsBlockGasLimit);
        if (!TryDecode(dependencyProof, out byte[][] proofs)) throw new InvalidBlockException(block, Malformed);

        Transaction[] transactions = block.Transactions;
        TxFrame[]?[] joined = new TxFrame[]?[transactions.Length];
        int next = 0;
        for (int i = 0; i < transactions.Length; i++)
        {
            if (!transactions[i].SupportsFrames || transactions[i].Frames is not { } frames) continue;

            for (int f = 0; f < frames.Length; f++)
            {
                if (!frames[f].IsProofSegregated) continue;
                if (next == proofs.Length) throw new InvalidBlockException(block, ProofCountMismatch);

                TxFrame elided = frames[f].IsProofElided ? frames[f] : frames[f].Elide();
                (joined[i] ??= (TxFrame[])frames.Clone())[f] = elided.WithProof(proofs[next++])
                    ?? throw new InvalidBlockException(block, ProofMismatch);
            }
        }

        if (next != proofs.Length) throw new InvalidBlockException(block, ProofCountMismatch);

        TxFrame[]?[] originals = new TxFrame[]?[transactions.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            if (joined[i] is not { } frames) continue;

            // The block form and so the hash are unchanged.
            originals[i] = transactions[i].Frames;
            transactions[i].Frames = frames;
            transactions[i].ClearLengthCache();
        }

        return originals;
    }

    /// <summary>Gives the transactions of <paramref name="block"/> back the frames <see cref="Attach"/> replaced, so the
    /// block, which caches and lookups share, keeps no proof it did not arrive with.</summary>
    public static void Restore(Block block, TxFrame[]?[]? originals)
    {
        if (originals is null) return;

        Transaction[] transactions = block.Transactions;
        for (int i = 0; i < originals.Length; i++)
        {
            if (originals[i] is not { } frames) continue;

            transactions[i].Frames = frames;
            transactions[i].ClearLengthCache();
        }
    }

    /// <summary>Builds the dependency proof of a block being produced from its transactions' segregated proofs, and
    /// commits the header to it.</summary>
    /// <exception cref="InvalidBlockException">A transaction lacks a proof, or the proof exceeds <c>MAX_DEPENDENCY_PROOF_BYTES</c>.</exception>
    public static void Build(Block block)
    {
        byte[] dependencyProof = Encode(CollectProofs(block));
        if (dependencyProof.Length > Eip8141Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, TooLarge);

        block.DependencyProof = dependencyProof;
        block.Header.DependencyProofHash = Keccak.Compute(dependencyProof);
    }

    /// <summary>Checks the header's dependency proof commitment against the proofs <paramref name="block"/>'s segregated
    /// proof frames carry inline, as the zkEVM guest receives them.</summary>
    /// <remarks>The guest has no dependency proof to re-join, so it rebuilds the one the header commits to and applies the
    /// checks <see cref="Attach"/> applies, so its verdict matches a node's.</remarks>
    /// <exception cref="InvalidBlockException">A proof is missing, or the rebuilt proof does not match the header, exceeds
    /// <c>MAX_DEPENDENCY_PROOF_BYTES</c> or needs more verifier gas than the block gas limit.</exception>
    public static void CheckInline(Block block)
    {
        if (block.Header.DependencyProofHash is not { } proofHash) return;

        byte[] dependencyProof = Encode(CollectProofs(block));
        if (dependencyProof.Length > Eip8141Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, TooLarge);
        if (proofHash != Keccak.Compute(dependencyProof)) throw new InvalidBlockException(block, HashMismatch);
        if (ExceedsGasLimit(block)) throw new InvalidBlockException(block, VerifierGasExceedsBlockGasLimit);
    }

    private static List<ReadOnlyMemory<byte>> CollectProofs(Block block)
    {
        List<ReadOnlyMemory<byte>> proofs = [];
        foreach (Transaction tx in block.Transactions)
        {
            if (!tx.SupportsFrames) continue;

            foreach (TxFrame frame in tx.Frames ?? [])
            {
                if (!frame.IsProofSegregated) continue;
                if (frame.IsProofElided) throw new InvalidBlockException(block, MissingProof);
                proofs.Add(frame.Proof);
            }
        }

        return proofs;
    }

    /// <summary>The dependency proof a block being produced accumulates, so a transaction that would leave it
    /// unbuildable is skipped rather than failing the whole build.</summary>
    internal sealed class Budget
    {
        private int _contentLength;

        /// <summary>Whether <paramref name="tx"/>'s segregated proofs fit beside those already included.</summary>
        /// <param name="addedLength">The length the transaction adds, to pass to <see cref="Include"/> once it is in the block.</param>
        /// <param name="error">Why the transaction does not fit, or <see langword="null"/>.</param>
        public bool TryFit(Transaction tx, out int addedLength, out string? error)
        {
            addedLength = 0;
            error = null;
            foreach (TxFrame frame in tx.Frames ?? [])
            {
                if (!frame.IsProofSegregated) continue;
                if (frame.IsProofElided)
                {
                    error = MissingProof;
                    return false;
                }

                addedLength += Rlp.LengthOf(frame.Proof.Span);
            }

            if (1 + Rlp.LengthOfSequence(_contentLength + addedLength) > Eip8141Constants.MaxDependencyProofBytes)
            {
                error = TooLarge;
                return false;
            }

            return true;
        }

        /// <summary>Records the proofs a transaction added once it is in the block.</summary>
        public void Include(int addedLength) => _contentLength += addedLength;
    }

    private static bool ExceedsGasLimit(Block block)
    {
        ulong remaining = block.Header.GasLimit;
        foreach (Transaction tx in block.Transactions)
        {
            if (!tx.SupportsFrames) continue;

            foreach (TxFrame frame in tx.Frames ?? [])
            {
                if (!frame.IsProofSegregated) continue;
                if (frame.ExecutionGasLimit > remaining) return true;
                remaining -= frame.ExecutionGasLimit;
            }
        }

        return false;
    }

    private static bool HasSegregatedProof(Block block)
    {
        foreach (Transaction tx in block.Transactions)
        {
            if (tx.SupportsFrames && FrameTxValidation.HasSegregatedProof(tx)) return true;
        }

        return false;
    }
}
