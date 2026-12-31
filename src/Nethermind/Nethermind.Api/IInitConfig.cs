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

    [ConfigItem(Description = "The Heze activation time, as a Unix timestamp in seconds. If specified, overrides the one in the chain spec file.", DefaultValue = "null")]
    ulong? OverrideHezeTimestamp { get; set; }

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
