// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Logging;

namespace Nethermind.Core.Threading;

/// <summary>
/// No threads for the zkVM guest, which is single-threaded - see the std counterpart.
/// </summary>
internal sealed class LowPriorityThreadPool : IDisposable
{
    public static LowPriorityThreadPool? Create(string name, int threadCount, int nice, ILogger logger) => null;

    public ParallelUnbalancedWork.WorkerScope BeginWorkerScope(int maxDegreeOfParallelism) => new(maxDegreeOfParallelism);

    public void Dispose() { }
}
