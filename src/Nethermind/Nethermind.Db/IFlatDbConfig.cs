// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Config;

namespace Nethermind.Db;

public interface IFlatDbConfig : IConfig
{
    [ConfigItem(Description = "Block cache size budget", DefaultValue = "1073741824")]
    ulong BlockCacheSizeBudget { get; set; }

    [ConfigItem(Description = "Fixed compaction schedule offset in blocks. When 0 or greater, overrides the per-instance offset in the metadata DB, which is neither read nor updated. Only the value modulo CompactSize matters. -1 to use the stored offset, generating a random one when absent.", DefaultValue = "-1")]
    long CompactionOffset { get; set; }

    [ConfigItem(Description = "Number of blocks folded into the persisted base per RocksDB compaction step. 1 disables finality-driven folds: state then folds only at the force-persist backstop (LongFinalityMaxReorgDepth, or MaxReorgDepth without long finality) or under MaxInMemorySnapshotBytes, so the retained snapshot span and its disk use grow to that depth even while finality advances.", DefaultValue = "32")]
    ulong CompactSize { get; set; }

    [ConfigItem(Description = "Whether a fresh state sync uses the flat-state DB backend, and whether ImportFromPruningTrieState is honored. A node that already has a patricia-trie state DB keeps using it regardless of this setting; set to false to sync a fresh node on the patricia-trie backend instead.", DefaultValue = "true")]
    bool Enabled { get; set; }

    [ConfigItem(Description = "What happens after a RocksDB repair of the flat DB. Resync wipes flat columns (headers, bodies, and receipts are kept) and re-enters state sync. Ignore keeps the repaired DB (escape hatch; may diverge). Ignore acknowledges the repair on the first start, so switching to Resync afterwards has no effect; a resync then requires wiping the flat DB directory. Resync refills state only through snap/state sync (Sync.FastSync with peers that serve it); a node that cannot state-sync, e.g. an archive synced from genesis, is left without state for its head, so set Ignore there or plan a resync from scratch. The flatHistory DB is not wiped: with HistoryEnabled and a windowed HistoryRetention (Rolling or SinceBlock), the resync fails to finish when its pivot falls inside the already-captured history window, so wipe the flatHistory directory too.", DefaultValue = "Resync")]
    FlatDbOnRepair OnRepair { get; set; }

    [ConfigItem(Description = "Capture finalized per-block account/storage changesets into the history columns for archival queries. Off by default; when off the persist path does no extra work.", DefaultValue = "false")]
    bool HistoryEnabled { get; set; }

    [ConfigItem(Description = "How flat history is retained. 'None' keeps it unbounded from genesis or the pivot and never prunes it. 'Rolling' keeps a bounded window of the most recent HistoryRetentionBlocks blocks and reclaims below it. 'SinceBlock' keeps everything from HistoryRetentionSinceBlock onward forever and captures nothing below it. Both bounded modes select the windowed row format and so require a database that has never captured history unwindowed.", DefaultValue = "None")]
    HistoryRetentionMode HistoryRetention { get; set; }

    [ConfigItem(Description = "Size of the rolling flat-history window, in blocks below the watermark. Required when HistoryRetention is 'Rolling' and rejected otherwise.", DefaultValue = "0")]
    ulong HistoryRetentionBlocks { get; set; }

    [ConfigItem(Description = "First block of flat history to keep when HistoryRetention is 'SinceBlock'. History below it is never captured and reads there fail closed; from it onward nothing is ever pruned. Required in that mode and rejected otherwise.", DefaultValue = "0")]
    ulong HistoryRetentionSinceBlock { get; set; }

    [ConfigItem(Description = "How many blocks the watermark must advance before an idle history window pruner wakes and re-evaluates the floor. A pruner still owing sweep work paces itself on its pass budget instead. Only consulted when HistoryRetention is 'Rolling'.", DefaultValue = "1024")]
    ulong HistoryPruneIntervalBlocks { get; set; }

