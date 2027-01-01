// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.FastBlocks;

/// <summary>Stands in for a feed whose download is disabled.</summary>
public class NoopBarrierSyncFeed<T> : IBarrierSyncFeed<T> where T : class
{
    public bool IsFinished => true;

    public void InitializeFeed() { }

    public Task<T?> PrepareRequest(CancellationToken token) => Task.FromResult<T?>(null);

    public SyncResponseHandlingResult HandleResponse(T response, PeerInfo? peer = null) => SyncResponseHandlingResult.NotAssigned;
}
