// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using CkzgLib;
using Nethermind.Core;
using Nethermind.Core.Collections;

namespace Nethermind.Crypto;

internal class BlobProofsManagerV0 : IBlobProofsManager
{
    public static BlobProofsManagerV0 Instance { get; } = new BlobProofsManagerV0();

    public ShardBlobNetworkWrapper AllocateWrapper(params ReadOnlySpan<byte[]> blobs)
    {
        ShardBlobNetworkWrapper result = new(blobs.ToArray(), new byte[blobs.Length][], new byte[blobs.Length * Ckzg.BytesPerProof], ProofVersion.V0);

        for (int i = 0; i < blobs.Length; i++)
        {
            result.Commitments[i] = new byte[Ckzg.BytesPerCommitment];
        }

        return result;
    }

    public void ComputeProofsAndCommitments(ShardBlobNetworkWrapper wrapper)
    {
        for (int i = 0; i < wrapper.Blobs.Length; i++)
        {
            Ckzg.BlobToKzgCommitment(wrapper.Commitments[i], wrapper.Blobs[i], KzgPolynomialCommitments.CkzgSetup);
            Ckzg.ComputeBlobKzgProof(wrapper.Proofs.AsSpan(i * Ckzg.BytesPerProof, Ckzg.BytesPerProof), wrapper.Blobs[i], wrapper.Commitments[i], KzgPolynomialCommitments.CkzgSetup);
        }
    }

    public bool ValidateLengths(ShardBlobNetworkWrapper wrapper)
    {
        if (wrapper.Blobs.Length != wrapper.Commitments.Length || wrapper.Blobs.Length * Ckzg.BytesPerProof != wrapper.Proofs.Length)
        {
            return false;
        }

        for (int i = 0; i < wrapper.Blobs.Length; i++)
        {
            if (wrapper.Blobs[i].Length != Ckzg.BytesPerBlob || wrapper.Commitments[i].Length != Ckzg.BytesPerCommitment)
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
        if (wrapper.Version is not ProofVersion.V0)
        {
            return false;
        }

        // Nothing to prove: a bundle without blobs (e.g. a block with no blob transactions) is valid, and the
        // batch verifier below cannot be handed empty inputs.
        if (wrapper.Blobs.Length == 0)
        {
            return wrapper.Commitments.Length == 0 && wrapper.Proofs.Length == 0;
        }

        if (wrapper.Blobs.Length is 1 && wrapper.Commitments.Length is 1 && wrapper.Proofs.Length is Ckzg.BytesPerProof)
        {
            try
            {
                return Ckzg.VerifyBlobKzgProof(wrapper.Blobs[0], wrapper.Commitments[0], wrapper.Proofs, KzgPolynomialCommitments.CkzgSetup);
            }
            catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
            {
                unavailable = e is ApplicationException or InsufficientMemoryException;
                return false;
            }
        }

        int length = wrapper.Blobs.Length * Ckzg.BytesPerBlob;
        using ArrayPoolSpan<byte> flatBlobs = new(length);

        length = wrapper.Blobs.Length * Ckzg.BytesPerCommitment;
        using ArrayPoolSpan<byte> flatCommitments = new(length);

        for (int i = 0; i < wrapper.Blobs.Length; i++)
        {
            wrapper.Blobs[i].CopyTo(flatBlobs.Slice(i * Ckzg.BytesPerBlob, Ckzg.BytesPerBlob));
            wrapper.Commitments[i].CopyTo(flatCommitments.Slice(i * Ckzg.BytesPerCommitment, Ckzg.BytesPerCommitment));
        }

        try
        {
            return Ckzg.VerifyBlobKzgProofBatch(flatBlobs, flatCommitments, wrapper.Proofs, wrapper.Blobs.Length, KzgPolynomialCommitments.CkzgSetup);
        }
        catch (Exception e) when (e is ArgumentException or ApplicationException or InsufficientMemoryException)
        {
            unavailable = e is ApplicationException or InsufficientMemoryException;
            return false;
        }
    }
}
