// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp;

/// <summary>Computes the SHAKE256/320 SSZ roots of EIP-8141 frame transactions and receipts.</summary>
/// <remarks>EIP-8526 uses 40-byte chunks throughout the tree, including the zero padding of basic values.</remarks>
[SkipLocalsInit]
public static class FrameTxSsz
{
    /// <summary>Length in bytes of each SHAKE256/320 tree node and root.</summary>
    public const int RootLength = 40;
    private const int MaxStackChunks = 16;
    private const byte SigningPrefix = 0x81;

    [InlineArray(RootLength)]
    private struct Chunk
    {
        private byte _first;
    }

    private static readonly Chunk[] ZeroHashes = CreateZeroHashes();

    /// <summary>Writes the requested prefix of the 40-byte EIP-6493 signature hash.</summary>
    internal static void WriteSignatureHash(Transaction tx, Span<byte> output)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(output.Length, RootLength);
        WriteSignatureHash(PayloadRoot(tx), output);
    }

    /// <summary>Computes the RPC and peer hashes together so the common payload is Merkleized once.</summary>
    internal static Hash256 ComputeHashes(Transaction tx, Span<byte> root, Span<byte> wideSignatureHash)
    {
        Chunk payload = PayloadRoot(tx);
        WriteSignatureHash(payload, wideSignatureHash);
        Chunk transactionRoot = Hash(payload, ProofsRoot(tx));
        transactionRoot[..].CopyTo(root);
        return new Hash256(wideSignatureHash[..Hash256.Size]);
    }

    private static void WriteSignatureHash(in Chunk payload, Span<byte> output)
    {
        // EIP-6493: prefix || payload_root || DOMAIN_FRAME_TX, padded to a 40-byte domain.
        Span<byte> preimage = stackalloc byte[1 + 2 * RootLength];
        preimage[0] = SigningPrefix;
        payload[..].CopyTo(preimage[1..]);
        Span<byte> domain = preimage[(1 + RootLength)..];
        domain.Clear();
        domain[0] = (byte)TxType.FrameTx;
        domain[3] = 0x08;
        KeccakHash.ComputeShake256(preimage, output);
    }

    /// <summary>Writes the transaction root committed to by the transaction trie, including all proofs.</summary>
    public static void WriteTransactionRoot(Transaction tx, Span<byte> output)
    {
        Chunk root = Hash(PayloadRoot(tx), ProofsRoot(tx));
        root[..].CopyTo(output);
    }

    private static Chunk PayloadRoot(Transaction tx)
    {
        Address sender = tx.SenderAddress ?? throw new RlpReaderException("A frame transaction requires a sender.");
        if (!FrameTxValidation.AreFeesBelow2To128(tx)) throw new RlpReaderException(FrameTxValidation.FeeTooHigh);
        TxFrame[] frames = tx.Frames ?? [];
        UInt256[] keys = tx.NonceKeys ?? [];
        byte[]?[] blobs = tx.BlobVersionedHashes ?? [];
        int size = Math.Max(frames.Length, Math.Max(keys.Length, blobs.Length));
        using ArrayPoolSpan<Chunk> rented = size > MaxStackChunks ? new(size) : default;
        Span<Chunk> roots = size > MaxStackChunks ? rented : stackalloc Chunk[size];

        for (int i = 0; i < keys.Length; i++) roots[i] = Number(keys[i]);
        Chunk nonceKeys = ListRoot(roots[..keys.Length]);
        for (int i = 0; i < frames.Length; i++) roots[i] = FrameRoot(frames[i], sender);
        Chunk frameList = ListRoot(roots[..frames.Length]);
        for (int i = 0; i < blobs.Length; i++)
        {
            if (blobs[i] is not { Length: Hash256.Size } blob)
                throw new RlpReaderException("A blob versioned hash must be 32 bytes.");
            roots[i] = BytesChunk(blob);
        }

        return Selected(Container([
            Number(tx.ChainId ?? 0), nonceKeys, Number(tx.Nonce), BytesChunk(sender.Bytes), frameList,
            Container([Number(tx.MaxFee), Number(tx.GasPrice)]), ListRoot(roots[..blobs.Length]),
        ]));
    }

    private static Chunk FrameRoot(TxFrame frame, Address sender)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        Chunk dataRoot;
        if (frame.IsProof)
        {
            if (FrameTxValidation.ProofClaimError(data, out int claimLength) is { } error)
                throw new RlpReaderException(error);

            // Only the proof length is signed. The claim includes both length bytes, before message substitution.
            Span<byte> signed = stackalloc byte[TxFrame.MaxClaimLength + sizeof(uint)];
            data[..claimLength].CopyTo(signed);
            BinaryPrimitives.WriteUInt32BigEndian(signed[claimLength..], (uint)(data.Length - claimLength));
            dataRoot = ByteListRoot(signed[..(claimLength + sizeof(uint))]);
        }
        else
        {
            dataRoot = ByteListRoot(data);
        }

        return Selected(Container([
            Number((byte)frame.Mode), Number((byte)frame.Flags), BytesChunk((frame.Target ?? sender).Bytes),
            GasAmounts(frame.ExecutionGasLimit, frame.StateGasLimit), Number(frame.Value), dataRoot,
        ]));
    }

    private static Chunk ProofsRoot(Transaction tx)
    {
        TxFrame[] frames = tx.Frames ?? [];
        int total = 0;
        foreach (TxFrame frame in frames)
            if (frame.IsProof) total++;

        using ArrayPoolSpan<Chunk> rented = total > MaxStackChunks ? new(total) : default;
        Span<Chunk> roots = total > MaxStackChunks ? rented : stackalloc Chunk[total];
        int index = 0;
        foreach (TxFrame frame in frames)
            if (frame.IsProof) roots[index++] = ByteListRoot(frame.Proof.Span);
        return ListRoot(roots);
    }

    /// <summary>Writes the frame receipt root committed to by the receipt trie.</summary>
    public static void WriteReceiptRoot(TxReceipt receipt, Span<byte> output)
    {
        TxFrameReceipt[] receipts = FrameReceiptRlp.GuardEncodable(receipt, out Address payer);
        using ArrayPoolSpan<Chunk> rented = receipts.Length > MaxStackChunks ? new(receipts.Length) : default;
        Span<Chunk> roots = receipts.Length > MaxStackChunks ? rented : stackalloc Chunk[receipts.Length];
        for (int i = 0; i < receipts.Length; i++)
        {
            TxFrameReceipt frame = receipts[i];
            roots[i] = Selected(Container([
                Number(frame.Status), GasAmounts(frame.ExecutionGasUsed, frame.StateGasUsed), LogsRoot(frame.Logs),
            ]));
        }

        Chunk root = Selected(Container([
            Number(receipt.GasUsedTotal), BytesChunk(payer.Bytes), ListRoot(roots),
        ]));
        root[..].CopyTo(output);
    }

    private static Chunk LogsRoot(LogEntry[] logs)
    {
        using ArrayPoolSpan<Chunk> rented = logs.Length > MaxStackChunks ? new(logs.Length) : default;
        Span<Chunk> roots = logs.Length > MaxStackChunks ? rented : stackalloc Chunk[logs.Length];
        for (int i = 0; i < logs.Length; i++) roots[i] = LogRoot(logs[i]);
        return ListRoot(roots);
    }

    private static Chunk LogRoot(LogEntry log)
    {
        const int MaxTopics = 4;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(log.Topics.Length, MaxTopics, nameof(log));
        Span<Chunk> topics = stackalloc Chunk[MaxTopics];
        topics.Clear();
        for (int i = 0; i < log.Topics.Length; i++) topics[i] = BytesChunk(log.Topics[i].Bytes);
        Chunk topicList = Hash(Merkleize(MemoryMarshal.AsBytes(topics), 2), Number((ulong)log.Topics.Length));
        return Hash(Hash(BytesChunk(log.Address.Bytes), topicList), Hash(ByteListRoot(log.Data), default));
    }

    private static Chunk GasAmounts(ulong execution, ulong state) => Container([Number(execution), Number(state)]);

    // All four compatible unions currently have one variant, with selector 0x01.
    private static Chunk Selected(in Chunk value) => Hash(value, Number(1));

    private static Chunk Container(ReadOnlySpan<Chunk> fields) =>
        Hash(Progressive(MemoryMarshal.AsBytes(fields)), Number((1UL << fields.Length) - 1));

    private static Chunk ByteListRoot(ReadOnlySpan<byte> bytes) => Hash(Progressive(bytes), Number((ulong)bytes.Length));

    private static Chunk ListRoot(ReadOnlySpan<Chunk> roots) =>
        Hash(Progressive(MemoryMarshal.AsBytes(roots)), Number((ulong)roots.Length));

    private static Chunk Number(in UInt256 number)
    {
        Chunk chunk = default;
        MemoryMarshal.Write(chunk, in number);
        return chunk;
    }

    private static Chunk BytesChunk(ReadOnlySpan<byte> bytes)
    {
        Chunk chunk = default;
        bytes.CopyTo(chunk);
        return chunk;
    }

    private static Chunk Hash(in Chunk left, in Chunk right)
    {
        Span<byte> pair = stackalloc byte[2 * RootLength];
        left[..].CopyTo(pair);
        right[..].CopyTo(pair[RootLength..]);
        return HashPair(pair);
    }

    private static Chunk HashPair(ReadOnlySpan<byte> pair)
    {
        Chunk result = default;
        KeccakHash.ComputeShake256(pair, result);
        return result;
    }

    // EIP-7916 groups successive leaves into subtrees of 1, 4, 16, ... chunks.
    private static Chunk Progressive(ReadOnlySpan<byte> bytes, int depth = 0)
    {
        if (bytes.IsEmpty) return default;
        int length = (int)Math.Min(bytes.Length, (long)RootLength << depth);
        return Hash(Merkleize(bytes[..length], depth), Progressive(bytes[length..], depth + 2));
    }

    private static Chunk Merkleize(ReadOnlySpan<byte> bytes, int depth)
    {
        if (bytes.IsEmpty) return ZeroHashes[depth];
        if (depth == 0) return BytesChunk(bytes);
        if (depth == 1 && bytes.Length == 2 * RootLength) return HashPair(bytes);

        int mid = (int)Math.Min(bytes.Length, (long)RootLength << (depth - 1));
        return Hash(Merkleize(bytes[..mid], depth - 1), Merkleize(bytes[mid..], depth - 1));
    }

    private static Chunk[] CreateZeroHashes()
    {
        Chunk[] zeros = new Chunk[32];
        for (int i = 1; i < zeros.Length; i++) zeros[i] = Hash(zeros[i - 1], zeros[i - 1]);
        return zeros;
    }
}
