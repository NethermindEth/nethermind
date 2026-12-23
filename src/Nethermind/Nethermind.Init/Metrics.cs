// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.ComponentModel;
using System.Threading;
using Nethermind.Core.Attributes;

namespace Nethermind.Init
{
    public static class Metrics
    {
        [Description("Version number")]
        public static long Version { get; set; }

        [CounterMetric]
        [Description("Rejected blocks that were valid when re-executed for their diagnostics dump")]
        public static long InvalidBlocksValidOnRerun { get; set; }

        [DetailedMetric]
        [GaugeMetric]
        [Description("Number of thread pool threads")]
        public static long ThreadPoolThreadCount => ThreadPool.ThreadCount;

        [DetailedMetric]
        [GaugeMetric]
        [Description("Number of work items queued to the thread pool but not yet started")]
        public static long ThreadPoolPendingWorkItemCount => ThreadPool.PendingWorkItemCount;

        [DetailedMetric]
        [CounterMetric]
        [Description("Number of work items processed by the thread pool")]
        public static long ThreadPoolCompletedWorkItemCount => ThreadPool.CompletedWorkItemCount;

        [DetailedMetric]
        [CounterMetric]
        [Description("Number of times there was contention when trying to take a monitor lock")]
        public static long MonitorLockContentionCount => Monitor.LockContentionCount;
    }
}
