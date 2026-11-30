// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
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

    /// <summary>
    /// Number of systematic cells (indices <c>0..63</c>) that map directly to contiguous 2,048-byte slices of the raw blob.
    /// </summary>
    internal const int SystematicCellCount = Ckzg.CellsPerExtBlob / 2;

    // 512 * 2 KiB = 1 MiB keeps per-chunk flat cell buffers inside ArrayPool TLS buckets.
    private const int MaxCellsPerVerificationChunk = 512;

    /// <summary>Returns whether <paramref name="mask"/> includes any extended parity cell (<c>64..127</c>).</summary>
    internal static bool HasExtendedCells(BlobCellMask mask) => (mask.Value >> SystematicCellCount) != 0;

    /// <summary>
    /// Validates sparse-cell shape and KZG proofs against the wrapper commitments.
    /// </summary>
    /// <returns><c>true</c> when the sparse cells are well formed and cryptographically valid.</returns>
    /// <remarks>
    /// For a non-V1 wrapper, a <c>true</c> result only means that sparse-cell fields are absent; no KZG
    /// verification is performed. Callers must check <see cref="ShardBlobNetworkWrapper.Version"/> first.
    /// </remarks>
    public static bool ValidateCells(ShardBlobNetworkWrapper wrapper)
    {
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
        return KzgPolynomialCommitments.VerifyInChunks(
            totalCells,
            KzgPolynomialCommitments.MinCellsPerVerificationChunk,
            MaxCellsPerVerificationChunk,
            (int start, int length, ref int _) => ValidateCellRange(wrapper, cellIndices, start, length, cellsPerBlob, setup));
    }

    private static bool ValidateCellRange(
        ShardBlobNetworkWrapper wrapper,
        ReadOnlySpan<int> cellIndices,
        int start,
        int length,
        int cellsPerBlob,
        nint setup)
    {
        using ArrayPoolSpan<byte> flatCommitments = new(length * Ckzg.BytesPerCommitment);
        using ArrayPoolSpan<byte> flatProofs = new(length * Ckzg.BytesPerProof);
        using ArrayPoolSpan<byte> flatCells = new(length * Ckzg.BytesPerCell);
        using ArrayPoolSpan<ulong> indices = new(length);

        try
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

            return Ckzg.VerifyCellKzgProofBatch(flatCommitments, indices, flatCells, flatProofs, length, setup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// Recovers complete blobs and canonical cell proofs from previously verified sparse cells.
    /// </summary>
    /// <remarks>
    /// This method validates array shape but deliberately does not repeat KZG verification. Callers must only pass
    /// cells that were verified against <see cref="ShardBlobNetworkWrapper.Commitments"/> before being retained.
    /// </remarks>
    /// <param name="wrapper">A V1 wrapper containing at least 64 verified cells for every blob.</param>
    /// <param name="recoveredWrapper">The wrapper containing complete blobs and recovered proofs on success.</param>
    /// <returns><c>true</c> when all blobs were recovered.</returns>
    public static bool TryRecoverBlobsFromVerifiedCells(
        ShardBlobNetworkWrapper wrapper,
        out ShardBlobNetworkWrapper recoveredWrapper)
    {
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
        const int proofsPerBlobLength = Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof;
        byte[] proofs = new byte[blobCount * proofsPerBlobLength];
        using ArrayPoolSpan<ulong> indices = new(cellsPerBlob);

        int indexPosition = 0;
        foreach (int cellIndex in wrapper.CellMask.EnumerateSetBits())
        {
            indices[indexPosition++] = (ulong)cellIndex;
        }

        nint setup = KzgPolynomialCommitments.CkzgSetup;
        if (blobCount == 1)
        {
            if (!TryRecoverSingleBlob(cells, indices, 0, cellsPerBlob, blobs, proofs, proofsPerBlobLength, setup))
            {
                return false;
            }
        }
        else
        {
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobCount, blobIndex =>
            {
                if (Volatile.Read(ref failed) != 0)
                {
                    return;
                }

                if (!TryRecoverSingleBlob(cells, indices, blobIndex, cellsPerBlob, blobs, proofs, proofsPerBlobLength, setup))
                {
                    Volatile.Write(ref failed, 1);
                }
            });

            if (Volatile.Read(ref failed) != 0)
            {
                return false;
            }
        }

        recoveredWrapper = wrapper with
        {
            Blobs = blobs,
            Proofs = proofs,
            CellMask = BlobCellMask.Empty,
            Cells = null,
        };
        return true;
    }

    private static bool TryRecoverSingleBlob(
        byte[][] cells,
        ReadOnlySpan<ulong> indices,
        int blobIndex,
        int cellsPerBlob,
        byte[][] blobs,
        byte[] proofs,
        int proofsPerBlobLength,
        nint setup)
    {
        using ArrayPoolSpan<byte> inputCells = new(cellsPerBlob * Ckzg.BytesPerCell);
        using ArrayPoolSpan<byte> recoveredCells = new(Ckzg.CellsPerExtBlob * Ckzg.BytesPerCell);

        int sourceOffset = blobIndex * cellsPerBlob;
        for (int cellPosition = 0; cellPosition < cellsPerBlob; cellPosition++)
        {
            cells[sourceOffset + cellPosition].CopyTo(
                inputCells.Slice(cellPosition * Ckzg.BytesPerCell, Ckzg.BytesPerCell));
        }

        try
        {
            Ckzg.RecoverCellsAndKzgProofs(
                recoveredCells,
                proofs.AsSpan(blobIndex * proofsPerBlobLength, proofsPerBlobLength),
                indices,
                inputCells,
                cellsPerBlob,
                setup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }

        blobs[blobIndex] = recoveredCells.Slice(0, Ckzg.BytesPerBlob).ToArray();
        return true;
    }

    /// <summary>
    /// Gets the requested locally available cells in blob-major order.
    /// </summary>
    /// <returns><c>true</c> when at least one requested cell is available for every blob.</returns>
    public static bool TryGetFlattenedCells(ShardBlobNetworkWrapper wrapper, BlobCellMask requestedMask, out byte[][] cells) =>
        TryGetFlattenedCellsCore(wrapper, blobVersionedHashes: null, requestedMask, extendedCellsCache: null, validateCanonical: true, out cells);

    /// <summary>
    /// Gets the requested locally available cells from already-validated blobs, avoiding canonical re-validation on
    /// systematic cells (<c>0..63</c>) and lazily caching extended cells (<c>64..127</c>) by versioned hash.
    /// </summary>
    internal static bool TryGetFlattenedCellsFromValidatedBlobs(
        ShardBlobNetworkWrapper wrapper,
        byte[]?[]? blobVersionedHashes,
        BlobCellMask requestedMask,
        LruCache<ValueHash256, byte[]>? extendedCellsCache,
        out byte[][] cells) =>
        TryGetFlattenedCellsCore(wrapper, blobVersionedHashes, requestedMask, extendedCellsCache, validateCanonical: false, out cells);

    private static bool TryGetFlattenedCellsCore(
        ShardBlobNetworkWrapper wrapper,
        byte[]?[]? blobVersionedHashes,
        BlobCellMask requestedMask,
        LruCache<ValueHash256, byte[]>? extendedCellsCache,
        bool validateCanonical,
        out byte[][] cells)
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
                    if (validateCanonical && !KzgPolynomialCommitments.IsCanonicalBlob(blob))
                    {
                        cells = [];
                        return false;
                    }

                    CopySystematicCells(blob, availableMask, result, blobIndex * cellsPerBlob);
                }

                cells = result;
                return true;
            }

            using ArrayPoolListRef<int> missedBlobs = new(blobCount);
            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                byte[]? blobVersionedHash = GetBlobVersionedHash(blobVersionedHashes, blobIndex);
                if (TryGetCachedExtendedCells(blobVersionedHash, extendedCellsCache, out byte[]? extendedCells))
                {
                    byte[] blob = wrapper.Blobs[blobIndex];
                    if (validateCanonical && !KzgPolynomialCommitments.IsCanonicalBlob(blob))
                    {
                        cells = [];
                        return false;
                    }

                    CopyCellsFromBlobAndExtended(blob, extendedCells, availableMask, result, blobIndex * cellsPerBlob);
                }
                else
                {
                    missedBlobs.Add(blobIndex);
                }
            }

            if (missedBlobs.Count > 0)
            {
                nint setup = KzgPolynomialCommitments.CkzgSetup;
                if (missedBlobs.Count == 1)
                {
                    int blobIndex = missedBlobs[0];
                    if (!TryComputeAndCopyCells(wrapper.Blobs[blobIndex], GetBlobVersionedHash(blobVersionedHashes, blobIndex), availableMask, extendedCellsCache, result, blobIndex * cellsPerBlob, setup))
                    {
                        cells = [];
                        return false;
                    }
                }
                else
                {
                    int[] misses = missedBlobs.UnsafeGetInternalArray();
                    int missCount = missedBlobs.Count;
                    int failed = 0;
                    ParallelUnbalancedWork.For(0, missCount, i =>
                    {
                        if (Volatile.Read(ref failed) != 0)
                        {
                            return;
                        }

                        int blobIndex = misses[i];
                        if (!TryComputeAndCopyCells(wrapper.Blobs[blobIndex], GetBlobVersionedHash(blobVersionedHashes, blobIndex), availableMask, extendedCellsCache, result, blobIndex * cellsPerBlob, setup))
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

    /// <summary>
    /// Extracts the requested cells of a single full blob, slicing systematic cells (<c>0..63</c>) directly and
    /// lazily computing and caching extended cells (<c>64..127</c>) when needed.
    /// </summary>
    internal static bool TryGetCellsForFullBlob(
        byte[] blob,
        byte[]? blobVersionedHash,
        BlobCellMask availableMask,
        LruCache<ValueHash256, byte[]>? extendedCellsCache,
        bool validateCanonical,
        [NotNullWhen(true)] out byte[][]? cells)
    {
        if (blob.Length != Ckzg.BytesPerBlob || availableMask.IsEmpty)
        {
            cells = default;
            return false;
        }

        byte[][] result = new byte[availableMask.Count][];
        if (!HasExtendedCells(availableMask))
        {
            if (validateCanonical && !KzgPolynomialCommitments.IsCanonicalBlob(blob))
            {
                cells = default;
                return false;
            }

            CopySystematicCells(blob, availableMask, result, 0);
            cells = result;
            return true;
        }

        if (TryGetCachedExtendedCells(blobVersionedHash, extendedCellsCache, out byte[]? extendedCells))
        {
            if (validateCanonical && !KzgPolynomialCommitments.IsCanonicalBlob(blob))
            {
                cells = default;
                return false;
            }

            CopyCellsFromBlobAndExtended(blob, extendedCells, availableMask, result, 0);
            cells = result;
            return true;
        }

        nint setup = KzgPolynomialCommitments.CkzgSetup;
        if (!TryComputeAndCopyCells(blob, blobVersionedHash, availableMask, extendedCellsCache, result, 0, setup))
        {
            cells = default;
            return false;
        }

        cells = result;
        return true;
    }

    private static byte[]? GetBlobVersionedHash(byte[]?[]? blobVersionedHashes, int blobIndex) =>
        blobVersionedHashes is not null && (uint)blobIndex < (uint)blobVersionedHashes.Length
            ? blobVersionedHashes[blobIndex]
            : null;

    private static bool TryGetCachedExtendedCells(
        byte[]? blobVersionedHash,
        LruCache<ValueHash256, byte[]>? extendedCellsCache,
        [NotNullWhen(true)] out byte[]? extendedCells)
    {
        if (extendedCellsCache is not null
            && blobVersionedHash is { Length: Eip4844Constants.BytesPerBlobVersionedHash }
            && extendedCellsCache.TryGet(new ValueHash256(blobVersionedHash), out extendedCells)
            && extendedCells is not null)
        {
            return true;
        }

        extendedCells = null;
        return false;
    }

    private static bool TryComputeAndCopyCells(
        byte[] blob,
        byte[]? blobVersionedHash,
        BlobCellMask availableMask,
        LruCache<ValueHash256, byte[]>? extendedCellsCache,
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

        if (extendedCellsCache is not null && blobVersionedHash is { Length: Eip4844Constants.BytesPerBlobVersionedHash })
        {
            byte[] extendedCells = allCells.Slice(Ckzg.BytesPerBlob, Ckzg.BytesPerBlob).ToArray();
            extendedCellsCache.Set(new ValueHash256(blobVersionedHash), extendedCells);
        }

        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = allCells.Slice(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
        }

        return true;
    }

    private static void CopySystematicCells(byte[] blob, BlobCellMask availableMask, byte[][] destination, int destinationOffset)
    {
        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = blob.AsSpan(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
        }
    }

    private static void CopyCellsFromBlobAndExtended(
        byte[] blob,
        byte[] extendedCells,
        BlobCellMask availableMask,
        byte[][] destination,
        int destinationOffset)
    {
        int outIndex = destinationOffset;
        foreach (int cellIndex in availableMask.EnumerateSetBits())
        {
            destination[outIndex++] = cellIndex < SystematicCellCount
                ? blob.AsSpan(cellIndex * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray()
                : extendedCells.AsSpan((cellIndex - SystematicCellCount) * Ckzg.BytesPerCell, Ckzg.BytesPerCell).ToArray();
        }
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
