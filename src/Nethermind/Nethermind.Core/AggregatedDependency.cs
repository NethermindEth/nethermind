// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;

namespace Nethermind.Core;

/// <summary>An EIP-8141 claim dependency as EIP-8288 aggregates it: its resolved message (<c>data_hash</c>) and public key
/// <c>PK.seed || PK.root</c> (<c>verification_key_hash</c>).</summary>
/// <remarks>Built only by <see cref="Eip8288Dependencies.Map"/>, which is the single claim-to-dependency mapping.</remarks>
public readonly record struct AggregatedDependency(ValueHash256 Message, ValueHash256 PublicKey)
{
    /// <summary>Writes the 96-byte triple the recursive guest takes: <c>bytes32_be(LEANSPHINCS_SCHEME) || data_hash || verification_key</c>.</summary>
    public void WriteTo(Span<byte> destination)
    {
        destination[..31].Clear();
        destination[31] = Eip8288Constants.LeanSphincsScheme;
        Message.Bytes.CopyTo(destination[32..64]);
        PublicKey.Bytes.CopyTo(destination[64..96]);
    }
}

/// <summary>EIP-8288 dependency-list operations shared by aggregation and block validation.</summary>
public static class Eip8288Dependencies
{
    /// <summary>The execution gas a stripped proof frame's limit must cover: the warm access of the
    /// <c>LEANSPHINCS_VERIFIER</c> precompile and its fixed cost, which the aggregate stands in for.</summary>
    public const ulong StrippedFrameMinGas = Eip8038Constants.WarmAccess + Eip8141Constants.LeanSphincsVerifierGasCost;

    /// <summary>Whether EIP-8288 aggregates <paramref name="frame"/>'s claim, so a block may strip its proof.</summary>
    /// <remarks>Only a proof frame targeting <c>LEANSPHINCS_VERIFIER</c>, the one verifier the recursive guest checks, with a
    /// proof of the signature's length and a limit that covers the verifier. <c>PROOF_READ_FLAG</c> keeps the bytes for
    /// <c>VERIFY</c> code, and the guest does not show that a proof hashes to a <c>PROOF_COMMIT_FLAG</c> digest, so either
    /// flag keeps the proof inline.</remarks>
    public static bool IsAggregatable(TxFrame frame) =>
        frame.IsProof
        && (frame.Flags & TxFrame.ProofFlagsMask) == 0
        && frame.Target == Eip8141Constants.LeanSphincsVerifierAddress
        && frame.Data.Length == TxFrame.ClaimLength + Eip8141Constants.LeanSphincsSignatureSize
        && frame.ExecutionGasLimit >= StrippedFrameMinGas;

    /// <summary>Whether <paramref name="tx"/> has an aggregatable proof frame that still carries its proof.</summary>
    public static bool HasStrippableFrame(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (!frame.IsProofStripped && IsAggregatable(frame)) return true;
        }

        return false;
    }

    /// <summary>Whether <paramref name="tx"/> has a stripped proof frame, which only an EIP-8288 aggregate proves.</summary>
    public static bool HasStrippedFrame(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (frame.IsProofStripped) return true;
        }

        return false;
    }

    /// <summary>Marks the stripped proof frames of <paramref name="tx"/> as proven by a verified EIP-8288 aggregate.</summary>
    public static void MarkAggregated(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (frame.IsProofStripped) frame.IsProofAggregated = true;
        }
    }

    /// <summary>A copy of <paramref name="tx"/>, with its hash, whose aggregatable proof frames are stripped; the
    /// transaction itself when it has none left to strip.</summary>
    public static Transaction Strip(Transaction tx)
    {
        if (!HasStrippableFrame(tx)) return tx;

        TxFrame[] frames = (TxFrame[])tx.Frames!.Clone();
        for (int i = 0; i < frames.Length; i++)
        {
            if (!frames[i].IsProofStripped && IsAggregatable(frames[i])) frames[i] = Strip(frames[i]);
        }

        Transaction stripped = new();
        tx.CopyTo(stripped, copyHash: true);
        stripped.Frames = frames;
        stripped.ClearLengthCache();
        return stripped;
    }

    /// <summary>The stripped form of <paramref name="frame"/>, see <see cref="TxFrame.IsProofStripped"/>.</summary>
    public static TxFrame Strip(TxFrame frame)
    {
        byte[] data = new byte[frame.Data.Length];
        frame.Data.Span[..TxFrame.ClaimLength].CopyTo(data);
        return new TxFrame(frame.Mode, frame.Flags, frame.Target, frame.ExecutionGasLimit, frame.StateGasLimit, frame.Value, data)
        {
            IsProofStripped = true
        };
    }

    /// <summary>Maps an aggregatable proof frame's claim, its key and resolved message, to its EIP-8288 dependency.</summary>
    /// <remarks>A proof frame's <c>(verifier, msg, key)</c> is EIP-8288's <c>(scheme, data_hash, verification_key_hash)</c>,
    /// a zero <c>msg</c> resolving to the canonical signature hash.</remarks>
    public static AggregatedDependency Map(in ValueHash256 key, in ValueHash256 resolvedMsg) => new(resolvedMsg, key);

    /// <summary>Spec <c>get_deps_hash</c>: <c>DEPS_HASH</c> over the canonical dependencies' 96-byte triples.</summary>
    /// <remarks>EIP-8288 leaves <c>DEPS_HASH</c> TBD; this uses Keccak-256 over the triples, as the pinned recursive guest
    /// commits its dependency digest.</remarks>
    public static ValueHash256 ComputeDepsHash(IReadOnlyList<AggregatedDependency> dependencies)
    {
        KeccakHash hash = KeccakHash.Create();
        Span<byte> triple = stackalloc byte[Eip8288Constants.DependencyTripleLength];
        foreach (AggregatedDependency dependency in Canonicalize(dependencies))
        {
            dependency.WriteTo(triple);
            hash.Update(triple);
        }

        return hash.GenerateValueHash();
    }

    /// <summary>Sorts by message then key, as the guest orders triples of one scheme, and deduplicates.</summary>
    public static List<AggregatedDependency> Canonicalize(IEnumerable<AggregatedDependency> dependencies)
    {
        List<AggregatedDependency> result = [.. dependencies];
        result.Sort(static (left, right) =>
        {
            int comparison = left.Message.CompareTo(right.Message);
            return comparison != 0 ? comparison : left.PublicKey.CompareTo(right.PublicKey);
        });
        int unique = 0;
        for (int i = 0; i < result.Count; i++)
        {
            if (unique == 0 || result[i] != result[unique - 1]) result[unique++] = result[i];
        }

        result.RemoveRange(unique, result.Count - unique);
        return result;
    }

    /// <summary>EIP-8288 discards: the dependencies the input proofs cover that the statement does not retain, in canonical order.</summary>
    /// <exception cref="ArgumentException">A retained dependency is not covered by the input proofs.</exception>
    public static List<AggregatedDependency> DiscardDependencies(IEnumerable<AggregatedDependency> inputDeps, IEnumerable<AggregatedDependency> retainedDeps)
    {
        HashSet<AggregatedDependency> inputs = [.. inputDeps];
        HashSet<AggregatedDependency> retained = [.. retainedDeps];
        if (!retained.IsSubsetOf(inputs))
            throw new ArgumentException("Retained dependencies must be covered by the input proofs.", nameof(retainedDeps));
        inputs.ExceptWith(retained);
        return Canonicalize(inputs);
    }
}
