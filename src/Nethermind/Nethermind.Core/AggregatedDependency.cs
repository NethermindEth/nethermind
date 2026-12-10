// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Crypto;

namespace Nethermind.Core;

/// <summary>An EIP-8141 claim dependency as EIP-8288 aggregates it: its resolved message (<c>data_hash</c>) and the
/// leanSPHINCS public key that signs it (<c>verification_key</c>).</summary>
/// <remarks>Built only by <see cref="Eip8288Dependencies.Map"/>, which is the single claim-to-dependency mapping.</remarks>
// EIP8288-ISSUE: the spec's 32-byte verification_key_hash predates leanSPHINCS's 36-byte public keys; the dependency carries
// the key itself, signing msg || 0x00000000, and the frame's claim key keccak256(pk) is checked against it on the frame.
public readonly record struct AggregatedDependency(ValueHash256 Message, byte[] PublicKey)
{
    /// <summary>The 36-byte message the public key signs: <see cref="Message"/> padded with zeros.</summary>
    public byte[] SignedMessage
    {
        get
        {
            byte[] message = new byte[Eip8141Constants.LeanSphincsMessageSize];
            Message.Bytes.CopyTo(message);
            return message;
        }
    }

    public bool Equals(AggregatedDependency other) => Message == other.Message && PublicKey.AsSpan().SequenceEqual(other.PublicKey);

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Message);
        hash.AddBytes(PublicKey);
        return hash.ToHashCode();
    }

    /// <summary>Writes the <see cref="Eip8288Constants.DependencyLength"/> bytes <c>block_deps_hash</c> commits to:
    /// <c>msg || public key</c>.</summary>
    public void WriteTo(Span<byte> destination)
    {
        Message.Bytes.CopyTo(destination[..32]);
        PublicKey.CopyTo(destination[32..Eip8288Constants.DependencyLength]);
    }
}

/// <summary>EIP-8288 dependency-list operations shared by aggregation and block validation.</summary>
public static class Eip8288Dependencies
{
    /// <summary>The execution gas a stripped proof frame's limit must cover: the warm access of the
    /// <c>LEANSPHINCS_VERIFIER</c> protocol verifier and its fixed cost, which the aggregate stands in for.</summary>
    public const ulong StrippedFrameMinGas = Eip8038Constants.WarmAccess + Eip8141Constants.LeanSphincsVerifierGasCost;

    /// <summary>Whether EIP-8288 aggregates <paramref name="frame"/>'s claim, so a block may strip its proof.</summary>
    /// <remarks>Only an unflagged <c>LEANSPHINCS_VERIFIER</c> frame whose claim key is the Keccak-256 hash of its public key
    /// qualifies, so a stripped frame, which keeps that key, stays bound to the public key the aggregate proves.</remarks>
    public static bool IsAggregatable(TxFrame frame) =>
        frame.IsProof
        && frame.Flags == FrameFlags.None
        && frame.Target == Eip8141Constants.LeanSphincsVerifierAddress
        && frame.DataLength == TxFrame.ClaimLength + ProofLength
        && frame.Data.Length >= StrippedHeadLength
        && frame.ExecutionGasLimit >= StrippedFrameMinGas
        && ValueKeccak.Compute(PublicKey(frame)) == new ValueHash256(frame.GetProofKey());

    /// <summary>The length of an aggregatable frame's proof, <c>public key || signature</c>.</summary>
    public const int ProofLength = Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsSignatureSize;

    /// <summary>The data a stripped frame keeps: its claim, then the public key its proof opens with.</summary>
    public const int StrippedHeadLength = TxFrame.ClaimLength + Eip8141Constants.LeanSphincsPublicKeySize;

    /// <summary>The leanSPHINCS public key at the head of an aggregatable frame's proof, which a stripped frame keeps.</summary>
    public static ReadOnlySpan<byte> PublicKey(TxFrame frame) => frame.Proof.Span[..Eip8141Constants.LeanSphincsPublicKeySize];

    /// <summary>The leanSPHINCS signature of an aggregatable frame that still carries its proof.</summary>
    public static ReadOnlyMemory<byte> Signature(TxFrame frame) => frame.Proof[Eip8141Constants.LeanSphincsPublicKeySize..];

    /// <summary>Whether <paramref name="tx"/> has an aggregatable proof frame that still carries its proof.</summary>
    public static bool HasUnstrippedAggregatableFrame(Transaction tx)
    {
        foreach (TxFrame frame in tx.Frames ?? [])
        {
            if (!frame.IsProofStripped && IsAggregatable(frame)) return true;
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
        if (!HasUnstrippedAggregatableFrame(tx)) return tx;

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

    /// <summary>The stripped form of <paramref name="frame"/>, see <see cref="TxFrame.IsProofStripped"/>: it keeps its claim
    /// and public key, and drops only the signature.</summary>
    public static TxFrame Strip(TxFrame frame) =>
        TxFrame.CreateStripped(frame.Mode, frame.Flags, frame.Target, frame.ExecutionGasLimit, frame.StateGasLimit, frame.Value,
            frame.Data[..StrippedHeadLength], frame.ProofLength);

    /// <summary>Maps an aggregatable proof frame's public key and resolved message to its EIP-8288 dependency.</summary>
    /// <remarks>A proof frame's <c>(verifier, msg, public key)</c> is EIP-8288's <c>(scheme, data_hash, verification_key)</c>,
    /// a zero <c>msg</c> resolving to the canonical signature hash.</remarks>
    public static AggregatedDependency Map(ReadOnlySpan<byte> publicKey, in ValueHash256 resolvedMsg) => new(resolvedMsg, publicKey.ToArray());

    /// <summary>Spec <c>get_deps_hash</c>: <c>keccak256(concat(msg || key))</c> over the canonical dependencies.</summary>
    /// <remarks>The EIP's message-then-key order; leanVM sorts its claims key-then-message, which only this hash sees.</remarks>
    public static ValueHash256 ComputeDepsHash(IReadOnlyList<AggregatedDependency> dependencies)
    {
        KeccakHash hash = KeccakHash.Create();
        Span<byte> dependency = stackalloc byte[Eip8288Constants.DependencyLength];
        foreach (AggregatedDependency canonical in Canonicalize(dependencies))
        {
            canonical.WriteTo(dependency);
            hash.Update(dependency);
        }

        return hash.GenerateValueHash();
    }

    /// <summary>Sorts by message then key, EIP-8288's byte-lexicographic order, and deduplicates.</summary>
    public static List<AggregatedDependency> Canonicalize(IEnumerable<AggregatedDependency> dependencies)
    {
        List<AggregatedDependency> result = [.. dependencies];
        result.Sort(static (left, right) =>
        {
            int comparison = left.Message.CompareTo(right.Message);
            return comparison != 0 ? comparison : left.PublicKey.AsSpan().SequenceCompareTo(right.PublicKey);
        });
        int unique = 0;
        for (int i = 0; i < result.Count; i++)
        {
            if (unique == 0 || result[i] != result[unique - 1]) result[unique++] = result[i];
        }

        result.RemoveRange(unique, result.Count - unique);
        return result;
    }
}
