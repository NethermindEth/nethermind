// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using System.ComponentModel;

namespace Nethermind.Api;

public interface IInitConfig : IConfig
{
    [ConfigItem(Description = "Whether to enable the in-app wallet/keystore.", DefaultValue = "false")]
    bool EnableUnsecuredDevWallet { get; set; }

    [ConfigItem(Description = "Whether to create session-only accounts and delete them on shutdown.", DefaultValue = "false")]
    bool KeepDevWalletInMemory { get; set; }

    [ConfigItem(Description = "Whether to enable WebSocket service for the default JSON-RPC port on startup.", DefaultValue = "true")]
    bool WebSocketsEnabled { get; set; }

    [ConfigItem(Description = "Whether to enable the node discovery. If disabled, Nethermind doesn't look for other nodes beyond the bootnodes specified.", DefaultValue = "true")]
    bool DiscoveryEnabled { get; set; }

    [ConfigItem(Description = "Whether to download/process new blocks.", DefaultValue = "true")]
    bool ProcessingEnabled { get; set; }

    [ConfigItem(Description = "Whether to start the peer manager. If disabled, Nethermind doesn't initiate connections to any peers, including static and trusted nodes, `Network.StaticPeers`, and peers added via `admin_addPeer`, and doesn't persist peers to the peer database.", DefaultValue = "true")]
    bool PeerManagerEnabled { get; set; }

    [ConfigItem(Description = "The path to the chain spec file.", DefaultValue = "chainspec/foundation.json", IsSensitiveWhenMasked = true)]
    string ChainSpecPath { get; set; }

    [ConfigItem(Description = "The base path for all Nethermind databases.", DefaultValue = "db", IsSensitiveWhenMasked = true)]
    string BaseDbPath { get; set; }

