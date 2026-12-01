// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

/// <summary>The EIP-8437 proof wrapper encoding and its checks against its transactions' proof frames.</summary>
[NonParallelizable] // Enables the process-wide FrameTxId.IsEnabled.
public class ProofWrapperTests
{
    private bool _idWasEnabled;

    [SetUp]
    public void EnableTheId()
    {
        _idWasEnabled = FrameTxId.IsEnabled;
        FrameTxId.IsEnabled = true;
    }

    [TearDown]
    public void RestoreTheId() => FrameTxId.IsEnabled = _idWasEnabled;

    [Test]
    public void Normalize_StripsOnlyTheAggregatableProofs_AndKeepsTheTxId()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB));

        Transaction decoded = Decode(ProofWrapperCodec.Normalize(tx)!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Hash, Is.EqualTo(tx.Hash));
            Assert.That(decoded.Frames![0].IsProofStripped, Is.True);
            Assert.That(decoded.Frames![1].IsProofStripped, Is.False);
            Assert.That(decoded.Frames![1].Data.ToArray(), Is.EqualTo(tx.Frames![1].Data.ToArray()));
        }
    }

    [Test]
    public void Normalize_DifferentLeanSphincsProofs_EncodeTheSame()
    {
        Transaction first = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB));
        Transaction second = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB));
        second.Frames![0] = FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes, fill: 0x42);

        Assert.That(ProofWrapperCodec.Normalize(second), Is.EqualTo(ProofWrapperCodec.Normalize(first)));
    }

    /// <summary>EIP-8437: proof bytes readable by execution, or committed to by a digest the aggregate does not show, are not
    /// omitted, so such a leanSPHINCS proof frame does not make a transaction aggregatable.</summary>
    [TestCase(FrameFlags.ProofRead)]
    [TestCase(FrameFlags.ProofCommit)]
    public void Normalize_ReadableOrCommittedLeanSphincsProof_IsNull(FrameFlags flags)
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB));
        TxFrame proof = tx.Frames![0];
        tx.Frames[0] = new TxFrame(proof.Mode, flags, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, proof.Data);

        Assert.That(ProofWrapperCodec.Normalize(tx), Is.Null);
    }

    /// <summary>EIP-8437: transactions whose signature hashes match but whose execution-observable proof bytes differ do not
    /// share a <c>tx-id</c>.</summary>
    [Test]
    public void TxId_ReadableProofBytesDiffer_DiffersWhileTheSignatureHashMatches()
    {
        static Transaction Readable(byte fill)
        {
            Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB));
            TxFrame proof = FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakA.Bytes, TestItem.KeccakB.Bytes, fill);
            tx.Frames![0] = new TxFrame(proof.Mode, FrameFlags.ProofRead, proof.Target, proof.ExecutionGasLimit, proof.StateGasLimit, proof.Value, proof.Data);
            return tx;
        }

        Transaction first = Readable(1);
        Transaction second = Readable(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxSigHash.ComputeValue(second), Is.EqualTo(FrameTxSigHash.ComputeValue(first)), "precondition");
            Assert.That(second.CalculateHash(), Is.Not.EqualTo(first.CalculateHash()));
        }
    }

    [Test]
    public void Normalize_WithoutAnAggregatableClaim_IsNull() =>
        Assert.That(ProofWrapperCodec.Normalize(FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true)), Is.Null);

    /// <summary>EIP-8070 elides a blob-carrying transaction's blob data in a wrapper; its commitments and cell proofs remain.</summary>
    [Test]
    public void Normalize_BlobTransaction_ElidesTheBlobDataOnly_AndDecodes()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        ProofWrapper wrapper = Wrapper(tx);

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(wrapper.Encoded, null, wrapper.Length, out ProofWrapper? decoded, out string? error);

        ShardBlobNetworkWrapper sidecar = (ShardBlobNetworkWrapper)decoded!.Transactions[0].NetworkWrapper!;
        ShardBlobNetworkWrapper original = (ShardBlobNetworkWrapper)tx.NetworkWrapper!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
            Assert.That(decoded.Transactions[0].Hash, Is.EqualTo(tx.Hash));
            Assert.That(sidecar.Blobs, Is.Empty);
            Assert.That(sidecar.Commitments, Is.EqualTo(original.Commitments));
            Assert.That(sidecar.Proofs, Is.EqualTo(original.Proofs));
        }
    }

    /// <summary>The encoding hash binds the blob metadata: a copy with the same consensus hash but other cell proofs does not
    /// resolve a compact reference.</summary>
    [Test]
    public void EncodingHash_BindsTheBlobMetadata()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0, proofFill: 1);
        Transaction other = FrameTxTestFrames.LeanSphincsBlobTx(0, proofFill: 2);
        ProofWrapper wrapper = Wrapper(tx);
        byte[] cachedOther = ProofWrapperCodec.Normalize(other)!;
        byte[] compact = ProofWrapperCodec.Encode(wrapper.EncodedTransactions, wrapper.Deps, wrapper.Proof, static _ => true);

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(compact,
            hash => hash == ProofWrapperCodec.EncodingHash(cachedOther) ? cachedOther : null, wrapper.Length, out _, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(other.Hash, Is.EqualTo(tx.Hash));
            Assert.That(ProofWrapperCodec.EncodingHash(cachedOther), Is.Not.EqualTo(ProofWrapperCodec.EncodingHash(wrapper.EncodedTransactions[0])));
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.CacheMiss));
        }
    }

    public enum SidecarDefect { BlobDataKept, CommitmentMismatch, MissingCellProofs }

    [TestCase(SidecarDefect.BlobDataKept)]
    [TestCase(SidecarDefect.CommitmentMismatch)]
    [TestCase(SidecarDefect.MissingCellProofs)]
    public void TryDecode_InvalidBlobSidecar_IsInvalid(SidecarDefect defect)
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsBlobTx(0);
        Transaction broken = Decode(ProofWrapperCodec.Normalize(tx)!);
        ShardBlobNetworkWrapper sidecar = (ShardBlobNetworkWrapper)broken.NetworkWrapper!;
        broken.NetworkWrapper = defect switch
        {
            SidecarDefect.BlobDataKept => tx.NetworkWrapper,
            SidecarDefect.CommitmentMismatch => new ShardBlobNetworkWrapper([], [new byte[CkzgLib.Ckzg.BytesPerCommitment]], sidecar.Proofs, ProofVersion.V1),
            _ => new ShardBlobNetworkWrapper([], sidecar.Commitments, sidecar.Proofs[..ShardBlobNetworkWrapper.BytesPerProof], ProofVersion.V1),
        };
        byte[] encoded = ProofWrapperCodec.Encode([TxDecoder.Instance.Encode(broken, ProofWrapperCodec.TransactionBehaviors)],
            Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx)), [1, 2, 3]);

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(encoded, null, encoded.Length, out _, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Invalid));
            Assert.That(error, Is.EqualTo(ProofWrapperCodec.InvalidBlobSidecar));
        }
    }

    [Test]
    public void TryDecode_RoundTripsTheCanonicalWrapper_AndDeduplicatesRepeatedClaims()
    {
        ProofWrapper wrapper = Wrapper(
            FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB), (TestItem.KeccakA, TestItem.KeccakB)),
            FrameTxTestFrames.LeanSphincsTx(1, withSecp256k1Claim: false, (TestItem.KeccakC, TestItem.KeccakD)));

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(wrapper.Encoded, null, wrapper.Length, out ProofWrapper? decoded, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Valid), error);
            Assert.That(decoded!.Hash, Is.EqualTo(wrapper.Hash));
            Assert.That(decoded.Deps, Has.Count.EqualTo(2), "a repeated claim is one dependency");
            Assert.That(decoded.DepsHash, Is.EqualTo(Eip8288Dependencies.ComputeDepsHash(decoded.Deps)));
            Assert.That(decoded.TxsHash, Is.EqualTo(ProofWrapperCodec.ComputeTxsHash(decoded.Manifest)));
            Assert.That(decoded.Transactions[0].Frames![0].IsProofStripped && decoded.Transactions[0].Frames![1].IsProofStripped, Is.True,
                "a repeated claim's frames are each stripped");
        }
    }

    [Test]
    public void TryDecode_CompactReferences_ReconstructTheCanonicalWrapper()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB));
        ProofWrapper wrapper = Wrapper(tx);
        // The requester's cache entry comes from its pooled copy, normalized.
        byte[] cached = ProofWrapperCodec.Normalize(tx)!;
        byte[] compact = ProofWrapperCodec.Encode(wrapper.EncodedTransactions, wrapper.Deps, wrapper.Proof, static _ => true);

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(compact,
            hash => hash == ProofWrapperCodec.EncodingHash(cached) ? cached : null, wrapper.Length, out ProofWrapper? decoded, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(compact, Has.Length.LessThan(wrapper.Length));
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Valid));
            Assert.That(decoded!.Hash, Is.EqualTo(wrapper.Hash));
        }
    }

    [TestCase(true, ProofWrapperCodec.Verdict.CacheMiss)]
    [TestCase(false, ProofWrapperCodec.Verdict.Malformed)]
    public void TryDecode_UnresolvedOrForbiddenReference(bool referencesAllowed, ProofWrapperCodec.Verdict expected)
    {
        ProofWrapper wrapper = Wrapper(FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB)));
        byte[] compact = ProofWrapperCodec.Encode(wrapper.EncodedTransactions, wrapper.Deps, wrapper.Proof, static _ => true);

        Assert.That(ProofWrapperCodec.TryDecode(compact, referencesAllowed ? static _ => null : null, wrapper.Length, out _, out _),
            Is.EqualTo(expected));
    }

    /// <summary>EIP-8437 bounds the bare <c>recursive-stark</c> by <c>MAX_DEPENDENCY_PROOF_BYTES</c>, with no version byte.</summary>
    [TestCase(Eip8288Constants.MaxDependencyProofBytes, ProofWrapperCodec.Verdict.Valid)]
    [TestCase(Eip8288Constants.MaxDependencyProofBytes + 1, ProofWrapperCodec.Verdict.Invalid)]
    public void TryDecode_BoundsTheBareProof(int proofLength, ProofWrapperCodec.Verdict expected)
    {
        ProofWrapper wrapper = Wrapper(FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB)));
        byte[] encoded = ProofWrapperCodec.Encode(wrapper.EncodedTransactions, wrapper.Deps, new byte[proofLength]);

        Assert.That(ProofWrapperCodec.TryDecode(encoded, null, encoded.Length, out _, out _), Is.EqualTo(expected));
    }

    [Test]
    public void TryDecode_ReconstructionBeyondTheAnnouncedLength_IsMalformed()
    {
        ProofWrapper wrapper = Wrapper(FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB)));

        Assert.That(ProofWrapperCodec.TryDecode(wrapper.Encoded, null, wrapper.Length - 1, out _, out _), Is.EqualTo(ProofWrapperCodec.Verdict.Malformed));
    }

    [Test]
    public void TryDecode_TransactionsOutOfHashOrder_AreMalformed()
    {
        ProofWrapper wrapper = Wrapper(
            FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: false, (TestItem.KeccakA, TestItem.KeccakB)),
            FrameTxTestFrames.LeanSphincsTx(1, withSecp256k1Claim: false, (TestItem.KeccakC, TestItem.KeccakD)));
        byte[] swapped = ProofWrapperCodec.Encode([wrapper.EncodedTransactions[1], wrapper.EncodedTransactions[0]], wrapper.Deps, wrapper.Proof);

        Assert.That(ProofWrapperCodec.TryDecode(swapped, null, swapped.Length, out _, out _), Is.EqualTo(ProofWrapperCodec.Verdict.Malformed));
    }

    /// <summary>Only an aggregatable proof frame may be stripped, so a wrapper transaction missing another proof is malformed.</summary>
    [Test]
    public void TryDecode_StrippedNonAggregatableProof_IsMalformed()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB));
        Transaction broken = Decode(ProofWrapperCodec.Normalize(tx)!);
        TxFrame secp256k1 = broken.Frames![1];
        broken.Frames[1] = TxFrame.CreateStripped(secp256k1.Mode, secp256k1.Flags, secp256k1.Target, secp256k1.ExecutionGasLimit, secp256k1.StateGasLimit,
            secp256k1.Value, secp256k1.Data[..TxFrame.ClaimLength], secp256k1.Proof.Length);
        byte[] encoded = ProofWrapperCodec.Encode([TxDecoder.Instance.Encode(broken, ProofWrapperCodec.TransactionBehaviors)],
            Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx)), [1, 2, 3]);

        Assert.That(ProofWrapperCodec.TryDecode(encoded, null, encoded.Length, out _, out _), Is.EqualTo(ProofWrapperCodec.Verdict.Malformed));
    }

    public enum Defect { RetainedCoveredProof, DepsMismatch, NoAggregatableClaim }

    [TestCase(Defect.RetainedCoveredProof, ProofWrapperCodec.CoveredProofRetained)]
    [TestCase(Defect.DepsMismatch, ProofWrapperCodec.DepsMismatch)]
    [TestCase(Defect.NoAggregatableClaim, ProofWrapperCodec.NotAggregatable)]
    public void TryDecode_DependencyRuleViolation_IsInvalidWithoutBlame(Defect defect, string expectedError)
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB));
        byte[] normalized = ProofWrapperCodec.Normalize(tx)!;
        Transaction broken = Decode(normalized);
        List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx));
        switch (defect)
        {
            case Defect.RetainedCoveredProof:
                // A second aggregatable proof frame, left inline, beside the stripped one.
                broken.Frames = [broken.Frames![0], FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakC.Bytes, TestItem.KeccakD.Bytes), .. broken.Frames[1..]];
                break;
            case Defect.DepsMismatch:
                deps = [new AggregatedDependency(TestItem.KeccakE.ValueHash256, TestItem.KeccakF.ValueHash256)];
                break;
            case Defect.NoAggregatableClaim:
                broken = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true);
                break;
        }

        byte[] encoded = ProofWrapperCodec.Encode([TxDecoder.Instance.Encode(broken, ProofWrapperCodec.TransactionBehaviors)], deps, [1, 2, 3]);

        ProofWrapperCodec.Verdict verdict = ProofWrapperCodec.TryDecode(encoded, null, encoded.Length, out _, out string? error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verdict, Is.EqualTo(ProofWrapperCodec.Verdict.Invalid));
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    [Test]
    public void VerifyProof_ChecksTheProofAgainstTheExactDependencyUnion_AndMarkCoveredMarksItsStrippedFrames()
    {
        FakeLeanProofVerifier verifier = new();
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, withSecp256k1Claim: true, (TestItem.KeccakA, TestItem.KeccakB));
        ProofWrapper wrapper = Wrapper(verifier, tx);
        ProofWrapper forged = Wrapper(tx);
        ProofWrapperCodec.TryDecode(wrapper.Encoded, null, wrapper.Length, out ProofWrapper? received, out _);

        ProofWrapperCodec.MarkCovered(received!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProofWrapperCodec.VerifyProof(wrapper, verifier), Is.True);
            Assert.That(ProofWrapperCodec.VerifyProof(forged, verifier), Is.False);
            Assert.That(received!.Transactions[0].Frames![0].IsProofAggregated, Is.True);
            Assert.That(received.Transactions[0].Frames![1].IsProofAggregated, Is.False);
            Assert.That(received.Transactions[0].Frames![1].Data.ToArray(), Is.EqualTo(tx.Frames![1].Data.ToArray()));
        }
    }

    /// <summary>A wrapper of <paramref name="transactions"/>, proven by <paramref name="verifier"/> or by a stand-in proof.</summary>
    internal static ProofWrapper Wrapper(FakeLeanProofVerifier? verifier, params Transaction[] transactions)
    {
        Array.Sort(transactions, static (left, right) => left.Hash!.CompareTo(right.Hash!));
        List<AggregatedDependency> deps = [];
        byte[][] encodings = new byte[transactions.Length][];
        for (int i = 0; i < transactions.Length; i++)
        {
            deps.AddRange(ProofWrapperCodec.AggregatedDependencies(transactions[i]));
            encodings[i] = ProofWrapperCodec.Normalize(transactions[i])!;
        }

        List<AggregatedDependency> canonical = Eip8288Dependencies.Canonicalize(deps);
        byte[] proof = verifier?.ProveDependencyProof(Eip8288Dependencies.ComputeDepsHash(canonical), Eip8288Constants.AggregatedVk, new AggregationInput())
            ?? [9, 9, 9];
        return ProofWrapperCodec.Create(encodings, transactions, canonical, proof);
    }

    private static ProofWrapper Wrapper(params Transaction[] transactions) => Wrapper(null, transactions);

    private static Transaction Decode(byte[] encoded)
    {
        Transaction tx = TxDecoder.Instance.DecodeCompleteNotNull(encoded, ProofWrapperCodec.TransactionBehaviors);
        return tx;
    }
}
