// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Proofs;

/// <summary>
/// Represents a Patricia trie built of a collection of <see cref="TxReceipt"/>.
/// </summary>
public sealed partial class ReceiptTrie : PatriciaTrie<TxReceipt>
{
    private readonly IRlpDecoder<TxReceipt> _decoder;
    /// <inheritdoc/>
    /// <param name="receipts">The transaction receipts to build the trie of.</param>
    public ReceiptTrie(IReceiptSpec spec, ReadOnlySpan<TxReceipt> receipts, IRlpDecoder<TxReceipt> trieDecoder, ICappedArrayPool bufferPool, bool canBuildProof = false, bool canBeParallel = true)
        : base(null, canBuildProof, bufferPool: bufferPool, canBeParallel)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(trieDecoder);
        _decoder = trieDecoder;

        if (receipts.Length > 0)
        {
            Initialize(receipts, spec);
            UpdateRootHash(canBeParallel);
        }
    }

    private void Initialize(ReadOnlySpan<TxReceipt> receipts, IReceiptSpec spec)
    {
        RlpBehaviors behavior = GetBehavior(spec);
        int key = 0;

        foreach (TxReceipt receipt in receipts)
        {
            CappedArray<byte> buffer = _decoder.EncodeToCappedArray(receipt, rlpBehaviors: behavior, bufferPool: _bufferPool);
            CappedArray<byte> keyBuffer = Rlp.EncodeToCappedArray(key, _bufferPool);
            key++;

            Set(keyBuffer.AsSpan(), buffer);
        }
    }

    protected override void Initialize(ReadOnlySpan<TxReceipt> list) => throw new NotSupportedException();

    public static byte[][] CalculateReceiptProofs(IReleaseSpec spec, ReadOnlySpan<TxReceipt> receipts, int index, IRlpDecoder<TxReceipt> decoder)
    {
        bool canBeParallel = receipts.Length > MinItemsForParallelRootHash;
        using TrackingCappedArrayPool cappedArrayPool = new(receipts.Length * 4, canBeParallel: canBeParallel);
        ReceiptTrie trie = new(spec, receipts, decoder, cappedArrayPool, canBuildProof: true, canBeParallel: canBeParallel);
        Debug.Assert(trie.RootHash == CalculateRoot(spec, receipts, decoder), "Receipt proofs and streamed roots must agree.");
        return trie.BuildProof(index);
    }

    public static Hash256 CalculateRoot(IReceiptSpec receiptSpec, ReadOnlySpan<TxReceipt> txReceipts, IRlpDecoder<TxReceipt> decoder) =>
        CalculateRoot(receiptSpec, txReceipts, decoder, canBeParallel: true);

    internal static Hash256 CalculateRoot(IReceiptSpec receiptSpec, ReadOnlySpan<TxReceipt> txReceipts, IRlpDecoder<TxReceipt> decoder, bool canBeParallel)
    {
        ArgumentNullException.ThrowIfNull(receiptSpec);
        ArgumentNullException.ThrowIfNull(decoder);
        if (txReceipts.IsEmpty) return Keccak.EmptyTreeHash;

        // Custom codecs may encode an empty value, which the mutable trie treats as deletion.
        // The streamed builder requires ReceiptMessageDecoder's nonempty encodings, including null receipts.
        if (decoder is not ReceiptMessageDecoder receiptDecoder)
        {
            bool parallel = canBeParallel && txReceipts.Length > MinItemsForParallelRootHash;
            using TrackingCappedArrayPool pool = new(txReceipts.Length * 4, canBeParallel: parallel);
            return new ReceiptTrie(receiptSpec, txReceipts, decoder, pool, canBeParallel: parallel).RootHash;
        }

        RlpBehaviors behavior = GetBehavior(receiptSpec);
        return new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(txReceipts, new(receiptDecoder, behavior))
            .Calculate(canBeParallel, minItemsForParallel: IndexedTrieRoot.MinReceiptsForParallelRootHash);
    }

    /// <summary>Computes the receipts root of a block's receipts as a receipts message carries them.</summary>
    /// <remarks>
    /// The trie values are the ones <see cref="NetworkReceipt.WriteTrieLeaf"/> writes, which equal the ones
    /// <see cref="ReceiptMessageDecoder"/> writes for the decoded receipts when the message holds them in canonical form.
    /// </remarks>
    /// <param name="blockReceipts">The encoded sequence of the block's receipts, each one <see cref="NetworkReceipt.TryRead"/> reads.</param>
    /// <param name="withBloom">Whether the receipts have blooms: the eth/63 to eth/68 form.</param>
    /// <param name="root">The receipts root.</param>
    /// <returns><see langword="false"/> when a receipt has a zero-length bloom before EIP-7668, which the decoder takes as received.</returns>
    /// <exception cref="RlpReaderException">A receipt is not one <see cref="NetworkReceipt.TryRead"/> reads.</exception>
    public static bool TryCalculateRoot(IReceiptSpec spec, ReadOnlySpan<byte> blockReceipts, bool withBloom, out Hash256 root) =>
        TryCalculateRoot(spec, blockReceipts, withBloom, out root, canBeParallel: true);

    internal static bool TryCalculateRoot(IReceiptSpec spec, ReadOnlySpan<byte> blockReceipts, bool withBloom, out Hash256 root, bool canBeParallel)
    {
        bool eip7668 = spec.IsEip7668Enabled;
        root = Keccak.EmptyTreeHash;
        RlpReader receipts = new RlpReader(blockReceipts).EnterSequence(out _);
        if (!receipts.HasNext) return true;

        using ArrayPoolListRef<ReceiptSlice> slices = new(Math.Min(blockReceipts.Length / (withBloom && !eip7668 ? 260 : 8) + 1, 512));
        ref byte baseRef = ref MemoryMarshal.GetReference(blockReceipts);
        int totalLength = 0;
        while (receipts.HasNext)
        {
            NetworkReceipt receipt = NetworkReceipt.ReadValidated(ref receipts, withBloom);
            if (withBloom && !eip7668 && receipt.Bloom.IsEmpty) return false;

            int statusAndGasOffset = (int)Unsafe.ByteOffset(ref baseRef, ref MemoryMarshal.GetReference(receipt.StatusOrState));
            int statusAndGasLength = receipt.StatusOrState.Length + receipt.GasUsedTotalItem.Length;
            Debug.Assert(statusAndGasLength <= byte.MaxValue);
            int logsOffset = (int)Unsafe.ByteOffset(ref baseRef, ref MemoryMarshal.GetReference(receipt.Logs));
            int logsLength = receipt.Logs.Length;
            int bloomOffset = EmptyBloom;
            if (!eip7668)
            {
                if (!receipt.Bloom.IsEmpty && receipt.Bloom.ContainsAnyExcept((byte)0))
                {
                    bloomOffset = (int)Unsafe.ByteOffset(ref baseRef, ref MemoryMarshal.GetReference(receipt.Bloom));
                }
                else if (logsLength > 1)
                {
                    bloomOffset = ComputeBloom;
                }
            }

            int contentLength = statusAndGasLength + (eip7668 ? 1 : NetworkReceipt.BloomItemLength) + logsLength;
            int payloadLength = Rlp.LengthOfSequence(contentLength);
            int leafLength = receipt.Type == TxType.Legacy ? payloadLength : 1 + payloadLength;
            slices.Add(new ReceiptSlice(statusAndGasOffset, logsOffset, logsLength, bloomOffset, totalLength, leafLength, (byte)statusAndGasLength, receipt.Type));
            totalLength = checked(totalLength + leafLength);
        }

        using ArrayPoolDisposableReturn rental = ArrayPoolDisposableReturn.Rent(totalLength, out byte[] buffer);
        // Pinned for the synchronous duration of Calculate; ParallelUnbalancedWork.For joins all workers before returning.
        unsafe
        {
            fixed (byte* receiptsPtr = blockReceipts)
            {
                SliceLeafEncoder encoder = new((nint)receiptsPtr, blockReceipts.Length, buffer, eip7668);
                root = new IndexedTrieRoot.Calculator<ReceiptSlice, SliceLeafEncoder>(slices.AsSpan(), encoder)
                    .Calculate(canBeParallel, minItemsForParallel: IndexedTrieRoot.MinReceiptsForParallelRootHash);
            }
        }

        return true;
    }

    private const int EmptyBloom = -1;
    private const int ComputeBloom = -2;

    [StructLayout(LayoutKind.Sequential, Size = 32)]
    private readonly record struct ReceiptSlice(
        int StatusAndGasOffset,
        int LogsOffset,
        int LogsLength,
        int BloomOffset,
        int LeafOffset,
        int LeafLength,
        byte StatusAndGasLength,
        TxType Type);

    private readonly struct SliceLeafEncoder(nint receiptsPtr, int receiptsLength, byte[] buffer, bool eip7668)
        : IndexedTrieRoot.IValueEncoder<ReceiptSlice>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.Encoded;
        public ReadOnlySpan<byte> GetEncodedValue(ReceiptSlice item) => buffer.AsSpan(item.LeafOffset, item.LeafLength);
        public int GetLength(ReceiptSlice item) => item.LeafLength;
        public void Encode(ref RlpWriter writer, ReceiptSlice item) => writer.WriteEncoded(buffer.AsSpan(item.LeafOffset, item.LeafLength));

        [SkipLocalsInit]
        public unsafe void PreparePositions(ReadOnlySpan<ReceiptSlice> items, int start, int end)
        {
            // ReceiptsPtr points into the caller's pinned blockReceipts span for the synchronous Calculate call.
            ReadOnlySpan<byte> blockReceipts = new((void*)receiptsPtr, receiptsLength);
            Span<byte> destination = buffer;
            Bloom.Batcher.Init(out Bloom.Batcher bloomBatcher);
            for (int position = start; position < end; position++)
            {
                ReceiptSlice slice = items[IndexedTrieRoot.GetIndex(items.Length, position)];
                Span<byte> leaf = destination.Slice(slice.LeafOffset, slice.LeafLength);
                int offset = 0;
                if (slice.Type != TxType.Legacy)
                {
                    leaf[0] = (byte)slice.Type;
                    offset = 1;
                }

                int contentLength = slice.StatusAndGasLength + (eip7668 ? 1 : NetworkReceipt.BloomItemLength) + slice.LogsLength;
                offset = Rlp.StartSequence(leaf, offset, contentLength);
                blockReceipts.Slice(slice.StatusAndGasOffset, slice.StatusAndGasLength).CopyTo(leaf[offset..]);
                offset += slice.StatusAndGasLength;

                if (eip7668)
                {
                    leaf[offset++] = Rlp.EmptyByteArrayByte;
                }
                else
                {
                    leaf[offset] = 0xb9;
                    leaf[offset + 1] = 0x01;
                    leaf[offset + 2] = 0x00;
                    offset += 3;
                    Span<byte> bloomSpan = leaf.Slice(offset, Bloom.ByteLength);
                    if (slice.BloomOffset >= 0)
                    {
                        blockReceipts.Slice(slice.BloomOffset, Bloom.ByteLength).CopyTo(bloomSpan);
                    }
                    else
                    {
                        bloomSpan.Clear();
                        if (slice.BloomOffset == ComputeBloom)
                        {
                            NetworkReceipt.AddEncodedLogs(ref bloomBatcher,
                                blockReceipts.Slice(slice.LogsOffset, slice.LogsLength),
                                slice.LeafOffset + offset,
                                destination);
                        }
                    }

                    offset += Bloom.ByteLength;
                }

                blockReceipts.Slice(slice.LogsOffset, slice.LogsLength).CopyTo(leaf[offset..]);
                Debug.Assert(offset + slice.LogsLength == slice.LeafLength);
            }

            bloomBatcher.FlushAtOffsets(destination);
        }
    }

    private static RlpBehaviors GetBehavior(IReceiptSpec spec) =>
        (spec.IsEip658Enabled ? RlpBehaviors.Eip658Receipts : RlpBehaviors.None)
        | (spec.IsEip7668Enabled ? RlpBehaviors.Eip7668Receipts : RlpBehaviors.None)
        | RlpBehaviors.SkipTypedWrapping;

    private readonly struct ReceiptEncoder(ReceiptMessageDecoder decoder, RlpBehaviors behavior) : IndexedTrieRoot.IValueEncoder<TxReceipt>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.MultiBlock;
        public ReadOnlySpan<byte> GetEncodedValue(TxReceipt item) => default;
        public int GetLength(TxReceipt item) => decoder.GetLength(item, behavior);
        public void Encode(ref RlpWriter writer, TxReceipt item) => decoder.Encode(ref writer, item, behavior);
    }
}
