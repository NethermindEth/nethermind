// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text;

namespace Nethermind.Synchronization.ParallelSync
{
    [Flags]
    public enum SyncMode
    {
        None = 0,

        /// <summary>
        /// We are connected to nodes and processing based on discovery
        /// </summary>
        WaitingForBlock = 1,
        /// <summary>
        /// We are not connected to nodes
        /// </summary>
        Disconnected = 2,
        /// <summary>
        /// The state at or after the pivot is not available yet and has to be downloaded. The download itself waits until <see cref="Full"/> brings the headers close enough to the head, as peers do not return old trie nodes.
        /// </summary>
        StateNodes = 16,
        /// <summary>
        /// Downloads blocks forward towards the head. Together with <see cref="StateNodes"/> the blocks are only inserted, up to the peers head - 32 (threshold), otherwise they are processed.
        /// </summary>
        Full = 32,
        /// <summary>
        /// Loading previously downloaded blocks from the DB
        /// </summary>
        DbLoad = 128,
        /// <summary>
        /// Stage of fast sync that downloads headers in parallel.
        /// </summary>
        FastHeaders = 256,
        /// <summary>
        /// Stage of fast sync that downloads headers in parallel.
        /// </summary>
        FastBodies = 512,
        /// <summary>
        /// Stage of fast sync that downloads headers in parallel.
        /// </summary>
        FastReceipts = 1024,
        /// <summary>
        /// Stage of fast sync that downloads block access lists in parallel.
        /// </summary>
        FastBlockAccessLists = 2048,
        /// <summary>
        /// Reverse download of headers from beacon pivot to genesis
        /// </summary>
        BeaconHeaders = 4096,
        /// <summary>
        /// Waiting for Forkchoice message from Consensus Layer to update pivot block
        /// </summary>
        UpdatingPivot = 8192,
        /// <summary>
        /// Stage of fast sync that downloads headers, bodies or receipts from pivot to beginning of chain in parallel.
        /// </summary>
        FastBlocks = FastHeaders | FastBodies | FastReceipts | FastBlockAccessLists,

        All = WaitingForBlock | Disconnected | FastBlocks | StateNodes | Full | DbLoad |
              FastHeaders | FastBodies | FastReceipts | FastBlockAccessLists | BeaconHeaders | UpdatingPivot
    }

    public static class SyncModeExtensions
    {
        private static readonly SyncMode[] FlagsDescending = CreateDescendingFlags();

        private static SyncMode[] CreateDescendingFlags()
        {
            SyncMode[] flags = Enum.GetValues<SyncMode>();
            Array.Reverse(flags);
            return flags;
        }

        public static bool NotSyncing(this SyncMode syncMode) => syncMode is SyncMode.WaitingForBlock or SyncMode.Disconnected;

        public static bool HaveNotSyncedBodiesYet(this SyncMode syncMode) =>
            syncMode.HasFlag(SyncMode.FastHeaders) ||
            syncMode.HasFlag(SyncMode.FastBodies) ||
            syncMode.HasFlag(SyncMode.StateNodes) ||
            syncMode.HasFlag(SyncMode.BeaconHeaders) ||
            syncMode.HasFlag(SyncMode.UpdatingPivot);

        public static bool HaveNotSyncedReceiptsYet(this SyncMode syncMode) =>
            syncMode.HasFlag(SyncMode.FastHeaders) ||
            syncMode.HasFlag(SyncMode.FastBodies) ||
            syncMode.HasFlag(SyncMode.FastReceipts) ||
            syncMode.HasFlag(SyncMode.StateNodes) ||
            syncMode.HasFlag(SyncMode.BeaconHeaders) ||
            syncMode.HasFlag(SyncMode.UpdatingPivot);

        public static bool HaveNotSyncedBlockAccessListsYet(this SyncMode syncMode) =>
            syncMode.HasFlag(SyncMode.FastHeaders) ||
            syncMode.HasFlag(SyncMode.FastBlockAccessLists) ||
            syncMode.HasFlag(SyncMode.StateNodes) ||
            syncMode.HasFlag(SyncMode.BeaconHeaders) ||
            syncMode.HasFlag(SyncMode.UpdatingPivot);

        public static bool HaveNotSyncedHeadersYet(this SyncMode syncMode) =>
            syncMode.HasFlag(SyncMode.FastHeaders) ||
            syncMode.HasFlag(SyncMode.BeaconHeaders) ||
            syncMode.HasFlag(SyncMode.UpdatingPivot);

        public static bool HaveNotSyncedStateYet(this SyncMode syncMode) =>
            syncMode.HasFlag(SyncMode.StateNodes) ||
            syncMode.HasFlag(SyncMode.UpdatingPivot);

        /// <summary>
        /// Formats the flags in <paramref name="syncMode"/> by name.
        /// </summary>
        /// <remarks>
        /// The default flags formatting falls back to printing a raw number when two or more flags that share a
        /// bit are combined, so this checks each flag independently instead, walking from the largest value down
        /// and skipping a flag once its bits are already covered by one already printed. Bits that match no defined
        /// flag are reported as unknown instead of being silently dropped.
        /// </remarks>
        public static string ToFlagsString(this SyncMode syncMode)
        {
            if (syncMode == SyncMode.None)
            {
                return nameof(SyncMode.None);
            }

            StringBuilder builder = new(64);
            SyncMode printed = SyncMode.None;
            foreach (SyncMode flag in FlagsDescending)
            {
                if ((syncMode & flag) != flag || (printed & flag) == flag)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append(", ");
                }

                builder.Append(flag.ToString());
                printed |= flag;
            }

            SyncMode unknown = syncMode & ~printed;
            if (unknown != SyncMode.None)
            {
                if (builder.Length > 0)
                {
                    builder.Append(", ");
                }

                builder.Append("unknown: 0x").Append(((uint)unknown).ToString("X"));
            }

            return builder.ToString();
        }
    }
}
