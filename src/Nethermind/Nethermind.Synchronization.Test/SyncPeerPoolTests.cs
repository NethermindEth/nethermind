// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.SkipList;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Events;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.P2P;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.Peers;
using Nethermind.Synchronization.Peers.AllocationStrategies;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test;

[Parallelizable(ParallelScope.All)]
public class SyncPeerPoolTests
{
    private class Context : IAsyncDisposable
    {
        public INodeStatsManager Stats { get; }
        public IBlockTree BlockTree { get; }
        public IBlockInfoSkipList BlockInfoSkipList { get; }
        public IBetterPeerStrategy PeerStrategy { get; }
        public SyncPeerPool Pool { get; set; }

        public Context()
        {
            BlockTree = Substitute.For<IBlockTree>();
            BlockInfoSkipList = Substitute.For<IBlockInfoSkipList>();
            Stats = Substitute.For<INodeStatsManager>();
            PeerStrategy = new TotalDifficultyBetterPeerStrategy(LimboLogs.Instance);
            Pool = new SyncPeerPool(BlockTree, BlockInfoSkipList, Stats, PeerStrategy, LimboLogs.Instance, 25, 50);
        }

        public async ValueTask DisposeAsync() =>
            await Pool.DisposeAsync();
    }

    private class SimpleSyncPeerMock(PublicKey publicKey, string description = "simple mock") : ISyncPeer
    {
        public string Name => "SimpleMock";

        public Hash256 HeadHash { get; set; } = null!;
        public byte ProtocolVersion { get; set; }
        public bool CanGetNodeData => ProtocolVersion < EthVersions.Eth67;
        public string ProtocolCode { get; } = null!;
        public Node Node { get; } = new Node(publicKey, "127.0.0.1", 30303);
        public string ClientId { get; } = description;
        public ulong HeadNumber { get; set; }
        public UInt256? TotalDifficulty { get; set; } = 1;
        public bool IsInitialized { get; set; }
        public bool IsPriority { get; set; }

        public bool DisconnectRequested { get; private set; }

        public void Disconnect(DisconnectReason reason, string details) =>
            DisconnectRequested = true;

        public Task<OwnedBlockBodies> GetBlockBodies(IReadOnlyList<Hash256> blockHashes, CancellationToken token) =>
            Task.FromResult(new OwnedBlockBodies([]));

        public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(ulong number, int maxBlocks, int skip, CancellationToken token) =>
            Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(ArrayPoolList<BlockHeader>.Empty());

        public Task<IOwnedReadOnlyList<BlockHeader>?> GetBlockHeaders(Hash256 startHash, int maxBlocks, int skip, CancellationToken token) =>
            _headersByHashFailure is not null ? Task.FromException<IOwnedReadOnlyList<BlockHeader>?>(_headersByHashFailure)
                : Task.FromResult<IOwnedReadOnlyList<BlockHeader>?>(
                    AnswersWithNullHeader ? [with([null!])]
                        : HeaderToReturn is null ? ArrayPoolList<BlockHeader>.Empty()
                            : [with([HeaderToReturn])]);

        /// <summary>
        /// Header this peer answers header requests with, whatever hash was asked for. When unset, head-header
        /// requests are answered with an arbitrary header and by-hash requests with an empty list.
        /// </summary>
        public BlockHeader? HeaderToReturn { get; set; }

        /// <summary>
        /// Makes the peer answer head-header requests with nothing, as a peer that does not have the block does.
        /// </summary>
        public bool HeadHeaderUnavailable { get; set; }

        /// <summary>
        /// Makes the peer answer with a single null header, which is how an empty list item decodes off the wire.
        /// </summary>
        public bool AnswersWithNullHeader { get; set; }

        /// <summary>
        /// When set, head-header requests wait for this task first, which keeps a refresh in flight without a timer.
        /// </summary>
        public Task? HeadHeaderGate { get; set; }

        public async Task<BlockHeader?> GetHeadBlockHeader(Hash256? hash, CancellationToken token)
        {
            if (HeadHeaderGate is not null)
            {
                await HeadHeaderGate;
            }

            if (_headHeaderFailure is not null)
            {
                throw _headHeaderFailure;
            }

            if (_shouldTimeout)
            {
                throw new TimeoutException("Timed out");
            }

            if (_headerResponseTime.HasValue)
            {
                await Task.Delay(_headerResponseTime.Value, CancellationToken.None);
            }

            IsInitialized = true;
            return await Task.FromResult(HeadHeaderUnavailable ? null : HeaderToReturn ?? Build.A.BlockHeader.TestObject);
        }

        public void NotifyOfNewBlock(Block block, UInt256 totalDifficulty, SendBlockMode mode)
        {
        }

        public PublicKey Id => Node.Id;

        public void SendNewTransactions(ReadOnlySpan<Transaction> txs, bool sendFullTx) { }

        public Task<IOwnedReadOnlyList<TxReceipt[]?>> GetReceipts(IReadOnlyList<Hash256> blockHash, CancellationToken token) =>
            Task.FromResult<IOwnedReadOnlyList<TxReceipt[]?>>(ArrayPoolList<TxReceipt[]?>.Empty());

        public Task<IByteArrayList> GetNodeData(IReadOnlyList<Hash256> hashes, CancellationToken token) =>
            Task.FromResult<IByteArrayList>(EmptyByteArrayList.Instance);

        private int? _headerResponseTime;

        private Exception? _headHeaderFailure;