    [ConfigItem(Description = "Per-pass wall-clock budget, in seconds, for the history window pruner's incremental scan-and-delete. A pass yields at the budget and resumes from its persisted cursor on the next pass rather than running unbounded. Must exceed the longest historical query the node serves: deletes wait for in-flight historical reads, and a read that outlives every pass blocks reclamation until it finishes.", DefaultValue = "5")]
    int HistoryPrunePassBudgetSeconds { get; set; }

    [ConfigItem(Description = "A comma-separated list of contract addresses to retain unbounded (or far deeper than HistoryRetentionBlocks) flat history for, independent of the general rolling window. Needs the windowed row format (HistoryRetention Rolling or SinceBlock); under SinceBlock only the body and receipt retention described here applies, since flat history there is never pruned. Static allow-list only - an address is never added or removed except by editing this config and restarting. Both the receipts and the whole block body are retained for every block one of these addresses appears in, so those heights keep their transactions queryable and not just their logs. The cost is body disk: a contract busy enough to match most blocks means most of those bodies are kept, and history pruning stops reclaiming body space over that range. An entry with a retention suffix keeps bodies and receipts only while a height is within that many blocks of the head; a cleanup cursor reclaims them after they fall out. An entry without a retention suffix retains forever and pins the whole clears column and the per-block markers (~40 bytes per block the window never reclaims). Answering below a previously pruned boundary requires History.Pruning to stay enabled: the pruner is what validates, at startup, from which depth each slice's logs are provably retained, and without it those reads fail closed.", DefaultValue = "null")]
    string? HistorySliceAddresses { get; set; }

    [ConfigItem(Description = "Rebuild the state root from flat history rows at every covered block and compare against this node's own headers, once, in the background. Unwindowed archives only. Memory is bounded by FlatDb.HistoryVerifyMaxRows per worker, not by state size.", DefaultValue = "false")]
    bool HistoryVerifyEveryBlock { get; set; }

    [ConfigItem(Description = "Concurrent workers of the every-block history verification; the key keeps the name it shipped under, the value is a worker count. Each worker replays one trie subtree at a time from its own contiguous rows, so workers share nothing but the read-only columns; the count changes memory and wall clock, never the result. 0 sizes it from the machine: the processor count minus two cores kept for block processing, capped so the walk takes at most half of the memory and never more than the headroom free when it starts.", DefaultValue = "0")]
    int HistoryVerifySegments { get; set; }

    [ConfigItem(Description = "History rows one verification worker holds in memory for the subtree it is replaying. A subtree with more rows is split into its children and a single key with more rows is streamed, so any value works on any archive; larger values mean fewer, bigger subtrees. Sized so that one mainnet depth-2 account subtree fits without splitting; each worker holds about 400 bytes per row plus its replayed trie. 0 uses the built-in default of 5 million.", DefaultValue = "0")]
    long HistoryVerifyMaxRows { get; set; }

    [ConfigItem(Description = "Index, per transaction, what each transaction of a block wrote, so that a trace of one transaction resolves the state before it instead of replaying the transactions ahead of it. Captured inline while syncing, when the node executes each block anyway, and re-executed in the background behind the history watermark at the tip and for the retrofit; never on the tip's processing path. Pre-Amsterdam only: BAL-enabled blocks are neither indexed nor seeded. Kept in its own column. Off by default; a node that leaves it off pays nothing.", DefaultValue = "false")]
    bool HistoryTransactionIndexEnabled { get; set; }

    [ConfigItem(Description = "Deprecated. Use `JsonRpc.TraceBlockParallelism` instead. `0`, the default, leaves the node-wide parallel block trace budget to `JsonRpc.TraceBlockParallelism`. Any other value sizes that budget in its place, clamped to 1-16.", DefaultValue = "0", HiddenFromDocs = true)]
    int HistoryTransactionIndexTraceParallelism { get; set; }

