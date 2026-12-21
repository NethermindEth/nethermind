// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the EIP-8141 transaction hash <c>keccak(FRAME_TX_TYPE || rlp([sig_hash, witness_hash]))</c>, where
/// <c>witness_hash = keccak(concat(keccak(proof) for each proof frame))</c>.</summary>
/// <remarks>The identifying hash, not that of the encoding: a stripped proof's digest takes the place of its bytes, so the hash
/// survives aggregation (EIP-8141 § Transaction Hash).</remarks>
public static class FrameTxHash
{
    // FRAME_TX_TYPE || 0xf842 || 0xa0 || sig_hash || 0xa0 || witness_hash
    private const int PreimageLength = 1 + 2 + 2 * (1 + Hash256.Size);

    /// <summary>The identifying hash of <paramref name="transaction"/>, a frame transaction.</summary>
    public static Hash256 Compute(Transaction transaction) => new(ComputeValue(transaction));

    /// <summary>Sets the identifying hash of the frame transaction <paramref name="transaction"/> from its current
    /// fields and memoizes its signature hash alongside it.</summary>
    /// <remarks>The signature hash is recorded after the hash, as setting the hash drops it.</remarks>
    public static void SetHashes(Transaction transaction)
    {
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(transaction);
        transaction.Hash = new Hash256(ComputeValue(transaction, in sigHash, memoizeDigests: true));
        transaction.FrameSigHash = new Hash256(sigHash);
    }

    /// <summary>The hash of <paramref name="transaction"/> of any type: <see cref="Compute(Transaction)"/> for a frame
    /// transaction, otherwise that of its encoding.</summary>
    public static Hash256 ComputeAnyType(Transaction transaction) =>
        transaction.Type == TxType.FrameTx
            ? Compute(transaction)
            : TxDecoder.Instance.ComputeHash(transaction, RlpBehaviors.SkipTypedWrapping);

    /// <inheritdoc cref="Compute(Transaction)"/>
    public static ValueHash256 ComputeValue(Transaction transaction) =>
        ComputeValue(transaction, FrameTxSigHash.ComputeValue(transaction), memoizeDigests: true);

    /// <param name="memoizeDigests">Whether to keep each proof digest on its frame; a transaction about to be discarded
    /// would only allocate them.</param>
    [SkipLocalsInit]
    private static ValueHash256 ComputeValue(Transaction transaction, in ValueHash256 sigHash, bool memoizeDigests)
    {
        TxFrame[] frames = transaction.Frames ?? [];
        // Every proof frame, not only the leading ones: the sig hash elides them all, so a misplaced proof must still be hashed.
        int proofCount = 0;
        foreach (TxFrame frame in frames)
        {
            if (frame.IsProof) proofCount++;
        }

        // Also reached before validation (eth_sendTransaction, eth_simulateV1), so proofCount may exceed MAX_FRAMES.
        Span<byte> digests = proofCount <= Eip8141Constants.MaxFrames
            ? stackalloc byte[Eip8141Constants.MaxFrames * Hash256.Size]
            : new byte[proofCount * Hash256.Size];
        int proofIndex = 0;
        foreach (TxFrame frame in frames)
        {
            if (!frame.IsProof) continue;
            Span<byte> digest = digests.Slice(proofIndex++ * Hash256.Size, Hash256.Size);
            if (memoizeDigests) frame.ProofDigest.Bytes.CopyTo(digest);
            else ValueKeccak.Compute(frame.Proof.Span).Bytes.CopyTo(digest);
        }

        Span<byte> preimage = stackalloc byte[PreimageLength];
        preimage[0] = (byte)TxType.FrameTx;
        preimage[1] = 0xf8;
        preimage[2] = 2 * (1 + Hash256.Size);
        preimage[3] = 0x80 + Hash256.Size;
        sigHash.Bytes.CopyTo(preimage[4..]);
        preimage[4 + Hash256.Size] = 0x80 + Hash256.Size;
        ValueKeccak.Compute(digests[..(proofCount * Hash256.Size)]).Bytes.CopyTo(preimage[(5 + Hash256.Size)..]);
        return ValueKeccak.Compute(preimage);
    }

    /// <summary>The identifying hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>.</summary>
    public static ValueHash256 ComputeValue(ReadOnlySpan<byte> typedEncoding)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes);
        ValueHash256 hash = ComputeValue(transaction!, FrameTxSigHash.ComputeValue(transaction!), memoizeDigests: false);
        TxDecoder.TxObjectPool.Return(transaction!);
        return hash;
    }

    /// <summary>The identifying hash of the frame transaction whose typed encoding is <paramref name="typedEncoding"/>, decoded without copying the frame data.</summary>
    public static ValueHash256 ComputeValue(Memory<byte> typedEncoding)
    {
        Transaction? transaction = null;
        RlpReader reader = new(typedEncoding.Span);
        TxDecoder.Instance.Decode(ref reader, ref transaction, RlpBehaviors.SkipTypedWrapping | RlpBehaviors.ExcludeHashes, typedEncoding);
        ValueHash256 hash = ComputeValue(transaction!, FrameTxSigHash.ComputeValue(transaction!), memoizeDigests: false);
        TxDecoder.TxObjectPool.Return(transaction!);
        return hash;
    }
}
