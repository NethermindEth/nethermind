// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using CkzgLib;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.BeaconChain.DataAvailability;

internal static class LocalBlobColumns
{
    /// <summary>Every column index, in order: the columns of a block this node publishes.</summary>
    public static IReadOnlyList<ulong> AllColumns { get; } = CreateAllColumns();

    internal static DataColumnSidecar[] Create(SignedBeaconBlock signed, IReadOnlyList<BlobAndProofV2?> blobs, IReadOnlyList<ulong> sampledColumns)
    {
        BeaconBlock block = signed.Message!;
        BeaconBlockBody body = block.Body!;
        DataColumnSidecar[] columns = CreateCells(body.BlobKzgCommitments!, blobs, sampledColumns);
        if (columns.Length == 0) return columns;

        Hash256[] branch = CommitmentsProof(body);
        SignedBeaconBlockHeader header = new()
        {
            Message = new BeaconBlockHeader { Slot = block.Slot, ProposerIndex = block.ProposerIndex, ParentRoot = block.ParentRoot, StateRoot = block.StateRoot, BodyRoot = SszRoots.HashTreeRoot(body) },
            Signature = signed.Signature,
        };
        foreach (DataColumnSidecar column in columns)
        {
            column.SignedBlockHeader = header;
            column.KzgCommitmentsInclusionProof = branch;
        }

        return columns;
    }

    /// <summary>The Gloas sidecars of the block <paramref name="blockRoot"/> at <paramref name="slot"/>, whose bid carries <paramref name="commitments"/> (gloas/validator.md <c>get_data_column_sidecars</c>).</summary>
    /// <returns>The sidecars in the order of <paramref name="sampledColumns"/>, or none when the blobs or proofs do not match the commitments.</returns>
    public static DataColumnSidecarGloas[] CreateGloas(Hash256 blockRoot, ulong slot, SszKzgCommitment[] commitments, IReadOnlyList<BlobAndProofV2?> blobs, IReadOnlyList<ulong> sampledColumns)
    {
        DataColumnSidecar[] cells = CreateCells(commitments, blobs, sampledColumns);
        DataColumnSidecarGloas[] columns = new DataColumnSidecarGloas[cells.Length];
        for (int c = 0; c < columns.Length; c++)
        {
            columns[c] = new DataColumnSidecarGloas { Index = cells[c].Index, Column = cells[c].Column, KzgProofs = cells[c].KzgProofs, Slot = slot, BeaconBlockRoot = blockRoot };
        }

        return columns;
    }

    /// <summary>Pairs each blob with its <c>CELLS_PER_EXT_BLOB</c> cell proofs of the flat <paramref name="kzgProofs"/> the beacon API carries.</summary>
    /// <returns><c>null</c> when the number of proofs does not match the number of blobs.</returns>
    public static BlobAndProofV2[]? PairWithProofs(IReadOnlyList<byte[]> blobs, IReadOnlyList<byte[]> kzgProofs)
    {
        if (kzgProofs.Count != blobs.Count * Ckzg.CellsPerExtBlob) return null;
        BlobAndProofV2[] paired = new BlobAndProofV2[blobs.Count];
        for (int i = 0; i < paired.Length; i++)
        {
            byte[][] proofs = new byte[Ckzg.CellsPerExtBlob][];
            for (int cell = 0; cell < proofs.Length; cell++) proofs[cell] = kzgProofs[i * Ckzg.CellsPerExtBlob + cell];
            paired[i] = new BlobAndProofV2(blobs[i], proofs);
        }

        return paired;
    }

    private static ulong[] CreateAllColumns()
    {
        ulong[] columns = new ulong[Eip7594DasConstants.NumberOfColumns];
        for (int column = 0; column < columns.Length; column++) columns[column] = (ulong)column;
        return columns;
    }

