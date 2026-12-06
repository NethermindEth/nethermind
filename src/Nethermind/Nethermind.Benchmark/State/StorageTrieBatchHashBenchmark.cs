// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using BulkSetEntry = Nethermind.Trie.PatriciaTree.BulkSetEntry;

namespace Nethermind.Benchmarks.State;

/// <summary>
/// The storage-trie updates of one block, each trie with few changed slots, applied one trie at a time with
/// <see cref="NodeRecordBulkSet.BulkSet"/> or in groups of <see cref="TriesPerBatch"/> tries with <see cref="NodeRecordBulkSet.BulkSetMany"/>,
/// which hashes the new nodes of a group together.
/// </summary>
/// <remarks>
/// The base tries are read in place from a buffer that is never written again; the new nodes go to a second buffer that is never read,
/// so the base stays the same however many operations run.
/// The parallel cases split the work as the block commit does, with <see cref="ParallelUnbalancedWork"/> over tries or over groups.
/// </remarks>
[MemoryDiagnoser]
[CategoriesColumn]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory, BenchmarkLogicalGroupRule.ByParams)]
public class StorageTrieBatchHashBenchmark
{
    public enum BlockShape
    {
        /// <summary>Token transfers: 400 tries of 256 to 262144 slots, one to three slots changed in each, mostly existing ones.</summary>
        Erc20Transfers,
        /// <summary>Mass mints: 3000 tries, most of them new, the others of two to 32 slots, one to five slots changed in each.</summary>
        XenMints,
    }

    private static readonly int[] BaseSizes = [2, 8, 32, 256, 4096, 32768, 262144];

    [Params(BlockShape.Erc20Transfers, BlockShape.XenMints)]
    public BlockShape Shape { get; set; }

    [Params(4, 8, NodeRecordBulkSet.MaxManyTries)]
    public int TriesPerBatch { get; set; }

    private NodeRecordBuffer _baseBuffer = null!;
    private NodeRecordBufferPin _basePin = null!;
    private NodeRecordBuffer _writeBuffer = null!;
    private INodeRecordStore _store = null!;
    private (ValueHash256 Hash, ulong Pointer)[] _roots = null!;
    private BulkSetEntry[][] _changes = null!;
    private BulkSetEntry[][] _scratch = null!;
    private NodeRecordBulkSet.ManySet[] _sets = null!;

    [GlobalSetup]
    public void GlobalSetup()
    {
        Random random = new(Shape == BlockShape.Erc20Transfers ? 400 : 3031);
        _baseBuffer = new NodeRecordBuffer(0, NodeRecordBuffer.DefaultGenerationBytes);
        _basePin = _baseBuffer.PinHead();
        _writeBuffer = new NodeRecordBuffer(0, NodeRecordBuffer.DefaultGenerationBytes);
        INodeRecordStore baseStore = new SplitStore(_baseBuffer, _baseBuffer);
        _store = new SplitStore(_baseBuffer, _writeBuffer);

        List<((ValueHash256 Hash, ulong Pointer) Root, ValueHash256[] Keys)> bases = [];
        foreach (int size in BaseSizes)
        {
            using ArrayPoolListRef<BulkSetEntry> entries = new(size);
            ValueHash256[] keys = new ValueHash256[size];
            for (int i = 0; i < size; i++)
            {
                keys[i] = RandomKey(random);
                entries.Add(new BulkSetEntry(keys[i], RandomValue(random)));
            }

            bases.Add((NodeRecordBulkSet.BulkSet(baseStore, null, (ValueKeccak.EmptyTreeHash, 0), entries, canParallelize: true), keys));
        }

        int tries = Shape == BlockShape.Erc20Transfers ? 400 : 3000;
        _roots = new (ValueHash256, ulong)[tries];
        _changes = new BulkSetEntry[tries][];
        _scratch = new BulkSetEntry[tries][];
        _sets = new NodeRecordBulkSet.ManySet[tries];
        for (int t = 0; t < tries; t++)
        {
            ValueHash256[] keys;
            int writes;
            double newKeyShare;
            double draw = random.NextDouble();
            if (Shape == BlockShape.Erc20Transfers)
            {
                (_roots[t], keys) = bases[draw < 0.2 ? 3 : draw < 0.5 ? 4 : draw < 0.85 ? 5 : 6];
                writes = 1 + random.Next(3);
                newKeyShare = 0.15;
            }
            else
            {
                (_roots[t], keys) = draw < 0.6 ? ((ValueKeccak.EmptyTreeHash, 0), []) : bases[draw < 0.8 ? 0 : draw < 0.95 ? 1 : 2];
                writes = 1 + random.Next(5);
                newKeyShare = keys.Length == 0 ? 1 : 0.5;
            }

            HashSet<ValueHash256> used = [];
            List<BulkSetEntry> changes = [];
            for (int i = 0; i < writes; i++)
            {
                ValueHash256 key = keys.Length == 0 || random.NextDouble() < newKeyShare ? RandomKey(random) : keys[random.Next(keys.Length)];
                if (used.Add(key)) changes.Add(new BulkSetEntry(key, RandomValue(random)));
            }

            _changes[t] = [.. changes];
            _scratch[t] = new BulkSetEntry[changes.Count];
        }
    }

