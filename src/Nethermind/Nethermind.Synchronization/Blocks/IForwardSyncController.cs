// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.Blocks;

/// <summary>
/// Downloads blocks forward from the best suggested block for <see cref="ForwardSyncFeed"/>.
/// </summary>
/// <remarks>
/// Blocks are inserted with their receipts while their state is not available, and are processed once it is.
/// </remarks>
public interface IForwardSyncController
{
    public Task<BlocksRequest?> PrepareRequest(CancellationToken token = default);
    public SyncResponseHandlingResult HandleResponse(BlocksRequest response, PeerInfo? peer);

    public int DownloadRequestBufferSize { get; }
    public void PruneDownloadBuffer();

    /// <summary>Makes the next requests drop the buffered blocks that are no longer on the branch being downloaded.</summary>
    public void OnFeedWakeUp();
}
