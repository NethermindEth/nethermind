// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Config;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Synchronization.Test;

public class ExitOnSyncCompleteTests
{

    [Test]
    public async Task TestWillExit()
    {
        ISyncReport syncStatus = Substitute.For<ISyncReport>();
        IProcessExitSource exitSource = Substitute.For<IProcessExitSource>();
        TimeSpan exitConditionDuration = TimeSpan.FromMilliseconds(10);

        exitSource.WatchForExit(syncStatus, LimboLogs.Instance, exitConditionDuration: exitConditionDuration);

        syncStatus.SyncStatusChanged += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.WaitingForBlock));
        await Task.Delay(exitConditionDuration * 2);
        syncStatus.SyncStatusChanged += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.WaitingForBlock));

        exitSource.Received().Exit(0);
    }

    [Test]
    public async Task TestWillNotExitIfStillSyncing()
    {
        ISyncReport syncStatus = Substitute.For<ISyncReport>();
        IProcessExitSource exitSource = Substitute.For<IProcessExitSource>();
        TimeSpan exitConditionDuration = TimeSpan.FromMilliseconds(10);

        exitSource.WatchForExit(syncStatus, LimboLogs.Instance, exitConditionDuration: exitConditionDuration);

        syncStatus.SyncStatusChanged += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.WaitingForBlock));
        await Task.Delay(exitConditionDuration);
        syncStatus.SyncStatusChanged += Raise.EventWith(this, new SyncStatusChangedEventArgs(SyncStatus.All, SyncStatus.FastBlocks));

        exitSource.DidNotReceive().Exit(0);
    }
}
