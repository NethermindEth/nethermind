// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>
/// The EIP-8288 block <c>dependency_proof</c>: one leanVM aggregate proving the claims of the block's stripped proof frames.
/// </summary>
/// <remarks>
/// The bare aggregate, without its claims or a version byte, and the empty string for a block that strips no proof. It
/// proves exactly the leanSPHINCS claims <c>(key, msg)</c> of the stripped frames' dependencies, which every node derives
/// from the block, and which the header commits to as <c>block_deps_hash</c>.
/// </remarks>
public static class AggregatedDependencyProof
{
    public const string InvalidProof = "aggregated dependency proof does not verify";
    public const string DepsHashMismatch = "block_deps_hash does not commit to the stripped proof frames' dependencies";
    public const string TooManyDependencies = "block strips more than MAX_AGGREGATED_DEPS dependencies";

    /// <summary>The canonical dependencies of the stripped proof frames of <paramref name="transactions"/>.</summary>
    public static List<AggregatedDependency> StrippedDependencies(IReadOnlyList<Transaction> transactions)
    {
        List<AggregatedDependency> dependencies = [];
        foreach (Transaction tx in transactions)
        {
            if (tx.Type != TxType.FrameTx) continue;

            ValueHash256? sigHash = null;
            foreach (TxFrame frame in tx.Frames!)
            {
                if (frame.IsProofStripped) dependencies.Add(Dependency(tx, frame, ref sigHash));
            }
        }

        return Eip8288Dependencies.Canonicalize(dependencies);
    }

    /// <summary>Spec <c>get_deps_hash(block_dependencies(block))</c>: the <c>block_deps_hash</c> of <paramref name="transactions"/>.</summary>
    public static Hash256 DepsHash(IReadOnlyList<Transaction> transactions) =>
        new(Eip8288Dependencies.ComputeDepsHash(StrippedDependencies(transactions)));

    /// <summary>Collects the claims of <paramref name="transactions"/>'s aggregatable proof frames that still carry their
    /// proofs, with the leanSPHINCS signature of each.</summary>
    /// <returns>The distinct dependencies, index for index with <paramref name="witnesses"/>.</returns>
    public static List<AggregatedDependency> Strippable(IReadOnlyList<Transaction> transactions, out List<ReadOnlyMemory<byte>> witnesses)
    {
        List<AggregatedDependency> dependencies = [];
        HashSet<AggregatedDependency> seen = [];
        witnesses = [];
        foreach (Transaction tx in transactions)
        {
            if (tx.Type != TxType.FrameTx) continue;

            ValueHash256? sigHash = null;
            foreach (TxFrame frame in tx.Frames!)
            {
                if (frame.IsProofStripped || !Eip8288Dependencies.IsAggregatable(frame)) continue;

                AggregatedDependency dependency = Dependency(tx, frame, ref sigHash);
                if (!seen.Add(dependency)) continue;

                dependencies.Add(dependency);
                witnesses.Add(frame.Proof);
            }
        }

        return dependencies;
    }

    /// <summary>Checks <paramref name="proof"/> against <paramref name="dependencies"/>, the non-empty dependencies of
    /// <paramref name="block"/>'s stripped proof frames, and marks each frame as proven.</summary>
    /// <exception cref="InvalidBlockException">The proof is not an aggregate of exactly those claims.</exception>
    /// <exception cref="InvalidOperationException">The verifier failed rather than reject the proof, so no verdict was reached.</exception>
    public static void Verify(Block block, byte[] proof, IReadOnlyList<AggregatedDependency> dependencies, ILeanProofVerifier verifier)
    {
        if (!verifier.VerifyAggregate(proof, dependencies)) throw new InvalidBlockException(block, InvalidProof);
        MarkProven(block);
    }

    /// <summary>Marks the stripped proof frames of <paramref name="block"/> as proven by its dependency proof.</summary>
    public static void MarkProven(Block block)
    {
        foreach (Transaction tx in block.Transactions)
        {
            if (tx.Type == TxType.FrameTx) Eip8288Dependencies.MarkAggregated(tx);
        }
    }

    /// <summary>A copy of <paramref name="tx"/>, with its hash, whose aggregatable proof frames with a dependency in
    /// <paramref name="covered"/> are stripped; the transaction itself when it has none.</summary>
    public static Transaction StripCovered(Transaction tx, IReadOnlySet<AggregatedDependency> covered)
    {
        if (tx.Type != TxType.FrameTx) return tx;

        TxFrame[]? frames = null;
        ValueHash256? sigHash = null;
        for (int i = 0; i < tx.Frames!.Length; i++)
        {
            TxFrame frame = tx.Frames[i];
            if (frame.IsProofStripped || !Eip8288Dependencies.IsAggregatable(frame) || !covered.Contains(Dependency(tx, frame, ref sigHash))) continue;
            (frames ??= (TxFrame[])tx.Frames.Clone())[i] = Eip8288Dependencies.Strip(frame);
        }

        if (frames is null) return tx;

        Transaction stripped = new();
        tx.CopyTo(stripped, copyHash: true);
        stripped.Frames = frames;
        stripped.ClearLengthCache();
        return stripped;
    }

    /// <summary>The dependency of an aggregatable proof frame of <paramref name="tx"/>, its zero <c>msg</c> resolved to
    /// <paramref name="sigHash"/>, which is computed once per transaction.</summary>
    internal static AggregatedDependency Dependency(Transaction tx, TxFrame frame, ref ValueHash256? sigHash)
    {
        ValueHash256 msg = frame.ProvesSigHash ? sigHash ??= FrameTxSigHash.ComputeValue(tx) : new ValueHash256(frame.GetProofMsg());
        return Eip8288Dependencies.Map(new ValueHash256(frame.GetProofKey()), msg);
    }
}