    [ConfigItem(Description = "Share of its wall clock the transaction index builder may spend working; it sleeps out the rest so that re-executing blocks stays invisible to the RPC the node is serving. 100 lets it run flat out.", DefaultValue = "25")]
    int HistoryTransactionIndexDutyCyclePercent { get; set; }

    [ConfigItem(Description = "Once the transaction index has caught up with the tip, also index backwards down to this block, so an archive that already exists gains coverage without a resync. 0 indexes forward from the moment the index is turned on and nothing older; 1 covers the whole chain, since genesis carries no transactions. Never goes below the flat-history floor.", DefaultValue = "0")]
    ulong HistoryTransactionIndexRetrofitFromBlock { get; set; }

    [ConfigItem(Description = "Threads re-executing blocks for the backwards retrofit of the transaction index, each on its own block range with its own processing environment. The tip is always followed by one thread regardless. 1 runs the retrofit on that same thread. Each worker holds the state its current 128-block chunk wrote, a few hundred thousand entries on mainnet, so the count is a memory knob as well as a throughput one.", DefaultValue = "1")]
    int HistoryTransactionIndexWorkers { get; set; }

    [ConfigItem(Description = "Experimental mainnet v2 archive retrofit using one isolated disk-backed replay state. Replaces retrofit workers, not tip following. Requires a nonzero HistoryTransactionIndexRetrofitFromBlock; coverage joins only after the ascending range completes.", DefaultValue = "false")]
    bool HistoryTransactionIndexBulkFillEnabled { get; set; }

    [ConfigItem(Description = "Maximum scratch database size in GiB for bulk transaction-index replay. Reaching the limit pauses replay without dropping its checkpoint.", DefaultValue = "1024")]
    int HistoryTransactionIndexBulkFillMaxGiB { get; set; }

    [ConfigItem(Description = "Serve eth_getProof at heights below the flat state boundary from the archive commitment columns. Requires an unwindowed (v2) flat history whose commitments cover the height; off by default.", DefaultValue = "false")]
    bool ArchiveProofServeEnabled { get; set; }

    [ConfigItem(Description = "Emit the archive proof commitments: from the tip as blocks are captured, and, with FlatDb.HistoryVerifyEveryBlock, along the every-block walk that retrofits an already-synced archive. A node syncing from genesis needs only the tip capture.", DefaultValue = "false")]
    bool ArchiveProofBuildEnabled { get; set; }

    [ConfigItem(Description = "Concurrent child resolutions inside a single historical proof. Each of a node's 16 children is an independent read, so this is the per-request fan-out; 0 uses the processor count. The number of concurrent proofs is capped by the JSON-RPC module pool, not here.", DefaultValue = "8")]
    int ArchiveProofFanOut { get; set; }

    [ConfigItem(Description = "History rows one historical proof may read before it is refused. A proof that has to scan beyond this is resolving from raw history rather than from commitments, which means the commitment column does not really cover that height. 0 uses the built-in ceiling of 250000 rows.", DefaultValue = "0")]
    long ArchiveProofMaxScannedRows { get; set; }

    [ConfigItem(Description = "Checkpoint interval for the archive proof commitments, as a power of two blocks, the same at every trie depth. Smaller means faster cold proofs and more disk. Accepted range 6..12. Changing it invalidates commitments already built. 0 uses the built-in default of 2^9.", DefaultValue = "0")]
    int ArchiveProofCheckpointIntervalLog2 { get; set; }

    [ConfigItem(Description = "Delete the archive proof commitment columns and rebuild them when they were written under a different layout than this node is configured for (another checkpoint interval, or an older release). Off refuses to build and keeps the rows; on discards rows nothing can read any more. Nothing is deleted while the layout matches, so it is harmless to leave on.", DefaultValue = "false")]
    bool ArchiveProofDiscardMismatchedLayout { get; set; }

    [ConfigItem(Description = "Epoch of the archive proof commitment rows, as a power of two blocks. Rows are keyed by epoch so a whole epoch can be dropped in one range delete; every epoch starts with a snapshot of the account tiers and the storage roots. Must be at least the checkpoint interval; 0 uses 19 (about 2.5 months of blocks). Changing it invalidates commitments already built.", DefaultValue = "0")]
    int ArchiveProofEpochLog2 { get; set; }

