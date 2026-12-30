// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.TxPool;

namespace Nethermind.Synchronization.ParallelSync;

public class SyncedTxGossipPolicy : ITxGossipPolicy, IDisposable
{
    private readonly ISyncStatusTracker _syncStatusTracker;
    private readonly bool _acceptTxWhenNotSynced;
    private volatile bool _shouldListen;

    public SyncedTxGossipPolicy(ISyncStatusTracker syncStatusTracker)
        : this(syncStatusTracker, new TxPoolConfig())
    {
    }

    public SyncedTxGossipPolicy(ISyncStatusTracker syncStatusTracker, ITxPoolConfig txPoolConfig)
    {
        _syncStatusTracker = syncStatusTracker;
        _acceptTxWhenNotSynced = txPoolConfig.AcceptTxWhenNotSynced;
        _shouldListen = ShouldListen(syncStatusTracker.Current);
        syncStatusTracker.Changed += OnSyncStatusChanged;
    }

    public bool ShouldListenToGossipedTransactions => _shouldListen;

    public void Dispose() => _syncStatusTracker.Changed -= OnSyncStatusChanged;

    private void OnSyncStatusChanged(object? sender, SyncStatusChangedEventArgs e) => _shouldListen = ShouldListen(e.Current);

    private bool ShouldListen(SyncStatus syncStatus) =>
        _acceptTxWhenNotSynced || (syncStatus & SyncStatus.WaitingForBlock) != 0;
}
