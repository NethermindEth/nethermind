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
    // 2..4 blobs (256..512 cells) amortizes c-kzg's per-batch pairing while keeping the cells buffer <= 1 MiB (ArrayPool TLS bucket).
    private const int MinBlobsPerVerificationChunk = 2;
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

        if (blobCount == 1 || !KzgPolynomialCommitments.CanParallelizePeerKzg)
        {
            for (int i = 0; i < blobCount; i++)
            {
                ComputeProofsAndCommitmentForBlob(wrapper, i, proofsPerBlobLength, setup);
            }
            return;
        }

        ParallelUnbalancedWork.For(0, blobCount, KzgPolynomialCommitments.PeerParallelOptions, i =>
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

    public bool ValidateProofs(ShardBlobNetworkWrapper wrapper) => ValidateProofs(wrapper, out _);

    public bool ValidateProofs(ShardBlobNetworkWrapper wrapper, out bool unavailable)
    {
        unavailable = false;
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
                && BlobCellsHelper.ValidateCells(wrapper, out unavailable);
        }

        int blobCount = wrapper.Blobs.Length;
        nint setup = KzgPolynomialCommitments.CkzgSetup;

        // Keep the single-batch native calls in this method body so small bundles avoid closure overhead and
        // ILC collapses ValidateProofs directly when Ckzg.Bindings is absent (zkVM guests).
        if (blobCount < MinBlobsPerVerificationChunk * 2 || !KzgPolynomialCommitments.CanParallelizePeerKzg)
        {
            const int extBlobBytes = Ckzg.BytesPerCell * Ckzg.CellsPerExtBlob;
            int cellCount = blobCount * Ckzg.CellsPerExtBlob;

            using ArrayPoolSpan<byte> cells = new(blobCount * extBlobBytes);
            using ArrayPoolSpan<byte> flatCommitments = new(cellCount * Ckzg.BytesPerCommitment);
            using ArrayPoolSpan<ulong> indices = new(cellCount);

            try
            {
                for (int i = 0; i < blobCount; i++)
                {
                    Ckzg.ComputeCells(cells.Slice(i * extBlobBytes, extBlobBytes), wrapper.Blobs[i], setup);
                    FillBlobMetadata(wrapper.Commitments[i], i, flatCommitments, indices);
                }

                return Ckzg.VerifyCellKzgProofBatch(flatCommitments, indices, cells, wrapper.Proofs, cellCount, setup);
            }
            catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
            {
                unavailable = e is ApplicationException or InsufficientMemoryException;
                return false;
            }
        }

        return KzgPolynomialCommitments.VerifyInChunks(
            blobCount,
            MinBlobsPerVerificationChunk,
            MaxBlobsPerVerificationChunk,
            KzgPolynomialCommitments.PeerParallelOptions,
            (int blobStart, int blobsInChunk, ref int failed) => ValidateBlobChunk(wrapper, blobStart, blobsInChunk, setup, ref failed),
            out unavailable);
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
                FillBlobMetadata(wrapper.Commitments[blobIndex], i, flatCommitments, indices);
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
            if (e is ApplicationException or InsufficientMemoryException) KzgPolynomialCommitments.MarkChunkUnavailable(ref failed);
            return false;
        }
    }

    private static void FillBlobMetadata(ReadOnlySpan<byte> commitment, int chunkBlobOffset, Span<byte> flatCommitments, Span<ulong> indices)
    {
        int baseCellNumber = chunkBlobOffset * Ckzg.CellsPerExtBlob;
        for (int j = 0; j < Ckzg.CellsPerExtBlob; j++)
        {
            int cellNumber = baseCellNumber + j;
            commitment.CopyTo(flatCommitments.Slice(cellNumber * Ckzg.BytesPerCommitment, Ckzg.BytesPerCommitment));
            indices[cellNumber] = (ulong)j;
        }
    }
}