    [ConfigItem(Description = "Number of most recent commitment epochs to keep. Older epochs are deleted and historical proofs below them are refused; 0 keeps every epoch (a full archive).", DefaultValue = "0")]
    int ArchiveProofRecentEpochs { get; set; }

    [ConfigItem(Description = "Number of most recent commitment epochs to keep the per-block rows for. Older epochs keep only their checkpoint rows: proofs there are still served and still verified, rebuilt from the window rows, which costs about a second instead of a hundred milliseconds and is most of the column's size. 0 keeps the per-block rows for every epoch.", DefaultValue = "0")]
    int ArchiveProofFineEpochs { get; set; }

    [ConfigItem(Description = "Import from pruning trie state db. When enabled, the node runs the import and exits instead of starting, as with the `import-flat-db` command, and fails if there is nothing to import. Remove the setting once the import has finished.", DefaultValue = "false")]
    bool ImportFromPruningTrieState { get; set; }

    [ConfigItem(Description = "Delete the patricia-trie state DB on start once the flat DB owns the state, reclaiming its disk space. The kept trie is what a switch back to the patricia backend restarts from, replaying from the conversion block, so this is irreversible: switching back afterwards requires a resync.", DefaultValue = "false")]
    bool DropPruningTrieState { get; set; }

    [ConfigItem(Description = "Migrate an existing pruning trie state DB to the flat DB while the node runs: the node switches to flat at once, serving what is not copied yet from the trie DB, which it keeps until the copy completes. Supported by the Flat and FlatInTrie layouts. Once started, the migration continues on every restart until it completes, whether or not this is still set.", DefaultValue = "false")]
    bool MigrateFromPruningTrieState { get; set; }

    [ConfigItem(Description = "Number of trie nodes the online migration from the pruning trie state copies per write, between which block processing takes over.", DefaultValue = "1000")]
    int MigrationChunkNodes { get; set; }

    [ConfigItem(Description = "Inline compaction", DefaultValue = "false")]
    bool InlineCompaction { get; set; }

    [ConfigItem(Description = "Flat db layout. `Auto` keeps the layout of an existing flat DB, and creates a new one as `FlatInTrie` below 16 GB of memory available to .NET (75% of a container's memory limit) and as `Flat` otherwise.", DefaultValue = "Auto")]
    FlatLayout Layout { get; set; }

    /// <summary>Omit storage leaves by default for new Flat databases. Existing databases retain their layout unless conversion is enabled.</summary>
    [ConfigItem(Description = "Leave storage trie leaves out of the trie columns of a new `Flat` layout DB and rebuild each from the flat slot under its path on read. The default (null) enables this for new Flat DBs. Existing DBs keep their layout unless ConvertTrieLayout is enabled. Older clients reject DBs that use this format.", DefaultValue = "null")]
    bool? ElideStorageLeaves { get; set; }

    /// <summary>Use state leaf stubs by default for new Flat databases. Existing databases retain their layout unless conversion is enabled.</summary>
    [ConfigItem(Description = "Store state trie leaves of a new `Flat` layout DB as a 13-byte stub holding the account hash bytes the flat account key lacks, and rebuild each leaf from its flat account on read. The default (null) enables this for new Flat DBs. Existing DBs keep their layout unless ConvertTrieLayout is enabled. Older clients reject DBs that use this format.", DefaultValue = "null")]
    bool? ElideStateLeaves { get; set; }

    /// <summary>Convert an existing database to the configured leaf layout at startup. Disabled by default.</summary>
    [ConfigItem(Description = "At startup, rewrite the trie columns of an existing `Flat` layout DB to the configured ElideStorageLeaves and ElideStateLeaves when they elide more than the DB does. The pass deletes storage leaves, replaces state leaves with stubs, compacts the changed columns and records the new layout before block processing and JSON-RPC start; on mainnet it saves about 115 GB and takes about 20 minutes. It needs the trie node log off and no state migration running.", DefaultValue = "false")]
    bool ConvertTrieLayout { get; set; }

