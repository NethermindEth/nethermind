// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Spec;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.State;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class NonceManagerTests
{
    private const int SweepThreshold = 4;
    private const ulong HeadNumber = 1000;

    private ISpecProvider _specProvider = null!;
    private TestReadOnlyStateProvider _stateProvider = null!;
    private IBlockTree _blockTree = null!;
    private ChainHeadInfoProvider _headInfo = null!;
    private INonceManager _nonceManager = null!;
    private IPendingTxsBySender _pendingTxs = null!;
    private readonly ConcurrentDictionary<Hash256, Transaction> _pending = new();
    private readonly ConcurrentDictionary<Hash256, Transaction> _broadcastOnly = new();
    private int _hashSeed;
    private long _removals;
    private IReadOnlyStateProvider _headState = null!;
    private IChainHeadInfoProvider _chainHead = null!;
    private IStateHeaderProvider _stateHeaderProvider = null!;
    private IStateReader _stateReader = null!;
    private BlockHeader _reorgSafeHeader = null!;

    [SetUp]
    public void Setup()
    {
        _specProvider = MainnetSpecProvider.Instance;
        _stateProvider = new TestReadOnlyStateProvider();
        _blockTree = Substitute.For<IBlockTree>();
        Block block = Build.A.Block.WithNumber(0).TestObject;
        _blockTree.Head.Returns(block);
        _blockTree.FindBestSuggestedHeader().Returns(Build.A.BlockHeader.WithNumber(10000000).TestObject);

        _headInfo = new ChainHeadInfoProvider(
            new ChainHeadSpecProvider(_specProvider, _blockTree),
            _blockTree,
            _stateProvider, new());
        _nonceManager = new NonceManager(_headInfo, Substitute.For<IStateHeaderProvider>(), Substitute.For<IStateReader>());
        _pendingTxs = Substitute.For<IPendingTxsBySender>();
        _pendingTxs.ContainsTx(Arg.Any<Hash256>(), Arg.Any<TxType>())
            .Returns(ci => _pending.ContainsKey(ci.ArgAt<Hash256>(0)) || _broadcastOnly.ContainsKey(ci.ArgAt<Hash256>(0)));
        _pendingTxs.GetPendingTransactionsBySender(Arg.Any<Address>()).Returns(ci => Pending(ci.ArgAt<Address>(0), blobs: false));
        _pendingTxs.GetPendingLightBlobTransactionsBySender(Arg.Any<Address>()).Returns(ci => Pending(ci.ArgAt<Address>(0), blobs: true));
        _pendingTxs.GetRemovalGeneration(Arg.Any<Address>()).Returns(_ => Interlocked.Read(ref _removals));

        _headState = Substitute.For<IReadOnlyStateProvider>();
        _chainHead = Substitute.For<IChainHeadInfoProvider>();
        _chainHead.ReadOnlyStateProvider.Returns(_headState);
        _chainHead.HeadNumber.Returns(HeadNumber);
        _reorgSafeHeader = Build.A.BlockHeader.WithNumber(HeadNumber - Reorganization.MaxDepth).TestObject;
        _stateHeaderProvider = Substitute.For<IStateHeaderProvider>();
        _stateHeaderProvider.FinalizedBlockNumber.Returns(HeadNumber);
        _stateHeaderProvider.GetFinalizedHeader(_reorgSafeHeader.Number).Returns(_reorgSafeHeader);
        _stateReader = Substitute.For<IStateReader>();
        _stateReader.HasStateForBlock(_reorgSafeHeader).Returns(true);
    }

    [Test]
    public void should_increment_own_transaction_nonces_locally_when_requesting_reservations()
    {
        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressB, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
            Accept(locker, TestItem.AddressB, nonce);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressB, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
            Accept(locker, TestItem.AddressB, nonce);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressB, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(2UL));
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressB, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(2UL));
            Accept(locker, TestItem.AddressB, nonce);
        }
    }

    [Test]
    public void should_increment_own_transaction_nonces_locally_when_requesting_reservations_in_parallel()
    {
        const int reservationsCount = 1000;

        ConcurrentQueue<ulong> nonces = new();

        ParallelLoopResult result = Parallel.For(0, reservationsCount, i =>
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            Accept(locker, TestItem.AddressA, nonce);
            nonces.Enqueue(nonce);
        });

        Assert.That(result.IsCompleted, Is.True);
        using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
        nonces.Enqueue(nonce);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nonce, Is.EqualTo((ulong)reservationsCount));
            Assert.That(nonces.OrderBy(n => n), Is.EqualTo(Enumerable.Range(0, reservationsCount + 1).Select(i => (ulong)i)));
        }
    }

    [Test]
    public void should_pick_account_nonce_as_initial_value()
    {
        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        _nonceManager = CreateSweepingNonceManager();

        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
        }

        _headState.GetNonce(TestItem.AddressA).Returns(10UL);
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(10UL));
        }
    }

    [Test]
    public void ReserveNonce_should_release_the_account_lock_when_the_reservation_throws()
    {
        _headState.GetNonce(TestItem.AddressA).Returns(_ => throw new InvalidOperationException(), _ => 3UL);
        _nonceManager = CreateSweepingNonceManager();

        Assert.Throws<InvalidOperationException>(() => _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out _));

        // A dedicated thread, so the bounded wait below does not also count how long the thread pool takes to start it.
        Task<ulong> next = Task.Factory.StartNew(() =>
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            return nonce;
        }, TaskCreationOptions.LongRunning);

