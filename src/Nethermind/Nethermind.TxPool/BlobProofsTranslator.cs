// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Threading;
using Nethermind.Crypto;

namespace Nethermind.TxPool;

internal static class BlobProofsTranslator
{
    public static bool TryTranslateToCurrentProofVersion(Transaction tx, ProofVersion currentProofVersion)
    {
        if (tx is not { CarriesBlobs: true, NetworkWrapper: ShardBlobNetworkWrapper wrapper }
            || wrapper.Version == currentProofVersion)
        {
            return true;
        }

        if (!ValidateSourceBlobWrapper(tx, wrapper))
        {
            return false;
        }

        if (wrapper.Version is ProofVersion.V0 && currentProofVersion is ProofVersion.V1)
        {
            return TryConvertBlobProofsToCellProofs(tx, wrapper);
        }

        if (wrapper.Version is ProofVersion.V1 && currentProofVersion is ProofVersion.V0)
        {
            return TryConvertCellProofsToBlobProofs(tx, wrapper);
        }

        return true;
    }

    private static bool TryConvertBlobProofsToCellProofs(Transaction tx, ShardBlobNetworkWrapper wrapper)
    {
        int blobCount = wrapper.Blobs.Length;
        const int proofsPerBlobLength = Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof;
        byte[] cellProofs = new byte[proofsPerBlobLength * blobCount];

        if (blobCount <= 1)
        {
            if (blobCount == 1 && !TryComputeCellProofsForBlob(wrapper.Blobs[0], cellProofs, 0, proofsPerBlobLength))
            {
                return false;
            }
        }
        else
        {
            _ = KzgPolynomialCommitments.CkzgSetup;
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobCount, blobIndex =>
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
                return false;
            }
        }

        tx.NetworkWrapper = wrapper with { Proofs = cellProofs, Version = ProofVersion.V1 };
        tx.ClearLengthCache();
        return true;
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

    private static bool TryConvertCellProofsToBlobProofs(Transaction tx, ShardBlobNetworkWrapper wrapper)
    {
        int blobCount = wrapper.Blobs.Length;
        byte[] proofs = new byte[blobCount * Ckzg.BytesPerProof];

        if (blobCount <= 1)
        {
            if (blobCount == 1 && !TryComputeBlobProofForBlob(wrapper.Blobs[0], wrapper.Commitments[0], proofs, 0))
            {
                return false;
            }
        }
        else
        {
            _ = KzgPolynomialCommitments.CkzgSetup;
            int failed = 0;
            ParallelUnbalancedWork.For(0, blobCount, i =>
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
                return false;
            }
        }

        tx.NetworkWrapper = wrapper with { Proofs = proofs, Version = ProofVersion.V0 };
        tx.ClearLengthCache();
        return true;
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
