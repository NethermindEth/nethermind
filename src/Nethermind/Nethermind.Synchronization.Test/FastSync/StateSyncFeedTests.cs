// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Stats;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.FastSync
{
    [TestFixture(1, 0)]
    [TestFixture(1, 100)]
    [TestFixture(4, 0)]
    [TestFixture(4, 100)]
    [Parallelizable(ParallelScope.Fixtures)]
    public class StateSyncFeedTests(
        int peerCount,
        int maxNodeLatency)
        : StateSyncFeedTestsBase(defaultPeerCount: peerCount, defaultPeerMaxRandomLatency: maxNodeLatency)
    {
        // Useful for set and forget run. But this test is taking a long time to have it set to other than 1.
        private const int TestRepeatCount = 1;

        [Test]
        public async Task Sparse_responses_distinguish_missing_nodes_from_invalid_data([Values] bool invalidNodes)
        {
            RemoteDbContext remote = new(_logManager);
            remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.WithStorageRoot(TestItem.KeccakB).TestObject);
            remote.StateTree.Commit();
            INodeStatsManager stats = Substitute.For<INodeStatsManager>();
            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder => builder.AddSingleton(stats));
            SafeContext ctx = container.Resolve<SafeContext>();
            ctx.TreeFeed.ResetStateRootToBestSuggested();
            using StateSyncBatch? request = await ctx.TreeFeed.PrepareRequest();
            PeerInfo peer = new(ctx.SyncPeerMocks[0]);
            await container.Resolve<ISyncDownloader<StateSyncBatch>>().Dispatch(peer, request!, CancellationToken.None);
            Assert.That(request!.RequestedNodes, Has.Count.EqualTo(1));
            long validatedBytes = request.Responses![0].Length;
            ArrayPoolList<byte[]> responses = [with(TreeSync.MaxRequestSize), request.Responses[0].ToArray()];
            request.Responses.Dispose();
            for (int i = 1; i < TreeSync.MaxRequestSize; i++)
            {
                request.RequestedNodes!.Add(new StateSyncItem(Keccak.Zero, null, TreePath.Empty, NodeDataType.Code));
                responses.Add(invalidNodes ? [42] : []);
            }
            request.Responses = new ByteArrayListAdapter(responses);
            request.ResponseMilliseconds = 1;
            stats.ClearReceivedCalls();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.Feed.HandleResponse(request, peer),
                    Is.EqualTo(invalidNodes ? SyncResponseHandlingResult.LesserQuality : SyncResponseHandlingResult.Emptish));

                Assert.That(typeof(TreeSync).GetField("_hintsToResetRoot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(ctx.TreeFeed),
                    Is.EqualTo(invalidNodes ? 0 : 1));
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.ValidatedBytes, Is.EqualTo(validatedBytes));
                stats.Received(1).ReportTransferSpeedEvent(peer.SyncPeer.Node, TransferSpeedType.NodeData, validatedBytes);
            }
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        [Explicit("This test is not stable, especially on slow Github Actions machines")]
        public async Task Big_test((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code0).Bytes] = TrieScenarios.Code0;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code1).Bytes] = TrieScenarios.Code1;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code2).Bytes] = TrieScenarios.Code2;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code3).Bytes] = TrieScenarios.Code3;
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            await using IContainer container = PrepareDownloader(remote, mock =>
                mock.SetFilter(((MemDb)remote.StateDb).Keys.Take(((MemDb)remote.StateDb).Keys.Count - 4).Select(HashKey).ToArray()));
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            for (byte i = 0; i < 8; i++)
                remote.StateTree
                    .Set(TestItem.Addresses[i], TrieScenarios.AccountJustState0.WithChangedBalance(i)
                        .WithChangedNonce(1)
                        .WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code3))
                        .WithChangedStorageRoot(SetStorage(remote.TrieStore, i, TestItem.Addresses[i]).RootHash));

            remote.StateTree.UpdateRootHash();
            remote.StateTree.Commit();

            await ctx.SuggestBlocksWithUpdatedRootHash(remote.StateTree.RootHash);

            ctx.ResetFeed();
            ctx.Pool.WakeUpAll();

            await ActivateAndWait(ctx);

            for (byte i = 0; i < 16; i++)
                remote.StateTree
                    .Set(TestItem.Addresses[i], TrieScenarios.AccountJustState0.WithChangedBalance(i)
                        .WithChangedNonce(2)
                        .WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code3))
                        .WithChangedStorageRoot(SetStorage(remote.TrieStore, (byte)(i % 7), TestItem.Addresses[i]).RootHash));

            remote.StateTree.UpdateRootHash();
            remote.StateTree.Commit();

            await ctx.SuggestBlocksWithUpdatedRootHash(remote.StateTree.RootHash);

            ctx.ResetFeed();
            ctx.Pool.WakeUpAll();
            foreach (SyncPeerMock mock in ctx.SyncPeerMocks)
            {
                mock.SetFilter(null);
            }

            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
            local.AssertFlushed();
        }

        private static Hash256 HashKey(byte[] k) =>
            new(k[^32..]);

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        public async Task Can_download_a_full_state((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        [Repeat(TestRepeatCount)]
        public async Task Can_download_an_empty_tree()
        {
            RemoteDbContext remote = new(_logManager);
            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();
            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);
            local.CompareTrees(remote, _logger, "END");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task Finalizes_synced_state_only_once_verify_trie_passes(bool verified)
        {
            RemoteDbContext remote = new(_logManager);
            remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
            remote.StateTree.Commit();

            // Finalizing the patricia store records the pivot as the oldest state block.
            IStateBoundaryWriter stateBoundary = Substitute.For<IStateBoundaryWriter>();
            List<BlockHeader> verifiedPivots = [];

            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
            {
                builder
                    .AddDecorator<ISyncConfig>((_, cfg) =>
                    {
                        cfg.VerifyTrieOnStateSyncFinished = true;
                        return cfg;
                    })
                    .AddDecorator<ITreeSyncStore>((_, inner) => new VerificationTreeSyncStore(inner, (pivot, _) =>
                    {
                        verifiedPivots.Add(pivot);
                        return verified;
                    }))
                    .AddSingleton<IStateBoundaryWriter>(stateBoundary);
            });

            SafeContext ctx = container.Resolve<SafeContext>();
            Task sync = ctx.RunFeed(ctx.CancellationToken).WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength));

            if (verified)
            {
                await sync;
            }
            else
            {
                Assert.That(async () => await sync, Throws.InvalidOperationException.With.Message.Contains("did not pass verification"));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(verifiedPivots, Has.Count.EqualTo(1));
                Assert.That(verifiedPivots[0].StateRoot, Is.EqualTo(remote.StateTree.RootHash));
            }
            stateBoundary.Received(verified ? 1 : 0).OldestStateBlock = Arg.Any<ulong?>();
        }

        [Test]
        public void Patricia_sync_stages_root_until_matching_finalization(
            [Values(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath)] INodeStorage.KeyScheme keyScheme)
        {
            (Hash256 firstRoot, byte[] firstRootData) = CreateSingleAccountRoot(1);
            (Hash256 secondRoot, byte[] secondRootData) = CreateSingleAccountRoot(2);
            using MemDb stateDb = new();
            using MemDb codeDb = new();
            INodeStorage nodeStorage = new NodeStorage(stateDb, keyScheme);
            IStateBoundaryWriter stateBoundary = Substitute.For<IStateBoundaryWriter>();
            ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
            syncConfig.VerifyTrieOnStateSyncFinished.Returns(true);
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsInfo.Returns(true);
            PatriciaTreeSyncStore store = new(nodeStorage, stateBoundary, new OneLoggerLogManager(new ILogger(logger)), codeDb, syncConfig);
            BlockHeader firstPivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(firstRoot).TestObject;
            BlockHeader secondPivot = Build.A.BlockHeader.WithNumber(2).WithStateRoot(secondRoot).TestObject;

            store.SaveNode(null, TreePath.Empty, firstRoot.ValueHash256, firstRootData);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, firstRoot.ValueHash256), Is.False);
                Assert.That(store.VerifyState(firstPivot, CancellationToken.None), Is.True);
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, firstRoot.ValueHash256), Is.False);
            }
            logger.Received(1).Info(Arg.Is<string>(static message => message.StartsWith("Stats after finishing state ")));

            // Abandoning the first attempt must not publish its root. The next attempt stages only its own root.
            store.SaveNode(null, TreePath.Empty, secondRoot.ValueHash256, secondRootData);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, firstRoot.ValueHash256), Is.False);
                Assert.That(store.VerifyState(secondPivot, CancellationToken.None), Is.True);
            }
            store.FinalizeSync(secondPivot);
            Assert.That(store.VerifyState(secondPivot, CancellationToken.None), Is.True);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, firstRoot.ValueHash256), Is.False);
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, secondRoot.ValueHash256), Is.True);
            }
        }

        [Test]
        public void Patricia_sync_rejects_a_hash_referenced_descendant_with_the_wrong_hash(
            [Values(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath)] INodeStorage.KeyScheme keyScheme,
            [Values(false, true)] bool corruptStorageDescendant)
        {
            using MemDb stateDb = new();
            using MemDb codeDb = new();
            INodeStorage nodeStorage = new NodeStorage(stateDb, keyScheme);
            Hash256 accountWithoutStorage = new("0100000000000000000000000000000000000000000000000000000000000001");
            Hash256 storageAddress = new("8100000000000000000000000000000000000000000000000000000000000008");
            StorageTree storageSource = new(new RawScopedTrieStore(nodeStorage, storageAddress), LimboLogs.Instance);
            storageSource.Set((UInt256)1, [1]);
            storageSource.Commit();

            StateTree source = new(new RawScopedTrieStore(nodeStorage), LimboLogs.Instance);
            source.Set(accountWithoutStorage, Build.An.Account.WithBalance((UInt256)1).TestObject);
            source.Set(storageAddress, Build.An.Account.WithBalance((UInt256)2).WithStorageRoot(storageSource.RootHash).TestObject);

            source.Commit();
            Hash256 root = source.RootHash;
            TrieNode rootNode = source.RootRef!;
            rootNode.ResolveNode(source.TrieStore, TreePath.Empty);
            byte[] rootData = rootNode.FullRlp.AsSpan().ToArray();

            TreePath statePath = TreePath.Empty.Append(0);
            TreePath parentPath = TreePath.Empty;
            TrieNode? stateDescendant = rootNode.GetChild(source.TrieStore, ref parentPath, 0);
            Assert.That(stateDescendant, Is.Not.Null);
            stateDescendant!.ResolveNode(source.TrieStore, statePath);

            Hash256 storageRoot = storageSource.RootHash;
            Hash256? stateHash = stateDescendant.Keccak;
            byte[]? stateData = stateHash is { } stateNodeHash
                ? nodeStorage.Get(null, statePath, stateNodeHash.ValueHash256)
                : null;
            byte[]? storageData = nodeStorage.Get(storageAddress, TreePath.Empty, storageRoot.ValueHash256);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rootNode.NodeType, Is.EqualTo(NodeType.Branch));
                Assert.That(stateDescendant.NodeType, Is.EqualTo(NodeType.Leaf));
                Assert.That(stateHash, Is.Not.Null);
                Assert.That(ValueKeccak.Compute(rootData), Is.EqualTo(root.ValueHash256));
                Assert.That(stateData, Is.Not.Null);
                Assert.That(stateData is not null && stateHash is not null && ValueKeccak.Compute(stateData) == stateHash.ValueHash256, Is.True);
                Assert.That(storageData, Is.Not.Null);
                Assert.That(storageData is not null && ValueKeccak.Compute(storageData) == storageRoot.ValueHash256, Is.True);
            }

            Hash256 stateHashValue = stateHash!;
            byte[] stateDataValue = stateData!;
            byte[] storageDataValue = storageData!;

            IStateBoundaryWriter stateBoundary = Substitute.For<IStateBoundaryWriter>();
            ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
            syncConfig.VerifyTrieOnStateSyncFinished.Returns(true);
            PatriciaTreeSyncStore store = new(nodeStorage, stateBoundary, LimboLogs.Instance, codeDb, syncConfig);
            BlockHeader pivot = Build.A.BlockHeader.WithStateRoot(root).TestObject;

            store.SaveNode(null, TreePath.Empty, root.ValueHash256, rootData);
            Assert.That(store.VerifyState(pivot, CancellationToken.None), Is.True);

            Hash256 targetHash = corruptStorageDescendant ? storageRoot : stateHashValue;
            Hash256? targetAddress = corruptStorageDescendant ? storageAddress : null;
            TreePath targetPath = corruptStorageDescendant ? TreePath.Empty : statePath;
            byte[] targetData = corruptStorageDescendant ? storageDataValue : stateDataValue;
            byte[] corruptedData = targetData.ToArray();
            corruptedData[^1] ^= 1;
            nodeStorage.Set(targetAddress, targetPath, targetHash.ValueHash256, corruptedData);

            store.SaveNode(null, TreePath.Empty, root.ValueHash256, rootData);

            Assert.That(store.VerifyState(pivot, CancellationToken.None), Is.False);
            Assert.That(() => store.PublishVerifiedRoot(pivot), Throws.InvalidOperationException);
        }

        [Test]
        public void Patricia_sync_rejects_mismatched_bytecode_before_publication(
            [Values(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath)] INodeStorage.KeyScheme keyScheme)
        {
            byte[] code = [1, 2, 3];
            byte[] mismatchedCode = [4, 5, 6];
            Hash256 codeHash = Keccak.Compute(code);

            StateTree stateTree = new();
            stateTree.Set(TestItem.KeccakA, Build.An.Account.WithBalance(1).WithCode(code).TestObject);
            stateTree.UpdateRootHash();
            Hash256 root = stateTree.RootHash;
            byte[] rootData = stateTree.RootRef!.FullRlp.AsSpan().ToArray();

            using MemDb stateDb = new();
            using MemDb codeDb = new();
            codeDb[codeHash.Bytes] = code;
            INodeStorage nodeStorage = new NodeStorage(stateDb, keyScheme);
            IStateBoundaryWriter stateBoundary = Substitute.For<IStateBoundaryWriter>();
            ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
            syncConfig.VerifyTrieOnStateSyncFinished.Returns(true);
            PatriciaTreeSyncStore store = new(nodeStorage, stateBoundary, LimboLogs.Instance, codeDb, syncConfig);
            BlockHeader pivot = Build.A.BlockHeader.WithStateRoot(root).TestObject;

            store.SaveNode(null, TreePath.Empty, root.ValueHash256, rootData);
            bool verified = store.VerifyState(pivot, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(verified, Is.True);
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, root.ValueHash256), Is.False);
            }

            codeDb[codeHash.Bytes] = mismatchedCode;

            Assert.That(store.VerifyState(pivot, CancellationToken.None), Is.False);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => store.PublishVerifiedRoot(pivot), Throws.InvalidOperationException);
                Assert.That(nodeStorage.KeyExists(null, TreePath.Empty, root.ValueHash256), Is.False);
            }
        }

        [Test]
        public void Patricia_sync_does_not_log_stats_for_failed_verification()
        {
            (Hash256 root, byte[] rootData) = CreateSingleAccountRoot(1);
            using MemDb stateDb = new();
            using MemDb codeDb = new();
            INodeStorage nodeStorage = new NodeStorage(stateDb);
            IStateBoundaryWriter stateBoundary = Substitute.For<IStateBoundaryWriter>();
            ISyncConfig syncConfig = Substitute.For<ISyncConfig>();
            syncConfig.VerifyTrieOnStateSyncFinished.Returns(true);
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsInfo.Returns(true);
            PatriciaTreeSyncStore store = new(nodeStorage, stateBoundary, new OneLoggerLogManager(new ILogger(logger)), codeDb, syncConfig);
            BlockHeader pivot = Build.A.BlockHeader.WithStateRoot(root).TestObject;

            store.SaveNode(null, TreePath.Empty, root.ValueHash256, [.. rootData.Select(static value => (byte)(value ^ 1))]);

            Assert.That(store.VerifyState(pivot, CancellationToken.None), Is.False);

            using CancellationTokenSource cancellation = new();
            cancellation.Cancel();
            BlockHeader emptyPivot = Build.A.BlockHeader.WithStateRoot(Keccak.EmptyTreeHash).TestObject;
            Assert.That(() => store.VerifyState(emptyPivot, cancellation.Token), Throws.TypeOf<OperationCanceledException>());
            logger.DidNotReceive().Info(Arg.Any<string>());
        }

        private static (Hash256 Root, byte[] RootData) CreateSingleAccountRoot(ulong balance)
        {
            StateTree stateTree = new();
            stateTree.Set(TestItem.KeccakA, Build.An.Account.WithBalance(balance).TestObject);
            stateTree.UpdateRootHash();
            return (stateTree.RootHash, stateTree.RootRef!.FullRlp.AsSpan().ToArray());
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        public async Task Can_download_in_multiple_connections((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            await using IContainer container = PrepareDownloader(remote, mock =>
                mock.SetFilter(new[] { remote.StateTree.RootHash }));
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();
            SafeContext ctx = container.Resolve<SafeContext>();
            // Peers only serve the root; expected to time out before completing the tree.
            await ActivateAndWait(ctx, 1000, failOnTimeout: false);

            ctx.Pool.WakeUpAll();
            foreach (SyncPeerMock mock in ctx.SyncPeerMocks)
            {
                mock.SetFilter(null);
            }

            ctx.ResetFeed();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        public async Task Can_download_when_executor_sends_shorter_responses((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            await using IContainer container = PrepareDownloader(remote, static mock => mock.MaxResponseLength = 1);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        public async Task When_saving_root_goes_asleep_and_then_restart_to_new_tree_when_reactivated()
        {
            RemoteDbContext remote = new(_logManager);
            remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");

            Assert.That(ctx.TreeFeed.IsRootComplete, Is.True);
        }

        [Test]
        public async Task Releases_saved_node_caches_after_sync_and_can_sync_again()
        {
            string[] fieldNames = ["_alreadySavedNode", "_alreadySavedCode"];
            object?[] GetCollections(TreeSync treeSync) =>
                fieldNames.Select(f => typeof(TreeSync).GetField(f, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(treeSync)).ToArray();

            RemoteDbContext remote = new(_logManager);
            remote.CodeDb.Set(Keccak.Compute(TrieScenarios.Code0), TrieScenarios.Code0);
            remote.StateTree.Set(TestItem.AddressA, TrieScenarios.AccountJustState0.WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code0)));
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();
            SafeContext ctx = container.Resolve<SafeContext>();
            object?[] collectionsDuringSync = GetCollections(ctx.TreeFeed);

            await ActivateAndWait(ctx);
            local.CompareTrees(remote, _logger, "FIRST");

            object?[] collectionsAfterSync = GetCollections(ctx.TreeFeed);
            for (int i = 0; i < fieldNames.Length; i++)
            {
                Assert.That(collectionsAfterSync[i], Is.Not.SameAs(collectionsDuringSync[i]), fieldNames[i]);
            }

            remote.CodeDb.Set(Keccak.Compute(TrieScenarios.Code1), TrieScenarios.Code1);
            remote.StateTree.Set(TestItem.AddressB, TrieScenarios.AccountJustState0.WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code1)));
            remote.StateTree.Commit();
            await ctx.SuggestBlocksWithUpdatedRootHash(remote.StateTree.RootHash);

            await ActivateAndWait(ctx);
            local.CompareTrees(remote, _logger, "SECOND");
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        [Category("Flaky"), Retry(3)]
        public async Task Can_download_with_moving_target((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            await using IContainer container = PrepareDownloader(remote, mock =>
                mock.SetFilter(((MemDb)remote.StateDb).Keys.Take(((MemDb)remote.StateDb).Keys.Count - 1).Select(k => HashKey(k)).ToArray()));
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEFORE FIRST SYNC");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx, TimeoutLength);

            local.DumpTrees(remote, _logger, "AFTER FIRST SYNC");

            remote.StateTree.Set(TestItem.AddressA, TrieScenarios.AccountJustState0.WithChangedBalance(123.Ether));
            remote.StateTree.Set(TestItem.AddressB, TrieScenarios.AccountJustState1.WithChangedBalance(123.Ether));
            remote.StateTree.Set(TestItem.AddressC, TrieScenarios.AccountJustState2.WithChangedBalance(123.Ether));

            local.DumpTrees(remote, _logger, "BEFORE ROOT HASH UPDATE");

            remote.StateTree.UpdateRootHash();

            local.DumpTrees(remote, _logger, "BEFORE COMMIT");

            remote.StateTree.Commit();

            ctx.Pool.WakeUpAll();
            ctx.ResetFeed();

            await ctx.SuggestBlocksWithUpdatedRootHash(remote.StateTree.RootHash);

            foreach (SyncPeerMock mock in ctx.SyncPeerMocks)
            {
                mock.SetFilter(null);
            }

            await ActivateAndWait(ctx, TimeoutLength);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        public async Task Dependent_branch_counter_is_zero_and_leaf_is_short((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            StorageTree remoteStorageTree = new(remote.TrieStore.GetTrieStore(TestItem.AddressD), Keccak.EmptyTreeHash, LimboLogs.Instance);
            remoteStorageTree.Set(
                Bytes.FromHexString("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb0000000000000"), new byte[] { 1 });
            remoteStorageTree.Set(
                Bytes.FromHexString("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeb1111111111111"), new byte[] { 1 });
            remoteStorageTree.Set(
                Bytes.FromHexString("eeeeeeeeeeeeeeeeeeeeeb000000000000000000000000000000000000000000"), new byte[] { 1 });
            remoteStorageTree.Set(
                Bytes.FromHexString("eeeeeeeeeeeeeeeeeeeeeb111111111111111111111111111111111111111111"), new byte[] { 1 });
            remoteStorageTree.Commit();

            remote.StateTree.Set(TestItem.AddressD, TrieScenarios.AccountJustState0.WithChangedStorageRoot(remoteStorageTree.RootHash));
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        [Category("Flaky"), Retry(3)]
        public async Task Scenario_plus_one_code((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            remote.CodeDb.Set(Keccak.Compute(TrieScenarios.Code0), TrieScenarios.Code0);

            Account changedAccount = TrieScenarios.AccountJustState0.WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code0));
            remote.StateTree.Set(TestItem.AddressD, changedAccount);
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        public async Task Scenario_plus_one_code_one_storage((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            remote.CodeDb.Set(Keccak.Compute(TrieScenarios.Code0), TrieScenarios.Code0);

            StorageTree remoteStorageTree = new(remote.TrieStore.GetTrieStore(TestItem.AddressD), Keccak.EmptyTreeHash, _logManager);
            remoteStorageTree.Set((UInt256)1, new byte[] { 1 });
            remoteStorageTree.Commit();

            remote.StateTree.Set(TestItem.AddressD, TrieScenarios.AccountJustState0.WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code0)).WithChangedStorageRoot(remoteStorageTree.RootHash));
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        [TestCaseSource(nameof(Scenarios))]
        [Repeat(TestRepeatCount)]
        public async Task Scenario_plus_one_storage((string Name, Action<StateTree, ITrieStore, IDb> SetupTree) testCase)
        {
            RemoteDbContext remote = new(_logManager);
            testCase.SetupTree(remote.StateTree, remote.TrieStore, remote.CodeDb);

            StorageTree remoteStorageTree = new(remote.TrieStore.GetTrieStore(TestItem.AddressD), Keccak.EmptyTreeHash, _logManager);
            remoteStorageTree.Set((UInt256)1, new byte[] { 1 });
            remoteStorageTree.Commit();

            remote.StateTree.Set(TestItem.AddressD, TrieScenarios.AccountJustState0.WithChangedStorageRoot(remoteStorageTree.RootHash));
            remote.StateTree.Set(TestItem.AddressD, TrieScenarios.AccountJustState0.WithChangedStorageRoot(remoteStorageTree.RootHash));
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.DumpTrees(remote, _logger, "BEGIN");

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
        }

        [Test]
        public async Task When_empty_response_received_return_lesser_quality()
        {
            RemoteDbContext remote = new(_logManager);
            remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
            remote.StateTree.Commit();

            await using IContainer container = BuildTestContainerBuilder(remote)
                .Build();
            SafeContext ctx = container.Resolve<SafeContext>();
            ctx.TreeFeed.ResetStateRootToBestSuggested();

            using StateSyncBatch? request = await ctx.Feed.PrepareRequest(ctx.CancellationToken);
#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
            Assert.That(request, Is.Not.Null);
#pragma warning restore NUnit2045

            ISyncPeer peer = Substitute.For<ISyncPeer>();
            peer.Node.Returns(new Nethermind.Stats.Model.Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
            Assert.That(ctx.Feed.HandleResponse(request, new PeerInfo(peer)), Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            DetailedProgress data = ctx.TreeFeed.GetDetailedProgress();
            Assert.That((data.NotAssignedCount, data.NoResponseCount), Is.EqualTo((0L, 1L)));
        }

        [Test]
        public async Task When_empty_response_received_with_no_peer_return_not_allocated()
        {
            RemoteDbContext remote = new(_logManager);
            remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
            remote.StateTree.Commit();

            await using IContainer container = BuildTestContainerBuilder(remote)
                .Build();
            SafeContext ctx = container.Resolve<SafeContext>();
            ctx.TreeFeed.ResetStateRootToBestSuggested();

            using StateSyncBatch? request = await ctx.Feed.PrepareRequest(ctx.CancellationToken);
#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
            Assert.That(request, Is.Not.Null);
#pragma warning restore NUnit2045

            Assert.That(ctx.Feed.HandleResponse(request, peer: null), Is.EqualTo(SyncResponseHandlingResult.NotAssigned));
            DetailedProgress data = ctx.TreeFeed.GetDetailedProgress();
            Assert.That((data.NotAssignedCount, data.NoResponseCount), Is.EqualTo((1L, 0L)));
        }

        [Test]
        [Repeat(TestRepeatCount)]
        public async Task RepairPossiblyMissingStorage([Values(0, 1, 3)] int sameRootResets, [Values] bool staticPivot)
        {
            RemoteDbContext remote = new(_logManager);
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code0).Bytes] = TrieScenarios.Code0;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code1).Bytes] = TrieScenarios.Code1;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code2).Bytes] = TrieScenarios.Code2;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code3).Bytes] = TrieScenarios.Code3;

            Hash256 theAccount = TestItem.KeccakA;
            StorageTree storageTree = new(remote.TrieStore.GetTrieStore(theAccount), LimboLogs.Instance);
            for (int i = 0; i < 10; i++)
            {
                storageTree.Set((UInt256)i, TestItem.Keccaks[i].BytesToArray());
            }
            storageTree.Commit();

            StateTree state = remote.StateTree;
            state.Set(TestItem.KeccakA, Build.An.Account.WithNonce(1).WithStorageRoot(storageTree.RootHash).TestObject);
            state.Set(TestItem.KeccakB, Build.An.Account.WithNonce(1).TestObject);
            state.Set(TestItem.KeccakC, Build.An.Account.WithNonce(1).TestObject);
            state.Commit();

            TrackingTreeSyncStore? trackingStore = null;
            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
                builder.AddDecorator<ITreeSyncStore>((_, inner) => trackingStore = new TrackingTreeSyncStore(inner, [])));
            container.Resolve<ISyncConfig>().StaticSnapPivot = staticPivot;
            if (staticPivot)
            {
                IBlockTree blockTree = container.Resolve<IBlockTree>();
                BlockHeader pivot = blockTree.BestSuggestedHeader!;
                blockTree.SyncPivot = (pivot.Number, pivot.Hash!);
            }
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            // Local state only have the state
            local.SetAccountsAndCommit(
                (TestItem.KeccakA, Build.An.Account.WithNonce(1).WithStorageRoot(storageTree.RootHash).TestObject),
                (TestItem.KeccakB, Build.An.Account.WithNonce(1).TestObject),
                (TestItem.KeccakC, Build.An.Account.WithNonce(1).TestObject));

            // Local state missing root so that it would start
            local.DeleteStateRoot();

            container.Resolve<StateSyncPivot>().UpdatedStorages.Add(theAccount);

            SafeContext ctx = container.Resolve<SafeContext>();
            ctx.TreeFeed.ResetStateRootToBestSuggested();
            ISyncDownloader<StateSyncBatch> downloader = container.Resolve<ISyncDownloader<StateSyncBatch>>();
            PeerInfo peer = new(ctx.SyncPeerMocks[0]);
            ctx.SyncPeerMocks[0].SetFilter([state.RootHash]);
            for (int i = 0; i <= sameRootResets; i++)
            {
                using StateSyncBatch? firstRequest = await ctx.TreeFeed.PrepareRequest();
                Assert.That(firstRequest, Is.Not.Null);
                using StateSyncBatch? request = firstRequest!.RequestedNodes!.Any(item => item.IsRoot)
                    ? firstRequest
                    : await ctx.TreeFeed.PrepareRequest();
                Assert.That(request, Is.Not.Null);
                Assert.That(request!.RequestedNodes!.Any(item => item.IsRoot), Is.True);
                await downloader.Dispatch(peer, request!, ctx.CancellationToken);
                ctx.TreeFeed.HandleResponse(request, peer);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(ctx.TreeFeed.IsRootSaved, Is.False);
                    Assert.That(ctx.TreeFeed.IsSyncRoundFinished(), Is.False);
                    Assert.That(trackingStore!.FinalizedCount, Is.Zero);
                    Assert.That(trackingStore.SavedStateRoots, Is.Zero);
                }

                if (i < sameRootResets) ctx.TreeFeed.ResetStateRoot();
            }
            ctx.SyncPeerMocks[0].SetFilter(null);
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.TreeFeed.IsRootSaved, Is.True);
                Assert.That(trackingStore!.FinalizedCount, Is.EqualTo(1));
                Assert.That(trackingStore.SavedStateRoots, Is.EqualTo(1));
            }
        }

        [Test]
        [Repeat(TestRepeatCount)]
        public async Task RepairEmptyStorageRoot_calls_EnsureStorageEmpty()
        {
            RemoteDbContext remote = new(_logManager);

            // Account with EmptyTreeHash storage root (storage was cleared on-chain)
            StateTree state = remote.StateTree;
            state.Set(TestItem.KeccakA, Build.An.Account.WithNonce(1).TestObject); // No storage
            state.Set(TestItem.KeccakB, Build.An.Account.WithNonce(2).TestObject);
            state.Commit();

            List<ValueHash256> clearedAddresses = [];

            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
            {
                builder.AddDecorator<ITreeSyncStore>((ctx, inner) =>
                    new TrackingTreeSyncStore(inner, clearedAddresses));
            });
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.SetAccountsAndCommit(
                (TestItem.KeccakA, Build.An.Account.WithNonce(1).TestObject),
                (TestItem.KeccakB, Build.An.Account.WithNonce(2).TestObject));

            local.DeleteStateRoot();

            // Simulate snap sync detecting that this account's storage changed
            // Even though final state has empty storage, VerifyStorageUpdated must handle it
            container.Resolve<StateSyncPivot>().UpdatedStorages.Add(TestItem.KeccakA);

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
            Assert.That(clearedAddresses, Does.Contain(TestItem.KeccakA.ValueHash256), "EnsureStorageEmpty should be called for account with empty storage root in UpdatedStorages");
        }

        [Test]
        [Repeat(TestRepeatCount)]
        public async Task RepairDeletedAccount_calls_EnsureStorageEmpty()
        {
            RemoteDbContext remote = new(_logManager);

            // Final state has no record of KeccakA — account was removed (e.g. SELFDESTRUCT).
            // KeccakB exists so the state tree is not entirely empty.
            StateTree state = remote.StateTree;
            state.Set(TestItem.KeccakB, Build.An.Account.WithNonce(2).TestObject);
            state.Commit();

            List<ValueHash256> clearedAddresses = [];

            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
            {
                builder.AddDecorator<ITreeSyncStore>((ctx, inner) =>
                    new TrackingTreeSyncStore(inner, clearedAddresses));
            });
            IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();

            local.SetAccountsAndCommit(
                (TestItem.KeccakB, Build.An.Account.WithNonce(2).TestObject));

            local.DeleteStateRoot();

            // Earlier sync wrote storage for KeccakA before the account was deleted upstream.
            container.Resolve<StateSyncPivot>().UpdatedStorages.Add(TestItem.KeccakA);

            SafeContext ctx = container.Resolve<SafeContext>();
            await ActivateAndWait(ctx);

            local.CompareTrees(remote, _logger, "END");
            Assert.That(clearedAddresses, Does.Contain(TestItem.KeccakA.ValueHash256), "EnsureStorageEmpty should be called when the account no longer exists in final state");
        }

        private class TrackingTreeSyncStore(ITreeSyncStore inner, List<ValueHash256> clearedAddresses) : ITreeSyncStore
        {
            public int SavedStateRoots { get; private set; }
            public int FinalizedCount { get; private set; }
            public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.NodeExists(address, path, hash);
            public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.RemoveMismatchedNode(address, path, hash);
            public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data)
            {
                if (address is null && path.Length == 0) SavedStateRoots++;
                inner.SaveNode(address, path, hash, data);
            }
            public void EnsureStorageEmpty(in ValueHash256 address) { clearedAddresses.Add(address); inner.EnsureStorageEmpty(address); }
            public void FinalizeSync(BlockHeader pivotHeader)
            {
                FinalizedCount++;
                inner.FinalizeSync(pivotHeader);
            }
            public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => inner.CreateVerificationContext(rootNodeData);
        }

        [Test]
        [Repeat(TestRepeatCount)]
        [CancelAfter(10000)]
        public async Task Pending_items_cache_mechanism_works_across_root_changes(CancellationToken cancellation)
        {
            RemoteDbContext remote = new(_logManager);
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code0).Bytes] = TrieScenarios.Code0;
            remote.CodeDb[Keccak.Compute(TrieScenarios.Code1).Bytes] = TrieScenarios.Code1;

            // Set some data
            for (byte i = 0; i < 12; i++)
            {
                StorageTree storage = SetStorage(remote.TrieStore, (byte)(i + 1), TestItem.Addresses[i]);
                remote.StateTree.Set(
                    TestItem.Addresses[i],
                    TrieScenarios.AccountJustState0
                        .WithChangedBalance((UInt256)(i + 10))
                        .WithChangedNonce(1UL)
                        .WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code0))
                        .WithChangedStorageRoot(storage.RootHash));
            }
            remote.StateTree.UpdateRootHash();
            remote.StateTree.Commit();

            await using IContainer container = PrepareDownloader(remote);
            SafeContext ctx = container.Resolve<SafeContext>();
            ctx.TreeFeed.ResetStateRootToBestSuggested();
            ISyncDownloader<StateSyncBatch> downloader = container.Resolve<ISyncDownloader<StateSyncBatch>>();

            async Task<int> RunOneRequest()
            {
                // Drive TreeSync directly: the feed wrapper only returns null on cancellation,
                // round-termination signalling lives in StateSyncRunner. This test wants the
                // single-shot "is there a batch right now" semantics that TreeSync exposes.
                if (ctx.TreeFeed.IsSyncRoundFinished()) return 0;
                using StateSyncBatch? request = await ctx.TreeFeed.PrepareRequest();
                if (request is null) return 0;
                PeerInfo peer = new(ctx.SyncPeerMocks[0]);
                await downloader.Dispatch(peer, request!, cancellation);
                int requestCount = request.RequestedNodes?.Count ?? 0;
                ctx.TreeFeed.HandleResponse(request, peer);
                return requestCount;
            }

            int totalRequest = 0;
            for (int i = 0; i < 5; i++)
            {
                int oneCycleRequest = await RunOneRequest();
                if (oneCycleRequest == 0) break;
                totalRequest += oneCycleRequest;
            }

            for (byte i = 0; i < 4; i++)
            {
                StorageTree storage = SetStorage(remote.TrieStore, (byte)(i + 2), TestItem.Addresses[i]);
                remote.StateTree.Set(
                    TestItem.Addresses[i],
                    TrieScenarios.AccountJustState0
                        .WithChangedBalance((UInt256)(i + 100))
                        .WithChangedNonce(2UL)
                        .WithChangedCodeHash(Keccak.Compute(TrieScenarios.Code1))
                        .WithChangedStorageRoot(storage.RootHash));
            }
            remote.StateTree.UpdateRootHash();
            remote.StateTree.Commit();

            await ctx.SuggestBlocksWithUpdatedRootHash(remote.StateTree.RootHash);

            ctx.ResetFeed();

            int remainingRequest = 0;
            for (int i = 0; i < 1000; i++)
            {
                int requestCount = await RunOneRequest();
                if (requestCount is 0) break;
                remainingRequest += requestCount;
            }

            Assert.That(remainingRequest, Is.EqualTo(100)); // Without the cache this would be 111
        }
    }
}
