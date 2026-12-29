// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Threading;

namespace Nethermind.Crypto;

/// <summary>
/// Validates, selects, merges, and recovers EIP-7594 blob cells.
/// </summary>
public static class BlobCellsHelper
{
    /// <summary>
    /// Number of verified cells required to recover a complete blob.
    /// </summary>
    public const int RequiredCellsForRecovery = Ckzg.CellsPerExtBlob / 2;

    // 256..512 cells per chunk amortizes c-kzg's per-batch pairing while keeping flat cell buffers <= 1 MiB.
    private const int MinCellsPerVerificationChunk = Ckzg.CellsPerExtBlob * 2;
    private const int MaxCellsPerVerificationChunk = 512;

    private static bool HasExtendedCells(BlobCellMask mask) => (mask.Value >> RequiredCellsForRecovery) != 0;

    /// <summary>
    /// Validates sparse-cell shape and KZG proofs against the wrapper commitments.
    /// </summary>
    /// <returns><c>true</c> when the sparse cells are well formed and cryptographically valid.</returns>
    /// <remarks>
    /// For a non-V1 wrapper, a <c>true</c> result only means that sparse-cell fields are absent; no KZG
    /// verification is performed. Callers must check <see cref="ShardBlobNetworkWrapper.Version"/> first.
    /// </remarks>
    public static bool ValidateCells(ShardBlobNetworkWrapper wrapper) => ValidateCells(wrapper, out _);

    internal static bool ValidateCells(ShardBlobNetworkWrapper wrapper, out bool unavailable)
    {
        unavailable = false;
        if (wrapper.Version is not ProofVersion.V1)
        {
            return wrapper.Cells is null && wrapper.CellMask.IsEmpty;
        }

        if (wrapper.Cells is null || wrapper.CellMask.IsEmpty)
        {
            return false;
        }

        int blobCount = wrapper.Commitments.Length;
        int cellsPerBlob = wrapper.CellMask.Count;
        if ((wrapper.Blobs.Length != 0 && wrapper.Blobs.Length != blobCount)
            || wrapper.Proofs.Length != blobCount * Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof
            || wrapper.Cells.Length != blobCount * cellsPerBlob)
        {
            return false;
        }

        for (int i = 0; i < blobCount; i++)
        {
            if (wrapper.Commitments[i] is not { Length: Ckzg.BytesPerCommitment })
            {
                return false;
            }
        }

        for (int i = 0; i < wrapper.Cells.Length; i++)
        {
            if (wrapper.Cells[i] is not { Length: Ckzg.BytesPerCell })
            {
                return false;
            }
        }

        int totalCells = blobCount * cellsPerBlob;
        if (totalCells == 0)
        {
            return true;
        }

        using ArrayPoolSpan<int> cellIndices = new(cellsPerBlob);
        int cellPosition = 0;
        foreach (int cellIndex in wrapper.CellMask.EnumerateSetBits())
        {
            cellIndices[cellPosition++] = cellIndex;
        }

        nint setup = KzgPolynomialCommitments.CkzgSetup;

        // Keep the single-batch native call in this method body so small sparse batches avoid closure overhead and
        // ILC collapses ValidateCells directly when Ckzg.Bindings is absent (zkVM guests).
        if (totalCells < MinCellsPerVerificationChunk * 2 || !KzgPolynomialCommitments.CanParallelizePeerKzg)
        {
            using ArrayPoolSpan<byte> flatCommitments = new(totalCells * Ckzg.BytesPerCommitment);
            using ArrayPoolSpan<byte> flatProofs = new(totalCells * Ckzg.BytesPerProof);
            using ArrayPoolSpan<byte> flatCells = new(totalCells * Ckzg.BytesPerCell);
            using ArrayPoolSpan<ulong> indices = new(totalCells);

            try
            {
                CopyCellRange(wrapper, cellIndices, 0, totalCells, cellsPerBlob, flatCommitments, flatProofs, flatCells, indices);
                return Ckzg.VerifyCellKzgProofBatch(flatCommitments, indices, flatCells, flatProofs, totalCells, setup);
            }
            catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
            {
                unavailable = e is ApplicationException or InsufficientMemoryException;
                return false;
            }
        }

        return KzgPolynomialCommitments.VerifyInChunks(
            totalCells,
            MinCellsPerVerificationChunk,
            MaxCellsPerVerificationChunk,
            KzgPolynomialCommitments.PeerParallelOptions,
            (int start, int length, ref int failed) => ValidateCellRange(wrapper, cellIndices, start, length, cellsPerBlob, setup, ref failed),
            out unavailable);
    }

