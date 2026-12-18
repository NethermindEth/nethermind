// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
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
    internal sealed class BackgroundRoot : IBackgroundRoot
    {
        private readonly long _started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
        private readonly TxReceipt[] _receipts;
        private readonly ReceiptEncoder _encoder;
        private readonly ArrayPoolList<IndexedTrieRoot.NodeReference> _leaves;
        private readonly ParallelUnbalancedWork.BackgroundWork _work;
        private (Bloom, Hash256) _result;

        internal BackgroundRoot(TxReceipt[] receipts, IReceiptSpec spec, ReceiptMessageDecoder decoder)
        {
            _receipts = receipts;
            _encoder = new(decoder, GetBehavior(spec));
            _leaves = new(receipts.Length, receipts.Length);
            try
            {
                int batches = (receipts.Length - 1) / IndexedTrieRoot.LeafBatchSize + 1;
                _work = ParallelUnbalancedWork.BackgroundFor(0, batches, RuntimeInformation.ParallelOptionsLogicalCores,
                    CalculateBatch, CalculateRoot);
            }
            catch
            {
                _leaves.Dispose();
                throw;
            }
        }

        private void CalculateBatch(int batch)
        {
            int start = batch * IndexedTrieRoot.LeafBatchSize;
            int end = start + Math.Min(IndexedTrieRoot.LeafBatchSize, _receipts.Length - start);
            for (int position = start; position < end; position++)
                _receipts[IndexedTrieRoot.GetIndex(position, _receipts.Length)].CalculateBloom();
            IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>.CalculateLeafBatch(_receipts, _encoder, batch, _leaves.AsSpan());
        }

        private void CalculateRoot()
        {
            Hash256 root = new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(_receipts, _encoder).CalculateBranches(_leaves.AsSpan());
            Bloom bloom = new();
            foreach (TxReceipt receipt in _receipts)
                bloom.Accumulate(receipt.Bloom);
            _result = (bloom, root);
            // Bloom and leaf work overlap. Record one elapsed interval for the combined stage.
            if (ExecutionMetricsFlag.IsActive)
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(_started).Ticks);
        }

        public (Bloom BlockBloom, Hash256 ReceiptsRoot) WaitForCompletion()
        {
            _work.WaitForCompletion();
            return _result;
        }

        public void Dispose()
        {
            // Join on early exit too. Workers own disjoint slices until they finish.
            _work.Dispose();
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
