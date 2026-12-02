// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.TxPool.Collections;

namespace Nethermind.TxPool;

internal static class BlobProofsTranslator
{
    /// <param name="tx">The transaction the sidecar belongs to.</param>
    /// <param name="wrapper">The sidecar, replaced by its translation when its proof version differs from <paramref name="currentProofVersion"/>.</param>
    /// <param name="currentProofVersion">The proof version the sidecar must carry.</param>
    public static bool TryTranslateToCurrentProofVersion(Transaction tx, ref ShardBlobNetworkWrapper? wrapper, ProofVersion currentProofVersion)
    {
        if (!tx.CarriesBlobs || wrapper is null || wrapper.Version == currentProofVersion)
        {
            return true;
        }

        if (!ValidateSourceBlobWrapper(tx, wrapper))
        {
            return false;
        }

        ShardBlobNetworkWrapper? translated = (wrapper.Version, currentProofVersion) switch
        {
            (ProofVersion.V0, ProofVersion.V1) => ConvertBlobProofsToCellProofs(wrapper),
            (ProofVersion.V1, ProofVersion.V0) => ConvertCellProofsToBlobProofs(wrapper),
            _ => wrapper
        };

        wrapper = translated ?? wrapper;
        return translated is not null;
    }

    private static ShardBlobNetworkWrapper? ConvertBlobProofsToCellProofs(ShardBlobNetworkWrapper wrapper)
    {
        int blobCount = wrapper.Blobs.Length;
        const int proofsPerBlobLength = Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof;
        byte[] cellProofs = new byte[proofsPerBlobLength * blobCount];

        if (blobCount <= 1 || !BlobTxDistinctSortedPool.CanParallelizePeerKzg)
        {
            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                if (!TryComputeCellProofsForBlob(wrapper.Blobs[blobIndex], cellProofs, blobIndex * proofsPerBlobLength, proofsPerBlobLength))
                {
                    return null;
                }
            }
        }
        else
        {
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobCount, BlobTxDistinctSortedPool.PeerKzgParallelOptions, blobIndex =>
            {
                if (Volatile.Read(ref failed) != 0)
                {
                    return;
                }

                if (!TryComputeCellProofsForBlob(wrapper.Blobs[blobIndex], cellProofs, blobIndex * proofsPerBlobLength, proofsPerBlobLength))
                {
                    Volatile.Write(ref failed, 1);
                }
            });

            if (Volatile.Read(ref failed) != 0)
            {
                return null;
            }
        }

        return wrapper with { Proofs = cellProofs, Version = ProofVersion.V1 };
    }

    private static bool TryComputeCellProofsForBlob(byte[] blob, byte[] cellProofs, int offset, int length)
    {
        try
        {
            KzgPolynomialCommitments.ComputeCellProofs(blob, cellProofs.AsSpan(offset, length));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }
    }

    private static ShardBlobNetworkWrapper? ConvertCellProofsToBlobProofs(ShardBlobNetworkWrapper wrapper)
    {
        int blobCount = wrapper.Blobs.Length;
        byte[] proofs = new byte[blobCount * Ckzg.BytesPerProof];

        if (blobCount <= 1 || !BlobTxDistinctSortedPool.CanParallelizePeerKzg)
        {
            for (int i = 0; i < blobCount; i++)
            {
                if (!TryComputeBlobProofForBlob(wrapper.Blobs[i], wrapper.Commitments[i], proofs, i * Ckzg.BytesPerProof))
                {
                    return null;
                }
            }
        }
        else
        {
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobCount, BlobTxDistinctSortedPool.PeerKzgParallelOptions, i =>
            {
                if (Volatile.Read(ref failed) != 0)
                {
                    return;
                }

                if (!TryComputeBlobProofForBlob(wrapper.Blobs[i], wrapper.Commitments[i], proofs, i * Ckzg.BytesPerProof))
                {
                    Volatile.Write(ref failed, 1);
                }
            });

            if (Volatile.Read(ref failed) != 0)
            {
                return null;
            }
        }

        return wrapper with { Proofs = proofs, Version = ProofVersion.V0 };
    }

    private static bool TryComputeBlobProofForBlob(byte[] blob, byte[] commitment, byte[] proofs, int offset)
    {
        try
        {
            KzgPolynomialCommitments.ComputeBlobProof(blob, commitment, proofs.AsSpan(offset, Ckzg.BytesPerProof));
            return true;
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return false;
        }
    }

    private static bool ValidateSourceBlobWrapper(Transaction tx, ShardBlobNetworkWrapper wrapper)
    {
        if (tx.BlobVersionedHashes is null)
        {
            return false;
        }

        using ArrayPoolListRef<byte[]> blobVersionedHashes = new(tx.BlobVersionedHashes.Length);
        for (int i = 0; i < tx.BlobVersionedHashes.Length; i++)
        {
            if (tx.BlobVersionedHashes[i] is not byte[] blobVersionedHash)
            {
                return false;
            }

            blobVersionedHashes.Add(blobVersionedHash);
        }

        IBlobProofsVerifier proofVerifier = IBlobProofsManager.For(wrapper.Version);
        return proofVerifier.ValidateLengths(wrapper)
            && proofVerifier.ValidateHashes(wrapper, blobVersionedHashes.AsSpan())
            && proofVerifier.ValidateProofs(wrapper);
    }
}
