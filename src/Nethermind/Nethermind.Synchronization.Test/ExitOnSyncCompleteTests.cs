// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test;

public class ExitOnSyncCompleteTests
{

    [Test]
    public async Task TestWillExit()
    {
        ISyncStatusTracker syncStatus = Substitute.For<ISyncStatusTracker>();
        IProcessExitSource exitSource = Substitute.For<IProcessExitSource>();
        TimeSpan exitConditionDuration = TimeSpan.FromMilliseconds(10);

        exitSource.WatchForExit(syncStatus, LimboLogs.Instance, exitConditionDuration: exitConditionDuration);

        syncStatus.Changed += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.WaitingForBlock));
        await Task.Delay(exitConditionDuration * 2);
        syncStatus.Changed += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.WaitingForBlock));

        exitSource.Received().Exit(0);
    }

    [Test]
    public async Task TestWillNotExitIfStillSyncing()
    {
        ISyncStatusTracker syncStatus = Substitute.For<ISyncStatusTracker>();
        IProcessExitSource exitSource = Substitute.For<IProcessExitSource>();
        TimeSpan exitConditionDuration = TimeSpan.FromMilliseconds(10);

        exitSource.WatchForExit(syncStatus, LimboLogs.Instance, exitConditionDuration: exitConditionDuration);

        syncStatus.Changed += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.WaitingForBlock));
        await Task.Delay(exitConditionDuration);
        syncStatus.Changed += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.FastBlocks));

        exitSource.DidNotReceive().Exit(0);
    }
}