    /// <summary>The verified cells and proofs of each column, in sidecars whose block header and inclusion proof are left to the caller.</summary>
    private static DataColumnSidecar[] CreateCells(SszKzgCommitment[] commitments, IReadOnlyList<BlobAndProofV2?> blobs, IReadOnlyList<ulong> sampledColumns)
    {
        if (blobs.Count != commitments.Length || blobs.Count == 0 || sampledColumns.Count == 0) return [];
        foreach (BlobAndProofV2? blob in blobs)
        {
            if (blob is not { Blob.Length: Ckzg.BytesPerBlob, Proofs.Length: Ckzg.CellsPerExtBlob }) return [];
            foreach (byte[] proof in blob.Proofs) if (proof is not { Length: Ckzg.BytesPerProof }) return [];
        }

        bool needsExtendedCells = false;
        for (int c = 0; c < sampledColumns.Count; c++)
        {
            ulong columnIndex = sampledColumns[c];
            if (columnIndex >= (ulong)Eip7594DasConstants.NumberOfColumns) return [];
            if (columnIndex >= (ulong)BlobCellsHelper.RequiredCellsForRecovery) needsExtendedCells = true;
        }

        DasKzg.EnsureInitialized();
        DataColumnSidecar[] columns = new DataColumnSidecar[sampledColumns.Count];
        for (int c = 0; c < columns.Length; c++)
        {
            columns[c] = new DataColumnSidecar
            {
                Index = sampledColumns[c],
                Column = new SszBlobCell[blobs.Count],
                KzgProofs = new SszKzgCommitment[blobs.Count],
                KzgCommitments = commitments,
            };
        }

        if (!needsExtendedCells)
        {
            for (int b = 0; b < blobs.Count; b++)
            {
                BlobAndProofV2 blobAndProof = blobs[b]!;
                if (!KzgPolynomialCommitments.IsCanonicalBlob(blobAndProof.Blob)) return [];
                for (int c = 0; c < columns.Length; c++)
                {
                    int index = (int)columns[c].Index;
                    columns[c].Column![b] = SszBlobCell.FromSpan(blobAndProof.Blob.AsSpan(index * Ckzg.BytesPerCell, Ckzg.BytesPerCell));
                    columns[c].KzgProofs![b] = SszKzgCommitment.FromSpan(blobAndProof.Proofs[index]);
                }
            }
        }
        else if (blobs.Count == 1)
        {
            if (!TryPopulateBlobRow(blobs[0]!, 0, columns)) return [];
        }
        else
        {
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobs.Count, b =>
            {
                if (Volatile.Read(ref failed) != 0) return;
                if (!TryPopulateBlobRow(blobs[b]!, b, columns))
                {
                    Volatile.Write(ref failed, 1);
                }
            });

            if (Volatile.Read(ref failed) != 0) return [];
        }

        // Verify local responses against the block before any column enters the verified pool.
        return DataColumnSidecarVerifier.VerifyColumnBatches(columns, commitments, static c => new(c.Index, c.Column!, c.KzgProofs!))
            ? columns
            : [];
    }

    private static bool TryPopulateBlobRow(BlobAndProofV2 blobAndProof, int blobIndex, DataColumnSidecar[] columns)
    {
        using ArrayPoolSpan<byte> cells = new(Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell);
        try
        {
            KzgPolynomialCommitments.ComputeCells(blobAndProof.Blob, cells);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }

        for (int c = 0; c < columns.Length; c++)
        {
            int index = (int)columns[c].Index;
            columns[c].Column![blobIndex] = SszBlobCell.FromSpan(cells.Slice(index * Ckzg.BytesPerCell, Ckzg.BytesPerCell));
            columns[c].KzgProofs![blobIndex] = SszKzgCommitment.FromSpan(blobAndProof.Proofs[index]);
        }

        return true;
    }

    private static Hash256[] CommitmentsProof(BeaconBlockBody body)
    {
        Span<UInt256> roots = stackalloc UInt256[16];
        roots.Clear();
        Merkle.Merkleize(out roots[0], body.RandaoReveal.Bytes);
        Eth1Data.Merkleize(body.Eth1Data, out roots[1]);
        roots[2] = new UInt256(body.Graffiti!.Bytes);
        ProposerSlashing.MerkleizeList(body.ProposerSlashings, 16, out roots[3]);
        AttesterSlashing.MerkleizeList(body.AttesterSlashings, 1, out roots[4]);
        Attestation.MerkleizeList(body.Attestations, 8, out roots[5]);
        Deposit.MerkleizeList(body.Deposits, 16, out roots[6]);
        SignedVoluntaryExit.MerkleizeList(body.VoluntaryExits, 16, out roots[7]);
        SyncAggregate.Merkleize(body.SyncAggregate, out roots[8]);
        Types.ExecutionPayload.Merkleize(body.ExecutionPayload, out roots[9]);
        SignedBlsToExecutionChange.MerkleizeList(body.BlsToExecutionChanges, 16, out roots[10]);
        roots[11] = new UInt256(DataColumnSidecarVerifier.ComputeCommitmentsListRoot(body.BlobKzgCommitments!).Bytes);
        ExecutionRequests.Merkleize(body.ExecutionRequests, out roots[12]);
        Hash256[] proof = new Hash256[Eip7594DasConstants.KzgCommitmentsInclusionProofDepth];
        int index = Eip7594DasConstants.BlobKzgCommitmentsSubtreeIndex;
        Span<byte> pair = stackalloc byte[64];
        for (int depth = 0, width = 16; depth < proof.Length; depth++, width >>= 1, index >>= 1)
        {
            proof[depth] = new Hash256(roots[index ^ 1].ToLittleEndian());
            for (int i = 0; i < width / 2; i++)
            {
                roots[2 * i].ToLittleEndian(pair[..32]);
                roots[2 * i + 1].ToLittleEndian(pair[32..]);
                roots[i] = new UInt256(ThreadSha256.HashData(pair));
            }
        }
        return proof;
    }
}
