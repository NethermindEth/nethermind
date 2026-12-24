// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading.Tasks;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Synchronization.Test.ParallelSync.MultiSyncModeSelectorTestsBase;

namespace Nethermind.Synchronization.Test.ParallelSync
{
    internal static class Extensions
    {
        public static SyncMode GetSyncMode(this FastBlocksState state, bool isFullSync = false) =>
            state switch
            {
                FastBlocksState.None => SyncMode.FastHeaders,
                FastBlocksState.FinishedHeaders => isFullSync ? SyncMode.FastBodies | SyncMode.FastBlockAccessLists : SyncMode.None,
                FastBlocksState.FinishedBodies => isFullSync ? SyncMode.FastReceipts | SyncMode.FastBlockAccessLists : SyncMode.None,
                FastBlocksState.FinishedReceipts => isFullSync ? SyncMode.FastBlockAccessLists : SyncMode.None,
                _ => SyncMode.None,
            };

        public static FastBlocksFinishedState IsFastBlocksFinished(this ISyncProgressResolver syncProgressResolver) =>
            new(syncProgressResolver);

        /// <summary>
        /// Asserts that a feed with nothing left to download finishes when its sync mode ends before the dispatcher
        /// asks for the next request, and that it sleeps and wakes with the sync mode until then.
        /// </summary>
        public static async Task AssertFinishesWhenModeEndsBeforeNextRequest<T>(this ActivatedSyncFeed<T?> feed, SyncMode mode) where T : class
        {
            feed.SyncModeSelectorOnChanged(mode);
            feed.SyncModeSelectorOnChanged(SyncMode.Disconnected);
            Assert.That(feed.CurrentState, Is.EqualTo(SyncFeedState.Dormant), "an unfinished feed sleeps when its mode ends");
            feed.SyncModeSelectorOnChanged(mode);
            Assert.That(feed.CurrentState, Is.EqualTo(SyncFeedState.Active), "an unfinished feed wakes when its mode returns");

            T? lastRequest = await feed.PrepareRequest();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lastRequest, Is.Null);
                Assert.That(feed.IsFinished, Is.True);
            }

            feed.SyncModeSelectorOnChanged(SyncMode.WaitingForBlock);
            Assert.That(feed.CurrentState, Is.Not.EqualTo(SyncFeedState.Dormant), "the dispatcher never asks a dormant feed for the request that finishes it");

            await feed.PrepareRequest();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(feed.CurrentState, Is.EqualTo(SyncFeedState.Finished));
                Assert.That(feed.FeedTask.IsCompleted, Is.True);
            }
        }

        internal class FastBlocksFinishedState(ISyncProgressResolver syncProgressResolver)
        {
            private readonly ISyncProgressResolver _syncProgressResolver = syncProgressResolver;

            public void Returns(FastBlocksState returns)
            {
                _syncProgressResolver.IsFastBlocksHeadersFinished().Returns(returns >= FastBlocksState.FinishedHeaders);
                _syncProgressResolver.IsFastBlocksBodiesFinished().Returns(returns >= FastBlocksState.FinishedBodies);
                _syncProgressResolver.IsFastBlocksReceiptsFinished().Returns(returns >= FastBlocksState.FinishedReceipts);
                _syncProgressResolver.IsFastBlockAccessListsFinished().Returns(returns >= FastBlocksState.FinishedBlockAccessLists);
            }
        }
    }
}