        private Exception? _headersByHashFailure;

        private bool _shouldTimeout;

        public void SetHeaderResponseTime(int responseTime)
        {
            if (responseTime > 5000)
            {
                _shouldTimeout = true;
            }

            _headerResponseTime = responseTime;
        }

        /// <summary>
        /// Makes the peer fail by-hash header requests with <paramref name="failure"/>, and head-header requests
        /// too unless <paramref name="byHashOnly"/> is set.
        /// </summary>
        public void SetHeaderFailure(Exception? failure, bool byHashOnly = false)
        {
            _headHeaderFailure = byHashOnly ? null : failure;
            _headersByHashFailure = failure;
        }

        public void RegisterSatelliteProtocol<T>(string protocol, T protocolHandler) where T : class =>
            throw new NotImplementedException();

        public bool TryGetSatelliteProtocol<T>(string protocol, out T protocolHandler) where T : class =>
            throw new NotImplementedException();
    }

    // Peer wake-up from shallow sleep is time-based and does not signal waiting allocations,
    // so the retry delay must stay bounded or a long-peerless node reacts arbitrarily late.
    [TestCase(1, 10)]
    [TestCase(50, 500)]
    [TestCase(100, 1000)]
    [TestCase(10_000, 1000)]
    [TestCase(int.MaxValue, 1000)]
    public void Allocate_retry_backoff_is_capped(int tryCount, int expectedWaitTime) =>
        Assert.That(SyncPeerPool.GetAllocationWaitTime(tryCount), Is.EqualTo(expectedWaitTime));

