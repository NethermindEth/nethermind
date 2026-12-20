// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Merge.Plugin.SszRest;

namespace Nethermind.BeaconChain.Test.DataAvailability;

public class DataColumnReconstructionTests
{
    private static (DataColumnSidecar[] fullMatrix, SszKzgCommitment[] commitments) BuildFullMatrix(int blobCount = 2)
    {
        DataColumnKzgFixture.BlobFixture[] blobs = [.. Enumerable.Range(0, blobCount).Select(i => DataColumnKzgFixture.BuildBlob((byte)(0x20 * (i + 1))))];
        SszKzgCommitment[] commitments = [.. blobs.Select(DataColumnKzgFixture.CommitmentOf)];

        SignedBeaconBlockHeader header = ReconstructionBroadcastTests.Header();
        header.Message!.ProposerIndex = 0;
        header.Message.ParentRoot = new Hash256(Enumerable.Repeat((byte)0x09, 32).ToArray());
        header.Message.StateRoot = new Hash256(Enumerable.Repeat((byte)0x0A, 32).ToArray());
        header.Message.BodyRoot = new Hash256(Enumerable.Repeat((byte)0x0B, 32).ToArray());
        Hash256[] inclusionProof = [.. Enumerable.Range(0, Eip7594DasConstants.KzgCommitmentsInclusionProofDepth)
            .Select(i => new Hash256(Enumerable.Repeat((byte)(0xC0 + i), 32).ToArray()))];

        DataColumnSidecar[] matrix = new DataColumnSidecar[Eip7594DasConstants.NumberOfColumns];
        for (int c = 0; c < Eip7594DasConstants.NumberOfColumns; c++)
        {
            matrix[c] = new DataColumnSidecar
            {
                Index = (ulong)c,
                Column = [.. blobs.Select(b => DataColumnKzgFixture.CellAt(b, c))],
                KzgCommitments = commitments,
                KzgProofs = [.. blobs.Select(b => DataColumnKzgFixture.ProofAt(b, c))],
                SignedBlockHeader = header,
                KzgCommitmentsInclusionProof = inclusionProof,
            };
        }

        return (matrix, commitments);
    }

    private static byte[] Flatten(DataColumnSidecar[] matrix, System.Func<DataColumnSidecar, SszBlobCell[]> selector) =>
        [.. matrix.SelectMany(s => selector(s).SelectMany(c => c.AsSpan().ToArray()))];

    [TestCase(false, 2, TestName = "Reconstruction_from_exactly_the_threshold_succeeds_and_round_trips_to_the_original_data")]
    [TestCase(true, 2, TestName = "Reconstruction_works_from_an_arbitrary_non_prefix_subset_of_columns")]
    [TestCase(true, 6, TestName = "Reconstruction_parallelizes_multi_blob_rows_and_round_trips_bit_for_bit")]
    public void Reconstruction_round_trips_to_the_original_data(bool nonPrefix, int blobCount)
    {
        (DataColumnSidecar[] fullMatrix, _) = BuildFullMatrix(blobCount);
        DataColumnSidecar[] held = nonPrefix
            ? [.. fullMatrix.Where((_, i) => i % 2 == 0)] // every even column: exactly 64
            : [.. fullMatrix.Take(Eip7594DasConstants.RequiredColumnsForReconstruction)];

        bool ok = DataColumnReconstruction.TryReconstruct(held, out DataColumnSidecar[] recoveredMatrix);

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(ok, Is.True);
        Assert.That(recoveredMatrix, Has.Length.EqualTo(Eip7594DasConstants.NumberOfColumns));
        Assert.That(Flatten(recoveredMatrix, s => s.Column!), Is.EqualTo(Flatten(fullMatrix, s => s.Column!)),
            "recovered cells, at every column including those never held, must equal the originals bit-for-bit");

        for (int c = 0; c < Eip7594DasConstants.NumberOfColumns; c++)
        {
            Assert.That(recoveredMatrix[c].Index, Is.EqualTo((ulong)c));
            Assert.That(recoveredMatrix[c].KzgCommitments, Is.SameAs(fullMatrix[0].KzgCommitments));
        }
    }

    [Test]
    public void TryRecoverBlobs_parallel_non_prefix_recovery_round_trips_multi_blob_rows()
    {
        const int blobCount = 4;
        (DataColumnSidecar[] fullMatrix, _) = BuildFullMatrix(blobCount);
        SszBlobCell[]?[] cellsByColumn = new SszBlobCell[]?[Eip7594DasConstants.NumberOfColumns];
        for (int c = 0; c < Eip7594DasConstants.NumberOfColumns; c += 2)
        {
            cellsByColumn[c] = fullMatrix[c].Column;
        }

        int[] rows = [.. Enumerable.Range(0, blobCount)];
        bool ok = DataColumnReconstruction.TryRecoverBlobs(cellsByColumn, rows, out byte[][] recoveredBlobs);

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(ok, Is.True);
        Assert.That(recoveredBlobs, Has.Length.EqualTo(blobCount));
        for (int b = 0; b < blobCount; b++)
        {
            byte[] expected = DataColumnKzgFixture.MakeBlob((byte)(0x20 * (b + 1)));
            Assert.That(recoveredBlobs[b], Is.EqualTo(expected));
        }
    }

    [TestCase(0, false, TestName = "Reconstruction_rejects_an_empty_input")]
    [TestCase(Eip7594DasConstants.RequiredColumnsForReconstruction - 1, false, TestName = "Reconstruction_from_one_fewer_than_the_threshold_fails")]
    [TestCase(Eip7594DasConstants.RequiredColumnsForReconstruction - 1, true, TestName = "Reconstruction_counts_duplicate_indices_only_once_towards_the_threshold")]
    public void Reconstruction_requires_enough_distinct_columns(int distinctColumns, bool repeatLast)
    {
        DataColumnSidecar[] held = [];
        if (distinctColumns > 0)
        {
            (DataColumnSidecar[] fullMatrix, _) = BuildFullMatrix();
            held = [.. fullMatrix.Take(distinctColumns)];
            if (repeatLast) held = [.. held, held[^1]];
        }

        bool ok = DataColumnReconstruction.TryReconstruct(held, out DataColumnSidecar[] recoveredMatrix);

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(ok, Is.False);
        Assert.That(recoveredMatrix, Is.Empty);
    }

    [Test]
    public void Reconstruction_rejects_columns_belonging_to_different_blocks()
    {
        (DataColumnSidecar[] blockA, _) = BuildFullMatrix();
        (DataColumnSidecar[] blockB, _) = BuildFullMatrix();
        // Same blob count, different block: the shared-field copy would otherwise produce a matrix
        // belonging to neither block.
        blockB[0].SignedBlockHeader!.Message!.BodyRoot = new Hash256(Enumerable.Repeat((byte)0x77, 32).ToArray());

        DataColumnSidecar[] held =
        [
            .. blockA.Take(Eip7594DasConstants.RequiredColumnsForReconstruction - 1),
            blockB[Eip7594DasConstants.RequiredColumnsForReconstruction],
        ];

        Assert.That(DataColumnReconstruction.TryReconstruct(held, out _), Is.False);
    }
}
