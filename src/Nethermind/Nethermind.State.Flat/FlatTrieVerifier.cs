// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Collections;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.State.Flat;

/// <summary>
/// Verifier for flat DB against trie state.
/// - Hashed mode: Single-pass co-iteration (flat and trie share same sort order)
/// - Preimage mode: Flat re-sorted by hash on disk, then co-iterated like hashed mode
/// </summary>
public partial class FlatTrieVerifier
{
    // Deep enough that account partitions keep enqueuing while workers are stuck on large contracts.
    private const int StorageChannelCapacity = 1024;
    private const int FlatKeyLength = 20;
    private const int PartitionCount = 8;
    private const int AccountSpoolBufferBytes = 64 * 1024 * 1024;
    private const long AccountSpoolLogInterval = 10_000_000;
    private const int VerifiedCodeHashCacheCapacity = 8 * 1024;

    private readonly IFlatDbManager? _flatDbManager;
    private readonly IPersistence? _persistence;
    private readonly IDb? _codeDb;
    private readonly ILogManager _logManager;
    private readonly ILogger _logger;
    private readonly string _scratchDirectory;
    private readonly Lock _verificationLock = new();
    private ClockCache<ValueHash256, int>? _verifiedCodeHashes;
    private bool _verifyCode;

    private readonly int _storageWorkerCount = Math.Max(1, Environment.ProcessorCount - 1);

    private long _accountCount;
    private long _slotCount;
    private long _mismatchedAccount;
    private long _mismatchedSlot;
    private long _missingInFlat;
    private long _missingInTrie;
    private long _hashMismatches;
    private long _missingTrieNodes;
    private long _missingCode;
    private int _busyStorageWorkers;
    private int _offloadedPartitions;

    /// <summary>Creates a verifier without a code database, preserving the diagnostic-only verification path.</summary>
    /// <param name="scratchDirectory">Where preimage mode spools flat state while re-sorting it by hash.</param>
    public FlatTrieVerifier(IFlatDbManager flatDbManager, IPersistence persistence, ILogManager logManager, string scratchDirectory)
        : this(flatDbManager, persistence, logManager, scratchDirectory, null)
    {
    }

    /// <summary>Creates a verifier with the bytecode database used by state-sync verification.</summary>
    /// <param name="scratchDirectory">Where preimage mode spools flat state while re-sorting it by hash.</param>
    /// <param name="codeDb">Contract bytecode keyed by its Keccak hash.</param>
    public FlatTrieVerifier(
        IFlatDbManager flatDbManager,
        IPersistence persistence,
        ILogManager logManager,
        string scratchDirectory,
        IDb? codeDb)
    {
        _flatDbManager = flatDbManager;
        _persistence = persistence;
        _codeDb = codeDb;
        _logManager = logManager;
        _logger = logManager.GetClassLogger<FlatTrieVerifier>();
        _scratchDirectory = scratchDirectory;
    }

    // Internal constructor for testing
    internal FlatTrieVerifier(ILogManager logManager)
    {
        _logManager = logManager;
        _logger = logManager.GetClassLogger<FlatTrieVerifier>();
        _scratchDirectory = Path.GetTempPath();
    }

    /// <summary>Preimage storage slots of one account sorted in memory before spilling to disk.</summary>
    internal int PreimageSlotsInMemory { get; init; } = 1_000_000;

    public VerificationStats Stats => new(
        Interlocked.Read(ref _accountCount),
        Interlocked.Read(ref _slotCount),
        Interlocked.Read(ref _mismatchedAccount),
        Interlocked.Read(ref _mismatchedSlot),
        Interlocked.Read(ref _missingInFlat),
        Interlocked.Read(ref _missingInTrie),
        Interlocked.Read(ref _hashMismatches),
        Interlocked.Read(ref _missingTrieNodes));

    public bool Verify(BlockHeader stateAtBlock, CancellationToken cancellationToken)
    {
        using Lock.Scope _ = _verificationLock.EnterScope();
        ArgumentNullException.ThrowIfNull(_persistence);
        ArgumentNullException.ThrowIfNull(_flatDbManager);

        StateId stateId = new(stateAtBlock);
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        if (reader.CurrentState != stateId)
        {
            _logger.Warn($"With flat, only the persisted state can be verified. Will use current persisted state: {reader.CurrentState}");
            stateId = reader.CurrentState;
        }

        // A concurrent persist can advance the scan reader beyond the bundle's state.
        using ReadOnlySnapshotBundle bundle = _flatDbManager.GatherReadOnlySnapshotBundle(stateId, ReaderFlags.FullScan);
        ReadOnlyStateTrieStoreAdapter trieStore = new(bundle);
        using (IPersistence.IPersistenceReader scanReader = _persistence.CreateReader(ReaderFlags.FullScan))
        {
            if (scanReader.CurrentState == stateId)
                return VerifyCore(reader, trieStore, stateId.StateRoot.ToCommitment(), cancellationToken, verifyCode: false, scanReader);
        }

        return VerifyCore(reader, trieStore, stateId.StateRoot.ToCommitment(), cancellationToken, verifyCode: false);
    }

    /// <summary>Verifies the trie physically written by sync against the requested state root.</summary>
    /// <remarks>
    /// Sync leaves its state pointer unchanged until finalization, so the public verification entry point cannot be used
    /// here: it intentionally falls back to the current persisted state for the admin command. A non-empty requested root
    /// must be present at the persisted root path and hash to that root. The empty root is valid without a root node, or
    /// with a node hashing to the empty root, but still runs the full flat-versus-trie sweep so orphaned flat entries are
    /// rejected.
    /// </remarks>
    internal bool VerifySyncedState(BlockHeader stateAtBlock, CancellationToken cancellationToken)
    {
        using Lock.Scope _ = _verificationLock.EnterScope();
        ArgumentNullException.ThrowIfNull(_persistence);

        ResetCounters(verifyCode: false);
        if (stateAtBlock.StateRoot is not { } stateRoot) return false;

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader(ReaderFlags.Sync);
        if (!PersistedRootMatches(reader, stateRoot)) return false;

        using IPersistence.IPersistenceReader trieReader = _persistence.CreateReader(ReaderFlags.Sync | ReaderFlags.FullScan);
        return VerifyCore(reader, new PersistenceReaderTrieStore(trieReader, null), stateRoot, cancellationToken, verifyCode: true, trieReader);
    }

    /// <summary>Whether the physically stored state trie is compatible with <paramref name="stateRoot"/>.</summary>
    /// <remarks>An empty state is valid with no root node, or with a root node whose RLP hashes to the empty root.</remarks>
    private static bool PersistedRootMatches(IPersistence.IPersistenceReader reader, Hash256 stateRoot)
    {
        ValueHash256 rootHash = default;
        bool rootPresent = reader.TryLoadStateRlp(TreePath.Empty, ReadFlags.None, static (rlp, result) => result[0] = ValueKeccak.Compute(rlp), new Span<ValueHash256>(ref rootHash));
        return !rootPresent ? stateRoot == Keccak.EmptyTreeHash : rootHash == stateRoot.ValueHash256;
    }

