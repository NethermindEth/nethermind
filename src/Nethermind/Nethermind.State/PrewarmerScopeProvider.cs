// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Metric;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using ICodeCache = Nethermind.Evm.ICodeCache;

namespace Nethermind.State;

internal class PrewarmerGetTimeLabels(bool isPrewarmer)
{
    public static PrewarmerGetTimeLabels Prewarmer { get; } = new(true);
    public static PrewarmerGetTimeLabels NonPrewarmer { get; } = new(false);

    public PrewarmerGetTimeLabel Commit { get; } = new("commit", isPrewarmer);
    public PrewarmerGetTimeLabel WriteBatchToScopeDisposeTime { get; } = new("write_batch_to_dispose", isPrewarmer);
    public PrewarmerGetTimeLabel UpdateRootHash { get; } = new("update_root_hash", isPrewarmer);
    public PrewarmerGetTimeLabel AddressHit { get; } = new("address_hit", isPrewarmer);
    public PrewarmerGetTimeLabel AddressMiss { get; } = new("address_miss", isPrewarmer);
    public PrewarmerGetTimeLabel SlotGetHit { get; } = new("slot_get_hit", isPrewarmer);
    public PrewarmerGetTimeLabel SlotGetMiss { get; } = new("slot_get_miss", isPrewarmer);
    public PrewarmerGetTimeLabel WriteBatchLifetime { get; } = new("write_batch_lifetime", isPrewarmer);
}