    [GlobalCleanup]
    public void GlobalCleanup()
    {
        _basePin.Dispose();
        _baseBuffer.Dispose();
        _writeBuffer.Dispose();
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Serial")]
    public void PerTrie()
    {
        using NodeRecordBufferPin pin = _writeBuffer.PinHead();
        for (int i = 0; i < _roots.Length; i++) BulkSet(i);
    }

    [Benchmark, BenchmarkCategory("Serial")]
    public void Batched()
    {
        using NodeRecordBufferPin pin = _writeBuffer.PinHead();
        for (int start = 0; start < _roots.Length; start += TriesPerBatch) BulkSetMany(start);
    }

    [Benchmark(Baseline = true), BenchmarkCategory("Parallel")]
    public void PerTrieParallel()
    {
        using NodeRecordBufferPin pin = _writeBuffer.PinHead();
        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        ParallelUnbalancedWork.For(0, _roots.Length, RuntimeInformation.ParallelOptionsLogicalCores, this, static (i, benchmark) =>
        {
            benchmark.BulkSet(i);
            return benchmark;
        });
    }

    [Benchmark, BenchmarkCategory("Parallel")]
    public void BatchedParallel()
    {
        using NodeRecordBufferPin pin = _writeBuffer.PinHead();
        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        int groups = (_roots.Length + TriesPerBatch - 1) / TriesPerBatch;
        ParallelUnbalancedWork.For(0, groups, RuntimeInformation.ParallelOptionsLogicalCores, this, static (i, benchmark) =>
        {
            benchmark.BulkSetMany(i * benchmark.TriesPerBatch);
            return benchmark;
        });
    }

    private void BulkSet(int trie)
    {
        BulkSetEntry[] changes = _changes[trie];
        using ArrayPoolListRef<BulkSetEntry> entries = new(changes.Length);
        foreach (BulkSetEntry change in changes) entries.Add(change);
        NodeRecordBulkSet.BulkSet(_store, null, _roots[trie], entries, canParallelize: false);
    }

    private void BulkSetMany(int start)
    {
        int end = Math.Min(start + TriesPerBatch, _roots.Length);
        for (int i = start; i < end; i++)
        {
            _changes[i].CopyTo(_scratch[i], 0);
            _sets[i] = new NodeRecordBulkSet.ManySet(_store, null, _roots[i], _scratch[i], _scratch[i].Length);
        }

        NodeRecordBulkSet.BulkSetMany(_sets.AsSpan(start, end - start));
    }

    private static ValueHash256 RandomKey(Random random)
    {
        ValueHash256 key = default;
        random.NextBytes(key.BytesAsSpan);
        return key;
    }

    private static byte[] RandomValue(Random random)
    {
        byte[] value = new byte[random.NextDouble() < 0.5 ? random.Next(1, 9) : 32];
        random.NextBytes(value);
        value[0] |= 1;
        return value;
    }

    /// <summary>Reads records from one buffer and writes them to another; it loads no node from elsewhere.</summary>
    private sealed class SplitStore(NodeRecordBuffer reads, NodeRecordBuffer writes) : INodeRecordStore
    {
        public bool TryLocate(ulong pointer, out NodeRecord record) => reads.TryLocate(pointer, out record);

        public INodeRecordWriteBatch StartWriteBatch(int alignedTotalLength) => writes.StartWriteBatch(alignedTotalLength);

        public bool TryLoad<TArg>(in TreePath path, in ValueHash256 hash, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => false;
    }
}
