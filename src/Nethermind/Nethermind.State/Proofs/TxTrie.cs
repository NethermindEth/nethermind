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
            CappedArray<byte> buffer = transaction.Type == TxType.FrameTx ?
                CopyExistingRlp(FrameTrieValue.Of(transaction), _bufferPool) :
                (rlp.Length > 0) ?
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
        HasFrameTx(transactions) ? CalculateTrieRoot(TrieValues(transactions)) : CalculateRoot(transactions, canBeParallel: true);

    private static bool HasFrameTx(ReadOnlySpan<Transaction> transactions)
    {
        foreach (Transaction transaction in transactions)
        {
            if (transaction.Type == TxType.FrameTx) return true;
        }

        return false;
    }

    /// <summary>The trie value of each transaction: <see cref="FrameTrieValue"/> for a frame transaction, its EIP-2718 encoding otherwise.</summary>
    private static byte[][] TrieValues(ReadOnlySpan<Transaction> transactions)
    {
        byte[][] values = new byte[transactions.Length][];
        for (int i = 0; i < transactions.Length; i++)
        {
            Transaction transaction = transactions[i];
            values[i] = transaction.Type == TxType.FrameTx ? FrameTrieValue.Of(transaction)
                : transaction.PreHash.Length > 0 ? transaction.PreHash.ToArray()
                : _txDecoder.Encode(transaction, RlpBehaviors.SkipTypedWrapping);
        }

        return values;
    }

    /// <summary>The trie values of EIP-2718 encoded transactions, a frame transaction's encoding replaced by its <see cref="FrameTrieValue"/>.</summary>
    private static ReadOnlySpan<byte[]> TrieValues(ReadOnlySpan<byte[]> encodedTransactions)
    {
        byte[][]? values = null;
        for (int i = 0; i < encodedTransactions.Length; i++)
        {
            if (!FrameTrieValue.IsFrameTx(encodedTransactions[i])) continue;
            values ??= encodedTransactions.ToArray();
            values[i] = FrameTrieValue.OfTypedEncoding(encodedTransactions[i]);
        }

        return values ?? encodedTransactions;
    }

    internal static partial Hash256 CalculateRoot(ReadOnlySpan<Transaction> transactions, bool canBeParallel);

    public static Hash256 CalculateRoot(ReadOnlySpan<byte[]> encodedTransactions) => CalculateTrieRoot(TrieValues(encodedTransactions));

    private static Hash256 CalculateTrieRoot(ReadOnlySpan<byte[]> trieValues)
    {
        foreach (byte[] value in trieValues)
        {
            // Empty values delete keys in PatriciaTree.Set, so they cannot use the dense indexed trie.
            if (value is null || value.Length == 0) return CalculateSparseRoot<byte[], EncodedTransactionEncoder>(trieValues, default);
        }
        return new IndexedTrieRoot.Calculator<byte[], EncodedTransactionEncoder>(trieValues, default).Calculate();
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

    private readonly struct TransactionEncoder : IndexedTrieRoot.IValueEncoder<Transaction>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.None;
        public void PreparePositions(ReadOnlySpan<Transaction> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(Transaction item) => item.PreHash.Span;
        public int GetLength(Transaction item) => _txDecoder.GetLength(item, RlpBehaviors.SkipTypedWrapping);
        public void Encode(ref RlpWriter writer, Transaction item) => _txDecoder.Encode(ref writer, item, RlpBehaviors.SkipTypedWrapping);
    }

    private readonly struct EncodedTransactionEncoder : IndexedTrieRoot.IValueEncoder<byte[]>
    {
        public IndexedTrieRoot.LeafBatching Batching => IndexedTrieRoot.LeafBatching.Encoded;
        public void PreparePositions(ReadOnlySpan<byte[]> items, int start, int end) { }
        public ReadOnlySpan<byte> GetEncodedValue(byte[] item) => item;
        public int GetLength(byte[] item) => item.Length;
        public void Encode(ref RlpWriter writer, byte[] item) => writer.WriteEncoded(item);
    }
}
