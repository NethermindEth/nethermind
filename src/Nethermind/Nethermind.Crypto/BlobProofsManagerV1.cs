// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Threading;

namespace Nethermind.Crypto;

internal class BlobProofsManagerV1 : IBlobProofsManager
{
    // Cap per-chunk cells buffer at 4 * 256 KiB = 1 MiB so rentals stay inside ArrayPool TLS buckets.
    private const int MaxBlobsPerVerificationChunk = 4;

    public static BlobProofsManagerV1 Instance { get; } = new BlobProofsManagerV1();

    public ShardBlobNetworkWrapper AllocateWrapper(params ReadOnlySpan<byte[]> blobs)
    {
        int blobCount = blobs.Length;
        int proofCount = blobCount * Ckzg.CellsPerExtBlob;

        ShardBlobNetworkWrapper result = new(blobs.ToArray(), new byte[blobCount][], new byte[proofCount * Ckzg.BytesPerProof], ProofVersion.V1);

        for (int i = 0; i < blobCount; i++)
        {
            result.Commitments[i] = new byte[Ckzg.BytesPerCommitment];
        }

        return result;
    }

    public void ComputeProofsAndCommitments(ShardBlobNetworkWrapper wrapper)
    {
        int blobCount = wrapper.Blobs.Length;
        if (blobCount == 0)
        {
            return;
        }

        const int proofsPerBlobLength = Ckzg.BytesPerProof * Ckzg.CellsPerExtBlob;
        nint setup = KzgPolynomialCommitments.CkzgSetup;

        if (blobCount == 1)
        {
            ComputeProofsAndCommitmentForBlob(wrapper, 0, proofsPerBlobLength, setup);
            return;
        }

        ParallelUnbalancedWork.For(0, blobCount, i =>
            ComputeProofsAndCommitmentForBlob(wrapper, i, proofsPerBlobLength, setup));
    }

    private static void ComputeProofsAndCommitmentForBlob(ShardBlobNetworkWrapper wrapper, int blobIndex, int proofsPerBlobLength, nint setup)
    {
        using ArrayPoolSpan<byte> cells = new(Ckzg.BytesPerCell * Ckzg.CellsPerExtBlob);
        Ckzg.BlobToKzgCommitment(wrapper.Commitments[blobIndex], wrapper.Blobs[blobIndex], setup);
        Ckzg.ComputeCellsAndKzgProofs(
            cells,
            wrapper.Proofs.AsSpan(blobIndex * proofsPerBlobLength, proofsPerBlobLength),
            wrapper.Blobs[blobIndex],
            setup);
    }

    public bool ValidateLengths(ShardBlobNetworkWrapper wrapper)
    {
        if (wrapper.Blobs is null || wrapper.Commitments is null || wrapper.Proofs is null)
        {
            return false;
        }

        int blobCount = wrapper.Commitments.Length;
        int proofCount = blobCount * Ckzg.CellsPerExtBlob;

        if ((wrapper.Blobs.Length != 0 && blobCount != wrapper.Blobs.Length) || proofCount * Ckzg.BytesPerProof != wrapper.Proofs.Length)
        {
            return false;
        }

        for (int i = 0; i < blobCount; i++)
        {
            if (wrapper.Commitments[i] is not { Length: Ckzg.BytesPerCommitment })
            {
                return false;
            }

            if (wrapper.Blobs.Length != 0)
            {
                if (wrapper.Blobs[i] is null)
                {
                    return false;
                }

                int blobLength = wrapper.Blobs[i].Length;
                if (blobLength != 0 && blobLength != Ckzg.BytesPerBlob)
                {
                    return false;
                }
            }
        }

        if (wrapper.Cells is null)
        {
            return wrapper.CellMask.IsEmpty;
        }

        if (wrapper.CellMask.IsEmpty || wrapper.Cells.Length != blobCount * wrapper.CellMask.Count)
        {
            return false;
        }

        for (int i = 0; i < wrapper.Cells.Length; i++)
        {
            if (wrapper.Cells[i] is not { Length: Ckzg.BytesPerCell })
            {
                return false;
            }
        }

        return true;
    }

    public bool ValidateProofs(ShardBlobNetworkWrapper wrapper)
    {
        if (wrapper.Version is not ProofVersion.V1 || !ValidateLengths(wrapper))
        {
            return false;
        }

        if (wrapper.Commitments.Length == 0)
        {
            return wrapper.Blobs.Length == 0
                && wrapper.Proofs.Length == 0
                && wrapper.Cells is null
                && wrapper.CellMask.IsEmpty;
        }

        if (!wrapper.HasFullBlobs())
        {
            return wrapper.Cells is not null
                && !wrapper.CellMask.IsEmpty
                && BlobCellsHelper.ValidateCells(wrapper);
        }

        int blobCount = wrapper.Blobs.Length;
        nint setup = KzgPolynomialCommitments.CkzgSetup;
        return KzgPolynomialCommitments.VerifyInChunks(
            blobCount,
            minItemsPerChunk: 1,
            MaxBlobsPerVerificationChunk,
            (int blobStart, int blobsInChunk, ref int failed) => ValidateBlobChunk(wrapper, blobStart, blobsInChunk, setup, ref failed));
    }

    private static bool ValidateBlobChunk(ShardBlobNetworkWrapper wrapper, int blobStart, int blobsInChunk, nint setup, ref int failed)
    {
        const int extBlobBytes = Ckzg.BytesPerCell * Ckzg.CellsPerExtBlob;
        const int proofsPerBlobBytes = Ckzg.BytesPerProof * Ckzg.CellsPerExtBlob;
        int cellCount = blobsInChunk * Ckzg.CellsPerExtBlob;

        using ArrayPoolSpan<byte> cells = new(blobsInChunk * extBlobBytes);
        using ArrayPoolSpan<byte> flatCommitments = new(cellCount * Ckzg.BytesPerCommitment);
        using ArrayPoolSpan<ulong> indices = new(cellCount);

        try
        {
            for (int i = 0; i < blobsInChunk; i++)
            {
                if (Volatile.Read(ref failed) != 0)
                {
                    return false;
                }

                int blobIndex = blobStart + i;
                Ckzg.ComputeCells(cells.Slice(i * extBlobBytes, extBlobBytes), wrapper.Blobs[blobIndex], setup);

                ReadOnlySpan<byte> commitment = wrapper.Commitments[blobIndex];
                int baseCellNumber = i * Ckzg.CellsPerExtBlob;
                for (int j = 0; j < Ckzg.CellsPerExtBlob; j++)
                {
                    int cellNumber = baseCellNumber + j;
                    commitment.CopyTo(flatCommitments.Slice(cellNumber * Ckzg.BytesPerCommitment, Ckzg.BytesPerCommitment));
                    indices[cellNumber] = (ulong)j;
                }
            }

            if (Volatile.Read(ref failed) != 0)
            {
                return false;
            }

            return Ckzg.VerifyCellKzgProofBatch(
                flatCommitments,
                indices,
                cells,
                wrapper.Proofs.AsSpan(blobStart * proofsPerBlobBytes, blobsInChunk * proofsPerBlobBytes),
                cellCount,
                setup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }
    }
}