    [ConfigItem(Description = "During the snap sync state ranges, write flat accounts and storage slots to sorted SST files and ingest them into the `Flat` layout DB, bypassing the memtable, the write queue and most compaction.", DefaultValue = "false")]
    bool SnapIngestLeaves { get; set; }

    [ConfigItem(Description = "During the snap sync state ranges, write the `StateNodes` and `StorageNodes` trie nodes of the `Flat` layout DB to sorted SST files and ingest them, as SnapIngestLeaves does for the flat leaves.", DefaultValue = "false")]
    bool SnapIngestTrieNodes { get; set; }

    [ConfigItem(Description = "With SnapIngestLeaves or SnapIngestTrieNodes, cut each SST file of `Storage` and `StorageNodes` at account boundaries, so files of later batches do not overlap it and RocksDB places more of them below level 0.", DefaultValue = "false")]
    bool SnapIngestSplitByAccount { get; set; }

    [ConfigItem(Description = "With SnapIngestSplitByAccount, the KiB of one account's writes in a batch from which they get an SST file of their own.", DefaultValue = "256", HiddenFromDocs = true)]
    int SnapIngestSplitOwnFileKiB { get; set; }

    [ConfigItem(Description = "With SnapIngestSplitByAccount, the KiB after which a run of smaller accounts is cut into another SST file.", DefaultValue = "4096", HiddenFromDocs = true)]
    int SnapIngestSplitGroupFileKiB { get; set; }

    [ConfigItem(Description = "With SnapIngestLeaves or SnapIngestTrieNodes, cut each SST file at the highest key its bucket ingested before, so keys written behind it, such as trie node parents written after their children, do not widen the file over earlier files.", DefaultValue = "false", HiddenFromDocs = true)]
    bool SnapIngestSplitStragglers { get; set; }

    [ConfigItem(Description = "With SnapIngestLeaves or SnapIngestTrieNodes, cut each SST file of `Storage` and `StorageNodes` where the leading this many bits of the account hash change, so a batch makes one file per account range it writes to; 0 for off. Overrides SnapIngestSplitByAccount.", DefaultValue = "0", HiddenFromDocs = true)]
    int SnapIngestSplitAccountRangeBits { get; set; }

    [ConfigItem(Description = "Max in flight compact job", DefaultValue = "32")]
    int MaxInFlightCompactJob { get; set; }

    [ConfigItem(Description = "Max reorg depth — the force-persist backstop used when EnableLongFinality is off: once the in-memory depth exceeds it while finality is stalled, persistence is forced to bound memory.", DefaultValue = "256")]
    ulong MaxReorgDepth { get; set; }

    [ConfigItem(Description = "Byte budget for the in-memory snapshot window. When positive and the estimated in-memory snapshot bytes exceed it, conversion to the persisted-snapshot tier is attempted and persistence is forced even when finality stalls, always leaving at least MinReorgDepth blocks above the persisted base — bounding memory by size rather than block count, so heavy blocks shrink the retained window instead of exhausting memory. Only in-memory snapshots are flushed for byte pressure, so with EnableLongFinality the persisted-snapshot tier is kept and the in-memory window does not shrink below MaxInMemoryBaseSnapshotCount blocks once that tier holds the oldest state. 0 disables.", DefaultValue = "0")]
    ulong MaxInMemorySnapshotBytes { get; set; }

    [ConfigItem(Description = "Minimum reorg depth", DefaultValue = "128")]
    ulong MinReorgDepth { get; set; }

    [ConfigItem(Description = "Lower bound, in bytes, for the RocksDB write buffer (memtable) size of the flat-state columns. The per-batch adjuster never shrinks a column's memtable below this value. Raising it lets frequent small persistence batches (small CompactSize) coalesce and deduplicate in the memtable instead of churning L0, decoupling write amplification from CompactSize.", DefaultValue = "16777216")]
    long PersistenceWriteBufferFloor { get; set; }

