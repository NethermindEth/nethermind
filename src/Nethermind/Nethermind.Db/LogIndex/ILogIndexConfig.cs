// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.TurboPForBindings;

namespace Nethermind.Db.LogIndex;

public interface ILogIndexConfig : IConfig
{
    [ConfigItem(
        Description = "Whether log index should be enabled.",
        DefaultValue = "false"
    )]
    public bool Enabled { get; set; }

    [ConfigItem(
        Description = "Log index is reset on startup if enabled.",
        DefaultValue = "false"
    )]
    public bool Reset { get; set; }

    [ConfigItem(
        Description = "Max allowed reorg depth for the index. Defaults to `Pruning.PruningBoundary` when not set.",
        DefaultValue = "null",
        HiddenFromDocs = true
    )]
    public ulong? MaxReorgDepth { get; set; }

    [ConfigItem(
        Description = "Maximum number of blocks with receipts to add to index per iteration.",
        DefaultValue = "256",
        HiddenFromDocs = true
    )]
    public int MaxBatchSize { get; set; }

    [ConfigItem(
        Description = "Maximum number of batches to queue for aggregation.",
        DefaultValue = "16",
        HiddenFromDocs = true
    )]
    public int MaxAggregationQueueSize { get; set; }

    [ConfigItem(
        Description = "Maximum number of aggregated batches to queue for inclusion to the index.",
        DefaultValue = "16",
        HiddenFromDocs = true
    )]
    public int MaxSavingQueueSize { get; set; }

    [ConfigItem(
        Description = "Maximum degree of parallelism for fetching receipts, per backfill direction. The forward and backward directions run at the same time until the forward direction reaches the head. Lower it to reduce the CPU load of the log index backfill, at the cost of a longer backfill. Minimum `1`.",
        DefaultValue = "Max(ProcessorCount / 4, 1)"
    )]
    public int MaxReceiptsParallelism { get; set; }

    [ConfigItem(
        Description = "Maximum degree of parallelism for aggregating batches, per backfill direction. The forward and backward directions run at the same time until the forward direction reaches the head. Lower it to reduce the CPU load of the log index backfill, at the cost of a longer backfill. Minimum `1`. Values above `MaxAggregationQueueSize` (default `16`) have no effect.",
        DefaultValue = "Max(ProcessorCount / 4, 1)"
    )]
    public int MaxAggregationParallelism { get; set; }

    [ConfigItem(
        Description = "Maximum degree of parallelism for compressing overgrown key values, shared by both backfill directions. Lower it to reduce the CPU load of the log index backfill, at the cost of a longer backfill. Minimum `1`.",
        DefaultValue = "Max(ProcessorCount / 4, 1)"
    )]
    public int MaxCompressionParallelism { get; set; }

    [ConfigItem(
        Description = "Minimum number of blocks under a single key to compress.",
        DefaultValue = "128",
        HiddenFromDocs = true
    )]
    public int CompressionDistance { get; set; }

    [ConfigItem(
        Description = "Number of newly added blocks after which to run DB compaction.",
        DefaultValue = "262144",
        HiddenFromDocs = true
    )]
    public int CompactionDistance { get; set; }

    [ConfigItem(
        Description = "Compression algorithm to use for block numbers.",
        DefaultValue = nameof(TurboPFor.p4nd1enc256v32) + " if supported, otherwise " + nameof(TurboPFor.p4nd1enc128v32),
        HiddenFromDocs = true
    )]
    string? CompressionAlgorithm { get; set; }

    [ConfigItem(
        Description = "Whether to show detailed stats in progress logs.",
        DefaultValue = "false",
        HiddenFromDocs = true
    )]
    bool DetailedLogs { get; set; }

    [ConfigItem(
        Description = "Whether a query over several addresses, or several topics at one position, reads the postings of all of them in one prepared multi-range scan.",
        DefaultValue = "false",
        HiddenFromDocs = true
    )]
    bool UseMultiScan { get; set; }

    [ConfigItem(
        Description = "Whether RocksDB reads the log index with io_uring on Linux. Other databases are not affected.",
        DefaultValue = "false",
        HiddenFromDocs = true
    )]
    bool UseIoUring { get; set; }
}
