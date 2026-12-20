// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Extensions;

namespace Nethermind.Db;

public class FlatDbConfig : IFlatDbConfig
{
    /// <summary>
    /// EIP-8252 REORG_RETENTION_WINDOW: 262144 blocks = 8192 epochs x 32 slots = 2^18 (~36.4 days at
    /// 12s slots). This is the retention horizon EIP-8252 chooses, not a hard cap on stall duration: it
    /// covers leak-driven non-finality up to ~79% initial offline stake (ln(2f/(1-f))=2); a larger offline
    /// share can take longer to recover and is expected to rely on external sync. Nethermind borrows the
    /// number as the default long-finality force-persist backstop depth: the deepest non-finality span the
    /// persisted-snapshot tier keeps reconstructable before forcing a persist to bound memory. The forced
    /// persist fires only past W + CompactSize, so a fold of at most CompactSize never advances the base past
    /// the window floor (head - W; see PersistenceManager) and every in-window post-state — including the last
    /// finalized block's, which a reorg may fork at — stays reconstructable. A wider bulk-imported base, which
    /// never held per-block states, is persisted whole. A positive MaxInMemorySnapshotBytes
    /// (byte pressure) can still shorten the window, and CompactSize=1 disables finalized folds. Under
    /// healthy finality state folds toward the finalized boundary as usual; this only bounds how deep the
    /// retained span may grow while finality is stuck.
    /// </summary>
    public const ulong ReorgRetentionWindow = 262_144;

    public bool Enabled { get; set; } = true;
    public FlatDbOnRepair OnRepair { get; set; } = FlatDbOnRepair.Resync;
    public bool HistoryEnabled { get; set; } = false;
    public HistoryRetentionMode HistoryRetention { get; set; } = HistoryRetentionMode.None;
    public ulong HistoryRetentionBlocks { get; set; } = 0;
    public ulong HistoryRetentionSinceBlock { get; set; } = 0;
    public ulong HistoryPruneIntervalBlocks { get; set; } = 1024;
    public int HistoryPrunePassBudgetSeconds { get; set; } = 5;
    public string? HistorySliceAddresses { get; set; }
    public bool HistoryVerifyEveryBlock { get; set; } = false;
    public int HistoryVerifySegments { get; set; } = 0;
    public long HistoryVerifyMaxRows { get; set; } = 0;
    public bool HistoryTransactionIndexEnabled { get; set; } = false;
    public int HistoryTransactionIndexTraceParallelism { get; set; } = 0;
    public int HistoryTransactionIndexDutyCyclePercent { get; set; } = 25;
    public ulong HistoryTransactionIndexRetrofitFromBlock { get; set; } = 0;
    public int HistoryTransactionIndexWorkers { get; set; } = 1;
    public bool HistoryTransactionIndexBulkFillEnabled { get; set; } = false;
    public int HistoryTransactionIndexBulkFillMaxGiB { get; set; } = 1024;
    public bool ArchiveProofServeEnabled { get; set; } = false;
    public bool ArchiveProofBuildEnabled { get; set; } = false;
    public int ArchiveProofFanOut { get; set; } = 8;
    public long ArchiveProofMaxScannedRows { get; set; } = 0;
    public int ArchiveProofCheckpointIntervalLog2 { get; set; } = 0;
    public bool ArchiveProofDiscardMismatchedLayout { get; set; } = false;
    public int ArchiveProofEpochLog2 { get; set; } = 0;
    public int ArchiveProofRecentEpochs { get; set; } = 0;
    public int ArchiveProofFineEpochs { get; set; } = 0;
    public bool ImportFromPruningTrieState { get; set; } = false;
    public bool DropPruningTrieState { get; set; } = false;
    public bool MigrateFromPruningTrieState { get; set; } = false;
    public int MigrationChunkNodes { get; set; } = 1000;
    public bool InlineCompaction { get; set; } = false;
    public bool RegenerateCompactionOffset { get; set; } = false;
    public bool VerifyWithTrie { get; set; } = false;
    public bool DeferStorageTrieCommit { get; set; } = true;
    public bool ApplyStorageWritesOnIdleThread { get; set; } = true;
    public FlatLayout Layout { get; set; } = FlatLayout.Auto;
    public bool? ElideStorageLeaves { get; set; }
    public bool? ElideStateLeaves { get; set; }
    public bool ConvertTrieLayout { get; set; }
    public bool SnapIngestLeaves { get; set; }
    public bool SnapIngestTrieNodes { get; set; }
    public bool SnapIngestSplitByAccount { get; set; }
    public int SnapIngestSplitOwnFileKiB { get; set; } = 256;
    public int SnapIngestSplitGroupFileKiB { get; set; } = 4096;
    public bool SnapIngestSplitStragglers { get; set; }
    public int SnapIngestSplitAccountRangeBits { get; set; }
    public ulong CompactSize { get; set; } = 32;
    public int MaxInFlightCompactJob { get; set; } = 32;
    public ulong MaxInMemorySnapshotBytes { get; set; } = 0;
    public ulong MaxReorgDepth { get; set; } = 256;
    public ulong MinReorgDepth { get; set; } = 128;
    public long PersistenceWriteBufferFloor { get; set; } = 16.MiB;
    public int TrieWarmerWorkerCount { get; set; } = -1;
    public bool EnableCarryForwardCache { get; set; } = true;
    public int CarryForwardSlotCapacity { get; set; } = 524288;
    public int WarmReadConcurrency { get; set; } = -1;
    public ulong BlockCacheSizeBudget { get; set; } = 1UL.GiB;
    public long CompactionOffset { get; set; } = -1;
    [Obsolete("The trie-node cache has been removed. This setting has no effect.")]
    public ulong TrieCacheMemoryBudget { get; set; } = 512UL.MiB;
    public ulong CompressedNodeRecordBufferMemoryBudget { get; set; } = 500UL.MiB;
    public bool EnableLongFinality { get; set; } = true;
    public ulong LongFinalityMaxReorgDepth { get; set; } = ReorgRetentionWindow;
    public int MaxInMemoryBaseSnapshotCount { get; set; } = 160;
    public long ArenaFileSizeBytes { get; set; } = 1.GiB;
    public long PersistedSnapshotDedicatedArenaThresholdBytes { get; set; } = 1.GiB;
    public long PersistedSnapshotArenaPageCacheBytes { get; set; } = 4.GiB;
    public bool PersistedSnapshotPunchHoleOnReclaim { get; set; } = true;
    public ulong PersistedSnapshotMaxCompactSize { get; set; } = 1024 * 1024;
    public bool ValidatePersistedSnapshot { get; set; } = false;
    public double PersistedSnapshotBloomBitsPerKey { get; set; } = 14.0;
    public double InMemorySnapshotBloomBitsPerKey { get; set; } = 14.0;
    public bool TrieNodeLogEnabled { get; set; } = false;
    public long TrieNodeLogStateBytes { get; set; } = 500.MiB;
    public long TrieNodeLogStorageBytes { get; set; } = 500.MiB;
    public int TrieNodeLogStateShardCount { get; set; } = 2;
    public int TrieNodeLogStorageShardCount { get; set; } = 2;
    public int TrieNodeLogMergeLag { get; set; } = 1;
    public bool TrieNodeLogDrainOnShutdown { get; set; } = false;
    public int TrieNodeLogMaxConcurrentMerges { get; set; } = 2;
    public int TrieNodeLogMergeBacklogMargin { get; set; } = 2;
    public int TrieNodeLogSecondLevelMergeLag { get; set; } = 1;
}
