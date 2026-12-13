// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Evm;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

namespace Nethermind.State.Proofs;

public sealed partial class ReceiptTrie
{
    internal sealed class PreparedRoot : IPreparedRoot
    {
        internal const int MinimumReceiptCount = 192;
        private static readonly ParallelOptions PrefixOptions = new() { MaxDegreeOfParallelism = 2 };
        private readonly ReceiptEncoder _encoder;
        private readonly ArrayPoolList<IndexedTrieRoot.NodeReference> _leaves;
        private readonly int _prefixBatches;
        private ParallelUnbalancedWork.BackgroundWork? _prefix;
        private Action<Hash256>? _completed;
        private int _completedParts;

        internal PreparedRoot(int count, IReceiptSpec spec, ReceiptMessageDecoder decoder)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(count, MinimumReceiptCount);
            Receipts = new TxReceipt[count];
            _encoder = new(decoder, GetBehavior(spec));
            _leaves = new(SafeArrayPool<IndexedTrieRoot.NodeReference>.Shared, count, count, clearFirst: false);
            _prefixBatches = (count - count / 4) / IndexedTrieRoot.LeafBatchSize;
            Debug.Assert(PrefixCount >= 128);
        }

        public TxReceipt[] Receipts { get; }
        public int PrefixCount => _prefixBatches * IndexedTrieRoot.LeafBatchSize;

        public void StartPrefix()
        {
            if (_prefix is not null) throw new InvalidOperationException("Receipt prefix already started.");
            _prefix = ParallelUnbalancedWork.BackgroundFor(0, _prefixBatches, PrefixOptions, CalculatePrefixBatch, CompletePart);
        }

        public void WaitForPrefix() =>
            (_prefix ?? throw new InvalidOperationException("Receipt prefix has not been started.")).WaitForCompletion();

        public void CompleteSuffix(Action<Hash256> completed)
        {
            long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            ParallelUnbalancedWork.For(_prefixBatches, (Receipts.Length - 1) / IndexedTrieRoot.LeafBatchSize + 1,
                RuntimeInformation.ParallelOptionsLogicalCores, CalculateLeafBatch);
            if (ExecutionMetricsFlag.IsActive)
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(started).Ticks);
            _completed = completed;
            CompletePart();
        }

        private void CalculatePrefixBatch(int batch)
        {
            long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            int start = batch * IndexedTrieRoot.LeafBatchSize;
            for (int position = start; position < start + IndexedTrieRoot.LeafBatchSize; position++)
                Receipts[IndexedTrieRoot.GetIndex(position, Receipts.Length)].CalculateBloom();
            long bloomEnd = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            CalculateLeafBatch(batch);
            if (ExecutionMetricsFlag.IsActive)
            {
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(bloomEnd).Ticks);
                Evm.Metrics.IncrementBloomsTime(Stopwatch.GetElapsedTime(started, bloomEnd).Ticks);
            }
        }

        private void CalculateLeafBatch(int batch) =>
            IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>.CalculateLeafBatch(Receipts, _encoder, batch, _leaves.AsSpan());

        private void CompletePart()
        {
            if (Interlocked.Increment(ref _completedParts) != 2) return;

            long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            Hash256 root = new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(Receipts, _encoder).CalculateBranches(_leaves.AsSpan());
            if (ExecutionMetricsFlag.IsActive)
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(started).Ticks);
            _completed!(root);
        }

        public void Dispose()
        {
            _prefix?.Dispose();
            _leaves.Dispose();
        }
    }

    public static byte[][] CalculateReceiptProofs(IReleaseSpec spec, ReadOnlySpan<TxReceipt> receipts, int index, IRlpDecoder<TxReceipt> decoder) =>
        CalculateReceiptProofs(spec, receipts, index, decoder, out _);

    /// <summary>Computes the Merkle-Patricia proof for a receipt and outputs the receipts trie root.</summary>
    /// <param name="spec">The release spec governing receipt encoding.</param>
    /// <param name="receipts">The block's receipts in transaction order.</param>
    /// <param name="index">The zero-based transaction index to prove.</param>
    /// <param name="decoder">The trie RLP decoder for receipts.</param>
    /// <param name="root">The computed receipts trie root.</param>
    /// <returns>The RLP-encoded trie nodes along the path to <paramref name="index"/>.</returns>
    public static byte[][] CalculateReceiptProofs(IReleaseSpec spec, ReadOnlySpan<TxReceipt> receipts, int index, IRlpDecoder<TxReceipt> decoder, out Hash256 root)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(decoder);
        if (receipts.IsEmpty)
        {
            root = Keccak.EmptyTreeHash;
            return [];
        }

        if (decoder is not ReceiptMessageDecoder receiptDecoder || (uint)index >= (uint)receipts.Length)
        {
            bool canBeParallel = receipts.Length > MinItemsForParallelRootHash;
            using TrackingCappedArrayPool cappedArrayPool = new(receipts.Length * 4, canBeParallel: canBeParallel);
            ReceiptTrie trie = new(spec, receipts, decoder, cappedArrayPool, canBuildProof: true, canBeParallel: canBeParallel);
            root = trie.RootHash;
            return trie.BuildProof(index);
        }

        RlpBehaviors behavior = GetBehavior(spec);
        return new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(receipts, new(receiptDecoder, behavior))
            .CalculateProof(index, out root, minItemsForParallel: IndexedTrieRoot.MinReceiptsForParallelRootHash);
    }
}
