// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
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
        public async Task Finalizes_synced_state_only_once_when_verification_passes(bool verified)
        {
            RemoteDbContext remote = new(_logManager);
            remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.TestObject);
            remote.StateTree.Commit();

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
                    }));
            });

            SafeContext ctx = container.Resolve<SafeContext>();
            Task sync = ctx.RunFinalizingFeed(ctx.CancellationToken).WaitAsync(TimeSpan.FromMilliseconds(TimeoutLength));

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

            TrackingTreeSyncStoreCounters trackingCounters = new();
            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
                builder.AddDecorator<ITreeSyncStore>((_, inner) => new TrackingTreeSyncStore(inner, trackingCounters)));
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
                using StateSyncBatch? request = await ctx.TreeFeed.PrepareRequest();
                if (i == 0)
                {
                    Assert.That(request, Is.Not.Null);
                    Assert.That(request!.RequestedNodes!.Any(item => item.IsRoot), Is.True);
                }

                if (request is not null)
                {
                    await downloader.Dispatch(peer, request, ctx.CancellationToken);
                    ctx.TreeFeed.HandleResponse(request, peer);
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(ctx.TreeFeed.IsRootSaved, Is.False);
                    Assert.That(ctx.TreeFeed.IsSyncRoundFinished(), Is.False);
                    Assert.That(trackingCounters.FinalizedCount, Is.Zero);
                    Assert.That(trackingCounters.SavedStateRoots, Is.Zero);
                }

                if (i < sameRootResets) ctx.TreeFeed.ResetStateRoot();
            }
            ctx.SyncPeerMocks[0].SetFilter(null);
            await ActivateAndWait(ctx, runFeed: ctx.RunFinalizingFeed);

            local.CompareTrees(remote, _logger, "END");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.TreeFeed.IsRootSaved, Is.True);
                Assert.That(trackingCounters.FinalizedCount, Is.EqualTo(1));
                Assert.That(trackingCounters.SavedStateRoots, Is.EqualTo(1));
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

            TrackingTreeSyncStoreCounters trackingCounters = new();

            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
            {
                builder.AddDecorator<ITreeSyncStore>((_, inner) => new TrackingTreeSyncStore(inner, trackingCounters));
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
            Assert.That(trackingCounters.ClearedAddresses, Does.Contain(TestItem.KeccakA.ValueHash256), "EnsureStorageEmpty should be called for account with empty storage root in UpdatedStorages");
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

            TrackingTreeSyncStoreCounters trackingCounters = new();

            await using IContainer container = PrepareDownloader(remote, configureBuilder: builder =>
            {
                builder.AddDecorator<ITreeSyncStore>((_, inner) => new TrackingTreeSyncStore(inner, trackingCounters));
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
            Assert.That(trackingCounters.ClearedAddresses, Does.Contain(TestItem.KeccakA.ValueHash256), "EnsureStorageEmpty should be called when the account no longer exists in final state");
        }

        private sealed class TrackingTreeSyncStore(ITreeSyncStore inner, TrackingTreeSyncStoreCounters counters) : ITreeSyncStore
        {
            public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.NodeExists(address, path, hash);
            public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode) =>
                inner.NodeExists(address, path, hash, out mayHaveMismatchedNode);
            public bool NodeExistsOrRemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) =>
                inner.NodeExistsOrRemoveMismatchedNode(address, path, hash);
            public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.RemoveMismatchedNode(address, path, hash);
            public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data)
            {
                if (address is null && path.Length == 0) counters.RecordSavedStateRoot();
                inner.SaveNode(address, path, hash, data);
            }
            public void InvalidateNode(Hash256? address, in TreePath path, in ValueHash256 hash, TrieNode node) =>
                inner.InvalidateNode(address, path, hash, node);
            public bool InvalidatesNodes => inner.InvalidatesNodes;
            public void EnsureStorageEmpty(in ValueHash256 address) { counters.RecordClearedAddress(in address); inner.EnsureStorageEmpty(address); }
            public void FinalizeSync(BlockHeader pivotHeader)
            {
                counters.RecordFinalized();
                inner.FinalizeSync(pivotHeader);
            }
            public bool HasStagedRoot(BlockHeader pivotHeader) => inner.HasStagedRoot(pivotHeader);
            public void PublishVerifiedRoot(BlockHeader pivotHeader) => inner.PublishVerifiedRoot(pivotHeader);
            public void ReleaseVerifiedRoot() => inner.ReleaseVerifiedRoot();
            public bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken) => inner.VerifyState(pivotHeader, cancellationToken);
            public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => inner.CreateVerificationContext(rootNodeData);
        }

        private sealed class TrackingTreeSyncStoreCounters
        {
            private readonly ConcurrentQueue<ValueHash256> _clearedAddresses = new();
            private int _savedStateRoots;
            private int _finalizedCount;

            public int SavedStateRoots => Volatile.Read(ref _savedStateRoots);
            public int FinalizedCount => Volatile.Read(ref _finalizedCount);
            public IEnumerable<ValueHash256> ClearedAddresses => _clearedAddresses;

            public void RecordSavedStateRoot() => Interlocked.Increment(ref _savedStateRoots);

            public void RecordFinalized() => Interlocked.Increment(ref _finalizedCount);

            public void RecordClearedAddress(in ValueHash256 address) => _clearedAddresses.Enqueue(address);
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
