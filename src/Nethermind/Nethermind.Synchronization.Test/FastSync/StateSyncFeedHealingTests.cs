// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.State.Snap;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.FastSync;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
[TestFixture]
[Parallelizable(ParallelScope.All)]
public class StateSyncFeedHealingTests : StateSyncFeedTestsBase
{
    [Test]
    public async Task HealTreeWithoutBoundaryProofs()
    {
        RemoteDbContext remote = new(_logManager);
        TestItem.Tree.FillStateTreeWithTestAccounts(remote.StateTree);

        Hash256 rootHash = remote.StateTree.RootHash;

        await using IContainer container = PrepareDownloader(remote, syncDispatcherAllocateTimeoutMs: 2000);
        IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();
        ISnapTrieFactory snapTrieFactory = container.Resolve<ISnapTrieFactory>();

        ProcessAccountRange(remote.StateTree, snapTrieFactory, 1, rootHash, TestItem.Tree.AccountsWithPaths);

        SafeContext ctx = container.Resolve<SafeContext>();
        await ActivateAndWait(ctx);

        DetailedProgress data = ctx.TreeFeed.GetDetailedProgress();

        local.CompareTrees(remote, _logger, "END");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(local.RootHash, Is.EqualTo(remote.StateTree.RootHash));

            // I guess state root will be requested regardless
            Assert.That(data.RequestedNodesCount, Is.EqualTo(1));   // 4 boundary proof nodes stitched together => 0
        }
    }

    [Test]
    public async Task HealBigSqueezedRandomTree()
    {
        RemoteDbContext remote = new(_logManager);

        int pathPoolCount = 100_000;
        Hash256[] pathPool = new Hash256[pathPoolCount];

        for (int i = 0; i < pathPoolCount; i++)
        {
            byte[] key = new byte[32];
            // Snap can't actually use GetTrieNodes where the path is exactly 64 nibble. So *255.
            ((UInt256)(i * 255)).ToBigEndian(key);
            Hash256 keccak = new(key);
            pathPool[i] = keccak;
        }

        ulong blockJumps = 5;

        // Store accounts snapshot at each block number
        SortedDictionary<Hash256, Account>[] accountsAtBlock = new SortedDictionary<Hash256, Account>[blockJumps + 1];
        Hash256[] rootHashAtBlock = new Hash256[blockJumps + 1];

        // Initialize accounts
        SortedDictionary<Hash256, Account> accounts = [];

        // Generate initial Remote Tree (block 0)
        for (int accountIndex = 0; accountIndex < 10000; accountIndex++)
        {
            Account account = TestItem.GenerateRandomAccount();
            Hash256 path = pathPool[TestItem.Random.Next(pathPool.Length - 1)];

            remote.StateTree.Set(path, account);
            accounts[path] = account;
        }

        remote.StateTree.Commit();

        // Pre-build all blocks and store state at each block
        for (ulong blockNumber = 1; blockNumber <= blockJumps; blockNumber++)
        {
            // Store snapshot of accounts and root hash at this block
            accountsAtBlock[blockNumber] = [with(accounts)];
            rootHashAtBlock[blockNumber] = remote.StateTree.RootHash;

            // Modify tree for next block
            for (int accountIndex = 0; accountIndex < 1000; accountIndex++)
            {
                Account account = TestItem.GenerateRandomAccount();
                Hash256 path = pathPool[TestItem.Random.Next(pathPool.Length - 1)];

                if (accounts.ContainsKey(path))
                {
                    if (TestItem.Random.NextSingle() > 0.5)
                    {
                        remote.StateTree.Set(path, account);
                        accounts[path] = account;
                    }
                    else
                    {
                        remote.StateTree.Set(path, null);
                        accounts.Remove(path);
                    }
                }
                else
                {
                    remote.StateTree.Set(path, account);
                    accounts[path] = account;
                }
            }

            remote.StateTree.Commit();
        }

        // Final state root
        Hash256 finalRootHash = remote.StateTree.RootHash;

        await using IContainer container = PrepareDownloader(remote, syncDispatcherAllocateTimeoutMs: 1000);
        IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();
        ISnapTrieFactory snapTrieFactory = container.Resolve<ISnapTrieFactory>();

        int startingHashIndex = 0;
        int endHashIndex;

        // Now process account ranges using stored snapshots
        for (ulong blockNumber = 1; blockNumber <= blockJumps; blockNumber++)
        {
            // Set remote tree to the state at this block number
            remote.StateTree.RootHash = rootHashAtBlock[blockNumber];
            SortedDictionary<Hash256, Account> blockAccounts = accountsAtBlock[blockNumber];

            for (int i = 0; i < 19; i++)
            {
                endHashIndex = startingHashIndex + 1000;

                ProcessAccountRange(remote.StateTree, snapTrieFactory, blockNumber, rootHashAtBlock[blockNumber],
                   blockAccounts.Where(a => a.Key >= pathPool[startingHashIndex] && a.Key <= pathPool[endHashIndex]).Select(a => new PathWithAccount(a.Key, a.Value.ToStruct())).ToArray());

                startingHashIndex = endHashIndex + 1;
            }
        }

        // Set remote tree back to final state for remaining processing
        remote.StateTree.RootHash = finalRootHash;

        endHashIndex = startingHashIndex + 1000;
        while (endHashIndex < pathPool.Length - 1)
        {
            endHashIndex = startingHashIndex + 1000;
            if (endHashIndex > pathPool.Length - 1)
            {
                endHashIndex = pathPool.Length - 1;
            }

            ProcessAccountRange(remote.StateTree, snapTrieFactory, blockJumps, finalRootHash,
                accounts.Where(a => a.Key >= pathPool[startingHashIndex] && a.Key <= pathPool[endHashIndex]).Select(a => new PathWithAccount(a.Key, a.Value.ToStruct())).ToArray());

            startingHashIndex += 1000;
        }

        SafeContext ctx = container.Resolve<SafeContext>();
        await ActivateAndWait(ctx);

        DetailedProgress data = ctx.TreeFeed.GetDetailedProgress();

        local.UpdateRootHash();
        local.CompareTrees(remote, _logger, "END");
        _logger.Info($"REQUESTED NODES TO HEAL: {data.RequestedNodesCount}");
        Assert.That(data.RequestedNodesCount, Is.LessThan(accounts.Count / 2));
    }

    [Test]
    public async Task Protected_recheck_routes_a_node_that_appears_after_the_fast_path_to_already_saved()
    {
        RemoteDbContext remote = new(_logManager);
        remote.StateTree.Set(TestItem.KeccakA, Build.An.Account.WithBalance(1).TestObject);
        remote.StateTree.Commit();

        AppearingNodeStats stats = new();
        await using IContainer container = BuildTestContainerBuilder(remote)
            .AddDecorator<ITreeSyncStore>((_, inner) => new AppearingNodeTreeSyncStore(inner, stats))
            .Build();
        IStateSyncTestOperation local = container.Resolve<IStateSyncTestOperation>();
        local.SetAccountsAndCommit((TestItem.KeccakB, Build.An.Account.WithBalance(2).TestObject));
        Assert.That(local.RootHash, Is.Not.EqualTo(remote.StateTree.RootHash));

        SafeContext ctx = container.Resolve<SafeContext>();
        ctx.TreeFeed.ResetStateRootToBestSuggested();

        using StateSyncBatch? request = await ctx.TreeFeed.PrepareRequest();
        DetailedProgress data = ctx.TreeFeed.GetDetailedProgress();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.Null);
            Assert.That(stats.ProtectedRechecks, Is.EqualTo(1));
            Assert.That(stats.Removals, Is.Zero);
            Assert.That(data.RequestedNodesCount, Is.Zero);
            Assert.That(data.CheckWasCached, Is.Zero);
            Assert.That(data.StateWasThere, Is.EqualTo(1));
            Assert.That(data.StateWasNotThere, Is.Zero);
        }
    }

    /// <summary>
    /// Response handlers and the request loop used to check node existence under the lock every node write takes
    /// exclusively, so a single slow write held up all of them and healing ran about one request at a time.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task Requests_keep_flowing_while_a_node_write_is_in_progress(CancellationToken cancellationToken)
    {
        // A root branch over a leaf at nibble 0 and a branch at nibble 1 that holds two more leaves.
        RemoteDbContext remote = new(_logManager);
        remote.StateTree.Set(new Hash256("0x0000000000000000000000000000000000000000000000000000000000000001"), Build.An.Account.WithBalance(1).TestObject);
        remote.StateTree.Set(new Hash256("0x1000000000000000000000000000000000000000000000000000000000000001"), Build.An.Account.WithBalance(2).TestObject);
        remote.StateTree.Set(new Hash256("0x1100000000000000000000000000000000000000000000000000000000000001"), Build.An.Account.WithBalance(3).TestObject);
        remote.StateTree.Commit();

        WriteGate gate = new();
        // Snap mode, as healing runs in: plain fast sync caps batches near the root to a single node.
        await using IContainer container = BuildTestContainerBuilder(remote)
            .AddDecorator<ISyncConfig>((_, config) =>
            {
                config.SnapSync = true;
                return config;
            })
            .AddDecorator<ITreeSyncStore>((_, inner) => new GatedWritesTreeSyncStore(inner, gate))
            .Build();
        SafeContext ctx = container.Resolve<SafeContext>();
        ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
        // Served responses record transfer speed against the peer's node.
        syncPeer.Node.Returns(new Nethermind.Stats.Model.Node(TestItem.PublicKeyA, "127.0.0.1", 30303));
        PeerInfo peer = new(syncPeer);
        TreePath leafPath = TreePath.FromNibble([0]);
        ctx.TreeFeed.ResetStateRootToBestSuggested();

        StateSyncBatch root = (await ctx.Feed.PrepareRequest(cancellationToken))!;
        Answer(root, static _ => true);
        ctx.Feed.HandleResponse(root, peer);

        // The branch goes back unanswered ahead of the leaf, so it is queued again before the leaf write starts.
        StateSyncBatch top = (await ctx.Feed.PrepareRequest(cancellationToken))!;
        IList<StateSyncItem> topNodes = top.RequestedNodes!;
        Assert.That(topNodes, Has.Count.EqualTo(2));
        if (topNodes[0].Path.Equals(leafPath)) (topNodes[0], topNodes[1]) = (topNodes[1], topNodes[0]);
        Answer(top, item => item.Path.Equals(leafPath));
        Task leafWrite = Task.Run(() => ctx.Feed.HandleResponse(top, peer), cancellationToken);
        Task? branchHandled = null;

        try
        {
            await gate.Entered.Task.WaitAsync(cancellationToken);

            StateSyncBatch branch = await PrepareWhileWriteHeld(ctx.Feed, cancellationToken);
            Assert.That(branch.RequestedNodes!.Single().Path, Is.EqualTo(TreePath.FromNibble([1])));
            Answer(branch, static _ => true);
            branchHandled = Task.Run(() => ctx.Feed.HandleResponse(branch, peer), cancellationToken);

            // The branch response queues its children one at a time, so a request taken meanwhile may hold only one.
            List<TreePath> leafPaths = [];
            while (leafPaths.Count < 2)
            {
                using StateSyncBatch leaves = await PrepareWhileWriteHeld(ctx.Feed, cancellationToken);
                leafPaths.AddRange(leaves.RequestedNodes!.Select(static item => item.Path));
            }

            Assert.That(leafPaths, Is.EquivalentTo(new[] { TreePath.FromNibble([1, 0]), TreePath.FromNibble([1, 1]) }),
                "the branch children were checked and queued while the write was in progress");
        }
        finally
        {
            gate.Open();
            await leafWrite;
            if (branchHandled is not null) await branchHandled;
        }

        void Answer(StateSyncBatch batch, Func<StateSyncItem, bool> answered)
        {
            IList<StateSyncItem> items = batch.RequestedNodes!;
            ArrayPoolList<byte[]> responses = new(items.Count, items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                responses[i] = answered(items[i]) ? remote.TrieStore.GetTrieStore(items[i].Address).LoadRlp(items[i].Path, items[i].Hash)! : [];
            }

            batch.Responses = new ByteArrayListAdapter(responses);
        }

        static async Task<StateSyncBatch> PrepareWhileWriteHeld(ISimpleSyncFeed<StateSyncBatch> feed, CancellationToken token)
        {
            Task<StateSyncBatch?> prepare = Task.Run(() => feed.PrepareRequest(token), token);
            Assert.That(await Task.WhenAny(prepare, Task.Delay(TimeSpan.FromSeconds(5), token)), Is.SameAs(prepare),
                "the next request waited for the node write in progress");
            return (await prepare)!;
        }
    }

    private sealed class WriteGate
    {
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Pass()
        {
            Entered.TrySetResult();
            _opened.Task.GetAwaiter().GetResult();
        }

        public void Open() => _opened.TrySetResult();
    }

    private sealed class GatedWritesTreeSyncStore(ITreeSyncStore inner, WriteGate gate) : ITreeSyncStore
    {
        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.NodeExists(address, path, hash);

        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode) =>
            inner.NodeExists(address, in path, in hash, out mayHaveMismatchedNode);

        public bool NodeExistsOrRemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) =>
            inner.NodeExistsOrRemoveMismatchedNode(address, in path, in hash);

        public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data)
        {
            gate.Pass();
            inner.SaveNode(address, path, hash, data);
        }

        public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => inner.RemoveMismatchedNode(address, path, hash);
        // This fixture models the non-invalidating store used by the concurrency assertion.
        public void InvalidateNode(Hash256? address, in TreePath path, in ValueHash256 hash, TrieNode node) { }
        public bool InvalidatesNodes => false;
        public void EnsureStorageEmpty(in ValueHash256 address) => inner.EnsureStorageEmpty(address);
        public void FinalizeSync(BlockHeader pivotHeader) => inner.FinalizeSync(pivotHeader);
        public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => inner.CreateVerificationContext(rootNodeData);
    }

    private sealed class AppearingNodeStats
    {
        public int ProtectedRechecks { get; set; }
        public int Removals { get; set; }
    }

    private sealed class AppearingNodeTreeSyncStore(ITreeSyncStore inner, AppearingNodeStats stats) : ITreeSyncStore
    {
        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) =>
            inner.NodeExists(address, in path, in hash);

        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash, out bool mayHaveMismatchedNode)
        {
            bool exists = inner.NodeExists(address, in path, in hash, out mayHaveMismatchedNode);
            if (address is null && path == TreePath.Empty && !exists) mayHaveMismatchedNode = true;
            return exists;
        }

        public bool NodeExistsOrRemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash)
        {
            if (address is null && path == TreePath.Empty)
            {
                stats.ProtectedRechecks++;
                return true;
            }

            return inner.NodeExistsOrRemoveMismatchedNode(address, in path, in hash);
        }

        public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data) =>
            inner.SaveNode(address, in path, in hash, data);

        public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash)
        {
            stats.Removals++;
            inner.RemoveMismatchedNode(address, in path, in hash);
        }

        public void EnsureStorageEmpty(in ValueHash256 address) => inner.EnsureStorageEmpty(in address);
        public void FinalizeSync(BlockHeader pivotHeader) => inner.FinalizeSync(pivotHeader);
        public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => inner.CreateVerificationContext(rootNodeData);
    }

    private static void ProcessAccountRange(StateTree remoteStateTree, ISnapTrieFactory snapTrieFactory, ulong blockNumber, Hash256 rootHash, PathWithAccount[] accounts)
    {
        ValueHash256 startingHash = accounts.First().Path;
        ValueHash256 endHash = accounts.Last().Path;
        Hash256 limitHash = Keccak.MaxValue;

        AccountProofCollector accountProofCollector = new(startingHash.Bytes);
        remoteStateTree.Accept(accountProofCollector, remoteStateTree.RootHash);
        byte[][] firstProof = accountProofCollector.BuildResult().Proof;
        accountProofCollector = new(endHash.Bytes);
        remoteStateTree.Accept(accountProofCollector, remoteStateTree.RootHash);
        byte[][] lastProof = accountProofCollector.BuildResult().Proof;

        (AddRangeResult _, _, ArrayPoolList<PathWithAccount>? accountsWithStorage,
            ArrayPoolList<ValueHash256>? codeHashes, _) = SnapProviderHelper.AddAccountRange(
            snapTrieFactory, blockNumber, rootHash, startingHash, limitHash, accounts,
            new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof))));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();
    }
}
