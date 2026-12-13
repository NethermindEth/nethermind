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
        private ReceiptEncoder _encoder;
        private IndexedTrieRoot.NodeReference[]? _leaves;
        private int _prefixBatches;
        private readonly Action<int> _calculateBatch;
        private readonly Action _completePart;
        private ParallelUnbalancedWork.BackgroundWork? _prefix;
        private ParallelUnbalancedWork.BackgroundWork? _suffix;
        private (Bloom BlockBloom, Hash256 ReceiptsRoot) _result;
        private int _completedParts;

        internal PreparedRoot()
        {
            _calculateBatch = CalculateBatch;
            _completePart = CompletePart;
        }

        internal PreparedRoot Begin(int count, IReceiptSpec spec, ReceiptMessageDecoder decoder)
        {
            if (_leaves is not null) throw new InvalidOperationException("Receipt calculation already active.");
            ArgumentOutOfRangeException.ThrowIfLessThan(count, MinimumReceiptCount);
            Receipts = new TxReceipt[count];
            _encoder = new(decoder, GetBehavior(spec));
            _leaves = SafeArrayPool<IndexedTrieRoot.NodeReference>.Shared.Rent(count);
            _prefixBatches = (count - count / 4) / IndexedTrieRoot.LeafBatchSize;
            Debug.Assert(PrefixCount >= 128);
            return this;
        }

        public TxReceipt[] Receipts { get; private set; } = [];
        public int PrefixCount => _prefixBatches * IndexedTrieRoot.LeafBatchSize;

        public void StartPrefix()
        {
            if (_prefix is not null) throw new InvalidOperationException("Receipt prefix already started.");
            _prefix = ParallelUnbalancedWork.BackgroundFor(0, _prefixBatches, PrefixOptions, _calculateBatch, _completePart);
        }

        public void StartSuffix()
        {
            if (_suffix is not null) throw new InvalidOperationException("Receipt suffix already started.");
            int batchCount = (Receipts.Length - 1) / IndexedTrieRoot.LeafBatchSize + 1;
            _suffix = ParallelUnbalancedWork.BackgroundFor(_prefixBatches, batchCount,
                RuntimeInformation.ParallelOptionsLogicalCores, _calculateBatch, _completePart);
        }

        internal void WaitForPrefix() =>
            (_prefix ?? throw new InvalidOperationException("Receipt prefix has not been started.")).WaitForCompletion();

        public (Bloom BlockBloom, Hash256 ReceiptsRoot) WaitForCompletion()
        {
            (_suffix ?? throw new InvalidOperationException("Receipt suffix has not been started.")).WaitForCompletion();
            WaitForPrefix();
            return _result;
        }

        private void CalculateBatch(int batch)
        {
            long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            int start = batch * IndexedTrieRoot.LeafBatchSize;
            int end = start + Math.Min(IndexedTrieRoot.LeafBatchSize, Receipts.Length - start);
            for (int position = start; position < end; position++)
                Receipts[IndexedTrieRoot.GetIndex(position, Receipts.Length)].CalculateBloom();
            long bloomEnd = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>.CalculateLeafBatch(Receipts, _encoder, batch, _leaves.AsSpan(0, Receipts.Length));
            if (ExecutionMetricsFlag.IsActive)
            {
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(bloomEnd).Ticks);
                Evm.Metrics.IncrementBloomsTime(Stopwatch.GetElapsedTime(started, bloomEnd).Ticks);
            }
        }

        private void CompletePart()
        {
            if (Interlocked.Increment(ref _completedParts) != 2) return;

            long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            Hash256 root = new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(Receipts, _encoder).CalculateBranches(_leaves.AsSpan(0, Receipts.Length));
            if (ExecutionMetricsFlag.IsActive)
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(started).Ticks);
            _result = (Bloom.FromReceipts(Receipts), root);
        }

        public void Dispose()
        {
            _suffix?.Dispose();
            _prefix?.Dispose();
            if (_leaves is null) return;
            SafeArrayPool<IndexedTrieRoot.NodeReference>.Shared.Return(_leaves);
            _leaves = null;
            _prefix = _suffix = null;
            _encoder = default;
            _result = default;
            _completedParts = 0;
            Receipts = [];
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
