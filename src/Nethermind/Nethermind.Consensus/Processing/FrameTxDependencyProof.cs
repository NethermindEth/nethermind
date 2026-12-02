// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.Processing;

/// <summary>
/// The segregated proofs <c>dependency_proof</c>: the proofs of the block's segregated proof frames, which the block's
/// transactions carry elided.
/// </summary>
/// <remarks>Encoded as <c>rlp([proof, ...])</c>, the proofs in block order: transaction order, then frame order, one per
/// proof frame without <c>PROOF_READ_FLAG</c>, with no deduplication. A block without such a frame carries the empty
/// proof.</remarks>
/// <param name="ecdsa">Recovers the signers of the re-joined secp256k1 proofs ahead of execution; without it they are
/// recovered as they execute.</param>
public sealed class FrameTxDependencyProof(IEthereumEcdsa? ecdsa = null) : IDependencyProofHandler
{
    public const string Malformed = "dependency proof is malformed";
    public const string ProofCountMismatch = "dependency proof must carry exactly one proof per segregated proof frame";
    public const string ProofMismatch = "dependency proof does not match its proof frame's length or digest";
    public const string MissingProof = "frame transaction does not carry the proof of a segregated proof frame";
    public const string VerifierGasExceedsBlockGasLimit = "segregated proof verification exceeds the block gas limit";

    private static readonly RlpLimit ProofsCountLimit = RlpLimit.For<Block>(Eip8141Constants.MaxDependencyProofBytes, nameof(Block.DependencyProof));

    /// <inheritdoc/>
    public bool IsActive(IReleaseSpec spec) => spec.IsDependencyProofEnabled;

    public int MaxBytes => Eip8141Constants.MaxDependencyProofBytes;

    /// <summary>Encodes <paramref name="proofs"/> as a dependency proof, the empty one when there are none.</summary>
    public static byte[] Encode(IReadOnlyList<ReadOnlyMemory<byte>> proofs)
    {
        if (proofs.Count == 0) return [];

        int contentLength = 0;
        foreach (ReadOnlyMemory<byte> proof in proofs) contentLength += Rlp.LengthOf(proof.Span);

        byte[] dependencyProof = new byte[Rlp.LengthOfSequence(contentLength)];
        RlpWriter writer = RlpWriter.ContentWriter(dependencyProof);
        RlpSequence sequence = writer.StartSequence(contentLength);
        foreach (ReadOnlyMemory<byte> proof in proofs) writer.Encode(proof.Span);
        writer.EndSequence(sequence);
        return dependencyProof;
    }

    /// <summary>Decodes a dependency proof into its proofs.</summary>
    /// <remarks>A block without proofs carries the empty proof, so a proof listing none is malformed.</remarks>
    public static bool TryDecode(byte[] dependencyProof, out byte[][] proofs)
    {
        proofs = [];
        if (dependencyProof.Length == 0) return true;
        try
        {
            RlpReader reader = new(dependencyProof);
            proofs = reader.DecodeByteArrays(ProofsCountLimit);
            return !reader.HasNext && proofs.Length != 0;
        }
        catch (RlpReaderException)
        {
            return false;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Re-joins each segregated proof frame with its proof, which its transaction's execution then verifies. Every
    /// check runs before any frame is re-joined, so a block that fails one is left as it was. A frame that still carries a
    /// proof, as one the node produced, takes the block's instead, once it has the same length and digest. A proof frame's
    /// verifier is pure and the frame is charged its full limit, so where its proof comes from changes nothing else in how
    /// the transaction executes (EIP-8141 § Aggregation).</remarks>
    /// <exception cref="InvalidOperationException">A trusted block arrived without the proof its elided frames need, so it
    /// cannot execute.</exception>
    public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
    {
        if (proof is null)
        {
            // A trusted block, as one traced, cannot execute its elided frames without their proofs.
            return HasStrippedProof(block)
                ? throw new InvalidOperationException($"{BlockDependencyProof.Unavailable} for block {block.ToString(Block.Format.Short)}")
                : null;
        }

        // Each segregated proof frame is charged its full limit, so a valid block never needs more verifier gas than its
        // own gas limit; checked before any verifier runs, as a bound on their work.
        if (ExceedsGasLimit(block)) throw new InvalidBlockException(block, VerifierGasExceedsBlockGasLimit);
        // Counted before decoding, so a proof listing more proofs than the block has frames for allocates nothing for them.
        if (CountProofs(proof) is { } listed && listed != CountSegregatedProofs(block)) throw new InvalidBlockException(block, ProofCountMismatch);
        if (!IsWellFormed(proof)) throw new InvalidBlockException(block, Malformed);

        // Read in place: each proof is copied only into the frame it re-joins.
        RlpReader proofs = new(ReadOnlySpan<byte>.Empty);
        if (proof.Length != 0) proofs = new RlpReader(proof).EnterSequence(out _);

        Transaction[] transactions = block.Transactions;
        TxFrame[]?[] joined = new TxFrame[]?[transactions.Length];
        int next = 0;
        for (int i = 0; i < transactions.Length; i++)
        {
            if (!transactions[i].SupportsFrames || transactions[i].Frames is not { } frames) continue;

            for (int f = 0; f < frames.Length; f++)
            {
                if (!frames[f].IsProofSegregated) continue;
                if (!proofs.HasNext) throw new InvalidBlockException(block, ProofCountMismatch);

                TxFrame elided = frames[f].IsProofStripped ? frames[f] : frames[f].Strip();
                (joined[i] ??= (TxFrame[])frames.Clone())[f] = elided.WithProof(proofs.DecodeByteArraySpan())
                    ?? throw new InvalidBlockException(block, ProofMismatch);
                next++;
            }
        }

        if (proofs.HasNext) throw new InvalidBlockException(block, ProofCountMismatch);
        if (next == 0) return null;

        TxFrame[]?[] originals = new TxFrame[]?[transactions.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            if (joined[i] is not { } frames) continue;

            // The block form and so the hash are unchanged.
            originals[i] = transactions[i].Frames;
            transactions[i].Frames = frames;
            transactions[i].ClearLengthCache();
        }

        // Sender recovery ran on the elided frames, which have no signature to recover.
        if (ecdsa is not null) RecoverSecp256k1Proofs(ecdsa, transactions, originals);
        return new Restore(transactions, originals);
    }

    /// <inheritdoc/>
    /// <remarks>Collects the transactions' segregated proofs.</remarks>
    public byte[] Build(Block block)
    {
        byte[] dependencyProof = Encode(CollectProofs(block));
        if (dependencyProof.Length > Eip8141Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, BlockDependencyProof.TooLarge);
        return dependencyProof;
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
        if (dependencyProof.Length > Eip8141Constants.MaxDependencyProofBytes) throw new InvalidBlockException(block, BlockDependencyProof.TooLarge);
        if (proofHash != Keccak.Compute(dependencyProof)) throw new InvalidBlockException(block, BlockDependencyProof.HashMismatch);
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
                if (frame.IsProofStripped) throw new InvalidBlockException(block, MissingProof);
                proofs.Add(frame.Proof);
            }
        }

        return proofs;
    }