#pragma warning disable NUnit2045 // Completion must be confirmed before reading the result; .Result has no timeout.
        Assert.That(next.Wait(TimeSpan.FromSeconds(5)), Is.True, "a failed reservation must not keep the account locked");
#pragma warning restore NUnit2045
        Assert.That(next.Result, Is.EqualTo(3UL));
    }

    [Test]
    public void ReserveNonce_should_skip_nonce_if_TxWithNonceReceived()
    {
        using (NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, 4))
        {
            Accept(locker, TestItem.AddressA, 4);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, 2))
        {
            Accept(locker, TestItem.AddressA, 2);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(3UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(5UL));
            Accept(locker, TestItem.AddressA, nonce);
        }
    }

    [TestCase(new ulong[] { 5 }, new ulong[] { 5 }, false, 6UL, TestName = "ReserveNonce_should_skip_used_nonce_when_account_nonce_catches_up")]
    [TestCase(new ulong[] { 5, 6 }, new ulong[] { 5, 6 }, false, 7UL, TestName = "ReserveNonce_should_skip_run_of_used_nonces_when_account_nonce_catches_up")]
    [TestCase(new ulong[] { 5 }, new ulong[] { 5 }, true, 6UL, TestName = "ReserveNonce_should_skip_used_nonce_pending_in_blob_pool")]
    [TestCase(new ulong[] { 5 }, new ulong[0], false, 5UL, TestName = "ReserveNonce_should_reuse_used_nonce_that_left_the_pool")]
    [TestCase(new ulong[] { 5, 6 }, new ulong[] { 5 }, false, 6UL, TestName = "ReserveNonce_should_stop_at_first_used_nonce_that_left_the_pool")]
    public void ReserveNonce_should_skip_used_nonces_still_pending_when_account_nonce_catches_up(ulong[] usedNonces, ulong[] pendingNonces, bool blobPool, ulong expectedNonce)
    {
        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        _nonceManager = CreateSweepingNonceManager();

        foreach (ulong usedNonce in usedNonces)
        {
            using NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, usedNonce);
            Accept(locker, TestItem.AddressA, usedNonce);
        }

        _pending.Clear();
        Interlocked.Increment(ref _removals);

        MempoolTransaction[] pending = [.. pendingNonces.Select(static n => Build.A.Transaction.WithNonce(n).TestObject)];
        if (blobPool)
        {
            _pendingTxs.GetPendingLightBlobTransactionsBySender(TestItem.AddressA).Returns(pending);
        }
        else
        {
            _pendingTxs.GetPendingTransactionsBySender(TestItem.AddressA).Returns(pending);
        }

        _headState.GetNonce(TestItem.AddressA).Returns(5UL);
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(expectedNonce));
        }
    }

    [TestCase(false, false, 5UL, TestName = "ReserveNonce_should_reuse_evicted_nonce_after_skip_was_not_accepted")]
    [TestCase(false, true, 6UL, TestName = "ReserveNonce_should_skip_again_after_skip_was_not_accepted")]
    [TestCase(true, true, 7UL, TestName = "ReserveNonce_should_commit_skip_once_accepted")]
    public void ReserveNonce_should_commit_pending_skip_only_on_accept(bool acceptSkip, bool stillPending, ulong expectedNonce)
    {
        // 1. A raw tx with nonce 5 is accepted while the account nonce is 0.
        // 2. The account nonce catches up to 5 while tx 5 is still pending.
        // 3. A reservation skips 5 and gets 6, then is accepted or disposed.
        // 4. Tx 5 stays pending or is evicted, and the account nonce stays 5.
        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        _nonceManager = CreateSweepingNonceManager();

        Transaction raw;
        using (NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, 5))
        {
            raw = Accept(locker, TestItem.AddressA, 5);
        }

        _headState.GetNonce(TestItem.AddressA).Returns(5UL);
        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong skippedNonce))
        {
            Assert.That(skippedNonce, Is.EqualTo(6UL), "precondition: nonce 5 is still pending so the reservation skips it");
            if (acceptSkip)
            {
                Accept(locker, TestItem.AddressA, skippedNonce);
            }
        }

        if (!stillPending)
        {
            Remove(raw);
        }

        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(expectedNonce), "a reservation disposed without Accept must not take a nonce");
        }
    }

    [Test]
    public void ReserveNonce_should_recheck_the_pool_for_an_evicted_nonce_after_a_reservation_was_not_accepted()
    {
        // 1. A raw tx with nonce 5 is accepted while the account nonce is 0.
        // 2. The account nonce catches up to 5 after tx 5 was evicted.
        // 3. A reservation reuses 5, then is disposed without Accept.
        // 4. A peer tx with nonce 5 enters the pool without going through the nonce manager.
        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        _nonceManager = CreateSweepingNonceManager();

        Transaction raw;
        using (NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, 5))
        {
            raw = Accept(locker, TestItem.AddressA, 5);
        }

        Remove(raw);
        _headState.GetNonce(TestItem.AddressA).Returns(5UL);
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong reusedNonce))
        {
            Assert.That(reusedNonce, Is.EqualTo(5UL), "precondition: tx 5 left the pool so its nonce is reused");
        }

        Transaction peer = BuildTx(TestItem.AddressA, 5, TxType.Legacy);
        _pending[peer.Hash!] = peer;
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(6UL), "a reservation that was never accepted must not stop later ones from checking the pool at 5");
        }
    }

    // 1. Four senders have raw nonce 0 accepted while the head nonce is 0.
    // 2. Their nonce moves to 1 at the head, and at the reorg-safe block only when the case says so.
    // 3. A fifth sender triggers the sweep.
    [TestCase(1UL, 1, TestName = "TxWithNonceReceived_should_drop_senders_covered_by_the_reorg_safe_nonce")]
    [TestCase(0UL, SweepThreshold + 1, TestName = "TxWithNonceReceived_should_keep_senders_covered_only_by_the_head_nonce")]
    public void TxWithNonceReceived_should_drop_a_sender_only_once_its_accepted_nonces_are_reorg_safe(ulong reorgSafeNonce, int expectedTracked)
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        for (int i = 0; i < SweepThreshold; i++)
        {
            AcceptRawNonce(nonceManager, TestItem.Addresses[i], 0);
            SetReorgSafeNonce(TestItem.Addresses[i], reorgSafeNonce);
        }

        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(SweepThreshold), "precondition: every raw-tx sender is tracked");
        _headState.GetNonce(Arg.Any<Address>()).Returns(1UL);

        TriggerSweep(nonceManager);

        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(expectedTracked), "a sender may only go once its nonce at the reorg-safe block covers every nonce it accepted");
    }

    // 1. A reserves and accepts nonce 5 while its head nonce is 5.
    // 2. The tx is mined: the head nonce moves to 6, the reorg-safe block still has nonce 5.
    // 3. A sweep runs.
    // 4. A reorg drops the block with the tx: the head nonce is back to 5.
    // 5. The next reservation must not hand out nonce 5 again.
    [Test]
    public void ReserveNonce_should_not_reissue_an_accepted_nonce_after_a_sweep_and_a_reorg()
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        _headState.GetNonce(TestItem.AddressA).Returns(5UL);
        SetReorgSafeNonce(TestItem.AddressA, 5);
        using (NonceLocker locker = nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong accepted))
        {
            Assert.That(accepted, Is.EqualTo(5UL), "precondition: the first reservation starts at the head nonce");
            Accept(locker, TestItem.AddressA, accepted);
        }

        _headState.GetNonce(TestItem.AddressA).Returns(6UL);
        for (int i = 1; i < SweepThreshold; i++)
        {
            RejectRawNonce(nonceManager, TestItem.Addresses[i], 0);
        }

        TriggerSweep(nonceManager);
        Assert.That(nonceManager.TrackedAddressCount, Is.LessThanOrEqualTo(2), "precondition: the sweep ran and dropped the empty entries");

        _headState.GetNonce(TestItem.AddressA).Returns(5UL);

        using (nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong next))
        {
            Assert.That(next, Is.EqualTo(6UL), "nonce 5 was handed out and accepted, so a reorg must not make it free again");
        }
    }

    // Without state at the reorg-safe block, a sender that had a nonce accepted is kept and a sender whose every
    // submission was rejected is dropped: the latter handed out nothing a fresh entry could clash with.
    [TestCase(ReorgSafeStateGap.HeaderMissing, TestName = "TxWithNonceReceived_should_drop_only_never_accepted_senders_without_a_reorg_safe_header")]
    [TestCase(ReorgSafeStateGap.StatePruned, TestName = "TxWithNonceReceived_should_drop_only_never_accepted_senders_with_reorg_safe_state_pruned")]
    [TestCase(ReorgSafeStateGap.NodeMissingOnRead, TestName = "TxWithNonceReceived_should_drop_only_never_accepted_senders_with_a_node_missing_on_read")]
    public void TxWithNonceReceived_should_drop_only_never_accepted_senders_without_reorg_safe_state(ReorgSafeStateGap gap)
    {
        MakeReorgSafeStateUnavailable(gap);
        NonceManager nonceManager = CreateSweepingNonceManager();
        AcceptRawNonce(nonceManager, TestItem.AddressA, 0);
        AcceptRawNonce(nonceManager, TestItem.AddressB, 0);
        RejectRawNonce(nonceManager, TestItem.AddressC, 0);
        RejectRawNonce(nonceManager, TestItem.AddressD, 0);
        _headState.GetNonce(Arg.Any<Address>()).Returns(1UL);

        TriggerSweep(nonceManager);

        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(3), "the two accepted senders stay next to the new one, the two rejected ones go");
    }

    [TestCase(true, TestName = "TxWithNonceReceived_should_read_state_at_finalized_when_it_is_below_reorg_depth")]
    [TestCase(false, TestName = "TxWithNonceReceived_should_read_state_at_reorg_depth_when_finalized_is_above_it")]
    public void TxWithNonceReceived_should_read_state_at_the_lower_of_finalized_and_reorg_depth(bool finalizedBelowReorgDepth)
    {
        ulong reorgDepthNumber = HeadNumber - Reorganization.MaxDepth;
        ulong finalizedNumber = finalizedBelowReorgDepth ? reorgDepthNumber - 10 : HeadNumber - 1;
        ulong expectedNumber = ulong.Min(finalizedNumber, reorgDepthNumber);
        _stateHeaderProvider.FinalizedBlockNumber.Returns(finalizedNumber);
        NonceManager nonceManager = CreateSweepingNonceManager();
        for (int i = 0; i < SweepThreshold; i++)
        {
            AcceptRawNonce(nonceManager, TestItem.Addresses[i], 0);
        }

        TriggerSweep(nonceManager);

        _stateHeaderProvider.Received(1).GetFinalizedHeader(expectedNumber);
    }

    // 1. A sends a raw tx with nonce 1 while its account nonce is 0, so nonce 1 is still pending.
    // 2. Three other senders confirm their raw txs and a fifth sender triggers the sweep.
    // 3. A's managed reservations must still step over nonce 1: 0, then 2.
    [Test]
    public void TxWithNonceReceived_should_keep_a_sender_with_a_pending_nonce_through_a_sweep()
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        AcceptRawNonce(nonceManager, TestItem.AddressA, 1);
        for (int i = 1; i < SweepThreshold; i++)
        {
            AcceptRawNonce(nonceManager, TestItem.Addresses[i], 0);
            _headState.GetNonce(TestItem.Addresses[i]).Returns(1UL);
            SetReorgSafeNonce(TestItem.Addresses[i], 1);
        }

        TriggerSweep(nonceManager);

        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(2), "precondition: only the sender with a pending nonce survives next to the new one");

        using (NonceLocker locker = nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong first))
        {
            Assert.That(first, Is.EqualTo(0UL), "the account nonce is still free");
            Accept(locker, TestItem.AddressA, first);
        }

        using (nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong second))
        {
            Assert.That(second, Is.EqualTo(2UL), "the pending raw nonce must still be skipped after the sweep");
        }
    }

    // A submission in progress holds its entry's lock, so the sweep must leave that entry alone even when every
    // nonce it recorded is confirmed.
    [Test]
    public void TxWithNonceReceived_should_keep_a_sender_whose_submission_is_in_progress_through_a_sweep()
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        using NonceLocker inProgress = nonceManager.TxWithNonceReceived(TestItem.AddressA, 0);
        Accept(inProgress, TestItem.AddressA, 0);
        for (int i = 1; i < SweepThreshold; i++)
        {
            AcceptRawNonce(nonceManager, TestItem.Addresses[i], 0);
        }

        _headState.GetNonce(Arg.Any<Address>()).Returns(1UL);
        for (int i = 0; i < SweepThreshold; i++)
        {
            SetReorgSafeNonce(TestItem.Addresses[i], 1);
        }

        TriggerSweep(nonceManager);

        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(2), "the busy sender must survive the sweep next to the new one");
    }

    // 1. Three senders whose every raw tx was rejected fill the manager up to one below the threshold.
    // 2. A reserves: its entry is added, and while its head nonce is read, before the entry's lock is taken, another
    //    submission sweeps and retires A's entry, which has nothing accepted yet.
    // 3. A accepts the reserved nonce 0. The next reservation must be 1, so the accept must not land on the retired entry.
    [Test]
    public void ReserveNonce_should_retry_on_an_entry_retired_before_its_lock_was_taken()
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        for (int i = 1; i < SweepThreshold; i++)
        {
            RejectRawNonce(nonceManager, TestItem.Addresses[i], 0);
        }

        bool swept = false;
        _headState.GetNonce(TestItem.AddressA).Returns(_ =>
        {
            if (!swept)
            {
                swept = true;
                TriggerSweep(nonceManager);
            }

            return 0UL;
        });

        using (NonceLocker locker = nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong first))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(swept, Is.True, "precondition: the sweep ran between adding the entry and locking it");
                Assert.That(first, Is.EqualTo(0UL), "the account nonce is free");
            }
            Accept(locker, TestItem.AddressA, first);
        }

        using (nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong second))
        {
            Assert.That(second, Is.EqualTo(1UL), "nonce 0 was accepted on the live entry, so it must not be handed out again");
        }
    }

    // 1. Four senders have raw nonce 0 accepted, not yet covered at the reorg-safe block.
    // 2. A fifth sender triggers a sweep that keeps all four, so the threshold doubles to eight.
    // 3. A sixth sender is added while five are tracked, which must not sweep again.
    [Test]
    public void TxWithNonceReceived_should_not_sweep_again_until_the_tracked_count_doubles()
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        for (int i = 0; i < SweepThreshold; i++)
        {
            AcceptRawNonce(nonceManager, TestItem.Addresses[i], 0);
        }

        TriggerSweep(nonceManager);
        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(SweepThreshold + 1), "precondition: the sweep kept every accepted sender");

        RejectRawNonce(nonceManager, TestItem.Addresses[SweepThreshold + 1], 0);

        _stateHeaderProvider.Received(1).GetFinalizedHeader(Arg.Any<ulong>());
    }

    // 1. Four senders have raw nonce 0 accepted while the reorg-safe state read throws something other than a missing
    //    trie node.
    // 2. A fifth sender triggers the sweep, which propagates the failure and evicts nothing.
    // 3. The next submission neither sweeps again nor fails.
    [Test]
    public void TxWithNonceReceived_should_raise_the_sweep_threshold_even_when_the_state_read_throws()
    {
        _stateReader.TryGetAccount(_reorgSafeHeader, Arg.Any<Address>(), out Arg.Any<AccountStruct>())
            .Returns(_ => throw new InvalidOperationException("state read failed"));
        NonceManager nonceManager = CreateSweepingNonceManager();
        for (int i = 0; i < SweepThreshold; i++)
        {
            AcceptRawNonce(nonceManager, TestItem.Addresses[i], 0);
        }

        Assert.Throws<InvalidOperationException>(() => TriggerSweep(nonceManager), "precondition: the sweep hit the failing read");
        Assert.That(nonceManager.TrackedAddressCount, Is.EqualTo(SweepThreshold), "a failed read must not evict an accepted sender");

        Assert.DoesNotThrow(() => TriggerSweep(nonceManager), "the threshold moved, so the next submission must not sweep into the same failure");
        _stateHeaderProvider.Received(1).GetFinalizedHeader(Arg.Any<ulong>());
    }

    // 1. A's raw tx with nonce 5 is accepted while its head nonce is 0.
    // 2. Nonces 0 to 4 are mined: the head nonce moves to 5 and a reservation releases every used nonce below it, with
    //    fewer used nonces than released ones, so the release filters the set.
    // 3. A raw tx with nonce 7 is accepted, which steps the next free nonce past every used one from 5 up.
    // 4. Nonce 5 is still pending in the pool, so the next reservation must be 6.
    [Test]
    public void ReserveNonce_should_keep_the_account_nonce_itself_used_when_releasing_nonces_below_it()
    {
        NonceManager nonceManager = CreateSweepingNonceManager();
        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        AcceptRawNonce(nonceManager, TestItem.AddressA, 5);
        _pendingTxs.GetPendingTransactionsBySender(TestItem.AddressA).Returns([Build.A.Transaction.WithNonce(5).TestObject]);

        _headState.GetNonce(TestItem.AddressA).Returns(5UL);
        using (nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong _)) { }

        AcceptRawNonce(nonceManager, TestItem.AddressA, 7);

        using (nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong next))
        {
            Assert.That(next, Is.EqualTo(6UL), "the raw tx still holds nonce 5, only nonces below the account nonce are released");
        }
    }

    [Test]
    public void ReserveNonce_should_start_from_a_high_account_nonce_without_walking_up_to_it()
    {
        const ulong accountNonce = 1_000_000_000_000;
        _headState.GetNonce(TestItem.AddressA).Returns(accountNonce);
        NonceManager nonceManager = CreateSweepingNonceManager();

        using (nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(accountNonce), "a new sender starts at its account nonce");
        }
    }

    [Test]
    public void ReserveNonce_should_reuse_nonce_after_its_accepted_tx_is_evicted([Values] bool managed)
    {
        Transaction accepted;
        if (managed)
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            accepted = Accept(locker, TestItem.AddressA, nonce);
        }
        else
        {
            using NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, 0);
            accepted = Accept(locker, TestItem.AddressA, 0);
        }

        Remove(accepted);

        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
        }
    }

    [Test]
    public void ReserveNonce_should_reuse_evicted_nonce_below_later_pending_ones()
    {
        Transaction[] accepted = new Transaction[3];
        for (int i = 0; i < accepted.Length; i++)
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            accepted[i] = Accept(locker, TestItem.AddressA, nonce);
        }

        Remove(accepted[1]);

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(3UL));
        }
    }

    [Test]
    public void ReserveNonce_should_resume_at_the_last_free_nonce_while_nothing_left_the_pool()
    {
        const int sends = 8;
        for (int i = 0; i < sends; i++)
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            Accept(locker, TestItem.AddressA, nonce);
        }

        _pendingTxs.ClearReceivedCalls();
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo((ulong)sends));
        }

        _pendingTxs.ReceivedWithAnyArgs(1).ContainsTx(default!, default);
        _pendingTxs.DidNotReceiveWithAnyArgs().GetPendingTransactionsBySender(default!);
    }

    [Test]
    public void ReserveNonce_should_skip_nonce_held_only_by_persistent_broadcast()
    {
        Transaction accepted;
        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            accepted = Accept(locker, TestItem.AddressA, nonce);
        }

        Remove(accepted);
        _broadcastOnly[accepted.Hash!] = accepted;

        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
        }
    }

    [Test]
    public void ReserveNonce_should_skip_nonce_whose_tx_was_replaced_in_the_pool([Values] bool blobPool)
    {
        Transaction accepted;
        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            accepted = Accept(locker, TestItem.AddressA, nonce);
        }

        Remove(accepted);
        Transaction replacement = BuildTx(TestItem.AddressA, accepted.Nonce, blobPool ? TxType.Blob : TxType.Legacy);
        _pending[replacement.Hash!] = replacement;

        for (int i = 0; i < 2; i++)
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            Assert.That(nonce, Is.EqualTo(1UL));
        }

        _pendingTxs.Received(1).GetPendingTransactionsBySender(TestItem.AddressA);
    }

    [Test]
    public void ReserveNonce_should_skip_nonces_returned_to_the_pool_by_a_reorg()
    {
        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        _nonceManager = CreateSweepingNonceManager();

        for (int i = 0; i < 2; i++)
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            Accept(locker, TestItem.AddressA, nonce);
        }

        _headState.GetNonce(TestItem.AddressA).Returns(2UL);
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(2UL), "precondition: the mined nonces are released");
        }

        _headState.GetNonce(TestItem.AddressA).Returns(0UL);
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(2UL));
        }
    }

    [Test]
    public void ReserveNonce_should_not_hand_an_in_flight_nonce_to_a_concurrent_reservation()
    {
        using ManualResetEventSlim reserving = new();
        Task<ulong> concurrent;
        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            concurrent = Task.Factory.StartNew(() =>
            {
                reserving.Set();
                using NonceLocker concurrentLocker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong concurrentNonce);
                Accept(concurrentLocker, TestItem.AddressA, concurrentNonce);
                return concurrentNonce;
            }, TaskCreationOptions.LongRunning);
            Assert.That(reserving.Wait(TimeSpan.FromSeconds(10)), Is.True, "precondition: the concurrent reservation has started");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(concurrent.Wait(100), Is.False, "the concurrent reservation must wait for the in-flight one");
                Assert.That(nonce, Is.EqualTo(0UL));
            }
            Accept(locker, TestItem.AddressA, nonce);
        }

