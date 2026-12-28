// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.Blocks
{
    public class ForwardSyncFeed(IForwardSyncController forwardSyncController) : ActivatedSyncFeed<BlocksRequest?>
    {
        protected override SyncMode ActivationSyncModes { get; } = SyncMode.Full;

        // ReSharper disable once RedundantTypeArgumentsOfMethod
        public override Task<BlocksRequest?> PrepareRequest(CancellationToken token = default) => forwardSyncController.PrepareRequest(token);

        public override SyncResponseHandlingResult HandleResponse(BlocksRequest? response, PeerInfo peer = null) => forwardSyncController.HandleResponse(response, peer);

        public override bool IsMultiFeed => true;

        public override AllocationContexts Contexts => AllocationContexts.Blocks;
        public override bool IsFinished => false; // Check MultiSyncModeSelector
        public override string FeedName => nameof(ForwardSyncFeed);

        public override void InitializeFeed()
        {
            base.InitializeFeed();
            forwardSyncController.OnFeedWakeUp();
        }

        public override void FallAsleep()
        {
            base.FallAsleep();
            forwardSyncController.PruneDownloadBuffer();
        }
    }
}
