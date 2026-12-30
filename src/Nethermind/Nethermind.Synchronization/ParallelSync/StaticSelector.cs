// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;

namespace Nethermind.Synchronization.ParallelSync
{
    public class StaticSelector(SyncMode syncMode) : ISyncModeSelector
    {
        public static StaticSelector Full { get; } = new(SyncMode.Full);

        public static StaticSelector StateNodes { get; } = new(SyncMode.StateNodes);

        public SyncMode Current { get; } = syncMode;

        public event EventHandler<SyncModeChangedEventArgs> Changed
        {
            add { }
            remove { }
        }

        public Task StopAsync() => Task.CompletedTask;
        public Task StartAsync() => Task.CompletedTask;
        public void Update() { }

        public void Dispose() { }
    }
}
