// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading.Tasks;
using CkzgLib;
using Nethermind.Crypto;
using NUnit.Framework;

namespace Nethermind.Core.Test.Crypto;

public class BlobProofsManagerTests
{
    [OneTimeSetUp]
    public Task SetUp() => KzgPolynomialCommitments.InitializeAsync();

    [Test]
    public void Rejects_missing_versioned_hash([Values] ProofVersion version)
    {
        IBlobProofsManager manager = IBlobProofsManager.For(version);
        ShardBlobNetworkWrapper wrapper = manager.AllocateWrapper(new byte[Ckzg.BytesPerBlob]);

        Assert.That(manager.ValidateHashes(wrapper, [null!]), Is.False);
    }

    [Test]
    public void Empty_bundle_has_valid_proofs_only_without_stray_commitments_or_proofs(
        [Values] ProofVersion version,
        [Values] bool hasCommitment,
        [Values] bool hasProof)
    {
        byte[][] commitments = hasCommitment ? [new byte[Ckzg.BytesPerCommitment]] : [];
        byte[] proofs = hasProof ? new byte[Ckzg.BytesPerProof] : [];

        ShardBlobNetworkWrapper wrapper = new([], commitments, proofs, version);

        Assert.That(IBlobProofsManager.For(version).ValidateProofs(wrapper), Is.EqualTo(!hasCommitment && !hasProof));
    }
    [TestCase(ProofVersion.V0, true, false, false)]
    [TestCase(ProofVersion.V0, false, true, false)]
    [TestCase(ProofVersion.V0, true, true, false)]
    [TestCase(ProofVersion.V1, false, false, true)]
    [TestCase(ProofVersion.V1, true, false, false)]
    [TestCase(ProofVersion.V1, false, true, false)]
    [TestCase(ProofVersion.V1, true, true, false)]
    public void Empty_bundle_has_valid_proofs_only_without_stray_commitments_or_proofs(
        ProofVersion version,
        bool hasCommitment,
        bool hasProof,
        bool expected)
    {
        byte[][] commitments = hasCommitment ? [new byte[Ckzg.BytesPerCommitment]] : [];
        byte[] proofs = hasProof ? new byte[Ckzg.BytesPerProof] : [];

        ShardBlobNetworkWrapper wrapper = new([], commitments, proofs, version);

        Assert.That(IBlobProofsManager.For(version).ValidateProofs(wrapper), Is.EqualTo(expected));
    }

    [TestCase(1, -1, TestName = "V1_single_blob_valid")]
    [TestCase(2, -1, TestName = "V1_two_blobs_valid_single_batch")]
    [TestCase(2, 1, TestName = "V1_two_blobs_rejects_tampered_blob")]
    [TestCase(6, -1, TestName = "V1_multi_blob_valid_across_chunks")]
    [TestCase(6, 0, TestName = "V1_multi_blob_rejects_tampered_first_blob")]
    [TestCase(6, 3, TestName = "V1_multi_blob_rejects_tampered_middle_blob")]
    [TestCase(6, 5, TestName = "V1_multi_blob_rejects_tampered_last_blob")]
    public void V1_multi_blob_proof_generation_and_chunked_validation(int blobCount, int tamperedBlobIndex)
    {
        IBlobProofsManager manager = IBlobProofsManager.For(ProofVersion.V1);
        ShardBlobNetworkWrapper wrapper = BuildValidV1Wrapper(blobCount);

        if (tamperedBlobIndex >= 0)
        {
            wrapper.Blobs[tamperedBlobIndex][31] ^= 0x01;
        }

        Assert.That(manager.ValidateProofs(wrapper), Is.EqualTo(tamperedBlobIndex < 0));
    }

    [TestCase(4, -1, TestName = "Multi_blob_sparse_cells_single_batch_valid_and_recover")]
    [TestCase(8, -1, TestName = "Multi_blob_sparse_cells_chunked_valid_and_recover")]
    [TestCase(8, 0, TestName = "Multi_blob_sparse_cells_reject_tampered_first_chunk")]
    [TestCase(8, 511, TestName = "Multi_blob_sparse_cells_reject_tampered_last_chunk")]
    public void Multi_blob_sparse_cell_validation_and_parallel_recovery(int blobCount, int tamperedCellIndex)
    {
        ShardBlobNetworkWrapper fullWrapper = BuildValidV1Wrapper(blobCount);

        int[] evenIndices = new int[BlobCellsHelper.RequiredCellsForRecovery];
        for (int i = 0; i < evenIndices.Length; i++)
        {
            evenIndices[i] = i * 2;
        }

        BlobCellMask sparseMask = BlobCellMask.FromIndices(evenIndices);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(fullWrapper, sparseMask, out byte[][] sparseCells), Is.True);

        if (tamperedCellIndex >= 0)
        {
            sparseCells[tamperedCellIndex][31] ^= 0x01;
        }