    // Internal method for testing with direct components
    internal bool Verify(IPersistence.IPersistenceReader reader, IScopedTrieStore trieStore, Hash256 stateRoot, CancellationToken cancellationToken)
    {
        using Lock.Scope _ = _verificationLock.EnterScope();
        return VerifyCore(reader, trieStore, stateRoot, cancellationToken, verifyCode: false);
    }

    /// <param name="nodeReader">A reader of the same state whose trie columns can be read as stored; given, the state is
    /// verified by <see cref="TryVerifyStreaming"/> when its layout allows.</param>
    private bool VerifyCore(
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        Hash256 stateRoot,
        CancellationToken cancellationToken,
        bool verifyCode,
        IPersistence.IPersistenceReader? nodeReader = null)
    {
        ResetCounters(verifyCode);
        if (nodeReader is not null && TryVerifyStreaming(reader, nodeReader, stateRoot, cancellationToken)) return ReportResult();

        using CancellationTokenSource verificationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken verificationToken = verificationCancellation.Token;

        HashVerifyingTrieStore verifyingTrieStore = new(trieStore, null, this);
        VisitorProgressTracker progressTracker = new("Verify flat", _logManager, printNodes: false);

        Channel<StorageVerificationJob> channel = Channel.CreateBounded<StorageVerificationJob>(
            new BoundedChannelOptions(StorageChannelCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait
            });

        Exception? workerFailure = null;
        Task[] workers = new Task[_storageWorkerCount];
        for (int i = 0; i < _storageWorkerCount; i++)
        {
            workers[i] = Task.Run(
                () => RunStorageWorker(
                    channel.Reader,
                    channel.Writer,
                    reader,
                    verifyingTrieStore,
                    verificationToken,
                    verificationCancellation,
                    failure => Interlocked.CompareExchange(ref workerFailure, failure, null)),
                CancellationToken.None);
        }

        Exception? failure = null;
        try
        {
            if (reader.IsPreimageMode)
            {
                VerifyPreimageMode(reader, verifyingTrieStore, stateRoot, channel.Writer, progressTracker, verificationToken);
            }
            else
            {
                VerifyHashedMode(reader, verifyingTrieStore, stateRoot, channel.Writer, progressTracker, verificationToken);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            channel.Writer.TryComplete(failure);
            if (failure is not null || cancellationToken.IsCancellationRequested)
            {
                verificationCancellation.Cancel();
            }

            try
            {
                Task.WhenAll(workers).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = workerFailure is { } originalWorkerFailure && (failure is null || IsCoordinatedShutdown(failure))
                    ? originalWorkerFailure
                    : failure ?? ex;
            }

            progressTracker.Finish();
        }

        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

        return ReportResult();
    }

    private bool ReportResult()
    {
        VerificationStats stats = Stats;
        if (stats.HashMismatches > 0)
        {
            if (_logger.IsError) _logger.Error($"Hash verification found {stats.HashMismatches} mismatches: stored trie nodes do not hash to the references of their parents");
        }

        bool isOk = stats.MismatchedAccount == 0 && stats.MismatchedSlot == 0 &&
                    stats.MissingInFlat == 0 && stats.MissingInTrie == 0 &&
                    stats.HashMismatches == 0 && stats.MissingTrieNodes == 0 &&
                    Volatile.Read(ref _missingCode) == 0;

        if (!isOk)
        {
            if (_logger.IsWarn) _logger.Warn(
                $"Verification failed: {stats.MismatchedAccount} mismatched accounts, {stats.MismatchedSlot} mismatched slots, " +
                $"{stats.MissingInFlat} missing in flat, {stats.MissingInTrie} missing in trie, " +
                $"{stats.HashMismatches} trie node hash mismatches, {stats.MissingTrieNodes} missing trie nodes, " +
                $"{Volatile.Read(ref _missingCode)} missing or mismatched code entries");
        }

        if (_logger.IsInfo) _logger.Info($"Verification complete. {Stats}");

        return isOk;
    }

    /// <summary>
    /// Starts a run's result counters from zero. When successive runs and all their workers do not overlap, the result
    /// and the final <see cref="Stats"/> describe the current run only.
    /// </summary>
    /// <remarks>
    /// The node keeps one verifier, and its callers run verifications one at a time, so a retry after a failed
    /// verification must not inherit the failed run's counts. Producers, storage workers, and offloaded partitions
    /// are all joined before a run returns, so no task from an earlier run can update a later run's counters. The
    /// storage-worker and offload counters are left alone: their owning task balances each reservation.
    /// </remarks>
    private void ResetCounters(bool verifyCode)
    {
        Interlocked.Exchange(ref _accountCount, 0);
        Interlocked.Exchange(ref _slotCount, 0);
        Interlocked.Exchange(ref _mismatchedAccount, 0);
        Interlocked.Exchange(ref _mismatchedSlot, 0);
        Interlocked.Exchange(ref _missingInFlat, 0);
        Interlocked.Exchange(ref _missingInTrie, 0);
        Interlocked.Exchange(ref _hashMismatches, 0);
        Interlocked.Exchange(ref _missingTrieNodes, 0);
        Interlocked.Exchange(ref _missingCode, 0);
        _verifyCode = verifyCode;
        if (verifyCode)
        {
            (_verifiedCodeHashes ??= new ClockCache<ValueHash256, int>(VerifiedCodeHashCacheCapacity)).Clear();
        }
    }

    /// <summary>
    /// Get partition bounds for parallel verification.
    /// Divides the 256-bit key space into 8 equal ranges based on the first byte.
    /// </summary>
    private static (ValueHash256 start, ValueHash256 end) GetPartitionBounds(int partition)
    {
        byte startByte = (byte)(partition * 32);
        ValueHash256 start = default;
        start.BytesAsSpan[0] = startByte;

        ValueHash256 end;
        if (partition < PartitionCount - 1)
        {
            end = default;
            end.BytesAsSpan[0] = (byte)((partition + 1) * 32);
        }
        else
        {
            // The end is exclusive, so CreateAccountIterator reads the last flat account key apart.
            end = new ValueHash256(Bytes.FromHexString("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"));
        }
        return (start, end);
    }

    /// <summary>
    /// Iterates the flat accounts from <paramref name="startKey"/> to <paramref name="endKey"/>, exclusive, and then the
    /// account at the last flat key when <paramref name="toLastKey"/>.
    /// </summary>
    /// <remarks>
    /// A flat account key keeps the first 20 bytes of the account hash, so the exclusive end of the last range leaves out
    /// the all-0xFF key; it is read with a point lookup instead.
    /// </remarks>
    private static IPersistence.IFlatIterator CreateAccountIterator(IPersistence.IPersistenceReader reader, in ValueHash256 startKey, in ValueHash256 endKey, bool toLastKey)
    {
        byte[]? lastAccount = toLastKey ? reader.GetAccountRaw(LastFlatAccountKey) : null;
        IPersistence.IFlatIterator iterator = reader.CreateAccountIterator(startKey, endKey);
        return lastAccount is null ? iterator : new LastAccountIterator(iterator, lastAccount);
    }

    private static readonly ValueHash256 LastFlatAccountKey = CreateLastFlatAccountKey();

    private static ValueHash256 CreateLastFlatAccountKey()
    {
        ValueHash256 key = default;
        key.BytesAsSpan[..FlatKeyLength].Fill(0xFF);
        return key;
    }

    /// <summary>Iterates <paramref name="inner"/>, then one more account at <see cref="LastFlatAccountKey"/>.</summary>
    private sealed class LastAccountIterator(IPersistence.IFlatIterator inner, byte[] lastAccount) : IPersistence.IFlatIterator
    {
        private bool _onLastAccount;

        public bool MoveNext()
        {
            if (_onLastAccount) return false;
            if (inner.MoveNext()) return true;
            _onLastAccount = true;
            return true;
        }

        public ValueHash256 CurrentKey => _onLastAccount ? LastFlatAccountKey : inner.CurrentKey;
        public ReadOnlySpan<byte> CurrentValue => _onLastAccount ? lastAccount : inner.CurrentValue;
        public void Dispose() => inner.Dispose();
    }

    /// <summary>
    /// Hashed mode: Parallelized single-pass co-iteration across partitions.
    /// </summary>
    private void VerifyHashedMode(
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        Hash256 stateRoot,
        ChannelWriter<StorageVerificationJob> storageWriter,
        VisitorProgressTracker progressTracker,
        CancellationToken cancellationToken)
    {
        Task[] partitionTasks = new Task[PartitionCount];
        for (int i = 0; i < PartitionCount; i++)
        {
            int partition = i;
            partitionTasks[i] = Task.Run(() => VerifyHashedModePartition(partition, reader, trieStore, stateRoot, storageWriter, progressTracker, cancellationToken), cancellationToken);
        }
        Task.WhenAll(partitionTasks).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Verifies a single partition in hashed mode.
    /// </summary>
    private void VerifyHashedModePartition(
        int partition,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        Hash256 stateRoot,
        ChannelWriter<StorageVerificationJob> storageWriter,
        VisitorProgressTracker progressTracker,
        CancellationToken cancellationToken)
    {
        (ValueHash256 startKey, ValueHash256 endKey) = GetPartitionBounds(partition);

        using IPersistence.IFlatIterator flatIter = CreateAccountIterator(reader, startKey, endKey, toLastKey: partition == PartitionCount - 1);
        // Trie node keys are path-ordered, so this forward scan benefits from iterator readahead.
        TrieNodeResolverWithReadFlags readAheadTrieStore = new(trieStore, ReadFlags.HintReadAhead);
        TrieLeafIterator trieIter = new(readAheadTrieStore, stateRoot, LogTrieNodeException, startKey, endKey);

        bool hasFlat = flatIter.MoveNext();
        bool hasTrie = trieIter.MoveNext();

        TreePath progressPath = TreePath.Empty;

        while (hasFlat || hasTrie)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int cmp = CompareHashedKeys(
                hasFlat ? flatIter.CurrentKey : default,
                hasTrie ? trieIter.CurrentPath : default,
                hasFlat,
                hasTrie);

            if (cmp == 0)
            {
                Interlocked.Increment(ref _accountCount);
                if (trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth) != progressPath)
                {
                    progressPath = trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth);
                    progressTracker.OnNodeVisited(progressPath, isStorage: false);
                }
                VerifyAccountMatch(flatIter.CurrentValue, trieIter.CurrentLeaf!, flatIter.CurrentKey, trieIter.CurrentPath, reader.IsPreimageMode, trieStore, storageWriter, cancellationToken);
                hasFlat = flatIter.MoveNext();
                hasTrie = trieIter.MoveNext();
            }
            else if (cmp < 0 || !hasTrie)
            {
                Interlocked.Increment(ref _accountCount);
                Interlocked.Increment(ref _missingInTrie);
                if (_logger.IsWarn) _logger.Warn($"Account in flat not found in trie. FlatKey: {flatIter.CurrentKey}");
                DiagnoseTriePath(trieStore, stateRoot, flatIter.CurrentKey);
                hasFlat = flatIter.MoveNext();
            }
            else
            {
                Interlocked.Increment(ref _accountCount);
                Interlocked.Increment(ref _missingInFlat);
                if (trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth) != progressPath)
                {
                    progressPath = trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth);
                    progressTracker.OnNodeVisited(progressPath, isStorage: false);
                }
                if (_logger.IsWarn) _logger.Warn($"Account in trie not found in flat. TriePath: {trieIter.CurrentPath}");
                hasTrie = trieIter.MoveNext();
            }
        }
    }

    /// <summary>
    /// Preimage mode: re-sorts the flat accounts by address hash, then co-iterates them with the trie leaves.
    /// </summary>
    /// <remarks>
    /// Flat keys preimage accounts by raw address, so its order is unrelated to the trie's. Phase 1 reads only flat,
    /// spooling (address hash → address, account) into one <see cref="SortedSpool"/> under the scratch directory.
    /// Phase 2 walks the spool and the trie in the same order, so the trie is read sequentially instead of by one
    /// root-to-leaf lookup per account, and accounts missing on either side fall out of the merge.
    /// </remarks>
    private void VerifyPreimageMode(
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        Hash256 stateRoot,
        ChannelWriter<StorageVerificationJob> storageWriter,
        VisitorProgressTracker progressTracker,
        CancellationToken cancellationToken)
    {
        string spoolDirectory = Path.Combine(_scratchDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(spoolDirectory);
        try
        {
            using SortedSpool accounts = new(spoolDirectory, AccountSpoolBufferBytes, writerCount: 1, _logManager, cancellationToken)
            {
                FinalMerge = () => { if (_logger.IsInfo) _logger.Info("Merging sorted flat accounts..."); }
            };
            SpoolPreimageAccounts(reader, accounts, cancellationToken);

            using SortedSpool.Cursor flatAccounts = accounts.Read();
            VerifySpooledPreimageAccounts(flatAccounts, trieStore, stateRoot, storageWriter, progressTracker, cancellationToken);
        }
        finally
        {
            Directory.Delete(spoolDirectory, recursive: true);
        }
    }

    /// <summary>
    /// Phase 1 of preimage mode: spools every flat account keyed by its address hash, without reading the trie.
    /// </summary>
    /// <remarks>
    /// The account iterator's upper bound is exclusive, so the all-0xFF address, which holds a balance on mainnet, is
    /// read with a point lookup instead.
    /// </remarks>
    private void SpoolPreimageAccounts(IPersistence.IPersistenceReader reader, SortedSpool accounts, CancellationToken cancellationToken)
    {
        using SortedSpool.Writer writer = accounts.CreateWriter();
        long spooled = 0;
        using (IPersistence.IFlatIterator flatIter = reader.CreateAccountIterator(ValueKeccak.Zero, ValueKeccak.MaxValue))
        {
            while (flatIter.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                SpoolPreimageAccount(writer, flatIter.CurrentKey, flatIter.CurrentValue);
                if (++spooled % AccountSpoolLogInterval == 0 && _logger.IsInfo) _logger.Info($"Sorting flat accounts: {spooled:N0} read");
            }
        }

        Address lastAddress = new("0xffffffffffffffffffffffffffffffffffffffff");
        if (reader.GetAccount(lastAddress) is { } lastAccount)
        {
            ValueHash256 lastAddressKey = ValueKeccak.Zero;
            lastAddress.Bytes.CopyTo(lastAddressKey.BytesAsSpan);
            using ArrayPoolSpan<byte> lastAccountRlp = AccountDecoder.Slim.EncodeToArrayPoolSpan(lastAccount);
            SpoolPreimageAccount(writer, lastAddressKey, lastAccountRlp);
        }
    }

    private static void SpoolPreimageAccount(SortedSpool.Writer writer, in ValueHash256 flatKey, ReadOnlySpan<byte> accountRlp)
    {
        // In preimage mode, flat key contains raw address bytes
        ReadOnlySpan<byte> address = flatKey.Bytes[..FlatKeyLength];
        ValueHash256 addressHash = ValueKeccak.Compute(address);
        Span<byte> record = stackalloc byte[byte.MaxValue];
        address.CopyTo(record);
        accountRlp.CopyTo(record[FlatKeyLength..]);
        writer.Add(addressHash.Bytes, record[..(FlatKeyLength + accountRlp.Length)]);
    }

    /// <summary>
    /// Phase 2 of preimage mode: co-iterates the spooled accounts with the trie leaves, both in address hash order.
    /// </summary>
    private void VerifySpooledPreimageAccounts(
        SortedSpool.Cursor flatAccounts,
        IScopedTrieStore trieStore,
        Hash256 stateRoot,
        ChannelWriter<StorageVerificationJob> storageWriter,
        VisitorProgressTracker progressTracker,
        CancellationToken cancellationToken)
    {
        // Trie node keys are path-ordered, so this forward scan benefits from iterator readahead.
        TrieNodeResolverWithReadFlags readAheadTrieStore = new(trieStore, ReadFlags.HintReadAhead);
        TrieLeafIterator trieIter = new(readAheadTrieStore, stateRoot, LogTrieNodeException);

        bool hasFlat = flatAccounts.MoveNext();
        bool hasTrie = trieIter.MoveNext();

        TreePath progressPath = TreePath.Empty;

        while (hasFlat || hasTrie)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ValueHash256 addressHash = hasFlat ? new ValueHash256(flatAccounts.Key) : default;
            int cmp = CompareStorageKeys(addressHash, hasTrie ? trieIter.CurrentPath : default, hasFlat, hasTrie);

            if (cmp == 0)
            {
                Interlocked.Increment(ref _accountCount);
                if (trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth) != progressPath)
                {
                    progressPath = trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth);
                    progressTracker.OnNodeVisited(progressPath, isStorage: false);
                }
                ValueHash256 flatKey = ValueKeccak.Zero;
                flatAccounts.Value[..FlatKeyLength].CopyTo(flatKey.BytesAsSpan);
                VerifyAccountMatch(flatAccounts.Value[FlatKeyLength..], trieIter.CurrentLeaf!, flatKey, trieIter.CurrentPath, isPreimageMode: true, trieStore, storageWriter, cancellationToken);
                hasFlat = flatAccounts.MoveNext();
                hasTrie = trieIter.MoveNext();
            }
            else if (cmp < 0 || !hasTrie)
            {
                Interlocked.Increment(ref _accountCount);
                Interlocked.Increment(ref _missingInTrie);
                if (_logger.IsWarn) _logger.Warn($"Account in flat not found in trie. Address: {new Address(flatAccounts.Value[..FlatKeyLength])}");
                DiagnoseTriePath(trieStore, stateRoot, addressHash);
                hasFlat = flatAccounts.MoveNext();
            }
            else
            {
                Interlocked.Increment(ref _accountCount);
                Interlocked.Increment(ref _missingInFlat);
                if (trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth) != progressPath)
                {
                    progressPath = trieIter.CurrentPath.Truncate(VisitorProgressTracker.Level3Depth);
                    progressTracker.OnNodeVisited(progressPath, isStorage: false);
                }
                if (_logger.IsWarn) _logger.Warn($"Account in trie not found in flat. TriePath: {trieIter.CurrentPath}");
                hasTrie = trieIter.MoveNext();
            }
        }
    }

    private static int CompareHashedKeys(in ValueHash256 flatKey, in TreePath triePath, bool hasFlat, bool hasTrie) =>
        (hasFlat, hasTrie) switch
        {
            (false, false) => 0,
            (false, true) => 1,
            (true, false) => -1,
            _ => Bytes.BytesComparer.Compare(flatKey.Bytes[..FlatKeyLength], triePath.Path.Bytes[..FlatKeyLength])
        };

    private void VerifyAccountMatch(
        ReadOnlySpan<byte> flatAccountRlp,
        TrieNode trieLeaf,
        in ValueHash256 flatKey,
        in TreePath triePath,
        bool isPreimageMode,
        IScopedTrieStore trieStore,
        ChannelWriter<StorageVerificationJob> storageWriter,
        CancellationToken cancellationToken)
    {
        ReadOnlySpan<byte> trieAccountRlp = trieLeaf.Value.AsSpan();

        RlpReader flatReader = new(flatAccountRlp);
        Account? flatAccount = AccountDecoder.Slim.Decode(ref flatReader, RlpBehaviors.TrustedInput);

        RlpReader trieReader = new(trieAccountRlp);
        Account? trieAccount = AccountDecoder.Instance.Decode(ref trieReader, RlpBehaviors.TrustedInput);

        if (flatAccount != trieAccount)
        {
            Interlocked.Increment(ref _mismatchedAccount);
            if (_logger.IsWarn) _logger.Warn($"Mismatched account. Path: {triePath}. Flat: {flatAccount}, Trie: {trieAccount}");
        }

        if (trieAccount is not null)
        {
            VerifyCode(trieAccount, cancellationToken);
            Hash256 fullPath = triePath.Path.ToCommitment();
            StorageVerificationJob job = new(flatKey, fullPath, trieAccount.StorageRoot, isPreimageMode);
            storageWriter.WriteAsync(job, cancellationToken).AsTask().Wait(cancellationToken);
        }
    }

    private void VerifyCode(Account account, CancellationToken cancellationToken)
    {
        if (!_verifyCode || !account.HasCode) return;
        VerifyCodeHash(account.CodeHash.ValueHash256, cancellationToken);
    }

    private void VerifyCodeHash(in ValueHash256 codeHash, CancellationToken cancellationToken, StreamContext? pending = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_verifiedCodeHashes is { } verifiedCodeHashes && verifiedCodeHashes.TryGet(codeHash, out _)) return;

        if (_codeDb is null)
        {
            ReportCodeFailure(codeHash, null, pending);
            return;
        }

        bool codeMissing;
        int codeLength = 0;
        ValueHash256 actualCodeHash = default;
        Span<byte> code = _codeDb.GetSpan(codeHash.Bytes);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            codeMissing = code.IsNull();
            if (!codeMissing)
            {
                codeLength = code.Length;
                actualCodeHash = ValueKeccak.Compute(code);
            }
        }
        finally
        {
            _codeDb.DangerousReleaseMemory(code);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (codeMissing || actualCodeHash != codeHash)
        {
            ReportCodeFailure(codeHash, codeMissing ? null : actualCodeHash, pending);
            return;
        }

        _verifiedCodeHashes!.Set(codeHash, codeLength);
    }

    private void ReportCodeFailure(in ValueHash256 expected, ValueHash256? actual, StreamContext? pending)
    {
        long count = Interlocked.Increment(ref _missingCode);
        if (!_logger.IsWarn || (pending is not null && count > StorageChannelCapacity)) return;

        // A flat account's code hash is authoritative only once the rebuilt state root matches.
        string warning = _codeDb is null
            ? $"Code verification failed. Code database is unavailable. Expected: {expected}"
            : $"Code verification failed. Expected: {expected}, Actual: {actual?.ToString() ?? "missing"}";
        if (pending is null) _logger.Warn(warning);
        else pending.CodeWarnings.Enqueue(warning);
    }

    private async Task ProcessStorageQueue(
        ChannelReader<StorageVerificationJob> channelReader,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        CancellationToken cancellationToken)
    {
        await foreach (StorageVerificationJob job in channelReader.ReadAllAsync(cancellationToken))
        {
            Interlocked.Increment(ref _busyStorageWorkers);
            try
            {
                if (job.IsPreimageMode)
                {
                    VerifyStoragePreimage(job, reader, trieStore, cancellationToken);
                }
                else
                {
                    VerifyStorageHashed(job, reader, trieStore, cancellationToken);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _busyStorageWorkers);
            }
        }
    }

    private async Task RunStorageWorker(
        ChannelReader<StorageVerificationJob> channelReader,
        ChannelWriter<StorageVerificationJob> channelWriter,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        CancellationToken cancellationToken,
        CancellationTokenSource verificationCancellation,
        Action<Exception> recordFailure)
    {
        try
        {
            await ProcessStorageQueue(channelReader, reader, trieStore, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!IsCoordinatedShutdown(ex))
            {
                recordFailure(ex);
                channelWriter.TryComplete(ex);
                verificationCancellation.Cancel();
            }

            throw;
        }
    }

    private static bool IsCoordinatedShutdown(Exception exception) =>
        exception is OperationCanceledException or ChannelClosedException ||
        exception is AggregateException aggregate && aggregate.InnerExceptions.All(IsCoordinatedShutdown);

    private void VerifyEmptyStorage(StorageVerificationJob job, IPersistence.IPersistenceReader reader)
    {
        using IPersistence.IFlatIterator flatIter = reader.CreateStorageIterator(job.FlatAccountKey, ValueKeccak.Zero, ValueKeccak.MaxValue);
        while (flatIter.MoveNext())
        {
            if (!IsZeroValue(flatIter.CurrentValue))
            {
                Interlocked.Increment(ref _slotCount);
                Interlocked.Increment(ref _missingInTrie);
                if (_logger.IsWarn) _logger.Warn($"Orphaned flat storage for empty-root account. Account: {job.FlatAccountKey}, Slot: {flatIter.CurrentKey}");
            }
        }
    }

    private void VerifyStorageHashed(
        StorageVerificationJob job,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        CancellationToken cancellationToken)
    {
        if (job.StorageRoot == Keccak.EmptyTreeHash)
        {
            VerifyEmptyStorage(job, reader);
            return;
        }

        HashVerifyingTrieStore storageTrieStore = (HashVerifyingTrieStore)trieStore.GetStorageTrieNodeResolver(job.TrieAccountPath);

        // A single whale contract otherwise pins one worker for the whole channel drain.
        if (ShouldSplitStorage(storageTrieStore, job.StorageRoot))
        {
            VerifyStorageHashedPartitioned(job, reader, storageTrieStore, cancellationToken);
        }
        else
        {
            VerifyStorageHashedRange(job, reader, storageTrieStore, ValueKeccak.Zero, ValueKeccak.MaxValue, endExclusive: false, cancellationToken);
        }

    }

    /// <summary>
    /// Verifies a large storage trie partition by partition, offloading partitions to spare threads
    /// only while other storage workers are idle.
    /// </summary>
    /// <remarks>
    /// Deciding per partition rather than once per job lets a whale dequeued while every worker is busy
    /// run sequentially, then fan out the moment other workers go idle — the single-worker tail this
    /// targets. The offload cap is checked at reservation time only, so concurrency can transiently
    /// exceed the pool size by at most the partition count. Like the account partitions, the ranges
    /// exclude a slot hashed to exactly 0xFF…FF (probability 2⁻²⁵⁶).
    /// </remarks>
    private void VerifyStorageHashedPartitioned(
        StorageVerificationJob job,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore storageTrieStore,
        CancellationToken cancellationToken)
    {
        Task[]? offloaded = null;
        int offloadedCount = 0;
        bool loopCompleted = false;
        try
        {
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                (ValueHash256 startKey, ValueHash256 endKey) = GetPartitionBounds(partition);
                if (TryReserveOffloadSlot())
                {
                    offloaded ??= new Task[PartitionCount];
                    // No token on Task.Run: a task canceled before it starts would skip the
                    // finally and leak the offload slot.
                    offloaded[offloadedCount++] = Task.Run(() =>
                    {
                        try
                        {
                            VerifyStorageHashedRange(job, reader, storageTrieStore, startKey, endKey, endExclusive: true, cancellationToken);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _offloadedPartitions);
                        }
                    }, CancellationToken.None);
                }
                else
                {
                    VerifyStorageHashedRange(job, reader, storageTrieStore, startKey, endKey, endExclusive: true, cancellationToken);
                }
            }

            loopCompleted = true;
        }
        finally
        {
            // Offloaded partitions share this job's reader and stats — never let them outlive this frame.
            if (offloaded is not null)
            {
                try
                {
                    Task.WaitAll(offloaded.AsSpan(0, offloadedCount));
                }
                catch (Exception ex) when (!loopCompleted)
                {
                    // An inline partition is already unwinding — keep it as the root cause. On
                    // cancellation both sides throw alike, so logging would only add shutdown noise.
                    if (!cancellationToken.IsCancellationRequested && _logger.IsWarn)
                        _logger.Warn($"Offloaded storage partition failed: {ex}");
                }
            }
        }
    }

    /// <summary>
    /// Reserves one partition-offload slot if some storage workers are currently idle.
    /// </summary>
    private bool TryReserveOffloadSlot()
    {
        if (Interlocked.Increment(ref _offloadedPartitions) + Volatile.Read(ref _busyStorageWorkers) > _storageWorkerCount)
        {
            Interlocked.Decrement(ref _offloadedPartitions);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Decides whether a storage trie is large enough to verify partitioned.
    /// </summary>
    /// <remarks>
    /// Storage leaves at these depths never inline (their HP-encoded key alone is 32 bytes of RLP), so
    /// one full branch level means merely ~50+ slots; two full levels (all 256 depth-2 prefixes
    /// occupied) imply thousands, enough that the partitioning overhead is noise. Purely a size
    /// heuristic — splitting is range-based and correct regardless of the root shape.
    /// </remarks>
    internal static bool ShouldSplitStorage(IScopedTrieStore storageTrieStore, Hash256 storageRoot)
    {
        TreePath rootPath = TreePath.Empty;
        if (!TryResolveBranch(storageTrieStore, rootPath, storageRoot, out TrieNode root)) return false;

        for (int i = 0; i < 16; i++)
        {
            // A null child hash means the child is either absent or inlined — both imply a small subtree.
            if (root.GetChildHash(i) is not Hash256 childHash) return false;
            if (!TryResolveBranch(storageTrieStore, rootPath.Append(i), childHash, out TrieNode child)) return false;

            for (int j = 0; j < 16; j++)
            {
                if (child.GetChildHash(j) is null) return false;
            }
        }

        return true;
    }

    private static bool TryResolveBranch(IScopedTrieStore store, in TreePath path, Hash256 hash, out TrieNode node)
    {
        node = store.FindCachedOrUnknown(path, hash);
        try
        {
            node.ResolveNode(store, path);
        }
        catch (TrieNodeException)
        {
            // Benign to swallow: the co-iteration resolves the same node again and reports through LogTrieNodeException.
            return false;
        }

        return node.IsBranch;
    }

    /// <summary>
    /// Verifies one slot-key range of a storage trie by co-iterating flat and trie leaves.
    /// </summary>
    /// <remarks>
    /// The flat iterator's end bound is inclusive while <see cref="TrieLeafIterator"/>'s is exclusive;
    /// <paramref name="endExclusive"/> drops the flat entry equal to <paramref name="endKey"/> so
    /// partitioned calls cover disjoint [start, end) ranges on both sides.
    /// </remarks>
    private void VerifyStorageHashedRange(
        in StorageVerificationJob job,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore storageTrieStore,
        in ValueHash256 startKey,
        in ValueHash256 endKey,
        bool endExclusive,
        CancellationToken cancellationToken)
    {
        using IPersistence.IFlatIterator flatIter = reader.CreateStorageIterator(job.FlatAccountKey, startKey, endKey);
        // Partitioned (whale) scans are long enough for iterator readahead to win; small tries stay on
        // point gets since readahead iterator seeks skip the bloom filter.
        TrieLeafIterator trieIter = endExclusive
            ? new(new TrieNodeResolverWithReadFlags(storageTrieStore, ReadFlags.HintReadAhead), job.StorageRoot, LogTrieNodeException, startKey, endKey)
            : new(storageTrieStore, job.StorageRoot, LogTrieNodeException);

        bool hasFlat = MoveNextFlat(flatIter, endExclusive, endKey);
        bool hasTrie = trieIter.MoveNext();

        while (hasFlat || hasTrie)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int cmp = CompareStorageKeys(
                hasFlat ? flatIter.CurrentKey : default,
                hasTrie ? trieIter.CurrentPath : default,
                hasFlat,
                hasTrie);

            if (cmp == 0)
            {
                Interlocked.Increment(ref _slotCount);
                VerifySlotMatch(flatIter.CurrentValue, trieIter.CurrentLeaf!, job.FlatAccountKey, flatIter.CurrentKey);
                hasFlat = MoveNextFlat(flatIter, endExclusive, endKey);
                hasTrie = trieIter.MoveNext();
            }
            else if (cmp < 0 || !hasTrie)
            {
                Interlocked.Increment(ref _slotCount);
                if (!IsZeroValue(flatIter.CurrentValue))
                {
                    Interlocked.Increment(ref _missingInTrie);
                    if (_logger.IsWarn) _logger.Warn($"Storage slot in flat not in trie. Account: {job.FlatAccountKey}, Slot: {flatIter.CurrentKey}");
                    DiagnoseTriePath(storageTrieStore, job.StorageRoot, flatIter.CurrentKey);
                }
                hasFlat = MoveNextFlat(flatIter, endExclusive, endKey);
            }
            else
            {
                Interlocked.Increment(ref _slotCount);
                Interlocked.Increment(ref _missingInFlat);
                if (_logger.IsWarn) _logger.Warn($"Storage slot in trie not in flat. Account: {job.FlatAccountKey}, TriePath: {trieIter.CurrentPath}");
                hasTrie = trieIter.MoveNext();
            }
        }
    }

    private static bool MoveNextFlat(IPersistence.IFlatIterator flatIter, bool endExclusive, in ValueHash256 endKey) =>
        flatIter.MoveNext() && (!endExclusive || flatIter.CurrentKey < endKey);

    /// <summary>
    /// Verifies a preimage-keyed storage by co-iterating its flat slots, re-sorted by slot hash, with the trie leaves.
    /// </summary>
    /// <remarks>
    /// Flat keys preimage storage by raw slot, so its order is unrelated to the trie's; <see cref="HashSortedSlotPool"/>
    /// re-sorts it within bounded memory. A slot only in the pool is missing in trie and is reported by slot; a leaf
    /// only in the trie is missing in flat and is reported by its slot hash.
    /// </remarks>
    private void VerifyStoragePreimage(
        StorageVerificationJob job,
        IPersistence.IPersistenceReader reader,
        IScopedTrieStore trieStore,
        CancellationToken cancellationToken)
    {
        // Empty storage root — any flat entries are orphans
        if (job.StorageRoot == Keccak.EmptyTreeHash)
        {
            VerifyEmptyStorage(job, reader);
            return;
        }

        HashVerifyingTrieStore storageTrieStore = (HashVerifyingTrieStore)trieStore.GetStorageTrieNodeResolver(job.TrieAccountPath);

        using HashSortedSlotPool flatSlots = new(_scratchDirectory, _logManager, cancellationToken) { MaxInMemoryEntries = PreimageSlotsInMemory };
        using (IPersistence.IFlatIterator flatIter = reader.CreateStorageIterator(job.FlatAccountKey, ValueKeccak.Zero, ValueKeccak.MaxValue))
        {
            while (flatIter.MoveNext())
            {
                cancellationToken.ThrowIfCancellationRequested();
                flatSlots.Add(flatIter.CurrentKey, flatIter.CurrentValue);
            }
        }
        flatSlots.CompleteAdding();

        TrieLeafIterator trieIter = new(storageTrieStore, job.StorageRoot, LogTrieNodeException);

        bool hasFlat = flatSlots.MoveNext();
        bool hasTrie = trieIter.MoveNext();

        while (hasFlat || hasTrie)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int cmp = CompareStorageKeys(
                hasFlat ? flatSlots.SlotHash : default,
                hasTrie ? trieIter.CurrentPath : default,
                hasFlat,
                hasTrie);

            if (cmp == 0)
            {
                Interlocked.Increment(ref _slotCount);
                VerifySlotMatch(flatSlots.Value, trieIter.CurrentLeaf!, job.FlatAccountKey, flatSlots.Slot);
                hasFlat = flatSlots.MoveNext();
                hasTrie = trieIter.MoveNext();
            }
            else if (cmp < 0 || !hasTrie)
            {
                Interlocked.Increment(ref _slotCount);
                if (!IsZeroValue(flatSlots.Value))
                {
                    Interlocked.Increment(ref _missingInTrie);
                    if (_logger.IsWarn) _logger.Warn($"Storage slot in flat not in trie. Account: {job.FlatAccountKey}, Slot: {flatSlots.Slot}");
                    DiagnoseTriePath(storageTrieStore, job.StorageRoot, flatSlots.SlotHash);
                }
                hasFlat = flatSlots.MoveNext();
            }
            else
            {
                Interlocked.Increment(ref _slotCount);
                Interlocked.Increment(ref _missingInFlat);
                if (_logger.IsWarn) _logger.Warn($"Storage slot in trie not in flat. Account: {job.FlatAccountKey}, TriePath: {trieIter.CurrentPath}");
                hasTrie = trieIter.MoveNext();
            }
        }

    }

    private static int CompareStorageKeys(in ValueHash256 flatKey, in TreePath triePath, bool hasFlat, bool hasTrie) =>
        (hasFlat, hasTrie) switch
        {
            (false, false) => 0,
            (false, true) => 1,
            (true, false) => -1,
            _ => Bytes.BytesComparer.Compare(flatKey.Bytes, triePath.Path.Bytes)
        };

    private void VerifySlotMatch(ReadOnlySpan<byte> flatValue, TrieNode trieLeaf, in ValueHash256 accountKey, in ValueHash256 slotKey)
    {
        ReadOnlySpan<byte> trieValue = trieLeaf.Value.AsSpan();
        if (trieValue.IsEmpty)
        {
            if (IsZeroValue(flatValue)) return;
            Interlocked.Increment(ref _mismatchedSlot);
            if (_logger.IsWarn) _logger.Warn($"Mismatched slot (trie empty). Account: {accountKey}, Slot: {slotKey}");
            return;
        }

        RlpReader ctx = new(trieValue);
        byte[] decodedTrieValue = ctx.DecodeByteArray<OffFlag>();

        ReadOnlySpan<byte> flatTrimmed = flatValue.WithoutLeadingZeros();
        ReadOnlySpan<byte> trieTrimmed = decodedTrieValue.AsSpan().WithoutLeadingZeros();

        if (!Bytes.AreEqual(flatTrimmed, trieTrimmed))
        {
            Interlocked.Increment(ref _mismatchedSlot);
            if (_logger.IsWarn) _logger.Warn($"Mismatched slot. Account: {accountKey}, Slot: {slotKey}. Flat: {flatTrimmed.ToHexString()}, Trie: {trieTrimmed.ToHexString()}");
        }
    }

    private static bool IsZeroValue(ReadOnlySpan<byte> value) =>
        value.IsEmpty || value.WithoutLeadingZeros().IsEmpty;

    private void LogTrieNodeException(TrieNodeException ex)
    {
        Interlocked.Increment(ref _missingTrieNodes);
        if (_logger.IsWarn) _logger.Warn($"TrieLeafIterator encountered exception: {ex.Message}");
    }

    /// <summary>
    /// Diagnostic traversal when flat entry exists but trie lookup fails.
    /// Walks the trie path showing node type, hash, and whether RLP is available/valid.
    /// </summary>
    private void DiagnoseTriePath(
        IScopedTrieStore trieStore,
        Hash256 stateRoot,
        in ValueHash256 flatKey)
    {
        if (_logger.IsInfo) _logger.Info($"=== Diagnosing trie path for flat key {flatKey} ===");

        TreePath currentPath = TreePath.Empty;
        TrieNode? currentNode = trieStore.FindCachedOrUnknown(currentPath, stateRoot);
        Hash256? expectedHash = stateRoot;

        while (currentNode is not null)
        {
            bool isInline = expectedHash is null;

            // Resolve the node (loads RLP for non-inline, no-op for already resolved inline nodes)
            try
            {
                currentNode.ResolveNode(trieStore, currentPath);
            }
            catch (TrieNodeException ex)
            {
                if (_logger.IsWarn) _logger.Warn($"  Path: {currentPath} | Failed to resolve: {ex.Message}");
                ScanRemainingPathWithZeroHash(trieStore, currentPath, flatKey);
                return;
            }

            // Verify hash only for non-inline nodes
            if (!isInline)
            {
                bool hashValid = currentNode.Keccak == expectedHash;
                string branchChildren = "";
                if (currentNode.IsBranch)
                {
                    // Plot its child information, is it exist, is it in DB or missing.
                    branchChildren = $"| Branch children: {string.Join("", Enumerable.Range(0, 16).Select((idx) =>
                    {
                        TreePath childPath = currentPath.Append(idx);
                        TrieNode? child = currentNode.GetChildWithChildPath(trieStore, ref childPath, idx);
                        if (child is null) return ".";

                        try
                        {
                            child.ResolveNode(trieStore, childPath);
                            return "X";
                        }
                        catch (TrieNodeException)
                        {
                            return "E";
                        }
                    }))}";
                }
                if (_logger.IsInfo) _logger.Info($"  Path: {currentPath} | Type: {currentNode.NodeType} | Hash: {expectedHash!.ToShortString()} | HashValid: {hashValid} {branchChildren}");
            }
            else
            {
                if (_logger.IsInfo) _logger.Info($"  Path: {currentPath} | Type: {currentNode.NodeType} | Inline node (no hash)");
            }

            // Navigate based on node type
            TreePath fullPath = new(flatKey, 64);
            switch (currentNode.NodeType)
            {
                case NodeType.Branch:
                    int nibble = fullPath[currentPath.Length];

                    if (currentNode.IsChildNull(nibble))
                    {
                        TreePath nullChildPath = currentPath.Append(nibble);
                        if (_logger.IsWarn) _logger.Warn($"  -> Branch child {nibble:X} is null");
                        if (_logger.IsWarn) _logger.Warn($"  -> Remaining nibbles: {64 - nullChildPath.Length}");
                        ScanRemainingPathWithZeroHash(trieStore, nullChildPath, flatKey);
                        return;
                    }

                    // Get next hash (null for inline nodes) and then get the actual child node
                    expectedHash = currentNode.GetChildHash(nibble);
                    currentPath.AppendMut(nibble);
                    currentNode = currentNode.GetChildWithChildPath(trieStore, ref currentPath, nibble);
                    break;

                case NodeType.Extension:
                    byte[] key = currentNode.Key!;
                    if (_logger.IsInfo) _logger.Info($"  -> Extension key: {TreePath.FromNibble(key ?? [])}");

                    // Check if path matches (only if we haven't passed target)
                    if (currentPath.Length < 64)
                    {
                        for (int i = 0; i < key!.Length && currentPath.Length + i < 64; i++)
                        {
                            if (key[i] != fullPath[currentPath.Length + i])
                            {
                                if (_logger.IsWarn) _logger.Warn($"  -> Extension key mismatch at position {i}: expected {fullPath[currentPath.Length + i]:X}, got {key[i]:X}");
                                ScanRemainingPathWithZeroHash(trieStore, currentPath, flatKey);
                                return;
                            }
                        }
                    }

                    // Get next hash (null for inline nodes) and then get the actual child node
                    expectedHash = currentNode.GetChildHash(0);
                    currentPath.AppendMut(key);
                    currentNode = currentNode.GetChildWithChildPath(trieStore, ref currentPath, 0);
                    break;

                case NodeType.Leaf:
                    if (_logger.IsInfo) _logger.Info($"  -> Found leaf with key:  {TreePath.FromNibble(currentNode.Key ?? [])}");
                    if (_logger.IsInfo) _logger.Info($"  -> Full leaf path: {currentPath.Append(currentNode.Key ?? [])}");
                    return;

                default:
                    if (_logger.IsWarn) _logger.Warn($"  -> Unknown node type: {currentNode.NodeType}");
                    ScanRemainingPathWithZeroHash(trieStore, currentPath, flatKey);
                    return;
            }
        }

        if (_logger.IsInfo) _logger.Info($"  -> Traversal ended with null node at path {currentPath}");

        // Continue scanning remaining path with zero hash to see what's stored
        ScanRemainingPathWithZeroHash(trieStore, currentPath, flatKey);
    }

    /// <summary>
    /// Scans remaining path nibbles using Keccak.Zero to see what data is stored
    /// at each position. This helps diagnose cases where hash-based lookup fails.
    /// </summary>
    private void ScanRemainingPathWithZeroHash(
        IScopedTrieStore trieStore,
        TreePath currentPath,
        in ValueHash256 flatKey)
    {
        const int lookupLimit = 16; // Limit lookup, make it less verbose.
        if (currentPath.Length >= lookupLimit)
            return;

        if (_logger.IsInfo) _logger.Info($"  -> Scanning remaining path with zero hash...");

        TreePath fullPath = new(flatKey, 64);
        while (currentPath.Length < lookupLimit)
        {
            int nibble = fullPath[currentPath.Length];
            currentPath = currentPath.Append(nibble);

            byte[]? zeroHashRlp = trieStore.TryLoadRlp(currentPath, Keccak.Zero, ReadFlags.None);
            if (zeroHashRlp is not null)
            {
                Hash256 actualHash = Keccak.Compute(zeroHashRlp);
                if (_logger.IsInfo) _logger.Info($"  Path: {currentPath} | ZeroHash lookup found data | ActualHash: {actualHash.ToShortString()}");

                // Try to decode and show node info
                TrieNode node = new(NodeType.Unknown, actualHash, zeroHashRlp);
                try
                {
                    node.ResolveNode(trieStore, currentPath);
                    if (_logger.IsInfo) _logger.Info($"    -> Type: {node.NodeType}, Key: {node.Key?.ToHexString() ?? "null"}");
                }
                catch (TrieNodeException ex)
                {
                    if (_logger.IsWarn) _logger.Warn($"    -> Failed to resolve: {ex.Message}");
                }
            }
            else
            {
                if (_logger.IsInfo) _logger.Info($"  Path: {currentPath} | ZeroHash lookup: nothing");
            }
        }
    }

    private readonly record struct StorageVerificationJob(
        ValueHash256 FlatAccountKey,
        Hash256 TrieAccountPath,
        Hash256 StorageRoot,
        bool IsPreimageMode);

    public readonly record struct VerificationStats(
        long AccountCount,
        long SlotCount,
        long MismatchedAccount,
        long MismatchedSlot,
        long MissingInFlat,
        long MissingInTrie,
        long HashMismatches,
        long MissingTrieNodes)
    {
        public override string ToString() =>
            $"Accounts={AccountCount}, Slots={SlotCount}, MismatchedAccounts={MismatchedAccount}, " +
            $"MismatchedSlots={MismatchedSlot}, MissingInFlat={MissingInFlat}, MissingInTrie={MissingInTrie}, " +
            $"HashMismatches={HashMismatches}, MissingTrieNodes={MissingTrieNodes}";
    }

    /// <summary>
    /// Read-only trie store over the trie nodes held by a persistence reader.
    /// </summary>
    private sealed class PersistenceReaderTrieStore(IPersistence.IPersistenceReader reader, Hash256? address) : AbstractMinimalTrieStore
    {
        public override TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);

        public override byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
        {
            byte[]? rlp = null;
            _ = address is null
                ? reader.TryLoadStateRlp(path, hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp))
                : reader.TryLoadStorageRlp(address.ValueHash256, path, hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
            return rlp;
        }

        public override ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? storageAddress) =>
            storageAddress is null ? this : new PersistenceReaderTrieStore(reader, storageAddress);
    }

    /// <summary>
    /// Wrapper around IScopedTrieStore that verifies every node it serves hashes to the reference it was requested by,
    /// counting mismatches of the account trie and of every storage trie into the owning verifier's stats.
    /// </summary>
    /// <remarks>
    /// A path-keyed store returns whatever node sits at a path, so a node left behind by an older state is served for
    /// a newer parent's reference unless rehashed here. Counted per load, not per distinct node — re-descents
    /// re-verify and re-count the same corrupt node.
    /// </remarks>
    private sealed class HashVerifyingTrieStore(IScopedTrieStore inner, Hash256? address, FlatTrieVerifier owner) : IScopedTrieStore
    {
        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash)
        {
            TrieNode node = inner.FindCachedOrUnknown(path, hash);
            // Cached and snapshot nodes are served by path without a load, so their own hash is the only check.
            if (node.Keccak is { } keccak && keccak != hash)
            {
                RecordMismatch(hash, keccak.ValueHash256, path);
            }
            return node;
        }

        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
        {
            byte[]? rlp = inner.LoadRlp(path, hash, flags);
            if (rlp is not null)
            {
                VerifyHash(rlp, hash, path);
            }
            return rlp;
        }

        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
        {
            byte[]? rlp = inner.TryLoadRlp(path, hash, flags);
            if (rlp is not null && hash != Keccak.Zero)
            {
                VerifyHash(rlp, hash, path);
            }
            return rlp;
        }

        private void VerifyHash(byte[] rlp, Hash256 expectedHash, in TreePath path)
        {
            ValueHash256 computed = ValueKeccak.Compute(rlp);
            if (computed != expectedHash.ValueHash256)
            {
                RecordMismatch(expectedHash, computed, path);
            }
        }

        private void RecordMismatch(Hash256 expectedHash, in ValueHash256 actualHash, in TreePath path)
        {
            Interlocked.Increment(ref owner._hashMismatches);
            if (owner._logger.IsError)
            {
                owner._logger.Error(address is null
                    ? $"Hash mismatch at path {path}: expected {expectedHash.ToShortString()}, computed {actualHash.ToShortString()}"
                    : $"Hash mismatch at path {address}:{path}: expected {expectedHash.ToShortString()}, computed {actualHash.ToShortString()}");
            }
        }

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) =>
            address is null
                ? this
                : new HashVerifyingTrieStore((IScopedTrieStore)inner.GetStorageTrieNodeResolver(address), address, owner);

        public INodeStorage.KeyScheme Scheme => inner.Scheme;

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) =>
            inner.BeginCommit(root, writeFlags);


    }
}
