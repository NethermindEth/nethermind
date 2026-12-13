// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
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
    internal sealed class PreparedRoot : IPreparedRoot, IThreadPoolWorkItem
    {
        // The first batch uses receipts 1..16. Leave at least one transaction to overlap.
        internal const int MinimumReceiptCount = IndexedTrieRoot.LeafBatchSize + 2;
        private readonly object _gate = new();
        private (ParallelUnbalancedWork.WorkerScheduler Scheduler, ParallelUnbalancedWork.WorkerScheduler.WorkQueue Queue)? _work;
        private ReceiptEncoder _encoder;
        private IndexedTrieRoot.NodeReference[]? _leaves;
        private int _published;
        private int _claimed;
        private bool _active;
        private bool _suffixComplete;
        private ExceptionDispatchInfo? _failure;
        private readonly Action<int> _calculateBatch;
        private readonly Action _completeSuffix;
        private ParallelUnbalancedWork.BackgroundWork? _suffix;
        private (Bloom BlockBloom, Hash256 ReceiptsRoot) _result;

        internal PreparedRoot()
        {
            _calculateBatch = CalculateBatch;
            _completeSuffix = CompleteSuffix;
        }

        internal PreparedRoot Begin(int count, IReceiptSpec spec, ReceiptMessageDecoder decoder)
        {
            if (_leaves is not null) throw new InvalidOperationException("Receipt calculation already active.");
            ArgumentOutOfRangeException.ThrowIfLessThan(count, MinimumReceiptCount);
            ParallelUnbalancedWork.WorkerScheduler scheduler = ParallelUnbalancedWork.WorkerScheduler.Current
                ?? throw new InvalidOperationException("Receipt calculation requires a worker scope.");
            // A runner can still hold a withdrawn queue. Never move it to another scheduler.
            _work = (scheduler, new(detached: true));
            Receipts = new TxReceipt[count];
            _encoder = new(decoder, GetBehavior(spec));
            _leaves = SafeArrayPool<IndexedTrieRoot.NodeReference>.Shared.Rent(count);
            return this;
        }

        public TxReceipt[] Receipts { get; private set; } = [];

        public int NextReceiptCount
        {
            get
            {
                // Trie order is 1..127, 0, 128..N. Receipt zero stays in the output array.
                int end = (_published + 1) * IndexedTrieRoot.LeafBatchSize;
                return end < 128 ? end + 1 : end;
            }
        }

        public void PublishBatch()
        {
            if (_work is not { } work) throw new InvalidOperationException("Receipt calculation has not started.");
            lock (_gate)
            {
                _published++;
                if (_active || _failure is not null) return;
                _active = true;
            }
            work.Scheduler.Enqueue(work.Queue, this);
        }

        void IThreadPoolWorkItem.Execute()
        {
            try
            {
                while (true)
                {
                    int batch;
                    lock (_gate)
                    {
                        if (_claimed == _published)
                        {
                            if (_suffixComplete) break;
                            MarkIdle();
                            return;
                        }
                        batch = _claimed++;
                    }
                    CalculateBatch(batch);
                }
                CalculateRoot();
            }
            catch (Exception ex)
            {
                lock (_gate) _failure = ExceptionDispatchInfo.Capture(ex);
            }
            lock (_gate) MarkIdle();
        }

        private void MarkIdle()
        {
            _active = false;
            Monitor.PulseAll(_gate);
        }

        internal IThreadPoolWorkItem? TryTakePrefix() =>
            _work is { } work && work.Scheduler.Withdraw(work.Queue) != 0 ? this : null;

        private int ClosePrefix()
        {
            lock (_gate)
            {
                // The parallel pass takes all unclaimed batches, even if the worker never ran.
                _published = _claimed;
                if (_active && TryTakePrefix() is not null) _active = false;
                return _claimed;
            }
        }

        public void StartSuffix()
        {
            if (_suffix is not null) throw new InvalidOperationException("Receipt suffix already started.");
            int batchCount = (Receipts.Length - 1) / IndexedTrieRoot.LeafBatchSize + 1;
            _suffix = ParallelUnbalancedWork.BackgroundFor(ClosePrefix(), batchCount,
                RuntimeInformation.ParallelOptionsLogicalCores, _calculateBatch, _completeSuffix);
        }

        internal void WaitForPrefix()
        {
            lock (_gate)
            {
                while (_active) Monitor.Wait(_gate);
            }
        }

        public (Bloom BlockBloom, Hash256 ReceiptsRoot) WaitForCompletion()
        {
            (_suffix ?? throw new InvalidOperationException("Receipt suffix has not been started.")).WaitForCompletion();
            WaitForPrefix();
            _failure?.Throw();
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

        private void CompleteSuffix()
        {
            lock (_gate)
            {
                _suffixComplete = true;
                if (_active || _failure is not null) return;
            }
            CalculateRoot();
        }

        private void CalculateRoot()
        {
            long started = ExecutionMetricsFlag.IsActive ? Stopwatch.GetTimestamp() : 0;
            Hash256 root = new IndexedTrieRoot.Calculator<TxReceipt, ReceiptEncoder>(Receipts, _encoder).CalculateBranches(_leaves.AsSpan(0, Receipts.Length));
            if (ExecutionMetricsFlag.IsActive)
                Evm.Metrics.IncrementReceiptsRootTime(Stopwatch.GetElapsedTime(started).Ticks);
            _result = (Bloom.FromReceipts(Receipts), root);
        }

        public void Dispose()
        {
            if (_leaves is null) return;
            if (_suffix is null) ClosePrefix();
            _suffix?.Dispose();
            WaitForPrefix();
            SafeArrayPool<IndexedTrieRoot.NodeReference>.Shared.Return(_leaves);
            _leaves = null;
            _suffix = null;
            _suffixComplete = false;
            _work = null;
            _failure = null;
            _encoder = default;
            _result = default;
            _claimed = _published = 0;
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