/// <summary>
/// Decorates a scope provider with the shared <see cref="PreBlockCaches"/>. A miss always backfills. When the
/// consumer commits a block, the world state writes the block's final values back into the account and storage
/// caches, so they carry over to the next block; the driver (<c>BlockCachePreWarmer</c>) keeps or clears them
/// before any populator writes.
/// </summary>
/// <param name="prewarmerState">
/// Carries the shared caches and <see cref="IPrewarmerState.IsPrewarmer"/>. On a cache hit a consumer seeds the
/// scope-local cache via <c>HintGet</c> (for its later commit); a populator does not. A consumer scope registers
/// itself as the block's <see cref="PreBlockCaches.MainScope"/>; a populator pushes trie warm-up hints into it.
/// </param>
/// <param name="codeCache">Code it holds is not read ahead from a block access list, as execution needs no read for it.</param>
/// <param name="prefetchCode">Whether a consumer scope reads the code a block access list names ahead of execution.</param>
public class PrewarmerScopeProvider(
    IWorldStateScopeProvider baseProvider,
    IPrewarmerState prewarmerState,
    ILogManager logManager,
    ICodeCache? codeCache = null,
    bool prefetchCode = false
) : IWorldStateScopeProvider
{
    private readonly PreBlockCaches preBlockCaches = prewarmerState.Caches;
    private readonly bool isPrewarmer = prewarmerState.IsPrewarmer;
    private readonly CommittedStorageWrites? committedWrites = prewarmerState.CommittedWrites;
    private readonly ILogger logger = logManager.GetClassLogger<PrewarmerScopeProvider>();

    public bool HasRoot(BlockHeader? baseBlock) => baseProvider.HasRoot(baseBlock);

    public bool HasStateForTargetBlock(BlockHeader targetBlock) => baseProvider.HasStateForTargetBlock(targetBlock);

    public bool TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        if (!baseProvider.TryBeginScopeAtTarget(targetBlock, metrics, out IWorldStateScopeProvider.IScope? baseScope))
        {
            scope = null;
            return false;
        }

        scope = WrapScope(baseScope, metrics, baseScope.RootHash);
        return true;
    }

    public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        if (!baseProvider.TryBeginScope(baseBlock, metrics, out IWorldStateScopeProvider.IScope? baseScope))
        {
            scope = null;
            return false;
        }

        scope = WrapScope(baseScope, metrics, baseBlock?.StateRoot);
        return true;
    }

    private IWorldStateScopeProvider.IScope WrapScope(IWorldStateScopeProvider.IScope scope, LocalMetrics metrics, Hash256? stateRoot)
    {
        if (!isPrewarmer)
        {
            try
            {
                // Opening stops any speculative session, so the check below and the scope's reads see no other writer.
                preBlockCaches.BeginConsumerScope();
                preBlockCaches.MainScope = scope;
                // The consumer reads the state at the opened root through the caches, which may still describe another state.
                preBlockCaches.EnsureNotStaleFor(stateRoot, logger);
            }
            catch
            {
                preBlockCaches.MainScope = null;
                try
                {
                    scope.Dispose();
                }
                finally
                {
                    preBlockCaches.EndConsumerScope();
                }
                throw;
            }
        }
        PreBlockCaches.StorageReadCapture? storageReadCapture = isPrewarmer ? preBlockCaches.CurrentStorageReadCapture : null;
        StorageReadReservations? storageReadReservations = isPrewarmer
            ? StorageReadReservations.For(preBlockCaches.StorageCache)
            : null;
        return new ScopeWrapper(scope, preBlockCaches, logManager, isPrewarmer, storageReadCapture, storageReadReservations, metrics, stateRoot, codeCache, prefetchCode, committedWrites);
    }

    private sealed class ScopeWrapper(
        IWorldStateScopeProvider.IScope baseScope,
        PreBlockCaches preBlockCaches,
        ILogManager logManager,
        bool isPrewarmer,
        PreBlockCaches.StorageReadCapture? storageReadCapture,
        StorageReadReservations? storageReadReservations,
        LocalMetrics metrics,
        Hash256? baseStateRoot,
        ICodeCache? codeCache,
        bool prefetchCode,
        CommittedStorageWrites? committedWrites) : IWorldStateScopeProvider.IScope
    {
        private readonly IWorldStateScopeProvider.IScope baseScope = baseScope;
        public bool StorageRootsAreAuthoritative => baseScope.StorageRootsAreAuthoritative;
        private readonly PreBlockCaches preBlockCaches = preBlockCaches;
        private readonly SeqlockCache<AddressAsKey, Account> preBlockCache = preBlockCaches.StateCache;
        private readonly SeqlockCache<StorageCell, UInt256> storageCache = preBlockCaches.StorageCache;
        private readonly bool isPrewarmer = isPrewarmer;
        private readonly StorageReadReservations? storageReadReservations = storageReadReservations;
        private readonly IWorldStateScopeProvider.IScope? mainScope = isPrewarmer ? preBlockCaches.MainScope : null;
        private readonly LocalMetrics _metrics = metrics;
        private readonly IMetricObserver _metricObserver = Metrics.PrewarmerGetTime;
        private readonly bool _measureMetric = Metrics.DetailedMetricsEnabled;
        private readonly PrewarmerGetTimeLabels _labels = isPrewarmer ? PrewarmerGetTimeLabels.Prewarmer : PrewarmerGetTimeLabels.NonPrewarmer;
        private readonly ILogger _logger = logManager.GetClassLogger<ScopeWrapper>();
        private long _writeBatchTime = 0;
        // Root of the state the next commit starts from: the base block's, then each committed root in turn.
        private Hash256? _committedStateRoot = baseStateRoot;
        // Set once the block's state came from a BAL, holding its final values for the write-back. The caches still
        // describe the pre-block state the parallel workers read, so this scope must neither read nor backfill them
        // until the write-back moves them forward.
        private ArrayPoolList<AppliedAccount>? _appliedBalAccounts;
        private readonly PrefetchedCodeDb _codeDb = new(baseScope.CodeDb, preBlockCaches);

        public void Dispose()
        {
            _appliedBalAccounts?.Dispose();
            _appliedBalAccounts = null;
            if (isPrewarmer)
            {
                ObserveWriteBatchToDispose();
                baseScope.Dispose();
                return;
            }

            // Unregister before teardown so no new warm hints target a disposing scope.
            preBlockCaches.MainScope = null;
            // The block is over: code no one took is dropped, and queued code is not read.
            preBlockCaches.CodePrefetcher?.Stop();
            try
            {
                ObserveWriteBatchToDispose();
                baseScope.Dispose();
            }
            finally
            {
                preBlockCaches.CodePrefetcher = null;
                // Only now are the scope's background readers (HintBal) drained, so only now may a session take over the caches.
                int stillOpen = preBlockCaches.EndConsumerScope();
                Debug.Assert(stillOpen >= 0, "a consumer scope was closed more often than it was opened");
            }
        }

        private void ObserveWriteBatchToDispose()
        {
            if (_measureMetric && _writeBatchTime != 0)
            {
                _metricObserver.Observe(Stopwatch.GetTimestamp() - _writeBatchTime, _labels.WriteBatchToScopeDisposeTime);
            }
        }

        public IWorldStateScopeProvider.ICodeDb CodeDb => _codeDb;

        public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address)
        {
            IWorldStateScopeProvider.IStorageTree baseTree = baseScope.CreateStorageTree(address);
            if (_appliedBalAccounts is not null) return baseTree;
            // Asked once per tree: a tree serves one block, and the set only changes in a write-back between blocks.
            bool bypassCache = preBlockCaches.BypassesStorageCache(address);
            return storageReadCapture is not null
                ? new CapturingStorageTreeWrapper(baseTree, storageReadCapture, storageCache, address, bypassCache)
                : new StorageTreeWrapper(baseTree, preBlockCaches, address, isPrewarmer, storageReadReservations, _metrics, bypassCache, committedWrites);
        }

        public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum)
        {
            if (!_measureMetric)
            {
                return baseScope.StartWriteBatch(estimatedAccountNum);
            }

            _writeBatchTime = Stopwatch.GetTimestamp();
            long sw = Stopwatch.GetTimestamp();
            return new WriteBatchLifetimeMeasurer(
                baseScope.StartWriteBatch(estimatedAccountNum),
                _metricObserver,
                sw,
                isPrewarmer);
        }

        public void Commit(ulong blockNumber)
        {
            if (!_measureMetric)
            {
                baseScope.Commit(blockNumber);
                return;
            }

            long sw = Stopwatch.GetTimestamp();
            baseScope.Commit(blockNumber);
            _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.Commit);
        }

        // Only the consumer's commits become state, and they are what the caches must reflect for the next block.
        public void WriteBackCommittedState(Func<IWorldStateScopeProvider.IBlockChangeSnapshot> takeSnapshot)
        {
            ArrayPoolList<AppliedAccount>? appliedBalAccounts = _appliedBalAccounts;
            _appliedBalAccounts = null;
            bool handedOver = false;
            try
            {
                if (isPrewarmer) return;

                Hash256 stateRoot = baseScope.RootHash;
                // An unchanged root means the block changed nothing, or the scope computes no roots (a trieless one) and its
                // committed values would be tagged with the pre-block root: either way there is nothing to bring forward.
                if (stateRoot == _committedStateRoot) return;

                Hash256? baseStateRoot = _committedStateRoot;
                _committedStateRoot = stateRoot;
                if (appliedBalAccounts is not null)
                {
                    // The world state never saw the BAL's writes, so its snapshot is preceded by the BAL's final values.
                    Func<IWorldStateScopeProvider.IBlockChangeSnapshot> takeWorldStateSnapshot = takeSnapshot;
                    takeSnapshot = () =>
                    {
                        IWorldStateScopeProvider.IBlockChangeSnapshot worldStateSnapshot = takeWorldStateSnapshot();
                        handedOver = true;
                        return new AppliedBalChangeSnapshot(appliedBalAccounts, worldStateSnapshot);
                    };
                }

                preBlockCaches.WriteBackInBackground(baseStateRoot, stateRoot, takeSnapshot, _logger);
            }
            finally
            {
                if (!handedOver) appliedBalAccounts?.Dispose();
            }
        }

        public Hash256 RootHash => baseScope.RootHash;

        public void UpdateRootHash()
        {
            if (!_measureMetric)
            {
                baseScope.UpdateRootHash();
                return;
            }

            long sw = Stopwatch.GetTimestamp();
            baseScope.UpdateRootHash();
            _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.UpdateRootHash);
        }

        public Account? Get(Address address)
        {
            if (_appliedBalAccounts is not null) return baseScope.Get(address);

            AddressAsKey addressAsKey = address;
            long sw = _measureMetric ? Stopwatch.GetTimestamp() : 0;
            if (preBlockCache.TryGetValue(in addressAsKey, out Account? account))
            {
                if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.AddressHit);
                // Consumers seed the scope-local cache on a hit for their later commit; populators don't.
                // Pre-block counters are consumer-only: populators miss by design while filling the cache,
                // so counting their probes would drag the exported coverage ratio below the true value.
                if (!isPrewarmer)
                {
                    baseScope.HintGet(address, account);
                    _metrics.IncrementPreBlockAccountHits();
                }

                _metrics.IncrementStateTreeCacheHits();
            }
            else
            {
                if (!isPrewarmer) preBlockCaches.ReportConsumerColdRead();
                account = GetFromBaseTree(in addressAsKey);
                // Backfill so other readers reuse this resolve; SeqlockCache.Set is safe under concurrent writers.
                preBlockCache.Set(in addressAsKey, account);
                if (!isPrewarmer) _metrics.IncrementPreBlockAccountMisses();
                if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.AddressMiss);
            }
            return account;
        }

        public void HintGet(Address address, Account? account) => baseScope.HintGet(address, account);

        public bool SupportsPrefetch => baseScope.SupportsPrefetch;

        /// <summary>Forwards only keys the pre-block caches do not hold: a cached key is never read from persistence.</summary>
        /// <remarks>
        /// Unlike the warm hints below, a capturing scope forwards a prefetch too: its keys are named by the block's own
        /// transactions, never derived from placeholder values.
        /// </remarks>
        public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken)
        {
            // Compacted in place: cached keys are dropped without copying the others.
            int keptAccounts = 0;
            foreach (Address address in accounts)
            {
                AddressAsKey key = address;
                if (!preBlockCache.TryGetValue(in key, out _)) accounts[keptAccounts++] = address;
            }

            int keptSlots = 0;
            foreach (StorageCell cell in slots)
            {
                if (!storageCache.TryGetValue(in cell, out _)) slots[keptSlots++] = cell;
            }

            if (keptAccounts != 0 || keptSlots != 0) baseScope.Prefetch(accounts[..keptAccounts], slots[..keptSlots], cancellationToken);
        }

        // Populator hints target the block's consumer scope (whose commit walks the hinted paths);
        // consumer hints go straight to the backend. Capturing (discovery) scopes execute on placeholder
        // values, so their hinted addresses and slots can be fictitious — never forward them.
        public void HintWarmAccount(Address address)
        {
            if (storageReadCapture is not null) return;
            (isPrewarmer ? mainScope : baseScope)?.HintWarmAccount(address);
        }

        public void HintWarmSlot(Address address, in UInt256 index)
        {
            if (storageReadCapture is not null) return;
            (isPrewarmer ? mainScope : baseScope)?.HintWarmSlot(address, in index);
        }

        public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null)
        {
            bool writesOnly = sink is IBalHintOptions { WritesOnly: true };
            CodePrefetcher? code = null;
            if (!writesOnly && prefetchCode && !isPrewarmer)
            {
                // The block's parent readers take from it too, so it is shared through the caches.
                code = new CodePrefetcher(baseScope.CodeDb, codeCache, logManager: logManager);
                preBlockCaches.CodePrefetcher?.Stop();
                preBlockCaches.CodePrefetcher = code;
            }

            if (sink is null or ParallelApplyHint || ReferenceEquals(sink, WritesOnlyBalReaderSink.Instance))
            {
                sink = new CacheSink(preBlockCaches, preBlockCache, storageCache, code, writesOnly, (sink as ParallelApplyHint)?.AccountsReady);
            }

            return baseScope.HintBal(bal, sink);
        }

        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken)
        {
            ArrayPoolList<AppliedAccount> accounts = [with(bal.AccountChanges.Count)];
            try
            {
                foreach (ReadOnlyAccountChanges accountChanges in bal.AccountChanges)
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    if (!accountChanges.HasStateChanges) continue;

                    // The caches still hold the pre-block state the apply reads, so they spare it the backend reads. An
                    // account committed before the apply was already hinted with its committed value, which this cannot replace.
                    AddressAsKey key = accountChanges.Address;
                    bool cached = preBlockCache.TryGetValue(in key, out Account? preBlockAccount);
                    if (cached) baseScope.HintGet(accountChanges.Address, preBlockAccount);

                    // Whether a removal took storage along is known only when cached.
                    bool mayRemoveStorage = !cached || preBlockAccount is { HasStorage: true } || !baseScope.StorageRootsAreAuthoritative;
                    // A revived account keeps only the slots written after its removal; the scope's own read keeps this exact.
                    BalAccountDelta? revival = BalAccountDelta.CanEmpty(accountChanges)
                        && BalAccountDelta.Compute(baseScope.Get(accountChanges.Address), accountChanges) is { WipesStorage: true, Account: not null } delta
                        ? delta
                        : null;
                    accounts.Add(new AppliedAccount(accountChanges, mayRemoveStorage, revival));
                }

                baseScope.ApplyBal(bal, cancellationToken);

                // Read here, alongside the transactions, rather than on the commit path.
                foreach (ref AppliedAccount appliedAccount in accounts.AsSpan())
                {
                    appliedAccount.Account = baseScope.Get(appliedAccount.Changes.Address);
                }
            }
            catch
            {
                accounts.Dispose();
                throw;
            }

            _appliedBalAccounts?.Dispose();
            _appliedBalAccounts = accounts;
        }

        private sealed class CacheSink(
            PreBlockCaches caches,
            SeqlockCache<AddressAsKey, Account> stateCache,
            SeqlockCache<StorageCell, UInt256> storageCache,
            CodePrefetcher? code,
            bool writesOnly,
            TaskCompletionSource? accountsReady
        ) : IWorldStateScopeProvider.IAsyncBalReaderSink, IBalHintOptions
        {
            public bool WritesOnly => writesOnly;
            public TaskCompletionSource? AccountsReady => accountsReady;

            public void OnAccountRead(Address address, Account? account)
            {
                AddressAsKey key = address;
                stateCache.Set(in key, account);
                if (account is { HasCode: true }) code?.Enqueue(account.CodeHash.ValueHash256);
            }

            public void OnStorageRead(in StorageCell storageCell, in UInt256 value)
            {
                // A wiped contract's slots are never read from the cache, so caching one would only take room.
                if (caches.BypassesStorageCache(storageCell.Address)) return;
                storageCache.Set(in storageCell, in value);
            }

            public bool StillNeeded(Address address, out Account? account)
            {
                AddressAsKey key = address;
                if (!stateCache.TryGetValue(in key, out account)) return true;

                // A cached account is never read, so its code is queued here instead.
                if (account is { HasCode: true }) code?.Enqueue(account.CodeHash.ValueHash256);
                return false;
            }

            // A cached slot of a wiped contract may be stale, so it does not count as already read.
            public bool StillNeeded(in StorageCell storageCell)
                => caches.BypassesStorageCache(storageCell.Address) || !storageCache.TryGetValue(in storageCell, out _);
        }

        private Account? GetFromBaseTree(in AddressAsKey address) => baseScope.Get(address);
    }

    /// <summary>An account a BAL changed, with its final value once applied.</summary>
    private struct AppliedAccount(ReadOnlyAccountChanges changes, bool mayRemoveStorage, BalAccountDelta? revival)
    {
        public readonly ReadOnlyAccountChanges Changes = changes;
        public readonly bool MayRemoveStorage = mayRemoveStorage;
        /// <summary>Set when the BAL removed the account and then recreated it, wiping its earlier storage.</summary>
        public readonly BalAccountDelta? Revival = revival;
        public Account? Account;
    }

    /// <inheritdoc cref="IWorldStateScopeProvider.IBlockChangeSnapshot"/>
    private sealed class AppliedBalChangeSnapshot(
        ArrayPoolList<AppliedAccount> accounts,
        IWorldStateScopeProvider.IBlockChangeSnapshot worldStateChanges) : IWorldStateScopeProvider.IBlockChangeSnapshot
    {
        public void WriteTo(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch)
        {
            foreach (AppliedAccount appliedAccount in accounts.AsSpan())
            {
                ReadOnlyAccountChanges changes = appliedAccount.Changes;
                Account? account = appliedAccount.Account;
                writeBatch.Set(changes.Address, account);
                if (!writeBatch.AcceptsStorageWrites) continue;

                if (account is null)
                {
                    if (!appliedAccount.MayRemoveStorage) continue;

                    using IWorldStateScopeProvider.IStorageWriteBatch clearBatch = writeBatch.CreateStorageWriteBatch(changes.Address, 0);
                    clearBatch.Clear();
                    continue;
                }

                if (appliedAccount.Revival is { } revival)
                {
                    using IWorldStateScopeProvider.IStorageWriteBatch revivedBatch = writeBatch.CreateStorageWriteBatch(changes.Address, changes.StorageChanges.Length);
                    revivedBatch.Clear();
                    foreach (ReadOnlySlotChanges slotChanges in changes.StorageChanges)
                    {
                        if (revival.TryGetFinalValue(slotChanges, out UInt256 value)) revivedBatch.Set(slotChanges.Key, value);
                    }
                    continue;
                }

                if (changes.StorageChanges.Length == 0) continue;

                using IWorldStateScopeProvider.IStorageWriteBatch storageWriteBatch = writeBatch.CreateStorageWriteBatch(changes.Address, changes.StorageChanges.Length);
                foreach (ReadOnlySlotChanges slotChanges in changes.StorageChanges)
                {
                    if (slotChanges.Changes.Length > 0) storageWriteBatch.Set(slotChanges.Key, slotChanges.Changes[^1].Value);
                }
            }

            worldStateChanges.WriteTo(writeBatch);
        }

        public void Dispose()
        {
            try
            {
                accounts.Dispose();
            }
            finally
            {
                worldStateChanges.Dispose();
            }
        }
    }

    /// <summary>Serves code the block's access list read ahead, then reads the rest from the store.</summary>
    private sealed class PrefetchedCodeDb(IWorldStateScopeProvider.ICodeDb codeDb, PreBlockCaches preBlockCaches)
        : IWorldStateScopeProvider.ICodeDb
    {
        public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash)
        {
            ReadOnlyMemory<byte> code = preBlockCaches.CodePrefetcher is { } prefetcher ? prefetcher.Take(in codeHash) : default;
            return code.IsNull() ? codeDb.GetCode(in codeHash) : code;
        }

        public IWorldStateScopeProvider.ICodeSetter BeginCodeWrite() => codeDb.BeginCodeWrite();

        public bool ContainsCode(in ValueHash256 codeHash) => codeDb.ContainsCode(in codeHash);

        public void MarkCodePersisted(in ValueHash256 codeHash) => codeDb.MarkCodePersisted(in codeHash);
    }

    /// <summary>Shares bounded, non-blocking reservations for storage misses across wrappers over one cache.</summary>
    internal sealed class StorageReadReservations
    {
        private const int SlotCount = 256;
        private const int SlotMask = SlotCount - 1;
        private static readonly ConditionalWeakTable<SeqlockCache<StorageCell, UInt256>, StorageReadReservations> ByCache = [];

        private readonly long[] _slots = new long[SlotCount];

        public static StorageReadReservations For(SeqlockCache<StorageCell, UInt256> cache) =>
            ByCache.GetValue(cache, static _ => new StorageReadReservations());

        public bool TryReserve(in StorageCell storageCell, out Reservation reservation, out bool sameFingerprintInFlight)
        {
            long fingerprint = storageCell.GetHashCode64();
            if (fingerprint == 0) fingerprint = long.MinValue;
            int index = (int)fingerprint & SlotMask;
            long observed = Interlocked.CompareExchange(ref _slots[index], fingerprint, 0);
            if (observed == 0)
            {
                reservation = new Reservation(this, index, fingerprint);
                sameFingerprintInFlight = false;
                return true;
            }

            reservation = default;
            sameFingerprintInFlight = observed == fingerprint;
            return false;
        }

        internal readonly struct Reservation
        {
            private readonly StorageReadReservations _owner;
            private readonly int _index;
            private readonly long _fingerprint;

            internal Reservation(StorageReadReservations owner, int index, long fingerprint)
            {
                _owner = owner;
                _index = index;
                _fingerprint = fingerprint;
            }

            internal void Release() => Interlocked.CompareExchange(ref _owner._slots[_index], 0, _fingerprint);
        }
    }

    private sealed class StorageTreeWrapper(
        IWorldStateScopeProvider.IStorageTree baseStorageTree,
        PreBlockCaches preBlockCaches,
        Address address,
        bool isPrewarmer,
        StorageReadReservations? storageReadReservations,
        LocalMetrics metrics,
        bool bypassCache,
        CommittedStorageWrites? committedWrites) : IWorldStateScopeProvider.IStorageTree
    {
        private readonly IWorldStateScopeProvider.IStorageTree baseStorageTree = baseStorageTree;
        private readonly PreBlockCaches preBlockCaches = preBlockCaches;
        private readonly SeqlockCache<StorageCell, UInt256> preBlockCache = preBlockCaches.StorageCache;
        private readonly Address address = address;
        private readonly bool isPrewarmer = isPrewarmer;
        private readonly StorageReadReservations? storageReadReservations = storageReadReservations;
        private readonly LocalMetrics _metrics = metrics;
        private readonly IMetricObserver _metricObserver = Db.Metrics.PrewarmerGetTime;
        private readonly bool _measureMetric = Db.Metrics.DetailedMetricsEnabled;
        private readonly PrewarmerGetTimeLabels _labels = isPrewarmer ? PrewarmerGetTimeLabels.Prewarmer : PrewarmerGetTimeLabels.NonPrewarmer;
        private const int StorageReadReservationRetries = 8;
        private const int StorageReadReservationSpin = 32;

        public Hash256 RootHash => baseStorageTree.RootHash;

        public void Get(in UInt256 index, out UInt256 value)
        {
            StorageCell storageCell = new(address, in index); // TODO: Make the dictionary use UInt256 directly
            if (bypassCache)
            {
                // The contract wiped its storage after these slots were cached; whatever is cached for it may be stale.
                LoadFromTreeStorage(in storageCell, out value);
                return;
            }

            long sw = _measureMetric ? Stopwatch.GetTimestamp() : 0;
            if (preBlockCache.TryGetValue(in storageCell, out value))
            {
                if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.SlotGetHit);
                _metrics.IncrementStorageTreeCache();
                if (!isPrewarmer) _metrics.IncrementPreBlockStorageHits();
            }
            else
            {
                if (storageReadReservations is not null)
                {
                    if (storageReadReservations.TryReserve(
                            in storageCell,
                            out StorageReadReservations.Reservation reservation,
                            out bool sameFingerprintInFlight))
                    {
                        try
                        {
                            // A worker can have filled the cache between the first probe and its reservation.
                            if (preBlockCache.TryGetValue(in storageCell, out value))
                            {
                                if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.SlotGetHit);
                                _metrics.IncrementStorageTreeCache();
                                return;
                            }

                            LoadFromTreeStorage(in storageCell, out value);
                            preBlockCache.Set(in storageCell, in value);
                            if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.SlotGetMiss);
                            return;
                        }
                        finally
                        {
                            reservation.Release();
                        }
                    }

                    if (sameFingerprintInFlight)
                    {
                        for (int retry = 0; retry < StorageReadReservationRetries; retry++)
                        {
                            if (preBlockCache.TryGetValue(in storageCell, out value))
                            {
                                if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.SlotGetHit);
                                _metrics.IncrementStorageTreeCache();
                                return;
                            }

                            Thread.SpinWait(StorageReadReservationSpin);
                        }
                    }
                }

                LoadFromTreeStorage(in storageCell, out value);
                // Backfill so other readers reuse this resolve; SeqlockCache.Set is safe under concurrent writers.
                preBlockCache.Set(in storageCell, in value);
                if (_measureMetric) _metricObserver.Observe(Stopwatch.GetTimestamp() - sw, _labels.SlotGetMiss);
            }
        }

        public void HintSet(in UInt256 index) => baseStorageTree.HintSet(in index);

        public void HintSet(in UInt256 index, in UInt256 value)
        {
            if (isPrewarmer)
            {
                baseStorageTree.HintSet(in index);
                return;
            }

            committedWrites?.Add(address, in index, in value);
            baseStorageTree.HintSet(in index, in value);
        }

        // Keeps the miss path inlined into Get: without the attribute the JIT inlines only the bypass call.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void LoadFromTreeStorage(in StorageCell storageCell, out UInt256 value)
        {
            // PreBlock misses only (consumer scope): StorageTreeReads is already counted once per
            // first-in-block touch by PersistentStorageProvider; counting it here again double-counted
            // fully-cold reads. Populator probes are excluded — they miss by design while filling.
            if (!isPrewarmer)
            {
                _metrics.IncrementPreBlockStorageMisses();
                preBlockCaches.ReportConsumerColdRead();
            }
            else
            {
                ColdReadWatch.Read();
            }

            baseStorageTree.Get(storageCell.Index, out value);
        }
    }

    private sealed class CapturingStorageTreeWrapper(
        IWorldStateScopeProvider.IStorageTree baseStorageTree,
        PreBlockCaches.StorageReadCapture storageReadCapture,
        SeqlockCache<StorageCell, UInt256> preBlockCache,
        Address address,
        bool bypassCache) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => baseStorageTree.RootHash;

        public void Get(in UInt256 index, out UInt256 value)
        {
            StorageCell storageCell = new(address, in index);
            if (!bypassCache && preBlockCache.TryGetValue(in storageCell, out value))
            {
                storageReadCapture.RecordRead(in storageCell);
                return;
            }

            storageReadCapture.Record(in storageCell);
            // Nonzero keeps common existence checks and bounded loops progressing to reveal later reads.
            value = storageReadCapture.Placeholder;
        }

        public void HintSet(in UInt256 index) => baseStorageTree.HintSet(in index);
    }

    private class WriteBatchLifetimeMeasurer(IWorldStateScopeProvider.IWorldStateWriteBatch baseWriteBatch, IMetricObserver metricObserver, long startTime, bool isPrewarmer) : IWorldStateScopeProvider.IWorldStateWriteBatch
    {
        private readonly PrewarmerGetTimeLabels _labels = isPrewarmer ? PrewarmerGetTimeLabels.Prewarmer : PrewarmerGetTimeLabels.NonPrewarmer;

        public bool AcceptsStorageWrites => baseWriteBatch.AcceptsStorageWrites;

        public void Dispose()
        {
            baseWriteBatch.Dispose();
            metricObserver.Observe(Stopwatch.GetTimestamp() - startTime, _labels.WriteBatchLifetime);
        }

        public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated
        {
            add => baseWriteBatch.OnAccountUpdated += value;
            remove => baseWriteBatch.OnAccountUpdated -= value;
        }

        public void Set(Address key, Account? account) => baseWriteBatch.Set(key, account);

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) => baseWriteBatch.CreateStorageWriteBatch(key, estimatedEntries);
    }
}
