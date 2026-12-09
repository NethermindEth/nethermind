// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.SnapSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.SnapSync.SnapSyncFeed
{
    [TestFixture]
    internal class AnalyzeResponsePerPeerTests
    {
        [Test]
        public void Test01()
        {
            PeerInfo peer1 = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peer2 = CreatePeer(TestItem.PublicKeyB);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);

            SyncResponseHandlingResult result = feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            result = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
        }

        [Test]
        public void Test02()
        {
            PeerInfo peer1 = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peer2 = CreatePeer(TestItem.PublicKeyB);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);

            SyncResponseHandlingResult result = feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            result = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));
        }

        [Test]
        public void Test03()
        {
            PeerInfo peer1 = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peer2 = CreatePeer(TestItem.PublicKeyB);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer2);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            feed.AnalyzeResponsePerPeer(AddRangeResult.ExpiredRootHash, peer1);
            SyncResponseHandlingResult result = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer1);
            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK));

            snapProvider.Received(1).UpdatePivot();
        }

        [Test]
        public void Test04()
        {
            PeerInfo peer1 = CreatePeer(TestItem.PublicKeyA);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            for (int i = 0; i < 200; i++)
            {
                feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer1);
            }
        }

        // The log is trimmed before each add, so it holds the new result and the 10 * AllowedInvalidResponses before
        // it. Until a healthy peer's result is pushed out, it keeps a failing peer from being read as the only one;
        // once it is out, the same failures read as a stale pivot.
        [Test]
        public void Result_of_another_peer_leaves_the_log_after_the_window()
        {
            PeerInfo offender = CreatePeer(TestItem.PublicKeyA);
            PeerInfo healthy = CreatePeer(TestItem.PublicKeyB);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, healthy);
            SyncResponseHandlingResult last = SyncResponseHandlingResult.OK;
            for (int i = 0; i < 10 * AllowedInvalidResponses; i++)
            {
                last = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, offender);
            }

            Assert.That(last, Is.EqualTo(SyncResponseHandlingResult.LesserQuality), "the healthy result is still in the log");
            snapProvider.DidNotReceive().UpdatePivot();

            last = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, offender);

            Assert.That(last, Is.EqualTo(SyncResponseHandlingResult.OK), "one more result pushes it out");
            snapProvider.Received(1).UpdatePivot();
        }

        // A response that waits for the feed's lock while the log is full must decide on the trim only once it holds
        // the lock: by then a pivot update can have cleared the log, and the results added since are not over the
        // window. The test holds the feed's own lock, so the worker is parked before the clear and resumes after it.
        [Test]
        public void Response_waiting_for_the_lock_keeps_the_results_added_after_a_pivot_update()
        {
            PeerInfo peerA = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peerB = CreatePeer(TestItem.PublicKeyB);
            PeerInfo peerC = CreatePeer(TestItem.PublicKeyC);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);
            for (int i = 0; i <= 10 * AllowedInvalidResponses; i++)
            {
                feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peerA);
            }

            Lock syncLock = GetPrivateField<Lock>(feed, "_syncLock");
            Exception? workerFailure = null;
            Thread worker = new(() =>
            {
                try { feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peerC); }
                catch (Exception e) { workerFailure = e; }
            })
            { IsBackground = true };

            syncLock.Enter();
            try
            {
                worker.Start();
                Assert.That(SpinWait.SpinUntil(() => (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(30)),
                    Is.True, "the worker parks on the feed's lock");

                // The only peer keeps failing, which reads as a stale pivot and clears the log.
                for (int i = 0; i <= AllowedInvalidResponses; i++)
                {
                    feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peerA);
                }

                snapProvider.Received(1).UpdatePivot();
                feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peerA);
                feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peerB);
            }
            finally
            {
                syncLock.Exit();
            }

            Assert.That(worker.Join(TimeSpan.FromSeconds(30)), Is.True, "the worker finishes once the lock is free");
            LinkedList<(PeerInfo peer, AddRangeResult result)> log = GetPrivateField<LinkedList<(PeerInfo peer, AddRangeResult result)>>(feed, "_resultLog");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(workerFailure, Is.Null);
                Assert.That(log.Select(static entry => entry.peer), Is.EqualTo(new[] { peerC, peerB, peerA }), "newest first");
            }
        }

        // Regression for #6803: with a single peer connected, repeated failures must trigger
        // a pivot refresh rather than punish the only peer available.
        [Test]
        public void Single_peer_with_consecutive_failures_refreshes_pivot_instead_of_punishing()
        {
            PeerInfo peer = CreatePeer(TestItem.PublicKeyA);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            SyncResponseHandlingResult? lastResult = null;
            for (int i = 0; i <= 6; i++)
            {
                lastResult = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer);
            }

            Assert.That(lastResult, Is.EqualTo(SyncResponseHandlingResult.OK));
            snapProvider.Received(1).UpdatePivot();
        }

        // When a single peer has produced a recent success, a brief failure burst must still
        // be tolerated and not trigger a pivot refresh on the first failure threshold breach.
        [Test]
        public void Single_peer_with_recent_success_is_not_punished_below_threshold()
        {
            PeerInfo peer = CreatePeer(TestItem.PublicKeyA);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer);
            for (int i = 0; i < AllowedInvalidResponses; i++)
            {
                SyncResponseHandlingResult result = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer);
                Assert.That(result, Is.Not.EqualTo(SyncResponseHandlingResult.LesserQuality));
            }

            snapProvider.DidNotReceive().UpdatePivot();
        }

        // Regression: a freshly added peer that fails its first AllowedInvalidResponses
        // requests must still be punished when the log contains entries from other,
        // healthy peers — even if those entries sit further back than the newcomer's
        // recent failures.
        [Test]
        public void New_peer_failing_burst_is_punished_when_log_holds_other_healthy_peers()
        {
            PeerInfo healthyPeer = CreatePeer(TestItem.PublicKeyA);
            PeerInfo newPeer = CreatePeer(TestItem.PublicKeyB);

            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();

            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            for (int i = 0; i < AllowedInvalidResponses; i++)
            {
                feed.AnalyzeResponsePerPeer(AddRangeResult.OK, healthyPeer);
            }

            SyncResponseHandlingResult? lastResult = null;
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                lastResult = feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, newPeer);
            }

            Assert.That(lastResult, Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            snapProvider.DidNotReceive().UpdatePivot();
        }

        [Test]
        public void Punishes_the_only_peer_once_it_keeps_failing_across_a_pivot_update()
        {
            PeerInfo peer = CreatePeer(TestItem.PublicKeyA);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK),
                "the first failure streak from the only peer reads as a stale pivot, not a bad peer");
            snapProvider.Received(1).UpdatePivot();

            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality),
                "a second streak from the same peer with no success since the pivot update means the peer itself is the problem");

            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer);
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK),
                "a success in between resets the guard back to the stale-pivot reading");
        }

        [Test]
        public void Does_not_punish_a_different_peer_for_the_previous_peers_pivot_update()
        {
            PeerInfo peerA = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peerB = CreatePeer(TestItem.PublicKeyB);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peerA);
            }

            snapProvider.Received(1).UpdatePivot();

            SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peerB);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK),
                "a different peer failing after the pivot update deserves its own stale-pivot benefit of the doubt");
            snapProvider.Received(2).UpdatePivot();
        }

        [Test]
        public void Punishes_the_reconnected_peer_that_keeps_failing_across_a_pivot_update()
        {
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            PeerInfo firstSession = CreatePeer(TestItem.PublicKeyA);
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, firstSession);
            }

            snapProvider.Received(1).UpdatePivot();

            // The pool replaces PeerInfo on every reconnect, so the same node comes back as a different instance.
            PeerInfo secondSession = CreatePeer(TestItem.PublicKeyA);
            SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, secondSession);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality),
                "a peer that drops and reconnects between two streaks must not start over as a first offender, or it escapes punishment indefinitely");
        }

        [Test]
        public void Punishes_two_peers_that_take_turns_failing_across_pivot_updates([Values] bool usefulRangeAfterSecondStreak)
        {
            PeerInfo peerA = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peerB = CreatePeer(TestItem.PublicKeyB);
            PeerInfo peerC = CreatePeer(TestItem.PublicKeyC);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            // A streak ends when the peer that opened it fails for the (AllowedInvalidResponses + 1)th time, so the
            // streaks are opened by A and B in turn.
            const int streakLength = 2 * AllowedInvalidResponses + 1;
            List<PeerInfo> punished = [];
            for (int i = 0; i < 6 * streakLength; i++)
            {
                if (usefulRangeAfterSecondStreak && i == 2 * streakLength)
                {
                    feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peerC);
                }

                PeerInfo peer = i % 2 == 0 ? peerA : peerB;
                if (feed.AnalyzeResponsePerPeer(AddRangeResult.DifferentRootHash, peer) == SyncResponseHandlingResult.LesserQuality)
                {
                    punished.Add(peer);
                }
            }

            using (Assert.EnterMultipleScope())
            {
                // The first streak of each peer reads as a stale pivot and every later one is the peer's fault,
                // until a useful range from anyone clears every mark.
                Assert.That(punished, Is.EqualTo(usefulRangeAfterSecondStreak
                    ? new[] { peerA, peerB }
                    : new[] { peerA, peerB, peerA, peerB }));
                snapProvider.Received(6).UpdatePivot();
            }
        }

        [Test]
        public void Does_not_update_the_pivot_while_another_peer_still_returns_ranges()
        {
            PeerInfo peerA = CreatePeer(TestItem.PublicKeyA);
            PeerInfo peerB = CreatePeer(TestItem.PublicKeyB);
            PeerInfo peerC = CreatePeer(TestItem.PublicKeyC);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            for (int i = 0; i < 60; i++)
            {
                PeerInfo peer = (i % 3) switch { 0 => peerA, 1 => peerB, _ => peerC };
                feed.AnalyzeResponsePerPeer(peer == peerB ? AddRangeResult.OK : AddRangeResult.DifferentRootHash, peer);
            }

            snapProvider.DidNotReceive().UpdatePivot();
        }

        [Test]
        public void Forgets_the_oldest_stale_pivot_update_trigger_at_capacity()
        {
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            SyncResponseHandlingResult FailStreak(PublicKey nodeId)
            {
                PeerInfo peer = CreatePeer(nodeId);
                SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
                for (int i = 0; i <= AllowedInvalidResponses; i++)
                {
                    result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
                }

                return result;
            }

            for (int i = 0; i <= MaxStalePivotUpdateTriggers; i++)
            {
                FailStreak(TestItem.PublicKeys[i]);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(FailStreak(TestItem.PublicKeys[0]), Is.EqualTo(SyncResponseHandlingResult.OK),
                    "the oldest mark was evicted, so the node is a first offender again");
                Assert.That(FailStreak(TestItem.PublicKeys[MaxStalePivotUpdateTriggers]), Is.EqualTo(SyncResponseHandlingResult.LesserQuality));
            }
        }

        [Test]
        public void Code_response_does_not_clear_the_repeat_offender_guard()
        {
            PeerInfo peer = CreatePeer(TestItem.PublicKeyA);
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            // A code response reads as OK even when it matched nothing, so it must not count as progress.
            feed.AnalyzeResponsePerPeer(AddRangeResult.OK, peer, isRangeResult: false);

            SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality),
                "an unmatched code reply between two streaks must not buy the peer another benefit of the doubt");
        }

        // Regression guard for the fix to #13200. ProgressTracker.UpdatePivot rate-limits the move, so most calls on a
        // slow or halted chain do not move anything - and UpdateHeaderForcefully was already a no-op whenever the head
        // had not advanced. The repeat-offender guard must therefore arm on the REQUEST. Gating it on an actual move
        // looks fairer to the peer but disables the punishment exactly when it is needed: with a head that is not
        // advancing, the allocator re-picks the same fastest-but-useless peer forever and nothing ever escalates.
        [Test]
        public void Punishes_the_offender_even_when_the_pivot_never_moves()
        {
            PeerInfo peer = CreatePeer(TestItem.PublicKeyA);
            // A pivot that never moves for any reason - rate-limited, StaticSnapPivot, or a head that is standing still.
            ISnapProvider snapProvider = Substitute.For<ISnapProvider>();
            Synchronization.SnapSync.SnapSyncFeed feed = new(snapProvider, LimboLogs.Instance);

            SyncResponseHandlingResult result = SyncResponseHandlingResult.OK;
            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.OK),
                "the first streak only arms the guard - one streak is still read as a stale pivot rather than a bad peer");

            for (int i = 0; i <= AllowedInvalidResponses; i++)
            {
                result = feed.AnalyzeResponsePerPeer(AddRangeResult.EmptyRange, peer);
            }

            Assert.That(result, Is.EqualTo(SyncResponseHandlingResult.LesserQuality),
                "a second streak with no success in between is the peer's fault whether or not the pivot moved");
        }

        private const int AllowedInvalidResponses = Synchronization.SnapSync.SnapSyncFeed.AllowedInvalidResponses;
        private const int MaxStalePivotUpdateTriggers = Synchronization.SnapSync.SnapSyncFeed.MaxStalePivotUpdateTriggers;

        private static PeerInfo CreatePeer(PublicKey nodeId)
        {
            ISyncPeer syncPeer = Substitute.For<ISyncPeer>();
            syncPeer.Node.Returns(new Node(nodeId, "127.0.0.1", 30303));
            return new PeerInfo(syncPeer);
        }

        private static T GetPrivateField<T>(Synchronization.SnapSync.SnapSyncFeed feed, string name) =>
            (T)typeof(Synchronization.SnapSync.SnapSyncFeed).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(feed)!;
    }
}
