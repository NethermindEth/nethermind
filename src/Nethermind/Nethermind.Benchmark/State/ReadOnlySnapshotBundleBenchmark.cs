// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using FlatSnapshot = Nethermind.State.Flat.Snapshot;
using static Nethermind.Benchmarks.State.FlatWorldStateBenchmarkHarness;

namespace Nethermind.Benchmarks.State;

[MemoryDiagnoser]
[WarmupCount(3)]
[MinIterationCount(3)]
[MaxIterationCount(10)]
public class ReadOnlySnapshotBundleBenchmark
{
    private ReadOnlySnapshotBundle _bundle = null!;
    private INodeRecordBuffer _nodeRecordBuffer = null!;

    // Hit arrays — sampled from actually written data
    private Address[] _hitAccounts = null!;
    private (Address Address, UInt256 Slot)[] _hitSlots = null!;
    private (TreePath Path, Hash256 Hash)[] _hitShortPaths = null!;
    private (TreePath Path, Hash256 Hash)[] _hitLongPaths = null!;
    private (Hash256 AddressHash, TreePath Path, Hash256 Hash)[] _hitStorageNodes = null!;

    // Same-account arrays — all slots/nodes from one address (hot-contract pattern)
    private (Address Address, UInt256 Slot)[] _sameAccountSlots = null!;
    private (Hash256 AddressHash, TreePath Path, Hash256 Hash)[] _sameAccountStorageNodes = null!;

    // Miss arrays — keys guaranteed absent from the snapshot
    private Address[] _missAccounts = null!;
    private (Address Address, UInt256 Slot)[] _missSlots = null!;
    private TreePath[] _missShortPaths = null!;
    private TreePath[] _missLongPaths = null!;
    private (Hash256 AddressHash, TreePath Path)[] _missStorageNodes = null!;
    private (Hash256 AddressHash, TreePath Path)[] _missHotContractStorageNodes = null!;

    private int _index;

    private const int ArraySize = 32;
    private const int HotContractSlotsPerBlock = 100;

    // The number of in-memory snapshots in the bundle; mainnet sizes keep about 8.
    [Params(4, 8, 16)]
    public int SnapshotCount;

    // false: bundle over mutable (ConcurrentDictionary) snapshots. true: over sorted (SortedSnapshotContent)
    // snapshots — the compacted form most bundle snapshots have in production, and where the dictionary load
    // factor affects lookups.
    [Params(false, true)]
    public bool SortedContent;

