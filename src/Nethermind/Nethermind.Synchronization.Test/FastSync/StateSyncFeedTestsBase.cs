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
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Utils;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P.Subprotocols.Snap.V1;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.FluentRlp;
using Nethermind.State;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Synchronization.Test.ParallelSync;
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

    protected IContainer PrepareDownloader(RemoteDbContext remote, Action<SyncPeerMock>? mockMutator = null, int syncDispatcherAllocateTimeoutMs = 10, Action<ContainerBuilder>? configureBuilder = null)
    {
        SyncPeerMock[] syncPeers = new SyncPeerMock[defaultPeerCount];
        for (int i = 0; i < defaultPeerCount; i++)
        {
            Node node = new(TestItem.PublicKeys[i], $"127.0.0.{i}", 30302, true)
            {
                EthDetails = "eth68",
            };
            SyncPeerMock mock = new(remote.StateDb, remote.TrieStore, remote.CodeDb, node: node, maxRandomizedLatencyMs: defaultPeerMaxRandomLatency);
            mockMutator?.Invoke(mock);
            syncPeers[i] = mock;
        }

        ContainerBuilder builder = BuildTestContainerBuilder(remote, syncDispatcherAllocateTimeoutMs)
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

    protected ContainerBuilder BuildTestContainerBuilder(RemoteDbContext remote, int syncDispatcherAllocateTimeoutMs = 10)
    {
        ContainerBuilder containerBuilder = new ContainerBuilder()
            // State sync writes through the production FlatDB tree-sync store. The remote side remains a
            // content-addressed test trie so the feed still receives real trie node responses.
            .AddModule(new TestNethermindModule(new ConfigProvider(new SyncConfig()
            {
                FastSync = true
            })))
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

            .AddSingleton<IStateSyncTestOperation, FlatLocalDbContext>()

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
            // close-to-head poll returns immediately (default test peers have HeadNumber=0
            // so the real predicate would never be satisfied).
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

        containerBuilder.RegisterBuildCallback((ctx) =>
        {
            ctx.Resolve<ISyncPeerPool>().Start();
        });

        return containerBuilder;
    }

    protected async Task ActivateAndWait(SafeContext safeContext, int timeout = TimeoutLength, bool failOnTimeout = true, Func<CancellationToken, Task>? runFeed = null)
    {
        using CancellationTokenSource roundCancellation = CancellationTokenSource.CreateLinkedTokenSource(safeContext.CancellationToken);
        Task feedTask = (runFeed ?? safeContext.RunFeed)(roundCancellation.Token);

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

        if (completed == feedTask)
        {
            await feedTask;
        }
    }

    protected class SafeContext(
        Lazy<SyncPeerMock[]> syncPeerMocks,
        Lazy<ISyncPeerPool> syncPeerPool,
        Lazy<TreeSync> treeSync,
        Lazy<SimpleDispatcher<StateSyncBatch>> stateSyncDispatcher,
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

        public async Task RunFeed(CancellationToken cancellationToken)
        {
            // Feed tests exercise multiple state rounds against one database. FlatDB finalization is deliberately
            // one-shot, so leave finalization to StateSyncRunner tests and drive each round through the real
            // dispatcher directly here.
            treeSync.Value.ResetStateRootToBestSuggested();
            await stateSyncDispatcher.Value.Run(cancellationToken);
            treeSync.Value.VerifyPostSyncCleanUp();
        }

        public Task RunFinalizingFeed(CancellationToken cancellationToken) => stateSyncRunner.Value.RunStateSyncRounds(cancellationToken);

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _autoCancelTokenSource.Dispose();
        }
    }

    protected sealed class VerificationTreeSyncStore(
        ITreeSyncStore inner,
        Func<BlockHeader, CancellationToken, bool> verifyState) : ITreeSyncStore
    {
        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.NodeExists(address, path, hash);
        public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.RemoveMismatchedNode(address, path, hash);
        public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data) => inner.SaveNode(address, path, hash, data);
        public void EnsureStorageEmpty(in ValueHash256 address) => inner.EnsureStorageEmpty(address);
        public void FinalizeSync(BlockHeader pivotHeader) => inner.FinalizeSync(pivotHeader);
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
        private readonly Func<IReadOnlyList<Hash256>, Task<IByteArrayList>>? _executorResultFunction;
        private readonly long _maxRandomizedLatencyMs;

        // Per-test block tree to avoid race conditions during parallel test execution
        private IBlockTree? _blockTree;

        public SyncPeerMock(
            IDb stateDb,
            ITrieStore stateTrieStore,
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

            _stateDb = stateDb;
            _snapServer = new SnapServer(
                new RawTrieSnapStateServer(stateTrieStore, LimboLogs.Instance),
                codeDb,
                Substitute.For<IHeaderStore>(),
                Substitute.For<IBlockAccessListStore>());
        }

        public int MaxResponseLength { get; set; } = int.MaxValue;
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

        public void SetBlockTree(IBlockTree blockTree) =>
            _blockTree = blockTree;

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
            Task.FromResult(_blockTree?.Head?.Header);

        public override Task<IByteArrayList> GetByteCodes(IReadOnlyList<ValueHash256> codeHashes, CancellationToken token) =>
            Task.FromResult(_snapServer.GetByteCodes(codeHashes, long.MaxValue, token));

        public override Task<IByteArrayList> GetTrieNodes(AccountsToRefreshRequest request, CancellationToken token) =>
            GetTrieNodes(new GetTrieNodesRequest()
            {
                RootHash = request.RootHash,
                AccountAndStoragePaths = Snap1ProtocolHandler.GetPathGroups(request),
            }, token);

        public override Task<IByteArrayList> GetTrieNodes(GetTrieNodesRequest request, CancellationToken token) =>
            Task.FromResult(_snapServer.GetTrieNodes(
                request.AccountAndStoragePaths,
                request.RootHash,
                token) ?? EmptyByteArrayList.Instance);

    }

    /// <summary>
    /// Serves trie-node requests from the raw trie used by the remote state fixture.
    /// </summary>
    private sealed class RawTrieSnapStateServer(ITrieStore store, ILogManager logManager) : ISnapStateServer
    {
        public bool CanServe => true;
        private readonly ITrieStore _store = store;
        private readonly AccountDecoder _decoder = new();


        public IByteArrayList? GetTrieNodes(IReadOnlyList<PathGroup> pathSet, Hash256 rootHash, long byteLimit, CancellationToken cancellationToken)
        {
            if (!_store.HasRoot(rootHash)) return EmptyByteArrayList.Instance;

            byteLimit = Math.Max(Math.Min(byteLimit, ISnapStateServer.HardResponseByteLimit), 1);
            using DeferredRlpItemList.Builder builder = new(pathSet.Count);
            DeferredRlpItemList.Builder.Writer writer = builder.BeginRootContainer();
            StateTree tree = new(_store, logManager);
            long responseSize = 0;

            for (int i = 0; i < pathSet.Count && responseSize < byteLimit && !cancellationToken.IsCancellationRequested; i++)
            {
                byte[][] requestedPath = pathSet[i].Group;
                switch (requestedPath.Length)
                {
                    case 0:
                        writer.Dispose();
                        return null;
                    case 1:
                        try
                        {
                            byte[]? rlp = tree.GetNodeByPath(Nibbles.CompactToHexEncode(requestedPath[0]), rootHash);
                            writer.WriteValue(rlp);
                            responseSize += rlp?.Length ?? 0;
                        }
                        catch (MissingTrieNodeException)
                        {
                            return Finish(builder, writer);
                        }
                        break;
                    default:
                        try
                        {
                            byte[] accountPath = requestedPath[0];
                            Hash256 storagePath = new(accountPath.Length == Hash256.Size ? accountPath : accountPath.PadRight(Hash256.Size));
                            Account? account = GetAccountByPath(tree, rootHash, accountPath);
                            if (account is not null)
                            {
                                StorageTree storageTree = new(_store.GetTrieStore(storagePath), account.StorageRoot, logManager);
                                for (int reqStorage = 1; reqStorage < requestedPath.Length && responseSize < byteLimit && !cancellationToken.IsCancellationRequested; reqStorage++)
                                {
                                    byte[]? rlp = storageTree.GetNodeByPath(Nibbles.CompactToHexEncode(requestedPath[reqStorage]));
                                    writer.WriteValue(rlp);
                                    responseSize += rlp?.Length ?? 0;
                                }
                            }
                        }
                        catch (MissingTrieNodeException)
                        {
                            return Finish(builder, writer);
                        }
                        break;
                }
            }

            return Finish(builder, writer);
        }

        public (IOwnedReadOnlyList<PathWithAccount>, IByteArrayList) GetAccountRanges(
            Hash256 rootHash,
            in ValueHash256 startingHash,
            in ValueHash256? limitHash,
            long byteLimit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The state-sync feed fixture serves trie nodes only.");

        public (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>>, IByteArrayList?) GetStorageRanges(
            Hash256 rootHash,
            IReadOnlyList<PathWithAccount> accounts,
            in ValueHash256? startingHash,
            in ValueHash256? limitHash,
            long byteLimit,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The state-sync feed fixture serves trie nodes only.");

        private static IByteArrayList Finish(DeferredRlpItemList.Builder builder, DeferredRlpItemList.Builder.Writer writer)
        {
            writer.Dispose();
            return new RlpByteArrayList(builder.ToRlpItemList());
        }

        private Account? GetAccountByPath(StateTree tree, Hash256 rootHash, byte[] accountPath)
        {
            try
            {
                ReadOnlySpan<byte> bytes = tree.Get(accountPath, rootHash);
                if (bytes.IsEmpty) return null;

                RlpReader reader = new(bytes);
                return _decoder.Decode(ref reader);
            }
            catch (TrieNodeException)
            {
                return null;
            }
            catch (MissingTrieNodeException)
            {
                return null;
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
        TrieStore = new TestRawTrieStore(Db);
        StateTree = new StateTree(TrieStore, logManager);
    }

    public MemDb CodeDb { get; }
    public MemDb Db { get; }
    public IDb StateDb => Db;
    public ITrieStore TrieStore { get; }
    public StateTree StateTree { get; }
}
