// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Synchronization.ParallelSync
{
    public abstract class ActivatedSyncFeed<T> : SyncFeed<T>, IDisposable
    {
        private bool _disposed;
        private bool _sleptOnModeChange;

        protected ActivatedSyncFeed() => StateChanged += OnStateChanged;

        private void OnStateChanged(object? sender, SyncFeedStateEventArgs e)
        {
            if (e.NewState == SyncFeedState.Finished)
            {
                Dispose();
            }
        }

        public override void SyncModeSelectorOnChanged(SyncMode current)
        {
            if (_disposed) return;
            if (ShouldBeActive(current))
            {
                InitializeFeed();
                // Cleared only once initialized, so a failed wake is retried, and before activating, so a new sleep is kept.
                _sleptOnModeChange = false;
                Activate();
            }

            if (ShouldBeDormant(current))
            {
                _sleptOnModeChange = true;
                FallAsleep();
            }
        }

        /// <remarks>
        /// A request already being prepared when the feed fell asleep can complete the download. The sync mode never
        /// returns after that, so the feed has to be woken to finish.
        /// </remarks>
        private bool ShouldBeActive(SyncMode current)
            => CurrentState == SyncFeedState.Dormant
                && ((current & ActivationSyncModes) != SyncMode.None || (_sleptOnModeChange && IsFinished));

        /// <remarks>
        /// Completing the download ends the sync mode, but the feed only finishes in its next request, which a dormant
        /// feed is never asked for.
        /// </remarks>
        private bool ShouldBeDormant(SyncMode current)
            => CurrentState == SyncFeedState.Active && (current & ActivationSyncModes) == SyncMode.None && !IsFinished;

        protected abstract SyncMode ActivationSyncModes { get; }

        public virtual void Dispose()
        {
            _disposed = true;
            StateChanged -= OnStateChanged;
        }

        public virtual void InitializeFeed() { }
    }
}