    [GlobalSetup]
    public void Setup()
    {
        FlatDbConfig config = new() { CompactionOffset = 0 };
        ResourcePool resourcePool = new(config);
        _nodeRecordBuffer = new NodeRecordBuffer(0, NodeRecordBuffer.DefaultGenerationBytes);
        // The repository only satisfies the compactor ctor; CompactSnapshotBundle never touches it, and the
        // repository itself does not use the arena managers, so the persisted tier can stay unwired.
        SnapshotCompactor compactor = new(
            config, new CompactionSchedule(new MemDb(), config, NullLogManager.Instance),
            resourcePool, new SnapshotRepository(null!, null!, NullSnapshotCatalog.Instance, config, null!, NullLogManager.Instance),
            NullLogManager.Instance);
        using SnapshotPooledList allSnapshots = new(SnapshotCount);
        StateId currentStateId = new(0, Keccak.EmptyTreeHash);

        // A contract every block writes, as a busy token or router is, so each snapshot holds a version of its storage trie.
        Address hotContract = DeriveAddress(1_000_001);
        int totalAccountCount = 0;
        int totalStorageAccountCount = 0;
        int maxSlotsPerStorageAccount = 0;

        // Track storage account ranges per snapshot for hit distribution
        List<(int AddressStart, int StorageCount, int SlotsPerAccount)> storageRanges = [];

        for (ulong block = 0; block < (ulong)SnapshotCount; block++)
        {
            int multiplier = block < 6 ? 16 : 1;
            int accountCount = 1000 * multiplier;
            int storageAccountCount = 20 * multiplier;
            int slotsPerStorageAccount = 100 * multiplier;

            SnapshotPooledList prevSnapshots = new(allSnapshots.Count);
            foreach (FlatSnapshot s in allSnapshots)
            {
                s.TryAcquire();
                prevSnapshots.Add(s);
            }

            // Build ReadOnlySnapshotBundle from previously captured snapshots
            ReadOnlySnapshotBundle readOnly = new(
                prevSnapshots, new NoopPersistenceReader(), recordDetailedMetrics: false,
                PersistedSnapshotStack.Empty(), _nodeRecordBuffer.PinAll());
            SnapshotBundle bundle = new(
                readOnly, _nodeRecordBuffer, resourcePool, ResourcePool.Usage.MainBlockProcessing);
            CapturingCommitTarget commitTarget = new();
            using FlatWorldStateScope scope = new(
                currentStateId: currentStateId,
                snapshotBundle: bundle,
                codeDb: new NullCodeDb(),
                commitTarget: commitTarget,
                configuration: config,
                trieCacheWarmer: new NoopTrieWarmer(),
                logManager: NullLogManager.Instance);

            int addressOffset = totalAccountCount;

            // Pre-compute addresses in parallel (DeriveAddress involves Keccak)
            Address[] addresses = new Address[accountCount];
            int offset = addressOffset;
            Parallel.For(0, accountCount, i =>
            {
                addresses[i] = DeriveAddress(offset + i + 1);
            });

            using (IWorldStateScopeProvider.IWorldStateWriteBatch batch =
                scope.StartWriteBatch(accountCount))
            {
                batch.Set(hotContract, new Account(balance: (UInt256)(block + 1)));
                using (IWorldStateScopeProvider.IStorageWriteBatch hotBatch = batch.CreateStorageWriteBatch(hotContract, HotContractSlotsPerBlock))
                {
                    for (int s = 0; s < HotContractSlotsPerBlock; s++)
                    {
                        hotBatch.Set((UInt256)(block * HotContractSlotsPerBlock + (ulong)s + 1), new UInt256(block + 1));
                    }
                }

                // Phase 1 (sequential): set accounts and create storage write batches
                IWorldStateScopeProvider.IStorageWriteBatch[] storageBatches =
                    new IWorldStateScopeProvider.IStorageWriteBatch[storageAccountCount];
                for (int i = 0; i < accountCount; i++)
                {
                    batch.Set(addresses[i], new Account(balance: (UInt256)(addressOffset + i + 1)));

                    if (i < storageAccountCount)
                    {
                        storageBatches[i] = batch.CreateStorageWriteBatch(addresses[i],
                            estimatedEntries: slotsPerStorageAccount);
                    }
                }

                // Phase 2 (parallel): fill storage slots — each FlatStorageTree is independent
                int slots = slotsPerStorageAccount;
                Parallel.For(0, storageAccountCount, i =>
                {
                    IWorldStateScopeProvider.IStorageWriteBatch storageBatch = storageBatches[i];
                    for (int s = 0; s < slots; s++)
                    {
                        storageBatch.Set((UInt256)(ulong)(s + 1), new UInt256(new byte[] { (byte)((s + 1) & 0xFF) }, isBigEndian: true));
                    }

                    storageBatch.Dispose();
                });
            }

            scope.Commit(blockNumber: block + 1);

            using FlatSnapshot snapshot = commitTarget.LastSnapshot
                ?? throw new InvalidOperationException(
                    $"Block {block + 1}: Commit produced no snapshot");
            snapshot.TryAcquire();
            allSnapshots.Add(snapshot);

            currentStateId = new StateId(block + 1, scope.RootHash);
            storageRanges.Add((totalAccountCount + 1, storageAccountCount, slotsPerStorageAccount));
            totalAccountCount += accountCount;
            totalStorageAccountCount += storageAccountCount;
            if (slotsPerStorageAccount > maxSlotsPerStorageAccount)
                maxSlotsPerStorageAccount = slotsPerStorageAccount;
        }

        SnapshotPooledList finalSnapshots = new(allSnapshots.Count);
        foreach (FlatSnapshot s in allSnapshots)
        {
            if (SortedContent)
            {
                s.TryAcquire();
                using SnapshotPooledList sources = new(1) { s };
                finalSnapshots.Add(compactor.CompactSnapshotBundle(sources));
            }
            else
            {
                s.TryAcquire();
                finalSnapshots.Add(s);
            }
        }

        // Build final ReadOnlySnapshotBundle with all snapshots
        _bundle = new ReadOnlySnapshotBundle(
            finalSnapshots, new NoopPersistenceReader(), recordDetailedMetrics: false,
            PersistedSnapshotStack.Empty(), bufferPin: null);

        // --- Hit arrays ---
        _hitAccounts = new Address[ArraySize];
        int accountStep = Math.Max(1, totalAccountCount / ArraySize);
        for (int i = 0; i < ArraySize; i++)
        {
            int accountIndex = (i * accountStep % totalAccountCount) + 1;
            _hitAccounts[i] = DeriveAddress(accountIndex);
        }

        // Hit slots: spread across all snapshots so lookups hit different depth positions
        _hitSlots = new (Address, UInt256)[ArraySize];
        for (int i = 0; i < ArraySize; i++)
        {
            (int AddressStart, int StorageCount, int SlotsPerAccount) range = storageRanges[i % storageRanges.Count];
            int storageAccountIndex = range.AddressStart + (i / storageRanges.Count % range.StorageCount);
            UInt256 slot = (UInt256)(ulong)((i * 97 % range.SlotsPerAccount) + 1);
            _hitSlots[i] = (DeriveAddress(storageAccountIndex), slot);
        }

        // Collect state/storage trie nodes from all snapshots
        List<(TreePath Path, Hash256 Hash)> shortPaths = [with(ArraySize)];
        List<(TreePath Path, Hash256 Hash)> longPaths = [with(ArraySize)];
        List<(Hash256 AddressHash, TreePath Path, Hash256 Hash)> storageNodesList = [with(ArraySize)];

        foreach (FlatSnapshot snapshot in allSnapshots)
        {
            if (shortPaths.Count < ArraySize || longPaths.Count < ArraySize)
            {
                foreach ((TreePath path, _, NodeRecord record) in snapshot.StateNodes)
                {
                    Hash256 nodeHash = Keccak.Compute(record.Rlp);
                    if (shortPaths.Count < ArraySize && path.Length <= 15)
                        shortPaths.Add((path, nodeHash));
                    if (longPaths.Count < ArraySize && path.Length > 15)
                        longPaths.Add((path, nodeHash));
                    if (shortPaths.Count >= ArraySize && longPaths.Count >= ArraySize)
                        break;
                }
            }

            if (storageNodesList.Count < ArraySize)
            {
                foreach ((Hash256 address, TreePath path, _, NodeRecord record) in snapshot.StorageNodes)
                {
                    Hash256 nodeHash = Keccak.Compute(record.Rlp);
                    storageNodesList.Add((address, path, nodeHash));
                    if (storageNodesList.Count >= ArraySize)
                        break;
                }
            }
        }

        _hitShortPaths = shortPaths.ToArray();
        _hitLongPaths = longPaths.Count > 0 ? longPaths.ToArray() : shortPaths.ToArray();
        _hitStorageNodes = storageNodesList.ToArray();

        // --- Same-account arrays (hot-contract pattern) ---
        Address sameAddr = DeriveAddress(1);
        _sameAccountSlots = new (Address, UInt256)[ArraySize];
        for (int i = 0; i < ArraySize; i++)
            _sameAccountSlots[i] = (sameAddr, (UInt256)(ulong)(i + 1));

        Hash256 sameAddrHash = Keccak.Compute(sameAddr.Bytes);
        List<(Hash256 AddressHash, TreePath Path, Hash256 Hash)> sameAccountNodesList = [with(ArraySize)];
        foreach (FlatSnapshot snapshot in allSnapshots)
        {
            foreach ((Hash256 address, TreePath path, _, NodeRecord record) in snapshot.StorageNodes)
            {
                if (address == sameAddrHash)
                {
                    Hash256 nodeHash = Keccak.Compute(record.Rlp);
                    sameAccountNodesList.Add((address, path, nodeHash));
                    if (sameAccountNodesList.Count >= ArraySize)
                        break;
                }
            }

            if (sameAccountNodesList.Count >= ArraySize) break;
        }

        _sameAccountStorageNodes = sameAccountNodesList.ToArray();

        // --- Miss arrays ---
        _missAccounts = new Address[ArraySize];
        for (int i = 0; i < ArraySize; i++)
            _missAccounts[i] = DeriveAddress(totalAccountCount + 200_001 + i);

        _missSlots = new (Address, UInt256)[ArraySize];
        for (int i = 0; i < ArraySize; i++)
        {
            Address storageAddr = DeriveAddress((i % 20) + 1);
            UInt256 missSlot = (UInt256)(ulong)(maxSlotsPerStorageAccount + 100 + i);
            _missSlots[i] = (storageAddr, missSlot);
        }

        _missShortPaths = new TreePath[ArraySize];
        _missLongPaths = new TreePath[ArraySize];
        for (int i = 0; i < ArraySize; i++)
        {
            Address nonExistent = DeriveAddress(totalAccountCount + 300_001 + i);
            ValueHash256 addrHash = ValueKeccak.Compute(nonExistent.Bytes);
            TreePath shortPath = TreePath.FromPath(addrHash.Bytes);
            shortPath = shortPath.Truncate(15);
            _missShortPaths[i] = shortPath;
            _missLongPaths[i] = TreePath.FromPath(addrHash.Bytes);
        }

        _missStorageNodes = new (Hash256, TreePath)[ArraySize];
        for (int i = 0; i < ArraySize; i++)
        {
            Address nonStorageAddr = DeriveAddress(totalAccountCount + 400_001 + i);
            Hash256 addrHash = Keccak.Compute(nonStorageAddr.Bytes);
            _missStorageNodes[i] = (addrHash, TreePath.Empty);
        }

        // Full-length paths into the hot contract's storage trie that no slot has.
        Hash256 hotContractHash = Keccak.Compute(hotContract.Bytes);
        _missHotContractStorageNodes = new (Hash256, TreePath)[ArraySize];
        for (int i = 0; i < ArraySize; i++)
        {
            _missHotContractStorageNodes[i] = (hotContractHash, TreePath.FromPath(Keccak.Compute($"absent-slot-{i}").Bytes));
        }

        _index = 0;

        // Verify hit arrays are populated
        if (_hitAccounts.Length == 0)
            throw new InvalidOperationException("Hit accounts array is empty");
        if (_hitSlots.Length == 0)
            throw new InvalidOperationException("Hit slots array is empty");
        if (_hitShortPaths.Length == 0)
            throw new InvalidOperationException("No short state trie paths found (Length <= 15)");
        if (_hitStorageNodes.Length == 0)
            throw new InvalidOperationException(
                "No storage trie nodes found — storage tree commit may have failed");
        if (_sameAccountStorageNodes.Length == 0)
            throw new InvalidOperationException(
                "No same-account storage trie nodes found for hot-contract pattern benchmark");

        // Verify miss keys are actually absent
        if (_bundle.GetAccount(_missAccounts[0]) is not null)
            throw new InvalidOperationException(
                "Miss account should not be found in snapshot bundle");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _bundle.Dispose();
        _nodeRecordBuffer.Dispose();
    }

