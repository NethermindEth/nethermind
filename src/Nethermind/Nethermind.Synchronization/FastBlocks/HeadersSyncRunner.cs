// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.FastBlocks;

public interface IHeadersSyncRunner
{
    Task Run(CancellationToken token);
}

/// <summary>Downloads the headers from the sync pivot down to genesis once the sync enters <see cref="SyncMode.FastHeaders"/>.</summary>
public class HeadersSyncRunner(
    HeadersSyncFeed feed,
    SimpleDispatcher<HeadersSyncBatch> dispatcher,
    ISyncModeSelector syncModeSelector) : IHeadersSyncRunner
{
    public async Task Run(CancellationToken token)
    {
        await syncModeSelector.WaitUntilMode(static mode => (mode & SyncMode.FastHeaders & ~SyncMode.FastBlocks) != SyncMode.None, token);
        feed.InitializeFeed();
        try
        {
            await dispatcher.Run(token);
        }
        finally
        {
            if (feed.IsFinished) feed.ReportFinished();
            feed.ClearQueues();
        }
    }
}