    [ConfigItem(Description = "Regenerate the per-instance compaction offset on startup instead of loading from metadata DB. Use when restoring one backup to multiple instances. Flag is sticky across restarts — toggle off after first restart.", DefaultValue = "false")]
    bool RegenerateCompactionOffset { get; set; }

    [ConfigItem(Description = "Obsolete trie cache memory target, in bytes. The trie-node cache has been removed, so this setting has no effect.", DefaultValue = "536870912", HiddenFromDocs = true)]
    [Obsolete("The trie-node cache has been removed. This setting has no effect.")]
    ulong TrieCacheMemoryBudget { get; set; }

    [ConfigItem(Description = "Memory budget, in bytes, for the compacted generations of the trie node buffer; the oldest are freed beyond it. 0 disables compaction, freeing dropped generations at once; it is also disabled while TrieNodeLogEnabled is set. It also sizes the buffer's storage root index.", DefaultValue = "524288000")]
    ulong CompressedNodeRecordBufferMemoryBudget { get; set; }

    [ConfigItem(Description = "Trie warmer worker count (-1 for the larger of 3/4 of the processor count and 1.5 per processor up to 12, 0 to disable)", DefaultValue = "-1")]
    int TrieWarmerWorkerCount { get; set; }

    [ConfigItem(Description = "Cache flat account and slot reads across heads in the persistence layer, so a new head does not re-read the working set from the database. `false` reads every persistence miss from the database.", DefaultValue = "true")]
    bool EnableCarryForwardCache { get; set; }

    [ConfigItem(Description = "Slots the carry-forward cache's slot table holds, rounded up to a power of two; each takes 128 bytes. A read-heavy RPC node whose calls touch many slots, such as DEX quoting, gains from a larger table.", DefaultValue = "524288")]
    int CarryForwardSlotCapacity { get; set; }

    [ConfigItem(Description = "Verify with trie", DefaultValue = "false")]
    bool VerifyWithTrie { get; set; }

    [ConfigItem(Description = "Publish the storage trie roots when the block commits, after it is reported valid, as the state trie already does; their nodes are written as each write batch completes either way. `false` publishes each storage trie's root before the block is reported valid.", DefaultValue = "true")]
    bool DeferStorageTrieCommit { get; set; }

    [ConfigItem(Description = "Apply committed storage writes to the storage tries on an idle-priority thread during execution. Ignored with VerifyWithTrie.", DefaultValue = "true")]
    bool ApplyStorageWritesOnIdleThread { get; set; }

    [ConfigItem(Description = "Enable long finality support with persisted snapshots", DefaultValue = "true")]
    bool EnableLongFinality { get; set; }

    [ConfigItem(Description = "Force-persist backstop used when EnableLongFinality is on, in place of MaxReorgDepth. The persisted-snapshot tier serves deep reorgs down to this depth, so this is much larger than the non-long-finality backstop. The default is the EIP-8252 REORG_RETENTION_WINDOW of 262144 blocks on every chain (on Ethereum mainnet 8192 epochs x 32 slots = 2^18, ~36.4 days at 12s slots; chains with other slot times or epoch sizes get a different span): the retention horizon EIP-8252 chooses, covering leak-driven non-finality up to ~79% initial offline stake, not a hard cap on stall duration. During a finality stall the node keeps post-state reconstructable back toward where finality was lost, up to this many blocks, without sync; under healthy finality state still folds toward the finalized boundary, so this only bounds how deep the retained span grows while finality is stuck. The forced persist fires only past this depth plus CompactSize, so a fold of at most CompactSize never advances the base past the window floor (head - this depth) and every in-window post-state — including the last finalized block's, which a reorg may fork at — stays reconstructable; a wider bulk-imported base, which never held per-block states, is persisted whole. A positive MaxInMemorySnapshotBytes (byte pressure) can still shorten the window, and CompactSize=1 disables finalized folds. Operators may override it; EnableLongFinality=false drops to the smaller in-memory MaxReorgDepth backstop and opts out of EIP-8252 retention. Only the flat-state store honours this window; nodes still on the legacy patricia-trie pruning store keep the configurable Pruning.PruningBoundary (default 64, floored at a 64-block minimum and raised well above it by many shipped configs, e.g. 256 or 4096) and gain nothing from this setting.", DefaultValue = "262144")]
    ulong LongFinalityMaxReorgDepth { get; set; }

