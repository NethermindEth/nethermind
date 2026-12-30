// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.TxPool;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.ParallelSync;

public class SyncedTxGossipPolicyTests
{
    [TestCase(SyncMode.StateNodes, ExpectedResult = false)]
    [TestCase(SyncMode.Full | SyncMode.StateNodes, ExpectedResult = false)]
    [TestCase(SyncMode.BeaconHeaders, ExpectedResult = false)]
    [TestCase(SyncMode.WaitingForBlock, ExpectedResult = true)]
    [TestCase(SyncMode.Full, ExpectedResult = false)]
    [TestCase(SyncMode.Disconnected, ExpectedResult = false)]
    public bool can_gossip(SyncMode mode) =>
        ((ITxGossipPolicy)new SyncedTxGossipPolicy(new StaticSelector(mode))).ShouldListenToGossipedTransactions;

    [TestCase(SyncStatus.FastHeaders, ExpectedResult = true)]
    [TestCase(SyncStatus.FastBodies, ExpectedResult = true)]
    [TestCase(SyncStatus.FastReceipts, ExpectedResult = true)]
    [TestCase(SyncStatus.FastBlockAccessLists, ExpectedResult = false)]
    public bool receipts_unsynced_ignores_block_access_lists_only_mode(SyncStatus mode) =>
        mode.HaveNotSyncedReceiptsYet();

    [Test]
    public void Composite_reflects_sync_mode_transitions()
    {
        MutableSelector selector = new(SyncMode.StateNodes);
        SyncedTxGossipPolicy syncPolicy = new(selector);
        CompositeTxGossipPolicy composite = new(new FixedTxGossipPolicySource([syncPolicy]));

        // During sync: gossip disabled
        using (Assert.EnterMultipleScope())
        {
            Assert.That(composite.ShouldListenToGossipedTransactions, Is.False);
            Assert.That(composite.CanGossipTransactions, Is.True);
        }

        // Transition to synced: gossip must become enabled
        selector.Current = SyncMode.WaitingForBlock;
        Assert.That(composite.ShouldListenToGossipedTransactions, Is.True);

        // Transition back to sync: gossip must become disabled again
        selector.Current = SyncMode.StateNodes;
        Assert.That(composite.ShouldListenToGossipedTransactions, Is.False);
    }

    [Test]
    public void Accept_tx_when_not_synced_allows_gossip_listening()
    {
        TxPoolConfig txPoolConfig = new() { AcceptTxWhenNotSynced = true };
        MutableSelector selector = new(SyncMode.Disconnected);
        SyncedTxGossipPolicy syncPolicy = new(selector, txPoolConfig);
        CompositeTxGossipPolicy composite = new(new FixedTxGossipPolicySource([syncPolicy]));

        Assert.That(composite.ShouldListenToGossipedTransactions, Is.True);

        selector.Current = SyncMode.StateNodes;
        Assert.That(composite.ShouldListenToGossipedTransactions, Is.True);
    }

    [Test]
    public async Task WaitUntilMode_WillNotMissTransitionBeforeSubscription()
    {
        MutableSelector selector = new(SyncMode.StateNodes, static selector => selector.Current = SyncMode.Full);
        using CancellationTokenSource cancellationTokenSource = new(TimeSpan.FromSeconds(1));

        await ((ISyncModeSelector)selector).WaitUntilMode(mode => mode == SyncMode.Full, cancellationTokenSource.Token);

        Assert.That(selector.Current, Is.EqualTo(SyncMode.Full));
    }

    private class MutableSelector(SyncMode initial, Action<MutableSelector>? beforeChangedSubscription = null) : ISyncModeSelector
    {
        private SyncMode _current = initial;
        private EventHandler<SyncModeChangedEventArgs>? _changed;

        public SyncMode Current
        {
            get => _current;
            set
            {
                SyncMode previous = _current;
                _current = value;
                _changed?.Invoke(this, new SyncModeChangedEventArgs(previous, value));
            }
        }

        public event EventHandler<SyncModeChangedEventArgs>? Changed
        {
            add
            {
                beforeChangedSubscription?.Invoke(this);
                _changed += value;
            }
            remove => _changed -= value;
        }

        public Task StopAsync() => Task.CompletedTask;
        public Task StartAsync() => Task.CompletedTask;
        public void Update() { }
        public void Dispose() { }
    }

    private class FixedTxGossipPolicySource(ITxGossipPolicy[] policies) : ITxGossipPolicySource
    {
        public ITxGossipPolicy[] Policies => policies;
    }
}
