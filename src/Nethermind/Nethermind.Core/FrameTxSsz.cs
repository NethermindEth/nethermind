// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.InteropServices;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.Core;

/// <summary>The hash function of an SSZ Merkleization, the <c>hash</c> keyword of EIP-8526, with the Merkleization
/// primitives over it. Chunks are raw 32-byte values, as <see cref="Merkle"/> reads them.</summary>
public interface ISszTreeHasher
{
    /// <summary>SSZ <c>hash(left, right)</c>.</summary>
    static abstract UInt256 Hash(in UInt256 left, in UInt256 right);

    /// <summary>SSZ <c>merkleize(chunks, limit)</c>; a zero <paramref name="limit"/> means the chunk count.</summary>
    static abstract UInt256 Merkleize(ReadOnlySpan<UInt256> chunks, ulong limit);

    /// <summary>EIP-7916 <c>merkleize_progressive(chunks)</c>.</summary>
    static abstract UInt256 MerkleizeProgressive(ReadOnlySpan<UInt256> chunks);

    /// <summary>EIP-7916 <c>merkleize_progressive(pack(bytes))</c>.</summary>
    static abstract UInt256 MerkleizeProgressive(ReadOnlySpan<byte> bytes);

    /// <summary>The EIP-6493 signing hash of an object root under a domain, with this hash function's signing prefix.</summary>
    static abstract ValueHash256 SigningHash(in UInt256 objectRoot, in UInt256 domain);
}

/// <summary>Standard SSZ Merkleization over SHA-256, by way of <see cref="Merkle"/>.</summary>
public readonly struct Sha256SszTreeHasher : ISszTreeHasher
{
    public static UInt256 Hash(in UInt256 left, in UInt256 right) => Merkleize([left, right], 0);

    public static UInt256 Merkleize(ReadOnlySpan<UInt256> chunks, ulong limit)
    {
        Merkle.Merkleize(out UInt256 root, chunks, limit);
        return root;
    }

    public static UInt256 MerkleizeProgressive(ReadOnlySpan<UInt256> chunks)
    {
        Merkle.MerkleizeProgressive(out UInt256 root, chunks);
        return root;
    }

    public static UInt256 MerkleizeProgressive(ReadOnlySpan<byte> bytes)
    {
        Merkle.MerkleizeProgressive(out UInt256 root, bytes);
        return root;
    }

    /// <remarks>EIP-6493 has no signing prefix for SHA-256: the hash is the root of <c>SigningData</c>.</remarks>
    public static ValueHash256 SigningHash(in UInt256 objectRoot, in UInt256 domain) => FrameTxSsz<Sha256SszTreeHasher>.ToHash(Hash(objectRoot, domain));
}

/// <summary>The EIP-8141 frame transaction and receipt as the EIP-8526 SSZ types of EIPs#12845, and their hashes.</summary>
/// <remarks>
/// Only the hashes: the wire encoding stays RLP, and each field maps from the decoded <see cref="Transaction"/>.
/// <typeparamref name="THasher"/> is SHA-256 in the client; the Keccak-256 of EIPs#12845 reproduces its vectors.
/// </remarks>
public static class FrameTxSsz<THasher> where THasher : struct, ISszTreeHasher
{
    private const byte FrameSelectorBasic = 0x01;
    private const byte FrameSelectorImplicitTarget = 0x02;
    private const byte FrameSelectorProof = 0x03;
    private const byte PayloadSelectorBasic = 0x01;
    private const byte ReceiptSelectorFrameTx = 0x01;
    private const byte FrameReceiptSelectorBasic = 0x01;
    private const ulong MaxTopicsPerLog = 4;

    // EIP-7495 active_fields, bit i for field i.
    private const byte ActiveFieldsTwo = 0b11;
    private const byte ActiveFieldsThree = 0b111;
    private const byte ActiveFieldsBasicFrame = 0b11_1111;
    private const byte ActiveFieldsImplicitTargetFrame = 0b11_1011;
    private const byte ActiveFieldsProofFrame = 0b1100_1111;
    private const byte ActiveFieldsPayload = 0b111_1111;

    private const int MaxStackChunks = 64;

    /// <summary><c>DOMAIN_FRAME_TX</c>, <c>DomainType('0x06000008')</c> zero-padded to a <c>Domain</c>.</summary>
    private static readonly UInt256 DomainFrameTx = BytesChunk([(byte)TxType.FrameTx, 0x00, 0x00, 0x08]);

    /// <summary>EIP-8141 <c>compute_sig_hash(tx)</c>: the signing hash of <c>tx.payload</c> under <c>DOMAIN_FRAME_TX</c>.</summary>
    public static ValueHash256 ComputeSigHash(Transaction transaction) => THasher.SigningHash(PayloadRoot(transaction), DomainFrameTx);

