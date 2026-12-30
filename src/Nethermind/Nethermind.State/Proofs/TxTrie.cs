// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Proofs;

/// <summary>
/// Represents a Patricia trie built of a collection of <see cref="Transaction"/>.
/// </summary>
public sealed partial class TxTrie : PatriciaTrie<Transaction>
{
    private static readonly TxDecoder _txDecoder = TxDecoder.Instance;
    private const int FrameLeafLength = 1 + FrameTxSsz.RootLength;

    /// <inheritdoc/>
    /// <param name="transactions">The transactions to build the trie of.</param>
    public TxTrie(ReadOnlySpan<Transaction> transactions, bool canBuildProof = false, ICappedArrayPool? bufferPool = null, bool canBeParallel = true)
        : base(transactions, canBuildProof, bufferPool: bufferPool, canBeParallel: canBeParallel) { }

    protected override void Initialize(ReadOnlySpan<Transaction> list)
    {
        TransactionEncoder encoder = default;
        for (int key = 0; key < list.Length; key++)
        {
            CappedArray<byte> buffer = EncodeValue(list[key], encoder, _bufferPool);
            Set(Rlp.EncodeToCappedArray(key, _bufferPool).AsSpan(), buffer);
        }
    }

    private static CappedArray<byte> EncodeValue<T, TEncoder>(T item, TEncoder encoder, ICappedArrayPool? pool)
        where TEncoder : struct, IndexedTrieRoot.IValueEncoder<T>
    {
        ReadOnlySpan<byte> encoded = encoder.GetEncodedValue(item);
        int length = encoded.IsEmpty ? encoder.GetLength(item) : encoded.Length;
        CappedArray<byte> buffer = pool.SafeRent(length);
        if (encoded.IsEmpty)
        {
            RlpWriter writer = RlpWriter.ContentWriter(buffer.AsSpan());
            encoder.Encode(ref writer, item);
            Rlp.CheckLength(in writer, length);
        }
        else encoded.CopyTo(buffer.AsSpan());
        return buffer;
    }

    public static Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions) =>
        CalculateRoot(transactions, canBeParallel: true);

    internal static partial Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, bool canBeParallel);

    public static Hash256 CalculateRoot(ReadOnlySpan<byte[]> encodedTransactions)
    {
        foreach (byte[] value in encodedTransactions)
        {
            // Empty values delete keys in PatriciaTree.Set, so they cannot use the dense indexed trie.
            if (value is null || value.Length == 0) return CalculateSparseRoot(encodedTransactions);
        }
        return new IndexedTrieRoot.Calculator<byte[], EncodedTransactionEncoder>(encodedTransactions, default).Calculate();
    }

    public static Hash256 CalculateRoot(ReadOnlySpan<byte[]> encodedTransactions, ReadOnlySpan<Transaction> transactions)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(transactions.Length, encodedTransactions.Length);
        bool hasFrame = false;
        for (int i = 0; i < encodedTransactions.Length; i++)
        {
            if (encodedTransactions[i] is not { Length: > 0 } value) return CalculateSparseRoot(encodedTransactions);
            hasFrame |= value[0] == (byte)TxType.FrameTx;
        }
        if (!hasFrame) return new IndexedTrieRoot.Calculator<byte[], EncodedTransactionEncoder>(encodedTransactions, default).Calculate();

        EncodedTransaction[] items = ArrayPool<EncodedTransaction>.Shared.Rent(encodedTransactions.Length);
        try
        {
            for (int i = 0; i < encodedTransactions.Length; i++) items[i] = new(encodedTransactions[i], transactions[i]);
            return new IndexedTrieRoot.Calculator<EncodedTransaction, CachedTransactionEncoder>(items.AsSpan(0, encodedTransactions.Length), default).Calculate();
        }
        finally
        {
            ArrayPool<EncodedTransaction>.Shared.Return(items, clearArray: true);
        }
    }

    private static Hash256 CalculateSparseRoot(ReadOnlySpan<byte[]> values)
    {
        bool canBeParallel = values.Length > MinItemsForParallelRootHash;
        using TrackingCappedArrayPool pool = new(values.Length * 4, canBeParallel: canBeParallel);
        TxTrie trie = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: canBeParallel);
        EncodedTransactionEncoder encoder = default;
        for (int key = 0; key < values.Length; key++)
        {
            if (values[key] is not { Length: > 0 } value) continue;
            CappedArray<byte> buffer = EncodeValue(value, encoder, pool);
            trie.Set(Rlp.EncodeToCappedArray(key, pool).AsSpan(), buffer);
        }
        trie.UpdateRootHash(canBeParallel);
        return trie.RootHash;
    }

    // EIP-8141 commits the type byte and the full SSZ transaction root, including proofs.
    private static void EncodeFrame(ref RlpWriter writer, Memory<byte> encoded, Transaction? transaction = null)
    {
        Span<byte> leaf = stackalloc byte[FrameLeafLength];
        leaf[0] = (byte)TxType.FrameTx;
        // A block body read for sync may hold only the typed encoding and the transaction hash.
        if (transaction?.TryGetFrameRoot(leaf[1..]) != true)
        {
            if (encoded.IsEmpty && transaction is not null)
                FrameTxSsz.WriteTransactionRoot(transaction, leaf[1..]);
            else
                FrameTxHash.WriteTransactionRoot(encoded, leaf[1..]);
        }
        writer.WriteEncoded(leaf);
    }

    private readonly struct TransactionEncoder : IndexedTrieRoot.IValueEncoder<Transaction>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.None;
        public void PreparePositions(ReadOnlySpan<Transaction> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(Transaction item) => item.Type == TxType.FrameTx ? default : item.PreHash.Span;
        public int GetLength(Transaction item) => item.Type == TxType.FrameTx ? FrameLeafLength : _txDecoder.GetLength(item, RlpBehaviors.SkipTypedWrapping);
        public void Encode(ref RlpWriter writer, Transaction item)
        {
            if (item.Type == TxType.FrameTx) EncodeFrame(ref writer, item.PreHash, item);
            else _txDecoder.Encode(ref writer, item, RlpBehaviors.SkipTypedWrapping);
        }
    }

    private readonly record struct EncodedTransaction(byte[] Encoded, Transaction Transaction);

    private readonly struct CachedTransactionEncoder : IndexedTrieRoot.IValueEncoder<EncodedTransaction>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.Encoded;
        public void PreparePositions(ReadOnlySpan<EncodedTransaction> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(EncodedTransaction item) => item.Encoded[0] == (byte)TxType.FrameTx ? default : item.Encoded;
        public int GetLength(EncodedTransaction item) => item.Encoded[0] == (byte)TxType.FrameTx ? FrameLeafLength : item.Encoded.Length;
        public void Encode(ref RlpWriter writer, EncodedTransaction item) => EncodeFrame(ref writer, item.Encoded, item.Transaction);
    }

    private readonly struct EncodedTransactionEncoder : IndexedTrieRoot.IValueEncoder<byte[]>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.Encoded;
        public void PreparePositions(ReadOnlySpan<byte[]> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(byte[] item) => item[0] == (byte)TxType.FrameTx ? default : item;
        public int GetLength(byte[] item) => item[0] == (byte)TxType.FrameTx ? FrameLeafLength : item.Length;
        public void Encode(ref RlpWriter writer, byte[] item) => EncodeFrame(ref writer, item);
    }
}
