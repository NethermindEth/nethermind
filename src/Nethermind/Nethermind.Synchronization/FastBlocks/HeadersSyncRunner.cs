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

/// <summary>Downloads the headers from the sync pivot down to genesis.</summary>
public class HeadersSyncRunner(
    HeadersSyncFeed feed,
    SimpleDispatcher<HeadersSyncBatch> dispatcher) : IHeadersSyncRunner
{
    public async Task Run(CancellationToken token)
    {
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
