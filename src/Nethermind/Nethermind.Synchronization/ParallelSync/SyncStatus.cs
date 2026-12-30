// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Synchronization.ParallelSync;

/// <summary>The downloads the sync runners are running now.</summary>
/// <remarks>Unlike <see cref="SyncMode"/>, which selects what should run, this is set by the runners themselves.</remarks>
[Flags]
public enum SyncStatus
{
    None = 0,

    /// <summary>State sync waits for the headers to get close to the head, or for a pivot.</summary>
    StateWaiting = 1,

    /// <summary>Snap sync downloads the state ranges.</summary>
    SnapRanges = 2,

    /// <summary>State sync completes the state up to a pivot, with trie nodes or block access lists.</summary>
    StateHealing = 4,

    /// <summary>The synced state is verified before it is finalized.</summary>
    StateVerifying = 8,

    OldHeaders = 16,
    OldBodies = 32,
    OldReceipts = 64,
    OldBlockAccessLists = 128,

    /// <summary>All phases of state sync, of which at most one is set at a time.</summary>
    StateSync = StateWaiting | SnapRanges | StateHealing | StateVerifying
}

public static class SyncStatusExtensions
{
    public static bool IsStateSyncing(this SyncStatus status) => (status & SyncStatus.StateSync) != SyncStatus.None;
}
