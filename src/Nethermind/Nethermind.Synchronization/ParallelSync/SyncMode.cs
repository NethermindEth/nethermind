// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;

namespace Nethermind.Synchronization.ParallelSync
{
    /// <summary>What the <see cref="ISyncModeSelector"/> selected to run.</summary>
    /// <remarks>Only for what the selector starts and stops. Anything else reads <see cref="SyncStatus"/>, which mirrors it.</remarks>
    [Flags]
    public enum SyncMode
    {
        None = 0,

        /// <summary>
        /// We are connected to nodes and processing based on discovery
        /// </summary>
        WaitingForBlock = SyncStatus.WaitingForBlock,
        /// <summary>
        /// We are not connected to nodes
        /// </summary>
        Disconnected = SyncStatus.Disconnected,
        /// <summary>
        /// The state at or after the pivot is not available yet and has to be downloaded. The download itself waits until <see cref="Full"/> brings the headers close enough to the head, as peers do not return old trie nodes.
        /// </summary>
        StateNodes = SyncStatus.StateNodes,
        /// <summary>
        /// Downloads blocks forward towards the head. Together with <see cref="StateNodes"/> the blocks are only inserted, up to the peers head - 32 (threshold), otherwise they are processed.
        /// </summary>
        Full = SyncStatus.Full,
        /// <summary>
        /// Reverse download of headers from beacon pivot to genesis
        /// </summary>
        BeaconHeaders = SyncStatus.BeaconHeaders
    }
}