    [ConfigItem(Description = "Maximum number of in-memory base snapshots before conversion to the persisted-snapshot tier kicks in. Counted as `SnapshotCount` of the in-memory repository, not a block-distance depth. Sized as a ~128 target plus one CompactSize of headroom, since a bulk (CompactSize-wide) conversion drops the in-memory count by up to CompactSize at a boundary — so the tier still retains ~128 base snapshots after each conversion.", DefaultValue = "160")]
    int MaxInMemoryBaseSnapshotCount { get; set; }

    [ConfigItem(Description = "Maximum size in bytes for a single arena file before a new one is started.", DefaultValue = "1073741824")]
    long ArenaFileSizeBytes { get; set; }

    [ConfigItem(Description = "Estimated-size threshold (bytes) at or above which a persisted-snapshot arena write goes to its own dedicated file instead of being packed into a shared arena.", DefaultValue = "1073741824")]
    long PersistedSnapshotDedicatedArenaThresholdBytes { get; set; }

    [ConfigItem(Description = "Page-cache budget (bytes) for the persisted-snapshot arena. Backs the PageResidencyTracker that drives madvise(DONTNEED) eviction on mmap'd arena files. 0 disables the tracker.", DefaultValue = "4294967296")]
    long PersistedSnapshotArenaPageCacheBytes { get; set; }

    [ConfigItem(Description = "When reclaiming dead persisted-snapshot arena ranges — metadata reservation cleanup and blob-file frontier reset — call fallocate(FALLOC_FL_PUNCH_HOLE) to free the underlying disk blocks. Linux-only; automatically and permanently disabled per arena pool if the filesystem reports the operation unsupported. Set false to skip hole-punching entirely (the page-cache posix_fadvise still runs).", DefaultValue = "true")]
    bool PersistedSnapshotPunchHoleOnReclaim { get; set; }

    [ConfigItem(Description = "Max persisted snapshot compaction size (hierarchical compaction ceiling for persisted layer), in blocks", DefaultValue = "1048576")]
    ulong PersistedSnapshotMaxCompactSize { get; set; }

    [ConfigItem(Description = "Validate persisted snapshots against in-memory snapshots after conversion (debug/diagnostic only)", DefaultValue = "false")]
    bool ValidatePersistedSnapshot { get; set; }

    [ConfigItem(Description = "Bits per key for the per-snapshot in-memory bloom filter. One unified filter covers address/slot/self-destruct keys plus state-trie and storage-trie node paths. Higher = lower false-positive rate but more RAM. 0 disables the filter (lookups behave as full sweeps).", DefaultValue = "14")]
    double PersistedSnapshotBloomBitsPerKey { get; set; }

    /// <summary>Gets or sets the bits per storage key in the in-memory snapshot filter used by read-only execution.</summary>
    /// <remarks>Defaults to 14 bits per key. Set to 0 to disable the filter. Block processing does not use it.</remarks>
    [ConfigItem(Description = "Bits per key for the negative filter over the slots written by the in-memory snapshots. It is built once per read-only snapshot bundle, on the first slot read of read-only execution (eth_call, eth_estimateGas, eth_createAccessList, eth_simulateV1, eth_getProof, debug and trace calls, Flashbots block validation, receipt regeneration and the transaction changeset index), and lets those reads skip the per-snapshot lookups for a slot no in-memory snapshot wrote. Block processing never uses it. Higher = lower false-positive rate but more RAM. 0 disables the filter.", DefaultValue = "14")]
    double InMemorySnapshotBloomBitsPerKey { get; set; }

