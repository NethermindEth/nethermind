// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Cpu;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Healing;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Sync.Snap;

/// <summary>Heals the mixed flat state left by snap sync by rebuilding its trie and replaying BALs onto it.</summary>
public class FlatBalHealing(
    IBlockTree blockTree,
    IBlockAccessListStore balStore,
    TrieReassembler trieReassembler,
    IPersistence persistence,
    ITreeSyncStore store,
    [KeyFilter(DbNames.Code)] IDb codeDb,
    Lazy<ICodeRecovery> codeRecovery,
    ILogManager logManager) : IBalHealing
{
    private readonly ILogger _logger = logManager.GetClassLogger<FlatBalHealing>();

    // EIP-8298: hashes of adopted code the code database lacked when the chunk adopting it was applied.
    private readonly HashSet<ValueHash256> _missingCode = [];

    internal const int BalsChunkSize = 16;
    private const int MaxInitialCapacity = 1024;

    public bool IsAvailable => true;

    public Hash256? Reassemble(IReadOnlyCollection<Hash256> updatedStorages, CancellationToken token)
    {
        // A new healing run starts here; hashes from an abandoned run may no longer be referenced.
        _missingCode.Clear();
        Hash256? reassembledRoot = trieReassembler.TryReassemble(updatedStorages, token);
        if (reassembledRoot is null)
        {
            if (_logger.IsDebug) _logger.Debug("BAL healing cannot start - trie reassembly produced no root.");
            return null;
        }

        if (_logger.IsInfo) _logger.Info($"Trie reassembly produced base state root {reassembledRoot}.");
        return reassembledRoot;
    }

    public (bool BaseRootIntact, Hash256? Root) ApplyRange(Hash256 baseRoot, BlockHeader from, BlockHeader to, CancellationToken token)
    {
        if (_logger.IsInfo) _logger.Info($"Applying BALs for blocks {from.Number + 1}..{to.Number} on {baseRoot} to reach {to.StateRoot}.");

        int capacity = (int)Math.Min(to.Number.SaturatingSub(from.Number), MaxInitialCapacity);
        using ArrayPoolList<(ulong Number, Hash256 Hash)> toApply = new(capacity);

        if (!TryCollectBals(from, to, toApply, token))
            return (true, null);

        if (_logger.IsDebug) _logger.Debug($"All {toApply.Count} BALs present for blocks {from.Number + 1}..{to.Number}.");

        return ApplyBals(baseRoot, to, toApply.AsSpan(), token);
    }

    public void FinalizeSync(BlockHeader pivot) => store.FinalizeSync(pivot);

    /// <inheritdoc/>
    public async Task<bool> TryRecoverMissingCode(CancellationToken token)
    {
        foreach (ValueHash256 codeHash in _missingCode.ToArray())
        {
            if (!codeDb.KeyExists(codeHash.Bytes))
            {
                if (await codeRecovery.Value.Recover(codeHash, token) is not { } code) continue;
                codeDb.Set(codeHash.Bytes, code);
            }

            _missingCode.Remove(codeHash);
        }

        if (_missingCode.Count > 0 && _logger.IsDebug) _logger.Debug($"BAL healing: {_missingCode.Count} adopted bytecodes still missing, retrying.");
        return _missingCode.Count == 0;
    }

    private bool TryCollectBals(BlockHeader from, BlockHeader to, ArrayPoolList<(ulong Number, Hash256 Hash)> toApply, CancellationToken token)
    {
        for (ulong number = from.Number + 1; number <= to.Number; number++)
        {
            token.ThrowIfCancellationRequested();

            BlockHeader? header = blockTree.FindHeader(number);
            if (header?.Hash is null)
            {
                if (_logger.IsInfo) _logger.Info($"Header missing for block {number}");
                return false;
            }

            if (!balStore.Exists(number, header.Hash))
            {
                if (_logger.IsInfo) _logger.Info($"BAL missing for block {number} ({header.Hash})");
                return false;
            }

            toApply.Add((number, header.Hash));
        }

        return true;
    }

    private (bool BaseRootIntact, Hash256? Root) ApplyBals(Hash256 baseRoot, BlockHeader to, ReadOnlySpan<(ulong Number, Hash256 Hash)> toApply, CancellationToken token)
    {
        Hash256 currentRoot = baseRoot;

        int cursor = 0;
        while (cursor < toApply.Length)
        {
            token.ThrowIfCancellationRequested();

            int chunkSize = Math.Min(BalsChunkSize, toApply.Length - cursor);
            ReadOnlySpan<(ulong Number, Hash256 Hash)> chunk = toApply.Slice(cursor, chunkSize);
            Hash256? nextRoot = ApplyChunk(currentRoot, chunk, token);
            // A chunk fails before it writes anything, so until the first one commits the state is still at
            // baseRoot and the range can be applied again.
            if (nextRoot is null) return (cursor == 0, null);
            currentRoot = nextRoot;
            cursor += chunkSize;
            Metrics.BalHealingBalsApplied += chunkSize;

            float progress = (float)cursor / toApply.Length;
            if (_logger.IsInfo) _logger.Info($"BAL healing: applying BALs ({progress,8:P2}) {Progress.GetMeter(progress, 1)} block {chunk[^1].Number}");
        }

        // BALs are validated against their header's BAL hash before being stored, so a mismatch here is never
        // bad peer data: either the base state and the applied range disagree (a reorg moved the canonical
        // chain under the pivots) or the apply logic is wrong.
        if (currentRoot != to.StateRoot)
        {
            if (_logger.IsError) _logger.Error($"BAL apply of {toApply.Length} blocks up to {to.Number} produced {currentRoot}, expected {to.StateRoot}.");
            return (false, null);
        }

        if (_logger.IsDebug) _logger.Debug($"BAL apply reached target state root {currentRoot}.");
        return (false, currentRoot);
    }

    [SkipLocalsInit]
    private Hash256? ApplyChunk(Hash256 baseRoot, ReadOnlySpan<(ulong Number, Hash256 Hash)> chunk, CancellationToken token)
    {
        ReadOnlyBlockAccessList[] bals = new ReadOnlyBlockAccessList[chunk.Length];
        for (int i = 0; i < chunk.Length; i++)
        {
            token.ThrowIfCancellationRequested();

            (ulong number, Hash256 hash) = chunk[i];
            ReadOnlyBlockAccessList? bal = balStore.Get(number, hash);
            if (bal is null)
            {
                LogDisappearedBal(number, hash);
                return null;
            }

            bals[i] = bal;
        }

        Dictionary<AddressAsKey, Account?> preAccounts = [];
        using ArrayPoolListRef<Address> uniqueAddresses = new(MaxInitialCapacity);
        for (int i = 0; i < bals.Length; i++)
        {
            ReadOnlySpan<ReadOnlyAccountChanges> accountChanges = bals[i].AccountChanges.AsSpan();
            for (int j = 0; j < accountChanges.Length; j++)
            {
                ReadOnlyAccountChanges changes = accountChanges[j];
                if (changes.HasStateChanges && preAccounts.TryAdd(changes.Address, null))
                {
                    uniqueAddresses.Add(changes.Address);
                }
            }
        }

        return uniqueAddresses.Count == 0
            ? baseRoot
            : ApplyChunkChanges(baseRoot, bals, uniqueAddresses.AsSpan(), preAccounts, token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LogDisappearedBal(ulong number, Hash256 hash)
    {
        if (_logger.IsWarn) _logger.Warn($"BAL for block {number} ({hash}) disappeared after being collected for healing.");
    }

    [SkipLocalsInit]
    private Hash256 ApplyChunkChanges(
        Hash256 baseRoot,
        ReadOnlyBlockAccessList[] bals,
        Span<Address> uniqueAddresses,
        Dictionary<AddressAsKey, Account?> preAccounts,
        CancellationToken token)
    {
        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        using IPersistence.IPersistenceReader reader = persistence.CreateReader(ReaderFlags.Sync);

        ReadPreChunkAccounts(reader, uniqueAddresses, preAccounts, token);

        BlockAccessListDelta deltas = new();
        Func<Address, Account?> getAccount = address => preAccounts[address];
        for (int i = 0; i < bals.Length; i++)
        {
            deltas.Add(bals[i], getAccount);
        }

        // Not cancellable from here on: the batch commits as it goes, so a cancellation would leave part of the chunk written.
        Dictionary<AddressAsKey, Account?> dirtyAccounts = [with(deltas.Accounts.Count)];
        using ArrayPoolList<StorageWork> storageJobs = new(deltas.Accounts.Count);
        try
        {
            foreach (KeyValuePair<AddressAsKey, BlockAccessListDelta.AccountDelta> kv in deltas.Accounts)
            {
                AddressAsKey key = kv.Key;
                BlockAccessListDelta.AccountDelta delta = kv.Value;
                dirtyAccounts[key] = delta.Account;
                if (delta.Account is { } account && delta.Slots is { Count: > 0 } slots)
                {
                    Address address = key.Value;
                    storageJobs.Add(new StorageWork(
                        key,
                        address,
                        address.ToAccountPath,
                        account,
                        (Dictionary<UInt256, UInt256>)slots,
                        [with(slots.Count * 2)]));
                }
            }

            if (storageJobs.Count > 0)
            {
                UpdateStorageTries(reader, storageJobs, dirtyAccounts);
            }

            using IPersistence.IWriteBatch batch = persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            try
            {
                StateTree stateTree = new(new PersistenceTrieStoreAdapter(reader, batch, enableDoubleWriteCheck: false), logManager)
                {
                    RootHash = baseRoot
                };
                stateTree.WriteAccounts(dirtyAccounts);
                stateTree.UpdateRootHash();

                HashSet<ValueHash256>? handledCodes = null;
                foreach (KeyValuePair<AddressAsKey, BlockAccessListDelta.AccountDelta> kv in deltas.Accounts)
                {
                    AddressAsKey key = kv.Key;
                    BlockAccessListDelta.AccountDelta delta = kv.Value;
                    Address address = key.Value;

                    if (delta.Code is { } codeChange && (handledCodes ??= []).Add(codeChange.CodeHash))
                    {
                        // Adopted code not deposited in the chunk predates it, but snap may not have fetched it: its source
                        // can have replaced its own code before being downloaded. A miss is recovered before the sync finalizes.
                        if (deltas.TryGetCode(codeChange, out byte[]? code))
                            codeDb.Set(codeChange.CodeHash.Bytes, code);
                        else if (!codeDb.KeyExists(codeChange.CodeHash.Bytes))
                            _missingCode.Add(codeChange.CodeHash);
                    }

                    // SelfDestruct scans the pre-batch snapshot; wipe before writing any revived account's slots.
                    if (delta.WipesStorage || delta.Account is null) batch.SelfDestruct(address);
                    batch.SetAccount(address, dirtyAccounts[key]);
                }

                foreach (StorageWork job in storageJobs.AsSpan())
                {
                    foreach (KeyValuePair<UInt256, UInt256> slotKv in job.Slots)
                    {
                        UInt256 word = slotKv.Value;
                        batch.SetStorage(job.Address, slotKv.Key, word.IsZero ? null : word);
                    }

                    foreach ((TreePath path, CappedArray<byte> rlp) in job.StagedNodes.AsSpan())
                    {
                        batch.SetStorageTrieNode(in job.AddressHash, in path, rlp.AsSpan());
                    }
                }

                stateTree.Commit(false, WriteFlags.DisableWAL);
                return stateTree.RootHash;
            }
            catch
            {
                batch.Abort();
                throw;
            }
        }
        finally
        {
            foreach (StorageWork job in storageJobs.AsSpan())
            {
                job.StagedNodes.Dispose();
            }
        }
    }

    private const int MinParallelAccounts = 4;
    private const int MinWritesToHashInParallel = 64;

    [InlineArray(BasePersistence.PrefetchSamples)]
    private struct AccountSamples
    {
        private Address _element0;
    }

    [SkipLocalsInit]
    private static void ReadPreChunkAccounts(
        IPersistence.IPersistenceReader reader,
        Span<Address> uniqueAddresses,
        Dictionary<AddressAsKey, Account?> preAccounts,
        CancellationToken token)
    {
        int count = uniqueAddresses.Length;
        using ArrayPoolList<(Address Address, Account? Account)> fetched = new(count, count);
        Span<(Address Address, Account? Account)> fetchedSpan = fetched.AsSpan();
        for (int i = 0; i < count; i++)
        {
            fetchedSpan[i] = (uniqueAddresses[i], null);
        }

        if (reader is IPersistence.IPrefetchingReader { SupportsPrefetch: true } prefetcher)
        {
            AccountSamples samples = default;
            Span<Address> sampleSpan = samples;
            sampleSpan = sampleSpan[..BasePersistence.FillSamples<Address>(uniqueAddresses, sampleSpan)];
            IPersistence.PrefetchColumns columns = prefetcher.PlanPrefetch(sampleSpan, default);
            if ((columns & IPersistence.PrefetchColumns.Accounts) != 0)
            {
                prefetcher.Prefetch(columns, uniqueAddresses, default, token);
            }
        }

        if (count < MinParallelAccounts || RuntimeInformation.IsSingleProcessor)
        {
            for (int i = 0; i < fetchedSpan.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Address address = fetchedSpan[i].Address;
                fetchedSpan[i] = (address, reader.GetAccount(address));
            }
        }
        else
        {
            ParallelOptions options = new()
            {
                MaxDegreeOfParallelism = RuntimeInformation.ProcessorCount,
                CancellationToken = token,
            };
            ParallelUnbalancedWork.For(0, count, options,
                (Reader: reader, Fetched: fetched.AsMemory()),
                static (i, state) =>
                {
                    ref (Address Address, Account? Account) entry = ref state.Fetched.Span[i];
                    entry.Account = state.Reader.GetAccount(entry.Address);
                    return state;
                });
        }

        foreach ((Address address, Account? account) in fetched.AsSpan())
        {
            preAccounts[address] = account;
        }
    }

    [SkipLocalsInit]
    private void UpdateStorageTries(
        IPersistence.IPersistenceReader reader,
        ArrayPoolList<StorageWork> storageJobs,
        Dictionary<AddressAsKey, Account?> dirtyAccounts)
    {
        int count = storageJobs.Count;
        if (count >= 2)
        {
            storageJobs.AsSpan().Sort(static (a, b) => b.Slots.Count.CompareTo(a.Slots.Count));
        }

        BasePersistence.IOwnedTrieRlpReader? ownedReader = PersistenceTrieStoreAdapter.UnwrapOwnedReader(reader);
        ILogManager storageLogManager = _logger.IsTrace ? logManager : NullLogManager.Instance;
        using ArrayPoolList<Account> updatedAccounts = new(count, count);
        if (count == 1 || RuntimeInformation.IsSingleProcessor)
        {
            Span<StorageWork> jobs = storageJobs.AsSpan();
            Span<Account> updated = updatedAccounts.AsSpan();
            for (int i = 0; i < jobs.Length; i++)
            {
                updated[i] = ApplyStorageWork(reader, ownedReader, storageLogManager, in jobs[i]);
            }
        }
        else
        {
            ParallelUnbalancedWork.For(0, count, RuntimeInformation.ParallelOptionsLogicalCores,
                (Reader: reader, OwnedReader: ownedReader, LogManager: storageLogManager, Jobs: storageJobs.AsMemory(), Updated: updatedAccounts.AsMemory()),
                static (i, state) =>
                {
                    state.Updated.Span[i] = ApplyStorageWork(state.Reader, state.OwnedReader, state.LogManager, in state.Jobs.Span[i]);
                    return state;
                });
        }

        ReadOnlySpan<StorageWork> completedJobs = storageJobs.AsSpan();
        ReadOnlySpan<Account> completedAccounts = updatedAccounts.AsSpan();
        for (int i = 0; i < count; i++)
        {
            dirtyAccounts[completedJobs[i].Key] = completedAccounts[i];
        }
    }

    [SkipLocalsInit]
    private static Account ApplyStorageWork(
        IPersistence.IPersistenceReader reader,
        BasePersistence.IOwnedTrieRlpReader? ownedReader,
        ILogManager logManager,
        in StorageWork job)
    {
        StorageTree storage = new(
            new StagingStorageTrieStoreAdapter(reader, ownedReader, in job.AddressHash, job.StagedNodes),
            job.Account.StorageRoot,
            logManager);

        Dictionary<UInt256, UInt256> slots = job.Slots;
        if (slots.Count <= TrieStoreScopeProvider.StorageTreeBulkWriteBatch.MIN_ENTRIES_TO_BATCH)
        {
            Unsafe.SkipInit(out EvmWord word);
            foreach (KeyValuePair<UInt256, UInt256> kv in slots)
            {
                bool isZero = kv.Value.IsZero;
                ReadOnlySpan<byte> encoded = isZero ? StorageTree.ZeroBytes : kv.Value.ToMinimalBigEndian(ref word);
                storage.Set(kv.Key, encoded, isZero);
            }
        }
        else
        {
            using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = BuildStorageEntries(slots);
            storage.BulkSet(entries);
            if (slots.Count > MinWritesToHashInParallel)
            {
                storage.UpdateRootHash(canBeParallel: true);
            }
        }

        storage.Commit(false, WriteFlags.DisableWAL);
        return job.Account.WithChangedStorageRoot(storage.RootHash);
    }

    [SkipLocalsInit]
    private static ArrayPoolListRef<PatriciaTree.BulkSetEntry> BuildStorageEntries(Dictionary<UInt256, UInt256> slots)
    {
        int count = slots.Count;
        ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(count, count);
        Span<PatriciaTree.BulkSetEntry> span = entries.AsSpan();
        Unsafe.SkipInit(out EvmWord word);
        Unsafe.SkipInit(out KeyHashBatch hashBatch);
        hashBatch.Initialize(Hash256.Size);
        ValueHash256 key = default;
        bool useBatchHash = KeccakHash.MaxBatchWidth != 0;
        int index = 0;

        foreach (KeyValuePair<UInt256, UInt256> kv in slots)
        {
            bool isZero = kv.Value.IsZero;
            ReadOnlySpan<byte> encoded = isZero ? StorageTree.ZeroBytes : kv.Value.ToMinimalBigEndian(ref word);
            if (useBatchHash)
            {
                if (!StorageTree.TryGetCachedKey(kv.Key, out key, out ValueHash256 preimage))
                {
                    span[index] = StorageTree.CreateBulkSetEntry(default, encoded, isZero);
                    hashBatch.AddMissing(preimage.BytesAsSpan, index++);
                    if (hashBatch.IsFull) hashBatch.Flush(span);
                    continue;
                }
            }
            else
            {
                StorageTree.ComputeKeyWithLookup(kv.Key, ref key);
            }

            span[index++] = StorageTree.CreateBulkSetEntry(in key, encoded, isZero);
        }

        hashBatch.Flush(span);
        return entries;
    }

    private readonly struct StorageWork(
        AddressAsKey key,
        Address address,
        in ValueHash256 addressHash,
        Account account,
        Dictionary<UInt256, UInt256> slots,
        ArrayPoolList<(TreePath Path, CappedArray<byte> Rlp)> stagedNodes)
    {
        public readonly AddressAsKey Key = key;
        public readonly Address Address = address;
        public readonly ValueHash256 AddressHash = addressHash;
        public readonly Account Account = account;
        public readonly Dictionary<UInt256, UInt256> Slots = slots;
        public readonly ArrayPoolList<(TreePath Path, CappedArray<byte> Rlp)> StagedNodes = stagedNodes;
    }
}