    [Test]
    public async Task Can_remove_peer_whose_refresh_token_is_already_disposed()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA);
        peer.SetHeaderResponseTime(5000);
        ctx.Pool.AddPeer(peer);

        // The refresh continuation disposes the source concurrently with RemovePeer's cancel;
        // model the lost race by planting an already-disposed source. The slow header response
        // parks the real refresh so nothing removes the planted entry.
        CancellationTokenSource disposedSource = new();
        disposedSource.Dispose();
        Assert.That(
            () => ctx.Pool.TryReplaceRefreshCancellation(peer.Node.Id, disposedSource),
            Is.True.After(10_000, 10),
            "guard: the refresh must register its cancellation source first");
        Assert.That(ctx.Pool.RefreshCancellationIs(peer.Node.Id, disposedSource), Is.True,
            "guard: the planted source must still be registered when RemovePeer runs, or the cancel path is never exercised");

        Assert.That(() => ctx.Pool.RemovePeer(peer), Throws.Nothing);
    }

    [Test]
    public async Task Peer_total_difficulty_is_derived_locally_for_its_head_only([Values] bool headIsGenesis)
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).WithDifficulty(1000).TestObject;
        BlockHeader child = Build.A.BlockHeader.WithParent(genesis).WithDifficulty(1000).TestObject;
        BlockHeader head = headIsGenesis ? genesis : child;
        BlockHeader sibling = headIsGenesis
            ? Build.A.BlockHeader.WithNumber(0).WithDifficulty(500).TestObject
            : Build.A.BlockHeader.WithParent(genesis).WithDifficulty(500).TestObject;
        ctx.BlockTree.Genesis.Returns(genesis);
        ctx.BlockTree.FindHeader(genesis.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(genesis);
        ctx.BlockTree.FindHeader(child.Hash!, Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(child);
        ctx.BlockInfoSkipList.GetTotalDifficulty(Arg.Is<BlockHeader>(h => h.Hash == genesis.Hash)).Returns((UInt256?)1000);

        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA) { HeadHash = head.Hash!, TotalDifficulty = UInt256.MaxValue };
        ctx.Pool.AddPeer(peer);
        ctx.Pool.UpdateSyncPeerHeadIfHeaderIsBetter(peer, sibling);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.TotalDifficulty, Is.EqualTo(headIsGenesis ? (UInt256)1000 : (UInt256)2000));
            Assert.That(peer.HeadHash, Is.EqualTo(head.Hash));
            Assert.That(peer.HeadNumber, Is.EqualTo(head.Number));
        }

        if (headIsGenesis)
        {
            peer.HeadHash = sibling.Hash!;
            ctx.Pool.UpdateSyncPeerHeadIfHeaderIsBetter(peer, sibling);
            Assert.That(peer.TotalDifficulty, Is.EqualTo((UInt256)1000), "a foreign genesis advertised as the peer's head must not set its total difficulty");
        }
    }

    [Test]
    public async Task Cannot_add_when_not_started()
    {
        await using Context ctx = new();
        for (int i = 0; i < 3; i++)
        {
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(0));
            ctx.Pool.AddPeer(new SimpleSyncPeerMock(TestItem.PublicKeys[i]));
        }
    }

    [Test]
    public async Task Will_disconnect_one_when_at_max()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 25);
        await WaitForPeersInitialization(ctx);
        ctx.Pool.DropUselessPeers(true);
        Assert.That(peers.Any(static p => p.DisconnectRequested), Is.True);
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Will_disconnect_when_refresh_exception_is_not_cancelled(bool isExceptionOperationCanceled, bool isDisconnectRequested)
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 25);
        SimpleSyncPeerMock peer = peers[0];

        Exception refreshException = isExceptionOperationCanceled ? new OperationCanceledException() : new Exception();
        ctx.Pool.ReportRefreshFailed(peer, "test with cancellation", refreshException);
        Assert.That(peer.DisconnectRequested, Is.EqualTo(isDisconnectRequested));
    }

    [Test]
    public async Task Will_not_disconnect_any_priority_peer_if_their_amount_is_lower_than_max([Values(0, 10, 24)] byte number)
    {
        const int peersMaxCount = 25;
        const int priorityPeersMaxCount = 25;
        await using Context ctx = new();
        ctx.Pool = new SyncPeerPool(ctx.BlockTree, ctx.BlockInfoSkipList, ctx.Stats, ctx.PeerStrategy, LimboLogs.Instance, peersMaxCount, priorityPeersMaxCount, 50);
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, peersMaxCount);

        // setting priority to all peers except one - peers[number]
        for (int i = 0; i < priorityPeersMaxCount; i++)
        {
            if (i != number)
            {
                ctx.Pool.SetPeerPriority(peers[i].Id);
            }
        }
        await WaitForPeersInitialization(ctx);
        ctx.Pool.DropUselessPeers(true);
        Assert.That(peers[number].DisconnectRequested, Is.True);
    }

    [Test]
    public async Task Can_disconnect_priority_peer_if_their_amount_is_max()
    {
        const int peersMaxCount = 25;
        const int priorityPeersMaxCount = 25;
        await using Context ctx = new();
        ctx.Pool = new SyncPeerPool(ctx.BlockTree, ctx.BlockInfoSkipList, ctx.Stats, ctx.PeerStrategy, LimboLogs.Instance, peersMaxCount, priorityPeersMaxCount, 50);
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, peersMaxCount);

        foreach (SimpleSyncPeerMock peer in peers)
        {
            ctx.Pool.SetPeerPriority(peer.Id);
        }
        await WaitForPeersInitialization(ctx);
        ctx.Pool.DropUselessPeers(true);
        Assert.That(peers.Any(static p => p.DisconnectRequested), Is.True);
    }

    // Neither static nor trusted peers are dropped by worst-peer eviction; only plain peers are.
    [Test]
    public async Task Will_not_disconnect_static_or_trusted_peer([Values((byte)0, (byte)24)] byte number)
    {
        const int peersMaxCount = 25;
        await using Context ctx = new();
        ctx.Pool = new SyncPeerPool(ctx.BlockTree, ctx.BlockInfoSkipList, ctx.Stats, ctx.PeerStrategy, LimboLogs.Instance, peersMaxCount, 0, 50);
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, peersMaxCount);

        // Every peer is static or trusted except peers[number], the only droppable (plain) one.
        for (int i = 0; i < peersMaxCount; i++)
        {
            if (i == number) continue;
            if (i % 2 == 0) peers[i].Node.IsStatic = true;
            else peers[i].Node.IsTrusted = true;
        }

        await WaitForPeersInitialization(ctx);
        ctx.Pool.DropUselessPeers(true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers[number].DisconnectRequested, Is.True, "the only plain peer is droppable");
            Assert.That(peers.Where((p, i) => i != number).Any(static p => p.DisconnectRequested), Is.False, "static and trusted peers are never dropped");
        }
    }

    [Test]
    public async Task Should_increment_PriorityPeerCount_when_added_priority_peer_and_decrement_after_removal()
    {
        const int peersMaxCount = 1;
        const int priorityPeersMaxCount = 1;
        await using Context ctx = new();
        ctx.Pool = new SyncPeerPool(ctx.BlockTree, ctx.BlockInfoSkipList, ctx.Stats, ctx.PeerStrategy, LimboLogs.Instance, peersMaxCount, priorityPeersMaxCount, 50);

        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA) { IsPriority = true };
        ctx.Pool.Start();
        ctx.Pool.AddPeer(peer);
        await WaitForPeersInitialization(ctx);
        Assert.That(ctx.Pool.PriorityPeerCount, Is.EqualTo(1));

        ctx.Pool.RemovePeer(peer);
        Assert.That(ctx.Pool.PriorityPeerCount, Is.EqualTo(0));
    }

    [Test, NonParallelizable]
    public async Task Should_increment_PriorityPeerCount_when_called_SetPriorityPeer()
    {
        const int peersMaxCount = 1;
        const int priorityPeersMaxCount = 1;
        await using Context ctx = new();
        ctx.Pool = new SyncPeerPool(ctx.BlockTree, ctx.BlockInfoSkipList, ctx.Stats, ctx.PeerStrategy, LimboLogs.Instance, peersMaxCount, priorityPeersMaxCount, 50);

        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA) { IsPriority = false };
        ctx.Pool.Start();
        ctx.Pool.AddPeer(peer);
        await WaitForPeersInitialization(ctx);
        Assert.That(ctx.Pool.PriorityPeerCount, Is.EqualTo(0));

        Metrics.PriorityPeers = 0;
        Parallel.For(0, 20, _ => ctx.Pool.SetPeerPriority(peer.Id));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Pool.PriorityPeerCount, Is.EqualTo(1));
            Assert.That(Metrics.PriorityPeers, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Removing_a_duplicate_session_preserves_the_registered_priority_peer()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);
        SimpleSyncPeerMock registered = peers[0];
        SimpleSyncPeerMock duplicate = new(registered.Id);
        ctx.Pool.AddPeer(duplicate);
        ctx.Pool.SetPeerPriority(registered.Id);

        ctx.Pool.RemovePeer(duplicate);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(1));
            Assert.That(ctx.Pool.PriorityPeerCount, Is.EqualTo(1));
        }

        ctx.Pool.RemovePeer(registered);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ctx.Pool.PeerCount, Is.Zero);
            Assert.That(ctx.Pool.PriorityPeerCount, Is.Zero);
        }
    }

    [Test]
    public async Task Cannot_remove_when_stopped()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        ISyncPeer[] syncPeers = new ISyncPeer[3];
        for (int i = 0; i < 3; i++)
        {
            syncPeers[i] = new SimpleSyncPeerMock(TestItem.PublicKeys[i]);
            ctx.Pool.AddPeer(syncPeers[i]);
        }

        await ctx.Pool.DisposeAsync();

        for (int i = 3; i > 0; i--)
        {
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(3), $"Remove {i}");
            ctx.Pool.RemovePeer(syncPeers[i - 1]);
        }
    }

    [Test]
    public async Task Peer_count_is_valid_when_adding()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        for (int i = 0; i < 3; i++)
        {
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(i));
            ctx.Pool.AddPeer(new SimpleSyncPeerMock(TestItem.PublicKeys[i]));
        }
    }

    [Test]
    public async Task Does_not_crash_when_adding_twice_same_peer()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        ctx.Pool.AddPeer(new SimpleSyncPeerMock(TestItem.PublicKeyA));
        ctx.Pool.AddPeer(new SimpleSyncPeerMock(TestItem.PublicKeyA));

        Assert.That(ctx.Pool.PeerCount, Is.EqualTo(1));
    }

    [Test]
    public async Task Does_not_crash_when_removing_non_existing_peer()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        ctx.Pool.RemovePeer(new SimpleSyncPeerMock(TestItem.PublicKeyA));
        Assert.That(ctx.Pool.PeerCount, Is.EqualTo(0));
    }

    [Test]
    public async Task Peer_count_is_valid_when_removing()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        ISyncPeer[] syncPeers = new ISyncPeer[3];
        for (int i = 0; i < 3; i++)
        {
            syncPeers[i] = new SimpleSyncPeerMock(TestItem.PublicKeys[i]);
            ctx.Pool.AddPeer(syncPeers[i]);
        }

        for (int i = 3; i > 0; i--)
        {
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(i), $"Remove {i}");
            ctx.Pool.RemovePeer(syncPeers[i - 1]);
        }
    }

    [Test]
    public async Task Can_start()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
    }

    [Test]
    public async Task Can_start_and_stop()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
    }

    [Test]
    public async Task Can_refresh()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        ISyncPeer? syncPeer = Substitute.For<ISyncPeer>();
        syncPeer.Node.Returns(new Node(TestItem.PublicKeyA, "127.0.0.1", 30303));

        TaskCompletionSource secondCall = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int callCount = 0;
        syncPeer.When(p => p.GetHeadBlockHeader(Arg.Any<Hash256?>(), Arg.Any<CancellationToken>()))
            .Do(_ =>
            {
                if (Interlocked.Increment(ref callCount) == 2)
                    secondCall.TrySetResult();
            });

        ctx.Pool.AddPeer(syncPeer);
        ctx.Pool.RefreshTotalDifficulty(syncPeer, Keccak.Zero);

        await secondCall.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(callCount, Is.EqualTo(2));
    }

    [Test]
    public async Task Can_list_all_peers()
    {
        await using Context ctx = new();
        _ = await SetupPeers(ctx, 3);
        Assert.That(ctx.Pool.AllPeers.Count(), Is.EqualTo(3));
    }

    [Test]
    public async Task Can_borrow_peer()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);

        using SyncPeerAllocation allocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));

        Assert.That(allocation.Current?.SyncPeer, Is.SameAs(peers[0]));
    }

    [Test]
    public async Task Can_borrow_return_and_borrow_again()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);

        using (SyncPeerAllocation allocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true)))
        {
            Assert.That(allocation.Current?.SyncPeer, Is.SameAs(peers[0]));
        }

        using (SyncPeerAllocation allocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true)))
        {
            allocation.Dispose();
            allocation.Dispose();
        }

        using SyncPeerAllocation reallocated = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        Assert.That(reallocated.Current?.SyncPeer, Is.SameAs(peers[0]));
    }

    [Test]
    public async Task Can_borrow_many()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 2);

        using (SyncPeerAllocation firstAllocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true)))
        using (SyncPeerAllocation secondAllocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true)))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(secondAllocation.Current, Is.Not.SameAs(firstAllocation.Current), "first");
                Assert.That(firstAllocation.Current, Is.Not.Null, "first A");
            }
            Assert.That(secondAllocation.Current, Is.Not.Null, "first B");
        }

        using SyncPeerAllocation allocation1 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        using SyncPeerAllocation allocation2 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocation2.Current, Is.Not.SameAs(allocation1.Current));
            Assert.That(allocation1.Current, Is.Not.Null, "second A");
        }
        Assert.That(allocation2.Current, Is.Not.Null, "second B");
    }

    [Test]
    public async Task Does_not_allocate_sleeping_peers()
    {
        await using Context ctx = new();
        _ = await SetupPeers(ctx, 3);
        for (int i = 0; i < PeerInfo.SleepThreshold + 1; i++)
        {
            ctx.Pool.ReportNoSyncProgress(ctx.Pool.InitializedPeers.First(), AllocationContexts.All);
        }

        using SyncPeerAllocation allocation1 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        using SyncPeerAllocation allocation2 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        using SyncPeerAllocation allocation3 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocation1.HasPeer, Is.True);
            Assert.That(allocation2.HasPeer, Is.True);
            Assert.That(allocation3.HasPeer, Is.False);
        }
    }

    [Test]
    public async Task Can_wake_up_all_sleeping_peers()
    {
        await using Context ctx = new();
        _ = await SetupPeers(ctx, 3);
        ctx.Pool.ReportNoSyncProgress(ctx.Pool.InitializedPeers.First(), AllocationContexts.All);
        ctx.Pool.ReportNoSyncProgress(ctx.Pool.InitializedPeers.Last(), AllocationContexts.All);

        ctx.Pool.WakeUpAll();

        using SyncPeerAllocation allocation1 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        using SyncPeerAllocation allocation2 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        using SyncPeerAllocation allocation3 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocation1.HasPeer, Is.True);
            Assert.That(allocation2.HasPeer, Is.True);
            Assert.That(allocation3.HasPeer, Is.True);
        }
    }

    [Test]
    public async Task Initialized_peers()
    {
        await using Context ctx = new();
        _ = await SetupPeers(ctx, 3);
        Assert.That(ctx.Pool.InitializedPeers.Count(), Is.EqualTo(3));
    }

    [Test]
    public async Task Report_invalid_invokes_disconnection()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] _ = await SetupPeers(ctx, 3);
        PeerInfo peerInfo = ctx.Pool.InitializedPeers.First();
        ctx.Pool.ReportBreachOfProtocol(peerInfo, DisconnectReason.Other, "issue details");

        Assert.That(((SimpleSyncPeerMock)peerInfo.SyncPeer).DisconnectRequested, Is.True);
    }

    [TestCase(AllocationContexts.All)]
    [TestCase(AllocationContexts.BlockAccessLists)]
    public async Task Will_not_allocate_same_peer_to_two_allocations(AllocationContexts contexts)
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);
        peers[0].ProtocolVersion = EthVersions.Eth71;

        using SyncPeerAllocation allocation1 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), contexts);
        using SyncPeerAllocation allocation2 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), contexts);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocation1.Current?.SyncPeer, Is.SameAs(peers[0]));
            Assert.That(allocation2.Current, Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> RefreshFailures()
    {
        yield return new TestCaseData(new TimeoutException(), false).SetArgDisplayNames("timeout");
        yield return new TestCaseData(new AggregateException(new TimeoutException()), false).SetArgDisplayNames("faulted with timeout");
        yield return new TestCaseData(new AggregateException(new TaskCanceledException()), false).SetArgDisplayNames("faulted with cancellation");
        yield return new TestCaseData(new AggregateException(new AggregateException(new TimeoutException())), false).SetArgDisplayNames("nested timeout");
        yield return new TestCaseData(null, true).SetArgDisplayNames("no exception");
        yield return new TestCaseData(new AggregateException(new InvalidOperationException()), true).SetArgDisplayNames("faulted with other");
        yield return new TestCaseData(new AggregateException(new TimeoutException(), new InvalidOperationException()), true).SetArgDisplayNames("timeout and other");
        yield return new TestCaseData(new Exception("wrapper", new TimeoutException()), true).SetArgDisplayNames("timeout wrapped by a non-aggregate");
    }

    [TestCaseSource(nameof(RefreshFailures))]
    public async Task Disconnects_on_refresh_failure_unless_it_is_a_timeout_or_cancellation(Exception? failure, bool shouldDisconnect)
    {
        await using Context ctx = new();
        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA);

        ctx.Pool.ReportRefreshFailed(peer, "test", failure);

        Assert.That(peer.DisconnectRequested, Is.EqualTo(shouldDisconnect));
    }

    [Test]
    public async Task Puts_to_sleep_a_peer_whose_head_requests_keep_timing_out()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);
        PeerInfo peerInfo = ctx.Pool.InitializedPeers.Single();

        for (int i = 0; i < PeerInfo.SleepThreshold; i++)
        {
            ctx.Pool.ReportRefreshFailed(peers[0], "faulted", new AggregateException(new TimeoutException()));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peers[0].DisconnectRequested, Is.False);
            Assert.That(peerInfo.SleepingContexts, Is.EqualTo(AllocationContexts.All));
        }
    }

    [Test]
    public async Task Keeps_peer_whose_head_request_times_out_on_init()
    {
        await using Context ctx = new();
        Task refreshFinished = WhenRefreshFinishes(ctx);
        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA) { HeadHash = TestItem.KeccakA };
        // Makes the head request fault with a TimeoutException.
        peer.SetHeaderResponseTime(int.MaxValue);
        ctx.Pool.Start();
        ctx.Pool.AddPeer(peer);

        await refreshFinished.WaitAsync(TimeSpan.FromSeconds(30));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.DisconnectRequested, Is.False);
            Assert.That(peer.IsInitialized, Is.False);
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(1));
        }
        ctx.Stats.Received(1).ReportSyncEvent(peer.Node, NodeStatsEventType.SyncInitFailed);
    }

    [Test]
    public async Task Finished_refresh_leaves_a_newer_refresh_cancellable()
    {
        await using Context ctx = new();
        Task refreshFinished = WhenRefreshFinishes(ctx);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA) { HeadHash = TestItem.KeccakA, HeadHeaderGate = gate.Task };
        ctx.Pool.Start();
        ctx.Pool.AddPeer(peer);

        // Stands in for a newer refresh of the same peer that registered while the first one was in flight.
        using CancellationTokenSource newer = new();
        Assert.That(
            () => ctx.Pool.TryReplaceRefreshCancellation(peer.Node.Id, newer),
            Is.True.After(10_000, 10),
            "guard: the refresh must register its cancellation source first");
        gate.SetResult();
        await refreshFinished.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(ctx.Pool.RefreshCancellationIs(peer.Node.Id, newer), Is.True, "the finished refresh removed the newer registration");
        ctx.Pool.RemovePeer(peer);
        Assert.That(newer.IsCancellationRequested, Is.True);
    }

    [Test]
    public async Task Finished_refresh_unregisters_its_cancellation()
    {
        await using Context ctx = new();
        Task refreshFinished = WhenRefreshFinishes(ctx);
        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA) { HeadHash = TestItem.KeccakA };
        ctx.Pool.Start();
        ctx.Pool.AddPeer(peer);

        await refreshFinished.WaitAsync(TimeSpan.FromSeconds(30));

        using CancellationTokenSource other = new();
        Assert.That(ctx.Pool.TryReplaceRefreshCancellation(peer.Node.Id, other), Is.False);
    }

    [Test]
    public async Task It_is_fine_to_fail_init()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock peer = new(TestItem.PublicKeyA);
        peer.SetHeaderFailure(new Exception("Failed"));
        ctx.Pool.Start();
        ctx.Pool.AddPeer(peer);
        // GetHeadBlockHeader throws, so refresh routes through ReportRefreshFailed -> Disconnect.
        bool refreshAttempted = await Wait.ForCondition(() => peer.DisconnectRequested, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(50));
        Assert.That(refreshAttempted, Is.True, "refresh loop did not attempt the failing peer in time");

        using SyncPeerAllocation allocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        ctx.Pool.RemovePeer(peer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(allocation.Current, Is.EqualTo(null));
            Assert.That(ctx.Pool.PeerCount, Is.EqualTo(0));
        }
    }

    [Test]
    public async Task Does_not_fail_when_receiving_a_new_block_and_allocation_has_no_peer()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 1);

        using SyncPeerAllocation allocation = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true));
        allocation.Dispose();

        ctx.BlockTree.NewHeadBlock += Raise.EventWith(new object(), new BlockEventArgs(Build.A.Block.TestObject));
    }

    [Test]
    public async Task Can_borrow_async_many()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 2);

        Task<SyncPeerAllocation>[] allocationTasks = new Task<SyncPeerAllocation>[3];
        for (int i = 0; i < allocationTasks.Length; i++)
        {
            allocationTasks[i] = ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 50);
        }

        await Task.WhenAll(allocationTasks);

        SyncPeerAllocation[] allocations = allocationTasks.Select(static t => t.Result).ToArray();
        SyncPeerAllocation[] successfulAllocations = allocations.Where(static r => r.Current is not null).ToArray();

        // we had only two peers and 3 borrow calls so only two are successful
        Assert.That(successfulAllocations.Length, Is.EqualTo(2));

        foreach (SyncPeerAllocation allocation in successfulAllocations)
        {
            allocation.Dispose();
        }

        foreach (SyncPeerAllocation allocation in allocations)
        {
            // no peer assigned any more after calling free
            Assert.That(allocation.Current, Is.Null, "null A");
        }
    }

    [Test]
    public async Task Return_request_limit()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 1);

        PeerInfo thePeer = ctx.Pool.InitializedPeers.First();
        INodeStats nodeStat = Substitute.For<INodeStats>();
        ctx.Stats.GetOrAdd(thePeer.SyncPeer.Node).Returns(nodeStat);
        nodeStat.GetCurrentRequestLimit(RequestType.Headers).Returns(999);

        int? limit = await ctx.Pool.EstimateRequestLimit(RequestType.Headers, new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.Headers, default);

        Assert.That(limit, Is.EqualTo(999));
    }

    [Test]
    public async Task When_no_peer_will_cancel_on_cancellation_token()
    {
        await using Context ctx = new();
        using CancellationTokenSource cts = new();
        cts.CancelAfter(100);

        IOwnedReadOnlyList<BlockHeader>? result = await ctx.Pool.AllocateAndRun(
            static (peer) => { return peer.GetBlockHeaders(0, 1, 1, CancellationToken.None); },
            BySpeedStrategy.FastestHeader, AllocationContexts.Headers, cts.Token);

        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task Waiter_wakes_on_signal_after_free()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 1);

        // Allocate the only peer
        using SyncPeerAllocation first = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 1000);
        Assert.That(first.HasPeer, Is.True);

        // Start a second allocation that must wait (only 1 peer, already allocated)
        Task<SyncPeerAllocation> secondTask = ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 2000);

        // Dispose the first — this signals peers changed and wakes the waiter
        first.Dispose();

        using SyncPeerAllocation second = await secondTask;
        Assert.That(second.HasPeer, Is.True);
    }

    [Test]
    public async Task Cancellation_while_waiting_returns_failed_allocation()
    {
        await using Context ctx = new();
        ctx.Pool.Start();

        // No peers added — allocation will wait until cancelled
        using CancellationTokenSource cts = new();
        cts.CancelAfter(100);

        using SyncPeerAllocation result = await ctx.Pool.Allocate(
            new BySpeedStrategy(TransferSpeedType.Headers, true),
            AllocationContexts.All,
            5000,
            cts.Token);

        Assert.That(result.HasPeer, Is.False);
    }

    [Test]
    public async Task Allocate_after_disposal_rejects_even_an_available_peer()
    {
        Context ctx = new();
        await SetupPeers(ctx, 1);
        await ctx.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 0));
    }

    [Test]
    public async Task Dispose_while_waiting_does_not_hang()
    {
        Context ctx = new();
        ctx.Pool.Start();

        // No peers — allocation will block
        Task<SyncPeerAllocation> allocTask = ctx.Pool.Allocate(
            new BySpeedStrategy(TransferSpeedType.Headers, true),
            AllocationContexts.All,
            10000);

        await Task.Delay(50);
        await ctx.DisposeAsync();

        // Must complete (not hang) and return failed
        using SyncPeerAllocation result = await allocTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(result.HasPeer, Is.False);
    }

    [Test]
    public async Task Concurrent_allocations_capped_by_available_peers()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 3);

        // Request 5 allocations with only 3 peers
        Task<SyncPeerAllocation>[] tasks = new Task<SyncPeerAllocation>[5];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = ctx.Pool.Allocate(
                new BySpeedStrategy(TransferSpeedType.Headers, true),
                AllocationContexts.All,
                100);
        }

        SyncPeerAllocation[] allocations = await Task.WhenAll(tasks);

        int successful = 0;
        foreach (SyncPeerAllocation allocation in allocations)
        {
            if (allocation.HasPeer) successful++;
        }

        Assert.That(successful, Is.EqualTo(3));

        foreach (SyncPeerAllocation allocation in allocations)
        {
            allocation.Dispose();
        }
    }

    [Test]
    public async Task All_waiters_wake_when_peers_freed()
    {
        await using Context ctx = new();
        await SetupPeers(ctx, 2);

        // Allocate both peers — pool exhausted
        using SyncPeerAllocation a1 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 1000);
        using SyncPeerAllocation a2 = await ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 1000);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(a1.HasPeer, Is.True);
            Assert.That(a2.HasPeer, Is.True);
        }

        // Start 2 waiters — both blocked, no peers available
        Task<SyncPeerAllocation> w1 = ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 3000);
        Task<SyncPeerAllocation> w2 = ctx.Pool.Allocate(new BySpeedStrategy(TransferSpeedType.Headers, true), AllocationContexts.All, 3000);

        // Dispose both peers — both waiters must wake
        a1.Dispose();
        a2.Dispose();

        using SyncPeerAllocation r1 = await w1;
        using SyncPeerAllocation r2 = await w2;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r1.HasPeer, Is.True);
            Assert.That(r2.HasPeer, Is.True);
        }
    }

    /// <summary>
    /// Every peer answers with a header, but only <paramref name="peerWithRequestedBlock"/> answers with the one
    /// that was asked for (-1 when no peer has it). The rest stand in for peers serving some other block.
    /// </summary>
    [TestCase(0, 0, true, TestName = "Fetch_header_accepts_the_requested_block")]
    [TestCase(-1, 0, false, TestName = "Fetch_header_rejects_a_different_block")]
    [TestCase(1, 100, true, TestName = "Fetch_header_waits_past_a_peer_answering_with_a_different_block")]
    public async Task Fetch_header_only_accepts_the_requested_block(int peerWithRequestedBlock, int responseDelay, bool shouldFind)
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 2);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        for (int i = 0; i < peers.Length; i++)
        {
            peers[i].HeaderToReturn = Build.A.BlockHeader.WithNumber(20 + i).TestObject;
        }

        if (peerWithRequestedBlock >= 0)
        {
            peers[peerWithRequestedBlock].HeaderToReturn = requested;
            peers[peerWithRequestedBlock].SetHeaderResponseTime(responseDelay);
        }

        BlockHeader? result = await ctx.Pool.FetchHeaderFromPeer(requested.Hash!);

        Assert.That(result, Is.SameAs(shouldFind ? requested : null));
    }

    public enum PeerAnswer { RequestedBlock, DifferentBlock, Nothing }

    /// <summary>
    /// Substituting another block is a protocol breach and costs the peer its connection, but not having the
    /// block is the normal answer while a head is unknown and must leave the peer alone.
    /// </summary>
    [TestCase(PeerAnswer.RequestedBlock, false)]
    [TestCase(PeerAnswer.DifferentBlock, true)]
    [TestCase(PeerAnswer.Nothing, false)]
    public async Task Fetch_header_only_reports_a_peer_answering_with_a_different_block(PeerAnswer answer, bool shouldReport)
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        switch (answer)
        {
            case PeerAnswer.RequestedBlock:
                peers[0].HeaderToReturn = requested;
                break;
            case PeerAnswer.DifferentBlock:
                peers[0].HeaderToReturn = Build.A.BlockHeader.WithNumber(20).TestObject;
                break;
            case PeerAnswer.Nothing:
                peers[0].HeadHeaderUnavailable = true;
                break;
        }

        await ctx.Pool.FetchHeaderFromPeer(requested.Hash!);

        Assert.That(peers[0].DisconnectRequested, Is.EqualTo(shouldReport));
    }

    [Test]
    public async Task Fetch_header_treats_a_null_header_answer_as_the_block_being_absent()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 1);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        peers[0].HeadHeaderUnavailable = true;
        peers[0].AnswersWithNullHeader = true;

        BlockHeader? result = await ctx.Pool.FetchHeaderFromPeer(requested.Hash!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null);
            Assert.That(peers[0].DisconnectRequested, Is.False);
        }
    }

    [Test]
    public async Task Fetch_header_ignores_a_peer_at_its_concurrent_request_limit()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 2);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        peers[0].SetHeaderFailure(new ConcurrencyLimitReachedException("Concurrent request limit reached."));
        peers[1].HeaderToReturn = requested;
        peers[1].SetHeaderResponseTime(100);

        BlockHeader? result = await ctx.Pool.FetchHeaderFromPeer(requested.Hash!);

        Assert.That(result, Is.SameAs(requested));
    }

    [Test]
    public async Task Fetch_header_returns_null_when_the_allocated_peer_is_at_its_concurrent_request_limit()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 2);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        foreach (SimpleSyncPeerMock peer in peers)
        {
            peer.SetHeaderFailure(new ConcurrencyLimitReachedException("Concurrent request limit reached."));
        }

        BlockHeader? result = await ctx.Pool.FetchHeaderFromPeer(requested.Hash!);

        Assert.That(result, Is.Null);
    }

    /// <summary>
    /// Only expected request failures mean "this peer has no header". Anything else is a bug and must not be
    /// reported as an unavailable header. <see cref="InvalidOperationException"/> is the base type of
    /// <see cref="ConcurrencyLimitReachedException"/>, so this also checks that the catch is not widened to it.
    /// </summary>
    [TestCase(false, TestName = "Fetch_header_propagates_an_unexpected_peer_failure")]
    [TestCase(true, TestName = "Fetch_header_propagates_an_unexpected_allocated_peer_failure")]
    public async Task Fetch_header_propagates_an_unexpected_request_failure(bool inFallback)
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 2);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        foreach (SimpleSyncPeerMock peer in peers)
        {
            peer.HeaderToReturn = requested;
            peer.HeadHeaderUnavailable = true;
            // In the fallback case every peer answers the head-header request with nothing, so the allocated
            // peer's by-hash request is the one that fails; otherwise one peer fails its head-header request.
            if (inFallback || peer == peers[0])
            {
                peer.SetHeaderFailure(new InvalidOperationException("Unexpected"), byHashOnly: inFallback);
            }
        }

        Assert.That(async () => await ctx.Pool.FetchHeaderFromPeer(requested.Hash!),
            Throws.TypeOf<InvalidOperationException>().With.Message.EqualTo("Unexpected"));
    }

    [Test]
    public async Task Fetch_header_falls_back_to_an_allocated_peer_when_no_head_header_is_returned()
    {
        await using Context ctx = new();
        SimpleSyncPeerMock[] peers = await SetupPeers(ctx, 2);

        BlockHeader requested = Build.A.BlockHeader.WithNumber(10).TestObject;
        foreach (SimpleSyncPeerMock peer in peers)
        {
            peer.HeaderToReturn = requested;
            peer.HeadHeaderUnavailable = true;
        }

        BlockHeader? result = await ctx.Pool.FetchHeaderFromPeer(requested.Hash!);

        Assert.That(result, Is.SameAs(requested));
    }

    [Test, NonParallelizable]
    public async Task Failed_refresh_releases_its_timeout_timer()
    {
        await using Context ctx = new();
        ctx.Pool.Start();
        SimpleSyncPeerMock[] peers = Enumerable.Range(0, 20).Select(static i => new SimpleSyncPeerMock(TestItem.PublicKeys[i])).ToArray();
        foreach (SimpleSyncPeerMock peer in peers)
            peer.SetHeaderFailure(new InvalidOperationException("Refresh failed"));

        long before = Timer.ActiveCount;
        foreach (SimpleSyncPeerMock peer in peers)
            ctx.Pool.AddPeer(peer);

        Assert.That(() => peers.All(static peer => peer.DisconnectRequested), Is.True.After(10_000, 10));
        Assert.That(() => Timer.ActiveCount - before, Is.LessThan(peers.Length / 2).After(2_000, 20));
    }

    private async Task<SimpleSyncPeerMock[]> SetupPeers(Context ctx, int count)
    {
        SimpleSyncPeerMock[] peers = new SimpleSyncPeerMock[count];
        for (int i = 0; i < count; i++)
        {
            peers[i] = new SimpleSyncPeerMock(TestItem.PublicKeys[i]);
        }

        ctx.Pool.Start();

        for (int i = 0; i < count; i++)
        {
            ctx.Pool.AddPeer(peers[i]);
        }

        await WaitForPeersInitialization(ctx);
        return peers;
    }

    /// <summary>
    /// Completes when a refresh continuation has run to its end. After the outcome is reported and the
    /// cancellation source unregistered, the pool offers its best block to a peer with the same total
    /// difficulty, also after a failed refresh.
    /// </summary>
    private static Task WhenRefreshFinishes(Context ctx)
    {
        Block best = Build.A.Block.WithNumber(1).TestObject;
        ctx.BlockTree.BestSuggestedHeader.Returns(best.Header);
        ctx.BlockInfoSkipList.GetTotalDifficulty(best.Header).Returns((UInt256?)1); // SimpleSyncPeerMock.TotalDifficulty is 1
        ctx.BlockTree.FindBlock(best.Hash!, BlockTreeLookupOptions.None).Returns(best);
        TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Pool.NotifyPeerBlock += (_, _) => finished.TrySetResult();
        return finished.Task;
    }

    private async Task WaitForPeersInitialization(Context ctx)
    {
        bool initialized = await Wait.ForCondition(
            () => ctx.Pool.AllPeers.All(p => p.IsInitialized),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(50));
        Assert.That(initialized, Is.True, "peers did not initialize in time");
    }
}
