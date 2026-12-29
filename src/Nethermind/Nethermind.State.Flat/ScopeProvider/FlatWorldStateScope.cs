// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.NodeBuffer;
using Nethermind.State.Flat.Persistence;
using Nethermind.Trie;

namespace Nethermind.State.Flat.ScopeProvider;

public sealed class FlatWorldStateScope : IWorldStateScopeProvider.IScope, ITrieWarmer.IAddressWarmer
{
    private readonly SnapshotBundle _snapshotBundle;
    private readonly IFlatCommitTarget _commitTarget;
    private readonly IFlatDbConfig _configuration;
    private readonly ITrieWarmer _warmer;
    private readonly bool _warmsTries;
    private readonly Lazy<WarmReadPool>? _warmReadPool;
    private readonly ILogManager _logManager;
    private readonly bool _isReadOnly;
    private readonly bool _trieless;
    private readonly int _triePathPrefetchDepth;
    private readonly bool _recordsWarmupStats;
    // Taken before the block's first trie write and handed to its snapshot at commit, so every node the block writes stays readable.
    private INodeRecordBufferPin? _bufferPin;

    private readonly ValueHash256 _initialStateRoot;
    private Hash256? _initialStateRootHash;
    // The state root warm-ups walk from; default in a trie-less scope.
    private (ValueHash256 Hash, ulong Pointer) _initialTrieRoot;
    // Null in a trie-less scope, and in a deferred one until its first write batch or commit.
    private NodeRecordTrie? _stateTrie;
    private Dictionary<AddressAsKey, FlatStorageTree>? _storages;
    private ConcurrentDictionary<AddressAsKey, FlatStorageTree?>? _hintWarmStorages;
    private bool _isDisposed = false;

    // The sequence id is for stopping trie warmer for doing work while committing. Incrementing this value invalidates
    // tasks within the trie warmer's ring buffer.
    private volatile int _hintSequenceId = 0;
    // Counted before each push and uncounted if it is rejected: a job can complete before a later increment lands,
    // and a count below zero would let that increment reach zero with no completion to wake dispose.
    private int _outstandingWarmups = 0;
    // Published by dispose before it waits; the job that brings the count to zero sets it. Never disposed: a job still
    // running past the timeout sets it later, and a slim event takes no kernel handle unless its WaitHandle is read.
    private ManualResetEventSlim? _warmupsDrained;
    private StateId _currentStateId;
    internal volatile bool _pausePrewarmer = false;

    private CancellationTokenSource? _hintBalCts;
    private Task? _hintBalTask;
    private volatile bool _readingParentSlots;

    private volatile ReadOnlyBlockAccessList? _warmupWriteSet;
    private volatile ReadOnlyBlockAccessList? _prefetchedBal;

    private readonly IdleStorageApplier? _earlyApplier;
    // Closed from the block-end write batch on.
    private volatile bool _earlyApplyClosed;
    // Advanced by every commit, so trees of an earlier block are skipped.
    private volatile int _earlyApplyGeneration;
    private int _earlyAppliedSlots;
    private int _earlyReusedSlots;
    private int _earlyRestoredSlots;
    private int _earlyAbandonedTrees;

    internal bool IsDisposed => Volatile.Read(ref _isDisposed);

    // A history-backed scope is trie-less: flat reads/writes only, no trie node loads, writes or hashing.
    internal bool Trieless => _trieless;

    public FlatWorldStateScope(
        StateId currentStateId,
        SnapshotBundle snapshotBundle,
        IWorldStateScopeProvider.ICodeDb codeDb,
        IFlatCommitTarget commitTarget,
        IFlatDbConfig configuration,
        ITrieWarmer trieCacheWarmer,
        ILogManager logManager,
        Lazy<WarmReadPool>? warmReadPool = null,
        bool isReadOnly = false)
    {
        _currentStateId = currentStateId;
        _snapshotBundle = snapshotBundle;
        CodeDb = codeDb;
        _commitTarget = commitTarget;

        _initialStateRoot = currentStateId.StateRoot;

        _configuration = configuration;
        _warmReadPool = warmReadPool;
        _logManager = logManager;
        _warmer = trieCacheWarmer;
        _warmsTries = trieCacheWarmer.IsActive;

        _warmer.OnEnterScope();
        _isReadOnly = isReadOnly;
        _trieless = snapshotBundle.IsHistorical;
        // A read-only env scope (calls, simulations, traces) that neither warms nor verifies the trie reads flat state
        // only until it writes, so the head pin and root lookup wait for its first write batch or commit.
        bool deferStateTrie = snapshotBundle._usage == ResourcePool.Usage.ReadOnlyProcessingEnv && !_warmsTries && !configuration.VerifyWithTrie;
        if (!_trieless && !deferStateTrie) CreateStateTrie();

        // The bindings read synchronously outside Linux, which would stall the hinting thread.
        _triePathPrefetchDepth = _warmsTries && !_trieless && OperatingSystem.IsLinux() ? configuration.TriePathPrefetchDepth : 0;
        _recordsWarmupStats = !isReadOnly && snapshotBundle._usage == ResourcePool.Usage.MainBlockProcessing;

        if (configuration.ApplyStorageWritesOnIdleThread && !isReadOnly && !_trieless && !configuration.VerifyWithTrie
            && snapshotBundle._usage == ResourcePool.Usage.MainBlockProcessing)
        {
            _earlyApplier = IdleStorageApplier.GetInstance(logManager);
            _earlyApplyClosed = !_earlyApplier.FollowsIdleGap();
        }
    }

    internal bool AppliesStorageWritesEarly => _earlyApplier is not null && !_earlyApplyClosed;

