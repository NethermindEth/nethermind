// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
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

    /// <inheritdoc/>
    /// <param name="transactions">The transactions to build the trie of.</param>
    public TxTrie(ReadOnlySpan<Transaction> transactions, bool canBuildProof = false, ICappedArrayPool? bufferPool = null, bool canBeParallel = true)
        : base(transactions, canBuildProof, bufferPool: bufferPool, canBeParallel: canBeParallel) { }

    protected override void Initialize(ReadOnlySpan<Transaction> list)
    {
        int key = 0;

        foreach (Transaction transaction in list)
        {
            ref readonly Memory<byte> rlp = ref transaction.PreHash;
            CappedArray<byte> buffer = (rlp.Length > 0) ?
                CopyExistingRlp(rlp.Span, _bufferPool) :
                _txDecoder.EncodeToCappedArray(transaction, rlpBehaviors: RlpBehaviors.SkipTypedWrapping, bufferPool: _bufferPool);
            CappedArray<byte> keyBuffer = Rlp.EncodeToCappedArray(key, _bufferPool);
            key++;

            Set(keyBuffer.AsSpan(), buffer);
        }

        static CappedArray<byte> CopyExistingRlp(ReadOnlySpan<byte> rlp, ICappedArrayPool? bufferPool)
        {
            CappedArray<byte> buffer = bufferPool.SafeRent(rlp.Length);
            rlp.CopyTo(buffer.AsSpan());
            return buffer;
        }
    }

    public static Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions) =>
        CalculateRoot(transactions, canBeParallel: true);

    internal static partial Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, bool canBeParallel);

    public static Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, TxDecoder decoder, bool canBeParallel = true) =>
        CalculateRoot(transactions, new TransactionEncoder(decoder), canBeParallel);

    private static partial Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, TransactionEncoder encoder, bool canBeParallel);

    public static Hash256 CalculateRoot(ReadOnlySpan<byte[]> encodedTransactions)
    {
        foreach (byte[] value in encodedTransactions)
        {
            // Empty values delete keys in PatriciaTree.Set, so they cannot use the dense indexed trie.
            if (value is null || value.Length == 0) return CalculateSparseRoot<byte[], EncodedTransactionEncoder>(encodedTransactions, default);
        }
        return new IndexedTrieRoot.Calculator<byte[], EncodedTransactionEncoder>(encodedTransactions, default).Calculate();
    }

    public static Hash256 CalculateRoot(ReadOnlySpan<ReadOnlyMemory<byte>> encodedTransactions)
    {
        foreach (ReadOnlyMemory<byte> value in encodedTransactions)
        {
            if (value.IsEmpty) return CalculateSparseRoot<ReadOnlyMemory<byte>, EncodedMemoryEncoder>(encodedTransactions, default);
        }
        return new IndexedTrieRoot.Calculator<ReadOnlyMemory<byte>, EncodedMemoryEncoder>(encodedTransactions, default).Calculate(canBeParallel: false);
    }

    private static Hash256 CalculateSparseRoot<T, TEncoder>(ReadOnlySpan<T> values, TEncoder encoder)
        where TEncoder : struct, IndexedTrieRoot.IValueEncoder<T>
    {
        bool canBeParallel = values.Length > MinItemsForParallelRootHash;
        using TrackingCappedArrayPool pool = new(values.Length * 4, canBeParallel: canBeParallel);
        TxTrie trie = new(ReadOnlySpan<Transaction>.Empty, bufferPool: pool, canBeParallel: canBeParallel);
        for (int key = 0; key < values.Length; key++)
        {
            ReadOnlySpan<byte> value = encoder.GetEncodedValue(values[key]);
            CappedArray<byte> buffer = pool.Rent(value.Length);
            value.CopyTo(buffer.AsSpan());
            trie.Set(Rlp.EncodeToCappedArray(key, pool).AsSpan(), buffer);
        }
        trie.UpdateRootHash(canBeParallel);
        return trie.RootHash;
    }

    private readonly struct TransactionEncoder(TxDecoder decoder) : IndexedTrieRoot.IValueEncoder<Transaction>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.None;
        public void PreparePositions(ReadOnlySpan<Transaction> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(Transaction item) => item.PreHash.Span;
        public int GetLength(Transaction item) => decoder.GetLength(item, RlpBehaviors.SkipTypedWrapping);
        public void Encode(ref RlpWriter writer, Transaction item) => decoder.Encode(ref writer, item, RlpBehaviors.SkipTypedWrapping);
    }

    private readonly struct EncodedTransactionEncoder : IndexedTrieRoot.IValueEncoder<byte[]>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.Encoded;
        public void PreparePositions(ReadOnlySpan<byte[]> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(byte[] item) => item;
        public int GetLength(byte[] item) => item.Length;
        public void Encode(ref RlpWriter writer, byte[] item) => writer.WriteEncoded(item);
    }

    private readonly struct EncodedMemoryEncoder : IndexedTrieRoot.IValueEncoder<ReadOnlyMemory<byte>>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.Encoded;
        public void PreparePositions(ReadOnlySpan<ReadOnlyMemory<byte>> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(ReadOnlyMemory<byte> item) => item.Span;
        public int GetLength(ReadOnlyMemory<byte> item) => item.Length;
        public void Encode(ref RlpWriter writer, ReadOnlyMemory<byte> item) => writer.WriteEncoded(item.Span);
    }
}