    private static bool ValidateCellRange(
        ShardBlobNetworkWrapper wrapper,
        ReadOnlySpan<int> cellIndices,
        int start,
        int length,
        int cellsPerBlob,
        nint setup,
        ref int failed)
    {
        using ArrayPoolSpan<byte> flatCommitments = new(length * Ckzg.BytesPerCommitment);
        using ArrayPoolSpan<byte> flatProofs = new(length * Ckzg.BytesPerProof);
        using ArrayPoolSpan<byte> flatCells = new(length * Ckzg.BytesPerCell);
        using ArrayPoolSpan<ulong> indices = new(length);

        try
        {
            CopyCellRange(wrapper, cellIndices, start, length, cellsPerBlob, flatCommitments, flatProofs, flatCells, indices);
            return Ckzg.VerifyCellKzgProofBatch(flatCommitments, indices, flatCells, flatProofs, length, setup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            if (e is ApplicationException or InsufficientMemoryException) KzgPolynomialCommitments.MarkChunkUnavailable(ref failed);
            return false;
        }
    }

    private static void CopyCellRange(
        ShardBlobNetworkWrapper wrapper,
        ReadOnlySpan<int> cellIndices,
        int start,
        int length,
        int cellsPerBlob,
        Span<byte> flatCommitments,
        Span<byte> flatProofs,
        Span<byte> flatCells,
        Span<ulong> indices)
    {
        for (int i = 0; i < length; i++)
        {
            int flatIndex = start + i;
            int blobIndex = flatIndex / cellsPerBlob;
            int cellIndex = cellIndices[flatIndex - blobIndex * cellsPerBlob];
            wrapper.Commitments[blobIndex].CopyTo(flatCommitments.Slice(i * Ckzg.BytesPerCommitment, Ckzg.BytesPerCommitment));
            wrapper.GetProofs(blobIndex * Ckzg.CellsPerExtBlob + cellIndex).Span.CopyTo(flatProofs.Slice(i * Ckzg.BytesPerProof, Ckzg.BytesPerProof));
            wrapper.Cells![flatIndex].CopyTo(flatCells.Slice(i * Ckzg.BytesPerCell, Ckzg.BytesPerCell));
            indices[i] = (ulong)cellIndex;
        }
    }

    /// <summary>
    /// Recovers blobs from verified sparse cells and verifies the supplied proofs for missing cells.
    /// </summary>
    /// <remarks>
    /// Only proofs for missing cells are checked here. Callers must only pass
    /// cells that were verified against <see cref="ShardBlobNetworkWrapper.Commitments"/> before being retained.
    /// </remarks>
    /// <param name="wrapper">A V1 wrapper containing at least 64 verified cells for every blob.</param>
    /// <param name="recoveredWrapper">The wrapper containing complete blobs and verified proofs on success.</param>
    /// <returns><c>true</c> when all blobs were recovered. An invalid proof for a missing cell returns <c>false</c>.</returns>
    public static bool TryRecoverBlobsFromVerifiedCells(
        ShardBlobNetworkWrapper wrapper,
        out ShardBlobNetworkWrapper recoveredWrapper) => TryRecoverBlobsFromVerifiedCells(wrapper, out recoveredWrapper, out _);

    /// <inheritdoc cref="TryRecoverBlobsFromVerifiedCells(ShardBlobNetworkWrapper, out ShardBlobNetworkWrapper)"/>
    /// <param name="unavailable"><c>true</c> when the failure came from the local KZG backend rather than from the wrapper.</param>
    public static bool TryRecoverBlobsFromVerifiedCells(
        ShardBlobNetworkWrapper wrapper,
        out ShardBlobNetworkWrapper recoveredWrapper,
        out bool unavailable) => TryRecoverBlobsFromCells(wrapper, canonicalProofs: false, out recoveredWrapper, out unavailable);

    /// <summary>Recovers canonical proofs and checks the input cells against their original commitments.</summary>
    public static bool TryRecoverBlobsFromUnverifiedCells(
        ShardBlobNetworkWrapper wrapper,
        out ShardBlobNetworkWrapper recoveredWrapper) => TryRecoverBlobsFromCells(wrapper, canonicalProofs: true, out recoveredWrapper, out _);

    private static bool TryRecoverBlobsFromCells(
        ShardBlobNetworkWrapper wrapper,
        bool canonicalProofs,
        out ShardBlobNetworkWrapper recoveredWrapper,
        out bool unavailable)
    {
        unavailable = false;
        recoveredWrapper = wrapper;
        int blobCount = wrapper.Commitments.Length;
        int cellsPerBlob = wrapper.CellMask.Count;
        if (wrapper.Version is not ProofVersion.V1
            || blobCount == 0
            || cellsPerBlob < RequiredCellsForRecovery
            || wrapper.Cells is not { } cells
            || cells.Length != blobCount * cellsPerBlob
            || (wrapper.Blobs.Length != 0 && wrapper.Blobs.Length != blobCount)
            || wrapper.Proofs.Length != blobCount * Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof)
        {
            return false;
        }

        for (int i = 0; i < blobCount; i++)
        {
            if (wrapper.Commitments[i] is not { Length: Ckzg.BytesPerCommitment })
            {
                return false;
            }
        }

        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i] is not { Length: Ckzg.BytesPerCell })
            {
                return false;
            }
        }

        byte[][] blobs = new byte[blobCount][];
        // Canonical mode recomputes every proof; otherwise the stored proofs are kept and only those for missing cells are checked.
        byte[]? proofs = canonicalProofs ? new byte[blobCount * ProofsPerBlobLength] : null;
        BlobCellMask missing = canonicalProofs ? BlobCellMask.Empty : BlobCellMask.Full.Except(wrapper.CellMask);
        using ArrayPoolSpan<ulong> indices = new(cellsPerBlob);

        int indexPosition = 0;
        foreach (int cellIndex in wrapper.CellMask.EnumerateSetBits())
        {
            indices[indexPosition++] = (ulong)cellIndex;
        }

        nint setup = KzgPolynomialCommitments.CkzgSetup;
        if (blobCount == 1 || !KzgPolynomialCommitments.CanParallelizePeerKzg)
        {
            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                if (!TryRecoverSingleBlob(wrapper, indices, blobIndex, blobs, proofs, missing, setup, out unavailable))
                {
                    return false;
                }
            }
        }
        else
        {
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobCount, KzgPolynomialCommitments.PeerParallelOptions, blobIndex =>
            {
                if (Volatile.Read(ref failed) != 0)
                {
                    return;
                }

                if (!TryRecoverSingleBlob(wrapper, indices, blobIndex, blobs, proofs, missing, setup, out bool blobUnavailable))
                {
                    Interlocked.CompareExchange(ref failed, blobUnavailable ? FailedUnavailable : FailedInvalid, 0);
                }
            });

            int failure = Volatile.Read(ref failed);
            if (failure != 0)
            {
                unavailable = failure == FailedUnavailable;
                return false;
            }
        }

        recoveredWrapper = wrapper with
        {
            Blobs = blobs,
            Proofs = proofs ?? wrapper.Proofs,
            CellMask = BlobCellMask.Empty,
            Cells = null,
        };
        return true;
    }

    private const int ProofsPerBlobLength = Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof;
    private const int FailedInvalid = 1;
    private const int FailedUnavailable = 2;

    /// <param name="proofs">When set, receives the canonical proofs and the input cells are checked against the commitment.</param>
    /// <param name="missing">Cells absent from the input whose stored proofs are checked against the recovered cells.</param>
    private static bool TryRecoverSingleBlob(
        ShardBlobNetworkWrapper wrapper,
        ReadOnlySpan<ulong> indices,
        int blobIndex,
        byte[][] blobs,
        byte[]? proofs,
        BlobCellMask missing,
        nint setup,
        out bool unavailable)
    {
        unavailable = false;
        int cellsPerBlob = indices.Length;
        byte[][] cells = wrapper.Cells!;
        using ArrayPoolSpan<byte> inputCells = new(cellsPerBlob * Ckzg.BytesPerCell);
        using ArrayPoolSpan<byte> recoveredCells = new(Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell);
        byte[] recoveredBlob;

        try
        {
            int sourceOffset = blobIndex * cellsPerBlob;
            for (int cellPosition = 0; cellPosition < cellsPerBlob; cellPosition++)
            {
                cells[sourceOffset + cellPosition].CopyTo(
                    inputCells.Slice(cellPosition * Ckzg.BytesPerCell, Ckzg.BytesPerCell));
            }

            if (proofs is not null)
            {
                // Proofs are computed only after the commitment matches, so cells of another blob are rejected without computing any proof.
                if (!KzgPolynomialCommitments.TryRecoverCells(recoveredCells, indices, inputCells, setup)) return false;

                recoveredBlob = recoveredCells.Slice(0, Ckzg.BytesPerBlob).ToArray();
                Span<byte> recoveredCommitment = stackalloc byte[Ckzg.BytesPerCommitment];
                Ckzg.BlobToKzgCommitment(recoveredCommitment, recoveredBlob, setup);
                if (!recoveredCommitment.SequenceEqual(wrapper.Commitments[blobIndex])) return false;

                Span<byte> blobProofs = proofs.AsSpan(blobIndex * ProofsPerBlobLength, ProofsPerBlobLength);
                Ckzg.ComputeCellsAndKzgProofs(recoveredCells, blobProofs, recoveredBlob, setup);
                for (int cellPosition = 0; cellPosition < cellsPerBlob; cellPosition++)
                {
                    int recoveredOffset = (int)indices[cellPosition] * Ckzg.BytesPerCell;
                    if (!recoveredCells.Slice(recoveredOffset, Ckzg.BytesPerCell).SequenceEqual(cells[sourceOffset + cellPosition]))
                        return false;
                }
            }
            else
            {
                // The input cells were verified, so a recovery error is local.
                if (!KzgPolynomialCommitments.TryRecoverCells(recoveredCells, indices, inputCells, setup))
                {
                    unavailable = true;
                    return false;
                }

                recoveredBlob = recoveredCells.Slice(0, Ckzg.BytesPerBlob).ToArray();
                int count = missing.Count;
                if (count > 0)
                {
                    using ArrayPoolSpan<byte> commitments = new(count * Ckzg.BytesPerCommitment);
                    using ArrayPoolSpan<byte> missingProofs = new(count * Ckzg.BytesPerProof);
                    Span<ulong> missingIndices = stackalloc ulong[count];
                    Span<byte> missingCells = inputCells.Slice(0, count * Ckzg.BytesPerCell);
                    int i = 0;
                    foreach (int index in missing.EnumerateSetBits())
                    {
                        missingIndices[i] = (ulong)index;
                        wrapper.Commitments[blobIndex].CopyTo(commitments.Slice(i * Ckzg.BytesPerCommitment, Ckzg.BytesPerCommitment));
                        wrapper.GetProofs(blobIndex * Ckzg.CellsPerExtBlob + index).Span.CopyTo(missingProofs.Slice(i * Ckzg.BytesPerProof, Ckzg.BytesPerProof));
                        recoveredCells.Slice(index * Ckzg.BytesPerCell, Ckzg.BytesPerCell).CopyTo(missingCells[(i * Ckzg.BytesPerCell)..]);
                        i++;
                    }

                    if (!Ckzg.VerifyCellKzgProofBatch(commitments, missingIndices, missingCells, missingProofs, count, setup)) return false;
                }
            }
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            unavailable = e is ApplicationException or InsufficientMemoryException;
            return false;
        }

        blobs[blobIndex] = recoveredBlob;
        return true;
    }

    /// <summary>
    /// Gets the requested locally available cells in blob-major order.
    /// </summary>
    /// <returns><c>true</c> when at least one requested cell is available for every blob.</returns>
    public static bool TryGetFlattenedCells(ShardBlobNetworkWrapper wrapper, BlobCellMask requestedMask, out byte[][] cells)
    {
        int blobCount = wrapper.Commitments.Length;
        BlobCellMask availableMask = wrapper.GetAvailableCellMask() & requestedMask;
        int cellsPerBlob = availableMask.Count;

        if (cellsPerBlob == 0)
        {
            cells = [];
            return false;
        }

        if (wrapper.HasFullBlobs())
        {
            if (wrapper.Blobs.Length != blobCount)
            {
                cells = [];
                return false;
            }

            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                if (wrapper.Blobs[blobIndex] is not { Length: Ckzg.BytesPerBlob })
                {
                    cells = [];
                    return false;
                }
            }

            byte[][] result = new byte[blobCount * cellsPerBlob][];
            if (!HasExtendedCells(availableMask))
            {
                for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
                {
                    byte[] blob = wrapper.Blobs[blobIndex];
                    if (!KzgPolynomialCommitments.IsCanonicalBlob(blob))
                    {
                        cells = [];
                        return false;
                    }

                    int outIndex = blobIndex * cellsPerBlob;
                    foreach (int cellIndex in availableMask.EnumerateSetBits())
                    {
                        result[outIndex++] = blob.AsSpan(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
                    }
                }

                cells = result;
                return true;
            }

            nint setup = KzgPolynomialCommitments.CkzgSetup;
            if (blobCount == 1 || !KzgPolynomialCommitments.CanParallelizePeerKzg)
            {
                for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
                {
                    if (!TryComputeAndCopyCells(wrapper.Blobs[blobIndex], availableMask, result, blobIndex * cellsPerBlob, setup))
                    {
                        cells = [];
                        return false;
                    }
                }
            }
            else
            {
                int failed = 0;
                ParallelUnbalancedWork.For(0, blobCount, KzgPolynomialCommitments.PeerParallelOptions, blobIndex =>
                {
                    if (Volatile.Read(ref failed) != 0)
                    {
                        return;
                    }

                    if (!TryComputeAndCopyCells(wrapper.Blobs[blobIndex], availableMask, result, blobIndex * cellsPerBlob, setup))
                    {
                        Volatile.Write(ref failed, 1);
                    }
                });

                if (Volatile.Read(ref failed) != 0)
                {
                    cells = [];
                    return false;
                }
            }

            cells = result;
            return true;
        }

        if (wrapper.Cells is null)
        {
            cells = [];
            return false;
        }

        cells = SelectFlattenedCells(wrapper.Cells, wrapper.CellMask, availableMask, blobCount);
        return true;
    }

    private static bool TryComputeAndCopyCells(
        byte[] blob,
        BlobCellMask availableMask,
        byte[][] destination,
        int destinationOffset,
        nint setup)
    {
        using ArrayPoolSpan<byte> allCells = new(Ckzg.BytesPerCell * Ckzg.CellsPerExtBlob);
        try
        {
            Ckzg.ComputeCells(allCells, blob, setup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }

        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = allCells.Slice(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
        }

        return true;
    }

    /// <summary>
    /// Computes the mask of cells present (non-empty) for every blob in a flattened cell array,
    /// validating cell sizes along the way.
    /// </summary>
    /// <returns><c>false</c> when the array shape or any cell size is invalid.</returns>
    public static bool TryGetPresentCellMask(byte[][] flattenedCells, BlobCellMask cellMask, int blobCount, out BlobCellMask presentMask)
    {
        presentMask = BlobCellMask.Empty;
        int cellsPerBlob = cellMask.Count;
        if (cellsPerBlob == 0 || blobCount <= 0 || flattenedCells.Length != blobCount * cellsPerBlob)
        {
            return false;
        }

        int position = 0;
        foreach (int cellIndex in cellMask.EnumerateSetBits())
        {
            bool presentForAllBlobs = true;
            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                if (flattenedCells[blobIndex * cellsPerBlob + position] is not { } cell)
                {
                    presentMask = BlobCellMask.Empty;
                    return false;
                }

                int length = cell.Length;
                if (length is not 0 and not Ckzg.BytesPerCell)
                {
                    presentMask = BlobCellMask.Empty;
                    return false;
                }

                presentForAllBlobs &= length == Ckzg.BytesPerCell;
            }

            if (presentForAllBlobs)
            {
                presentMask |= new BlobCellMask(UInt128.One << cellIndex);
            }

            position++;
        }

        return true;
    }

    /// <summary>
    /// Copies the columns of <paramref name="selectedMask"/> (a subset of <paramref name="sourceMask"/>)
    /// out of a flattened cell array into a new flattened array.
    /// </summary>
    public static byte[][] SelectFlattenedCells(byte[][] flattenedCells, BlobCellMask sourceMask, BlobCellMask selectedMask, int blobCount)
    {
        int sourceCellsPerBlob = sourceMask.Count;
        int selectedCellsPerBlob = selectedMask.Count;
        if (blobCount < 0
            || selectedMask.Except(sourceMask) != BlobCellMask.Empty
            || sourceCellsPerBlob != 0 && blobCount > int.MaxValue / sourceCellsPerBlob
            || selectedCellsPerBlob != 0 && blobCount > int.MaxValue / selectedCellsPerBlob
            || flattenedCells.Length < blobCount * sourceCellsPerBlob)
        {
            return [];
        }

        byte[][] cells = new byte[blobCount * selectedCellsPerBlob][];
        for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
        {
            int outIndex = blobIndex * selectedCellsPerBlob;
            int sourceIndex = blobIndex * sourceCellsPerBlob;
            int sourcePosition = 0;
            foreach (int cellIndex in sourceMask.EnumerateSetBits())
            {
                if (selectedMask.Contains(cellIndex))
                {
                    cells[outIndex++] = flattenedCells[sourceIndex + sourcePosition];
                }

                sourcePosition++;
            }
        }

        return cells;
    }

    /// <summary>
    /// Selects proofs for locally available requested cells of one blob.
    /// </summary>
    public static byte[][] SelectProofs(ShardBlobNetworkWrapper wrapper, int blobIndex, BlobCellMask requestedMask)
    {
        if (blobIndex < 0
            || blobIndex >= wrapper.Commitments.Length
            || wrapper.ProofCount < (blobIndex + 1) * Ckzg.CellsPerExtBlob)
        {
            return [];
        }

        BlobCellMask availableMask = wrapper.GetAvailableCellMask() & requestedMask;
        byte[][] proofs = new byte[availableMask.Count][];
        int i = 0;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            proofs[i++] = wrapper.GetProofs(blobIndex * Ckzg.CellsPerExtBlob + cellIndex).ToArray();
        }

        return proofs;
    }

    /// <summary>
    /// Merges disjoint verified cells into a blob-major flattened cell array.
    /// </summary>
    public static byte[][] MergeFlattenedCells(
        byte[][]? currentCells,
        BlobCellMask currentMask,
        byte[][] addedCells,
        BlobCellMask addedMask,
        int blobCount)
    {
        if (currentCells is null || currentMask.IsEmpty)
        {
            return addedCells;
        }

        BlobCellMask mergedMask = currentMask | addedMask;
        int currentCellsPerBlob = currentMask.Count;
        int addedCellsPerBlob = addedMask.Count;
        int mergedCellsPerBlob = mergedMask.Count;
        byte[][] mergedCells = new byte[blobCount * mergedCellsPerBlob][];

        for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
        {
            int mergedOffset = blobIndex * mergedCellsPerBlob;
            int currentOffset = blobIndex * currentCellsPerBlob;
            int addedOffset = blobIndex * addedCellsPerBlob;
            int currentPosition = 0;
            int addedPosition = 0;
            int mergedPosition = 0;

            foreach (int cellIndex in mergedMask.EnumerateSetBits())
            {
                if (addedMask.Contains(cellIndex))
                {
                    mergedCells[mergedOffset + mergedPosition] = addedCells[addedOffset + addedPosition++];
                }
                else if (currentMask.Contains(cellIndex))
                {
                    mergedCells[mergedOffset + mergedPosition] = currentCells[currentOffset + currentPosition];
                }

                if (currentMask.Contains(cellIndex))
                {
                    currentPosition++;
                }

                mergedPosition++;
            }
        }

        return mergedCells;
    }
}
