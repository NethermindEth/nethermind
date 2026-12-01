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
/// The EIP-8288 block <c>dependency_proof</c>: one recursive STARK proving the claims of the block's stripped proof frames.
/// </summary>
/// <remarks>
/// Encoded as <c>DEPENDENCY_PROOF_VERSION_AGGREGATED || stark_proof</c>, and as the empty string for a block that strips
/// no proof. The STARK proves <c>get_deps_hash</c> of the stripped frames' claims, each <c>(verifier, msg, key)</c> as
/// <c>(LEANSPHINCS_SCHEME, data_hash, verification_key_hash)</c>, under the protocol's <c>AGGREGATED_VK</c>.
/// </remarks>
public static class AggregatedDependencyProof
{
    public const string Malformed = "aggregated dependency proof is malformed";
    public const string InvalidStark = "aggregated dependency proof STARK does not verify";

    /// <summary>Encodes <paramref name="starkProof"/> as a dependency proof.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> starkProof)
    {
        byte[] proof = new byte[1 + starkProof.Length];
        proof[0] = Eip8288Constants.DependencyProofVersionAggregated;
        starkProof.CopyTo(proof.AsSpan(1));
        return proof;
    }

    /// <summary>The STARK of a dependency proof, if it is a non-empty aggregated one.</summary>
    public static bool TryDecode(byte[] proof, out ReadOnlyMemory<byte> starkProof)
    {
        bool isAggregated = proof is [Eip8288Constants.DependencyProofVersionAggregated, _, ..];
        starkProof = isAggregated ? proof.AsMemory(1) : default;
        return isAggregated;
    }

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

    /// <summary>Collects the claims of <paramref name="transactions"/>'s aggregatable proof frames that still carry their
    /// proofs, with the witness the prover takes for each, <c>PK.seed || PK.root || signature</c>.</summary>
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

                byte[] witness = new byte[Eip8288Constants.LeanSphincsWitnessBytes];
                frame.GetProofKey().CopyTo(witness);
                frame.Proof.Span.CopyTo(witness.AsSpan(ValueHash256.MemorySize));
                dependencies.Add(dependency);
                witnesses.Add(witness);
            }
        }

        return dependencies;
    }

    /// <summary>Checks <paramref name="proof"/>, which must be non-empty, against the stripped proof frames of
    /// <paramref name="block"/>, and marks each as proven.</summary>
    /// <exception cref="InvalidBlockException">The proof is malformed or its STARK does not verify.</exception>
    /// <exception cref="InvalidOperationException">The verifier failed rather than reject the STARK, so no verdict was reached.</exception>
    public static void Verify(Block block, byte[] proof, ILeanProofVerifier verifier)
    {
        if (!TryDecode(proof, out ReadOnlyMemory<byte> starkProof)) throw new InvalidBlockException(block, Malformed);

        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(StrippedDependencies(block.Transactions));
        if (!verifier.VerifyDependencyProof(in depsHash, Eip8288Constants.AggregatedVk, starkProof.Span))
            throw new InvalidBlockException(block, InvalidStark);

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
