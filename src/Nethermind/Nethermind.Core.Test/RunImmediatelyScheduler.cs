// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Scheduler;

namespace Nethermind.Core.Test;

public class RunImmediatelyScheduler : IBackgroundTaskScheduler
{
    /// <summary>Returns a new scheduler on every access.</summary>
    /// <remarks>
    /// Network handlers take their per-identity work quotas from a table keyed by scheduler instance. A shared instance
    /// would pool those quotas across every test in the process, so requests held by one fixture could use up the quota
    /// of a handler in another fixture running in parallel under the same test identity.
    /// </remarks>
    public static RunImmediatelyScheduler Instance => new();

    private RunImmediatelyScheduler()
    {
    }

    public bool TryScheduleTask<TReq>(TReq request, Func<TReq, CancellationToken, Task> fulfillFunc, TimeSpan? timeout = null)
        where TReq : notnull, IBackgroundTaskRequest<TReq>
    {
        fulfillFunc(request, CancellationToken.None);
        return true;
    }
}
