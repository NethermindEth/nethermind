// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.ComponentModel;
using Nethermind.Blockchain.Historical;
using Nethermind.Config;

namespace Nethermind.History;

public interface IHistoryConfig : IConfig
{
    [ConfigItem(
        Description = "Pruning mode.",
        DefaultValue = "Disabled")]
    PruningModes Pruning { get; set; }

    [ConfigItem(
        Description = "The number of epochs to retain historical blocks and receipts when using 'Rolling' pruning mode. Must be at least the chain's minHistoryRetentionEpochs chainspec parameter, which is the default: 33024 on Mainnet, 14299 on Sepolia.",
        DefaultValue = "null")]
    uint? RetentionEpochs { get; set; }

    [ConfigItem(
        Description = "The number of epochs to retain block access lists (BALs). Must be at least the chain's minBalRetentionEpochs chainspec parameter. Defaults to that minimum, except on archive nodes (Pruning.Mode None) with history pruning disabled, which keep all BALs unless this is set. Set to 4294967295 to keep all BALs when history pruning is disabled.",
        DefaultValue = "null")]
    uint? BalRetentionEpochs { get; set; }

    // Set to 0 to prune every slot
    [ConfigItem(
        Description = "Number of epochs to wait between each history pruning.",
        DefaultValue = "8")]
    ulong PruningInterval { get; set; }

    [ConfigItem(
        Description = "Maximum time in seconds allowed for a single history pruning pass. Set to 0 to disable the timeout.",
        DefaultValue = "2")]
    uint PruningTimeoutSeconds { get; set; }

    [ConfigItem(
        Description = "Whether to run a store-wide compaction of the blocks database after pruning reclaims history up to the ancient bodies barrier, reclaiming stale RocksDB blob files that pruning alone leaves behind. Applies only to 'UseAncientBarriers' pruning and is ignored under 'Rolling', whose advancing cutoff would owe a new compaction on every pass. Expensive: heavy I/O that can take hours on a large database, so it runs once per barrier and again only after a raised barrier reclaims more history. It rewrites every retained body, and RocksDB deletes an old blob file only after all files that reference it are rewritten, so the compaction can temporarily need free disk space close to the size of the retained bodies. Only history reclaimed by this version or later arms it: a database whose pruning finished on an earlier version is not compacted. Most effective when history slices ('HistorySliceAddresses') retain scattered bodies across the pruned range, leaving partially-referenced blob files a plain compaction cannot reclaim; under a plain contiguous prune the reclamation is marginal.",
        DefaultValue = "false")]
    bool CompactBlocksOnPrune { get; set; }

    [ConfigItem(
        Description = "Whether to keep the blocks, receipts, and block access lists at or below the sync pivot in flat files, in the `history` directory of the database path, instead of RocksDB. Existing data is moved in the background. Once enabled, it cannot be disabled without a resync, as nothing moves the files back.",
        DefaultValue = "false")]
    bool FlatFiles { get; set; }

    [ConfigItem(
        Description = "The compression of data written to the flat files (see `FlatFiles`). `None` reads fastest but takes more disk space than RocksDB, which compresses with Snappy. A change applies to new data only, so set it before enabling the flat files to compress the whole history.",
        DefaultValue = "None")]
    HistoricalBlobCodec FlatFilesCompression { get; set; }

    // This member needs to be a method instead of a property
    // not to be picked up by the configuration handler
    bool Enabled() => Pruning != PruningModes.Disabled;
}

public enum PruningModes
{
    [Description("No history pruning.")]
    Disabled,

    [Description("Prune outside of rolling window.")]
    Rolling,

    [Description("Prune up to ancient barriers.")]
    UseAncientBarriers,
}