    [ConfigItem(Description = "Persistent dedicated reader threads used to resolve hinted BAL read sets into the pre-block cache. -1 for 4x logical processor count capped at 64. Values below 1 are clamped to 1. Use --Blocks.ParallelExecutionBatchRead=false to disable BAL warming entirely.", DefaultValue = "-1")]
    int WarmReadConcurrency { get; set; }

    [ConfigItem(Description = "Write trie nodes (StateTopNodes, StateNodes and StorageNodes; FallbackNodes stays direct) through an append-only trie node log (with an in-memory index) that is merged into RocksDB one generation at a time, so nodes rewritten within a generation are written to RocksDB once. Experimental: a self-destruct only removes the storage trie nodes already in RocksDB, nodes still in the log are left as unreachable orphans.", DefaultValue = "false")]
    bool TrieNodeLogEnabled { get; set; }

    [ConfigItem(Description = "Byte budget of the state partition of the trie node log (StateTopNodes and StateNodes), split evenly over its shards: each shard's generation, i.e. its deduplication window before it is merged into RocksDB, is this divided by the partition's shard count. Each live generation also keeps an in-memory index of 1/64 of its size (1/32 for the storage partition).", DefaultValue = "524288000")]
    long TrieNodeLogStateBytes { get; set; }

    [ConfigItem(Description = "Byte budget of the storage partition of the trie node log (StorageNodes), split evenly over its shards like TrieNodeLogStateBytes.", DefaultValue = "524288000")]
    long TrieNodeLogStorageBytes { get; set; }

    [ConfigItem(Description = "Number of shards of the state partition of the trie node log, a power of two. Nodes are sharded by the first byte of their column key (the first path nibbles for state nodes, the first byte of the address hash for storage nodes); shards are appended to and merged in parallel.", DefaultValue = "2")]
    int TrieNodeLogStateShardCount { get; set; }

    [ConfigItem(Description = "Number of shards of the storage partition of the trie node log, a power of two.", DefaultValue = "2")]
    int TrieNodeLogStorageShardCount { get; set; }

    [ConfigItem(Description = "Maximum number of trie node log generation merges (across all shards) running at the same time; each merge is one RocksDB write batch.", DefaultValue = "2")]
    int TrieNodeLogMaxConcurrentMerges { get; set; }

    [ConfigItem(Description = "Sealed trie node log generations a shard may accumulate beyond TrieNodeLogMergeLag before starting a new generation waits for a merge to finish, which stalls persistence until the merges catch up.", DefaultValue = "2")]
    int TrieNodeLogMergeBacklogMargin { get; set; }

    [ConfigItem(Description = "Merge the whole trie node log into RocksDB at shutdown. The log otherwise persists across restarts, keeping its deduplication window; mainly for debugging.", DefaultValue = "false")]
    bool TrieNodeLogDrainOnShutdown { get; set; }

    [ConfigItem(Description = "Number of sealed trie node log generations kept unmerged behind the newest one. A generation is merged into RocksDB only once this many newer generations are sealed, and keys rewritten in those are skipped, so the effective deduplication window is (1 + this) generations at the cost of that many extra generation files and in-memory indexes.", DefaultValue = "1")]
    int TrieNodeLogMergeLag { get; set; }

    [ConfigItem(Description = "TrieNodeLogMergeLag of the second-level trie node log, or -1 to disable it. Each merged trie node log generation is copied, deduplicated, into the second-level log instead of RocksDB; it has the same size and backlog settings as the first, an in-memory index of 1/16 of its size for both partitions, and merges its own generations into RocksDB once this many newer ones are sealed. The surviving nodes are less likely to be rewritten, and the log's index answers their reads faster than RocksDB.", DefaultValue = "1")]
    int TrieNodeLogSecondLevelMergeLag { get; set; }
}