    [Benchmark]
    public Account GetAccount()
        => _bundle.GetAccount(_hitAccounts[_index++ % _hitAccounts.Length])!;

    [Benchmark]
    public UInt256? GetSlot()
    {
        (Address addr, UInt256 slot) = _hitSlots[_index++ % _hitSlots.Length];
        _bundle.GetSlot(addr, in slot, selfDestructStateIdx: -1, out UInt256? value);
        return value;
    }

    [Benchmark]
    public bool TryFindStateNodes_Short()
    {
        (TreePath path, Hash256 hash) = _hitShortPaths[_index++ % _hitShortPaths.Length];
        return _bundle.TryFindStateNodes(in path, hash, out _);
    }

    [Benchmark]
    public bool TryFindStateNodes_Long()
    {
        (TreePath path, Hash256 hash) = _hitLongPaths[_index++ % _hitLongPaths.Length];
        return _bundle.TryFindStateNodes(in path, hash, out _);
    }

    [Benchmark]
    public bool TryFindStorageNodes()
    {
        (Hash256 addrHash, TreePath path, Hash256 hash) =
            _hitStorageNodes[_index++ % _hitStorageNodes.Length];
        return _bundle.TryFindStorageNodes(addrHash, in path, hash, out _);
    }

    [Benchmark]
    public UInt256? GetSlot_SameAccount()
    {
        (Address addr, UInt256 slot) = _sameAccountSlots[_index++ % _sameAccountSlots.Length];
        _bundle.GetSlot(addr, in slot, selfDestructStateIdx: -1, out UInt256? value);
        return value;
    }

