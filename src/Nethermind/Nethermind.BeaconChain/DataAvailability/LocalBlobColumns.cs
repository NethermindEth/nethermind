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
    internal static DataColumnSidecar[] Create(SignedBeaconBlock signed, IReadOnlyList<BlobAndProofV2?> blobs, IReadOnlyList<ulong> sampledColumns)
    {
        BeaconBlock block = signed.Message!;
        BeaconBlockBody body = block.Body!;
        SszKzgCommitment[] commitments = body.BlobKzgCommitments!;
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
        Hash256[] branch = CommitmentsProof(body);
        SignedBeaconBlockHeader header = new()
        {
            Message = new BeaconBlockHeader { Slot = block.Slot, ProposerIndex = block.ProposerIndex, ParentRoot = block.ParentRoot, StateRoot = block.StateRoot, BodyRoot = SszRoots.HashTreeRoot(body) },
            Signature = signed.Signature,
        };
        DataColumnSidecar[] columns = new DataColumnSidecar[sampledColumns.Count];
        for (int c = 0; c < columns.Length; c++)
        {
            columns[c] = new DataColumnSidecar
            {
                Index = sampledColumns[c],
                Column = new SszBlobCell[blobs.Count],
                KzgProofs = new SszKzgCommitment[blobs.Count],
                KzgCommitments = commitments,
                SignedBlockHeader = header,
                KzgCommitmentsInclusionProof = branch,
            };
        }

        if (!needsExtendedCells)
        {
            for (int b = 0; b < blobs.Count; b++)
            {
                BlobAndProofV2 blobAndProof = blobs[b]!;
                if (!IsCanonicalBlob(blobAndProof.Blob)) return [];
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

    private static ReadOnlySpan<byte> BlsModulusBigEndian =>
    [
        0x73, 0xed, 0xa7, 0x53, 0x29, 0x9d, 0x7d, 0x48, 0x33, 0x39, 0xd8, 0x08, 0x09, 0xa1, 0xd8, 0x05,
        0x53, 0xbd, 0xa4, 0x02, 0xff, 0xfe, 0x5b, 0xfe, 0xff, 0xff, 0xff, 0xff, 0x00, 0x00, 0x00, 0x01
    ];

    private static bool IsCanonicalBlob(ReadOnlySpan<byte> blob)
    {
        if (blob.Length != Ckzg.BytesPerBlob) return false;

        const byte modulusFirstByte = 0x73;
        for (int offset = 0; offset < Ckzg.BytesPerBlob; offset += Ckzg.BytesPerFieldElement)
        {
            byte firstByte = blob[offset];
            if (firstByte < modulusFirstByte) continue;
            if (firstByte > modulusFirstByte
                || blob.Slice(offset, Ckzg.BytesPerFieldElement).SequenceCompareTo(BlsModulusBigEndian) >= 0)
            {
                return false;
            }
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