        ShardBlobNetworkWrapper sparseWrapper = fullWrapper with
        {
            Blobs = [],
            CellMask = sparseMask,
            Cells = sparseCells,
        };

        if (tamperedCellIndex >= 0)
        {
            Assert.That(BlobCellsHelper.ValidateCells(sparseWrapper), Is.False);
            return;
        }

        bool cellsValid = BlobCellsHelper.ValidateCells(sparseWrapper);
        bool recoveredOk = BlobCellsHelper.TryRecoverBlobsFromVerifiedCells(sparseWrapper, out ShardBlobNetworkWrapper recovered);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cellsValid, Is.True);
            Assert.That(recoveredOk, Is.True);
            Assert.That(recovered.Blobs, Is.EqualTo(fullWrapper.Blobs));
            Assert.That(recovered.Proofs, Is.SameAs(fullWrapper.Proofs));
            Assert.That(recovered.CellMask, Is.EqualTo(BlobCellMask.Empty));
            Assert.That(recovered.Cells, Is.Null);
        }
    }

    [TestCase(2, 64, 0, 64)]
    [TestCase(2, 64, 0, 100)]
    [TestCase(2, 64, 1, 127)]
    [TestCase(2, 127, 1, 127)]
    [TestCase(1, 127, -1, -1)]
    [TestCase(2, 128, -1, -1)]
    public void Recovery_checks_proofs_for_missing_cells(int blobCount, int supplied, int badBlob, int badCell)
    {
        ShardBlobNetworkWrapper full = BuildValidV1Wrapper(blobCount);
        int[] indices = new int[supplied];
        for (int i = 0; i < supplied; i++) indices[i] = i;
        BlobCellMask mask = BlobCellMask.FromIndices(indices);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(full, mask, out byte[][] cells), Is.True);
        ShardBlobNetworkWrapper sparse = full with { Blobs = [], Cells = cells, CellMask = mask, Proofs = [.. full.Proofs] };
        if (badBlob >= 0)
        {
            int target = badBlob * Ckzg.CellsPerExtBlob + badCell;
            int source = badCell == 127 ? target - 1 : target + 1;
            Span<byte> proof = sparse.Proofs.AsSpan(target * Ckzg.BytesPerProof, Ckzg.BytesPerProof);
            Span<byte> other = sparse.Proofs.AsSpan(source * Ckzg.BytesPerProof, Ckzg.BytesPerProof);
            Assert.That(proof.SequenceEqual(other), Is.False);
            other.CopyTo(proof);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(BlobCellsHelper.ValidateCells(sparse), Is.True);
            bool ok = BlobCellsHelper.TryRecoverBlobsFromVerifiedCells(sparse, out ShardBlobNetworkWrapper recovered);
            Assert.That(ok, Is.EqualTo(badBlob < 0));
            if (ok) Assert.That(recovered.Blobs, Is.EqualTo(full.Blobs));
        }
    }

    [Test]
    public void Unverified_recovery_recomputes_proofs_and_rejects_cells_of_another_blob(
        [Values(64, 100)] int supplied,
        [Values] bool cellOfAnotherBlob)
    {
        ShardBlobNetworkWrapper full = BuildValidV1Wrapper(2);
        BlobCellMask mask = BlobCellMask.FromIndices([.. Enumerable.Range(0, supplied)]);
        Assert.That(BlobCellsHelper.TryGetFlattenedCells(full, mask, out byte[][] cells), Is.True);
        if (cellOfAnotherBlob)
        {
            cells[supplied - 1] = cells[2 * supplied - 1];
        }

        ShardBlobNetworkWrapper sparse = full with { Blobs = [], Cells = cells, CellMask = mask, Proofs = new byte[full.Proofs.Length] };

        bool ok = BlobCellsHelper.TryRecoverBlobsFromUnverifiedCells(sparse, out ShardBlobNetworkWrapper recovered);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.EqualTo(!cellOfAnotherBlob));
            if (ok)
            {
                Assert.That(recovered.Blobs, Is.EqualTo(full.Blobs));
                Assert.That(recovered.Proofs, Is.EqualTo(full.Proofs));
            }
        }
    }

    [TestCase(new[] { 0, 1, 31, 63 }, TestName = "Systematic_cells_match_compute_cells")]
    [TestCase(new[] { 64, 95, 127 }, TestName = "Extended_cells_match_compute_cells")]
    [TestCase(new[] { 0, 63, 64, 127 }, TestName = "Mixed_cells_match_compute_cells")]
    public void Flattened_cells_match_native_compute_cells(int[] requestedIndices)
    {
        const int blobCount = 3;
        ShardBlobNetworkWrapper wrapper = BuildValidV1Wrapper(blobCount);
        BlobCellMask mask = BlobCellMask.FromIndices(requestedIndices);

        bool ok = BlobCellsHelper.TryGetFlattenedCells(wrapper, mask, out byte[][] actualCells);

        byte[] expectedAllCells = new byte[Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            for (int b = 0; b < blobCount; b++)
            {
                KzgPolynomialCommitments.ComputeCells(wrapper.Blobs[b], expectedAllCells);
                for (int i = 0; i < requestedIndices.Length; i++)
                {
                    int flatIndex = b * requestedIndices.Length + i;
                    byte[] expected = expectedAllCells.AsSpan(requestedIndices[i] * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
                    Assert.That(actualCells[flatIndex], Is.EqualTo(expected));
                }
            }
        }
    }

    [TestCase(0, TestName = "Accepts_max_canonical_field_element_in_requested_cell")]
    [TestCase(10 * Ckzg.BytesPerCell, TestName = "Accepts_max_canonical_field_element_in_unrequested_cell")]
    [TestCase(63 * Ckzg.BytesPerCell + (Ckzg.BytesPerCell - Ckzg.BytesPerFieldElement), TestName = "Accepts_max_canonical_field_element_in_last_element")]
    public void TryGetFlattenedCells_accepts_max_canonical_blob_on_systematic_fast_path(int elementOffset)
    {
        byte[] blob = new byte[Ckzg.BytesPerBlob];
        KzgPolynomialCommitments.BlsModulusBigEndian.CopyTo(blob.AsSpan(elementOffset, Ckzg.BytesPerFieldElement));
        blob[elementOffset + Ckzg.BytesPerFieldElement - 1]--;

        int[] requestedIndices = [0, 63];
        ShardBlobNetworkWrapper wrapper = IBlobProofsManager.For(ProofVersion.V1).AllocateWrapper(blob);
        BlobCellMask systematicMask = BlobCellMask.FromIndices(requestedIndices);

        bool isCanonical = KzgPolynomialCommitments.IsCanonicalBlob(blob);
        bool ok = BlobCellsHelper.TryGetFlattenedCells(wrapper, systematicMask, out byte[][] cells);
        byte[] expectedAllCells = new byte[Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell];
        KzgPolynomialCommitments.ComputeCells(blob, expectedAllCells);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isCanonical, Is.True);
            Assert.That(ok, Is.True);
            Assert.That(cells, Has.Length.EqualTo(requestedIndices.Length));
            for (int i = 0; i < Math.Min(cells.Length, requestedIndices.Length); i++)
            {
                byte[] expected = expectedAllCells.AsSpan(requestedIndices[i] * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
                Assert.That(cells[i], Is.EqualTo(expected));
            }
        }
    }

    [TestCase(0, false, TestName = "Rejects_field_element_equal_to_modulus_in_requested_cell")]
    [TestCase(10 * Ckzg.BytesPerCell, false, TestName = "Rejects_field_element_equal_to_modulus_in_unrequested_cell")]
    [TestCase(63 * Ckzg.BytesPerCell + (Ckzg.BytesPerCell - Ckzg.BytesPerFieldElement), true, TestName = "Rejects_field_element_above_modulus_in_last_element")]
    public void TryGetFlattenedCells_rejects_non_canonical_blob_on_systematic_fast_path(int badOffset, bool aboveModulus)
    {
        byte[] badBlob = new byte[Ckzg.BytesPerBlob];
        KzgPolynomialCommitments.BlsModulusBigEndian.CopyTo(badBlob.AsSpan(badOffset, Ckzg.BytesPerFieldElement));
        if (aboveModulus)
        {
            badBlob[badOffset + Ckzg.BytesPerFieldElement - 1]++;
        }

        ShardBlobNetworkWrapper wrapper = IBlobProofsManager.For(ProofVersion.V1).AllocateWrapper(badBlob);
        BlobCellMask systematicMask = BlobCellMask.FromIndices([0, 1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(KzgPolynomialCommitments.IsCanonicalBlob(badBlob), Is.False);
            Assert.That(BlobCellsHelper.TryGetFlattenedCells(wrapper, systematicMask, out byte[][] cells), Is.False);
            Assert.That(cells, Is.Empty);
        }
    }

    private static ShardBlobNetworkWrapper BuildValidV1Wrapper(int blobCount)
    {
        IBlobProofsManager manager = IBlobProofsManager.For(ProofVersion.V1);
        byte[][] blobs = new byte[blobCount][];
        for (int b = 0; b < blobCount; b++)
        {
            byte[] blob = new byte[Ckzg.BytesPerBlob];
            for (int fe = 0; fe < Ckzg.BytesPerBlob; fe += Ckzg.BytesPerFieldElement)
            {
                blob[fe + 1] = (byte)(b + 1);
                blob[fe + 31] = (byte)((fe / Ckzg.BytesPerFieldElement + b) & 0xFF);
            }

            blobs[b] = blob;
        }

        ShardBlobNetworkWrapper wrapper = manager.AllocateWrapper(blobs);
        manager.ComputeProofsAndCommitments(wrapper);
        return wrapper;
    }
}