    [Benchmark]
    public bool TryFindStorageNodes_SameAccount()
    {
        (Hash256 addrHash, TreePath path, Hash256 hash) =
            _sameAccountStorageNodes[_index++ % _sameAccountStorageNodes.Length];
        return _bundle.TryFindStorageNodes(addrHash, in path, hash, out _);
    }

    [Benchmark]
    public Account GetAccount_Miss()
        => _bundle.GetAccount(_missAccounts[_index++ % _missAccounts.Length])!;

    [Benchmark]
    public UInt256? GetSlot_Miss()
    {
        (Address addr, UInt256 slot) = _missSlots[_index++ % _missSlots.Length];
        _bundle.GetSlot(addr, in slot, selfDestructStateIdx: -1, out UInt256? value);
        return value;
    }

    [Benchmark]
    public bool TryFindStateNodes_Short_Miss()
    {
        TreePath path = _missShortPaths[_index++ % _missShortPaths.Length];
        return _bundle.TryFindStateNodes(in path, Keccak.Zero, out _);
    }

    [Benchmark]
    public bool TryFindStateNodes_Long_Miss()
    {
        TreePath path = _missLongPaths[_index++ % _missLongPaths.Length];
        return _bundle.TryFindStateNodes(in path, Keccak.Zero, out _);
    }

    [Benchmark]
    public bool TryFindStorageNodes_Miss()
    {
        (Hash256 addrHash, TreePath path) =
            _missStorageNodes[_index++ % _missStorageNodes.Length];
        return _bundle.TryFindStorageNodes(addrHash, in path, Keccak.Zero, out _);
    }

    [Benchmark]
    public bool TryFindStorageNodes_HotContract_Miss()
    {
        (Hash256 addrHash, TreePath path) =
            _missHotContractStorageNodes[_index++ % _missHotContractStorageNodes.Length];
        return _bundle.TryFindStorageNodes(addrHash, in path, Keccak.Zero, out _);
    }
}
