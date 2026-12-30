// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Core.Memory;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Synchronization.Reporting;

namespace Nethermind.Synchronization.Test;

public class MallocTrimmerTests
{
    [TestCase(SyncStatus.None, false)]
    [TestCase(SyncStatus.WaitingForBlock, false)]
    [TestCase(SyncStatus.FastBlocks, true)]
    public async Task TestTrim(SyncStatus mode, bool doReceive)
    {
        MallocHelper helper = Substitute.For<MallocHelper>();
        TaskCompletionSource trimmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        helper.When(h => h.MallocTrim(Arg.Any<uint>())).Do(_ => trimmed.TrySetResult());

        ISyncReport syncReport = Substitute.For<ISyncReport>();
        MallocTrimmer trimmer = new(syncReport, TimeSpan.FromMilliseconds(1), NullLogManager.Instance, helper);

        syncReport.SyncStatusChanged += Raise.EventWith(null,
            new SyncStatusChangedEventArgs(SyncStatus.Full, mode));

        // The timer ticks on the thread pool and may be late on a loaded runner, so wait for the first trim.
        await Task.WhenAny(trimmed.Task, Task.Delay(TimeSpan.FromMilliseconds(doReceive ? 10_000 : 100)));

        syncReport.SyncStatusChanged += Raise.EventWith(null,
            new SyncStatusChangedEventArgs(SyncStatus.None, SyncStatus.None));

        if (doReceive)
        {
            helper.Received().MallocTrim(Arg.Any<uint>());
        }
        else
        {
            helper.DidNotReceive().MallocTrim(Arg.Any<uint>());
        }

        GC.KeepAlive(trimmer);
    }
}