    internal bool EarlyApplyClosed => _earlyApplyClosed;

    internal int EarlyApplyGeneration => _earlyApplyGeneration;

    internal IdleStorageApplier EarlyApplier => _earlyApplier!;

    internal void CountEarlyApplied(int slots) => Interlocked.Add(ref _earlyAppliedSlots, slots);

    /// <summary>This block's early apply counters so far. For tests.</summary>
    internal (int Applied, int Reused, int Restored, int Abandoned) EarlyApplyCounts =>
        (Volatile.Read(ref _earlyAppliedSlots), Volatile.Read(ref _earlyReusedSlots), Volatile.Read(ref _earlyRestoredSlots), Volatile.Read(ref _earlyAbandonedTrees));

    internal void CountEarlyAbandoned() => Interlocked.Increment(ref _earlyAbandonedTrees);

    internal void CountEarlyReconciled(int reused, int restored)
    {
        Interlocked.Add(ref _earlyReusedSlots, reused);
        Interlocked.Add(ref _earlyRestoredSlots, restored);
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _isDisposed, true, false)) return;
        _earlyApplyClosed = true;
        // Nothing reads the warmed paths after this, so queued jobs skip their walk and the wait covers only walks in flight.
        Interlocked.Increment(ref _hintSequenceId);
        CancelHintBal();
        WaitForOutstandingWarmups();
        _snapshotBundle.Dispose();
        ReleaseStorageTrees();
        _bufferPin?.Dispose();
        _warmer.OnExitScope();
    }

    private void CancelHintBal()
    {
        _hintBalCts?.Cancel();
        try { _hintBalTask?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ILogger logger = _logManager.GetClassLogger<FlatWorldStateScope>();
            if (logger.IsError) logger.Error("HintBal background task faulted during cancel/drain", ex);
        }
        _hintBalCts?.Dispose();
        _hintBalCts = null;
        _hintBalTask = null;
        _readingParentSlots = false;
    }

    private bool NeedsStateTrieWarmup(Address address)
    {
        ReadOnlyBlockAccessList? bal = _warmupWriteSet;
        return bal is null || bal.GetAccountChanges(address)?.HasStateChanges == true;
    }

    private void QueueStateTrieWarmup(Address address, int sequenceId)
    {
        if (!NeedsStateTrieWarmup(address)) return;
        PrefetchStatePath(address);
        Interlocked.Increment(ref _outstandingWarmups);
        if (!_warmer.PushAddressJob(this, address, sequenceId)) CompleteWarmup();
    }

    // State paths shorter than this sit in the few thousand top nodes every block reads.
    private const int StatePathPrefetchStart = 4;

    internal int TriePathPrefetchDepth => _triePathPrefetchDepth;

    /// <summary>Starts reading the persisted state trie nodes on the path of <paramref name="address"/>, ahead of its warm-up walk.</summary>
    private void PrefetchStatePath(Address address)
    {
        if (_triePathPrefetchDepth <= 0) return;
        _snapshotBundle.PrefetchTriePath(null, address.ToAccountPath, StatePathPrefetchStart, StatePathPrefetchStart + _triePathPrefetchDepth - 1);
        TrieWarmupStats.RecordPrefetchedPath();
    }

    // Exposed for tests to observe when the wait loop is entered.
    internal Action? OnWaitingForWarmups;
    // Exposed for tests to act just before each blocking wait.
    internal Action? OnBlockingForWarmups;

    private void WaitForOutstandingWarmups()
    {
        if (Volatile.Read(ref _outstandingWarmups) == 0) return;

        OnWaitingForWarmups?.Invoke();

        // Blocking rather than sleeping: a 1 ms sleep can last a whole timer tick (15.6 ms on Windows) past the last walk.
        ManualResetEventSlim drained = new(initialState: false);
        Interlocked.Exchange(ref _warmupsDrained, drained);
        long deadline = Environment.TickCount64 + 1000;
        while (true)
        {
            // Reset before re-reading the count: a job that reached zero before more were queued can set the event late,
            // so a wake only means "re-check", and a completion after the re-read still wakes the wait.
            drained.Reset();
            if (Volatile.Read(ref _outstandingWarmups) == 0) return;
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            OnBlockingForWarmups?.Invoke();
            drained.Wait((int)remaining);
        }

        ILogger logger = _logManager.GetClassLogger<FlatWorldStateScope>();
        if (logger.IsWarn) logger.Warn($"TrieWarmer outstanding jobs ({Volatile.Read(ref _outstandingWarmups)}) did not drain within 1s during scope dispose");
    }

    private void CompleteWarmup()
    {
        if (Interlocked.Decrement(ref _outstandingWarmups) == 0) Volatile.Read(ref _warmupsDrained)?.Set();
    }

    public Hash256 RootHash => _stateTrie?.RootHash ?? (_initialStateRootHash ??= _initialStateRoot.ToCommitment());

    private NodeRecordTrie StateTrie => _stateTrie ?? CreateStateTrie();

    private NodeRecordTrie CreateStateTrie()
    {
        INodeRecordBuffer buffer = _snapshotBundle.NodeRecordBuffer!;
        _bufferPin = buffer.PinHead();
        _initialTrieRoot = _snapshotBundle.ResolveRoot(null, _initialStateRoot);
        return _stateTrie = new NodeRecordTrie(_snapshotBundle, null, _initialTrieRoot);
    }

    /// <summary>A trie-less scope never rehashes storage, so an account it wrote storage to keeps its old root.</summary>
    public bool StorageRootsAreAuthoritative => !_trieless;

    /// <remarks>The root is current after every write batch.</remarks>
    public void UpdateRootHash() { }

    public Account? Get(Address address)
    {
        Account? account = _snapshotBundle.GetAccount(address, out bool isInCurrentSnapshot);

        // Promotion only: a read rewrites nothing at commit, so its trie path needs no warming.
        if (!isInCurrentSnapshot) _snapshotBundle.PromoteAccount(address, account);

        // A trie-less (history-backed) scope has no trie to verify against — the reader throws on trie-node access,
        // and a historical value verified against the current trie would be wrong anyway.
        if (_configuration.VerifyWithTrie && !_trieless)
        {
            byte[]? accountRlp = StateTrie.TryGet(address.ToAccountPath);
            Account? accTrie = accountRlp is null ? null : AccountDecoder.Instance.Decode(accountRlp);
            if (accTrie != account)
            {
                throw new TrieException($"Incorrect account {address}, account hash {address.ToAccountPath}, trie: {accTrie} vs flat: {account}");
            }
        }

        return account;
    }

    public void HintGet(Address address, Account? account) => _snapshotBundle.PromoteAccount(address, account);

    public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken = default) =>
        ScopeBalApplier.Apply(this, bal, _logManager, prefetch: !ReferenceEquals(_prefetchedBal, bal), cancellationToken);

    // Not reentrant: cancels and replaces the previous hint task unguarded; call only from the block-processing thread.
    public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null)
    {
        CancelHintBal();

        int totalAccountCount = bal.AccountChanges.Count;
        _warmupWriteSet = totalAccountCount == 0 ? null : bal;
        _prefetchedBal = null;
        if (totalAccountCount == 0) return Task.CompletedTask;

        bool writesOnly = sink is IBalHintOptions { WritesOnly: true };
        bool accountsOnly = bal.MaxDecodedAccessIndex.HasValue && bal.ItemCount == totalAccountCount;
        bool readSlots = sink is not null and not ParallelApplyHint && !writesOnly && !accountsOnly;
        TaskCompletionSource? accountsReady = (sink as IBalHintOptions)?.AccountsReady;

        // Copy the span into a pooled array so the Task.Run body can capture it.
        ArrayPoolList<ReadOnlyAccountChanges> accountChanges = IBalHintOptions.CopyAccounts(bal.AccountChanges.AsSpan(), writesOnly);
        int accountCount = accountChanges.Count;
        if (accountCount == 0)
        {
            _prefetchedBal = bal;
            accountChanges.Dispose();
            return Task.CompletedTask;
        }

        _hintBalCts = new CancellationTokenSource();
        CancellationToken token = _hintBalCts.Token;
        int snapshot = _hintSequenceId;

        return _hintBalTask = Task.Run(() =>
        {
            ParallelOptions parallelOptions = new() { CancellationToken = token };

            Account?[]? accounts = readSlots ? new Account?[accountCount] : null;
            int[]? selfDestructIdxs = readSlots ? new int[accountCount] : null;

            try
            {
                // First, on this task: the backend decides from a few cached probes, so a cached block costs only
                // those, and a cold one has its reads in flight before phase 1 reads them one at a time.
                // Skipped like the warmup below once the hint is cancelled, superseded or paused, so a block that
                // no longer needs it never waits for its key collection and submission in CancelHintBal.
                if (!token.IsCancellationRequested && _hintSequenceId == snapshot && !_pausePrewarmer && SupportsPrefetch)
                {
                    PrefetchBalSafely(accountChanges, bal, writesOnly || accountsOnly, token);
                }

                // Phase 1: trie warmup + GetAccount + sink.OnAccountRead. Sink slot reads are
                // deferred to phase 2 so one huge account doesn't bottleneck a single worker.
                void WarmAccount(int i)
                {
                    if (token.IsCancellationRequested || _hintSequenceId != snapshot || _pausePrewarmer) return;

                    ReadOnlyAccountChanges ac = accountChanges[i];
                    Address address = ac.Address;

                    if (ac.HasStateChanges && _snapshotBundle.ShouldQueuePrewarm(address))
                    {
                        Interlocked.Increment(ref _outstandingWarmups);
                        if (!_warmer.PushAddressJob(this, address, snapshot)) CompleteWarmup();
                    }

                    ReadOnlySlotChanges[] storageChanges = ac.StorageChanges;
                    int storageChangeCount = storageChanges.Length;

                    Account? account;
                    if (sink is not null)
                    {
                        if (sink.StillNeeded(address, out account))
                        {
                            account = _snapshotBundle.GetAccount(address, out bool isInCurrentSnapshot);
                            if (!isInCurrentSnapshot && ac.HasStateChanges) _snapshotBundle.PromoteAccount(address, account);
                            sink.OnAccountRead(address, account);
                        }
                        else if (ac.HasStateChanges)
                        {
                            _snapshotBundle.PromoteAccount(address, account);
                        }
                    }
                    else
                    {
                        account = _snapshotBundle.GetAccount(address, out bool isInCurrentSnapshot);
                        if (!isInCurrentSnapshot && ac.HasStateChanges) _snapshotBundle.PromoteAccount(address, account);
                    }

                    if (account is null || accountsOnly) return;
                    Hash256 storageRoot = account.StorageRoot ?? Keccak.EmptyTreeHash;
                    if (storageRoot == Keccak.EmptyTreeHash) return;

                    if (storageChangeCount > 0)
                    {
                        FlatStorageTree storageWarmer = new(
                            this,
                            _warmer,
                            _snapshotBundle,
                            _configuration,
                            storageRoot,
                            address);

                        foreach (ReadOnlySlotChanges slotChanges in storageChanges)
                        {
                            UInt256 key = slotChanges.Key;
                            if (!_snapshotBundle.ShouldQueuePrewarm(address, key)) continue;
                            StorageChange[] changes = slotChanges.Changes;
                            bool isDelete = changes.Length > 0 && changes[^1].Value.IsZero;
                            Interlocked.Increment(ref _outstandingWarmups);
                            if (!_warmer.PushSlotJobMpmc(storageWarmer, key, snapshot, isDelete)) CompleteWarmup();
                        }
                    }

                    if (accounts is not null)
                    {
                        accounts[i] = account;
                        selfDestructIdxs![i] = _snapshotBundle.DetermineSelfDestructSnapshotIdx(address);
                    }
                }

                // The shared ThreadPool is saturated by the parallel EVM executor
                // during newPayload. The dedicated reader pool avoids contending
                // with execution workers when warmup matters.
                if (_warmReadPool is not null)
                {
                    WarmReadPool pool = _warmReadPool.Value;
                    int workers = Math.Min(pool.MaxConcurrency, Math.Max(1, accountCount / 64));
                    pool.Run(accountCount, workers, WarmAccount, token);
                }
                else
                {
                    using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
                    ParallelUnbalancedWork.For(0, accountCount, parallelOptions, WarmAccount);
                }

                if (accountsReady is not null && (accountsOnly || (readSlots && !_snapshotBundle.HasBufferedStorage)))
                {
                    _readingParentSlots = readSlots;
                    accountsReady.TrySetResult();
                }
                if (readSlots)
                {
                    RunSinkSlotReads(accountChanges, accounts!, selfDestructIdxs!, sink!, parallelOptions);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                accountChanges.Dispose();
            }
        });
    }

    /// <summary>
    /// Starts asynchronous batched reads of every account and slot the access list names, so their blocks are in
    /// the RocksDB block cache before the warmup and execution read them one at a time. The reads that follow are
    /// unchanged; on a warm database the prefetch finds the blocks already cached.
    /// </summary>
    // A prefetch only warms caches; a failure must not cost the warmup that follows.
    private void PrefetchBalSafely(ArrayPoolList<ReadOnlyAccountChanges> accountChanges, ReadOnlyBlockAccessList bal, bool accountsOnly, CancellationToken cancellationToken)
    {
        try
        {
            PrefetchBal(accountChanges, bal, accountsOnly, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ILogger logger = _logManager.GetClassLogger<FlatWorldStateScope>();
            if (logger.IsDebug) logger.Debug($"State prefetch failed: {ex}");
        }
    }

    [SkipLocalsInit]
    private void PrefetchBal(ArrayPoolList<ReadOnlyAccountChanges> accountChanges, ReadOnlyBlockAccessList bal, bool accountsOnly, CancellationToken cancellationToken)
    {
        if (accountsOnly)
        {
            PrefetchBalAccountsOnly(accountChanges, bal, cancellationToken);
            return;
        }

        ReadOnlySpan<ReadOnlyAccountChanges> changesSpan = accountChanges.AsSpan();
        int slotCount = 0;
        foreach (ReadOnlyAccountChanges changes in changesSpan)
            slotCount += changes.StorageChanges.Length + changes.StorageReads.Length;

        // Planning may read sampled keys from disk, so a hint cancelled by now does not start it.
        if (cancellationToken.IsCancellationRequested) return;

        // Decided from a few keys before the rest are collected, so a block that needs no prefetch rents no arrays and
        // copies no key beyond its samples.
        SampleBuffers samples = default;
        Span<Address> accountSamples = samples.Accounts;
        Span<StorageCell> slotSamples = samples.Slots;
        accountSamples = accountSamples[..SampleBalAccounts(changesSpan, accountSamples)];
        slotSamples = slotSamples[..SampleBalSlots(changesSpan, slotCount, slotSamples)];
        IPersistence.PrefetchColumns columns = _snapshotBundle.PlanPrefetch(accountSamples, slotSamples);
        if (columns == IPersistence.PrefetchColumns.None)
        {
            _prefetchedBal = bal;
            return;
        }

        // The one copy of the keys: the access list holds them per account, the batched read needs them contiguous.
        // An account's slots stay adjacent, so its hash is computed once below.
        Address[] accounts = ArrayPool<Address>.Shared.Rent((columns & IPersistence.PrefetchColumns.Accounts) != 0 ? accountChanges.Count : 0);
        StorageCell[] slots = ArrayPool<StorageCell>.Shared.Rent((columns & IPersistence.PrefetchColumns.Slots) != 0 ? slotCount : 0);
        if (CollectBalKeys(accountChanges, accounts, slots, cancellationToken, out int accountCount, out int collectedSlots, columns))
        {
            _snapshotBundle.Prefetch(columns, accounts.AsSpan(0, accountCount), slots.AsSpan(0, collectedSlots), cancellationToken);
            if (!cancellationToken.IsCancellationRequested) _prefetchedBal = bal;
        }

        ArrayPool<Address>.Shared.Return(accounts, clearArray: true);
        ArrayPool<StorageCell>.Shared.Return(slots, clearArray: true);
    }

    [SkipLocalsInit]
    private void PrefetchBalAccountsOnly(ArrayPoolList<ReadOnlyAccountChanges> accountChanges, ReadOnlyBlockAccessList bal, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return;

        ReadOnlySpan<ReadOnlyAccountChanges> changesSpan = accountChanges.AsSpan();
        BasePersistence.AccountSamples samples = default;
        Span<Address> accountSamples = samples;
        accountSamples = accountSamples[..SampleBalAccounts(changesSpan, accountSamples)];
        if ((_snapshotBundle.PlanPrefetch(accountSamples, default) & IPersistence.PrefetchColumns.Accounts) == 0)
        {
            _prefetchedBal = bal;
            return;
        }

        Address[] accounts = ArrayPool<Address>.Shared.Rent(changesSpan.Length);
        try
        {
            if (CollectBalKeys(accountChanges, accounts, [], cancellationToken, out int accountCount, out _, IPersistence.PrefetchColumns.Accounts))
            {
                _snapshotBundle.Prefetch(IPersistence.PrefetchColumns.Accounts, accounts.AsSpan(0, accountCount), default, cancellationToken);
                if (!cancellationToken.IsCancellationRequested) _prefetchedBal = bal;
            }
        }
        finally
        {
            ArrayPool<Address>.Shared.Return(accounts, clearArray: true);
        }
    }

    // How many slots are copied between cancellation checks, so one account with a large slot list still stops soon.
    private const int SlotsPerCancellationCheck = 1024;

    /// <returns>False when <paramref name="cancellationToken"/> is cancelled before every key is copied.</returns>
    internal static bool CollectBalKeys(ArrayPoolList<ReadOnlyAccountChanges> accountChanges, Address[] accounts, StorageCell[] slots,
        CancellationToken cancellationToken, out int accountCount, out int slotCount, IPersistence.PrefetchColumns columns = IPersistence.PrefetchColumns.All)
    {
        bool collectAccounts = (columns & IPersistence.PrefetchColumns.Accounts) != 0;
        bool collectSlots = (columns & IPersistence.PrefetchColumns.Slots) != 0;
        accountCount = 0;
        slotCount = 0;
        foreach (ReadOnlyAccountChanges changes in accountChanges.AsSpan())
        {
            if (cancellationToken.IsCancellationRequested) return false;

            Address address = changes.Address;
            if (collectAccounts) accounts[accountCount++] = address;
            if (!collectSlots) continue;
            foreach (ReadOnlySlotChanges slotChanges in changes.StorageChanges)
            {
                if (++slotCount % SlotsPerCancellationCheck == 0 && cancellationToken.IsCancellationRequested) return false;
                slots[slotCount - 1] = new StorageCell(address, slotChanges.Key);
            }

            foreach (UInt256 slot in changes.StorageReads)
            {
                if (++slotCount % SlotsPerCancellationCheck == 0 && cancellationToken.IsCancellationRequested) return false;
                slots[slotCount - 1] = new StorageCell(address, slot);
            }
        }

        return true;
    }

    /// <summary>Up to <see cref="BasePersistence.PrefetchSamples"/> accounts and slots, on the stack.</summary>
    private struct SampleBuffers
    {
        public BasePersistence.AccountSamples Accounts;
        public SlotSamples Slots;

        [InlineArray(BasePersistence.PrefetchSamples)]
        public struct SlotSamples
        {
            private StorageCell _element;
        }
    }

    /// <summary>Copies accounts spread evenly over the access list into <paramref name="samples"/>.</summary>
    private static int SampleBalAccounts(ReadOnlySpan<ReadOnlyAccountChanges> changes, Span<Address> samples)
    {
        int count = Math.Min(changes.Length, samples.Length);
        for (int sample = 0; sample < count; sample++)
            samples[sample] = changes[BasePersistence.SampleIndex(sample, count, changes.Length)].Address;
        return count;
    }

    /// <summary>Makes the slots spread evenly over the access list's <paramref name="slotCount"/> slots, in collection order.</summary>
    internal static int SampleBalSlots(ReadOnlySpan<ReadOnlyAccountChanges> changes, int slotCount, Span<StorageCell> samples)
    {
        int count = Math.Min(slotCount, samples.Length);
        int sample = 0;
        int offset = 0;
        foreach (ReadOnlyAccountChanges account in changes)
        {
            int writes = account.StorageChanges.Length;
            int end = offset + writes + account.StorageReads.Length;
            for (int next; sample < count && (next = BasePersistence.SampleIndex(sample, count, slotCount)) < end; sample++)
            {
                int local = next - offset;
                UInt256 key = local < writes ? account.StorageChanges[local].Key : account.StorageReads[local - writes];
                samples[sample] = new StorageCell(account.Address, key);
            }

            if (sample == count) break;
            offset = end;
        }

        return sample;
    }

    private void RunSinkSlotReads(
        ArrayPoolList<ReadOnlyAccountChanges> accountChanges,
        Account?[] accounts,
        int[] selfDestructIdxs,
        IWorldStateScopeProvider.IAsyncBalReaderSink sink,
        ParallelOptions parallelOptions)
    {
        // Read-only providers have no pool; sinks are only passed on the writable block-processing path.
        if (_warmReadPool is null) return;

        int totalSlots = 0;
        for (int i = 0; i < accountChanges.Count; i++)
        {
            if (accounts[i] is null) continue;
            totalSlots += accountChanges[i].StorageChanges.Length
                       + accountChanges[i].StorageReads.Length;
        }

        if (totalSlots == 0) return;

        using ArrayPoolList<(Address Address, int SelfDestructIdx, UInt256 Slot)> jobs = new(totalSlots, totalSlots);
        int idx = 0;
        for (int i = 0; i < accountChanges.Count; i++)
        {
            if (accounts[i] is null) continue;
            ReadOnlyAccountChanges ac = accountChanges[i];
            Address address = ac.Address;
            int selfDestructIdx = selfDestructIdxs[i];
            foreach (ReadOnlySlotChanges slotChanges in ac.StorageChanges)
                jobs[idx++] = (address, selfDestructIdx, slotChanges.Key);
            foreach (UInt256 readKey in ac.StorageReads)
                jobs[idx++] = (address, selfDestructIdx, readKey);
        }

        // Lazy materialisation: this is the only call site that needs the pool, so chains/forks
        // that never see a BAL never allocate the dedicated reader threads.
        WarmReadPool pool = _warmReadPool.Value;
        int workers = Math.Min(pool.MaxConcurrency, Math.Max(1, idx / 64));

        pool.Run(idx, workers, j =>
        {
            if (_pausePrewarmer) return;
            (Address address, int selfDestructIdx, UInt256 slot) = jobs[j];
            ReadSlotToSink(sink, address, in slot, selfDestructIdx);
        }, parallelOptions.CancellationToken);
    }

    private void ReadSlotToSink(IWorldStateScopeProvider.IAsyncBalReaderSink sink, Address address, in UInt256 slot, int selfDestructIdx)
    {
        StorageCell cell = new(address, in slot);
        if (!sink.StillNeeded(in cell)) return;
        UInt256? value;
        if (_readingParentSlots) _snapshotBundle.GetSnapshotSlot(new((address, slot)), selfDestructIdx, out value);
        else _snapshotBundle.GetSlot(address, in slot, selfDestructIdx, out value);
        sink.OnStorageRead(in cell, value.GetValueOrDefault());
    }

    public IWorldStateScopeProvider.ICodeDb CodeDb { get; }

    public int HintSequenceId => _hintSequenceId; // Called by FlatStorageTree

    // Without an active warmer a hint could only pin the bundle, mark the dedupe bloom and build a storage tree for a
    // push that is rejected anyway; read-only scopes run on the no-op warmer.
    internal bool WarmsTries => _warmsTries;

    public bool WarmUpStateTrie(Address address, int sequenceId)
    {
        try
        {
            if (_hintSequenceId != sequenceId || _pausePrewarmer || _trieless) return false;
            if (!_snapshotBundle.TryLeaseReadOnlyBundle()) return false;

            try
            {
                // Note: tree root not changed after writing batch. Also, not cleared. So the result is not correct.
                // this is just for warming up
                _snapshotBundle.WarmUp(null, _initialTrieRoot, address.ToAccountPath, forDelete: false);

                return true;
            }
            finally
            {
                _snapshotBundle.ReleaseReadOnlyBundleLease();
            }
        }
        finally
        {
            CompleteWarmup();
        }
    }

    internal void IncrementOutstandingWarmups() => Interlocked.Increment(ref _outstandingWarmups);

    internal int OutstandingWarmups => Volatile.Read(ref _outstandingWarmups);

    internal void DecrementOutstandingWarmups() => CompleteWarmup();

    public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken)
    {
        // Planning may read sampled keys from disk, so a cancelled call does not start it.
        if (cancellationToken.IsCancellationRequested) return;
        SampleBuffers samples = default;
        Span<Address> accountSamples = samples.Accounts;
        Span<StorageCell> slotSamples = samples.Slots;
        accountSamples = accountSamples[..BasePersistence.FillSamples<Address>(accounts, accountSamples)];
        slotSamples = slotSamples[..BasePersistence.FillSamples<StorageCell>(slots, slotSamples)];
        IPersistence.PrefetchColumns columns = _snapshotBundle.PlanPrefetch(accountSamples, slotSamples);
        if (columns != IPersistence.PrefetchColumns.None) _snapshotBundle.Prefetch(columns, accounts, slots, cancellationToken);
    }

    public bool SupportsPrefetch => _snapshotBundle.SupportsPrefetch;

    public void HintWarmAccount(Address address)
    {
        if (!_warmsTries || IsDisposed || _pausePrewarmer) return;
        if (_snapshotBundle.ShouldQueuePrewarm(address))
            QueueStateTrieWarmup(address, _hintSequenceId);
    }

    public void HintWarmSlot(Address address, in UInt256 index)
    {
        if (!_warmsTries || IsDisposed || _pausePrewarmer) return;
        if (_snapshotBundle.IsPrewarmQueued(address, index)) return;

        FlatStorageTree? tree = GetOrCreateHintWarmStorageTree(address);
        if (tree is not null)
        {
            tree.PrefetchPath(index);
            Interlocked.Increment(ref _outstandingWarmups);
            // Not marked when the shared queue is full, so the block's own write of the slot can still queue it.
            if (!_warmer.PushSlotJobMpmc(tree, index, _hintSequenceId, isDelete: false))
            {
                CompleteWarmup();
                return;
            }
        }

        _snapshotBundle.MarkPrewarmQueued(address, index);
    }

    private FlatStorageTree? GetOrCreateHintWarmStorageTree(Address address) =>
        GetHintWarmStorages().GetOrAdd(address, static (key, scope) =>
        {
            Hash256 storageRoot = scope._snapshotBundle.GetAccount(key.Value)?.StorageRoot ?? Keccak.EmptyTreeHash;
            return storageRoot == Keccak.EmptyTreeHash
                ? null
                : new FlatStorageTree(
                    scope,
                    scope._warmer,
                    scope._snapshotBundle,
                    scope._configuration,
                    storageRoot,
                    key.Value);
        }, this);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ConcurrentDictionary<AddressAsKey, FlatStorageTree?> GetHintWarmStorages()
    {
        ConcurrentDictionary<AddressAsKey, FlatStorageTree?>? storages = Volatile.Read(ref _hintWarmStorages);
        return storages ?? InitializeHintWarmStorages();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ConcurrentDictionary<AddressAsKey, FlatStorageTree?> InitializeHintWarmStorages()
    {
        ConcurrentDictionary<AddressAsKey, FlatStorageTree?> newStorages = new();
        return Interlocked.CompareExchange(ref _hintWarmStorages, newStorages, null) ?? newStorages;
    }

    public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address) => CreateStorageTreeImpl(address);

    private FlatStorageTree CreateStorageTreeImpl(Address address)
    {
        ref FlatStorageTree? storage = ref CollectionsMarshal.GetValueRefOrAddDefault(_storages ??= [], address, out bool exists);
        if (exists) return storage!;

        Hash256 storageRoot = Get(address)?.StorageRoot ?? Keccak.EmptyTreeHash;
        storage = new FlatStorageTree(
            this,
            _warmer,
            _snapshotBundle,
            _configuration,
            storageRoot,
            address);

        return storage;
    }

    public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum)
    {
        if (!_readingParentSlots) CancelHintBal();
        _earlyApplyClosed = true;
        if (_recordsWarmupStats) TrieWarmupStats.EnterRootBatch(OutstandingWarmups);
        // Pinned before the batch writes any storage trie node.
        if (!_trieless) _ = StateTrie;
        return new WriteBatch(this, estimatedAccountNum, _logManager.GetClassLogger<WriteBatch>());
    }

    public void Commit(ulong blockNumber)
    {
        if (_recordsWarmupStats) TrieWarmupStats.EnterCommit();
        _earlyApplyClosed = true;
        _pausePrewarmer = true;
        Interlocked.Increment(ref _hintSequenceId);
        CancelHintBal();

        // With DeferStorageTrieCommit the write batches wrote the storage trees' nodes but not their roots, which are published
        // here, after the block was reported valid; otherwise the batches already published them. The roots must be in the
        // bundle before CollectAndApplySnapshot takes the block's changes. No tree means nothing was written.
        if (!_trieless)
        {
            NodeRecordTrie stateTrie = StateTrie;
            CommitStorageTrees();
            stateTrie.Publish();
        }

        ReleaseStorageTrees();
        _hintWarmStorages?.Clear();
        _warmupWriteSet = null;
        _prefetchedBal = null;

        StateId newStateId = new(blockNumber, RootHash);
        bool shouldAddSnapshot = !_isReadOnly && _currentStateId != newStateId;
        // A snapshot whose trie nodes live in a private buffer must not outlive the bundle that frees that buffer.
        Debug.Assert(!shouldAddSnapshot || !_snapshotBundle.OwnsNodeRecordBuffer, "Snapshots over a private node buffer cannot be added to the repository.");
        // Taken after the roots were published, so the next block's pin also bounds this snapshot's root lookups.
        INodeRecordBufferPin? nextBufferPin = _trieless ? null : _snapshotBundle.NodeRecordBuffer!.PinHead();
        (Snapshot? newSnapshot, TransientResource? cachedResource) = _snapshotBundle.CollectAndApplySnapshot(
            _currentStateId, newStateId, _bufferPin, shouldAddSnapshot, nextBufferPin?.WriteBoundary ?? ulong.MaxValue);
        _bufferPin = nextBufferPin;

        if (shouldAddSnapshot)
        {
            if (_currentStateId != newStateId)
            {
                _commitTarget.AddSnapshot(newSnapshot!, cachedResource!);
            }
            else
            {
                newSnapshot?.Dispose();
                cachedResource?.ReleaseLease();
            }
        }

        _currentStateId = newStateId;
        _pausePrewarmer = false;

        if (_earlyApplier is not null) ReportEarlyApply(blockNumber);
        if (_recordsWarmupStats) ReportWarmupStats(blockNumber);
    }

    private void ReportWarmupStats(ulong blockNumber)
    {
        if (_configuration.TrieWarmupStatsLogging)
        {
            ILogger logger = _logManager.GetClassLogger<FlatWorldStateScope>();
            if (logger.IsInfo) logger.Info($"Trie warmup block={blockNumber} {TrieWarmupStats.TakeBlockLine()}");
        }

        TrieWarmupStats.EnterExecution();
    }

    private void ReportEarlyApply(ulong blockNumber)
    {
        int applied = Interlocked.Exchange(ref _earlyAppliedSlots, 0);
        int reused = Interlocked.Exchange(ref _earlyReusedSlots, 0);
        int restored = Interlocked.Exchange(ref _earlyRestoredSlots, 0);
        int abandoned = Interlocked.Exchange(ref _earlyAbandonedTrees, 0);
        ILogger logger = _logManager.GetClassLogger<FlatWorldStateScope>();
        if (logger.IsDebug) logger.Debug($"Early storage apply block={blockNumber} applied={applied} reused={reused} restored={restored} abandoned={abandoned}");

        _earlyApplier!.BlockCommitted();
        _earlyApplyGeneration++;
        _earlyApplyClosed = !_earlyApplier.FollowsIdleGap();
    }

    private void ReleaseStorageTrees()
    {
        if (_storages is null) return;
        if (_earlyApplier is not null)
        {
            foreach (KeyValuePair<AddressAsKey, FlatStorageTree> storage in _storages) storage.Value.ReleaseTrie();
        }
        _storages.Clear();
    }

    private void CommitStorageTrees()
    {
        if (_storages is not { Count: > 0 }) return;

        using Dictionary<AddressAsKey, FlatStorageTree>.ValueCollection.Enumerator storages = _storages.Values.GetEnumerator();
        do
        {
            if (!storages.MoveNext()) return;
        } while (!storages.Current.HasUncommittedNodes);

        using ArrayPoolList<FlatStorageTree> dirty = new(_storages.Count) { storages.Current };
        while (storages.MoveNext())
        {
            FlatStorageTree storage = storages.Current;
            if (storage.HasUncommittedNodes) dirty.Add(storage);
        }

        if (dirty.Count == 1 || Core.Cpu.RuntimeInformation.IsSingleProcessor)
        {
            foreach (FlatStorageTree storage in dirty) storage.CommitTree();
            return;
        }

        // Publishing only swaps the root index entry and records the root in a concurrent dictionary, so the trees commit independently.
        using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
        ParallelUnbalancedWork.For(0, dirty.Count, Core.Cpu.RuntimeInformation.ParallelOptionsLogicalCores,
            dirty, static (i, trees) =>
            {
                trees[i].CommitTree();
                return trees;
            });
    }

    // Largely same logic as the one for TrieStoreScopeProvider, but more confusing when deduplicated.
    // So I just leave it here.
    private class WriteBatch : IWorldStateScopeProvider.IWorldStateWriteBatch
    {
        private readonly FlatWorldStateScope _scope;
        private readonly ILogger _logger;
        [ThreadStatic] private static Dictionary<AddressAsKey, Account?>? _spareDirtyAccounts;
        [ThreadStatic] private static ConcurrentQueue<(AddressAsKey, Hash256)>? _spareDirtyStorageTrees;

        private readonly Dictionary<AddressAsKey, Account?> _dirtyAccounts;
        private readonly ConcurrentQueue<(AddressAsKey, Hash256)> _dirtyStorageTree;
        // One delegate for every storage batch of the block.
        private readonly Action<Address, Hash256> _markDirty;
        private bool _disposed;
        private bool _collectionsReleased;

        public WriteBatch(FlatWorldStateScope scope, int estimatedAccountCount, ILogger logger)
        {
            _scope = scope;
            _logger = logger;
            _dirtyAccounts = _spareDirtyAccounts ?? [with(estimatedAccountCount)];
            _spareDirtyAccounts = null;
            _dirtyAccounts.EnsureCapacity(estimatedAccountCount);
            _dirtyStorageTree = _spareDirtyStorageTrees ?? new();
            _spareDirtyStorageTrees = null;
            _markDirty = MarkDirty;
        }

        public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated;

        public void Set(Address key, Account? account)
        {
            Debug.Assert(!_disposed);
            _dirtyAccounts[key] = account;

            if (account is null)
            {
                // This may not get called by the storage write batch as the worldstate does not try to update storage
                // at all if the end account is null. This is not a problem for trie, but is a problem for flat.
                // Resolve the storage tree before deleting the account from the flat snapshot: creating it reads
                // the account, and with VerifyWithTrie that read is compared against the trie, which only applies
                // this delete on Dispose. Reading after the delete throws for any account the trie still holds,
                // e.g. the EIP-161 clearing of a pre-existing empty account.
                FlatStorageTree storage = _scope.CreateStorageTreeImpl(key);
                _scope._snapshotBundle.SetAccount(key, account);
                storage.ClearStorage();
                return;
            }

            _scope._snapshotBundle.SetAccount(key, account);
        }

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address address, int estimatedEntries) =>
            _scope
                .CreateStorageTreeImpl(address)
                .CreateWriteBatch(
                    estimatedEntries: estimatedEntries,
                    onRootUpdated: _markDirty);

        private void MarkDirty(Address address, Hash256 storageTreeRootHash)
        {
            Debug.Assert(!_collectionsReleased);
            _dirtyStorageTree.Enqueue((address, storageTreeRootHash));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            bool hadWrites = !_dirtyStorageTree.IsEmpty || _dirtyAccounts.Count > 0;
            try
            {
                while (_dirtyStorageTree.TryDequeue(out (AddressAsKey, Hash256) entry))
                {
                    (AddressAsKey key, Hash256 storageRoot) = entry;
                    ref Account? slot = ref CollectionsMarshal.GetValueRefOrNullRef(_dirtyAccounts, key);
                    bool isDirty = !Unsafe.IsNullRef(ref slot);
                    Account? account = isDirty ? slot : _scope.Get(key);
                    if (account is null)
                    {
                        if (storageRoot == Keccak.EmptyTreeHash) continue;
                        using IWorldStateScopeProvider.IStorageWriteBatch wb = CreateStorageWriteBatch(key.Value, 0);
                        wb.Clear();
                        continue;
                    }
                    account = account.WithChangedStorageRoot(storageRoot);
                    if (isDirty) slot = account;
                    else _dirtyAccounts[key] = account;

                    _scope._snapshotBundle.SetAccount(key, account);

                    Address address = key.Value;
                    OnAccountUpdated?.Invoke(address, new IWorldStateScopeProvider.AccountUpdated(address, account));
                    if (_logger.IsTrace) Trace(address, storageRoot, account);
                }

                OnAccountUpdated = null;

                // The per-account flat writes above already carry intra-block state for subsequent txs; only a
                // normal scope additionally bulk-applies the dirty accounts into the state trie.
                if (!_scope._trieless && _dirtyAccounts.Count > 0)
                {
                    using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = StateTree.CreateAccountEntries(_dirtyAccounts);
                    _scope._stateTrie!.BulkSet(entries, canParallelize: true);
                }
            }
            finally
            {
                _dirtyAccounts.ClearAndTrim();
                _collectionsReleased = true;
                _spareDirtyAccounts = _dirtyAccounts;
                if (_dirtyStorageTree.IsEmpty) _spareDirtyStorageTrees = _dirtyStorageTree;

                if (hadWrites) Interlocked.Increment(ref _scope._hintSequenceId);
                if (_scope._recordsWarmupStats) TrieWarmupStats.EnterExecution();
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            void Trace(Address address, Hash256 storageRoot, Account? account) =>
                _logger.Trace($"Update {address} S {account?.StorageRoot} -> {storageRoot}");
        }
    }
}