    [ConfigItem(Description = "The path to KZG trusted setup file.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? KzgSetupPath { get; set; }

    [ConfigItem(Description = "The hash of the genesis block. If not specified, the genesis block validity is not checked which is useful in the case of ad hoc test/private networks.", DefaultValue = "null")]
    string? GenesisHash { get; set; }

    [ConfigItem(Description = "The network id. If not specified, taken from the chain spec file.", DefaultValue = "null", HiddenFromDocs = true)]
    ulong? NetworkId { get; set; }

    [ConfigItem(Description = "The path to the static nodes file.", DefaultValue = "static-nodes.json", IsSensitiveWhenMasked = true)]
    string StaticNodesPath { get; set; }

    [ConfigItem(Description = "The path to the trusted nodes file.", DefaultValue = "trusted-nodes.json", IsSensitiveWhenMasked = true)]
    string TrustedNodesPath { get; set; }

    [ConfigItem(Description = "The name of the log file.", DefaultValue = "log.txt", IsSensitiveWhenMasked = true)]
    string LogFileName { get; set; }

    [ConfigItem(Description = "The path to the Nethermind logs directory.", DefaultValue = "logs", IsSensitiveWhenMasked = true)]
    string LogDirectory { get; set; }

    [ConfigItem(Description = "The logs format as `LogPath:LogLevel;*`", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? LogRules { get; set; }

    [ConfigItem(Description = "Whether to mask :hide fields in interpolated logs and marked configuration values in startup diagnostics.", DefaultValue = "false")]
    bool MaskSensitiveData { get; set; }

    [ConfigItem(Description = "Whether to mask IP addresses, enode URLs and ENR records in logs. Loopback and unspecified addresses are not masked.", DefaultValue = "false")]
    bool MaskIpsInLogs { get; set; }

    [ConfigItem(Description = "The diagnostic mode.", DefaultValue = "None")]
    DiagnosticMode DiagnosticMode { get; set; }

    [ConfigItem(Description = "Auto-dump on bad blocks for diagnostics.", DefaultValue = nameof(DumpOptions.Default))]
    DumpOptions AutoDump { get; set; }

    [ConfigItem(Description = $"The URL of the remote node used as a database source when `{nameof(DiagnosticMode)}` is set to `RpcDb`.", DefaultValue = "", IsSensitive = true)]
    string RpcDbUrl { get; set; }

    [Obsolete("Has no effect. Set Db.SharedBlockCacheSize to set the database cache size.")]
    [ConfigItem(Description = "Deprecated. Has no effect. Use `Db.SharedBlockCacheSize` to set the database cache size.", DefaultValue = "null", HiddenFromDocs = true)]
    ulong? MemoryHint { get; set; }

    [ConfigItem(
        Description = "The Keccak cache bucket index width. Each bucket is 128 bytes, so 16 to 26 bits allocate 8 MiB to 8 GiB. The default is 19 bits (64 MiB). The compact host switch uses 15 bits (4 MiB) and takes precedence.",
        DefaultValue = "null")]
    int? KeccakCacheBits
    {
        get => null;
        set { }
    }

    [ConfigItem(Description = "The maximum number of bad blocks observed on the network that will be stored on disk.", DefaultValue = "100")]
    long? BadBlocksStored { get; set; }

    [ConfigItem(Description = "The path to the Nethermind data directory. The `--data-dir` command line option takes precedence. Defaults to the `nethermind` directory in the per-user data directory of the OS, or to the executable directory if it already holds a database or keystore, or if the default cannot be created and the database, keystore, and logs do not depend on it.", DefaultValue = "null", IsSensitiveWhenMasked = true)]
    string? DataDir { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Disable garbage collector on newPayload", DefaultValue = "true", HiddenFromDocs = true)]
    bool DisableGcOnNewPayload { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Disable setting malloc options. Set to true if using different memory allocator or manually setting malloc opts.", DefaultValue = "false", HiddenFromDocs = true)]
    bool DisableMallocOpts { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Key scheme for state db. Only effect new db.", DefaultValue = "Current", HiddenFromDocs = true)]
    INodeStorage.KeyScheme StateDbKeyScheme { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Exit when block number is reached. Useful for scripting and testing.", DefaultValue = "null", HiddenFromDocs = true)]
    ulong? ExitOnBlockNumber { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Exit when invalid block is triggered. Useful for scripting and testing.", DefaultValue = "false", HiddenFromDocs = true)]
    bool ExitOnInvalidBlock { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Specify concurrency limit for background task.", DefaultValue = "2", HiddenFromDocs = true)]
    int BackgroundTaskConcurrency { get; set; }

    [ConfigItem(Description = "[TECHNICAL] Maximum queued background tasks. Must be at least 7680 when networking is enabled.", DefaultValue = "8192", HiddenFromDocs = true)]
    int BackgroundTaskMaxNumber { get; set; }

    [ConfigItem(Description = "[TECHNICAL] True when in runner test. Disable some wait.", DefaultValue = "false", HiddenFromDocs = true)]
    bool InRunnerTest { get; set; }

    [ConfigItem(
        Description = "[TECHNICAL] Whether to exercise the EVM instruction handlers on startup so the JIT promotes them before the first block. Costs about a second of CPU that only pays back over many blocks.",
        DefaultValue = "true",
        HiddenFromDocs = true)]
    bool EvmWarmupEnabled { get; set; }

    [ConfigItem(
        Description = "[TECHNICAL] Whether EVM startup warmup also warms the detailed instruction-tracing opcode tables.",
        DefaultValue = "false",
        HiddenFromDocs = true)]
    bool EvmWarmupTracedHandlers { get; set; }

    [ConfigItem(Description = "Whether to warm the block processing pipeline before RPC and Engine API startup. Cancellation is requested after 30 seconds, then startup waits for cleanup. Skipped when JSON-RPC is disabled, without the standard Merge plugin, or with custom spec providers, custom processing pipelines, or database diagnostic modes.", DefaultValue = "true")]
    bool PipelineWarmupEnabled { get; set; }

    [ConfigItem(Description = "Whether to repair canonical-chain markers on startup after a canonical mismatch.", DefaultValue = "false", HiddenFromDocs = true)]
    bool HealCanonicalChain { get; set; }

    [ConfigItem(
        Description = $"The number of blocks to walk back from the head when the `{nameof(HealCanonicalChain)}` is set to `true`.",
        DefaultValue = "8192",
        HiddenFromDocs = true)]
    long HealCanonicalChainDepth { get; set; }

    [ConfigItem(Description = "Interval, in milliseconds, at which the GC pacer induces a gen0 collection, skipped when the runtime already ran one within the interval or when less than 16 MiB was allocated since the previous tick. At very large block sizes the regions GC ignores `GCGen0MaxBudget`, so a whole block's survivors are otherwise promoted in one multi-hundred-ms gen0 pause. Pacing trades a higher median newPayload time for a shorter worst-case gen0 pause. `0` disables.", DefaultValue = "0")]
    long GcPaceGen0IntervalMs { get; set; }

    [ConfigItem(Description = "Interval, in milliseconds, at which the GC pacer induces a non-compacting gen1 collection, skipped when a gen1 collection already ran within the interval, so young objects referenced from long-lived caches are promoted in many small pauses instead of accumulating for minutes and being promoted in one multi-second induced collection. `0` disables.", DefaultValue = "0")]
    long GcPaceGen1IntervalMs { get; set; }

    [ConfigItem(Description = $"Interval, in milliseconds, at which the GC pacer starts a concurrent background gen2 collection, skipped when one already ran in the interim. Paced gen1 collections never collect gen2, so dead promoted mass would otherwise accumulate until GC heap hard limit pressure forces a multi-second blocking full collection. Has no effect unless `{nameof(GcPaceGen1IntervalMs)}` is set. `0` disables.", DefaultValue = "0")]
    long GcPaceGen2IntervalMs { get; set; }

    [ConfigItem(Description = $"Warm-up window, in seconds from startup, during which the GC pacer halves the gen1 interval (never below 1000 ms) and, when `{nameof(GcPaceGen2IntervalMs)}` is set, starts a concurrent background gen2 at a quarter of that interval (never below 5000 ms), sweeping the LOH backlog of the startup allocation burst before it can race the GC heap hard limit into a blocking full collection. Has no effect unless `{nameof(GcPaceGen1IntervalMs)}` is set. `0` disables the warm-up phase.", DefaultValue = "0")]
    long GcPaceWarmupSeconds { get; set; }
}

public enum DiagnosticMode
{
    [Description("None.")]
    None,

    [Description("Uses an in-memory DB.")]
    MemDb,

    [Description("Uses a remote DB.")]
    RpcDb,

    [Description("Uses a read-only DB.")]
    ReadOnlyDb,

    [Description("Scans rewards for blocks and genesis.")]
    VerifyRewards,

    [Description("Scans and sums supply on all accounts.")]
    VerifySupply,

    [Description("Verifies if full state trie is stored, then exits. Equivalent to the `verify-trie` command.")]
    VerifyTrie
}
