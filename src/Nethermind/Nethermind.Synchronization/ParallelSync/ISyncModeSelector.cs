// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.ServiceStopper;

namespace Nethermind.Synchronization.ParallelSync
{
    public interface ISyncModeSelector : IDisposable, IStoppableService
    {
        SyncMode Current { get; }

        event EventHandler<SyncModeChangedEventArgs> Changed;

        Task StartAsync();

        void Update();

        /// <summary>Replaces the flags in <paramref name="mask"/> with <paramref name="value"/> and raises <see cref="Changed"/>, even when nothing changes.</summary>
        /// <param name="mask">The flags the caller owns. The others are kept, as the sync runners run in parallel.</param>
        /// <param name="value">The flags to set, all within <paramref name="mask"/>.</param>
        void SetMode(SyncMode mask, SyncMode value);

        async Task WaitUntilMode(Func<SyncMode, bool> predicate, CancellationToken cancellationToken)
        {
            TaskCompletionSource completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? _, SyncModeChangedEventArgs args)
            {
                if (predicate(args.Current))
                {
                    completionSource.TrySetResult();
                }
            }

            Changed += OnChanged;
            try
            {
                if (predicate(Current)) return;
                await completionSource.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Changed -= OnChanged;
            }
        }
    }
}
