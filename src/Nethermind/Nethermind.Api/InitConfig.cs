// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Processing;

namespace Nethermind.Api
{
    public class InitConfig : IInitConfig
    {
        public bool EnableUnsecuredDevWallet { get; set; } = false;
        public bool KeepDevWalletInMemory { get; set; } = false;
        public bool WebSocketsEnabled { get; set; } = true;
        public bool DiscoveryEnabled { get; set; } = true;
        public bool ProcessingEnabled { get; set; } = true;
        public bool PeerManagerEnabled { get; set; } = true;
        public string ChainSpecPath { get; set; } = "chainspec/foundation.json";
        public string BaseDbPath { get; set; } = "db";
        public string LogFileName { get; set; } = "log.txt";
        public string? GenesisHash { get; set; }
        public ulong? NetworkId { get; set; }
        public string StaticNodesPath { get; set; } = "static-nodes.json";
        public string TrustedNodesPath { get; set; } = "trusted-nodes.json";
        public string? KzgSetupPath { get; set; } = null;
        public string LogDirectory { get; set; } = "logs";
        public string? LogRules { get; set; } = null;
        public bool MaskSensitiveData { get; set; } = false;
        public bool MaskIpsInLogs { get; set; } = false;
        public bool StoreReceipts { get; set; } = true;
        public bool ReceiptsMigration { get; set; } = false;
        public DiagnosticMode DiagnosticMode { get; set; } = DiagnosticMode.None;
        public DumpOptions AutoDump { get; set; } = DumpOptions.Default;

        public string RpcDbUrl { get; set; } = string.Empty;
        [Obsolete]
        public ulong? MemoryHint { get; set; }
        public int? KeccakCacheBits { get; set; }
        public long? BadBlocksStored { get; set; } = 100;
        public bool DisableGcOnNewPayload { get; set; } = true;
        public bool DisableMallocOpts { get; set; } = false;
        public INodeStorage.KeyScheme StateDbKeyScheme { get; set; } = INodeStorage.KeyScheme.Current;
        public ulong? ExitOnBlockNumber { get; set; } = null;
        public bool ExitOnInvalidBlock { get; set; } = false;
        public int BackgroundTaskConcurrency { get; set; } = 2;
        public int BackgroundTaskMaxNumber { get; set; } = 2048;
        public bool InRunnerTest { get; set; } = false;
        public bool EvmWarmupEnabled { get; set; } = true;
        public bool EvmWarmupTracedHandlers { get; set; } = false;
        public bool PipelineWarmupEnabled { get; set; } = true;
        public string? DataDir { get; set; }
        public bool HealCanonicalChain { get; set; } = false;
        public long HealCanonicalChainDepth { get; set; } = 8192;
        public long GcPaceGen0IntervalMs { get; set; } = 0;
        public long GcPaceGen1IntervalMs { get; set; } = 0;
        public long GcPaceGen2IntervalMs { get; set; } = 0;
        public long GcPaceWarmupSeconds { get; set; } = 0;

        [Obsolete("Use DiagnosticMode with MemDb instead")]
        public bool UseMemDb
        {
            get => DiagnosticMode == DiagnosticMode.MemDb;
            // ReSharper disable once ValueParameterNotUsed
            set => DiagnosticMode = DiagnosticMode.MemDb;
        }
    }
}
