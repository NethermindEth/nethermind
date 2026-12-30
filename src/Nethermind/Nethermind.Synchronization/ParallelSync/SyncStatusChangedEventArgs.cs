// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Synchronization.ParallelSync;

public class SyncStatusChangedEventArgs(SyncStatus previous, SyncStatus current) : EventArgs
{
    public SyncStatus Previous { get; } = previous;
    public SyncStatus Current { get; } = current;
}
