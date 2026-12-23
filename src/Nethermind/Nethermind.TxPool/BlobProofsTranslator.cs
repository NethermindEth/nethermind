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
    private const int Computed = 0;
    private const int InvalidInput = 1;
    private const int ComputeUnavailable = 2;

    /// <param name="tx">The transaction the sidecar belongs to.</param>
    /// <param name="wrapper">The sidecar, replaced by its translation when its proof version differs from <paramref name="currentProofVersion"/>.</param>
    /// <param name="currentProofVersion">The proof version the sidecar must carry.</param>
    /// <param name="getManager">Supplies the verifier of the sidecar's current proof version.</param>
    /// <returns><see cref="AcceptTxResult.Accepted"/> when the sidecar carries <paramref name="currentProofVersion"/>,
    /// <see cref="AcceptTxResult.BlobVerificationUnavailable"/> when a local failure prevented verifying or translating it,
    /// otherwise <see cref="AcceptTxResult.Invalid"/>.</returns>
    public static AcceptTxResult TranslateToCurrentProofVersion(Transaction tx, ref ShardBlobNetworkWrapper? wrapper, ProofVersion currentProofVersion, Func<ProofVersion, IBlobProofsManager> getManager)
    {
        if (!tx.CarriesBlobs || wrapper is null || wrapper.Version == currentProofVersion)
        {
            return AcceptTxResult.Accepted;
        }

        AcceptTxResult validation = ValidateSourceBlobWrapper(tx, wrapper, getManager(wrapper.Version));
        if (!validation)
        {
            return validation;
        }

        int outcome = Computed;
        ShardBlobNetworkWrapper translated = (wrapper.Version, currentProofVersion) switch
        {
            (ProofVersion.V0, ProofVersion.V1) => ConvertBlobProofsToCellProofs(wrapper, out outcome),
            (ProofVersion.V1, ProofVersion.V0) => ConvertCellProofsToBlobProofs(wrapper, out outcome),
            _ => wrapper
        };

        switch (outcome)
        {
            case Computed:
                wrapper = translated;
                return AcceptTxResult.Accepted;
            case ComputeUnavailable:
                return AcceptTxResult.BlobVerificationUnavailable;
            default:
                return AcceptTxResult.Invalid;
        }
    }

    private static ShardBlobNetworkWrapper ConvertBlobProofsToCellProofs(ShardBlobNetworkWrapper wrapper, out int outcome)
    {
        int blobCount = wrapper.Blobs.Length;
        const int proofsPerBlobLength = Ckzg.CellsPerExtBlob * Ckzg.BytesPerProof;
        byte[] cellProofs = new byte[proofsPerBlobLength * blobCount];

        if (blobCount <= 1 || !BlobTxDistinctSortedPool.CanParallelizePeerKzg)
        {
            for (int blobIndex = 0; blobIndex < blobCount; blobIndex++)
            {
                outcome = ComputeCellProofsForBlob(wrapper.Blobs[blobIndex], cellProofs, blobIndex * proofsPerBlobLength, proofsPerBlobLength);
                if (outcome != Computed)
                {
                    return wrapper;
                }
            }
        }
        else
        {
            int failed = Computed;
            ParallelUnbalancedWork.For(0, blobCount, BlobTxDistinctSortedPool.PeerKzgParallelOptions, blobIndex =>
            {
                if (Volatile.Read(ref failed) != Computed)
                {
                    return;
                }

                int blobOutcome = ComputeCellProofsForBlob(wrapper.Blobs[blobIndex], cellProofs, blobIndex * proofsPerBlobLength, proofsPerBlobLength);
                if (blobOutcome != Computed)
                {
                    Interlocked.CompareExchange(ref failed, blobOutcome, Computed);
                }
            });

            outcome = Volatile.Read(ref failed);
            if (outcome != Computed)
            {
                return wrapper;
            }
        }

        outcome = Computed;
        return wrapper with { Proofs = cellProofs, Version = ProofVersion.V1 };
    }

    private static int ComputeCellProofsForBlob(byte[] blob, byte[] cellProofs, int offset, int length)
    {
        try
        {
            KzgPolynomialCommitments.ComputeCellProofs(blob, cellProofs.AsSpan(offset, length));
            return Computed;
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return e is ArgumentException ? InvalidInput : ComputeUnavailable;
        }
    }

    private static ShardBlobNetworkWrapper ConvertCellProofsToBlobProofs(ShardBlobNetworkWrapper wrapper, out int outcome)
    {
        int blobCount = wrapper.Blobs.Length;
        byte[] proofs = new byte[blobCount * Ckzg.BytesPerProof];

        if (blobCount <= 1 || !BlobTxDistinctSortedPool.CanParallelizePeerKzg)
        {
            for (int i = 0; i < blobCount; i++)
            {
                outcome = ComputeBlobProofForBlob(wrapper.Blobs[i], wrapper.Commitments[i], proofs, i * Ckzg.BytesPerProof);
                if (outcome != Computed)
                {
                    return wrapper;
                }
            }
        }
        else
        {
            int failed = Computed;
            ParallelUnbalancedWork.For(0, blobCount, BlobTxDistinctSortedPool.PeerKzgParallelOptions, i =>
            {
                if (Volatile.Read(ref failed) != Computed)
                {
                    return;
                }

                int blobOutcome = ComputeBlobProofForBlob(wrapper.Blobs[i], wrapper.Commitments[i], proofs, i * Ckzg.BytesPerProof);
                if (blobOutcome != Computed)
                {
                    Interlocked.CompareExchange(ref failed, blobOutcome, Computed);
                }
            });

            outcome = Volatile.Read(ref failed);
            if (outcome != Computed)
            {
                return wrapper;
            }
        }

        outcome = Computed;
        return wrapper with { Proofs = proofs, Version = ProofVersion.V0 };
    }

    private static int ComputeBlobProofForBlob(byte[] blob, byte[] commitment, byte[] proofs, int offset)
    {
        try
        {
            KzgPolynomialCommitments.ComputeBlobProof(blob, commitment, proofs.AsSpan(offset, Ckzg.BytesPerProof));
            return Computed;
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            return e is ArgumentException ? InvalidInput : ComputeUnavailable;
        }
    }

    private static AcceptTxResult ValidateSourceBlobWrapper(Transaction tx, ShardBlobNetworkWrapper wrapper, IBlobProofsManager proofVerifier)
    {
        if (tx.BlobVersionedHashes is null)
        {
            return AcceptTxResult.Invalid;
        }

        using ArrayPoolListRef<byte[]> blobVersionedHashes = new(tx.BlobVersionedHashes.Length);
        for (int i = 0; i < tx.BlobVersionedHashes.Length; i++)
        {
            if (tx.BlobVersionedHashes[i] is not byte[] blobVersionedHash)
            {
                return AcceptTxResult.Invalid;
            }

            blobVersionedHashes.Add(blobVersionedHash);
        }

        if (!proofVerifier.ValidateLengths(wrapper) || !proofVerifier.ValidateHashes(wrapper, blobVersionedHashes.AsSpan()))
            return AcceptTxResult.Invalid;

        if (proofVerifier.ValidateProofs(wrapper, out bool unavailable)) return AcceptTxResult.Accepted;
        return unavailable ? AcceptTxResult.BlobVerificationUnavailable : AcceptTxResult.Invalid;
    }
}