#pragma warning disable NUnit2045 // Completion must be confirmed before reading the result; .Result has no timeout.
        Assert.That(concurrent.Wait(TimeSpan.FromSeconds(10)), Is.True);
#pragma warning restore NUnit2045
        Assert.That(concurrent.Result, Is.EqualTo(1UL));
    }

    [Test]
    public void ReserveNonce_should_read_account_nonce_after_waiting_for_the_account_lock()
    {
        _headState.GetNonce(TestItem.AddressA).Returns(5UL);
        _nonceManager = CreateSweepingNonceManager();

        Transaction mined;
        using (NonceLocker locker = _nonceManager.TxWithNonceReceived(TestItem.AddressA, 5))
        {
            mined = Accept(locker, TestItem.AddressA, 5);
        }

        ulong waitingNonce = 0;
        Thread waiting = new(() =>
        {
            using NonceLocker waitingLocker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out waitingNonce);
        });

        try
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
            Assert.That(nonce, Is.EqualTo(6UL), "precondition: nonce 5 is still pending");
            waiting.Start();
            Assert.That(SpinWait.SpinUntil(() => waiting.ThreadState == ThreadState.WaitSleepJoin, TimeSpan.FromSeconds(10)),
                Is.True, "precondition: the reservation is waiting on the account lock");

            _headState.GetNonce(TestItem.AddressA).Returns(6UL);
            Remove(mined);
            Accept(locker, TestItem.AddressA, nonce);
        }
        finally
        {
            if (waiting.IsAlive)
            {
                waiting.Join(TimeSpan.FromSeconds(10));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waiting.Join(TimeSpan.FromSeconds(10)), Is.True);
            Assert.That(waitingNonce, Is.EqualTo(7UL));
        }
    }

    [Test]
    public void should_reuse_nonce_if_tx_rejected()
    {
        using (_nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
        }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(0UL));
            Accept(locker, TestItem.AddressA, nonce);
        }

        using (_nonceManager.TxWithNonceReceived(TestItem.AddressA, 1)) { }

        using (NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce))
        {
            Assert.That(nonce, Is.EqualTo(1UL));
            Accept(locker, TestItem.AddressA, nonce);
        }
    }

    [Test]
    [Repeat(2)]
    public void should_lock_on_same_account()
    {
        using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
        Assert.That(nonce, Is.EqualTo(0UL));
        Task task = Task.Run(() =>
        {
            using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong _);
        });
        task.Wait(TimeSpan.FromMilliseconds(1_000));
        Assert.That(task.IsCompleted, Is.EqualTo(false));
    }

    [Test]
    [Repeat(3)]
    public void should_not_lock_on_different_accounts()
    {
        using NonceLocker locker = _nonceManager.ReserveNonce(TestItem.AddressA, _pendingTxs, out ulong nonce);
        Assert.That(nonce, Is.EqualTo(0UL));
        Task task = Task.Factory.StartNew(() =>
        {
            using NonceLocker locker2 = _nonceManager.ReserveNonce(TestItem.AddressB, _pendingTxs, out ulong nonce2);
            Assert.That(nonce2, Is.EqualTo(0UL));
        }, TaskCreationOptions.LongRunning);
        Assert.That(task.Wait(TimeSpan.FromMilliseconds(10_000)), Is.True);
    }

    private Transaction Accept(NonceLocker locker, Address sender, ulong nonce)
    {
        Transaction transaction = BuildTx(sender, nonce, TxType.Legacy);
        _pending[transaction.Hash!] = transaction;
        locker.Accept(transaction);
        return transaction;
    }

    private void Remove(Transaction transaction)
    {
        _pending.TryRemove(transaction.Hash!, out _);
        Interlocked.Increment(ref _removals);
    }

    private Transaction BuildTx(Address sender, ulong nonce, TxType type) =>
        Build.A.Transaction
            .WithType(type)
            .WithNonce(nonce)
            .WithSenderAddress(sender)
            .WithHash(Keccak.Compute(Interlocked.Increment(ref _hashSeed).ToString()))
            .TestObject;

    private MempoolTransaction[] Pending(Address sender, bool blobs) =>
        _pending
            .Select(static entry => entry.Value)
            .Where(t => t.SenderAddress == sender && (t.Type == TxType.Blob) == blobs)
            .OrderBy(static t => t.Nonce)
            .Select(static t => (MempoolTransaction)t)
            .ToArray();
    private void MakeReorgSafeStateUnavailable(ReorgSafeStateGap gap)
    {
        switch (gap)
        {
            case ReorgSafeStateGap.HeaderMissing:
                _stateHeaderProvider.GetFinalizedHeader(_reorgSafeHeader.Number).Returns((BlockHeader?)null);
                break;
            case ReorgSafeStateGap.StatePruned:
                _stateReader.HasStateForBlock(_reorgSafeHeader).Returns(false);
                break;
            case ReorgSafeStateGap.NodeMissingOnRead:
                _stateReader.TryGetAccount(_reorgSafeHeader, Arg.Any<Address>(), out Arg.Any<AccountStruct>())
                    .Returns(_ => throw new MissingTrieNodeException("pruned", null, TreePath.Empty, Keccak.Zero));
                break;
        }
    }

    private NonceManager CreateSweepingNonceManager() =>
        new(_chainHead, _stateHeaderProvider, _stateReader, minSweepThreshold: SweepThreshold);

    private void SetReorgSafeNonce(Address address, ulong nonce) =>
        _stateReader.TryGetAccount(_reorgSafeHeader, address, out Arg.Any<AccountStruct>()).Returns(callInfo =>
        {
            callInfo[2] = new AccountStruct(nonce, UInt256.Zero);
            return true;
        });

    private void AcceptRawNonce(NonceManager nonceManager, Address address, ulong nonce)
    {
        using NonceLocker locker = nonceManager.TxWithNonceReceived(address, nonce);
        Accept(locker, address, nonce);
    }

    private static void RejectRawNonce(NonceManager nonceManager, Address address, ulong nonce)
    {
        using NonceLocker locker = nonceManager.TxWithNonceReceived(address, nonce);
    }

    private static void TriggerSweep(NonceManager nonceManager) =>
        RejectRawNonce(nonceManager, TestItem.Addresses[SweepThreshold], 0);

    public enum ReorgSafeStateGap
    {
        HeaderMissing,
        StatePruned,
        NodeMissingOnRead,
    }
}