    private static void RecoverSecp256k1Proofs(IEthereumEcdsa ecdsa, Transaction[] transactions, TxFrame[]?[] rejoined) =>
        ParallelUnbalancedWork.For(0, transactions.Length, (ecdsa, transactions, rejoined), static (i, state) =>
        {
            if (state.rejoined[i] is not null) RecoverSignatures.RecoverSecp256k1Proofs(state.ecdsa, state.transactions[i]);
            return state;
        });

    /// <summary>Gives the transactions back the frames <see cref="Attach"/> replaced, so the block, which caches and
    /// lookups share, keeps no proof it did not arrive with.</summary>
    private sealed class Restore(Transaction[] transactions, TxFrame[]?[] originals) : IDisposable
    {
        public void Dispose()
        {
            for (int i = 0; i < originals.Length; i++)
            {
                if (originals[i] is not { } frames) continue;

                transactions[i].Frames = frames;
                transactions[i].ClearLengthCache();
            }
        }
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
                if (frame.IsProofStripped)
                {
                    error = MissingProof;
                    return false;
                }

                addedLength += Rlp.LengthOf(frame.Proof.Span);
            }

            if (Rlp.LengthOfSequence(_contentLength + addedLength) > Eip8141Constants.MaxDependencyProofBytes)
            {
                error = BlockDependencyProof.TooLarge;
                return false;
            }

            return true;
        }

        /// <summary>Records the proofs a transaction added once it is in the block.</summary>
        public void Include(int addedLength) => _contentLength += addedLength;
    }

    /// <summary>Whether <paramref name="dependencyProof"/> decodes as <see cref="TryDecode"/> decodes it, without copying its
    /// proofs.</summary>
    private static bool IsWellFormed(byte[] dependencyProof)
    {
        if (dependencyProof.Length == 0) return true;

        try
        {
            RlpReader reader = new(dependencyProof);
            RlpReader proofs = reader.EnterSequence(out int length);
            if (proofs.CountItems(ProofsCountLimit) == 0) return false;
            while (proofs.HasNext) proofs.DecodeByteArraySpan();
            reader.ExitSequence(in proofs, length);
            return !reader.HasNext;
        }
        catch (RlpReaderException)
        {
            return false;
        }
    }

    /// <returns>The number of proofs <paramref name="dependencyProof"/> lists, or <see langword="null"/> when it is malformed.</returns>
    private static int? CountProofs(byte[] dependencyProof)
    {
        if (dependencyProof.Length == 0) return 0;

        try
        {
            RlpReader reader = new(dependencyProof);
            return reader.EnterSequence(out _).CountItems(ProofsCountLimit);
        }
        catch (RlpReaderException)
        {
            return null;
        }
    }

    private static int CountSegregatedProofs(Block block)
    {
        int count = 0;
        foreach (Transaction tx in block.Transactions)
        {
            if (!tx.SupportsFrames) continue;

            foreach (TxFrame frame in tx.Frames ?? [])
            {
                if (frame.IsProofSegregated) count++;
            }
        }

        return count;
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

    private static bool HasStrippedProof(Block block)
    {
        foreach (Transaction tx in block.Transactions)
        {
            if (tx.SupportsFrames && FrameTxValidation.HasStrippedProof(tx)) return true;
        }

        return false;
    }
}
