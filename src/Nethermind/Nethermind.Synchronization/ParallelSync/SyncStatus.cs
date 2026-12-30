// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Synchronization.ParallelSync;

/// <summary>What the node is syncing: the modes the <see cref="ISyncModeSelector"/> selected, and the downloads the sync runners report.</summary>
[Flags]
public enum SyncStatus
{
    None = 0,

    /// <summary>Selected: connected to nodes and processing new blocks as they arrive.</summary>
    WaitingForBlock = 1,

    /// <summary>Selected: there is no useful peer.</summary>
    Disconnected = 2,

    /// <summary>The fast sync runner has not finished all of its downloads. Stays set when one fails.</summary>
    /// <remarks>Bridges the time between two downloads, during which no other flag tells that the node is still syncing.</remarks>
    FastSync = 4,

    /// <summary>Selected: the state at or after the pivot has to be downloaded.</summary>
    /// <remarks>Is not set while a beacon mode is selected, although a running state sync goes on. See <see cref="StateSync"/>.</remarks>
    StateNodes = 16,

    /// <summary>Selected: blocks are downloaded forward towards the head.</summary>
    Full = 32,

    /// <summary>The headers from the pivot down are being downloaded. Like the other old blocks flags, stays set when the download fails.</summary>
    FastHeaders = 256,
    FastBodies = 512,
    FastReceipts = 1024,
    FastBlockAccessLists = 2048,

    /// <summary>Selected: headers are downloaded from the beacon pivot down.</summary>
    BeaconHeaders = 4096,

    /// <summary>State sync waits for the headers to get close to the head, or for a pivot.</summary>
    StateWaiting = 8192,

    /// <summary>Snap sync downloads the state ranges.</summary>
    SnapRanges = 16384,

    /// <summary>State sync completes the state up to a pivot, with trie nodes or block access lists.</summary>
    StateHealing = 32768,

    /// <summary>The synced state is verified before it is finalized.</summary>
    StateVerifying = 65536,

    /// <summary>The flags that mirror <see cref="SyncMode"/>.</summary>
    Selected = WaitingForBlock | Disconnected | StateNodes | Full | BeaconHeaders,

    /// <summary>All old block downloads.</summary>
    FastBlocks = FastHeaders | FastBodies | FastReceipts | FastBlockAccessLists,

    /// <summary>All phases of a running state sync, of which at most one is set at a time.</summary>
    StateSync = StateWaiting | SnapRanges | StateHealing | StateVerifying,

    All = Selected | FastSync | FastBlocks | StateSync
}

public static class SyncStatusExtensions
{
    public static bool NotSyncing(this SyncStatus status) => status is SyncStatus.WaitingForBlock or SyncStatus.Disconnected;

    public static bool HaveNotSyncedHeadersYet(this SyncStatus status) =>
        (status & (SyncStatus.FastHeaders | SyncStatus.BeaconHeaders)) != 0;

    public static bool HaveNotSyncedReceiptsYet(this SyncStatus status) =>
        status.HaveNotSyncedHeadersYet() || status.HaveNotSyncedStateYet() || (status & (SyncStatus.FastBodies | SyncStatus.FastReceipts)) != 0;

    public static bool HaveNotSyncedStateYet(this SyncStatus status) =>
        (status & (SyncStatus.StateNodes | SyncStatus.StateSync)) != 0;
}