    /// <summary>EIP-8141 <c>compute_tx_hash(tx)</c>: <c>keccak256(FRAME_TX_TYPE || hash_tree_root(tx))</c>.</summary>
    public static ValueHash256 ComputeTxHash(Transaction transaction)
    {
        TxFrame[] frames = transaction.Frames ?? [];
        Span<UInt256> proofRoots = stackalloc UInt256[MaxStackChunks];
        int count = 0;
        foreach (TxFrame frame in frames)
        {
            if (!HasProof(frame)) continue;
            if (count == proofRoots.Length) proofRoots = Grow(proofRoots);
            proofRoots[count++] = ProofRoot(frame);
        }

        return ComputeTxHash(PayloadRoot(transaction), proofRoots[..count]);
    }

    /// <summary>The transaction hash from the payload root and the root of each proof, in frame order.</summary>
    /// <remarks>The form a holder of segregated or stripped proofs computes it in: a proof's root stands in for its bytes.</remarks>
    public static ValueHash256 ComputeTxHash(in UInt256 payloadRoot, ReadOnlySpan<UInt256> proofRoots)
    {
        UInt256 txRoot = THasher.Hash(payloadRoot, ListRoot(THasher.MerkleizeProgressive(proofRoots), proofRoots.Length));
        Span<byte> trieValue = stackalloc byte[1 + 32];
        trieValue[0] = (byte)TxType.FrameTx;
        MemoryMarshal.Write(trieValue[1..], in txRoot);
        return ValueKeccak.Compute(trieValue);
    }

    /// <summary><c>hash_tree_root(tx.payload)</c>, the <c>TransactionPayload</c> union.</summary>
    public static UInt256 PayloadRoot(Transaction transaction)
    {
        // A decoded transaction without a sender, which validation rejects, hashes as if from the zero address.
        Address sender = transaction.SenderAddress ?? Address.Zero;
        TxFrame[] frames = transaction.Frames ?? [];
        Span<UInt256> frameRoots = frames.Length <= MaxStackChunks ? stackalloc UInt256[frames.Length] : new UInt256[frames.Length];
        for (int i = 0; i < frames.Length; i++) frameRoots[i] = FrameRoot(frames[i], sender);

        UInt256[] nonceKeys = transaction.NonceKeys ?? [];
        byte[]?[] blobHashes = transaction.BlobVersionedHashes ?? [];
        Span<UInt256> blobChunks = blobHashes.Length <= MaxStackChunks ? stackalloc UInt256[blobHashes.Length] : new UInt256[blobHashes.Length];
        for (int i = 0; i < blobHashes.Length; i++)
            blobChunks[i] = BytesChunk(blobHashes[i] ?? throw new ArgumentException("A blob versioned hash is null.", nameof(transaction)));

        ReadOnlySpan<UInt256> fields =
        [
            transaction.ChainId ?? 0,
            ListRoot(THasher.MerkleizeProgressive(nonceKeys), nonceKeys.Length),
            transaction.Nonce,
            BytesChunk(sender.Bytes),
            ListRoot(THasher.MerkleizeProgressive(frameRoots), frames.Length),
            ProgressiveContainer([transaction.MaxFee, transaction.GasPrice], ActiveFieldsTwo),
            ListRoot(THasher.MerkleizeProgressive(blobChunks), blobHashes.Length),
        ];
        return Selected(ProgressiveContainer(fields, ActiveFieldsPayload), PayloadSelectorBasic);
    }

    /// <summary><c>hash_tree_root</c> of a proof, a <c>ProgressiveByteList</c>.</summary>
    public static UInt256 ProofRoot(ReadOnlySpan<byte> proof) => ByteListRoot(proof);

    /// <summary><c>hash_tree_root(receipt)</c> of a frame transaction receipt, the <c>Receipt</c> union.</summary>
    public static UInt256 ReceiptRoot(TxReceipt receipt)
    {
        TxFrameReceipt[] frameReceipts = receipt.FrameReceipts ?? [];
        Span<UInt256> roots = frameReceipts.Length <= MaxStackChunks ? stackalloc UInt256[frameReceipts.Length] : new UInt256[frameReceipts.Length];
        for (int i = 0; i < frameReceipts.Length; i++)
        {
            TxFrameReceipt frameReceipt = frameReceipts[i];
            LogEntry[] logs = frameReceipt.Logs;
            UInt256[] logRoots = new UInt256[logs.Length];
            for (int j = 0; j < logs.Length; j++) logRoots[j] = LogRoot(logs[j]);

            ReadOnlySpan<UInt256> fields =
            [
                frameReceipt.Status,
                GasAmounts(frameReceipt.ExecutionGasUsed, frameReceipt.StateGasUsed),
                ListRoot(THasher.MerkleizeProgressive(logRoots), logs.Length),
            ];
            roots[i] = Selected(ProgressiveContainer(fields, ActiveFieldsThree), FrameReceiptSelectorBasic);
        }

        ReadOnlySpan<UInt256> receiptFields =
        [
            receipt.GasUsedTotal,
            BytesChunk((receipt.Payer ?? Address.Zero).Bytes),
            ListRoot(THasher.MerkleizeProgressive(roots), frameReceipts.Length),
        ];
        return Selected(ProgressiveContainer(receiptFields, ActiveFieldsThree), ReceiptSelectorFrameTx);
    }

