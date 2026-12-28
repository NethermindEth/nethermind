// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Headers;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Utils;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap.V1;
using Nethermind.State;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Synchronization.Test.ParallelSync;
using Nethermind.Trie.PruningTrieStore;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.FastSync;

public abstract class StateSyncFeedTestsBase(
    int defaultPeerCount = 1,
    int defaultPeerMaxRandomLatency = 0)
{
    public const int TimeoutLength = 60000;
    private const int DrainTimeoutLength = 10000;

    // Chain length used for test block trees, use a constant to avoid shared state
    private const int TestChainLength = 100;

    protected ILogger _logger;
    protected ILogManager _logManager = null!;

    public static (string Name, Action<StateTree, ITrieStore, IDb> Action)[] Scenarios => TrieScenarios.Scenarios;

    protected virtual bool UseFlatDb => false;

    [SetUp]
    public void Setup()
    {
        _logManager = LimboLogs.Instance;
        _logger = LimboTraceLogger.Instance;
        TrieScenarios.InitOnce();
    }

    [TearDown]
    public void TearDown() =>
        (_logger.UnderlyingLogger as ConsoleAsyncLogger)?.Flush();

    protected static StorageTree SetStorage(ITrieStore trieStore, byte i, Address address)
    {
        StorageTree remoteStorageTree = new(trieStore.GetTrieStore(address), Keccak.EmptyTreeHash, LimboLogs.Instance);
        for (int j = 0; j < i; j++) remoteStorageTree.Set((UInt256)j, [(byte)j, i]);

        remoteStorageTree.Commit();
        return remoteStorageTree;
    }

    protected IContainer PrepareDownloader(RemoteDbContext remote, Action<SyncPeerMock>? mockMutator = null, int syncDispatcherAllocateTimeoutMs = 10, Action<ContainerBuilder>? configureBuilder = null, bool useFlatDb = false)
    {
        SyncPeerMock[] syncPeers = new SyncPeerMock[defaultPeerCount];
        for (int i = 0; i < defaultPeerCount; i++)
        {
            Node node = new(TestItem.PublicKeys[i], $"127.0.0.{i}", 30302, true)
            {
                EthDetails = "eth68",
            };
            SyncPeerMock mock = new(remote.StateDb, remote.CodeDb, node: node, maxRandomizedLatencyMs: defaultPeerMaxRandomLatency);
            mockMutator?.Invoke(mock);
            syncPeers[i] = mock;
        }

        ContainerBuilder builder = BuildTestContainerBuilder(remote, syncDispatcherAllocateTimeoutMs, useFlatDb)
            .AddSingleton<SyncPeerMock[]>(syncPeers);

        configureBuilder?.Invoke(builder);

        builder.RegisterBuildCallback((ctx) =>
        {
            IBlockTree blockTree = ctx.Resolve<IBlockTree>();
            ISyncPeerPool peerPool = ctx.Resolve<ISyncPeerPool>();
            foreach (SyncPeerMock syncPeer in syncPeers)
            {
                // Set per-test block tree to avoid race conditions during parallel execution
                syncPeer.SetBlockTree(blockTree);
                peerPool.AddPeer(syncPeer);
            }
        });

        return builder.Build();
    }

    protected ContainerBuilder BuildTestContainerBuilder(RemoteDbContext remote, int syncDispatcherAllocateTimeoutMs = 10, bool useFlatDb = false)
    {
        useFlatDb |= UseFlatDb;
        ContainerBuilder containerBuilder = new ContainerBuilder()
            // These tests exercise the patricia state-sync feed (trie-node download) directly and verify via
            // PatriciaSnapTrieFactory/LocalDbContext, so they pin the patricia backend unless flat is requested.
            .AddModule(new TestNethermindModule(new ConfigProvider(new SyncConfig()
            {
                FastSync = true,
                SnapSync = useFlatDb
            }, new FlatDbConfig { Enabled = useFlatDb })))
            .AddDecorator<ISyncConfig>((_, syncConfig) => // Need to be a decorator because `TestEnvironmentModule` override `SyncDispatcherAllocateTimeoutMs` for other tests, but we need specific value.
            {
                syncConfig.SyncDispatcherAllocateTimeoutMs = syncDispatcherAllocateTimeoutMs; // there is a test for requested nodes which get affected if allocate timeout
                return syncConfig;
            })
            .AddSingleton<ILogManager>(_logManager)
            .AddKeyedSingleton<IDb>(DbNames.Code, (_) => new TestMemDb())

            // Use factory function to make it lazy in case test need to replace IBlockTree
            // Cache key includes type name so different inherited test classes don't share the same blocktree
            .AddSingleton<IBlockTree>((ctx) => CachedBlockTreeBuilder.BuildCached(
                $"{GetType().Name}{remote.StateTree.RootHash}{TestChainLength}",
                () => Build.A.BlockTree().WithStateRoot(remote.StateTree.RootHash).OfChainLength(TestChainLength)))

            .Add<SafeContext>()

            // State DB and INodeStorage are needed by SynchronizerModule components (e.g. PathNodeRecovery)
            .AddKeyedSingleton<IDb>(DbNames.State, (_) => new AtomicTestMemDb())
            .AddSingleton<INodeStorage>((ctx) => new NodeStorage(ctx.ResolveNamed<IDb>(DbNames.State)))

            // Substitute the sync mode selector so StateSyncRunner.RunStateSyncRounds'
            // WaitUntilMode(StateNodes) returns immediately in tests rather than
            // blocking on real MultiSyncModeSelector state transitions.
            .AddSingleton<ISyncModeSelector>(static _ =>
            {
                ISyncModeSelector selector = Substitute.For<ISyncModeSelector>();
                selector.Current.Returns(SyncMode.StateNodes);
                return selector;
            })

            // Substitute progress resolver + beacon strategy so StateSyncPrecursorWait's
            // close-to-head poll returns immediately in tests.
            .AddSingleton<ISyncProgressResolver>(static _ =>
            {
                ISyncProgressResolver resolver = Substitute.For<ISyncProgressResolver>();
                resolver.FindBestHeader().Returns(0UL);
                resolver.FindBestFullState().Returns(0UL);
                return resolver;
            })
            .AddSingleton<IBeaconSyncStrategy>(static _ =>
            {
                IBeaconSyncStrategy strategy = Substitute.For<IBeaconSyncStrategy>();
                strategy.GetTargetBlockHeight().Returns((ulong?)0UL);
                return strategy;
            });

        if (useFlatDb)
        {
            containerBuilder.AddSingleton<IStateSyncTestOperation, FlatLocalDbContext>();
        }
        else
        {
            containerBuilder
                .AddSingleton<ISnapTrieFactory, PatriciaSnapTrieFactory>()
                .AddSingleton<IStateSyncTestOperation, LocalDbContext>();
        }

        containerBuilder.RegisterBuildCallback((ctx) =>
        {
            ctx.Resolve<ISyncPeerPool>().Start();
        });

        return containerBuilder;
    }

    /// <summary>Runs a round until <paramref name="reached"/> completes, then cancels the round and waits until it drains.</summary>
    protected async Task ActivateUntil(SafeContext safeContext, Task reached)
    {
        using CancellationTokenSource roundCancellation = CancellationTokenSource.CreateLinkedTokenSource(safeContext.CancellationToken);
        Task feedTask = safeContext.RunFeed(roundCancellation.Token);

        Task completed = await Task.WhenAny(reached, feedTask, Task.Delay(TimeoutLength));

        await roundCancellation.CancelAsync();
        try
        {
            await feedTask.WaitAsync(TimeSpan.FromMilliseconds(DrainTimeoutLength));
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException)
        {
            Assert.Fail($"State sync did not drain within {DrainTimeoutLength}ms of cancellation.");
        }

        Assert.That(completed, Is.SameAs(reached), "the round reached the expected point before it ended");
    }

    protected async Task ActivateAndWait(SafeContext safeContext, int timeout = TimeoutLength, bool failOnTimeout = true, bool includeSnap = false)
    {
        using CancellationTokenSource roundCancellation = CancellationTokenSource.CreateLinkedTokenSource(safeContext.CancellationToken);
        Task feedTask = includeSnap
            ? safeContext.RunSync(roundCancellation.Token)
            : safeContext.RunFeed(roundCancellation.Token);

        Task completed = await Task.WhenAny(
            feedTask,
            Task.Delay(timeout));

        if (completed == feedTask)
        {
            // Observe the round: a fault, or a cancellation this helper did not ask for, must fail the test here.
            await feedTask;
            return;
        }

        // TreeSync may only be reset outside dispatcher.Run, so a timed-out round has to drain before the caller
        // resets the feed or starts another round on it. Drain before failing too: disposing the linked source
        // detaches it from the context token, so a round left running would outlive the test's teardown.
        await roundCancellation.CancelAsync();
        try
        {
            await feedTask.WaitAsync(TimeSpan.FromMilliseconds(DrainTimeoutLength));
        }
        catch (OperationCanceledException)
        {
            // Expected: the round was cancelled above.
        }
        catch (TimeoutException)
        {
            Assert.Fail($"State sync did not complete within {timeout}ms and did not drain within {DrainTimeoutLength}ms of cancellation.");
        }

        if (failOnTimeout)
        {
            Assert.Fail($"State sync did not complete within {timeout}ms.");
        }
    }

    protected class SafeContext(
        Lazy<SyncPeerMock[]> syncPeerMocks,
        Lazy<ISyncPeerPool> syncPeerPool,
        Lazy<TreeSync> treeSync,
        Lazy<IStateSyncRunner> stateSyncRunner,
        Lazy<IBlockProcessingQueue> blockProcessingQueue,
        IBlockTree blockTree,
        Lazy<ISimpleSyncFeed<StateSyncBatch>> feed
    ) : IDisposable
    {
        public SyncPeerMock[] SyncPeerMocks => syncPeerMocks.Value;
        public ISyncPeerPool Pool => syncPeerPool.Value;
        public TreeSync TreeFeed => treeSync.Value;
        public IBlockProcessingQueue BlockProcessingQueue => blockProcessingQueue.Value;
        public ISimpleSyncFeed<StateSyncBatch> Feed => feed.Value;

        private readonly AutoCancelTokenSource _autoCancelTokenSource = new();
        public CancellationToken CancellationToken => _autoCancelTokenSource.Token;

        private bool _isDisposed;

        public async Task SuggestBlocksWithUpdatedRootHash(Hash256 newRootHash)
        {
            Block newBlock = Build.A.Block
                .WithParent(blockTree.BestSuggestedHeader!)
                .WithStateRoot(newRootHash)
                .TestObject;

            Assert.That((await blockTree.SuggestBlockAsync(newBlock)), Is.EqualTo(AddBlockResult.Added));
            blockTree.TryUpdateMainChain(newBlock.Header, false, true, preloadedBlocks: new[] { newBlock });
        }

        public void ResetFeed()
        {
            treeSync.Value.ResetStateRoot();
            treeSync.Value.ResetStateRootToBestSuggested();
        }

        public Task RunFeed(CancellationToken cancellationToken) => stateSyncRunner.Value.RunStateSyncRounds(cancellationToken);

        public Task RunSync(CancellationToken cancellationToken) => stateSyncRunner.Value.Run(cancellationToken);

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _autoCancelTokenSource.Dispose();
        }
    }

    /// <summary>
    /// A <see cref="TestMemDb"/> with the atomic batches the patricia snap writer uses: staged writes are applied on
    /// commit and dropped otherwise.
    /// </summary>
    private sealed class AtomicTestMemDb : TestMemDb, IKeyValueStoreWithBatching
    {
        public IAtomicWriteBatch StartAtomicWriteBatch() => new AtomicBatch(this);

        private sealed class AtomicBatch(AtomicTestMemDb db) : IAtomicWriteBatch
        {
            private readonly List<(byte[] Key, byte[]? Value, WriteFlags Flags)> _writes = [];

            public void Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags = WriteFlags.None) =>
                _writes.Add((key.ToArray(), value, flags));

            public void Merge(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags = WriteFlags.None) =>
                throw new NotSupportedException();

            public void Clear() => _writes.Clear();

            public void Commit()
            {
                try
                {
                    foreach ((byte[] key, byte[]? value, WriteFlags flags) in _writes) db.Set(key, value, flags);
                }
                finally
                {
                    _writes.Clear();
                }
            }

            public void Dispose() => _writes.Clear();
        }
    }

    protected sealed class VerificationTreeSyncStore(
        ITreeSyncStore inner,
        Func<BlockHeader, CancellationToken, bool> verifyState) : ITreeSyncStore
    {
        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.NodeExists(address, path, hash);
        public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.RemoveMismatchedNode(address, path, hash);
        public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data) => inner.SaveNode(address, path, hash, data);
        public void InvalidateNode(Hash256? address, in TreePath path, in ValueHash256 hash, TrieNode node) => inner.InvalidateNode(address, path, hash, node);
        public bool InvalidatesNodes => inner.InvalidatesNodes;
        public void EnsureStorageEmpty(in ValueHash256 address) => inner.EnsureStorageEmpty(address);
        public void FinalizeSync(BlockHeader pivotHeader) => inner.FinalizeSync(pivotHeader);
        public bool HasStagedRoot(BlockHeader pivotHeader) => inner.HasStagedRoot(pivotHeader);
        public void PublishVerifiedRoot(BlockHeader pivotHeader) => inner.PublishVerifiedRoot(pivotHeader);
        public void ReleaseVerifiedRoot() => inner.ReleaseVerifiedRoot();
        public bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken) =>
            verifyState(pivotHeader, cancellationToken) && inner.VerifyState(pivotHeader, cancellationToken);
        public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => inner.CreateVerificationContext(rootNodeData);
    }

    protected class SyncPeerMock : BaseSyncPeerMock
    {
        public override string Name => "Mock";

        private readonly IDb _codeDb;
        private readonly IReadOnlyKeyValueStore _stateDb;
        private readonly ISnapServer _snapServer;

        private Hash256[]? _filter;
        private Hash256[]? _withheldTrieNodes;
        private readonly Func<IReadOnlyList<Hash256>, Task<IByteArrayList>>? _executorResultFunction;
        private readonly long _maxRandomizedLatencyMs;

        // Per-test block tree to avoid race conditions during parallel test execution
        private IBlockTree? _blockTree;

        public SyncPeerMock(
            IDb stateDb,
            IDb codeDb,
            Func<IReadOnlyList<Hash256>, Task<IByteArrayList>>? executorResultFunction = null,
            long? maxRandomizedLatencyMs = null,
            Node? node = null
        )
        {
            _codeDb = codeDb;
            _executorResultFunction = executorResultFunction;

            Node = node ?? new Node(TestItem.PublicKeyA, "127.0.0.1", 30302, true) { EthDetails = "eth68" };
            _maxRandomizedLatencyMs = maxRandomizedLatencyMs ?? 0;

            PruningConfig pruningConfig = new();
            TestFinalizedStateProvider testFinalizedStateProvider = new(pruningConfig.PruningBoundary);
            TrieStore trieStore = new(new NodeStorage(stateDb), Nethermind.Trie.PruningTrieStore.No.Pruning,
                Persist.EveryBlock, testFinalizedStateProvider, pruningConfig, LimboLogs.Instance);
            _stateDb = trieStore.TrieNodeRlpStore;
            _snapServer = new SnapServer(
                new SnapStateServer(trieStore.AsReadOnly(), LimboLogs.Instance),
                codeDb,
                Substitute.For<IHeaderStore>(),
                Substitute.For<IBlockAccessListStore>());
        }

        public int MaxResponseLength { get; set; } = int.MaxValue;
        public int AccountRangeRequests;
        public int StorageRangeRequests;
        public int CodeRequests;
        public override byte ProtocolVersion { get; } = 67;
        public override string ClientId => "executorMock";
        public override PublicKey Id => Node.Id;

        public override async Task<IByteArrayList> GetNodeData(IReadOnlyList<Hash256> hashes, CancellationToken token)
        {
            if (_maxRandomizedLatencyMs != 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(TestContext.CurrentContext.Random.NextLong() % _maxRandomizedLatencyMs), token);
            }

            if (_executorResultFunction is not null) return await _executorResultFunction(hashes);

            ArrayPoolList<byte[]> responses = new(hashes.Count, hashes.Count);

            int i = 0;
            foreach (Hash256 item in hashes)
            {
                if (i >= MaxResponseLength) break;

                if (_filter is null || _filter.Contains(item))
                {
                    responses[i] = _codeDb[item.Bytes] ?? _stateDb[item.Bytes]!;
                }

                i++;
            }

            return new ByteArrayListAdapter(responses);
        }

        public void SetFilter(Hash256[]? availableHashes) =>
            _filter = availableHashes;

        public void SetBlockTree(IBlockTree blockTree)
        {
            _blockTree = blockTree;
            BlockHeader head = blockTree.Head!.Header;
            HeadHash = head.Hash!;
            HeadNumber = head.Number;
            TotalDifficulty = blockTree.GetTotalDifficulty(head);
        }

        public override bool TryGetSatelliteProtocol<T>(string protocol, out T protocolHandler) where T : class
        {
            if (protocol == Protocol.Snap)
            {
                protocolHandler = (this as T)!;
                return true;
            }
            protocolHandler = null!;
            return false;
        }

        public override Task<BlockHeader?> GetHeadBlockHeader(Hash256? hash, CancellationToken token) =>
            Task.FromResult(hash is null ? _blockTree?.Head?.Header : _blockTree?.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded));

        public override Task<AccountsAndProofs> GetAccountRange(AccountRange range, CancellationToken token)
        {
            Interlocked.Increment(ref AccountRangeRequests);
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                _snapServer.GetAccountRanges(range.RootHash, range.StartingHash, range.LimitHash, long.MaxValue, token);
            return Task.FromResult(new AccountsAndProofs { PathAndAccounts = accounts, Proofs = proofs });
        }

        public override Task<SlotsAndProofs> GetStorageRange(StorageRange range, CancellationToken token)
        {
            Interlocked.Increment(ref StorageRangeRequests);
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) =
                _snapServer.GetStorageRanges(range.RootHash!, range.Accounts, range.StartingHash, range.LimitHash, long.MaxValue, token);
            return Task.FromResult(new SlotsAndProofs { PathsAndSlots = slots, Proofs = proofs });
        }

        public override Task<IByteArrayList> GetByteCodes(IReadOnlyList<ValueHash256> codeHashes, CancellationToken token)
        {
            Interlocked.Increment(ref CodeRequests);
            return Task.FromResult(_snapServer.GetByteCodes(codeHashes, long.MaxValue, token));
        }

        public override Task<IByteArrayList> GetTrieNodes(AccountsToRefreshRequest request, CancellationToken token) =>
            GetTrieNodes(new GetTrieNodesRequest()
            {
                RootHash = request.RootHash,
                AccountAndStoragePaths = Snap1ProtocolHandler.GetPathGroups(request),
            }, token);

        public override Task<IByteArrayList> GetTrieNodes(GetTrieNodesRequest request, CancellationToken token)
        {
            IByteArrayList nodes = _snapServer.GetTrieNodes(
                request.AccountAndStoragePaths,
                request.RootHash,
                token) ?? EmptyByteArrayList.Instance;
            return Task.FromResult(_withheldTrieNodes is null ? nodes : WithoutWithheld(nodes, _withheldTrieNodes));
        }

        public void SetWithheldTrieNodes(params Hash256[]? hashes) =>
            _withheldTrieNodes = hashes;

        private static IByteArrayList WithoutWithheld(IByteArrayList nodes, Hash256[] withheld)
        {
            using (nodes)
            {
                ArrayPoolList<byte[]> result = new(nodes.Count, nodes.Count);
                for (int i = 0; i < nodes.Count; i++)
                {
                    byte[] node = nodes[i].ToArray();
                    result[i] = withheld.Contains(Keccak.Compute(node)) ? [] : node;
                }

                return new ByteArrayListAdapter(result);
            }
        }
    }
}

public class RemoteDbContext
{
    public RemoteDbContext(ILogManager logManager)
    {
        CodeDb = new MemDb();
        Db = new MemDb();
        TrieStore = TestTrieStoreFactory.Build(Db, logManager);
        StateTree = new StateTree(TrieStore, logManager);
    }

    public MemDb CodeDb { get; }
    public MemDb Db { get; }
    public IDb StateDb => Db;
    public ITrieStore TrieStore { get; }
    public StateTree StateTree { get; }
}
