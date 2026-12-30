// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.ComponentModel;
using Nethermind.Core.Attributes;
using Nethermind.Core.Metric;
using Nethermind.Stats.Model;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.SnapSync;

namespace Nethermind.Synchronization
{
    public static class Metrics
    {
        [GaugeMetric]
        [Description("Headers downloaded in fast blocks stage")]
        public static decimal FastHeaders;

        [GaugeMetric]
        [Description("Bodies downloaded in fast blocks stage")]
        public static ulong FastBodies;

        [GaugeMetric]
        [Description("Receipts downloaded in fast blocks stage")]
        public static ulong FastReceipts;

        [GaugeMetric]
        [Description("Access lists downloaded in fast blocks stage")]
        public static ulong FastBlockAccessLists;

        [GaugeMetric]
        [Description("State synced in bytes")]
        public static long StateSynced;

        [CounterMetric]
        [Description("Requests sent for state nodes sync")]
        public static long StateSyncRequests;

        [CounterMetric]
        [Description("State trie nodes synced")]
        public static long SyncedStateTrieNodes;

        [CounterMetric]
        [Description("Storage trie nodes synced")]
        public static long SyncedStorageTrieNodes;

        [CounterMetric]
        [Description("Synced bytecodes")]
        public static long SyncedCodes;

        [CounterMetric]
        [Description("State synced via SNAP Sync in bytes")]
        public static long SnapStateSynced;

        [CounterMetric]
        [Description("Synced accounts via SNAP Sync")]
        public static long SnapSyncedAccounts;

        [CounterMetric]
        [Description("Synced storage slots via SNAP Sync")]
        public static long SnapSyncedStorageSlots;

        [CounterMetric]
        [Description("Synced bytecodes via SNAP Sync")]
        public static long SnapSyncedCodes;

        [CounterMetric]
        [Description("Storage ranges handed to an account refresh after a streak of empty responses during SNAP Sync")]
        public static long SnapStorageRangesRefreshedAfterEmptyResponses;

        [CounterMetric]
        [Description("State sync pivot updates requested by a streak of unusable range responses and not rate-limited. The pivot can still decline (unchanged header hash, Sync.StaticSnapPivot, or a chain whose pivot ignores forced moves), so this counts requests that passed the rate limit rather than moves")]
        public static long ForcedStatePivotUpdates;

        [CounterMetric]
        [Description("Forced state sync pivot updates skipped because the head had not moved far enough past the pivot for a new target to be worth re-issuing the outstanding ranges against")]
        public static long ForcedStatePivotUpdatesSuppressed;

        [CounterMetric]
        [Description("SNAP Sync requests that produced no response at all. Distinguishes an unresponsive or non-serving peer set from one answering with unusable data, which SnapRangeResult covers.")]
        public static long SnapRequestTimeouts;

        [GaugeMetric]
        [Description("Consecutive SNAP Sync requests that yielded no usable range, reset by the first one that does. A value that keeps climbing means snap sync is stalled; sustained non-zero is the alertable condition.")]
        public static long SnapConsecutiveUnproductiveResponses;

        [GaugeMetric]
        [Description("Number of sync peers.")]
        [KeyIsLabel("client_type")]
        public static ConcurrentDictionary<NodeClientType, long> SyncPeers { get; set; } = new();

        [GaugeMetric]
        [Description("Number of priority peers.")]
        public static long PriorityPeers;

        [GaugeMetric]
        [Description("State branch progress (percentage of completed branches at second level).")]
        public static long StateBranchProgress;

        [GaugeMetric]
        [Description("Part of the account key space covered by SNAP Sync ranges, in basis points (10000 = all ranges done).")]
        public static long SnapRangesProgress;

        [GaugeMetric]
        [Description("Total wall-clock time the node has spent syncing, in seconds. Retained after sync completes; resumes accumulating if the node falls behind and re-syncs.")]
        public static long SyncTimeSeconds;

        [GaugeMetric]
        [Description("Cumulative wall-clock seconds spent with each sync mode active. Modes can overlap, so the sum across modes may exceed the total sync time; retained after sync completes.")]
        [KeyIsLabel("sync_mode")]
        public static ConcurrentDictionary<SyncMode, long> SyncTimeInModeSeconds { get; } = new();

        [GaugeMetric]
        [Description("Whether each download of the sync runners is running (1) or not (0). State sync is split by phase.")]
        [KeyIsLabel("status")]
        public static ConcurrentDictionary<SyncStatus, long> ActiveSyncStatus { get; } = new();

        [DetailedMetric]
        [Description("Snap range result")]
        [KeyIsLabel("is_storage", "result")]
        public static ConcurrentDictionary<SnapRangeResult, long> SnapRangeResult { get; set; } = new();

        [ExponentialPowerHistogramMetric(LabelNames = ["sync_type"], Start = 10, Factor = 10, Count = 5)]
        [Description("Sync dispatcher time in prepare request. High value indicate slow processing in preparing request.")]
        [DetailedMetric]
        public static IMetricObserver SyncDispatcherPrepareRequestTimeMicros = NoopMetricObserver.Instance;

        [ExponentialPowerHistogramMetric(LabelNames = ["sync_type"], Start = 10, Factor = 10, Count = 5)]
        [Description("Sync dispatcher time in dispatch. High value indicates a slow peer or internet.")]
        [DetailedMetric]
        public static IMetricObserver SyncDispatcherDispatchTimeMicros = NoopMetricObserver.Instance;

        [ExponentialPowerHistogramMetric(LabelNames = ["sync_type"], Start = 10, Factor = 10, Count = 5)]
        [Description("Sync dispatcher time in handle. High value indicate slow processing.")]
        [DetailedMetric]
        public static IMetricObserver SyncDispatcherHandleTimeMicros = NoopMetricObserver.Instance;

        [ExponentialPowerHistogramMetric(LabelNames = ["sync_type"], Start = 10, Factor = 10, Count = 5)]
        [Description("Sync dispatcher time a downloaded response waits for a processing slot. High value indicates processing is the bottleneck.")]
        [DetailedMetric]
        public static IMetricObserver SyncDispatcherProcessingWaitTimeMicros = NoopMetricObserver.Instance;

        [GaugeMetric]
        [Description("Sync dispatcher requests being downloaded. Staying at the number of peers indicates the peers are the bottleneck.")]
        [DetailedMetric]
        [KeyIsLabel("sync_type")]
        public static ConcurrentDictionary<string, long> SyncDispatcherDownloadingRequests { get; } = new();
    }

    public struct SnapRangeResult(bool isStorage, AddRangeResult result) : IMetricLabels
    {
        public string[] Labels => [isStorage ? "true" : "false", result.ToString()];
    }
}