    /// <summary>A Merkle root as a 32-byte hash.</summary>
    public static ValueHash256 ToHash(in UInt256 root) => new(MemoryMarshal.AsBytes(new ReadOnlySpan<UInt256>(in root)));

    /// <summary>Whether <paramref name="frame"/> is a <c>ProofFrame</c>, with an entry in <c>tx.proofs</c>.</summary>
    /// <remarks>A proof frame too short to hold its claim, which validation rejects, hashes as a frame with data instead.</remarks>
    private static bool HasProof(TxFrame frame) => frame.IsProof && (frame.IsProofStripped || frame.Data.Length >= TxFrame.ClaimLength);

    private static UInt256 ProofRoot(TxFrame frame) =>
        frame.StrippedProofRoot is { } root ? BytesChunk(root.Bytes) : ByteListRoot(frame.Proof.Span);

    private static UInt256 FrameRoot(TxFrame frame, Address sender)
    {
        UInt256 limits = GasAmounts(frame.ExecutionGasLimit, frame.StateGasLimit);
        UInt256 mode = SszMode(frame.Mode);
        UInt256 flags = (byte)frame.Flags;
        if (HasProof(frame))
        {
            ReadOnlySpan<byte> data = frame.Data.Span;
            ReadOnlySpan<UInt256> proofFields =
            [
                mode, flags, BytesChunk((frame.Target ?? sender).Bytes), limits, default, default,
                THasher.Hash(BytesChunk(data[..32]), BytesChunk(data[32..TxFrame.ClaimLength])),
                (ulong)frame.ProofLength,
            ];
            return Selected(ProgressiveContainer(proofFields, ActiveFieldsProofFrame), FrameSelectorProof);
        }

        UInt256 dataRoot = ByteListRoot(frame.Data.Span);
        if (frame.Target is null)
        {
            return Selected(ProgressiveContainer([mode, flags, default, limits, frame.Value, dataRoot], ActiveFieldsImplicitTargetFrame),
                FrameSelectorImplicitTarget);
        }

        return Selected(ProgressiveContainer([mode, flags, BytesChunk(frame.Target.Bytes), limits, frame.Value, dataRoot], ActiveFieldsBasicFrame),
            FrameSelectorBasic);
    }

    /// <remarks>EIPs#12845 numbers <c>PROOF</c> 3; this branch's <c>ASSERT</c> (EIP-7906), absent there, takes 4.</remarks>
    private static UInt256 SszMode(FrameMode mode) => mode switch
    {
        FrameMode.Proof => 3,
        FrameMode.Assert => 4,
        _ => (byte)mode,
    };

    private static UInt256 LogRoot(LogEntry log)
    {
        Hash256[] topics = log.Topics;
        Span<UInt256> topicChunks = stackalloc UInt256[(int)MaxTopicsPerLog];
        int count = Math.Min(topics.Length, (int)MaxTopicsPerLog);
        for (int i = 0; i < count; i++) topicChunks[i] = BytesChunk(topics[i].Bytes);

        return THasher.Merkleize(
        [
            BytesChunk(log.Address.Bytes),
            ListRoot(THasher.Merkleize(topicChunks[..count], MaxTopicsPerLog), topics.Length),
            ByteListRoot(log.Data),
        ], 0);
    }

    private static UInt256 GasAmounts(ulong execution, ulong state) => ProgressiveContainer([execution, state], ActiveFieldsTwo);

    private static UInt256 ProgressiveContainer(ReadOnlySpan<UInt256> fields, byte activeFields) =>
        THasher.Hash(THasher.MerkleizeProgressive(fields), activeFields);

    private static UInt256 ByteListRoot(ReadOnlySpan<byte> bytes) => ListRoot(THasher.MerkleizeProgressive(bytes), bytes.Length);

    private static UInt256 ListRoot(in UInt256 root, int length) => THasher.Hash(root, (ulong)length);

    private static UInt256 Selected(in UInt256 root, byte selector) => THasher.Hash(root, selector);

    private static UInt256 BytesChunk(ReadOnlySpan<byte> bytes)
    {
        Span<byte> chunk = stackalloc byte[32];
        chunk.Clear();
        bytes.CopyTo(chunk);
        return MemoryMarshal.Read<UInt256>(chunk);
    }

    private static Span<UInt256> Grow(Span<UInt256> chunks)
    {
        UInt256[] grown = new UInt256[chunks.Length * 2];
        chunks.CopyTo(grown);
        return grown;
    }
}
