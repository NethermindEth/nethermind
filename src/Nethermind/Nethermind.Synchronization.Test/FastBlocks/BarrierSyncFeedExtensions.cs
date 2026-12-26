// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.Test.FastBlocks;

internal static class BarrierSyncFeedExtensions
{
    /// <summary>Returns the next batch, or <c>null</c> when the feed is finished or waits for the batches in flight.</summary>
    /// <remarks>Needs a peer pool that answers synchronously, so that a pending request can only mean waiting.</remarks>
    public static async Task<T?> PrepareRequestOrNull<T>(this ISimpleSyncFeed<T> feed) where T : class
    {
        using CancellationTokenSource cancellation = new();
        Task<T?> request = feed.PrepareRequest(cancellation.Token);
        if (!request.IsCompleted) await cancellation.CancelAsync();
        try
        {
            return await request;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
